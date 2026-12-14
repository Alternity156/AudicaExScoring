using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using MelonLoader;

namespace ExScoringMod
{
    internal class OptionsCategory
    {
        public string Id;
        public string Title;
        public Action Build;
        public OptionsMenu.Page? NativePage;
        public bool IsRawPage;

        public OptionsCategory(string id, string title, Action build) { Id = id; Title = title; Build = build; }
        public OptionsCategory(string id, string title, OptionsMenu.Page nativePage) { Id = id; Title = title; NativePage = nativePage; }

        /// <summary>Category that reveals a real, non-OptionsMenu ShellPage (e.g. Modifiers) rather
        /// than drawing rows on the cloned OptionsMenu. Pass rawPage: true to select this overload.</summary>
        public OptionsCategory(string id, string title, bool rawPage) { Id = id; Title = title; IsRawPage = rawPage; }

        /// <summary>
        /// Also listed at the bottom of the game's own Settings menu. Every category built from
        /// rows (a Build action) is, so new categories show up there automatically. Native pages
        /// (Customize: the Settings menu has its own button) and raw ShellPages (Modifiers: it
        /// can't swap into the Settings panel) are song-list only.
        /// </summary>
        public bool InSettingsMenu => !IsRawPage && !NativePage.HasValue && Build != null;
    }

    /// <summary>
    /// Global options: a drill-in level showing Back + category rows in the song list. Shooting a
    /// category hides the launch panel (animated) and draws that category's controls on the clone.
    ///
    /// The same Categories list is also shown on the game's own Settings menu: an "ExScoring"
    /// header and one button per category (InSettingsMenu) are added at the bottom of its Main
    /// page. Shooting one swaps the Settings menu to that category's page in place, like the
    /// native Audio/Graphics/... buttons, and its Back returns to Main (see the Settings menu
    /// host region below and the ShowPage / BackOut patches in Hooks.cs).
    ///
    /// Just below them, a "Mod Settings" header and one button per other mod's MelonPreferences
    /// category (ModSettingsPage, the built-in Mod Settings mod). Those open the same way.
    /// </summary>
    internal static class GlobalOptions
    {
        private static OptionsCategory activeCategory;
        private static bool restorePending;
        private static string restoreCategoryId;
        public static bool HasPendingRestore => restorePending;

        private static GameObject launchPage;

        // Customisable on Options > Colors (ColorSettings).
        public static Color OptionsRowColor => ColorSettings.RowOptions.Value;
        private static Color CategoryColor => ColorSettings.RowOptionCategory.Value;

        // Time to let HideLaunchPanel's animation play before showing the clone. Tune if needed.
        private static float hideAnimDelay = 0.25f;

        private static bool panelShown = false;

        // ── Colors page ───────────────────────────────────────────────────────
        // Every colour row's checkmark square is always shown and tinted with its current colour.
        // Shooting a row opens ColorPickerPopup.
        private const string ColorsCategoryId = "opt_colors";

        // Audica's default gun colours (used by Reset Targets) live in ColorPickerPopup, which also
        // uses them for its Default button.
        private static Color DefaultLeftHandColor => ColorPickerPopup.DefaultLeftHandColor;
        private static Color DefaultRightHandColor => ColorPickerPopup.DefaultRightHandColor;

        private static readonly Dictionary<ColorSetting, GameObject> colorSettingRows = new Dictionary<ColorSetting, GameObject>();

        private static GameObject leftHandColorRow;
        private static GameObject rightHandColorRow;
        private static GameObject eitherHandColorRow;

        /// <summary>Tints a toggle row's checkmark square. Uses renderer.material (a per-row
        /// instance) because the shared OptionsMenuWhite material is used by every options button.</summary>
        private static void TintCheckmark(GameObject row, Color color)
        {
            if (row == null) return; // Unity-null: row wiped by a redraw
            Transform check = row.transform.Find("checkmark");
            if (check == null) return;
            var renderer = check.GetComponent<MeshRenderer>();
            if (renderer == null) return;
            renderer.material.color = color;
        }

        private static void RefreshHandColorRows()
        {
            if (KataConfig.I == null) return;
            TintCheckmark(leftHandColorRow, KataConfig.I.leftHandColor);
            TintCheckmark(rightHandColorRow, KataConfig.I.rightHandColor);
            TintCheckmark(eitherHandColorRow, Config.EitherHandColor);
        }

        private static void OpenHandColorPicker(Target.TargetHandType hand)
        {
            GameObject row = hand == Target.TargetHandType.Left ? leftHandColorRow : rightHandColorRow;
            ColorPickerPopup.ShowHand(hand,
                c => TintCheckmark(row, c),
                RefreshHandColorRows);
        }

        private static void OpenEitherHandColorPicker()
        {
            GameObject row = eitherHandColorRow;
            ColorPickerPopup.ShowEitherHand(
                c => TintCheckmark(row, c),
                RefreshHandColorRows);
        }

        /// <summary>A colour row for a ColorSettings entry (same look as the hand rows).</summary>
        private static GameObject CreateColorRow(int col, ColorSetting setting)
        {
            GameObject row = OptionsMenuClone.CreateToggle(col, setting.Label,
                () => true,
                v => OpenColorSettingPicker(setting),
                "Opens the color picker for " + setting.Label);
            colorSettingRows[setting] = row;
            TintCheckmark(row, setting.Value);
            return row;
        }

        /// <summary>Adds colour rows two per line.</summary>
        private static void AddColorRows(params ColorSetting[] settings)
        {
            for (int i = 0; i < settings.Length; i += 2)
            {
                GameObject left = CreateColorRow(0, settings[i]);
                if (i + 1 < settings.Length)
                    OptionsMenuClone.AddRow(left, CreateColorRow(1, settings[i + 1]));
                else
                    OptionsMenuClone.AddRow(left);
            }
        }

        private static void OpenColorSettingPicker(ColorSetting setting)
        {
            Color original = setting.Value;
            ColorPickerPopup.Show(setting.Value,
                c =>
                {
                    // Live preview (not saved yet).
                    setting.Value = c;
                    TintColorSettingRow(setting);
                    OnColorSettingChanged(setting);
                },
                c =>
                {
                    ColorSettings.Set(setting, c);
                    TintColorSettingRow(setting);
                    OnColorSettingChanged(setting);
                },
                () =>
                {
                    setting.Value = original;
                    TintColorSettingRow(setting);
                    OnColorSettingChanged(setting);
                },
                setting.Label + " Color",
                setting.Default);
        }

        private static void TintColorSettingRow(ColorSetting setting)
        {
            if (colorSettingRows.TryGetValue(setting, out GameObject row))
                TintCheckmark(row, setting.Value);
        }

        /// <summary>Song-list colours are baked into the rows when the view is built, so rebuild it.
        /// Judgement colours are read whenever a popup / graph / results screen is drawn.</summary>
        private static void OnColorSettingChanged(ColorSetting setting)
        {
            if (setting.Section == ColorSection.SongList)
                FolderRowManager.RefreshList();
        }

        private static void ResetTargetColors()
        {
            ColorPickerPopup.CancelIfOpen();

            var setter = TargetColorSetter.I;
            if (setter != null) setter.SetColors(DefaultLeftHandColor, DefaultRightHandColor, false);

            ExScoring.EitherHandColorOverride = null;
            Config.UpdateEitherHandColor(ColorPickerPopup.DefaultEitherHandColor);
            Config.UpdateOverrideMeleeColor(false);
            ExScoring.RefreshEitherHandColors();

            RedrawIfShowing(ColorsCategoryId);
        }

        private static void ResetColorSection(ColorSection section)
        {
            ColorPickerPopup.CancelIfOpen();
            ColorSettings.ResetSection(section);
            if (section == ColorSection.SongList) FolderRowManager.RefreshList();
            RedrawIfShowing(ColorsCategoryId);
        }

