using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Harmony;
using MelonLoader;
using UnityEngine;
using static ExScoringMod.ExScoring;

namespace ExScoringMod
{
    /// <summary>
    /// Connects online play (MpSession, ApiContract.md Section 19) to the game itself:
    ///  - location: the menu the player is in and the song they're browsing (setLocation);
    ///  - song status for the lobby's selected song, with an automatic Maudica download when it's
    ///    missing (setSongStatus); for a community map (v2.60) the parent song first, then the map
    ///    file from the AudicaEX server, reported as one download, "have" only with both;
    ///  - the scoring mode when the player switches EX/classic (setScoringMode);
    ///  - match launch: on matchPrepare a participant's song is launched the way marathon does it,
    ///    paused the moment playback starts, "loaded" is sent, and playback resumes at matchStart's
    ///    startAt on the server clock (19.5);
    ///  - live scores (scoreUpdate), no failing at zero health (AllowFailure refused), finished / quitSong;
    ///  - a run that reached zero health is played to the end, then ended as failed (SongEnd.OnSongOver);
    ///  - the match's end screen (Results, or Failed for a run that hit zero health) counts as out
    ///    of the song: location "ResultsPage" instead of "InSong", so the server relays poses again
    ///    and MpPresence resumes there instead of waiting until the player leaves the song.
    ///
    /// Main thread only. Init() from OnApplicationStart, Tick() from OnUpdate after MpSession.Tick().
    /// </summary>
    public static class MpGameplay
    {
        private const float LaunchPageTimeoutSeconds = 8f;
        // Max wait for the game's own select of the match song before Play (retried a few times).
        private const float MatchSelectTimeoutSeconds = 6f;
        private const float MatchSelectRetrySeconds = 1.5f;
        // Grace for the song page's own auto-select after navigating there, before we select.
        private const float MatchSelectGraceSeconds = 1f;
        // A match launch normally goes Launching -> Launched in ~2 s. Stuck this long = it never will.
        private const long StuckLaunchTimeoutMs = 20000;
        // After a match's Play: how long a fall back to the song list (something cancelling the
        // launch) is watched for, and retried once.
        private const float LaunchFallbackWatchSeconds = 3f;
        private const float MaudicaSearchTimeoutSeconds = 20f;
        private const long ScoreSampleIntervalMs = 100;
        private const long SongStatusRecheckIntervalMs = 1000;

        private static readonly KataConfig.Difficulty[] AllDifficulties =
        {
            KataConfig.Difficulty.Easy, KataConfig.Difficulty.Normal, KataConfig.Difficulty.Hard, KataConfig.Difficulty.Expert
        };

        private static bool initialized;

        // ── Location ──
        private const string ResultsLocation = "ResultsPage";
        private static string currentLocation;
        // On a match's end screen (still menuState Launched). Cleared on any MenuState change.
        private static bool onResultsScreen;

        /// <summary>
        /// True while on a match's end screen in a lobby: the player still counts as in the song
        /// scene (menuState Launched) but no longer as "InSong" for the server or MpPresence.
        /// </summary>
        public static bool OnResultsScreen => onResultsScreen;

        // ── Song status ──
        private static string statusSongId;                 // song the cached availability below is for
        private static string[] statusAvailableDifficulties; // null = not installed (or not checked yet)
        private static string downloadingSongId;
        private static readonly HashSet<string> failedDownloadSongIds = new HashSet<string>();
        private static long nextStatusCheckMs;

        // ── Community map song status (v2.60) ──
        // Share of the "downloading" progress used by the parent song when the lobby's song is a map
        // (the map file takes the rest), so the two downloads read as one.
        private const float MapParentProgressShare = 0.8f;
        private static string downloadingMapFileId;
        // fileIds whose download failed this session, with why: 404 / SHA-256 mismatch (gone for
        // good) or a network / write failure (the Suggested Songs row can retry it).
        private static readonly Dictionary<string, CommunityMapSync.LobbyDownloadResult> failedMapFileIds =
            new Dictionary<string, CommunityMapSync.LobbyDownloadResult>();

        // ── Match run ──
        private static string launchMatchId;   // match a launch was started for, until playback starts
        private static string runMatchId;      // match the current in-song run belongs to
        private static bool holding;           // paused at the start, waiting for matchStart
        private static bool allowResume;       // set only around our own AudioDriver.Resume call
        private static bool allowPause;        // set only around our own AudioDriver.Pause call (the hold)
        private static long releaseAtLocalMs;  // local unix ms to resume at; 0 = no matchStart yet
        private static bool released;          // playback running for real
        private static bool exitPending;       // leave the song as soon as it's safe (abort/drop during launch)
        private static bool matchFailed;       // health reached zero during the match
        private static bool finishedSent;
        private static long lastScoreSampleMs;
        private static int highestStreak;

        // Song the game's own SongSelectItem.OnSelect last completed for during this song-page
        // visit (null after leaving the song page). LaunchPanel.Play only loads a song the game
        // itself selected: setting SongDataHolder alone leaves Play stuck in Launching.
        private static string nativeSelectedSongId;
        // Local ms a match launch entered Launching; 0 when not in Launching for a match.
        private static long matchLaunchingSinceMs;

        // Match we were dropped from (load timeout): a cancelled launch of it isn't retried.
        private static string droppedMatchId;

        // clientRunId of a run that must not upload (failed during a match).
        private static string suppressUploadRunId;

        public static bool InMatchRun => runMatchId != null;

        /// <summary>True from a match launch until its song starts playing (LobbyLaunchButton lets that Play through).</summary>
        public static bool IsLaunchingMatch => launchMatchId != null;
        public static bool IsHolding => holding;

        public static void Init()
        {
            if (initialized) return;
            initialized = true;

            MpSession.OnConnected += _ => SendCurrentLocation();
            MpSession.OnLobbyState += OnLobbyState;
            MpSession.OnLeftLobby += OnLeftLobby;
            MpSession.OnDisconnected += OnDisconnected;
            MpSession.OnMatchPrepare += OnMatchPrepare;
            MpSession.OnParticipantDropped += OnParticipantDropped;
            MpSession.OnMatchStart += OnMatchStart;
            MpSession.OnMatchAborted += OnMatchAborted;
        }

        public static void Tick()
        {
            long now = MpSession.LocalNowMs;

            if (holding && releaseAtLocalMs > 0 && now >= releaseAtLocalMs)
            {
                Release(now);
            }

            CheckStuckLaunch(now);

            // Last line of defence against a pause path none of the patches catch (e.g. the
            // SteamVR plugin freezing time while its dashboard is open). Applies anywhere in a
            // lobby (menus, results, launch), not only while a match song is playing.
            if (LobbyPauseBlocked && Time.timeScale == 0f)
            {
                Time.timeScale = 1f;
                Log("Time was frozen while in an online lobby: unfrozen.");
            }

            if (InMatchRun && released && !finishedSent)
            {
                TrackHealthAndCombo();
                if (now - lastScoreSampleMs >= ScoreSampleIntervalMs)
                {
                    lastScoreSampleMs = now;
                    SendScoreSample();
                }
            }

            if (MpSession.IsConnected && MpSession.InLobby && now >= nextStatusCheckMs)
            {
                nextStatusCheckMs = now + SongStatusRecheckIntervalMs;
                UpdateSongStatus();
            }
        }

