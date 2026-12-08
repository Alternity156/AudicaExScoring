using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Harmony;
using MelonLoader;
using TMPro;
using UnhollowerBaseLib;
using UnityEngine;

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        public static string protectedScrollerItem = null;

        // ── Song downloader hook state ──
        private static int settingsButtonCount = 0;

        [HarmonyPatch(typeof(InGameUI), "Restart")]
        public static class InGameUIRestartPatch
        {
            // AuthorableModifiers is fully reset when a song ends (see AuthorableBridge), so a
            // restart from the results/failed screen has to reload its modifiers. No-op when
            // AuthorableModifiers isn't installed or nothing needs reloading.
            // Set when online play blocked this restart, so the Postfix (which Harmony still
            // runs) doesn't reset the run that keeps going.
            private static bool restartBlocked;

            public static bool Prefix()
            {
                restartBlocked = MpGameplay.ShouldBlockRestart();
                if (restartBlocked) return false;

                AuthorableBridge.OnInGameRestart();

                // Re-apply per-song settings for the song being restarted. Covers restarts from
                // the results/failed screens (MenuState may have left Launched, which restored the
                // globals) and the endless/marathon "next song", which is a restart with a new
                // song in SongDataHolder. Endless keeps its music faded until the next song is
                // ready, then un-fades to the per-song level itself (PlaylistEndlessManager).
                if (!launchedOutsideSongFlow)
                    PerSongSettings.ApplyForCurrentSong(PlaylistEndlessManager.VolumeFadedOut);

                return true;
            }

            public static void Postfix(
                InGameUI __instance
                )
            {
                if (restartBlocked)
                {
                    restartBlocked = false;
                    return;
                }

                ResetExScore();
                exTypePurple = false;
                exTypePurpleLastFrame = false;
            }
        }

        [HarmonyPatch(typeof(LaunchPanel), "Play")]
        public static class PlayPatch
        {
            public static bool Prefix(LaunchPanel __instance)
            {
                // Online lobby: Play is Select / Unselect / host Play (LobbyLaunchButton). A match
                // launch itself still comes through here and is let through.
                if (LobbyLaunchButton.InterceptPlay()) return false;

                suppressShellPageAnimations = false;

                // Playing anything (a song, or a marathon) makes the Latest Maudica folder
                // fetch fresh the next time it's opened.
                LatestMaudica.MarkSongPlayed();

                // In marathon setup, Play starts the marathon instead of the selected song.
                if (MarathonSetup.TryStartFromPlay())
                    return false;

                // With AuthorableModifiers installed, Play is deferred until its modifiers are
                // loaded for the launching song and any arena switch has finished; the bridge
                // then calls Play again (which passes straight through here). Always false when
                // AuthorableModifiers isn't installed.
                if (AuthorableBridge.InterceptPlay(__instance))
                    return false;

                // Campaign view: the native Play is about to run, so set the campaign context now
                // (LaunchPanel.Update then routes to the native challenge page or straight to Launching).
                CampaignFolders.OnBeforeNativePlay();

                return true;
            }
        }

        [HarmonyPatch(typeof(MenuState), "GoToLaunchPage")]
        public static class GoToLaunchPagePatch
        {
            public static bool Prefix()
            {
                return false;
            }
        }

        [HarmonyPatch(typeof(MenuState), "SetState", new Type[]
        {
            typeof(MenuState.State)
        })]

        public static class SetStatePatch
        {
            public static bool Prefix(MenuState.State state)
            {
                if (state == MenuState.State.LaunchPage && menuState == MenuState.State.SongPage)
                    return false;

                return true;
            }

            public static void Postfix(
                MenuState __instance,
                MenuState.State state
                )
            {
                DebugLog.Log($"SetState: {menuState} -> {state}");
                if (menuState != state && (state == MenuState.State.SongPage || menuState == MenuState.State.SongPage ||
                                           state == MenuState.State.LaunchPage || menuState == MenuState.State.LaunchPage))
                    SongListDiag.Event($"MenuState {menuState} -> {state} (vlistActive={VirtualSongList.IsActive})");

                // Backing out of the song list to the main menu drops a community map selection,
                // so other modes (campaign, ...) never play the parent song with the map's chart.
                // Returning from gameplay goes Launched -> SongPage and keeps it.
                if (state == MenuState.State.MainPage && menuState == MenuState.State.SongPage)
                    CommunityMapManager.Deselect();

                // Online play: location, and quitSong when leaving a match song early.
                try
                {
                    MpGameplay.OnMenuStateChanged(menuState, state);
                    OnlinePlayScreen.OnMenuStateChanged(state);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[MpGame] OnMenuStateChanged failed: " + e);
                }

                // Clears anything AuthorableModifiers still holds once we're really out of
                // gameplay / the song page (ExScoring has no launch page, so AM's own
                // LaunchPanel.Back cleanup never fires). No-op without AuthorableModifiers.
                AuthorableBridge.OnMenuStateChanged(menuState, state);

                // A song is starting (solo, restart, endless, or a host launching an online match):
                // the search keyboard must never survive into gameplay, whoever opened it.
                if (state == MenuState.State.Launching || state == MenuState.State.Launched)
                    SearchKeyboard.ForceClose();

                if (state == MenuState.State.Launching)
                {
                    CheckSelectionOnLaunch();
                    LiveChartCues.PrecomputeMapStarThresholds();
                }

                // Per-song settings: applied when a song starts launching (before it loads, so it
                // doesn't matter whether the game reads a value live or caches it at load), and
                // the globals restored once we're out of the song. Calibration launches straight
                // from Settings and keeps the globals.
                bool wasInSong = menuState == MenuState.State.Launching || menuState == MenuState.State.Launched;
                bool nowInSong = state == MenuState.State.Launching || state == MenuState.State.Launched;
                if (state == MenuState.State.Launching && menuState != MenuState.State.SettingsPage)
                    PerSongSettings.ApplyForCurrentSong();
                else if (wasInSong && !nowInSong)
                    PerSongSettings.Restore();

                if (menuState == MenuState.State.SongPage && state != MenuState.State.SongPage)
                    GlobalOptions.ForceTeardown();

                // Every song select bounces SongPage -> LaunchPage (blocked by the Prefix above, but
                // this Postfix still runs and menuState follows it), and an auto-select doesn't
                // bounce back. Neither is really leaving the song page, so only a move to any other
                // state tears these down.
                //  - Edit Custom Folders: pending folder changes are kept.
                //  - Song Settings: the select hook closes it itself (PerSongOptionsPage.OnSongSelected),
                //    restoring the launch panel with its appear animation. Tearing it down on the
                //    bounce left the launch page inactive, and the song page setup then re-showed it
                //    with animations suppressed, stuck in its hidden pose until the next MainPage trip.
                bool onSongPage = menuState == MenuState.State.SongPage || menuState == MenuState.State.LaunchPage;
                bool stillOnSongPage = state == MenuState.State.SongPage || state == MenuState.State.LaunchPage;
                if (onSongPage && !stillOnSongPage)
                {
                    FolderEditMode.ForceTeardown();
                    PerSongOptionsPage.ForceTeardown();
                }

                // Calibration (and any other non-song flow) jumps straight from Settings into
                // gameplay, skipping SongPage/LaunchPage entirely — flag it so we don't treat this
                // Launched session like a real song later on (AutoSelectSong, purple stage visual).
                if (menuState == MenuState.State.SettingsPage && state == MenuState.State.Launching)
                {
                    launchedOutsideSongFlow = true;
                    DebugLog.Log("[ExScoring] SetState: SettingsPage -> Launching detected (calibration?) — launchedOutsideSongFlow = true");
                }

                if (menuState == MenuState.State.Launched && state != MenuState.State.Launched)
                {
                    ResetExScore();
                }

                if (state == MenuState.State.Launched && menuState != MenuState.State.Launched)
                {
                    GlobalOptions.OnRunStarted();
                    currentRunId = System.Guid.NewGuid().ToString();
                    TrippyMenu.ResetOnSongStart();
                    exTypePurple = false;
                    exTypePurpleLastFrame = false;
                }

                menuState = state;
                if (state == MenuState.State.TitleScreen)
                {
                    gameHasLoaded = true;
                    InitializeTargetIcons();
                }

                if (state == MenuState.State.MainPage)
                {
                    StartWatching();
                    ReleaseNotesPanel.Setup();

                    if (MenuState.sLastState == MenuState.State.SongPage)
                    {
                        HideLaunchPanel();
                        suppressShellPageAnimations = false;
                    }
                }
                else
                {
                    StopWatching();
                    // Account linking (AccountLink.cs) only lives on the Main page: leaving it stops
                    // polling and discards any code or not-yet-confirmed key.
                    AccountLink.Cancel();
                }

                if (state == MenuState.State.SongPage)
                {
                    if (isAutoSelecting) return;
                    if (songPageSetupQueued) return;

                    songPageSetupQueued = true;
                    MelonCoroutines.Start(SetupSongPageWhenReady());
                }

                if (state == MenuState.State.SettingsPage)
                {
                    suppressShellPageAnimations = false;
                }
            }
        }

        // Song ID of an OnSelect whose native original has not (yet) completed. See
        // PatchSongOnSelect.Prefix — non-null at launch means the last select threw.
        private static string failedSelectSongID = null;

        // Last GunButton the player shot (object path and frame), for the [SelectDiag] OnSelect
        // line: tells a song-row select that came from a shot apart from one the game made itself.
        private static string lastGunHitName = null;
        private static int lastGunHitFrame = -1;

        // Set by PatchSongOnSelect.Prefix when it skipped the native OnSelect (a song row picked
        // while a song is launching or playing); the Postfix then does nothing either.
        private static bool songSelectBlocked = false;

        private static string DescribeLastGunHit()
        {
            if (lastGunHitName == null) return "none";
            return lastGunHitName + " (" + (Time.frameCount - lastGunHitFrame) + " frames ago)";
        }

        /// <summary>
        /// Runs when the game enters Launching. Logs what the game is about to launch against
        /// what the mod believes is selected. If the last OnSelect threw (so our Postfix never
        /// ran), adopt the game's song so scoring/run data aren't recorded against the
        /// previously selected song. Only re-syncs after a failed select: marathon/playlist
        /// flows legitimately launch songs that differ from the list selection.
        /// </summary>
        private static void CheckSelectionOnLaunch()
        {
            try
            {
                var holder = SongDataHolder.I;
                var gameSong = holder != null ? holder.songData : null;
                string gameSongID = gameSong != null ? gameSong.songID : null;

                DebugLog.Log("[SelectDiag] Launching: gameSong=" + (gameSongID ?? "NULL") +
                                ", modSelected=" + (selectedSong ?? "NULL") +
                                ", failedSelect=" + (failedSelectSongID ?? "none"));

                if (failedSelectSongID == null) return;

                string failed = failedSelectSongID;
                failedSelectSongID = null;

                if (gameSong != null && gameSongID != selectedSong)
                {
                    DebugLog.Log("[SelectDiag] Launching after a failed select of '" + failed +
                                    "' — re-syncing mod selection '" + (selectedSong ?? "NULL") +
                                    "' -> '" + gameSongID + "'.");
                    selectedSong = gameSongID;
                    selectedSongData = gameSong;
                    maxPossibleExScore = GetMaxPossibleExScore(selectedSong, KataConfig.I.GetDifficulty());
                }
                else
                {
                    DebugLog.Log("[SelectDiag] Launching after a failed select of '" + failed +
                                    "' — game and mod selection already agree, nothing to re-sync.");
                }
            }
            catch (Exception e)
            {
                DebugLog.Log("[SelectDiag] CheckSelectionOnLaunch failed: " + e);
            }
        }

        private static IEnumerator SetupSongPageWhenReady()
        {
            // The menu hierarchy is torn down when returning straight from gameplay
            // and is rebuilt a few frames later. Wait until the launch page exists
            // before touching any of its objects. On the normal MainPage -> SongPage
            // path the menu is already up, so this loop falls through immediately and
            // the setup runs synchronously this frame.
            int safety = 0;
            while (GameObject.Find("menu")?.transform.Find("ShellPage_Launch") == null)
            {
                if (menuState != MenuState.State.SongPage || ++safety > 600)
                {
                    songPageSetupQueued = false;
                    yield break;
                }
                yield return null;
            }

            // Bail if the user navigated away while we were waiting.
            if (menuState != MenuState.State.SongPage)
            {
                songPageSetupQueued = false;
                yield break;
            }

            // The setup itself is synchronous and lives in RunSongPageSetup() so it can be
            // wrapped in try/finally (not possible around the yields above). If any step throws
            // (e.g. touching a pooled object destroyed by a scene change), the queued flag MUST
            // still be cleared — otherwise SetStatePatch skips this setup on every later song
            // page entry for the rest of the session, leaving the launch page inactive and
            // breaking song selection entirely.
            try
            {
                RunSongPageSetup();
            }
            catch (Exception e)
            {
                DebugLog.Log("[ExScoring] SetupSongPageWhenReady: setup failed: " + e);
            }
            finally
            {
                launchedOutsideSongFlow = false;
                songPageSetupQueued = false;
            }
        }

        private static void RunSongPageSetup()
        {
            SongListUISetup();
            ShowLaunchPanel();
            LaunchPanelUISetup();
            suppressShellPageAnimations = true;

            if (GlobalOptions.HasPendingRestore)
            {
                // Isolated so a failed options restore can't skip the rest of the setup below.
                try
                {
                    GlobalOptions.RestoreIfPending();
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ExScoring] SetupSongPageWhenReady: RestoreIfPending failed: " + e);
                }
            }
            else if (!launchedOutsideSongFlow)
            {
                // Always restore wherever we were in the list (a selected song, or just the
                // scroll position) regardless of which page we're returning from — MainPage,
                // Launched (finishing a song and backing out of the stats screen), DifficultyPage,
                // Modifiers, CompareScoresPage, etc.
                AutoSelectSong();
            }
            else
            {
                // Calibration etc. — the menu/song-pool rebuild after a real gameplay session is
                // slower than AutoSelectSong's bind window accounts for on this path, so skip it
                // rather than let it silently fail. UpdateLaunchPanelInfo/RefreshLeaderboardWhenReady
                // below still run and don't depend on this succeeding.
                DebugLog.Log("[ExScoring] SetupSongPageWhenReady: skipping AutoSelectSong (launchedOutsideSongFlow) — likely returning from calibration");
            }

            // Consumed exactly once here regardless of which branch ran above, so it can never
            // linger and suppress a legitimate future reveal.
            launchedOutsideSongFlow = false;

            // Same root cause as the leaderboard fix below: UpdateLaunchPanelInfo() (target-count
            // labels, EnsureValidDifficultySelected) currently only gets called from this same slow
            // AutoSelectSong -> native re-select chain, so it's just as prone to landing several
            // seconds late — except this one's unaffected labels sit there stale/mismatched instead
            // of a visibly-blank panel, so it only gets noticed intermittently rather than every
            // time. Unlike the leaderboard, the label GameObjects themselves are guaranteed to
            // already exist here (LaunchPanelUISetup(), called synchronously just above, creates
            // them once per session on the very first song-page visit), so no polling needed — call
            // it immediately using our own already-known selectedSong/selectedSongData.
            if (!string.IsNullOrEmpty(selectedSong))
            {
                UpdateLaunchPanelInfo();
            }

            // AutoSelectSong()'s underlying coroutine (VirtualSongList.SelectBoundItem, eventually)
            // is what actually calls leaderboard.ViewTop() again — but it waits up to 3s for
            // VirtualSongList to become active plus more frames for the row to bind. Confirmed via
            // logging a ~3.4s gap between returning here and that call landing, specifically on the
            // "finish a song, back out to the list" path — the one where this coroutine's own
            // comment above notes the menu hierarchy (including the leaderboard panel) gets torn
            // down and rebuilt fresh. A freshly (re)created LeaderboardDisplay starts out showing
            // native's own placeholder rows until something calls UpdateLeaderboard on it, so
            // without this, the panel visibly sits on stale/placeholder content for that whole gap.
            //
            // A synchronous FindObjectOfType() call right here isn't enough — the panel isn't
            // necessarily instantiated/active yet at this exact point either (same reason
            // AutoSelectSong's own chain needs to wait in the first place), so poll for it over a
            // few frames instead and refresh the moment it actually appears, well ahead of
            // AutoSelectSong's slower chain. selectedSong is captured now and re-checked each frame
            // so a fast subsequent song switch can't have this stale request clobber a newer one.
            if (!string.IsNullOrEmpty(selectedSong))
            {
                MelonCoroutines.Start(RefreshLeaderboardWhenReady(selectedSong));
            }

            songPageSetupQueued = false;
        }

        /// <summary>
        /// Polls for a LeaderboardDisplay to exist/activate (up to ~1s at 60fps — comfortably
        /// faster than AutoSelectSong's own 3s+ chain) and calls ViewTop() on it as soon as found,
        /// rather than assuming FindObjectOfType() would already succeed synchronously right after
        /// returning to the song page. This binding's FindObjectOfType() has no includeInactive
        /// overload, so an object that exists but is still inactive at a given poll won't be seen
        /// until it activates — the retry loop covers that the same way it covers the object not
        /// existing yet at all.
        /// </summary>
        private static IEnumerator RefreshLeaderboardWhenReady(string songIdAtCallTime)
        {
            const int maxFrames = 60;
            for (int f = 0; f < maxFrames; f++)
            {
                // Bail if the player moved on (different song, or left the song page entirely)
                // since this was queued, so a stale request can't clobber a newer, correct one.
                if (menuState != MenuState.State.SongPage || selectedSong != songIdAtCallTime)
                {
                    DebugLog.Log($"[ExScoring] RefreshLeaderboardWhenReady: aborting for {songIdAtCallTime} (state/song changed).");
                    yield break;
                }

                // Song panel only - FindObjectOfType could return the Main page's Total panel.
                var leaderboard = ModeButtons.FindSongLeaderboard();
                if (leaderboard != null)
                {
                    DebugLog.Log($"[ExScoring] RefreshLeaderboardWhenReady: found LeaderboardDisplay after {f} frame(s) for {songIdAtCallTime}, refreshing.");
                    // Forces a real reload if the scoring mode changed while the song page was
                    // hidden (e.g. Main page mode buttons), where plain ViewTop() keeps the old rows.
                    ModeButtons.RefreshSongLeaderboard(leaderboard);
                    yield break;
                }

                yield return null;
            }

            DebugLog.Log($"[ExScoring] RefreshLeaderboardWhenReady: LeaderboardDisplay never found within {maxFrames} frames for {songIdAtCallTime}.");
        }

        [HarmonyPatch(typeof(SongPreview), "OnLaunchScreen")]
        public static class SongPreviewOnLaunchScreenPatch
        {
            public static void Postfix(ref bool __result)
            {
                // Online lobby: the host's song is being fed to the preview outside the song list
                // (MpLobbyPreview), which needs the launch-screen path of SongPreview.Update.
                if (MpLobbyPreview.Feeding)
                {
                    __result = true;
                    return;
                }
                if (MarathonSetup.Active)
                {
                    __result = false; // no launch-screen preview during marathon setup
                    return;
                }
                if (menuState == MenuState.State.SongPage)
                {
                    __result = true;
                }
            }
        }

        [HarmonyPatch(typeof(GunButton), "OnHit", new Type[] { typeof(Vector3), typeof(Gun) })]
        public static class GunButtonOnHitPatch
        {
            public static bool Prefix(GunButton __instance, Vector3 position, Gun gun)
            {
                // Diagnostics only: remember what was shot, for the [SelectDiag] OnSelect line.
                try
                {
                    Transform hitT = __instance.transform;
                    Transform hitParent = hitT.parent;
                    lastGunHitName = (hitParent != null ? hitParent.name + "/" : "") + hitT.name;
                    lastGunHitFrame = Time.frameCount;
                }
                catch { }

                // Inside any folder level (playlists, Options, campaigns, Add to Playlist, folder
                // editing), the song page's bottom Back button does what the list's own top row
                // does (Back / Cancel / Done) instead of going to the main menu. Matched by
                // identity so the buttons cloned from it (Fast Refresh, Random Song, ...) are
                // unaffected.
                if (Config.OptionsBackToSongList && FolderRowManager.InPlaylistNav)
                {
                    var songBack = GameObject.Find("menu/ShellPage_Song/page/backParent/back");
                    if (songBack != null)
                    {
                        Transform t = __instance.transform;
                        Transform backT = songBack.transform;
                        if (t == backT || t.IsChildOf(backT))
                        {
                            DebugLog.Log("[FolderNav] bottom Back shot inside a folder -> going up one level");
                            FolderRowManager.BottomBack();
                            KataUtil.PlayFMODEvent("event:/shell/button_shatter");
                            return false;
                        }
                    }
                }

                Transform parent = __instance.transform.parent;
                if (parent == null) return true;
                DifficultySelectButton diffButton = parent.GetComponent<DifficultySelectButton>();
                if (diffButton == null) return true;

                // Campaign view: the difficulty is the campaign's.
                KataConfig.Difficulty? campaignDifficulty = CampaignFolders.LockedDifficulty;
                if (campaignDifficulty.HasValue && diffButton.difficulty != campaignDifficulty.Value)
                    return false;

                DebugLog.Log($"[ExScoring] GunButtonOnHit: difficulty button hit -> {diffButton.difficulty}");

                KataConfig.I.SetDifficulty(diffButton.difficulty);
                var songSelectObj = GameObject.Find("menu/ShellPage_Song/page/ShellPanel_Center/SongSelect");
                var songSelect = songSelectObj.GetComponent<SongSelect>();
                songSelect.mDisplayingForDifficulty = diffButton.difficulty;
                UpdateDifficultyIndicator(diffButton.difficulty);
                maxPossibleExScore = GetMaxPossibleExScore(selectedSong, diffButton.difficulty);
                RefreshIntensityGraph(); // also refreshes the heatmap internally

                // Target-count labels (TotalTargets/Left/Right/Either) + difficulty button enabled-state,
                // same call already used on song select — GetCueStats reads KataConfig.I.mDifficulty fresh.
                DebugLog.Log("[ExScoring] GunButtonOnHit: refreshing launch panel info (target data).");
                UpdateLaunchPanelInfo();

                // EX leaderboard — panel already exists/active on the song page here, so a direct find +
                // ViewTop() is enough (no need for the post-scene-rebuild polling coroutine used elsewhere).
                var leaderboard = ModeButtons.FindSongLeaderboard();
                if (leaderboard != null)
                {
                    DebugLog.Log("[ExScoring] GunButtonOnHit: refreshing leaderboard.");
                    ModeButtons.RefreshSongLeaderboard(leaderboard);
                }
                else
                {
                    DebugLog.Log("[ExScoring] GunButtonOnHit: no LeaderboardDisplay found, skipping leaderboard refresh.");
                }

                // Song-list row high scores — VirtualSongList skips UpdateHighScoreInfo() when a pooled row
                // is rebound to the same song, so nothing else re-triggers this on a pure difficulty change.
                DebugLog.Log("[ExScoring] GunButtonOnHit: refreshing visible song-list row scores.");
                RefreshAllVisibleSongRowScores();

                // History panel, if currently open. ApplyHistoryToPanel (inside the coroutine) already calls
                // ResetHistorySelection(), which tears down any stale selected-run stats panel/graphs too.
                if (Config.ExType)
                {
                    var songInfoPanel = UnityEngine.Object.FindObjectOfType<SongInfoPanel>();
                    if (songInfoPanel != null && songInfoPanel.gameObject.activeInHierarchy)
                    {
                        DebugLog.Log($"[ExScoring] GunButtonOnHit: history panel open, repopulating for {selectedSong}|{diffButton.difficulty}.");
                        MelonCoroutines.Start(PopulateHistoryCoroutine(songInfoPanel, selectedSong, diffButton.difficulty.ToString()));
                    }
                }

                KataUtil.PlayFMODEvent("event:/shell/button_shatter");
                return false;
            }
        }

        [HarmonyPatch(typeof(SongSelectItem), "Update")]
        public static class SongSelectItemUpdatePatch
        {
            public static void Postfix(SongSelectItem __instance)
            {
                if (__instance.songPreview != null && __instance.songPreview.gameObject.activeSelf)
                {
                    __instance.songPreview.gameObject.SetActive(false);
                }
            }
        }

        [HarmonyPatch(typeof(SongSelectItem), "OnSelect")]
        private static class PatchSongOnSelect
        {
            // Diagnostics for the one-off NullReferenceException thrown by the native
            // OnSelect (soft lock on launch report). Each value below is something native
            // OnSelect / SongSelect.OnSongSelected dereferences before reaching SetState,
            // so the last "[SelectDiag] OnSelect" line before an exception names the culprit.
            private static bool Prefix(SongSelectItem __instance)
            {
                songSelectBlocked = false;

                // The native campaign song list (never reached: its page is redirected) isn't ours.
                if (CampaignFolders.IsNativeCampaignItem(__instance)) return true;

                // A song row picked while a song is launching or playing (the menu is hidden): the
                // native OnSelect would go to LaunchPage and our Postfix back to SongPage, pulling
                // the game out of Launching and cancelling the launch (seen on an online match
                // launch, 2026-11-29). The mod's own selects (isAutoSelecting) are let through.
                if (!isAutoSelecting && __instance.mSongData != null &&
                    (menuState == MenuState.State.Launching || menuState == MenuState.State.Launched))
                {
                    songSelectBlocked = true;
                    try
                    {
                        DebugLog.Log("[SelectDiag] OnSelect ignored during " + menuState + ": item=" + __instance.gameObject.name +
                                     ", song=" + __instance.mSongData.songID +
                                     ", launching=" + (selectedSong ?? "none") +
                                     ", lastGunHit=" + DescribeLastGunHit());
                    }
                    catch { }
                    return false;
                }

                try
                {
                    var data = __instance.mSongData;
                    var select = __instance.mSongSelect;
                    bool selectMissing = select == null;
                    bool scrollerMissing = selectMissing || select.scroller == null;

                    // Set here, cleared by the Postfix. The Postfix is skipped when the native
                    // method throws, so a value still set at launch means the select failed.
                    failedSelectSongID = data != null ? data.songID : null;

                    DebugLog.Log("[SelectDiag] OnSelect: item=" + __instance.gameObject.name +
                                    ", song=" + (data != null ? data.songID : "NULL") +
                                    ", moggSongEmpty=" + (data != null ? string.IsNullOrEmpty(data.moggSong).ToString() : "n/a") +
                                    ", mSongSelect=" + (selectMissing ? "NULL" : "ok") +
                                    ", scroller=" + (scrollerMissing ? "NULL" : "ok") +
                                    ", SongDataHolder.I=" + (SongDataHolder.I == null ? "NULL" : "ok") +
                                    ", CommunityMaps.I=" + (CommunityMaps.I == null ? "NULL" : "ok") +
                                    ", inCampaign=" + MenuState.IsInCampaign() +
                                    ", autoSelecting=" + isAutoSelecting +
                                    ", modState=" + menuState +
                                    ", prevSelected=" + (selectedSong ?? "none") +
                                    ", lastGunHit=" + DescribeLastGunHit());
                }
                catch (Exception e)
                {
                    DebugLog.Log("[SelectDiag] OnSelect diagnostics failed: " + e);
                }
                return true;
            }

            private static void Postfix(SongSelectItem __instance)
            {
                // The Prefix skipped the native OnSelect: nothing was selected.
                if (songSelectBlocked)
                {
                    songSelectBlocked = false;
                    return;
                }

                // The native campaign song list: native OnSelect went to its campaign launch page,
                // which must not be overridden by the song page below.
                if (CampaignFolders.IsNativeCampaignItem(__instance)) return;

                // Native OnSelect completed without throwing.
                failedSelectSongID = null;

                // Folder rows have no song data — ignore them
                if (__instance.mSongData == null) return;

                // Online play: the song the player is looking at.
                MpGameplay.OnSongBrowsed(__instance.mSongData);

                // Picking a song exits marathon setup and restores the launch panel.
                MarathonSetup.CancelIfActive();

                // Community map row → select that map (and force Expert); a normal row releases
                // any map selection. Must run before anything below reads cues or the difficulty.
                CommunityMapManager.OnSongSelected(__instance.mSongData, VirtualSongList.MapPathForItem(__instance));

                selectedSong = __instance.mSongData.songID;
                maxPossibleExScore = GetMaxPossibleExScore(CommunityMapManager.EffectiveSongID(selectedSong), KataConfig.I.GetDifficulty());
                selectedSongData = __instance.mSongData;

                // Campaign view: remember the campaign song and switch to its tier arena (native behaviour).
                CampaignFolders.OnSongSelected(__instance.mSongData);

                // Selecting a song while the Song Settings page is open returns to the launch
                // panel (showing the new song). Must run before anything below looks the launch
                // page up — it's inactive while the page is open, and GameObject.Find can't see it.
                PerSongOptionsPage.OnSongSelected();

                if (!isAutoSelecting)
                {
                    MenuState.SetState(MenuState.State.SongPage);
                }

                // Edit Custom Folders: its panel stands in for the launch page (inactive), so
                // none of the launch panel refresh below applies — the panel shows the song's
                // Move / Delete actions instead.
                if (FolderEditMode.Active)
                {
                    UpdateSongSelectionIndicator(__instance, selectedSong);
                    VirtualSongList.RefreshSelectionIndicators();
                    FolderEditMode.OnSongSelected(__instance.mSongData);
                    return;
                }

                var songSelect = GameObject.Find("menu/ShellPage_Song/page/ShellPanel_Center/SongSelect");
                var scrollable = songSelect.GetComponent<ShellScrollable>();
                if (scrollable != null)
                    scrollable.enabled = true;

                LaunchPanel launchPanel = GameObject.Find("menu/ShellPage_Launch").GetComponentInChildren<LaunchPanel>();
                if (launchPanel != null)
                    launchPanel.OnEnable();

                UpdateLaunchPanelInfo();
                UpdateSongSelectionIndicator(__instance, CommunityMapManager.SelectedViewKey(selectedSong));
                // Light up any OTHER currently-bound row that also shows this songID (e.g. the
                // song appears under both Song Requests/Search Results and its home folder).
                VirtualSongList.RefreshSelectionIndicators();
                RefreshIntensityGraph();
                AddPlaylistButton.UpdateForSelection();

                var leaderboard = ModeButtons.FindSongLeaderboard();
                if (leaderboard != null)
                    ModeButtons.RefreshSongLeaderboard(leaderboard);

                var songInfo = UnityEngine.Object.FindObjectOfType<SongInfoPanel>();
                if (songInfo != null)
                    songInfo.OnEnable();
            }
        }

        [HarmonyPatch(typeof(Animation), "Play", new Type[] { typeof(string) })]
        public static class AnimationPlayPatch
        {
            public static bool Prefix(Animation __instance, string animation)
            {
                // Checked here so the message (and gameObject.name) isn't built on every call with logs
                // off, and not logged during play (one line per hit popup; it's for the menu pages).
                if (Config.DebugLogs && menuState != MenuState.State.Launched)
                    DebugLog.Log($"Animation.Play({animation}) on {__instance.gameObject.name} suppress={suppressShellPageAnimations}");
                if (suppressShellPageAnimations)
                {
                    if (__instance.gameObject.name == "ShellPage_Launch")
                        return false;
                    if (__instance.gameObject.name == "ShellPage_Song")
                        return false;
                }
                return true;
            }
        }

        [HarmonyPatch(typeof(ScoreKeeper), "OnFailure", new Type[]
        {
            typeof(SongCues.Cue),
            typeof(bool),
            typeof(bool)
        })]
        public static class ScoreKeeperOnFailurePatch
        {
            public static void Prefix()
            {
                // Mutes native's streak-lost sounds in ExType (see KataUtilPlayFMODEventStreakBlockPatch).
                if (ExStreakOverridesActive()) exBlockStreakSounds = true;
            }

            public static void Postfix(
                SongCues.Cue cue,
                bool pass,
                bool failedDodge
                )
            {
                exBlockStreakSounds = false;

                if (cue == null) return;

                if (!processedCuesIndexes.Contains(cue.index))
                {
                    // A sustain (Hold or chain sustain) that was hit and then broken: still a hit with
                    // its shot judgement, just without the sustain point (ScoreSustainCue).
                    if (SustainShotScoring.IsHitSustain(cue))
                    {
                        ScoreSustainCue(cue, completed: false);
                        return;
                    }

                    ExCue exCue = BuildMissExCue(cue);

                    // If the player actually made an aim attempt near this target before it was
                    // ultimately marked a failure (e.g. aimed at it but missed the timing/hand/
                    // slop-window requirements), CalculateAim/FindBestIntersection would already
                    // have recorded a position for it — same capture dictionaries used for
                    // successful hits. Grab it here so misses can still be plotted on the aim graph,
                    // in the direction the shot was actually made.
                    try
                    {
                        if (resolvedIntersectionByIndex.TryGetValue(cue.index, out var missIntersection))
                        {
                            exCue.intersectionPoint = missIntersection;
                            exCue.contactPos = cue.target != null
                                ? cue.target.GetContactPosition()
                                : (firstContactPositionByIndex.TryGetValue(cue.index, out var missPos) ? missPos : Vector3.zero);
                            exCue.contactRotation = firstContactRotationByIndex.TryGetValue(cue.index, out var missRotation)
                                ? missRotation
                                : Quaternion.identity;
                            exCue.hasMissAimData = true;
                        }
                    }
                    catch (Exception e)
                    {
                        exCue.hasMissAimData = false;
                        LogCueScoringErrorOnce("ScoreKeeper.OnFailure", cue, e);
                    }

                    CommitExCue(cue, exCue, 0f, 0f);

                    exTypePurple = false;
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  ExType streak sound / shockwave suppression
        // ══════════════════════════════════════════════════════════════════

        /// <summary>True while native ScoreKeeper.IncreaseStreak / OnFailure is running in ExType.</summary>
        public static bool exBlockStreakSounds = false;

        /// <summary>exTypePurple as seen on the previous ShaderGlobals.UpdateGameState call.</summary>
        public static bool exTypePurpleLastFrame = false;

        private static bool ExStreakOverridesActive()
        {
            return Config.ExType && menuState == MenuState.State.Launched && !launchedOutsideSongFlow;
        }

        /// <summary>
        /// Native IncreaseStreak plays the streak-start sound (streak 10+) and fires the
        /// "go" trigger on the StreakShockWave animator on every multiplier increase. In ExType both are suppressed:
        /// the sound via exBlockStreakSounds, the trigger by showing native a multiplier of 4 for
        /// the duration of the call (it only increments/triggers below 4). The real multiplier is
        /// then restored and advanced exactly as native would have.
        /// </summary>
        [HarmonyPatch(typeof(ScoreKeeper), "IncreaseStreak")]
        public static class ScoreKeeperIncreaseStreakPatch
        {
            private static bool active = false;
            private static int savedStreak;
            private static int savedMultiplier;

            public static void Prefix(ScoreKeeper __instance)
            {
                active = ExStreakOverridesActive();
                if (!active) return;

                exBlockStreakSounds = true;
                savedStreak = __instance.mStreak;
                savedMultiplier = __instance.mMultiplier;
                __instance.mMultiplier = 4;
            }

            public static void Postfix(ScoreKeeper __instance)
            {
                if (!active) return;
                active = false;
                exBlockStreakSounds = false;

                int multiplier = savedMultiplier;
                int streak = __instance.mStreak;

                // Native: streak++, then every 10th streak bumps the multiplier (max 4).
                if (streak == savedStreak + 1 && streak % 10 == 0 && multiplier < 4)
                {
                    multiplier++;
                }

                __instance.mMultiplier = multiplier;
            }
        }

        /// <summary>
        /// Skips FMOD events fired from inside native IncreaseStreak / OnFailure while ExType is
        /// active (streak-start and streak-lost sounds). Events fired after the song has just been
        /// failed (hardcore full-combo fail sound) are let through.
        /// </summary>
        [HarmonyPatch(typeof(KataUtil), "PlayFMODEvent", new Type[]
        {
            typeof(string),
            typeof(Hmx.Audio.UAudioEmitterCom)
        })]
        public static class KataUtilPlayFMODEventStreakBlockPatch
        {
            public static bool Prefix()
            {
                if (!exBlockStreakSounds) return true;

                ScoreKeeper scoreKeeper = ScoreKeeper.I;
                if (scoreKeeper != null && scoreKeeper.mFailed) return true;

                return false;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  ExType purple stage visual
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// mGameStateCurrent drives the stage visual. Native UpdateGameState picks a target each
        /// frame from ScoreKeeper, eases mGameStateCurrent toward it (deltaTime per frame rising,
        /// 4x that falling) and pushes it to the shaders:
        ///   -1 failed | 0..-1 low health (red) | 0 normal | 1 streak 2-9 | 2 streak 10+ |
        ///   3 effective multiplier == 4 (x4).
        ///
        /// While ExType is active in a song we compute our own target instead:
        ///   low health (if enabled)      -> -(health-scaled red) * ExLowHealthIntensity
        ///   hit state (if streak enabled) -> 3 * ExStreakIntensity
        ///   otherwise                     -> 0
        /// and ease toward it at native's rates. Native can only target whole states, so to make
        /// it show a fractional value the Prefix tells it the multiplier is 4 (target 3, rising)
        /// and hands it "our value minus one rise step"; native's own single step then lands on
        /// our value and native pushes that to the shaders. The Postfix restores the real
        /// ScoreKeeper values and measures native's actual step to keep the estimate exact.
        /// A failed song is left entirely to native. Outside a song, the Postfix keeps the
        /// separate menu-only purple toggle.
        /// </summary>
        [HarmonyPatch(typeof(ShaderGlobals), "UpdateGameState")]
        public static class ShaderGlobalsUpdateGameStatePatch
        {
            private static bool driving = false;
            private static int savedMultiplier;
            private static bool savedOverdriveActive;

            /// <summary>The value we want on screen this frame.</summary>
            private static float exState = 0f;
            /// <summary>The mGameStateCurrent value handed to native this frame.</summary>
            private static float preNative = 0f;
            /// <summary>Native's rise step divided by Time.deltaTime (measured, normally 1).</summary>
            private static float stepRatio = 1f;

            public static void Prefix(ShaderGlobals __instance)
            {
                driving = false;

                // Safety net: if native threw inside IncreaseStreak/OnFailure, their Postfix never
                // cleared this, which would mute every FMOD event from then on.
                exBlockStreakSounds = false;

                // Calibration etc. — leave native's own calculation alone.
                if (launchedOutsideSongFlow || menuState != MenuState.State.Launched || !Config.ExType)
                {
                    exTypePurpleLastFrame = exTypePurple;
                    return;
                }

                ScoreKeeper scoreKeeper = ScoreKeeper.I;
                if (scoreKeeper == null) return;

                // Miss/start state -> hit state: play the multiplier shockwave ourselves (native's
                // own trigger is suppressed in ScoreKeeperIncreaseStreakPatch).
                if (exTypePurple && !exTypePurpleLastFrame && Config.ExShockwave)
                {
                    Animator shockwave = scoreKeeper.multiplierIncreaseEffect;
                    if (shockwave != null) shockwave.SetTrigger("go");
                }
                exTypePurpleLastFrame = exTypePurple;

                // Failed song: native targets -1 regardless of streak/multiplier; leave it alone.
                if (scoreKeeper.mFailed) return;

                // Same conditions native uses for the red visual. Red wins over the hit state.
                bool songOver = SongEnd.I == null || SongEnd.I.mSongOver;
                bool lowHealth = Config.ExLowHealthVisual
                    && !songOver
                    && KataConfig.I != null
                    && KataConfig.I.AllowFailure()
                    && scoreKeeper.mHealth < 0.5f;

                float target;
                if (lowHealth)
                {
                    float red = Mathf.Clamp01(Mathf.InverseLerp(0.5f, 0f, scoreKeeper.mHealth));
                    target = -red * Mathf.Clamp01(Config.ExLowHealthIntensity);
                }
                else if (exTypePurple && Config.ExStreakVisual)
                {
                    target = 3f * Mathf.Clamp01(Config.ExStreakIntensity);
                }
                else
                {
                    target = 0f;
                }

                float deltaTime = Time.deltaTime;
                float current = __instance.mGameStateCurrent;
                float step = deltaTime * stepRatio;
                exState = Mathf.MoveTowards(current, target, current < target ? step : step * 4f);

                savedMultiplier = scoreKeeper.mMultiplier;
                savedOverdriveActive = scoreKeeper.mOverdriveActive;
                scoreKeeper.mMultiplier = 4;
                scoreKeeper.mOverdriveActive = false;

                preNative = exState - step;
                __instance.mGameStateCurrent = preNative;
                driving = true;
            }

            public static void Postfix(ShaderGlobals __instance)
            {
                if (driving)
                {
                    driving = false;

                    ScoreKeeper scoreKeeper = ScoreKeeper.I;
                    if (scoreKeeper != null)
                    {
                        scoreKeeper.mMultiplier = savedMultiplier;
                        scoreKeeper.mOverdriveActive = savedOverdriveActive;
                    }

                    // Measure native's real rise step (skip frames where it clamped at 3).
                    float deltaTime = Time.deltaTime;
                    float result = __instance.mGameStateCurrent;
                    if (deltaTime > 0.0001f && result < 2.99f)
                    {
                        float ratio = (result - preNative) / deltaTime;
                        if (ratio > 0.1f && ratio < 10f) stepRatio = ratio;
                    }

                    __instance.mGameStateCurrent = exState;
                    return;
                }

                // Calibration etc. — neither the song-purple nor menu-purple override applies;
                // leave native's own calculation alone.
                if (launchedOutsideSongFlow) return;

                if (menuState != MenuState.State.Launched)
                {
                    if (Config.PurpleMenuEnabled)
                    {
                        __instance.mGameStateCurrent = 2f;
                    }
                }
            }
        }

        // CONFIRMED via pointer-matched native/ours comparison: a Hold target's contact ROTATION
        // changes as it visually spins in place during the hold (position stays fixed — already
        // verified separately), so reading target.transform.rotation late (at hold-completion, when
        // our exCue gets built) no longer matches the orientation native used at the true grab
        // moment. Caching it here, in CalculateAim, sidesteps this — every CalculateAim call
        // (including repeated ones from temporal aim-assist sampling) happens before Target.OnHit's
        // Hold branch ever sets mIsSustaining/starts the spin, so any of them is safely pre-spin.
        private static Dictionary<int, Quaternion> firstContactRotationByIndex = new Dictionary<int, Quaternion>();

        // Contact POSITION cached at the same moment as the rotation above. Only used when the cue's
        // target is gone by the time the cue is scored (cue.target == null), which previously threw in
        // GetScoreForCuePatch.Postfix and corrupted the live max-possible score (see that patch).
        private static Dictionary<int, Vector3> firstContactPositionByIndex = new Dictionary<int, Vector3>();

        // Cue indexes whose scoring threw this run, so each one is logged once instead of spamming
        // (MelonLoader stops printing repeated patch exceptions, which hid this bug before).
        private static HashSet<int> cueScoringErrorIndexes = new HashSet<int>();
        private static string cueScoringErrorRunId = null;

        private static void LogCueScoringErrorOnce(string where, SongCues.Cue cue, Exception e)
        {
            if (cueScoringErrorRunId != currentRunId)
            {
                cueScoringErrorRunId = currentRunId;
                cueScoringErrorIndexes.Clear();
            }

            int index = cue != null ? cue.index : -1;
            if (!cueScoringErrorIndexes.Add(index)) return;

            string cueInfo = cue != null
                ? $"index={cue.index} behavior={cue.behavior} handType={cue.handType} tick={cue.tick} targetNull={cue.target == null}"
                : "cue=null";
            DebugLog.Log($"[ExScoring] {where} failed for cue ({cueInfo}); recorded once as a miss. {e}");
        }

        /// <summary>
        /// Adds one finished ExCue to the run. This is the ONLY place the live max-possible scores grow,
        /// and it runs once per cue index: the old code added to the max before anything that could throw,
        /// so a cue whose scoring kept failing (e.g. null target) added its max on every native call while
        /// never being marked processed — the local % dropped to ~40% while the server (which rebuilds from
        /// exCues) stayed correct.
        /// </summary>
        private static void CommitExCue(SongCues.Cue cue, ExCue exCue, float exCueScore, float judgementCueScore)
        {
            if (processedCuesIndexes.Contains(cue.index)) return;

            currentMaxPossibleExScore += GetMaxExScoreForCue(cue);
            currentMaxPossibleJudgementScore += GetMaxJudgementScoreForCue(cue);

            processedCuesIndexes.Add(cue.index);
            exCues.Add(exCue);
            if (CountsAsExMiss(exCue)) liveExMissCount++;

            exScore += exCueScore;
            judgementScore += judgementCueScore;

            ClearCueAimCaches(cue.index);

            ScoreOverlay.OnCueCommitted(exCue); // desktop overlay shots / averages (ScoreOverlay.cs), never throws
        }

        /// <summary>
        /// EX misses committed so far this run, counted on the same cue types as
        /// MpGameplay.CountMisses / the uploaded fullCombo flag (aim, chain start, hold, chain
        /// sustain, melee). 0 means the run is still an EX full combo. Reset by ResetExScore().
        /// Drives the on-gun FC ring (GunUpdate_HideMultiplierDisplay / MultiplierDisplayUpdate_FcOnly).
        /// </summary>
        public static int liveExMissCount = 0;

        private static bool CountsAsExMiss(ExCue exCue)
        {
            if (exCue == null || !exCue.miss) return false;
            switch (exCue.behavior)
            {
                case Target.TargetBehavior.Standard:
                case Target.TargetBehavior.Horizontal:
                case Target.TargetBehavior.Vertical:
                case Target.TargetBehavior.ChainStart:
                case Target.TargetBehavior.Hold:
                case ChainSustain.Behavior:
                case Target.TargetBehavior.Melee:
                    return true;
                default:
                    return false;
            }
        }

        private static void ClearCueAimCaches(int index)
        {
            resolvedIntersectionByIndex.Remove(index);
            firstContactRotationByIndex.Remove(index);
            firstContactPositionByIndex.Remove(index);
            pendingAimResults.Remove(index);
        }

        /// <summary>Bare miss entry for a cue, used by OnFailure and as the fallback when scoring a hit throws.</summary>
        private static ExCue BuildMissExCue(SongCues.Cue cue)
        {
            ExCue exCue = new ExCue();

            exCue.index = cue.index;
            exCue.behavior = ChainSustain.GetExBehavior(cue);
            exCue.handType = cue.handType;
            exCue.tick = cue.tick;
            exCue.miss = true;

            // Without this, these default to Judgement.Impeccable (enum value 0, since
            // they're never otherwise assigned for a miss), silently inflating the
            // Impeccable count in every judgement breakdown. RunDataRecalculator.cs already
            // does this correctly for saved/reloaded runs — this brings the live path in
            // line with it.
            exCue.timingJudgement = Judgement.Miss;
            exCue.aimJudgement = Judgement.Miss;
            exCue.chainJudgement = Judgement.Miss;
            if (exCue.behavior == ChainSustain.Behavior)
            {
                // Always its chain's last node (validated at load), so always a tail.
                exCue.isChainTail = true;
            }
            else if (cue.behavior == Target.TargetBehavior.Chain)
            {
                exCue.isChainTail = cue.chainNext == null;
            }

            try { exCue.aimAssist = PlayerPreferences.I.AimAssistAmount.mVal; } catch { }
            try { exCue.health = ScoreKeeper.I.GetHealth(); } catch { }

            return exCue;
        }

        /// <summary>
        /// Builds the shot part of a chain sustain (ChainSustain.cs): scored as its chain's tail (its own
        /// aim is part of the chain average and it carries the chain judgement). No timing or shot aim.
        /// Called by SustainShotScoring when the tail is traced (SustainShotScoring.cs); the sustain part
        /// is added when the sustain ends (ScoreSustainCue).
        /// </summary>
        internal static ExCue BuildChainSustainShotExCue(SongCues.Cue cue)
        {
            ExCue exCue = new ExCue();
            exCue.behavior = ChainSustain.Behavior;
            exCue.handType = cue.handType;
            exCue.tick = cue.tick;
            exCue.successTick = cue.successTick;
            exCue.index = cue.index;
            exCue.aim = cue.aim;
            exCue.sustainPercent = 0f;
            exCue.velocity = 0f; // meleeVelocityAmount holds the chain sustain marker, not a velocity
            exCue.health = ScoreKeeper.I.GetHealth();
            exCue.aimAssist = PlayerPreferences.I.AimAssistAmount.mVal;
            exCue.scoringCalculation = Config.LinearCalculation
                ? ExCue.ScoringCalculation.Linear
                : ExCue.ScoringCalculation.Audica;

            exCue.isChainTail = true;
            exCue.chainAverage = GetChainAverageFromLastNodeCue(cue);
            exCue.chainJudgement = GetChainJudgement(exCue.chainAverage);
            return exCue;
        }

        /// <summary>
        /// Commits a sustain (Hold or chain sustain) once it ends, from the shot data built when it was
        /// hit (SustainShotScoring.cs, which shows its popup and overlay shot right then).
        ///  - completed (Target.CompleteTarget → GetScoreForCue): sustainPercent 1, + the sustain point,
        ///    and in EX the native completion popup reads "OK".
        ///  - broken (ScoreKeeper.OnFailure on a hit sustain): still a hit with its timing/aim (or chain)
        ///    judgement and its real sustainPercent, without the sustain point. No popup (native shows
        ///    none for a broken sustain). Matches RunDataRecalculator and the server, which already
        ///    score a hit Hold with sustainPercent below 1 this way (checked on audicaex.org 2026-12-04).
        /// </summary>
        private static void ScoreSustainCue(SongCues.Cue cue, bool completed)
        {
            ExCue exCue;
            float exCueScore;
            float judgementCueScore;
            string popupText;

            try
            {
                ExCue shot = SustainShotScoring.TakeShot(cue);
                if (shot == null) throw new Exception("no shot data for this sustain");

                exCue = shot;
                exCue.sustainPercent = completed ? Mathf.Max(1f, cue.sustainPercent) : Mathf.Clamp01(cue.sustainPercent);
                exCue.health = ScoreKeeper.I.GetHealth();

                exCueScore = GetExScoreForExCue(exCue);

                if (exCue.behavior == ChainSustain.Behavior)
                    judgementCueScore = GetJudgementScore(exCue.chainJudgement);
                else
                    judgementCueScore = GetJudgementScore(exCue.timingJudgement) + GetJudgementScore(exCue.aimJudgement);

                if (exCue.sustainPercent >= 1f) judgementCueScore += 1;

                popupText = completed ? GetHoldOkText() : null;
            }
            catch (Exception e)
            {
                LogCueScoringErrorOnce(completed ? "GetScoreForCue (sustain)" : "OnFailure (broken sustain)", cue, e);

                exCue = BuildMissExCue(cue);
                exCueScore = 0f;
                judgementCueScore = 0f;
                popupText = null;
            }

            exTypePurple = !exCue.miss;
            CommitExCue(cue, exCue, exCueScore, judgementCueScore);
            if (popupText != null) nextPopupText = popupText;
        }

        [HarmonyPatch(typeof(Gun), "CalculateAim", new Type[]
        {
            typeof(Target),
            typeof(Vector3)
        })]
        public static class CalculateAimPatch
        {
            public static void Postfix(
                ref Gun __instance,
                Target target,
                Vector3 intersectionPoint,
                ref float __result
                )
            {
                if (Config.LinearCalculation)
                {
                    __result = GetLinearAimScore(target, intersectionPoint);
                }

                int index = target.mCue.index;

                if (!firstContactRotationByIndex.ContainsKey(index))
                {
                    firstContactRotationByIndex[index] = target.transform.rotation;
                }

                if (!firstContactPositionByIndex.ContainsKey(index))
                {
                    firstContactPositionByIndex[index] = target.GetContactPosition();
                }

                if (!pendingAimResults.ContainsKey(index))
                {
                    pendingAimResults[index] = new List<(float, Vector3)>();
                }

                pendingAimResults[index].Add((__result, intersectionPoint));
            }
        }

        // NEW APPROACH — Gun.FindBestIntersection is what actually SEARCHES mFirepointHistory
        // (temporal aim-assist's history buffer) and outputs the final resolved intersection point
        // directly, along with which history index won. This is likely what internally drives all
        // those repeated CalculateAim calls (once per history candidate) — capturing its own output
        // here gives us the unambiguous final answer without needing to match/guess at all, and
        // without touching Target.OnHit (which caused the wrong-hand bug). There's already a
        // working Prefix patch on this exact method elsewhere in the codebase (DisableTemporalAimAssist),
        // so this hook point is proven safe.
        private static Dictionary<int, Vector3> resolvedIntersectionByIndex = new Dictionary<int, Vector3>();

        /// <summary>
        /// For SpectatorEvents (through TargetHitWatcher): where the shot that hit cue index met its
        /// target, the same point native passed to Target.OnHit. A cue not scored yet (a Hold until
        /// it completes) still has it in resolvedIntersectionByIndex; a scored one has it on its
        /// ExCue (CommitExCue clears the cache in the same call as the hit). False = not known.
        /// </summary>
        internal static bool TryGetHitIntersection(int index, out Vector3 point)
        {
            if (resolvedIntersectionByIndex.TryGetValue(index, out point)) return true;

            // Only the last few: the hit was committed this frame.
            int stop = Math.Max(0, exCues.Count - 16);
            for (int i = exCues.Count - 1; i >= stop; i--)
            {
                ExCue c = exCues[i];
                if (c == null || c.index != index) continue;
                if (c.intersectionPoint == Vector3.zero) break;
                point = c.intersectionPoint;
                return true;
            }
            point = Vector3.zero;
            return false;
        }

        [HarmonyPatch(typeof(Gun), "FindBestIntersection")]
        private static class FindBestIntersectionCapturePatch
        {
            private static void Postfix(
                Gun __instance,
                Target target,
                float aimRadius,
                bool temporalAssist,
                ref Vector3 intersection,
                ref int firepointHistoryIndex,
                bool __result
                )
            {
                if (!__result) return;
                if (target == null || target.mCue == null) return;

                resolvedIntersectionByIndex[target.mCue.index] = intersection;

                // Precise timing: bind this gun's press (if it pressed this frame) to the cue it is
                // aiming at, so the cue gets its own shot's press even when scored later (Holds).
                if (menuState == MenuState.State.Launched) PreciseTiming.BindShot(__instance, target);
            }
        }

        /// <summary>
        /// The cue objects of the chart being played (SongCues.I), by native pointer, so
        /// GetScoreForCuePatch only treats calls on those as hits.
        ///
        /// ScoreData.GetScoreForCue(Cue, ...) has callers that are not hits:
        /// StarThresholds.CalcMaxRawScore loads a fresh copy of the chart (SongCues.GetCuesInternal)
        /// and calls GetScoreForCue(cue, 1, 1, 1) on every cue to get the max raw score. The mod
        /// fills StarThresholds' memo for every song ID at load (SongListAssembler), so for normal
        /// songs that never runs during play. A community map's leaderboard ID is not in the memo,
        /// so native computes it mid-song on the first score change. The copies of a .mid map keep
        /// the Cue constructor's index -1, successTick 0 and no target, and the first one used to
        /// be recorded as a hit at about -(its tick) ms (run 6a435a28: -3200 ms).
        ///
        /// Built once per song from AudioDriver.StartPlaying (a load moment, never mid-song), with a
        /// lazy build as a fallback. If the live chart can't be read, nothing is filtered (the old
        /// behaviour), so a failure here can never drop real hits.
        /// </summary>
        internal static class LiveChartCues
        {
            private static readonly HashSet<IntPtr> pointers = new HashSet<IntPtr>();
            private static bool built;
            private static bool loggedIgnored;
            private static bool loggedError;

            public static bool IsLive(SongCues.Cue cue)
            {
                if (cue == null) return false;
                if (cue.index < 0) return false; // the Cue constructor default: never a chart cue
                if (!built) Build();
                return pointers.Count == 0 || pointers.Contains(cue.Pointer);
            }

            public static void LogIgnored(SongCues.Cue cue)
            {
                if (loggedIgnored) return;
                loggedIgnored = true;
                DebugLog.Log($"[ExScoring] GetScoreForCue on a cue that isn't part of the live chart, ignored " +
                             $"(index={cue.index} behavior={cue.behavior} handType={cue.handType} tick={cue.tick} " +
                             $"successTick={cue.successTick} targetNull={cue.target == null}); " +
                             $"live chart has {pointers.Count} cue(s). Further ones this song aren't logged.");
            }

            private static void Build()
            {
                built = true;
                pointers.Clear();
                loggedIgnored = false;

                try
                {
                    SongCues songCues = SongCues.I;
                    if (songCues == null) return;

                    var cues = songCues.GetCues();
                    if (cues == null) return;

                    for (int i = 0; i < cues.Length; i++)
                    {
                        SongCues.Cue c = cues[i];
                        if (c != null) pointers.Add(c.Pointer);
                    }
                }
                catch (Exception e)
                {
                    pointers.Clear();
                    if (!loggedError)
                    {
                        loggedError = true;
                        DebugLog.Log($"[ExScoring] LiveChartCues: reading the live chart failed, not filtering: {e}");
                    }
                }
            }

            /// <summary>
            /// On Launching (still on the loading transition, before any hit), asks StarThresholds
            /// for the selected community map's max raw score once, so native's memo already has it
            /// and CalcMaxRawScore (a full re-load and, for .mid maps, a MIDI re-parse of the chart)
            /// doesn't run on the first hit mid-song. Normal songs are already in the memo
            /// (SongListAssembler), so this only acts while a map is selected for the song launching.
            /// The ID is the map's leaderboard ID (CommunityMapManager.EffectiveSongID, the same
            /// string native's GetCurrentSongLeaderboardID builds). If native asks with a different
            /// key, it just computes again mid-song, and IsLive still keeps those copies out of EX.
            /// </summary>
            public static void PrecomputeMapStarThresholds()
            {
                try
                {
                    if (!CommunityMapManager.IsActive) return;
                    if (StarThresholds.I == null || KataConfig.I == null) return;

                    SongList.SongData song = SongDataHolder.I != null ? SongDataHolder.I.songData : null;
                    if (song == null) return;

                    string mapId = CommunityMapManager.EffectiveSongID(song.songID);
                    if (string.IsNullOrEmpty(mapId) || mapId == song.songID) return; // not this song's map

                    KataConfig.Difficulty difficulty = KataConfig.I.GetDifficulty();
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    int maxRaw = StarThresholds.I.GetMaxRawScore(mapId, difficulty);
                    watch.Stop();

                    DebugLog.Log($"[ExScoring] Star thresholds for community map {mapId}/{difficulty} " +
                                 $"precomputed on launch: max raw score {maxRaw} ({watch.Elapsed.TotalMilliseconds:0.0} ms).");
                }
                catch (Exception e)
                {
                    DebugLog.Log($"[ExScoring] Precomputing community map star thresholds failed: {e.Message}");
                }
            }

            [HarmonyPatch(typeof(AudioDriver), "StartPlaying", new Type[0])]
            private static class AudioDriver_StartPlaying_BuildLiveChartCues
            {
                private static void Postfix()
                {
                    Build();
                }
            }
        }

        /// <summary>
        /// Builds the ExCue of a shot (timing, aim, chain tail data) from native's timing / aim scores.
        /// Used by GetScoreForCuePatch for every shot scored on its hit, and by SustainShotScoring for a
        /// Hold's shot at grab time (the Hold itself is only scored by native when it completes).
        /// Precise timing: PreciseTiming.LinkPress(cue) must have run for this cue before.
        /// </summary>
        internal static ExCue BuildAimExCue(SongCues.Cue cue, float timing, float aim)
        {
            ExCue exCue = new ExCue();

            ExCue.ScoringCalculation scoringCalculation = ExCue.ScoringCalculation.Audica;
            float timingMs = GetTimingMsFromCue(cue);

            if (Config.LinearCalculation)
            {
                scoringCalculation = ExCue.ScoringCalculation.Linear;
            }

            if (cue.behavior == Target.TargetBehavior.Chain && cue.chainNext == null)
            {
                exCue.isChainTail = true;
                exCue.chainAverage = GetChainAverageFromLastNodeCue(cue);
                exCue.chainJudgement = GetChainJudgement(exCue.chainAverage);
            }

            Vector3 finalIntersection = Vector3.zero;
            bool hasIntersection = false;

            // NEW — prefer the value captured directly from Gun.FindBestIntersection's
            // own output, which is the unambiguous final answer native itself computed.
            // Falls back to the old approximate-matching approach only if unavailable.
            if (resolvedIntersectionByIndex.TryGetValue(cue.index, out var resolvedIntersection))
            {
                finalIntersection = resolvedIntersection;
                hasIntersection = true;
            }
            else if (pendingAimResults.TryGetValue(cue.index, out var results) && results.Count > 0)
            {
                var exactMatches = results.Where(r => Mathf.Approximately(r.aimScore, aim)).ToList();
                var match = exactMatches.Count > 0
                    ? exactMatches[0]
                    : results.OrderByDescending(r => r.aimScore).First();
                finalIntersection = match.intersectionPoint;
                hasIntersection = true;
            }

            // The target can already be gone when native scores the cue (seen online: one cue
            // with cue.target == null, scored repeatedly). Fall back to what CalculateAim cached.
            bool targetAlive = cue.target != null;

            // Use the ROTATION cached at CalculateAim time (pre-spin), not a live query —
            // confirmed via pointer-matched comparison that a Hold target's contact
            // rotation drifts as it visually spins during the hold, while its position
            // does not. Falls back to a live query if no cached entry exists (e.g. Melee/
            // Chain, which never go through CalculateAim the same way).
            Quaternion finalContactRotation;
            if (firstContactRotationByIndex.TryGetValue(cue.index, out var cachedRotation))
                finalContactRotation = cachedRotation;
            else if (targetAlive)
                finalContactRotation = cue.target.transform.rotation;
            else
                finalContactRotation = Quaternion.identity;

            bool hasContactPos;
            Vector3 contactPos;
            if (targetAlive)
            {
                contactPos = cue.target.GetContactPosition();
                hasContactPos = true;
            }
            else if (firstContactPositionByIndex.TryGetValue(cue.index, out var cachedPos))
            {
                contactPos = cachedPos;
                hasContactPos = true;
            }
            else
            {
                contactPos = Vector3.zero;
                hasContactPos = false;
            }

            Judgement timingJudgement = GetTimingJudgement(timingMs);
            Judgement aimJudgement;
            if (targetAlive)
                aimJudgement = GetAimJudgement(cue.target, finalIntersection);
            else if (hasContactPos && hasIntersection)
                aimJudgement = GetAimJudgementFromDistance((contactPos - finalIntersection).magnitude);
            else
                aimJudgement = Judgement.Miss;

            if (!targetAlive)
            {
                LogCueScoringErrorOnce("GetScoreForCue (target null, used cached aim data)", cue,
                    new Exception($"hasContactPos={hasContactPos} hasIntersection={hasIntersection} aimJudgement={aimJudgement}"));
            }

            exCue.behavior = cue.behavior;
            exCue.handType = cue.handType;
            exCue.tick = cue.tick;
            exCue.successTick = cue.successTick;
            exCue.timing = PreciseTiming.GetExTimingScore(cue, timing);
            exCue.timingMs = timingMs;
            exCue.nativeTimingMs = GetNativeTimingMsFromCue(cue);
            exCue.aim = aim;
            exCue.contactPos = contactPos;
            exCue.contactRotation = finalContactRotation;
            exCue.targetHitPos = GetTargetHitPos(exCue.contactPos, exCue.contactRotation, finalIntersection);
            exCue.intersectionPoint = finalIntersection;
            exCue.health = ScoreKeeper.I.GetHealth();
            exCue.velocity = cue.meleeVelocityAmount;
            exCue.sustainPercent = cue.sustainPercent;
            exCue.aimAssist = PlayerPreferences.I.AimAssistAmount.mVal;
            exCue.index = cue.index;
            exCue.scoringCalculation = scoringCalculation;
            exCue.timingJudgement = timingJudgement;
            exCue.aimJudgement = aimJudgement;

            return exCue;
        }

        /// <summary>
        /// The timing score native would pass to ScoreData.GetScoreForCue for this cue right now (and
        /// with Linear Calculation, what GetScoreForCuePatch.Prefix replaces it with). PreciseTiming
        /// checks the same formula against native's value on every scored cue.
        /// </summary>
        internal static float GetNativeTimingScoreArg(SongCues.Cue cue)
        {
            if (Config.LinearCalculation) return GetLinearTimingScore(GetTimingMsFromCue(cue));

            float speed = AudioDriver.I != null ? AudioDriver.I.mSpeed : 1f;
            if (speed <= 0f) speed = 1f;
            return ScoreKeeper.GetTimingSuccessAmount(GetNativeTimingMsFromCue(cue) / speed);
        }

        [HarmonyPatch(typeof(ScoreData), "GetScoreForCue", new Type[]
        {
            typeof(SongCues.Cue),
            typeof(float),
            typeof(float),
            typeof(float)
        })]
        public static class GetScoreForCuePatch
        {
            public static void Prefix(
                ScoreData __instance,
                SongCues.Cue cue,
                ref float timing,
                ref float aim,
                ref float extra
                )
            {
                if (menuState != MenuState.State.Launched) return;

                // Not a hit on the live chart (e.g. StarThresholds.CalcMaxRawScore's max-score pass
                // over a freshly loaded copy of the chart): leave the call alone. See LiveChartCues.
                if (!LiveChartCues.IsLive(cue)) return;

                // Precise timing: link this frame's trigger press to the cue being scored, before
                // anything below (or the Postfix) asks for its timing. Replaces the Gun.Fire patch.
                PreciseTiming.LinkPress(cue);

                if (Config.LinearCalculation)
                {
                    timing = GetLinearTimingScore(GetTimingMsFromCue(cue));
                }
            }

            public static void Postfix(
                ScoreData __instance,
                SongCues.Cue cue,
                float timing,
                float aim,
                float extra,
                ref int __result
                )
            {
                if (menuState != MenuState.State.Launched) return;
                if (cue == null) return;
                if (processedCuesIndexes.Contains(cue.index)) return;

                // Only cue objects of the live chart are hits. ScoreData.GetScoreForCue is also called
                // by StarThresholds.CalcMaxRawScore with (1, 1, 1) on every cue of a freshly loaded
                // copy of the chart, which happens mid-song for community maps (see LiveChartCues).
                if (!LiveChartCues.IsLive(cue))
                {
                    LiveChartCues.LogIgnored(cue);
                    return;
                }

                if (ChainSustain.IsChainSustain(cue))
                {
                    ScoreSustainCue(cue, completed: true);
                    return;
                }

                // Logging only (HoldDiagnostics.cs): loudly reports a cue scored with data a real hit
                // can't have (successTick 0, target gone, unfinished Hold, spawned twice). Changes nothing.
                HoldDiagnostics.OnCueScored(cue);

                // A Hold's shot part (timing, aim, popup, overlay) was built when it was hit
                // (SustainShotScoring.cs); here it only gets its sustain part.
                if (cue.behavior == Target.TargetBehavior.Hold)
                {
                    ScoreSustainCue(cue, completed: true);
                    return;
                }

                // Everything that can throw happens BEFORE CommitExCue, which is the only place the
                // max-possible scores and processedCuesIndexes change. If anything below fails, the cue
                // is recorded once as a miss (matching what the server sees) instead of being retried
                // — and re-adding its max — on every subsequent native call.
                ExCue exCue;
                float exCueScore;
                float judgementCueScore;
                string popupText;
                string chainTailPopupText = null;

                try
                {
                    exCue = BuildAimExCue(cue, timing, aim);

                    exCueScore = GetExScoreForExCue(exCue);

                    judgementCueScore = 0f;

                    if (cue.behavior == Target.TargetBehavior.Vertical ||
                        cue.behavior == Target.TargetBehavior.Horizontal ||
                        cue.behavior == Target.TargetBehavior.ChainStart ||
                        cue.behavior == Target.TargetBehavior.Standard ||
                        cue.behavior == Target.TargetBehavior.Hold)
                    {
                        judgementCueScore += GetJudgementScore(exCue.timingJudgement) + GetJudgementScore(exCue.aimJudgement);
                    }
                    if (cue.behavior == Target.TargetBehavior.Chain && cue.chainNext == null)
                    {
                        judgementCueScore += GetJudgementScore(exCue.chainJudgement);
                    }
                    if (cue.behavior == Target.TargetBehavior.Melee && exCue.velocity != 0)
                    {
                        judgementCueScore += 1;
                    }

                    if (cue.behavior == Target.TargetBehavior.Melee && cue.meleeVelocityAmount > 0)
                    {
                        popupText = GetMeleeJudgementText();
                    }
                    else if (cue.behavior == Target.TargetBehavior.Chain && cue.chainNext != null)
                    {
                        popupText = "";
                    }
                    else if (cue.behavior == Target.TargetBehavior.Chain && cue.chainNext == null)
                    {
                        // Native creates no score popup for chain nodes, the last one included
                        // (claude/Chain-Tail-Popup-Findings.md), so the tracing popup is shown by the
                        // mod itself below. Nothing is queued for native: if it ever does create one
                        // here, it comes out blank instead of showing the text twice.
                        chainTailPopupText = GetChainJudgementText(exCue.chainJudgement);
                        popupText = "";
                    }
                    else
                    {
                        popupText = GetJudgementText(exCue.timingJudgement, exCue.aimJudgement);
                    }
                }
                catch (Exception e)
                {
                    LogCueScoringErrorOnce("GetScoreForCue", cue, e);

                    exCue = BuildMissExCue(cue);
                    exCueScore = 0f;
                    judgementCueScore = 0f;
                    popupText = null; // leave whatever popup text was already queued
                    chainTailPopupText = null;
                }

                exTypePurple = true;
                CommitExCue(cue, exCue, exCueScore, judgementCueScore);
                if (popupText != null) nextPopupText = popupText;

                // The chain tail's tracing popup, at the node, sized to the node (never throws).
                if (chainTailPopupText != null)
                    SustainShotScoring.ShowChainTailPopup(cue, chainTailPopupText);
            }
        }

        [HarmonyPatch(typeof(ScoreKeeperDisplay), "Update")]
        private static class PatchScoreKeeperUpdate
        {
            // Runs every frame: everything it touches is looked up once per ScoreKeeperDisplay and
            // kept (HudCache), and only changed when it needs to (claude/Chain-Lag-Findings.md:
            // walking the star arrays and searching for star_pips every frame cost ~0.35 ms).
            private static void Postfix(
                ScoreKeeperDisplay __instance
                )
            {
                if ((object)__instance == null) return;
                HudCache hud = GetHudCache(__instance);
                if (hud == null) return;

                try
                {
                    bool showMultiplier = !Config.ExType;
                    if ((object)hud.multiplier != null && hud.multiplier.activeSelf != showMultiplier)
                        hud.multiplier.SetActive(showMultiplier);

                    if (Config.ExType)
                        HideScoreKeeperStarDisplay(hud);
                    else
                        ShowScoreKeeperStarPips(hud);
                }
                catch (Exception e)
                {
                    // Something cached was destroyed: look everything up again next frame.
                    hudCache = null;
                    DebugLog.Log("[ScoreKeeperDisplay] HUD cache reset: " + e.Message);
                    return;
                }

                if (Config.ExType) ScoreKeeperDisplayUpdate(__instance);
            }
        }

        /// <summary>The gameplay HUD objects PatchScoreKeeperUpdate touches every frame.</summary>
        private sealed class HudCache
        {
            public IntPtr displayPtr;
            public GameObject multiplier;
            public readonly List<GameObject> stars = new List<GameObject>();
            // The meters (the ring showing progress to the next star) aren't a Behaviour, so they
            // can't share one cached list type; they're read from the StarDisplay each frame, as
            // before (a handful of reads).
            public StarDisplay starDisplay;
            public GameObject pips;
        }

        private static HudCache hudCache;

        private static HudCache GetHudCache(ScoreKeeperDisplay display)
        {
            if (hudCache != null && hudCache.displayPtr == display.Pointer) return hudCache;

            var c = new HudCache { displayPtr = display.Pointer };
            try
            {
                var md = display.multiplierDisplay;
                if (md != null) c.multiplier = md.gameObject;

                StarDisplay stars = display.starDisplay;
                if (stars != null)
                {
                    AddStarObjects(stars.starsEasy, c.stars);
                    AddStarObjects(stars.starsNormal, c.stars);
                    AddStarObjects(stars.starsHard, c.stars);
                    AddStarObjects(stars.starsExpert, c.stars);
                    AddStarObjects(stars.starsExpertGold, c.stars);
                    c.starDisplay = stars;

                    Transform pips = FindStarPips(stars.transform);
                    if (pips != null) c.pips = pips.gameObject;
                }
            }
            catch (Exception e)
            {
                DebugLog.Log("[ScoreKeeperDisplay] HUD cache build failed: " + e.Message);
                return null;
            }

            hudCache = c;
            return c;
        }

        private static void AddStarObjects(Il2CppReferenceArray<GameObject> array, List<GameObject> into)
        {
            if (array == null) return;
            for (int i = 0; i < array.Length; i++)
            {
                GameObject go = array[i];
                if (go != null) into.Add(go);
            }
        }

        /// <summary>
        /// Fully hides the classic-scoring star display on the in-gameplay HUD (no replacement —
        /// unlike the song list/history/results-screen panels, this one just needs to be gone).
        /// Same target set as HideNativeStarArrays (SongListHighScoreUI.cs) — five per-difficulty
        /// tier arrays, starMeters, and the star_pips background outlines — but each call is guarded
        /// with an activeSelf/enabled check first (same idiom as GunUpdate_HideMultiplierDisplay's
        /// shouldBeActive check), since this runs every frame and native may keep live-updating
        /// individual tiers as score changes through the run, so we can't just hide once and stop
        /// checking.
        /// </summary>
        private static void HideScoreKeeperStarDisplay(HudCache hud)
        {
            List<GameObject> stars = hud.stars;
            for (int i = 0; i < stars.Count; i++)
            {
                if (stars[i].activeSelf)
                    stars[i].SetActive(false);
            }

            var meters = (object)hud.starDisplay != null ? hud.starDisplay.starMeters : null;
            if (meters != null)
            {
                for (int i = 0; i < meters.Length; i++)
                {
                    var meter = meters[i];
                    if (meter != null && meter.enabled)
                        meter.enabled = false;
                }
            }

            if ((object)hud.pips != null && hud.pips.activeSelf)
                hud.pips.SetActive(false);
        }

        /// <summary>
        /// star_pips isn't managed by native at all (see HideNativeStarArrays' comment in
        /// SongListHighScoreUI.cs) — the five tier arrays and starMeters get re-driven by native's
        /// own logic every frame once we stop hiding them, but pips would stay stuck hidden forever
        /// without this explicit reactivate once ExType goes back off.
        /// </summary>
        private static void ShowScoreKeeperStarPips(HudCache hud)
        {
            if ((object)hud.pips != null && !hud.pips.activeSelf)
                hud.pips.SetActive(true);
        }

        // ══════════════════════════════════════════════════════════════════
        //  On-gun combo meter (MultiplierDisplay) in EX mode
        // ══════════════════════════════════════════════════════════════════
        //
        // MultiplierDisplay (spawned from Gun.multiplierDisplayPrefab) has three parts, all driven
        // by its own Update every frame through its fields (so the same on native and custom guns):
        //   multiplier     TextMeshPro, the "x2"/"x4" readout       (child "multiplier")
        //   streakFill     SpriteRenderer, the streak pie            (child "pie")
        //   fullComboFill  SpriteRenderer, the full-combo ring       (child "fullcombo")
        // Native Update (unless gameplay modifier 8 is on, which turns all three off) re-activates
        // multiplier and streakFill, sets fullComboFill active = ScoreKeeper.mIsFullComboSoFar, and
        // sets both fills to Repeat(streak, 10) / 10, or 1 when mMultiplier == 4.
        //
        // EX mode, during a song:
        //   - while the run is still an EX full combo (liveExMissCount == 0): only the FC ring shows,
        //     always completely full;
        //   - from the first EX miss on: the whole display is hidden for the rest of the run.
        // EX mode outside a song (menus, calibration): hidden, as before.
        // EX mode off: native, untouched.

        /// <summary>True while the gun's FC ring should show: EX mode, in a song, no EX miss yet.</summary>
        private static bool ExFcMeterActive()
        {
            return ExStreakOverridesActive() && liveExMissCount == 0;
        }

        /// <summary>A MultiplierDisplay's root and three part GameObjects, looked up once.</summary>
        private sealed class MultiplierDisplayParts
        {
            public GameObject root;
            public GameObject multiplier;
            public GameObject streak;
            public GameObject fullCombo;

            /// <summary>Hides the multiplier text and streak pie, shows the FC ring.</summary>
            public void ShowFullComboOnly()
            {
                if (multiplier.activeSelf) multiplier.SetActive(false);
                if (streak.activeSelf) streak.SetActive(false);
                if (!fullCombo.activeSelf) fullCombo.SetActive(true);
            }
        }

        // Keyed by the MultiplierDisplay's native pointer.
        private static readonly Dictionary<IntPtr, MultiplierDisplayParts> multiplierDisplayParts = new Dictionary<IntPtr, MultiplierDisplayParts>();

        /// <summary>
        /// Parts for one display, or null when the display or any of its three fields is missing
        /// (native Update would throw on a null field, so such a display is left entirely alone).
        /// </summary>
        private static MultiplierDisplayParts GetMultiplierDisplayParts(MultiplierDisplay md)
        {
            if ((object)md == null) return null;
            IntPtr key = md.Pointer;

            if (multiplierDisplayParts.TryGetValue(key, out MultiplierDisplayParts parts))
            {
                if (parts == null) return null;
                if (parts.root != null && parts.multiplier != null && parts.streak != null && parts.fullCombo != null)
                    return parts;
                multiplierDisplayParts.Remove(key); // something destroyed: look it up again
            }

            try
            {
                TextMeshPro text = md.multiplier;
                SpriteRenderer streak = md.streakFill;
                SpriteRenderer fullCombo = md.fullComboFill;
                if (text == null || streak == null || fullCombo == null)
                {
                    multiplierDisplayParts[key] = null;
                    return null;
                }

                parts = new MultiplierDisplayParts
                {
                    root = md.gameObject,
                    multiplier = text.gameObject,
                    streak = streak.gameObject,
                    fullCombo = fullCombo.gameObject
                };
                multiplierDisplayParts[key] = parts;
                return parts;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Shows or hides the whole on-gun display: native with EX off, and in EX mode only while
        /// ExFcMeterActive. Runs on Gun.Update (every frame, both hands) but only calls SetActive on
        /// the frame the state actually changes. A hidden display doesn't run its own Update, so the
        /// frame it's turned back on in EX mode the text and pie are hidden here first; otherwise the
        /// native "x1" could flash for a frame at song start.
        /// </summary>
        [HarmonyPatch(typeof(Gun), "Update")]
        private static class GunUpdate_HideMultiplierDisplay
        {
            // Keyed by the gun's native pointer; a frame costs one dictionary lookup and one
            // activeSelf read (no managed allocation).
            private static readonly Dictionary<IntPtr, MultiplierDisplayParts> gunDisplayCache = new Dictionary<IntPtr, MultiplierDisplayParts>();

            private static void Postfix(Gun __instance)
            {
                if ((object)__instance == null) return;
                IntPtr key = __instance.Pointer;

                if (!gunDisplayCache.TryGetValue(key, out MultiplierDisplayParts parts) || parts == null || parts.root == null)
                {
                    MultiplierDisplay md = __instance.GetComponentInChildren<MultiplierDisplay>();
                    parts = GetMultiplierDisplayParts(md);
                    if (parts == null && md != null)
                    {
                        // Display without all three fields: keep the old behaviour (whole object
                        // hidden in EX mode) through a root-only entry.
                        parts = new MultiplierDisplayParts { root = md.gameObject };
                    }
                    gunDisplayCache[key] = parts;
                }

                if (parts == null || (object)parts.root == null) return;

                bool fcMeter = ExFcMeterActive();
                bool shouldBeActive = !Config.ExType || (fcMeter && (object)parts.fullCombo != null);
                try
                {
                    if (parts.root.activeSelf != shouldBeActive)
                    {
                        if (shouldBeActive && fcMeter) parts.ShowFullComboOnly();
                        parts.root.SetActive(shouldBeActive);
                    }
                }
                catch
                {
                    gunDisplayCache.Remove(key); // destroyed: looked up again next frame
                }
            }
        }

        /// <summary>
        /// EX full-combo ring. Native Update fills the ring by streak progress and only reaches 1
        /// at x4, so the Prefix hands native a multiplier of 4 for the call (same trick as
        /// ScoreKeeperIncreaseStreakPatch) and the ring is drawn completely full. The Postfix
        /// restores the real multiplier, then hides the text and pie native just re-activated and
        /// forces the ring on. The EX miss count decides FC, not native's mIsFullComboSoFar. If
        /// native turned everything off (gameplay modifier 8), it's left that way.
        /// Once the EX full combo breaks, the Gun.Update hook hides the whole display, so this
        /// stops running until the next run.
        /// </summary>
        [HarmonyPatch(typeof(MultiplierDisplay), "Update")]
        private static class MultiplierDisplayUpdate_FcOnly
        {
            private static bool overriding = false;
            private static int savedMultiplier;

            private static void Prefix(MultiplierDisplay __instance)
            {
                overriding = false;
                if (!ExFcMeterActive()) return;

                ScoreKeeper scoreKeeper = ScoreKeeper.I;
                if (scoreKeeper == null) return;

                // Native would throw on a missing field; don't touch the multiplier in that case.
                if (GetMultiplierDisplayParts(__instance) == null) return;

                savedMultiplier = scoreKeeper.mMultiplier;
                scoreKeeper.mMultiplier = 4;
                overriding = true;
            }

            private static void Postfix(MultiplierDisplay __instance)
            {
                if (!overriding) return;
                overriding = false;

                ScoreKeeper scoreKeeper = ScoreKeeper.I;
                if (scoreKeeper != null) scoreKeeper.mMultiplier = savedMultiplier;

                MultiplierDisplayParts parts = GetMultiplierDisplayParts(__instance);
                if (parts == null) return;

                try
                {
                    // Native's non-modifier branch always re-activates the text; still off here
                    // means modifier 8 hid the whole display on purpose.
                    if (!parts.multiplier.activeSelf) return;
                    parts.ShowFullComboOnly();
                }
                catch
                {
                    multiplierDisplayParts.Remove(__instance.Pointer);
                }
            }
        }

        /// <summary>The target whose CompleteTarget is running (null outside it).</summary>
        private static Target completingTarget;

        [HarmonyPatch(typeof(Target), "CompleteTarget")]
        private static class Target_CompleteTarget
        {
            private static void Prefix(
                Target __instance
                )
            {
                nextPopupIsScore = true;
                completingTarget = __instance; // for SustainShotScoring's popup placement check
            }

            private static void Postfix()
            {
                completingTarget = null;
            }
        }

        [HarmonyPatch(typeof(TextPopupPool), "CreatePopup", new Type[] {
            typeof(Vector3),
            typeof(Quaternion),
            typeof(Vector3),
            typeof(string),
            typeof(string)
        })]
        private static class TextPopupPool_CreatePopup
        {
            private static void Prefix(
                TextPopupPool __instance,
                Vector3 position,
                Quaternion rotation,
                Vector3 scale,
                ref string text,
                ref string extraText
                )
            {
                // Debug log, once per run: where native puts a Hold's completion popup vs where
                // SustainShotScoring puts the grab-time one, on the same target.
                if (nextPopupIsScore && (object)completingTarget != null)
                    SustainShotScoring.CheckPopupPlacement(completingTarget, position, rotation, scale);

                if (nextPopupIsScore && Config.ExType)
                {
                    nextPopupIsScore = false;

                    var index = __instance.mIndex;
                    var popup = __instance.mPopups[index];

                    popup.text.richText = true;

                    int alphaHex = Mathf.RoundToInt(Config.ExScorePopupOpacity / 100f * 255f);
                    string alphaTag = $"<alpha=#{alphaHex:X2}>";
                    string coloredText = Regex.Replace(nextPopupText.ToString(), "(<color=#[0-9A-Fa-f]{6}>)", "$1" + alphaTag);
                    text = $"<size={Config.ExScorePopupSize}%>{alphaTag}{coloredText}";

                    extraText = "";

                    nextPopupText = "";
                }
            }
        }

        [HarmonyPatch(typeof(GameplayStats), "Update")]
        public static class GameplayStatsUpdatePatch
        {
            public static void Prefix(GameplayStats __instance)
            {
                if (!Config.ExType || launchedOutsideSongFlow) return;

                if (__instance.mTickProgress < float.MaxValue / 2f)
                {
                    __instance.mTickProgress = float.MaxValue / 2f;
                    __instance.mLastTickProgress = float.MaxValue / 2f;
                }
            }
        }

        [HarmonyPatch(typeof(GameplayStats), "UpdateDisplay")]
        public static class GameplayStatsUpdateDisplayPatch
        {
            public static bool _hasRun = false;

            public static bool Prefix(GameplayStats __instance)
            {
                // Calibration etc. — this isn't a real song, so show native's own stats screen
                // instead of replacing it with our EX breakdown panel.
                if (launchedOutsideSongFlow) return true;

                if (Config.ExType)
                {
                    if (_hasRun) return false;
                    _hasRun = true;

                    // The end sequence's own score/stars panel is done at this point (stats screen
                    // is about to take over) — drop our replacement grade visual so it doesn't
                    // linger underneath/behind the stats panel, and latch it off so
                    // SongEndSequenceUpdatePatch doesn't recreate it (scorePercentStars itself stays
                    // active underneath the stats screen).
                    ClearEndSequenceGradeVisual();
                    endSequenceGradeVisualSuppressed = true;

                    // __instance.transform.parent is InGameUI/ShellPage_Results/page/ShellPanel_Center
                    // (its children already included "GameplayStats"/"continue"/"Glass"/etc. per the
                    // original sibling list below) — this is already active and in hand, so our panel
                    // attaches directly onto it rather than via OptionsMenuClone (which depends on the
                    // launch-menu hierarchy being active, which it isn't during gameplay/results).
                    Transform parent = __instance.transform.parent;

                    // Hide everything under ShellPanel_Center except "continue", "Glass",
                    // "SongAndDifficulty", and "highlights" — full replacement of the native results
                    // stats breakdown with our own panel, while keeping the surrounding chrome.
                    for (int i = 0; i < parent.childCount; i++)
                    {
                        Transform sibling = parent.GetChild(i);
                        if (sibling.name != "continue" &&
                            sibling.name != "Glass" &&
                            sibling.name != "SongAndDifficulty" &&
                            sibling.name != "highlights")
                            sibling.gameObject.SetActive(false);
                    }

                    // Reposition/rescale the kept chrome to frame our panel instead of the native
                    // stats layout it was originally sized for.
                    Transform glass = parent.Find("Glass");
                    if (glass != null)
                    {
                        glass.localPosition = new Vector3(0f, 290f, 0f);
                        glass.localScale = new Vector3(650f, 840f, 1f);
                    }

                    Transform highlightBottom = parent.Find("highlights/highlight_bottom");
                    if (highlightBottom != null)
                    {
                        highlightBottom.localPosition = new Vector3(0.05f, -12f, 0.21f);
                        highlightBottom.localScale = new Vector3(2.5f, 0.0798f, 3f);
                    }

                    Transform highlightBottom2 = parent.Find("highlights/highlight_bottom (1)");
                    if (highlightBottom2 != null)
                    {
                        highlightBottom2.localPosition = new Vector3(0.05f, 12.9f, 0.21f);
                        highlightBottom2.localScale = new Vector3(2.5f, 0.0798f, 3f);
                    }

                    Transform highlightLeft = parent.Find("highlights/highlight_left");
                    if (highlightLeft != null)
                    {
                        highlightLeft.localPosition = new Vector3(-9.75f, 0.55f, 0.21f);
                        highlightLeft.localScale = new Vector3(3.17f, 0.08f, 1.74f);
                    }

                    Transform highlightRight = parent.Find("highlights/highlight_right");
                    if (highlightRight != null)
                    {
                        highlightRight.localPosition = new Vector3(9.75f, 0.55f, 0.21f);
                        highlightRight.localScale = new Vector3(3.17f, 0.08f, 1.74f);
                    }

                    string title = selectedSongData != null
                        ? $"{selectedSongData.title} ({KataConfig.I.GetDifficulty()})"
                        : "Results";

                    // Long song titles overflow the Glass panel at native's own width. Cap the
                    // label's rect width and let TMP squish the characters horizontally to fit
                    // (font size pinned via min == max so height never shrinks, only width).
                    // 6.5 found live in UnityExplorer.
                    Transform songAndDifficulty = parent.Find("SongAndDifficulty");
                    if (songAndDifficulty != null)
                    {
                        TextMeshPro songLabel = songAndDifficulty.gameObject.GetComponentInChildren<TextMeshPro>(true);
                        if (songLabel != null)
                        {
                            songLabel.enableWordWrapping = false;
                            // fontSizeMin/fontSizeMax deliberately left at native's values: TMP only
                            // applies characterWidthAdjustment while fontSize > fontSizeMin, so
                            // pinning min to the current size disables the squish entirely.
                            songLabel.characterWidthAdjustment = 50f;
                            songLabel.enableAutoSizing = true;

                            RectTransform songLabelRect = songLabel.GetComponent<RectTransform>();
                            if (songLabelRect != null)
                                songLabelRect.sizeDelta = new Vector2(6.5f, songLabelRect.sizeDelta.y);

                            songLabel.ForceMeshUpdate();
                        }
                    }

                    // Final percentage, not the running one: a failed run is scored against the whole
                    // chart (see GetFinalJudgementPercentage in Judgement.cs).
                    ShowGameplayStatsPanelOnResultsScreen(parent, exCues, GetFinalJudgementPercentage(), currentRunFailed);

                    return false;
                }
                else
                {
                    return true;
                }

            }
        }

        // Latched true once the stats screen has taken over (GameplayStatsUpdateDisplayPatch),
        // so SongEndSequenceUpdatePatch never recreates the grade visual after that point even
        // though scorePercentStars itself stays active underneath. Reset on the next song's
        // SongEndSequence.Start() (see SongEndSequenceStartPatch Postfix).
        private static bool endSequenceGradeVisualSuppressed = false;

        [HarmonyPatch(typeof(SongEndSequence), "Update")]
        public static class SongEndSequenceUpdatePatch
        {
            public static void Postfix(SongEndSequence __instance)
            {
                if (Config.ExType)
                {
                    if (__instance.mState == SongEndSequence.State.WaitForScorePercentStars) return;

                    GameObject scoreAndPercent = __instance.scorePercentStars
                        .transform.Find("ScoreAndPercent")?.gameObject;
                    if (scoreAndPercent != null)
                    {
                        TextMeshPro tmp = scoreAndPercent.GetComponent<TextMeshPro>();
                        string formatted = $"{GetFinalJudgementPercentage():0.00}%";
                        if (tmp.text != formatted)
                            tmp.text = formatted;
                    }

                    Transform starDisplay = __instance.scorePercentStars.transform.Find("StarDisplay");
                    if (starDisplay != null)
                    {
                        // endSequenceGradeVisualSuppressed is latched by SongEndSequenceSetStatePatch
                        // the moment newState becomes ResultsScreen — the real state-machine signal
                        // that the score/stars/fullCombo panel is done, straight from native.
                        if (!endSequenceGradeVisualSuppressed)
                        {
                            HideEndSequenceNativeStars(starDisplay);

                            if (endSequenceGradeVisualObject == null)
                            {
                                Grade grade = GetGrade(GetFinalJudgementPercentage(), currentRunFailed);
                                CreateOrUpdateEndSequenceGradeVisual(starDisplay, grade);
                            }
                        }
                        else
                        {
                            ClearEndSequenceGradeVisual();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Hides exactly stars/star_pips/star_meters under ScorePercentStars/StarDisplay — named
        /// children only, not a recursive sweep, same reasoning as HideNativeStarArrays
        /// (SongListHighScoreUI.cs): a blind sweep risks catching wrapper containers native assumes
        /// stay active. "flares" is deliberately left untouched.
        /// </summary>
        private static void HideEndSequenceNativeStars(Transform starDisplay)
        {
            Transform stars = starDisplay.Find("stars");
            if (stars != null) stars.gameObject.SetActive(false);

            Transform starPips = starDisplay.Find("star_pips");
            if (starPips != null) starPips.gameObject.SetActive(false);

            Transform starMeters = starDisplay.Find("star_meters");
            if (starMeters != null) starMeters.gameObject.SetActive(false);
        }

        /// <summary>
        /// Fires once, exactly when the song actually ends (before the end sequence
        /// animation/UI plays). Used to persist raw run data for completed (non-failed) runs.
        /// </summary>
        [HarmonyPatch(typeof(SongEnd), "OnSongOver", new Type[] { typeof(bool) })]
        public static class SongEndOnSongOverPatch
        {
            public static void Postfix(SongEnd __instance, bool failed)
            {
                currentRunFailed = failed;

                // Debug "Chain Sustain Test Mode": the chart was modified at load, so the run is
                // never saved or uploaded (see ChainSustain.cs).
                if (ChainSustain.TestModeActive)
                {
                    DebugLog.Log("[ChainSustain] Test mode: run not saved or uploaded.");
                    return;
                }

                // The game's hidden debug options (Options > Debug, unlocked this session): autoplay
                // or forceNoHighScoreRecords was on, so the run is never saved or uploaded.
                if (GlobalOptions.GameDebugTaintsRun())
                {
                    MelonLogger.Log("[Options] Game debug options (autoplay / no high score records) on: run not saved or uploaded.");
                    return;
                }

                if (!failed || Config.SaveFailedRunData)
                {
                    SaveRunData(failed);
                }

                SubmitRun(failed);
            }
        }

        /// <summary>
        /// When enabled, redirects a failed song into the normal results/stats screen
        /// (GameplayStats) instead of the vanilla FailedScreen. GameplayStatsUpdateDisplayPatch
        /// already handles both Config.ExType on (EX breakdown) and off (vanilla Audica stats).
        /// </summary>
        [HarmonyPatch(typeof(FailedScreen), "OnEnable")]
        private static class FailedScreenOnEnablePatch
        {
            private static bool Prefix(FailedScreen __instance)
            {
                if (KataConfig.I.practiceMode) return true;
                if (launchedOutsideSongFlow) return true;
                if (!Config.ShowStatsOnFail) return true;

                SongEnd.I.ShowResults();
                AudioDriver.I.Pause();

                return true;
            }
        }

        /// <summary>
        /// Replaces the Main page's ReleaseNotes text with the current AudicaEX.org connection status and
        /// skips the original method entirely, so it never shows the "loading..." placeholder or fetches/
        /// overwrites our text with the real patch notes - regardless of when OnEnable first fires
        /// (including on initial game boot, before ReleaseNotesPanel.Setup() gets a chance to run via
        /// MenuState.SetState). The actual status text (checked/updated on every call, since this fires on
        /// every main-menu visit) is owned by AudicaExStatus.cs.
        /// </summary>
        [HarmonyPatch(typeof(ReleaseNotes), "OnEnable")]
        private static class ReleaseNotesOnEnablePatch
        {
            private static bool Prefix(ReleaseNotes __instance)
            {
                if (__instance.text != null)
                {
                    Localizer localizer = __instance.text.gameObject.GetComponent<Localizer>();
                    if (localizer != null)
                        GameObject.Destroy(localizer);

                    AudicaExStatus.Refresh(__instance.text);
                }

                return false;
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Song downloader hooks
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Catches gun color changes made from the Colors options page so they can be sent to the
        /// server (ApiContract.md Section 14). ColorPref is also used for the color preset slots, so
        /// only the two live gun color prefs are reacted to. The "not during a song" rule (other mods
        /// temporarily recolor the guns mid-song) and the debounce live in UserSettingsSync.
        /// </summary>
        [HarmonyPatch(typeof(PlayerPreferences.ColorPref), "Set", new Type[] { typeof(Color) })]
        private static class ColorPrefSetPatch
        {
            private static void Postfix(PlayerPreferences.ColorPref __instance)
            {
                PlayerPreferences prefs = PlayerPreferences.I;
                if (prefs == null || __instance == null) return;

                PlayerPreferences.ColorPref left = prefs.GunColorLeft;
                PlayerPreferences.ColorPref right = prefs.GunColorRight;

                bool isGunColor =
                    (left != null && left.Pointer == __instance.Pointer) ||
                    (right != null && right.Pointer == __instance.Pointer);
                if (!isGunColor) return;

                UserSettingsSync.OnGunColorsChanged();
            }
        }

        /// <summary>
        /// Injects the "Download Songs" button onto the Settings page.
        /// Counts buttons added to the Main settings page; once the 9th
        /// button appears we know the page is fully built and we add ours.
        /// </summary>
        [HarmonyPatch(typeof(OptionsMenu), "AddButton", new Type[] {
            typeof(int),
            typeof(string),
            typeof(OptionsMenuButton.SelectedActionDelegate),
            typeof(OptionsMenuButton.IsCheckedDelegate),
            typeof(string),
            typeof(OptionsMenuButton)
        })]
        private static class OptionsMenuAddButtonPatch
        {
            private static void Postfix(OptionsMenu __instance, int col, string label,
                OptionsMenuButton.SelectedActionDelegate onSelected,
                OptionsMenuButton.IsCheckedDelegate isChecked)
            {
                if (__instance.mPage == OptionsMenu.Page.Main)
                {
                    settingsButtonCount++;
                    if (settingsButtonCount == 9)
                    {
                        SongSearchScreen.SetMenu(__instance);
                    }
                }

                // The game's own Settings menu: counts its Main buttons to find General (GlobalOptions).
                try
                {
                    GlobalOptions.OnAddButtonPostfix(__instance);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[Options] Settings menu AddButton Postfix failed: " + e);
                }
            }
        }

        /// <summary>
        /// The game's own Settings menu: the first header added on Main after its 9th button is
        /// General, where the ExScoring category buttons are moved to (GlobalOptions).
        /// </summary>
        [HarmonyPatch(typeof(OptionsMenu), "AddHeader", new Type[] { typeof(int), typeof(string) })]
        private static class OptionsMenuAddHeaderPatch
        {
            private static void Postfix(OptionsMenu __instance, GameObject __result)
            {
                try
                {
                    GlobalOptions.OnAddHeaderPostfix(__instance, __result);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[Options] Settings menu AddHeader Postfix failed: " + e);
                }
            }
        }

        /// <summary>
        /// Resets state when navigating between settings pages.
        /// Postfix routes to the correct panel based on current state.
        /// </summary>
        [HarmonyPatch(typeof(OptionsMenu), "ShowPage", new Type[] { typeof(OptionsMenu.Page) })]
        private static class OptionsMenuShowPagePatch
        {
            private static bool Prefix(OptionsMenu __instance, OptionsMenu.Page page)
            {
                shouldShowKeyboard = false;
                settingsButtonCount = 0;

                bool ourMenu = (OptionsMenuClone.Menu != null && __instance.Pointer == OptionsMenuClone.Menu.Pointer)
                               || OnlinePlayScreen.IsScreenMenu(__instance);
                if (ourMenu && !OptionsMenuClone.allowShowPage)
                {
                    DebugLog.Log($"[ShowPage CLONE] BLOCKED page={page}");
                    return false;
                }

                // The game's own Settings menu: a native page replacing an ExScoring category page.
                try
                {
                    GlobalOptions.OnShowPagePrefix(__instance, page);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[Options] Settings menu ShowPage Prefix failed: " + e);
                }

                return true;
            }

            private static void Postfix(OptionsMenu __instance, OptionsMenu.Page page)
            {
                // The game's own Settings menu: ExScoring category buttons at the bottom of Main.
                try
                {
                    GlobalOptions.OnShowPagePostfix(__instance, page);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[Options] Settings menu ShowPage Postfix failed: " + e);
                }
            }
        }

        /// <summary>
        /// The Settings menu's Back (OptionsMenu.BackOut). On an ExScoring category page it returns
        /// to the Settings menu's Main page, like the native sub-pages, and the native BackOut is skipped.
        /// </summary>
        [HarmonyPatch(typeof(OptionsMenu), "BackOut", new Type[0])]
        private static class OptionsMenuBackOutPatch
        {
            private static bool Prefix(OptionsMenu __instance)
            {
                try
                {
                    if (GlobalOptions.OnSettingsBackOut(__instance)) return false;
                }
                catch (Exception e)
                {
                    DebugLog.Log("[Options] Settings menu BackOut Prefix failed: " + e);
                }
                return true;
            }
        }

        /// <summary>
        /// Prevents the keyboard from hiding while the download search field is active.
        /// </summary>
        [HarmonyPatch(typeof(KeyboardEntry), "Hide", new Type[0])]
        private static class KeyboardEntryHidePatch
        {
            private static bool Prefix(KeyboardEntry __instance)
            {
                if (shouldShowKeyboard)
                    return false;
                return true;
            }
        }

        /// <summary>
        /// Routes keyboard input to the appropriate search field.
        /// If a song search is in progress, input goes to SongSearch.
        /// Otherwise input goes to the download search.
        /// </summary>
        // ── Keyboard caps (Shift key) ────────────────────────────────────────

        private static bool fallbackCaps; // used if the game's mCaps / ToggleCaps can't be reached

        private static bool IsCapsKey(KeyCode keyCode, string label)
        {
            if (keyCode == KeyCode.LeftShift || keyCode == KeyCode.RightShift || keyCode == KeyCode.CapsLock)
                return true;
            if (string.IsNullOrEmpty(label)) return false;
            string l = label.Trim().ToLowerInvariant();
            return l == "shift" || l == "caps" || l == "caps lock" || l == "capslock";
        }

        private static void ToggleKeyboardCaps(KeyboardEntry kb)
        {
            try
            {
                kb.ToggleCaps();
                DebugLog.Log($"[Keyboard] Caps {(kb.mCaps ? "on" : "off")}");
                return;
            }
            catch (Exception e)
            {
                DebugLog.Log("[Keyboard] ToggleCaps failed, using the mod's own caps: " + e.Message);
            }
            fallbackCaps = !fallbackCaps;
        }

        private static bool KeyboardCapsOn(KeyboardEntry kb)
        {
            try { return kb.mCaps; }
            catch { return fallbackCaps; }
        }

        [HarmonyPatch(typeof(KeyboardEntry), "OnKey", new Type[] { typeof(KeyCode), typeof(string) })]
        private static class KeyboardEntryOnKeyPatch
        {
            private static bool Prefix(KeyboardEntry __instance, KeyCode keyCode, string label)
            {
                if (shouldShowKeyboard)
                {
                    // Shift: the native OnKey is skipped below, so toggle caps ourselves. The
                    // game's ToggleCaps also relabels the keys, so the keyboard shows the case.
                    if (IsCapsKey(keyCode, label))
                    {
                        ToggleKeyboardCaps(__instance);
                        return false;
                    }

                    // Keys report their lowercase label; apply caps to typed characters only.
                    // Shift is one-shot: it turns off again after one typed character (space,
                    // backspace, done and clear leave it armed).
                    string lower = label != null ? label.ToLowerInvariant() : "";
                    if (lower == "done" || lower == "clear")
                    {
                        label = lower;
                    }
                    else if (!string.IsNullOrEmpty(label) && KeyboardCapsOn(__instance))
                    {
                        label = label.ToUpperInvariant();
                        ToggleKeyboardCaps(__instance);
                    }

                    if (SongSearch.searchInProgress)
                    {
                        switch (label)
                        {
                            case "done":
                                SearchKeyboard.Hide();
                                SongSearch.RunSearch(SongSearch.query);
                                SongSearch.UpdateLiveText();
                                break;
                            case "clear":
                                SongSearch.query = "";
                                SongSearch.UpdateLiveText();
                                break;
                            default:
                                SongSearch.query += label;
                                SongSearch.UpdateLiveText();
                                break;
                        }
                    }
                    else if (PlaylistNav.Creating)
                    {
                        switch (label)
                        {
                            case "done": PlaylistNav.FinishCreate(); break;
                            case "clear": PlaylistNav.SetCreateName(""); break;
                            default: PlaylistNav.AppendCreateName(label); break;
                        }
                    }
                    else if (OnlinePlayMenu.EnteringCode)
                    {
                        switch (label)
                        {
                            case "done": OnlinePlayMenu.FinishCodeEntry(); break;
                            case "clear": OnlinePlayMenu.ClearCode(); break;
                            default: OnlinePlayMenu.AppendCode(label); break;
                        }
                    }
                    else if (FolderEditMode.Typing)
                    {
                        switch (label)
                        {
                            case "done": FolderEditMode.FinishTyping(); break;
                            case "clear": FolderEditMode.ClearTyped(); break;
                            default: FolderEditMode.AppendTyped(label); break;
                        }
                    }
                    else if (TwitchOptions.EnteringChannel)
                    {
                        switch (label)
                        {
                            case "done": TwitchOptions.FinishChannelEntry(); break;
                            case "clear": TwitchOptions.ClearChannel(); break;
                            default: TwitchOptions.AppendChannel(label); break;
                        }
                    }
                    else
                    {
                        return true;
                    }

                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// Handles backspace for search, playlist create, and download search fields.
        /// </summary>
        [HarmonyPatch(typeof(KeyboardEntry), "OnBackspace", new Type[0])]
        private static class KeyboardEntryOnBackspacePatch
        {
            private static bool Prefix(KeyboardEntry __instance)
            {
                if (shouldShowKeyboard)
                {
                    if (SongSearch.searchInProgress)
                    {
                        if (string.IsNullOrEmpty(SongSearch.query))
                            return false;
                        SongSearch.query = SongSearch.query.Substring(0, SongSearch.query.Length - 1);
                        SongSearch.UpdateLiveText();
                    }
                    else if (PlaylistNav.Creating)
                    {
                        PlaylistNav.BackspaceCreateName();
                    }
                    else if (OnlinePlayMenu.EnteringCode)
                    {
                        OnlinePlayMenu.BackspaceCode();
                    }
                    else if (FolderEditMode.Typing)
                    {
                        FolderEditMode.BackspaceTyped();
                    }
                    else if (TwitchOptions.EnteringChannel)
                    {
                        TwitchOptions.BackspaceChannel();
                    }
                    else
                    {
                        return true;
                    }
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// Handles underscore/space key for search, playlist create, and download search fields.
        /// </summary>
        [HarmonyPatch(typeof(KeyboardEntry), "OnUnderscore", new Type[0])]
        private static class KeyboardEntryOnUnderscorePatch
        {
            private static bool Prefix(KeyboardEntry __instance)
            {
                if (shouldShowKeyboard)
                {
                    if (SongSearch.searchInProgress)
                    {
                        SongSearch.query += " ";
                        SongSearch.UpdateLiveText();
                    }
                    else if (PlaylistNav.Creating)
                    {
                        PlaylistNav.AppendCreateName(" ");
                    }
                    else if (OnlinePlayMenu.EnteringCode)
                    {
                        // Lobby codes have no spaces.
                    }
                    else if (FolderEditMode.Typing)
                    {
                        FolderEditMode.AppendTyped(" ");
                    }
                    else if (TwitchOptions.EnteringChannel)
                    {
                        TwitchOptions.AppendChannel("_");   // Twitch names have underscores, never spaces
                    }
                    else
                    {
                        return true;
                    }
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// Initializes the song download tracker, filter panel, playlists, and triggers initial API search
        /// once the game startup logo is done.
        /// </summary>
        [HarmonyPatch(typeof(StartupLogo), "SetState", new Type[] { typeof(StartupLogo.State) })]
        private static class StartupLogoSetStatePatch
        {
            private static void Postfix(StartupLogo __instance, ref StartupLogo.State state)
            {
                if (state == StartupLogo.State.Done)
                {
                    PlaylistManager.OnApplicationStart();
                    MaudicaCatalog.Initialize(); // load the maudica cache + check for new uploads
                    FavoritesStore.Load();
                    SongDownloadTracker.StartSongListUpdate();
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Filter / song search hooks
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Removes deleted songs and hands the full song set to the folder system to organize.
        /// </summary>
        [HarmonyPatch(typeof(SongSelect), "GetSongIDs", new Type[] { typeof(bool) })]
        private static class SongSelectGetSongIDsPatch
        {
            private static void Postfix(SongSelect __instance, ref bool extras, ref Il2CppSystem.Collections.Generic.List<string> __result)
            {
                if (CampaignFolders.IsCampaignSongSelect(__instance)) return; // the native campaign page's list
                if (deletedSongs.Count > 0)
                {
                    foreach (var deletedSong in deletedSongs)
                    {
                        __result.Remove(deletedSong);
                    }
                }

                // Inject ALL songs so the folder system has every song available to organize,
                // regardless of the built-in Main/Extras filter.
                FolderRowManager.InjectAllSongs(__result);

                RandomSong.UpdateAvailableSongs(__result, extras);
                DebugLog.Log($"[RandomSong] UpdateAvailableSongs called: extras={extras}, count={__result.Count}");
            }
        }

        /// <summary>
        /// All eight SetSort_* buttons funnel through ChangeSort. After the game records its
        /// sListSort, tell the folder system which view to build. (The mod's own sorts — Artist,
        /// Mapper, Date Added, EX Rank — have their own buttons and don't go through here.)
        /// </summary>
        [HarmonyPatch(typeof(SongSelect), "ChangeSort", new Type[] { typeof(SongSelect.Sort) })]
        private static class SongSelectChangeSortPatch
        {
            private static void Postfix(SongSelect.Sort newSort)
            {
                SongListDiag.Event($"SongSelect.ChangeSort({newSort})");
                FolderRowManager.SetSort(newSort);
            }
        }

        /// <summary>
        /// Sets up the song-list notification and folder defaults when the song select page loads.
        /// </summary>
        [HarmonyPatch(typeof(SongSelect), "OnEnable", new Type[0])]
        private static class SongSelectOnEnablePatch
        {
            private static void Postfix(SongSelect __instance)
            {
                if (CampaignFolders.IsCampaignSongSelect(__instance)) return; // the native campaign page's list
                SongListDiag.Event($"SongSelect.OnEnable: {SongListDiag.Obj(__instance)}, filter={__instance.GetListFilter()}, " +
                                   $"folders={SongFolderManager.availableFolders?.Count ?? -1}, vlistActive={VirtualSongList.IsActive}");
                SongListNotification.Setup();
                PlaylistManager.PopulatePlaylistsSongNames();
                MelonCoroutines.Start(UpdateLastSongCount());

                // Default to the Main filter (where the folder system works) instead of All
                if (__instance.GetListFilter() == SongSelect.Filter.All &&
                    SongFolderManager.availableFolders != null && SongFolderManager.availableFolders.Count > 0)
                {
                    var slc = GameObject.FindObjectOfType<SongListControls>();
                    if (slc != null)
                    {
                        SongListDiag.Event("SongSelect.OnEnable: switching filter All -> Main");
                        slc.FilterMain();
                    }
                }

                // Custom sort buttons (Artist / Mapper / Date Added / EX Rank) and the Starting Sort.
                FolderRowManager.OnSongSelectEnabled(__instance);
            }
        }

        /// <summary>
        /// Redirects "All" filter to "Main" filter to avoid the dual main+extras
        /// code path that creates section headers. Our folder system organizes
        /// ALL songs regardless of the built-in filter, so Main mode is sufficient.
        /// </summary>
        [HarmonyPatch(typeof(SongListControls), "FilterAll", new Type[0])]
        private static class SongListControlsFilterAllPatch
        {
            private static bool Prefix(SongListControls __instance)
            {
                // Redirect to FilterMain so ShowSongList takes the single-phase path
                __instance.FilterMain();
                return false; // skip original FilterAll
            }
        }

        /// <summary>
        /// Creates the search and refresh buttons when entering the song page.
        /// </summary>
        [HarmonyPatch(typeof(MenuState), "SetState", new Type[] { typeof(MenuState.State) })]
        private static class MenuStateSetStateFilterPatch
        {
            private static void Postfix(MenuState __instance, ref MenuState.State state)
            {
                if (state == MenuState.State.SongPage)
                {
                    SongSearchField.CreateField();
                    SongRequestQueueToggle.Create();
                    RefreshButton.CreateRefreshButton();
                    RandomSongButton.CreateRandomSongButton();
                    PlaylistEndlessManager.ResetIndex();
                }
                else
                {
                    // Leaving the song list entirely — the leaderboard stats panel (and whatever
                    // run it was showing) no longer has a song list behind it to belong to.
                    ResetLeaderboardSelection();
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Playlist endless mode hooks
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Handles endless mode song transitions when score screen is shown.
        /// Triggers fade out and allows score display.
        /// </summary>
        [HarmonyPatch(typeof(SongEndSequence), "SetState", new Type[] { typeof(SongEndSequence.State) })]
        private static class SongEndSequenceSetStatePatch
        {
            private static bool Prefix(SongEndSequence __instance, ref SongEndSequence.State newState)
            {
                if (Config.ExType && newState == SongEndSequence.State.ResultsScreen)
                {
                    // This is the actual state-machine transition marking the score/stars/fullCombo
                    // panel as done, straight from native — more reliable than inferring it from
                    // scorePercentStars.activeSelf (which apparently stays true underneath the stats
                    // screen). Latches endSequenceGradeVisualSuppressed so
                    // SongEndSequenceUpdatePatch stops recreating the visual from here on, reset
                    // again on the next song's SongEndSequence.Start().
                    ClearEndSequenceGradeVisual();
                    endSequenceGradeVisualSuppressed = true;
                }

                if (PlaylistManager.state == PlaylistManager.PlaylistState.Endless)
                {
                    if (PlaylistConfig.ShowScores)
                    {
                        if (newState == SongEndSequence.State.WaitForScorePercentStars)
                        {
                            PlaylistEndlessManager.FadeOut();
                            return true;
                        }
                    }
                }
                return true;
            }
        }

        /// <summary>
        /// Skips the score screen in endless mode when ShowScores is disabled.
        /// Zeroes out delays and hides UI elements, then jumps to SequenceComplete.
        /// </summary>
        [HarmonyPatch(typeof(SongEndSequence), "Start", new Type[0])]
        private static class SongEndSequenceStartPatch
        {
            private static bool Prefix(SongEndSequence __instance)
            {
                if (PlaylistManager.state == PlaylistManager.PlaylistState.Endless)
                {
                    if (!PlaylistConfig.ShowScores)
                    {
                        PlaylistEndlessManager.FadeOut();
                        __instance.startDelay = 0f;
                        __instance.waitDelay = 0f;
                        __instance.endDelay = 0f;
                        __instance.levelComplete.SetActive(false);
                        __instance.newHighScore.SetActive(false);
                        __instance.scorePercentStars.SetActive(false);
                        __instance.fullCombo.SetActive(false);
                        __instance.SetState(SongEndSequence.State.SequenceComplete);
                        return false;
                    }
                }
                return true;
            }

            private static void Postfix(SongEndSequence __instance)
            {
                ClearEndSequenceGradeVisual();
                endSequenceGradeVisualSuppressed = false;
            }
        }

        /// <summary>
        /// Handles endless mode results page skip and creates buttons on in-game screens.
        /// </summary>
        [HarmonyPatch(typeof(InGameUI), "SetState", new Type[] { typeof(InGameUI.State), typeof(bool) })]
        private static class InGameUISetStatePatch
        {
            // Set when online play refused a pause, so the Postfix (which Harmony still runs)
            // doesn't count a pause or add pause-page buttons for a page that never opened.
            private static bool pauseBlocked;

            private static bool Prefix(InGameUI __instance, InGameUI.State state, bool instant)
            {
                pauseBlocked = state == InGameUI.State.PausePage && MpGameplay.ShouldBlockPausePage();
                if (pauseBlocked) return false;

                if (PlaylistManager.state == PlaylistManager.PlaylistState.Endless)
                {
                    if (state == InGameUI.State.ResultsPage)
                    {
                        PlaylistEndlessManager.NextSong();
                        return false;
                    }
                }
                return true;
            }

            private static void Postfix(InGameUI __instance, InGameUI.State state, bool instant)
            {
                if (pauseBlocked)
                {
                    pauseBlocked = false;
                    return;
                }

                // The online match pause menu: nothing is paused, so no pause is counted, and the
                // page shows only Resume and the song-list button (MatchPauseMenu hides the rest).
                if (state == InGameUI.State.PausePage && MatchPauseMenu.IsOpening)
                    return;

                if (state == InGameUI.State.FailedPage)
                {
                    CreateDeleteButton(ButtonUtils.ButtonLocation.Failed);
                    CreateFavoriteButton(ButtonUtils.ButtonLocation.Failed);
                    PlaylistEndlessSkipButton.CreateSkipButton(ButtonUtils.ButtonLocation.Failed);
                }
                else if (state == InGameUI.State.PausePage)
                {
                    CreateDeleteButton(ButtonUtils.ButtonLocation.Pause);
                    CreateFavoriteButton(ButtonUtils.ButtonLocation.Pause);
                    PlaylistEndlessSkipButton.CreateSkipButton(ButtonUtils.ButtonLocation.Pause);
                    pauseCount++;
                }
                else if (state == InGameUI.State.EndGameContinuePage)
                {
                    CreateDeleteButton(ButtonUtils.ButtonLocation.EndGame);
                    CreateFavoriteButton(ButtonUtils.ButtonLocation.EndGame);
                }
                else if (state == InGameUI.State.PracticeModeOverPage)
                {
                    CreateDeleteButton(ButtonUtils.ButtonLocation.PracticeModeOver);
                    CreateFavoriteButton(ButtonUtils.ButtonLocation.PracticeModeOver);
                }
            }
        }

        [HarmonyPatch(typeof(InGameUI), "Update")]
        public static class InGameUIUpdatePatch
        {
            public static void Postfix(InGameUI __instance)
            {
                if (__instance.GetState() != InGameUI.State.ChangeDifficultyPausePage) return;

                GameObject root = GameObject.Find("InGameUI");
                if (root == null) return;

                Transform communityMaps = root.transform.Find("ShellPage_ChangeDifficultyPause/page/ShellPanel_Center/CommunityMaps");
                if (communityMaps != null && communityMaps.gameObject.activeSelf)
                    communityMaps.gameObject.SetActive(false);
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Song download tracker post-process hooks
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// After ShowSongList starts building, let FolderRowManager inject folder rows
        /// once the async build is complete.
        /// </summary>
        [HarmonyPatch(typeof(SongSelect), "ShowSongList", new Type[0])]
        private static class SongSelectShowSongListPatch
        {
            private static void Postfix(SongSelect __instance)
            {
                if (CampaignFolders.IsCampaignSongSelect(__instance)) return; // the native campaign page's list
                SongListDiag.Event("ShowSongList postfix -> FolderRowManager.Rebuild");
                FolderRowManager.Rebuild(__instance);
            }
        }

        // ──────────────────────────────────────────────────────────────────
        //  DISABLED: targeted SongList.SongListLoaded, which does not exist in
        //  Audica 1.0.2.1. The real member is the callback object
        //  SongList.OnSongListLoaded (.On(Action) / .mDone), not a method, so
        //  HarmonyLib 2.x threw "Undefined target method" and aborted PatchAll
        //  for the entire ExScoring assembly, silently breaking every patch.
        //
        //  Disabled to let PatchAll complete. Most of this body is already
        //  covered by SongSelectOnEnablePatch (PopulatePlaylistsSongNames +
        //  FilterMain on page entry). TODO (Option B follow-up): re-home the
        //  two unique calls below onto SongList.OnSongListLoaded.On(...):
        //      SongFolderManager.Rebuild(mainSongDirectory);
        //      PlaylistManager.EnableBackButton();
        //
        // [HarmonyPatch(typeof(SongList), "SongListLoaded", new Type[0])]
        // private static class SongListSongListLoadedPatch
        // {
        //     private static void Postfix()
        //     {
        //         SongFolderManager.Rebuild(mainSongDirectory);
        //         PlaylistManager.PopulatePlaylistsSongNames();
        //         PlaylistManager.EnableBackButton();
        //
        //         if (SongFolderManager.availableFolders != null && SongFolderManager.availableFolders.Count > 0)
        //         {
        //             var slc = UnityEngine.GameObject.FindObjectOfType<SongListControls>();
        //             if (slc != null)
        //                 slc.FilterMain();
        //         }
        //     }
        // }

        /*
        [HarmonyPatch(typeof(StartupLoader), "SetState", new Type[] { typeof(StartupLoader.State) })]
        public static class StartupLoaderSetStatePatch
        {
            public static bool Prefix(StartupLoader __instance, ref StartupLoader.State newState)
            {
                if (newState == StartupLoader.State.HMXLogo)
                {
                    DebugLog.Log("Skipping HMXLogo state, redirecting to Complete");
                    newState = StartupLoader.State.Complete;
                }
                return true;
            }
        }
        */

        [HarmonyPatch(typeof(StartupLogo), "OnEnable", new Type[0])]
        private static class StartupLogoOnEnablePatch
        {
            private static void Postfix(StartupLogo __instance)
            {
                __instance.displayTime = 0.2f;
                __instance.fadeInTime = 0.2f;
                __instance.fadeOutTime = 0.2f;
                DebugLog.Log("Shortened StartupLogo timings (moderate)");
            }
        }

        // Chain line colour, line-style chain arrows and node-style chain arrows no longer patch
        // Target.UpdateChainLineAnim / Target.Update here: see TargetUpdateHooks.cs (patched on
        // demand) and ChainArrow.ApplySpawnColor / UpdateLineArrow / UpdateNodeArrow.

        [HarmonyPatch(typeof(Target), "OnCreated", new Type[] { typeof(Target.TargetBehavior), typeof(Target.TargetHandType) })]
        public static class TargetOnCreatedHandCachePatch
        {
            public static void Postfix(Target __instance, Target.TargetBehavior behavior, Target.TargetHandType handType)
            {
                ChainArrow.CacheHandType(__instance, handType);
            }
        }

        // Node style chain arrow: records every target by cue index (so a node can find the next
        // node's target) and sets chain nodes up for reshaping. See ChainArrow "Node style".
        [HarmonyPatch(typeof(Target), "InitFromSpawner", new Type[] { typeof(TargetSpawner.SpawnInfo), typeof(SongCues.Cue) })]
        public static class TargetInitFromSpawnerNodeArrowPatch
        {
            public static void Postfix(Target __instance, SongCues.Cue cue)
            {
                try
                {
                    ChainArrow.RegisterNodeTarget(__instance, cue);
                }
                catch (Exception e)
                {
                    DebugLog.Log("[ChainArrow] RegisterNodeTarget failed: " + e);
                }
            }
        }

        [HarmonyPatch(typeof(Target), "OnDestroy", new Type[0])]
        public static class TargetOnDestroyHandCachePatch
        {
            public static void Prefix(Target __instance)
            {
                ChainArrow.ClearCache(__instance);
            }
        }

        [HarmonyPatch(typeof(SongInfoPanel), "Update")]
        public static class SongInfoPanelHistoryScrollFixPatch
        {
            // Tracks the last-seen active-child-count of the history list per SongInfoPanel instance
            // (keyed by native pointer), so we only re-queue a size update when the list actually changes.
            private static readonly Dictionary<IntPtr, int> lastActiveCount = new Dictionary<IntPtr, int>();

            public static void Postfix(SongInfoPanel __instance)
            {
                KataScrollRect scrollRect = __instance.historyScroll;
                if (scrollRect == null) return;

                Transform content = scrollRect.content;
                if (content == null) return;

                int activeCount = 0;
                for (int i = 0; i < content.childCount; i++)
                {
                    if (content.GetChild(i).gameObject.activeSelf) activeCount++;
                }

                IntPtr key = __instance.Pointer;
                int lastCount;
                if (!lastActiveCount.TryGetValue(key, out lastCount) || lastCount != activeCount)
                {
                    lastActiveCount[key] = activeCount;
                    scrollRect.QueueUpdateSize();
                    DebugLog.Log($"[SongInfoPanel] History list active count changed to {activeCount}; queued scroll size update.");
                }
            }
        }
    }
}