using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// The mod's only hooks on Target.Update and Target.UpdateChainLineAnim, patched on demand.
    ///
    /// Why: with MelonLoader 0.5.7, once an Il2Cpp method has any Harmony patch, every call to it
    /// goes through a managed trampoline that wraps the native object in a new managed object,
    /// even if the patch returns at once. Target.Update runs for every live target every frame, and
    /// UpdateChainLineAnim for every chain node, so on dense chains (300+ live nodes) that was tens
    /// of thousands of short-lived objects a second, and a Mono garbage collection (a frame drop)
    /// several times a second (claude/Chain-Lag-Findings.md).
    ///
    /// So neither method is patched at startup. They are patched, once and for the rest of the
    /// session (the patch is never removed), only when a song needs them:
    ///  - Target.Update: chain sustains (ChainSustain), line chains (LineChain), Either chain nodes
    ///    (EitherHandTargets fixes 2 + 3), node-style chain arrows (ChainArrow.UpdateNodeArrow), or
    ///    the Either-hand lifecycle log (debug logs on and Either targets in the song).
    ///  - UpdateChainLineAnim: line-style chain arrows (ChainArrow.UpdateLineArrow).
    /// The need is worked out when the song's cues load (NoteLoadedCues, from ChainSustain's
    /// LoadCuesFromJson postfix) and applied when the song is Launched; as a fallback, a target
    /// that needs a hook patches it when it spawns.
    ///
    /// Every target is recorded at InitFromSpawner (by native pointer, so looking it up allocates
    /// nothing) with the work it needs; the hooks skip everything else at once. The chain line
    /// colour (ChainLineColorMode) is now set once at spawn instead of every frame.
    /// </summary>
    internal static class TargetUpdateHooks
    {
        private const string Tag = "[TargetUpdateHooks] ";

        private const Target.TargetHandType Either = (Target.TargetHandType)0;

        [Flags]
        private enum Work
        {
            None = 0,
            Chain = 1,          // behavior Chain (nodes and chain sustains)
            ChainNode = 2,      // Chain, not a chain sustain (node arrows)
            ChainSustain = 4,   // ChainSustain's hit prefix
            EitherChain = 8,    // EitherHandTargets' owner swap
            Either = 16,        // handType Either (any behavior)
            EitherTrack = 32,   // EitherHandTargets' lifecycle log
            LineMember = 64,    // a line chain's node or chain sustain tail (LineChain: silent, fire hidden)
            LineNode = 128      // a line chain's plain node (LineChain: hidden every frame)
        }

        private static readonly Dictionary<IntPtr, Work> Registry = new Dictionary<IntPtr, Work>();

        /// <summary>Spawned and not yet destroyed targets.</summary>
        public static int LiveTargets => Registry.Count;
        public static int LiveChainNodes { get; private set; }
        public static int LiveEitherTargets { get; private set; }

        public static bool UpdatePatched { get; private set; }
        public static bool ChainLinePatched { get; private set; }

        private static bool updateFailed;
        private static bool chainLineFailed;
        private static bool spawnErrorLogged;
        private static HarmonyInstance harmony;

        private static bool LineArrowActive => Config.EnableChainArrow && Config.ChainArrowStyle == 0;

        // ══════════════════════════════════════════════════════════════════
        //  What the last loaded chart needs
        // ══════════════════════════════════════════════════════════════════

        private static bool loadedHasChains;
        private static bool loadedHasChainSustains;
        private static bool loadedHasEitherChains;
        private static bool loadedHasEitherTargets;

        /// <summary>Called by ChainSustain's LoadCuesFromJson postfix, after its conversions.</summary>
        internal static void NoteLoadedCues(SongCues.Cue[] all)
        {
            bool chains = false, sustains = false, eitherChains = false, either = false;
            try
            {
                foreach (SongCues.Cue c in all)
                {
                    if (c == null) continue;
                    Target.TargetBehavior b = c.behavior;
                    bool isEither = c.handType == Either;
                    if (b == Target.TargetBehavior.Chain)
                    {
                        chains = true;
                        if (ChainSustain.IsChainSustain(c)) sustains = true;
                        if (isEither) eitherChains = true;
                    }
                    if (isEither && b != Target.TargetBehavior.Melee && b != Target.TargetBehavior.Dodge) either = true;
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "cue scan failed: " + e.Message);
            }

            loadedHasChains = chains;
            loadedHasChainSustains = sustains;
            loadedHasEitherChains = eitherChains;
            loadedHasEitherTargets = either;
        }

        [HarmonyPatch(typeof(MenuState), "SetState", new Type[] { typeof(MenuState.State) })]
        private static class MenuStateSetStatePatch
        {
            private static void Postfix(MenuState.State state)
            {
                try
                {
                    if (state == MenuState.State.Launching)
                    {
                        // The previous song's targets are all gone by now.
                        Registry.Clear();
                        LiveChainNodes = 0;
                        LiveEitherTargets = 0;
                        LineChain.Reset();
                    }
                    else if (state == MenuState.State.Launched)
                    {
                        PrepareForSong();
                    }
                    else
                    {
                        // Left the song (e.g. Song List from the pause menu): no line chain may stay on screen.
                        LineChain.Reset();
                    }
                }
                catch (Exception e)
                {
                    MelonLogger.Log(Tag + "song preparation failed: " + e);
                }
            }
        }

        private static void PrepareForSong()
        {
            if (loadedHasChainSustains) EnsureUpdatePatched("chain sustains in this song");
            if (LineChain.LoadedHasLineChains)
            {
                EnsureUpdatePatched("line chains in this song");
                LineChain.EnsurePatched("line chains in this song");
            }
            if (loadedHasEitherChains) EnsureUpdatePatched("Either chains in this song");
            if (loadedHasChains && ChainArrow.NodeStyleActive) EnsureUpdatePatched("node-style chain arrows");
            if (loadedHasEitherTargets && Config.DebugLogs) EnsureUpdatePatched("Either-hand log (debug logs on)");
            if (loadedHasChains && LineArrowActive) EnsureChainLinePatched("line-style chain arrows");
        }

        // ══════════════════════════════════════════════════════════════════
        //  Registry
        // ══════════════════════════════════════════════════════════════════

        [HarmonyPatch(typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) })]
        private static class InitFromSpawnerPatch
        {
            private static void Postfix(Target __instance, SongCues.Cue cue) => OnSpawned(__instance, cue);
        }

        [HarmonyPatch(typeof(Target), "OnDestroy", new Type[0])]
        private static class OnDestroyPatch
        {
            private static void Prefix(Target __instance)
            {
                if ((object)__instance == null) return;
                try { Forget(__instance.Pointer); }
                catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void OnSpawned(Target target, SongCues.Cue cue)
        {
            if ((object)target == null || (object)cue == null) return;
            try
            {
                IntPtr key = target.Pointer;
                Forget(key); // a reused target

                Target.TargetBehavior b = cue.behavior;
                bool either = cue.handType == Either;
                Work w = Work.None;

                if (b == Target.TargetBehavior.Chain)
                {
                    w |= Work.Chain;
                    w |= ChainSustain.IsChainSustain(cue) ? Work.ChainSustain : Work.ChainNode;
                    if (either) w |= Work.EitherChain;
                }

                // Line chains (LineChain.cs): nodes are hidden (no node arrow), nodes and an 8 tail are silent.
                LineChain.Member member = LineChain.OnSpawned(target, cue);
                if (member == LineChain.Member.Node) w = (w & ~Work.ChainNode) | Work.LineMember | Work.LineNode;
                else if (member == LineChain.Member.Tail) w |= Work.LineMember;
                if (either)
                {
                    w |= Work.Either;
                    if (EitherHandTargets.LogEnabled && b != Target.TargetBehavior.Melee && b != Target.TargetBehavior.Dodge)
                        w |= Work.EitherTrack;
                }

                Registry[key] = w;
                if ((w & Work.Chain) != 0) LiveChainNodes++;
                if ((w & Work.Either) != 0) LiveEitherTargets++;

                if ((w & Work.Chain) != 0)
                    ChainArrow.ApplySpawnColor(target, cue.handType);

                // Fallback for a song whose needs weren't known at launch.
                if ((w & (Work.ChainSustain | Work.EitherChain | Work.EitherTrack | Work.LineMember)) != 0 ||
                    ((w & Work.ChainNode) != 0 && ChainArrow.NodeStyleActive))
                    EnsureUpdatePatched("a target that needs it spawned");
                if ((w & Work.Chain) != 0 && LineArrowActive)
                    EnsureChainLinePatched("a chain node spawned with line arrows on");
            }
            catch (Exception e)
            {
                if (!spawnErrorLogged)
                {
                    spawnErrorLogged = true;
                    MelonLogger.Log(Tag + "spawn registration failed (logged once): " + e);
                }
            }
        }

        private static void Forget(IntPtr key)
        {
            LineChain.Forget(key);
            if (!Registry.TryGetValue(key, out Work w)) return;
            Registry.Remove(key);
            if ((w & Work.Chain) != 0 && LiveChainNodes > 0) LiveChainNodes--;
            if ((w & Work.Either) != 0 && LiveEitherTargets > 0) LiveEitherTargets--;
        }

        // ══════════════════════════════════════════════════════════════════
        //  On-demand patching
        // ══════════════════════════════════════════════════════════════════

        private static HarmonyInstance Harmony => harmony ?? (harmony = HarmonyInstance.Create("ExScoring.TargetUpdateHooks"));

        private static HarmonyMethod Hook(string name) =>
            new HarmonyMethod(typeof(TargetUpdateHooks).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static void EnsureUpdatePatched(string reason)
        {
            if (UpdatePatched || updateFailed) return;
            try
            {
                MethodInfo original = typeof(Target).GetMethod("Update",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (original == null)
                {
                    updateFailed = true;
                    MelonLogger.LogError(Tag + "Target.Update not found: chain sustains, Either chain fixes and node arrows are off.");
                    return;
                }
                Harmony.Patch(original, Hook(nameof(UpdatePrefix)), Hook(nameof(UpdatePostfix)));
                UpdatePatched = true;
                MelonLogger.Log(Tag + "Target.Update patched for the rest of the session (" + reason + ").");
            }
            catch (Exception e)
            {
                updateFailed = true;
                MelonLogger.LogError(Tag + "patching Target.Update failed: chain sustains, Either chain fixes and node arrows are off. " + e);
            }
        }

        private static void EnsureChainLinePatched(string reason)
        {
            if (ChainLinePatched || chainLineFailed) return;
            try
            {
                MethodInfo original = typeof(Target).GetMethod("UpdateChainLineAnim",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new Type[] { typeof(float), typeof(float) }, null);
                if (original == null)
                {
                    chainLineFailed = true;
                    MelonLogger.LogError(Tag + "Target.UpdateChainLineAnim not found: line-style chain arrows are off.");
                    return;
                }
                Harmony.Patch(original, null, Hook(nameof(ChainLinePostfix)));
                ChainLinePatched = true;
                MelonLogger.Log(Tag + "Target.UpdateChainLineAnim patched for the rest of the session (" + reason + ").");
            }
            catch (Exception e)
            {
                chainLineFailed = true;
                MelonLogger.LogError(Tag + "patching Target.UpdateChainLineAnim failed: line-style chain arrows are off. " + e);
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  The hooks
        // ══════════════════════════════════════════════════════════════════

        // Same order as the separate patches they replace:
        //   prefix:  EitherHandTargets owner swap (was Priority.First), LineChain's member flag, then
        //            ChainSustain's hit (its Fire on a line chain's tail is then hidden too);
        //   postfix: node arrow (was normal priority), line node hiding, then the Either swap restore,
        //            LineChain's flag and the Either log (was Last).

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UpdatePrefix(Target __instance)
        {
            EitherHandTargets.RestoreSwap(); // in case a previous call threw before its postfix
            LineChain.EndMemberUpdate();     // same
            if ((object)__instance == null) return;
            if (!Registry.TryGetValue(__instance.Pointer, out Work w) || w == Work.None) return;

            if ((w & Work.EitherChain) != 0) EitherHandTargets.OnTargetUpdatePrefix(__instance);
            if ((w & Work.LineMember) != 0) LineChain.BeginMemberUpdate();
            if ((w & Work.ChainSustain) != 0) ChainSustain.OnTargetUpdatePrefix(__instance);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UpdatePostfix(Target __instance)
        {
            Work w = Work.None;
            if ((object)__instance != null) Registry.TryGetValue(__instance.Pointer, out w);

            if ((w & Work.ChainNode) != 0) ChainArrow.UpdateNodeArrow(__instance);
            if ((w & Work.LineNode) != 0) LineChain.HideNode(__instance);
            EitherHandTargets.RestoreSwap();
            LineChain.EndMemberUpdate();
            if ((w & Work.EitherTrack) != 0) EitherHandTargets.TrackOnUpdate(__instance);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ChainLinePostfix(Target __instance)
        {
            // Native only calls this for targets with a chain line, so no registry filter here,
            // except line chain members, whose chain line is hidden (LineChain.cs).
            if ((object)__instance == null) return;
            if (Registry.TryGetValue(__instance.Pointer, out Work w) && (w & Work.LineMember) != 0)
            {
                ChainArrow.Hide(__instance);
                return;
            }
            ChainArrow.UpdateLineArrow(__instance);
        }
    }
}