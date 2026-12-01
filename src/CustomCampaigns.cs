using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Harmony;
using MelonLoader;
using Newtonsoft.Json;
using UnhollowerBaseLib;
using UnityEngine;

namespace ExScoringMod
{
    /// <summary>
    /// Custom campaigns made for Continuum's CustomCampaign mod (see claude/Custom-Campaigns.md).
    ///
    /// EX reads the old <c>Mods/CustomCampaigns/&lt;folder&gt;/*.campaign</c> files (never writes
    /// them) and plays them through the same song-list folders as the official campaign
    /// (CampaignFolders). While a custom campaign is picked, its tiers are swapped into
    /// CampaignStructure.campaigns, so stars, story pages, challenges and unlock popups stay
    /// native; the official campaigns are put back when the campaign levels are left.
    ///
    /// Progress lives in UserData/ExScoring_CustomCampaigns.json (imported once from the
    /// .campaign file), never in the game's campaign save: the native save and load are blocked
    /// while a custom campaign is swapped in.
    ///
    /// Rewards work like CustomCampaign: arena and gun files are decoded and copied into place at
    /// startup but stay locked in Options until earned; a reward song is copied to Downloads when
    /// earned and added to the song list like an in-game download.
    /// </summary>
    internal static class CustomCampaigns
    {
        private const string Tag = "[CustomCampaign] ";
        private const string RewardPrefix = "excc|";
        private const int TokenBase = 0x3F000000;

        // ══════════════════════════════════════════════════════════════════════
        //  .campaign file format (CustomCampaign 1.0.2), read only
        // ══════════════════════════════════════════════════════════════════════

        internal sealed class FileCampaign
        {
            public string Name;
            public string Creator;
            public List<FileTier> Tiers;
        }

        internal sealed class FileTier
        {
            public string Name;
            public string StoryText;
            public List<FileUnlock> Unlocks;
            public int RequiredStars;
            public bool HasDisplayedStory;
            public int Index;
            public List<FileSong> Songs;
            public string NonUnlockArena;
        }

        internal sealed class FileSong
        {
            public string FileName;
            public List<string> Modifiers;
            public int ExpertStarCount;
            public int AdvancedStarCount;
            public int StandardStarCount;
            public int BeginnerStarCount;
            public int Index;
            public bool AllowAuthorableModifiers = true;
            public bool IsFinaleSong;
            public FileSongData Data;
        }

        internal sealed class FileSongData
        {
            public string ID;
            public bool Expert;
            public bool Advanced;
            public bool Standard;
            public bool Beginner;
        }

        internal sealed class FileUnlock
        {
            public int Type;               // 0 Song, 1 Gun, 2 Arena, 3 None
            public string CrypticName;
            public bool IsUnlockedByDefault;
            public bool Unlocked;
            public string FileName1;
            public string FileName2;
            public string FileName3;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Runtime model
        // ══════════════════════════════════════════════════════════════════════

        internal enum RewardType { Song = 0, Gun = 1, Arena = 2 }

        internal sealed class Campaign
        {
            public string key;            // "Name — Creator", the save key
            public string name;
            public string creator;
            public string folder;
            public int number;            // load order, for the text tokens
            public List<Tier> tiers = new List<Tier>();
            public readonly bool[] hasDifficulty = new bool[4]; // by KataConfig.Difficulty
            public CampaignFolders.CampaignSource source;
            public FileCampaign file;     // for the one-time progress import
        }

        internal sealed class Tier
        {
            public int index;
            public string name;
            public string story;
            public int requiredStars;
            public string nonUnlockArena;
            public List<Song> songs = new List<Song>();
            public List<Reward> rewards = new List<Reward>();
            public Loc.Token nameToken;
            public Loc.Token storyToken;
        }

        internal sealed class Song
        {
            public int index;
            public string fileName;       // "TheLastElder-Wolf.audica"
            public string dataId;         // Data.ID from the file
            public List<GameplayModifiers.Modifier> challenges = new List<GameplayModifiers.Modifier>();
            public bool allowAuthorableModifiers = true;
            public string songID;         // resolved against the song list, null when not installed
            public Reward rewardFrom;     // set when this song is another tier's reward song
        }

        internal sealed class Reward
        {
            public Campaign campaign;
            public Tier tier;
            public int slot;
            public RewardType type;
            public string name;           // decoded: "retrograde", "ElderFlame", "Manifest-AudicaModdingGroup"
            public bool unlockedByDefault;
            public readonly List<KeyValuePair<string, string>> files = new List<KeyValuePair<string, string>>(); // source path → decoded file name
            public string Id => RewardPrefix + campaign.key + "|" + tier.index + "|" + slot;
            public string SaveId => tier.index + ":" + slot;