        // ── Hooks called from existing patches ──

        /// <summary>From SetStatePatch.Postfix, before menuState is updated.</summary>
        public static void OnMenuStateChanged(MenuState.State from, MenuState.State to)
        {
            bool wasInSong = from == MenuState.State.Launching || from == MenuState.State.Launched;
            bool nowInSong = to == MenuState.State.Launching || to == MenuState.State.Launched;

            // Any menu change leaves (or starts) a song: the end screen is behind us.
            onResultsScreen = false;
            currentLocation = nowInSong ? "InSong" : to.ToString();
            MpSession.SetLocation(currentLocation);

            // A selection only counts for the song page it was made on (the menu is rebuilt
            // after a song, and leaving the page drops it).
            if (to != MenuState.State.SongPage && to != MenuState.State.LaunchPage)
                nativeSelectedSongId = null;

            if (to == MenuState.State.Launching && launchMatchId != null)
                matchLaunchingSinceMs = MpSession.LocalNowMs;
            else if (to != MenuState.State.Launching)
                matchLaunchingSinceMs = 0;

            if (wasInSong && !nowInSong)
            {
                if (InMatchRun && !finishedSent)
                {
                    Log($"Left the song during match {runMatchId}: quitSong");
                    MpSession.SendQuitSong();
                }
                EndRun();
                launchMatchId = null;
            }
        }

        /// <summary>From PatchSongOnSelect.Postfix: the song the player is looking at.</summary>
        public static void OnSongBrowsed(SongList.SongData song)
        {
            if (song == null) return;
            nativeSelectedSongId = song.songID;
            MpSession.SetLocation(currentLocation ?? menuState.ToString(), song.songID, song.title);
            LobbyLaunchButton.OnSongSelected(song);
        }

        /// <summary>From Config.SetScoringType.</summary>
        public static void OnScoringTypeChanged(bool ex)
        {
            if (MpSession.IsConnected && MpSession.InLobby) MpSession.SetScoringMode(ex);
        }

        /// <summary>From InGameUIRestartPatch.Prefix: no restarting a match song.</summary>
        public static bool ShouldBlockRestart()
        {
            if (!InMatchRun) return false;
            Log("Restart blocked during an online match.");
            return true;
        }

        /// <summary>From ApiClient: true when this run failed during a match and must not upload.</summary>
        public static bool ShouldSuppressUpload(string runId)
        {
            return !string.IsNullOrEmpty(runId) && runId == suppressUploadRunId;
        }

        // ── MpSession events ──

        private static void OnLobbyState(MpLobbyState lobby)
        {
            UpdateSongStatus();
        }

        private static void OnLeftLobby(string reason)
        {
            statusSongId = null;
            statusAvailableDifficulties = null;
            if (holding || launchMatchId != null) ExitMatchSong($"left the lobby ({reason})");
        }

        private static void OnDisconnected(MpDisconnectInfo info)
        {
            // A reconnect gets matchPrepare/matchStart again (19.5.1), so keep holding through it.
            if (!info.willReconnect && (holding || launchMatchId != null)) ExitMatchSong("disconnected");
        }

        private static void OnMatchPrepare(MpMatchPrepare prepare)
        {
            if (!MpSession.IsMatchParticipant)
            {
                Log($"matchPrepare {prepare.matchId}: spectating.");
                return;
            }

            // Catch-up after a reconnect: already launched or holding for this match.
            if (prepare.matchId == runMatchId || prepare.matchId == launchMatchId)
            {
                if (holding)
                {
                    Log($"matchPrepare {prepare.matchId} again (reconnect): re-sending loaded.");
                    MpSession.SendLoaded();
                }
                return;
            }

            MelonCoroutines.Start(LaunchForMatch(prepare, false));
        }

        private static void OnParticipantDropped(MpParticipantDropped dropped)
        {
            if (dropped == null || dropped.userId != MpSession.MyUserId) return;
            droppedMatchId = dropped.matchId;
            if (dropped.matchId != launchMatchId && dropped.matchId != runMatchId) return;

            // Dropped while loading (load timeout): we're a spectator now.
            if (!released) ExitMatchSong($"dropped from the match ({dropped.reason})");
        }

        private static void OnMatchStart(MpMatchStart start)
        {
            if (start == null || start.matchId != runMatchId || released) return;

            releaseAtLocalMs = MpSession.ServerToLocalMs(start.startAt);
            Log($"matchStart: resuming in {(releaseAtLocalMs - MpSession.LocalNowMs) / 1000.0:F2} s " +
                $"(offset {MpSession.ClockOffsetMs} ms, synced={MpSession.ClockSynced}, holding={holding})");
        }

        private static void OnMatchAborted(string matchId)
        {
            if (holding || launchMatchId != null || (InMatchRun && !finishedSent))
            {
                ExitMatchSong("the host aborted the match");
            }
        }

        // ── Song status (19.3 songStatus, 19.4.1 setSongStatus) ──

        private static void UpdateSongStatus()
        {
            MpLobbyState lobby = MpSession.Lobby;
            MpSongRef selected = lobby?.selectedSong;
            if (selected == null || string.IsNullOrEmpty(selected.songId)) return;

            string songId = selected.songId;
            if (songId == downloadingSongId) return; // the download reports its own progress
            if (SpectatorSong.IsDownloading(songId)) return; // the spectator window is fetching it: checked again when it's done

            if (songId != statusSongId)
            {
                statusSongId = songId;
                statusAvailableDifficulties = null;
            }

            if (SongList.I == null || SongList.OnSongListLoaded == null || !SongList.OnSongListLoaded.mDone)
            {
                return; // song list (re)loading: check again shortly
            }

            if (statusAvailableDifficulties == null)
            {
                statusAvailableDifficulties = GetAvailableDifficulties(songId);
            }

            if (statusAvailableDifficulties != null)
            {
                if (selected.IsCommunityMap)
                {
                    UpdateMapStatus(selected);
                    return;
                }
                SendStatus(selected, "have", null, statusAvailableDifficulties);
                return;
            }

            if (failedDownloadSongIds.Contains(songId))
            {
                // Fetching it failed this session (or the map wasn't this song).
                SendStatus(selected, "unavailable", null, new string[0]);
                return;
            }

            // Another version of the map is installed (same file name, different cues): the
            // player has an older (or newer) version than the lobby's. Downloading it updates
            // the map and moves the installed version to SongBackups (SongDownloader.DownloadSong).
            LogOtherVersion(songId);

            // Never for a song the player deleted this session (DeleteButton.cs).
            if (Config.AutoDownloadSongs && !IsDeletedThisSession(songId))
            {
                MelonCoroutines.Start(DownloadForLobby(selected));
                return;
            }

            // Auto-download off (or the song was deleted this session): "missing" when Maudica
            // has it (it can be downloaded by hand from the Suggested Songs folder), "unavailable"
            // when it doesn't.
            MaudicaLookup.State? lookup = MaudicaLookup.Peek(songId, out Song unused);
            if (lookup == null)
            {
                MaudicaLookup.Find(selected, map => { nextStatusCheckMs = 0; });
                SendStatus(selected, "missing", null, new string[0]);
                return;
            }
            SendStatus(selected, lookup == MaudicaLookup.State.NotFound ? "unavailable" : "missing", null, new string[0]);
        }

