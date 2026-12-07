using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Harmony;
using MelonLoader;
using UnhollowerRuntimeLib;
using UnityEngine;
using UnityEngine.PostProcessing;

namespace ExScoringMod
{
    /// <summary>
    /// Options > Graphics (ex SteamFrame mod): lets the player lower the headset's rendering cost.
    /// Every setting defaults to the game's own look; the player opts into each downgrade.
    ///
    /// Applies to the headset camera(s), the post-processing profile and the arena's ambient
    /// particle fields. Safe to call any number of times: the game's original values are captured
    /// the first time something is touched, so turning a setting back off restores exactly what
    /// the game had. Nothing is touched at all until a setting is moved off its default.
    ///
    /// Re-applied on every MenuState change, one second after a song starts and one frame after
    /// a scene loads (arenas bring their own cameras, profiles and particles).
    ///
    /// Prefs are hidden (empty description) "Graphics_*" entries in the ExScoring category, edited
    /// only from this page. On first launch, values from the old [SteamFrame] section of
    /// MelonPreferences.cfg are imported once. If SteamFrame.dll is still installed, this whole
    /// feature stays off so the two don't fight over the same objects.
    /// </summary>
    internal static class GraphicsOptions
    {
        public const string CategoryId = "opt_graphics";
        private const string P = "Graphics_";
        private const string Tag = "[Graphics] ";

        // ── Settings ──────────────────────────────────────────────────────────

        public const int MsaaGameDefault = 0;
        public const int Msaa2x = 1;
        public const int MsaaOff = 2;
        private static readonly string[] MsaaOptions = { "Game Default", "2x", "Off" };

        public static int MsaaMode = MsaaGameDefault;
        public static bool DisableHDR;
        public static bool DisablePostProcessing;
        public static bool DisableBloom;
        public static bool DisableColorGrading;
        public static bool UsePS4Profile;
        public static bool HideAmbientParticles;

        /// <summary>False while the old SteamFrame mod is installed.</summary>
        public static bool Active = true;

        /// <summary>Set the first time any setting is off its default. Until then Apply does
        /// nothing, so players who never open the page get the untouched game.</summary>
        private static bool touched;

        // Particle systems hidden by HideAmbientParticles, matched by exact GameObject name.
        // From the Env5 arena dump.
        private static readonly string[] AmbientParticleNames =
        {
            "FxAmbientDust",
            "star_particles",
        };

        // ── Originals, keyed by Il2Cpp object pointer ──
        private static int? originalQualityMsaa;
        private static readonly Dictionary<IntPtr, bool> originalCameraMsaa = new Dictionary<IntPtr, bool>();
        private static readonly Dictionary<IntPtr, bool> originalCameraHdr = new Dictionary<IntPtr, bool>();
        private static readonly Dictionary<IntPtr, bool> originalBehaviourEnabled = new Dictionary<IntPtr, bool>();
        private static readonly Dictionary<IntPtr, PostProcessingProfile> originalBehaviourProfile = new Dictionary<IntPtr, PostProcessingProfile>();
        private static readonly Dictionary<IntPtr, bool> originalBloom = new Dictionary<IntPtr, bool>();
        private static readonly Dictionary<IntPtr, bool> originalColorGrading = new Dictionary<IntPtr, bool>();
        private static readonly List<GameObject> hiddenParticleObjects = new List<GameObject>();

        private static bool IsAllDefault =>
            MsaaMode == MsaaGameDefault && !DisableHDR && !DisablePostProcessing && !DisableBloom
            && !DisableColorGrading && !UsePS4Profile && !HideAmbientParticles;

        // ════════════════════════════════════════════════════════════
        //  Prefs
        // ════════════════════════════════════════════════════════════

        /// <summary>From Config.RegisterConfig, before Load.</summary>
        public static void Register()
        {
            string c = Config.Category;
            MelonPrefs.RegisterInt(c, P + "Msaa", MsaaGameDefault, "");
            MelonPrefs.RegisterBool(c, P + "DisableHDR", false, "");
            MelonPrefs.RegisterBool(c, P + "DisablePostProcessing", false, "");
            MelonPrefs.RegisterBool(c, P + "DisableBloom", false, "");
            MelonPrefs.RegisterBool(c, P + "DisableColorGrading", false, "");
            MelonPrefs.RegisterBool(c, P + "UsePS4Profile", false, "");
            MelonPrefs.RegisterBool(c, P + "HideAmbientParticles", false, "");
            MelonPrefs.RegisterBool(c, P + "SteamFrameImported", false, "");

            CheckSteamFrameMod();
            ImportSteamFrameSettings();
        }

