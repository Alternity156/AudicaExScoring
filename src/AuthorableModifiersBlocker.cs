using System;
using System.Reflection;
using Harmony;

namespace ExScoringMod.Authorable
{
    /// <summary>
    /// Authorable Modifiers is built into ExScoring now (Options > Authorable Modifiers), so the
    /// standalone mod (Continuum's AuthorableModifiers.dll) is redundant. If it's still installed,
    /// the two would load every song's modifiers twice and fight over colours, the arena and the
    /// sky. Its whole runtime is switched off:
    ///  - every Prefix / Postfix of its Harmony patch classes (AuthorableModifiers.Hooks+*) is
    ///    skipped. A bool prefix is made to return true, so the game's original method runs (its
    ///    ScoreKeeper.GetScoreValidity prefix used to skip the game's check for every song
    ///    without modifiers);
    ///  - its OnUpdate, LoadModifierCues, OnRestart, Reset and ApplyZOffset are skipped.
    /// Its [AuthorableModifiers] page is also hidden from Mod Settings (ModSettingsPage).
    /// The log says the DLL can be removed.
    ///
    /// Legacy Harmony (0Harmony 1.x) API, like ModSettingsBlocker. The old mod is never
    /// referenced at compile time; its types are looked up only in its own assembly.
    /// </summary>
    internal static class AuthorableModifiersBlocker
    {
        private const string Tag = "[AuthorableModifiersBlocker] ";
        private const string AssemblyName = "AuthorableModifiers";

        /// <summary>True once the old DLL was found and switched off.</summary>
        public static bool Blocked { get; private set; }

        private static bool applied;

        public static void Apply()
        {
            if (applied) return;
            applied = true;

            DebugLog.Log(Tag + "The standalone AuthorableModifiers mod (AuthorableModifiers.dll) is no longer needed: " +
                         "it's built into ExScoring (Options > Authorable Modifiers, off by default). " +
                         "It has been switched off and can be removed from the Mods folder.");

            Assembly asm = FindAssembly();
            if (asm == null)
            {
                DebugLog.Log(Tag + "assembly not found; nothing to patch.");
                return;
            }

            try
            {
                HarmonyInstance harmony = HarmonyInstance.Create("ExScoring.AuthorableModifiersBlocker");
                const BindingFlags P = BindingFlags.Static | BindingFlags.NonPublic;
                HarmonyMethod skipVoid = new HarmonyMethod(typeof(AuthorableModifiersBlocker).GetMethod(nameof(SkipVoid), P));
                HarmonyMethod skipBool = new HarmonyMethod(typeof(AuthorableModifiersBlocker).GetMethod(nameof(SkipBool), P));
                int count = 0;

                // Its game hooks: nested classes of AuthorableModifiers.Hooks.
                Type hooks = asm.GetType("AuthorableModifiers.Hooks");
                if (hooks != null)
                {
                    foreach (Type nested in hooks.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        foreach (string name in new[] { "Prefix", "Postfix" })
                        {
                            MethodInfo m = nested.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                            if (m == null) continue;
                            if (m.ReturnType == typeof(void)) count += Patch(harmony, m, skipVoid);
                            else if (m.ReturnType == typeof(bool)) count += Patch(harmony, m, skipBool);
                        }
                    }
                }
                else
                {
                    DebugLog.Log(Tag + "AuthorableModifiers.Hooks not found.");
                }

                // Its own entry points.
                Type mod = asm.GetType("AuthorableModifiers.AuthorableModifiersMod");
                if (mod != null)
                {
                    const BindingFlags All = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    foreach (MethodInfo m in mod.GetMethods(All))
                    {
                        switch (m.Name)
                        {
                            case "OnUpdate":
                            case "LoadModifierCues":
                            case "OnRestart":
                            case "Reset":
                            case "ApplyZOffset":
                                if (m.ReturnType == typeof(void)) count += Patch(harmony, m, skipVoid);
                                break;
                        }
                    }
                }
                else
                {
                    DebugLog.Log(Tag + "AuthorableModifiersMod not found.");
                }

                Blocked = true;
                DebugLog.Log(Tag + count + " method(s) of the old mod disabled.");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "Failed to switch the old mod off: " + e);
            }
        }

        private static int Patch(HarmonyInstance harmony, MethodInfo target, HarmonyMethod prefix)
        {
            try
            {
                harmony.Patch(target, prefix, null);
                return 1;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "could not disable " + target.DeclaringType?.Name + "." + target.Name + ": " + e.Message);
                return 0;
            }
        }

        // Skips the original method.
        private static bool SkipVoid()
        {
            return false;
        }

        // Skips a bool-returning Harmony prefix of the old mod and returns true for it, so the
        // game's own method still runs.
        private static bool SkipBool(ref bool __result)
        {
            __result = true;
            return false;
        }

        private static Assembly FindAssembly()
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (asm.GetName().Name == AssemblyName) return asm;
                }
                catch { /* ignore assemblies that can't be queried */ }
            }
            return null;
        }
    }
}