        /// <summary>
        /// setSongStatus for the selected song, with the map's fileId when it's a community map
        /// (v2.60: the server ignores a map song's status without it).
        /// </summary>
        private static void SendStatus(MpSongRef selected, string status, float? progress, string[] availableDifficulties)
        {
            MpSession.SetSongStatus(selected.songId, status, progress, availableDifficulties, null, selected.MapFileId);
        }

        /// <summary>
        /// The parent song is installed and the lobby's song is one of its community maps: "have"
        /// (Expert only) once a local file has the map's SHA-256, otherwise download it from the
        /// AudicaEX server (with Auto-Download Missing Songs on, whatever the general community
        /// map auto-download is set to) or report "missing" / "unavailable".
        /// </summary>
        private static void UpdateMapStatus(MpSongRef selected)
        {
            string fileId = selected.MapFileId;
            string sha = selected.communityMap.sha256;

            if (string.IsNullOrEmpty(sha))
            {
                // The server always fills it in; without it the file can't be checked.
                SendStatus(selected, "unavailable", null, new string[0]);
                return;
            }

            if (CommunityMapManager.FindBySha(selected.songId, sha) != null)
            {
                SendStatus(selected, "have", null, new[] { KataConfig.Difficulty.Expert.ToString() });
                return;
            }

            if (downloadingMapFileId == fileId) return; // the download reports its own progress

            if (failedMapFileIds.ContainsKey(fileId))
            {
                SendStatus(selected, "unavailable", null, new string[0]);
                return;
            }

            if (!Config.AutoDownloadSongs)
            {
                SendStatus(selected, "missing", null, new string[0]);
                return;
            }

            if (downloadingMapFileId != null) return; // another map is still coming in

            downloadingMapFileId = fileId;
            Log($"Selected community map '{selected.communityMap.mapName}' ({fileId}) for {selected.songId} is missing: downloading it");
            SendStatus(selected, "downloading", MapParentProgressShare, new string[0]);

            MpSongRef song = selected;
            CommunityMapSync.DownloadForLobby(fileId, selected.songId, sha, selected.communityMap.fileName,
                progress =>
                {
                    if (downloadingMapFileId != fileId) return;
                    MpSongRef current = MpSession.Lobby?.selectedSong;
                    if (current == null || current.MapFileId != fileId) return;
                    float total = MapParentProgressShare + (0.99f - MapParentProgressShare) * Mathf.Clamp01(progress);
                    SendStatus(song, "downloading", total, new string[0]);
                },
                result =>
                {
                    if (downloadingMapFileId == fileId) downloadingMapFileId = null;
                    if (result == CommunityMapSync.LobbyDownloadResult.Saved)
                    {
                        failedMapFileIds.Remove(fileId);
                        Log($"Downloaded community map '{song.communityMap.mapName}' ({fileId}).");
                    }
                    else
                    {
                        failedMapFileIds[fileId] = result;
                        Log($"Couldn't get community map {fileId}: {result}.");
                    }
                    nextStatusCheckMs = 0;
                    UpdateSongStatus();
                });
        }

        /// <summary>The community map (fileId) being downloaded for the lobby's selected song, or null.</summary>
        public static string DownloadingMapFileId => downloadingMapFileId;

        /// <summary>True when this map (fileId) couldn't be downloaded this session (404, bad bytes, failure).</summary>
        public static bool MapDownloadFailed(string fileId) => fileId != null && failedMapFileIds.ContainsKey(fileId);

        /// <summary>True when the server doesn't have this map (404) or sent other bytes: it can't be had this session.</summary>
        public static bool MapGone(string fileId)
            => fileId != null && failedMapFileIds.TryGetValue(fileId, out CommunityMapSync.LobbyDownloadResult r) &&
               (r == CommunityMapSync.LobbyDownloadResult.NotFound || r == CommunityMapSync.LobbyDownloadResult.Mismatch);

        /// <summary>The selected song being downloaded by the lobby's auto-download, or null.</summary>
        public static string DownloadingSongId => downloadingSongId;

        private static string lastOtherVersionLogKey;

        /// <summary>Logs once per selected song when another version of it is installed.</summary>
        private static void LogOtherVersion(string songId)
        {
            SongList.SongData other = SongDownloader.FindOtherVersion(songId);
            if (other == null) return;
            string key = songId + "|" + other.songID;
            if (key == lastOtherVersionLogKey) return;
            lastOtherVersionLogKey = key;
            Log($"The lobby's song is {songId}, but {other.songID} is installed (another version of the map): it will be updated when downloaded");
        }

        /// <summary>
        /// From ExScoring.DeleteSong: forget the cached availability so the lobby is told right
        /// away that the song is now missing (it isn't auto-downloaded again this session).
        ///
        /// Every failed download is forgotten too, not just this song's. Deleting a file can be
        /// what fixes another song's download: deleting an old version of the lobby's song
        /// frees its file name, but the failure was recorded under the lobby's (new) song ID,
        /// so clearing only the deleted ID left the lobby's song "unavailable" all session.
        /// </summary>
        public static void OnSongDeleted(string songId)
        {
            if (string.IsNullOrEmpty(songId)) return;
            statusAvailableDifficulties = null;
            if (failedDownloadSongIds.Count > 0)
                Log($"Forgetting {failedDownloadSongIds.Count} failed download(s) after a delete: they'll be tried again");
            failedDownloadSongIds.Clear();
            failedMapFileIds.Clear();
            nextStatusCheckMs = 0;
            Log($"{songId} was deleted: no auto-download for it this session");
        }