            public string DisplayName
            {
                get
                {
                    string n = name ?? "";
                    if (type == RewardType.Song)
                    {
                        int dash = n.LastIndexOf('-');
                        if (dash > 0) n = n.Substring(0, dash);
                    }
                    if (n.Length > 0 && char.IsLower(n[0])) n = char.ToUpperInvariant(n[0]) + n.Substring(1);
                    return n;
                }
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Progress save (UserData/ExScoring_CustomCampaigns.json)
        // ══════════════════════════════════════════════════════════════════════

        private sealed class SaveFile
        {
            public int version = 1;
            public Dictionary<string, CampaignProgress> campaigns = new Dictionary<string, CampaignProgress>();
        }

        private sealed class CampaignProgress
        {
            public bool imported;
            public Dictionary<string, DifficultyProgress> difficulties = new Dictionary<string, DifficultyProgress>();
            public List<string> unlocked = new List<string>(); // Reward.SaveId
        }

        private sealed class DifficultyProgress
        {
            public Dictionary<string, int> stars = new Dictionary<string, int>(); // song file name → stars
            public List<int> storySeen = new List<int>();                         // tier indexes
        }

        // ══════════════════════════════════════════════════════════════════════
        //  State
        // ══════════════════════════════════════════════════════════════════════

        private static readonly List<Campaign> campaigns = new List<Campaign>();
        private static bool loaded;
        private static SaveFile save = new SaveFile();
        private static readonly Dictionary<int, string> tokenTexts = new Dictionary<int, string>();

        // Swap state: the custom campaign in CampaignStructure.campaigns, and the official array.
        private static Campaign injected;
        private static Il2CppReferenceArray<CampaignStructure.Campaign> officialCampaigns;
        private static readonly Dictionary<CampaignStructure.UnlockType, string> officialUnlockNames =
            new Dictionary<CampaignStructure.UnlockType, string>();
        private static bool evaluatingOfficial;

        // Reward songs copied to Downloads, added to the song list on the next menu visit.
        private static readonly List<string> pendingSongFiles = new List<string>();

        // Song list → songID by file name, rebuilt when the song count changes.
        private static readonly Dictionary<string, string> songIdByFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> knownSongIds = new HashSet<string>();
        private static int songMapCount = -1;

        private static string GameRoot => Directory.GetParent(Application.dataPath).FullName;
        private static string CampaignsDir => Path.Combine(GameRoot, "Mods", "CustomCampaigns");
        private static string ArenasDir => Path.Combine(GameRoot, "Mods", "Arenas");
        private static string GunsDir => Path.Combine(GameRoot, "customization", "gun");
        private static string SaveFilePath => Path.Combine(GameRoot, "UserData", "ExScoring_CustomCampaigns.json");

        public static Campaign Injected => injected;
        public static bool IsInjected => injected != null;

        // ══════════════════════════════════════════════════════════════════════
        //  Startup
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>From Main.OnApplicationStart: read the campaigns and put reward arenas and guns in place.</summary>
        public static void Init()
        {
            try
            {
                if (MelonHandler.Mods.Any(m => m.Info != null && m.Info.Name == "CustomCampaign"))
                    DebugLog.Log(Tag + "WARNING: the CustomCampaign mod is installed. EX plays custom campaigns itself; remove CustomCampaign.dll from Mods to avoid both handling them.");
            }
            catch { }

            EnsureLoaded();
            InstallArenaAndGunFiles();
            PatchGunSelection();
        }

        private static void EnsureLoaded()
        {
            if (loaded) return;
            loaded = true;
            LoadSave();
            LoadCampaignFiles();
            foreach (Campaign c in campaigns) ImportOnce(c);
            WriteSave();
        }

        /// <summary>Mods/CustomCampaigns, where every campaign folder lives (ServerCampaigns downloads into it).</summary>
        internal static string CampaignsDirectory => CampaignsDir;

        /// <summary>
        /// Reads every campaign folder again (a campaign was downloaded or updated by
        /// ServerCampaigns). The official campaign is swapped back in first, since campaign
        /// numbers (and so the tier text tokens) can change. New campaigns get their one-time
        /// progress import; progress itself is keyed by name and creator, so it survives an update.
        /// Then arena and gun files are put in place (ArenaLoader reloads when an arena was added).
        /// </summary>
        public static void Reload()
        {
            Restore();
            if (!loaded)
            {
                EnsureLoaded();
            }
            else
            {
                tokenTexts.Clear();
                LoadCampaignFiles();
                foreach (Campaign c in campaigns) ImportOnce(c);
                WriteSave();
            }
            songMapCount = -1;
            InstallArenaAndGunFiles();
            DebugLog.Log(Tag + "campaigns reloaded");
        }

        /// <summary>The game's own campaign array, even while a custom campaign is swapped in.</summary>
        public static Il2CppReferenceArray<CampaignStructure.Campaign> OfficialCampaignArray()
        {
            if (officialCampaigns != null) return officialCampaigns;
            CampaignStructure cs = CampaignStructure.I;
            return cs != null ? cs.campaigns : null;
        }

        public static List<Campaign> All
        {
            get
            {
                EnsureLoaded();
                return campaigns;
            }
        }

        private static void LoadCampaignFiles()
        {
            campaigns.Clear();
            try
            {
                if (!Directory.Exists(CampaignsDir)) return;
                foreach (string dir in Directory.GetDirectories(CampaignsDir).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                {
                    foreach (string file in Directory.GetFiles(dir, "*.campaign"))
                    {
                        Campaign c = LoadCampaignFile(file, dir);
                        if (c == null) continue;
                        if (campaigns.Any(o => o.key == c.key))
                        {
                            DebugLog.Log(Tag + "skipping " + file + ": another campaign is already called " + c.key);
                            continue;
                        }
                        c.number = campaigns.Count;
                        RegisterTokens(c);
                        campaigns.Add(c);
                    }
                }
                DebugLog.Log(Tag + "loaded " + campaigns.Count + " custom campaign(s)");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "reading " + CampaignsDir + " failed: " + e.Message);
            }
        }

        private static Campaign LoadCampaignFile(string path, string dir)
        {
            FileCampaign f;
            try
            {
                f = JsonConvert.DeserializeObject<FileCampaign>(File.ReadAllText(path));
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't read " + Path.GetFileName(path) + " (invalid JSON?): " + e.Message);
                return null;
            }
            if (f == null || f.Tiers == null || f.Tiers.Count == 0) return null;

            var c = new Campaign
            {
                name = string.IsNullOrEmpty(f.Name) ? Path.GetFileNameWithoutExtension(path) : f.Name,
                creator = f.Creator ?? "",
                folder = dir,
                file = f
            };
            c.key = (c.name + " — " + c.creator).Replace("|", "/");

            for (int d = 0; d < 4; d++) c.hasDifficulty[d] = true;

            List<FileTier> fileTiers = f.Tiers.OrderBy(t => t.Index).ToList();
            for (int t = 0; t < fileTiers.Count; t++)
            {
                FileTier ft = fileTiers[t];
                var tier = new Tier
                {
                    index = t,
                    name = string.IsNullOrEmpty(ft.Name) ? "Tier " + (t + 1) : ft.Name,
                    story = ft.StoryText ?? "",
                    requiredStars = Math.Max(0, ft.RequiredStars),
                    nonUnlockArena = ft.NonUnlockArena ?? ""
                };

                if (ft.Songs != null)
                {
                    foreach (FileSong fs in ft.Songs.OrderBy(s => s.Index))
                    {
                        if (string.IsNullOrEmpty(fs.FileName)) continue;
                        var song = new Song
                        {
                            index = tier.songs.Count,
                            fileName = Path.GetFileName(fs.FileName),
                            dataId = fs.Data != null ? fs.Data.ID : null,
                            allowAuthorableModifiers = fs.AllowAuthorableModifiers
                        };
                        if (fs.Modifiers != null)
                        {
                            foreach (string m in fs.Modifiers)
                            {
                                GameplayModifiers.Modifier mod;
                                if (!string.IsNullOrEmpty(m) && TryParseModifier(m, out mod)) song.challenges.Add(mod);
                                else DebugLog.Log(Tag + c.name + ": unknown modifier '" + m + "' on " + fs.FileName);
                            }
                        }
                        // A difficulty exists only if every song has that chart (as CustomCampaign).
                        FileSongData data = fs.Data;
                        if (data == null || !data.Expert) c.hasDifficulty[(int)KataConfig.Difficulty.Expert] = false;
                        if (data == null || !data.Advanced) c.hasDifficulty[(int)KataConfig.Difficulty.Hard] = false;
                        if (data == null || !data.Standard) c.hasDifficulty[(int)KataConfig.Difficulty.Normal] = false;
                        if (data == null || !data.Beginner) c.hasDifficulty[(int)KataConfig.Difficulty.Easy] = false;
                        tier.songs.Add(song);
                    }
                }

                if (ft.Unlocks != null)
                {
                    int slot = 0;
                    foreach (FileUnlock fu in ft.Unlocks)
                    {
                        if (fu == null || fu.Type < 0 || fu.Type > 2) continue; // 3 = None
                        if (string.IsNullOrEmpty(fu.CrypticName)) continue;
                        var reward = new Reward
                        {
                            campaign = c,
                            tier = tier,
                            slot = slot++,
                            type = (RewardType)fu.Type,
                            name = Decipher(fu.CrypticName),
                            unlockedByDefault = fu.IsUnlockedByDefault
                        };
                        foreach (string fn in new[] { fu.FileName1, fu.FileName2, fu.FileName3 })
                        {
                            if (string.IsNullOrEmpty(fn)) continue;
                            reward.files.Add(new KeyValuePair<string, string>(Path.Combine(dir, fn), Decipher(fn)));
                        }
                        tier.rewards.Add(reward);
                    }
                }
                c.tiers.Add(tier);
            }

            // Reward songs: the song row that the reward installs (e.g. the finale).
            foreach (Tier tier in c.tiers)
                foreach (Reward r in tier.rewards)
                {
                    if (r.type != RewardType.Song) continue;
                    string rewardFile = r.files.Count > 0 ? r.files[0].Value : r.name + ".audica";
                    foreach (Tier t2 in c.tiers)
                        foreach (Song s in t2.songs)
                            if (string.Equals(s.fileName, rewardFile, StringComparison.OrdinalIgnoreCase)) s.rewardFrom = r;
                }

            c.source = new CampaignFolders.CampaignSource
            {
                id = "custom",
                name = c.name,
                creator = string.IsNullOrEmpty(c.creator) ? null : c.creator,
                official = false,
                custom = c
            };
            DebugLog.Log(Tag + "read " + c.name + " by " + c.creator + ": " + c.tiers.Count + " tiers, " +
                         c.tiers.Sum(t => t.songs.Count) + " songs, " + c.tiers.Sum(t => t.rewards.Count) + " rewards");
            return c;
        }

        private static bool TryParseModifier(string s, out GameplayModifiers.Modifier mod)
        {
            try
            {
                mod = (GameplayModifiers.Modifier)Enum.Parse(typeof(GameplayModifiers.Modifier), s.Trim(), true);
                return true;
            }
            catch
            {
                mod = default(GameplayModifiers.Modifier);
                return false;
            }
        }

        /// <summary>CustomCampaign's cipher: letters shifted forward by 7, everything else unchanged.</summary>
        private static string Decipher(string input)
        {
            if (string.IsNullOrEmpty(input)) return input ?? "";
            var chars = input.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = chars[i];
                if (ch >= 'a' && ch <= 'z') chars[i] = (char)('a' + (ch - 'a' + 19) % 26);
                else if (ch >= 'A' && ch <= 'Z') chars[i] = (char)('A' + (ch - 'A' + 19) % 26);
            }
            return new string(chars);
        }