        /// <summary>From Config.OnModSettingsApplied. Only reads: applying happens on the next
        /// MenuState change, or straight away when changed from the page.</summary>
        public static void Load()
        {
            string c = Config.Category;
            MsaaMode = Mathf.Clamp(MelonPrefs.GetInt(c, P + "Msaa"), MsaaGameDefault, MsaaOff);
            DisableHDR = MelonPrefs.GetBool(c, P + "DisableHDR");
            DisablePostProcessing = MelonPrefs.GetBool(c, P + "DisablePostProcessing");
            DisableBloom = MelonPrefs.GetBool(c, P + "DisableBloom");
            DisableColorGrading = MelonPrefs.GetBool(c, P + "DisableColorGrading");
            UsePS4Profile = MelonPrefs.GetBool(c, P + "UsePS4Profile");
            HideAmbientParticles = MelonPrefs.GetBool(c, P + "HideAmbientParticles");
        }

        private static void SaveBool(string name, bool value)
        {
            MelonPrefs.SetBool(Config.Category, P + name, value);
            MelonPrefs.SaveConfig();
            Apply("settings changed");
        }

        private static void SaveMsaa(int mode)
        {
            MsaaMode = Mathf.Clamp(mode, MsaaGameDefault, MsaaOff);
            MelonPrefs.SetInt(Config.Category, P + "Msaa", MsaaMode);
            MelonPrefs.SaveConfig();
            Apply("settings changed");
        }

        private static void RestoreDefaults()
        {
            MsaaMode = MsaaGameDefault;
            DisableHDR = false;
            DisablePostProcessing = false;
            DisableBloom = false;
            DisableColorGrading = false;
            UsePS4Profile = false;
            HideAmbientParticles = false;

            string c = Config.Category;
            MelonPrefs.SetInt(c, P + "Msaa", MsaaMode);
            MelonPrefs.SetBool(c, P + "DisableHDR", false);
            MelonPrefs.SetBool(c, P + "DisablePostProcessing", false);
            MelonPrefs.SetBool(c, P + "DisableBloom", false);
            MelonPrefs.SetBool(c, P + "DisableColorGrading", false);
            MelonPrefs.SetBool(c, P + "UsePS4Profile", false);
            MelonPrefs.SetBool(c, P + "HideAmbientParticles", false);
            MelonPrefs.SaveConfig();

            Apply("restore defaults");
            GlobalOptions.RedrawIfShowing(CategoryId);
        }

        // ── SteamFrame mod ────────────────────────────────────────────────────

        private static void CheckSteamFrameMod()
        {
            try
            {
                bool installed = MelonHandler.Mods.Any(m =>
                    m != null && m.Assembly != null && m.Assembly.GetName().Name == "SteamFrame");
                if (installed)
                {
                    Active = false;
                    MelonLogger.Warning("[ExScoring] The SteamFrame mod is installed. Its settings are now in EX under Options > Graphics; " +
                                        "remove SteamFrame.dll from Mods to use them. EX's Graphics options are off until then.");
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "checking for the SteamFrame mod failed: " + e.Message);
            }
        }

        /// <summary>
        /// Once: copies the old SteamFrame mod's values from its [SteamFrame] section of
        /// MelonPreferences.cfg. Read straight from the file so the SteamFrame category is never
        /// registered (it would be saved back and listed in Mod Settings). Marked done when the
        /// file was read, whether or not the section was there.
        /// </summary>
        private static void ImportSteamFrameSettings()
        {
            string c = Config.Category;
            if (MelonPrefs.GetBool(c, P + "SteamFrameImported")) return;

            Dictionary<string, string> values;
            try
            {
                string path = Path.Combine(Application.dataPath, "..", "UserData", "MelonPreferences.cfg");
                values = ReadCfgSection(path, "SteamFrame");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "reading the SteamFrame settings failed: " + e.Message);
                return; // try again next launch
            }

            if (values != null && values.Count > 0)
            {
                if (values.TryGetValue("MsaaLevel", out string msaaText) && int.TryParse(msaaText, out int level))
                {
                    int mode = level <= 1 ? MsaaOff : (level <= 3 ? Msaa2x : MsaaGameDefault);
                    MelonPrefs.SetInt(c, P + "Msaa", mode);
                }
                ImportBool(values, "DisableHDR");
                ImportBool(values, "DisablePostProcessing");
                ImportBool(values, "DisableBloom");
                ImportBool(values, "DisableColorGrading");
                ImportBool(values, "UsePS4Profile");
                ImportBool(values, "HideAmbientParticles");
                DebugLog.Log(Tag + "Imported " + values.Count + " SteamFrame setting(s)");
            }

