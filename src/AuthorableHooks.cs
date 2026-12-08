using System;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod.Authorable
{
    /// <summary>
    /// Game hooks of the built-in Authorable Modifiers. Every one is a no-op unless a song's
    /// modifiers are loaded (modifiersFound), which only happens with the feature enabled.
    ///
    /// The original mod's lifecycle hooks (SongSelectItem.OnSelect, LaunchPanel.Back / Play,
    /// InGameUI.Restart / ReturnToSongList, MenuState.SetState, OptionsMenu.ShowPage) are not
    /// here: AuthorableBridge does that job from EX's own hooks. Results / failed pages are
    /// patched here and handed to the bridge.
    /// </summary>
    internal static class AuthorableHooks
    {
        public static bool updateChainColor;
        public static bool hideTeles;

#pragma warning disable IDE0051, IDE0060

        /// <summary>Chains spawned after a colour change get half-brightness lines in the new colours.</summary>
        [HarmonyPatch(typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) })]
        private static class PatchTargetInit
        {
            private static void Prefix(Target __instance, TargetSpawner.SpawnInfo info, SongCues.Cue cue)
            {
                if (!AuthorableModifiers.modifiersFound || !updateChainColor) return;
                if (cue == null || cue.behavior != Target.TargetBehavior.Chain) return;
                if (__instance == null || __instance.chainLine == null) return;
                try
                {
                    Color c = cue.handType == Target.TargetHandType.Left
                        ? PlayerPreferences.I.GunColorLeft.Get() / 2
                        : PlayerPreferences.I.GunColorRight.Get() / 2;
                    __instance.chainLine.startColor = c;
                    __instance.chainLine.endColor = c;
                }
                catch { }
            }
        }

        /// <summary>zOffset modifiers and automatic lighting need the song's cues.</summary>
        [HarmonyPatch(typeof(SongCues), "LoadCues")]
        private static class PatchLoadCues
        {
            private static void Postfix(SongCues __instance)
            {
                try
                {
                    if (!AuthorableModifiers.modifiersFound) return;
                    if (KataConfig.I.practiceMode) return;
                    if (TutorialFlow.I != null && TutorialFlow.I.mIsTutorialSong) return;
                    AuthorableModifiers.ApplyZOffset();
                }
                catch (Exception e)
                {
                    DebugLog.Log("[Authorable] applying zOffset / lighting failed: " + e.Message);
                }
            }
        }

        /// <summary>HiddenTelegraphs: hides the telegraph circle and cloud of targets spawned while it's on.</summary>
        [HarmonyPatch(typeof(Telegraph), "Init", new Type[] { typeof(SongCues.Cue), typeof(float) })]
        private static class PatchTelegraphInit
        {
            private static void Postfix(Telegraph __instance, SongCues.Cue cue, float animationSpeed)
            {
                if (!hideTeles || !AuthorableModifiers.modifiersFound) return;
                if (cue == null || __instance == null) return;
                if (cue.behavior == Target.TargetBehavior.Melee || cue.behavior == Target.TargetBehavior.Dodge) return;
                if (__instance.circleMesh != null) __instance.circleMesh.enabled = false;
                if (__instance.cloud != null) __instance.cloud.enabled = false;
            }
        }

        /// <summary>
        /// The game's own score validity: a song with modifiers (speed-ups, aim assist changes)
        /// clears the game's "invalidated" flag before the check, as the original mod meant to.
        /// A slowed run is left to the game. Songs without modifiers are untouched.
        /// (The original's patch was inverted: it skipped this check for songs WITHOUT modifiers.)
        /// </summary>
        [HarmonyPatch(typeof(ScoreKeeper), "GetScoreValidity")]
        private static class PatchGetScoreValidity
        {
            private static void Prefix(ScoreKeeper __instance)
            {
                if (!AuthorableModifiers.modifiersFound || AuthorableModifiers.SlowedThisRun) return;
                if (__instance != null) __instance.mHasInvalidatedScore = false;
            }
        }

        /// <summary>Remembers each arena's default brightness (lighting modifiers scale from it).</summary>
        [HarmonyPatch(typeof(EnvironmentLoader), "SwitchEnvironment")]
        private static class PatchSwitchEnvironment
        {
            private static void Postfix(EnvironmentLoader __instance)
            {
                if (!AuthorableConfig.Enabled) return;
                MelonCoroutines.Start(AuthorableModifiers.ISetDefaultArenaBrightness());
            }
        }

        [HarmonyPatch(typeof(InGameUI), "GoToResultsPage")]
        private static class PatchGoToResultsPage
        {
            private static void Postfix()
            {
                AuthorableBridge.OnSongOver();
            }
        }

        [HarmonyPatch(typeof(InGameUI), "GoToFailedPage")]
        private static class PatchGoToFailedPage
        {
            private static void Postfix()
            {
                AuthorableBridge.OnSongOver();
            }
        }

#pragma warning restore IDE0051, IDE0060
    }
}