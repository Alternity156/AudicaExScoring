using MelonLoader;
using UnityEngine;

namespace ExScoringMod
{
    internal static class Config
    {
        public const string Category = "ExScoring";

        public static string typeHeader = "[Header]Scoring Type";
        public static bool AudicaType;
        public static bool ExType;

        public static string calculationHeader = "[Header]Calculation Type";
        public static bool AudicaCalculation;
        public static bool LinearCalculation;

        public static int LastSongCount;
        public static bool SafeSongListReload;

        public static bool DisableMineSounds;
        public static bool NoFailFailSound;

        public static float TimingWindow;

        public static bool PreciseShotTiming;

        public static bool DisableTemporalAimAssist;
        public static bool ForceHitSounds;
        public static bool DisableGunBeamRedirection;
        public static bool UnifyTargetSpeed;
        public static bool DisableAutoRecenter;
        public static bool AutoRestartOnHighscoreLoss;

        public static string chainArrowHeader = "[Header]Chain Arrow";
        public static int ArrowColorMode;      // 0 = White, 1 = Hand Color
        public static int ChainLineColorMode;  // 0 = Default (Black), 1 = Hand Color
        public static float ArrowWidth;
        public static float ArrowLength;
        public static bool EnableChainArrow;
        public static int ChainArrowStyle;     // 0 = Line (arrow drawn on the chain line), 1 = Kite (chain nodes shaped as kite arrows), 2 = Triangle (chain nodes shaped as triangles)
        public static float NodeArrowLength;   // Kite / Triangle styles: how far the node's tip is stretched (x the node's normal point)
        public static float ChainArrowMinPitchDistance;
        public static int ChainArrowMaxSimultaneous;
        public static int ChainSustainLook;    // 0 = Sustain Target, 1 = Chain Node + Ring (see ChainSustain.cs)

        public static string particleKillerHeader = "[Header]Particle Killer";
        public static bool ParticleKillerEnabled;
        public static bool ParticleKillerKillCPUParticles;
        public static int ParticleKillerParticleCount;

        public static string exVisualsHeader = "[Header]EX Visuals";
        public static bool ExShockwave;
        public static bool ExLowHealthVisual;
        public static bool ExStreakVisual;
        public static float ExStreakIntensity;
        public static float ExLowHealthIntensity;

        public static string menuHeader = "[Header]Menu";
        public static bool DisableMenuGrab;
        public static bool TrippyMenuEnabled;
        public static bool PurpleMenuEnabled;
        public static float TrippyMenuSpeed;
        public static float ScrollSpeedMultiplier;
        public static float ArrowScrollRows;
        public static bool ArrowJumpToEnds;
        public static bool HideScoreData;
        public static bool FirstPlayBlind;
        public static bool WrapSongList;
        public static bool GoldCommunityMapSongs;
        public static bool OptionsBackToSongList;
        public static bool PracticeModeMinimizeButtonEnabled;
        public static int RandomSongScope; // 0 = Folder Songs, 1 = All Songs
        public static string StartingSort; // FolderRowManager.SortMode name the song list starts on ("Default" = the game's default)
        public static int MenuMusic; // 0 = Environment, 1..5 = arena 1..5 menu music, 6 = Tutorial, 7 = Random Song
        public static float MenuMusicVolume; // 0..100 %, relative to the game's Music Level
        public static float SongPreviewVolume; // 0..100 %, song list previews, relative to the game's Music Level
        public static bool NormalizeSongVolume; // plays every song at the same loudness (AudioNormalizer / SongLoudness)
        public static float NormalizeTargetLufs; // -20..-10 LUFS, loudness songs are normalized to
        public static int LanguageOverride; // 0 = game default, otherwise a Localizer.KataLanguage value
        public static bool ShowStatsOnFail;
        public static bool MenuAimAssist;
        public static float MenuAimAssistWindowMs;

        public static string dataHeader = "[Header]Data";
        public static bool EnableRunDataSaving;
        public static int MaxRunsPerSong;
        public static float MaxRunDataSizeMB;
        public static bool SaveFailedRunData;
        public static bool SongCacheEnabled;
        public static bool AutoDownloadCommunityMaps;
        public static bool CommunityMapsOptInAsked;
        public static int LatestMaudicaPageSize;
        public static bool ShowServerCampaigns; // campaign list Download/Update rows + campaign rankings on the main menu (ServerCampaigns)

        public static string scoringHeader = "[Header]Scoring";
        public static float ExScorePopupSize;
        public static float ExScorePopupOpacity;
        public static bool ExScorePopupAbbreviated;
        public const float ExScorePopupSustainOffsetDefault = 6.5f / 3f; // tuned in game 2026-12-04
        public static float ExScorePopupSustainOffset; // world units below a held sustain (SustainShotScoring)

        public static string searchKeyboardHeader = "[Header]Search Keyboard";
        public static float SearchKeyboardPosX;
        public static float SearchKeyboardPosY;
        public static float SearchKeyboardPosZ;
        public static float SearchKeyboardTilt;

        public static string colorsHeader = "[Header]Colors";
        // Either-hand target colour. EitherHandFix always applies it to shootable either-hand targets;
        // melee either targets only get it when OverrideMeleeColor is on.
        public static float EitherHandColorR;
        public static float EitherHandColorG;
        public static float EitherHandColorB;
        public static Color EitherHandColor => new Color(EitherHandColorR, EitherHandColorG, EitherHandColorB, 1f);
        // When false, the either melee material and trails stay vanilla. When true, either-hand melee
        // targets use EitherHandColor too.
        public static bool OverrideMeleeColor;

        public static string leaderboardHeader = "[Header]Leaderboard";
        public static string ApiKey;
        public static bool EnableScoreUpload;

        // Bookkeeping only, not a real setting (empty description, same pattern as
        // LastSongCount below) - tracks whether EnableScoreUpload has ever been explicitly
        // set, by the user's own toggle or by the auto-enable-on-verified-key-paste logic in
        // OptionsMenuFunctions.PasteApiKeyFromClipboard. Once true, that logic never touches
        // EnableScoreUpload again, so a manual disable always sticks.
        public static bool ScoreUploadUserConfigured;

        // Bookkeeping only, not a real setting (empty description, same pattern as
        // LastSongCount) - the listId (ApiContract.md section 4b) last picked on the main-menu
        // Total leaderboard's song-list slider, remembered across launches. Empty until the player
        // picks one; ExLeaderboardDisplay.cs falls back to the server's lowest sortOrder list
        // whenever this is empty or names a list the server no longer has.
        public static string TotalLeaderboardListId;

        // Bookkeeping only, same pattern as TotalLeaderboardListId - the difficulty last picked on
        // the main-menu Total leaderboard's difficulty slider (KataConfig.Difficulty name). Separate
        // from the play difficulty. Defaults to Expert.
        public static string TotalLeaderboardDifficulty;

        public static string onlinePlayHeader = "[Header]Online Play";
        public static bool EnableOnlinePlay;
        public static bool ShowOtherPlayers;
        public static bool ShowPlayerNames;
        public static bool ShowCustomAvatars;
        public static bool FadeBlockingPlatforms;
        public static bool DimUnreadyPlatforms;
        public static bool AutoDownloadSongs;
        public static bool HeadshotEffects;
        public static bool HeadshotSounds;
        public static bool AllowSpectators;
        public static bool RecordGameplay; // Replays.cs: record every completed song (not practice mode)
        public static bool SpectatorAudioOverPreviews;
        public static float SpectatorVolume; // 0..100 %, of the song preview level
        public static bool LobbySongPreview;
        public static bool SongChangeSound;
        public static bool StreamerMode; // hides lobby codes on screen (OnlinePlayMenu, LobbyPanel)
        // Lobby song preview volume, 0..10 like Music Level. Below 0 = never set: follows the
        // current Music Level (see GetLobbySongPreviewVolume) until the player moves the slider.
        public static float LobbySongPreviewVolume;

