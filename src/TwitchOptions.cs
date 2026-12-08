using System;
using System.Reflection;
using MelonLoader;
using TMPro;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Options > Twitch: the game's in-game chat settings (normally split between the Spectator Cam
    /// page and nowhere at all for the channel) plus the emote providers.
    ///
    /// Chat settings are the game's own PlayerPreferences (ShowStreamChat, HideStreamChatDuringGameplay,
    /// ShowStreamChatOnCam, StreamChatYaw/Pitch/Depth/Scale, TwitchChatChannel). StreamChatView.Update
    /// polls them every frame and applies show/hide, the spectator layer and channel changes itself;
    /// it only repositions the chat on its own options page, so this page calls UpdatePosition.
    /// The channel switches once the keyboard is closed (the game waits on KeyboardEntry.sIsKeyboardShowing).
    ///
    /// Emote prefs are hidden "Twitch_*" entries in the ExScoring category, all on by default.
    /// </summary>
    internal static class TwitchOptions
    {
        public const string CategoryId = "opt_twitch";
        private const string P = "Twitch_";

        private const float DefaultYaw = -46f, DefaultPitch = -20f, DefaultDepth = 15f, DefaultScale = 1f;
        private const int MaxChannelLength = 25;

        /// <summary>The channel name is being typed on the keyboard.</summary>
        public static bool EnteringChannel { get; private set; }

        private static string channelText = "";
        private static TextMeshPro channelLabel;
        private static TextMeshPro statusLabel;
        private static float nextStatusUpdate;

        // ════════════════════════════════════════════════════════════
        //  Prefs
        // ════════════════════════════════════════════════════════════

        /// <summary>From Config.RegisterConfig, before Load.</summary>
        public static void Register()
        {
            string c = Config.Category;
            MelonPrefs.RegisterBool(c, P + "BTTV", true, "");
            MelonPrefs.RegisterBool(c, P + "FFZ", true, "");
            MelonPrefs.RegisterBool(c, P + "7TV", true, "");
            MelonPrefs.RegisterBool(c, P + "AnimatedEmotes", true, "");
        }

        /// <summary>From Config.OnModSettingsApplied.</summary>
        public static void Load()
        {
            string c = Config.Category;
            TwitchEmotes.UseBttv = MelonPrefs.GetBool(c, P + "BTTV");
            TwitchEmotes.UseFfz = MelonPrefs.GetBool(c, P + "FFZ");
            TwitchEmotes.UseSevenTv = MelonPrefs.GetBool(c, P + "7TV");
            TwitchEmotes.Animate = MelonPrefs.GetBool(c, P + "AnimatedEmotes");
            TwitchEmotes.OnSettingsChanged();
        }

        private static void SaveBool(string name, bool value)
        {
            MelonPrefs.SetBool(Config.Category, P + name, value);
            MelonPrefs.SaveConfig();
            TwitchEmotes.OnSettingsChanged();
        }

        // ════════════════════════════════════════════════════════════
        //  Page
        // ════════════════════════════════════════════════════════════

        public static void BuildPage()
        {
            channelLabel = null;
            statusLabel = null;

            PlayerPreferences prefs = PlayerPreferences.I;
            if (prefs == null)
            {
                OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Twitch <size=60%>the game's settings aren't loaded yet</size>"));
                return;
            }

            // ── Chat ──
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "In-Game Chat"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Show Chat", () => GetBool(p => p.ShowStreamChat),
                    v => SetBool(p => p.ShowStreamChat, v),
                    "Shows the Twitch chat of the channel below in the game (read-only, no login needed)"),
                OptionsMenuClone.CreateToggle(1, "Hide During Gameplay", () => GetBool(p => p.HideStreamChatDuringGameplay),
                    v => SetBool(p => p.HideStreamChatDuringGameplay, v),
                    "Hides the chat while a song is playing"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "Show On Spectator Cam", () => GetBool(p => p.ShowStreamChatOnCam),
                    v => SetBool(p => p.ShowStreamChatOnCam, v),
                    "Lets the spectator camera (the desktop view) see the chat"),
                OptionsMenuClone.CreateButton(1, EnteringChannel ? "Cancel" : "Change Channel",
                    () => { if (EnteringChannel) CancelChannelEntry(); else StartChannelEntry(); },
                    "Type the Twitch channel to show on the keyboard, then press Done"));

            GameObject channelHeader = OptionsMenuClone.CreateHeader(0, ChannelLabelText());
            channelLabel = channelHeader.GetComponentInChildren<TextMeshPro>(true);
            OptionsMenuClone.AddRow(channelHeader);
            if (EnteringChannel) KeepKeyboardUp();

            GameObject statusHeader = OptionsMenuClone.CreateHeader(0, StatusText());
            statusLabel = statusHeader.GetComponentInChildren<TextMeshPro>(true);
            OptionsMenuClone.AddRow(statusHeader);

            // ── Position ──
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Chat Position"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateSlider(0, "Horizontal Angle", () => GetFloat(p => p.StreamChatYaw, DefaultYaw),
                    v => SetFloat(p => p.StreamChatYaw, v), -180f, 180f, 2f, DefaultYaw,
                    v => v.ToString("N0") + "°", "Where the chat sits around you (negative: to the left)"),
                OptionsMenuClone.CreateSlider(1, "Vertical Angle", () => GetFloat(p => p.StreamChatPitch, DefaultPitch),
                    v => SetFloat(p => p.StreamChatPitch, v), -180f, 180f, 2f, DefaultPitch,
                    v => v.ToString("N0") + "°", "How high the chat sits (negative: above)"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateSlider(0, "Distance", () => GetFloat(p => p.StreamChatDepth, DefaultDepth),
                    v => SetFloat(p => p.StreamChatDepth, v), 1f, 50f, 0.5f, DefaultDepth,
                    v => v.ToString("N1") + " m", "How far away the chat is"),
                OptionsMenuClone.CreateSlider(1, "Size", () => GetFloat(p => p.StreamChatScale, DefaultScale),
                    v => SetFloat(p => p.StreamChatScale, v), 0.1f, 5f, 0.05f, DefaultScale,
                    v => v.ToString("N2") + "x", "Size of the chat window"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateButton(0, "Reset Position", ResetPosition,
                    "Puts the chat back where the game places it by default"));

            // ── Emotes ──
            OptionsMenuClone.AddRow(OptionsMenuClone.CreateHeader(0, "Emotes <size=60%>Twitch emotes always show</size>"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "BetterTTV", () => TwitchEmotes.UseBttv,
                    v => { TwitchEmotes.UseBttv = v; SaveBool("BTTV", v); },
                    "Shows BetterTTV emotes (global and the channel's)"),
                OptionsMenuClone.CreateToggle(1, "FrankerFaceZ", () => TwitchEmotes.UseFfz,
                    v => { TwitchEmotes.UseFfz = v; SaveBool("FFZ", v); },
                    "Shows FrankerFaceZ emotes (global and the channel's)"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateToggle(0, "7TV", () => TwitchEmotes.UseSevenTv,
                    v => { TwitchEmotes.UseSevenTv = v; SaveBool("7TV", v); },
                    "Shows 7TV emotes (global and the channel's)"),
                OptionsMenuClone.CreateToggle(1, "Animated Emotes", () => TwitchEmotes.Animate,
                    v => { TwitchEmotes.Animate = v; SaveBool("AnimatedEmotes", v); },
                    "Plays animated emotes; off shows their first frame"));
            OptionsMenuClone.AddRow(
                OptionsMenuClone.CreateButton(0, "Clear Emote Cache", () =>
                {
                    TwitchEmotes.ClearCache();
                    UpdateStatus();
                }, "Deletes the downloaded emotes and emote lists; they download again as they're used"));
        }

        // ── PlayerPreferences helpers ──

        private static bool GetBool(Func<PlayerPreferences, PlayerPreferences.BoolPref> pick)
        {
            PlayerPreferences prefs = PlayerPreferences.I;
            if (prefs == null) return false;
            var pref = pick(prefs);
            return pref != null && pref.Get();
        }

        private static void SetBool(Func<PlayerPreferences, PlayerPreferences.BoolPref> pick, bool value)
        {
            PlayerPreferences prefs = PlayerPreferences.I;
            var pref = prefs != null ? pick(prefs) : null;
            if (pref == null) return;
            pref.Set(value);
            PlayerPrefs.Save();
        }

        private static float GetFloat(Func<PlayerPreferences, PlayerPreferences.FloatPref> pick, float fallback)
        {
            PlayerPreferences prefs = PlayerPreferences.I;
            var pref = prefs != null ? pick(prefs) : null;
            return pref != null ? pref.Get() : fallback;
        }

        private static void SetFloat(Func<PlayerPreferences, PlayerPreferences.FloatPref> pick, float value)
        {
            PlayerPreferences prefs = PlayerPreferences.I;
            var pref = prefs != null ? pick(prefs) : null;
            if (pref == null) return;
            pref.Set(value);
            PlayerPrefs.Save();
            ApplyPosition();
        }

        private static void ResetPosition()
        {
            PlayerPreferences prefs = PlayerPreferences.I;
            if (prefs == null) return;
            prefs.StreamChatYaw?.Set(DefaultYaw);
            prefs.StreamChatPitch?.Set(DefaultPitch);
            prefs.StreamChatDepth?.Set(DefaultDepth);
            prefs.StreamChatScale?.Set(DefaultScale);
            PlayerPrefs.Save();
            ApplyPosition();
            GlobalOptions.RedrawIfShowing(CategoryId);
        }

        // The game only repositions the chat on its own Spectator Cam options page.
        private static void ApplyPosition()
        {
            try { TwitchEmotes.View?.UpdatePosition(); }
            catch (Exception e) { DebugLog.Log("[TwitchOptions] UpdatePosition failed: " + e.Message); }
        }

        // ── Status ──

        private static string StatusText()
        {
            string s;
            if (!TwitchConnectorRepair.IsPresent)
                s = "Chat from the game's own connection";
            else if (TwitchChatFix.BridgeActive)
                s = "Chat from TwitchConnectorMod: #" + (TwitchConnectorRepair.JoinedChannel ?? "?");
            else if (TwitchConnectorRepair.AuthFailed)
                s = "TwitchConnectorMod's login failed; chat from the game's own connection";
            else if (TwitchConnectorRepair.IsJoined && !TwitchConnectorRepair.LoopInstalled)
                s = "TwitchConnectorMod connected too early to be repaired; chat from the game's own connection";
            else
                s = "TwitchConnectorMod not connected; chat from the game's own connection";

            long bytes = TwitchEmotes.CacheSizeBytes();
            return "<size=60%>" + s + " · " + TwitchEmotes.ReadyCount + " emotes loaded · cache "
                + (bytes / (1024f * 1024f)).ToString("N1") + " MB</size>";
        }

        private static void UpdateStatus()
        {
            if (statusLabel != null) statusLabel.text = StatusText();
        }

        /// <summary>Called from ExScoring.OnUpdate.</summary>
        public static void Tick()
        {
            if (!EnteringChannel && statusLabel == null) return;
            bool showing = GlobalOptions.IsShowing(CategoryId);
            if (EnteringChannel && !showing)
            {
                CancelChannelEntry();
                return;
            }
            if (showing && statusLabel != null && Time.unscaledTime >= nextStatusUpdate)
            {
                nextStatusUpdate = Time.unscaledTime + 1f;
                UpdateStatus();
            }
        }

        // ════════════════════════════════════════════════════════════
        //  Channel (keyboard)
        // ════════════════════════════════════════════════════════════

        private static void StartChannelEntry()
        {
            if (EnteringChannel) return;
            EnteringChannel = true;
            channelText = "";
            SearchKeyboard.ShowGeneric();
            GlobalOptions.RedrawIfShowing(CategoryId);
        }

        public static void AppendChannel(string s)
        {
            if (!EnteringChannel || s == null) return;
            foreach (char c in s.ToLowerInvariant())
            {
                if (channelText.Length >= MaxChannelLength) break;
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_') channelText += c;
            }
            UpdateChannelLabel();
        }

        public static void BackspaceChannel()
        {
            if (!EnteringChannel || channelText.Length == 0) return;
            channelText = channelText.Substring(0, channelText.Length - 1);
            UpdateChannelLabel();
        }

        public static void ClearChannel()
        {
            if (!EnteringChannel) return;
            channelText = "";
            UpdateChannelLabel();
        }

        /// <summary>Keyboard "done": saves the channel; the game switches to it once the keyboard is closed.</summary>
        public static void FinishChannelEntry()
        {
            if (!EnteringChannel) return;
            string channel = channelText;
            CancelChannelEntry();
            if (channel.Length == 0) return;

            PlayerPreferences prefs = PlayerPreferences.I;
            if (prefs == null || prefs.TwitchChatChannel == null) return;
            prefs.TwitchChatChannel.Set(channel);
            PlayerPrefs.Save();
            DebugLog.Log("[TwitchOptions] Chat channel set to " + channel);
            GlobalOptions.RedrawIfShowing(CategoryId);
        }

        /// <summary>Stops typing and hides the keyboard. Also called when the page closes.</summary>
        public static void CancelChannelEntry()
        {
            if (!EnteringChannel) return;
            EnteringChannel = false;
            channelText = "";
            channelLabel = null;
            SearchKeyboard.Hide();
            ClearNativeKeyboardFlag();
            GlobalOptions.RedrawIfShowing(CategoryId);
        }

        private static void UpdateChannelLabel()
        {
            if (channelLabel != null) channelLabel.text = ChannelLabelText();
        }

        private static string ChannelLabelText()
        {
            if (EnteringChannel) return "Channel: " + channelText + "_";
            string current = null;
            try { current = PlayerPreferences.I?.TwitchChatChannel?.Get(); } catch { }
            return "Channel: " + (string.IsNullOrEmpty(current) ? "<size=60%>none</size>" : current);
        }

        private static void KeepKeyboardUp()
        {
            if (!SearchKeyboard.IsVisible) SearchKeyboard.ShowGeneric();
            else ExScoring.shouldShowKeyboard = true;
        }

        // StreamChatView only switches channel while KeyboardEntry.sIsKeyboardShowing is false. Our
        // keyboard copy's Show() sets it, and hiding the copy may not clear it.
        private static PropertyInfo keyboardShowingProperty;
        private static FieldInfo keyboardShowingField;
        private static bool keyboardShowingResolved;

        private static void ClearNativeKeyboardFlag()
        {
            try
            {
                if (!keyboardShowingResolved)
                {
                    keyboardShowingResolved = true;
                    const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    keyboardShowingProperty = typeof(KeyboardEntry).GetProperty("sIsKeyboardShowing", flags);
                    if (keyboardShowingProperty == null)
                        keyboardShowingField = typeof(KeyboardEntry).GetField("sIsKeyboardShowing", flags);
                }
                if (keyboardShowingProperty != null && keyboardShowingProperty.CanWrite)
                    keyboardShowingProperty.SetValue(null, false, null);
                else if (keyboardShowingField != null)
                    keyboardShowingField.SetValue(null, false);
            }
            catch (Exception e)
            {
                DebugLog.Log("[TwitchOptions] Couldn't clear KeyboardEntry.sIsKeyboardShowing: " + e.Message);
            }
        }
    }
}