            MelonPrefs.SetBool(c, P + "SteamFrameImported", true);
            MelonPrefs.SaveConfig();
        }

        private static void ImportBool(Dictionary<string, string> values, string name)
        {
            if (!values.TryGetValue(name, out string text)) return;
            if (bool.TryParse(text, out bool value))
                MelonPrefs.SetBool(Config.Category, P + name, value);
        }

        /// <summary>Key/value lines of one [section] of a TOML cfg file, or null if the file or
        /// section isn't there.</summary>
        private static Dictionary<string, string> ReadCfgSection(string path, string section)
        {
            if (!File.Exists(path)) return null;

            Dictionary<string, string> result = null;
            bool inSection = false;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                if (line.StartsWith("["))
                {
                    inSection = line == "[" + section + "]";
                    if (inSection && result == null) result = new Dictionary<string, string>();
                    continue;
                }
                if (!inSection) continue;

                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().Trim('"');
                string value = line.Substring(eq + 1).Trim().Trim('"');
                result[key] = value;
            }
            return result;
        }

        // ════════════════════════════════════════════════════════════
        //  Options page
        // ════════════════════════════════════════════════════════════

        public static void BuildPage()
        {
            if (!Active)
            {
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Graphics <size=60%>off: remove SteamFrame.dll from Mods to use these</size>"));
                return;
            }

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Rendering <size=60%>lower these for better performance</size>"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateCycle(0, "Anti-Aliasing", MsaaOptions,
                    () => MsaaMode,
                    v => SaveMsaa(v),
                    MsaaGameDefault,
                    "Anti-aliasing (MSAA) for the headset view. Game Default is 4x; 2x and Off are cheaper but edges look more jagged"),
                OptionsMenuClone.CreateToggle(1, "Disable HDR", () => DisableHDR,
                    v => { DisableHDR = v; SaveBool("DisableHDR", v); },
                    "Renders the headset view without HDR. Cheaper, but bloom looks flatter"));

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Post-Processing"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Disable Post-Processing", () => DisablePostProcessing,
                    v => { DisablePostProcessing = v; SaveBool("DisablePostProcessing", v); },
                    "Turns off all post-processing on the headset view (bloom and color grading)"),
                OptionsMenuClone.CreateToggle(1, "Use PS4 Profile", () => UsePS4Profile,
                    v => { UsePS4Profile = v; SaveBool("UsePS4Profile", v); },
                    "Uses the game's lighter leftover PS4 post-processing profile instead of the PC one"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Disable Bloom", () => DisableBloom,
                    v => { DisableBloom = v; SaveBool("DisableBloom", v); },
                    "Turns off bloom only (overrides Options > Arena > Bloom)"),
                OptionsMenuClone.CreateToggle(1, "Disable Color Grading", () => DisableColorGrading,
                    v => { DisableColorGrading = v; SaveBool("DisableColorGrading", v); },
                    "Turns off color grading only"));

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Environment"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Hide Ambient Particles", () => HideAmbientParticles,
                    v => { HideAmbientParticles = v; SaveBool("HideAmbientParticles", v); },
                    "Hides large ambient particle fields (dust, star fields) in arenas"),
                OptionsMenuClone.CreateButton(1, "Restore Defaults", RestoreDefaults,
                    "Puts every graphics setting back to the game's own look"));
        }

        // ════════════════════════════════════════════════════════════
        //  Apply
        // ════════════════════════════════════════════════════════════

        public static void Apply(string reason)
        {
            if (!Active) return;
            if (!touched)
            {
                if (IsAllDefault) return;
                touched = true;
            }

            try { ApplyQualityMsaa(); }
            catch (Exception e) { MelonLogger.LogError(Tag + "MSAA: " + e); }

            List<Camera> cameras = null;
            try { cameras = GetHeadsetCameras(); }
            catch (Exception e) { MelonLogger.LogError(Tag + "Finding headset cameras: " + e); }

            if (cameras != null)
            {
                foreach (Camera cam in cameras)
                {
                    try { ApplyCamera(cam); }
                    catch (Exception e) { MelonLogger.LogError(Tag + "Camera " + cam.name + ": " + e); }

                    try { ApplyPostProcessing(cam); }
                    catch (Exception e) { MelonLogger.LogError(Tag + "Post-processing on " + cam.name + ": " + e); }
                }
            }

            try { ApplyAmbientParticles(); }
            catch (Exception e) { MelonLogger.LogError(Tag + "Ambient particles: " + e); }

            DebugLog.Log(Tag + "Applied (" + reason + "): " + Summary()
                + " | headset cameras=" + (cameras == null ? 0 : cameras.Count));
        }

        private static string Summary()
        {
            return "MSAA=" + MsaaOptions[MsaaMode]
                + " HDR=" + (DisableHDR ? "off" : "on")
                + " PostProc=" + (DisablePostProcessing ? "off" : "on")
                + " Bloom=" + (DisableBloom ? "off" : "on")
                + " ColorGrading=" + (DisableColorGrading ? "off" : "on")
                + " PS4Profile=" + (UsePS4Profile ? "on" : "off")
                + " AmbientParticles=" + (HideAmbientParticles ? "hidden" : "shown");
        }

        // ── Cameras ───────────────────────────────────────────────────────────

        /// <summary>
        /// The cameras rendering to the headset: enabled, active, with a stereo target and no
        /// render texture. The spectator camera targets no eye, and EX's own preview cameras
        /// (spectator window, avatar preview) render to textures, so they're left alone.
        /// </summary>
        private static List<Camera> GetHeadsetCameras()
        {
            var result = new List<Camera>();
            var objs = Resources.FindObjectsOfTypeAll(Il2CppType.Of<Camera>());
            for (int i = 0; i < objs.Length; i++)
            {
                Camera cam = objs[i].TryCast<Camera>();
                if (cam == null || !cam.gameObject.scene.IsValid()) continue;
                if (!cam.enabled || !cam.gameObject.activeInHierarchy) continue;
                if (cam.stereoTargetEye == StereoTargetEyeMask.None) continue;
                if (cam.targetTexture != null) continue;
                result.Add(cam);
            }
            return result;
        }

        /// <summary>Game Default leaves QualitySettings alone (restoring it if we changed it);
        /// 2x and Off set it, remembering the game's value first.</summary>
        private static void ApplyQualityMsaa()
        {
            if (MsaaMode == MsaaGameDefault)
            {
                if (originalQualityMsaa.HasValue)
                {
                    QualitySettings.antiAliasing = originalQualityMsaa.Value;
                    DebugLog.Log(Tag + "QualitySettings.antiAliasing restored to " + originalQualityMsaa.Value);
                    originalQualityMsaa = null;
                }
                return;
            }

            if (!originalQualityMsaa.HasValue) originalQualityMsaa = QualitySettings.antiAliasing;
            int wanted = MsaaMode == Msaa2x ? 2 : 0;
            if (QualitySettings.antiAliasing != wanted)
            {
                QualitySettings.antiAliasing = wanted;
                DebugLog.Log(Tag + "QualitySettings.antiAliasing = " + wanted);
            }
        }

        private static void ApplyCamera(Camera cam)
        {
            IntPtr ptr = cam.Pointer;

            if (!originalCameraMsaa.ContainsKey(ptr)) originalCameraMsaa[ptr] = cam.allowMSAA;
            if (!originalCameraHdr.ContainsKey(ptr)) originalCameraHdr[ptr] = cam.allowHDR;

            bool wantMsaa = MsaaMode != MsaaOff && originalCameraMsaa[ptr];
            bool wantHdr = !DisableHDR && originalCameraHdr[ptr];

            if (cam.allowMSAA != wantMsaa) cam.allowMSAA = wantMsaa;
            if (cam.allowHDR != wantHdr) cam.allowHDR = wantHdr;
        }

        // ── Post-processing ───────────────────────────────────────────────────

        private static void ApplyPostProcessing(Camera cam)
        {
            PostProcessingBehaviour behaviour = cam.GetComponent<PostProcessingBehaviour>();
            if (behaviour == null) return;
            IntPtr ptr = behaviour.Pointer;

            // Whole stack on/off.
            if (!originalBehaviourEnabled.ContainsKey(ptr)) originalBehaviourEnabled[ptr] = behaviour.enabled;
            bool wantEnabled = !DisablePostProcessing && originalBehaviourEnabled[ptr];
            if (behaviour.enabled != wantEnabled) behaviour.enabled = wantEnabled;

            // PC profile or the leftover PS4 one. The PC profile is remembered whenever the
            // camera holds something other than the PS4 profile, so arena changes are followed.
            PostProcessingProfile ps4Profile = null;
            MobilePostprocDisabler disabler = cam.GetComponent<MobilePostprocDisabler>();
            if (disabler != null) ps4Profile = disabler.PS4profile;

            PostProcessingProfile current = behaviour.profile;
            if (current != null && (ps4Profile == null || current.Pointer != ps4Profile.Pointer))
                originalBehaviourProfile[ptr] = current;

            originalBehaviourProfile.TryGetValue(ptr, out PostProcessingProfile pcProfile);

            PostProcessingProfile wanted = (UsePS4Profile && ps4Profile != null) ? ps4Profile : pcProfile;
            if (wanted != null && (current == null || current.Pointer != wanted.Pointer))
            {
                behaviour.profile = wanted;
                DebugLog.Log(Tag + cam.name + " post-processing profile = " + wanted.name);
            }
            if (UsePS4Profile && ps4Profile == null)
                DebugLog.Log(Tag + "Use PS4 Profile is on, but " + cam.name + " has no PS4 profile");

            // Individual effects on whichever profile is now active. Profiles are shared assets,
            // so this also affects the spectator camera, which uses the same one.
            PostProcessingProfile active = behaviour.profile;
            if (active == null) return;
            IntPtr profilePtr = active.Pointer;

            if (!originalBloom.ContainsKey(profilePtr)) originalBloom[profilePtr] = active.bloom.enabled;
            if (!originalColorGrading.ContainsKey(profilePtr)) originalColorGrading[profilePtr] = active.colorGrading.enabled;

            bool wantBloom = !DisableBloom && originalBloom[profilePtr];
            bool wantColorGrading = !DisableColorGrading && originalColorGrading[profilePtr];

            if (active.bloom.enabled != wantBloom) active.bloom.enabled = wantBloom;
            if (active.colorGrading.enabled != wantColorGrading) active.colorGrading.enabled = wantColorGrading;
        }

        // ── Particles ─────────────────────────────────────────────────────────

        private static void ApplyAmbientParticles()
        {
            if (!HideAmbientParticles)
            {
                RestoreHiddenParticles();
                return;
            }

            var objs = Resources.FindObjectsOfTypeAll(Il2CppType.Of<ParticleSystem>());
            for (int i = 0; i < objs.Length; i++)
            {
                ParticleSystem ps = objs[i].TryCast<ParticleSystem>();
                if (ps == null || !ps.gameObject.scene.IsValid()) continue;

                GameObject go = ps.gameObject;
                if (!go.activeSelf || !IsAmbientParticleName(go.name)) continue;

                go.SetActive(false);
                hiddenParticleObjects.Add(go);
                DebugLog.Log(Tag + "Hid particle system " + GetPath(go.transform));
            }
        }

        private static void RestoreHiddenParticles()
        {
            if (hiddenParticleObjects.Count == 0) return;

            foreach (GameObject go in hiddenParticleObjects)
            {
                try
                {
                    if (go != null) go.SetActive(true);
                }
                catch (Exception)
                {
                    // Object was unloaded with its arena; nothing to restore.
                }
            }
            DebugLog.Log(Tag + "Restored " + hiddenParticleObjects.Count + " hidden particle systems");
            hiddenParticleObjects.Clear();
        }

        private static bool IsAmbientParticleName(string name)
        {
            foreach (string n in AmbientParticleNames)
                if (name == n) return true;
            return false;
        }

        private static string GetPath(Transform t)
        {
            string path = t.name;
            while (t.parent != null)
            {
                t = t.parent;
                path = t.name + "/" + path;
            }
            return path;
        }

        // ════════════════════════════════════════════════════════════
        //  Triggers
        // ════════════════════════════════════════════════════════════

        /// <summary>From Main.OnSceneWasLoaded: arenas swapped from the menus don't change
        /// MenuState, so re-apply once the new scene's objects are awake.</summary>
        public static void OnSceneWasLoaded()
        {
            if (!Active || (!touched && IsAllDefault)) return;
            MelonCoroutines.Start(ApplyNextFrame());
        }

        private static IEnumerator ApplyNextFrame()
        {
            yield return null;
            Apply("scene loaded");
        }

        private static IEnumerator ApplyAfterSongStart()
        {
            yield return new WaitForSeconds(1f);
            Apply("song start (delayed)");
        }

        [HarmonyPatch(typeof(MenuState), "SetState", new Type[] { typeof(MenuState.State) })]
        private static class GraphicsSetStatePatch
        {
            private static MenuState.State lastState;

            private static void Postfix(MenuState.State state)
            {
                bool songStarting = state == MenuState.State.Launched && lastState != MenuState.State.Launched;
                lastState = state;

                // Arenas can load their own cameras and post-processing, so re-apply on every
                // state change. Cheap: a handful of camera and particle lookups.
                Apply("menu state " + state);

                // Once more when the arena has had a moment to finish setting itself up.
                if (songStarting && Active && touched)
                    MelonCoroutines.Start(ApplyAfterSongStart());
            }
        }
    }
}