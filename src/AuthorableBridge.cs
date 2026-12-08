using System;
using System.Collections;
using ExScoringMod.Authorable;
// Alias: a global "AuthorableModifiers" namespace (old DLL still referenced) would shadow the class name.
using AM = ExScoringMod.Authorable.AuthorableModifiers;
using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// EX's side of the built-in Authorable Modifiers (ExScoringMod.Authorable). EX owns their
    /// lifecycle; the original mod tied it to the vanilla launch page (load on
    /// SongSelectItem.OnSelect, unload on LaunchPanel.Back), which EX doesn't use.
    ///
    ///   1. Menu: nothing is loaded or switched while browsing.
    ///   2. Play: LaunchPanel.Play is deferred; modifiers are loaded for the song the game is
    ///      actually about to launch, we wait for the arena switch to finish, then Play runs.
    ///   3. Song over (results / failed): everything is reset once (the original reloaded under
    ///      the results screen, re-switching the arena and resuming audio).
    ///   4. Restart: after song over the modifiers are loaded again; mid-song (pause menu) they
    ///      are reset and reloaded.
    ///   5. Leaving gameplay / the song page: anything still applied is cleared.
    ///   6. Marathon: endless mode keeps the arena between songs; each next song is loaded by
    ///      BeginLoadForCurrentSong.
    ///
    /// Every entry point is a harmless no-op while the feature is off (Options > Authorable
    /// Modifiers), and never throws.
    /// </summary>
    internal static class AuthorableBridge
    {
        private const string Tag = "[AMBridge] ";
        private const float SwitchTimeout = 15f;   // max wait for an environment switch
        private const float LoadTimeout = 15f;     // max wait for modifiersLoaded
        private const float WarningLinger = 2f;    // keep the flashing-lights warning readable
        private const int MaxPrepareAttempts = 3;

        // ── State ──
        private static bool bypassPlay;          // true while WE invoke LaunchPanel.Play
        private static bool preparing;           // a deferred Play is in flight
        private static int prepareSeq;
        private static bool busy;                // a mid-session (marathon) load is in flight
        private static string loadedPath;        // .audica the modifiers were last loaded for
        private static bool reloadOnRestart;     // reset at song over; reload on Restart

        /// <summary>True when the feature is on.</summary>
        public static bool Available => AuthorableConfig.Enabled;

        /// <summary>True while a marathon next-song load started by BeginLoadForCurrentSong runs.</summary>
        public static bool Busy => busy;

        // ══════════════════════════════════════════════════════════════════
        //  Entry points called from ExScoring's hooks
        // ══════════════════════════════════════════════════════════════════

        /// <summary>
        /// Called from the LaunchPanel.Play prefix. Returns true when Play has been deferred
        /// (the caller must skip the original); the bridge calls Play again itself once the
        /// modifiers for the launching song are loaded and the arena has settled.
        /// </summary>
        public static bool InterceptPlay(LaunchPanel panel)
        {
            if (bypassPlay) return false;
            AM.SlowedThisRun = false; // a new run starts
            if (!Available) return false;

            try
            {
                if (preparing) return true; // swallow repeated shots while a launch is pending
                if (panel == null) return false;

                preparing = true;
                int seq = ++prepareSeq;
                MelonCoroutines.Start(PrepareAndPlay(panel, seq));
                return true;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "InterceptPlay failed, launching without modifiers: " + e);
                preparing = false;
                return false;
            }
        }

        /// <summary>Called from the InGameUI.Restart prefix.</summary>
        public static void OnInGameRestart()
        {
            AM.SlowedThisRun = false; // a new run starts
            bool reload = reloadOnRestart;
            reloadOnRestart = false;
            if (!Available) return;

            try
            {
                if (KataConfig.I != null && KataConfig.I.practiceMode) return;
                if (AM.endless)
                {
                    // Marathon next song: BeginLoadForCurrentSong loads it. The previous song's
                    // modifiers go now, before the new cues load (its zOffsets would land on them).
                    // Endless mode keeps the arena.
                    if (AM.modifiersFound) AM.Reset(false);

                    // A pause-menu restart in a marathon (not the faded next-song transition):
                    // reload this song's modifiers. No audio pause here: the marathon controls it.
                    if (!PlaylistEndlessManager.VolumeFadedOut && !busy)
                    {
                        string path = CurrentSongPath();
                        if (!string.IsNullOrEmpty(path) && path == loadedPath) DoLoad(path, false);
                    }
                    return;
                }

                if (reload)
                {
                    // Restart from the results / failed screen: everything was reset at song over.
                    if (!string.IsNullOrEmpty(loadedPath)) DoLoad(loadedPath, true);
                }
                else if (AM.modifiersFound)
                {
                    // Pause-menu restart: reset and reload (the original mod's OnRestart(true)).
                    try
                    {
                        AM.OnRestart();
                    }
                    catch (Exception e)
                    {
                        Exception inner = e.InnerException ?? e;
                        DebugLog.Log(Tag + "reload on restart failed; playing without modifiers: " + inner.Message);
                        AM.RecoverFromFailedLoad(true);
                    }
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "OnInGameRestart failed: " + e);
            }
        }

        /// <summary>From the GoToResultsPage / GoToFailedPage postfixes (AuthorableHooks).</summary>
        public static void OnSongOver()
        {
            try
            {
                if (!AM.modifiersFound) return;
                if (KataConfig.I != null && KataConfig.I.practiceMode) return;
                if (AM.endless) return; // marathon keeps going

                AM.Reset(false);
                if (!AM.modifiersFound) reloadOnRestart = true;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "OnSongOver failed: " + e);
            }
        }

        /// <summary>Called from the MenuState.SetState postfix, before ExScoring updates menuState.</summary>
        public static void OnMenuStateChanged(MenuState.State prev, MenuState.State next)
        {
            try
            {
                // The original mod left endless mode whenever the song page came up.
                if (next == MenuState.State.SongPage) AM.SetEndlessActive(false);

                if (IsGameplayState(next) || next == MenuState.State.LaunchPage) return;

                bool fromGameplay = IsGameplayState(prev);

                // SongPage -> SongPage (auto-select, marathon setup) is not a real exit.
                if (next == MenuState.State.SongPage && !fromGameplay) return;

                reloadOnRestart = false;
                if (!AM.modifiersFound) return;
                MelonCoroutines.Start(DeferredCleanup(fromGameplay));
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "OnMenuStateChanged failed: " + e);
            }
        }

        /// <summary>Marathon: endless mode keeps the arena between songs.</summary>
        public static void SetEndless(bool active)
        {
            AM.SetEndlessActive(active && Available);
        }

        /// <summary>
        /// Marathon next-song: load modifiers for the song now in SongDataHolder. Poll
        /// <see cref="Busy"/> until it clears. No-op (Busy stays false) while the feature is off.
        /// </summary>
        public static void BeginLoadForCurrentSong()
        {
            AM.SlowedThisRun = false; // a new run starts
            if (!Available || busy) return;
            busy = true;
            try
            {
                MelonCoroutines.Start(LoadForCurrentSong());
            }
            catch (Exception e)
            {
                busy = false;
                DebugLog.Log(Tag + "BeginLoadForCurrentSong failed: " + e);
            }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Coroutines
        // ══════════════════════════════════════════════════════════════════

        private static IEnumerator PrepareAndPlay(LaunchPanel panel, int seq)
        {
            MenuState.State startState = SafeMenuState();
            string path = null;

            for (int attempt = 0; attempt < MaxPrepareAttempts; attempt++)
            {
                path = CurrentSongPath();

                // Anything still held from a previous song goes first, then let any
                // environment switch it started finish.
                ResetIfLoaded(true);

                float deadline = Time.unscaledTime + SwitchTimeout;
                while (AM.IsSwitching() && Time.unscaledTime < deadline) yield return null;
                if (PrepareCancelled(panel, seq, startState)) { AbortPrepare(seq); yield break; }

                // Custom campaign songs with AllowAuthorableModifiers off play without them.
                bool blocked = CampaignFolders.BlocksAuthorableModifiers();
                if (blocked)
                    DebugLog.Log(Tag + "custom campaign song with AllowAuthorableModifiers off: not loading its modifiers.");
                else if (!string.IsNullOrEmpty(path))
                    DoLoad(path, false);

                deadline = Time.unscaledTime + LoadTimeout;
                while (!blocked && (!AM.modifiersLoaded || AM.IsSwitching()) && Time.unscaledTime < deadline) yield return null;
                if (Time.unscaledTime >= deadline)
                    DebugLog.Log(Tag + "timed out waiting for modifiers/arena; launching anyway.");
                if (PrepareCancelled(panel, seq, startState)) { AbortPrepare(seq); yield break; }

                // The flashing-lights / rotating-arena warning shows on load and goes when the song
                // launches. Give the player a moment to read it.
                if (AM.HasPopup)
                {
                    float until = Time.unscaledTime + WarningLinger;
                    while (Time.unscaledTime < until) yield return null;
                    if (PrepareCancelled(panel, seq, startState)) { AbortPrepare(seq); yield break; }
                }

                // The song the game will launch changed while we were waiting.
                if (CurrentSongPath() == path) break;

                if (!InMarathon())
                {
                    // The player picked something else after shooting Play: don't launch.
                    AbortPrepare(seq);
                    yield break;
                }
                // Marathon: go round again so the modifiers match what actually launches.
            }

            if (seq != prepareSeq) yield break;
            preparing = false;

            bypassPlay = true;
            try
            {
                panel.Play();
                AM.DestroyPopup(-1, true); // the warning goes when the song launches
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "deferred Play failed: " + e);
                ResetIfLoaded(true);
            }
            finally
            {
                bypassPlay = false;
            }
        }

        private static IEnumerator LoadForCurrentSong()
        {
            string path = CurrentSongPath();

            float deadline = Time.unscaledTime + SwitchTimeout;
            while (AM.IsSwitching() && Time.unscaledTime < deadline) yield return null;

            bool loaded = false;
            if (!string.IsNullOrEmpty(path))
                loaded = DoLoad(path, false);
            else
                ResetIfLoaded(false);

            // The Restart that started this song already loaded its cues: apply zOffset / lighting now.
            if (loaded && AM.modifiersFound && CuesLoaded())
            {
                try { AM.ApplyZOffset(); }
                catch (Exception e) { DebugLog.Log(Tag + "marathon zOffset / lighting failed: " + e.Message); }
            }

            deadline = Time.unscaledTime + LoadTimeout;
            while ((!AM.modifiersLoaded || AM.IsSwitching()) && Time.unscaledTime < deadline) yield return null;

            busy = false;
        }

        /// <summary>
        /// Runs two frames after leaving gameplay / the song page; clears whatever is still applied.
        /// </summary>
        private static IEnumerator DeferredCleanup(bool fromGameplay)
        {
            yield return null;
            yield return null;

            if (preparing) yield break;
            if (IsGameplayState(SafeMenuState())) yield break;
            if (!AM.modifiersFound) yield break;

            DebugLog.Log(Tag + "clearing modifiers left active outside gameplay.");
            AM.SetEndlessActive(false);
            try { AM.Reset(!fromGameplay); }
            catch (Exception e) { DebugLog.Log(Tag + "Reset failed: " + e.Message); }
        }

        // ══════════════════════════════════════════════════════════════════
        //  Internals
        // ══════════════════════════════════════════════════════════════════

        private static bool PrepareCancelled(LaunchPanel panel, int seq, MenuState.State startState)
        {
            if (seq != prepareSeq) return true;
            if (panel == null) return true;                    // menu was torn down
            if (SafeMenuState() != startState) return true;    // player navigated away
            return false;
        }

        private static void AbortPrepare(int seq)
        {
            if (seq == prepareSeq) preparing = false;
            ResetIfLoaded(true);
        }

        /// <summary>
        /// Loads the modifiers of <paramref name="path"/>. Never throws. If the load throws
        /// (malformed modifiers.json, locked file, ...) whatever it applied is undone and the song
        /// simply plays without modifiers.
        /// </summary>
        private static bool DoLoad(string path, bool fromRestart)
        {
            try
            {
                // Leftovers from an earlier failed load would be appended to this song's lists.
                if (!AM.modifiersFound) AM.HardClear();

                AM.audicaFilePath = path;
                AM.LoadModifierCues(fromRestart);
                loadedPath = path;
                return true;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't load the modifiers of '" + path + "'; playing without them: " + e.Message);
                AM.RecoverFromFailedLoad(fromRestart);
                return false;
            }
        }

        private static void ResetIfLoaded(bool fromBack)
        {
            try
            {
                if (AM.modifiersFound) AM.Reset(fromBack);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "Reset failed: " + e.Message);
            }
        }

        private static bool CuesLoaded()
        {
            try
            {
                return SongCues.I != null && SongCues.I.mCues != null && SongCues.I.mCues.cues != null
                       && SongCues.I.mCues.cues.Length > 0;
            }
            catch { return false; }
        }

        private static string CurrentSongPath()
        {
            try
            {
                SongDataHolder holder = SongDataHolder.I;
                SongList.SongData data = holder != null ? holder.songData : null;
                if (data == null) data = ExScoring.selectedSongData;
                return data != null ? data.foundPath : null;
            }
            catch { return null; }
        }

        private static bool InMarathon()
        {
            try { return PlaylistManager.state == PlaylistManager.PlaylistState.Endless; }
            catch { return false; }
        }

        private static MenuState.State SafeMenuState()
        {
            try { return MenuState.sState; }
            catch { return ExScoring.menuState; }
        }

        private static bool IsGameplayState(MenuState.State state)
        {
            return state == MenuState.State.Launching || state == MenuState.State.Launched;
        }
    }
}