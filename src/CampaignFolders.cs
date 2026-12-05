using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Harmony;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Campaigns as song-list folders (see claude/Campaign-Folders-Findings.md).
    ///
    /// The native campaign menus (campaign select, campaign song list, campaign launch page) are
    /// replaced by three song-list levels driven by FolderRowManager:
    ///   CampaignList        Back + one row per campaign (official Audica, then custom campaigns)
    ///   CampaignDifficulty  Back + one row per difficulty with the native completion percent
    ///   CampaignContents    Back + tier headers, with each open tier's songs under it
    /// Everything the campaign itself does stays native: the difficulty gate, the tier story
    /// (narrative) page, the challenge page before launch, star awarding, unlock popups, the
    /// finale and saving.
    ///
    /// The game decides "this is a campaign play" from MenuState.sGameplayType only. While
    /// browsing, the gameplay type stays Quickplay (native SongSelectItem.OnSelect has a campaign
    /// branch that would break on our pooled rows). It's switched to Campaign right before the
    /// native LaunchPanel.Play runs, and back to Quickplay once the menu returns.
    /// </summary>
    internal static class CampaignFolders
    {
        private const string Tag = "[Campaign] ";

        // ── Campaign sources: the official campaign, then custom campaigns (CustomCampaigns) ──
        internal sealed class CampaignSource
        {
            public string id;      // "official" or "custom"
            public string name;    // shown in the list
            public string creator; // null for the official campaign
            public bool official;
            public CustomCampaigns.Campaign custom; // null for the official campaign
        }

        private static readonly CampaignSource OfficialCampaign = new CampaignSource
        {
            id = "official",
            name = "Audica",
            creator = null,
            official = true
        };

        private static CampaignSource currentSource = OfficialCampaign;

        private static List<CampaignSource> Sources()
        {
            var list = new List<CampaignSource> { OfficialCampaign };
            try
            {
                foreach (CustomCampaigns.Campaign c in CustomCampaigns.All) list.Add(c.source);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "listing custom campaigns failed: " + e.Message);
            }
            return list;
        }

        private static CustomCampaigns.Campaign CurrentCustom => currentSource != null ? currentSource.custom : null;

        // ── Colors (reuse the song list's own settings) ───────────────────────
        private static Color RootRowColor => ColorSettings.FolderAudica.Value;
        private static Color EntryColor => PlaylistNav.PlaylistRowColor;
        private static Color TitleColor => PlaylistNav.PlaylistTitleColor;
        private static readonly Color LockedTierColor = new Color(0.16f, 0.16f, 0.18f);
        private static readonly Color UnlockTierColor = new Color(0.34f, 0.27f, 0.10f);
        private static readonly Color OpenTierColor = new Color(0.22f, 0.24f, 0.30f);

        // ── State ─────────────────────────────────────────────────────────────
        // True from entering the campaign list until leaving the campaign levels.
        private static bool sessionActive;
        // Song selected in the campaign view (the one Play launches), or null.
        private static CampaignStructure.CampaignSong selectedCampaignSong;
        // True from Play (campaign context set) until the menu is back on our list.
        private static bool launchArmed;
        // Player's difficulty before the campaign view locked it, restored on leaving.
        private static KataConfig.Difficulty? savedDifficulty;
        // Player's own arena, saved before the first campaign arena switch, restored on leaving.
        private static string savedArena;
        private static bool savedArenaFileChecked;
        // Scroll of the difficulty list when a difficulty row was shot (pushed on entering the view).
        private static float? pendingContentsScroll;
        // The native campaign select page is let through only to show the difficulty gate.
        private static bool allowCampaignSelectPage;
        private static bool difficultyGateOpen;
        private static bool gatePatchTried;

        private static string SavedArenaFile =>
            Path.Combine(Application.dataPath, "..", "UserData", "ExScoring_CampaignArena.txt");

        public static bool SessionActive => sessionActive;

        /// <summary>A campaign song is armed (from Play until the menu is back): campaigns mustn't be reloaded.</summary>
        public static bool LaunchArmed => launchArmed;

        // True while the last view built was the campaign list (not a campaign's difficulties or tiers).
        private static bool listViewShown;

        /// <summary>The campaign list is the view on screen (ServerCampaigns reloads campaigns only there).</summary>
        public static bool ListViewShown => listViewShown;

        /// <summary>Difficulty the right panel is locked to (campaign view only), or null.</summary>
        public static KataConfig.Difficulty? LockedDifficulty
        {
            get
            {
                if (!FolderRowManager.InCampaignContents) return null;
                CampaignStructure cs = CampaignStructure.I;
                return cs != null ? cs.mCurrentCampaignDifficulty : (KataConfig.Difficulty?)null;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Views
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>The "Campaigns" row on the Default root view (above the Audica folder).</summary>
        public static ViewRow BuildRootRow()
        {
            int count = Sources().Count;
            return ViewRow.ActionRow("Campaigns", RootRowColor, FolderRowManager.EnterCampaignList,
                $"{count} campaign{(count != 1 ? "s" : "")}");
        }

        /// <summary>
        /// CampaignList: Back, then one row per campaign. An installed campaign with a newer version
        /// on the server gets an Update row under it; published campaigns that aren't installed
        /// follow the local ones as Download rows (ServerCampaigns, ApiContract v2.67).
        /// </summary>
        public static List<ViewRow> BuildListView()
        {
            listViewShown = true;
            var rows = new List<ViewRow>();
            rows.Add(ViewRow.ActionRow("Back", PlaylistNav.BackColor, FolderRowManager.NavBack));

            foreach (CampaignSource src in Sources())
            {
                CampaignSource captured = src;
                string sub = src.official ? "Official campaign"
                                          : CustomCampaigns.ListSubLabel(src.custom) + ServerCampaigns.UpdateSubSuffix(src.custom);
                rows.Add(ViewRow.ActionRow(src.name, EntryColor, () => OnCampaignShot(captured), sub));

                if (!src.official)
                {
                    ViewRow? update = ServerCampaigns.BuildUpdateRow(src.custom);
                    if (update.HasValue) rows.Add(update.Value);
                }
            }

            try
            {
                rows.AddRange(ServerCampaigns.BuildDownloadRows());
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "server campaign rows failed: " + e.Message);
            }
            return rows;
        }

        /// <summary>CampaignDifficulty: the campaign's name, Back, then one row per difficulty.</summary>
        public static List<ViewRow> BuildDifficultyView()
        {
            listViewShown = false;
            var rows = new List<ViewRow>();
            rows.Add(ViewRow.LabelRow(currentSource.name, TitleColor, "Choose a difficulty"));
            rows.Add(ViewRow.ActionRow("Back", PlaylistNav.BackColor, FolderRowManager.NavBack));

            CampaignStructure cs = CampaignStructure.I;
            if (cs == null) return rows;

            CustomCampaigns.Campaign custom = CurrentCustom;
            for (int d = 0; d < 4; d++)
            {
                var diff = (KataConfig.Difficulty)d;
                // Custom campaigns: only difficulties every song has a chart for, and no gate.
                if (custom != null && !custom.hasDifficulty[d]) continue;
                CampaignStructure.Campaign camp = SafeGetCampaign(diff);
                if (camp == null) continue;

                bool locked = custom == null && IsDifficultyLocked(diff);
                int pct = CompletionPercent(camp);
                string sub = locked ? $"Locked · {pct}% complete" : $"{pct}% complete";
                // Clear badge and "Cleared" for this difficulty (ApiContract v2.68).
                sub += CampaignClears.DifficultySubSuffix(currentSource.id, currentSource.name, currentSource.creator, diff.ToString());
                rows.Add(ViewRow.ActionRow(DiffName(diff), EntryColor, () => OnDifficultyShot(diff), sub));
            }
            return rows;
        }

        /// <summary>
        /// CampaignContents: title, Back, then every tier header. An open tier (unlocked, story
        /// seen or already played) lists its songs; locked and shoot-to-unlock tiers show their
        /// header only, as the native list does.
        /// </summary>
        public static List<ViewRow> BuildContentsView()
        {
            listViewShown = false;
            var rows = new List<ViewRow>();
            CampaignStructure cs = CampaignStructure.I;
            CampaignStructure.Campaign camp = cs != null ? SafeGetCampaign(cs.mCurrentCampaignDifficulty) : null;

            string title = currentSource.name + " · " + (cs != null ? DiffName(cs.mCurrentCampaignDifficulty) : "");
            rows.Add(ViewRow.LabelRow(title, TitleColor, camp != null ? $"{CompletionPercent(camp)}% complete" : null));
            rows.Add(ViewRow.ActionRow("Back", PlaylistNav.BackColor, FolderRowManager.NavBack));

            if (camp == null || camp.tiers == null) return rows;

            var songList = SongList.I;
            CustomCampaigns.Campaign custom = CurrentCustom;
            if (custom != null)
            {
                // Songs downloaded or unlocked since the swap get their real IDs.
                CustomCampaigns.SyncInjectedSongIds();

                // Missing songs of every tier (locked ones too) can be downloaded from Maudica.
                List<string> missingStems = CustomCampaigns.MissingDownloadStems(custom);
                if (missingStems.Count > 0)
                {
                    PlaylistDownloadManager.EnsureLookups(missingStems);
                    string downloadKey = "campaign:" + custom.key;
                    ViewRow? downloadAll = PlaylistDownloadManager.BuildDownloadAllRow(downloadKey, missingStems,
                        () => PlaylistDownloadManager.DownloadStems(downloadKey, CustomCampaigns.MissingDownloadStems(custom)));
                    if (downloadAll.HasValue) rows.Add(downloadAll.Value);
                }
            }
            for (int t = 0; t < camp.tiers.Length; t++)
            {
                CampaignStructure.CampaignTier tier = camp.tiers[t];
                if (tier == null) continue;

                string name = TierName(tier);
                bool unlocked = SafeIsTierUnlocked(tier);
                bool shootToUnlock = unlocked && SafeShouldShowStory(tier);

                if (!unlocked)
                {
                    rows.Add(ViewRow.DisabledRow(name, LockedTierColor, LockedSubLabel(camp, tier)));
                    continue;
                }

                if (shootToUnlock)
                {
                    rows.Add(ViewRow.ActionRow(name, UnlockTierColor, () => OnUnlockTierShot(), "Shoot to unlock"));
                    continue;
                }

                string progress = tier.starThreshold > 1 ? $"{SafeTierStars(tier)}/{tier.starThreshold} stars" : null;
                rows.Add(ViewRow.LabelRow(name, OpenTierColor, progress));

                if (tier.songs == null) continue;
                for (int s = 0; s < tier.songs.Length; s++)
                {
                    CampaignStructure.CampaignSong song = tier.songs[s];
                    if (song == null || string.IsNullOrEmpty(song.songID)) continue;
                    if (songList == null || songList.GetSong(song.songID) == null)
                    {
                        // Not installed. Custom campaigns show it (missing, or a reward not earned yet).
                        CustomCampaigns.Song cs2 = custom != null ? CustomCampaigns.FindSong(custom, t, s) : null;
                        if (cs2 != null && cs2.rewardFrom == null)
                        {
                            // On Maudica: the same downloadable row as a playlist's missing song.
                            rows.Add(PlaylistDownloadManager.BuildMissingRow(Path.GetFileNameWithoutExtension(cs2.fileName)));
                        }
                        else if (cs2 != null)
                        {
                            string missingTitle, missingSub;
                            CustomCampaigns.MissingRowText(cs2, out missingTitle, out missingSub);
                            rows.Add(ViewRow.DisabledRow(missingTitle, LockedTierColor, missingSub));
                        }
                        continue;
                    }

                    ViewRow row = ViewRow.SongRow(song.songID);
                    row.campaignLine = SongLine(song);
                    rows.Add(row);
                }
            }
            return rows;
        }

        private static string LockedSubLabel(CampaignStructure.Campaign camp, CampaignStructure.CampaignTier tier)
        {
            int idx = tier.tierIndex;
            if (idx <= 0 || camp.tiers == null || idx - 1 >= camp.tiers.Length) return "Locked";
            CampaignStructure.CampaignTier prev = camp.tiers[idx - 1];
            if (prev == null) return "Locked";
            return $"Locked · needs {prev.starThreshold} stars in {TierName(prev)} ({SafeTierStars(prev)}/{prev.starThreshold})";
        }

        /// <summary>Song row's mapper line: campaign stars, then its challenges.</summary>
        private static string SongLine(CampaignStructure.CampaignSong song)
        {
            int n = song.starCount;
            string stars = n >= 6 ? "Gold stars" : n == 1 ? "1 star" : $"{Math.Max(0, n)} stars";
            string challenges = ChallengeText(song, ", ");
            return challenges.Length > 0 ? $"Campaign: {stars} · {challenges}" : $"Campaign: {stars}";
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Actions
        // ══════════════════════════════════════════════════════════════════════

        private static void OnCampaignShot(CampaignSource src)
        {
            currentSource = src ?? OfficialCampaign;
            // A custom campaign's tiers go into CampaignStructure for as long as it's picked.
            if (currentSource.custom != null)
            {
                if (!CustomCampaigns.Inject(currentSource.custom))
                {
                    DebugLog.Log(Tag + "couldn't open " + currentSource.name);
                    currentSource = OfficialCampaign;
                    return;
                }
            }
            else
            {
                CustomCampaigns.Restore();
            }
            FolderRowManager.EnterCampaignDifficulty();
        }

        /// <summary>
        /// Difficulty row: runs the native CampaignSelectPanel.Select, which shows the difficulty
        /// gate (locked difficulty), the first tier's story page, or goes to the campaign song page
        /// (redirected to our campaign view).
        /// </summary>
        private static void OnDifficultyShot(KataConfig.Difficulty diff)
        {
            pendingContentsScroll = VirtualSongList.GetScroll();
            CampaignSelectPanel panel = FindCampaignSelectPanel();

            try
            {
                bool custom = CurrentCustom != null;
                if (!custom && IsDifficultyLocked(diff))
                {
                    if (panel == null)
                    {
                        DebugLog.Log(Tag + "difficulty " + diff + " is locked and the campaign select panel wasn't found.");
                        return;
                    }
                    EnsureGatePatch();
                    allowCampaignSelectPage = true;
                    difficultyGateOpen = false;
                    MenuState.SetState(MenuState.State.CampaignSelectPage); // the gate lives on this page
                    InvokeSelect(panel, diff);
                    difficultyGateOpen = true;
                    return;
                }

                // Custom campaigns skip the native Select (its gate checks official progress).
                if (!custom && panel != null && InvokeSelect(panel, diff)) return;

                // Same steps as the native Select, without the gate.
                CampaignStructure cs = CampaignStructure.I;
                if (cs == null) return;
                cs.mCurrentCampaignDifficulty = diff;
                CampaignStructure.Campaign camp = SafeGetCampaign(diff);
                CampaignStructure.CampaignTier first = camp != null && camp.tiers != null && camp.tiers.Length > 0 ? camp.tiers[0] : null;
                if (first != null && SafeShouldShowStory(first))
                {
                    cs.SwitchToTierEnvironment(first, true);
                    MenuState.I.GoToCampaignNarrativePage();
                }
                else
                {
                    MenuState.SetState(MenuState.State.CampaignSongSelectPage); // redirected to our view
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "difficulty select failed: " + e);
            }
        }

        /// <summary>
        /// "Shoot to unlock" tier header: same as native SongSelectItem.UnlockTier. Switches to the
        /// tier's arena with the unlock transition and opens the story page; its Continue returns
        /// to our view (state 20 redirect).
        /// </summary>
        private static void OnUnlockTierShot()
        {
            try
            {
                CampaignStructure cs = CampaignStructure.I;
                CampaignStructure.Campaign camp = cs != null ? SafeGetCampaign(cs.mCurrentCampaignDifficulty) : null;
                if (camp == null || camp.tiers == null) return;

                for (int t = 0; t < camp.tiers.Length; t++)
                {
                    CampaignStructure.CampaignTier tier = camp.tiers[t];
                    if (tier == null || !SafeShouldShowStory(tier)) continue;
                    cs.SwitchToTierEnvironment(tier, true);
                    break;
                }
                MenuState.I.GoToCampaignNarrativePage();
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "unlock tier failed: " + e);
            }
        }

        /// <summary>From the SongSelectItem.OnSelect postfix (Hooks), after the mod's own selection.</summary>
        public static void OnSongSelected(SongList.SongData data)
        {
            if (!FolderRowManager.InCampaignContents || data == null)
            {
                selectedCampaignSong = null;
                return;
            }

            selectedCampaignSong = FindCampaignSong(data.songID);
            if (selectedCampaignSong == null) return;

            // Native campaign switches to the song's tier arena on selection (no-op when it's already that one).
            try
            {
                if (selectedCampaignSong.tier != null)
                    CampaignStructure.I.SwitchToTierEnvironment(selectedCampaignSong.tier, false);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "tier arena switch failed: " + e.Message);
            }
        }

        /// <summary>Launch panel mapper line while a campaign song with challenges is selected, else null.</summary>
        public static string LaunchPanelMapperText()
        {
            if (!FolderRowManager.InCampaignContents) return null;
            CampaignStructure.CampaignSong song = CurrentSelection();
            if (song == null) return null;
            string challenges = ChallengeText(song, ", ");
            return challenges.Length > 0 ? "Challenge: " + challenges : null;
        }

        /// <summary>
        /// From the LaunchPanel.Play prefix (Hooks), right before the native Play runs. Sets the
        /// campaign context so LaunchPanel.Update routes to the native challenge page (or straight
        /// to Launching), and the song plays as a campaign song (challenges, stars, unlocks, finale).
        /// </summary>
        public static void OnBeforeNativePlay()
        {
            if (!FolderRowManager.InCampaignContents) return;
            // Party and online matches keep their own gameplay type.
            if (MenuState.IsInParty() || MpSession.InLobby) return;

            CampaignStructure.CampaignSong song = CurrentSelection();
            CampaignStructure cs = CampaignStructure.I;
            if (song == null || cs == null) return;

            try
            {
                cs.mCurrentCampaignSong = song;
                SongSelectItem.sLastSelectedCampaignSong = song;
                if (KataConfig.I != null) KataConfig.I.mDifficulty = cs.mCurrentCampaignDifficulty;
                if (CommunityMapManager.IsActive) CommunityMapManager.Deselect();

                MenuState.SetGameplayType(MenuState.GameplayType.Campaign);
                launchArmed = true;
                DebugLog.Log(Tag + "launching " + song.songID + " as a campaign song (" + cs.mCurrentCampaignDifficulty +
                                ", tier " + (song.tier != null ? song.tier.tierIndex : -1) + ", song " + song.songIndex + ")");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "setting the campaign context failed: " + e);
                Disarm();
            }
        }

        /// <summary>The selected campaign song, re-resolved if the selection changed without OnSelect.</summary>
        private static CampaignStructure.CampaignSong CurrentSelection()
        {
            string id = ExScoring.selectedSong;
            if (string.IsNullOrEmpty(id)) return null;
            if (selectedCampaignSong != null && selectedCampaignSong.songID == id) return selectedCampaignSong;
            selectedCampaignSong = FindCampaignSong(id);
            return selectedCampaignSong;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Navigation callbacks (FolderRowManager)
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>Entering the campaign levels (list).</summary>
        // ── Multiplayer lobby: no campaigns ──────────────────────────────────────

        private static bool lobbyHooked;

        /// <summary>Listens for lobby joins (once, the first time a campaign is browsed).</summary>
        private static void HookLobby()
        {
            if (lobbyHooked) return;
            lobbyHooked = true;
            MpSession.OnLobbyState += _ => LeaveForLobby();
        }

        /// <summary>
        /// The Campaigns folder is hidden in a multiplayer lobby (FolderRowManager.BuildRootView).
        /// Joining one while inside a campaign (the list, a difficulty or its tiers; the position
        /// is kept when the song list is left) backs out to the top of the song list, which also
        /// puts the player's arena and difficulty and the official campaign back. Not while a
        /// campaign song is armed.
        /// </summary>
        private static void LeaveForLobby()
        {
            try
            {
                if (!MpSession.InLobby || !FolderRowManager.InCampaignNav || launchArmed) return;
                DebugLog.Log(Tag + "joined a multiplayer lobby, leaving the campaign folders");
                FolderRowManager.ResetNav();
                FolderRowManager.RefreshList();
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "leaving the campaign folders for a lobby failed: " + e.Message);
            }
        }

        public static void OnEnterCampaignNav()
        {
            sessionActive = true;
            HookLobby();
            ServerCampaigns.OnEnterCampaignList(); // fetches the server's campaigns, redraws when they arrive
            CampaignClears.OnEnterCampaignNav();   // the player's campaign clears (v2.68), redraws when they arrive
        }

        /// <summary>Entering the campaign view: lock the difficulty to the campaign's.</summary>
        public static void OnEnterContents()
        {
            sessionActive = true;
            CampaignStructure cs = CampaignStructure.I;
            KataConfig kc = KataConfig.I;
            if (cs == null || kc == null) return;

            if (!savedDifficulty.HasValue) savedDifficulty = kc.mDifficulty;
            ApplyDifficulty(cs.mCurrentCampaignDifficulty);
        }

        /// <summary>Leaving the campaign view (Back to the difficulties, or out of the campaign levels).</summary>
        public static void OnLeaveContents()
        {
            selectedCampaignSong = null;
            RestoreArena();
            if (savedDifficulty.HasValue)
            {
                ApplyDifficulty(savedDifficulty.Value);
                savedDifficulty = null;
            }
        }

        /// <summary>Leaving the campaign levels entirely.</summary>
        public static void OnExitCampaignNav()
        {
            OnLeaveContents();
            CustomCampaigns.Restore();
            currentSource = OfficialCampaign;
            sessionActive = false;
            listViewShown = false;
            pendingContentsScroll = null;
        }

        /// <summary>
        /// AuthorableBridge: true when the song about to launch is a custom campaign song with
        /// AllowAuthorableModifiers off (its modifiers aren't loaded for that play).
        /// </summary>
        public static bool BlocksAuthorableModifiers()
        {
            try
            {
                CustomCampaigns.Campaign custom = CurrentCustom;
                if (custom == null || !FolderRowManager.InCampaignContents) return false;
                CampaignStructure.CampaignSong song = CurrentSelection();
                if (song == null || song.tier == null) return false;
                CustomCampaigns.Song s = CustomCampaigns.FindSong(custom, song.tier.tierIndex, song.songIndex);
                return s != null && !s.allowAuthorableModifiers;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Scroll to push when the campaign view is entered (the difficulty list's), consumed once.</summary>
        public static float? TakePendingContentsScroll()
        {
            float? s = pendingContentsScroll;
            pendingContentsScroll = null;
            return s;
        }

        private static void ApplyDifficulty(KataConfig.Difficulty diff)
        {
            KataConfig kc = KataConfig.I;
            if (kc == null) return;
            if (kc.mDifficulty == diff) return;
            // The field, not SetDifficulty() (which triggers the game's song-list refresh).
            kc.mDifficulty = diff;
            try
            {
                ExScoring.UpdateDifficultyIndicator(diff);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "difficulty indicator update failed: " + e.Message);
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Menu state redirects
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Runs first on every MenuState.SetState. Replaces the native campaign pages with the
        /// song list, and drops the campaign context once the menu is back.
        /// </summary>
        private static void OnSetState(ref MenuState.State state)
        {
            switch (state)
            {
                case MenuState.State.CampaignSelectPage:
                    if (allowCampaignSelectPage)
                    {
                        // Showing the difficulty gate: let the song page animate out and back in.
                        ExScoring.suppressShellPageAnimations = false;
                        return;
                    }
                    // Main menu Campaign button (and the options menu's copy of it): the campaign list.
                    Disarm();
                    ForceQuickplay();
                    state = MenuState.State.SongPage;
                    FolderRowManager.ShowCampaignListFromMenu();
                    return;

                case MenuState.State.CampaignNarrativePage:
                    allowCampaignSelectPage = false;
                    difficultyGateOpen = false;
                    // The song page blocks its own page animations while it's up; with them blocked
                    // here it never animates back in after the story's Continue (empty menu). The
                    // song page setup turns the blocking on again once it's back.
                    ExScoring.suppressShellPageAnimations = false;
                    return;

                case MenuState.State.CampaignSongSelectPage:
                    // Difficulty picked, story page closed, or back from a campaign song.
                    allowCampaignSelectPage = false;
                    difficultyGateOpen = false;
                    Disarm();
                    ForceQuickplay();
                    state = MenuState.State.SongPage;
                    CustomCampaigns.ProcessPendingSongs(); // reward songs earned during the song
                    FolderRowManager.ShowCampaignContents(TakePendingContentsScroll());
                    return;

                case MenuState.State.CampaignLaunchPage:
                    // Never wanted (e.g. backing out of the challenge page): back to the list.
                    Disarm();
                    ForceQuickplay();
                    state = MenuState.State.SongPage;
                    return;

                case MenuState.State.CampaignLaunchShowChallengePage:
                case MenuState.State.Launching:
                case MenuState.State.Launched:
                    return; // the campaign launch in progress

                case MenuState.State.TitleScreen:
                case MenuState.State.MainPage:
                    allowCampaignSelectPage = false;
                    difficultyGateOpen = false;
                    Disarm();
                    FolderRowManager.LeaveCampaignNav();
                    CustomCampaigns.Restore();
                    CustomCampaigns.ProcessPendingSongs();
                    RestoreArenaFromFileOnce();
                    return;

                default:
                    // Backing out of the challenge page etc. Never mid-song: a campaign play keeps
                    // its context until the game sends the menu back (state 20).
                    bool inSong = ExScoring.menuState == MenuState.State.Launching ||
                                  ExScoring.menuState == MenuState.State.Launched;
                    if (launchArmed && !inSong) { Disarm(); ForceQuickplay(); }
                    if (state != MenuState.State.SongPage && state != MenuState.State.LaunchPage)
                    {
                        allowCampaignSelectPage = false;
                        difficultyGateOpen = false;
                    }
                    return;
            }
        }

        private static void Disarm()
        {
            launchArmed = false;
        }

        /// <summary>Back to Quickplay, but only from Campaign (never touches Party).</summary>
        private static void ForceQuickplay()
        {
            try
            {
                if (MenuState.sGameplayType == MenuState.GameplayType.Campaign)
                    MenuState.SetGameplayType(MenuState.GameplayType.Quickplay);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "SetGameplayType(Quickplay) failed: " + e.Message);
            }
        }

        [HarmonyPatch(typeof(MenuState), "SetState", new Type[] { typeof(MenuState.State) })]
        [HarmonyPriority(Priority.First)]
        private static class MenuStateSetStateRedirectPatch
        {
            private static void Prefix(ref MenuState.State state)
            {
                try
                {
                    OnSetState(ref state);
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "SetState redirect failed: " + e);
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Arena save / restore
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Saves the player's arena before the first campaign switch of a campaign session. For a
        /// custom campaign the switch itself is replaced: the tier's arena comes from the campaign
        /// file (as CustomCampaign), switched without the native transition.
        /// </summary>
        [HarmonyPatch(typeof(CampaignStructure), "SwitchToTierEnvironment",
            new Type[] { typeof(CampaignStructure.CampaignTier), typeof(bool) })]
        private static class SwitchToTierEnvironmentSavePatch
        {
            private static bool Prefix(CampaignStructure.CampaignTier tier)
            {
                SaveArenaOnce();
                if (!CustomCampaigns.IsInjected) return true;
                try
                {
                    string arena = CustomCampaigns.TierArena(tier);
                    if (arena != null) SwitchArenaTo(arena);
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "custom tier arena switch failed: " + e.Message);
                }
                return false;
            }
        }

        private static void SaveArenaOnce()
        {
            if (!sessionActive || savedArena != null) return;
            try
            {
                string current = PlayerPreferences.I != null && PlayerPreferences.I.Environment != null
                    ? PlayerPreferences.I.Environment.Get() : null;
                if (string.IsNullOrEmpty(current)) return;
                savedArena = current;
                WriteSavedArenaFile(current);
                DebugLog.Log(Tag + "saved the player's arena: " + current);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "saving the arena failed: " + e.Message);
            }
        }

        private static void SwitchArenaTo(string target)
        {
            PlayerPreferences prefs = PlayerPreferences.I;
            if (prefs == null || prefs.Environment == null || string.IsNullOrEmpty(target)) return;
            if (prefs.Environment.Get() == target) return;
            prefs.Environment.Set(target);
            if (EnvironmentLoader.I != null) EnvironmentLoader.I.SwitchEnvironment();
            DebugLog.Log(Tag + "switched to the tier arena: " + target);
        }

        private static void RestoreArena()
        {
            if (savedArena == null) return;
            string target = savedArena;
            savedArena = null;
            WriteSavedArenaFile(null);
            SwitchArena(target);
        }

        private static void SwitchArena(string target)
        {
            try
            {
                PlayerPreferences prefs = PlayerPreferences.I;
                if (prefs == null || prefs.Environment == null || string.IsNullOrEmpty(target)) return;
                if (prefs.Environment.Get() == target) return;
                prefs.Environment.Set(target);
                if (EnvironmentLoader.I != null) EnvironmentLoader.I.SwitchEnvironment();
                DebugLog.Log(Tag + "restored the player's arena: " + target);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "restoring the arena failed: " + e.Message);
            }
        }

        /// <summary>A crash mid-campaign leaves the tier arena saved: put the player's back on the first main menu.</summary>
        private static void RestoreArenaFromFileOnce()
        {
            if (savedArenaFileChecked) return;
            savedArenaFileChecked = true;
            try
            {
                if (savedArena != null || !File.Exists(SavedArenaFile)) return;
                string arena = File.ReadAllText(SavedArenaFile).Trim();
                WriteSavedArenaFile(null);
                if (arena.Length > 0) SwitchArena(arena);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "reading the saved arena failed: " + e.Message);
            }
        }

        private static void WriteSavedArenaFile(string arena)
        {
            try
            {
                if (arena == null)
                {
                    if (File.Exists(SavedArenaFile)) File.Delete(SavedArenaFile);
                }
                else
                {
                    File.WriteAllText(SavedArenaFile, arena);
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "writing the saved arena failed: " + e.Message);
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Difficulty gate (native popup on the campaign select page)
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// The gate's "No" calls CampaignSelectPanel.ShowAllButtons. Patched by hand (only when a
        /// locked difficulty is first shot) so a missing method can't break the mod's other patches.
        /// </summary>
        private static void EnsureGatePatch()
        {
            if (gatePatchTried) return;
            gatePatchTried = true;
            try
            {
                MethodInfo target = typeof(CampaignSelectPanel).GetMethod("ShowAllButtons",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                if (target == null)
                {
                    DebugLog.Log(Tag + "CampaignSelectPanel.ShowAllButtons not found; the gate's No stays on the campaign page.");
                    return;
                }
                HarmonyInstance harmony = HarmonyInstance.Create("ExScoring.CampaignFolders");
                harmony.Patch(target, null, new HarmonyMethod(typeof(CampaignFolders)
                    .GetMethod(nameof(ShowAllButtonsPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "patching CampaignSelectPanel.ShowAllButtons failed: " + e.Message);
            }
        }

        private static void ShowAllButtonsPostfix()
        {
            if (!allowCampaignSelectPage || !difficultyGateOpen) return;
            allowCampaignSelectPage = false;
            difficultyGateOpen = false;
            MelonCoroutines.Start(BackToSongPageNextFrame());
        }

        private static IEnumerator BackToSongPageNextFrame()
        {
            yield return null;
            if (MenuState.GetState() == MenuState.State.CampaignSelectPage)
                MenuState.SetState(MenuState.State.SongPage);
        }

        private static CampaignSelectPanel FindCampaignSelectPanel()
        {
            try
            {
                MenuState ms = MenuState.I;
                if (ms == null || ms.campaignSelectPage == null) return null;
                return ms.campaignSelectPage.gameObject.GetComponentInChildren<CampaignSelectPanel>(true);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "campaign select panel lookup failed: " + e.Message);
                return null;
            }
        }

        private static MethodInfo selectMethod;
        private static bool selectMethodLooked;

        private static bool InvokeSelect(CampaignSelectPanel panel, KataConfig.Difficulty diff)
        {
            if (!selectMethodLooked)
            {
                selectMethodLooked = true;
                selectMethod = typeof(CampaignSelectPanel).GetMethod("Select",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new Type[] { typeof(KataConfig.Difficulty) }, null);
                if (selectMethod == null) DebugLog.Log(Tag + "CampaignSelectPanel.Select(Difficulty) not found.");
            }
            if (selectMethod == null || panel == null) return false;
            selectMethod.Invoke(panel, new object[] { diff });
            return true;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Native list guard (the user never reaches it, but keep the mod off it)
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>True for the native campaign page's own SongSelect (not the solo song list's).</summary>
        public static bool IsCampaignSongSelect(SongSelect songSelect)
        {
            if (songSelect == null) return false;
            try
            {
                MenuState ms = MenuState.I;
                if (ms == null || ms.campaignSongSelectPage == null) return false;
                return songSelect.transform.IsChildOf(ms.campaignSongSelectPage.transform);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>True for an item of the native campaign song list (campaign song or that page's SongSelect).</summary>
        public static bool IsNativeCampaignItem(SongSelectItem item)
        {
            if (item == null) return false;
            try
            {
                if (item.mCampaignSong != null) return true;
                return IsCampaignSongSelect(item.mSongSelect);
            }
            catch
            {
                return false;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  EX run submission (ApiContract v2.66)
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// The campaign whose scores are shown right now: while browsing a campaign's tier view, and
        /// during (and right after) a song launched from it. Null everywhere else, where scores
        /// aren't limited to a campaign.
        /// </summary>
        public static ExScoring.RunCampaignFilter CurrentScoreCampaign
        {
            get
            {
                bool browsing = FolderRowManager.InCampaignContents;
                bool playing = false;
                try { playing = launchArmed && MenuState.IsInCampaign(); }
                catch { }
                if (!browsing && !playing) return null;

                CampaignSource src = currentSource ?? OfficialCampaign;
                return new ExScoring.RunCampaignFilter { source = src.id, name = src.name, creator = src.creator };
            }
        }

        /// <summary>Score scope key of <see cref="CurrentScoreCampaign"/> (ExScoring.CampaignScopeKey), or null.</summary>
        public static string CurrentScoreScope
        {
            get
            {
                ExScoring.RunCampaignFilter c = CurrentScoreCampaign;
                return c != null ? c.ScopeKey() : null;
            }
        }

        /// <summary>The campaign a run is being played in, for POST /api/runs, or null.</summary>
        public static ExScoring.RunCampaignData BuildRunCampaign(string submittedSongId)
        {
            try
            {
                if (!launchArmed || !MenuState.IsInCampaign()) return null;
                CampaignStructure cs = CampaignStructure.I;
                CampaignStructure.CampaignSong song = cs != null ? cs.mCurrentCampaignSong : null;
                if (song == null || song.songID != submittedSongId) return null;

                return new ExScoring.RunCampaignData
                {
                    source = currentSource.id,
                    name = currentSource.name,
                    creator = currentSource.creator,
                    difficulty = cs.mCurrentCampaignDifficulty.ToString(),
                    tierIndex = song.tier != null ? song.tier.tierIndex : -1,
                    songIndex = song.songIndex
                };
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "campaign info for the run failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// The last tier's tierIndex of the campaign being played (the one swapped in, at its
        /// current difficulty), or -1 if unknown. Counts only tiers with songs, as the official
        /// structure upload does, so it's the same last tier the server checks a clear against.
        /// </summary>
        public static int CurrentLastTierIndex()
        {
            try
            {
                CampaignStructure cs = CampaignStructure.I;
                if (cs == null) return -1;
                CampaignStructure.Campaign camp = cs.GetCampaign(cs.mCurrentCampaignDifficulty);
                if (camp == null || camp.tiers == null) return -1;

                int last = -1;
                for (int t = 0; t < camp.tiers.Length; t++)
                {
                    CampaignStructure.CampaignTier tier = camp.tiers[t];
                    if (tier == null || tier.songs == null) continue;
                    bool hasSong = false;
                    for (int s = 0; s < tier.songs.Length; s++)
                    {
                        CampaignStructure.CampaignSong song = tier.songs[s];
                        if (song != null && !string.IsNullOrEmpty(song.songID)) { hasSong = true; break; }
                    }
                    if (hasSong && tier.tierIndex > last) last = tier.tierIndex;
                }
                return last;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "last tier lookup failed: " + e.Message);
                return -1;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Helpers
        // ══════════════════════════════════════════════════════════════════════

        private static CampaignStructure.Campaign SafeGetCampaign(KataConfig.Difficulty diff)
        {
            try
            {
                CampaignStructure cs = CampaignStructure.I;
                return cs != null ? cs.GetCampaign(diff) : null;
            }
            catch
            {
                return null;
            }
        }

        private static CampaignStructure.CampaignSong FindCampaignSong(string songID)
        {
            if (string.IsNullOrEmpty(songID)) return null;
            CampaignStructure cs = CampaignStructure.I;
            CampaignStructure.Campaign camp = cs != null ? SafeGetCampaign(cs.mCurrentCampaignDifficulty) : null;
            if (camp == null || camp.tiers == null) return null;

            for (int t = 0; t < camp.tiers.Length; t++)
            {
                CampaignStructure.CampaignTier tier = camp.tiers[t];
                if (tier == null || tier.songs == null) continue;
                for (int s = 0; s < tier.songs.Length; s++)
                {
                    CampaignStructure.CampaignSong song = tier.songs[s];
                    if (song != null && song.songID == songID) return song;
                }
            }
            return null;
        }

        /// <summary>Native CampaignSelectButton percent: Σ min(stars, threshold) / Σ threshold.</summary>
        private static int CompletionPercent(CampaignStructure.Campaign camp)
        {
            if (camp == null || camp.tiers == null) return 0;
            int have = 0, need = 0;
            for (int t = 0; t < camp.tiers.Length; t++)
            {
                CampaignStructure.CampaignTier tier = camp.tiers[t];
                if (tier == null) continue;
                int stars = Math.Max(0, SafeTierStars(tier));
                need += tier.starThreshold;
                have += Math.Min(stars, tier.starThreshold);
            }
            return need > 0 ? Mathf.RoundToInt(have * 100f / need) : 0;
        }

        private static int SafeTierStars(CampaignStructure.CampaignTier tier)
        {
            try { return tier.GetStarCount(); }
            catch { return 0; }
        }

        private static bool SafeIsTierUnlocked(CampaignStructure.CampaignTier tier)
        {
            try { return CampaignStructure.I.IsTierUnlocked(tier); }
            catch { return tier.tierIndex == 0; }
        }

        private static bool SafeShouldShowStory(CampaignStructure.CampaignTier tier)
        {
            try { return tier.ShouldShowNarrativeMoment(); }
            catch { return false; }
        }

        private static bool IsDifficultyLocked(KataConfig.Difficulty diff)
        {
            try { return DifficultySelect.IsDifficultyLocked(diff); }
            catch { return false; }
        }

        internal static string TierName(CampaignStructure.CampaignTier tier)
        {
            try
            {
                string name = Loc.Localize(tier.tierName, (Localizer.KataLanguage)0, false);
                if (!string.IsNullOrEmpty(name)) return name;
            }
            catch { }
            return "Tier " + (tier.tierIndex + 1);
        }

        private static readonly Dictionary<KataConfig.Difficulty, string> diffNames = new Dictionary<KataConfig.Difficulty, string>();

        private static string DiffName(KataConfig.Difficulty diff)
        {
            if (diffNames.TryGetValue(diff, out string cached)) return cached;
            string name = null;
            try { name = KataConfig.GetDifficultyName(diff); }
            catch { }
            if (string.IsNullOrEmpty(name)) name = diff.ToString();
            diffNames[diff] = name;
            return name;
        }

        private static MethodInfo modifierStringMethod;
        private static bool modifierStringLooked;

        /// <summary>Native display name of a modifier (GameplayModifiers.GetModifierString), else the enum name.</summary>
        private static string ModifierName(GameplayModifiers.Modifier m)
        {
            if (!modifierStringLooked)
            {
                modifierStringLooked = true;
                modifierStringMethod = typeof(GameplayModifiers).GetMethod("GetModifierString",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null,
                    new Type[] { typeof(GameplayModifiers.Modifier) }, null);
            }
            try
            {
                if (modifierStringMethod != null)
                {
                    string s = modifierStringMethod.Invoke(null, new object[] { m }) as string;
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
            catch { }
            return m.ToString();
        }

        /// <summary>The song's challenges (the array native campaign uses on PC), joined, or "".</summary>
        private static string ChallengeText(CampaignStructure.CampaignSong song, string separator)
        {
            try
            {
                var challenges = song.challenges;
                if (challenges == null || challenges.Length == 0) return "";
                var parts = new List<string>();
                for (int i = 0; i < challenges.Length; i++) parts.Add(ModifierName(challenges[i]));
                return string.Join(separator, parts.ToArray());
            }
            catch
            {
                return "";
            }
        }
    }
}