using MelonLoader;
using System.Collections;
using System.Collections.Generic;
using UnhollowerBaseLib;
using UnityEngine;
using static SongCues;

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        public static string spriteDebug =
                            "<sprite=\"EmojiOne\" index=0> 0: Smiling face with smiling eyes\n" +
                            "<sprite=\"EmojiOne\" index=1> 1: 1f60b\n" +
                            "<sprite=\"EmojiOne\" index=2> 2: 1f60d\n" +
                            "<sprite=\"EmojiOne\" index=3> 3: 1f60e\n" +
                            "<sprite=\"EmojiOne\" index=4> 4: Grinning face\n" +
                            "<sprite=\"EmojiOne\" index=5> 5: 1f601\n" +
                            "<sprite=\"EmojiOne\" index=6> 6: Face with tears of joy\n" +
                            "<sprite=\"EmojiOne\" index=7> 7: 1f603\n" +
                            "<sprite=\"EmojiOne\" index=8> 8: 1f604\n" +
                            "<sprite=\"EmojiOne\" index=9> 9: 1f605\n" +
                            "<sprite=\"EmojiOne\" index=10> 10: 1f606\n" +
                            "<sprite=\"EmojiOne\" index=11> 11: 1f609\n" +
                            "<sprite=\"EmojiOne\" index=12> 12: 1f618\n" +
                            "<sprite=\"EmojiOne\" index=13> 13: 1f923\n" +
                            "<sprite=\"EmojiOne\" index=14> 14: 263a\n" +
                            "<sprite=\"EmojiOne\" index=15> 15: 2639\n" +
                            "<sprite=\"icons\" index=0> 0: icons_0\n" +
                            "<sprite=\"icons\" index=1> 1: icons_1";

        public static string targetIconDebug =
                            "<sprite=\"TargetIcons\" name=\"standard\"> standard\n" +
                            "<sprite=\"TargetIcons\" name=\"horizontal\"> horizontal\n" +
                            "<sprite=\"TargetIcons\" name=\"chain\"> chain\n" +
                            "<sprite=\"TargetIcons\" name=\"chainstart\"> chainstart\n" +
                            "<sprite=\"TargetIcons\" name=\"hold\"> hold\n" +
                            "<sprite=\"TargetIcons\" name=\"melee\"> melee\n" +
                            "<sprite=\"TargetIcons\" name=\"mine\"> mine";

        public static void ResetExScore()
        {
            difficultyUISetup = false;
            songListUISetup = false;
            launchPanelUISetup = false;
            favoriteButtonSetup = false;
            GameplayStatsUpdateDisplayPatch._hasRun = false;
            SetApiSubmitStatus(ApiSubmitStatus.NotSubmitted, "", Color.white);
            apiStatusLabel = null;
            processedCuesIndexes.Clear();
            AutoRestart.Reset();
            exCues.Clear();
            liveExMissCount = 0; // gun FC ring (Hooks.cs) comes back for the new run
            runSaved = false;
            currentRunFailed = false;
            pauseCount = 0;
            currentRunId = System.Guid.NewGuid().ToString();
            exScore = 0;
            judgementScore = 0;
            currentMaxPossibleExScore = 0;
            currentMaxPossibleJudgementScore = 0;
            totalMaxPossibleJudgementScore = -1f; // whole-chart max, recomputed lazily for a failed run (Judgement.cs)
            DestroyIntensityGraph();
            DestroyIntensityGraph();
            DestroyHeatmap();
        }

        public static int GetPercentFromRaw(float rawScore)
        {
            return (int)(rawScore * 100);
        }

        /// <summary>
        /// Timing offset in ms (positive = late) EX uses for a cue. With Precise Shot Timing on
        /// (PreciseTiming.cs), this is the sub-frame estimate when one exists; otherwise it is
        /// native's frame-based value from successTick.
        /// </summary>
        public static float GetTimingMsFromCue(Cue cue)
        {
            if (PreciseTiming.TryGetTimingMs(cue, out float preciseMs)) return preciseMs;
            return GetNativeTimingMsFromCue(cue);
        }

        /// <summary>Native's frame-based timing offset in ms, from cue.successTick.</summary>
        public static float GetNativeTimingMsFromCue(Cue cue)
        {
            float startTick;
            float endTick;
            float tickSpan;

            if (cue.tick < cue.successTick)
            {
                startTick = cue.tick;
                endTick = cue.successTick;
                tickSpan = AudioDriver.TickSpanToMs(selectedSongData, startTick, endTick);
            }
            else if (cue.tick > cue.successTick)
            {
                startTick = cue.successTick;
                endTick = cue.tick;
                tickSpan = -AudioDriver.TickSpanToMs(selectedSongData, startTick, endTick);
            }
            else
            {
                tickSpan = 0;
            }

            return tickSpan;
        }

        public static List<Cue> GetChainFromLastNode(Cue lastNode)
        {
            List<Cue> chain = new List<Cue>();
            Cue current = lastNode;

            while (current != null)
            {
                chain.Add(current);
                current = current.chainPrevious;
            }

            chain.Reverse();
            return chain;
        }

        public static TargetHitPos GetTargetHitPos(Vector3 contactPos, Quaternion contactRotation, Vector3 intersectionPoint)
        {
            Vector3 localPoint = intersectionPoint - contactPos;

            // Confirmed against native GameplayStats.ReportTargetHit via matched tick+hand logging:
            // native's X is the mirror of a naive right-axis dot product, and its values are already
            // normalized to target-radius units (dividing by judgementGoodAimRadius reproduces it).
            return new TargetHitPos
            {
                x = -Vector3.Dot(localPoint, contactRotation * Vector3.right) / judgementGoodAimRadius,
                y = Vector3.Dot(localPoint, contactRotation * Vector3.up) / judgementGoodAimRadius
            };
        }

        public static float GetChainAverageFromLastNodeCue(SongCues.Cue cue)
        {
            List<Cue> fullChain = GetChainFromLastNode(cue);

            float total = 0;
            int count = 0;

            // Only the traced nodes count: the walk back from the last node also reaches the
            // ChainStart, whose aim is the head shot's own aim (already judged as a shot) and must
            // not be part of the tracing average. Filtered on "not the ChainStart" rather than "is a
            // Chain", since a chain sustain tail is a Hold once hit and its aim still counts.
            // RunDataRecalculator.BuildChainAverages rebuilds the same value from saved run data —
            // KEEP IN SYNC.
            foreach (Cue chainCue in fullChain)
            {
                if (chainCue.behavior == Target.TargetBehavior.ChainStart) continue;

                total += chainCue.aim;
                count++;
            }

            if (count == 0) return 0f;

            return total / count;
        }

        private static string Colorize(string text, Color color)
        {
            string hex = ColorUtility.ToHtmlStringRGB(color);
            return $"<color=#{hex}>{text}</color>";
        }

        public static string GetTempoString(Il2CppReferenceArray<SongList.SongData.TempoChange> tempos)
        {
            float min = float.MaxValue;
            float max = float.MinValue;

            for (int i = 0; i < tempos.Count; i++)
            {
                float bpm = tempos[i].tempo;
                if (bpm < min) min = bpm;
                if (bpm > max) max = bpm;
            }

            int minBpm = Mathf.RoundToInt(min);
            int maxBpm = Mathf.RoundToInt(max);

            if (minBpm == maxBpm)
                return $"{minBpm}";

            return $"{minBpm} - {maxBpm}";
        }

        /// <summary>
        /// Waits until SongList.I.mPendingDLCEntitlementChecks is empty (or a frame cap is hit),
        /// so callers reading song.songID afterward see it in its final, correct state.
        ///
        /// ProcessSingleSong dynamically renames any official/DLC song whose checksum isn't in
        /// songIDHashes (e.g. "badguy" -> "badguy_f85339c4..."), since real DLC ownership is verified
        /// via platform entitlement, not a static checksum list. SongList.Update() (native), running
        /// every frame, watches mPendingDLCEntitlementChecks and — the moment
        /// PlatformChooser.CheckDLCEntitlement confirms real ownership — writes the song's songID
        /// back to its original clean value (confirmed via Ghidra decompile). This is genuine vanilla
        /// behavior, not a bug: it just needs at least one SongList.Update() call to have run after
        /// the scan queues these checks, before anything reads songID depending on it being final.
        /// </summary>
        public static IEnumerator WaitForDLCEntitlementResolution(int maxFrames = 30)
        {
            for (int i = 0; i < maxFrames; i++)
            {
                if (SongList.I == null || SongList.I.mPendingDLCEntitlementChecks == null ||
                    SongList.I.mPendingDLCEntitlementChecks.Count == 0)
                    yield break;

                yield return null;
            }

            DebugLog.Log($"[ExScoring] WaitForDLCEntitlementResolution: gave up after {maxFrames} frames, " +
                             $"{SongList.I.mPendingDLCEntitlementChecks.Count} still pending.");
        }

        public static void FixMappers()
        {
            for (int i = 0; i < SongList.I.songs.Count; i++)
            {
                switch (SongList.I.songs[i].songID)
                {
                    case "destiny":
                    case "adrenaline":
                    case "collider":
                    case "golddust":
                    case "hr8938cephei":
                    case "ifeellove":
                    case "iwantu":
                    case "lazerface":
                    case "popstars":
                    case "perfectexceeder":
                    case "predator":
                    case "resistance":
                    case "smoke":
                    case "splinter":
                    case "synthesized":
                    case "thespace":
                    case "titanium_cazzette":
                    case "reedsofmitatrush":
                    case "destiny_full":
                    case "popstars_full":
                        SongList.I.songs[i].author = "HMXJeff";
                        break;
                    case "addictedtoamemory":
                    case "breakforme":
                    case "channel42":
                    case "everyday":
                    case "gametime":
                    case "highwaytooblivion_short":
                    case "overtime":
                    case "tothestars":
                    case "addictedtoamemory_full":
                    case "highwaytooblivion_full":
                    case "avalanche":
                    case "badguy":
                    case "believer":
                    case "betternow":
                    case "cantfeelmyface":
                    case "centuries":
                    case "countingstars":
                    case "dontletmedown":
                    case "exitwounds":
                    case "gdfr":
                    case "girlsbedancing":
                    case "intoyou":
                    case "juice":
                    case "longrun":
                    case "methanebreather":
                    case "moveslikejagger":
                    case "newrules":
                    case "sorryforpartyrocking":
                    case "starships":
                    case "stook":
                    case "thegreatest":
                    case "themiddle":
                    case "themotherweshare":
                    case "urprey":
                    case "weallbecome":
                    case "youngblood":
                    case "allstars":
                    case "howweknow":
                    case "preexistingcondition":
                        SongList.I.songs[i].author = "HMXRick";
                        break;
                    case "boomboom":
                    case "raiseyourweapon_noisia":
                    case "timeforcrime":
                        SongList.I.songs[i].author = "HMXJeff & HMXRick";
                        break;
                    case "eyeforaneye":
                    case "goatpolyphia":
                    case "illmerica":
                    case "funkycomputer":
                        SongList.I.songs[i].author = "Simon";
                        break;
                    case "loyal":
                        SongList.I.songs[i].author = "Simon & HMXRick";
                        break;
                    case "highhopes":
                    case "goodbyedearsorrows_ab42b2e6b0934471474875729b4f9934":
                    case "shatterme_30eb4181110577459bc89b8650d3386a":
                        SongList.I.songs[i].author = "aggrogahu";
                        break;
                    case "bigppwoo_0966cf748cb5f637e3b0f00feeda9d9a":
                        SongList.I.songs[i].author = "Sleepyhead";
                        break;
                    case "children-of-a-miracle_bc34b4da4eea98a2a2e7c28d378738e6":
                    case "get-jinxed_bd9d8a475804d6e2086fc3d2090ea9fb":
                    case "no-worries_b48e9121c4f412e2da920212ff375a45":
                        SongList.I.songs[i].author = "Fredrix";
                        break;
                    case "LegendsNeverDie_96f3da6e3455fc7b74535f4ad3171955":
                        SongList.I.songs[i].author = "CircuitLord";
                        break;
                    case "Camellia_The_King_of_Lions_f39276e8867fbfd9c0d9c1e99dc03052":
                        SongList.I.songs[i].author = "CriminalCannoli";
                        break;
                    case "weaponizedcelldwellershark_a0508d763c057c198291149233c4d150":
                        SongList.I.songs[i].author = "whattheshark";
                        break;
                    case "ainideaikoiwatsudzukuoctober_d674ca136c43e57ef82a92cb8f80da87":
                    case "sadmachine_a49b6978f4ab867057f8bb22bcf53580":
                        SongList.I.songs[i].author = "october";
                        break;
                    case "deviltrigger_728ff099c5d7d1f2ad0f724fb53b9b43":
                    case "onceagain_ProtoPip_0e8bb6d431dd2fdabb62a4d988c263eb":
                        SongList.I.songs[i].author = "ProtoPip";
                        break;
                }
            }
        }
    }
}