        /// <summary>
        /// True while the lobby's selected song is missing and auto-download will fetch (or is
        /// fetching) it: other auto-downloads wait so the selected song goes first.
        /// </summary>
        public static bool SelectedSongDownloadPending
        {
            get
            {
                if (downloadingSongId != null || downloadingMapFileId != null) return true;
                if (!Config.AutoDownloadSongs) return false;
                MpSongRef selected = MpSession.Lobby?.selectedSong;
                if (selected == null || string.IsNullOrEmpty(selected.songId)) return false;
                if (failedDownloadSongIds.Contains(selected.songId)) return false;
                if (SongList.I == null) return false;
                if (SongList.I.GetSong(selected.songId) != null)
                {
                    // Parent installed: still pending while its map file is missing and can be had.
                    if (!selected.IsCommunityMap || failedMapFileIds.ContainsKey(selected.MapFileId)) return false;
                    return CommunityMapManager.FindBySha(selected.songId, selected.communityMap.sha256) == null;
                }
                if (IsDeletedThisSession(selected.songId)) return false;
                return MaudicaLookup.Peek(selected.songId, out Song unused) != MaudicaLookup.State.NotFound;
            }
        }

        /// <summary>The song's difficulties with at least one cue, or null when it isn't installed.</summary>
        private static string[] GetAvailableDifficulties(string songId)
        {
            SongList.SongData data = SongList.I.GetSong(songId);
            if (data == null) return null;

            List<string> available = new List<string>();
            foreach (KataConfig.Difficulty difficulty in AllDifficulties)
            {
                try
                {
                    if (SongHasDifficulty(data, difficulty)) available.Add(difficulty.ToString());
                }
                catch (Exception ex)
                {
                    Log($"Couldn't read {songId} {difficulty}: {ex.Message}");
                }
            }
            return available.ToArray();
        }

        private static IEnumerator DownloadForLobby(MpSongRef selected)
        {
            string songId = selected.songId;
            downloadingSongId = songId;
            SongList.SongData other = SongDownloader.FindOtherVersion(songId);
            Log(other != null
                ? $"Selected song {songId} is missing ({other.songID} is installed, another version): looking it up on Maudica to update it"
                : $"Selected song {songId} is missing: looking it up on Maudica to download it");
            // A community map's parent takes the first part of one progress bar (the map file the rest).
            float share = selected.IsCommunityMap ? MapParentProgressShare : 0.99f;
            SendStatus(selected, "downloading", 0f, new string[0]);

            // audica_id first, then the server's maudicaId, then a title search (MaudicaLookup).
            Song map = null;
            bool searchDone = false;
            MaudicaLookup.Find(selected, found =>
            {
                map = found;
                searchDone = true;
            });

            // MaudicaLookup times each step out itself; this only guards against it never answering.
            float deadline = Time.unscaledTime + MaudicaSearchTimeoutSeconds * 4f;
            while (!searchDone && Time.unscaledTime < deadline) yield return null;

            if (map == null || string.IsNullOrEmpty(map.download_url))
            {
                FinishDownload(songId, false, searchDone ? "Maudica has no such map" : "the Maudica lookup timed out");
                yield break;
            }
            Log($"Downloading {songId} from {map.download_url}");

            bool downloadDone = false;
            bool success = false;
            MelonCoroutines.Start(SongDownloader.DownloadSong(map.song_id, map.download_url,
                (id, ok) =>
                {
                    success = ok;
                    downloadDone = true;
                },
                (id, progress) =>
                {
                    if (downloadingSongId == songId) SendStatus(selected, "downloading", progress * share, new string[0]);
                },
                songId)); // the exact version: an older one with the same file name gets updated

            while (!downloadDone) yield return null;

            FinishDownload(songId, success, success ? null : "the download or import failed, or Maudica doesn't have this version");
        }

        private static void FinishDownload(string songId, bool success, string failure)
        {
            if (downloadingSongId == songId) downloadingSongId = null;
            statusAvailableDifficulties = null;

            if (success && SongList.I != null && SongList.I.GetSong(songId) != null)
            {
                // DownloadSong already flagged the song list for a refresh; the lobby can use it now.
                Log($"Downloaded {songId}.");
            }
            else
            {
                failedDownloadSongIds.Add(songId);
                Log(success
                    ? $"Downloaded the Maudica map, but it didn't add a song with id {songId}."
                    : $"Couldn't download {songId}: {failure}.");
            }

            nextStatusCheckMs = 0;
            UpdateSongStatus();
        }

        // ── Match launch and synced start (19.5) ──

