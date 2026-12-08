using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Harmony;
using MelonLoader;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        /// <summary>
        /// Desktop score overlay, ported from octo's ScoreOverlay 2.0.4 (github.com/octoberU/ScoreOverlay)
        /// and built in code instead of from its asset bundle. A ScreenSpaceOverlay canvas: drawn on
        /// the desktop window only, not in the headset.
        ///
        /// Corners:
        ///  - Bottom left: Audica scoring = native score, streak and "New highscore! +N", as the
        ///    original. EX scoring = live EX % with grade, EX streak (EX full combo rules, see
        ///    IsFcCounted) with an FC tag while no EX miss, and +/- against the EX best.
        ///  - Top right: artist - title, mapper, difficulty in its colour.
        ///  - Top left: aim assist % and modifier abbreviations.
        ///  - Bottom right: live aim circle and timing bar, plus average timing / aim and misfires.
        ///    Audica: target circle with the perfect snap area, +-100 ms bar with the +-8.5 ms perfect
        ///    window, native frame timing. EX: judgement rings and judgement zones (early left, late
        ///    right) in the Colors page colours, Precise Shot Timing when on.
        ///    Every shot shows up the moment its cue is committed (CommitExCue), in its hand colour,
        ///    and fades out over ShotFade seconds.
        ///
        /// Settings live on Options > Score Overlay (hidden prefs, same pattern as SpectatorCamera).
        /// </summary>
        internal static class ScoreOverlay
        {
            public const string CategoryId = "opt_scoreoverlay";
            private const string P = "ScoreOverlay_";

            // ── Settings ────────────────────────────────────────────────
            public static bool Enabled = true;
            public static bool ShowScore = true;
            public static bool ShowHighscoreDifference = true;
            public static bool ShowSongInfo = true;
            public static bool ShowModifiers = true;
            public static bool ShowAimCircle = true;
            public static bool ShowTimingBar = true;
            public static bool ShowStatsText = true;
            public static float Size = 100f;      // % of the 1080p layout
            public static float ShotFade = 1f;    // seconds a shot takes to fade out

            private const float ShotHold = 0.05f;      // shots start fading almost immediately
            private const float OverlayFadeSpeed = 1f / 0.3f;

            // ── Layout (1920x1080 reference) ────────────────────────────
            private const float Margin = 40f;
            private const float AimRadiusPx = 105f;           // = 5 target units (full target / Good)
            private const float TargetFullRadius = 5f;
            private const float DotSize = 14f;
            private const float BarWidth = 400f;
            private const float BarHeight = 22f;
            private const float TickWidth = 6f;
            private const int PoolSize = 48;

            // ── Objects ─────────────────────────────────────────────────
            private static GameObject root;
            private static CanvasGroup canvasGroup;
            private static RectTransform topLeft, topRight, bottomLeft, bottomRight;

            private static TextMeshProUGUI scoreLabel, scoreText, streakText, highscoreText;
            private static TextMeshProUGUI songText, mapperText, difficultyText;

            // Authorable Modifiers' OverlaySetter: replaces the song / mapper line for this play.
            private static string songInfoOverride, mapperInfoOverride;
            private static TextMeshProUGUI aimAssistText, modsText;
            private static TextMeshProUGUI statsText;

            private static RectTransform aimRoot, aimAudica, aimEx, aimDots;
            private static RectTransform barRoot, barAudica, barEx, barTicks;
            private static readonly List<RawImage> exRings = new List<RawImage>();
            private static readonly List<Image> exZones = new List<Image>();

            private static Texture2D dotTexture, tickTexture, discTexture, outlineTexture, smallOutlineTexture;
            private static readonly Dictionary<float, Texture2D> bandTextures = new Dictionary<float, Texture2D>();

            // Cue indexes of sustains whose shot was drawn at grab time (OnSustainShot), not yet committed.
            private static readonly HashSet<int> sustainShotsDrawn = new HashSet<int>();

            private class Marker
            {
                public RectTransform rect;
                public RawImage image;
                public Color color;
                public float spawn;
                public bool live;
            }
            private static readonly Marker[] dots = new Marker[PoolSize];
            private static readonly Marker[] ticks = new Marker[PoolSize];
            private static int liveMarkers;

            // ── Run state ───────────────────────────────────────────────
            private static bool active;        // a song started and we're still in it
            private static bool exMode;        // Config.ExType when the song started
            private static float alpha;

            private static int exStreak;
            private static float timingSum, aimSum;
            private static int timingCount, aimCount;
            private static bool statsDirty;

            private static long lastScore = -1;
            private static int lastStreak = -1;
            private static float lastPercent = float.NaN;
            private static int lastExStreak = -1;
            private static bool lastFc;
            private static int lastMisfires = -1;

            private static bool bestResolved;
            private static float bestPercent = -1f;   // -1 = no saved EX run
            private static float nextBestTry;

            private static GameplayStats gameplayStats;
            private static float nextStatsSearch;

            private static readonly CultureInfo NumberCulture = CultureInfo.CreateSpecificCulture("en-US");
            private static readonly Regex FormattingTags = new Regex("<[^>]*>");

            private static readonly Dictionary<string, string> ModAbbreviations = new Dictionary<string, string>
            {
                { "FastTargets", "FT" },
                { "TempoIncrement", "TI" },
                { "MirrorMode", "MM" },
                { "WrongHands", "WH" },
                { "ReducedAimAssist", "50% AA" },
                { "Psychedelia", "Rainbow" },
                { "MoreParticles", "EP" },
                { "InvisibleGuns", "IG" },
                { "NoTelegraphs", "NT" },
                { "SpeedWobble", "SW" },
                { "NoLook", "NL" },
                { "MaxMovement", "MaxMovement" },
                { "MinMovement", "MinMovement" },
            };

            // ════════════════════════════════════════════════════════════
            //  Prefs
            // ════════════════════════════════════════════════════════════

            public static void Register()
            {
                string c = Config.Category;
                MelonPrefs.RegisterBool(c, P + "Enabled", true, "");
                MelonPrefs.RegisterBool(c, P + "ShowScore", true, "");
                MelonPrefs.RegisterBool(c, P + "ShowHighscoreDifference", true, "");
                MelonPrefs.RegisterBool(c, P + "ShowSongInfo", true, "");
                MelonPrefs.RegisterBool(c, P + "ShowModifiers", true, "");
                MelonPrefs.RegisterBool(c, P + "ShowAimCircle", true, "");
                MelonPrefs.RegisterBool(c, P + "ShowTimingBar", true, "");
                MelonPrefs.RegisterBool(c, P + "ShowStatsText", true, "");
                MelonPrefs.RegisterFloat(c, P + "Size", 100f, "");
                MelonPrefs.RegisterFloat(c, P + "ShotFade", 1f, "");
            }

            public static void Load()
            {
                string c = Config.Category;
                Enabled = MelonPrefs.GetBool(c, P + "Enabled");
                ShowScore = MelonPrefs.GetBool(c, P + "ShowScore");
                ShowHighscoreDifference = MelonPrefs.GetBool(c, P + "ShowHighscoreDifference");
                ShowSongInfo = MelonPrefs.GetBool(c, P + "ShowSongInfo");
                ShowModifiers = MelonPrefs.GetBool(c, P + "ShowModifiers");
                ShowAimCircle = MelonPrefs.GetBool(c, P + "ShowAimCircle");
                ShowTimingBar = MelonPrefs.GetBool(c, P + "ShowTimingBar");
                ShowStatsText = MelonPrefs.GetBool(c, P + "ShowStatsText");
                Size = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "Size"), 50f, 200f);
                ShotFade = Mathf.Clamp(MelonPrefs.GetFloat(c, P + "ShotFade"), 0.25f, 3f);
                ApplySettings();
            }

            private static void SaveBool(string name, bool value)
            {
                MelonPrefs.SetBool(Config.Category, P + name, value);
                MelonPrefs.SaveConfig();
                ApplySettings();
            }

            private static void SaveFloat(string name, float value)
            {
                MelonPrefs.SetFloat(Config.Category, P + name, value);
                MelonPrefs.SaveConfig();
                ApplySettings();
            }

            // ════════════════════════════════════════════════════════════
            //  Options page
            // ════════════════════════════════════════════════════════════

            public static void BuildPage()
            {
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Score Overlay <size=60%>shown on the desktop window only</size>"));

                OptionsMenuClone.AddRow(
                    OptionsMenuClone.CreateToggle(0, "Enable Overlay", () => Enabled,
                        v => { Enabled = v; SaveBool("Enabled", v); },
                        "Shows the score overlay on the desktop window during songs (not in practice mode)"),
                    OptionsMenuClone.CreateSlider(1, "Overlay Size", () => Size,
                        v => { Size = v; SaveFloat("Size", v); },
                        50f, 200f, 5f, 100f, v => v.ToString("N0") + "%",
                        "Size of every corner of the overlay"));

                OptionsMenuClone.AddRow(
                    OptionsMenuClone.CreateToggle(0, "Score", () => ShowScore,
                        v => { ShowScore = v; SaveBool("ShowScore", v); },
                        "Bottom left. Audica scoring: score and streak. EX scoring: EX %, grade, EX streak and full combo"),
                    OptionsMenuClone.CreateToggle(1, "Highscore Difference", () => ShowHighscoreDifference,
                        v => { ShowHighscoreDifference = v; SaveBool("ShowHighscoreDifference", v); },
                        "Audica scoring: shows how far past your highscore you are. EX scoring: +/- against your best EX %"));

                OptionsMenuClone.AddRow(
                    OptionsMenuClone.CreateToggle(0, "Song Info", () => ShowSongInfo,
                        v => { ShowSongInfo = v; SaveBool("ShowSongInfo", v); },
                        "Top right: artist, title, mapper and difficulty"),
                    OptionsMenuClone.CreateToggle(1, "Modifiers", () => ShowModifiers,
                        v => { ShowModifiers = v; SaveBool("ShowModifiers", v); },
                        "Top left: aim assist and active modifiers"));

                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Shot Stats <size=60%>bottom right</size>"));

                OptionsMenuClone.AddRow(
                    OptionsMenuClone.CreateToggle(0, "Aim Circle", () => ShowAimCircle,
                        v => { ShowAimCircle = v; SaveBool("ShowAimCircle", v); },
                        "Each shot on the target. Audica scoring: the perfect area. EX scoring: the judgement rings"),
                    OptionsMenuClone.CreateToggle(1, "Timing Bar", () => ShowTimingBar,
                        v => { ShowTimingBar = v; SaveBool("ShowTimingBar", v); },
                        "Each shot's timing, early on the left, late on the right. EX scoring uses Precise Shot Timing when it's on"));

                OptionsMenuClone.AddRow(
                    OptionsMenuClone.CreateToggle(0, "Averages And Misfires", () => ShowStatsText,
                        v => { ShowStatsText = v; SaveBool("ShowStatsText", v); },
                        "Average timing, average aim and misfire count"),
                    OptionsMenuClone.CreateSlider(1, "Shot Fade Time", () => ShotFade,
                        v => { ShotFade = v; SaveFloat("ShotFade", v); },
                        0.25f, 3f, 0.25f, 1f, v => v.ToString("0.00") + " s",
                        "How long a shot takes to fade away"));
            }

            // ════════════════════════════════════════════════════════════
            //  Hooks
            // ════════════════════════════════════════════════════════════

            [HarmonyPatch(typeof(AudioDriver), "StartPlaying", new Type[0])]
            private static class AudioDriver_StartPlaying_ScoreOverlay
            {
                private static void Postfix() => OnSongStart();
            }

            private static void OnSongStart()
            {
                try
                {
                    bool practice = KataConfig.I != null && KataConfig.I.practiceMode;
                    if (!Enabled || practice)
                    {
                        active = false;
                        return;
                    }

                    EnsureBuilt();
                    if (root == null) return;

                    exMode = Config.ExType;
                    ResetRun();
                    ApplyModeVisuals();
                    RefreshSongInfo();
                    ApplySettings();
                    active = true;
                    root.SetActive(true);
                }
                catch (Exception e)
                {
                    active = false;
                    DebugLog.Log("[ScoreOverlay] song start failed: " + e);
                }
            }

            /// <summary>Called by CommitExCue (Hooks.cs) once per cue, hit or miss, in both scoring types.</summary>
            public static void OnCueCommitted(ExCue exCue)
            {
                if (!active || exCue == null) return;
                try
                {
                    // EX streak, on the cue types the EX full combo counts.
                    if (IsFcCounted(exCue.behavior))
                    {
                        if (exCue.miss) exStreak = 0;
                        else exStreak++;
                    }

                    // A sustain's shot was already drawn when it was hit (OnSustainShot).
                    if (sustainShotsDrawn.Remove(exCue.index)) return;

                    if (!aimBehaviors.Contains(exCue.behavior)) return;

                    if (!exCue.miss)
                    {
                        DrawShot(exCue);
                    }
                    else if (exCue.hasMissAimData && ShowAimCircle)
                    {
                        SpawnDot(exCue, ChainArrow.GetHandColor(exCue.handType)); // direction only, on the rim
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ScoreOverlay] cue failed: " + e.Message);
                }
            }

            /// <summary>
            /// Called by SustainShotScoring when a Hold is hit, seconds before its cue is committed: draws
            /// the shot (timing tick, aim dot, averages) right away, in both scoring types. The commit then
            /// only counts the EX streak. Chain sustains have no shot to draw.
            /// </summary>
            public static void OnSustainShot(ExCue exCue)
            {
                if (!active || exCue == null || exCue.miss) return;
                try
                {
                    if (!aimBehaviors.Contains(exCue.behavior)) return;
                    DrawShot(exCue);
                    sustainShotsDrawn.Add(exCue.index);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ScoreOverlay] sustain shot failed: " + e.Message);
                }
            }

            private static void DrawShot(ExCue exCue)
            {
                Color hand = ChainArrow.GetHandColor(exCue.handType);
                float ms = exMode ? exCue.timingMs : (exCue.nativeTimingMs ?? exCue.timingMs);
                float aimValue = exMode ? GetJudgementScore(exCue.aimJudgement) * 100f : exCue.aim * 100f;

                timingSum += ms; timingCount++;
                aimSum += aimValue; aimCount++;
                statsDirty = true;

                if (ShowTimingBar) SpawnTick(ms, hand);
                if (ShowAimCircle) SpawnDot(exCue, hand);
            }

            private static bool IsFcCounted(Target.TargetBehavior behavior)
            {
                // Same cue types as CountsAsExMiss (Hooks.cs) / the uploaded fullCombo flag.
                switch (behavior)
                {
                    case Target.TargetBehavior.Standard:
                    case Target.TargetBehavior.Horizontal:
                    case Target.TargetBehavior.Vertical:
                    case Target.TargetBehavior.ChainStart:
                    case Target.TargetBehavior.Hold:
                    case ChainSustain.Behavior:
                    case Target.TargetBehavior.Melee:
                        return true;
                    default:
                        return false;
                }
            }

            /// <summary>From ExScoring.OnUpdate.</summary>
            public static void Tick()
            {
                if (root == null) return;
                try
                {
                    if (active && menuState != MenuState.State.Launched && menuState != MenuState.State.Launching)
                        active = false;

                    float target = active && Enabled ? 1f : 0f;
                    if (alpha != target)
                    {
                        alpha = Mathf.MoveTowards(alpha, target, Time.unscaledDeltaTime * OverlayFadeSpeed);
                        canvasGroup.alpha = alpha;
                        if (alpha <= 0f && target <= 0f)
                        {
                            ClearMarkers();
                            root.SetActive(false);
                            return;
                        }
                    }
                    if (alpha <= 0f) return;

                    if (ShowScore && bottomLeft.gameObject.activeSelf)
                    {
                        if (exMode) UpdateExScore();
                        else UpdateAudicaScore();
                    }

                    if (bottomRight.gameObject.activeSelf)
                    {
                        if (ShowStatsText) UpdateStatsText();
                        if (liveMarkers > 0) UpdateMarkers();
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ScoreOverlay] tick failed, overlay turned off for this song: " + e.Message);
                    active = false;
                }
            }

            // ════════════════════════════════════════════════════════════
            //  Score corner
            // ════════════════════════════════════════════════════════════

            private static void UpdateAudicaScore()
            {
                ScoreKeeper keeper = ScoreKeeper.I;
                if (keeper == null) return;

                long score = keeper.mScore;
                int streak = keeper.mStreak;
                if (score == lastScore && streak == lastStreak) return;
                lastScore = score;
                lastStreak = streak;

                scoreText.text = score.ToString("N0", NumberCulture);
                streakText.text = streak > 1 ? streak + " Streak!" : "";

                long high = keeper.mHighScore;
                if (!ShowHighscoreDifference || high == 0 || high > score)
                    highscoreText.text = "";
                else
                    highscoreText.text = "New highscore! +" + (score - high).ToString("N0", NumberCulture);
            }

            private static void UpdateExScore()
            {
                float percent = currentMaxPossibleJudgementScore > 0f ? GetCurrentMaxPossibleJudgementPercentage() : 100f;

                if (!bestResolved && Time.unscaledTime >= nextBestTry)
                {
                    nextBestTry = Time.unscaledTime + 0.25f;
                    ResolveBest();
                    if (bestResolved) lastPercent = float.NaN; // redraw the difference
                }

                if (percent != lastPercent)
                {
                    lastPercent = percent;

                    Grade grade = GetGrade(percent, currentRunFailed);
                    string gradeHex = ColorUtility.ToHtmlStringRGB(GetGradeColor(grade));
                    scoreText.text = percent.ToString("F2", NumberCulture) + "%  <size=70%><color=#" + gradeHex + ">" +
                                     GetGradeText(grade) + "</color></size>";

                    if (!ShowHighscoreDifference || bestPercent < 0f)
                    {
                        highscoreText.text = "";
                    }
                    else
                    {
                        float diff = percent - bestPercent;
                        string color = diff >= 0f ? "7CFC7C" : "FF7070";
                        string sign = diff >= 0f ? "+" : "-";
                        highscoreText.text = "<color=#" + color + ">" + sign + Mathf.Abs(diff).ToString("F2", NumberCulture) +
                                             "%</color> vs best";
                    }
                }

                bool fc = liveExMissCount == 0 && exCues.Count > 0;
                if (exStreak != lastExStreak || fc != lastFc)
                {
                    lastExStreak = exStreak;
                    lastFc = fc;
                    string streak = exStreak > 1 ? exStreak + " Streak!" : "";
                    if (fc) streak += (streak.Length > 0 ? "  " : "") + "<color=#FFD700>FC</color>";
                    streakText.text = streak;
                }
            }

            /// <summary>Best saved EX % for this song + difficulty, from SongListHighScoreUI's cache (loads it if needed).</summary>
            private static void ResolveBest()
            {
                ExScoring.GetExTopScoreDisplayTextCached(); // starts the load if it isn't cached yet
                SongList.SongData song = selectedSongData;
                if (song == null) { bestResolved = true; bestPercent = -1f; return; }

                string songId = CommunityMapManager.EffectiveSongID(song.songID);
                string key = ExRowCacheKey(songId, KataConfig.I.GetDifficulty());

                if (exRowScoreCache.TryGetValue(key, out CachedExRowScore cached))
                {
                    bestPercent = cached.judgementPercent;
                    bestResolved = true;
                }
                else if (exRowScoreEmpty.Contains(key))
                {
                    bestPercent = -1f;
                    bestResolved = true;
                }
            }

            // ════════════════════════════════════════════════════════════
            //  Stats corner
            // ════════════════════════════════════════════════════════════

            private static void UpdateStatsText()
            {
                int misfires = lastMisfires;
                if (gameplayStats == null && Time.unscaledTime >= nextStatsSearch)
                {
                    nextStatsSearch = Time.unscaledTime + 1f;
                    gameplayStats = GameObject.FindObjectOfType<GameplayStats>();
                }
                if (gameplayStats != null) misfires = gameplayStats.mMisfireCount;

                if (!statsDirty && misfires == lastMisfires) return;
                statsDirty = false;
                lastMisfires = misfires;

                var sb = new StringBuilder(96);
                sb.Append("Avg timing  ");
                sb.Append(timingCount > 0 ? Signed(timingSum / timingCount) + " ms" : "-");
                sb.Append("\nAvg aim  ");
                sb.Append(aimCount > 0 ? (aimSum / aimCount).ToString("F1", NumberCulture) + "%" : "-");
                sb.Append("\nMisfires  ");
                sb.Append(misfires < 0 ? 0 : misfires);
                statsText.text = sb.ToString();
            }

            private static string Signed(float v)
            {
                string s = Mathf.Abs(v).ToString("F1", NumberCulture);
                return (v < 0f ? "-" : "+") + s;
            }

            private static void SpawnDot(ExCue cue, Color hand)
            {
                Vector3 diff = cue.intersectionPoint - cue.contactPos;
                // Target-local deviation, same projection as AimGraph (X negated: native convention).
                Vector3 right = cue.contactRotation * Vector3.right;
                Vector3 up = cue.contactRotation * Vector3.up;
                Vector2 local = new Vector2(-Vector3.Dot(diff, right), Vector3.Dot(diff, up));

                float pxPerUnit = AimRadiusPx / TargetFullRadius;
                Vector2 pos;
                if (cue.miss)
                {
                    Vector2 dir = local.sqrMagnitude < 0.0001f ? Vector2.up : local.normalized;
                    pos = dir * (AimRadiusPx * 1.05f);
                }
                else
                {
                    pos = local * pxPerUnit;
                    if (pos.magnitude > AimRadiusPx * 1.05f) pos = pos.normalized * (AimRadiusPx * 1.05f);
                }

                Marker m = TakeMarker(dots);
                m.rect.anchoredPosition = pos;
                Show(m, hand);
            }

            private static void SpawnTick(float ms, Color hand)
            {
                float range = exMode ? judgementGoodTimingWindowMs : audicaWholeTimingWindowMs;
                float t = Mathf.Clamp(ms / range, -1.03f, 1.03f);

                Marker m = TakeMarker(ticks);
                m.rect.anchoredPosition = new Vector2(t * BarWidth * 0.5f, 0f);
                Show(m, hand);
            }

            private static Marker TakeMarker(Marker[] pool)
            {
                Marker oldest = pool[0];
                for (int i = 0; i < pool.Length; i++)
                {
                    if (!pool[i].live) return pool[i];
                    if (pool[i].spawn < oldest.spawn) oldest = pool[i];
                }
                oldest.live = false;
                liveMarkers--;
                return oldest;
            }

            private static void Show(Marker m, Color color)
            {
                m.color = color;
                m.spawn = Time.unscaledTime;
                m.live = true;
                liveMarkers++;
                m.image.color = new Color(color.r, color.g, color.b, 1f);
                m.rect.gameObject.SetActive(true);
                m.rect.SetAsLastSibling(); // newest on top
            }

            private static void UpdateMarkers()
            {
                float now = Time.unscaledTime;
                UpdatePool(dots, now);
                UpdatePool(ticks, now);
            }

            private static void UpdatePool(Marker[] pool, float now)
            {
                for (int i = 0; i < pool.Length; i++)
                {
                    Marker m = pool[i];
                    if (!m.live) continue;

                    float age = now - m.spawn;
                    float a = age <= ShotHold ? 1f : 1f - (age - ShotHold) / ShotFade;
                    if (a <= 0f)
                    {
                        m.live = false;
                        liveMarkers--;
                        m.rect.gameObject.SetActive(false);
                        continue;
                    }
                    m.image.color = new Color(m.color.r, m.color.g, m.color.b, a);
                }
            }

            private static void ClearMarkers()
            {
                ClearPool(dots);
                ClearPool(ticks);
                liveMarkers = 0;
            }

            private static void ClearPool(Marker[] pool)
            {
                for (int i = 0; i < pool.Length; i++)
                {
                    Marker m = pool[i];
                    if (m == null) continue;
                    m.live = false;
                    if (m.rect != null) m.rect.gameObject.SetActive(false);
                }
            }

            // ════════════════════════════════════════════════════════════
            //  Song start
            // ════════════════════════════════════════════════════════════

            private static void ResetRun()
            {
                ClearMarkers();
                sustainShotsDrawn.Clear();
                exStreak = 0;
                timingSum = aimSum = 0f;
                timingCount = aimCount = 0;
                statsDirty = true;

                lastScore = -1;
                lastStreak = -1;
                lastPercent = float.NaN;
                lastExStreak = -1;
                lastFc = false;
                lastMisfires = -1;

                bestResolved = !exMode;
                bestPercent = -1f;
                nextBestTry = 0f;

                gameplayStats = null;
                nextStatsSearch = 0f;

                scoreText.text = "";
                streakText.text = "";
                highscoreText.text = "";
                scoreLabel.text = exMode ? "EX SCORE" : "SCORE";
            }

            private static void ApplyModeVisuals()
            {
                aimAudica.gameObject.SetActive(!exMode);
                aimEx.gameObject.SetActive(exMode);
                barAudica.gameObject.SetActive(!exMode);
                barEx.gameObject.SetActive(exMode);

                if (!exMode) return;

                // Judgement colours can change on Options > Colors, so they're applied every song.
                Judgement[] order = { Judgement.Good, Judgement.Great, Judgement.Excellent, Judgement.Fantastic, Judgement.Impeccable };
                for (int i = 0; i < order.Length; i++)
                {
                    Color c = GetJudgementColor(order[i]);
                    if (i < exRings.Count) exRings[i].color = new Color(c.r, c.g, c.b, 1f);
                    if (i < exZones.Count) exZones[i].color = new Color(c.r * 0.8f, c.g * 0.8f, c.b * 0.8f, 0.9f);
                }
            }

            /// <summary>
            /// Authorable Modifiers' OverlaySetter: shows <paramref name="song"/> / <paramref name="mapper"/>
            /// instead of the song's own line (an empty one keeps the song's). Kept until
            /// ClearSongInfoOverride (the modifiers are reset).
            /// </summary>
            public static void SetSongInfoOverride(string song, string mapper)
            {
                if (!string.IsNullOrEmpty(song)) songInfoOverride = song;
                if (!string.IsNullOrEmpty(mapper)) mapperInfoOverride = mapper;
                if (songText != null && !string.IsNullOrEmpty(songInfoOverride)) songText.text = songInfoOverride;
                if (mapperText != null && !string.IsNullOrEmpty(mapperInfoOverride)) mapperText.text = mapperInfoOverride;
            }

            /// <summary>Back to the song's own line, from the next refresh (the next song start).</summary>
            public static void ClearSongInfoOverride()
            {
                songInfoOverride = null;
                mapperInfoOverride = null;
            }

            private static void RefreshSongInfo()
            {
                SongList.SongData data = null;
                try { data = SongDataHolder.I != null ? SongDataHolder.I.songData : null; } catch { }
                if (data == null) data = selectedSongData;

                if (data != null)
                {
                    songText.text = FormattingTags.Replace($"{data.artist} - {data.title}", "");
                    mapperText.text = data.author;
                }
                else
                {
                    songText.text = "";
                    mapperText.text = "";
                }

                if (!string.IsNullOrEmpty(songInfoOverride)) songText.text = songInfoOverride;
                if (!string.IsNullOrEmpty(mapperInfoOverride)) mapperText.text = mapperInfoOverride;

                try
                {
                    KataConfig.Difficulty difficulty = KataConfig.I.GetDifficulty();
                    string hex = ColorUtility.ToHtmlStringRGB(KataConfig.I.GetDifficultyColor(difficulty));
                    difficultyText.text = $"<color=#{hex}>{difficulty}</color>";
                }
                catch { difficultyText.text = ""; }

                try
                {
                    int aa = (int)Math.Round(PlayerPreferences.I.AimAssistAmount.mVal * 100f);
                    aimAssistText.text = aa != 100 ? aa + "% AA" : "";
                }
                catch { aimAssistText.text = ""; }

                modsText.text = GetModText();
            }

            private static string GetModText()
            {
                try
                {
                    GameplayModifiers modifiers = GameplayModifiers.I;
                    if (modifiers == null) return "";
                    var mods = modifiers.GetCurrentModifiers();
                    if (mods == null) return "";

                    var parts = new List<string>();
                    for (int i = 0; i < mods.Length; i++)
                    {
                        if (ModAbbreviations.TryGetValue(mods[i].ToString(), out string abbreviation))
                            parts.Add(abbreviation);
                    }
                    return string.Join(" + ", parts);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ScoreOverlay] modifiers: " + e.Message);
                    return "";
                }
            }

            private static void ApplySettings()
            {
                if (root == null) return;
                float scale = Size / 100f;
                foreach (RectTransform corner in new[] { topLeft, topRight, bottomLeft, bottomRight })
                    corner.localScale = new Vector3(scale, scale, 1f);

                bottomLeft.gameObject.SetActive(ShowScore);
                topRight.gameObject.SetActive(ShowSongInfo);
                topLeft.gameObject.SetActive(ShowModifiers);
                bottomRight.gameObject.SetActive(ShowAimCircle || ShowTimingBar || ShowStatsText);
                aimRoot.gameObject.SetActive(ShowAimCircle);
                barRoot.gameObject.SetActive(ShowTimingBar);
                statsText.gameObject.SetActive(ShowStatsText);

                lastScore = -1; lastStreak = -1; lastPercent = float.NaN; lastExStreak = -1; lastMisfires = -1;
                statsDirty = true;

                if (!Enabled) active = false;
            }

            // ════════════════════════════════════════════════════════════
            //  Building
            // ════════════════════════════════════════════════════════════

            private static void EnsureBuilt()
            {
                if (root != null) return;

                BuildTextures();

                root = new GameObject("ExScoreOverlay");
                root.layer = 5; // UI
                UnityEngine.Object.DontDestroyOnLoad(root);

                Canvas canvas = root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 100;

                CanvasScaler scaler = root.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920f, 1080f);
                scaler.matchWidthOrHeight = 1f;

                canvasGroup = root.AddComponent<CanvasGroup>();
                canvasGroup.alpha = 0f;
                canvasGroup.interactable = false;
                canvasGroup.blocksRaycasts = false;
                alpha = 0f;

                Transform r = root.transform;
                topLeft = Rect("TopLeft", r, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(Margin, -Margin), new Vector2(700f, 120f));
                topRight = Rect("TopRight", r, new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-Margin, -Margin), new Vector2(1000f, 160f));
                bottomLeft = Rect("BottomLeft", r, new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(Margin, Margin), new Vector2(700f, 200f));
                bottomRight = Rect("BottomRight", r, new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(-Margin, Margin), new Vector2(440f, 460f));

                // Top left: aim assist + modifiers
                aimAssistText = Text("AimAssist", topLeft, new Vector2(0f, 1f), new Vector2(0f, 0f), 30f, TextAlignmentOptions.TopLeft);
                modsText = Text("ModText", topLeft, new Vector2(0f, 1f), new Vector2(0f, -40f), 30f, TextAlignmentOptions.TopLeft);

                // Top right: song info
                songText = Text("SongInfo", topRight, new Vector2(1f, 1f), new Vector2(0f, 0f), 38f, TextAlignmentOptions.TopRight);
                mapperText = Text("MapperInfo", topRight, new Vector2(1f, 1f), new Vector2(0f, -48f), 28f, TextAlignmentOptions.TopRight);
                difficultyText = Text("Difficulty", topRight, new Vector2(1f, 1f), new Vector2(0f, -86f), 28f, TextAlignmentOptions.TopRight);

                // Bottom left: score
                highscoreText = Text("Highscore", bottomLeft, new Vector2(0f, 0f), new Vector2(0f, 0f), 28f, TextAlignmentOptions.BottomLeft);
                streakText = Text("ComboText", bottomLeft, new Vector2(0f, 0f), new Vector2(0f, 38f), 34f, TextAlignmentOptions.BottomLeft);
                scoreText = Text("ScoreText", bottomLeft, new Vector2(0f, 0f), new Vector2(0f, 82f), 64f, TextAlignmentOptions.BottomLeft);
                scoreLabel = Text("ScoreLabel", bottomLeft, new Vector2(0f, 0f), new Vector2(0f, 156f), 26f, TextAlignmentOptions.BottomLeft);
                scoreLabel.color = new Color(1f, 1f, 1f, 0.7f);

                // Bottom right: stats text, timing bar, aim circle (bottom to top)
                statsText = Text("Stats", bottomRight, new Vector2(1f, 0f), new Vector2(0f, 0f), 26f, TextAlignmentOptions.BottomRight);

                const float centerX = -220f;
                barRoot = Rect("TimingBar", bottomRight, new Vector2(1f, 0f), new Vector2(0.5f, 0.5f),
                    new Vector2(centerX, 130f), new Vector2(BarWidth, BarHeight));
                BuildTimingBar();

                aimRoot = Rect("AimCircle", bottomRight, new Vector2(1f, 0f), new Vector2(0.5f, 0.5f),
                    new Vector2(centerX, 130f + BarHeight * 0.5f + 30f + AimRadiusPx * 1.1f), new Vector2(AimRadiusPx * 2.2f, AimRadiusPx * 2.2f));
                BuildAimCircle();

                for (int i = 0; i < PoolSize; i++)
                {
                    dots[i] = MakeMarker("Shot" + i, aimDots, dotTexture, new Vector2(DotSize, DotSize));
                    ticks[i] = MakeMarker("Tick" + i, barTicks, tickTexture, new Vector2(TickWidth, BarHeight + 16f));
                }

                ApplySettings();
                root.SetActive(false);
                DebugLog.Log("[ScoreOverlay] built");
            }

            private static void BuildAimCircle()
            {
                // Audica: full target, half-radius line, perfect snap area.
                aimAudica = Rect("Audica", aimRoot, Center, Center, Vector2.zero, Vector2.zero);
                Ring(aimAudica, "Target", discTexture, AimRadiusPx, new Color(0.35f, 0.35f, 0.35f, 0.55f));
                Ring(aimAudica, "Half", smallOutlineTexture, Px(audicaHalfAimRadius), new Color(1f, 1f, 1f, 0.35f));
                Ring(aimAudica, "Perfect", discTexture, Px(audicaPerfectAimRadius), new Color(1f, 0.84f, 0.3f, 0.9f));
                Ring(aimAudica, "Edge", outlineTexture, AimRadiusPx, new Color(1f, 1f, 1f, 0.6f));

                // EX: judgement bands, outermost first.
                aimEx = Rect("Ex", aimRoot, Center, Center, Vector2.zero, Vector2.zero);
                Ring(aimEx, "Backdrop", discTexture, AimRadiusPx, new Color(0f, 0f, 0f, 0.45f));
                float[] radii = { judgementGoodAimRadius, judgementGreatAimRadius, judgementExcellentAimRadius, judgementFantasticAimRadius, judgementImpeccableAimRadius };
                string[] names = { "Good", "Great", "Excellent", "Fantastic", "Impeccable" };
                exRings.Clear();
                for (int i = 0; i < radii.Length; i++)
                {
                    float inner = i + 1 < radii.Length ? radii[i + 1] / radii[i] : 0f;
                    exRings.Add(Ring(aimEx, names[i], BandTexture(inner), Px(radii[i]), Color.white));
                }

                // Crosshair, then shots on top.
                Solid(aimRoot, "CrossH", Vector2.zero, new Vector2(AimRadiusPx * 2f, 1f), new Color(1f, 1f, 1f, 0.25f));
                Solid(aimRoot, "CrossV", Vector2.zero, new Vector2(1f, AimRadiusPx * 2f), new Color(1f, 1f, 1f, 0.25f));
                aimDots = Rect("Shots", aimRoot, Center, Center, Vector2.zero, Vector2.zero);
            }

            private static void BuildTimingBar()
            {
                // Audica: +-100 ms, +-8.5 ms perfect window.
                barAudica = Rect("Audica", barRoot, Center, Center, Vector2.zero, Vector2.zero);
                Solid(barAudica, "Back", Vector2.zero, new Vector2(BarWidth + 8f, BarHeight + 8f), new Color(0f, 0f, 0f, 0.55f));
                Solid(barAudica, "Window", Vector2.zero, new Vector2(BarWidth, BarHeight), new Color(0.35f, 0.35f, 0.35f, 0.9f));
                Solid(barAudica, "Perfect", Vector2.zero,
                    new Vector2(BarWidth * audicaPerfectTimingWindowMs / audicaWholeTimingWindowMs, BarHeight), new Color(1f, 0.84f, 0.3f, 0.95f));

                // EX: judgement zones mirrored around 0 (early left, late right), outermost first.
                barEx = Rect("Ex", barRoot, Center, Center, Vector2.zero, Vector2.zero);
                Solid(barEx, "Back", Vector2.zero, new Vector2(BarWidth + 8f, BarHeight + 8f), new Color(0f, 0f, 0f, 0.55f));
                float[] windows = { judgementGoodTimingWindowMs, judgementGreatTimingWindowMs, judgementExcellentTimingWindowMs, judgementFantasticTimingWindowMs, judgementImpeccableTimingWindowMs };
                string[] names = { "Good", "Great", "Excellent", "Fantastic", "Impeccable" };
                exZones.Clear();
                for (int i = 0; i < windows.Length; i++)
                {
                    float w = BarWidth * windows[i] / judgementGoodTimingWindowMs;
                    exZones.Add(Solid(barEx, names[i], Vector2.zero, new Vector2(w, BarHeight), Color.white));
                }

                Solid(barRoot, "Center", Vector2.zero, new Vector2(2f, BarHeight + 8f), new Color(1f, 1f, 1f, 0.9f));
                Text("Early", barRoot, new Vector2(0f, 0.5f), new Vector2(0f, -BarHeight - 4f), 18f, TextAlignmentOptions.TopLeft).text = "early";
                Text("Late", barRoot, new Vector2(1f, 0.5f), new Vector2(0f, -BarHeight - 4f), 18f, TextAlignmentOptions.TopRight).text = "late";
                barTicks = Rect("Ticks", barRoot, Center, Center, Vector2.zero, Vector2.zero);
            }

            private static float Px(float targetUnits) => targetUnits * AimRadiusPx / TargetFullRadius;

            private static readonly Vector2 Center = new Vector2(0.5f, 0.5f);

            private static Marker MakeMarker(string name, RectTransform parent, Texture2D texture, Vector2 size)
            {
                RectTransform rt = Rect(name, parent, Center, Center, Vector2.zero, size);
                RawImage img = rt.gameObject.AddComponent<RawImage>();
                img.texture = texture;
                img.raycastTarget = false;
                rt.gameObject.SetActive(false);
                return new Marker { rect = rt, image = img };
            }

            private static RectTransform Rect(string name, Transform parent, Vector2 anchor, Vector2 pivot, Vector2 position, Vector2 size)
            {
                GameObject go = new GameObject(name);
                go.layer = 5;
                RectTransform rt = go.AddComponent<RectTransform>();
                rt.SetParent(parent, false);
                rt.anchorMin = anchor;
                rt.anchorMax = anchor;
                rt.pivot = pivot;
                rt.anchoredPosition = position;
                rt.sizeDelta = size;
                return rt;
            }

            private static RawImage Ring(RectTransform parent, string name, Texture2D texture, float radiusPx, Color color)
            {
                RectTransform rt = Rect(name, parent, Center, Center, Vector2.zero, new Vector2(radiusPx * 2f, radiusPx * 2f));
                RawImage img = rt.gameObject.AddComponent<RawImage>();
                img.texture = texture;
                img.color = color;
                img.raycastTarget = false;
                return img;
            }

            private static Image Solid(RectTransform parent, string name, Vector2 position, Vector2 size, Color color)
            {
                RectTransform rt = Rect(name, parent, Center, Center, position, size);
                Image img = rt.gameObject.AddComponent<Image>();
                img.color = color;
                img.raycastTarget = false;
                return img;
            }

            private static TextMeshProUGUI Text(string name, RectTransform parent, Vector2 anchor, Vector2 position, float size, TextAlignmentOptions alignment)
            {
                Vector2 pivot = new Vector2(
                    alignment == TextAlignmentOptions.TopRight || alignment == TextAlignmentOptions.BottomRight ? 1f : 0f,
                    alignment == TextAlignmentOptions.TopLeft || alignment == TextAlignmentOptions.TopRight ? 1f : 0f);
                RectTransform rt = Rect(name, parent, anchor, pivot, position, new Vector2(1000f, size * 1.3f));

                TextMeshProUGUI tmp = rt.gameObject.AddComponent<TextMeshProUGUI>();
                if (LobbyPanel.TryGetGameFont(out TMP_FontAsset font, out _) && font != null) tmp.font = font;
                tmp.fontSize = size;
                tmp.alignment = alignment;
                tmp.enableWordWrapping = false;
                tmp.overflowMode = TextOverflowModes.Overflow;
                tmp.richText = true;
                tmp.raycastTarget = false;
                tmp.color = Color.white;
                tmp.outlineWidth = 0.2f;
                tmp.outlineColor = new Color32(0, 0, 0, 255);
                tmp.text = "";
                return tmp;
            }

            // ── Procedural textures (white, tinted per image) ───────────

            private static void BuildTextures()
            {
                if (discTexture != null) return;
                discTexture = MakeBand(256, 0f, 1f, 0f);
                outlineTexture = MakeBand(256, 0.975f, 1f, 0f);      // ~2.5 px at full radius
                smallOutlineTexture = MakeBand(256, 0.88f, 1f, 0f);  // ~2.5 px on the small half-radius ring
                dotTexture = MakeDot(64);
                tickTexture = MakeTick();
            }

            /// <summary>Band texture for a judgement ring: translucent fill, solid outer edge.</summary>
            private static Texture2D BandTexture(float innerRatio)
            {
                if (!bandTextures.TryGetValue(innerRatio, out Texture2D tex) || tex == null)
                {
                    tex = MakeBand(256, innerRatio, 0.55f, 2.5f);
                    bandTextures[innerRatio] = tex;
                }
                return tex;
            }

            private static Texture2D MakeBand(int size, float innerRatio, float interiorAlpha, float edgePx)
            {
                var px = new Color[size * size];
                float r = size * 0.5f;
                float inner = innerRatio * r;
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float dx = x + 0.5f - r, dy = y + 0.5f - r;
                        float d = Mathf.Sqrt(dx * dx + dy * dy);
                        float cover = Mathf.Clamp01(r - d) * (innerRatio > 0f ? Mathf.Clamp01(d - inner) : 1f);
                        float a = d >= r - edgePx ? 1f : interiorAlpha;
                        px[y * size + x] = new Color(1f, 1f, 1f, cover * a);
                    }
                }
                return Finish(new Texture2D(size, size, TextureFormat.RGBA32, false), px);
            }

            /// <summary>White dot with a dark outline, so a hand colour reads on any ring colour.</summary>
            private static Texture2D MakeDot(int size)
            {
                var px = new Color[size * size];
                float r = size * 0.5f;
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        float dx = x + 0.5f - r, dy = y + 0.5f - r;
                        float d = Mathf.Sqrt(dx * dx + dy * dy);
                        float cover = Mathf.Clamp01(r - d);
                        float shade = d > r * 0.68f ? 0f : 1f;
                        px[y * size + x] = new Color(shade, shade, shade, cover);
                    }
                }
                return Finish(new Texture2D(size, size, TextureFormat.RGBA32, false), px);
            }

            private static Texture2D MakeTick()
            {
                const int w = 8, h = 32;
                var px = new Color[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        bool border = x < 2 || x >= w - 2 || y < 2 || y >= h - 2;
                        float shade = border ? 0f : 1f;
                        px[y * w + x] = new Color(shade, shade, shade, 1f);
                    }
                return Finish(new Texture2D(w, h, TextureFormat.RGBA32, false), px);
            }

            private static Texture2D Finish(Texture2D tex, Color[] px)
            {
                tex.SetPixels(px);
                tex.wrapMode = TextureWrapMode.Clamp;
                tex.filterMode = FilterMode.Bilinear;
                tex.Apply(false, true);
                tex.hideFlags |= HideFlags.DontUnloadUnusedAsset;
                return tex;
            }
        }
    }
}