        private static readonly List<OptionsCategory> Categories = new List<OptionsCategory>
        {
            new OptionsCategory("opt_audiovideo", "Audio/Video And Calibration", () =>            {
                OptionsMenuFunctions.GetParticleMode();
                OptionsMenuFunctions.GetKillCPUParticles();
                OptionsMenuFunctions.GetParticleKillerCount();
                OptionsMenuFunctions.GetMusicLevel();
                OptionsMenuFunctions.GetSfxLevel();
                OptionsMenuFunctions.GetNormalizeSongVolume();
                OptionsMenuFunctions.GetNormalizeTargetLufs();
                OptionsMenuFunctions.GetMissFilter();
                OptionsMenuFunctions.GetWeaponSfxMode();
                OptionsMenuFunctions.GetMineSounds();
                OptionsMenuFunctions.GetNoFailFailSound();
                OptionsMenuFunctions.GetForceHitSounds();
                OptionsMenuFunctions.GetInputOffset();
                OptionsMenuFunctions.GetVideoOffset();
                OptionsMenuFunctions.GetPreciseShotTiming();
                OptionsMenuFunctions.GetGunPitch();
                OptionsMenuFunctions.GetGunRoll();
                OptionsMenuFunctions.GetGunYaw();

                var videoHeader = OptionsMenuClone.CreateHeader(0, "Video");
                OptionsMenuClone.AddRow(videoHeader);

                var particleCycle = OptionsMenuClone.CreateCycle(0, "Particles", OptionsMenuFunctions.ParticleOptions,
                    () => OptionsMenuFunctions.particleMode,
                    v => { OptionsMenuFunctions.particleMode = v; OptionsMenuFunctions.SetParticleMode(v); },
                    1);
                OptionsMenuClone.AddRow(particleCycle);

                var killCpuParticlesToggle = OptionsMenuClone.CreateToggle(0, "Kill CPU Particles",
                    () => OptionsMenuFunctions.killCPUParticles,
                    v => { OptionsMenuFunctions.killCPUParticles = v; OptionsMenuFunctions.SetKillCPUParticles(v); });
                var particleCountSlider = OptionsMenuClone.CreateSlider(1, "Particle Count",
                    () => OptionsMenuFunctions.particleKillerCount,
                    v => { OptionsMenuFunctions.particleKillerCount = v; OptionsMenuFunctions.SetParticleKillerCount(v); },
                    0f, 50000f, 1000f, 0f, "N0");
                OptionsMenuClone.AddRow(killCpuParticlesToggle, particleCountSlider);

                var audioHeader = OptionsMenuClone.CreateHeader(0, "Audio");
                OptionsMenuClone.AddRow(audioHeader);

                var musicLevelSlider = OptionsMenuClone.CreateSlider(0, "Music Level",
                    () => OptionsMenuFunctions.musicLevel,
                    v => { OptionsMenuFunctions.musicLevel = v; OptionsMenuFunctions.SetMusicLevel(v); },
                    0f, 10f, 1f, 5f, "N0");
                var sfxLevelSlider = OptionsMenuClone.CreateSlider(1, "Sfx Level",
                    () => OptionsMenuFunctions.sfxLevel,
                    v => { OptionsMenuFunctions.sfxLevel = v; OptionsMenuFunctions.SetSfxLevel(v); },
                    0f, 10f, 1f, 5f, "N0");
                OptionsMenuClone.AddRow(musicLevelSlider, sfxLevelSlider);

                var normalizeToggle = OptionsMenuClone.CreateToggle(0, "Normalize Song Volume",
                    () => OptionsMenuFunctions.normalizeSongVolume,
                    v => { OptionsMenuFunctions.normalizeSongVolume = v; OptionsMenuFunctions.SetNormalizeSongVolume(v); },
                    "Plays every song at the same loudness, in songs, previews and the menu music. Official songs are pre-measured; custom songs are measured once in the background and remembered. Music Level still applies on top.");
                var normalizeTargetSlider = OptionsMenuClone.CreateSlider(1, "Normalize Target",
                    () => OptionsMenuFunctions.normalizeTargetLufs,
                    v => { OptionsMenuFunctions.normalizeTargetLufs = v; OptionsMenuFunctions.SetNormalizeTargetLufs(v); },
                    -20f, -10f, 0.5f, -15f,
                    v => v.ToString("0.0") + " LUFS",
                    "Loudness every song is brought to. -15 LUFS matches the official songs' average; higher is louder. Quiet songs are only boosted as far as their peaks allow (at most +6 dB).");
                OptionsMenuClone.AddRow(normalizeToggle, normalizeTargetSlider);

                var missFilterToggle = OptionsMenuClone.CreateToggle(0, "Miss Filter",
                    () => OptionsMenuFunctions.missFilter,
                    v => { OptionsMenuFunctions.missFilter = v; OptionsMenuFunctions.SetMissFilter(v); });
                var weaponSfxCycle = OptionsMenuClone.CreateCycle(1, "Weapon SFX", OptionsMenuFunctions.WeaponSfxOptions,
                    () => OptionsMenuFunctions.weaponSfxMode,
                    v => { OptionsMenuFunctions.weaponSfxMode = v; OptionsMenuFunctions.SetWeaponSfxMode(v); },
                    1);
                OptionsMenuClone.AddRow(missFilterToggle, weaponSfxCycle);

                var disableMineSoundsToggle = OptionsMenuClone.CreateToggle(0, "Disable Mine Sounds",
                    () => OptionsMenuFunctions.disableMineSounds,
                    v => { OptionsMenuFunctions.disableMineSounds = v; OptionsMenuFunctions.SetMineSounds(v); });
                var forceHitSoundsToggle = OptionsMenuClone.CreateToggle(1, "Force Hit Sounds",
                    () => OptionsMenuFunctions.forceHitSounds,
                    v => { OptionsMenuFunctions.forceHitSounds = v; OptionsMenuFunctions.SetForceHitSounds(v); });
                OptionsMenuClone.AddRow(disableMineSoundsToggle, forceHitSoundsToggle);

                var noFailFailSoundToggle = OptionsMenuClone.CreateToggle(0, "Fail Sound",
                    () => OptionsMenuFunctions.noFailFailSound,
                    v => { OptionsMenuFunctions.noFailFailSound = v; OptionsMenuFunctions.SetNoFailFailSound(v); },
                    "Plays the mine sound once when your health reaches zero but the song keeps going (No Fail, marathon No Fail, online matches), so you know you failed.");
                OptionsMenuClone.AddRow(noFailFailSoundToggle);

                var audioVideoCalibrationHeader = OptionsMenuClone.CreateHeader(0, "Audio/Video Calibration");
                OptionsMenuClone.AddRow(audioVideoCalibrationHeader);

                var inputOffsetSlider = OptionsMenuClone.CreateSlider(0, "Input Offset",
                    () => OptionsMenuFunctions.inputOffset,
                    v => { OptionsMenuFunctions.inputOffset = v; OptionsMenuFunctions.SetInputOffset(v); },
                    -200f, 200f, 1f, 0f, "N0");
                var videoOffsetSlider = OptionsMenuClone.CreateSlider(1, "Video Offset",
                    () => OptionsMenuFunctions.videoOffset,
                    v => { OptionsMenuFunctions.videoOffset = v; OptionsMenuFunctions.SetVideoOffset(v); },
                    -200f, 200f, 1f, 0f, "N0");
                OptionsMenuClone.AddRow(inputOffsetSlider, videoOffsetSlider);

                var preciseShotTimingToggle = OptionsMenuClone.CreateToggle(0, "Precise Shot Timing",
                    () => OptionsMenuFunctions.preciseShotTiming,
                    v => { OptionsMenuFunctions.preciseShotTiming = v; OptionsMenuFunctions.SetPreciseShotTiming(v); },
                    "Times EX shots from the controller's own trigger timestamp and a smoothed song clock instead of the game frame. Native score is unaffected.");
                OptionsMenuClone.AddRow(preciseShotTimingToggle);

                var gunCalibrationHeader = OptionsMenuClone.CreateHeader(0, "Gun Calibration");
                OptionsMenuClone.AddRow(gunCalibrationHeader);

                var gunPitchSlider = OptionsMenuClone.CreateSlider(0, "Pitch",
                    () => OptionsMenuFunctions.gunPitch,
                    v => { OptionsMenuFunctions.gunPitch = v; OptionsMenuFunctions.SetGunPitch(v); },
                    -360f, 360f, 1f, 0f, "N0");
                var gunRollSlider = OptionsMenuClone.CreateSlider(1, "Roll",
                    () => OptionsMenuFunctions.gunRoll,
                    v => { OptionsMenuFunctions.gunRoll = v; OptionsMenuFunctions.SetGunRoll(v); },
                    -360f, 360f, 1f, 0f, "N0");
                OptionsMenuClone.AddRow(gunPitchSlider, gunRollSlider);

                var gunYawSlider = OptionsMenuClone.CreateSlider(0, "Yaw",
                    () => OptionsMenuFunctions.gunYaw,
                    v => { OptionsMenuFunctions.gunYaw = v; OptionsMenuFunctions.SetGunYaw(v); },
                    -360f, 360f, 1f, 0f, "N0");
                OptionsMenuClone.AddRow(gunYawSlider);
            }),

            new OptionsCategory("opt_gameplay", "Gameplay Options", () =>
            {
                OptionsMenuFunctions.GetAimAssist();
                OptionsMenuFunctions.GetTimingWindow();
                OptionsMenuFunctions.GetTemporalAimAssist();
                OptionsMenuFunctions.GetGunBeamRedirection();
                OptionsMenuFunctions.GetTargetSpeedMultiplier();
                OptionsMenuFunctions.GetMeleeSpeedMultiplier();
                OptionsMenuFunctions.GetUnifyTargetSpeed();
                OptionsMenuFunctions.GetDartPreGlowAmount();
                OptionsMenuFunctions.GetDartSpeedMultiplier();
                OptionsMenuFunctions.GetControllerPositionSmoothing();
                OptionsMenuFunctions.GetControllerRotationSmoothing();
                OptionsMenuFunctions.GetMirrorMode();
                OptionsMenuFunctions.GetFlipSlotTargets();
                OptionsMenuFunctions.GetDisableAutoRecenter();
                OptionsMenuFunctions.GetAutoRestartOnHighscoreLoss();
                OptionsMenuFunctions.GetTargetingHapticsStrength();
                OptionsMenuFunctions.GetExShockwave();
                OptionsMenuFunctions.GetExLowHealthVisual();
                OptionsMenuFunctions.GetExStreakVisual();
                OptionsMenuFunctions.GetExStreakIntensity();
                OptionsMenuFunctions.GetExLowHealthIntensity();

                var gameplayHeader = OptionsMenuClone.CreateHeader(0, "Gameplay");
                OptionsMenuClone.AddRow(gameplayHeader);

                var aimAssistSlider = OptionsMenuClone.CreateSlider(0, "Aim Assist",
                    () => OptionsMenuFunctions.aimAssist * 100f,
                    v => { OptionsMenuFunctions.aimAssist = v / 100f; OptionsMenuFunctions.SetAimAssist(v / 100f); },
                    0f, 100f, 1f, 100f,
                    v => v.ToString("N0") + "%");
                var timingWindowSlider = OptionsMenuClone.CreateSlider(1, "Timing Window",
                    () => OptionsMenuFunctions.timingWindow * 100f,
                    v => { OptionsMenuFunctions.timingWindow = v / 100f; OptionsMenuFunctions.SetTimingWindow(v / 100f); },
                    5f, 100f, 1f, 100f,
                    v => v.ToString("N0") + "%");
                OptionsMenuClone.AddRow(aimAssistSlider, timingWindowSlider);

                var temporalAimAssistToggle = OptionsMenuClone.CreateToggle(0, "Disable Temporal Aim Assist",
                    () => OptionsMenuFunctions.disableTemporalAimAssist,
                    v => { OptionsMenuFunctions.disableTemporalAimAssist = v; OptionsMenuFunctions.SetTemporalAimAssist(v); });
                var gunBeamRedirectionToggle = OptionsMenuClone.CreateToggle(1, "Disable Gun Beam Redirection",
                    () => OptionsMenuFunctions.disableGunBeamRedirection,
                    v => { OptionsMenuFunctions.disableGunBeamRedirection = v; OptionsMenuFunctions.SetGunBeamRedirection(v); });
                OptionsMenuClone.AddRow(temporalAimAssistToggle, gunBeamRedirectionToggle);

                var speedHeader = OptionsMenuClone.CreateHeader(0, "Speed");
                OptionsMenuClone.AddRow(speedHeader);

                var targetSpeedSlider = OptionsMenuClone.CreateSlider(0, "Target Speed",
                    () => OptionsMenuFunctions.targetSpeedMultiplier * 100f,
                    v => { OptionsMenuFunctions.targetSpeedMultiplier = v / 100f; OptionsMenuFunctions.SetTargetSpeedMultiplier(v / 100f); },
                    100f, 500f, 10f, 100f,
                    v => v.ToString("N0") + "%");
                var meleeSpeedSlider = OptionsMenuClone.CreateSlider(1, "Melee Speed",
                    () => OptionsMenuFunctions.meleeSpeedMultiplier * 100f,
                    v => { OptionsMenuFunctions.meleeSpeedMultiplier = v / 100f; OptionsMenuFunctions.SetMeleeSpeedMultiplier(v / 100f); },
                    100f, 500f, 10f, 100f,
                    v => v.ToString("N0") + "%");
                OptionsMenuClone.AddRow(targetSpeedSlider, meleeSpeedSlider);

                var unifyTargetSpeedToggle = OptionsMenuClone.CreateToggle(0, "Unify Target Speed",
                    () => OptionsMenuFunctions.unifyTargetSpeed,
                    v => { OptionsMenuFunctions.unifyTargetSpeed = v; OptionsMenuFunctions.SetUnifyTargetSpeed(v); });
                OptionsMenuClone.AddRow(unifyTargetSpeedToggle);

                var dartHeader = OptionsMenuClone.CreateHeader(0, "Dart");
                OptionsMenuClone.AddRow(dartHeader);

                var dartPreGlowSlider = OptionsMenuClone.CreateSlider(0, "Cue Dart Pre Glow",
                    () => OptionsMenuFunctions.dartPreGlowAmount * 100f,
                    v => { OptionsMenuFunctions.dartPreGlowAmount = v / 100f; OptionsMenuFunctions.SetDartPreGlowAmount(v / 100f); },
                    100f, 500f, 10f, 100f,
                    v => v.ToString("N0") + "%");
                var dartSpeedSlider = OptionsMenuClone.CreateSlider(1, "Dart Speed",
                    () => OptionsMenuFunctions.dartSpeedMultiplier * 100f,
                    v => { OptionsMenuFunctions.dartSpeedMultiplier = v / 100f; OptionsMenuFunctions.SetDartSpeedMultiplier(v / 100f); },
                    100f, 500f, 10f, 100f,
                    v => v.ToString("N0") + "%");
                OptionsMenuClone.AddRow(dartPreGlowSlider, dartSpeedSlider);

                var controllerHeader = OptionsMenuClone.CreateHeader(0, "Controller");
                OptionsMenuClone.AddRow(controllerHeader);

                var posSmoothingSlider = OptionsMenuClone.CreateSlider(0, "Position Smoothing",
                    () => OptionsMenuFunctions.controllerPositionSmoothing * 100f,
                    v => { OptionsMenuFunctions.controllerPositionSmoothing = v / 100f; OptionsMenuFunctions.SetControllerPositionSmoothing(v / 100f); },
                    0f, 100f, 25f, 0f,
                    v => v.ToString("N0") + "%");
                var rotSmoothingSlider = OptionsMenuClone.CreateSlider(1, "Rotation Smoothing",
                    () => OptionsMenuFunctions.controllerRotationSmoothing * 100f,
                    v => { OptionsMenuFunctions.controllerRotationSmoothing = v / 100f; OptionsMenuFunctions.SetControllerRotationSmoothing(v / 100f); },
                    0f, 100f, 25f, 0f,
                    v => v.ToString("N0") + "%");
                OptionsMenuClone.AddRow(posSmoothingSlider, rotSmoothingSlider);

                var miscHeader = OptionsMenuClone.CreateHeader(0, "Misc");
                OptionsMenuClone.AddRow(miscHeader);

                var mirrorModeToggle = OptionsMenuClone.CreateToggle(0, "Mirror Mode",
                    () => OptionsMenuFunctions.mirrorMode,
                    v => { OptionsMenuFunctions.mirrorMode = v; OptionsMenuFunctions.SetMirrorMode(v); });
                var flipSlotToggle = OptionsMenuClone.CreateToggle(1, "Flip Slot Targets",
                    () => OptionsMenuFunctions.flipSlotTargets,
                    v => { OptionsMenuFunctions.flipSlotTargets = v; OptionsMenuFunctions.SetFlipSlotTargets(v); });
                OptionsMenuClone.AddRow(mirrorModeToggle, flipSlotToggle);

                var disableAutoRecenterToggle = OptionsMenuClone.CreateToggle(0, "Disable Auto Recenter",
                    () => OptionsMenuFunctions.disableAutoRecenter,
                    v => { OptionsMenuFunctions.disableAutoRecenter = v; OptionsMenuFunctions.SetDisableAutoRecenter(v); },
                    "Stops the game from moving you back to the middle when you step away from it. Clicking the joystick still recenters.");
                var autoRestartToggle = OptionsMenuClone.CreateToggle(1, "Auto Restart",
                    () => OptionsMenuFunctions.autoRestartOnHighscoreLoss,
                    v => { OptionsMenuFunctions.autoRestartOnHighscoreLoss = v; OptionsMenuFunctions.SetAutoRestartOnHighscoreLoss(v); },
                    "Restarts the song as soon as you can no longer tie your best score on the current scoring type (Audica or EX). Off in practice mode, No Fail, playlists and online matches.");
                OptionsMenuClone.AddRow(disableAutoRecenterToggle, autoRestartToggle);

                var hapticsHeader = OptionsMenuClone.CreateHeader(0, "Haptics");
                OptionsMenuClone.AddRow(hapticsHeader);

                var hapticsSlider = OptionsMenuClone.CreateSlider(0, "Targeting Haptics",
                    () => OptionsMenuFunctions.targetingHapticsStrength * 100f,
                    v => { OptionsMenuFunctions.targetingHapticsStrength = v / 100f; OptionsMenuFunctions.SetTargetingHapticsStrength(v / 100f); },
                    0f, 100f, 25f, 0f,
                    v => v.ToString("N0") + "%");
                OptionsMenuClone.AddRow(hapticsSlider);

                var exVisualsHeader = OptionsMenuClone.CreateHeader(0, "EX Visuals");
                OptionsMenuClone.AddRow(exVisualsHeader);

                var exShockwaveToggle = OptionsMenuClone.CreateToggle(0, "Shockwave",
                    () => OptionsMenuFunctions.exShockwave,
                    v => { OptionsMenuFunctions.exShockwave = v; OptionsMenuFunctions.SetExShockwave(v); },
                    "EX mode only. Plays the shockwave on the first hit after a miss.");
                OptionsMenuClone.AddRow(exShockwaveToggle);

                var exStreakVisualToggle = OptionsMenuClone.CreateToggle(0, "Streak Visual",
                    () => OptionsMenuFunctions.exStreakVisual,
                    v => { OptionsMenuFunctions.exStreakVisual = v; OptionsMenuFunctions.SetExStreakVisual(v); },
                    "EX mode only. Switches the stage to the streak look while you are hitting targets.");
                var exStreakIntensitySlider = OptionsMenuClone.CreateSlider(1, "Streak Intensity",
                    () => OptionsMenuFunctions.exStreakIntensity * 100f,
                    v => { OptionsMenuFunctions.exStreakIntensity = v / 100f; OptionsMenuFunctions.SetExStreakIntensity(v / 100f); },
                    0f, 100f, 5f, 100f,
                    v => v.ToString("N0") + "%",
                    "EX mode only. 100% is the full x4 look; lower values blend toward the normal stage.");
                OptionsMenuClone.AddRow(exStreakVisualToggle, exStreakIntensitySlider);

                var exLowHealthVisualToggle = OptionsMenuClone.CreateToggle(0, "Low Health Visual",
                    () => OptionsMenuFunctions.exLowHealthVisual,
                    v => { OptionsMenuFunctions.exLowHealthVisual = v; OptionsMenuFunctions.SetExLowHealthVisual(v); },
                    "EX mode only. Turns the stage red when health drops below half.");
                var exLowHealthIntensitySlider = OptionsMenuClone.CreateSlider(1, "Low Health Intensity",
                    () => OptionsMenuFunctions.exLowHealthIntensity * 100f,
                    v => { OptionsMenuFunctions.exLowHealthIntensity = v / 100f; OptionsMenuFunctions.SetExLowHealthIntensity(v / 100f); },
                    0f, 100f, 5f, 100f,
                    v => v.ToString("N0") + "%",
                    "EX mode only. Scales how red the stage gets at low health.");
                OptionsMenuClone.AddRow(exLowHealthVisualToggle, exLowHealthIntensitySlider);
            }),

            new OptionsCategory("opt_guntricks", "Gun Tricks", () =>
            {
                OptionsMenuFunctions.GetDisableThrowing();
                OptionsMenuFunctions.GetUncapThrowDistance();
                OptionsMenuFunctions.GetThrowSpeed();
                OptionsMenuFunctions.GetMaxThrowDistance();

                var throwingHeader = OptionsMenuClone.CreateHeader(0, "Throwing");
                OptionsMenuClone.AddRow(throwingHeader);

                var disableThrowingToggle = OptionsMenuClone.CreateToggle(0, "Disable Throwing",
                    () => OptionsMenuFunctions.disableThrowing,
                    v => { OptionsMenuFunctions.disableThrowing = v; OptionsMenuFunctions.SetDisableThrowing(v); },
                    "Prevents the guns from being thrown. Overrides every other throwing setting.");
                var uncapDistanceToggle = OptionsMenuClone.CreateToggle(1, "Uncap Throw Distance",
                    () => OptionsMenuFunctions.uncapThrowDistance,
                    v => { OptionsMenuFunctions.uncapThrowDistance = v; OptionsMenuFunctions.SetUncapThrowDistance(v); },
                    "No distance limit while the throw is held. The gun still returns as soon as you let go. Overrides Max Throw Distance.");
                OptionsMenuClone.AddRow(disableThrowingToggle, uncapDistanceToggle);

                var throwSpeedSlider = OptionsMenuClone.CreateSlider(0, "Throw Speed",
                    () => OptionsMenuFunctions.throwSpeed,
                    v => { OptionsMenuFunctions.throwSpeed = v; OptionsMenuFunctions.SetThrowSpeed(v); },
                    25f, 300f, 5f, 100f,
                    v => v.ToString("N0") + "%",
                    "How fast a thrown gun flies. 100% is the game's default.");
                var maxDistanceSlider = OptionsMenuClone.CreateSlider(1, "Max Throw Distance",
                    () => OptionsMenuFunctions.maxThrowDistance,
                    v => { OptionsMenuFunctions.maxThrowDistance = v; OptionsMenuFunctions.SetMaxThrowDistance(v); },
                    1f, 15f, 0.5f, 5f,
                    v => v.ToString("N1") + " m",
                    "How far a thrown gun can travel. 5 m is the game's default. Ignored when Uncap Throw Distance is on.");
                OptionsMenuClone.AddRow(throwSpeedSlider, maxDistanceSlider);
            }),

            new OptionsCategory("opt_customize", "Customize", OptionsMenu.Page.Customization),

            // Custom arenas (ex Arena Loader's "Customize Arena" page): last arena on launch, bloom, skybox.
            new OptionsCategory(Arenas.OptionsCategoryId, "Arena", () => Arenas.BuildOptions()),

            new OptionsCategory(Authorable.AuthorableConfig.CategoryId, "Authorable Modifiers", Authorable.AuthorableConfig.BuildPage),

            new OptionsCategory(ColorsCategoryId, "Colors", () =>
            {
                colorSettingRows.Clear();

                // ── Targets ───────────────────────────────────────────────
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Targets"));

                // Not real toggles: isChecked is always true so the square stays visible, and the
                // square is tinted with the colour. Shooting the row opens the colour picker.
                leftHandColorRow = OptionsMenuClone.CreateToggle(0, "Left Hand",
                    () => true,
                    v => OpenHandColorPicker(Target.TargetHandType.Left),
                    "Opens the color picker for the left hand");
                rightHandColorRow = OptionsMenuClone.CreateToggle(1, "Right Hand",
                    () => true,
                    v => OpenHandColorPicker(Target.TargetHandType.Right),
                    "Opens the color picker for the right hand");
                OptionsMenuClone.AddRow(leftHandColorRow, rightHandColorRow);

                eitherHandColorRow = OptionsMenuClone.CreateToggle(0, "Either Hand",
                    () => true,
                    v => OpenEitherHandColorPicker(),
                    "Opens the color picker for either-hand targets. Melee targets only use it when Override Melee Color is on");
                var overrideEitherToggle = OptionsMenuClone.CreateToggle(1, "Override Melee Color",
                    () => Config.OverrideMeleeColor,
                    v => { Config.UpdateOverrideMeleeColor(v); ExScoring.RefreshEitherHandColors(); },
                    "Also applies the either hand color to either-hand melee targets. Off = default melee look");
                OptionsMenuClone.AddRow(eitherHandColorRow, overrideEitherToggle);

                OptionsMenuClone.AddRow(OptionsMenuClone.CreateButton(0, "Reset Targets", ResetTargetColors,
                    "Restores the default left/right hand colours, grey either hand colour, and turns the melee override off"));

                RefreshHandColorRows();

                // ── Judgements ────────────────────────────────────────────
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Judgements"));
                AddColorRows(
                    ColorSettings.JudgementImpeccable, ColorSettings.JudgementFantastic,
                    ColorSettings.JudgementExcellent, ColorSettings.JudgementGreat,
                    ColorSettings.JudgementGood, ColorSettings.JudgementMiss,
                    ColorSettings.JudgementOK);
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateButton(0, "Reset Judgements",
                    () => ResetColorSection(ColorSection.Judgements),
                    "Restores the default judgement colours"));

                // ── Song List ─────────────────────────────────────────────
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Song List Folders"));
                AddColorRows(
                    ColorSettings.FolderFavorites, ColorSettings.FolderAudica,
                    ColorSettings.FolderAudicaDLC, ColorSettings.FolderUnsorted,
                    ColorSettings.FolderSongRequests, ColorSettings.FolderSongRequestHistory,
                    ColorSettings.FolderLatestMaudica,
                    ColorSettings.FolderSearch, ColorSettings.FolderOther);

                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Song List Rows"));
                AddColorRows(
                    ColorSettings.RowOptions, ColorSettings.RowOptionCategory,
                    ColorSettings.RowPlaylists, ColorSettings.RowPlaylistEntry,
                    ColorSettings.RowPlaylistTitle,
                    ColorSettings.RowBack, ColorSettings.RowCreate,
                    ColorSettings.RowDelete, ColorSettings.RowConfirmDelete,
                    ColorSettings.RowMarathon);

                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Downloads"));
                AddColorRows(
                    ColorSettings.RowDownloadable, ColorSettings.RowDownloadAll,
                    ColorSettings.RowLoadMore);

                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Online Lobby"));
                AddColorRows(
                    ColorSettings.LobbyFolder, ColorSettings.LobbyDownloadable,
                    ColorSettings.LobbyUnavailable, ColorSettings.LobbyLooking);

                OptionsMenuClone.AddRow(OptionsMenuClone.CreateButton(0, "Reset Song List",
                    () => ResetColorSection(ColorSection.SongList),
                    "Restores the default song list colours"));
            }),