        public static string gunTricksHeader = "[Header]Gun Tricks";
        public static bool DisableThrowing;
        public static bool UncapThrowDistance;
        public static float ThrowSpeed;        // percent of the game's throw boost, 100 = vanilla
        public static float MaxThrowDistance;  // metres, 5 = vanilla leash

        public static string debugHeader = "[Header]Debug";
        public static bool DebugLogs;
        public static bool ShowNativeTimingGraph;

        // Session only, deliberately never saved: every chain tail becomes a one-measure chain
        // sustain at load, no fail, and runs are neither saved nor uploaded (ChainSustain.cs).
        public static bool ChainSustainTestMode = false;

        public static void RegisterConfig()
        {
            MelonPrefs.RegisterString(Category, nameof(typeHeader), "", "[Header]Scoring Type");
            MelonPrefs.RegisterBool(Category, nameof(AudicaType), true, "Enables Audica Style Scoring");
            MelonPrefs.RegisterBool(Category, nameof(ExType), false, "Enables EX Style Scoring");

            MelonPrefs.RegisterString(Category, nameof(calculationHeader), "", "[Header]Calculation Type");
            MelonPrefs.RegisterBool(Category, nameof(AudicaCalculation), true, "Enables Audica Style Calculation");
            MelonPrefs.RegisterBool(Category, nameof(LinearCalculation), false, "Enables Linear Calculation");

            MelonPrefs.RegisterInt(Category, nameof(LastSongCount), 0, "");
            LastSongCount = MelonPrefs.GetInt(Category, nameof(LastSongCount));

            MelonPrefs.RegisterBool(Category, nameof(SafeSongListReload), true, "Disables menu buttons while the song list is reloading");

            MelonPrefs.RegisterBool(Category, nameof(DisableMineSounds), true, "Disables mine sounds");
            MelonPrefs.RegisterBool(Category, nameof(NoFailFailSound), true, "Plays the mine sound when health reaches zero but the run keeps going (No Fail, marathon No Fail, online matches)");

            MelonPrefs.RegisterFloat(Category, nameof(TimingWindow), 1f, "Sets the timing window [0,1,0.05,1] {P}");

            MelonPrefs.RegisterBool(Category, nameof(PreciseShotTiming), true, "Times EX shots from the controller's own trigger timestamp and a smoothed song clock instead of the game frame");

            MelonPrefs.RegisterBool(Category, nameof(DisableTemporalAimAssist), false, "Disables temporal aim assist");
            MelonPrefs.RegisterBool(Category, nameof(ForceHitSounds), false, "Forces hit sounds on targets that have none");
            MelonPrefs.RegisterBool(Category, nameof(DisableGunBeamRedirection), true, "Disables the gun beam redirection visual, has no effect on scoring");
            MelonPrefs.RegisterBool(Category, nameof(UnifyTargetSpeed), false, "Makes targets travel at Expert speed on every difficulty instead of slowing down on lower difficulties");
            MelonPrefs.RegisterBool(Category, nameof(DisableAutoRecenter), true, "Stops the game from recentering you when you walk away from the middle of the platform; clicking the joystick still recenters");
            MelonPrefs.RegisterBool(Category, nameof(AutoRestartOnHighscoreLoss), false, "Restarts the song as soon as you can no longer tie your best score on the current scoring type (Audica or EX). Off in practice mode, No Fail, playlists and online matches");

            MelonPrefs.RegisterString(Category, nameof(chainArrowHeader), "", "[Header]Chain Arrow");
            MelonPrefs.RegisterBool(Category, nameof(EnableChainArrow), true, "Shows a directional arrow on chain lines");
            MelonPrefs.RegisterInt(Category, nameof(ArrowColorMode), 0, "Chain arrow color: 0 = White, 1 = Hand Color");
            MelonPrefs.RegisterInt(Category, nameof(ChainLineColorMode), 0, "Chain line color: 0 = Default (Black), 1 = Hand Color");
            MelonPrefs.RegisterFloat(Category, nameof(ArrowWidth), 0.5f, "Sets the chain arrow width [0.1,1,0.05,0.5] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(ArrowLength), 0.25f, "Sets the chain arrow length [0.05,1,0.05,0.25] {P}");
            MelonPrefs.RegisterInt(Category, nameof(ChainArrowStyle), 2, "Chain arrow style: 0 = Line (arrow on the chain line), 1 = Kite (chain nodes shaped as kite arrows), 2 = Triangle (chain nodes shaped as triangles)");
            MelonPrefs.RegisterFloat(Category, nameof(NodeArrowLength), 1.9f, "Kite / Triangle styles: how long the arrow tip of a chain node is [1.2,3,0.05,1.9] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(ChainArrowMinPitchDistance), 0.2f, "Minimum pitch-grid distance between chain nodes for an arrow to be drawn [0,2,0.05,0.2] {G}");
            MelonPrefs.RegisterInt(Category, nameof(ChainArrowMaxSimultaneous), 50, "Max chain arrows shown at once before thinning kicks in [10,300,5,50] {G}");
            MelonPrefs.RegisterInt(Category, nameof(ChainSustainLook), 0, "Chain sustain look: 0 = Sustain Target, 1 = Chain Node + Ring");

            MelonPrefs.RegisterString(Category, nameof(particleKillerHeader), "", "[Header]Particle Killer");
            MelonPrefs.RegisterBool(Category, nameof(ParticleKillerEnabled), false, "Enables the mod.");
            MelonPrefs.RegisterBool(Category, nameof(ParticleKillerKillCPUParticles), false, "Disables a small puff of particles.");
            MelonPrefs.RegisterInt(Category, nameof(ParticleKillerParticleCount), 0, "Amount of GPU particles per shot. [0,50000,1000,0] {G}");

            MelonPrefs.RegisterString(Category, nameof(exVisualsHeader), "", "[Header]EX Visuals");
            MelonPrefs.RegisterBool(Category, nameof(ExShockwave), true, "EX mode: plays the shockwave on the first hit after a miss");
            MelonPrefs.RegisterBool(Category, nameof(ExLowHealthVisual), true, "EX mode: enables the red low health stage visual");
            MelonPrefs.RegisterBool(Category, nameof(ExStreakVisual), true, "EX mode: enables the streak stage visual on hits");
            MelonPrefs.RegisterFloat(Category, nameof(ExStreakIntensity), 1.0f, "EX mode: intensity of the streak stage visual [0,1,0.05,1]");
            MelonPrefs.RegisterFloat(Category, nameof(ExLowHealthIntensity), 1.0f, "EX mode: intensity of the low health stage visual [0,1,0.05,1]");

            MelonPrefs.RegisterString(Category, nameof(menuHeader), "", "[Header]Menu");
            MelonPrefs.RegisterBool(Category, nameof(DisableMenuGrab), false, "Disables grabbing the song list scroller in menus");
            MelonPrefs.RegisterBool(Category, nameof(TrippyMenuEnabled), false, "Enables a psychedelic color cycle effect in menus");
            MelonPrefs.RegisterBool(Category, nameof(PurpleMenuEnabled), false, "Enables the purple peak-state stage visual in menus, for aesthetic purposes");
            MelonPrefs.RegisterFloat(Category, nameof(TrippyMenuSpeed), 1.0f, "Sets the trippy menu cycle speed [0.1,100,0.1,1]");
            MelonPrefs.RegisterFloat(Category, nameof(ScrollSpeedMultiplier), 1.0f, "Sets the song list joystick scroll speed multiplier [0.1,10,0.1,1]");
            MelonPrefs.RegisterFloat(Category, nameof(ArrowScrollRows), 3.0f, "Sets how many rows the song list scrolls per arrow shot [1,20,1,3]");
            MelonPrefs.RegisterBool(Category, nameof(ArrowJumpToEnds), false, "Makes the song list's top/bottom arrow buttons jump straight to the start/end of the list instead of scrolling a few rows at a time");
            MelonPrefs.RegisterBool(Category, nameof(HideScoreData), false, "Permanently hides target data, heatmap, and intensity graph on the launch panel");
            MelonPrefs.RegisterBool(Category, nameof(FirstPlayBlind), false, "Hides target data, heatmap, and intensity graph only for songs you've never played");
            MelonPrefs.RegisterBool(Category, nameof(MenuAimAssist), true, "Temporal aim assist for menu buttons: a trigger pull that just missed a button still clicks it if you were on it a moment earlier");
            MelonPrefs.RegisterFloat(Category, nameof(MenuAimAssistWindowMs), 100f, "How far back (ms) menu aim assist looks for a button you were aiming at [30,200,5,100]");
            MelonPrefs.RegisterBool(Category, nameof(WrapSongList), false, "Loops the song list like a wheel — scrolling or dragging past either end wraps around to the other");
            MelonPrefs.RegisterBool(Category, nameof(GoldCommunityMapSongs), true, "Gives songs that have community maps the gold song list button (the early-access contest look)");
            MelonPrefs.RegisterBool(Category, nameof(OptionsBackToSongList), true, "Inside a song list folder (playlists, Options, campaigns, folder editing), the bottom Back button goes back one level instead of going to the main menu");
            MelonPrefs.RegisterBool(Category, nameof(PracticeModeMinimizeButtonEnabled), true, "Adds a button in practice mode to minimize its panel");
            MelonPrefs.RegisterInt(Category, nameof(RandomSongScope), 1, "Random Song source: 0 = Folder Songs, 1 = All Songs");
            MelonPrefs.RegisterString(Category, nameof(StartingSort), "Default", "Song list sort used when the game starts: Default, AToZ, ZToA, MostStars, LeastStars, MostPlayed, LeastPlayed, MostRecent, Artist, Mapper, DateAdded, ExRank (EX scoring only)");
            MelonPrefs.RegisterInt(Category, nameof(MenuMusic), 7, "Menu music: 0 = follows the environment, 1..5 = always that environment's music, 6 = the tutorial song, 7 = a random song from your library");
            MelonPrefs.RegisterFloat(Category, nameof(MenuMusicVolume), 100f, "Menu music volume in %, relative to the Music Level (song previews aren't affected) [0,100,5,100]");
            MelonPrefs.RegisterFloat(Category, nameof(SongPreviewVolume), 100f, "Song list preview volume in %, relative to the Music Level (lobby previews aren't affected) [0,100,5,100]");
            MelonPrefs.RegisterBool(Category, nameof(NormalizeSongVolume), true, "Plays every song at the same loudness. Official songs are pre-measured, custom songs are measured once in the background and remembered");
            MelonPrefs.RegisterFloat(Category, nameof(NormalizeTargetLufs), -15f, "Loudness songs are normalized to, in LUFS (-15 = the official songs' median, higher is louder) [-20,-10,0.5,-15]");
            MelonPrefs.RegisterInt(Category, nameof(LanguageOverride), 0, "Game language: 0 = game default, 1 = English, 2 = French, 3 = German, 4 = Italian, 5 = Spanish (LA), 6 = Dutch, 7 = Finnish, 8 = Norwegian, 9 = Polish, 10 = Portuguese (LA), 11 = Swedish, 12 = Japanese, 13 = Korean");
            MelonPrefs.RegisterBool(Category, nameof(ShowStatsOnFail), false, "Shows the stats screen after failing a song instead of the fail screen");

            MelonPrefs.RegisterString(Category, nameof(dataHeader), "", "[Header]Data");
            MelonPrefs.RegisterBool(Category, nameof(EnableRunDataSaving), true, "Saves raw scoring data for each run to disk, for external recalculation/analysis");
            MelonPrefs.RegisterInt(Category, nameof(MaxRunsPerSong), 50, "Sets how many run data files are kept per song, per difficulty [1,50,1,50] {G}");
            MelonPrefs.RegisterFloat(Category, nameof(MaxRunDataSizeMB), 100f, "Sets the max total disk space (MB) run data files can use [10,2000,10,100] {G}");
            MelonPrefs.RegisterBool(Category, nameof(SaveFailedRunData), false, "Also saves run data for failed songs (requires Save Run Data)");
            MelonPrefs.RegisterBool(Category, nameof(SongCacheEnabled), true, "Caches song scan results on disk to speed up future boots. Disable to always scan songs live and skip reading/writing the cache");
            MelonPrefs.RegisterBool(Category, nameof(AutoDownloadCommunityMaps), false, "Downloads the community maps uploaded to AudicaEX for your installed songs while the song list loads");
            MelonPrefs.RegisterBool(Category, nameof(CommunityMapsOptInAsked), false, "Set once the community maps auto download question on the Main page has been answered (or the option was changed). Until then auto download stays off");
            MelonPrefs.RegisterInt(Category, nameof(LatestMaudicaPageSize), 30, "How many songs the Latest Maudica folder loads per page [14,100,1,30] {G}");
            MelonPrefs.RegisterBool(Category, nameof(ShowServerCampaigns), true, "Shows the custom campaigns hosted on AudicaEX in the campaign list (download and update them there) and the campaign rankings on the main menu Total leaderboard");

            MelonPrefs.RegisterString(Category, nameof(scoringHeader), "", "[Header]Scoring");
            MelonPrefs.RegisterFloat(Category, nameof(ExScorePopupSize), 70f, "Sets the EX score popup size [10,100,5,70] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(ExScorePopupOpacity), 100f, "Sets the EX score popup opacity [0,100,5,100] {P}");
            MelonPrefs.RegisterBool(Category, nameof(ExScorePopupAbbreviated), false, "Shortens EX score popup judgements to abbreviations (e.g. Impeccable Timing = IT, Good Aim = GA)");
            MelonPrefs.RegisterFloat(Category, nameof(ExScorePopupSustainOffset), ExScorePopupSustainOffsetDefault, "How far below a held sustain its EX timing/aim popup shows [0,6,0.25,2.17] {P}");

            MelonPrefs.RegisterString(Category, nameof(searchKeyboardHeader), "", "[Header]Search Keyboard");
            MelonPrefs.RegisterFloat(Category, nameof(SearchKeyboardPosX), 0f, "Sets the search keyboard X position [-5,5,0.25,0] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(SearchKeyboardPosY), 1.75f, "Sets the search keyboard Y position [0,5,0.25,1.75] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(SearchKeyboardPosZ), 2f, "Sets the search keyboard Z position [-5,5,0.25,2] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(SearchKeyboardTilt), 30f, "Sets the search keyboard tilt angle [0,90,1,30] {P}");

            MelonPrefs.RegisterString(Category, nameof(colorsHeader), "", "[Header]Colors");
            MelonPrefs.RegisterFloat(Category, nameof(EitherHandColorR), 0.7f, "Either hand target color, red [0,1,0.01,0.7] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(EitherHandColorG), 0.7f, "Either hand target color, green [0,1,0.01,0.7] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(EitherHandColorB), 0.7f, "Either hand target color, blue [0,1,0.01,0.7] {P}");
            MelonPrefs.RegisterBool(Category, nameof(OverrideMeleeColor), false, "Also applies the either hand color above to either-hand melee targets. Off = default melee look");

            MelonPrefs.RegisterString(Category, nameof(leaderboardHeader), "", "[Header]Leaderboard");
            MelonPrefs.RegisterString(Category, nameof(ApiKey), "", "API key for the online leaderboard (paste from the website)");
            MelonPrefs.RegisterBool(Category, nameof(EnableScoreUpload), false, "Automatically uploads runs to the online leaderboard after each song");
            MelonPrefs.RegisterBool(Category, nameof(ScoreUploadUserConfigured), false, "");
            MelonPrefs.RegisterString(Category, nameof(TotalLeaderboardListId), "", "");
            MelonPrefs.RegisterString(Category, nameof(TotalLeaderboardDifficulty), "Expert", "");

            MelonPrefs.RegisterString(Category, nameof(onlinePlayHeader), "", "[Header]Online Play");
            MelonPrefs.RegisterBool(Category, nameof(EnableOnlinePlay), false, "Allows connecting to online play lobbies. Nothing connects while this is off");
            MelonPrefs.RegisterBool(Category, nameof(ShowOtherPlayers), true, "Shows the other players in your lobby (head, body, hands and guns) in the menus. Your own pose is still shared while this is off");
            MelonPrefs.RegisterBool(Category, nameof(ShowPlayerNames), true, "Shows each player's name above their head (only while Show Other Players is on)");
            MelonPrefs.RegisterBool(Category, nameof(ShowCustomAvatars), true, "Shows the other players' custom heads, bodies and guns, downloading them when needed. Off = those show as the default models. Yours are still shared");
            MelonPrefs.RegisterBool(Category, nameof(FadeBlockingPlatforms), true, "Makes another player's platform see-through while it hides a menu button from your view. You can shoot through a faded platform");
            MelonPrefs.RegisterBool(Category, nameof(DimUnreadyPlatforms), true, "Makes another player's platform darker while they aren't ready in the lobby");
            MelonPrefs.RegisterBool(Category, nameof(AutoDownloadSongs), true, "In an online lobby, automatically downloads the selected song and the players' suggestions you don't have, when they're on Maudica");
            MelonPrefs.RegisterBool(Category, nameof(HeadshotEffects), true, "Shows the headshot effect when you're shot in the head, and on other players when they are. Your shots still count for the others while this is off");
            MelonPrefs.RegisterBool(Category, nameof(HeadshotSounds), true, "Plays the headshot sound when another player is shot in the head (only while Headshot Effects is on)");
            MelonPrefs.RegisterBool(Category, nameof(RecordGameplay), false, "Records every song you finish (not practice mode), to watch later in the spectator window from Options > Replays");
            MelonPrefs.RegisterBool(Category, nameof(AllowSpectators), true, "Lets the other players in your lobby watch you play through their spectator window. Off = nothing is shared while you're in a song");
            MelonPrefs.RegisterBool(Category, nameof(SpectatorAudioOverPreviews), true, "While the spectator window plays a watched player's song, song previews are silenced so only that song is heard. Off = a song preview lowers the watched player's song instead");
            MelonPrefs.RegisterFloat(Category, nameof(SpectatorVolume), 100f, "Volume of a watched player's song in the spectator window, in % of the song preview level [0,100,5,100]");
            MelonPrefs.RegisterBool(Category, nameof(LobbySongPreview), true, "In an online lobby, plays the song the host selected in the menus outside the song list, instead of the menu music");
            // Empty description: shown and changed only in Options > Multiplayer (its -1 "follow Music Level"
            // default doesn't fit a [min,max,step,default] range).
            MelonPrefs.RegisterFloat(Category, nameof(LobbySongPreviewVolume), -1f, "");
            MelonPrefs.RegisterBool(Category, nameof(SongChangeSound), true, "In an online lobby, plays a sound when the host selects a different song");
            MelonPrefs.RegisterBool(Category, nameof(StreamerMode), false, "Hides lobby codes on screen (shown as ****) so stream viewers can't see them. Copy Code still copies the real code");

            MelonPrefs.RegisterString(Category, nameof(gunTricksHeader), "", "[Header]Gun Tricks");
            MelonPrefs.RegisterBool(Category, nameof(DisableThrowing), false, "Prevents the guns from being thrown");
            MelonPrefs.RegisterBool(Category, nameof(UncapThrowDistance), false, "Removes the throw distance limit while the throw is held (overrides Max Throw Distance)");
            MelonPrefs.RegisterFloat(Category, nameof(ThrowSpeed), 100f, "Sets the throw speed as a percent of the game's default [25,300,5,100] {P}");
            MelonPrefs.RegisterFloat(Category, nameof(MaxThrowDistance), 5f, "Sets how far a thrown gun can travel, in metres [1,15,0.5,5] {G}");

            MelonPrefs.RegisterString(Category, nameof(debugHeader), "", "[Header]Debug");
            MelonPrefs.RegisterBool(Category, nameof(DebugLogs), false, "Writes the mod's debug logs to the MelonLoader console/log file");
            MelonPrefs.RegisterBool(Category, nameof(ShowNativeTimingGraph), false, "Shows a second timing graph on the results screen using the game's native frame-based timing, for comparison with Precise Shot Timing");

            ColorSettings.Register(); // judgement / song-list colours (hidden prefs)
            SpectatorCamera.Register(); // Options > Spectator Camera (hidden prefs)
            ExScoring.ScoreOverlay.Register(); // Options > Score Overlay (hidden prefs)
            GraphicsOptions.Register(); // Options > Graphics (hidden prefs, ex SteamFrame mod)
            TwitchOptions.Register(); // Options > Twitch: emote providers (hidden prefs)

            OnModSettingsApplied();
        }

        public static void OnModSettingsApplied()
        {
            ColorSettings.Load();
            SpectatorCamera.Load();
            ExScoring.ScoreOverlay.Load();
            GraphicsOptions.Load();
            TwitchOptions.Load();

            AudicaType = MelonPrefs.GetBool(Category, nameof(AudicaType));
            ExType = MelonPrefs.GetBool(Category, nameof(ExType));

            AudicaCalculation = MelonPrefs.GetBool(Category, nameof(AudicaCalculation));
            LinearCalculation = MelonPrefs.GetBool(Category, nameof(LinearCalculation));
            SafeSongListReload = MelonPrefs.GetBool(Category, nameof(SafeSongListReload));
            DisableMineSounds = MelonPrefs.GetBool(Category, nameof(DisableMineSounds));
            NoFailFailSound = MelonPrefs.GetBool(Category, nameof(NoFailFailSound));
            TimingWindow = MelonPrefs.GetFloat(Category, nameof(TimingWindow));
            PreciseShotTiming = MelonPrefs.GetBool(Category, nameof(PreciseShotTiming));
            DisableTemporalAimAssist = MelonPrefs.GetBool(Category, nameof(DisableTemporalAimAssist));
            ForceHitSounds = MelonPrefs.GetBool(Category, nameof(ForceHitSounds));
            DisableGunBeamRedirection = MelonPrefs.GetBool(Category, nameof(DisableGunBeamRedirection));
            UnifyTargetSpeed = MelonPrefs.GetBool(Category, nameof(UnifyTargetSpeed));
            DisableAutoRecenter = MelonPrefs.GetBool(Category, nameof(DisableAutoRecenter));
            AutoRestartOnHighscoreLoss = MelonPrefs.GetBool(Category, nameof(AutoRestartOnHighscoreLoss));
            ArrowColorMode = MelonPrefs.GetInt(Category, nameof(ArrowColorMode));
            ChainLineColorMode = MelonPrefs.GetInt(Category, nameof(ChainLineColorMode));
            ArrowWidth = MelonPrefs.GetFloat(Category, nameof(ArrowWidth));
            ArrowLength = MelonPrefs.GetFloat(Category, nameof(ArrowLength));
            EnableChainArrow = MelonPrefs.GetBool(Category, nameof(EnableChainArrow));
            ChainArrowStyle = MelonPrefs.GetInt(Category, nameof(ChainArrowStyle));
            NodeArrowLength = MelonPrefs.GetFloat(Category, nameof(NodeArrowLength));
            ChainArrowMinPitchDistance = MelonPrefs.GetFloat(Category, nameof(ChainArrowMinPitchDistance));
            ChainArrowMaxSimultaneous = MelonPrefs.GetInt(Category, nameof(ChainArrowMaxSimultaneous));
            ChainSustainLook = MelonPrefs.GetInt(Category, nameof(ChainSustainLook));
            ParticleKillerEnabled = MelonPrefs.GetBool(Category, nameof(ParticleKillerEnabled));
            ParticleKillerKillCPUParticles = MelonPrefs.GetBool(Category, nameof(ParticleKillerKillCPUParticles));
            ParticleKillerParticleCount = MelonPrefs.GetInt(Category, nameof(ParticleKillerParticleCount));
            ExShockwave = MelonPrefs.GetBool(Category, nameof(ExShockwave));
            ExLowHealthVisual = MelonPrefs.GetBool(Category, nameof(ExLowHealthVisual));
            ExStreakVisual = MelonPrefs.GetBool(Category, nameof(ExStreakVisual));
            ExStreakIntensity = UnityEngine.Mathf.Clamp01(MelonPrefs.GetFloat(Category, nameof(ExStreakIntensity)));
            ExLowHealthIntensity = UnityEngine.Mathf.Clamp01(MelonPrefs.GetFloat(Category, nameof(ExLowHealthIntensity)));
            DisableMenuGrab = MelonPrefs.GetBool(Category, nameof(DisableMenuGrab));
            TrippyMenuEnabled = MelonPrefs.GetBool(Category, nameof(TrippyMenuEnabled));
            PurpleMenuEnabled = MelonPrefs.GetBool(Category, nameof(PurpleMenuEnabled));
            TrippyMenuSpeed = MelonPrefs.GetFloat(Category, nameof(TrippyMenuSpeed));
            ScrollSpeedMultiplier = MelonPrefs.GetFloat(Category, nameof(ScrollSpeedMultiplier));
            ArrowScrollRows = MelonPrefs.GetFloat(Category, nameof(ArrowScrollRows));
            ArrowJumpToEnds = MelonPrefs.GetBool(Category, nameof(ArrowJumpToEnds));
            HideScoreData = MelonPrefs.GetBool(Category, nameof(HideScoreData));
            FirstPlayBlind = MelonPrefs.GetBool(Category, nameof(FirstPlayBlind));
            WrapSongList = MelonPrefs.GetBool(Category, nameof(WrapSongList));
            GoldCommunityMapSongs = MelonPrefs.GetBool(Category, nameof(GoldCommunityMapSongs));
            MenuAimAssist = MelonPrefs.GetBool(Category, nameof(MenuAimAssist));
            MenuAimAssistWindowMs = MelonPrefs.GetFloat(Category, nameof(MenuAimAssistWindowMs));
            OptionsBackToSongList = MelonPrefs.GetBool(Category, nameof(OptionsBackToSongList));
            PracticeModeMinimizeButtonEnabled = MelonPrefs.GetBool(Category, nameof(PracticeModeMinimizeButtonEnabled));
            RandomSongScope = MelonPrefs.GetInt(Category, nameof(RandomSongScope));
            StartingSort = MelonPrefs.GetString(Category, nameof(StartingSort));
            if (string.IsNullOrEmpty(StartingSort)) StartingSort = "Default";
            MenuMusic = ExScoringMod.MenuMusic.Clamp(MelonPrefs.GetInt(Category, nameof(MenuMusic)));
            MenuMusicVolume = Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(MenuMusicVolume)), 0f, 100f);
            SongPreviewVolume = Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(SongPreviewVolume)), 0f, 100f);
            NormalizeSongVolume = MelonPrefs.GetBool(Category, nameof(NormalizeSongVolume));
            NormalizeTargetLufs = Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(NormalizeTargetLufs)), -20f, -10f);
            LanguageOverride = ExScoringMod.LanguageOverride.ClampValue(MelonPrefs.GetInt(Category, nameof(LanguageOverride)));
            MaxRunsPerSong = MelonPrefs.GetInt(Category, nameof(MaxRunsPerSong));
            MaxRunDataSizeMB = MelonPrefs.GetFloat(Category, nameof(MaxRunDataSizeMB));
            EnableRunDataSaving = MelonPrefs.GetBool(Category, nameof(EnableRunDataSaving));
            ShowStatsOnFail = MelonPrefs.GetBool(Category, nameof(ShowStatsOnFail));
            SaveFailedRunData = MelonPrefs.GetBool(Category, nameof(SaveFailedRunData));
            SongCacheEnabled = MelonPrefs.GetBool(Category, nameof(SongCacheEnabled));
            CommunityMapsOptInAsked = MelonPrefs.GetBool(Category, nameof(CommunityMapsOptInAsked));
            // Opt in: stays off until the player answers the Main page question (CommunityMapsOptInPrompt),
            // even if an older build saved it as on.
            AutoDownloadCommunityMaps = CommunityMapsOptInAsked && MelonPrefs.GetBool(Category, nameof(AutoDownloadCommunityMaps));
            LatestMaudicaPageSize = ClampLatestMaudicaPageSize(MelonPrefs.GetInt(Category, nameof(LatestMaudicaPageSize)));
            ShowServerCampaigns = MelonPrefs.GetBool(Category, nameof(ShowServerCampaigns));
            ExScorePopupSize = MelonPrefs.GetFloat(Category, nameof(ExScorePopupSize));
            ExScorePopupOpacity = MelonPrefs.GetFloat(Category, nameof(ExScorePopupOpacity));
            ExScorePopupAbbreviated = MelonPrefs.GetBool(Category, nameof(ExScorePopupAbbreviated));
            ExScorePopupSustainOffset = ClampSustainPopupOffset(MelonPrefs.GetFloat(Category, nameof(ExScorePopupSustainOffset)));
            SearchKeyboardPosX = MelonPrefs.GetFloat(Category, nameof(SearchKeyboardPosX));
            SearchKeyboardPosY = MelonPrefs.GetFloat(Category, nameof(SearchKeyboardPosY));
            SearchKeyboardPosZ = MelonPrefs.GetFloat(Category, nameof(SearchKeyboardPosZ));
            SearchKeyboardTilt = MelonPrefs.GetFloat(Category, nameof(SearchKeyboardTilt));
            EitherHandColorR = Mathf.Clamp01(MelonPrefs.GetFloat(Category, nameof(EitherHandColorR)));
            EitherHandColorG = Mathf.Clamp01(MelonPrefs.GetFloat(Category, nameof(EitherHandColorG)));
            EitherHandColorB = Mathf.Clamp01(MelonPrefs.GetFloat(Category, nameof(EitherHandColorB)));
            OverrideMeleeColor = MelonPrefs.GetBool(Category, nameof(OverrideMeleeColor));