        private static void RegisterTokens(Campaign c)
        {
            for (int t = 0; t < c.tiers.Count; t++)
            {
                int baseToken = TokenBase + c.number * 0x1000 + t * 2;
                c.tiers[t].nameToken = (Loc.Token)baseToken;
                c.tiers[t].storyToken = (Loc.Token)(baseToken + 1);
                tokenTexts[baseToken] = c.tiers[t].name;
                tokenTexts[baseToken + 1] = c.tiers[t].story;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Save
        // ══════════════════════════════════════════════════════════════════════

        private static void LoadSave()
        {
            try
            {
                if (File.Exists(SaveFilePath))
                    save = JsonConvert.DeserializeObject<SaveFile>(File.ReadAllText(SaveFilePath)) ?? new SaveFile();
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't read the progress file, keeping a backup and starting over: " + e.Message);
                try { File.Copy(SaveFilePath, SaveFilePath + ".bad", true); } catch { }
                save = new SaveFile();
            }
            if (save.campaigns == null) save.campaigns = new Dictionary<string, CampaignProgress>();
        }

        private static void WriteSave()
        {
            try
            {
                string dir = Path.GetDirectoryName(SaveFilePath);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string tmp = SaveFilePath + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(save, Formatting.Indented));
                if (File.Exists(SaveFilePath)) File.Delete(SaveFilePath);
                File.Move(tmp, SaveFilePath);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "writing the progress file failed: " + e.Message);
            }
        }

        private static CampaignProgress Progress(Campaign c)
        {
            CampaignProgress p;
            if (!save.campaigns.TryGetValue(c.key, out p) || p == null)
            {
                p = new CampaignProgress();
                save.campaigns[c.key] = p;
            }
            if (p.difficulties == null) p.difficulties = new Dictionary<string, DifficultyProgress>();
            if (p.unlocked == null) p.unlocked = new List<string>();
            return p;
        }