            new OptionsCategory("opt_modifiers", "Modifiers", rawPage: true),

            new OptionsCategory("opt_chainarrow", "Chain Arrow", () =>
            {
                OptionsMenuFunctions.GetEnableChainArrow();
                OptionsMenuFunctions.GetArrowColorMode();
                OptionsMenuFunctions.GetChainLineColorMode();
                OptionsMenuFunctions.GetArrowWidth();
                OptionsMenuFunctions.GetArrowLength();
                OptionsMenuFunctions.GetChainArrowStyle();
                OptionsMenuFunctions.GetNodeArrowLength();
                OptionsMenuFunctions.GetChainArrowMinPitchDistance();
                OptionsMenuFunctions.GetChainArrowMaxSimultaneous();
                OptionsMenuFunctions.GetChainSustainLook();

                var header = OptionsMenuClone.CreateHeader(0, "Chain Arrow");
                OptionsMenuClone.AddRow(header);

                var enableToggle = OptionsMenuClone.CreateToggle(0, "Enable Arrow",
                    () => OptionsMenuFunctions.enableChainArrow,
                    v => { OptionsMenuFunctions.enableChainArrow = v; OptionsMenuFunctions.SetEnableChainArrow(v); });
                OptionsMenuClone.AddRow(enableToggle);

                var arrowStyleCycle = OptionsMenuClone.CreateCycle(0, "Arrow Style", OptionsMenuFunctions.ChainArrowStyleOptions,
                    () => OptionsMenuFunctions.chainArrowStyle,
                    v => { OptionsMenuFunctions.chainArrowStyle = v; OptionsMenuFunctions.SetChainArrowStyle(v); },
                    0,
                    "Line: an arrow drawn on the chain line. Kite / Triangle: each chain node is shaped as a kite or a triangle pointing at the next node");
                var nodeLengthSlider = OptionsMenuClone.CreateSlider(1, "Node Arrow Length",
                    () => OptionsMenuFunctions.nodeArrowLength,
                    v => { OptionsMenuFunctions.nodeArrowLength = v; OptionsMenuFunctions.SetNodeArrowLength(v); },
                    1.2f, 3f, 0.05f, 1.9f, "N2",
                    "Kite and Triangle styles only: how far the node's tip stretches, as a multiple of a normal node's point");
                OptionsMenuClone.AddRow(arrowStyleCycle, nodeLengthSlider);

                var arrowColorCycle = OptionsMenuClone.CreateCycle(0, "Arrow Color", OptionsMenuFunctions.ArrowColorOptions,
                    () => OptionsMenuFunctions.arrowColorMode,
                    v => { OptionsMenuFunctions.arrowColorMode = v; OptionsMenuFunctions.SetArrowColorMode(v); },
                    0);
                var chainLineColorCycle = OptionsMenuClone.CreateCycle(1, "Chain Line Color", OptionsMenuFunctions.ChainLineColorOptions,
                    () => OptionsMenuFunctions.chainLineColorMode,
                    v => { OptionsMenuFunctions.chainLineColorMode = v; OptionsMenuFunctions.SetChainLineColorMode(v); },
                    0);
                OptionsMenuClone.AddRow(arrowColorCycle, chainLineColorCycle);

                var widthSlider = OptionsMenuClone.CreateSlider(0, "Arrow Width",
                    () => OptionsMenuFunctions.arrowWidth,
                    v => { OptionsMenuFunctions.arrowWidth = v; OptionsMenuFunctions.SetArrowWidth(v); },
                    0.1f, 1f, 0.05f, 0.5f, "N2");
                var lengthSlider = OptionsMenuClone.CreateSlider(1, "Arrow Length",
                    () => OptionsMenuFunctions.arrowLength,
                    v => { OptionsMenuFunctions.arrowLength = v; OptionsMenuFunctions.SetArrowLength(v); },
                    0.05f, 1f, 0.05f, 0.25f, "N2");
                OptionsMenuClone.AddRow(widthSlider, lengthSlider);

                var minPitchDistSlider = OptionsMenuClone.CreateSlider(0, "Min Node Distance",
                    () => OptionsMenuFunctions.chainArrowMinPitchDistance,
                    v => { OptionsMenuFunctions.chainArrowMinPitchDistance = v; OptionsMenuFunctions.SetChainArrowMinPitchDistance(v); },
                    0f, 2f, 0.05f, 0.2f, "N2",
                    "Chain nodes closer than this (in grid units) never get an arrow");
                var maxSimultaneousSlider = OptionsMenuClone.CreateSlider(1, "Max Simultaneous",
                    () => OptionsMenuFunctions.chainArrowMaxSimultaneous,
                    v => { OptionsMenuFunctions.chainArrowMaxSimultaneous = v; OptionsMenuFunctions.SetChainArrowMaxSimultaneous(v); },
                    10f, 300f, 5f, 50f, "N0",
                    "Above this many arrows at once, arrows start thinning out evenly");
                OptionsMenuClone.AddRow(minPitchDistSlider, maxSimultaneousSlider);

                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Chain Sustain"));
                var chainSustainLookCycle = OptionsMenuClone.CreateCycle(0, "Chain Sustain Look", OptionsMenuFunctions.ChainSustainLookOptions,
                    () => OptionsMenuFunctions.chainSustainLook,
                    v => { OptionsMenuFunctions.chainSustainLook = v; OptionsMenuFunctions.SetChainSustainLook(v); },
                    0,
                    "How a chain's sustain end looks: a full-size sustain target, or a small chain node with a sustain ring");
                OptionsMenuClone.AddRow(chainSustainLookCycle);
            }),