            ApiKey = MelonPrefs.GetString(Category, nameof(ApiKey));
            EnableScoreUpload = MelonPrefs.GetBool(Category, nameof(EnableScoreUpload));
            ScoreUploadUserConfigured = MelonPrefs.GetBool(Category, nameof(ScoreUploadUserConfigured));
            TotalLeaderboardListId = MelonPrefs.GetString(Category, nameof(TotalLeaderboardListId));
            TotalLeaderboardDifficulty = MelonPrefs.GetString(Category, nameof(TotalLeaderboardDifficulty));

            EnableOnlinePlay = MelonPrefs.GetBool(Category, nameof(EnableOnlinePlay));
            ShowOtherPlayers = MelonPrefs.GetBool(Category, nameof(ShowOtherPlayers));
            ShowPlayerNames = MelonPrefs.GetBool(Category, nameof(ShowPlayerNames));
            ShowCustomAvatars = MelonPrefs.GetBool(Category, nameof(ShowCustomAvatars));
            FadeBlockingPlatforms = MelonPrefs.GetBool(Category, nameof(FadeBlockingPlatforms));
            DimUnreadyPlatforms = MelonPrefs.GetBool(Category, nameof(DimUnreadyPlatforms));
            AutoDownloadSongs = MelonPrefs.GetBool(Category, nameof(AutoDownloadSongs));
            HeadshotEffects = MelonPrefs.GetBool(Category, nameof(HeadshotEffects));
            HeadshotSounds = MelonPrefs.GetBool(Category, nameof(HeadshotSounds));
            AllowSpectators = MelonPrefs.GetBool(Category, nameof(AllowSpectators));
            RecordGameplay = MelonPrefs.GetBool(Category, nameof(RecordGameplay));
            SpectatorAudioOverPreviews = MelonPrefs.GetBool(Category, nameof(SpectatorAudioOverPreviews));
            SpectatorVolume = Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(SpectatorVolume)), 0f, 100f);
            LobbySongPreview = MelonPrefs.GetBool(Category, nameof(LobbySongPreview));
            SongChangeSound = MelonPrefs.GetBool(Category, nameof(SongChangeSound));
            StreamerMode = MelonPrefs.GetBool(Category, nameof(StreamerMode));
            LobbySongPreviewVolume = MelonPrefs.GetFloat(Category, nameof(LobbySongPreviewVolume));
            if (LobbySongPreviewVolume > 10f) LobbySongPreviewVolume = 10f;

            DisableThrowing = MelonPrefs.GetBool(Category, nameof(DisableThrowing));
            UncapThrowDistance = MelonPrefs.GetBool(Category, nameof(UncapThrowDistance));
            ThrowSpeed = UnityEngine.Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(ThrowSpeed)), 25f, 300f);
            MaxThrowDistance = UnityEngine.Mathf.Clamp(MelonPrefs.GetFloat(Category, nameof(MaxThrowDistance)), 1f, 15f);

            DebugLogs = MelonPrefs.GetBool(Category, nameof(DebugLogs));
            ShowNativeTimingGraph = MelonPrefs.GetBool(Category, nameof(ShowNativeTimingGraph));
        }

        public static void UpdateEnableOnlinePlay(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(EnableOnlinePlay), value);
            EnableOnlinePlay = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateShowOtherPlayers(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ShowOtherPlayers), value);
            ShowOtherPlayers = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateShowPlayerNames(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ShowPlayerNames), value);
            ShowPlayerNames = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateShowCustomAvatars(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ShowCustomAvatars), value);
            ShowCustomAvatars = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateFadeBlockingPlatforms(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(FadeBlockingPlatforms), value);
            FadeBlockingPlatforms = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateDimUnreadyPlatforms(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DimUnreadyPlatforms), value);
            DimUnreadyPlatforms = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateAutoDownloadSongs(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(AutoDownloadSongs), value);
            AutoDownloadSongs = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateHeadshotEffects(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(HeadshotEffects), value);
            HeadshotEffects = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateHeadshotSounds(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(HeadshotSounds), value);
            HeadshotSounds = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateRecordGameplay(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(RecordGameplay), value);
            RecordGameplay = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateAllowSpectators(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(AllowSpectators), value);
            AllowSpectators = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSpectatorVolume(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 100f) value = 100f;
            MelonPrefs.SetFloat(Category, nameof(SpectatorVolume), value);
            SpectatorVolume = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSpectatorAudioOverPreviews(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(SpectatorAudioOverPreviews), value);
            SpectatorAudioOverPreviews = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateLobbySongPreview(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(LobbySongPreview), value);
            LobbySongPreview = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSongChangeSound(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(SongChangeSound), value);
            SongChangeSound = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateStreamerMode(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(StreamerMode), value);
            StreamerMode = value;
            MelonPrefs.SaveConfig();
        }

        /// <summary>The lobby song preview volume (0..10): the saved value, or the current Music Level
        /// while it has never been set.</summary>
        public static float GetLobbySongPreviewVolume()
        {
            if (LobbySongPreviewVolume < 0f) return MpLobbyPreview.GetMusicLevel();
            return LobbySongPreviewVolume;
        }

        /// <summary>Saves the lobby song preview volume (0..10). A negative value (the slider's reset)
        /// goes back to following the Music Level.</summary>
        public static void UpdateLobbySongPreviewVolume(float value)
        {
            if (value < 0f) value = -1f;
            else if (value > 10f) value = 10f;
            MelonPrefs.SetFloat(Category, nameof(LobbySongPreviewVolume), value);
            LobbySongPreviewVolume = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateDisableThrowing(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DisableThrowing), value);
            DisableThrowing = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateUncapThrowDistance(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(UncapThrowDistance), value);
            UncapThrowDistance = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateThrowSpeed(float value)
        {
            value = UnityEngine.Mathf.Clamp(value, 25f, 300f);
            MelonPrefs.SetFloat(Category, nameof(ThrowSpeed), value);
            ThrowSpeed = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMaxThrowDistance(float value)
        {
            value = UnityEngine.Mathf.Clamp(value, 1f, 15f);
            MelonPrefs.SetFloat(Category, nameof(MaxThrowDistance), value);
            MaxThrowDistance = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateDebugLogs(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DebugLogs), value);
            DebugLogs = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateShowNativeTimingGraph(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ShowNativeTimingGraph), value);
            ShowNativeTimingGraph = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExScorePopupSize(float value)
        {
            if (value < 10f) value = 10f;
            if (value > 100f) value = 100f;
            MelonPrefs.SetFloat(Category, nameof(ExScorePopupSize), value);
            ExScorePopupSize = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExScorePopupOpacity(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 100f) value = 100f;
            MelonPrefs.SetFloat(Category, nameof(ExScorePopupOpacity), value);
            ExScorePopupOpacity = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExScorePopupAbbreviated(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ExScorePopupAbbreviated), value);
            ExScorePopupAbbreviated = value;
            MelonPrefs.SaveConfig();
        }

        private static float ClampSustainPopupOffset(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value)) return ExScorePopupSustainOffsetDefault;
            return Mathf.Clamp(value, 0f, 6f);
        }

        public static void UpdateExScorePopupSustainOffset(float value)
        {
            value = ClampSustainPopupOffset(value);
            MelonPrefs.SetFloat(Category, nameof(ExScorePopupSustainOffset), value);
            ExScorePopupSustainOffset = value;
            MelonPrefs.SaveConfig();
        }

        public static void SetScoringType(bool ex)
        {
            MelonPrefs.SetBool(Category, nameof(ExType), ex);
            MelonPrefs.SetBool(Category, nameof(AudicaType), !ex);
            ExType = ex;
            AudicaType = !ex;
            MelonPrefs.SaveConfig();

            // Song-list rows already bound to a song won't otherwise pick up the new scoring type
            // until they land on a DIFFERENT song — VirtualSongList's pooled rows skip Init() when
            // re-bound to the same song, and nothing is actually bound while the Options overlay is
            // open, so a currently-bound-items-only refresh has nothing to act on in the common case
            // (folder collapses behind Options, then reopens to the exact same songs). Clearing
            // every pooled row's remembered binding first means that reopen re-Inits for real; the
            // refresh below then covers the (rarer) case where rows are still bound right now.
            VirtualSongList.InvalidateAllBoundSongs();
            ExScoring.RefreshAllVisibleSongRowScores();
            ExScoring.SyncLeaderboardButtonVisibility();

            // Keep the Main page's Audica Mode / EX Mode buttons in step (no-op if not created yet).
            ModeButtons.Refresh();

            // Online play: the lobby shows each player's scoring mode.
            MpGameplay.OnScoringTypeChanged(ex);
        }

        public static void UpdateHideScoreData(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(HideScoreData), value);
            HideScoreData = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateFirstPlayBlind(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(FirstPlayBlind), value);
            FirstPlayBlind = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMenuAimAssist(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(MenuAimAssist), value);
            MenuAimAssist = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMenuAimAssistWindowMs(float value)
        {
            if (value < 30f) value = 30f;
            if (value > 200f) value = 200f;
            MelonPrefs.SetFloat(Category, nameof(MenuAimAssistWindowMs), value);
            MenuAimAssistWindowMs = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateOptionsBackToSongList(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(OptionsBackToSongList), value);
            OptionsBackToSongList = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateWrapSongList(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(WrapSongList), value);
            WrapSongList = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateGoldCommunityMapSongs(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(GoldCommunityMapSongs), value);
            GoldCommunityMapSongs = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdatePracticeModeMinimizeButtonEnabled(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(PracticeModeMinimizeButtonEnabled), value);
            PracticeModeMinimizeButtonEnabled = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateRandomSongScope(int value)
        {
            MelonPrefs.SetInt(Category, nameof(RandomSongScope), value);
            RandomSongScope = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateStartingSort(string value)
        {
            if (string.IsNullOrEmpty(value)) value = "Default";
            MelonPrefs.SetString(Category, nameof(StartingSort), value);
            StartingSort = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMenuMusic(int value)
        {
            value = ExScoringMod.MenuMusic.Clamp(value);
            MelonPrefs.SetInt(Category, nameof(MenuMusic), value);
            MenuMusic = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMenuMusicVolume(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 100f) value = 100f;
            MelonPrefs.SetFloat(Category, nameof(MenuMusicVolume), value);
            MenuMusicVolume = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSongPreviewVolume(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 100f) value = 100f;
            MelonPrefs.SetFloat(Category, nameof(SongPreviewVolume), value);
            SongPreviewVolume = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateNormalizeSongVolume(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(NormalizeSongVolume), value);
            NormalizeSongVolume = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateNormalizeTargetLufs(float value)
        {
            if (value < -20f) value = -20f;
            if (value > -10f) value = -10f;
            MelonPrefs.SetFloat(Category, nameof(NormalizeTargetLufs), value);
            NormalizeTargetLufs = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateLanguageOverride(int value)
        {
            value = ExScoringMod.LanguageOverride.ClampValue(value);
            MelonPrefs.SetInt(Category, nameof(LanguageOverride), value);
            LanguageOverride = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateShowStatsOnFail(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ShowStatsOnFail), value);
            ShowStatsOnFail = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateArrowScrollRows(float value)
        {
            if (value < 1f) value = 1f;
            if (value > 20f) value = 20f;
            MelonPrefs.SetFloat(Category, nameof(ArrowScrollRows), value);
            ArrowScrollRows = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateArrowJumpToEnds(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ArrowJumpToEnds), value);
            ArrowJumpToEnds = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateScrollSpeedMultiplier(float value)
        {
            if (value < 0.1f) value = 0.1f;
            if (value > 10f) value = 10f;
            MelonPrefs.SetFloat(Category, nameof(ScrollSpeedMultiplier), value);
            ScrollSpeedMultiplier = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMaxRunsPerSong(int value)
        {
            MelonPrefs.SetInt(Category, nameof(MaxRunsPerSong), value);
            MaxRunsPerSong = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMaxRunDataSizeMB(float value)
        {
            MelonPrefs.SetFloat(Category, nameof(MaxRunDataSizeMB), value);
            MaxRunDataSizeMB = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateLatestMaudicaPageSize(int value)
        {
            value = ClampLatestMaudicaPageSize(value);
            MelonPrefs.SetInt(Category, nameof(LatestMaudicaPageSize), value);
            LatestMaudicaPageSize = value;
            MelonPrefs.SaveConfig();
        }

        /// <summary>Keeps the Latest Maudica page size in the supported 14–100 range.</summary>
        private static int ClampLatestMaudicaPageSize(int value)
        {
            if (value < 14) return 14;
            if (value > 100) return 100;
            return value;
        }

        public static void UpdateEnableRunDataSaving(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(EnableRunDataSaving), value);
            EnableRunDataSaving = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSongCacheEnabled(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(SongCacheEnabled), value);
            SongCacheEnabled = value;
            MelonPrefs.SaveConfig();
        }

        /// <summary>Also marks the opt-in question as answered: any explicit choice counts.</summary>
        public static void UpdateAutoDownloadCommunityMaps(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(AutoDownloadCommunityMaps), value);
            MelonPrefs.SetBool(Category, nameof(CommunityMapsOptInAsked), true);
            AutoDownloadCommunityMaps = value;
            CommunityMapsOptInAsked = true;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateApiKey(string value)
        {
            value = value ?? "";
            MelonPrefs.SetString(Category, nameof(ApiKey), value);
            ApiKey = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateTotalLeaderboardListId(string value)
        {
            value = value ?? "";
            MelonPrefs.SetString(Category, nameof(TotalLeaderboardListId), value);
            TotalLeaderboardListId = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateTotalLeaderboardDifficulty(string value)
        {
            value = string.IsNullOrEmpty(value) ? "Expert" : value;
            MelonPrefs.SetString(Category, nameof(TotalLeaderboardDifficulty), value);
            TotalLeaderboardDifficulty = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateEnableScoreUpload(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(EnableScoreUpload), value);
            EnableScoreUpload = value;

            // Any write here - manual toggle or auto-enable-on-verified-key-paste - counts as
            // "configured", so the auto-enable logic never overrides a later manual choice.
            MelonPrefs.SetBool(Category, nameof(ScoreUploadUserConfigured), true);
            ScoreUploadUserConfigured = true;

            MelonPrefs.SaveConfig();
        }

        public static void UpdateShowServerCampaigns(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ShowServerCampaigns), value);
            ShowServerCampaigns = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSaveFailedRunData(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(SaveFailedRunData), value);
            SaveFailedRunData = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateParticleKillerEnabled(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ParticleKillerEnabled), value);
            ParticleKillerEnabled = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateParticleKillerKillCPUParticles(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ParticleKillerKillCPUParticles), value);
            ParticleKillerKillCPUParticles = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateParticleKillerParticleCount(int value)
        {
            MelonPrefs.SetInt(Category, nameof(ParticleKillerParticleCount), value);
            ParticleKillerParticleCount = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateDisableMenuGrab(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DisableMenuGrab), value);
            DisableMenuGrab = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateTrippyMenuEnabled(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(TrippyMenuEnabled), value);
            TrippyMenuEnabled = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExShockwave(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ExShockwave), value);
            ExShockwave = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExLowHealthVisual(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ExLowHealthVisual), value);
            ExLowHealthVisual = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExStreakVisual(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ExStreakVisual), value);
            ExStreakVisual = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExStreakIntensity(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 1f) value = 1f;
            MelonPrefs.SetFloat(Category, nameof(ExStreakIntensity), value);
            ExStreakIntensity = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateExLowHealthIntensity(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 1f) value = 1f;
            MelonPrefs.SetFloat(Category, nameof(ExLowHealthIntensity), value);
            ExLowHealthIntensity = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdatePurpleMenuEnabled(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(PurpleMenuEnabled), value);
            PurpleMenuEnabled = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateTrippyMenuSpeed(float value)
        {
            if (value < 0.1f) value = 0.1f;
            if (value > 100f) value = 100f;
            MelonPrefs.SetFloat(Category, nameof(TrippyMenuSpeed), value);
            TrippyMenuSpeed = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateEnableChainArrow(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(EnableChainArrow), value);
            EnableChainArrow = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateArrowColorMode(int value)
        {
            MelonPrefs.SetInt(Category, nameof(ArrowColorMode), value);
            ArrowColorMode = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateChainLineColorMode(int value)
        {
            MelonPrefs.SetInt(Category, nameof(ChainLineColorMode), value);
            ChainLineColorMode = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateChainSustainLook(int value)
        {
            MelonPrefs.SetInt(Category, nameof(ChainSustainLook), value);
            ChainSustainLook = value;
            MelonPrefs.SaveConfig();
        }

        /// <summary>Session only (not saved). Takes effect on the next chart load.</summary>
        public static void UpdateChainSustainTestMode(bool value)
        {
            ChainSustainTestMode = value;
        }

        public static void UpdateArrowWidth(float value)
        {
            MelonPrefs.SetFloat(Category, nameof(ArrowWidth), value);
            ArrowWidth = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateArrowLength(float value)
        {
            MelonPrefs.SetFloat(Category, nameof(ArrowLength), value);
            ArrowLength = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateChainArrowStyle(int value)
        {
            MelonPrefs.SetInt(Category, nameof(ChainArrowStyle), value);
            ChainArrowStyle = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateNodeArrowLength(float value)
        {
            MelonPrefs.SetFloat(Category, nameof(NodeArrowLength), value);
            NodeArrowLength = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateChainArrowMinPitchDistance(float value)
        {
            MelonPrefs.SetFloat(Category, nameof(ChainArrowMinPitchDistance), value);
            ChainArrowMinPitchDistance = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateChainArrowMaxSimultaneous(int value)
        {
            MelonPrefs.SetInt(Category, nameof(ChainArrowMaxSimultaneous), value);
            ChainArrowMaxSimultaneous = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateGunBeamRedirection(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DisableGunBeamRedirection), value);
            DisableGunBeamRedirection = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateForceHitSounds(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(ForceHitSounds), value);
            ForceHitSounds = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateTemporalAimAssist(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DisableTemporalAimAssist), value);
            DisableTemporalAimAssist = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateUnifyTargetSpeed(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(UnifyTargetSpeed), value);
            UnifyTargetSpeed = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateAutoRestartOnHighscoreLoss(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(AutoRestartOnHighscoreLoss), value);
            AutoRestartOnHighscoreLoss = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateDisableAutoRecenter(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DisableAutoRecenter), value);
            DisableAutoRecenter = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateTimingWindow(float value)
        {
            if (value < 0.05f) value = 0.05f;
            if (value > 1f) value = 1f;
            MelonPrefs.SetFloat(Category, nameof(TimingWindow), value);
            TimingWindow = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdatePreciseShotTiming(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(PreciseShotTiming), value);
            PreciseShotTiming = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateMineSoundDisabler(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(DisableMineSounds), value);
            DisableMineSounds = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateNoFailFailSound(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(NoFailFailSound), value);
            NoFailFailSound = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSongCount(int newCount)
        {
            MelonPrefs.SetInt(Category, nameof(LastSongCount), newCount);
            LastSongCount = newCount;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateOverrideMeleeColor(bool value)
        {
            MelonPrefs.SetBool(Category, nameof(OverrideMeleeColor), value);
            OverrideMeleeColor = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateEitherHandColor(Color color)
        {
            EitherHandColorR = Mathf.Clamp01(color.r);
            EitherHandColorG = Mathf.Clamp01(color.g);
            EitherHandColorB = Mathf.Clamp01(color.b);
            MelonPrefs.SetFloat(Category, nameof(EitherHandColorR), EitherHandColorR);
            MelonPrefs.SetFloat(Category, nameof(EitherHandColorG), EitherHandColorG);
            MelonPrefs.SetFloat(Category, nameof(EitherHandColorB), EitherHandColorB);
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSearchKeyboardPosX(float value)
        {
            if (value < -5f) value = -5f;
            if (value > 5f) value = 5f;
            MelonPrefs.SetFloat(Category, nameof(SearchKeyboardPosX), value);
            SearchKeyboardPosX = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSearchKeyboardPosY(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 5f) value = 5f;
            MelonPrefs.SetFloat(Category, nameof(SearchKeyboardPosY), value);
            SearchKeyboardPosY = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSearchKeyboardPosZ(float value)
        {
            if (value < -5f) value = -5f;
            if (value > 5f) value = 5f;
            MelonPrefs.SetFloat(Category, nameof(SearchKeyboardPosZ), value);
            SearchKeyboardPosZ = value;
            MelonPrefs.SaveConfig();
        }

        public static void UpdateSearchKeyboardTilt(float value)
        {
            if (value < 0f) value = 0f;
            if (value > 90f) value = 90f;
            MelonPrefs.SetFloat(Category, nameof(SearchKeyboardTilt), value);
            SearchKeyboardTilt = value;
            MelonPrefs.SaveConfig();
        }

        public static void EnforceMutualExclusion(string category, string identifier)
        {
            if (category != Category) return;

            switch (identifier)
            {
                case nameof(AudicaType):
                    if (MelonPrefs.GetBool(Category, nameof(AudicaType)))
                        MelonPrefs.SetBool(Category, nameof(ExType), false);
                    break;
                case nameof(ExType):
                    if (MelonPrefs.GetBool(Category, nameof(ExType)))
                        MelonPrefs.SetBool(Category, nameof(AudicaType), false);
                    break;
                case nameof(AudicaCalculation):
                    if (MelonPrefs.GetBool(Category, nameof(AudicaCalculation)))
                        MelonPrefs.SetBool(Category, nameof(LinearCalculation), false);
                    break;
                case nameof(LinearCalculation):
                    if (MelonPrefs.GetBool(Category, nameof(LinearCalculation)))
                        MelonPrefs.SetBool(Category, nameof(AudicaCalculation), false);
                    break;
            }
        }
    }
}