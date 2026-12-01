using MelonLoader;

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        // ScoreKeeperDisplayUpdate runs every frame. The texts are still set every frame (native may
        // write its own score into the same fields), but they are only built when they change: the
        // percentage string when the percentage changes, and the top score text once per song,
        // difficulty and run instead of a song ID lookup and a key string every frame
        // (claude/Chain-Lag-Findings.md).
        private static float hudPercent = float.NaN;
        private static string hudPercentText = "";

        private static string hudHighText;            // top score text, once known for:
        private static SongList.SongData hudHighSong; //   this song
        private static KataConfig.Difficulty hudHighDifficulty;
        private static string hudHighRunId;           //   and this run (a new run may have a new best)

        public static void ScoreKeeperDisplayUpdate(ScoreKeeperDisplay scoreKeeperDisplay)
        {
            if (KataConfig.I.practiceMode) return;

            float percentage = currentMaxPossibleJudgementScore > 0f
                ? GetCurrentMaxPossibleJudgementPercentage()
                : 0f;

            if (percentage != hudPercent)
            {
                hudPercent = percentage;
                hudPercentText = percentage.ToString("F2") + "%";
            }
            scoreKeeperDisplay.scoreDisplay.text = hudPercentText;

            if (scoreKeeperDisplay.highScoreDisplay != null)
                scoreKeeperDisplay.highScoreDisplay.text = GetExTopScoreDisplayTextCached();
        }

        private static string GetExTopScoreDisplayTextCached()
        {
            KataConfig.Difficulty difficulty = KataConfig.I.GetDifficulty();
            if (hudHighText != null && ReferenceEquals(hudHighSong, selectedSongData) &&
                hudHighDifficulty == difficulty && hudHighRunId == currentRunId)
                return hudHighText;

            string text = GetExTopScoreDisplayText(out bool resolved);
            if (resolved)
            {
                hudHighText = text;
                hudHighSong = selectedSongData;
                hudHighDifficulty = difficulty;
                hudHighRunId = currentRunId;
            }
            return text;
        }

        // Reuses SongListHighScoreUI's exRowScoreCache/exRowScoreEmpty/exRowScoreLoading (keyed
        // songId|difficulty) and LoadRowScoreCoroutine as-is — it already no-ops safely when there's
        // no bound song-list row, which is always the case here during gameplay. resolved is false
        // while the load is in flight.
        private static string GetExTopScoreDisplayText(out bool resolved)
        {
            resolved = true;
            if (selectedSongData == null) return "";

            string songId = CommunityMapManager.EffectiveSongID(selectedSongData.songID); // community map → its own best
            KataConfig.Difficulty difficulty = KataConfig.I.GetDifficulty();
            string key = ExRowCacheKey(songId, difficulty);

            if (exRowScoreCache.TryGetValue(key, out CachedExRowScore cached))
                return cached.judgementPercent.ToString("F2") + "%";

            if (exRowScoreEmpty.Contains(key))
                return ""; // confirmed: no saved runs for this song+difficulty

            if (!exRowScoreLoading.Contains(key))
            {
                exRowScoreLoading.Add(key);
                MelonCoroutines.Start(LoadRowScoreCoroutine(songId, difficulty, key));
            }

            resolved = false;
            return ""; // load in flight — resolves within a frame or two, picked up next Update
        }

        public static string GetPopupText(ExCue exCue)
        {
            string text = "";

            switch (exCue.behavior)
            {
                case Target.TargetBehavior.Standard:
                case Target.TargetBehavior.Horizontal:
                case Target.TargetBehavior.Vertical:
                case Target.TargetBehavior.ChainStart:
                case Target.TargetBehavior.Hold:
                    text = $"T: {GetPercentFromRaw(exCue.timing)}%\nA: {GetPercentFromRaw(exCue.aim)}%";
                    break;
                case Target.TargetBehavior.Chain:
                    text = $"A: {GetPercentFromRaw(exCue.aim)}%";
                    break;
                case Target.TargetBehavior.Melee:
                    text = $"V: {GetPercentFromRaw(exCue.velocity)}%";
                    break;
                case ChainSustain.Behavior:
                    text = $"A: {GetPercentFromRaw(exCue.aim)}%";
                    break;
            }

            if (exCue.behavior == Target.TargetBehavior.Hold || exCue.behavior == ChainSustain.Behavior)
            {
                text += $"\nS: {GetPercentFromRaw(exCue.sustainPercent)}%";
            }

            return text;
        }
    }
}