        private static DifficultyProgress Progress(Campaign c, KataConfig.Difficulty diff)
        {
            CampaignProgress p = Progress(c);
            string k = diff.ToString();
            DifficultyProgress d;
            if (!p.difficulties.TryGetValue(k, out d) || d == null)
            {
                d = new DifficultyProgress();
                p.difficulties[k] = d;
            }
            if (d.stars == null) d.stars = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (d.storySeen == null) d.storySeen = new List<int>();
            return d;
        }

        /// <summary>The first time a campaign is seen: copy the progress CustomCampaign kept in the .campaign file.</summary>
        private static void ImportOnce(Campaign c)
        {
            CampaignProgress p = Progress(c);
            if (p.imported) return;
            p.imported = true;

            FileCampaign f = c.file;
            if (f == null || f.Tiers == null) return;
            int stars = 0, stories = 0, unlocks = 0;
            List<FileTier> fileTiers = f.Tiers.OrderBy(t => t.Index).ToList();
            for (int t = 0; t < fileTiers.Count && t < c.tiers.Count; t++)
            {
                FileTier ft = fileTiers[t];
                if (ft.HasDisplayedStory)
                {
                    foreach (KataConfig.Difficulty d in AllDifficulties)
                    {
                        var dp = Progress(c, d);
                        if (!dp.storySeen.Contains(t)) dp.storySeen.Add(t);
                    }
                    stories++;
                }
                if (ft.Songs != null)
                {
                    foreach (FileSong fs in ft.Songs)
                    {
                        if (string.IsNullOrEmpty(fs.FileName)) continue;
                        string fileName = Path.GetFileName(fs.FileName);
                        stars += ImportStars(c, KataConfig.Difficulty.Expert, fileName, fs.ExpertStarCount);
                        stars += ImportStars(c, KataConfig.Difficulty.Hard, fileName, fs.AdvancedStarCount);
                        stars += ImportStars(c, KataConfig.Difficulty.Normal, fileName, fs.StandardStarCount);
                        stars += ImportStars(c, KataConfig.Difficulty.Easy, fileName, fs.BeginnerStarCount);
                    }
                }
                if (ft.Unlocks != null)
                {
                    int slot = 0;
                    foreach (FileUnlock fu in ft.Unlocks)
                    {
                        if (fu == null || fu.Type < 0 || fu.Type > 2 || string.IsNullOrEmpty(fu.CrypticName)) continue;
                        string id = t + ":" + slot++;
                        if (fu.Unlocked && !p.unlocked.Contains(id)) { p.unlocked.Add(id); unlocks++; }
                    }
                }
            }
            DebugLog.Log(Tag + "imported " + c.name + " progress from its .campaign file: " + stars + " stars, " +
                         stories + " stories seen, " + unlocks + " unlocks");
        }

        private static int ImportStars(Campaign c, KataConfig.Difficulty diff, string fileName, int stars)
        {
            if (stars <= 0) return 0;
            var dp = Progress(c, diff);
            int old;
            dp.stars.TryGetValue(fileName, out old);
            if (stars > old) dp.stars[fileName] = stars;
            return stars;
        }

        private static readonly KataConfig.Difficulty[] AllDifficulties =
        {
            KataConfig.Difficulty.Expert, KataConfig.Difficulty.Hard, KataConfig.Difficulty.Normal, KataConfig.Difficulty.Easy
        };

        // ══════════════════════════════════════════════════════════════════════
        //  Rewards
        // ══════════════════════════════════════════════════════════════════════

        private static int SavedStars(Campaign c, KataConfig.Difficulty diff, Song s)
        {
            int n;
            return Progress(c, diff).stars.TryGetValue(s.fileName, out n) ? n : 0;
        }

        /// <summary>A tier's rewards are earned once its stars reach its threshold on any difficulty.</summary>
        private static bool IsTierCompleted(Campaign c, Tier tier)
        {
            foreach (KataConfig.Difficulty d in AllDifficulties)
            {
                int sum = 0;
                foreach (Song s in tier.songs) sum += SavedStars(c, d, s);
                if (sum >= tier.requiredStars && tier.requiredStars > 0) return true;
            }
            return false;
        }

        public static bool IsRewardUnlocked(Reward r)
        {
            if (r == null) return true;
            if (r.unlockedByDefault) return true;
            return Progress(r.campaign).unlocked.Contains(r.SaveId);
        }

        /// <summary>Marks every earned reward unlocked and installs reward songs. Returns true if anything changed.</summary>
        private static bool ApplyEarnedRewards(Campaign c)
        {
            bool changed = false;
            CampaignProgress p = Progress(c);
            foreach (Tier tier in c.tiers)
            {
                if (tier.rewards.Count == 0 || !IsTierCompleted(c, tier)) continue;
                foreach (Reward r in tier.rewards)
                {
                    if (p.unlocked.Contains(r.SaveId)) continue;
                    p.unlocked.Add(r.SaveId);
                    changed = true;
                    DebugLog.Log(Tag + c.name + ": unlocked " + r.type + " " + r.name);
                }
            }
            foreach (Tier tier in c.tiers)
                foreach (Reward r in tier.rewards)
                    if (r.type == RewardType.Song && IsRewardUnlocked(r)) InstallRewardSong(r);
            return changed;
        }

        /// <summary>Startup: arena and gun files go in place right away (locked in Options until earned), as CustomCampaign did.</summary>
        private static void InstallArenaAndGunFiles()
        {
            bool newArena = false;
            foreach (Campaign c in campaigns)
            {
                foreach (Tier tier in c.tiers)
                    foreach (Reward r in tier.rewards)
                    {
                        if (r.type == RewardType.Arena)
                        {
                            foreach (var f in r.files)
                                newArena |= CopyIfMissing(f.Key, Path.Combine(ArenasDir, r.name + ".arena"));
                        }
                        else if (r.type == RewardType.Gun)
                        {
                            foreach (var f in r.files)
                                CopyIfMissing(f.Key, Path.Combine(GunsDir, f.Value));
                        }
                    }
                // Earned reward songs (imported progress, or a popup missed last time).
                if (ApplyEarnedRewards(c)) WriteSave();
            }
            if (newArena) ReloadArenaLoader();
        }

