using System;
using System.Collections.Generic;
using System.Reflection;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        /// <summary>
        /// Scores the shot part of a sustain (Hold, or a chain sustain's trace) when it is hit, instead
        /// of when native completes it seconds later (claude/Sustain-Shot-Scoring.md).
        ///
        /// Native only scores a sustain at Target.CompleteTarget (GetScoreForCue), and a broken one
        /// never: OnHit just starts the sustain. Target.OnHit can't be patched (wrong-hand hits), so
        /// the hit comes from TargetHitWatcher (OnTargetHit, from ExScoring.OnLateUpdate on the hit's
        /// frame, after every Gun.Update and Target.Update). On a sustain's hit, its shot is built:
        ///  - Hold: timing and aim, the same way GetScoreForCuePatch scores any shot (BuildAimExCue,
        ///    with the precise-timing press linked now, while it is still bound to the cue).
        ///  - Chain sustain: the chain tail judgement (BuildChainSustainShotExCue).
        /// Right then: the EX judgement popup (EX scoring only) and the desktop overlay's timing tick,
        /// aim dot and averages (both scorings). Scores are not touched here: the shot is kept and
        /// ExScoring.ScoreSustainCue commits it, with its sustain part, when the sustain completes
        /// (GetScoreForCue, "OK" popup in EX) or breaks (OnFailure: still a hit, no sustain point).
        /// </summary>
        internal static class SustainShotScoring
        {
            private sealed class Shot
            {
                public string runId;
                public IntPtr cuePointer;
                public ExCue exCue;   // null if building it failed (the cue is then recorded as a miss)
            }

            // Built shots waiting for their sustain to end, by cue index.
            private static readonly Dictionary<int, Shot> shots = new Dictionary<int, Shot>();

            private static string placementCheckedRunId;

            // ════════════════════════════════════════════════════════════
            //  Tracking
            // ════════════════════════════════════════════════════════════

            internal static bool IsSustainCue(SongCues.Cue cue)
            {
                if (cue == null) return false;
                return cue.behavior == Target.TargetBehavior.Hold || ChainSustain.IsChainSustain(cue);
            }

            /// <summary>
            /// From TargetHitWatcher.Report, for every target hit (on the hit's frame, or earlier when
            /// a listener asks it to Check before recording something that comes after the hit).
            /// </summary>
            internal static void OnTargetHit(Target target, SongCues.Cue cue)
            {
                try
                {
                    if (menuState != MenuState.State.Launched) return;
                    if (!IsSustainCue(cue) || !cue.success) return;
                    if (processedCuesIndexes.Contains(cue.index) || HasShot(cue)) return;
                    if (!LiveChartCues.IsLive(cue)) return;

                    ScoreShot(cue, live: true);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[SustainShot] hit failed for a cue: " + e.Message);
                }
            }

            // ════════════════════════════════════════════════════════════
            //  Shots
            // ════════════════════════════════════════════════════════════

            private static bool TryGetShot(SongCues.Cue cue, out Shot shot)
            {
                if (shots.TryGetValue(cue.index, out shot))
                {
                    // A restart reuses cue indexes (and, in autoplay, successTicks): only this run's
                    // shot of this cue object counts.
                    if (shot.runId == currentRunId && shot.cuePointer == cue.Pointer) return true;
                    shots.Remove(cue.index);
                }
                shot = null;
                return false;
            }

            private static bool HasShot(SongCues.Cue cue) => TryGetShot(cue, out _);

            /// <summary>
            /// True for a sustain that was hit (its shot exists or the cue reads success). Used by the
            /// OnFailure patch: a broken sustain is still a hit.
            /// </summary>
            internal static bool IsHitSustain(SongCues.Cue cue)
            {
                try
                {
                    if (!IsSustainCue(cue)) return false;
                    return HasShot(cue) || cue.success;
                }
                catch
                {
                    return false;
                }
            }

            /// <summary>
            /// The shot of a sustain that just ended, removed from the store. Builds it now (without
            /// a popup) if TargetHitWatcher hasn't reported the hit yet. Null if it couldn't be built.
            /// </summary>
            internal static ExCue TakeShot(SongCues.Cue cue)
            {
                if (!TryGetShot(cue, out Shot shot))
                {
                    ScoreShot(cue, live: false);
                    if (!TryGetShot(cue, out shot)) return null;
                }

                shots.Remove(cue.index);
                return shot.exCue;
            }

            private static void ScoreShot(SongCues.Cue cue, bool live)
            {
                ExCue exCue = null;
                string popupText = null;

                try
                {
                    if (ChainSustain.IsChainSustain(cue))
                    {
                        exCue = BuildChainSustainShotExCue(cue);
                        popupText = GetChainJudgementText(exCue.chainJudgement);
                    }
                    else
                    {
                        // Link the press that grabbed it now, as GetScoreForCuePatch.Prefix does for a
                        // shot scored on its own frame. LinkPress keeps it for the completion call.
                        PreciseTiming.LinkPress(cue);
                        exCue = BuildAimExCue(cue, GetNativeTimingScoreArg(cue), cue.aim);
                        exCue.sustainPercent = 0f; // set when the sustain ends
                        popupText = GetJudgementText(exCue.timingJudgement, exCue.aimJudgement);
                    }
                }
                catch (Exception e)
                {
                    LogCueScoringErrorOnce("SustainShotScoring (shot)", cue, e);
                    exCue = null;
                }

                shots[cue.index] = new Shot
                {
                    runId = currentRunId,
                    cuePointer = cue.Pointer,
                    exCue = exCue,
                };

                if (exCue == null) return;

                ScoreOverlay.OnSustainShot(exCue); // never throws
                if (live) ShowPopup(cue, popupText);
            }

            // ════════════════════════════════════════════════════════════
            //  Popup
            // ════════════════════════════════════════════════════════════

            /// <summary>
            /// The EX judgement popup at grab time, from the game's own score popup pool, placed like
            /// native's completion popup (facing away from the camera, the target's world scale) but
            /// below the target, which stays up while it is held (GetPopupPlacement). The TextPopupPool.CreatePopup prefix
            /// (Hooks.cs) applies the EX size and opacity; its spectator postfix forwards it.
            /// </summary>
            private static void ShowPopup(SongCues.Cue cue, string text)
            {
                CreateExPopup(cue, text, true, "[SustainShot]");
            }

            /// <summary>
            /// The tracing judgement popup of a chain's last node, from GetScoreForCuePatch (EX scoring
            /// only). Native creates no score popup for chain nodes (claude/Chain-Tail-Popup-Findings.md),
            /// so the mod creates it from the same pool, at native's placement for that node: at the
            /// node, facing away from the camera, sized to the node (decided 2026-12-05). Never throws.
            /// </summary>
            internal static void ShowChainTailPopup(SongCues.Cue cue, string text)
            {
                CreateExPopup(cue, text, false, "[ChainTailPopup]");
            }

            /// <summary>
            /// Creates an EX popup from ScoreKeeper.scorePopupPool for this cue's target, with
            /// nextPopupIsScore / nextPopupText set so the TextPopupPool.CreatePopup prefix (Hooks.cs)
            /// applies the EX size and opacity and its spectator postfix forwards it; both are restored
            /// afterwards. belowTarget: native's placement moved below the target (a held sustain);
            /// otherwise native's placement as is. Respects ShowScorePopups. Never throws.
            /// </summary>
            private static void CreateExPopup(SongCues.Cue cue, string text, bool belowTarget, string logTag)
            {
                if (!Config.ExType || string.IsNullOrEmpty(text) || cue == null) return;

                bool savedIsScore = nextPopupIsScore;
                string savedText = nextPopupText;
                try
                {
                    if (!ScorePopupsOn()) return;

                    ScoreKeeper keeper = ScoreKeeper.I;
                    if (keeper == null) return;
                    TextPopupPool pool = keeper.scorePopupPool;
                    Target target = cue.target;
                    if (pool == null || target == null) return;

                    Vector3 position;
                    Quaternion rotation;
                    Vector3 scale;
                    if (belowTarget)
                        GetPopupPlacement(target, out position, out rotation, out scale);
                    else
                        GetNativePlacement(target, out position, out rotation, out scale);

                    nextPopupIsScore = true;
                    nextPopupText = text;
                    pool.CreatePopup(position, rotation, scale, text, "");
                }
                catch (Exception e)
                {
                    DebugLog.Log(logTag + " popup failed: " + e.Message);
                }
                finally
                {
                    nextPopupIsScore = savedIsScore;
                    nextPopupText = savedText;
                }
            }

            /// <summary>
            /// Native's completion popup placement (at the target, facing away from the camera, the
            /// target's world scale; matched exactly in game 2026-12-04), for CheckPopupPlacement.
            /// </summary>
            private static void GetNativePlacement(Target target, out Vector3 position, out Quaternion rotation, out Vector3 scale)
            {
                Transform t = target.transform;
                position = t.position;
                scale = t.lossyScale;

                Camera cam = Camera.main;
                Vector3 away = cam != null ? position - cam.transform.position : Vector3.forward;
                rotation = away.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(away, Vector3.up) : t.rotation;
            }

            /// <summary>The grab-time popup: native's placement, moved below the held target.</summary>
            private static void GetPopupPlacement(Target target, out Vector3 position, out Quaternion rotation, out Vector3 scale)
            {
                GetNativePlacement(target, out position, out rotation, out scale);
                // How far below the target's centre, in world units, along the popup's own down (straight
                // below the target as the player sees it): Options > Scoring > Sustain Popup Offset
                // (Config.ExScorePopupSustainOffset, default 6.5 / 3, tuned in game 2026-12-04). A sustain
                // target stays up while held, so native's spot (its centre) would put the text on top of it.
                position += rotation * Vector3.down * Config.ExScorePopupSustainOffset;
            }

            /// <summary>
            /// Debug log, once per run: native's completion popup arguments for a sustain vs what
            /// GetPopupPlacement gives for the same target, to confirm the grab-time popup sits where
            /// native's would. From the TextPopupPool.CreatePopup prefix while CompleteTarget runs.
            /// </summary>
            internal static void CheckPopupPlacement(Target target, Vector3 position, Quaternion rotation, Vector3 scale)
            {
                try
                {
                    if (placementCheckedRunId == currentRunId) return;
                    SongCues.Cue cue = target.mCue;
                    if (!IsSustainCue(cue)) return;
                    placementCheckedRunId = currentRunId;

                    GetNativePlacement(target, out Vector3 ourPos, out Quaternion ourRot, out Vector3 ourScale);
                    Vector3 lossy = target.transform.lossyScale;

                    DebugLog.Log("[SustainShot] popup placement check (cue " + cue.index + "): " +
                        "native pos " + Fmt(position) + " rot " + Fmt(rotation.eulerAngles) + " scale " + Fmt(scale) +
                        " | ours pos " + Fmt(ourPos) + " rot " + Fmt(ourRot.eulerAngles) + " scale " + Fmt(ourScale) +
                        " (lossy " + Fmt(lossy) + ")" +
                        " | delta pos " + (position - ourPos).magnitude.ToString("0.000") +
                        " angle " + Quaternion.Angle(rotation, ourRot).ToString("0.0"));
                }
                catch (Exception e)
                {
                    DebugLog.Log("[SustainShot] placement check failed: " + e.Message);
                }
            }

            private static string Fmt(Vector3 v) => "(" + v.x.ToString("0.000") + ", " + v.y.ToString("0.000") + ", " + v.z.ToString("0.000") + ")";

            // PlayerPreferences.ShowScorePopups (native only shows score popups when it's on). Read by
            // reflection so a different name in this build can't break compiling: unknown = on.
            private static bool popupPrefLookedUp;
            private static PropertyInfo popupPrefProperty;

            private static bool ScorePopupsOn()
            {
                try
                {
                    PlayerPreferences prefs = PlayerPreferences.I;
                    if (prefs == null) return true;

                    if (!popupPrefLookedUp)
                    {
                        popupPrefLookedUp = true;
                        popupPrefProperty = typeof(PlayerPreferences).GetProperty("ShowScorePopups",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (popupPrefProperty == null)
                            DebugLog.Log("[SustainShot] PlayerPreferences.ShowScorePopups not found; grab-time popups always shown.");
                    }
                    if (popupPrefProperty == null) return true;

                    object pref = popupPrefProperty.GetValue(prefs, null);
                    if (pref == null) return true;
                    PropertyInfo valueProperty = pref.GetType().GetProperty("mVal");
                    if (valueProperty == null) return true;
                    object value = valueProperty.GetValue(pref, null);
                    return !(value is bool on) || on;
                }
                catch
                {
                    return true;
                }
            }
        }
    }
}