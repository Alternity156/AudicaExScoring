using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MelonLoader;
using UnityEngine;

[assembly: MelonOptionalDependencies("AuthorableModifiers")]

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        private static object watchCoroutine;

        public static MenuState.State menuState;
        public static bool gameHasLoaded = false;
        public static bool authorableInstalled = false;
        public static bool modSettingsInstalled = false;
        public static bool songRequestInstalled = false;
        public static bool suppressShellPageAnimations = false;
        public static bool songPageSetupQueued = false;

        /// <summary>
        /// True when MenuState.Launched was entered without going through our SongPage/LaunchPage
        /// flow (e.g. Audica's built-in AV/gun calibration test, launched straight from Options).
        /// Set the moment that abnormal transition is detected (SettingsPage -> Launching) and
        /// consumed exactly once, the next time SetupSongPageWhenReady runs — see Hooks.cs.
        /// Real song launches always go SongPage -> Launching, so this can never be true for them.
        /// </summary>
        public static bool launchedOutsideSongFlow = false;
        public static string selectedSong;
        public static SongList.SongData selectedSongData;

        // HashSet: checked (Contains) for every scored cue; a List made that a scan of every cue so far.
        public static HashSet<int> processedCuesIndexes = new HashSet<int>();
        public static List<ExCue> exCues = new List<ExCue>();

        /// <summary>
        /// Whether ExType gameplay should currently show the "purple" peak visual state.
        /// True on hit/song start, false on miss. Independent of the real ScoreKeeper multiplier.
        /// </summary>
        public static bool exTypePurple = true;
        public static List<UnprocessedTargetHitPos> unprocessedTargetHitPoses = new List<UnprocessedTargetHitPos>();
        public static bool runSaved = false;
        public static bool currentRunFailed = false;
        public static int pauseCount = 0;

        /// <summary>
        /// GUID generated once per run (see Utils.ResetExScore), used as the leaderboard
        /// API's clientRunId so a retried submission can be recognized as the same run.
        /// </summary>
        public static string currentRunId = "";

        private static Dictionary<int, List<(float aimScore, Vector3 intersectionPoint)>> pendingAimResults = new Dictionary<int, List<(float, Vector3)>>();

        public static bool nextPopupIsScore = false;
        public static string nextPopupText = "";

        public static float maxPossibleExScore;
        public static float exScore = 0;
        public static float judgementScore = 0;
        public static float currentMaxPossibleExScore;
        public static float currentMaxPossibleJudgementScore;

        public static Dictionary<string, KataConfig.Difficulty> difficultyButtonMap = new Dictionary<string, KataConfig.Difficulty>();
        public static GameObject difficultyIndicatorSource;
        /// <summary>Native SelectedIndicator purple (ForceShield 1 / ButtonSelect _Color). Applied to every
        /// cloned indicator so none can end up white or pick up a stray tint from the source.</summary>
        public static readonly Color IndicatorPurple = new Color(0.5701f, 0f, 1f, 1f);
        public static bool difficultyUISetup = false;
        public static bool songListUISetup = false;
        public static bool launchPanelUISetup = false;
        public static bool isAutoSelecting = false;

        public static string laurelStart = "laurel_start";
        public static string laurelEnd = "laurel_end";

        // ── Song downloading fields ──
        public static bool shouldShowKeyboard = false;
        public static string downloadsDirectory;
        public static string mainSongDirectory;
        // Older versions of maps replaced by an update (DeleteButton.cs, BackUpOtherVersions).
        // Next to Downloads, so the game never loads them.
        public static string songBackupDirectory;

        // ── Song deletion fields ──
        public static string deletedDownloadsListPath;
        // Song IDs deleted this session (DeleteButton.cs): the lobby won't auto-download them.
        public static List<string> deletedSongs = new List<string>();
        // Full paths of deleted song files that couldn't be deleted yet: retried on quit, then
        // on the next launch (deletedDownloadsListPath).
        public static List<string> deletedSongPaths = new List<string>();

        public static class BuildInfo
        {
            public const string Name = "ExScoring";  // Name of the Mod.  (MUST BE SET)
            public const string Author = "Alternity"; // Author of the Mod.  (Set as null if none)
            public const string Company = null; // Company that made the Mod.  (Set as null if none)
            public const string Version = "0.1.0"; // Version of the Mod.  (MUST BE SET)
            public const string DownloadLink = null; // Download Link for the Mod.  (Set as null if none)
        }

        public override void OnApplicationStart()
        {
            Config.RegisterConfig();
            // Custom arenas (ex Arena Loader): load the .arena files and pick the launch arena as
            // early as possible. Before CustomCampaigns.Init, which installs reward arenas and reloads.
            Arenas.Init();
            PlaylistConfig.RegisterConfig();
            MpGameplay.Init();
            ChainSustain.Init();
            OnlinePlayMenu.Init();
            LobbySongList.Init();
            MpSongChangeSound.Init();

            // Authorable Modifiers are built in (Options > Authorable Modifiers, off by default).
            // The standalone AuthorableModifiers.dll, if still installed, is switched off.
            Authorable.AuthorableModifiers.Init();
            if (MelonHandler.Mods.Any(it => it.Assembly.GetName().Name == "AuthorableModifiers"))
            {
                authorableInstalled = true;
                DebugLog.Log("AuthorableModifiers detected");
                Authorable.AuthorableModifiersBlocker.Apply();
            }

            // Check if ModSettings is installed
            if (MelonHandler.Mods.Any(it => it.Assembly.GetName().Name == "ModSettings"))
            {
                modSettingsInstalled = true;
                DebugLog.Log("ModSettings detected");
                ModSettingsBlocker.Apply();
            }

            // Twitch chat: fixes the in-game chat dropping messages (TwitchChatter ring-buffer bug) and,
            // when TwitchConnectorMod is installed, repairs its read loop and shows its messages in the
            // in-game chat. Early, so the connector is patched before it starts its IRC threads.
            TwitchChatFix.Init();

            // Check if SongRequest (Silzoid's optional mod) is installed.
            // When present: enable the Song Requests folder + relocated controls (later phases),
            // and suppress SongRequest's own song-list UI now.
            if (SongRequestIntegration.IsPresent)
            {
                songRequestInstalled = true;
                DebugLog.Log("SongRequest detected — request folder integration enabled");
                SongRequestBlocker.Apply();
                SongRequestInterceptor.Apply();
                SongRequestHistoryHook.Apply();
            }

            // Set up download directories
            mainSongDirectory = Path.Combine(Application.streamingAssetsPath, "HmxAudioAssets", "songs");
            downloadsDirectory = Application.dataPath.Replace("Audica_Data", "Downloads");
            songBackupDirectory = Application.dataPath.Replace("Audica_Data", "SongBackups");
            deletedDownloadsListPath = Path.Combine(downloadsDirectory, "ExScoring_DeletedFiles");
            CheckFolderDirectories();

            // Custom campaigns (old CustomCampaign files): read them, put reward arenas and guns in
            // place, and copy earned reward songs to Downloads before they're moved in below.
            CustomCampaigns.Init();

            // Clean up any songs marked for deletion from previous session
            CleanMarkedForDeletion();

            // Move any previously downloaded songs into the main songs folder
            // so the game picks them up naturally on this launch
            MoveDownloadedSongs();

            // Edit Custom Folders changes not applied yet (the game closed without its quit pass,
            // or a file was in use then). Before the song folders are registered and scanned, so
            // nothing is open and every song is found where it now lives.
            FolderOpsJournal.ApplyPending(mainSongDirectory, downloadsDirectory, songBackupDirectory, FolderOpsJournal.WhenLaunch);

            // Fallback: also register Downloads as a song source directory
            // in case any files couldn't be moved (e.g. locked files)
            RegisterDownloadsDirectory();

            RegisterSongSubfolders();
        }

        private void CheckFolderDirectories()
        {
            if (!Directory.Exists(mainSongDirectory))
            {
                Directory.CreateDirectory(mainSongDirectory);
            }
            if (!Directory.Exists(downloadsDirectory))
            {
                Directory.CreateDirectory(downloadsDirectory);
            }
        }

        /// <summary>
        /// Moves all .audica files from the Downloads folder into the main songs
        /// folder. This ensures the game loads them on startup without needing
        /// a custom song source directory. If a file already exists in the
        /// destination it is deleted from Downloads to avoid duplicates.
        ///
        /// A file of that name (any case) with different contents is another version of the map
        /// only when the real names match exactly and so do the title and artist (RealFileName);
        /// then the one in the songs folder goes to SongBackups. Otherwise it's another song:
        /// the download moves in as "name~N.audica" with its real name stored inside, and the
        /// song already there is left alone.
        /// </summary>
        private static void MoveDownloadedSongs()
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(downloadsDirectory, "*.audica", SearchOption.TopDirectoryOnly);
            }
            catch (Exception e)
            {
                DebugLog.Log($"[WARNING] Could not read Downloads folder: {e.Message}");
                return;
            }

            if (files.Length == 0) return;

            DebugLog.Log($"Moving {files.Length} downloaded song(s) to songs folder...");

            foreach (string filePath in files)
            {
                string fileName = Path.GetFileName(filePath);
                string destination = Path.Combine(mainSongDirectory, fileName);

                try
                {
                    if (File.Exists(destination) && FilesIdentical(filePath, destination))
                    {
                        // Already in songs folder — just clean up the download copy
                        File.Delete(filePath);
                        DebugLog.Log($"  Deleted duplicate: {fileName}");
                    }
                    else if (File.Exists(destination) && !IsSameMapAs(filePath, destination))
                    {
                        // Same file name (or only differing in case), but another song.
                        MoveInUnderFreeName(filePath);
                    }
                    else if (File.Exists(destination))
                    {
                        // Same name, different contents: another version of the map. The download
                        // is the newer one (a Maudica update keeps the file name), so the one in the
                        // songs folder goes to SongBackups. This used to delete the download.
                        if (MoveToBackup(destination, null))
                        {
                            File.Move(filePath, destination);
                            DebugLog.Log($"  Moved: {fileName} (older version backed up)");
                        }
                        else
                        {
                            DebugLog.Log($"  Kept {fileName} in Downloads: the older version in the songs folder couldn't be moved");
                        }
                    }
                    else
                    {
                        File.Move(filePath, destination);
                        DebugLog.Log($"  Moved: {fileName}");
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log($"[WARNING] Could not move {fileName}: {e.Message}");
                    // File stays in Downloads — the fallback directory registration
                    // will ensure it still gets loaded
                }
            }
        }

        /// <summary>
        /// True when the download is a version of the map in the songs folder: the same real
        /// name (case included) and the same title and artist (unknown counts as the same).
        /// </summary>
        private static bool IsSameMapAs(string download, string installedPath)
        {
            string installed = ActualPath(installedPath);
            if (!string.Equals(RealFileName.RealNameOf(download), RealFileName.RealNameOf(installed), StringComparison.Ordinal))
                return false;
            return RealFileName.SameMap(RealFileName.MetaOfFile(download), RealFileName.MetaOfFile(installed));
        }

        /// <summary>The path with the file name as it is on disk (File.Exists ignores case), or the path itself.</summary>
        private static string ActualPath(string path)
        {
            try
            {
                string dir = Path.GetDirectoryName(path);
                string name = Path.GetFileName(path);
                foreach (string f in Directory.GetFiles(dir, "*.audica", SearchOption.TopDirectoryOnly))
                    if (string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase)) return f;
            }
            catch { }
            return path;
        }

        /// <summary>
        /// Moves a download whose name is taken by another song into the songs folder as
        /// "realName~N.audica", with its real name stored inside (RealFileName), so it keeps its ID.
        /// The download is only removed once the copy is written; if it can't be, the copy is
        /// removed instead and the download stays (Downloads is loaded too).
        /// </summary>
        private static void MoveInUnderFreeName(string filePath)
        {
            string fileName = Path.GetFileName(filePath);
            string realName = RealFileName.RealNameOf(filePath);
            string diskName = RealFileName.ChooseDiskName(realName);
            if (diskName == null)
            {
                DebugLog.Log($"  Kept {fileName} in Downloads: another song uses that name and no free name was found");
                return;
            }

            string target = Path.Combine(mainSongDirectory, diskName);
            RealFileName.WriteTaggedCopy(filePath, target, realName);
            try
            {
                File.Delete(filePath);
            }
            catch (Exception e)
            {
                try { File.Delete(target); } catch { }
                DebugLog.Log($"  Kept {fileName} in Downloads ({e.Message}): another song uses that name in the songs folder");
                return;
            }
            DebugLog.Log($"  Moved: {fileName} as {diskName} (another song uses that name; it still loads as {realName})");
        }

        /// <summary>
        /// Registers the Downloads folder as an additional song source directory
        /// so any .audica files that couldn't be moved are still loaded by the game.
        /// </summary>
        private static void RegisterDownloadsDirectory()
        {
            try
            {
                SongList.AddSongSearchDir(Application.dataPath, downloadsDirectory);
                DebugLog.Log("Registered Downloads as additional song source directory");
            }
            catch (Exception e)
            {
                DebugLog.Log($"[WARNING] Could not register Downloads directory: {e.Message}");
            }
        }

        /// <summary>
        /// Registers every immediate subdirectory of the main songs folder as an
        /// additional song source directory so the game loads .audica files placed
        /// inside those subfolders on startup.
        /// </summary>
        private static void RegisterSongSubfolders()
        {
            if (!Directory.Exists(mainSongDirectory)) return;

            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(mainSongDirectory, "*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception e)
            {
                DebugLog.Log($"[WARNING] Could not enumerate song subfolders: {e.Message}");
                return;
            }

            foreach (string subdir in subdirs)
            {
                try
                {
                    SongList.AddSongSearchDir(Application.streamingAssetsPath, subdir);
                    DebugLog.Log($"Registered song subfolder: {Path.GetFileName(subdir)}");
                }
                catch (Exception e)
                {
                    DebugLog.Log($"[WARNING] Could not register subfolder {Path.GetFileName(subdir)}: {e.Message}");
                }
            }
        }

        // ── Song count notification ──

        /// <summary>
        /// Shows the result of the launch-time maudica check (MaudicaCatalog) on the song page panel:
        /// how many maps were uploaded since the catalog was last updated. Started on every song-page
        /// visit; waits for the check if it's still running, and shows the same message all session.
        /// </summary>
        public static IEnumerator UpdateLastSongCount()
        {
            MaudicaCatalog.Initialize();
            while (!MaudicaCatalog.LaunchCheckDone) yield return null;

            if (SongListNotification.notificationPanel == null) yield break;

            string text;
            if (MaudicaCatalog.LaunchCheckFailed)
            {
                text = MaudicaCatalog.IsReady
                    ? "Couldn't check Maudica for new songs"
                    : "Couldn't reach Maudica";
            }
            else if (MaudicaCatalog.LaunchWasFirstSync)
            {
                text = $"Maudica song list downloaded ({MaudicaCatalog.Count} songs)";
            }
            else
            {
                int n = MaudicaCatalog.LaunchNewMaps;
                if (n <= 0) text = "There are no new songs available";
                else if (n == 1) text = "There is 1 new song available";
                else text = $"There are {n} new songs available";
            }

            SongListNotification.SetText(text);
        }

        public override void OnApplicationQuit()
        {
            MpSession.Shutdown();
            CleanDeletedSongs();

            // Edit Custom Folders: best effort. A file the game still has open stops it, and
            // whatever is left is applied on the next launch.
            FolderOpsJournal.ApplyPending(mainSongDirectory, downloadsDirectory, songBackupDirectory, FolderOpsJournal.WhenQuit);
        }

        /// <summary>
        /// Writes deletedSongPaths to deletedDownloadsListPath right away (DeleteButton.cs), so a
        /// crash doesn't lose the files still to delete: CleanMarkedForDeletion picks them up on
        /// the next launch. Removes the list when nothing is left.
        /// </summary>
        internal static void SavePendingDeletes()
        {
            try
            {
                List<string> pending = deletedSongPaths.Where(p => !string.IsNullOrEmpty(p) && File.Exists(p)).ToList();
                if (pending.Count == 0)
                {
                    if (File.Exists(deletedDownloadsListPath)) File.Delete(deletedDownloadsListPath);
                    return;
                }
                File.WriteAllText(deletedDownloadsListPath, MelonLoader.TinyJSON.JSON.Dump(pending));
            }
            catch (Exception e)
            {
                DebugLog.Log($"[WARNING] Could not write deletion list: {e.Message}");
            }
        }

        /// <summary>
        /// On quit: retries the deleted song files that couldn't be deleted during the session
        /// (DeleteButton.cs). Any still failing are written to deletedDownloadsListPath (full
        /// paths) for CleanMarkedForDeletion on the next launch.
        /// </summary>
        private static void CleanDeletedSongs()
        {
            List<string> stillPending = new List<string>();
            foreach (var songPath in deletedSongPaths)
            {
                if (!File.Exists(songPath)) continue;
                try
                {
                    File.Delete(songPath);
                    DebugLog.Log($"[DeleteSong] Deleted file on quit: {songPath}");
                }
                catch
                {
                    stillPending.Add(songPath);
                }
            }

            if (stillPending.Count == 0)
            {
                // The list is now also written during the session (SavePendingDeletes).
                try { if (File.Exists(deletedDownloadsListPath)) File.Delete(deletedDownloadsListPath); }
                catch { }
                return;
            }
            try
            {
                string text = MelonLoader.TinyJSON.JSON.Dump(stillPending);
                File.WriteAllText(deletedDownloadsListPath, text);
            }
            catch (Exception e)
            {
                DebugLog.Log($"[WARNING] Could not write deletion list: {e.Message}");
            }
        }

        /// <summary>
        /// On launch, before the song list loads: deletes the files left over from the last
        /// session's deletes. Entries are full paths; older lists held bare file names, which are
        /// looked up in Downloads, then the songs folder.
        /// </summary>
        private static void CleanMarkedForDeletion()
        {
            if (!File.Exists(deletedDownloadsListPath)) return;

            try
            {
                string text = File.ReadAllText(deletedDownloadsListPath);
                List<string> deleted = MelonLoader.TinyJSON.JSON.Load(text).Make<List<string>>();

                foreach (string entry in deleted)
                {
                    if (string.IsNullOrEmpty(entry)) continue;
                    try
                    {
                        string path = null;
                        if (Path.IsPathRooted(entry))
                        {
                            path = entry;
                        }
                        else
                        {
                            string inDownloads = Path.Combine(downloadsDirectory, entry);
                            string inSongs = Path.Combine(mainSongDirectory, entry);
                            path = File.Exists(inDownloads) ? inDownloads : inSongs;
                        }

                        if (File.Exists(path))
                        {
                            File.Delete(path);
                            DebugLog.Log($"[DeleteSong] Deleted leftover file from last session: {path}");
                        }
                    }
                    catch
                    {
                        DebugLog.Log($"[WARNING] Unable to delete {entry}");
                    }
                }
                File.Delete(deletedDownloadsListPath);
            }
            catch (Exception e)
            {
                DebugLog.Log($"[WARNING] Could not process deletion list: {e.Message}");
            }
        }

        public override void OnModSettingsApplied()
        {
            Config.OnModSettingsApplied();
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            Arenas.OnSceneWasLoaded(buildIndex, sceneName); // custom arena shaders, lights, bloom
            GraphicsOptions.OnSceneWasLoaded(); // re-apply Options > Graphics to the new scene
        }

        public static void StartWatching()
        {
            if (watchCoroutine == null)
                watchCoroutine = MelonCoroutines.Start(WatchPrefs());
        }

        public static void StopWatching()
        {
            if (watchCoroutine != null)
            {
                MelonCoroutines.Stop(watchCoroutine);
                watchCoroutine = null;
            }
        }

        private static IEnumerator WatchPrefs()
        {
            while (true)
            {
                yield return new WaitForSeconds(0.1f);

                bool audicaType = MelonPrefs.GetBool(Config.Category, nameof(Config.AudicaType));
                bool exType = MelonPrefs.GetBool(Config.Category, nameof(Config.ExType));

                if (audicaType && exType)
                {
                    if (!Config.AudicaType)
                        MelonPrefs.SetBool(Config.Category, nameof(Config.ExType), false);
                    else
                        MelonPrefs.SetBool(Config.Category, nameof(Config.AudicaType), false);
                }
                else if (!audicaType && !exType)
                {
                    if (Config.AudicaType)
                        MelonPrefs.SetBool(Config.Category, nameof(Config.ExType), true);
                    else
                        MelonPrefs.SetBool(Config.Category, nameof(Config.AudicaType), true);
                }

                bool audicaCalc = MelonPrefs.GetBool(Config.Category, nameof(Config.AudicaCalculation));
                bool linearCalc = MelonPrefs.GetBool(Config.Category, nameof(Config.LinearCalculation));

                if (audicaCalc && linearCalc)
                {
                    if (!Config.AudicaCalculation)
                        MelonPrefs.SetBool(Config.Category, nameof(Config.LinearCalculation), false);
                    else
                        MelonPrefs.SetBool(Config.Category, nameof(Config.AudicaCalculation), false);
                }
                else if (!audicaCalc && !linearCalc)
                {
                    if (Config.AudicaCalculation)
                        MelonPrefs.SetBool(Config.Category, nameof(Config.LinearCalculation), true);
                    else
                        MelonPrefs.SetBool(Config.Category, nameof(Config.AudicaCalculation), true);
                }

                Config.AudicaType = audicaType;
                Config.ExType = exType;
                Config.AudicaCalculation = audicaCalc;
                Config.LinearCalculation = linearCalc;
            }
        }

        public override void OnUpdate()
        {
            if (Input.GetKeyDown(KeyCode.P))
            {
                Time.timeScale = Time.timeScale == 0f ? 1f : 0f;
            }

            if (Input.GetKeyDown(KeyCode.F5))
            {
                ReloadSongList();
            }

            if (Input.GetKeyDown(KeyCode.F6))
                SongRequestIntegration.LogSnapshot();

            // Song list diagnostics report (state + recent song list events), always logged.
            if (Input.GetKeyDown(KeyCode.F8))
                SongListDiag.Dump();

            // A request left the list (played / removed / cleared, possibly from chat) — refresh the song
            // list so Song Requests and Song Request History update in place. No-op off the song list.
            if (SongRequestHistoryStore.ConsumeDirty())
                FolderRowManager.RefreshList();

            TwitchChatFix.Tick(); // the streamer's own lines sent through TwitchConnectorMod, into the in-game chat
            TwitchEmotes.Tick(); // emote downloads, chat lines waiting on them, animated emotes
            TwitchOptions.Tick(); // Options > Twitch: channel typing, connection status
            TrippyMenu.Tick();
            TickGradeVisualAnimation();
            MpSession.Tick();
            MpPresence.Tick();
            MpSeatPicker.Tick(); // after MpPresence: the same seats, and the local platform it found
            AvatarPreview.Tick();
            MpGameplay.Tick();
            LobbyPanel.Tick();
            Replays.Tick();
            SpectatorWindow.Tick();
            SpectatorSong.Tick();
            SpectatorTargets.Tick();
            SpectatorSounds.Tick();
            LobbyLaunchButton.Tick();
            LobbySongList.Tick();
            OnlinePlayButton.Tick();
            FolderRowManager.TickSortLabels();
            FolderEditMode.Update(); // keeps the launch page hidden behind the Edit Custom Folders panel
            ScoreOverlay.Tick(); // desktop score overlay fade, texts and shot fade-outs
            Arenas.Tick(); // switches to the last custom arena once the menu is up after launch
            Authorable.AuthorableModifiers.Tick(); // runs the song's Authorable Modifiers that are due
            LineChain.Tick(); // line chains: the line, its progress and the sustain beam that follows it

            // Safety net: never let the search keyboard stay up during a song, even if it was
            // reopened mid-launch or the launch skipped MenuState.SetState.
            if ((menuState == MenuState.State.Launching || menuState == MenuState.State.Launched)
                && SearchKeyboard.IsVisible)
                SearchKeyboard.ForceClose();
        }

        public override void OnLateUpdate()
        {
            RigJumpWatcher.LateTick(); // first: undo a shove of OVRPlayerController before anything reads the rig
            SpectatorCamera.LateTick(); // Camera Override (Follow / Auto / Static grab): after the native SpectatorCam.Update, even when it threw
            TargetHitWatcher.LateTick(); // this frame's target hits (no Target.OnHit patch), before MpPresence flushes spectator events
            MpPresence.LateTick();
            MpSeatPicker.LateTick(); // this frame's shots, after every Gun.Update drew its beam
            SpectatorDiorama.LateTick(); // after MpPresence: the diorama's line widths and cameras
            VirtualSongList.Sync();
            SongListDiag.Tick(); // song list watchdog (song page only, once a second)
            ScrollIndicator.Tick();
            EnforceLaunchPanelBlank();
            SyncDisplayingDifficulty();
            CommunityMapUploadButton.Tick(); // after the difficulty buttons are hidden for a map
            MarathonSetup.Enforce();
        }

        /// <summary>
        /// Reloads the song list after songs were added to songs or downloads directories.
        /// Should be called while the user is in the main menu.
        /// </summary>
        public static void ReloadSongList(bool fullReload = true)
        {
            DebugLog.Log("Reloading songlist");
            SongListDiag.Event($"ReloadSongList(fullReload={fullReload})");
            SongDownloader.needRefresh = false;

            if (fullReload)
            {
                SongList.sFirstTime = true;
                SongList.OnSongListLoaded.mDone = false;
                SongList.SongSourceDirs = new Il2CppSystem.Collections.Generic.List<SongList.SongSourceDir>();
                SongList.AddSongSearchDir(Application.dataPath, downloadsDirectory);
                RegisterSongSubfolders();
                SongList.I.StartAssembleSongList();
            }
            else
            {
                List<SongList.SongSourceDir> sourceDirs = new List<SongList.SongSourceDir>();
                sourceDirs.Add(new SongList.SongSourceDir(Application.streamingAssetsPath, mainSongDirectory));
                sourceDirs.Add(new SongList.SongSourceDir(Application.dataPath, downloadsDirectory));
                // Add subfolders
                if (Directory.Exists(mainSongDirectory))
                {
                    foreach (string subdir in Directory.GetDirectories(mainSongDirectory, "*", SearchOption.TopDirectoryOnly))
                        sourceDirs.Add(new SongList.SongSourceDir(Application.streamingAssetsPath, subdir));
                }
                for (int i = 0; i < sourceDirs.Count; i++)
                {
                    SongList.SongSourceDir sourceDir = sourceDirs[i];
                    string[] files = Directory.GetFiles(sourceDir.dir, "*.audica");
                    for (int j = 0; j < files.Length; j++)
                    {
                        string file = files[j].Replace('\\', '/');
                        if (!SongDownloadTracker.songFilenames.Contains(Path.GetFileName(file)) &&
                            !SongDownloader.downloadedFileNames.Contains(Path.GetFileName(file)))
                        {
                            SongList.I.ProcessSingleSong(sourceDir, file, new Il2CppSystem.Collections.Generic.HashSet<string>());
                        }
                    }
                }
            }

            SongDownloader.downloadedFileNames.Clear();
            SongDownloadTracker.StartSongListUpdate(fullReload);

            KataConfig.I.CreateDebugText("Reloading Songs", new Vector3(0f, -1f, 5f), 5f, null, false, 0.2f);
        }
    }
}