using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod.Authorable
{
    /// <summary>
    /// Built-in Authorable Modifiers (ported from Continuum's AuthorableModifiers 1.2.7): custom
    /// maps carry a modifiers.json in their .audica that changes colours, the arena, lighting,
    /// speed, text popups and more while the song plays.
    ///
    /// Off by default (AuthorableConfig.Enabled). When off, nothing is read and every hook is a no-op.
    ///
    /// EX owns the lifecycle through AuthorableBridge (load before Play, reset at song over,
    /// reload on restart, cleanup on leaving gameplay, marathon). This class holds the state and
    /// the original mod's load / queue / reset logic. Differences from the original mod:
    ///  - Arena Loader is EX's own (Arenas / ArenaVisuals); the skybox helpers it called are in
    ///    AuthorableSkybox below. Score Overlay is EX's own (OverlaySetter).
    ///  - No LED API, Auto Lightshow or Song Browser integrations.
    ///  - Every modifier call is guarded: one failing modifier can't jam the queue.
    ///  - Several queue entries due on the same frame all run that frame.
    ///  - The sky (exposure, rotation, reflection, tint) is put back to what it was before the
    ///    song, unless the arena was switched back (the reloaded arena is already untouched).
    /// </summary>
    internal static class AuthorableModifiers
    {
        private const string Tag = "[Authorable] ";
        private const int MaxQueueStepsPerFrame = 64;

        public static List<Modifier> awaitEnableModifiers = new List<Modifier>();
        public static List<Modifier> awaitDisableModifiers = new List<Modifier>();
        public static List<Modifier> preloadModifiers = new List<Modifier>();
        public static List<Modifier> zOffsetList = new List<Modifier>();
        public static List<AutoLighting> autoLightings = new List<AutoLighting>();
        public static List<ModifierQueueItem> modifierQueue = new List<ModifierQueueItem>();
        public static List<Modifier> singleUseModifiers = new List<Modifier>();
        public static Dictionary<int, float> oldOffsetDict = new Dictionary<int, float>();
        public static string audicaFilePath = "";
        public static bool modifiersFound;
        public static bool modifiersLoaded = true;

        /// <summary>Set by SpeedChange when the song is slowed below 100%: the run isn't uploaded
        /// (ExScoring.WillSubmitRun). Cleared when a run starts (Play, restart, modifier load).</summary>
        public static bool SlowedThisRun;

        public static Vector3 debugTextPosition = new Vector3(0f, 8f, 8f);

        public static Psychedelia activePsychedelia;
        public static ColorChange activeColorChange;
        public static string oldArena = "";
        public static Color oldLeftHandColor;
        public static Color oldRightHandColor;
        public static bool oldColorsSet;
        public static bool oldArenaSet;
        public static float defaultArenaBrightness = .5f;
        public static float defaultArenaReflection = 1f;
        public static bool endless;

        public static Color defaultSkyboxColor = new Color();

        public static Dictionary<float, DebugTextPopup> popupTextDictionary = new Dictionary<float, DebugTextPopup>();
        public static float skyboxLimit;
        public static bool skyboxLimitSet => skyboxLimit > 0f;

        /// <summary>Bumped on every reset. Coroutines that can outlive their modifier's Active flag
        /// (transitions that finish their fade) stop when it changes.</summary>
        public static int Generation;

        // The sky as it was before the song's modifiers touched it (restored on reset).
        private static bool userSkyCaptured;
        private static float userExposure, userRotation, userReflection;
        private static Color userTint;

        /// <summary>The sky's brightness when no lighting modifier holds it: the player's own while
        /// the arena wasn't changed by the song, else the changed arena's default.</summary>
        public static float RestingExposure => userSkyCaptured && !oldArenaSet ? userExposure : defaultArenaBrightness;
        public static float RestingReflection => userSkyCaptured && !oldArenaSet ? userReflection : defaultArenaReflection;

        // ══════════════════════════════════════════════════════════════════
        //  Setup / per frame
        // ══════════════════════════════════════════════════════════════════

        /// <summary>From Main.OnApplicationStart.</summary>
        public static void Init()
        {
            AuthorableConfig.Register();
        }

        /// <summary>Main switch turned off: undo anything still applied.</summary>
        public static void OnDisabled()
        {
            try
            {
                endless = false;
                if (modifiersFound) Reset(!IsGameplayState());
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "cleanup on disable failed: " + e.Message);
            }
        }

        public static void SetEndlessActive(bool active)
        {
            endless = active;
        }

        /// <summary>From Main.OnUpdate: runs the modifiers that are due.</summary>
        public static void Tick()
        {
            if (!AuthorableConfig.Enabled) return;
            if (!modifiersFound) return;
            if (MenuState.sState != MenuState.State.Launched) return;
            AudioDriver driver = AudioDriver.I;
            if (driver == null || !driver.IsPlaying()) return;

            float currentTick = driver.mCachedTick;
            int steps = 0;
            while (modifierQueue.Count > 0 && modifierQueue[0].tick <= currentTick && steps++ < MaxQueueStepsPerFrame)
            {
                ModifierQueueItem item = modifierQueue[0];
                modifierQueue.RemoveAt(0);
                if (item.action == QueueAction.Activate) SafeActivate(item.modifier);
                else SafeDeactivate(item.modifier);
            }
        }

        public static void SafeActivate(Modifier m)
        {
            if (m == null) return;
            try { m.Activate(); }
            catch (Exception e) { DebugLog.Log(Tag + m.Type + " (tick " + m.StartTick + ") failed to start: " + e.Message); }
        }

        public static void SafeDeactivate(Modifier m)
        {
            if (m == null) return;
            try { m.Deactivate(); }
            catch (Exception e) { DebugLog.Log(Tag + m.Type + " (tick " + m.StartTick + ") failed to stop: " + e.Message); }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Load
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Reads modifiers.json from <see cref="audicaFilePath"/> and queues them. Called by
        /// AuthorableBridge only. Can throw (malformed file): the bridge then recovers.
        /// </summary>
        public static void LoadModifierCues(bool fromRestart = false)
        {
            SlowedThisRun = false;
            if (!AuthorableConfig.Enabled || KataConfig.I.practiceMode)
            {
                modifiersLoaded = true;
                return;
            }
            modifiersLoaded = false;
            Reset();
            if (string.IsNullOrEmpty(audicaFilePath))
            {
                DebugLog.Log(Tag + "audica file path not found.");
                modifiersFound = false;
                modifiersLoaded = true;
                return;
            }
            if (fromRestart) AudioDriver.I.Pause();
            CaptureUserSky();

            awaitEnableModifiers = AuthorableDecoder.GetModifierCues(audicaFilePath);

            if (awaitEnableModifiers == null || (awaitEnableModifiers.Count == 0 && preloadModifiers.Count == 0 && zOffsetList.Count == 0))
            {
                if (awaitEnableModifiers == null) awaitEnableModifiers = new List<Modifier>();
                modifiersFound = false;
                modifiersLoaded = true;
                if (endless) ResetArena(true);
                if (fromRestart) AudioDriver.I.Resume();
                return;
            }

            SetOldColors(KataConfig.I.leftHandColor, KataConfig.I.rightHandColor);

            bool arenaChanged = false;
            foreach (Modifier m in preloadModifiers)
            {
                if (endless && !arenaChanged && m.Type == ModifierType.ArenaChange) arenaChanged = true;
                SafeActivate(m);
            }
            if (endless && !arenaChanged) ResetArena(true);

            foreach (Modifier m in awaitEnableModifiers)
            {
                modifierQueue.Add(new ModifierQueueItem(m, m.StartTick, QueueAction.Activate));
                if (!m.IsSingleUse) modifierQueue.Add(new ModifierQueueItem(m, m.EndTick, QueueAction.Deactivate));
            }
            // Deactivations sort one tick earlier than activations at the same tick.
            modifierQueue.Sort((a, b) => (a.tick - (int)a.action).CompareTo(b.tick - (int)b.action));
            modifiersFound = true;
            DebugLog.Log(Tag + "loaded " + modifierQueue.Count + " queued, " + preloadModifiers.Count + " preloaded, "
                         + zOffsetList.Count + " zOffset modifier(s) from " + System.IO.Path.GetFileName(audicaFilePath));

            if ((AuthorableConfig.EnableFlashingLights || AuthorableConfig.EnableArenaRotation) && !fromRestart && !AuthorableConfig.HideWarning && !endless)
                MelonCoroutines.Start(IWaitForArenaLoad("<color=\"red\">WARNING</color>\nMay contain flashing lights and rotating arenas. \nThis can be disabled in Options > Authorable Modifiers.", .001f));

            MelonCoroutines.Start(WaitForArenaSwitch(fromRestart));
        }

        /// <summary>The bridge's loader threw: undo whatever a half-run load applied, play without modifiers.</summary>
        public static void RecoverFromFailedLoad(bool fromRestart)
        {
            try
            {
                modifiersFound = true;
                Reset(true);
            }
            catch { /* best effort */ }

            modifiersFound = false;
            HardClear();
            modifiersLoaded = true;

            if (fromRestart)
            {
                try { if (AudioDriver.I != null) AudioDriver.I.Resume(); } catch { }
            }
        }

        /// <summary>Empties every list without running any modifier (leftovers of a failed load).</summary>
        public static void HardClear()
        {
            awaitEnableModifiers.Clear();
            awaitDisableModifiers.Clear();
            preloadModifiers.Clear();
            zOffsetList.Clear();
            autoLightings.Clear();
            modifierQueue.Clear();
            singleUseModifiers.Clear();
            oldOffsetDict.Clear();
        }

        private static IEnumerator WaitForArenaSwitch(bool fromRestart)
        {
            while (IsSwitching()) yield return new WaitForSecondsRealtime(.2f);
            modifiersLoaded = true;
            try
            {
                if (RenderSettings.skybox != null) defaultSkyboxColor = RenderSettings.skybox.GetColor("_Tint");
                AuthorableSkybox.Sync();
            }
            catch { }
            if (fromRestart)
            {
                try { AudioDriver.I.Resume(); } catch { }
            }
        }

        /// <summary>Remembers the arena's default brightness after a switch (ArenaBrightness and lighting scale from it).</summary>
        public static IEnumerator ISetDefaultArenaBrightness()
        {
            if (!AuthorableConfig.Enabled) yield break;
            if (KataConfig.I != null && KataConfig.I.practiceMode) yield break;
            while (IsSwitching()) yield return new WaitForSecondsRealtime(.2f);
            try
            {
                if (RenderSettings.skybox != null) defaultArenaBrightness = RenderSettings.skybox.GetFloat("_Exposure");
                defaultArenaReflection = RenderSettings.reflectionIntensity;
                AuthorableSkybox.Sync();
            }
            catch { }
        }

        /// <summary>Applies zOffset modifiers and prepares automatic lighting. Needs the song's cues
        /// (SongCues.LoadCues postfix, or after a marathon next-song load).</summary>
        public static void ApplyZOffset()
        {
            if (!AuthorableConfig.Enabled) return;
            SetOldOffsets();
            zOffsetList.Sort((z1, z2) => z1.StartTick.CompareTo(z2.StartTick));
            foreach (Modifier m in zOffsetList) SafeActivate(m);

            if (autoLightings == null || autoLightings.Count == 0) return;
            autoLightings.Sort((a1, a2) => a1.StartTick.CompareTo(a2.StartTick));
            List<Tuple<float, float>> timeSpans = new List<Tuple<float, float>>();
            foreach (AutoLighting al in autoLightings) timeSpans.Add(new Tuple<float, float>(al.StartTick, al.EndTick));
            try { autoLightings.First().Preload(timeSpans, autoLightings.Last().EndTick); }
            catch (Exception e) { DebugLog.Log(Tag + "automatic lighting couldn't be prepared: " + e.Message); }
        }

        public static void SetOldOffsets()
        {
            SongCues.Cue[] songCues = SongCues.I.mCues.cues;
            foreach (SongCues.Cue c in songCues)
            {
                if (c.behavior != Target.TargetBehavior.Dodge && c.behavior != Target.TargetBehavior.Melee)
                {
                    int key = c.tick + (int)c.handType;
                    if (!oldOffsetDict.ContainsKey(key)) oldOffsetDict.Add(key, c.zOffset);
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Restart / reset
        // ══════════════════════════════════════════════════════════════════

        /// <summary>Pause-menu restart while the modifiers are still loaded (the original mod's OnRestart(true)).</summary>
        public static void OnRestart()
        {
            if (endless) return;
            if (!AuthorableConfig.Enabled) return;
            if (!modifiersFound) return;
            Reset();
            LoadModifierCues(true);
        }

        public static void Reset(bool fromBack = false)
        {
            if (!modifiersFound) return;
            modifiersFound = false;
            ResetValues(fromBack);
            DestroyPopup(0, true);
            if (!endless)
            {
                oldColorsSet = false;
                oldArenaSet = false;
            }
            zOffsetList.Clear();
            oldOffsetDict.Clear();
            AuthorableHooks.updateChainColor = false;
            AuthorableHooks.hideTeles = false;
            try { ExScoring.ScoreOverlay.ClearSongInfoOverride(); } catch { }
        }

        private static void ResetValues(bool fromBack = false)
        {
            Generation++;
            if (!fromBack)
            {
                foreach (Modifier mod in awaitDisableModifiers)
                    if (mod.Type != ModifierType.ColorChange && mod.Type != ModifierType.ColorUpdate) SafeDeactivate(mod);

                foreach (Modifier mod in preloadModifiers) SafeDeactivate(mod);

                foreach (Modifier mod in singleUseModifiers)
                    if (mod.Type != ModifierType.ColorChange && mod.Type != ModifierType.ColorUpdate) SafeDeactivate(mod);

                foreach (ModifierQueueItem item in modifierQueue)
                    if (item.modifier.Type != ModifierType.ColorChange && item.modifier.Type != ModifierType.ColorUpdate) SafeDeactivate(item.modifier);

                if (oldColorsSet)
                {
                    try { new ColorChange().UpdateColors(oldLeftHandColor, oldRightHandColor); }
                    catch (Exception e) { DebugLog.Log(Tag + "restoring colours failed: " + e.Message); }
                }
            }

            // Stops every running coroutine (they all loop while Active).
            foreach (Modifier mod in awaitEnableModifiers) if (mod != null) mod.Active = false;
            foreach (Modifier mod in preloadModifiers) if (mod != null) mod.Active = false;
            foreach (Modifier mod in singleUseModifiers) if (mod != null) mod.Active = false;
            foreach (AutoLighting al in autoLightings) if (al != null) al.StopLightshow();

            skyboxLimit = 0f;
            modifierQueue.Clear();
            awaitDisableModifiers.Clear();
            awaitEnableModifiers.Clear();
            preloadModifiers.Clear();
            singleUseModifiers.Clear();
            autoLightings.Clear();
            activePsychedelia = null;
            activeColorChange = null;

            try
            {
                GameObject go = GameObject.Find("World");
                if (go != null)
                {
                    Transform world = go.transform;
                    world.position = Vector3.zero;
                    world.eulerAngles = Vector3.zero;
                    world.localScale = new Vector3(1f, 1f, 1f);
                }
            }
            catch { }

            ResetArena();
        }

        private static void ResetArena(bool forceReset = false)
        {
            bool switching = false;
            try
            {
                SkyboxControl skyboxControl = UnityEngine.Object.FindObjectOfType<SkyboxControl>();
                if (skyboxControl != null) skyboxControl.enabled = true;

                if (oldArena.Length > 0 && oldArenaSet && (!endless || forceReset))
                {
                    if (oldArena != PlayerPreferences.I.Environment.Get())
                    {
                        PlayerPreferences.I.Environment.Set(oldArena);
                        EnvironmentLoader.I.SwitchEnvironment();
                        switching = true;
                    }
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "arena reset failed: " + e.Message);
            }
            MelonCoroutines.Start(IResetArenaValues(switching));
        }

        /// <summary>Puts the sky back. After a switch back to the player's arena it's freshly loaded
        /// (and EX's own skybox options already start from it), so nothing is touched then.</summary>
        private static IEnumerator IResetArenaValues(bool switchedBack)
        {
            while (IsSwitching()) yield return new WaitForSecondsRealtime(.2f);
            if (switchedBack || !userSkyCaptured) yield break;
            try
            {
                AuthorableSkybox.SetExposure(userExposure);
                AuthorableSkybox.SetRotation(userRotation);
                AuthorableSkybox.SetReflection(userReflection);
                if (RenderSettings.skybox != null) RenderSettings.skybox.SetColor("_Tint", userTint);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "sky reset failed: " + e.Message);
            }
        }

        /// <summary>Remembers the sky before this song's modifiers run. Skipped while an arena
        /// change of a previous song is still in place or switching back (the values kept are
        /// the ones of the player's own arena).</summary>
        private static void CaptureUserSky()
        {
            try
            {
                if (oldArenaSet || IsSwitching()) return;
                Material sky = RenderSettings.skybox;
                if (sky == null) return;
                userExposure = sky.GetFloat("_Exposure");
                userRotation = sky.GetFloat("_Rotation");
                userTint = sky.GetColor("_Tint");
                userReflection = RenderSettings.reflectionIntensity;
                userSkyCaptured = true;
                AuthorableSkybox.Sync();
            }
            catch { }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Shared state helpers (used by the modifiers)
        // ══════════════════════════════════════════════════════════════════

        public static void SetOldArena(string arena)
        {
            if (oldArenaSet) return;
            oldArena = arena ?? "";
            oldArenaSet = true;
        }

        public static void SetOldColors(Color l, Color r)
        {
            if (oldColorsSet) return;
            oldLeftHandColor = l;
            oldRightHandColor = r;
            oldColorsSet = true;
        }

        private static IEnumerator IWaitForArenaLoad(string text, float speed)
        {
            while (IsSwitching()) yield return new WaitForSecondsRealtime(.2f);
            try { DebugWarningPopup(text, speed, -1); } catch { }
        }

        public static void DebugWarningPopup(string text, float speed, int tick)
        {
            DestroyPopup(tick);
            popupTextDictionary[tick] = KataConfig.I.CreateDebugText(text, debugTextPosition, 4f, null, false, speed);
        }

        public static void DebugTextPopup(string text, float size, Vector3 position, bool glow, bool faceForward, float tick)
        {
            DestroyPopup(tick);
            DebugTextPopup textpopup = KataConfig.I.CreateDebugText(text, position, size, null, glow, .001f);
            if (textpopup == null) return;
            if (faceForward) textpopup.transform.forward = Vector3.forward;
            popupTextDictionary[tick] = textpopup;
        }

        public static void DestroyPopup(float tick, bool destroyAll = false)
        {
            if (destroyAll)
            {
                foreach (KeyValuePair<float, DebugTextPopup> entry in popupTextDictionary)
                {
                    try { if (entry.Value != null) UnityEngine.Object.Destroy(entry.Value.gameObject); } catch { }
                }
                popupTextDictionary.Clear();
                return;
            }
            if (popupTextDictionary.TryGetValue(tick, out DebugTextPopup popup))
            {
                try { if (popup != null) UnityEngine.Object.Destroy(popup.gameObject); } catch { }
                popupTextDictionary.Remove(tick);
            }
        }

        public static bool HasPopup => popupTextDictionary.Count > 0;

        public static bool IsSwitching()
        {
            try
            {
                EnvironmentLoader loader = EnvironmentLoader.I;
                return loader != null && loader.IsSwitching();
            }
            catch { return false; }
        }

        private static bool IsGameplayState()
        {
            try
            {
                MenuState.State s = MenuState.sState;
                return s == MenuState.State.Launching || s == MenuState.State.Launched;
            }
            catch { return false; }
        }

        public struct ModifierQueueItem
        {
            public Modifier modifier;
            public float tick;
            public QueueAction action;

            public ModifierQueueItem(Modifier _modifier, float _tick, QueueAction _action)
            {
                modifier = _modifier;
                tick = _tick;
                action = _action;
            }
        }

        public enum QueueAction
        {
            Activate = 0,
            Deactivate = 1
        }
    }

    /// <summary>
    /// The skybox helpers the original mod used from Arena Loader (ArenaLoaderMod.ChangeExposure,
    /// ChangeReflectionStrength, RotateSkybox and their Current* values), on EX's side. Changes
    /// are relative to the tracked Current* values, which the modifiers also set directly.
    /// Not clamped (lighting modifiers clamp themselves). Reflection also drives the arena's
    /// reflection probe, like Options > Arena.
    /// </summary>
    internal static class AuthorableSkybox
    {
        public static float CurrentExposure = 1f;
        public static float CurrentReflection = 1f;
        public static float CurrentRotation;

        private static ReflectionProbe probe;
        private static bool probeSearched;

        /// <summary>Reads the current values back from the sky (after a load or an arena switch).</summary>
        public static void Sync()
        {
            Material sky = RenderSettings.skybox;
            if (sky != null)
            {
                CurrentExposure = sky.GetFloat("_Exposure");
                CurrentRotation = sky.GetFloat("_Rotation");
            }
            CurrentReflection = RenderSettings.reflectionIntensity;
            probe = null;
            probeSearched = false;
        }

        public static void ChangeExposure(float amount)
        {
            CurrentExposure += amount;
            ApplyExposure(CurrentExposure);
        }

        public static void ChangeReflectionStrength(float amount)
        {
            CurrentReflection += amount;
            ApplyReflection(CurrentReflection);
        }

        public static void RotateSkybox(float amount)
        {
            CurrentRotation = Mathf.Repeat(CurrentRotation + amount, 360f);
            Material sky = RenderSettings.skybox;
            if (sky != null) sky.SetFloat("_Rotation", CurrentRotation);
        }

        public static void SetExposure(float value)
        {
            CurrentExposure = value;
            ApplyExposure(value);
        }

        public static void SetReflection(float value)
        {
            CurrentReflection = value;
            ApplyReflection(value);
        }

        public static void SetRotation(float value)
        {
            CurrentRotation = Mathf.Repeat(value, 360f);
            Material sky = RenderSettings.skybox;
            if (sky != null) sky.SetFloat("_Rotation", CurrentRotation);
        }

        /// <summary>Exposure on the sky only; leaves CurrentExposure alone.</summary>
        public static void ApplyExposure(float value)
        {
            Material sky = RenderSettings.skybox;
            if (sky != null) sky.SetFloat("_Exposure", value);
        }

        private static void ApplyReflection(float value)
        {
            RenderSettings.reflectionIntensity = value;
            ReflectionProbe p = Probe;
            if (p != null) p.intensity = value;
        }

        private static ReflectionProbe Probe
        {
            get
            {
                if (probe != null) return probe;
                if (probeSearched) return null; // none in this arena: don't search every frame
                probeSearched = true;
                probe = UnityEngine.Object.FindObjectOfType<ReflectionProbe>();
                return probe;
            }
        }
    }
}