using System;
using System.Collections.Generic;
using System.Text;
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
    /// each cue only (after the processedCuesIndexes check). Hits come from TargetHitWatcher
    /// (OnTargetHit): Target.OnHit must not be patched (2026-12-01, wrong-gun hits).
    ///
    /// Recording (2026-12-01): events are kept as plain values in one list per run and only turned
    /// into text when an anomaly is reported. They used to be formatted strings, five or so per
    /// cue, kept for the whole run: on dense chain maps that was thousands of strings a minute,
    /// a steady source of Mono collections, and a live heap that grew through the song
    /// (claude/Chain-Lag-Findings.md). What a report prints is unchanged.
    /// </summary>
    internal static class HoldDiagnostics
    {
        private const string Tag = "[CueDiag] ";

        // A real hit is inside native's slop window, far below this.
        private const float ImplausibleTimingMs = 1000f;

        private const int MaxEventsPerCue = 32;
        private const int MaxTimelineEvents = 32;

        private enum Kind : byte { Spawn, Hit, Failure, Complete, Destroy, Scored }

        /// <summary>One recorded event: no references, so the list holding them is never scanned by the GC.</summary>
        private struct Event
        {
            public int cueIndex;
            public Kind kind;

            // When.
            public int frame;
            public float realtime;
            public float audioTick, scoringTick;
            public bool ticksKnown;

            // The cue (CueState).
            public bool hasCue;
            public long cuePtr;
            public bool success, passed, spawned;
            public float successTick, sustainPercent, aim;
            public long cueTargetPtr;
            public byte cueTarget; // 0 none, 1 alive, 2 destroyed

            // The target (TargetState), for spawn / hit / complete / destroy.
            public bool hasTarget;
            public long targetPtr;
            public bool sustaining, sustainFailed, isCueTarget;

            // Extras.
            public int spawnNumber;
            public long firstCuePtr;     // spawn: another Cue object than the first spawn's, else 0
            public int gunHand;          // hit: -1 = unknown
            public bool pass, failedDodge;
        }

        private struct CueInfo
        {
            public int eventCount;
            public int droppedEvents;
            public int spawnCount;
            public long firstCuePtr;
        }

        private static readonly List<Event> events = new List<Event>(4096);
        private static readonly Dictionary<int, CueInfo> cueInfo = new Dictionary<int, CueInfo>();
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
                // A shot is scored inside OnHit, before the watcher's end-of-frame scan: record the hit first.
                Target hitTarget = cue.target;
                if ((object)hitTarget != null) TargetHitWatcher.Check(hitTarget);
                Event ev = NewEvent(cue, Kind.Scored);
                Record(ev);

                List<string> reasons = null;

                if (!ev.success)
                    Add(ref reasons, "cue.success is false");

                if (ev.successTick <= 0f)
                    Add(ref reasons, $"successTick is {ev.successTick:0.##} (OnHit always writes the scoring tick)");

                float nativeMs = ExScoring.GetNativeTimingMsFromCue(cue);
                if (Math.Abs(nativeMs) > ImplausibleTimingMs)
                    Add(ref reasons, $"native timing {nativeMs:0.##} ms (impossible for a hit)");

                if (ev.cueTarget == 0)
                {
                    Add(ref reasons, "cue.target is not set");
                }
                else if (ev.cueTarget == 2)
                {
                    Add(ref reasons, $"cue.target {Ptr(ev.cueTargetPtr)} is destroyed");
                }
                else
                {
                    Target target = cue.target;
                    SongCues.Cue targetCue = target.mCue;
                    if ((object)targetCue == null || targetCue.Pointer != cue.Pointer)
                        Add(ref reasons, $"cue.target {Ptr(ev.cueTargetPtr)} belongs to another cue ({DescribeCue(targetCue)})");
                }

                // A broken Hold is recorded as a miss by OnFailure first (processedCuesIndexes),
                // so a Hold that gets here was completed and should be at 1.
                if (cue.behavior == Target.TargetBehavior.Hold && ev.sustainPercent < 1f)
                    Add(ref reasons, $"Hold scored with sustainPercent {ev.sustainPercent:0.###} (not finished)");

                if (cueInfo.TryGetValue(cue.index, out CueInfo info) && info.spawnCount != 1)
                    Add(ref reasons, $"spawned {info.spawnCount} time(s) this run");

                if (reasons != null) Report(cue, "scored", reasons);
            }
            catch (Exception e)
            {
                LogErrorOnce(e);
            }
        }

        /// <summary>
        /// From TargetHitWatcher: a target was hit (its cue turned to success this frame). This
        /// was a Target.OnHit postfix, which let the wrong gun hit targets again (any patch on
        /// OnHit does, ChainSustain.cs), so it is detected from cue.success instead. Recorded at
        /// the end of the hit's frame (or just before the target's completion or destroy).
        /// </summary>
        public static void OnTargetHit(Target target, SongCues.Cue cue, Gun gun)
        {
            if ((object)target == null || cue == null) return;
            try
            {
                EnsureRun();
                Event ev = NewEvent(cue, Kind.Hit);
                AddTarget(ref ev, target);
                ev.gunHand = gun != null ? (int)gun.hand : -1;
                Record(ev);
            }
            catch (Exception e)
            {
                LogErrorOnce(e);
            }
        }

        private static void Add(ref List<string> list, string s)
        {
            if (list == null) list = new List<string>();
            list.Add(s);
        }

        // ── Recording ──

        private static void EnsureRun()
        {
            if (historyRunId == ExScoring.currentRunId) return;
            historyRunId = ExScoring.currentRunId;
            events.Clear();
            cueInfo.Clear();
            timeline.Clear();
            reported.Clear();
            anomalyIndexes.Clear();
        }

        /// <summary>An event with the time and the cue's state filled in (CueState).</summary>
        private static Event NewEvent(SongCues.Cue c, Kind kind)
        {
            var ev = new Event
            {
                cueIndex = c.index,
                kind = kind,
                frame = Time.frameCount,
                realtime = Time.realtimeSinceStartup,
                gunHand = -1
            };

            try
            {
                AudioDriver a = AudioDriver.I;
                if (a != null)
                {
                    ev.audioTick = a.GetTick(AudioDriver.TickContext.Audio);
                    ev.scoringTick = a.GetTick(AudioDriver.TickContext.Scoring);
                    ev.ticksKnown = true;
                }
            }
            catch
            {
                // printed as "?"
            }

            ev.hasCue = true;
            ev.cuePtr = c.Pointer.ToInt64();
            ev.success = c.success;
            ev.passed = c.passed;
            ev.spawned = c.spawned;
            ev.successTick = c.successTick;
            ev.sustainPercent = c.sustainPercent;
            ev.aim = c.aim;

            Target t = c.target;
            if ((object)t == null) ev.cueTarget = 0;
            else
            {
                ev.cueTargetPtr = t.Pointer.ToInt64();
                ev.cueTarget = t == null ? (byte)2 : (byte)1;
            }
            return ev;
        }

        /// <summary>Fills in TargetState.</summary>
        private static void AddTarget(ref Event ev, Target t)
        {
            ev.hasTarget = true;
            ev.targetPtr = t.Pointer.ToInt64();
            ev.sustaining = t.mIsSustaining;
            ev.sustainFailed = t.mSustainFailed;
            ev.isCueTarget = ev.cueTarget != 0 && ev.cueTargetPtr == ev.targetPtr;
        }

        private static void Record(Event ev)
        {
            cueInfo.TryGetValue(ev.cueIndex, out CueInfo info);
            if (info.eventCount >= MaxEventsPerCue)
            {
                info.droppedEvents++;
                cueInfo[ev.cueIndex] = info;
                return;
            }
            info.eventCount++;
            cueInfo[ev.cueIndex] = info;
            events.Add(ev);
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

            if (cueInfo.TryGetValue(cue.index, out CueInfo info) && info.eventCount > 0)
            {
                MelonLogger.LogError(Tag + $"  history of cue index {cue.index} ({info.eventCount} event(s)" +
                                     (info.droppedEvents > 0 ? $", {info.droppedEvents} more not kept" : "") + "):");
                foreach (Event ev in events)
                    if (ev.cueIndex == cue.index) MelonLogger.LogError(Tag + "    " + Format(ev));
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

        // ── Formatting (only when reporting) ──

        /// <summary>The same text the old string-recording version stored.</summary>
        private static string Format(Event ev)
        {
            var sb = new StringBuilder();
            sb.Append(When(ev.frame, ev.realtime, ev.ticksKnown, ev.audioTick, ev.scoringTick)).Append(' ');
            switch (ev.kind)
            {
                case Kind.Spawn:
                    sb.Append($"SPAWN #{ev.spawnNumber} ").Append(TargetState(ev)).Append(" | ").Append(CueState(ev));
                    if (ev.firstCuePtr != 0) sb.Append($" | DIFFERENT Cue object than the first spawn ({Ptr(ev.firstCuePtr)})");
                    break;
                case Kind.Hit:
                    sb.Append($"HIT by {GunHandName(ev.gunHand)} gun, ").Append(TargetState(ev)).Append(" | ").Append(CueState(ev));
                    break;
                case Kind.Failure:
                    sb.Append($"FAILURE pass={ev.pass} failedDodge={ev.failedDodge} | ").Append(CueState(ev));
                    break;
                case Kind.Complete:
                    sb.Append("COMPLETE ").Append(TargetState(ev)).Append(" | ").Append(CueState(ev));
                    break;
                case Kind.Destroy:
                    sb.Append("DESTROY ").Append(TargetState(ev));
                    break;
                case Kind.Scored:
                    sb.Append("SCORED ").Append(CueState(ev));
                    break;
            }
            return sb.ToString();
        }

        private static string GunHandName(int hand) =>
            hand < 0 ? "?" : ((Target.TargetHandType)hand).ToString();

        private static string When(int frame, float realtime, bool ticksKnown, float audio, float scoring)
        {
            string a = ticksKnown ? audio.ToString("0.##") : "?";
            string s = ticksKnown ? scoring.ToString("0.##") : "?";
            return $"[frame {frame}, {realtime:0.000}s, audioTick {a}, scoringTick {s}]";
        }

        private static string Now()
        {
            float audio = 0f, scoring = 0f;
            bool known = false;
            try
            {
                AudioDriver a = AudioDriver.I;
                if (a != null)
                {
                    audio = a.GetTick(AudioDriver.TickContext.Audio);
                    scoring = a.GetTick(AudioDriver.TickContext.Scoring);
                    known = true;
                }
            }
            catch
            {
                // leave "?"
            }
            return When(Time.frameCount, Time.realtimeSinceStartup, known, audio, scoring);
        }

        private static string Ptr(IntPtr p) => Ptr(p.ToInt64());
        private static string Ptr(long p) => "0x" + p.ToString("X");

        private static string DescribeCue(SongCues.Cue c)
        {
            if ((object)c == null) return "no cue";
            return $"cue {Ptr(c.Pointer)} index {c.index} tick {c.tick}";
        }

        private static string DescribeCueTarget(Event ev)
        {
            if (ev.cueTarget == 0) return "none";
            return ev.cueTarget == 2 ? Ptr(ev.cueTargetPtr) + " (destroyed)" : Ptr(ev.cueTargetPtr);
        }

        private static string CueState(Event ev)
        {
            return $"cue {Ptr(ev.cuePtr)}: success={ev.success} passed={ev.passed} spawned={ev.spawned} " +
                   $"successTick={ev.successTick:0.##} sustainPercent={ev.sustainPercent:0.###} " +
                   $"aim={ev.aim:0.###} target={DescribeCueTarget(ev)}";
        }

        private static string TargetState(Event ev)
        {
            return $"target {Ptr(ev.targetPtr)}: sustaining={ev.sustaining} sustainFailed={ev.sustainFailed} " +
                   $"isCueTarget={ev.isCueTarget}";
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

        // ── Patches (all observe only; none on Target.OnHit or Gun.Fire, see OnTargetHit) ──

        [HarmonyPatch(typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) })]
        private static class TargetInitFromSpawnerDiag
        {
            private static void Postfix(Target __instance, SongCues.Cue cue)
            {
                if (__instance == null || cue == null) return;
                try
                {
                    EnsureRun();
                    cueInfo.TryGetValue(cue.index, out CueInfo info);
                    info.spawnCount++;
                    long cuePtr = cue.Pointer.ToInt64();
                    bool otherCueObject = info.firstCuePtr != 0 && info.firstCuePtr != cuePtr;
                    if (info.firstCuePtr == 0) info.firstCuePtr = cuePtr;
                    cueInfo[cue.index] = info;

                    Event ev = NewEvent(cue, Kind.Spawn);
                    AddTarget(ref ev, __instance);
                    ev.spawnNumber = info.spawnCount;
                    if (otherCueObject) ev.firstCuePtr = info.firstCuePtr;
                    Record(ev);

                    if (info.spawnCount > 1)
                    {
                        var reasons = new List<string> { $"cue index {cue.index} spawned {info.spawnCount} times this run" };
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

        [HarmonyPatch(typeof(ScoreKeeper), "OnFailure", new Type[] { typeof(SongCues.Cue), typeof(bool), typeof(bool) })]
        private static class ScoreKeeperOnFailureDiag
        {
            private static void Prefix(SongCues.Cue cue, bool pass, bool failedDodge)
            {
                if (cue == null) return;
                try
                {
                    EnsureRun();
                    Event ev = NewEvent(cue, Kind.Failure);
                    ev.pass = pass;
                    ev.failedDodge = failedDodge;
                    Record(ev);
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
                    TargetHitWatcher.Check(__instance); // its hit goes first
                    SongCues.Cue cue = __instance.mCue;
                    if (cue == null) return;
                    EnsureRun();
                    Event ev = NewEvent(cue, Kind.Complete);
                    AddTarget(ref ev, __instance);
                    Record(ev);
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
                    if (historyRunId != ExScoring.currentRunId) return; // scene teardown after the run
                    TargetHitWatcher.Check(__instance); // its hit goes first
                    SongCues.Cue cue = __instance.mCue;
                    if (cue == null) return;
                    Event ev = NewEvent(cue, Kind.Destroy);
                    AddTarget(ref ev, __instance);
                    Record(ev);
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