using System;
using System.Collections.Generic;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Cue scoring diagnostics. LOGGING ONLY: nothing here changes scoring, native or EX.
    ///
    /// Why: seen online 2026-11-29 (rockstar, first cue of the chart, a Hold, 2 of 6 players in one
    /// match, a third with a variant): native completed and scored the Hold with
    /// cue.successTick == 0, cue.sustainPercent == 0 and cue.target already destroyed, so EX
    /// stored a timing of -12075 ms (the cue's whole song time). Decompiled Target.OnHit always
    /// writes successTick = GetTick(Scoring), and Target.Update completes a Hold for ANY target
    /// whose cue.success is set once the end tick passes (sustaining or not), so the leading
    /// theories are a second Target (or a second Cue object) for the same cue index, or
    /// GetTick(Scoring) reading ~0 on the hit frame. This records each cue's spawn / hit /
    /// failure / completion / destroy quietly, and when a cue is scored with data a real hit
    /// can't have (or is spawned twice) it prints that cue's whole history through
    /// MelonLogger.LogError, so it shows even with debug logs off and can't be missed.
    ///
    /// Hooked from GetScoreForCuePatch.Postfix (Hooks.cs) via OnCueScored, on the first scoring of
    /// each cue only (after the processedCuesIndexes check).
    /// </summary>
    internal static class HoldDiagnostics
    {
        private const string Tag = "[CueDiag] ";

        // A real hit is inside native's slop window, far below this.
        private const float ImplausibleTimingMs = 1000f;

        private const int MaxEventsPerCue = 32;
        private const int MaxTimelineEvents = 32;

        private class CueHistory
        {
            public readonly List<string> events = new List<string>();
            public int droppedEvents;
            public int spawnCount;
            public IntPtr firstCuePtr = IntPtr.Zero;
        }

        private static readonly Dictionary<int, CueHistory> histories = new Dictionary<int, CueHistory>();
        private static readonly List<string> timeline = new List<string>();
        private static readonly HashSet<string> reported = new HashSet<string>();
        private static readonly List<int> anomalyIndexes = new List<int>();
        private static string historyRunId;
        private static bool loggedError;

        // ── Called from Hooks.cs ──

        /// <summary>
        /// GetScoreForCuePatch.Postfix, the first time a cue is scored as a hit. Reports it if its
        /// data can't come from a real hit.
        /// </summary>
        public static void OnCueScored(SongCues.Cue cue)
        {
            if (cue == null) return;
            try
            {
                EnsureRun();
                Record(cue, "SCORED " + CueState(cue));

                var reasons = new List<string>();

                if (!cue.success)
                    reasons.Add("cue.success is false");

                if (cue.successTick <= 0f)
                    reasons.Add($"successTick is {cue.successTick:0.##} (OnHit always writes the scoring tick)");

                float nativeMs = ExScoring.GetNativeTimingMsFromCue(cue);
                if (Math.Abs(nativeMs) > ImplausibleTimingMs)
                    reasons.Add($"native timing {nativeMs:0.##} ms (impossible for a hit)");

                Target target = cue.target;
                if ((object)target == null)
                {
                    reasons.Add("cue.target is not set");
                }
                else if (target == null)
                {
                    reasons.Add($"cue.target {Ptr(target.Pointer)} is destroyed");
                }
                else
                {
                    SongCues.Cue targetCue = target.mCue;
                    if ((object)targetCue == null || targetCue.Pointer != cue.Pointer)
                        reasons.Add($"cue.target {Ptr(target.Pointer)} belongs to another cue ({DescribeCue(targetCue)})");
                }

                // A broken Hold is recorded as a miss by OnFailure first (processedCuesIndexes),
                // so a Hold that gets here was completed and should be at 1.
                if (cue.behavior == Target.TargetBehavior.Hold && cue.sustainPercent < 1f)
                    reasons.Add($"Hold scored with sustainPercent {cue.sustainPercent:0.###} (not finished)");

                if (histories.TryGetValue(cue.index, out CueHistory h) && h.spawnCount != 1)
                    reasons.Add($"spawned {h.spawnCount} time(s) this run");

                if (reasons.Count > 0) Report(cue, "scored", reasons);
            }
            catch (Exception e)
            {
                LogErrorOnce(e);
            }
        }

        // ── Recording ──

        private static void EnsureRun()
        {
            if (historyRunId == ExScoring.currentRunId) return;
            historyRunId = ExScoring.currentRunId;
            histories.Clear();
            timeline.Clear();
            reported.Clear();
            anomalyIndexes.Clear();
        }

        private static void Record(SongCues.Cue cue, string what)
        {
            if (!histories.TryGetValue(cue.index, out CueHistory h))
            {
                h = new CueHistory();
                histories[cue.index] = h;
            }
            if (h.events.Count >= MaxEventsPerCue)
            {
                h.droppedEvents++;
                return;
            }
            h.events.Add(Now() + " " + what);
        }

        private static void AddTimeline(string what)
        {
            if (timeline.Count >= MaxTimelineEvents) timeline.RemoveAt(0);
            timeline.Add(Now() + " " + what);
        }

        // ── Reporting ──

        private static void Report(SongCues.Cue cue, string stage, List<string> reasons)
        {
            if (!reported.Add(cue.index + "|" + stage)) return;
            if (!anomalyIndexes.Contains(cue.index)) anomalyIndexes.Add(cue.index);

            string song = ExScoring.selectedSong ?? "?";
            MelonLogger.LogError(Tag + "==================== CUE SCORING ANOMALY ====================");
            MelonLogger.LogError(Tag + "Please send this whole MelonLoader log to the mod developer.");
            MelonLogger.LogError(Tag + $"song {song}, run {historyRunId}, detected when the cue was {stage}");
            MelonLogger.LogError(Tag + $"cue index={cue.index} behavior={cue.behavior} handType={cue.handType} " +
                                 $"tick={cue.tick} tickLength={cue.tickLength} " +
                                 $"nativeTiming={SafeNativeMs(cue)} ms");
            foreach (string r in reasons) MelonLogger.LogError(Tag + "  reason: " + r);

            if (histories.TryGetValue(cue.index, out CueHistory h))
            {
                MelonLogger.LogError(Tag + $"  history of cue index {cue.index} ({h.events.Count} event(s)" +
                                     (h.droppedEvents > 0 ? $", {h.droppedEvents} more not kept" : "") + "):");
                foreach (string e in h.events) MelonLogger.LogError(Tag + "    " + e);
            }
            else
            {
                MelonLogger.LogError(Tag + $"  no history for cue index {cue.index} (never spawned, hit or completed this run)");
            }

            if (timeline.Count > 0)
            {
                MelonLogger.LogError(Tag + "  song timeline:");
                foreach (string e in timeline) MelonLogger.LogError(Tag + "    " + e);
            }
            MelonLogger.LogError(Tag + "=============================================================");
        }

        // ── Formatting ──

        private static string Now()
        {
            string audio = "?";
            string scoring = "?";
            try
            {
                AudioDriver a = AudioDriver.I;
                if (a != null)
                {
                    audio = a.GetTick(AudioDriver.TickContext.Audio).ToString("0.##");
                    scoring = a.GetTick(AudioDriver.TickContext.Scoring).ToString("0.##");
                }
            }
            catch
            {
                // leave "?"
            }
            return $"[frame {Time.frameCount}, {Time.realtimeSinceStartup:0.000}s, audioTick {audio}, scoringTick {scoring}]";
        }

        private static string Ptr(IntPtr p) => "0x" + p.ToInt64().ToString("X");

        private static string DescribeCue(SongCues.Cue c)
        {
            if ((object)c == null) return "no cue";
            return $"cue {Ptr(c.Pointer)} index {c.index} tick {c.tick}";
        }

        private static string DescribeTarget(Target t)
        {
            if ((object)t == null) return "none";
            return t == null ? Ptr(t.Pointer) + " (destroyed)" : Ptr(t.Pointer);
        }

        private static string CueState(SongCues.Cue c)
        {
            return $"cue {Ptr(c.Pointer)}: success={c.success} passed={c.passed} spawned={c.spawned} " +
                   $"successTick={c.successTick:0.##} sustainPercent={c.sustainPercent:0.###} " +
                   $"aim={c.aim:0.###} target={DescribeTarget(c.target)}";
        }

        private static string TargetState(Target t, SongCues.Cue c)
        {
            Target cueTarget = (object)c != null ? c.target : null;
            bool isCueTarget = (object)cueTarget != null && cueTarget.Pointer == t.Pointer;
            return $"target {Ptr(t.Pointer)}: sustaining={t.mIsSustaining} sustainFailed={t.mSustainFailed} " +
                   $"isCueTarget={isCueTarget}";
        }

        private static string SafeNativeMs(SongCues.Cue cue)
        {
            try { return ExScoring.GetNativeTimingMsFromCue(cue).ToString("0.##"); }
            catch { return "?"; }
        }

        private static void LogErrorOnce(Exception e)
        {
            if (loggedError) return;
            loggedError = true;
            MelonLogger.LogError(Tag + "diagnostics error (logged once, scoring unaffected): " + e);
        }

        // ── Patches (all observe only) ──

        [HarmonyPatch(typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) })]
        private static class TargetInitFromSpawnerDiag
        {
            private static void Postfix(Target __instance, SongCues.Cue cue)
            {
                if (__instance == null || cue == null) return;
                try
                {
                    EnsureRun();
                    if (!histories.TryGetValue(cue.index, out CueHistory h))
                    {
                        h = new CueHistory();
                        histories[cue.index] = h;
                    }
                    h.spawnCount++;
                    bool otherCueObject = h.firstCuePtr != IntPtr.Zero && h.firstCuePtr != cue.Pointer;
                    if (h.firstCuePtr == IntPtr.Zero) h.firstCuePtr = cue.Pointer;

                    Record(cue, $"SPAWN #{h.spawnCount} {TargetState(__instance, cue)} | {CueState(cue)}" +
                                (otherCueObject ? $" | DIFFERENT Cue object than the first spawn ({Ptr(h.firstCuePtr)})" : ""));

                    if (h.spawnCount > 1)
                    {
                        var reasons = new List<string> { $"cue index {cue.index} spawned {h.spawnCount} times this run" };
                        if (otherCueObject) reasons.Add("the spawns use different Cue objects for the same index");
                        Report(cue, "spawned again", reasons);
                    }
                }
                catch (Exception e)
                {
                    LogErrorOnce(e);
                }
            }
        }

        [HarmonyPatch(typeof(Target), "OnHit")]
        private static class TargetOnHitDiag
        {
            private static void Postfix(Target __instance, Gun gun, bool __result)
            {
                if (!__result || __instance == null) return;
                try
                {
                    SongCues.Cue cue = __instance.mCue;
                    if (cue == null) return;
                    EnsureRun();
                    string hand = gun != null ? gun.hand.ToString() : "?";
                    Record(cue, $"HIT by {hand} gun, {TargetState(__instance, cue)} | {CueState(cue)}");
                }
                catch (Exception e)
                {
                    LogErrorOnce(e);
                }
            }
        }

        [HarmonyPatch(typeof(ScoreKeeper), "OnFailure", new Type[] { typeof(SongCues.Cue), typeof(bool), typeof(bool) })]
        private static class ScoreKeeperOnFailureDiag
        {
            private static void Prefix(SongCues.Cue cue, bool pass, bool failedDodge)
            {
                if (cue == null) return;
                try
                {
                    EnsureRun();
                    Record(cue, $"FAILURE pass={pass} failedDodge={failedDodge} | {CueState(cue)}");
                }
                catch (Exception e)
                {
                    LogErrorOnce(e);
                }
            }
        }

        [HarmonyPatch(typeof(Target), "CompleteTarget")]
        private static class TargetCompleteTargetDiag
        {
            private static void Prefix(Target __instance)
            {
                if (__instance == null) return;
                try
                {
                    SongCues.Cue cue = __instance.mCue;
                    if (cue == null) return;
                    EnsureRun();
                    Record(cue, $"COMPLETE {TargetState(__instance, cue)} | {CueState(cue)}");
                }
                catch (Exception e)
                {
                    LogErrorOnce(e);
                }
            }
        }

        [HarmonyPatch(typeof(Target), "OnDestroy", new Type[0])]
        private static class TargetOnDestroyDiag
        {
            private static void Prefix(Target __instance)
            {
                if ((object)__instance == null) return;
                try
                {
                    SongCues.Cue cue = __instance.mCue;
                    if (cue == null) return;
                    if (historyRunId != ExScoring.currentRunId) return; // scene teardown after the run
                    Record(cue, $"DESTROY {TargetState(__instance, cue)}");
                }
                catch (Exception e)
                {
                    LogErrorOnce(e);
                }
            }
        }

        [HarmonyPatch(typeof(AudioDriver), "StartPlaying", new Type[0])]
        private static class AudioDriverStartPlayingDiag
        {
            private static void Postfix()
            {
                try
                {
                    EnsureRun();
                    AddTimeline("AudioDriver.StartPlaying");
                }
                catch (Exception e)
                {
                    LogErrorOnce(e);
                }
            }
        }

        [HarmonyPatch(typeof(SongEnd), "OnSongOver", new Type[] { typeof(bool) })]
        private static class SongEndOnSongOverDiag
        {
            private static void Postfix(bool failed)
            {
                try
                {
                    if (historyRunId != ExScoring.currentRunId || anomalyIndexes.Count == 0) return;
                    MelonLogger.LogError(Tag + $"!!! {anomalyIndexes.Count} cue(s) had scoring anomalies this run " +
                                         $"(song {ExScoring.selectedSong ?? "?"}, cue indexes {string.Join(", ", anomalyIndexes)}, failed={failed}). " +
                                         "Search this log for \"CUE SCORING ANOMALY\" and send the whole log to the mod developer.");
                }
                catch (Exception e)
                {
                    LogErrorOnce(e);
                }
            }
        }
    }
}