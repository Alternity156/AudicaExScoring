using System;
using System.Reflection;
using Harmony;

namespace ExScoringMod
{
    /// <summary>
    /// Mod Settings is built into ExScoring (ModSettingsPage: a "Mod Settings" section on the game's
    /// own Settings menu), so the standalone Mod Settings mod (octoberU/ModSettings, ModSettings.dll)
    /// is redundant. If it's still installed, it would turn the Party button into "Mod Settings" on
    /// every Main page entry, fighting OnlinePlayButton for that slot, and copy the whole Settings
    /// page for its own menu.
    ///
    /// Its UI.AddModSettingsButton() (the Party button takeover) and UI.Initialize() (the Settings
    /// page copy) are both skipped with a Prefix that returns false. Nothing else of it runs: its
    /// menu can only be opened from that button. The player is told in the log that the DLL can be
    /// removed.
    ///
    /// Uses the legacy Harmony (0Harmony 1.x) API — HarmonyInstance / HarmonyMethod — matching
    /// the rest of ExScoring; HarmonyLib (HarmonyX) is not available in this build. Reflection is
    /// used to find Mod Settings' UI type since ExScoring doesn't reference ModSettings.dll,
    /// matching the approach used in SongRequestBlocker.
    /// </summary>
    internal static class ModSettingsBlocker
    {
        private static bool applied;

        public static void Apply()
        {
            if (applied) return;
            applied = true;

            DebugLog.Log("[ModSettingsBlocker] The standalone Mod Settings mod (ModSettings.dll) is no longer needed: " +
                         "mod settings are on the Settings menu under \"Mod Settings\". It can be removed from the Mods folder.");

            Type ui = FindType("UI");
            if (ui == null)
            {
                DebugLog.Log("[ModSettingsBlocker] Mod Settings UI type not found; nothing to patch.");
                return;
            }

            try
            {
                HarmonyInstance harmony = HarmonyInstance.Create("ExScoring.ModSettingsBlocker");
                HarmonyMethod skip = new HarmonyMethod(typeof(ModSettingsBlocker)
                    .GetMethod(nameof(SkipPrefix), BindingFlags.Static | BindingFlags.NonPublic));

                Patch(harmony, ui, "AddModSettingsButton", skip);
                Patch(harmony, ui, "Initialize", skip);
            }
            catch (Exception e)
            {
                DebugLog.Log($"[ModSettingsBlocker] Failed to patch Mod Settings: {e.Message}");
            }
        }

        private static void Patch(HarmonyInstance harmony, Type ui, string methodName, HarmonyMethod prefix)
        {
            MethodInfo target = ui.GetMethod(methodName,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, Type.EmptyTypes, null);

            if (target == null)
            {
                DebugLog.Log($"[ModSettingsBlocker] UI.{methodName} not found; not patched.");
                return;
            }

            harmony.Patch(target, prefix, null);
            DebugLog.Log($"[ModSettingsBlocker] UI.{methodName} disabled.");
        }

        // Skips the original method.
        private static bool SkipPrefix()
        {
            return false;
        }

        private static Type FindType(string fullName)
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.GetName().Name != "ModSettings") continue; // "UI" is a common name: only theirs
                Type t = null;
                try { t = asm.GetType(fullName); }
                catch { /* ignore assemblies that can't be queried */ }
                if (t != null) return t;
            }
            return null;
        }
    }
}