using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MelonLoader;
using Newtonsoft.Json;
using UnityEngine;

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        private static readonly string runDataDirectory = Application.dataPath.Replace("Audica_Data", "ExScoringRunData");

        private static readonly JsonSerializerSettings runDataSerializerSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.None,
            NullValueHandling = NullValueHandling.Ignore
        };

        // Behaviors that carry a meaningful spatial aim point (raw intersection/contact + aimAssist).
        private static readonly HashSet<Target.TargetBehavior> aimBehaviors = new HashSet<Target.TargetBehavior>
        {
            Target.TargetBehavior.Standard,
            Target.TargetBehavior.Vertical,
            Target.TargetBehavior.Horizontal,
            Target.TargetBehavior.ChainStart,
            Target.TargetBehavior.Hold
        };

        /// <summary>
        /// Saves the current run's raw ExCue data to its own gzip-compressed JSON file.
        /// Safe to call multiple times per run; only writes once (see runSaved).
        /// </summary>
        public static void SaveRunData(bool failed = false)
        {
            if (!Config.EnableRunDataSaving) return;
            if (runSaved) return;
            if (exCues.Count == 0) return;
            if (selectedSongData == null) return;

            runSaved = true;

            try
            {
                if (!Directory.Exists(runDataDirectory))
                {
                    Directory.CreateDirectory(runDataDirectory);
                }

                ExCueSaveData[] slimCues = exCues
                    .Where(c => c.behavior != Target.TargetBehavior.Dodge)
                    .Select(BuildExCueSaveData)
                    .ToArray();

                ScoreSaveData saveData = new ScoreSaveData
                {
                    // A community map has its own leaderboard ID, and "Title [map name]" as title.
                    songId = CommunityMapManager.EffectiveSongID(selectedSongData.songID),
                    songTitle = CommunityMapManager.EffectiveSongTitle(selectedSongData),
                    songArtist = selectedSongData.artist,
                    songMapper = CommunityMapManager.EffectiveSongMapper(selectedSongData), // empty for a community map
                    difficulty = KataConfig.I.GetDifficulty().ToString(),
                    scoringCalculation = Config.LinearCalculation ? "Linear" : "Audica",
                    platform = GetPlatformString(),
                    unixTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    failed = failed,
                    pauseCount = pauseCount,
                    exCues = slimCues,
                    // Played from a campaign: which one (null otherwise, left out of the file).
                    campaign = CampaignFolders.BuildRunCampaign(selectedSongData.songID)
                };

                string fileName = SanitizeFileName($"{saveData.songId}_{saveData.difficulty}_{saveData.unixTimestamp}") + ".json.gz";
                string filePath = Path.Combine(runDataDirectory, fileName);

                string json = JsonConvert.SerializeObject(saveData, runDataSerializerSettings);

                using (FileStream fileStream = new FileStream(filePath, FileMode.Create))
                using (GZipStream gzipStream = new GZipStream(fileStream, CompressionLevel.Optimal))
                using (StreamWriter writer = new StreamWriter(gzipStream))
                {
                    writer.Write(json);
                }

                DebugLog.Log($"[ExScoring] Saved run data to {filePath}");

                // Keep the background loader's run file index (RunDataRecalculator.cs) in sync.
                RunFileIndexAdd(fileName);

                EnforceRunDataLimits(saveData.songId, saveData.difficulty);

                // A fresh run for this song+difficulty may beat (or be) the cached "best" song-list
                // row result — drop both the cache entry and the "confirmed empty" marker so the next
                // bind re-reads from disk instead of showing a now-stale (or wrongly-empty) result.
                string rowCacheKey = saveData.songId + "|" + saveData.difficulty;
                exRowScoreCache.Remove(rowCacheKey);
                exRowScoreEmpty.Remove(rowCacheKey);
                if (saveData.campaign != null)
                {
                    // Same for that campaign's own best (the campaign views' scoped cache entry).
                    string campaignKey = ExRowCacheKey(saveData.songId, saveData.difficulty, saveData.campaign.ScopeKey());
                    exRowScoreCache.Remove(campaignKey);
                    exRowScoreEmpty.Remove(campaignKey);
                }

                // Same for the High grade / Low grade sort folders (FolderRowManager.cs).
                FolderRowManager.InvalidateGrade(saveData.songId, saveData.difficulty);
            }
            catch (Exception ex)
            {
                DebugLog.Log($"[ExScoring] Failed to save run data: {ex}");
            }
        }

        /// <summary>
        /// Reads the game's own platform detection (PlatformChooser.I.platform, used internally
        /// for leaderboards/achievements/DLC) and maps it to a plain string for save data / API
        /// use. Wrapped in its own try/catch so an interop hiccup here never costs the run save.
        /// </summary>
        internal static string GetPlatformString()
        {
            try
            {
                PlatformChooser chooser = PlatformChooser.I;
                if (chooser == null) return "Unknown";

                switch (chooser.platform)
                {
                    case PlatformChooser.PlatformType.SteamVR:
                        return "Steam";
                    case PlatformChooser.PlatformType.OculusHome:
                        return "Oculus";
                    case PlatformChooser.PlatformType.Viveport:
                        return "Viveport";
                    case PlatformChooser.PlatformType.Playstation:
                        return "Playstation";
                    default:
                        return "Unknown";
                }
            }
            catch (Exception ex)
            {
                DebugLog.Log($"[ExScoring] Failed to read platform: {ex}");
                return "Unknown";
            }
        }

        private struct ParsedRunFileName
        {
            public string songId;
            public string difficulty;
            public string timestamp;
        }

        /// <summary>
        /// Splits a run data filename (without extension) into songId/difficulty/timestamp.
        /// Parses from the right since songId may itself contain underscores - only the last
        /// two tokens (difficulty, timestamp) have a fixed, known shape.
        /// </summary>
        private static ParsedRunFileName ParseRunFileName(string fileName)
        {
            // Strip both the ".gz" and ".json" extensions.
            string nameNoExt = Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(fileName));
            string[] parts = nameNoExt.Split('_');
            if (parts.Length < 3) return new ParsedRunFileName();

            string timestamp = parts[parts.Length - 1];
            string difficulty = parts[parts.Length - 2];
            string songId = string.Join("_", parts.Take(parts.Length - 2));
            return new ParsedRunFileName { songId = songId, difficulty = difficulty, timestamp = timestamp };
        }

        /// <summary>
        /// Trims old run data files: first down to Config.MaxRunsPerSong for this
        /// song+difficulty, then (across all songs) down to Config.MaxRunDataSizeMB total.
        /// Oldest files (by last write time) are deleted first in both passes.
        /// </summary>
        private static void EnforceRunDataLimits(string songId, string difficulty)
        {
            try
            {
                string sanitizedSongId = SanitizeFileName(songId);
                string sanitizedDifficulty = SanitizeFileName(difficulty);

                List<FileInfo> songFiles = Directory.GetFiles(runDataDirectory, "*.json.gz")
                    .Select(f => new FileInfo(f))
                    .Where(f =>
                    {
                        var parsed = ParseRunFileName(f.Name);
                        return parsed.songId == sanitizedSongId && parsed.difficulty == sanitizedDifficulty;
                    })
                    .OrderBy(f => f.LastWriteTimeUtc)
                    .ToList();

                int maxRuns = Config.MaxRunsPerSong;
                while (songFiles.Count > maxRuns)
                {
                    DeleteRunFile(songFiles[0]);
                    songFiles.RemoveAt(0);
                }

                long maxBytes = (long)(Config.MaxRunDataSizeMB * 1024 * 1024);
                List<FileInfo> allFiles = Directory.GetFiles(runDataDirectory, "*.json.gz")
                    .Select(f => new FileInfo(f))
                    .OrderBy(f => f.LastWriteTimeUtc)
                    .ToList();

                long totalBytes = allFiles.Sum(f => f.Length);
                int i = 0;
                while (totalBytes > maxBytes && i < allFiles.Count)
                {
                    totalBytes -= allFiles[i].Length;
                    DeleteRunFile(allFiles[i]);
                    i++;
                }
            }
            catch (Exception ex)
            {
                DebugLog.Log($"[ExScoring] Failed to enforce run data limits: {ex}");
            }
        }

        private static void DeleteRunFile(FileInfo file)
        {
            try
            {
                file.Delete();
                RunFileIndexRemove(file.Name); // keep the run file index (RunDataRecalculator.cs) in sync
                DebugLog.Log($"[ExScoring] Deleted old run data file: {file.Name}");
            }
            catch (Exception ex)
            {
                DebugLog.Log($"[ExScoring] Failed to delete run data file {file.Name}: {ex}");
            }
        }

        /// <summary>
        /// Maps a live ExCue to the slim on-disk record, including only the fields
        /// relevant to its behavior. Assumes Dodge cues have already been filtered out.
        /// </summary>
        private static ExCueSaveData BuildExCueSaveData(ExCue cue)
        {
            ExCueSaveData data = new ExCueSaveData
            {
                behavior = cue.behavior,
                handType = cue.handType,
                tick = cue.tick,
                health = cue.health,
                miss = cue.miss
            };

            if (cue.miss)
            {
                if (cue.behavior == Target.TargetBehavior.Chain || cue.behavior == ChainSustain.Behavior)
                {
                    // Chart-structural, not performance-derived — needs to be saved even on a
                    // miss so recalculation can still tell a missed chain tail apart from a
                    // missed mid-chain link (see GetMaxJudgementScoreForSavedCue).
                    data.isChainTail = cue.isChainTail;
                }

                if (cue.hasMissAimData)
                {
                    data.hasMissAimData = true;
                    data.intersectionPoint = new Vector3Data(cue.intersectionPoint);
                    data.contactPos = new Vector3Data(cue.contactPos);
                    data.contactRotation = new QuaternionData(cue.contactRotation);
                }
                return data;
            }

            if (aimBehaviors.Contains(cue.behavior))
            {
                data.timingMs = cue.timingMs;
                data.intersectionPoint = new Vector3Data(cue.intersectionPoint);
                data.contactPos = new Vector3Data(cue.contactPos);
                data.contactRotation = new QuaternionData(cue.contactRotation);
                data.aimAssist = cue.aimAssist;
            }

            if (cue.behavior == Target.TargetBehavior.Hold)
            {
                data.sustainPercent = cue.sustainPercent;
            }

            if (cue.behavior == Target.TargetBehavior.Chain)
            {
                data.aim = cue.aim;
                data.isChainTail = cue.isChainTail;
                data.chainAverage = cue.chainAverage;
            }

            if (cue.behavior == Target.TargetBehavior.Melee)
            {
                data.velocity = cue.velocity;
            }

            // Chain sustain: a chain tail's data plus its sustain. No timing / shot aim point.
            if (cue.behavior == ChainSustain.Behavior)
            {
                data.aim = cue.aim;
                data.isChainTail = true;
                data.chainAverage = cue.chainAverage;
                data.sustainPercent = cue.sustainPercent;
            }

            return data;
        }

        private static string SanitizeFileName(string name)
        {
            char[] invalidChars = Path.GetInvalidFileNameChars();
            return new string(name.Where(c => !invalidChars.Contains(c)).ToArray());
        }
    }
}