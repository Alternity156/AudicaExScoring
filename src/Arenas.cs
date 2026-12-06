using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Custom arenas, ported from Arena Loader 0.2.6 (octo): loads Mods/Arenas/*.arena scene bundles,
    /// adds a button per arena on the native environment page, unlocks them, and fixes their shaders
    /// on load (ArenaVisuals). EX's Options > Arena replaces Arena Loader's "Customize Arena" page.
    ///
    /// Last arena: Arena Loader always forced environment1 on launch (booting straight into a
    /// custom arena softlocked the game), so the arena was never remembered. Here:
    ///  - LastArena is written only when an arena is picked on the Options environment page
    ///    (SwitchEnvironment while the OptionsMenu that built the environment buttons is showing
    ///    that page). Campaign tier switches, custom campaign arenas and AuthorableModifiers never
    ///    write it.
    ///  - Launch (ApplyBootArena, from PlayerPreferences.Awake or OnApplicationStart, whichever is
    ///    first): a built-in LastArena is written to the environment pref so the game boots into it.
    ///    A custom one is not: the game boots on environment1 and Tick switches to it with the
    ///    native runtime switch (Environment.Set + EnvironmentLoader.SwitchEnvironment, the path
    ///    CampaignFolders already uses) once the title screen or main menu is up and idle.
    ///    Doesn't need a clean quit: a crash in a custom arena still boots on environment1.
    ///
    /// If the Arena Loader mod is still installed, all of this stays off (Active false) and
    /// HasScene / LoadAllFoundArenas go to that mod through reflection, as CustomCampaigns did.
    /// </summary>
    internal static class Arenas
    {
        private const string Tag = "[Arenas] ";

        // ── Settings (own category, like PlaylistConfig) ──────────────────────
        public const string Category = "ExScoringArena";
        public static bool RestoreLastArena;
        public static string LastArena;
        public static float BloomAmount;
        private static bool configRegistered;

        public const string OptionsCategoryId = "opt_arena";
        public const string DefaultArena = "environment1";

        private static readonly HashSet<string> BuiltIn = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "environment1", "environment2", "environment3", "environment4", "environment5"
        };

        /// <summary>False when the Arena Loader mod is installed: it loads the arenas, EX stays out of its way.</summary>
        public static bool Active { get; private set; } = true;
        private static bool externalChecked;

        public static string ArenaDirectory => Path.Combine(Directory.GetParent(Application.dataPath).FullName, "Mods", "Arenas");
        public static string SkyboxDirectory => Path.Combine(ArenaDirectory, "Skyboxes");

        /// <summary>Scene names of the loaded custom arenas, in load order.</summary>
        public static readonly List<string> ArenaNames = new List<string>();
        private static readonly HashSet<string> loadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<Il2CppAssetBundle> bundles = new List<Il2CppAssetBundle>(); // kept alive, never unloaded

        // ── Launch / restore state ────────────────────────────────────────────
        private static bool bootApplied;
        private static string bootLog;                 // logged again from Init: an Awake-time call is before Config.DebugLogs is read
        private static string pendingRestore;          // custom arena to switch to once the menu is up
        private static float restoreIdleSince = -1f;
        private const float RestoreDelay = 0.75f;      // menu idle this long before switching

        // ── Options environment page ──────────────────────────────────────────
        private static OptionsMenu envMenu;            // the OptionsMenu that last built environment buttons
        private static OptionsMenu.Page envPage;
        private static bool addingCustomButtons;

        public static bool IsBuiltIn(string arena) => !string.IsNullOrEmpty(arena) && BuiltIn.Contains(arena);

        // ══════════════════════════════════════════════════════════════════════
        //  Startup
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>From Main.OnApplicationStart, before CustomCampaigns.Init (which installs reward arenas and reloads).</summary>
        public static void Init()
        {
            EnsureConfig();
            CheckExternalLoader();
            if (!Active) return;

            CreateFolders();
            LoadAllFoundArenas();
            if (bootApplied && bootLog != null) DebugLog.Log(bootLog);
            ApplyBootArena("OnApplicationStart");
        }

        private static void EnsureConfig()
        {
            if (configRegistered) return;
            configRegistered = true;
            MelonPrefs.RegisterBool(Category, nameof(RestoreLastArena), true, "Loads the last arena picked in Options when the game starts (campaign arenas aren't remembered)");
            MelonPrefs.RegisterString(Category, nameof(LastArena), "", "Last arena picked in Options");
            MelonPrefs.RegisterFloat(Category, nameof(BloomAmount), 0.5f, "Glow/bloom on custom arenas [0,3,0.1,0.5]");
            RestoreLastArena = MelonPrefs.GetBool(Category, nameof(RestoreLastArena));
            LastArena = MelonPrefs.GetString(Category, nameof(LastArena)) ?? "";
            BloomAmount = Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(BloomAmount)), 0f, 3f);
        }

        public static void UpdateRestoreLastArena(bool value)
        {
            RestoreLastArena = value;
            MelonPrefs.SetBool(Category, nameof(RestoreLastArena), value);
            MelonPrefs.SaveConfig();
        }

        public static void UpdateBloomAmount(float value)
        {
            BloomAmount = Mathf.Clamp(value, 0f, 3f);
            MelonPrefs.SetFloat(Category, nameof(BloomAmount), BloomAmount);
            MelonPrefs.SaveConfig();
            if (!IsBuiltIn(CurrentArena())) ArenaVisuals.TweakBloom(BloomAmount);
        }

        private static void SaveLastArena(string arena)
        {
            if (string.IsNullOrEmpty(arena) || arena == LastArena) return;
            LastArena = arena;
            MelonPrefs.SetString(Category, nameof(LastArena), arena);
            MelonPrefs.SaveConfig();
        }

        private static void CheckExternalLoader()
        {
            if (externalChecked) return;
            externalChecked = true;
            try
            {
                bool external = MelonHandler.Mods.Any(m =>
                    m != null && m.Assembly != null && m.Assembly.GetName().Name == "ArenaLoader");
                if (external)
                {
                    Active = false;
                    MelonLogger.Warning("[ExScoring] The Arena Loader mod is installed. EX loads custom arenas itself now; " +
                                        "remove ArenaLoader.dll from Mods to use EX's arena loading, Options > Arena and the last arena on launch. " +
                                        "EX's arena loading is off until then.");
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "checking for the Arena Loader mod failed: " + e.Message);
            }
        }

        private static void CreateFolders()
        {
            try
            {
                if (!Directory.Exists(ArenaDirectory)) Directory.CreateDirectory(ArenaDirectory);
                if (!Directory.Exists(SkyboxDirectory)) Directory.CreateDirectory(SkyboxDirectory);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "creating the arena folders failed: " + e.Message);
            }
        }

        /// <summary>Loads every .arena file not loaded yet (new files are picked up). Public: CustomCampaigns calls it after installing reward arenas.</summary>
        public static void LoadAllFoundArenas()
        {
            if (!Active)
            {
                InvokeExternal("LoadAllFoundArenas", Type.EmptyTypes, null);
                return;
            }

            string[] files;
            try
            {
                if (!Directory.Exists(ArenaDirectory)) return;
                files = Directory.GetFiles(ArenaDirectory, "*.arena", SearchOption.TopDirectoryOnly);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "reading the arena folder failed: " + e.Message);
                return;
            }

            foreach (string path in files)
            {
                if (loadedFiles.Contains(path)) continue;
                loadedFiles.Add(path); // also on failure, so a broken file isn't retried every reload
                try
                {
                    Il2CppAssetBundle bundle = Il2CppAssetBundleManager.LoadFromFile(path);
                    if (bundle == null)
                    {
                        DebugLog.Log(Tag + "couldn't load " + Path.GetFileName(path));
                        continue;
                    }
                    bundles.Add(bundle);
                    string[] scenes = bundle.GetAllScenePaths();
                    if (scenes == null) continue;
                    foreach (string scenePath in scenes)
                    {
                        string scene = Path.GetFileNameWithoutExtension(scenePath);
                        if (string.IsNullOrEmpty(scene) || ArenaNames.Contains(scene) || IsBuiltIn(scene)) continue;
                        ArenaNames.Add(scene);
                        DebugLog.Log(Tag + "loaded " + scene + " (" + Path.GetFileName(path) + ")");
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "loading " + Path.GetFileName(path) + " failed: " + e.Message);
                }
            }
        }

        /// <summary>True for a built-in arena or a loaded custom one.</summary>
        public static bool HasScene(string arena)
        {
            if (string.IsNullOrEmpty(arena)) return false;
            if (IsBuiltIn(arena)) return true;
            if (Active) return ArenaNames.Contains(arena);
            object r = InvokeExternal("HasScene", new[] { typeof(string) }, new object[] { arena });
            return r is bool b && b;
        }

        public static bool IsCustomArena(string arena) => !string.IsNullOrEmpty(arena) && ArenaNames.Contains(arena);

        // ── External Arena Loader (only while it's installed) ─────────────────
        private static Type externalType;
        private static bool externalLooked;

        private static object InvokeExternal(string name, Type[] args, object[] values)
        {
            try
            {
                if (!externalLooked)
                {
                    externalLooked = true;
                    foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        Type t = a.GetType("ArenaLoader.ArenaLoaderMod", false);
                        if (t != null) { externalType = t; break; }
                    }
                }
                MethodInfo m = externalType?.GetMethod(name, BindingFlags.Static | BindingFlags.Public, null, args, null);
                return m?.Invoke(null, values);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "Arena Loader " + name + " failed: " + e.Message);
                return null;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Launch arena
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>The key PlayerPreferences.Environment is stored under (Arena Loader used "environment_name").</summary>
        private static string EnvironmentPrefKey()
        {
            try
            {
                string k = PlayerPreferences.kEnvironmentPref;
                if (!string.IsNullOrEmpty(k)) return k;
            }
            catch { }
            return "environment_name";
        }

        /// <summary>
        /// Once, as early as possible: makes sure the game boots on a built-in arena. A built-in
        /// LastArena is booted directly; a custom one is queued for Tick. Also fixes the in-memory
        /// pref when PlayerPreferences already read a custom arena.
        /// </summary>
        internal static void ApplyBootArena(string from)
        {
            if (bootApplied || !Active) return;
            bootApplied = true;
            try
            {
                string key = EnvironmentPrefKey();
                string saved = PlayerPrefs.GetString(key, "");

                // First run: start from whatever the game had (built-in, or a custom one from Arena Loader days).
                if (string.IsNullOrEmpty(LastArena) && !string.IsNullOrEmpty(saved)) SaveLastArena(saved);

                string boot = saved;
                pendingRestore = null;
                if (RestoreLastArena && !string.IsNullOrEmpty(LastArena))
                {
                    if (IsBuiltIn(LastArena)) boot = LastArena;
                    else { boot = DefaultArena; pendingRestore = LastArena; }
                }
                else if (!string.IsNullOrEmpty(saved) && !IsBuiltIn(saved))
                {
                    boot = DefaultArena; // never boot into a custom arena
                }

                if (!string.IsNullOrEmpty(boot) && boot != saved)
                {
                    PlayerPrefs.SetString(key, boot);
                    PlayerPrefs.Save();
                }

                // PlayerPreferences already up (late call): fix its in-memory value too.
                PlayerPreferences prefs = PlayerPreferences.I;
                if (prefs != null && prefs.Environment != null)
                {
                    string mem = prefs.Environment.Get();
                    if (!IsBuiltIn(mem))
                    {
                        prefs.Environment.Set(string.IsNullOrEmpty(boot) ? DefaultArena : boot);
                    }
                    else if (!string.IsNullOrEmpty(boot) && IsBuiltIn(boot) && mem != boot && pendingRestore == null && RestoreLastArena)
                    {
                        pendingRestore = boot; // the built-in one already loaded: switch once the menu is up
                    }
                }

                bootLog = Tag + "launch (" + from + "): pref key \"" + key + "\" was \"" + saved + "\", booting \"" + boot +
                             "\", last arena \"" + LastArena + "\"" + (pendingRestore != null ? ", switching to \"" + pendingRestore + "\" once the menu is up" : "") +
                             (prefs != null ? " (PlayerPreferences already awake)" : "");
                DebugLog.Log(bootLog);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "launch arena setup failed: " + e.Message);
            }
        }

        /// <summary>Before PlayerPreferences reads its prefs, in case that's before OnApplicationStart.</summary>
        [HarmonyPatch(typeof(PlayerPreferences), "Awake")]
        private static class PlayerPreferencesAwakePatch
        {
            private static void Prefix()
            {
                try
                {
                    EnsureConfig();
                    CheckExternalLoader();
                    ApplyBootArena("PlayerPreferences.Awake");
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "PlayerPreferences.Awake prefix failed: " + e.Message);
                }
            }

            /// <summary>
            /// Backup in case the environment pref isn't the Unity PlayerPrefs key written above:
            /// whatever PlayerPreferences just read, the game must not boot into a custom arena.
            /// </summary>
            private static void Postfix(PlayerPreferences __instance)
            {
                if (!Active || __instance == null) return;
                try
                {
                    var env = __instance.Environment;
                    if (env == null) return;
                    string mem = env.Get();
                    string boot = RestoreLastArena && IsBuiltIn(LastArena) ? LastArena : null;
                    if (!IsBuiltIn(mem))
                    {
                        env.Set(boot ?? DefaultArena);
                        if (pendingRestore == null && RestoreLastArena && !string.IsNullOrEmpty(LastArena) && !IsBuiltIn(LastArena))
                            pendingRestore = LastArena;
                        DebugLog.Log(Tag + "PlayerPreferences read the custom arena \"" + mem + "\" (pref \"" + env.mName + "\"), booting " + env.Get() + " instead");
                    }
                    else if (boot != null && mem != boot)
                    {
                        env.Set(boot);
                        DebugLog.Log(Tag + "PlayerPreferences read \"" + mem + "\" (pref \"" + env.mName + "\"), booting the last arena " + boot + " instead");
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "PlayerPreferences.Awake postfix failed: " + e.Message);
                }
            }
        }

        /// <summary>From Main.OnUpdate: the queued arena switch, once the title screen / main menu is up and idle.</summary>
        public static void Tick()
        {
            if (!Active || pendingRestore == null) return;
            try
            {
                MenuState.State state = MenuState.GetState();
                EnvironmentLoader loader = EnvironmentLoader.I;
                PlayerPreferences prefs = PlayerPreferences.I;
                bool ready = ExScoring.gameHasLoaded
                             && (state == MenuState.State.TitleScreen || state == MenuState.State.MainPage)
                             && loader != null && prefs != null && prefs.Environment != null
                             && !loader.IsSwitching();
                if (!ready) { restoreIdleSince = -1f; return; }
                if (restoreIdleSince < 0f) { restoreIdleSince = Time.unscaledTime; return; }
                if (Time.unscaledTime - restoreIdleSince < RestoreDelay) return;

                string target = pendingRestore;
                pendingRestore = null;
                restoreIdleSince = -1f;

                if (!HasScene(target))
                {
                    DebugLog.Log(Tag + "last arena \"" + target + "\" isn't loaded (file missing?), staying on " + prefs.Environment.Get());
                    return;
                }
                if (prefs.Environment.Get() == target) return;

                prefs.Environment.Set(target);
                loader.SwitchEnvironment();
                DebugLog.Log(Tag + "switched to the last arena: " + target + " (pref \"" + prefs.Environment.mName + "\")");
            }
            catch (Exception e)
            {
                pendingRestore = null;
                DebugLog.Log(Tag + "restoring the last arena failed: " + e.Message);
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Options environment page
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Remembers which OptionsMenu page holds the environment buttons, and adds a button per
        /// custom arena after environment5 (locked or not), alternating columns like Arena Loader.
        /// </summary>
        [HarmonyPatch(typeof(OptionsMenu), "AddEnvButton", new Type[] { typeof(int), typeof(string), typeof(string) })]
        private static class AddEnvButtonPatch
        {
            private static void Postfix(OptionsMenu __instance, int col, string buttonLabel, string envString)
            {
                if (!Active || __instance == null) return;
                try
                {
                    envMenu = __instance;
                    envPage = __instance.mPage;

                    if (addingCustomButtons || envString != "environment5") return;
                    addingCustomButtons = true;
                    try
                    {
                        int column = 1;
                        foreach (string arena in ArenaNames.ToList())
                        {
                            __instance.AddEnvButton(column, arena, arena);
                            column = column == 1 ? 0 : 1;
                        }
                    }
                    finally
                    {
                        addingCustomButtons = false;
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "adding the arena buttons failed: " + e.Message);
                }
            }
        }

        /// <summary>True while the environment page of the OptionsMenu that built the environment buttons is showing.</summary>
        private static bool OnOptionsEnvironmentPage()
        {
            try
            {
                if (envMenu == null || envMenu.gameObject == null) return false;
                if (!envMenu.gameObject.activeInHierarchy) return false;
                if (envMenu.mPage != envPage) return false;
                MenuState.State state = MenuState.GetState();
                return state != MenuState.State.Launching && state != MenuState.State.Launched;
            }
            catch
            {
                envMenu = null; // destroyed with the menu scene
                return false;
            }
        }

        /// <summary>An arena picked in Options is the one remembered. Every other switch (campaign, AuthorableModifiers, our restore) isn't.</summary>
        [HarmonyPatch(typeof(EnvironmentLoader), "SwitchEnvironment")]
        private static class SwitchEnvironmentPatch
        {
            private static void Postfix(EnvironmentLoader __instance)
            {
                if (!Active || __instance == null) return;
                try
                {
                    if (!OnOptionsEnvironmentPage()) return;
                    string arena = __instance.mNewEnvironment;
                    if (string.IsNullOrEmpty(arena)) return;
                    pendingRestore = null; // the player's own pick wins over a restore still queued
                    if (arena == LastArena) return;
                    SaveLastArena(arena);
                    DebugLog.Log(Tag + "arena picked in Options, remembered: " + arena);
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "remembering the arena failed: " + e.Message);
                }
            }
        }

        /// <summary>Custom arenas are always unlocked (Arena Loader did the same). CustomCampaigns' later postfix (Priority.Last) locks unearned reward arenas.</summary>
        [HarmonyPatch(typeof(CampaignStructure), "IsUnlocked", new Type[] { typeof(CampaignStructure.UnlockType), typeof(string) })]
        private static class IsUnlockedPatch
        {
            private static void Postfix(CampaignStructure.UnlockType unlockType, string unlockName, ref bool __result)
            {
                if (!Active || __result || unlockType != CampaignStructure.UnlockType.Venue) return;
                if (IsCustomArena(unlockName)) __result = true;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Scenes
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>From Main.OnSceneWasLoaded. Custom arena scenes come from bundles (build index -1).</summary>
        public static void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            if (!Active) return;
            try
            {
                if (buildIndex < 0 && IsCustomArena(sceneName))
                {
                    DebugLog.Log(Tag + "custom arena loaded: " + sceneName);
                    ArenaVisuals.OnCustomArenaLoaded();
                }
                else if (IsBuiltIn(sceneName))
                {
                    ArenaVisuals.OnBuiltInArenaLoaded();
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "scene load handling failed: " + e.Message);
            }
        }

        /// <summary>The arena currently selected (PlayerPreferences.Environment), or null.</summary>
        public static string CurrentArena()
        {
            try
            {
                PlayerPreferences prefs = PlayerPreferences.I;
                return prefs != null && prefs.Environment != null ? prefs.Environment.Get() : null;
            }
            catch { return null; }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Options > Arena (GlobalOptions category)
        // ══════════════════════════════════════════════════════════════════════

        public static void BuildOptions()
        {
            if (!Active)
            {
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Arena Loader mod detected"));
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateButton(0, "Remove ArenaLoader.dll",
                    () => { },
                    "EX loads custom arenas itself now. Remove ArenaLoader.dll from your Mods folder and restart to use these options and the last arena on launch."));
                return;
            }

            // ── Arenas ────────────────────────────────────────────────
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Arenas"));
            var restoreToggle = OptionsMenuClone.CreateToggle(0, "Load Last Arena On Launch",
                () => RestoreLastArena,
                v => UpdateRestoreLastArena(v),
                "Starts the game in the last arena you picked in Customize. Arenas the campaign switches you to aren't remembered.");
            var reloadArenas = OptionsMenuClone.CreateButton(1, "Reload Arena Folder",
                () =>
                {
                    int before = ArenaNames.Count;
                    LoadAllFoundArenas();
                    DebugLog.Log(Tag + "arena folder reloaded: " + (ArenaNames.Count - before) + " new");
                },
                "Loads new .arena files from Audica\\Mods\\Arenas. They show up in Customize the next time it opens.");
            OptionsMenuClone.AddRow(restoreToggle, reloadArenas);

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateWideSlider("Bloom",
                () => BloomAmount,
                v => UpdateBloomAmount(v),
                0f, 3f, 0.1f, 0.5f, "N1",
                "How much custom arenas glow. Built-in arenas aren't affected."));

            // ── Skybox ────────────────────────────────────────────────
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Skybox"));
            var rotation = OptionsMenuClone.CreateSlider(0, "Rotation",
                () => ArenaVisuals.SkyboxRotation,
                v => ArenaVisuals.SetSkyboxRotation(v),
                0f, 355f, 5f, 0f,
                v => v.ToString("N0") + "°",
                "Turns the current arena's sky. Resets when another arena loads.");
            var brightness = OptionsMenuClone.CreateSlider(1, "Brightness",
                () => ArenaVisuals.SkyboxExposure,
                v => ArenaVisuals.SetSkyboxExposure(v),
                0f, 1f, 0.05f, 1f,
                v => (v * 100f).ToString("N0") + "%",
                "The current arena's sky brightness. Resets when another arena loads.");
            OptionsMenuClone.AddRow(rotation, brightness);

            var reflection = OptionsMenuClone.CreateSlider(0, "Reflection",
                () => ArenaVisuals.SkyboxReflection,
                v => ArenaVisuals.SetSkyboxReflection(v),
                0f, 1f, 0.05f, 1f,
                v => (v * 100f).ToString("N0") + "%",
                "How strongly the sky reflects on the arena. Resets when another arena loads.");
            OptionsMenuClone.AddRow(reflection);

            // ── Custom skybox ─────────────────────────────────────────
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Custom Skybox"));
            ArenaVisuals.EnsureSkyboxes();
            string[] names = ArenaVisuals.SkyboxNames();
            if (names.Length == 0) names = new[] { "Skybox folder is empty" };
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateCycle(0, "Custom Skybox", names,
                () => ArenaVisuals.SkyboxIndex,
                v => ArenaVisuals.SkyboxIndex = v,
                0,
                "Skybox to apply. Make your own from 6 images (_Top, _Bottom, _Front, _Back, _Left, _Right) in a folder under Audica\\Mods\\Arenas\\Skyboxes."));

            var apply = OptionsMenuClone.CreateButton(0, "Apply Skybox",
                () => ArenaVisuals.ApplySelectedSkybox(),
                "Puts the selected skybox on the current arena. Load another arena to get the original sky back.");
            var reloadSkyboxes = OptionsMenuClone.CreateButton(1, "Reload Skybox Folder",
                () =>
                {
                    ArenaVisuals.LoadSkyboxes();
                    GlobalOptions.RedrawIfShowing(OptionsCategoryId);
                },
                "Reloads the skybox folder. Only needed while you're making skyboxes.");
            OptionsMenuClone.AddRow(apply, reloadSkyboxes);
        }
    }
}