using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// TEMPORARY diagnostics for lag on songs with dense chains. Self-contained: delete this file
    /// (and its csproj line) to remove it — nothing else in the mod references it.
    ///
    /// One session per song: it starts on the first Target.Update while the menu state is Launched
    /// and ends when the state leaves Launched (song end, restart, quit). Sessions shorter than
    /// MinSessionSeconds write nothing. At the end a single [ChainPerf] block is written with
    /// MelonLogger.Log, so it appears even with debug logs off.
    ///
    /// Every frame it records:
    ///  - frame time;
    ///  - live targets (Target.Update calls) and live chain nodes among them (behavior Chain,
    ///    recorded at InitFromSpawner);
    ///  - time in the game's own code vs time in the mod's patches, for Target.Update,
    ///    Target.UpdateChainLineAnim and ScoreData.GetScoreForCue. Each method gets an "outer"
    ///    timer (runs before every other prefix and after every other postfix) and an "inner"
    ///    timer (runs after every other prefix and before every other postfix). Inner = native
    ///    body, outer − inner = the mod's patches on that method. Mod time spent inside the native
    ///    body of Target.Update (the UpdateChainLineAnim postfix, a GetScoreForCue postfix on a
    ///    chain node hit) is taken out of Target.Update's native time;
    ///  - garbage collections: Mono (GC.CollectionCount) and the game's IL2CPP heap (a drop in
    ///    il2cpp_gc_get_used_size), plus how much each heap grew.
    ///
    /// Not measured directly: the cost of the Harmony trampoline itself (wrapping the native
    /// pointers in managed objects before the first prefix runs). It shows up as Mono allocations
    /// and collections instead. The probe's own patches add a little to the mod's time.
    /// </summary>
    internal static class ChainPerf
    {
        private const string Tag = "[ChainPerf] ";
        private const float MinSessionSeconds = 5f;
        private const int WorstFrameLines = 20;
        private const long Il2CppCollectDropBytes = 256 * 1024;

        // Higher priority prefixes run first; higher priority postfixes run first. Harmony's own
        // range is Priority.Last (0) to Priority.First (800), so 900 and -1 sit outside every
        // other patch in the mod.
        private const int OuterPrefixPriority = 900;
        private const int OuterPostfixPriority = -1;
        private const int InnerPrefixPriority = -1;
        private const int InnerPostfixPriority = 900;

        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        private struct FrameSample
        {
            public float time;          // seconds since session start
            public float ms;            // frame time
            public int targets;         // Target.Update calls this frame
            public int chainNodes;      // ... of which on chain nodes
            public float tuPatchMs;     // mod patches on Target.Update
            public float uclaPatchMs;   // mod patches on UpdateChainLineAnim
            public float gsfcPatchMs;   // mod patches on GetScoreForCue
            public float nativeChainMs; // native Target.Update on chain nodes
            public float nativeOtherMs; // native Target.Update on everything else
            public int gsfcCalls;
            public bool monoGc;
            public bool il2Gc;

            public float ModMs => tuPatchMs + uclaPatchMs + gsfcPatchMs;
            public float NativeMs => nativeChainMs + nativeOtherMs;
        }

        // ── Session state ────────────────────────────────────────────────

        private static bool sessionActive;
        private static float sessionStart;
        private static string sessionSong;
        private static readonly List<FrameSample> frames = new List<FrameSample>(0);
        private static int monoCollections;
        private static int il2Collections;
        private static long monoGrowthBytes;
        private static long il2GrowthBytes;
        private static bool il2Available = true;

        // Chain node targets, by native pointer (no managed allocation to look up).
        private static readonly HashSet<IntPtr> chainTargets = new HashSet<IntPtr>();

        // ── Per-frame accumulators (reset by the sampler every frame) ────

        private static int fTargets, fChainNodes, fGsfcCalls;
        private static long fTuPatch, fUclaPatch, fGsfcPatch, fNativeChain, fNativeOther;

        // ── Per-call hand-off between inner and outer timers ─────────────

        private static bool tuInnerOpen;
        private static long tuNestedStart;
        private static long nestedMod;       // mod time spent inside Target.Update's native body
        private static long lastTuInnerRaw;
        private static long lastTuNested;
        private static long lastUclaInner;
        private static long lastGsfcInner;

        [DllImport("GameAssembly", CallingConvention = CallingConvention.Cdecl)]
        private static extern long il2cpp_gc_get_used_size();

        private static long Il2CppUsed()
        {
            if (!il2Available) return -1;
            try { return il2cpp_gc_get_used_size(); }
            catch (Exception e)
            {
                il2Available = false;
                MelonLogger.Log(Tag + "il2cpp_gc_get_used_size unavailable, IL2CPP GC not tracked: " + e.Message);
                return -1;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Session
        // ══════════════════════════════════════════════════════════════════

        private static void TryStartSession()
        {
            if (ExScoring.menuState != MenuState.State.Launched) return;

            sessionActive = true;
            sessionStart = Time.realtimeSinceStartup;
            frames.Clear();
            if (frames.Capacity < 60000) frames.Capacity = 60000; // ~8 min at 120 Hz, allocated once
            monoCollections = 0;
            il2Collections = 0;
            monoGrowthBytes = 0;
            il2GrowthBytes = 0;
            ResetFrame();

            try
            {
                var holder = SongDataHolder.I;
                sessionSong = holder != null && holder.songData != null ? holder.songData.songID : "?";
            }
            catch { sessionSong = "?"; }

            MelonCoroutines.Start(SessionCo());
        }

        private static void ResetFrame()
        {
            fTargets = fChainNodes = fGsfcCalls = 0;
            fTuPatch = fUclaPatch = fGsfcPatch = fNativeChain = fNativeOther = 0;
        }

        private static int lastMonoCount;
        private static long lastMonoMem;
        private static long lastIl2Mem;
        private static float lastFrameTime;

        private static IEnumerator SessionCo()
        {
            lastFrameTime = Time.realtimeSinceStartup;
            lastMonoCount = GC.CollectionCount(0);
            lastMonoMem = GC.GetTotalMemory(false);
            lastIl2Mem = Il2CppUsed();

            while (ExScoring.menuState == MenuState.State.Launched)
            {
                yield return null;
                try { Sample(); }
                catch (Exception e) { MelonLogger.Log(Tag + "sample failed: " + e.Message); }
            }

            sessionActive = false;

            float duration = Time.realtimeSinceStartup - sessionStart;
            if (duration < MinSessionSeconds || frames.Count == 0) yield break;

            try { WriteReport(duration); }
            catch (Exception e) { MelonLogger.Log(Tag + "report failed: " + e); }
        }

        private static void Sample()
        {
            float now = Time.realtimeSinceStartup;
            float frameMs = (now - lastFrameTime) * 1000f;
            lastFrameTime = now;

            int monoCount = GC.CollectionCount(0);
            bool monoGc = monoCount != lastMonoCount;
            if (monoGc) monoCollections += monoCount - lastMonoCount;
            lastMonoCount = monoCount;

            long monoMem = GC.GetTotalMemory(false);
            long monoDelta = monoMem - lastMonoMem;
            if (monoDelta > 0) monoGrowthBytes += monoDelta;
            lastMonoMem = monoMem;

            bool il2Gc = false;
            long il2Mem = Il2CppUsed();
            if (il2Mem >= 0 && lastIl2Mem >= 0)
            {
                long d = il2Mem - lastIl2Mem;
                if (d < -Il2CppCollectDropBytes) { il2Gc = true; il2Collections++; }
                else if (d > 0) il2GrowthBytes += d;
            }
            lastIl2Mem = il2Mem;

            frames.Add(new FrameSample
            {
                time = now - sessionStart,
                ms = frameMs,
                targets = fTargets,
                chainNodes = fChainNodes,
                tuPatchMs = (float)(fTuPatch * MsPerTick),
                uclaPatchMs = (float)(fUclaPatch * MsPerTick),
                gsfcPatchMs = (float)(fGsfcPatch * MsPerTick),
                nativeChainMs = (float)(fNativeChain * MsPerTick),
                nativeOtherMs = (float)(fNativeOther * MsPerTick),
                gsfcCalls = fGsfcCalls,
                monoGc = monoGc,
                il2Gc = il2Gc
            });

            ResetFrame();
        }

        // ══════════════════════════════════════════════════════════════════
        //  Report
        // ══════════════════════════════════════════════════════════════════

        private static void WriteReport(float duration)
        {
            int n = frames.Count;
            var sorted = new List<float>(n);
            foreach (var f in frames) sorted.Add(f.ms);
            sorted.Sort();
            float median = sorted[n / 2];
            float p95 = sorted[Math.Min(n - 1, (int)(n * 0.95f))];
            float p99 = sorted[Math.Min(n - 1, (int)(n * 0.99f))];
            float worst = sorted[n - 1];
            float slowMs = median * 1.5f;

            double sumMs = 0, sumMod = 0, sumTu = 0, sumUcla = 0, sumGsfc = 0, sumNatChain = 0, sumNatOther = 0;
            float maxMod = 0;
            int maxTargets = 0, maxChain = 0, slow = 0, slowMono = 0, slowIl2 = 0, monoFrames = 0, il2Frames = 0;
            foreach (var f in frames)
            {
                sumMs += f.ms;
                sumMod += f.ModMs;
                sumTu += f.tuPatchMs;
                sumUcla += f.uclaPatchMs;
                sumGsfc += f.gsfcPatchMs;
                sumNatChain += f.nativeChainMs;
                sumNatOther += f.nativeOtherMs;
                if (f.ModMs > maxMod) maxMod = f.ModMs;
                if (f.targets > maxTargets) maxTargets = f.targets;
                if (f.chainNodes > maxChain) maxChain = f.chainNodes;
                if (f.monoGc) monoFrames++;
                if (f.il2Gc) il2Frames++;
                if (f.ms >= slowMs)
                {
                    slow++;
                    if (f.monoGc) slowMono++;
                    if (f.il2Gc) slowIl2++;
                }
            }

            var sb = new StringBuilder();
            sb.AppendLine(Tag + "===== Song performance report =====");
            sb.AppendLine($"  Song: {sessionSong}, {duration:0.0} s, {n} frames");
            sb.AppendLine("  Settings: " + SettingsString());
            sb.AppendLine($"  Frame time: median {median:0.0} ms, avg {sumMs / n:0.0}, p95 {p95:0.0}, p99 {p99:0.0}, worst {worst:0.0}");
            sb.AppendLine($"  Slow frames (>= 1.5x median = {slowMs:0.0} ms): {slow} ({100.0 * slow / n:0.0}%), " +
                          $"of which with a Mono GC: {slowMono}, with an IL2CPP GC: {slowIl2}");
            sb.AppendLine($"  Live targets: max {maxTargets}, max chain nodes {maxChain}");

            sb.AppendLine("  Time per frame (avg ms):");
            sb.AppendLine($"    Mod patches total          {sumMod / n,7:0.000}   (worst frame {maxMod:0.00})");
            sb.AppendLine($"      Target.Update patches    {sumTu / n,7:0.000}");
            sb.AppendLine($"      UpdateChainLineAnim      {sumUcla / n,7:0.000}");
            sb.AppendLine($"      GetScoreForCue           {sumGsfc / n,7:0.000}");
            sb.AppendLine($"    Native Target.Update       {(sumNatChain + sumNatOther) / n,7:0.000}");
            sb.AppendLine($"      on chain nodes           {sumNatChain / n,7:0.000}");
            sb.AppendLine($"      on other targets         {sumNatOther / n,7:0.000}");

            sb.AppendLine("  Garbage collection:");
            sb.AppendLine($"    Mono:   {monoCollections} collections ({monoFrames} frames), heap growth {monoGrowthBytes / 1024.0 / duration:0} KB/s");
            if (il2Available)
                sb.AppendLine($"    IL2CPP: {il2Collections} collections detected, heap growth {il2GrowthBytes / 1024.0 / duration:0} KB/s");
            else
                sb.AppendLine("    IL2CPP: not tracked");

            AppendDensityTable(sb, slowMs);
            AppendWorstFrames(sb);

            sb.Append(Tag + "====================================");
            MelonLogger.Log(sb.ToString());
        }

        private static readonly int[] BucketFloors = { 0, 1, 25, 50, 100, 200 };

        private static void AppendDensityTable(StringBuilder sb, float slowMs)
        {
            int b = BucketFloors.Length;
            var count = new int[b];
            var slow = new int[b];
            var gc = new int[b];
            var ms = new double[b];
            var targets = new double[b];
            var mod = new double[b];
            var nat = new double[b];
            var natChain = new double[b];

            foreach (var f in frames)
            {
                int i = b - 1;
                while (i > 0 && f.chainNodes < BucketFloors[i]) i--;
                count[i]++;
                if (f.ms >= slowMs) slow[i]++;
                if (f.monoGc || f.il2Gc) gc[i]++;
                ms[i] += f.ms;
                targets[i] += f.targets;
                mod[i] += f.ModMs;
                nat[i] += f.NativeMs;
                natChain[i] += f.nativeChainMs;
            }

            sb.AppendLine("  By live chain nodes (avg per frame):");
            sb.AppendLine("    chain nodes  frames  frame ms  slow %  GC frames  targets  mod ms  native ms (chain)");
            for (int i = 0; i < b; i++)
            {
                if (count[i] == 0) continue;
                string label = i == 0 ? "0" : i == b - 1 ? BucketFloors[i] + "+" : $"{BucketFloors[i]}-{BucketFloors[i + 1] - 1}";
                double c = count[i];
                sb.AppendLine($"    {label,-11}  {count[i],6}  {ms[i] / c,8:0.0}  {100.0 * slow[i] / c,6:0.0}  {gc[i],9}  {targets[i] / c,7:0}  " +
                              $"{mod[i] / c,6:0.00}  {nat[i] / c,9:0.00} ({natChain[i] / c:0.00})");
            }
        }

        private static void AppendWorstFrames(StringBuilder sb)
        {
            var idx = new List<int>(frames.Count);
            for (int i = 0; i < frames.Count; i++) idx.Add(i);
            idx.Sort((a, c) => frames[c].ms.CompareTo(frames[a].ms));

            sb.AppendLine($"  Worst {Math.Min(WorstFrameLines, idx.Count)} frames:");
            for (int k = 0; k < WorstFrameLines && k < idx.Count; k++)
            {
                var f = frames[idx[k]];
                string gc = f.monoGc && f.il2Gc ? "Mono+IL2CPP GC" : f.monoGc ? "Mono GC" : f.il2Gc ? "IL2CPP GC" : "-";
                sb.AppendLine($"    +{f.time,7:0.00}s {f.ms,6:0.0} ms | targets {f.targets,4} (chain {f.chainNodes,4}) | " +
                              $"mod {f.ModMs,5:0.00} ms (TU {f.tuPatchMs:0.00}, line {f.uclaPatchMs:0.00}, score {f.gsfcPatchMs:0.00} x{f.gsfcCalls}) | " +
                              $"native {f.NativeMs,5:0.00} ms | {gc}");
            }
        }

        private static string SettingsString()
        {
            try
            {
                return $"chainArrow={Config.EnableChainArrow} arrowStyle={Config.ChainArrowStyle} " +
                       $"chainLineColorMode={Config.ChainLineColorMode} linear={Config.LinearCalculation} debugLogs={Config.DebugLogs}";
            }
            catch { return "?"; }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Chain node tracking
        // ══════════════════════════════════════════════════════════════════

        [HarmonyPatch(typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) })]
        private static class InitFromSpawnerTracker
        {
            private static void Postfix(Target __instance, SongCues.Cue cue)
            {
                try
                {
                    if (__instance == null || cue == null) return;
                    if (cue.behavior == Target.TargetBehavior.Chain) chainTargets.Add(__instance.Pointer);
                    else chainTargets.Remove(__instance.Pointer);
                }
                catch { }
            }
        }

        [HarmonyPatch(typeof(Target), "OnDestroy", new Type[0])]
        private static class OnDestroyTracker
        {
            private static void Prefix(Target __instance)
            {
                try { if (__instance != null) chainTargets.Remove(__instance.Pointer); }
                catch { }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Target.Update
        // ══════════════════════════════════════════════════════════════════

        [HarmonyPatch(typeof(Target), "Update", new Type[0])]
        private static class TargetUpdateOuter
        {
            [HarmonyPriority(OuterPrefixPriority)]
            private static void Prefix(out long __state)
            {
                if (!sessionActive) TryStartSession();
                lastTuInnerRaw = 0;
                lastTuNested = 0;
                tuInnerOpen = false;
                __state = sessionActive ? Stopwatch.GetTimestamp() : 0L;
            }

            [HarmonyPriority(OuterPostfixPriority)]
            private static void Postfix(Target __instance, long __state)
            {
                if (__state == 0L || !sessionActive) return;
                long total = Stopwatch.GetTimestamp() - __state;

                long patches = total - lastTuInnerRaw;
                if (patches > 0) fTuPatch += patches;

                long native = lastTuInnerRaw - lastTuNested;
                if (native < 0) native = 0;

                bool chain = __instance != null && chainTargets.Contains(__instance.Pointer);
                fTargets++;
                if (chain) { fChainNodes++; fNativeChain += native; }
                else fNativeOther += native;
            }
        }

        [HarmonyPatch(typeof(Target), "Update", new Type[0])]
        private static class TargetUpdateInner
        {
            [HarmonyPriority(InnerPrefixPriority)]
            private static void Prefix(out long __state)
            {
                tuNestedStart = nestedMod;
                tuInnerOpen = true;
                __state = Stopwatch.GetTimestamp();
            }

            [HarmonyPriority(InnerPostfixPriority)]
            private static void Postfix(long __state)
            {
                lastTuInnerRaw = Stopwatch.GetTimestamp() - __state;
                lastTuNested = nestedMod - tuNestedStart;
                tuInnerOpen = false;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Target.UpdateChainLineAnim (called from inside Target.Update)
        // ══════════════════════════════════════════════════════════════════

        [HarmonyPatch(typeof(Target), "UpdateChainLineAnim", new Type[] { typeof(float), typeof(float) })]
        private static class ChainLineOuter
        {
            [HarmonyPriority(OuterPrefixPriority)]
            private static void Prefix(out long __state)
            {
                lastUclaInner = 0;
                __state = sessionActive ? Stopwatch.GetTimestamp() : 0L;
            }

            [HarmonyPriority(OuterPostfixPriority)]
            private static void Postfix(long __state)
            {
                if (__state == 0L || !sessionActive) return;
                long mod = Stopwatch.GetTimestamp() - __state - lastUclaInner;
                if (mod < 0) mod = 0;
                fUclaPatch += mod;
                if (tuInnerOpen) nestedMod += mod;
            }
        }

        [HarmonyPatch(typeof(Target), "UpdateChainLineAnim", new Type[] { typeof(float), typeof(float) })]
        private static class ChainLineInner
        {
            [HarmonyPriority(InnerPrefixPriority)]
            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

            [HarmonyPriority(InnerPostfixPriority)]
            private static void Postfix(long __state) => lastUclaInner = Stopwatch.GetTimestamp() - __state;
        }

        // ══════════════════════════════════════════════════════════════════
        //  ScoreData.GetScoreForCue (once or more per hit, chain nodes included)
        // ══════════════════════════════════════════════════════════════════

        [HarmonyPatch(typeof(ScoreData), "GetScoreForCue", new Type[] { typeof(SongCues.Cue), typeof(float), typeof(float), typeof(float) })]
        private static class ScoreOuter
        {
            [HarmonyPriority(OuterPrefixPriority)]
            private static void Prefix(out long __state)
            {
                lastGsfcInner = 0;
                __state = sessionActive ? Stopwatch.GetTimestamp() : 0L;
            }

            [HarmonyPriority(OuterPostfixPriority)]
            private static void Postfix(long __state)
            {
                if (__state == 0L || !sessionActive) return;
                long mod = Stopwatch.GetTimestamp() - __state - lastGsfcInner;
                if (mod < 0) mod = 0;
                fGsfcPatch += mod;
                fGsfcCalls++;
                if (tuInnerOpen) nestedMod += mod;
            }
        }

        [HarmonyPatch(typeof(ScoreData), "GetScoreForCue", new Type[] { typeof(SongCues.Cue), typeof(float), typeof(float), typeof(float) })]
        private static class ScoreInner
        {
            [HarmonyPriority(InnerPrefixPriority)]
            private static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

            [HarmonyPriority(InnerPostfixPriority)]
            private static void Postfix(long __state) => lastGsfcInner = Stopwatch.GetTimestamp() - __state;
        }
    }
}