        private static IEnumerator LaunchForMatch(MpMatchPrepare prepare, bool isRetry)
        {
            string matchId = prepare.matchId;
            string songId = prepare.song?.songId;

            string difficultyName = prepare.song?.difficulty;
            if (prepare.participants != null)
            {
                foreach (MpMatchParticipant participant in prepare.participants)
                {
                    if (participant != null && participant.userId == MpSession.MyUserId && !string.IsNullOrEmpty(participant.difficulty))
                    {
                        difficultyName = participant.difficulty;
                    }
                }
            }

            if (!Enum.TryParse(difficultyName, out KataConfig.Difficulty difficulty))
            {
                Log($"matchPrepare {matchId}: unknown difficulty \"{difficultyName}\", not launching.");
                yield break;
            }

            SongList.SongData data = SongList.I != null && songId != null ? SongList.I.GetSong(songId) : null;
            if (data == null)
            {
                Log($"matchPrepare {matchId}: {songId} isn't installed, not launching (the server will make us a spectator).");
                yield break;
            }

            // v2.60: a community map match plays the local file with the lobby's SHA-256, always on
            // Expert. A normal match must not keep a map of the song selected (it would play the map).
            CommunityMapManager.Entry mapEntry = null;
            if (prepare.song.IsCommunityMap)
            {
                mapEntry = CommunityMapManager.FindBySha(songId, prepare.song.communityMap.sha256);
                if (mapEntry == null)
                {
                    Log($"matchPrepare {matchId}: community map {prepare.song.MapFileId} of {songId} isn't installed, not launching (the server will make us a spectator).");
                    yield break;
                }
                difficulty = KataConfig.Difficulty.Expert;
            }

            if (menuState == MenuState.State.Launching || menuState == MenuState.State.Launched)
            {
                Log($"matchPrepare {matchId}: already in a song, not launching.");
                yield break;
            }

            launchMatchId = matchId;
            exitPending = false;
            Log($"matchPrepare {matchId}: launching {songId} on {difficulty}" +
                (mapEntry != null ? $" (community map '{mapEntry.name}')" : ""));

            if (mapEntry == null) CommunityMapManager.Deselect(); // before SelectForLaunch: it restores the old difficulty
            SelectForLaunch(data, difficulty);

            // The song list's Options categories and the Song Settings page deactivate
            // ShellPage_Launch, so FindObjectOfType<LaunchPanel> below can't see it and the
            // launch gives up. Close them first: both restore the launch page.
            if (menuState == MenuState.State.SongPage) CloseMenusForMatch(matchId);

            bool navigated = menuState != MenuState.State.SongPage;
            if (navigated)
            {
                MenuState.I.GoToSongPage();
            }

            LaunchPanel panel = null;
            float deadline = Time.unscaledTime + LaunchPageTimeoutSeconds;
            while (Time.unscaledTime < deadline)
            {
                if (launchMatchId != matchId) yield break; // aborted/dropped meanwhile
                if (menuState == MenuState.State.SongPage)
                {
                    panel = UnityEngine.Object.FindObjectOfType<LaunchPanel>();
                    if (panel != null) break;
                }
                yield return new WaitForSecondsRealtime(0.1f);
            }

            if (panel == null)
            {
                Log($"matchPrepare {matchId}: the song page didn't come up, not launching.");
                if (launchMatchId == matchId) launchMatchId = null;
                yield break;
            }

            // Arriving on the song page can re-run the mod's own selection logic; settle, then
            // make sure the match song and difficulty are what Play will launch.
            yield return new WaitForSecondsRealtime(0.3f);
            if (launchMatchId != matchId) yield break;

            // Play only loads a song the game itself selected (SongSelectItem.OnSelect). Without
            // it the menu hides, the game sits in Launching forever and the player is left in the
            // void: e.g. still on the song list with another song selected, or the match song in
            // a collapsed folder so the song page's auto-select couldn't reach it.
            // A normal match: a map row of this song selected since (the page's own select) is dropped.
            if (mapEntry == null) CommunityMapManager.Deselect();

            if (!AtMatchSelection(songId, mapEntry))
            {
                Log($"matchPrepare {matchId}: the game hasn't selected {songId}{(mapEntry != null ? $" with map '{mapEntry.name}'" : "")} " +
                    $"(last select: {nativeSelectedSongId ?? "none"}{(CommunityMapManager.IsActive ? ", map " + CommunityMapManager.Selected?.name : "")}), selecting it.");

                float selectDeadline = Time.unscaledTime + MatchSelectTimeoutSeconds;
                float nextAttempt = Time.unscaledTime + (navigated ? MatchSelectGraceSeconds : 0f);
                while (!AtMatchSelection(songId, mapEntry) && Time.unscaledTime < selectDeadline)
                {
                    if (launchMatchId != matchId) yield break;
                    if (Time.unscaledTime >= nextAttempt)
                    {
                        nextAttempt = Time.unscaledTime + MatchSelectRetrySeconds;
                        bool started = false;
                        try
                        {
                            started = FolderRowManager.RevealForMatch(songId, mapEntry?.path);
                        }
                        catch (Exception e)
                        {
                            Log($"matchPrepare {matchId}: selecting {songId} failed: {e.Message}");
                        }
                        if (!started) Log($"matchPrepare {matchId}: {songId} isn't in the song list yet, retrying.");
                    }
                    yield return new WaitForSecondsRealtime(0.1f);
                }

                if (launchMatchId != matchId) yield break;
                if (!AtMatchSelection(songId, mapEntry))
                {
                    // Staying on the song list beats the void: the server drops us at its load
                    // timeout and we spectate this one.
                    Log($"matchPrepare {matchId}: couldn't select {songId}, not launching (the server will make us a spectator).");
                    launchMatchId = null;
                    yield break;
                }

                // Let the select's own UI work (launch panel, leaderboard) land before Play.
                yield return new WaitForSecondsRealtime(0.3f);
                if (launchMatchId != matchId) yield break;

                if (menuState != MenuState.State.SongPage)
                {
                    Log($"matchPrepare {matchId}: left the song page while selecting (menuState={menuState}), not launching.");
                    launchMatchId = null;
                    yield break;
                }

                panel = UnityEngine.Object.FindObjectOfType<LaunchPanel>();
                if (panel == null)
                {
                    Log($"matchPrepare {matchId}: no launch panel after selecting, not launching.");
                    launchMatchId = null;
                    yield break;
                }
            }

            // The select can reset the difficulty: put the match's back.
            if (mapEntry == null) CommunityMapManager.Deselect();
            SelectForLaunch(data, difficulty);

            Log($"matchPrepare {matchId}: Play{(isRetry ? " (retry)" : "")}");
            panel.Play();

            if (!isRetry) MelonCoroutines.Start(WatchLaunchFallback(prepare));
        }

        /// <summary>
        /// Safety net after a match's Play: if the game drops back to the song list within a few
        /// seconds (something cancelled the launch, e.g. a song row select during Launching), and the
        /// match is still on for us, select the match song and Play once more. Without it the player
        /// sits on the song list until the server's load timeout makes them a spectator.
        /// </summary>
        private static IEnumerator WatchLaunchFallback(MpMatchPrepare prepare)
        {
            string matchId = prepare.matchId;
            float deadline = Time.unscaledTime + LaunchFallbackWatchSeconds;
            bool reachedLaunching = false;

            while (Time.unscaledTime < deadline)
            {
                yield return null;

                if (menuState == MenuState.State.Launched || runMatchId == matchId) yield break; // loading went through
                if (menuState == MenuState.State.Launching) { reachedLaunching = true; continue; }
                if (!reachedLaunching) continue; // Play's own SetState(Launching) not in yet

                // Back on the menus after Launching: the launch was cancelled.
                if (menuState != MenuState.State.SongPage && menuState != MenuState.State.LaunchPage)
                {
                    Log($"matchPrepare {matchId}: the launch was cancelled (now {menuState}), not retrying from there.");
                    yield break;
                }

                if (MpSession.CurrentMatch == null || MpSession.CurrentMatch.matchId != matchId ||
                    !MpSession.IsMatchParticipant || droppedMatchId == matchId)
                {
                    Log($"matchPrepare {matchId}: the launch was cancelled, but the match is over for us: not retrying.");
                    yield break;
                }

                if (launchMatchId != null && launchMatchId != matchId) yield break; // another launch took over

                Log($"matchPrepare {matchId}: the launch was cancelled (back on {menuState}), retrying once.");

                // Let the menu settle (the select that cancelled it runs its own UI work).
                yield return new WaitForSecondsRealtime(0.3f);
                if (MpSession.CurrentMatch == null || MpSession.CurrentMatch.matchId != matchId) yield break;
                if (menuState == MenuState.State.Launching || menuState == MenuState.State.Launched) yield break;

                MelonCoroutines.Start(LaunchForMatch(prepare, true));
                yield break;
            }
        }

        /// <summary>
        /// Safety net: a match launch that sits in Launching far longer than a load takes will
        /// never reach Launched (and StartPlaying, which the normal cancel path waits for). The
        /// menu is hidden at that point, so put the player back on the song list.
        /// </summary>
        private static void CheckStuckLaunch(long now)
        {
            if (matchLaunchingSinceMs == 0) return;
            if (menuState != MenuState.State.Launching)
            {
                matchLaunchingSinceMs = 0;
                return;
            }
            if (now - matchLaunchingSinceMs < StuckLaunchTimeoutMs) return;

            matchLaunchingSinceMs = 0;
            Log($"Match launch stuck in Launching for {StuckLaunchTimeoutMs / 1000} s " +
                $"(song {SongDataHolder.I?.songData?.songID ?? "NULL"}): returning to the song list.");

            launchMatchId = null;
            exitPending = false;
            EndRun();

            try
            {
                MenuState.I.GoToSongPage();
            }
            catch (Exception e)
            {
                Log("Returning to the song list failed: " + e.Message);
            }

            MelonCoroutines.Start(VerifyStuckLaunchRecovery());
        }