            new OptionsCategory("opt_menu", "Menu", () =>
            {
                OptionsMenuFunctions.GetDisableMenuGrab();
                OptionsMenuFunctions.GetTrippyMenuEnabled();
                OptionsMenuFunctions.GetTrippyMenuSpeed();
                OptionsMenuFunctions.GetPurpleMenuEnabled();
                OptionsMenuFunctions.GetScrollSpeedMultiplier();
                OptionsMenuFunctions.GetArrowScrollRows();
                OptionsMenuFunctions.GetArrowJumpToEnds();
                OptionsMenuFunctions.GetWrapSongList();
                OptionsMenuFunctions.GetHideScoreData();
                OptionsMenuFunctions.GetFirstPlayBlind();
                OptionsMenuFunctions.GetPracticeModeMinimizeButtonEnabled();
                OptionsMenuFunctions.GetRandomSongScope();
                OptionsMenuFunctions.GetMenuMusic();
                OptionsMenuFunctions.GetMenuMusicVolume();
                OptionsMenuFunctions.GetSongPreviewVolume();
                OptionsMenuFunctions.GetLanguageOverride();
                OptionsMenuFunctions.GetShowStatsOnFail();
                OptionsMenuFunctions.GetSearchKeyboardPosX();
                OptionsMenuFunctions.GetSearchKeyboardPosY();
                OptionsMenuFunctions.GetSearchKeyboardPosZ();
                OptionsMenuFunctions.GetSearchKeyboardTilt();

                var disableMenuGrabToggle = OptionsMenuClone.CreateToggle(0, "Disable Menu Grab",
                    () => OptionsMenuFunctions.disableMenuGrab,
                    v => { OptionsMenuFunctions.disableMenuGrab = v; OptionsMenuFunctions.SetDisableMenuGrab(v); });
                OptionsMenuClone.AddRow(disableMenuGrabToggle);

                OptionsMenuFunctions.GetMenuAimAssist();
                OptionsMenuFunctions.GetMenuAimAssistWindowMs();
                var menuAimAssistToggle = OptionsMenuClone.CreateToggle(0, "Menu Aim Assist",
                    () => OptionsMenuFunctions.menuAimAssist,
                    v => { OptionsMenuFunctions.menuAimAssist = v; OptionsMenuFunctions.SetMenuAimAssist(v); },
                    "Temporal aim assist for menu buttons: if a trigger pull just misses a button you were on a moment earlier, it still clicks it");
                var menuAimAssistWindowSlider = OptionsMenuClone.CreateSlider(1, "Aim Assist Window",
                    () => OptionsMenuFunctions.menuAimAssistWindowMs,
                    v => { OptionsMenuFunctions.menuAimAssistWindowMs = v; OptionsMenuFunctions.SetMenuAimAssistWindowMs(v); },
                    30f, 200f, 5f, 100f,
                    v => v.ToString("N0") + " ms",
                    "How far back menu aim assist looks for a button you were aiming at");
                OptionsMenuClone.AddRow(menuAimAssistToggle, menuAimAssistWindowSlider);

                var trippyMenuToggle = OptionsMenuClone.CreateToggle(0, "Enable Trippy Menu",
                    () => OptionsMenuFunctions.trippyMenuEnabled,
                    v => { OptionsMenuFunctions.trippyMenuEnabled = v; OptionsMenuFunctions.SetTrippyMenuEnabled(v); });
                var trippyMenuSpeedSlider = OptionsMenuClone.CreateSlider(1, "Trippy Speed",
                    () => OptionsMenuFunctions.trippyMenuSpeed,
                    v => { OptionsMenuFunctions.trippyMenuSpeed = v; OptionsMenuFunctions.SetTrippyMenuSpeed(v); },
                    0.1f, 100f, 0.1f, 1f, "N1");
                OptionsMenuClone.AddRow(trippyMenuToggle, trippyMenuSpeedSlider);

                var purpleMenuToggle = OptionsMenuClone.CreateToggle(0, "Purple Menu Background",
                    () => OptionsMenuFunctions.purpleMenuEnabled,
                    v => { OptionsMenuFunctions.purpleMenuEnabled = v; OptionsMenuFunctions.SetPurpleMenuEnabled(v); },
                    "Tints the stage purple while browsing menus, for aesthetic purposes");
                OptionsMenuClone.AddRow(purpleMenuToggle);

                var menuMusicCycle = OptionsMenuClone.CreateCycle(0, "Menu Music", MenuMusic.GetOptionLabels(),
                    () => OptionsMenuFunctions.menuMusic,
                    v => { OptionsMenuFunctions.menuMusic = v; OptionsMenuFunctions.SetMenuMusic(v); },
                    0,
                    "Picks the music played in the menus, independent of the environment. Environment: follows the current environment. Random Song: plays your songs one after another. Song previews still replace it.");
                var menuMusicVolumeSlider = OptionsMenuClone.CreateSlider(1, "Menu Music Volume",
                    () => OptionsMenuFunctions.menuMusicVolume,
                    v => { OptionsMenuFunctions.menuMusicVolume = v; OptionsMenuFunctions.SetMenuMusicVolume(v); },
                    0f, 100f, 5f, 100f, "N0",
                    "Volume of the menu music in %, relative to the Music Level. Song previews aren't affected.");
                OptionsMenuClone.AddRow(menuMusicCycle, menuMusicVolumeSlider);

                var songPreviewVolumeSlider = OptionsMenuClone.CreateSlider(0, "Song Preview Volume",
                    () => OptionsMenuFunctions.songPreviewVolume,
                    v => { OptionsMenuFunctions.songPreviewVolume = v; OptionsMenuFunctions.SetSongPreviewVolume(v); },
                    0f, 100f, 5f, 100f, "N0",
                    "Volume of the song previews in the song list in %, relative to the Music Level. Lobby previews have their own volume.");
                OptionsMenuClone.AddRow(songPreviewVolumeSlider);

                var languageCycle = OptionsMenuClone.CreateCycle(0, "Language", LanguageOverride.OptionLabels,
                    () => OptionsMenuFunctions.languageOverrideIndex,
                    v => { OptionsMenuFunctions.languageOverrideIndex = v; OptionsMenuFunctions.SetLanguageOverride(v); },
                    0,
                    "Overrides the game's language, saved for the next launches. Game Default: the language the game picks itself. Some text only updates when its menu is reopened.");
                OptionsMenuClone.AddRow(languageCycle);

                var scrollSpeedSlider = OptionsMenuClone.CreateSlider(0, "Scroll Speed",
                    () => OptionsMenuFunctions.scrollSpeedMultiplier,
                    v => { OptionsMenuFunctions.scrollSpeedMultiplier = v; OptionsMenuFunctions.SetScrollSpeedMultiplier(v); },
                    0.1f, 10f, 0.1f, 1f, "N1");
                var arrowScrollRowsSlider = OptionsMenuClone.CreateSlider(1, "Arrow Scroll Rows",
                    () => OptionsMenuFunctions.arrowScrollRows,
                    v => { OptionsMenuFunctions.arrowScrollRows = v; OptionsMenuFunctions.SetArrowScrollRows(v); },
                    1f, 20f, 1f, 3f, "N0");
                OptionsMenuClone.AddRow(scrollSpeedSlider, arrowScrollRowsSlider);

                var arrowJumpToEndsToggle = OptionsMenuClone.CreateToggle(0, "Arrow Jump To Ends",
                    () => OptionsMenuFunctions.arrowJumpToEnds,
                    v => { OptionsMenuFunctions.arrowJumpToEnds = v; OptionsMenuFunctions.SetArrowJumpToEnds(v); },
                    "Makes the song list's top/bottom arrow buttons jump straight to the start/end of the list instead of scrolling a few rows at a time. Disabled by default.");
                OptionsMenuClone.AddRow(arrowJumpToEndsToggle);

                var wrapSongListToggle = OptionsMenuClone.CreateToggle(0, "Wrap Song List",
                    () => OptionsMenuFunctions.wrapSongList,
                    v => { OptionsMenuFunctions.wrapSongList = v; OptionsMenuFunctions.SetWrapSongList(v); },
                    "Loops the list like a wheel: scrolling or dragging past either end wraps around to the other. Disabled by default.");
                OptionsMenuClone.AddRow(wrapSongListToggle);

                OptionsMenuFunctions.GetGoldCommunityMapSongs();
                var goldCommunityMapSongsToggle = OptionsMenuClone.CreateToggle(0, "Gold Community Map Songs",
                    () => OptionsMenuFunctions.goldCommunityMapSongs,
                    v => { OptionsMenuFunctions.goldCommunityMapSongs = v; OptionsMenuFunctions.SetGoldCommunityMapSongs(v); },
                    "Gives songs that have community maps the gold song list button, like the early-access community map contest song. Enabled by default.");
                OptionsMenuClone.AddRow(goldCommunityMapSongsToggle);

                OptionsMenuFunctions.GetOptionsBackToSongList();
                var optionsBackToSongListToggle = OptionsMenuClone.CreateToggle(0, "Back Goes Up a Folder",
                    () => OptionsMenuFunctions.optionsBackToSongList,
                    v => { OptionsMenuFunctions.optionsBackToSongList = v; OptionsMenuFunctions.SetOptionsBackToSongList(v); },
                    "Inside a folder (playlists, Options, campaigns, folder editing), the Back button at the bottom goes back one level like the list's top Back row, instead of going to the main menu. Enabled by default.");
                OptionsMenuClone.AddRow(optionsBackToSongListToggle);

                var hideScoreDataToggle = OptionsMenuClone.CreateToggle(0, "Hide Score Data",
                    () => OptionsMenuFunctions.hideScoreData,
                    v => { OptionsMenuFunctions.hideScoreData = v; OptionsMenuFunctions.SetHideScoreData(v); },
                    "Permanently hides target data, heatmap, and intensity graph on the launch panel");
                var firstPlayBlindToggle = OptionsMenuClone.CreateToggle(1, "First Play Blind",
                    () => OptionsMenuFunctions.firstPlayBlind,
                    v => { OptionsMenuFunctions.firstPlayBlind = v; OptionsMenuFunctions.SetFirstPlayBlind(v); },
                    "Hides target data, heatmap, and intensity graph only for songs you've never played");
                OptionsMenuClone.AddRow(hideScoreDataToggle, firstPlayBlindToggle);

                var practiceModeMinimizeToggle = OptionsMenuClone.CreateToggle(0, "Practice Mode Minimize Button",
                    () => OptionsMenuFunctions.practiceModeMinimizeButtonEnabled,
                    v => { OptionsMenuFunctions.practiceModeMinimizeButtonEnabled = v; OptionsMenuFunctions.SetPracticeModeMinimizeButtonEnabled(v); },
                    "Adds a button in practice mode to minimize its panel");
                OptionsMenuClone.AddRow(practiceModeMinimizeToggle);

                var showStatsOnFailToggle = OptionsMenuClone.CreateToggle(0, "Show Stats On Fail",
                    () => OptionsMenuFunctions.showStatsOnFail,
                    v => { OptionsMenuFunctions.showStatsOnFail = v; OptionsMenuFunctions.SetShowStatsOnFail(v); },
                    "Shows the stats screen after failing a song instead of the fail screen");
                OptionsMenuClone.AddRow(showStatsOnFailToggle);

                var randomSongHeader = OptionsMenuClone.CreateHeader(0, "Random Song");
                OptionsMenuClone.AddRow(randomSongHeader);

                var randomSongScopeCycle = OptionsMenuClone.CreateCycle(0, "Random Song Source", OptionsMenuFunctions.RandomSongScopeOptions,
                    () => OptionsMenuFunctions.randomSongScope,
                    v => { OptionsMenuFunctions.randomSongScope = v; OptionsMenuFunctions.SetRandomSongScope(v); RandomSong.UpdateButtonState(); },
                    0,
                    "Folder Songs: picks from the currently open folder. All Songs: picks from your entire library and jumps to it.");
                OptionsMenuClone.AddRow(randomSongScopeCycle);

                var sortingHeader = OptionsMenuClone.CreateHeader(0, "Sorting");
                OptionsMenuClone.AddRow(sortingHeader);

                // Built when the page opens: the stars sorts take the grade wording, and EX Rank is
                // only listed under EX scoring. A saved EX Rank shows as Default in Audica mode
                // (that's what the game starts on then); it's only overwritten if this is changed.
                FolderRowManager.GetStartingSortOptions(out string[] startingSortLabels, out string[] startingSortKeys);
                var startingSortCycle = OptionsMenuClone.CreateCycle(0, "Starting Sort", startingSortLabels,
                    () =>
                    {
                        int i = Array.IndexOf(startingSortKeys, Config.StartingSort);
                        return i < 0 ? 0 : i;
                    },
                    v => Config.UpdateStartingSort(startingSortKeys[v]),
                    0,
                    "The song list sort used when the game starts. EX Rank is only available with EX scoring on.");
                OptionsMenuClone.AddRow(startingSortCycle);

                var searchKeyboardHeader = OptionsMenuClone.CreateHeader(0, "Search Keyboard");
                OptionsMenuClone.AddRow(searchKeyboardHeader);

                var searchKeyboardPosXSlider = OptionsMenuClone.CreateSlider(0, "Position X",
                    () => OptionsMenuFunctions.searchKeyboardPosX,
                    v => { OptionsMenuFunctions.searchKeyboardPosX = v; OptionsMenuFunctions.SetSearchKeyboardPosX(v); },
                    -5f, 5f, 0.25f, 0f, "N2");
                var searchKeyboardPosYSlider = OptionsMenuClone.CreateSlider(1, "Position Y",
                    () => OptionsMenuFunctions.searchKeyboardPosY,
                    v => { OptionsMenuFunctions.searchKeyboardPosY = v; OptionsMenuFunctions.SetSearchKeyboardPosY(v); },
                    0f, 5f, 0.25f, 1.75f, "N2");
                OptionsMenuClone.AddRow(searchKeyboardPosXSlider, searchKeyboardPosYSlider);

                var searchKeyboardPosZSlider = OptionsMenuClone.CreateSlider(0, "Position Z",
                    () => OptionsMenuFunctions.searchKeyboardPosZ,
                    v => { OptionsMenuFunctions.searchKeyboardPosZ = v; OptionsMenuFunctions.SetSearchKeyboardPosZ(v); },
                    -5f, 5f, 0.25f, 2f, "N2");
                var searchKeyboardTiltSlider = OptionsMenuClone.CreateSlider(1, "Tilt",
                    () => OptionsMenuFunctions.searchKeyboardTilt,
                    v => { OptionsMenuFunctions.searchKeyboardTilt = v; OptionsMenuFunctions.SetSearchKeyboardTilt(v); },
                    0f, 90f, 1f, 30f, "N0",
                    "Rotation of the search keyboard around the X axis");
                OptionsMenuClone.AddRow(searchKeyboardPosZSlider, searchKeyboardTiltSlider);
            }),

