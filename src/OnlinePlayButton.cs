using System;
using TMPro;
using UnityEngine;
using UnityEngine.Events;

namespace ExScoringMod
{
    /// <summary>
    /// Turns the Main page's native Party button into "Online Play" (the slot the standalone Mod
    /// Settings mod used for its "Mod Settings" button; mod settings are now on the Settings menu,
    /// see ModSettingsPage): relabel it (removing its Localizer, which would put the text back) and
    /// replace its hit event. Shooting it opens the Online Play screen (OnlinePlayScreen),
    /// connecting first if Online Play is enabled. Set up from ReleaseNotesPanel.Setup() on every
    /// Main page entry (the menu scene, and so the button, is rebuilt after every song). The
    /// Tutorial button is left native.
    ///
    /// Also greys out the Main page's Campaign button while the player is in an online lobby (Tick).
    /// </summary>
    internal static class OnlinePlayButton
    {
        private const string CenterPanelPath = "menu/ShellPage_Main/page/ShellPanel_Center";
        private const string PartyName = "Party";
        private const string Label = "Online Play";

        // Campaign is greyed out (not shootable, dimmed label) while in an online lobby, on the
        // Main page. Checked every CampaignCheckIntervalMs, so it's re-applied if something else
        // (SongLoadingManager's end of a song-list reload) switches it back on.
        private const string CampaignName = "Campaign";
        private const float DisabledLabelAlpha = 0.25f;
        private const long CampaignCheckIntervalMs = 200;

        private static GunButton campaignButton;
        private static TextMeshPro campaignLabel;
        private static bool campaignGreyed;
        private static long nextCampaignCheckMs;

        /// <summary>Once per frame from ExScoring.OnUpdate.</summary>
        public static void Tick()
        {
            if (ExScoring.menuState != MenuState.State.MainPage) return;

            long now = MpSession.LocalNowMs;
            if (now < nextCampaignCheckMs) return;
            nextCampaignCheckMs = now + CampaignCheckIntervalMs;

            try
            {
                bool inLobby = MpSession.InLobby;
                if (!inLobby && !campaignGreyed) return;
                if (!FindCampaign()) return;

                if (inLobby)
                {
                    campaignGreyed = true;
                    campaignButton.SetInteractable(false);
                    if (campaignLabel != null && campaignLabel.alpha != DisabledLabelAlpha) campaignLabel.alpha = DisabledLabelAlpha;
                }
                else
                {
                    campaignGreyed = false;
                    if (campaignLabel != null) campaignLabel.alpha = 1f;
                    // A song-list reload keeps it off until it finishes (it switches it back on itself).
                    if (!SongLoadingManager.ButtonsDisabled) campaignButton.SetInteractable(true);
                }
            }
            catch (Exception ex)
            {
                DebugLog.Log("[OnlinePlayButton] campaign update failed: " + ex.Message);
            }
        }

        private static bool FindCampaign()
        {
            if (campaignButton != null) return true; // Unity-null: the menu was rebuilt

            // A rebuilt menu starts with a fresh, shootable button.
            campaignGreyed = false;
            campaignLabel = null;

            GameObject center = GameObject.Find(CenterPanelPath);
            Transform campaign = center != null ? center.transform.Find(CampaignName) : null;
            if (campaign == null) return false;

            Transform buttonT = campaign.Find("Button");
            campaignButton = buttonT != null ? buttonT.GetComponent<GunButton>() : campaign.gameObject.GetComponentInChildren<GunButton>(true);
            Transform labelT = campaign.Find("Label");
            campaignLabel = labelT != null ? labelT.GetComponent<TextMeshPro>() : campaign.gameObject.GetComponentInChildren<TextMeshPro>(true);
            return campaignButton != null;
        }

        public static void Setup()
        {
            GameObject center = GameObject.Find(CenterPanelPath);
            if (center == null)
            {
                DebugLog.Log("[OnlinePlayButton] ShellPanel_Center not found");
                return;
            }

            Transform party = FindParty(center.transform);
            if (party == null)
            {
                DebugLog.Log("[OnlinePlayButton] Party button not found, not adding Online Play");
                return;
            }

            Transform labelT = party.Find("Label");
            TextMeshPro label = labelT != null ? labelT.GetComponent<TextMeshPro>() : party.gameObject.GetComponentInChildren<TextMeshPro>(true);
            if (label != null)
            {
                Localizer localizer = label.gameObject.GetComponent<Localizer>();
                if (localizer != null) GameObject.Destroy(localizer);
                label.text = Label;
            }

            Transform buttonT = party.Find("Button");
            GunButton button = buttonT != null ? buttonT.GetComponent<GunButton>() : party.gameObject.GetComponentInChildren<GunButton>(true);
            if (button == null)
            {
                DebugLog.Log("[OnlinePlayButton] no GunButton on the Party button");
                return;
            }

            button.onHitEvent = new UnityEvent();
            button.onHitEvent.AddListener(new Action(OnShot));
        }

        private static Transform FindParty(Transform center)
        {
            Transform byName = center.Find(PartyName);
            if (byName != null) return byName;

            // Fallback: the child whose label reads "Party" (or already reads "Online Play").
            for (int i = 0; i < center.childCount; i++)
            {
                Transform child = center.GetChild(i);
                TextMeshPro text = child.gameObject.GetComponentInChildren<TextMeshPro>(true);
                if (text == null || text.text == null) continue;
                if (text.text.IndexOf("party", StringComparison.OrdinalIgnoreCase) >= 0 || text.text == Label)
                {
                    DebugLog.Log($"[OnlinePlayButton] Party button found by label: {child.name}");
                    return child;
                }
            }
            return null;
        }

        private static void OnShot()
        {
            DebugLog.Log("[OnlinePlayButton] shot");
            if (Config.EnableOnlinePlay) MpSession.Connect();
            OnlinePlayScreen.Open();
        }
    }
}