        private static bool CopyIfMissing(string source, string target)
        {
            try
            {
                if (!File.Exists(source) || File.Exists(target)) return false;
                string dir = Path.GetDirectoryName(target);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.Copy(source, target);
                DebugLog.Log(Tag + "installed " + target);
                return true;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't copy " + source + " to " + target + ": " + e.Message);
                return false;
            }
        }

        /// <summary>Copies an earned reward song to Downloads, like an in-game download, unless it's already installed.</summary>
        private static void InstallRewardSong(Reward r)
        {
            if (r.files.Count == 0) return;
            string fileName = r.files[0].Value;
            if (!fileName.EndsWith(".audica", StringComparison.OrdinalIgnoreCase)) fileName = r.name + ".audica";

            RefreshSongMap();
            if (songIdByFile.ContainsKey(fileName)) return; // in the song list already
            // At startup the song list isn't built yet: a copy made now is moved in and loaded
            // with every other download, so it isn't queued.
            bool listReady = songMapCount > 0;
            string downloads = ExScoring.downloadsDirectory;
            if (string.IsNullOrEmpty(downloads)) return;
            string target = Path.Combine(downloads, fileName);
            if (File.Exists(target) || (!string.IsNullOrEmpty(ExScoring.mainSongDirectory) &&
                                        File.Exists(Path.Combine(ExScoring.mainSongDirectory, fileName))))
            {
                // On disk but not in the song list yet (copied last session, or by CustomCampaign).
                if (listReady && File.Exists(target) && !pendingSongFiles.Contains(target)) pendingSongFiles.Add(target);
                return;
            }
            if (CopyIfMissing(r.files[0].Key, target) && listReady && !pendingSongFiles.Contains(target))
                pendingSongFiles.Add(target);
        }

        /// <summary>Back in the menu: add copied reward songs to the song list (as SongDownloader does).</summary>
        public static void ProcessPendingSongs()
        {
            if (pendingSongFiles.Count == 0) return;
            SongList list = SongList.I;
            if (list == null) return;
            var files = pendingSongFiles.ToList();
            pendingSongFiles.Clear();
            foreach (string file in files)
            {
                if (!File.Exists(file)) continue;
                try
                {
                    var dir = new SongList.SongSourceDir(Application.dataPath, ExScoring.downloadsDirectory);
                    bool processed = list.ProcessSingleSong(dir, file.Replace('\\', '/'), new Il2CppSystem.Collections.Generic.HashSet<string>());
                    SongDownloader.downloadedFileNames.Add(Path.GetFileName(file));
                    if (processed) SongDownloader.needRefresh = true;
                    DebugLog.Log(Tag + "added reward song " + Path.GetFileName(file) + " to the song list (" + processed + ")");
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "adding " + file + " to the song list failed: " + e.Message);
                }
            }
            songMapCount = -1;
        }

        private static void ReloadArenaLoader()
        {
            try
            {
                MethodInfo m = ArenaLoaderMethod("LoadAllFoundArenas", Type.EmptyTypes);
                if (m != null)
                {
                    m.Invoke(null, null);
                    DebugLog.Log(Tag + "asked ArenaLoader to load the new arena(s)");
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "ArenaLoader reload failed: " + e.Message);
            }
        }

        private static Type arenaLoaderType;
        private static bool arenaLoaderLooked;

        private static MethodInfo ArenaLoaderMethod(string name, Type[] args)
        {
            if (!arenaLoaderLooked)
            {
                arenaLoaderLooked = true;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type t = a.GetType("ArenaLoader.ArenaLoaderMod", false);
                    if (t != null) { arenaLoaderType = t; break; }
                }
            }
            return arenaLoaderType != null ? arenaLoaderType.GetMethod(name, BindingFlags.Static | BindingFlags.Public, null, args, null) : null;
        }

        private static readonly HashSet<string> BuiltInArenas = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "environment1", "environment2", "environment3", "environment4", "environment5"
        };

