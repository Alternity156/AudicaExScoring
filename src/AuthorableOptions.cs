using System;
using System.Globalization;
using System.IO;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod.Authorable
{
    /// <summary>
    /// Settings for the built-in Authorable Modifiers (ex Continuum's AuthorableModifiers mod) and
    /// its Options page ("Authorable Modifiers", in the song list Options and on the Settings menu).
    ///
    /// Prefs live in their own MelonPreferences category, ExScoringAuthorable, so Mod Settings
    /// hides them (every "ExScoring*" category is). The whole feature is off by default.
    ///
    /// The first time this runs, the sub-options (not the main switch) are copied once from the old
    /// [AuthorableModifiers] section of UserData/MelonPreferences.cfg, if there is one. The file is
    /// read as text so the old category isn't created again when the old DLL is gone.
    /// </summary>
    internal static class AuthorableConfig
    {
        public const string Category = "ExScoringAuthorable";
        public const string CategoryId = "opt_authorable";
        private const string OldCategory = "AuthorableModifiers";
        private const string Tag = "[Authorable] ";

        public static bool Enabled;
        public static bool EnableColorChange;
        public static bool EnableFlashingLights;
        public static bool EnableArenaRotation;
        public static bool EnableArenaManipulation;
        public static bool EnablePsychedelia;
        public static bool EnableSkyboxColorChange;
        public static bool EnableSpeedSlowdowns;
        public static bool HideWarning;
        public static float Intensity = 1f;

        private const float MinIntensity = 0.1f;
        private const float MaxIntensity = 1f;

        // ══════════════════════════════════════════════════════════════════
        //  Prefs
        // ══════════════════════════════════════════════════════════════════

        public static void Register()
        {
            MelonPrefs.RegisterBool(Category, nameof(Enabled), false, "Plays the modifiers custom maps carry (modifiers.json)");
            MelonPrefs.RegisterBool(Category, nameof(EnableColorChange), true, "Maps can change your target colours");
            MelonPrefs.RegisterBool(Category, nameof(EnableFlashingLights), true, "Maps can use brightness changes and flashing lights");
            MelonPrefs.RegisterBool(Category, nameof(EnableArenaRotation), true, "Maps can rotate the sky");
            MelonPrefs.RegisterBool(Category, nameof(EnableArenaManipulation), true, "Maps can move, scale and spin the arena");
            MelonPrefs.RegisterBool(Category, nameof(EnablePsychedelia), true, "Maps can use Psychedelia");
            MelonPrefs.RegisterBool(Category, nameof(EnableSkyboxColorChange), true, "Maps can tint the sky");
            MelonPrefs.RegisterBool(Category, nameof(EnableSpeedSlowdowns), false, "Maps can slow the song down (those runs aren't uploaded)");
            MelonPrefs.RegisterBool(Category, nameof(HideWarning), false, "Hides the flashing lights / rotating arena warning before a song");
            MelonPrefs.RegisterFloat(Category, nameof(Intensity), 1f, "How intense lighting modifiers are");
            MelonPrefs.RegisterBool(Category, "ImportedOldSettings", false, "");

            if (!MelonPrefs.GetBool(Category, "ImportedOldSettings"))
            {
                ImportOldSettings();
                MelonPrefs.SetBool(Category, "ImportedOldSettings", true);
                MelonPrefs.SaveConfig();
            }

            Load();
        }

        private static void Load()
        {
            Enabled = MelonPrefs.GetBool(Category, nameof(Enabled));
            EnableColorChange = MelonPrefs.GetBool(Category, nameof(EnableColorChange));
            EnableFlashingLights = MelonPrefs.GetBool(Category, nameof(EnableFlashingLights));
            EnableArenaRotation = MelonPrefs.GetBool(Category, nameof(EnableArenaRotation));
            EnableArenaManipulation = MelonPrefs.GetBool(Category, nameof(EnableArenaManipulation));
            EnablePsychedelia = MelonPrefs.GetBool(Category, nameof(EnablePsychedelia));
            EnableSkyboxColorChange = MelonPrefs.GetBool(Category, nameof(EnableSkyboxColorChange));
            EnableSpeedSlowdowns = MelonPrefs.GetBool(Category, nameof(EnableSpeedSlowdowns));
            HideWarning = MelonPrefs.GetBool(Category, nameof(HideWarning));
            Intensity = Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(Intensity)), MinIntensity, MaxIntensity);
        }

        private static void SaveBool(string name, bool value)
        {
            MelonPrefs.SetBool(Category, name, value);
            MelonPrefs.SaveConfig();
        }

        private static void SaveFloat(string name, float value)
        {
            MelonPrefs.SetFloat(Category, name, value);
            MelonPrefs.SaveConfig();
        }

        public static void SetEnabled(bool value)
        {
            if (Enabled == value) return;
            Enabled = value;
            SaveBool(nameof(Enabled), value);
            DebugLog.Log(Tag + (value ? "enabled" : "disabled"));
            if (!value) AuthorableModifiers.OnDisabled();
        }

        /// <summary>
        /// Copies the old mod's sub-options once. Its main switch ("enabled") is left out on purpose:
        /// the built-in version starts off. Missing file / section / keys are simply skipped.
        /// </summary>
        private static void ImportOldSettings()
        {
            try
            {
                string path = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "UserData", "MelonPreferences.cfg");
                if (!File.Exists(path)) return;

                bool inSection = false;
                int imported = 0;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    if (line.StartsWith("["))
                    {
                        inSection = line == "[" + OldCategory + "]";
                        continue;
                    }
                    if (!inSection) continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();

                    switch (key)
                    {
                        case "enableColorChange": imported += ImportBool(nameof(EnableColorChange), value); break;
                        case "enableFlashingLights": imported += ImportBool(nameof(EnableFlashingLights), value); break;
                        case "enableArenaRotation": imported += ImportBool(nameof(EnableArenaRotation), value); break;
                        case "enableArenaManipulation": imported += ImportBool(nameof(EnableArenaManipulation), value); break;
                        case "enablePsychedelia": imported += ImportBool(nameof(EnablePsychedelia), value); break;
                        case "enableSkyboxColorChange": imported += ImportBool(nameof(EnableSkyboxColorChange), value); break;
                        case "enableScoreDisablingModifiers": imported += ImportBool(nameof(EnableSpeedSlowdowns), value); break;
                        case "hideWarning": imported += ImportBool(nameof(HideWarning), value); break;
                        case "intensity":
                            if (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float f))
                            {
                                MelonPrefs.SetFloat(Category, nameof(Intensity), Mathf.Clamp(f, MinIntensity, MaxIntensity));
                                imported++;
                            }
                            break;
                    }
                }

                if (imported > 0)
                    DebugLog.Log(Tag + "imported " + imported + " option(s) from the old [AuthorableModifiers] settings (the feature itself stays off).");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "importing the old settings failed: " + e.Message);
            }
        }

        private static int ImportBool(string name, string value)
        {
            if (!bool.TryParse(value, out bool b)) return 0;
            MelonPrefs.SetBool(Category, name, b);
            return 1;
        }

        // ══════════════════════════════════════════════════════════════════
        //  Options page
        // ══════════════════════════════════════════════════════════════════

        public static void BuildPage()
        {
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Authorable Modifiers"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Enable Authorable Modifiers",
                    () => Enabled,
                    v => SetEnabled(v),
                    "Plays the modifiers custom maps carry: colour and arena changes, lighting, text, speed and more. Off: maps play like any other."),
                OptionsMenuClone.CreateToggle(1, "Hide Warning",
                    () => HideWarning,
                    v => { HideWarning = v; SaveBool(nameof(HideWarning), v); },
                    "Hides the flashing lights / rotating arena warning shown before a song that has modifiers."));

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Allowed Modifiers <size=60%>apply from the next song</size>"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Color Changes",
                    () => EnableColorChange,
                    v => { EnableColorChange = v; SaveBool(nameof(EnableColorChange), v); },
                    "Maps can change and swap your target colours. Your colours come back when the song ends."),
                OptionsMenuClone.CreateToggle(1, "Psychedelia",
                    () => EnablePsychedelia,
                    v => { EnablePsychedelia = v; SaveBool(nameof(EnablePsychedelia), v); },
                    "Maps can cycle target colours (Psychedelia)."));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Flashing Lights",
                    () => EnableFlashingLights,
                    v => { EnableFlashingLights = v; SaveBool(nameof(EnableFlashingLights), v); },
                    "Maps can change the arena's brightness: fades, strobes and automatic lighting. TURN THIS OFF IF YOU HAVE EPILEPSY."),
                OptionsMenuClone.CreateToggle(1, "Skybox Color",
                    () => EnableSkyboxColorChange,
                    v => { EnableSkyboxColorChange = v; SaveBool(nameof(EnableSkyboxColorChange), v); },
                    "Maps can tint the sky."));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Arena Rotation",
                    () => EnableArenaRotation,
                    v => { EnableArenaRotation = v; SaveBool(nameof(EnableArenaRotation), v); },
                    "Maps can rotate the sky. Turn this off if you easily get motion sickness."),
                OptionsMenuClone.CreateToggle(1, "Arena Manipulation",
                    () => EnableArenaManipulation,
                    v => { EnableArenaManipulation = v; SaveBool(nameof(EnableArenaManipulation), v); },
                    "Maps can move, scale and spin the whole arena. Turn this off if you easily get motion sickness."));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Speed Slowdowns",
                    () => EnableSpeedSlowdowns,
                    v => { EnableSpeedSlowdowns = v; SaveBool(nameof(EnableSpeedSlowdowns), v); },
                    "Maps can slow the song below 100%. A run that gets slowed down isn't uploaded to AudicaEx. Speed-ups are always allowed."));

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Lighting"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateSlider(0, "Lighting Intensity",
                    () => Intensity,
                    v => { Intensity = Mathf.Clamp(v, MinIntensity, MaxIntensity); SaveFloat(nameof(Intensity), Intensity); },
                    MinIntensity, MaxIntensity, 0.1f, 1f,
                    v => (v * 100f).ToString("N0") + "%",
                    "How strong the brightness changes of lighting modifiers are."));
        }
    }
}