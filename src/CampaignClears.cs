using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MelonLoader;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ExScoringMod
{
    /// <summary>
    /// Campaign clear badges (ApiContract v2.68).
    ///
    /// - Reporting: after a run upload succeeds for a campaign run on the campaign's last tier
    ///   (ApiClient.SubmitRunCoroutine), POST /api/campaigns/:campaignId/clears { difficulty }.
    ///   The server checks that every last-tier song has a passing campaign run and is idempotent,
    ///   so a 409 only means other last-tier songs are still missing; the next last-tier upload
    ///   tries again. The result is only logged.
    /// - Display: GET /api/users/me/campaign-clears (on entering the campaign list) says which
    ///   campaign+difficulty the player has cleared. The campaign's difficulty view shows the
    ///   difficulty's clear badge (GET /api/campaigns clearBadges) and "Cleared".
    ///
    /// campaignId comes from ServerCampaigns' list, matched on source + name + creator.
    /// </summary>
    internal static class CampaignClears
    {
        private const string Tag = "[CampaignClear] ";
        private const int RequestTimeoutSeconds = 15;
        private const float MyClearsRefreshSeconds = 60f;
        private const string ClearedColor = "#7CE07C";

        // ── State for the current API key (reset when the key changes) ─────────
        private static string stateApiKey;
        // "campaignId|difficulty" the server has as cleared (from me/campaign-clears or a 200).
        private static readonly HashSet<string> cleared = new HashSet<string>();
        // "campaignId|difficulty" answered 404 NO_STRUCTURE: retried on a later session.
        private static readonly HashSet<string> noStructure = new HashSet<string>();
        // campaignId answered 404 CAMPAIGN_NOT_FOUND: stopped for that campaign.
        private static readonly HashSet<string> notFound = new HashSet<string>();
        // "campaignId|difficulty" with a report in flight.
        private static readonly HashSet<string> inFlight = new HashSet<string>();
        // 401 or 403 (SUBMISSIONS_BLOCKED): no more reports with this key.
        private static bool stopped;

        // 404 without a JSON error: server before v2.68. Stays for the session, whatever the key.
        private static bool notSupported;

        private static float myClearsFetchedAt = -1000f;
        private static bool myClearsLoading;
        private static int myClearsVersion; // bumped on a key change, so an older answer is dropped

        private sealed class ClearRequest
        {
            public string difficulty;
        }

        private static string Key(string campaignId, string difficulty) => campaignId + "|" + difficulty;

        private static void SyncApiKey()
        {
            string key = Config.ApiKey ?? "";
            if (key == stateApiKey) return;
            stateApiKey = key;
            cleared.Clear();
            noStructure.Clear();
            notFound.Clear();
            stopped = false;
            myClearsFetchedAt = -1000f;
            myClearsVersion++;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Reporting
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Called by ApiClient once a campaign run on the campaign's last tier has been uploaded
        /// (200/201). <paramref name="apiKey"/> is the key the run was uploaded with.
        /// </summary>
        public static void OnLastTierRunUploaded(ExScoring.RunCampaignData campaign, string apiKey)
        {
            try
            {
                if (campaign == null || string.IsNullOrEmpty(campaign.source) || string.IsNullOrEmpty(campaign.name)
                    || string.IsNullOrEmpty(campaign.difficulty))
                    return;
                if (!Config.EnableScoreUpload || string.IsNullOrEmpty(apiKey) || apiKey != Config.ApiKey) return;

                SyncApiKey();
                if (notSupported || stopped) return;

                string source = campaign.source, name = campaign.name, creator = campaign.creator, difficulty = campaign.difficulty;
                string label = Label(name, creator);

                ServerCampaigns.FetchList(list =>
                {
                    try
                    {
                        ReportWithList(source, name, creator, difficulty, label, apiKey);
                    }
                    catch (Exception ex)
                    {
                        DebugLog.Log(Tag + "report for " + label + " failed: " + ex);
                    }
                });
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "OnLastTierRunUploaded failed: " + ex);
            }
        }

        private static void ReportWithList(string source, string name, string creator, string difficulty, string label, string apiKey)
        {
            if (apiKey != Config.ApiKey) return; // key changed meanwhile
            SyncApiKey();
            if (notSupported || stopped) return;

            ServerCampaigns.Entry entry = ServerCampaigns.FindEntry(source, name, creator);
            if (entry == null)
            {
                DebugLog.Log(Tag + label + " isn't in the server's campaign list (or the list couldn't be fetched), no clear report.");
                return;
            }

            string key = Key(entry.campaignId, difficulty);
            if (notFound.Contains(entry.campaignId))
            {
                DebugLog.Log(Tag + label + ": server said CAMPAIGN_NOT_FOUND earlier, not reporting.");
                return;
            }
            if (noStructure.Contains(key))
            {
                DebugLog.Log(Tag + label + " " + difficulty + ": no official structure on the server yet, retried next session.");
                return;
            }
            if (cleared.Contains(key))
            {
                DebugLog.Log(Tag + label + " " + difficulty + " is already recorded as cleared on the server.");
                return;
            }
            if (!inFlight.Add(key)) return;

            MelonCoroutines.Start(PostClearCoroutine(entry.campaignId, label, difficulty, apiKey));
        }

        private static IEnumerator PostClearCoroutine(string campaignId, string label, string difficulty, string apiKey)
        {
            string key = Key(campaignId, difficulty);
            string url = ExScoring.ServerBaseUrl + "/api/campaigns/" + Uri.EscapeDataString(campaignId) + "/clears";
            byte[] body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new ClearRequest { difficulty = difficulty }));

            DebugLog.Log(Tag + "POST " + url + " (" + label + ", " + difficulty + ")");

            long code = 0;
            bool networkError = false;
            string error = null;
            string text = null;

            UnityWebRequest request = new UnityWebRequest(url, "POST");
            try
            {
                request.uploadHandler = new UploadHandlerRaw(body);
                request.downloadHandler = new DownloadHandlerBuffer();
                request.SetRequestHeader("Content-Type", "application/json");
                request.SetRequestHeader("Authorization", "ApiKey " + apiKey);
                request.timeout = RequestTimeoutSeconds;

                yield return request.SendWebRequest();

                code = request.responseCode;
                networkError = request.isNetworkError;
                error = request.error;
                text = request.downloadHandler != null ? request.downloadHandler.text : null;
            }
            finally
            {
                request.Dispose();
                inFlight.Remove(key);
            }

            if (apiKey != Config.ApiKey)
            {
                DebugLog.Log(Tag + "API key changed while reporting " + label + " " + difficulty + ", answer dropped.");
                yield break;
            }

            try
            {
                HandleClearAnswer(campaignId, label, difficulty, code, networkError, error, text);
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "handling the answer for " + label + " " + difficulty + " failed: " + ex);
            }
        }

        private static void HandleClearAnswer(string campaignId, string label, string difficulty,
                                              long code, bool networkError, string error, string text)
        {
            string key = Key(campaignId, difficulty);
            string what = label + " " + difficulty;

            if (networkError || code == 0)
            {
                DebugLog.Log(Tag + "report for " + what + " failed (network): " + error + ". Tried again after the next last-tier upload.");
                return;
            }

            JObject json = TryParseObject(text);
            string err = StringField(json, "error");

            if (code == 200 || code == 201)
            {
                bool newly = json != null && json["newlyCleared"] != null && json["newlyCleared"].Type == JTokenType.Boolean
                             && (bool)json["newlyCleared"];
                string badgeName = null;
                if (json != null && json["badge"] is JObject badge) badgeName = StringField(badge, "name") ?? StringField(badge, "id");

                cleared.Add(key);
                if (newly)
                    DebugLog.Log(Tag + "Campaign cleared! " + what + (badgeName != null ? ". Badge: " + badgeName : " (no badge for this difficulty)"));
                else
                    DebugLog.Log(Tag + what + " was already recorded as cleared.");

                RefreshCampaignViews();
                return;
            }

            switch (code)
            {
                case 409:
                    if (err == "CLEAR_NOT_VERIFIED")
                    {
                        string missing = json != null && json["missingSlots"] != null ? json["missingSlots"].ToString(Formatting.None) : "?";
                        DebugLog.Log(Tag + what + " not verified yet: last-tier slots without a passing campaign run on the server: " + missing);
                    }
                    else
                    {
                        DebugLog.Log(Tag + what + ": 409 " + (err ?? "") + " | " + Trim(text));
                    }
                    return;

                case 404:
                    if (err == "NO_STRUCTURE")
                    {
                        noStructure.Add(key);
                        DebugLog.Log(Tag + what + ": the official structure isn't on the server yet, retried next session.");
                    }
                    else if (err == "CAMPAIGN_NOT_FOUND")
                    {
                        notFound.Add(campaignId);
                        DebugLog.Log(Tag + label + ": CAMPAIGN_NOT_FOUND (unpublished or removed), no more reports for it.");
                    }
                    else if (err == null)
                    {
                        notSupported = true;
                        DebugLog.Log(Tag + "404 without an error code: server older than v2.68, campaign clears off for this session.");
                    }
                    else
                    {
                        DebugLog.Log(Tag + what + ": 404 " + err);
                    }
                    return;

                case 401:
                case 403:
                    stopped = true;
                    DebugLog.Log(Tag + what + ": " + code + " " + (err ?? error ?? "") + ", no more clear reports with this key.");
                    return;

                default:
                    DebugLog.Log(Tag + what + ": unexpected answer " + code + " " + (err ?? error ?? "") + " | " + Trim(text));
                    return;
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  GET /api/users/me/campaign-clears
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>Campaign list entered (CampaignFolders.OnEnterCampaignNav): fetch the player's clears.</summary>
        public static void OnEnterCampaignNav()
        {
            try
            {
                SyncApiKey();
                if (notSupported || !ServerCampaigns.Enabled) return;
                if (string.IsNullOrEmpty(Config.ApiKey)) return;
                if (myClearsLoading) return;
                if (Time.realtimeSinceStartup - myClearsFetchedAt < MyClearsRefreshSeconds) return;

                myClearsLoading = true;
                MelonCoroutines.Start(FetchMyClearsCoroutine(Config.ApiKey, myClearsVersion));
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "OnEnterCampaignNav failed: " + ex);
            }
        }

        private static IEnumerator FetchMyClearsCoroutine(string apiKey, int version)
        {
            string url = ExScoring.ServerBaseUrl + "/api/users/me/campaign-clears";
            DebugLog.Log(Tag + "GET " + url);

            long code = 0;
            bool failed = false;
            string error = null;
            string text = null;

            UnityWebRequest request = UnityWebRequest.Get(url);
            try
            {
                request.SetRequestHeader("Authorization", "ApiKey " + apiKey);
                request.timeout = RequestTimeoutSeconds;
                yield return request.SendWebRequest();

                code = request.responseCode;
                failed = request.isNetworkError || request.isHttpError;
                error = request.error;
                text = request.downloadHandler != null ? request.downloadHandler.text : null;
            }
            finally
            {
                request.Dispose();
                myClearsLoading = false;
            }

            if (version != myClearsVersion || apiKey != Config.ApiKey) yield break; // key changed meanwhile
            myClearsFetchedAt = Time.realtimeSinceStartup;

            if (failed)
            {
                if (code == 404 && StringField(TryParseObject(text), "error") == null)
                {
                    notSupported = true;
                    DebugLog.Log(Tag + "me/campaign-clears: 404, server older than v2.68. Campaign clears off for this session.");
                }
                else
                {
                    DebugLog.Log(Tag + "me/campaign-clears failed (" + code + "): " + error + " | " + Trim(text));
                }
                yield break;
            }

            try
            {
                int added = ParseMyClears(text, out int seen);
                DebugLog.Log(Tag + "me/campaign-clears: " + seen + " clear(s), " + added + " new.");
                RefreshCampaignViews();
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "couldn't read me/campaign-clears (" + ex.Message + "): " + Trim(text));
            }
        }

        /// <summary>
        /// Reads the player's clears into <see cref="cleared"/>. Accepts a bare array or an object
        /// holding one ("clears"), each entry { campaignId, difficulty } or { campaignId,
        /// difficulties: [...] }, and also an object keyed by campaignId → [difficulties].
        /// Returns how many keys were new; <paramref name="seen"/> is how many it found.
        /// </summary>
        private static int ParseMyClears(string text, out int seen)
        {
            seen = 0;
            int added = 0;
            JToken root = JToken.Parse(text ?? "");

            JToken list = root;
            if (root is JObject obj) list = obj["clears"] ?? obj["campaignClears"];

            var found = new List<string>();

            if (list is JArray arr)
            {
                foreach (JToken item in arr)
                {
                    if (!(item is JObject o)) continue;
                    string id = StringField(o, "campaignId");
                    if (string.IsNullOrEmpty(id)) continue;

                    string diff = StringField(o, "difficulty");
                    if (!string.IsNullOrEmpty(diff)) found.Add(Key(id, diff));
                    else if (o["difficulties"] is JArray ds)
                        foreach (JToken d in ds)
                            if (d.Type == JTokenType.String) found.Add(Key(id, (string)d));
                }
            }
            else if (list is JObject byId)
            {
                foreach (JProperty p in byId.Properties())
                {
                    if (p.Value is JArray ds)
                        foreach (JToken d in ds)
                            if (d.Type == JTokenType.String) found.Add(Key(p.Name, (string)d));
                }
            }

            if (found.Count == 0 && list != null && list.HasValues)
                DebugLog.Log(Tag + "me/campaign-clears: shape not recognised: " + Trim(text));

            foreach (string k in found)
            {
                seen++;
                if (cleared.Add(k)) added++;
            }
            return added;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Display (campaign difficulty view)
        // ══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Text added to a difficulty row's sub label in the campaign difficulty view:
        /// " · [badge icon] Badge name · Cleared", either part only when it applies, or "" when
        /// the campaign isn't on the server, the server campaigns are hidden, or nothing applies.
        /// </summary>
        public static string DifficultySubSuffix(string source, string name, string creator, string difficulty)
        {
            try
            {
                if (!ServerCampaigns.Enabled || notSupported) return "";
                ServerCampaigns.Entry e = ServerCampaigns.FindEntry(source, name, creator);
                if (e == null) return "";

                SyncApiKey();
                ExScoring.BadgeInfo badge = null;
                if (e.clearBadges != null) e.clearBadges.TryGetValue(difficulty, out badge);
                bool done = !string.IsNullOrEmpty(Config.ApiKey) && cleared.Contains(Key(e.campaignId, difficulty));

                if (badge == null && !done) return "";

                var sb = new StringBuilder(" · ");
                if (badge != null)
                {
                    sb.Append(ExScoring.BadgeTagFor(badge)); // "" while a custom icon downloads
                    sb.Append("<noparse>").Append(badge.name ?? badge.id ?? "").Append("</noparse>");
                }
                if (done)
                {
                    if (badge != null) sb.Append(" · ");
                    sb.Append("<color=").Append(ClearedColor).Append(">Cleared</color>");
                }
                return sb.ToString();
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "difficulty label failed: " + ex.Message);
                return "";
            }
        }

        /// <summary>Badges.cs: a custom badge icon finished downloading.</summary>
        public static void OnBadgeIconReady(string badgeId)
        {
            RefreshCampaignViews();
        }

        /// <summary>Redraws the campaign list / difficulty view if one is on screen (not the tier view).</summary>
        private static void RefreshCampaignViews()
        {
            try
            {
                if (FolderRowManager.InCampaignNav && !FolderRowManager.InCampaignContents)
                    FolderRowManager.RefreshListInPlace();
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "refreshing the campaign view failed: " + ex.Message);
            }
        }

        // ══════════════════════════════════════════════════════════════════════
        //  Helpers
        // ══════════════════════════════════════════════════════════════════════

        private static string Label(string name, string creator)
            => string.IsNullOrEmpty(creator) ? name : name + " — " + creator;

        private static JObject TryParseObject(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            try
            {
                return JToken.Parse(text) as JObject;
            }
            catch
            {
                return null;
            }
        }

        private static string StringField(JObject o, string field)
        {
            if (o == null) return null;
            JToken t = o[field];
            return t != null && t.Type == JTokenType.String ? (string)t : null;
        }

        private static string Trim(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length > 300 ? text.Substring(0, 300) + "…" : text;
        }
    }
}