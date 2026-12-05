using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MelonLoader;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace ExScoringMod
{
    public partial class ExScoring : MelonMod
    {
        /// <summary>The server root, for classes outside ExScoring (ServerCampaigns).</summary>
        internal static string ServerBaseUrl => ApiBaseUrl;
    }

    /// <summary>
    /// Campaigns hosted on the AudicaEX server (ApiContract v2.67, Section 22; see
    /// claude/Handoff-Mod-ServerCampaigns.md).
    ///
    /// - GET /api/campaigns is fetched once per session (refetched when stale) and kept.
    /// - Official structure: when the official entry still needs difficulties, the official
    ///   campaign's tiers/songs are uploaded once per difficulty (admin accounts only; any 4xx is
    ///   ignored and never retried).
    /// - Campaign list: published custom campaigns that aren't installed get a Download row; an
    ///   installed campaign with a server marker whose manifestHash differs gets an Update row.
    ///   Files go through a temp folder in UserData, are checked (size + sha256), then the folder
    ///   is moved into Mods/CustomCampaigns. The campaigns are reloaded once it's safe (not while a
    ///   campaign song is armed or a custom campaign is being browsed).
    /// - Main-menu Total panel: each campaign is offered as an extra "list" (listId
    ///   "campaign:&lt;campaignId&gt;") backed by GET /api/leaderboard/campaign.
    /// </summary>
    internal static class ServerCampaigns
    {
        private const string Tag = "[ServerCampaign] ";
        internal const string MarkerFileName = ".exscoring-server.json";
        internal const string ListIdPrefix = "campaign:";

        private const float ListStaleSeconds = 600f;  // refetch the list after 10 minutes
        private const float ListRetrySeconds = 60f;   // after a failure, wait a minute before retrying
        private const int ListTimeoutSeconds = 15;
        private const int ManifestTimeoutSeconds = 30;
        private const int FileTimeoutSeconds = 900;

        // ══════════════════════════════════════════════════════════════════════
        //  API models (Section 22)
        // ══════════════════════════════════════════════════════════════════════

        internal class Entry
        {
            public string campaignId;
            public string source;
            public string name;
            public string creator;
            public int version;
            public string manifestHash;
            public List<string> difficulties;
            public int tierCount;
            public int songCount;
            public int rewardCount;
            public long totalBytes;
            public string folderName;
            public List<string> structureNeeded;
            // v2.68: per difficulty ("Easy".."Expert"), the clear badge (or null) and how many players cleared it.
            public Dictionary<string, ExScoring.BadgeInfo> clearBadges;
            public Dictionary<string, int?> clearCounts;

            public bool IsOfficial => source == "official";
            public bool IsCustom => source == "custom";
        }

        private sealed class ListResponse
        {
            public List<Entry> campaigns;
            public bool? filesEnabled;
        }

        private sealed class Manifest : Entry
        {
            public string campaignFile;
            public List<ManifestFile> files;
        }

        private sealed class ManifestFile
        {
            public string fileName;
            public string role;
            public long size;
            public string sha256;
            public string url;
        }

        /// <summary>The marker written into a downloaded folder.</summary>
        internal sealed class Marker
        {
            public string campaignId;
            public string manifestHash;
            public int version;
            public string name;
            public string creator;
        }

        private sealed class StructureUpload
        {
            public string difficulty;
            public List<StructureTier> tiers;
        }

        private sealed class StructureTier
        {
            public int tierIndex;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public string name;
            public List<StructureSong> songs;
        }

        private sealed class StructureSong
        {
            public int songIndex;
            public string songId;
            public bool isFinaleSong;
        }

        private sealed class DownloadState
        {
            public bool running;
            public bool failed;
            public string error;
            public int fileIndex;
            public int fileCount;
            public int percent;
            public bool update;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  State
        // ══════════════════════════════════════════════════════════════════════

        private static List<Entry> entries;            // last successful list, null until then
        private static bool filesEnabled = true;       // from the list (false also after a 503)
        private static float lastFetchTime = -1f;      // Time.realtimeSinceStartup of the last answer
        private static bool lastFetchFailed;
        private static bool fetchInFlight;
        private static readonly List<Action<List<Entry>>> waiters = new List<Action<List<Entry>>>();

        private static bool structureUploadDone;       // once per session
        private static bool structureUploadRunning;

        private static readonly Dictionary<string, DownloadState> downloads = new Dictionary<string, DownloadState>();
        private static readonly Dictionary<string, Marker> markerCache = new Dictionary<string, Marker>(StringComparer.OrdinalIgnoreCase);

        private static bool reloadPending;
        private static bool reloadWaiterRunning;

        private static string GameRoot => Directory.GetParent(Application.dataPath).FullName;
        private static string WorkDir => Path.Combine(GameRoot, "UserData", "ExScoring_CampaignDownloads");

        public static bool Enabled => Config.ShowServerCampaigns;

        // ══════════════════════════════════════════════════════════════════════
        //  GET /api/campaigns
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// The published campaigns (Section 22.1). Answers from the cache while it's fresh; callers
        /// during a fetch share it. Always calls onComplete exactly once: the list, or null when the
        /// server couldn't be reached (or is older than v2.67, a 404) and nothing was cached.
        /// </summary>
        public static void FetchList(Action<List<Entry>> onComplete)
        {
            float now = Time.realtimeSinceStartup;
            bool fresh = lastFetchTime >= 0f &&
                         now - lastFetchTime < (lastFetchFailed ? ListRetrySeconds : ListStaleSeconds);
            if (fresh)
            {
                onComplete?.Invoke(entries);
                return;
            }

            if (onComplete != null) waiters.Add(onComplete);
            if (fetchInFlight) return;
            fetchInFlight = true;
            MelonCoroutines.Start(FetchListCoroutine());
        }

        private static IEnumerator FetchListCoroutine()
        {
            string url = ExScoring.ServerBaseUrl + "/api/campaigns";
            DebugLog.Log(Tag + "GET " + url);

            UnityWebRequest request = UnityWebRequest.Get(url);
            bool ok = false;
            try
            {
                request.timeout = ListTimeoutSeconds;
                yield return request.SendWebRequest();

                if (request.isNetworkError || request.isHttpError)
                {
                    DebugLog.Log(Tag + "campaign list failed (" + request.responseCode + "): " + request.error +
                                 (request.responseCode == 404 ? " (server older than v2.67?)" : ""));
                }
                else
                {
                    try
                    {
                        ListResponse r = JsonConvert.DeserializeObject<ListResponse>(request.downloadHandler.text);
                        entries = (r?.campaigns ?? new List<Entry>())
                            .Where(e => e != null && !string.IsNullOrEmpty(e.campaignId) && !string.IsNullOrEmpty(e.name))
                            .ToList();
                        filesEnabled = r?.filesEnabled ?? true;
                        ok = true;
                        DebugLog.Log(Tag + "campaign list: " + entries.Count + " campaign(s), filesEnabled=" + filesEnabled +
                                     " [" + string.Join(", ", entries.Select(e => e.source + ":" + e.name)) + "]");
                    }
                    catch (Exception ex)
                    {
                        DebugLog.Log(Tag + "couldn't parse the campaign list: " + ex.Message);
                    }
                }
            }
            finally
            {
                request.Dispose();
                fetchInFlight = false;
            }

            lastFetchTime = Time.realtimeSinceStartup;
            lastFetchFailed = !ok;

            var list = waiters.ToArray();
            waiters.Clear();
            foreach (var w in list)
            {
                try { w(entries); }
                catch (Exception ex) { DebugLog.Log(Tag + "list callback threw: " + ex); }
            }

            if (ok) TryUploadOfficialStructure();
        }

        /// <summary>Campaign list entered (CampaignFolders.OnEnterCampaignNav): fetch, then redraw.</summary>
        public static void OnEnterCampaignList()
        {
            if (!Enabled) return;
            bool hadList = entries != null;
            FetchList(list =>
            {
                // A first answer (or a refetch) adds rows: redraw the list if it's still showing.
                // The difficulty view too: it shows the clear badges from this list (v2.68).
                if (list != null && FolderRowManager.InCampaignNav && !FolderRowManager.InCampaignContents)
                    FolderRowManager.RefreshListInPlace();
                if (!hadList && list != null) DebugLog.Log(Tag + "server campaigns added to the campaign list");
            });
        }

        // ══════════════════════════════════════════════════════════════════════
        //  POST /api/campaigns/official/structure (admin accounts only)
        // ══════════════════════════════════════════════════════════════════════

        private static void TryUploadOfficialStructure()
        {
            if (structureUploadDone || structureUploadRunning || entries == null) return;
            Entry official = entries.FirstOrDefault(e => e.IsOfficial);
            if (official == null || official.structureNeeded == null || official.structureNeeded.Count == 0)
            {
                structureUploadDone = true;
                return;
            }
            if (string.IsNullOrEmpty(Config.ApiKey)) return; // the server would answer 401 anyway
            if (CampaignStructure.I == null) return;          // try again on the next list answer

            var bodies = new List<KeyValuePair<string, byte[]>>();
            foreach (string diff in official.structureNeeded)
            {
                StructureUpload body = BuildOfficialStructure(diff);
                if (body == null) continue;
                string json = JsonConvert.SerializeObject(body);
                bodies.Add(new KeyValuePair<string, byte[]>(diff, Encoding.UTF8.GetBytes(json)));
            }
            structureUploadDone = true;
            if (bodies.Count == 0) return;

            structureUploadRunning = true;
            MelonCoroutines.Start(UploadStructuresCoroutine(bodies));
        }

        private static StructureUpload BuildOfficialStructure(string difficulty)
        {
            try
            {
                var array = CustomCampaigns.OfficialCampaignArray();
                if (array == null) return null;
                for (int i = 0; i < array.Length; i++)
                {
                    CampaignStructure.Campaign camp = array[i];
                    if (camp == null || camp.difficulty.ToString() != difficulty || camp.tiers == null) continue;

                    var body = new StructureUpload { difficulty = difficulty, tiers = new List<StructureTier>() };
                    for (int t = 0; t < camp.tiers.Length; t++)
                    {
                        CampaignStructure.CampaignTier tier = camp.tiers[t];
                        if (tier == null || tier.songs == null) continue;
                        var st = new StructureTier
                        {
                            tierIndex = tier.tierIndex,
                            name = CampaignFolders.TierName(tier),
                            songs = new List<StructureSong>()
                        };
                        for (int s = 0; s < tier.songs.Length; s++)
                        {
                            CampaignStructure.CampaignSong song = tier.songs[s];
                            if (song == null || string.IsNullOrEmpty(song.songID)) continue;
                            st.songs.Add(new StructureSong
                            {
                                songIndex = song.songIndex,
                                songId = song.songID,
                                isFinaleSong = song.isFinaleSong
                            });
                        }
                        if (st.songs.Count > 0) body.tiers.Add(st);
                    }
                    if (body.tiers.Count == 0) return null;
                    return body;
                }
                DebugLog.Log(Tag + "no official campaign for " + difficulty + ", structure not sent");
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "building the official " + difficulty + " structure failed: " + e.Message);
            }
            return null;
        }

        private static IEnumerator UploadStructuresCoroutine(List<KeyValuePair<string, byte[]>> bodies)
        {
            string url = ExScoring.ServerBaseUrl + "/api/campaigns/official/structure";
            foreach (var kv in bodies)
            {
                UnityWebRequest request = new UnityWebRequest(url, "POST");
                bool stop = false;
                try
                {
                    request.uploadHandler = new UploadHandlerRaw(kv.Value);
                    request.downloadHandler = new DownloadHandlerBuffer();
                    request.SetRequestHeader("Content-Type", "application/json");
                    request.SetRequestHeader("Authorization", "ApiKey " + Config.ApiKey);
                    request.timeout = ListTimeoutSeconds;
                    yield return request.SendWebRequest();

                    long code = request.responseCode;
                    string body = request.downloadHandler != null ? request.downloadHandler.text : "";
                    if (code == 403 || code == 401)
                    {
                        // Not an admin (or no valid key): every difficulty would get the same answer.
                        DebugLog.Log(Tag + "official structure not sent (" + code + ", not an admin account)");
                        stop = true;
                    }
                    else if (request.isNetworkError || request.isHttpError)
                    {
                        DebugLog.Log(Tag + "official " + kv.Key + " structure failed (" + code + "): " + request.error + " | " + body);
                    }
                    else
                    {
                        DebugLog.Log(Tag + "official " + kv.Key + " structure sent (" + code + "): " + body);
                    }
                }
                finally
                {
                    request.Dispose();
                }
                if (stop) break;
            }
            structureUploadRunning = false;
            lastFetchTime = -1f; // the next list fetch shows the new structureNeeded
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Campaign list rows (CampaignFolders.BuildListView)
        // ══════════════════════════════════════════════════════════════════════

        private static string ActionId(Entry e) => "srvcc:" + e.campaignId;
        private static string UpdateActionId(Entry e) => "srvccu:" + e.campaignId;

        private static string LocalCreator(string serverCreator) => serverCreator ?? "";

        private static CustomCampaigns.Campaign FindLocal(Entry e)
        {
            string creator = LocalCreator(e.creator);
            foreach (CustomCampaigns.Campaign c in CustomCampaigns.All)
                if (c.name == e.name && (c.creator ?? "") == creator) return c;
            return null;
        }

        /// <summary>
        /// The cached server entry for a campaign (official or custom), matched on source + name +
        /// creator (server null = local ""), or null if the list isn't there or doesn't have it.
        /// There's only one official campaign, so it's matched on source alone.
        /// </summary>
        internal static Entry FindEntry(string source, string name, string creator)
        {
            if (entries == null) return null;
            if (source == "official") return entries.FirstOrDefault(e => e.IsOfficial);
            string local = creator ?? "";
            return entries.FirstOrDefault(e => e.source == source && e.name == name && LocalCreator(e.creator) == local);
        }

        private static Entry FindServer(CustomCampaigns.Campaign c)
        {
            if (entries == null || c == null) return null;
            return entries.FirstOrDefault(e => e.IsCustom && e.name == c.name && LocalCreator(e.creator) == (c.creator ?? ""));
        }

        private static bool RowsAllowed => Enabled && entries != null && filesEnabled;

        /// <summary>The server marker of an installed campaign folder, or null (not downloaded by EX).</summary>
        public static Marker ReadMarker(CustomCampaigns.Campaign c)
        {
            if (c == null || string.IsNullOrEmpty(c.folder)) return null;
            if (markerCache.TryGetValue(c.folder, out Marker cached)) return cached;
            Marker m = null;
            try
            {
                string path = Path.Combine(c.folder, MarkerFileName);
                if (File.Exists(path)) m = JsonConvert.DeserializeObject<Marker>(File.ReadAllText(path));
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't read the marker in " + c.folder + ": " + e.Message);
            }
            markerCache[c.folder] = m;
            return m;
        }

        /// <summary>The server entry when an installed campaign has a newer version on the server, else null.</summary>
        private static Entry UpdateFor(CustomCampaigns.Campaign c)
        {
            if (!RowsAllowed) return null;
            Marker m = ReadMarker(c);
            if (m == null || string.IsNullOrEmpty(m.manifestHash)) return null;
            Entry e = FindServer(c);
            if (e == null || string.IsNullOrEmpty(e.manifestHash)) return null;
            return string.Equals(e.manifestHash, m.manifestHash, StringComparison.OrdinalIgnoreCase) ? null : e;
        }

        /// <summary>Sub label suffix for an installed campaign's own row ("" when there's no update).</summary>
        public static string UpdateSubSuffix(CustomCampaigns.Campaign c)
        {
            return UpdateFor(c) != null ? " · Update available" : "";
        }

        /// <summary>The Update row under an installed campaign, or null when there's nothing to update.</summary>
        public static ViewRow? BuildUpdateRow(CustomCampaigns.Campaign c)
        {
            Entry e = UpdateFor(c);
            if (e == null) return null;

            string label = "Update " + c.name;
            string sub = "Version " + e.version + " · " + FormatBytes(e.totalBytes);
            downloads.TryGetValue(e.campaignId, out DownloadState st);
            if (st != null && st.running)
                return ViewRow.DisabledRow(label, DownloadColor, ProgressText(st), UpdateActionId(e));
            if (st != null && st.failed) sub = "Update failed" + (string.IsNullOrEmpty(st.error) ? "" : " (" + st.error + ")") + " - shoot to retry";

            Entry captured = e;
            CustomCampaigns.Campaign local = c;
            return ViewRow.ActionRow(label, DownloadColor, () => StartDownload(captured, local), sub, UpdateActionId(e));
        }

        /// <summary>Rows for the published custom campaigns that aren't installed (with a title row), or none.</summary>
        public static List<ViewRow> BuildDownloadRows()
        {
            var rows = new List<ViewRow>();
            if (!RowsAllowed) return rows;

            foreach (Entry e in entries)
            {
                if (!e.IsCustom) continue;
                downloads.TryGetValue(e.campaignId, out DownloadState st);
                bool running = st != null && st.running;
                if (!running && FindLocal(e) != null) continue; // installed

                string label = string.IsNullOrEmpty(e.creator) ? e.name : e.name + " — " + e.creator;
                if (running)
                {
                    rows.Add(ViewRow.DisabledRow(label, DownloadColor, ProgressText(st), ActionId(e)));
                    continue;
                }
                string sub = "Download (" + FormatBytes(e.totalBytes) + ")";
                if (st != null && st.failed) sub = "Download failed" + (string.IsNullOrEmpty(st.error) ? "" : " (" + st.error + ")") + " - shoot to retry";
                Entry captured = e;
                rows.Add(ViewRow.ActionRow(label, DownloadColor, () => StartDownload(captured, null), sub, ActionId(e)));
            }

            if (rows.Count > 0)
                rows.Insert(0, ViewRow.LabelRow("On the AudicaEX server", PlaylistNav.PlaylistTitleColor,
                    rows.Count + " campaign" + (rows.Count != 1 ? "s" : "") + " to download"));
            return rows;
        }

        private static Color DownloadColor => ColorSettings.RowDownloadable.Value;

        private static string ProgressText(DownloadState st)
        {
            if (st.fileCount <= 0) return st.update ? "Updating..." : "Downloading...";
            return (st.update ? "Updating " : "Downloading ") + Math.Min(st.fileIndex + 1, st.fileCount) + "/" + st.fileCount +
                   " · " + Math.Max(0, st.percent) + "%";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "0 KB";
            if (bytes < 1024L * 1024L) return Math.Max(1L, bytes / 1024L) + " KB";
            if (bytes < 1024L * 1024L * 1024L) return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " GB";
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Download / update
        // ══════════════════════════════════════════════════════════════════════

        private static void StartDownload(Entry e, CustomCampaigns.Campaign existing)
        {
            if (e == null) return;
            if (downloads.TryGetValue(e.campaignId, out DownloadState old) && old.running) return;

            var st = new DownloadState { running = true, update = existing != null };
            downloads[e.campaignId] = st;
            DebugLog.Log(Tag + (st.update ? "updating " : "downloading ") + e.name + " (" + e.campaignId + ")");
            FolderRowManager.RefreshListInPlace();
            MelonCoroutines.Start(DownloadCoroutine(e, existing, st));
        }

        private static void Fail(Entry e, DownloadState st, string error, string tempDir)
        {
            st.running = false;
            st.failed = true;
            st.error = error;
            DebugLog.Log(Tag + (st.update ? "update of " : "download of ") + e.name + " failed: " + error);
            TryDeleteDir(tempDir);
            FolderRowManager.RefreshListInPlace();
        }

        private static IEnumerator DownloadCoroutine(Entry e, CustomCampaigns.Campaign existing, DownloadState st)
        {
            string tempDir = Path.Combine(WorkDir, e.campaignId);
            string actionId = st.update ? UpdateActionId(e) : ActionId(e);
            string rowLabel = st.update ? "Update " + existing.name
                                        : (string.IsNullOrEmpty(e.creator) ? e.name : e.name + " — " + e.creator);

            // ── 1. Manifest ────────────────────────────────────────────────
            Manifest manifest = null;
            string manifestError = null;
            UnityWebRequest req = UnityWebRequest.Get(ExScoring.ServerBaseUrl + "/api/campaigns/" + Uri.EscapeDataString(e.campaignId));
            try
            {
                req.timeout = ManifestTimeoutSeconds;
                yield return req.SendWebRequest();
                if (req.isNetworkError || req.isHttpError)
                {
                    manifestError = req.responseCode == 404 ? "not on the server any more" : "couldn't reach the server";
                    DebugLog.Log(Tag + "manifest failed (" + req.responseCode + "): " + req.error);
                }
                else
                {
                    try { manifest = JsonConvert.DeserializeObject<Manifest>(req.downloadHandler.text); }
                    catch (Exception ex) { DebugLog.Log(Tag + "couldn't parse the manifest: " + ex.Message); }
                    if (manifest == null || manifest.files == null) manifestError = "bad manifest";
                }
            }
            finally
            {
                req.Dispose();
            }
            if (manifestError != null) { Fail(e, st, manifestError, null); yield break; }

            // ── 2. Where it goes ───────────────────────────────────────────
            string campaignsDir = CustomCampaigns.CampaignsDirectory;
            string folderName = !string.IsNullOrEmpty(manifest.folderName) ? manifest.folderName : e.folderName;
            string targetDir;
            if (existing != null)
            {
                targetDir = existing.folder; // an update keeps the player's folder, whatever its name
            }
            else
            {
                if (!IsSafeName(folderName)) { Fail(e, st, "bad folder name", null); yield break; }
                targetDir = Path.Combine(campaignsDir, folderName);
                if (Directory.Exists(targetDir)) { Fail(e, st, "folder \"" + folderName + "\" already exists", null); yield break; }
            }

            List<ManifestFile> files = manifest.files.Where(f => f != null && !string.IsNullOrEmpty(f.fileName)).ToList();
            // Mod dlls bundled in a campaign package (e.g. Terra ships ArenaLoader, CustomCampaign…) are
            // never downloaded: EX doesn't need them and code shouldn't come from a campaign download.
            int skipped = files.RemoveAll(f => f.fileName.Trim().EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
            if (skipped > 0) DebugLog.Log(Tag + e.name + ": skipped " + skipped + " .dll file(s)");
            foreach (ManifestFile f in files)
            {
                if (!IsSafeName(f.fileName) || string.IsNullOrEmpty(f.url) || string.IsNullOrEmpty(f.sha256))
                {
                    Fail(e, st, "bad file entry " + f.fileName, null);
                    yield break;
                }
            }
            if (!files.Any(f => f.fileName.EndsWith(".campaign", StringComparison.OrdinalIgnoreCase)))
            {
                Fail(e, st, "no .campaign file", null);
                yield break;
            }

            if (!CreateTempDir(tempDir)) { Fail(e, st, "couldn't create a temp folder", null); yield break; }

            // ── 3. Files ───────────────────────────────────────────────────
            st.fileCount = files.Count;
            for (int i = 0; i < files.Count; i++)
            {
                ManifestFile f = files[i];
                st.fileIndex = i;
                st.percent = 0;
                VirtualSongList.UpdateActionRowText(actionId, rowLabel, ProgressText(st));

                byte[] bytes = null;
                string error = null;
                UnityWebRequest fr = UnityWebRequest.Get(AbsoluteUrl(f.url));
                try
                {
                    fr.timeout = FileTimeoutSeconds;
                    var op = fr.SendWebRequest();
                    float nextUpdate = 0f;
                    while (!op.isDone)
                    {
                        if (Time.realtimeSinceStartup >= nextUpdate)
                        {
                            nextUpdate = Time.realtimeSinceStartup + 0.25f;
                            try { st.percent = Mathf.Clamp(Mathf.RoundToInt(fr.downloadProgress * 100f), 0, 100); } catch { }
                            VirtualSongList.UpdateActionRowText(actionId, rowLabel, ProgressText(st));
                        }
                        yield return null;
                    }

                    if (fr.isNetworkError || fr.isHttpError)
                    {
                        string body = "";
                        try { body = fr.downloadHandler != null ? fr.downloadHandler.text : ""; } catch { }
                        if (fr.responseCode == 503 || (body != null && body.Contains("CAMPAIGN_FILES_DISABLED")))
                        {
                            filesEnabled = false; // hides the rows until the next list fetch
                            error = "downloads are off on the server";
                        }
                        else
                        {
                            error = "couldn't download " + f.fileName;
                        }
                        DebugLog.Log(Tag + f.fileName + " failed (" + fr.responseCode + "): " + fr.error);
                    }
                    else
                    {
                        try { bytes = CopyBytes(fr.downloadHandler.data); }
                        catch (Exception ex)
                        {
                            error = "couldn't read " + f.fileName;
                            DebugLog.Log(Tag + f.fileName + ": reading the reply failed: " + ex.Message);
                        }
                    }
                }
                finally
                {
                    fr.Dispose();
                }
                if (error != null) { Fail(e, st, error, tempDir); yield break; }

                if (bytes == null || bytes.LongLength != f.size)
                {
                    DebugLog.Log(Tag + f.fileName + ": size " + (bytes?.LongLength ?? -1) + " instead of " + f.size);
                    Fail(e, st, "size mismatch on " + f.fileName, tempDir);
                    yield break;
                }
                string sha = Sha256Hex(bytes);
                if (!string.Equals(sha, f.sha256, StringComparison.OrdinalIgnoreCase))
                {
                    DebugLog.Log(Tag + f.fileName + ": sha256 " + sha + " instead of " + f.sha256);
                    Fail(e, st, "checksum mismatch on " + f.fileName, tempDir);
                    yield break;
                }

                try
                {
                    string target = Path.Combine(tempDir, f.fileName);
                    string part = target + ".part";
                    File.WriteAllBytes(part, bytes);
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(part, target);
                }
                catch (Exception ex)
                {
                    DebugLog.Log(Tag + "writing " + f.fileName + " failed: " + ex.Message);
                    Fail(e, st, "couldn't write " + f.fileName, tempDir);
                    yield break;
                }
                bytes = null;
            }

            // ── 4. Marker ──────────────────────────────────────────────────
            try
            {
                var marker = new Marker
                {
                    campaignId = e.campaignId,
                    manifestHash = manifest.manifestHash ?? e.manifestHash,
                    version = manifest.version != 0 ? manifest.version : e.version,
                    name = e.name,
                    creator = e.creator
                };
                File.WriteAllText(Path.Combine(tempDir, MarkerFileName), JsonConvert.SerializeObject(marker, Formatting.Indented));
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "writing the marker failed: " + ex.Message);
                Fail(e, st, "couldn't write the marker", tempDir);
                yield break;
            }

            // ── 5. Swap in ─────────────────────────────────────────────────
            string swapError = SwapIn(tempDir, targetDir, e.campaignId);
            if (swapError != null) { Fail(e, st, swapError, tempDir); yield break; }

            markerCache.Remove(targetDir);
            st.running = false;
            st.failed = false;
            st.error = null;
            DebugLog.Log(Tag + (st.update ? "updated " : "installed ") + e.name + " in " + targetDir);
            PlaylistUtil.Popup((st.update ? "Updated " : "Downloaded ") + e.name);
            RequestReload();
        }

        /// <summary>Moves the finished temp folder into place (an update moves the old folder aside first). Null on success.</summary>
        private static string SwapIn(string tempDir, string targetDir, string campaignId)
        {
            string backupDir = null;
            try
            {
                string parent = Path.GetDirectoryName(targetDir);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) Directory.CreateDirectory(parent);

                if (Directory.Exists(targetDir))
                {
                    backupDir = Path.Combine(WorkDir, campaignId + ".old");
                    TryDeleteDir(backupDir);
                    Directory.Move(targetDir, backupDir);
                }
                Directory.Move(tempDir, targetDir);
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "moving the campaign into " + targetDir + " failed: " + ex.Message);
                if (backupDir != null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
                {
                    try { Directory.Move(backupDir, targetDir); }
                    catch (Exception ex2) { DebugLog.Log(Tag + "putting the old folder back failed: " + ex2.Message + " (it's in " + backupDir + ")"); }
                }
                return "couldn't move the folder into place";
            }

            if (backupDir != null) TryDeleteDir(backupDir);
            return null;
        }

        // ── Reload once it's safe ───────────────────────────────────────────

        private static void RequestReload()
        {
            reloadPending = true;
            if (reloadWaiterRunning) return;
            reloadWaiterRunning = true;
            MelonCoroutines.Start(ReloadWhenSafe());
        }

        /// <summary>
        /// The reload swaps the official campaign back in and rebuilds every Campaign object, so it
        /// waits until no campaign song is armed and the player isn't inside a campaign's
        /// difficulty or tier view (the campaign list itself is fine).
        /// </summary>
        private static IEnumerator ReloadWhenSafe()
        {
            while (reloadPending)
            {
                bool safe = !CampaignFolders.LaunchArmed &&
                            (!FolderRowManager.InCampaignNav || CampaignFolders.ListViewShown);
                if (safe)
                {
                    reloadPending = false;
                    try
                    {
                        markerCache.Clear();
                        CustomCampaigns.Reload();
                        CustomCampaigns.ProcessPendingSongs();
                    }
                    catch (Exception ex)
                    {
                        DebugLog.Log(Tag + "reloading the campaigns failed: " + ex);
                    }
                    FolderRowManager.RefreshListInPlace();
                    break;
                }
                yield return new WaitForSecondsRealtime(0.5f);
            }
            reloadWaiterRunning = false;
            if (reloadPending) RequestReload(); // another download finished meanwhile
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Main-menu Total panel: campaigns as extra lists
        // ══════════════════════════════════════════════════════════════════════

        public static bool IsCampaignListId(string listId) =>
            !string.IsNullOrEmpty(listId) && listId.StartsWith(ListIdPrefix, StringComparison.Ordinal);

        /// <summary>
        /// The song lists plus one entry per published campaign (after the lists), for the Total
        /// panel's list slider. Null lists stay null (the panel keeps what it had).
        /// </summary>
        public static List<ExScoring.SongListApiEntry> WithCampaigns(List<ExScoring.SongListApiEntry> lists, List<Entry> campaigns)
        {
            if (lists == null) return null;
            if (!Enabled || campaigns == null || campaigns.Count == 0) return lists;

            var merged = new List<ExScoring.SongListApiEntry>(lists);
            foreach (Entry e in campaigns)
            {
                if (e.difficulties == null || e.difficulties.Count == 0) continue; // nothing to rank yet
                merged.Add(new ExScoring.SongListApiEntry
                {
                    listId = ListIdPrefix + e.campaignId,
                    name = "Campaign: " + e.name,
                    songCount = e.songCount,
                    sortOrder = int.MaxValue
                });
            }
            return merged;
        }

        /// <summary>
        /// GET /api/leaderboard/campaign (Section 22.6), shaped like the list Totals, so it's parsed
        /// into a TotalLeaderboardApiResponse. Always calls onComplete once: the response, or null.
        /// </summary>
        public static void FetchCampaignLeaderboard(string listId, string difficulty, int limit, string view,
                                                    Action<ExScoring.TotalLeaderboardApiResponse> onComplete)
        {
            if (!IsCampaignListId(listId)) { onComplete?.Invoke(null); return; }
            if ((view == "self" || view == "friends") && string.IsNullOrEmpty(Config.ApiKey))
            {
                DebugLog.Log(Tag + "campaign ranking view=" + view + " needs an API key, aborting.");
                onComplete?.Invoke(null);
                return;
            }
            MelonCoroutines.Start(FetchCampaignLeaderboardCoroutine(listId, difficulty, limit, view, onComplete));
        }

        private static IEnumerator FetchCampaignLeaderboardCoroutine(string listId, string difficulty, int limit, string view,
                                                                    Action<ExScoring.TotalLeaderboardApiResponse> onComplete)
        {
            string campaignId = listId.Substring(ListIdPrefix.Length);
            string url = ExScoring.ServerBaseUrl + "/api/leaderboard/campaign?campaignId=" + Uri.EscapeDataString(campaignId) +
                         "&difficulty=" + Uri.EscapeDataString(difficulty) + "&limit=" + limit + "&offset=0&view=" + Uri.EscapeDataString(view);
            DebugLog.Log(Tag + "GET " + url);

            ExScoring.TotalLeaderboardApiResponse result = null;
            UnityWebRequest request = UnityWebRequest.Get(url);
            try
            {
                if (!string.IsNullOrEmpty(Config.ApiKey))
                    request.SetRequestHeader("Authorization", "ApiKey " + Config.ApiKey);
                request.timeout = ListTimeoutSeconds;
                yield return request.SendWebRequest();

                if (request.isNetworkError || request.isHttpError)
                {
                    string body = request.downloadHandler != null ? request.downloadHandler.text : "";
                    DebugLog.Log(Tag + "campaign ranking failed (" + request.responseCode + "): " + request.error + " | " + body);
                }
                else
                {
                    try
                    {
                        result = JsonConvert.DeserializeObject<ExScoring.TotalLeaderboardApiResponse>(request.downloadHandler.text);
                        if (result != null)
                        {
                            result.listId = listId;
                            Entry e = entries?.FirstOrDefault(x => x.campaignId == campaignId);
                            result.listName = e != null ? e.name : campaignId;
                        }
                        DebugLog.Log(Tag + "campaign ranking: " + (result?.entries?.Length ?? 0) + " entries, songsEligible=" + (result?.songsEligible ?? -1));
                    }
                    catch (Exception ex)
                    {
                        DebugLog.Log(Tag + "couldn't parse the campaign ranking: " + ex.Message);
                        result = null;
                    }
                }
            }
            finally
            {
                request.Dispose();
            }

            try { onComplete?.Invoke(result); }
            catch (Exception ex) { DebugLog.Log(Tag + "ranking callback threw: " + ex); }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Helpers
        // ══════════════════════════════════════════════════════════════════════

        private static string AbsoluteUrl(string url)
        {
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return url;
            return ExScoring.ServerBaseUrl + (url.StartsWith("/") ? url : "/" + url);
        }

        /// <summary>A plain file or folder name: no path, nothing Windows refuses, not "." or "..".</summary>
        private static bool IsSafeName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..") return false;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0) return false;
            if (name.EndsWith(" ") || name.EndsWith(".")) return false;
            return true;
        }

        private static bool CreateTempDir(string dir)
        {
            try
            {
                TryDeleteDir(dir);
                Directory.CreateDirectory(dir);
                return true;
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't create " + dir + ": " + e.Message);
                return false;
            }
        }

        private static void TryDeleteDir(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "couldn't delete " + dir + ": " + e.Message);
            }
        }

        // The interop property may be an Il2Cpp array: copy it into a managed one.
        private static byte[] CopyBytes(UnhollowerBaseLib.Il2CppStructArray<byte> data)
        {
            if (data == null) return null;
            int n = data.Length;
            var bytes = new byte[n];
            for (int i = 0; i < n; i++) bytes[i] = data[i];
            return bytes;
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(64);
                foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }
}