using System;
using System.Collections.Generic;
using Harmony;
using MelonLoader;

namespace ExScoringMod
{
    /// <summary>
    /// Tells the mod when a target is hit, without patching Target.OnHit.
    ///
    /// Why: with MelonLoader 0.5.7, any Harmony patch on Target.OnHit or Gun.Fire (even an empty
    /// postfix) breaks OnHit's hand check, and shots from the wrong gun count as hits (see
    /// ChainSustain.cs). SpectatorEvents (2026-11-15) and HoldDiagnostics (2026-11-29) both had an
    /// OnHit postfix and brought that bug back (2026-12-01). They now get their hits from here.
    ///
    /// How: every target is recorded at InitFromSpawner with its cue and whether the cue was
    /// already a success. Once a frame (ExScoring.OnLateUpdate, after every Gun.Update and
    /// Target.Update of the frame) cue.success is read for each live target; a target whose cue
    /// turned to success was hit this frame, by target.mShotByGun (OnHit sets it). A target is
    /// also checked right before it is destroyed, and when a listener asks (Check) before it
    /// records something that has to come after the hit. Target.Update is not patched (see
    /// TargetUpdateHooks: a patch there costs frame drops on dense chains).
    ///
    /// Left out: Dodge (mines). A dodged mine sets cue.success without any hit
    /// (claude/Spectator-ChainBeam-Mine-Findings.md), and OnHit never reported it either.
    /// </summary>
    internal static class TargetHitWatcher
    {
        private const string Tag = "[TargetHitWatcher] ";

        private sealed class Entry
        {
            public Target target;
            public SongCues.Cue cue;
            public bool success;
        }

        private static readonly Dictionary<IntPtr, Entry> live = new Dictionary<IntPtr, Entry>();
        private static readonly List<Entry> found = new List<Entry>(8);
        private static bool loggedError;

        private static void LogErrorOnce(string where, Exception e)
        {
            if (loggedError) return;
            loggedError = true;
            MelonLogger.Log(Tag + where + " failed (logged once): " + e);
        }

        /// <summary>From ExScoring.OnLateUpdate: reports every target hit since the last call.</summary>
        internal static void LateTick()
        {
            if (live.Count == 0) return;
            if (ExScoring.menuState != MenuState.State.Launched) return;
            try
            {
                foreach (Entry e in live.Values)
                {
                    if (e.success) continue;
                    if (e.cue.success)
                    {
                        e.success = true;
                        found.Add(e);
                    }
                }
            }
            catch (Exception ex)
            {
                LogErrorOnce("the hit scan", ex);
            }

            for (int i = 0; i < found.Count; i++) Report(found[i]);
            found.Clear();
        }

        /// <summary>
        /// Reports this target's hit now if it was hit and not reported yet. For listeners that are
        /// about to record something that must come after the hit (a completion, a destroy).
        /// </summary>
        internal static void Check(Target target)
        {
            if ((object)target == null) return;
            try
            {
                if (!live.TryGetValue(target.Pointer, out Entry e) || e.success) return;
                if (!e.cue.success) return;
                e.success = true;
                Report(e);
            }
            catch (Exception ex)
            {
                LogErrorOnce("a hit check", ex);
            }
        }

        private static void Report(Entry e)
        {
            Gun gun = null;
            try { gun = e.target.mShotByGun; }
            catch { }

            try { SpectatorEvents.OnTargetHit(e.target, e.cue, gun); }
            catch (Exception ex) { LogErrorOnce("SpectatorEvents.OnTargetHit", ex); }

            try { HoldDiagnostics.OnTargetHit(e.target, e.cue, gun); }
            catch (Exception ex) { LogErrorOnce("HoldDiagnostics.OnTargetHit", ex); }

            // After SpectatorEvents, so a watcher gets the hit before its grab-time popup.
            try { ExScoring.SustainShotScoring.OnTargetHit(e.target, e.cue); }
            catch (Exception ex) { LogErrorOnce("SustainShotScoring.OnTargetHit", ex); }
        }

        // ── Patches (none on OnHit or Fire) ──

        [HarmonyPatch(typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) })]
        private static class TargetInitFromSpawnerPatch
        {
            private static void Postfix(Target __instance, SongCues.Cue cue)
            {
                if ((object)__instance == null || (object)cue == null) return;
                try
                {
                    IntPtr key = __instance.Pointer;
                    if (cue.behavior == Target.TargetBehavior.Dodge)
                    {
                        live.Remove(key); // a reused target
                        return;
                    }
                    live[key] = new Entry { target = __instance, cue = cue, success = cue.success };
                }
                catch (Exception ex)
                {
                    LogErrorOnce("registering a target", ex);
                }
            }
        }

        [HarmonyPatch(typeof(Target), "OnDestroy", new Type[0])]
        private static class TargetOnDestroyPatch
        {
            private static void Prefix(Target __instance)
            {
                if ((object)__instance == null) return;
                try
                {
                    IntPtr key = __instance.Pointer;
                    if (!live.TryGetValue(key, out Entry e)) return;
                    if (!e.success && ExScoring.menuState == MenuState.State.Launched) Check(__instance);
                    live.Remove(key);
                }
                catch (Exception ex)
                {
                    LogErrorOnce("forgetting a target", ex);
                }
            }
        }

        [HarmonyPatch(typeof(MenuState), "SetState", new Type[] { typeof(MenuState.State) })]
        private static class MenuStateSetStatePatch
        {
            private static void Postfix(MenuState.State state)
            {
                // The previous song's targets are all gone by now.
                if (state == MenuState.State.Launching) live.Clear();
            }
        }
    }
}