        private static IEnumerator VerifyStuckLaunchRecovery()
        {
            yield return new WaitForSecondsRealtime(2f);
            if (menuState != MenuState.State.Launching) yield break;

            Log("Still in Launching after GoToSongPage: going to the main menu instead.");
            try
            {
                MenuState.I.GoToMainPage();
            }
            catch (Exception e)
            {
                Log("Going to the main menu failed: " + e.Message);
            }
        }

        /// <summary>
        /// Closes the song page's menus that hide the launch page (Song Settings, the song
        /// list's Options level and its category panel) so a match launch can reach LaunchPanel.
        /// </summary>
        private static void CloseMenusForMatch(string matchId)
        {
            try
            {
                if (PerSongOptionsPage.IsActive)
                {
                    Log($"matchPrepare {matchId}: closing the Song Settings page.");
                }
                PerSongOptionsPage.CloseIfOpen();
            }
            catch (Exception e)
            {
                Log($"matchPrepare {matchId}: closing Song Settings failed: {e.Message}");
            }

            try
            {
                if (FolderRowManager.InGlobalOptions)
                {
                    Log($"matchPrepare {matchId}: leaving the Options menu.");
                    FolderRowManager.NavBack(); // GlobalOptions.HidePanel re-activates the launch page
                }
            }
            catch (Exception e)
            {
                Log($"matchPrepare {matchId}: leaving Options failed: {e.Message}");
            }

            try
            {
                if (FolderRowManager.InFolderEdit)
                {
                    Log($"matchPrepare {matchId}: leaving Edit Custom Folders (pending changes are kept).");
                    FolderEditMode.Done(); // restores the launch page
                }
            }
            catch (Exception e)
            {
                Log($"matchPrepare {matchId}: leaving Edit Custom Folders failed: {e.Message}");
            }
        }

        private static void SelectForLaunch(SongList.SongData data, KataConfig.Difficulty difficulty)
        {
            selectedSong = data.songID;
            selectedSongData = data;
            if (SongDataHolder.I != null) SongDataHolder.I.songData = data;
            // The field, not SetDifficulty(), which rebuilds the song list (see EnsureValidDifficultySelected).
            KataConfig.I.mDifficulty = difficulty;
            // The selected community map's chart when one is selected for this song (v2.60).
            maxPossibleExScore = GetMaxPossibleExScore(CommunityMapManager.EffectiveSongID(data.songID), difficulty);
        }

