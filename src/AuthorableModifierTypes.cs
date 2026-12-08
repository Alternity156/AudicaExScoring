using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod.Authorable
{
    // Every modifier of the original AuthorableModifiers mod, in one file. Behaviour is the
    // original's; Arena Loader calls go to AuthorableSkybox / Arenas, Score Overlay to EX's
    // overlay, and the LED API calls are gone. Fixes are marked "Port:".

    /// <summary>Names must match the "type" strings of modifiers.json.</summary>
    public enum ModifierType
    {
        AimAssist,
        ColorChange,
        ColorUpdate,
        ColorSwap,
        HiddenTelegraphs,
        InvisibleGuns,
        Particles,
        Psychedelia,
        PsychedeliaUpdate,
        Speed,
        zOffset,
        ArenaRotation,
        ArenaBrightness,
        Fader,
        ArenaChange,
        OverlaySetter,
        TextPopup,
        AutoLighting,
        ArenaScale,
        ArenaPosition,
        ArenaSpin,
        SkyboxColor,
        SkyboxLimiter
    }

    internal class Modifier
    {
        public ModifierType Type { get; set; }
        public float StartTick { get; set; }
        public float EndTick { get; set; }
        public float Amount { get; set; }
        public bool Active { get; set; }
        public bool IsSingleUse { get; set; }

        public virtual void Activate() { Active = true; }
        public virtual void Deactivate() { Active = false; }

        /// <summary>Progress 0..1 between two ticks at the current song position.</summary>
        protected static float Progress(float start, float end)
        {
            if (end == start) return 1f;
            return (AudioDriver.I.mCachedTick - start) / (end - start);
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  Gameplay
    // ══════════════════════════════════════════════════════════════════════

    internal class AimAssistChange : Modifier
    {
        public override void Activate()
        {
            base.Activate();
            PlayerPreferences.I.AimAssistAmount.mVal = Amount;
        }

        public override void Deactivate()
        {
            base.Deactivate();
            PlayerPreferences.I.AimAssistAmount.mVal = 1f;
        }
    }

    internal class HiddenTelegraphs : Modifier
    {
        public override void Activate()
        {
            base.Activate();
            AuthorableHooks.hideTeles = true;
        }

        public override void Deactivate()
        {
            base.Deactivate();
            AuthorableHooks.hideTeles = false;
        }
    }

    internal class InvisibleGuns : Modifier
    {
        public override void Activate()
        {
            base.Activate();
            GameplayModifiers.I.ActivateModifier(GameplayModifiers.Modifier.InvisibleGuns);
        }

        public override void Deactivate()
        {
            base.Deactivate();
            GameplayModifiers.I.DeactivateModifier(GameplayModifiers.Modifier.InvisibleGuns);
        }
    }

    internal class Particles : Modifier
    {
        public override void Activate()
        {
            base.Activate();
            SetParticleScale(Amount);
        }

        public override void Deactivate()
        {
            base.Deactivate();
            SetParticleScale(1f);
        }

        public void SetParticleScale(float particleAmount)
        {
            if (SongCues.I == null) return;
            SongCues.Cue[] songCues = SongCues.I.mCues.cues;
            for (int i = 0; i < songCues.Length; i++)
                songCues[i].particleReductionScale = particleAmount;
        }
    }

    internal class SpeedChange : Modifier
    {
        private readonly bool isOST;

        public SpeedChange()
        {
            try { isOST = SongDataHolder.I.songData.IsCoreSong() || SongDataHolder.I.songData.dlc; }
            catch { isOST = false; }
        }

        public override void Activate()
        {
            base.Activate();
            MelonCoroutines.Start(TempoRamp());
        }

        public override void Deactivate()
        {
            base.Deactivate();
            if (Amount >= 1f && !isOST) ScoreKeeper.I.GetScoreValidity();
        }

        private IEnumerator TempoRamp()
        {
            float oldSpeed = AudioDriver.I.GetSpeed();
            while (Active)
            {
                float currentSpeed = Mathf.Lerp(oldSpeed, Amount, Progress(StartTick, EndTick));
                AudioDriver.I.SetSpeed(currentSpeed);
                // Port: a run slowed below 100% isn't uploaded to AudicaEx.
                if (currentSpeed < 0.999f && !AuthorableModifiers.SlowedThisRun)
                {
                    AuthorableModifiers.SlowedThisRun = true;
                    DebugLog.Log("[Authorable] song slowed to " + (currentSpeed * 100f).ToString("N0") + "%: this run won't be uploaded.");
                }
                if (Amount >= 1f && !isOST) ScoreKeeper.I.GetScoreValidity();
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }
    }

    internal class ZOffset : Modifier
    {
        public float transitionNumberOfTargets;
        private bool endTickSet;

        public override void Activate()
        {
            endTickSet = EndTick != 0 && StartTick != EndTick;
            base.Activate();
            SetZOffset(Amount);
        }

        public override void Deactivate()
        {
            SetZOffset(0f);
            base.Deactivate();
        }

        public void SetZOffset(float zOffset)
        {
            if (SongCues.I == null) return;
            SongCues.Cue[] songCues = SongCues.I.mCues.cues;
            float currentCount = 1f;
            for (int i = 0; i < songCues.Length; i++)
            {
                SongCues.Cue cue = songCues[i];
                if (cue.tick < StartTick) continue;
                if (cue.tick > EndTick && endTickSet) break;
                if (cue.behavior == Target.TargetBehavior.Melee || cue.behavior == Target.TargetBehavior.Dodge) continue;

                if (transitionNumberOfTargets > 0)
                    cue.zOffset = Mathf.Lerp(cue.zOffset, zOffset, currentCount / transitionNumberOfTargets);
                else
                    cue.zOffset = zOffset;

                // Port: a cue missing from the saved offsets used to throw and stop the whole pass.
                if (AuthorableModifiers.oldOffsetDict.TryGetValue(cue.tick + (int)cue.handType, out float old))
                    cue.zOffset += old;

                if (currentCount < transitionNumberOfTargets) currentCount++;
            }
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  Colours
    // ══════════════════════════════════════════════════════════════════════

    internal static class AuthorableColors
    {
        /// <summary>Sets both gun / target colours everywhere the game keeps them.</summary>
        public static void Apply(Color left, Color right)
        {
            PlayerPreferences.I.GunColorLeft.Set(left);
            PlayerPreferences.I.GunColorRight.Set(right);
            KataConfig.I.leftHandColor = left;
            KataConfig.I.rightHandColor = right;
            for (int i = 0; i < PlayerPreferences.I.mColorPrefs.Count; i++)
            {
                if (PlayerPreferences.I.mColorPrefs[i].mName == "gun_color_left")
                    PlayerPreferences.I.mColorPrefs[i].mVal = left;
                else if (PlayerPreferences.I.mColorPrefs[i].mName == "gun_color_right")
                    PlayerPreferences.I.mColorPrefs[i].mVal = right;
            }
            TargetColorSetter.I.updateColors = true;
            TargetColorSetter.I.UpdateSlowColors(left, right);
            TargetColorSetter.I.UpdateFastColors(left, right);
            TargetColorSetter.I.UpdatePreviewBeamColors(left, right);
            if (MenuState.sState == MenuState.State.Launched) CueDartManager.I.SetUpColors();
        }
    }

    internal class ColorChange : Modifier
    {
        public Color LeftHandColor { get; set; }
        public Color RightHandColor { get; set; }
        private Color oldLeftHandColor;
        private Color oldRightHandColor;

        public override void Activate()
        {
            base.Activate();
            ChangeColors(true);
            AuthorableHooks.updateChainColor = true;
            AuthorableModifiers.activeColorChange = this;
        }

        public override void Deactivate()
        {
            base.Deactivate();
            ChangeColors(false);
            AuthorableModifiers.activeColorChange = null;
        }

        public void ChangeColors(bool enable)
        {
            Color lhColor;
            Color rhColor;
            if (enable)
            {
                oldLeftHandColor = KataConfig.I.leftHandColor;
                oldRightHandColor = KataConfig.I.rightHandColor;
                AuthorableModifiers.SetOldColors(oldLeftHandColor, oldRightHandColor);
                lhColor = LeftHandColor;
                rhColor = RightHandColor;
            }
            else
            {
                lhColor = oldLeftHandColor;
                rhColor = oldRightHandColor;
            }
            AuthorableColors.Apply(lhColor, rhColor);
        }

        public void UpdateColors(Color lhColor, Color rhColor)
        {
            AuthorableColors.Apply(lhColor, rhColor);
        }
    }

    internal class ColorUpdate : Modifier
    {
        public Color LeftHandColor { get; set; }
        public Color RightHandColor { get; set; }

        public override void Activate()
        {
            base.Activate();
            if (AuthorableModifiers.activeColorChange != null)
                AuthorableModifiers.activeColorChange.UpdateColors(LeftHandColor, RightHandColor);
        }
    }

    internal class ColorSwap : Modifier
    {
        public override void Activate()
        {
            base.Activate();
            SwapColors(true);
            AuthorableHooks.updateChainColor = true;
        }

        public override void Deactivate()
        {
            base.Deactivate();
            SwapColors(false);
        }

        public void SwapColors(bool enable)
        {
            Color leftHandColor, rightHandColor;
            if (enable)
            {
                leftHandColor = KataConfig.I.rightHandColor;
                rightHandColor = KataConfig.I.leftHandColor;
            }
            else
            {
                leftHandColor = KataConfig.I.leftHandColor;
                rightHandColor = KataConfig.I.rightHandColor;
            }

            Target[] targets = UnityEngine.Object.FindObjectsOfType<Target>();
            for (int i = 0; i < targets.Length; i++)
            {
                Target t = targets[i];
                if (t == null || t.mCue == null || t.chainLine == null) continue;
                if (t.mCue.behavior != Target.TargetBehavior.Chain) continue;
                Color c = t.mCue.handType == Target.TargetHandType.Left ? leftHandColor : rightHandColor;
                t.chainLine.startColor = c;
                t.chainLine.endColor = c;
            }

            AuthorableColors.Apply(leftHandColor, rightHandColor);
        }
    }

    internal class Psychedelia : Modifier
    {
        private const float DefaultPsychedeliaPhaseSeconds = 14.28f;
        private float psychedeliaTimer;

        public override void Activate()
        {
            Amount /= 20f;
            AuthorableModifiers.activePsychedelia = this;
            base.Activate();
            MelonCoroutines.Start(DoPsychedelia());
        }

        public override void Deactivate()
        {
            AuthorableModifiers.activePsychedelia = null;
            base.Deactivate();
            GameplayModifiers.I.mPsychedeliaPhase = 0.000001f;
        }

        private IEnumerator DoPsychedelia()
        {
            while (Active)
            {
                float phaseTime = DefaultPsychedeliaPhaseSeconds / Amount;
                if (psychedeliaTimer <= phaseTime)
                {
                    psychedeliaTimer += Time.deltaTime;
                    GameplayModifiers.I.mPsychedeliaPhase = psychedeliaTimer / phaseTime;
                }
                else
                {
                    psychedeliaTimer = 0;
                }
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }
    }

    internal class PsychedeliaUpdate : Modifier
    {
        public override void Activate()
        {
            Amount /= 50f;
            base.Activate();
            if (AuthorableModifiers.activePsychedelia == null) return;
            AuthorableModifiers.activePsychedelia.Amount = Amount;
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  Arena
    // ══════════════════════════════════════════════════════════════════════

    internal class ArenaChange : Modifier
    {
        public string oldArena;
        public List<string> ArenaOptions { get; set; } = new List<string>();
        public bool Preload { get; set; }

        public override void Activate()
        {
            base.Activate();
            oldArena = PlayerPreferences.I.Environment.Get();
            foreach (string option in ArenaOptions)
            {
                if (ChangeArena(option))
                {
                    MelonCoroutines.Start(AuthorableModifiers.ISetDefaultArenaBrightness());
                    break;
                }
            }
            AuthorableModifiers.SetOldArena(oldArena);
        }

        private bool ChangeArena(string option)
        {
            // Built-in arenas and loaded custom ones (EX's loader, or Arena Loader while it's installed).
            if (!Arenas.HasScene(option)) return false;
            if (oldArena == option) return false;
            PlayerPreferences.I.Environment.Set(option);
            EnvironmentLoader.I.SwitchEnvironment();
            return true;
        }
    }

    internal class ArenaRotation : Modifier
    {
        public bool Continuous { get; set; }
        public bool Incremental { get; set; }

        public override void Activate()
        {
            if (!IsSingleUse) Amount /= 100f;
            base.Activate();
            if (Incremental)
            {
                Amount *= 2f;
                MelonCoroutines.Start(DoRotationIncremental());
            }
            if (Continuous)
                MelonCoroutines.Start(DoRotation());
            else
                AuthorableSkybox.RotateSkybox(Amount);
        }

        private IEnumerator DoRotationIncremental()
        {
            float startTick = AudioDriver.I.mCachedTick;
            while (Active)
            {
                float currentRot = Mathf.Lerp(0f, Amount, Progress(startTick, EndTick));
                AuthorableSkybox.RotateSkybox(currentRot);
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        private IEnumerator DoRotation()
        {
            while (Active)
            {
                AuthorableSkybox.RotateSkybox(Amount);
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }
    }

    internal class ArenaBrightness : Modifier
    {
        public bool Continuous { get; set; }
        public bool Strobo { get; set; }

        public override void Activate()
        {
            base.Activate();
            if (AuthorableModifiers.skyboxLimitSet) Amount *= AuthorableModifiers.skyboxLimit;
            if (!Continuous) Amount *= AuthorableConfig.Intensity;
            if (Strobo)
            {
                MelonCoroutines.Start(DoStrobo());
            }
            else if (Continuous)
            {
                MelonCoroutines.Start(ExposureChangeContinuous());
            }
            else
            {
                float newExposure = AuthorableModifiers.defaultArenaBrightness / 100f * Amount;
                AuthorableSkybox.SetExposure(newExposure);
                AuthorableSkybox.SetReflection(.5f + (newExposure * .5f));
            }
        }

        private IEnumerator DoStrobo()
        {
            float dir = 1;
            Material sky = RenderSettings.skybox;
            if (sky != null && AuthorableModifiers.defaultArenaBrightness / sky.GetFloat("_Exposure") >= .5f) dir = 0;
            float interval = 480f / Amount;
            float nextStrobe = StartTick;
            while (Active)
            {
                if (nextStrobe <= AudioDriver.I.mCachedTick)
                {
                    float amnt = AuthorableModifiers.defaultArenaBrightness * dir;
                    if (dir == 1)
                    {
                        amnt *= AuthorableConfig.Intensity;
                        if (AuthorableModifiers.skyboxLimitSet) amnt *= AuthorableModifiers.skyboxLimit;
                    }
                    AuthorableSkybox.SetExposure(amnt);
                    AuthorableSkybox.SetReflection(.5f + (amnt * .5f));
                    dir = dir == 1 ? 0 : 1;
                    nextStrobe += interval;
                }
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        private IEnumerator ExposureChangeContinuous()
        {
            float dir = 1;
            float newAmount = AuthorableModifiers.defaultArenaBrightness / 1000f * Amount;
            if (AuthorableSkybox.CurrentExposure > AuthorableModifiers.defaultArenaBrightness)
                AuthorableSkybox.CurrentExposure = AuthorableModifiers.defaultArenaBrightness;
            while (Active)
            {
                if (AuthorableSkybox.CurrentExposure >= AuthorableModifiers.defaultArenaBrightness) dir = -1;
                else if (AuthorableSkybox.CurrentExposure <= 0f) dir = 1;
                AuthorableSkybox.ChangeExposure(newAmount * dir);
                AuthorableSkybox.ChangeReflectionStrength(newAmount * dir);
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        public override void Deactivate()
        {
            base.Deactivate();
            // Back to the player's own sky (the original used Arena Loader's user brightness / reflection).
            AuthorableSkybox.SetExposure(AuthorableModifiers.RestingExposure);
            AuthorableSkybox.SetReflection(AuthorableModifiers.RestingReflection);
        }
    }

    internal class Fader : Modifier
    {
        public override void Activate()
        {
            base.Activate();
            if (Amount > AuthorableModifiers.defaultArenaBrightness) Amount = AuthorableModifiers.defaultArenaBrightness;
            Amount *= AuthorableConfig.Intensity;
            if (AuthorableModifiers.skyboxLimitSet) Amount *= AuthorableModifiers.skyboxLimit;
            MelonCoroutines.Start(Fade());
        }

        private IEnumerator Fade()
        {
            Material sky = RenderSettings.skybox;
            float oldExposure = sky != null ? sky.GetFloat("_Exposure") : AuthorableSkybox.CurrentExposure;
            float oldReflection = RenderSettings.reflectionIntensity;
            AuthorableSkybox.CurrentExposure = oldExposure;
            float startTick = AudioDriver.I.mCachedTick;
            float targetReflection = .5f + (Amount * .5f);
            while (Active)
            {
                float t = Progress(startTick, EndTick);
                float currentExp = Mathf.Lerp(oldExposure, Amount, t);
                float currentReflection = Mathf.Lerp(oldReflection, targetReflection, t);
                // Port: the original stored the reflection as the current exposure here.
                AuthorableSkybox.SetExposure(currentExp);
                AuthorableSkybox.SetReflection(currentReflection);
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        public override void Deactivate()
        {
            base.Deactivate();
            AuthorableSkybox.SetExposure(Amount * AuthorableConfig.Intensity);
            AuthorableSkybox.SetReflection(.5f + (.5f * Amount));
        }
    }

    internal class SkyboxLimiter : Modifier
    {
        public override void Activate()
        {
            base.Activate();
            AuthorableModifiers.skyboxLimit = Amount;
        }
    }

    internal class SkyboxColor : Modifier
    {
        private Color targetColor;
        private Color oldColor;
        private readonly bool reset;

        public SkyboxColor(ModifierType _type, float _amount, float _startTick, float _endTick, float r, float g, float b, bool _reset)
        {
            if (_amount == 0f) _amount = 1f;
            Amount = _amount;
            Type = _type;
            StartTick = _startTick;
            EndTick = _endTick;
            reset = _reset;
            targetColor = new Color(r * Amount, g * Amount, b * Amount, 0f);
        }

        public override void Activate()
        {
            if (reset) targetColor = AuthorableModifiers.defaultSkyboxColor;
            SkyboxControl skyboxControl = UnityEngine.Object.FindObjectOfType<SkyboxControl>();
            if (skyboxControl != null) skyboxControl.enabled = false;
            base.Activate();
            Material sky = RenderSettings.skybox;
            if (sky == null) return;
            oldColor = sky.GetColor("_Tint");
            if (IsSingleUse) UpdateColor(targetColor);
            else MelonCoroutines.Start(SmoothColorChange());
        }

        private IEnumerator SmoothColorChange()
        {
            int generation = AuthorableModifiers.Generation;
            float startTick = AudioDriver.I.mCachedTick;
            float t = 0f;
            // Port: also stops when the modifiers are reset (it used to keep tinting the sky
            // after the song if it was cut mid-transition).
            while ((Active || t < 1f) && generation == AuthorableModifiers.Generation)
            {
                t = Progress(startTick, EndTick);
                UpdateColor(Color.Lerp(oldColor, targetColor, t));
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        private static void UpdateColor(Color col)
        {
            Material sky = RenderSettings.skybox;
            if (sky != null) sky.SetColor("_Tint", col);
        }
    }

    internal class ArenaManipulation : Modifier
    {
        public string AmountX { get; set; }
        public string AmountY { get; set; }
        public string AmountZ { get; set; }
        public bool Preload { get; set; }
        public bool Reset { get; set; }
        public bool ShortestRoute { get; set; }

        private readonly Transform world;
        private Vector3 targetAmount;
        private Vector3 currentAmount;

        public ArenaManipulation()
        {
            GameObject go = GameObject.Find("World");
            world = go != null ? go.transform : null;
        }

        public override void Activate()
        {
            if (world == null) return;
            GetCurrentAmount();
            GetTargetAmount();
            if (Preload)
            {
                SetAmount(targetAmount, true);
                return;
            }
            base.Activate();
            if (EndTick == StartTick || EndTick == 0) SetAmount(targetAmount, true);
            else MelonCoroutines.Start(DoManipulation());
        }

        private void GetCurrentAmount()
        {
            switch (Type)
            {
                case ModifierType.ArenaPosition: currentAmount = world.position; break;
                case ModifierType.ArenaScale: currentAmount = world.localScale; break;
                case ModifierType.ArenaSpin: currentAmount = world.eulerAngles; break;
            }
        }

        private void GetTargetAmount()
        {
            if (Reset)
            {
                switch (Type)
                {
                    case ModifierType.ArenaPosition: targetAmount = Vector3.zero; break;
                    case ModifierType.ArenaScale: targetAmount = Vector3.one; break;
                    case ModifierType.ArenaSpin: targetAmount = Vector3.zero; break;
                }
                return;
            }
            targetAmount.x = Parse(AmountX, currentAmount.x);
            targetAmount.y = Parse(AmountY, currentAmount.y);
            targetAmount.z = Parse(AmountZ, currentAmount.z);
        }

        private static float Parse(string s, float fallback)
        {
            if (string.IsNullOrEmpty(s)) return fallback;
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
        }

        private IEnumerator DoManipulation()
        {
            while (Active)
            {
                float t = Progress(StartTick, EndTick);
                Vector3 amnt = new Vector3(
                    Mathf.Lerp(currentAmount.x, targetAmount.x, t),
                    Mathf.Lerp(currentAmount.y, targetAmount.y, t),
                    Mathf.Lerp(currentAmount.z, targetAmount.z, t));
                SetAmount(amnt, false, t);
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
            // Port: not after a reset (the arena is already back to normal then).
            if (world != null && AuthorableModifiers.modifiersFound) SetAmount(targetAmount, true);
        }

        private void SetAmount(Vector3 amount, bool instant, float t = 1f)
        {
            if (world == null) return;
            switch (Type)
            {
                case ModifierType.ArenaPosition:
                    world.position = amount;
                    break;
                case ModifierType.ArenaScale:
                    world.localScale = amount;
                    break;
                case ModifierType.ArenaSpin:
                    if (Reset && instant) world.rotation = Quaternion.identity;
                    else if (ShortestRoute) world.rotation = Quaternion.Lerp(Quaternion.Euler(currentAmount), Quaternion.Euler(targetAmount), t);
                    else world.rotation = Quaternion.Euler(amount);
                    break;
            }
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  Text
    // ══════════════════════════════════════════════════════════════════════

    internal class OverlaySetter : Modifier
    {
        public string Mapper { get; set; }
        public string SongInfo { get; set; }

        public override void Activate()
        {
            base.Activate();
            ExScoring.ScoreOverlay.SetSongInfoOverride(SongInfo, Mapper);
        }
    }

    internal class TextPopup : Modifier
    {
        private readonly string text;
        private readonly float size;
        private readonly bool glow;
        private readonly bool faceForward;
        private readonly bool isEvent;
        private Vector3 modifierTextPosition = new Vector3(0f, 4f, 25f);

        public TextPopup(ModifierType _type, float _startTick, float _endTick, string _text, float _size,
                         float _xoff, float _yoff, float _zoff, bool _glow, bool _faceForward)
        {
            Type = _type;
            StartTick = _startTick;
            EndTick = _endTick;
            text = _text ?? "";
            if (_size == 0f)
            {
                // Size 0 on a one-tick popup was an "event" for the original mod's LED API: nothing to show.
                if (StartTick == EndTick || EndTick == 0)
                {
                    IsSingleUse = true;
                    isEvent = true;
                    return;
                }
                _size = 20f;
            }
            size = _size;
            glow = _glow;
            faceForward = _faceForward;
            modifierTextPosition += new Vector3(_xoff, _yoff, _zoff);
        }

        public override void Activate()
        {
            base.Activate();
            if (isEvent) return;
            AuthorableModifiers.DebugTextPopup(text, size, modifierTextPosition, glow, faceForward, StartTick);
        }

        public override void Deactivate()
        {
            base.Deactivate();
            if (isEvent) return;
            AuthorableModifiers.DestroyPopup(StartTick);
        }
    }

    // ══════════════════════════════════════════════════════════════════════
    //  Automatic lighting
    // ══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Lights the arena from the map's targets. The first AutoLighting of a song prepares the
    /// events for all of them (Preload, from AuthorableModifiers.ApplyZOffset once the cues are
    /// loaded); each one plays the events inside its own time span.
    /// Port: preparation runs on the main thread (it used Task.Run on Il2Cpp objects), the
    /// prepared map values are shared by all AutoLightings of the song, and section intensity
    /// reads the filtered cue list it is given.
    /// </summary>
    internal class AutoLighting : Modifier
    {
        private const float IntensityNormExp = .5f;
        private const float IntensityWeight = 1.5f;
        private const float ThresholdIncrement = .225f;
        private const float FadeOutTime = 240f;
        private const float DefaultPsychedeliaPhaseSeconds = 14.28f;

        public bool PulseMode { get; set; }
        public float OriginalMaxBrightness { get; set; }

        private object faderToken;
        private object fadeToBlackToken;
        private object lightshowToken;
        private object psyToken;
        private float fadeToBlackStartTick;
        private float fadeToBlackEndTick;
        private float fadeToBlackExposure;
        private float fadeToBlackReflection;
        private float lastPsyTimer;
        private float psychedeliaTimer;

        private static float maxBrightness;
        private static float mapIntensity = 1f;
        private static int startIndex;
        private static readonly List<BrightnessEvent> brightnessEvents = new List<BrightnessEvent>();
        private static readonly List<PsyEvent> psyEvents = new List<PsyEvent>();
        private static List<Tuple<float, float>> activeTimes = new List<Tuple<float, float>>();

        public override void Activate()
        {
            base.Activate();
            StartLightshow();
        }

        public override void Deactivate()
        {
            base.Deactivate();
            StopLightshow();
        }

        public void Preload(List<Tuple<float, float>> timeSpans, float newEndTick)
        {
            if (!AuthorableConfig.Enabled) return;
            activeTimes = timeSpans ?? new List<Tuple<float, float>>();
            EndTick = newEndTick;
            PrepareLightshow();
        }

        public void StartLightshow()
        {
            StopLightshow();
            Active = true;
            lightshowToken = MelonCoroutines.Start(BetterLightshow());
            if (PulseMode)
            {
                fadeToBlackStartTick = AudioDriver.I.mCachedTick;
                fadeToBlackEndTick = fadeToBlackStartTick + (FadeOutTime / mapIntensity);
                Material sky = RenderSettings.skybox;
                fadeToBlackExposure = sky != null ? sky.GetFloat("_Exposure") : 0f;
                fadeToBlackReflection = RenderSettings.reflectionIntensity;
                fadeToBlackToken = MelonCoroutines.Start(FadeToBlack());
            }
        }

        public void StopLightshow()
        {
            Stop(ref faderToken);
            Stop(ref lightshowToken);
            Stop(ref fadeToBlackToken);
            Stop(ref psyToken);
        }

        private static void Stop(ref object token)
        {
            if (token == null) return;
            try { MelonCoroutines.Stop(token); } catch { }
            token = null;
        }

        private static float CalculateIntensity(float startTick, float endTick, List<SongCues.Cue> cues)
        {
            float intensity = 0f;
            bool indexSet = false;
            for (int i = startIndex; i < cues.Count; i++)
            {
                SongCues.Cue cue = cues[i];
                if (cue.tick >= endTick) break;
                if (cue.tick >= startTick)
                {
                    intensity += GetTargetAmount((Hitsound)cue.velocity, cue.behavior);
                    if (!indexSet)
                    {
                        indexSet = true;
                        startIndex = i;
                    }
                }
            }
            float ms = AudioDriver.TickSpanToMs(SongDataHolder.I.songData, startTick, endTick);
            if (ms <= 0f) return 0f;
            return intensity / ms * 1000f;
        }

        private void PrepareLightshow()
        {
            maxBrightness = AuthorableModifiers.defaultArenaBrightness * OriginalMaxBrightness;
            if (SongCues.I == null || SongCues.I.mCues == null) return;
            List<SongCues.Cue> cues = SongCues.I.mCues.cues.ToList();
            if (cues.Count == 0) return;

            startIndex = 0;
            mapIntensity = CalculateIntensity(cues.First().tick, cues.Last().tick, cues);
            if (mapIntensity <= 0f) mapIntensity = 1f;

            cues.RemoveAll(c => c.behavior == Target.TargetBehavior.Dodge);
            if (cues.Count == 0) return;

            Material sky = RenderSettings.skybox;
            AuthorableSkybox.CurrentExposure = sky != null ? sky.GetFloat("_Exposure") : AuthorableSkybox.CurrentExposure;
            brightnessEvents.Clear();
            psyEvents.Clear();

            if (!PulseMode) PrepareSections(cues);
            else PreparePulse(cues);

            brightnessEvents.Sort((a, b) => a.startTick.CompareTo(b.startTick));
            DebugLog.Log("[Authorable] automatic lighting: " + brightnessEvents.Count + " brightness / " + psyEvents.Count + " psychedelia event(s)");
        }

        private void PreparePulse(List<SongCues.Cue> cues)
        {
            foreach (SongCues.Cue cue in cues)
            {
                float amount = GetTargetAmount((Hitsound)cue.velocity, cue.behavior) * 2f;
                float end = cue.tick + (FadeOutTime / mapIntensity);
                brightnessEvents.Add(new BrightnessEvent(amount, cue.tick, end, .5f));
                if (cue.nextCue != null)
                {
                    if (psyEvents.Count == 0 || psyEvents.Last().startTick != cue.tick) PreparePsychedelia(cue);
                }
            }
        }

        private static void PreparePsychedelia(SongCues.Cue cue)
        {
            if (!AuthorableConfig.EnablePsychedelia) return;
            if (cue.behavior != Target.TargetBehavior.Melee && cue.behavior != Target.TargetBehavior.ChainStart && cue.behavior != Target.TargetBehavior.Hold) return;

            List<float> ticks = new List<float>();
            if (cue.behavior == Target.TargetBehavior.ChainStart) LookForEndOfChain(cue, ticks);
            else LookForLastBehavior(cue, new[] { Target.TargetBehavior.Melee }, ticks);

            if (cue.behavior == Target.TargetBehavior.Hold && cue.tickLength >= 1920f)
                psyEvents.Add(new PsyEvent(cue.tick, cue.tick + cue.tickLength - 960f));
            else if (ticks.Count > 0 && ticks[0] - cue.tick >= 1920f && cue.behavior == Target.TargetBehavior.Melee)
                psyEvents.Add(new PsyEvent(cue.tick, ticks[0] - 960f));
        }

        private static void PrepareSections(List<SongCues.Cue> cues)
        {
            const float span = 7680f;
            float sectionStart = cues[0].tick;
            float sectionEnd = sectionStart + span;
            float previousSectionBrightness = maxBrightness * .5f;
            ExposureState expState = ExposureState.Dark;
            List<Section> sections = new List<Section>();
            int numSections = Mathf.FloorToInt(cues.Last().tick / span) + 1;

            startIndex = 0;
            for (int i = 0; i < numSections; i++)
            {
                CalculateSections(cues, sections, sectionStart, sectionEnd, ThresholdIncrement);
                sectionStart = sectionEnd;
                sectionEnd += span;
            }
            startIndex = 0;
            sections.Sort((a, b) => a.start.CompareTo(b.start));

            foreach (Section section in sections)
            {
                float sectionBrightnessSum = 0f;
                List<SongCues.Cue> sectionCues = new List<SongCues.Cue>();
                float sectionBrightness = 0f;
                float sectionTargetBrightness = GetSectionTargetBrightness(expState, section.intensity);

                foreach (SongCues.Cue cue in cues)
                {
                    if (cue.tick > section.end) break;
                    if (cue.tick >= section.start && cue.tick < section.end)
                    {
                        sectionCues.Add(cue);
                        sectionBrightness += GetTargetAmount((Hitsound)cue.velocity, cue.behavior);
                    }
                }

                if (sectionBrightness == 0f || sectionCues.Count == 0) continue;

                sectionCues.Sort((a, b) => a.tick.CompareTo(b.tick));
                foreach (SongCues.Cue cue in sectionCues)
                {
                    if (cue.nextCue == null) break;
                    if (cue.behavior == Target.TargetBehavior.Dodge) continue;

                    sectionBrightnessSum += (GetTargetAmount((Hitsound)cue.velocity, cue.behavior) / sectionBrightness) * (sectionTargetBrightness - previousSectionBrightness);
                    float brightness = previousSectionBrightness + sectionBrightnessSum;
                    float end = cue.tick + 240f;

                    if (brightnessEvents.Count > 0 && brightnessEvents.Last().startTick == cue.tick)
                    {
                        BrightnessEvent be = brightnessEvents.Last();
                        be.brightness = brightness;
                        if (cue.nextCue.tick > be.endTick && cue.nextCue.behavior != Target.TargetBehavior.Dodge)
                            be.endTick = end;
                        brightnessEvents[brightnessEvents.Count - 1] = be;
                        if (psyEvents.Count > 0 && psyEvents.Last().startTick != cue.tick) PreparePsychedelia(cue);
                    }
                    else
                    {
                        brightnessEvents.Add(new BrightnessEvent(brightness, cue.tick, cue.nextCue.tick, previousSectionBrightness));
                        PreparePsychedelia(cue);
                    }
                }
                expState = expState == ExposureState.Light ? ExposureState.Dark : ExposureState.Light;
                previousSectionBrightness = sectionTargetBrightness;
            }
        }

        private static void CalculateSections(List<SongCues.Cue> cues, List<Section> sections, float start, float end, float threshold)
        {
            float intensity = CalculateIntensity(start, end, cues);
            intensity /= Mathf.Pow(mapIntensity, IntensityNormExp);
            intensity = (float)Math.Tanh(IntensityWeight * intensity);
            float span = end - start;
            if (span > 480f)
            {
                if (threshold >= (float)Math.Tanh(IntensityWeight * intensity))
                {
                    sections.Add(new Section(start, end, intensity));
                    return;
                }
                threshold += ThresholdIncrement;
                CalculateSections(cues, sections, start, end - span / 2, threshold);
                CalculateSections(cues, sections, end - span / 2, end, threshold);
            }
            else
            {
                sections.Add(new Section(start, end, intensity));
            }
        }

        private static float GetSectionTargetBrightness(ExposureState state, float intensity)
        {
            float sign = state == ExposureState.Light ? -1 : 1;
            return (float)(.5f + sign * Math.Tanh(IntensityWeight * intensity) / 2) * maxBrightness;
        }

        private static bool IsActive(float start, float end)
        {
            return activeTimes.Any(span => span.Item1 <= start && span.Item2 >= end);
        }

        private IEnumerator BetterLightshow()
        {
            float now = AudioDriver.I.mCachedTick;
            brightnessEvents.RemoveAll(e => e.startTick < now || !IsActive(e.startTick, e.endTick));
            psyEvents.RemoveAll(e => e.startTick < now || !IsActive(e.startTick, e.endTick));

            while (Active)
            {
                float tick = AudioDriver.I.mCachedTick;
                if (psyEvents.Count > 0 && psyEvents[0].startTick <= tick)
                {
                    Stop(ref psyToken);
                    psyToken = MelonCoroutines.Start(DoPsychedelia(psyEvents[0].startTick, psyEvents[0].endTick));
                    psyEvents.RemoveAt(0);
                }
                if (brightnessEvents.Count == 0) yield break;
                if (brightnessEvents[0].startTick <= tick)
                {
                    BrightnessEvent e = brightnessEvents[0];
                    if (!PulseMode)
                    {
                        Stop(ref faderToken);
                        faderToken = MelonCoroutines.Start(BetterFade(e.startTick, e.endTick, e.brightness));
                    }
                    else
                    {
                        fadeToBlackStartTick = e.startTick;
                        fadeToBlackEndTick = fadeToBlackStartTick + (FadeOutTime / mapIntensity);
                        Material sky = RenderSettings.skybox;
                        float curr = (sky != null ? sky.GetFloat("_Exposure") : 0f) + e.brightness;
                        float newAmount = curr > maxBrightness ? maxBrightness : curr;
                        float newReflection = maxBrightness > 0f ? newAmount / maxBrightness : 0f;
                        newReflection = .5f + (newAmount * newReflection);
                        fadeToBlackExposure = newAmount;
                        fadeToBlackReflection = newReflection;
                    }
                    brightnessEvents.RemoveAt(0);
                }
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        private static float GetTargetAmount(Hitsound hitsound, Target.TargetBehavior behavior)
        {
            float step = maxBrightness / 100f;
            float amount = 0.1f;
            switch (hitsound)
            {
                case Hitsound.ChainNode: amount = step * 5f; break;
                case Hitsound.ChainStart: amount = step * 15f; break;
                case Hitsound.Kick: amount = step * 25f; break;
                case Hitsound.Snare: amount = step * 40f; break;
                case Hitsound.Percussion: amount = step * 60f; break;
                case Hitsound.Melee: amount = step * 80f; break;
                case Hitsound.Silent: amount = 0f; break;
            }
            if (behavior == Target.TargetBehavior.Melee)
            {
                if (hitsound != Hitsound.Melee)
                    amount = hitsound == Hitsound.Snare ? step * 60f : step * 5f;
            }
            else if (hitsound == Hitsound.Melee)
            {
                amount = 0f;
            }
            return amount * AuthorableConfig.Intensity * .5f;
        }

        private static void LookForEndOfChain(SongCues.Cue cue, List<float> ticks)
        {
            while (true)
            {
                if (cue.nextCue == null) { ticks.Add(cue.tick); return; }
                if (cue.nextCue.behavior != Target.TargetBehavior.Chain) { ticks.Add(cue.nextCue.tick); return; }
                cue = cue.nextCue;
            }
        }

        private static void LookForLastBehavior(SongCues.Cue cue, Target.TargetBehavior[] behaviors, List<float> ticks)
        {
            while (true)
            {
                if (cue.nextCue == null) { ticks.Add(cue.tick); return; }
                bool follow = false;
                for (int i = 0; i < behaviors.Length; i++)
                {
                    if (cue.nextCue.behavior != behaviors[i]) continue;
                    if (cue.behavior == Target.TargetBehavior.Hold && cue.nextCue.behavior == Target.TargetBehavior.Hold && cue.tick == cue.nextCue.tick) continue;
                    if (cue.behavior == Target.TargetBehavior.Melee && cue.nextCue.behavior == Target.TargetBehavior.Melee && cue.tick == cue.nextCue.tick) continue;
                    follow = true;
                    break;
                }
                if (!follow) { ticks.Add(cue.nextCue.tick); return; }
                cue = cue.nextCue;
            }
        }

        private IEnumerator BetterFade(float startTick, float endTick, float targetExposure)
        {
            Material sky = RenderSettings.skybox;
            float oldExposure = sky != null ? sky.GetFloat("_Exposure") : 0f;
            float oldReflection = RenderSettings.reflectionIntensity;
            float targetReflection = .5f + (targetExposure * .5f);
            float t = 0f;
            while (t < 1f && Active)
            {
                t = Progress(startTick, endTick);
                float currentExp = Mathf.Clamp(Mathf.Lerp(oldExposure, targetExposure, t), 0f, OriginalMaxBrightness);
                float currentRef = Mathf.Clamp(Mathf.Lerp(oldReflection, targetReflection, t), .5f, OriginalMaxBrightness);
                AuthorableSkybox.SetExposure(currentExp);
                AuthorableSkybox.SetReflection(currentRef);
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        private IEnumerator FadeToBlack()
        {
            AuthorableSkybox.CurrentExposure = fadeToBlackExposure;
            while (Active)
            {
                float t = Progress(fadeToBlackStartTick, fadeToBlackEndTick);
                if (t >= 0f)
                {
                    float currentExp = Mathf.Clamp(Mathf.Lerp(fadeToBlackExposure, 0f, t), 0f, OriginalMaxBrightness);
                    float currentRef = Mathf.Clamp(Mathf.Lerp(fadeToBlackReflection, .5f, t), .5f, OriginalMaxBrightness);
                    AuthorableSkybox.SetExposure(currentExp);
                    AuthorableSkybox.SetReflection(currentRef);
                }
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        private IEnumerator DoPsychedelia(float start, float end)
        {
            psychedeliaTimer = lastPsyTimer;
            while (Active)
            {
                float amount = SongDataHolder.I.songData.GetTempo(start) / 50f;
                float phaseTime = DefaultPsychedeliaPhaseSeconds / amount;
                if (psychedeliaTimer <= phaseTime)
                {
                    psychedeliaTimer += Time.deltaTime;
                    GameplayModifiers.I.mPsychedeliaPhase = psychedeliaTimer / phaseTime;
                }
                else
                {
                    psychedeliaTimer = 0;
                }
                if (AudioDriver.I.mCachedTick > end)
                {
                    lastPsyTimer = psychedeliaTimer;
                    psychedeliaTimer = 0;
                    yield break;
                }
                yield return new WaitForSecondsRealtime(Time.unscaledDeltaTime);
            }
        }

        private enum ExposureState { Dark, Light }

        private enum Hitsound
        {
            ChainStart = 1,
            ChainNode = 2,
            Melee = 3,
            Kick = 20,
            Percussion = 60,
            Snare = 127,
            Silent = 999
        }

        private struct BrightnessEvent
        {
            public float brightness;
            public float startTick;
            public float endTick;
            public float previousSectionBrightness;

            public BrightnessEvent(float _brightness, float _startTick, float _endTick, float _previousSectionBrightness)
            {
                brightness = _brightness;
                startTick = _startTick;
                endTick = _endTick;
                previousSectionBrightness = _previousSectionBrightness;
            }
        }

        private struct PsyEvent
        {
            public float startTick;
            public float endTick;

            public PsyEvent(float _startTick, float _endTick)
            {
                startTick = _startTick;
                endTick = _endTick;
            }
        }

        private struct Section
        {
            public float start;
            public float end;
            public float intensity;

            public Section(float _start, float _end, float _intensity)
            {
                start = _start;
                end = _end;
                intensity = _intensity;
            }
        }
    }
}