            new OptionsCategory(SpectatorCamera.CategoryId, "Spectator Camera", SpectatorCamera.BuildPage),

            new OptionsCategory(ExScoring.ScoreOverlay.CategoryId, "Score Overlay", ExScoring.ScoreOverlay.BuildPage),

            new OptionsCategory(GraphicsOptions.CategoryId, "Graphics", GraphicsOptions.BuildPage),

            new OptionsCategory(TwitchOptions.CategoryId, "Twitch", TwitchOptions.BuildPage),

            new OptionsCategory("opt_data", "Data", () =>
            {
                OptionsMenuFunctions.GetEnableRunDataSaving();
                OptionsMenuFunctions.GetMaxRunsPerSong();
                OptionsMenuFunctions.GetMaxRunDataSizeMB();
                OptionsMenuFunctions.GetSaveFailedRunData();
                OptionsMenuFunctions.GetSongCacheEnabled();
                OptionsMenuFunctions.GetAutoDownloadCommunityMaps();
                OptionsMenuFunctions.GetShowServerCampaigns();
                OptionsMenuFunctions.GetLatestMaudicaPageSize();

                var dataHeader = OptionsMenuClone.CreateHeader(0, "Run Data");
                OptionsMenuClone.AddRow(dataHeader);

                var enableSavingToggle = OptionsMenuClone.CreateToggle(0, "Save Run Data",
                    () => OptionsMenuFunctions.enableRunDataSaving,
                    v => { OptionsMenuFunctions.enableRunDataSaving = v; OptionsMenuFunctions.SetEnableRunDataSaving(v); },
                    "Saves raw scoring data for each run to disk, for external recalculation/analysis");
                var saveFailedRunDataToggle = OptionsMenuClone.CreateToggle(1, "Save Failed Runs",
                    () => OptionsMenuFunctions.saveFailedRunData,
                    v => { OptionsMenuFunctions.saveFailedRunData = v; OptionsMenuFunctions.SetSaveFailedRunData(v); },
                    "Also saves run data for failed songs (requires Save Run Data)");
                OptionsMenuClone.AddRow(enableSavingToggle, saveFailedRunDataToggle);

                var maxRunsSlider = OptionsMenuClone.CreateSlider(0, "Max Runs Per Song",
                    () => OptionsMenuFunctions.maxRunsPerSong,
                    v => { OptionsMenuFunctions.maxRunsPerSong = v; OptionsMenuFunctions.SetMaxRunsPerSong(v); },
                    1f, 50f, 1f, 10f, "N0",
                    "Oldest saved runs for a song, per difficulty, are deleted beyond this count");
                var maxSizeSlider = OptionsMenuClone.CreateSlider(1, "Max Total Size",
                    () => OptionsMenuFunctions.maxRunDataSizeMB,
                    v => { OptionsMenuFunctions.maxRunDataSizeMB = v; OptionsMenuFunctions.SetMaxRunDataSizeMB(v); },
                    10f, 2000f, 10f, 100f,
                    v => v.ToString("N0") + " MB",
                    "Oldest saved runs across all songs are deleted once this total is exceeded");
                OptionsMenuClone.AddRow(maxRunsSlider, maxSizeSlider);

                var songCacheHeader = OptionsMenuClone.CreateHeader(0, "Song Cache");
                OptionsMenuClone.AddRow(songCacheHeader);

                var songCacheToggle = OptionsMenuClone.CreateToggle(0, "Enable Song Cache",
                    () => OptionsMenuFunctions.songCacheEnabled,
                    v => { OptionsMenuFunctions.songCacheEnabled = v; OptionsMenuFunctions.SetSongCacheEnabled(v); },
                    "Caches song scan results on disk to speed up future boots. Takes effect on the next song list load — disabling neither reads nor writes the cache");
                var deleteCacheButton = OptionsMenuClone.CreateButton(1, "Delete Cache",
                    () => SongCache.ClearAndRebuild(),
                    "Wipes the on-disk song cache. Every song will be freshly scanned on the next song list load");
                OptionsMenuClone.AddRow(songCacheToggle, deleteCacheButton);

                var communityMapsHeader = OptionsMenuClone.CreateHeader(0, "Community Maps");
                OptionsMenuClone.AddRow(communityMapsHeader);

                var autoDownloadMapsToggle = OptionsMenuClone.CreateToggle(0, "Auto Download",
                    () => OptionsMenuFunctions.autoDownloadCommunityMaps,
                    v => { OptionsMenuFunctions.autoDownloadCommunityMaps = v; OptionsMenuFunctions.SetAutoDownloadCommunityMaps(v); },
                    "Downloads the community maps uploaded to AudicaEX for your installed songs while the song list loads");
                var downloadMapsNowButton = OptionsMenuClone.CreateButton(1, "Check Now",
                    () => CommunityMapSync.StartBackgroundSync("Check Now", true),
                    "Looks for community maps you don't have yet and downloads them now");
                OptionsMenuClone.AddRow(autoDownloadMapsToggle, downloadMapsNowButton);

                var serverCampaignsHeader = OptionsMenuClone.CreateHeader(0, "Custom Campaigns");
                OptionsMenuClone.AddRow(serverCampaignsHeader);

                var showServerCampaignsToggle = OptionsMenuClone.CreateToggle(0, "Show Server Campaigns",
                    () => OptionsMenuFunctions.showServerCampaigns,
                    v => { OptionsMenuFunctions.showServerCampaigns = v; OptionsMenuFunctions.SetShowServerCampaigns(v); },
                    "Lists the custom campaigns hosted on AudicaEX in the campaign list, to download or update them there, and adds the campaign rankings to the main menu Total leaderboard");
                OptionsMenuClone.AddRow(showServerCampaignsToggle);

                var latestMaudicaHeader = OptionsMenuClone.CreateHeader(0, "Latest Maudica");
                OptionsMenuClone.AddRow(latestMaudicaHeader);

                var latestMaudicaPageSizeSlider = OptionsMenuClone.CreateSlider(0, "Songs Per Page",
                    () => OptionsMenuFunctions.latestMaudicaPageSize,
                    v => { OptionsMenuFunctions.latestMaudicaPageSize = v; OptionsMenuFunctions.SetLatestMaudicaPageSize(v); },
                    14f, 100f, 1f, 30f, "N0",
                    "How many songs the Latest Maudica folder loads at a time, including each Load more songs. Takes effect the next time the folder refreshes");
                OptionsMenuClone.AddRow(latestMaudicaPageSizeSlider);
            }),