        /// <summary>
        /// True when the game itself has selected the match song, and the community map selection is
        /// the match's: that map's file for a map match (v2.60), no map at all for a normal one.
        /// </summary>
        private static bool AtMatchSelection(string songId, CommunityMapManager.Entry mapEntry)
        {
            if (nativeSelectedSongId != songId) return false;
            if (mapEntry == null) return !CommunityMapManager.IsActive;
            return string.Equals(CommunityMapManager.SelectedPath, mapEntry.path, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>AudioDriver.StartPlaying postfix: hold the match song at its very start.</summary>
        private static void OnStartPlaying()
        {
            if (launchMatchId == null) return;

            string matchId = launchMatchId;
            launchMatchId = null;

            if (exitPending)
            {
                // Aborted or dropped while the song was loading: leave before anything plays.
                BeginRun(matchId);
                PauseForHold();
                holding = true;
                ExitMatchSong("aborted while loading");
                return;
            }

            string playingId = SongDataHolder.I?.songData?.songID;
            string matchSongId = MpSession.CurrentMatch?.song?.songId;
            if (MpSession.CurrentMatch == null || MpSession.CurrentMatch.matchId != matchId || playingId != matchSongId)
            {
                Log($"StartPlaying for {playingId}, but match {matchId} (song {matchSongId}) is no longer current: not holding.");
                return;
            }

            BeginRun(matchId);
            PauseForHold();
            holding = true;
            Log($"Holding {playingId} at its start for match {matchId}: loaded");
            MpSession.SendLoaded();
        }

        private static void PauseForHold()
        {
            allowPause = true;
            try
            {
                AudioDriver.I.Pause();
            }
            finally
            {
                allowPause = false;
            }
        }

        /// <summary>
        /// No pausing at all during a match run, from the hold until "finished": not from the menu
        /// button, the headset coming off, or the game losing focus. The others keep playing, so a
        /// pause could only ever cost the player. The run ends normally or by leaving the lobby.
        /// </summary>
        private static bool PauseBlocked => InMatchRun && !finishedSent;

        /// <summary>
        /// No pausing anywhere while in an online lobby (menus, results screen, launch, match run).
        /// Safe because LobbyLaunchButton.InterceptPlay turns Play into a song suggestion while in a
        /// lobby, so the only songs that can be played there are match runs. The match-run check
        /// stays in so a run in progress keeps its protection if the lobby state drops first.
        /// Not used by the AudioDriver.Pause safety net, which stays match-run only: the game and
        /// the mod pause the audio legitimately outside gameplay (fail/stats screen, transitions).
        /// </summary>
        private static bool LobbyPauseBlocked => MpSession.InLobby || PauseBlocked;

        /// <summary>
        /// MatchPauseMenu may open: a match run (held at its start or playing) that hasn't finished,
        /// in a launched song with no in-game page up.
        /// </summary>
        public static bool CanOpenMatchMenu
        {
            get
            {
                if (!InMatchRun || finishedSent) return false;
                if (menuState != MenuState.State.Launched) return false;
                if (InGameUI.I == null || InGameUI.I.GetState() != InGameUI.State.None) return false;
                if (SongEnd.I != null && SongEnd.I.mSongOver) return false;
                return true;
            }
        }

        /// <summary>
        /// From InGameUISetStatePatch.Prefix: some pause paths (the SteamVR dashboard opening)
        /// set InGameUI's state to PausePage directly instead of going through GoToPausePage.
        /// </summary>
        public static bool ShouldBlockPausePage()
        {
            if (MatchPauseMenu.IsOpening) return false;
            if (!LobbyPauseBlocked) return false;
            Log("Pause page blocked while in an online lobby.");
            return true;
        }

        private static void Release(long now)
        {
            holding = false;
            released = true;
            long lateMs = now - releaseAtLocalMs;

            // Starts on time even with the match pause menu open: that menu never pauses anything.
            allowResume = true;
            try
            {
                AudioDriver.I.Resume();
            }
            finally
            {
                allowResume = false;
            }
            Log($"Match {runMatchId} started ({lateMs} ms after the scheduled time).");
        }

        // ── Run tracking ──

        private static void BeginRun(string matchId)
        {
            runMatchId = matchId;
            released = false;
            releaseAtLocalMs = 0;
            matchFailed = false;
            finishedSent = false;
            highestStreak = 0;
            lastScoreSampleMs = 0;
        }

        private static void EndRun()
        {
            MatchPauseMenu.Reset();
            runMatchId = null;
            holding = false;
            released = false;
            releaseAtLocalMs = 0;
            exitPending = false;
        }

        private static void ExitMatchSong(string reason)
        {
            if (launchMatchId != null && runMatchId == null)
            {
                // Still launching: hold it at StartPlaying and leave from there.
                exitPending = true;
                if (menuState != MenuState.State.Launching && menuState != MenuState.State.Launched)
                {
                    // Play hasn't happened yet: just cancel.
                    launchMatchId = null;
                    exitPending = false;
                }
                Log($"Cancelling the match launch: {reason}");
                return;
            }

            if (!InMatchRun) return;

            Log($"Leaving the match song: {reason}");
            bool wasHolding = holding;
            EndRun();

            if (menuState == MenuState.State.Launched && InGameUI.I != null)
            {
                // Same call as the pause menu's song-list button (and DeleteButton).
                InGameUI.I.ReturnToSongList();
            }
            else
            {
                Log($"Not in a launched song (menuState={menuState}, wasHolding={wasHolding}): nothing to leave.");
            }
        }

        private static void TrackHealthAndCombo()
        {
            ScoreKeeper keeper = ScoreKeeper.I;
            if (keeper == null) return;

            int streak = keeper.GetStreak();
            if (streak > highestStreak) highestStreak = streak;

            if (!matchFailed && keeper.GetHealth() <= 0.0001f)
            {
                matchFailed = true;
                suppressUploadRunId = currentRunId;
                Log($"Health reached zero in match {runMatchId}: failed, playing on (failure refused), this run won't upload.");
            }
        }

        private static void SendScoreSample()
        {
            ScoreKeeper keeper = ScoreKeeper.I;
            if (keeper == null) return;

            float tick = 0f;
            try
            {
                if (AudioDriver.I != null) tick = AudioDriver.I.GetTick(AudioDriver.TickContext.Audio);
            }
            catch
            {
                // Tick is informational only.
            }

            MpSession.SendScoreUpdate(new MpScoreSnapshot
            {
                tick = (long)tick,
                exPercent = SafePercent(currentMaxPossibleJudgementScore > 0f ? GetCurrentMaxPossibleJudgementPercentage() : 0f),
                judgementScore = (long)Math.Round(judgementScore),
                classicScore = keeper.GetScore(),
                combo = keeper.GetStreak(),
                misses = CountMisses(),
                health = Mathf.Clamp01(keeper.GetHealth()),
                failed = matchFailed
            });
        }

        /// <summary>SongEnd.OnSongOver postfix: report the result (19.5 step 6).</summary>
        private static void OnSongOver(bool failed)
        {
            if (!InMatchRun || finishedSent) return;

            ScoreKeeper keeper = ScoreKeeper.I;
            bool runFailed = failed || matchFailed;
            if (runFailed && suppressUploadRunId != currentRunId) suppressUploadRunId = currentRunId;

            int misses = CountMisses();
            int maxCombo = keeper != null ? Math.Max(keeper.GetMaxStreak(), highestStreak) : highestStreak;
            string clientRunId = !runFailed && WillSubmitRun(false) ? currentRunId : null;

            MpFinishedReport report = new MpFinishedReport
            {
                failed = runFailed,
                exPercent = SafePercent(GetFinalJudgementPercentage()),
                judgementScore = (long)Math.Round(judgementScore),
                classicScore = keeper != null ? keeper.GetScore() : 0,
                misses = misses,
                maxCombo = maxCombo,
                fullCombo = !runFailed && misses == 0 && keeper != null && keeper.GetIsFullComboSoFar(),
                clientRunId = clientRunId
            };

            finishedSent = true;
            MpResultsHold.Begin(runMatchId);
            Log($"Song over in match {runMatchId}: failed={report.failed} ex={report.exPercent:F2} classic={report.classicScore} " +
                $"misses={report.misses} maxCombo={report.maxCombo} fc={report.fullCombo} upload={(clientRunId != null ? "yes" : "no")}");
            MpSession.SendFinished(report);
        }

        /// <summary>
        /// Misses on aim behaviors (Standard, Horizontal, Vertical, ChainStart, Hold) and Melee only,
        /// the same rule as RunDataRecalculator.SumJudgementScore and GameplayStatsUI. Chain links
        /// (a missed chain counts once, through its ChainStart) and mines (Dodge) are left out.
        /// </summary>
        private static int CountMisses()
        {
            int misses = 0;
            List<ExCue> cues = exCues;
            for (int i = 0; i < cues.Count; i++)
            {
                ExCue cue = cues[i];
                if (cue == null || !cue.miss) continue;
                switch (cue.behavior)
                {
                    case Target.TargetBehavior.Standard:
                    case Target.TargetBehavior.Horizontal:
                    case Target.TargetBehavior.Vertical:
                    case Target.TargetBehavior.ChainStart:
                    case Target.TargetBehavior.Hold:
                    case ChainSustain.Behavior:
                    case Target.TargetBehavior.Melee:
                        misses++;
                        break;
                }
            }
            return misses;
        }

        private static float SafePercent(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return 0f;
            return Mathf.Clamp(value, 0f, 100f);
        }

        private static void SendCurrentLocation()
        {
            MenuState.State state = menuState;
            bool inSong = state == MenuState.State.Launching || state == MenuState.State.Launched;
            if (inSong && onResultsScreen) currentLocation = ResultsLocation;
            else currentLocation = inSong ? "InSong" : state.ToString();
            MpSession.SetLocation(currentLocation);
        }

        /// <summary>
        /// From InGameUISetStatePatch: the match's end screen opened. Only a match run can reach an
        /// end screen in a lobby (Play is intercepted there), and only after "finished" was sent.
        /// Results is the normal end; Failed is a run that hit zero health, ended as failed at
        /// SongEnd.OnSongOver.
        /// </summary>
        private static void OnInGameUIState(InGameUI.State state)
        {
            bool endScreen = state == InGameUI.State.ResultsPage || state == InGameUI.State.FailedPage;
            if (!endScreen || onResultsScreen) return;
            if (!MpSession.InLobby || !InMatchRun || !finishedSent) return;
            if (menuState != MenuState.State.Launched) return;

            onResultsScreen = true;
            currentLocation = ResultsLocation;
            MpSession.SetLocation(currentLocation);
            Log($"Match end screen ({state}): location {ResultsLocation}, presence resumes.");
        }

        private static void Log(string message)
        {
            DebugLog.Log("[MpGame] " + message);
        }

        // ── Patches ──

        [HarmonyPatch(typeof(AudioDriver), "StartPlaying", new Type[0])]
        private static class AudioDriverStartPlayingPatch
        {
            private static void Postfix()
            {
                try
                {
                    OnStartPlaying();
                }
                catch (Exception ex)
                {
                    MelonLogger.Log($"[MpGame] StartPlaying hook failed: {ex}");
                }
            }
        }

        /// <summary>
        /// The match's end screen opening (Results, or Failed for a run that hit zero health).
        /// Its own patch, next to Hooks.cs's InGameUISetStatePatch; a Postfix still runs when that
        /// one's Prefix skips the page (endless playlists), so OnInGameUIState only reacts in a
        /// match run in a lobby, where that never happens.
        /// </summary>
        [HarmonyPatch(typeof(InGameUI), "SetState", new Type[] { typeof(InGameUI.State), typeof(bool) })]
        private static class InGameUISetStateResultsPatch
        {
            private static void Postfix(InGameUI.State state)
            {
                try
                {
                    OnInGameUIState(state);
                }
                catch (Exception ex)
                {
                    MelonLogger.Log($"[MpGame] InGameUI.SetState hook failed: {ex}");
                }
            }
        }

        /// <summary>Nothing but our own Release may resume a held match song.</summary>
        [HarmonyPatch(typeof(AudioDriver), "Resume", new Type[0])]
        private static class AudioDriverResumePatch
        {
            private static bool Prefix()
            {
                if (holding && !allowResume)
                {
                    Log("Resume blocked: waiting for the match start.");
                    return false;
                }
                return true;
            }
        }

        /// <summary>
        /// Headset off, lost VR/input/app focus, the SteamVR dashboard (IsSystemUIActive) and the
        /// held pause button all go through CheckForPause, which ends in PauseScreen.Pause. Skipped
        /// while in an online lobby; instead MatchPauseMenu reads the held pause button alone and,
        /// during a match run, opens the pause menu without pausing.
        /// </summary>
        [HarmonyPatch(typeof(PauseHandler), "CheckForPause", new Type[0])]
        private static class PauseHandlerCheckForPausePatch
        {
            private static bool Prefix(PauseHandler __instance)
            {
                if (!LobbyPauseBlocked) return true;
                try
                {
                    MatchPauseMenu.CheckHold(__instance);
                }
                catch (Exception ex)
                {
                    MelonLogger.Log($"[MpGame] Match pause menu check failed: {ex}");
                }
                return false;
            }
        }

        /// <summary>Every pause opens the pause page; refused while in an online lobby.</summary>
        [HarmonyPatch(typeof(InGameUI), "GoToPausePage", new Type[] { typeof(bool) })]
        private static class InGameUIGoToPausePagePatch
        {
            private static bool Prefix()
            {
                if (!LobbyPauseBlocked) return true;
                Log("Pause blocked while in an online lobby.");
                return false;
            }
        }

        /// <summary>
        /// The game's own focus handlers (SteamVR dashboard / input focus, application pause):
        /// skipped while in an online lobby so they can't pause anything.
        /// </summary>
        [HarmonyPatch(typeof(KataConfig), "OnSteamVRInputFocus", new Type[] { typeof(bool) })]
        private static class KataConfigOnSteamVRInputFocusPatch
        {
            private static bool Prefix(bool hasFocus)
            {
                if (!LobbyPauseBlocked) return true;
                Log($"SteamVR input focus {(hasFocus ? "back" : "lost")}: ignored while in an online lobby.");
                return false;
            }
        }

        [HarmonyPatch(typeof(KataConfig), "OnApplicationPause", new Type[] { typeof(bool) })]
        private static class KataConfigOnApplicationPausePatch
        {
            private static bool Prefix(bool pause)
            {
                if (!LobbyPauseBlocked) return true;
                Log($"Application pause={pause}: ignored while in an online lobby.");
                return false;
            }
        }

        /// <summary>
        /// Safety net for any pause path that skips the two patches above (e.g. an application
        /// pause/focus callback pausing the audio directly). The hold's own pause is allowed.
        /// </summary>
        [HarmonyPatch(typeof(AudioDriver), "Pause", new Type[0])]
        private static class AudioDriverPausePatch
        {
            private static bool Prefix()
            {
                if (!PauseBlocked || allowPause) return true;
                Log("Audio pause blocked during an online match.");
                return false;
            }
        }

        /// <summary>
        /// ScoreKeeper.OnFailure asks KataConfig.AllowFailure() exactly when health reaches 0, and
        /// only fails the song (SongFailed, which destroys every target) when it says yes. During a
        /// match run the answer is no: the player keeps going at 0 health like with no-fail, without
        /// touching the player's No Fail setting. The run is still marked failed (TrackHealthAndCombo),
        /// so it reports failed and never uploads.
        /// </summary>
        [HarmonyPatch(typeof(KataConfig), "AllowFailure", new Type[0])]
        private static class KataConfigAllowFailurePatch
        {
            private static bool Prefix(ref bool __result)
            {
                if (!InMatchRun || !released || finishedSent) return true;

                TrackHealthAndCombo();
                __result = false;
                return false;
            }
        }

        /// <summary>Keeps the failed flag and highest streak current after every miss.</summary>
        [HarmonyPatch(typeof(ScoreKeeper), "OnFailure", new Type[] { typeof(SongCues.Cue), typeof(bool), typeof(bool) })]
        private static class ScoreKeeperOnFailureTrackPatch
        {
            private static void Postfix()
            {
                if (InMatchRun && released && !finishedSent) TrackHealthAndCombo();
            }
        }

        [HarmonyPatch(typeof(SongEnd), "OnSongOver", new Type[] { typeof(bool) })]
        private static class SongEndOnSongOverMatchPatch
        {
            /// <summary>
            /// A run that reached zero health during the match was played to the end (failure was
            /// refused at AllowFailure), but the game must still treat it as failed: the end screen,
            /// native high score / play history, the mod's run data saving and the upload all key
            /// off this argument. Harmony passes the changed value on to the original method and to
            /// every Postfix (including ExScoring's own SongEndOnSongOverPatch).
            /// </summary>
            private static void Prefix(ref bool failed)
            {
                if (!InMatchRun || finishedSent || !matchFailed || failed) return;

                failed = true;
                try
                {
                    if (ScoreKeeper.I != null) ScoreKeeper.I.mFailed = true;
                }
                catch (Exception ex)
                {
                    MelonLogger.Log($"[MpGame] couldn't set mFailed: {ex}");
                }
                Log("Song over after reaching zero health in the match: ending it as failed.");
            }

            private static void Postfix(bool failed)
            {
                try
                {
                    OnSongOver(failed);
                }
                catch (Exception ex)
                {
                    MelonLogger.Log($"[MpGame] OnSongOver hook failed: {ex}");
                }
            }
        }
    }
}