        private static bool ArenaExists(string arena)
        {
            if (string.IsNullOrEmpty(arena)) return false;
            if (BuiltInArenas.Contains(arena)) return true;
            try
            {
                MethodInfo m = ArenaLoaderMethod("HasScene", new[] { typeof(string) });
                return m != null && (bool)m.Invoke(null, new object[] { arena });
            }
            catch
            {
                return false;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Songs
        // ══════════════════════════════════════════════════════════════════════

        private static void RefreshSongMap()
        {
            SongList list = SongList.I;
            if (list == null || list.songs == null) return;
            int count = list.songs.Count;
            if (count == songMapCount) return;
            songMapCount = count;
            songIdByFile.Clear();
            knownSongIds.Clear();
            for (int i = 0; i < count; i++)
            {
                SongList.SongData d = list.songs[i];
                if (d == null || string.IsNullOrEmpty(d.songID)) continue;
                knownSongIds.Add(d.songID);
                string zip = d.zipPath;
                if (string.IsNullOrEmpty(zip)) continue;
                string fileName = Path.GetFileName(zip.Replace('\\', '/'));
                if (!songIdByFile.ContainsKey(fileName)) songIdByFile[fileName] = d.songID;
            }
        }

        /// <summary>Matches every song of the campaign to the song list (file name, then the file's song ID).</summary>
        public static void ResolveSongs(Campaign c)
        {
            RefreshSongMap();
            foreach (Tier t in c.tiers)
                foreach (Song s in t.songs)
                {
                    string id;
                    if (songIdByFile.TryGetValue(s.fileName, out id)) s.songID = id;
                    else if (!string.IsNullOrEmpty(s.dataId) && knownSongIds.Contains(s.dataId)) s.songID = s.dataId;
                    else s.songID = null;
                }
        }

        /// <summary>
        /// File stems ("TheLastElder-Wolf") of the campaign's songs that aren't installed and can be
        /// downloaded from Maudica (every tier; reward songs ship hidden with the campaign instead).
        /// </summary>
        public static List<string> MissingDownloadStems(Campaign c)
        {
            ResolveSongs(c);
            var stems = new List<string>();
            foreach (Tier t in c.tiers)
                foreach (Song s in t.songs)
                {
                    if (s.songID != null || s.rewardFrom != null) continue;
                    string stem = Path.GetFileNameWithoutExtension(s.fileName);
                    if (!stems.Contains(stem, StringComparer.OrdinalIgnoreCase)) stems.Add(stem);
                }
            return stems;
        }

        /// <summary>
        /// After songs were added (downloads, reward songs): points the swapped-in campaign songs at
        /// their real song IDs (a missing song had a placeholder ID).
        /// </summary>
        public static void SyncInjectedSongIds()
        {
            Campaign c = injected;
            CampaignStructure cs = CampaignStructure.I;
            if (c == null || cs == null || cs.campaigns == null) return;
            ResolveSongs(c);
            try
            {
                for (int i = 0; i < cs.campaigns.Length; i++)
                {
                    var camp = cs.campaigns[i];
                    if (camp == null || camp.tiers == null) continue;
                    for (int t = 0; t < camp.tiers.Length && t < c.tiers.Count; t++)
                    {
                        var tier = camp.tiers[t];
                        if (tier == null || tier.songs == null) continue;
                        for (int s = 0; s < tier.songs.Length && s < c.tiers[t].songs.Count; s++)
                        {
                            string id = c.tiers[t].songs[s].songID;
                            var song = tier.songs[s];
                            if (song != null && id != null && song.songID != id) song.songID = id;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "updating song IDs failed: " + e.Message);
            }
        }

        /// <summary>Songs that aren't installed, not counting reward songs not earned yet.</summary>
        public static int MissingSongCount(Campaign c)
        {
            ResolveSongs(c);
            int n = 0;
            foreach (Tier t in c.tiers)
                foreach (Song s in t.songs)
                    if (s.songID == null && (s.rewardFrom == null || IsRewardUnlocked(s.rewardFrom))) n++;
            return n;
        }

        public static string ListSubLabel(Campaign c)
        {
            string sub = (string.IsNullOrEmpty(c.creator) ? "Custom campaign" : "by " + c.creator) +
                         " · " + c.tiers.Count + " tier" + (c.tiers.Count != 1 ? "s" : "");
            int missing = MissingSongCount(c);
            if (missing > 0) sub += " · " + missing + " song" + (missing != 1 ? "s" : "") + " missing";
            return sub;
        }

        public static Song FindSong(Campaign c, int tierIndex, int songIndex)
        {
            if (c == null || tierIndex < 0 || tierIndex >= c.tiers.Count) return null;
            Tier t = c.tiers[tierIndex];
            return songIndex >= 0 && songIndex < t.songs.Count ? t.songs[songIndex] : null;
        }

        /// <summary>Row title and sub label for a campaign song that isn't installed.</summary>
        public static void MissingRowText(Song s, out string title, out string sub)
        {
            title = Path.GetFileNameWithoutExtension(s.fileName);
            if (s.rewardFrom != null && !IsRewardUnlocked(s.rewardFrom))
            {
                title = s.rewardFrom.DisplayName;
                sub = "Reward from " + s.rewardFrom.tier.name;
            }
            else
            {
                sub = "Missing · " + s.fileName;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Swap in / out of CampaignStructure.campaigns
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>Puts the custom campaign's tiers (all four difficulties) into CampaignStructure.</summary>
        public static bool Inject(Campaign c)
        {
            CampaignStructure cs = CampaignStructure.I;
            if (cs == null || c == null) return false;
            if (injected == c) return true;
            Restore();

            try
            {
                officialCampaigns = cs.campaigns;
                CollectOfficialUnlockNames();
                ResolveSongs(c);

                var built = new List<CampaignStructure.Campaign>();
                foreach (KataConfig.Difficulty d in AllDifficulties) built.Add(BuildCampaign(c, d));
                cs.campaigns = new Il2CppReferenceArray<CampaignStructure.Campaign>(built.ToArray());
                injected = c;
                DebugLog.Log(Tag + "swapped in " + c.name);
                return true;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "swapping in " + c.name + " failed: " + e);
                if (officialCampaigns != null) cs.campaigns = officialCampaigns;
                officialCampaigns = null;
                injected = null;
                return false;
            }
        }

        /// <summary>Puts the official campaigns back (no-op when no custom campaign is swapped in).</summary>
        public static void Restore()
        {
            if (injected == null) return;
            try
            {
                Snapshot();
                CampaignStructure cs = CampaignStructure.I;
                if (cs != null && officialCampaigns != null)
                {
                    cs.campaigns = officialCampaigns;
                    if (cs.mCurrentCampaignSong != null) cs.mCurrentCampaignSong = null;
                }
                DebugLog.Log(Tag + "swapped " + injected.name + " out, official campaign back");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "restoring the official campaign failed: " + e);
            }
            injected = null;
            officialCampaigns = null;
        }

        private static CampaignStructure.Campaign BuildCampaign(Campaign c, KataConfig.Difficulty diff)
        {
            DifficultyProgress dp = Progress(c, diff);
            var camp = new CampaignStructure.Campaign();
            camp.difficulty = diff;

            var tiers = new List<CampaignStructure.CampaignTier>();
            foreach (Tier t in c.tiers)
            {
                var tier = new CampaignStructure.CampaignTier();
                tier.campaign = camp;
                tier.tierIndex = t.index;
                tier.tierName = t.nameToken;
                tier.narrativeDescription = t.storyToken;
                tier.starThreshold = t.requiredStars;
                tier.hasSeenNarrativeMoment = dp.storySeen.Contains(t.index);

                var unlocks = new List<CampaignStructure.CampaignUnlock>();
                foreach (Reward r in t.rewards)
                {
                    var u = new CampaignStructure.CampaignUnlock();
                    u.unlockType = r.type == RewardType.Song ? CampaignStructure.UnlockType.Song
                                 : r.type == RewardType.Gun ? CampaignStructure.UnlockType.Gun
                                 : CampaignStructure.UnlockType.Venue;
                    u.unlockName = r.Id;
                    unlocks.Add(u);
                }
                tier.unlocks = new Il2CppReferenceArray<CampaignStructure.CampaignUnlock>(unlocks.ToArray());

                var songs = new List<CampaignStructure.CampaignSong>();
                foreach (Song s in t.songs)
                {
                    var song = new CampaignStructure.CampaignSong();
                    song.songID = s.songID ?? s.dataId ?? Path.GetFileNameWithoutExtension(s.fileName);
                    song.songIndex = s.index;
                    song.tier = tier;
                    song.isFinaleSong = false; // CustomCampaign never used the finale sequence
                    song.starCount = SavedStars(c, diff, s);
                    song.challenges = s.challenges.ToArray(); // implicit Il2CppStructArray conversion (as CustomCampaign did)
                    song.challengesPSVR = null;
                    song.challengesQuest = null;
                    song.useChallengesPSVR = false;
                    song.useChallengesQuest = false;
                    songs.Add(song);
                }
                tier.songs = new Il2CppReferenceArray<CampaignStructure.CampaignSong>(songs.ToArray());
                tiers.Add(tier);
            }
            camp.tiers = new Il2CppReferenceArray<CampaignStructure.CampaignTier>(tiers.ToArray());
            return camp;
        }

        /// <summary>Official unlock names per type, for the unlock popup's image.</summary>
        private static void CollectOfficialUnlockNames()
        {
            if (officialUnlockNames.Count > 0 || officialCampaigns == null) return;
            try
            {
                for (int i = 0; i < officialCampaigns.Length; i++)
                {
                    var camp = officialCampaigns[i];
                    if (camp == null || camp.tiers == null) continue;
                    for (int t = 0; t < camp.tiers.Length; t++)
                    {
                        var tier = camp.tiers[t];
                        if (tier == null || tier.unlocks == null) continue;
                        for (int u = 0; u < tier.unlocks.Length; u++)
                        {
                            var unlock = tier.unlocks[u];
                            if (unlock == null || string.IsNullOrEmpty(unlock.unlockName)) continue;
                            if (!officialUnlockNames.ContainsKey(unlock.unlockType))
                                officialUnlockNames[unlock.unlockType] = unlock.unlockName;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "reading the official unlocks failed: " + e.Message);
            }
        }

        /// <summary>Copies stars and story-seen from the swapped-in structures to the save file.</summary>
        private static void Snapshot()
        {
            Campaign c = injected;
            CampaignStructure cs = CampaignStructure.I;
            if (c == null || cs == null || cs.campaigns == null) return;
            try
            {
                for (int i = 0; i < cs.campaigns.Length; i++)
                {
                    var camp = cs.campaigns[i];
                    if (camp == null || camp.tiers == null) continue;
                    DifficultyProgress dp = Progress(c, camp.difficulty);
                    for (int t = 0; t < camp.tiers.Length && t < c.tiers.Count; t++)
                    {
                        var tier = camp.tiers[t];
                        if (tier == null) continue;
                        if (tier.hasSeenNarrativeMoment && !dp.storySeen.Contains(t)) dp.storySeen.Add(t);
                        if (tier.songs == null) continue;
                        for (int s = 0; s < tier.songs.Length && s < c.tiers[t].songs.Count; s++)
                        {
                            var song = tier.songs[s];
                            if (song == null) continue;
                            string file = c.tiers[t].songs[s].fileName;
                            int old;
                            dp.stars.TryGetValue(file, out old);
                            if (song.starCount > old) dp.stars[file] = song.starCount;
                        }
                    }
                }
                ApplyEarnedRewards(c);
                WriteSave();
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "saving progress failed: " + e);
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Arenas (from CampaignFolders' SwitchToTierEnvironment prefix)
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// The tier's arena, as CustomCampaign: its arena reward (even while still locked), else its
        /// NonUnlockArena. Returns null to keep the current arena.
        /// </summary>
        public static string TierArena(CampaignStructure.CampaignTier tier)
        {
            Campaign c = injected;
            if (c == null || tier == null || tier.tierIndex < 0 || tier.tierIndex >= c.tiers.Count) return null;
            Tier t = c.tiers[tier.tierIndex];
            string arena = null;
            foreach (Reward r in t.rewards)
                if (r.type == RewardType.Arena) { arena = r.name; break; }
            if (string.IsNullOrEmpty(arena)) arena = t.nonUnlockArena;
            if (string.IsNullOrEmpty(arena)) return null;
            if (!ArenaExists(arena))
            {
                DebugLog.Log(Tag + "arena " + arena + " isn't available (ArenaLoader missing or the file isn't loaded); keeping the current one");
                return null;
            }
            return arena;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Locked arenas and guns
        // ══════════════════════════════════════════════════════════════════════

        private static bool IsLockedReward(RewardType type, string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (Campaign c in All)
                foreach (Tier t in c.tiers)
                    foreach (Reward r in t.rewards)
                        if (r.type == type && string.Equals(r.name, name, StringComparison.OrdinalIgnoreCase))
                            return !IsRewardUnlocked(r);
            return false;
        }

        /// <summary>
        /// After ArenaLoader (which says every arena is unlocked): locked custom reward arenas and
        /// guns read as locked, and while a custom campaign is swapped in, everything else is
        /// answered from the official campaigns (the custom one doesn't contain them).
        /// </summary>
        [HarmonyPatch(typeof(CampaignStructure), "IsUnlocked", new Type[] { typeof(CampaignStructure.UnlockType), typeof(string) })]
        [HarmonyPriority(Priority.Last)]
        private static class IsUnlockedPatch
        {
            private static void Postfix(CampaignStructure __instance, CampaignStructure.UnlockType unlockType, string unlockName, ref bool __result)
            {
                if (evaluatingOfficial || string.IsNullOrEmpty(unlockName)) return;
                if (unlockName.StartsWith(RewardPrefix, StringComparison.Ordinal)) return; // native, for our own unlocks
                try
                {
                    if (unlockType == CampaignStructure.UnlockType.Venue && IsLockedReward(RewardType.Arena, unlockName)) { __result = false; return; }
                    if (unlockType == CampaignStructure.UnlockType.Gun && IsLockedReward(RewardType.Gun, unlockName)) { __result = false; return; }

                    if (injected != null && !__result && officialCampaigns != null)
                    {
                        var swapped = __instance.campaigns;
                        evaluatingOfficial = true;
                        try
                        {
                            __instance.campaigns = officialCampaigns;
                            __result = __instance.IsUnlocked(unlockType, unlockName);
                        }
                        finally
                        {
                            __instance.campaigns = swapped;
                            evaluatingOfficial = false;
                        }
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "IsUnlocked check failed: " + e.Message);
                }
            }
        }

        // Gun selection lists every custom gun file without an unlock check: skip locked ones.
        private static int gunSkipDepth;
        private static MethodInfo getPlayerPref;

        private static void PatchGunSelection()
        {
            try
            {
                MethodInfo target = typeof(CustomModelLoader).GetMethod("AdjustCustomModelSelection",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                getPlayerPref = typeof(CustomModelLoader).GetMethod("GetPlayerPref",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (target == null || getPlayerPref == null)
                {
                    DebugLog.Log(Tag + "CustomModelLoader.AdjustCustomModelSelection/GetPlayerPref not found; locked guns stay selectable.");
                    return;
                }
                HarmonyInstance.Create("ExScoring.CustomCampaigns").Patch(target, null,
                    new HarmonyMethod(typeof(CustomCampaigns).GetMethod(nameof(AdjustCustomModelSelectionPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "patching gun selection failed: " + e.Message);
            }
        }

        private static void AdjustCustomModelSelectionPostfix(CustomModelLoader __instance, CustomModelLoader.CustomModelType type, int direction)
        {
            if (direction == 0 || gunSkipDepth > 24) return;
            if (type != CustomModelLoader.CustomModelType.GunLeft && type != CustomModelLoader.CustomModelType.GunRight) return;
            try
            {
                object pref = getPlayerPref.Invoke(__instance, new object[] { type });
                if (pref == null) return;
                MethodInfo get = pref.GetType().GetMethod("Get", Type.EmptyTypes);
                string current = get != null ? get.Invoke(pref, null) as string : null;
                if (!IsLockedReward(RewardType.Gun, current)) return;

                gunSkipDepth++;
                try { __instance.AdjustCustomModelSelection(type, direction); }
                finally { gunSkipDepth--; }
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "skipping a locked gun failed: " + e.Message);
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Native hooks while a custom campaign is swapped in
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>Tier names and story text of custom tiers (their own token numbers).</summary>
        [HarmonyPatch(typeof(Loc), "Localize", new Type[] { typeof(Loc.Token), typeof(Localizer.KataLanguage), typeof(bool) })]
        private static class LocalizePatch
        {
            private static bool Prefix(Loc.Token token, ref string __result)
            {
                if (tokenTexts.Count == 0) return true;
                string text;
                if (!tokenTexts.TryGetValue((int)token, out text)) return true;
                __result = text;
                return false;
            }
        }

        /// <summary>The game's campaign save never sees a custom campaign: ours gets it instead.</summary>
        [HarmonyPatch(typeof(CampaignStructure), "SaveCampaignProgress", new Type[] { typeof(bool) })]
        private static class SaveCampaignProgressPatch
        {
            private static bool Prefix()
            {
                if (injected == null) return true;
                Snapshot();
                return false;
            }
        }

        /// <summary>Loading the game's campaign save would copy official stars onto the custom tiers by index.</summary>
        [HarmonyPatch(typeof(CampaignStructure), "LoadCampaignProgress", new Type[0])]
        private static class LoadCampaignProgressPatch
        {
            private static bool Prefix()
            {
                return injected == null;
            }
        }

        [HarmonyPatch(typeof(CampaignStructure), "UpdateCampaignStars",
            new Type[] { typeof(int), typeof(KataConfig.Difficulty), typeof(int), typeof(int) })]
        private static class UpdateCampaignStarsPatch
        {
            private static void Postfix()
            {
                if (injected != null) Snapshot();
            }
        }

        /// <summary>
        /// The native popup looks a song reward up in the song list (not installed yet) and uses
        /// official names: show the custom reward instead, with the native image for its type.
        /// </summary>
        [HarmonyPatch(typeof(CampaignUnlockPopup), "OnEnable")]
        private static class UnlockPopupPatch
        {
            private static bool Prefix(CampaignUnlockPopup __instance)
            {
                if (injected == null) return true;
                try
                {
                    CampaignStructure cs = CampaignStructure.I;
                    if (cs == null || cs.mNewUnlocks == null || cs.mNewUnlocks.Count == 0) return true;
                    CampaignStructure.CampaignUnlock unlock = cs.mNewUnlocks[0];
                    if (unlock == null || string.IsNullOrEmpty(unlock.unlockName) ||
                        !unlock.unlockName.StartsWith(RewardPrefix, StringComparison.Ordinal)) return true;

                    Reward reward = FindReward(unlock.unlockName);
                    string name = reward != null ? reward.DisplayName : "?";
                    string text;
                    switch (unlock.unlockType)
                    {
                        case CampaignStructure.UnlockType.Venue: text = Localize(0xc4) + name; break;
                        case CampaignStructure.UnlockType.Gun: text = Localize(0xc6) + name; break;
                        default: text = Localize(0xc5) + "\n" + name; break;
                    }

                    GameObject image = null;
                    string officialName;
                    if (officialUnlockNames.TryGetValue(unlock.unlockType, out officialName))
                        image = __instance.GetUnlockInfo(officialName).image;

                    var infos = __instance.unlockInfo;
                    if (infos != null)
                        for (int i = 0; i < infos.Length; i++)
                        {
                            GameObject img = infos[i] != null ? infos[i].image : null;
                            if (img != null) img.SetActive(false);
                        }
                    if (image != null) image.SetActive(true);
                    if (__instance.text != null) __instance.text.text = text;
                    DebugLog.Log(Tag + "unlock popup: " + text.Replace("\n", " "));
                    return false;
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + "custom unlock popup failed, showing the native one: " + e.Message);
                    return true;
                }
            }
        }

        private static string Localize(int token)
        {
            try { return Loc.Localize((Loc.Token)token, (Localizer.KataLanguage)0, false) ?? ""; }
            catch { return ""; }
        }

        private static Reward FindReward(string id)
        {
            foreach (Campaign c in campaigns)
                foreach (Tier t in c.tiers)
                    foreach (Reward r in t.rewards)
                        if (r.Id == id) return r;
            return null;
        }
    }
}