            new OptionsCategory("opt_leaderboard", "Leaderboard", () =>
            {
                OptionsMenuFunctions.GetEnableScoreUpload();

                var header = OptionsMenuClone.CreateHeader(0, "Leaderboard");
                OptionsMenuClone.AddRow(header);

                var enableUploadToggle = OptionsMenuClone.CreateToggle(0, "Enable Score Upload",
                    () => OptionsMenuFunctions.enableScoreUpload,
                    v => { OptionsMenuFunctions.enableScoreUpload = v; OptionsMenuFunctions.SetEnableScoreUpload(v); },
                    "Automatically uploads runs to the online leaderboard after each song");

                // "Paste API Key" until the server has confirmed the key, then "Delete API Key".
                // AudicaExStatus redraws this page (RedrawIfShowing) whenever the key state changes,
                // so the label follows paste/delete/link results without leaving the page.
                var apiKeyButton = OptionsMenuClone.CreateButton(1, OptionsMenuFunctions.GetApiKeyButtonLabel(),
                    () => OptionsMenuFunctions.OnApiKeyButtonShot(),
                    OptionsMenuFunctions.GetApiKeyButtonHover());
                OptionsMenuClone.AddRow(enableUploadToggle, apiKeyButton);

                // Badge shown next to your name (Badges.cs): only with an API key and at least one
                // owned badge. Fetches the badges itself and redraws this page when they arrive.
                ExScoring.AddBadgeOptionRow();
            }),

            // Online play settings (OnlinePlayMenu.cs). The lobby menu itself is only on the Main
            // page (OnlinePlayScreen), not here.
            new OptionsCategory(OnlinePlayMenu.SettingsCategoryId, "Multiplayer", OnlinePlayMenu.BuildSettings),

            // Recording finished songs and watching them in the spectator window (Replays.cs, ReplaysPage.cs).
            new OptionsCategory(ReplaysPage.CategoryId, "Replays", ReplaysPage.Build),

            new OptionsCategory("opt_scoring", "Scoring", () =>
            {
                var scoringTypeCycle = OptionsMenuClone.CreateCycle(0, "Scoring Type", OptionsMenuFunctions.ScoringTypeOptions,
                    OptionsMenuFunctions.GetScoringTypeIndex,
                    OptionsMenuFunctions.SetScoringTypeIndex,
                    0);
                OptionsMenuClone.AddRow(scoringTypeCycle);

                OptionsMenuFunctions.GetExScorePopupSize();
                OptionsMenuFunctions.GetExScorePopupOpacity();
                OptionsMenuFunctions.GetExScorePopupAbbreviated();
                OptionsMenuFunctions.GetExScorePopupSustainOffset();

                var header = OptionsMenuClone.CreateHeader(0, "EX Score Popup");
                OptionsMenuClone.AddRow(header);

                var sizeSlider = OptionsMenuClone.CreateSlider(0, "Popup Size",
                    () => OptionsMenuFunctions.exScorePopupSize,
                    v => { OptionsMenuFunctions.exScorePopupSize = v; OptionsMenuFunctions.SetExScorePopupSize(v); },
                    10f, 100f, 5f, 100f,
                    v => v.ToString("N0") + "%");
                var opacitySlider = OptionsMenuClone.CreateSlider(1, "Popup Opacity",
                    () => OptionsMenuFunctions.exScorePopupOpacity,
                    v => { OptionsMenuFunctions.exScorePopupOpacity = v; OptionsMenuFunctions.SetExScorePopupOpacity(v); },
                    0f, 100f, 5f, 100f,
                    v => v.ToString("N0") + "%");
                OptionsMenuClone.AddRow(sizeSlider, opacitySlider);

                var abbreviatedToggle = OptionsMenuClone.CreateToggle(0, "Abbreviated Judgements",
                    () => OptionsMenuFunctions.exScorePopupAbbreviated,
                    v => { OptionsMenuFunctions.exScorePopupAbbreviated = v; OptionsMenuFunctions.SetExScorePopupAbbreviated(v); },
                    "Shortens popup judgements to abbreviations (Impeccable Timing = IT, Great Aim = GrA, Good Chain = GC, etc.)");
                var sustainOffsetSlider = OptionsMenuClone.CreateSlider(1, "Sustain Popup Offset",
                    () => OptionsMenuFunctions.exScorePopupSustainOffset,
                    v => { OptionsMenuFunctions.exScorePopupSustainOffset = v; OptionsMenuFunctions.SetExScorePopupSustainOffset(v); },
                    0f, 6f, 0.25f, Config.ExScorePopupSustainOffsetDefault,
                    v => v.ToString("0.00"));
                OptionsMenuClone.AddRow(abbreviatedToggle, sustainOffsetSlider);
            }),

            new OptionsCategory("opt_debug", "Debug", () =>
            {
                OptionsMenuFunctions.GetDebugLogs();
                OptionsMenuFunctions.GetShowNativeTimingGraph();
                OptionsMenuFunctions.GetChainSustainTestMode();

                var header = OptionsMenuClone.CreateHeader(0, "Debug");
                OptionsMenuClone.AddRow(header);

                var debugLogsToggle = OptionsMenuClone.CreateToggle(0, "Enable Logs",
                    () => OptionsMenuFunctions.debugLogs,
                    v => { OptionsMenuFunctions.debugLogs = v; OptionsMenuFunctions.SetDebugLogs(v); },
                    "Writes the mod's debug logs to the MelonLoader console/log file");
                OptionsMenuClone.AddRow(debugLogsToggle);

                var nativeTimingGraphToggle = OptionsMenuClone.CreateToggle(0, "Show Native Timing Graph",
                    () => OptionsMenuFunctions.showNativeTimingGraph,
                    v => { OptionsMenuFunctions.showNativeTimingGraph = v; OptionsMenuFunctions.SetShowNativeTimingGraph(v); },
                    "Results screen only: adds a second timing graph below the others using the game's native frame-based timing, for comparison with Precise Shot Timing");
                OptionsMenuClone.AddRow(nativeTimingGraphToggle);

                var chainSustainTestToggle = OptionsMenuClone.CreateToggle(0, "Chain Sustain Test Mode",
                    () => OptionsMenuFunctions.chainSustainTestMode,
                    v => { OptionsMenuFunctions.chainSustainTestMode = v; OptionsMenuFunctions.SetChainSustainTestMode(v); },
                    "For testing only, resets when the game closes: every chain tail becomes a 1-measure chain sustain, you can't fail, and runs aren't saved or uploaded. Applies to the next song you start");
                OptionsMenuClone.AddRow(chainSustainTestToggle);

                var lineChainTestToggle = OptionsMenuClone.CreateToggle(0, "Line Chain Test Mode",
                    () => LineChain.TestMode,
                    v => { LineChain.TestMode = v; },
                    "For testing only, resets when the game closes: every chain becomes a line chain, you can't fail, and runs aren't saved or uploaded. Applies to the next song you start");
                OptionsMenuClone.AddRow(lineChainTestToggle);

                // Online play state dumps, written to the MelonLoader log (shown even with Enable Logs off).
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Online Play Dumps"));
                var sessionDump = OptionsMenuClone.CreateButton(0, "Session",
                    () => RunDump("MpSession", MpSession.DebugDump),
                    "Writes the online play connection, lobby and match state to the MelonLoader log");
                var presenceDump = OptionsMenuClone.CreateButton(1, "Presence",
                    () => RunDump("MpPresence", MpPresence.DebugDump),
                    "Writes the other players' avatars (poses, models, shots, platforms) to the MelonLoader log");
                OptionsMenuClone.AddRow(sessionDump, presenceDump);
                var cosmeticsDump = OptionsMenuClone.CreateButton(0, "Cosmetics",
                    () => RunDump("MpCosmetics", MpCosmetics.DebugDump),
                    "Writes your head, body and gun choices as shared with the lobby (packaging and uploads) to the MelonLoader log");
                var assetsDump = OptionsMenuClone.CreateButton(1, "Custom Models",
                    () => RunDump("MpAssets", MpAssets.DebugDump),
                    "Writes the custom model downloads and cache to the MelonLoader log");
                OptionsMenuClone.AddRow(cosmeticsDump, assetsDump);

                BuildHiddenDebugOptions();
            }),
        };

        /// <summary>Runs a debug dump from a menu button; one that throws only logs it.</summary>
        private static void RunDump(string name, Action dump)
        {
            try
            {
                dump();
            }
            catch (Exception ex)
            {
                MelonLoader.MelonLogger.Log($"[Options] {name} dump failed: {ex}");
            }
        }

        // ── Hidden game debug options (Options > Debug) ───────────────────────
        // A blank button at the bottom of the Debug page. Shot HiddenDebugShots times without leaving
        // the page, it shows "Something happened..." (the game's debug text) and unlocks the game's
        // own debug rows (OptionsMenu.AddDebugOptions, never called in retail) on this page. The
        // unlock is never saved: off at every launch, on until the game closes. While it's on and
        // DebugOverlay's autoplay / forceNoHighScoreRecords is set during a run, the run isn't saved
        // or uploaded (GameDebugTaintsRun, Hooks.SongEndOnSongOverPatch).

        private const int HiddenDebugShots = 20;
        private const string DebugCategoryId = "opt_debug";

        /// <summary>Session only (never written to Config): the game's debug rows are unlocked.</summary>
        public static bool HiddenDebugUnlocked { get; private set; }
        private static int hiddenDebugShotCount;
        private static bool debugFlagsDuringRun;

