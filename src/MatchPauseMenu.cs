using System;
using System.Collections.Generic;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// The pause menu during an online match run, without pausing anything: a way to leave the
    /// song (and maybe spectate) while the others keep playing.
    ///
    ///  - Opened only by holding the pause button for 0.6 s (same as native), read by CheckHold from
    ///    MpGameplay's CheckForPause prefix. Headset off, lost focus and the SteamVR dashboard still
    ///    do nothing (native CheckForPause stays skipped while pausing is blocked).
    ///  - Opens the page with InGameUI.SetState(PausePage) only: PauseScreen.Pause (which pauses the
    ///    audio) is never called, mPaused stays false, time and audio run on.
    ///  - Only Resume and the song-list button ("exit") stay visible; every other button on the
    ///    page (Restart, Change Difficulty, toggles, the mod's Delete/Favorite/Skip) is hidden while
    ///    open and shown again when it closes.
    ///  - Resume (PauseScreen.Resume) just closes the page. Quit is the native song-list button;
    ///    MpGameplay.OnMenuStateChanged sends quitSong.
    ///  - While open, guns can't hit targets (no auto-aim target, no aim intersection, so no chain
    ///    nodes either, no melee): they fly by as misses.
    /// </summary>
    internal static class MatchPauseMenu
    {
        private const float HoldSeconds = 0.6f;
        private const string CenterPath = "InGameUI/ShellPage_Pause/page/ShellPanel_Center";
        private const string ExitName = "exit";

        private static bool open;
        private static bool opening;
        private static bool needRelease;   // the button must be let go before the menu can open again
        private static readonly List<GameObject> hiddenButtons = new List<GameObject>();

        public static bool IsOpen => open;

        /// <summary>True only inside our own SetState(PausePage) call.</summary>
        public static bool IsOpening => opening;

        /// <summary>
        /// From MpGameplay's CheckForPause prefix while pausing is blocked (native CheckForPause is
        /// skipped). Counts the pause-button hold in the handler's own field so its fill ring shows.
        /// </summary>
        public static void CheckHold(PauseHandler handler)
        {
            if (handler == null) return;

            bool held = false;
            try
            {
                held = KataInput.ButtonHeld(KataInput.HoldAction.Pause, (OVRInput.Controller)0);
            }
            catch (Exception ex)
            {
                LogErrorOnce(ex);
            }

            if (open)
            {
                handler.mPauseButtonHeldTime = 0f;
                needRelease = held;
                SweepButtons();
                return;
            }

            if (!held)
            {
                needRelease = false;
                handler.mPauseButtonHeldTime = 0f;
                return;
            }

            if (needRelease || !MpGameplay.CanOpenMatchMenu)
            {
                handler.mPauseButtonHeldTime = 0f;
                return;
            }

            handler.mPauseButtonHeldTime += Time.unscaledDeltaTime;
            if (handler.mPauseButtonHeldTime >= HoldSeconds)
            {
                handler.mPauseButtonHeldTime = 0f;
                needRelease = true;
                Open();
            }
        }

        private static void Open()
        {
            InGameUI ui = InGameUI.I;
            if (ui == null) return;

            opening = true;
            try
            {
                ui.SetState(InGameUI.State.PausePage, false);
            }
            catch (Exception ex)
            {
                MelonLogger.Log($"[MpPause] Opening the pause page failed: {ex}");
            }
            finally
            {
                opening = false;
            }

            if (ui.GetState() != InGameUI.State.PausePage)
            {
                Log("The pause page didn't open.");
                return;
            }

            open = true;

            // Native Pause turns this on; do the same so Resume is always there.
            GameObject resume = ui.pauseScreen != null ? ui.pauseScreen.ResumeButton : null;
            if (resume != null && !resume.activeSelf) resume.SetActive(true);

            SweepButtons();
            Log("Match pause menu opened (the song keeps playing).");
        }

        /// <summary>Closes the menu (Resume). The page change itself restores the buttons.</summary>
        private static void Close()
        {
            InGameUI ui = InGameUI.I;
            if (ui != null && ui.GetState() == InGameUI.State.PausePage)
                ui.GoToNonePage();

            Reset();
            Log("Match pause menu closed: back to the song.");
        }

        /// <summary>Forget the menu and show the hidden buttons again (run ended, page changed).</summary>
        public static void Reset()
        {
            open = false;
            opening = false;

            foreach (GameObject go in hiddenButtons)
            {
                try
                {
                    if (go != null) go.SetActive(true);
                }
                catch
                {
                    // destroyed with its scene
                }
            }
            hiddenButtons.Clear();
        }

        // ── Buttons ──

        /// <summary>
        /// Hides every active button on the pause page except Resume and the song-list button.
        /// Repeated every frame while open, so anything the page turns on late is caught too.
        /// </summary>
        private static void SweepButtons()
        {
            try
            {
                Transform center = FindCenter();
                if (center == null) return;

                InGameUI ui = InGameUI.I;
                GameObject resumeGo = ui != null && ui.pauseScreen != null ? ui.pauseScreen.ResumeButton : null;
                Transform resume = resumeGo != null ? resumeGo.transform : null;
                Transform exit = center.Find(ExitName);

                Sweep(center, resume, exit);
            }
            catch (Exception ex)
            {
                LogErrorOnce(ex);
            }
        }

        private static void Sweep(Transform parent, Transform resume, Transform exit)
        {
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (child == null || !child.gameObject.activeSelf) continue;

                if (child == resume || child == exit) continue;
                if (child.name.IndexOf("resume", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                // A group holding Resume or the song-list button: look inside it instead.
                if (Holds(child, resume) || Holds(child, exit))
                {
                    Sweep(child, resume, exit);
                    continue;
                }

                if (child.GetComponentInChildren<GunButton>() == null) continue;

                child.gameObject.SetActive(false);
                hiddenButtons.Add(child.gameObject);
            }
        }

        private static bool Holds(Transform group, Transform target)
        {
            return target != null && target.IsChildOf(group);
        }

        private static Transform FindCenter()
        {
            GameObject go = GameObject.Find(CenterPath);
            return go != null ? go.transform : null;
        }

        // ── Logging ──

        private static bool errorLogged;

        private static void LogErrorOnce(Exception ex)
        {
            if (errorLogged) return;
            errorLogged = true;
            MelonLogger.Log($"[MpPause] {ex}");
        }

        private static void Log(string message)
        {
            DebugLog.Log("[MpPause] " + message);
        }

        // ── Patches ──

        /// <summary>The page changing to anything else (results, song list) ends the menu.</summary>
        [HarmonyPatch(typeof(InGameUI), "SetState", new Type[] { typeof(InGameUI.State), typeof(bool) })]
        private static class InGameUISetStatePatch
        {
            private static void Postfix(InGameUI.State state)
            {
                if (open && state != InGameUI.State.PausePage) Reset();
            }
        }

        /// <summary>Resume only closes the menu: nothing was paused, so nothing is resumed.</summary>
        [HarmonyPatch(typeof(PauseScreen), "Resume", new Type[0])]
        private static class PauseScreenResumePatch
        {
            private static bool Prefix(PauseScreen __instance)
            {
                if (!open) return true;
                if (__instance != null) __instance.mPaused = false;
                Close();
                return false;
            }
        }

        /// <summary>No target to shoot while the menu is open: shots fire at nothing (miss).</summary>
        [HarmonyPatch(typeof(Gun), "GetAutoaimTargeted")]
        private static class GunGetAutoaimTargetedPatch
        {
            private static bool Prefix(Gun __instance, ref Target __result, ref Vector3 intersection, ref int firepointHistoryIndex)
            {
                if (!open) return true;
                __result = null;
                intersection = Vector3.zero;
                firepointHistoryIndex = __instance != null ? __instance.mLatestFirepointHistoryIndex : 0;
                return false;
            }
        }

        /// <summary>
        /// No aim intersection with any target while the menu is open. Covers chain nodes, which
        /// Target.Update hits by itself (Gun.Fire with useChainBeam) rather than through
        /// GetAutoaimTargeted. Gun.Fire and Target.OnHit themselves can't be patched (see
        /// ChainSustain), and a prefix on this method is already proven safe.
        /// </summary>
        [HarmonyPatch(typeof(Gun), "FindBestIntersection")]
        private static class GunFindBestIntersectionPatch
        {
            private static bool Prefix(Gun __instance, ref bool __result, ref Vector3 intersection, ref int firepointHistoryIndex)
            {
                if (!open) return true;
                __result = false;
                intersection = Vector3.zero;
                firepointHistoryIndex = __instance != null ? __instance.mLatestFirepointHistoryIndex : 0;
                return false;
            }
        }

        /// <summary>No melee hits while the menu is open.</summary>
        [HarmonyPatch(typeof(Gun), "IsMeleeAllowed", new Type[] { typeof(Target) })]
        private static class GunIsMeleeAllowedPatch
        {
            private static bool Prefix(ref bool __result)
            {
                if (!open) return true;
                __result = false;
                return false;
            }
        }
    }
}