        /// <summary>Called from the Debug page's Build: every opening (and redraw) starts the count over.</summary>
        private static void BuildHiddenDebugOptions()
        {
            hiddenDebugShotCount = 0;

            if (!HiddenDebugUnlocked)
            {
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateButton(0, "", OnHiddenDebugButtonShot, " "));
                return;
            }

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Game Debug Options"));
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0,
                "<size=60%>Autoplay or No High Score Records on during a song: the run isn't saved or uploaded</size>"));
            int added = OptionsMenuClone.AppendNativeDebugOptions();
            if (added <= 0)
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "<size=60%>The game's debug options couldn't be added (see the log)</size>"));
        }

        private static void OnHiddenDebugButtonShot()
        {
            if (HiddenDebugUnlocked) return;
            hiddenDebugShotCount++;
            if (hiddenDebugShotCount < HiddenDebugShots) return;

            HiddenDebugUnlocked = true;
            MelonLogger.Log("[Options] Hidden game debug options unlocked for this session");
            try
            {
                if (KataConfig.I != null)
                    KataConfig.I.CreateDebugText("Something happened...", new Vector3(0f, -1f, 5f), 5f, null, false, 0.2f);
            }
            catch (Exception ex)
            {
                DebugLog.Log("[Options] debug text failed: " + ex.Message);
            }
            RedrawIfShowing(DebugCategoryId); // next frame: this button's hit event is still running
        }

        /// <summary>DebugOverlay's score-affecting flags are on right now (only possible once unlocked).</summary>
        private static bool ScoreAffectingDebugFlagsOn()
        {
            if (!HiddenDebugUnlocked) return false;
            try
            {
                DebugOverlay overlay = DebugOverlay.I;
                return overlay != null && (overlay.autoplay || overlay.forceNoHighScoreRecords);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>From SetState when a song starts (Launched): latches the flags for this run.</summary>
        public static void OnRunStarted()
        {
            debugFlagsDuringRun = ScoreAffectingDebugFlagsOn();
        }

        /// <summary>
        /// The run must not be saved or uploaded: autoplay or forceNoHighScoreRecords was on when it
        /// started or is on now that it ends.
        /// </summary>
        public static bool GameDebugTaintsRun()
        {
            bool tainted = debugFlagsDuringRun || ScoreAffectingDebugFlagsOn();
            debugFlagsDuringRun = false;
            return tainted;
        }

        // ── Song-list view (Back + categories) ────────────────────────────────
        public static List<ViewRow> BuildView()
        {
            var rows = new List<ViewRow>();
            rows.Add(ViewRow.ActionRow("Back", PlaylistNav.BackColor, FolderRowManager.NavBack));
            foreach (var cat in Categories)
            {
                var c = cat; // capture
                rows.Add(ViewRow.ActionRow(c.Title, CategoryColor, () => OnCategoryShot(c), null, c.Id));
            }
            rows.Add(ViewRow.ActionRow("Edit Custom Folders", CategoryColor, FolderEditMode.Begin,
                "New folders, rename, delete, move songs"));
            return rows;
        }

        /// <summary>
        /// Edit Custom Folders is opening from this list: if a category panel is up, its clone
        /// (and the hidden launch page) is handed over as is instead of restoring the launch
        /// panel just to hide it again. Returns false when no panel was up (nothing to hand over).
        /// launchPageObj: the inactive launch page, which the new owner re-activates when done.
        /// </summary>
        public static bool HandOffPanel(out GameObject launchPageObj)
        {
            launchPageObj = null;
            ColorPickerPopup.CancelIfOpen();
            VirtualSongList.SetSelectedAction(null);
            activeCategory = null;
            if (!panelShown) return false;

            panelShown = false;
            OptionsMenuClone.Wipe();
            ModifiersPage.Hide();
            launchPageObj = launchPage;
            launchPage = null;
            DebugLog.Log("[Options] panel handed over to Edit Custom Folders");
            return true;
        }

        private static void OnCategoryShot(OptionsCategory cat)
        {
            DebugLog.Log($"[Options] category shot: {cat.Title}");
            ColorPickerPopup.CancelIfOpen(); // switching category: the rows driving the picker are about to be wiped
            activeCategory = cat;
            VirtualSongList.SetSelectedAction(cat.Id);
            ShowCategory(cat);
        }

        private static void ShowCategory(OptionsCategory cat)
        {
            if (!OptionsMenuClone.EnsureClone()) return;

            if (!panelShown)
            {
                panelShown = true;
                launchPage = GameObject.Find("menu/ShellPage_Launch");
                DebugLog.Log("[Options] hiding launch panel (animated), then showing clone");
                ExScoring.HideLaunchPanel();
                MelonCoroutines.Start(ShowAfterHide(cat));
            }
            else
            {
                DrawCategory(cat); // already up: redraw, no animation
            }
        }

        private static float LaunchHideAnimLength()
        {
            if (launchPage != null)
            {
                var sp = launchPage.GetComponent<ShellPage>();
                if (sp != null && sp.hideAnim != null) return sp.hideAnim.length;
            }
            return hideAnimDelay; // fallback
        }

        private static IEnumerator ShowAfterHide(OptionsCategory cat)
        {
            float len = LaunchHideAnimLength();
            DebugLog.Log($"[Options] waiting hideAnim length {len:N2}s before disabling launch page");
            yield return new WaitForSeconds(len);

            // Closed (HidePanel / ForceTeardown, e.g. a match launch leaving Options) while the
            // hide animation played: don't switch the launch page back off.
            if (!panelShown || activeCategory == null)
            {
                DebugLog.Log("[Options] panel closed during hideAnim, not disabling launch page");
                yield break;
            }

            if (launchPage != null) launchPage.SetActive(false);
            yield return null;
            if (!panelShown || activeCategory == null) yield break;
            // Draw the category showing now: another one may have been shot during the animation.
            DrawCategory(activeCategory);
            DebugLog.Log("[Options] launch page disabled, category shown");
        }

        public static void HidePanel()
        {
            ColorPickerPopup.CancelIfOpen();
            VirtualSongList.SetSelectedAction(null);
            activeCategory = null;
            if (!panelShown) return;
            panelShown = false;
            DebugLog.Log("[Options] hiding clone, restoring launch panel");

            OptionsMenuClone.Wipe();
            OptionsMenuClone.Hide();
            ModifiersPage.Hide();

            if (launchPage != null) launchPage.SetActive(true);

            bool prevSuppress = ExScoring.suppressShellPageAnimations;
            ExScoring.suppressShellPageAnimations = false;
            ExScoring.ShowLaunchPanel();
            ExScoring.suppressShellPageAnimations = prevSuppress;

            // Restore the same state we left: blank/no-preview if nothing was selected,
            // otherwise the populated song info.
            if (string.IsNullOrEmpty(ExScoring.selectedSong))
                ExScoring.SetLaunchPanelContentVisible(false);
            else
                ExScoring.UpdateLaunchPanelInfo();

            launchPage = null;
        }

        /// Called when the song page is being torn down (e.g. SongPage -> MainPage).
        /// Re-activates the launch page so the game's own HideLaunchPanel can find it,
        /// and clears our options state. Does NOT restore the song-select look.
        public static void ForceTeardown()
        {
            // Remember where we were so returning to the song page lands back here.
            restorePending = FolderRowManager.InGlobalOptions;
            restoreCategoryId = activeCategory?.Id;

            ColorPickerPopup.CancelIfOpen();
            VirtualSongList.SetSelectedAction(null);
            activeCategory = null;
            if (panelShown)
            {
                panelShown = false;
                OptionsMenuClone.Wipe();
                OptionsMenuClone.Hide();
                ModifiersPage.Hide();
                if (launchPage != null) launchPage.SetActive(false);
            }
            launchPage = null;

            if (restorePending)
                FolderRowManager.ResetNav(); // RestoreIfPending re-enters cleanly on return
        }

        public static void RestoreIfPending()
        {
            if (!restorePending) return;
            restorePending = false;
            string catId = restoreCategoryId;
            restoreCategoryId = null;

            FolderRowManager.EnterGlobalOptions();      // re-show the Back + categories list
            if (!string.IsNullOrEmpty(catId))
            {
                var cat = Categories.Find(c => c.Id == catId);
                if (cat != null) OnCategoryShot(cat);   // reopen the category panel
            }

            // in RestoreIfPending, log entry + which category
            DebugLog.Log($"[Options] RestoreIfPending: catId={restoreCategoryId}");
        }

        /// <summary>True while this category is the one drawn on the song-list clone.</summary>
        private static bool IsShowingOnSongList(string categoryId)
        {
            return panelShown && activeCategory != null && activeCategory.Id == categoryId;
        }

        /// <summary>True while this category is the one drawn on the clone or on the Settings menu.</summary>
        public static bool IsShowing(string categoryId)
        {
            return IsShowingOnSongList(categoryId) || ShowingOnSettingsMenu(categoryId);
        }

        /// <summary>
        /// The OptionsMenu this category is drawn on right now: the song-list clone or the game's
        /// Settings menu. Null when it isn't showing.
        /// </summary>
        public static OptionsMenu MenuShowing(string categoryId)
        {
            if (IsShowingOnSongList(categoryId)) return OptionsMenuClone.Menu;
            if (ShowingOnSettingsMenu(categoryId)) return settingsMenu;
            return null;
        }

        /// <summary>
        /// Redraws the given category next frame wherever it's currently showing. Next frame, because
        /// redrawing wipes every row — including a button whose hit event may still be running. Used by
        /// AudicaExStatus so Options > Leaderboard's Paste/Delete API Key label follows the key state.
        /// </summary>
        public static void RedrawIfShowing(string categoryId)
        {
            if (IsShowingOnSongList(categoryId))
                MelonCoroutines.Start(RedrawRoutine(categoryId));
            if (ShowingOnSettingsMenu(categoryId))
                MelonCoroutines.Start(SettingsRedrawRoutine(categoryId));
        }

        private static IEnumerator RedrawRoutine(string categoryId)
        {
            yield return null;
            if (!IsShowingOnSongList(categoryId)) yield break;
            DrawCategory(activeCategory);
        }

        // ── Settings menu host ────────────────────────────────────────────────
        // The game's own Settings OptionsMenu (menu/ShellPage_Settings/.../Options). Its Main page
        // gets an "ExScoring" header + a button per category, then a "Mod Settings" header + a
        // button per other mod (ModSettingsPage); a category page is drawn on it with
        // OptionsMenuClone.DrawOn (blank Customization page + our rows), so it replaces Main in place.
        // MenuState stays SettingsPage throughout. Leaving a mod's page saves and applies its
        // changes (ModSettingsPage.ApplyIfDirty).

        private const string SettingsPageName = "ShellPage_Settings";
        private const string SettingsHeader = "ExScoring";

        private static OptionsMenu settingsMenu;
        private static ShellPage settingsShellPage;
        private static OptionsCategory settingsCategory; // drawn on the Settings menu, or null
        private static bool settingsCustomDrawn;          // our rows are what the Settings menu shows
        // Where our rows go on Main: just above the first header the game adds after its 9th Main
        // button. That's General (any language). Arena Loader used to add a "Customize Arena"
        // button next to the 9th button; EX's Options > Arena replaces it. Not found: bottom.
        private const int SettingsAnchorAfterButtons = 9;
        private static int settingsMainButtonCount;
        private static GameObject settingsGeneralHeader;
        private static bool appendingSettingsButtons;

        private static float settingsMainScrollIndex = -1f; // Main page's scroll position (ShellScrollable.mIndex) when a category was opened, < 0 = none

        /// <summary>
        /// True for the game's own Settings OptionsMenu: one under menu/ShellPage_Settings. The
        /// song-list clone, the Online Play copy and the history/leaderboard clones never are (their
        /// roots are renamed and not under "menu/ShellPage_Settings"). Caches the menu and its
        /// ShellPage. Works while the page is inactive (no GameObject.Find).
        /// </summary>
        public static bool IsSettingsMenu(OptionsMenu menu)
        {
            if (menu == null) return false;
            if (settingsMenu != null && menu.Pointer == settingsMenu.Pointer) return true;

            Transform t = menu.transform;
            while (t != null)
            {
                if (t.name == SettingsPageName)
                {
                    if (t.parent == null || t.parent.name != "menu") return false;
                    ShellPage shell = t.GetComponent<ShellPage>();
                    if (shell == null) return false;

                    // A new Settings menu (menu scene rebuilt): forget anything drawn on the old one.
                    ModSettingsPage.ApplyIfDirty();
                    settingsCategory = null;
                    settingsCustomDrawn = false;
                    settingsMenu = menu;
                    settingsShellPage = shell;
                    DebugLog.Log("[Options] Settings menu found");
                    return true;
                }
                t = t.parent;
            }
            return false;
        }

        /// <summary>True while our rows (any category) are what the Settings menu shows.</summary>
        public static bool CustomPageOnSettingsMenu =>
            settingsCustomDrawn && settingsMenu != null && settingsMenu.gameObject.activeInHierarchy;

        /// <summary>True while this category is the one drawn on the Settings menu (and it's up).</summary>
        public static bool ShowingOnSettingsMenu(string categoryId)
        {
            return CustomPageOnSettingsMenu && settingsCategory != null && settingsCategory.Id == categoryId;
        }

        /// <summary>
        /// OptionsMenu.ShowPage Prefix. A native page (not our own DrawOn, which sets allowShowPage)
        /// replacing our category page on the Settings menu: forget the category.
        /// </summary>
        public static void OnShowPagePrefix(OptionsMenu menu, OptionsMenu.Page page)
        {
            if (OptionsMenuClone.allowShowPage) return;
            if (!IsSettingsMenu(menu)) return;

            // A native page is about to be built: look for General again.
            settingsMainButtonCount = 0;
            settingsGeneralHeader = null;

            if (!settingsCustomDrawn) return;

            DebugLog.Log($"[Options] Settings menu: native page {page} replaces {settingsCategory?.Title}");
            ColorPickerPopup.CancelIfOpen();
            ModSettingsPage.ApplyIfDirty(); // a mod's page was left
            settingsCategory = null;
            settingsCustomDrawn = false;
            // Back handled natively lands on Main (the Postfix restores the scroll); any other page
            // means we didn't go back, so the saved position is dropped.
            if (page != OptionsMenu.Page.Main) settingsMainScrollIndex = -1f;
        }

        /// <summary>OptionsMenu.ShowPage Postfix. The Settings menu's Main page was built: add our buttons.</summary>
        public static void OnShowPagePostfix(OptionsMenu menu, OptionsMenu.Page page)
        {
            if (page != OptionsMenu.Page.Main || OptionsMenuClone.allowShowPage) return;
            if (!IsSettingsMenu(menu)) return;
            // Settings opened from inside a song: the categories were built for the menus, so not there.
            if (menu.fromSong) { settingsMainScrollIndex = -1f; return; }
            AppendSettingsButtons(menu);
            RestoreSettingsMainScroll(menu);
        }

        /// <summary>
        /// Back from one of our pages: put Main's list back where it was when the category was opened.
        /// Now and again next frame, in case the native code resets the scroll after ShowPage returns.
        /// </summary>
        private static void RestoreSettingsMainScroll(OptionsMenu menu)
        {
            float saved = settingsMainScrollIndex;
            settingsMainScrollIndex = -1f;
            if (saved <= 0f || menu.scrollable == null) return;

            menu.scrollable.SnapTo(saved, true);
            MelonCoroutines.Start(RestoreSettingsMainScrollNextFrame(menu, saved));
            DebugLog.Log($"[Options] Settings menu: Main scroll restored to {saved:N2}");
        }

        private static IEnumerator RestoreSettingsMainScrollNextFrame(OptionsMenu menu, float saved)
        {
            yield return null;
            if (menu == null || menu.scrollable == null) yield break;
            if (settingsCustomDrawn || menu.mPage != OptionsMenu.Page.Main) yield break; // moved on meanwhile
            if (Mathf.Abs(menu.scrollable.mIndex - saved) > 0.01f) menu.scrollable.SnapTo(saved, true);
        }

        /// <summary>OptionsMenu.AddButton Postfix: counts the game's buttons on the Settings menu's Main page.</summary>
        public static void OnAddButtonPostfix(OptionsMenu menu)
        {
            if (appendingSettingsButtons || OptionsMenuClone.allowShowPage) return;
            if (menu == null || menu.mPage != OptionsMenu.Page.Main) return;
            if (!IsSettingsMenu(menu)) return;
            settingsMainButtonCount++;
        }

        /// <summary>
        /// OptionsMenu.AddHeader Postfix: the first header the game adds on the Settings menu's Main
        /// page after its 9th button is General, where our rows go (text-independent, so any language).
        /// </summary>
        public static void OnAddHeaderPostfix(OptionsMenu menu, GameObject header)
        {
            if (appendingSettingsButtons || settingsGeneralHeader != null || header == null) return;
            if (settingsMainButtonCount < SettingsAnchorAfterButtons) return;
            if (menu == null || menu.mPage != OptionsMenu.Page.Main) return;
            if (!IsSettingsMenu(menu)) return;
            settingsGeneralHeader = header;
            DebugLog.Log($"[Options] Settings menu: anchor header found after {settingsMainButtonCount} buttons");
        }

        /// <summary>
        /// Moves our rows (scrollable rows from index start to the end) to just above the General
        /// header's row, then lays the list out again. Leaves them at the bottom if it isn't found.
        /// Only ShellScrollable.mRows (what positions the rows) is reordered, not OptionsMenu.mRows.
        /// </summary>
        private static void MoveSettingsRowsAboveGeneral(OptionsMenu menu, int start)
        {
            ShellScrollable scrollable = menu.scrollable;
            var rows = scrollable != null ? scrollable.mRows : null;
            if (rows == null) return;

            int count = rows.Count - start;
            if (count <= 0) return;

            GameObject anchor = settingsGeneralHeader;
            if (anchor == null)
            {
                DebugLog.Log("[Options] Settings menu: no anchor header, buttons left at the bottom");
                return;
            }

            int anchorIndex = -1;
            for (int i = 0; i < start && anchorIndex < 0; i++)
            {
                ShellScrollable.ScrollRow row = rows[i];
                var items = row != null ? row.mRowItems : null;
                if (items == null) continue;
                for (int j = 0; j < items.Count; j++)
                {
                    GameObject item = items[j];
                    if (item != null && item.Pointer == anchor.Pointer) { anchorIndex = i; break; }
                }
            }
            if (anchorIndex < 0)
            {
                DebugLog.Log("[Options] Settings menu: anchor header's row not found, buttons left at the bottom");
                return;
            }

            var ours = new List<ShellScrollable.ScrollRow>();
            for (int i = start; i < rows.Count; i++) ours.Add(rows[i]);
            for (int i = rows.Count - 1; i >= start; i--) rows.RemoveAt(i);
            for (int k = 0; k < ours.Count; k++) rows.Insert(anchorIndex + k, ours[k]);

            scrollable.SnapTo(scrollable.mIndex, true); // re-lay out the rows in their new order
            DebugLog.Log($"[Options] Settings menu: {count} rows moved above row {anchorIndex}");
        }

        /// <summary>
        /// OptionsMenu.BackOut Prefix. On one of our pages, Back returns to the Settings menu's Main
        /// page (like the native sub-pages) instead of whatever the native Customization page does.
        /// Returns true when handled (skip the native BackOut).
        /// </summary>
        public static bool OnSettingsBackOut(OptionsMenu menu)
        {
            if (!settingsCustomDrawn || !IsSettingsMenu(menu)) return false;

            DebugLog.Log($"[Options] Settings menu: Back from {settingsCategory?.Title}");
            ColorPickerPopup.CancelIfOpen();
            ModSettingsPage.ApplyIfDirty(); // a mod's page was left
            settingsCategory = null;
            settingsCustomDrawn = false;
            menu.ShowPage(OptionsMenu.Page.Main); // Postfix adds our buttons again
            return true;
        }

        private static void AppendSettingsButtons(OptionsMenu menu)
        {
            var cats = Categories.FindAll(c => c.InSettingsMenu);
            List<OptionsCategory> modCats;
            try
            {
                modCats = ModSettingsPage.GetCategories();
            }
            catch (Exception e)
            {
                DebugLog.Log("[Options] Settings menu: mod categories failed: " + e);
                modCats = new List<OptionsCategory>();
            }
            if (cats.Count == 0 && modCats.Count == 0) return;

            var existing = menu.scrollable != null ? menu.scrollable.mRows : null;
            int start = existing != null ? existing.Count : 0;

            appendingSettingsButtons = true;
            try
            {
                OptionsMenuClone.AppendOn(menu, settingsShellPage, () =>
                {
                    AddSettingsCategorySection(SettingsHeader, cats);
                    AddSettingsCategorySection(ModSettingsPage.HeaderTitle, modCats);
                });
            }
            finally
            {
                appendingSettingsButtons = false;
            }
            DebugLog.Log($"[Options] Settings menu: added {cats.Count} category buttons, {modCats.Count} mod buttons");

            MoveSettingsRowsAboveGeneral(menu, start);
        }

        /// <summary>A header and the categories' buttons, two per row. Nothing when the list is empty.</summary>
        private static void AddSettingsCategorySection(string header, List<OptionsCategory> cats)
        {
            if (cats == null || cats.Count == 0) return;

            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, header));
            for (int i = 0; i < cats.Count; i += 2)
            {
                OptionsCategory a = cats[i];
                GameObject left = OptionsMenuClone.CreateButton(0, a.Title, () => OnSettingsCategoryShot(a));
                GameObject right = null;
                if (i + 1 < cats.Count)
                {
                    OptionsCategory b = cats[i + 1];
                    right = OptionsMenuClone.CreateButton(1, b.Title, () => OnSettingsCategoryShot(b));
                }
                OptionsMenuClone.AddRow(left, right);
            }
        }

        private static void OnSettingsCategoryShot(OptionsCategory cat)
        {
            DebugLog.Log($"[Options] Settings menu: category shot: {cat.Title}");
            // Shot from Main (not a redraw of one of our pages): remember where its list was.
            if (!settingsCustomDrawn && settingsMenu != null && settingsMenu.scrollable != null)
                settingsMainScrollIndex = settingsMenu.scrollable.mIndex;
            // Next frame: drawing wipes every row, including the button whose hit event is running.
            MelonCoroutines.Start(OpenOnSettingsNextFrame(cat));
        }

        private static IEnumerator OpenOnSettingsNextFrame(OptionsCategory cat)
        {
            yield return null;
            if (settingsMenu == null || !settingsMenu.gameObject.activeInHierarchy) yield break;
            DrawOnSettings(cat);
        }

        private static IEnumerator SettingsRedrawRoutine(string categoryId)
        {
            yield return null;
            if (!ShowingOnSettingsMenu(categoryId)) yield break;
            DrawOnSettings(settingsCategory);
        }

        private static void DrawOnSettings(OptionsCategory cat)
        {
            ColorPickerPopup.CancelIfOpen(); // the rows driving the picker are about to be wiped
            settingsCategory = cat;
            settingsCustomDrawn = true;
            OptionsMenuClone.DrawOn(settingsMenu, settingsShellPage, cat.Title, cat.Build);
        }

        private static void DrawCategory(OptionsCategory cat)
        {
            if (cat.IsRawPage)
            {
                OptionsMenuClone.Hide();
                ModifiersPage.Show();
                return;
            }

            ModifiersPage.Hide();
            OptionsMenuClone.RestoreDefaultPlacement();
            OptionsMenuClone.Show();

            if (cat.NativePage.HasValue)
                OptionsMenuClone.DrawNativePage(cat.Title, cat.NativePage.Value);
            else
                OptionsMenuClone.Draw(cat.Title, cat.Build);
        }
    }
}