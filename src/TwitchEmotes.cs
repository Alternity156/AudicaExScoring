using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using MelonLoader;
using Newtonsoft.Json.Linq;
using TwitchChatter;
using UnhollowerBaseLib;
using UnityEngine;
using UnityEngine.Networking;

namespace ExScoringMod
{
    /// <summary>
    /// Emotes for the in-game Twitch chat: Twitch's own (including the newer "emotesv2_" ones the
    /// game's parser crashes on), BetterTTV, FrankerFaceZ and 7TV, animated.
    ///
    /// Every chat line passes through Submit before the game sees it. Its "emotes=" tag is rewritten:
    /// each Twitch emote and each word matching a third-party emote gets a made-up ID from
    /// 2,000,000,000 up, with positions in the game's units (text elements, not code points). The
    /// sprite for each ID is put into the game's own emote cache (TwitchEmoteCache._idSpriteMaps,
    /// all sizes) before the line is delivered, so TwitchText draws it without ever downloading.
    ///
    /// A line waits (in order) until its emotes are loaded, at most MaxWaitSeconds; whatever isn't
    /// ready then stays plain text. Images are 2x and drawn at half size (TwitchText's emoticon
    /// scale = 0.5), so they're sharper at the game's size.
    ///
    /// Animated emotes: every frame is packed into one atlas texture per emote, one sprite per
    /// frame. Tick swaps the sprite of each visible emote image (TwitchText._activeEmotes) when its
    /// frame changes. GIF and WebP are decoded on a worker thread (GifDecoder, WebPDecoder); PNG and
    /// JPEG go straight to ImageConversion.LoadImage.
    ///
    /// Downloads are cached in UserData/ExScoring/EmoteCache/{provider}/; emote lists too, as a
    /// fallback when a provider can't be reached.
    /// </summary>
    internal static class TwitchEmotes
    {
        private const string Tag = "[TwitchEmotes] ";

        private const int FirstFakeId = 2000000000;
        private const float MaxWaitSeconds = 3f;
        private const int MaxConcurrentDownloads = 6;
        private const int MaxAtlasSize = 2048;
        private const int MaxFrames = 200;
        private const int AtlasPadding = 2;
        private const float EmoteScaleFactor = 0.5f;   // 2x images at the game's 1x size

        // ── Settings (TwitchOptions) ──
        public static bool UseBttv = true;
        public static bool UseFfz = true;
        public static bool UseSevenTv = true;
        public static bool Animate = true;

        private enum Provider { Twitch, Bttv, Ffz, SevenTv }
        private enum State { Pending, Loading, Ready, Failed }

        private sealed class Emote
        {
            public Provider Provider;
            public string Id;
            public string Url;
            public int FakeId;
            public State State;
            public Sprite[] Sprites;       // one per frame
            public float[] FrameEnds;      // cumulative seconds, one per frame
            public float Duration;
            public Texture2D Texture;
            public bool Animated => Sprites != null && Sprites.Length > 1;
        }

        private sealed class EmoteSet
        {
            public readonly Dictionary<string, Emote> ByName = new Dictionary<string, Emote>(StringComparer.Ordinal);
            public bool Done;
        }

        private struct Occurrence
        {
            public int Start, End;   // code points, inclusive
            public Emote Emote;
        }

        private sealed class PendingLine
        {
            public string TagsBefore;   // "@a=1;b=2" up to the emotes value (null: no tags)
            public string TagsAfter;    // what follows the emotes value
            public bool HadEmotesTag;
            public string Head;         // ":nick!nick@host PRIVMSG #chan"
            public string Message;
            public string Channel;
            public string RoomId;
            public List<Occurrence> Occurrences;
            public bool Matched;        // third-party words looked up
            public float Deadline;
        }

        private sealed class DecodeResult
        {
            public Emote Emote;
            public byte[] Png;          // PNG/JPEG bytes for ImageConversion.LoadImage
            public bool IsAtlas;
            public int FrameW, FrameH, Cols, Frames;
            public int[] DelaysMs;
            public string Error;
        }

        private static bool initialized;
        private static string cacheRoot;

        private static readonly Dictionary<string, Emote> emotesByKey = new Dictionary<string, Emote>();
        private static readonly Dictionary<int, Emote> emotesByFakeId = new Dictionary<int, Emote>();
        private static int nextFakeId = FirstFakeId;

        private static readonly Dictionary<string, EmoteSet> sets = new Dictionary<string, EmoteSet>();
        private static readonly Dictionary<string, string> roomIdByChannel = new Dictionary<string, string>();

        private static readonly List<PendingLine> queue = new List<PendingLine>();
        private static readonly Queue<Emote> loadQueue = new Queue<Emote>();
        private static int activeDownloads;
        private static readonly ConcurrentQueue<DecodeResult> decoded = new ConcurrentQueue<DecodeResult>();

        private static readonly List<Emote> animated = new List<Emote>();
        private static readonly Dictionary<IntPtr, long> shownFrame = new Dictionary<IntPtr, long>();

        private static StreamChatView view;
        private static float nextViewSearch;
        private static string titleOverride;

        /// <summary>Emotes loaded and ready to draw (for the options page).</summary>
        public static int ReadyCount { get; private set; }

        public static void Init()
        {
            if (initialized) return;
            initialized = true;
            cacheRoot = Path.Combine(Application.dataPath, "..", "UserData", "ExScoring", "EmoteCache");
            try { Directory.CreateDirectory(cacheRoot); }
            catch (Exception e) { DebugLog.Log(Tag + "Can't create the cache folder: " + e.Message); }
        }

        // ════════════════════════════════════════════════════════════
        //  Line intake
        // ════════════════════════════════════════════════════════════

        /// <summary>
        /// A PRIVMSG line for the in-game chat (main thread). Delivered later, in order, through
        /// TwitchChatFix.DeliverChatLine with its emotes tag rewritten.
        /// </summary>
        public static void Submit(string line)
        {
            Init();
            if (!TwitchChatFix.ChatEnabled) return;   // in-game chat off: nothing to draw
            PendingLine p;
            try
            {
                p = Parse(line);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "Unreadable chat line dropped: " + e.Message);
                return;
            }
            if (p == null) return;

            if (!string.IsNullOrEmpty(p.Channel))
            {
                if (!string.IsNullOrEmpty(p.RoomId)) roomIdByChannel[p.Channel] = p.RoomId;
                else roomIdByChannel.TryGetValue(p.Channel, out p.RoomId);
            }

            p.Deadline = Time.unscaledTime + MaxWaitSeconds;
            EnsureGlobalSets();
            if (!string.IsNullOrEmpty(p.RoomId)) EnsureChannelSets(p.RoomId);

            foreach (Occurrence o in p.Occurrences) RequestLoad(o.Emote);
            TryMatch(p, false);
            queue.Add(p);
            Flush();
        }

        /// <summary>Removes emote positions from a non-chat line (USERNOTICE and the like): the game's
        /// parser throws on IDs that aren't numbers, and these lines aren't drawn anyway.</summary>
        public static string StripEmotesTag(string line)
        {
            if (line == null || line.Length == 0 || line[0] != '@') return line;
            int end = line.IndexOf(' ');
            if (end < 0) return line;
            int idx = FindTag(line, end, "emotes");
            if (idx < 0) return line;
            int valueStart = idx + "emotes=".Length;
            int valueEnd = line.IndexOf(';', valueStart);
            if (valueEnd < 0 || valueEnd > end) valueEnd = end;
            if (valueEnd == valueStart) return line;
            return line.Substring(0, valueStart) + line.Substring(valueEnd);
        }

        /// <summary>Learns channel → room-id from server lines (ROOMSTATE), for our own messages.</summary>
        public static void ObserveServerLine(string line)
        {
            if (line == null || line.Length == 0 || line[0] != '@') return;
            if (line.IndexOf(" ROOMSTATE #", StringComparison.Ordinal) < 0) return;
            try
            {
                int end = line.IndexOf(' ');
                string room = TagValue(line, end, "room-id");
                int c = line.IndexOf(" ROOMSTATE #", StringComparison.Ordinal) + " ROOMSTATE #".Length;
                int ce = line.IndexOf(' ', c);
                string chan = (ce < 0 ? line.Substring(c) : line.Substring(c, ce - c)).ToLowerInvariant();
                if (!string.IsNullOrEmpty(room) && chan.Length > 0) roomIdByChannel[chan] = room;
            }
            catch { }
        }

        private static PendingLine Parse(string line)
        {
            var p = new PendingLine();
            string rest = line;
            string tags = null;
            if (line.StartsWith("@", StringComparison.Ordinal))
            {
                int sp = line.IndexOf(' ');
                if (sp < 0) return null;
                tags = line.Substring(0, sp);
                rest = line.Substring(sp + 1);
            }
            int trail = rest.IndexOf(" :", StringComparison.Ordinal);
            if (trail < 0) return null;
            p.Head = rest.Substring(0, trail);
            p.Message = rest.Substring(trail + 2);

            string[] head = p.Head.Split(' ');
            if (head.Length >= 3) p.Channel = head[2].TrimStart('#').ToLowerInvariant();

            // "/me": the game would show the control characters; Twitch's emote positions are
            // relative to the inner text.
            if (p.Message.StartsWith("\u0001ACTION ", StringComparison.Ordinal))
            {
                string inner = p.Message.Substring(8);
                if (inner.EndsWith("\u0001", StringComparison.Ordinal)) inner = inner.Substring(0, inner.Length - 1);
                p.Message = inner;
            }

            string emotesValue = null;
            if (tags != null)
            {
                p.RoomId = TagValue(tags, tags.Length, "room-id");
                int idx = FindTag(tags, tags.Length, "emotes");
                if (idx >= 0)
                {
                    int vs = idx + "emotes=".Length;
                    int ve = tags.IndexOf(';', vs);
                    if (ve < 0) ve = tags.Length;
                    emotesValue = tags.Substring(vs, ve - vs);
                    p.TagsBefore = tags.Substring(0, vs);
                    p.TagsAfter = tags.Substring(ve);
                    p.HadEmotesTag = true;
                }
                else
                {
                    p.TagsBefore = tags + ";emotes=";
                    p.TagsAfter = "";
                }
            }

            p.Occurrences = new List<Occurrence>();
            int cpLength = CodePointCount(p.Message);
            if (!string.IsNullOrEmpty(emotesValue))
            {
                foreach (string group in emotesValue.Split('/'))
                {
                    int colon = group.IndexOf(':');
                    if (colon <= 0) continue;
                    string id = group.Substring(0, colon);
                    foreach (string range in group.Substring(colon + 1).Split(','))
                    {
                        int dash = range.IndexOf('-');
                        if (dash <= 0) continue;
                        int s, e;
                        if (!int.TryParse(range.Substring(0, dash), out s) || !int.TryParse(range.Substring(dash + 1), out e)) continue;
                        if (s < 0 || e < s || e >= cpLength) continue;
                        p.Occurrences.Add(new Occurrence { Start = s, End = e, Emote = GetEmote(Provider.Twitch, id, null) });
                    }
                }
            }
            return p;
        }

        // Finds "name=" at the start of a tag in tags[0..end). Returns its index or -1.
        private static int FindTag(string s, int end, string name)
        {
            int i = s[0] == '@' ? 1 : 0;
            while (i < end)
            {
                int semi = s.IndexOf(';', i);
                if (semi < 0 || semi > end) semi = end;
                if (semi - i > name.Length && string.CompareOrdinal(s, i, name, 0, name.Length) == 0 && s[i + name.Length] == '=')
                    return i;
                i = semi + 1;
            }
            return -1;
        }

        private static string TagValue(string s, int end, string name)
        {
            int idx = FindTag(s, end, name);
            if (idx < 0) return null;
            int vs = idx + name.Length + 1;
            int ve = s.IndexOf(';', vs);
            if (ve < 0 || ve > end) ve = end;
            return s.Substring(vs, ve - vs);
        }

        private static int CodePointCount(string s)
        {
            int n = 0;
            for (int i = 0; i < s.Length; i++)
            {
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
                n++;
            }
            return n;
        }

        // Third-party emotes: whole words, once the lists that apply have loaded (or the wait ran out).
        private static void TryMatch(PendingLine p, bool force)
        {
            if (p.Matched) return;
            if (!force && !ListsReady(p.RoomId)) return;
            p.Matched = true;
            if (!UseBttv && !UseFfz && !UseSevenTv) return;

            var taken = new List<Occurrence>(p.Occurrences);
            string msg = p.Message;
            int cp = 0, i = 0;
            while (i < msg.Length)
            {
                // Skip spaces.
                while (i < msg.Length && msg[i] == ' ') { i++; cp++; }
                if (i >= msg.Length) break;
                int wordStartChar = i, wordStartCp = cp;
                while (i < msg.Length && msg[i] != ' ')
                {
                    if (char.IsHighSurrogate(msg[i]) && i + 1 < msg.Length && char.IsLowSurrogate(msg[i + 1])) i++;
                    i++;
                    cp++;
                }
                string word = msg.Substring(wordStartChar, i - wordStartChar);
                int wordEndCp = cp - 1;

                bool overlaps = false;
                foreach (Occurrence o in taken)
                    if (o.Start <= wordEndCp && wordStartCp <= o.End) { overlaps = true; break; }
                if (overlaps) continue;

                Emote e = FindThirdParty(word, p.RoomId);
                if (e == null) continue;
                var occ = new Occurrence { Start = wordStartCp, End = wordEndCp, Emote = e };
                p.Occurrences.Add(occ);
                taken.Add(occ);
                RequestLoad(e);
            }
        }

        private static Emote FindThirdParty(string word, string roomId)
        {
            Emote e;
            if (!string.IsNullOrEmpty(roomId))
            {
                if (UseSevenTv && Lookup("7tv:" + roomId, word, out e)) return e;
                if (UseBttv && Lookup("bttv:" + roomId, word, out e)) return e;
                if (UseFfz && Lookup("ffz:" + roomId, word, out e)) return e;
            }
            if (UseSevenTv && Lookup("7tv:global", word, out e)) return e;
            if (UseBttv && Lookup("bttv:global", word, out e)) return e;
            if (UseFfz && Lookup("ffz:global", word, out e)) return e;
            return null;
        }

        private static bool Lookup(string setKey, string word, out Emote e)
        {
            e = null;
            EmoteSet set;
            return sets.TryGetValue(setKey, out set) && set.ByName.TryGetValue(word, out e);
        }

        private static bool ListsReady(string roomId)
        {
            if (UseBttv && !SetDone("bttv:global")) return false;
            if (UseFfz && !SetDone("ffz:global")) return false;
            if (UseSevenTv && !SetDone("7tv:global")) return false;
            if (string.IsNullOrEmpty(roomId)) return true;
            if (UseBttv && !SetDone("bttv:" + roomId)) return false;
            if (UseFfz && !SetDone("ffz:" + roomId)) return false;
            if (UseSevenTv && !SetDone("7tv:" + roomId)) return false;
            return true;
        }

        private static bool SetDone(string key)
        {
            EmoteSet s;
            return sets.TryGetValue(key, out s) && s.Done;
        }

        // ════════════════════════════════════════════════════════════
        //  Delivery
        // ════════════════════════════════════════════════════════════

        private static void Flush()
        {
            float now = Time.unscaledTime;
            foreach (PendingLine p in queue)
                if (!p.Matched) TryMatch(p, now >= p.Deadline);

            while (queue.Count > 0)
            {
                PendingLine p = queue[0];
                bool timedOut = now >= p.Deadline;
                if (!timedOut)
                {
                    if (!p.Matched) return;
                    bool waiting = false;
                    foreach (Occurrence o in p.Occurrences)
                        if (o.Emote.State == State.Pending || o.Emote.State == State.Loading) { waiting = true; break; }
                    if (waiting) return;
                }
                queue.RemoveAt(0);
                Deliver(p);
            }
        }

        private static void Deliver(PendingLine p)
        {
            string line;
            try
            {
                line = Rebuild(p);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "Couldn't rewrite a chat line's emotes, shown without them: " + e.Message);
                p.Occurrences.Clear();
                line = Rebuild(p);
            }
            TwitchChatFix.DeliverChatLine(line);
        }

        private static string Rebuild(PendingLine p)
        {
            var ready = new List<Occurrence>();
            foreach (Occurrence o in p.Occurrences)
                if (o.Emote.State == State.Ready && Register(o.Emote)) ready.Add(o);
            ready.Sort((a, b) => a.Start.CompareTo(b.Start));

            // Code points → the game's text elements (StringInfo), as tokenize counts them.
            string value = "";
            if (ready.Count > 0)
            {
                int[] cpToElement = CodePointToTextElement(p.Message);
                var byId = new Dictionary<int, StringBuilder>();
                var order = new List<int>();
                int lastEnd = -1;
                foreach (Occurrence o in ready)
                {
                    int s = cpToElement[o.Start], e = cpToElement[o.End];
                    if (s <= lastEnd) continue;   // overlapping ranges would break the game's parser
                    lastEnd = e;
                    StringBuilder sb;
                    if (!byId.TryGetValue(o.Emote.FakeId, out sb))
                    {
                        sb = new StringBuilder();
                        byId[o.Emote.FakeId] = sb;
                        order.Add(o.Emote.FakeId);
                    }
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(s).Append('-').Append(e);
                }
                var all = new StringBuilder();
                foreach (int id in order)
                {
                    if (all.Length > 0) all.Append('/');
                    all.Append(id).Append(':').Append(byId[id]);
                }
                value = all.ToString();
            }

            var line = new StringBuilder();
            if (p.TagsBefore != null)
                line.Append(p.TagsBefore).Append(value).Append(p.TagsAfter).Append(' ');
            else if (value.Length > 0)
                line.Append("@emotes=").Append(value).Append(' ');
            line.Append(p.Head).Append(" :").Append(p.Message);
            return line.ToString();
        }

        private static int[] CodePointToTextElement(string s)
        {
            int[] starts = StringInfo.ParseCombiningCharacters(s);   // UTF-16 start of each element
            var map = new List<int>(s.Length);
            int element = 0;
            for (int i = 0; i < s.Length; i++)
            {
                while (element + 1 < starts.Length && starts[element + 1] <= i) element++;
                map.Add(element);
                if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            }
            return map.ToArray();
        }

        // Puts the emote's first frame into every size map of the game's emote cache.
        private static bool Register(Emote e)
        {
            try
            {
                TwitchEmoteCache cache = TwitchEmoteCache._singleton;
                if (cache == null) return false;
                var maps = cache._idSpriteMaps;
                if (maps == null) return false;
                Sprite first = e.Sprites[0];
                if (first == null) return false;
                bool any = false;
                for (int i = 0; i < maps.Length; i++)
                {
                    var map = maps[i];
                    if (map == null) continue;
                    map[e.FakeId] = first;
                    any = true;
                }
                return any;
            }
            catch (Exception ex)
            {
                DebugLog.Log(Tag + "Couldn't add an emote to the game's cache: " + ex.Message);
                return false;
            }
        }

        // ════════════════════════════════════════════════════════════
        //  Emotes and lists
        // ════════════════════════════════════════════════════════════

        private static Emote GetEmote(Provider provider, string id, string url)
        {
            string key = provider + ":" + id;
            Emote e;
            if (emotesByKey.TryGetValue(key, out e)) return e;
            e = new Emote { Provider = provider, Id = id, Url = url ?? TwitchUrl(id), FakeId = nextFakeId++, State = State.Pending };
            emotesByKey[key] = e;
            emotesByFakeId[e.FakeId] = e;
            return e;
        }

        private static string TwitchUrl(string id)
        {
            return "https://static-cdn.jtvnw.net/emoticons/v2/" + id + "/default/dark/2.0";
        }

        private static void EnsureGlobalSets()
        {
            if (UseBttv) EnsureSet("bttv:global", "https://api.betterttv.net/3/cached/emotes/global", ParseBttv);
            if (UseFfz) EnsureSet("ffz:global", "https://api.frankerfacez.com/v1/set/global", ParseFfzGlobal);
            if (UseSevenTv) EnsureSet("7tv:global", "https://7tv.io/v3/emote-sets/global", ParseSevenTvSet);
        }

        private static void EnsureChannelSets(string roomId)
        {
            if (!IsDigits(roomId)) return;
            if (UseBttv) EnsureSet("bttv:" + roomId, "https://api.betterttv.net/3/cached/users/twitch/" + roomId, ParseBttv);
            if (UseFfz) EnsureSet("ffz:" + roomId, "https://api.frankerfacez.com/v1/room/id/" + roomId, ParseFfzRoom);
            if (UseSevenTv) EnsureSet("7tv:" + roomId, "https://7tv.io/v3/users/twitch/" + roomId, ParseSevenTvUser);
        }

        private static bool IsDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }

        private delegate void ListParser(JToken json, EmoteSet set);

        private static void EnsureSet(string key, string url, ListParser parser)
        {
            if (sets.ContainsKey(key)) return;
            var set = new EmoteSet();
            sets[key] = set;
            MelonCoroutines.Start(LoadSet(key, url, parser, set));
        }

        private static IEnumerator LoadSet(string key, string url, ListParser parser, EmoteSet set)
        {
            string file = Path.Combine(cacheRoot, "lists", SafeName(key) + ".json");
            string text = null;
            long code = 0;
            UnityWebRequest req = UnityWebRequest.Get(url);
            try
            {
                req.timeout = 15;
                yield return req.SendWebRequest();
                code = req.responseCode;
                if (!req.isNetworkError && !req.isHttpError) text = req.downloadHandler.text;
            }
            finally
            {
                req.Dispose();
            }

            bool fromCache = false;
            if (text == null && code == 404)
            {
                text = "{}";   // no account / no emotes on this provider
            }
            else if (text == null)
            {
                try { if (File.Exists(file)) { text = File.ReadAllText(file); fromCache = true; } }
                catch { }
            }

            if (text != null)
            {
                try
                {
                    parser(JToken.Parse(text), set);
                    if (!fromCache)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file));
                        File.WriteAllText(file, text);
                    }
                }
                catch (Exception e)
                {
                    DebugLog.Log(Tag + key + ": couldn't read the emote list: " + e.Message);
                }
            }
            else
            {
                DebugLog.Log(Tag + key + ": emote list unavailable (" + code + ").");
            }

            set.Done = true;
            DebugLog.Log(Tag + key + ": " + set.ByName.Count + " emotes" + (fromCache ? " (from cache)" : "") + ".");
            Flush();
        }

        // BTTV global: [ {id, code} ]; channel: { channelEmotes: [...], sharedEmotes: [...] }
        private static void ParseBttv(JToken json, EmoteSet set)
        {
            if (json is JArray) AddBttv((JArray)json, set);
            else if (json is JObject)
            {
                AddBttv(json["channelEmotes"] as JArray, set);
                AddBttv(json["sharedEmotes"] as JArray, set);
            }
        }

        private static void AddBttv(JArray list, EmoteSet set)
        {
            if (list == null) return;
            foreach (JToken t in list)
            {
                string id = (string)t["id"], name = (string)t["code"];
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
                set.ByName[name] = GetEmote(Provider.Bttv, id, "https://cdn.betterttv.net/emote/" + id + "/2x");
            }
        }

        // FFZ global: { default_sets: [n], sets: { "n": { emoticons: [...] } } }
        private static void ParseFfzGlobal(JToken json, EmoteSet set)
        {
            var defaults = json["default_sets"] as JArray;
            var all = json["sets"] as JObject;
            if (defaults == null || all == null) return;
            foreach (JToken d in defaults)
                AddFfz(all[d.ToString()]?["emoticons"] as JArray, set);
        }

        // FFZ room: { sets: { "n": { emoticons: [...] } } }
        private static void ParseFfzRoom(JToken json, EmoteSet set)
        {
            var all = json["sets"] as JObject;
            if (all == null) return;
            foreach (var prop in all.Properties())
                AddFfz(prop.Value?["emoticons"] as JArray, set);
        }

        private static void AddFfz(JArray list, EmoteSet set)
        {
            if (list == null) return;
            foreach (JToken t in list)
            {
                string id = t["id"]?.ToString(), name = (string)t["name"];
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name)) continue;
                string url = FfzUrl(t["animated"] as JObject) ?? FfzUrl(t["urls"] as JObject);
                if (url == null) continue;
                set.ByName[name] = GetEmote(Provider.Ffz, id, url);
            }
        }

        private static string FfzUrl(JObject urls)
        {
            if (urls == null) return null;
            string u = (string)urls["2"] ?? (string)urls["1"] ?? (string)urls["4"];
            if (string.IsNullOrEmpty(u)) return null;
            return u.StartsWith("//", StringComparison.Ordinal) ? "https:" + u : u;
        }

        // 7TV set: { emotes: [ {id, name, data: {host: {url, files: [{name, format}]}}} ] }
        private static void ParseSevenTvSet(JToken json, EmoteSet set)
        {
            AddSevenTv(json["emotes"] as JArray, set);
        }

        // 7TV user: { emote_set: { emotes: [...] } }
        private static void ParseSevenTvUser(JToken json, EmoteSet set)
        {
            var es = json["emote_set"] as JObject;
            if (es != null) AddSevenTv(es["emotes"] as JArray, set);
        }

        private static void AddSevenTv(JArray list, EmoteSet set)
        {
            if (list == null) return;
            foreach (JToken t in list)
            {
                string id = (string)t["id"], name = (string)t["name"];
                var host = t["data"]?["host"] as JObject;
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || host == null) continue;
                string baseUrl = (string)host["url"];
                var files = host["files"] as JArray;
                if (string.IsNullOrEmpty(baseUrl) || files == null) continue;

                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (JToken f in files) { string n = (string)f["name"]; if (n != null) names.Add(n); }
                string pick = null;
                foreach (string want in new[] { "2x.webp", "2x.gif", "2x.png", "1x.webp", "1x.gif", "1x.png" })
                    if (names.Contains(want)) { pick = want; break; }
                if (pick == null) continue;   // AVIF only

                if (baseUrl.StartsWith("//", StringComparison.Ordinal)) baseUrl = "https:" + baseUrl;
                set.ByName[name] = GetEmote(Provider.SevenTv, id, baseUrl + "/" + pick);
            }
        }

        // ════════════════════════════════════════════════════════════
        //  Loading
        // ════════════════════════════════════════════════════════════

        private static void RequestLoad(Emote e)
        {
            if (e.State != State.Pending) return;
            e.State = State.Loading;
            loadQueue.Enqueue(e);
        }

        private static string CachePath(Emote e)
        {
            return Path.Combine(cacheRoot, e.Provider.ToString().ToLowerInvariant(), SafeName(e.Id));
        }

        private static string SafeName(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            return sb.ToString();
        }

        private static void StartLoads()
        {
            while (loadQueue.Count > 0 && activeDownloads < MaxConcurrentDownloads)
            {
                Emote e = loadQueue.Dequeue();
                string path = CachePath(e);
                bool cached = false;
                try { cached = File.Exists(path); } catch { }
                if (cached)
                {
                    ThreadPool.QueueUserWorkItem(_ => Decode(e, null, path));
                }
                else
                {
                    activeDownloads++;
                    MelonCoroutines.Start(Download(e, path));
                }
            }
        }

        private static IEnumerator Download(Emote e, string path)
        {
            byte[] bytes = null;
            UnityWebRequest req = UnityWebRequest.Get(e.Url);
            try
            {
                req.timeout = 20;
                yield return req.SendWebRequest();
                if (!req.isNetworkError && !req.isHttpError)
                    bytes = CopyBytes(req.downloadHandler.data);
                else
                    DebugLog.Log(Tag + e.Provider + " emote " + e.Id + " download failed (" + req.responseCode + "): " + req.error);
            }
            finally
            {
                req.Dispose();
                activeDownloads--;
            }

            if (bytes == null || bytes.Length == 0)
            {
                e.State = State.Failed;
                Flush();
                yield break;
            }
            byte[] data = bytes;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllBytes(path, data);
                }
                catch { }
                Decode(e, data, null);
            });
        }

        private static byte[] CopyBytes(Il2CppStructArray<byte> data)
        {
            if (data == null) return null;
            int n = data.Length;
            var bytes = new byte[n];
            if (n > 0) Marshal.Copy(data.Pointer + 4 * IntPtr.Size, bytes, 0, n);
            return bytes;
        }

        // Worker thread: managed code only.
        private static void Decode(Emote e, byte[] data, string path)
        {
            var r = new DecodeResult { Emote = e };
            try
            {
                if (data == null) data = File.ReadAllBytes(path);
                ImageKind kind = ImageSniffer.Detect(data);
                if (kind == ImageKind.Png || kind == ImageKind.Jpeg)
                {
                    r.Png = data;   // ImageConversion handles these; APNG shows its first frame
                }
                else if (kind == ImageKind.Gif || kind == ImageKind.WebP)
                {
                    DecodedFrames f = kind == ImageKind.Gif ? GifDecoder.Decode(data, false, 1000) : WebPDecoder.Decode(data, false, 1000);
                    BuildAtlas(f, r);
                }
                else
                {
                    r.Error = "unsupported image format";
                }
            }
            catch (Exception ex)
            {
                r.Error = ex.Message;
                if (path != null) { try { File.Delete(path); } catch { } }   // corrupt cache: download again next session
            }
            decoded.Enqueue(r);
        }

        private static void BuildAtlas(DecodedFrames f, DecodeResult r)
        {
            int w = f.Width, h = f.Height;
            if (w <= 0 || h <= 0 || w > MaxAtlasSize || h > MaxAtlasSize) throw new FormatException("bad emote size " + w + "x" + h);

            // Delays: browsers treat 0-10 ms as 100 ms.
            var frames = new List<byte[]>(f.Frames);
            var delays = new List<int>();
            for (int i = 0; i < frames.Count; i++)
            {
                int d = i < f.DelaysMs.Count ? f.DelaysMs[i] : 100;
                delays.Add(d <= 10 ? 100 : d);
            }

            int cols = Math.Max(1, (MaxAtlasSize + AtlasPadding) / (w + AtlasPadding));
            int maxRows = Math.Max(1, (MaxAtlasSize + AtlasPadding) / (h + AtlasPadding));
            int capacity = Math.Min(MaxFrames, cols * maxRows);

            // Too many frames: keep every k-th, its delay covering the dropped ones.
            if (frames.Count > capacity)
            {
                int k = (frames.Count + capacity - 1) / capacity;
                var keptFrames = new List<byte[]>();
                var keptDelays = new List<int>();
                for (int i = 0; i < frames.Count; i += k)
                {
                    int sum = 0;
                    for (int j = i; j < Math.Min(frames.Count, i + k); j++) sum += delays[j];
                    keptFrames.Add(frames[i]);
                    keptDelays.Add(sum);
                }
                frames = keptFrames;
                delays = keptDelays;
            }

            int n = frames.Count;
            if (n < cols) cols = n;
            int rows = (n + cols - 1) / cols;
            int aw = cols * (w + AtlasPadding) - AtlasPadding;
            int ah = rows * (h + AtlasPadding) - AtlasPadding;
            var atlas = new byte[aw * ah * 4];
            for (int i = 0; i < n; i++)
            {
                int x0 = (i % cols) * (w + AtlasPadding);
                int y0 = (i / cols) * (h + AtlasPadding);
                byte[] src = frames[i];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(src, y * w * 4, atlas, ((y0 + y) * aw + x0) * 4, w * 4);
            }

            r.Png = StoredPng.Encode(atlas, aw, ah);
            r.IsAtlas = true;
            r.FrameW = w;
            r.FrameH = h;
            r.Cols = cols;
            r.Frames = n;
            r.DelaysMs = delays.ToArray();
        }

        // Main thread: textures and sprites.
        private static void FinishDecoded()
        {
            int budget = 8;   // spread big batches (a cache full of emotes) over frames
            DecodeResult r;
            while (budget-- > 0 && decoded.TryDequeue(out r))
            {
                Emote e = r.Emote;
                if (r.Error != null)
                {
                    DebugLog.Log(Tag + e.Provider + " emote " + e.Id + ": " + r.Error);
                    e.State = State.Failed;
                    continue;
                }
                try
                {
                    MakeSprites(e, r);
                    e.State = State.Ready;
                    ReadyCount++;
                    if (e.Animated) animated.Add(e);
                }
                catch (Exception ex)
                {
                    DebugLog.Log(Tag + e.Provider + " emote " + e.Id + ": couldn't build its texture: " + ex.Message);
                    e.State = State.Failed;
                }
            }
        }

        private static void MakeSprites(Emote e, DecodeResult r)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            var il2 = new Il2CppStructArray<byte>(r.Png.Length);
            Marshal.Copy(r.Png, 0, il2.Pointer + 4 * IntPtr.Size, r.Png.Length);
            if (!ImageConversion.LoadImage(tex, il2))
            {
                UnityEngine.Object.Destroy(tex);
                throw new FormatException("not a readable image");
            }
            tex.name = "ExScoringEmote_" + e.Provider + "_" + e.Id;
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            e.Texture = tex;

            var pivot = new Vector2(0.5f, 0.5f);
            if (!r.IsAtlas)
            {
                e.Sprites = new[] { NewSprite(tex, new Rect(0, 0, tex.width, tex.height), pivot) };
                e.FrameEnds = new[] { 1f };
                e.Duration = 1f;
                return;
            }

            e.Sprites = new Sprite[r.Frames];
            e.FrameEnds = new float[r.Frames];
            float t = 0f;
            for (int i = 0; i < r.Frames; i++)
            {
                int x = (i % r.Cols) * (r.FrameW + AtlasPadding);
                int yTop = (i / r.Cols) * (r.FrameH + AtlasPadding);
                // Texture rows go bottom-up; the atlas was laid out top-down.
                var rect = new Rect(x, tex.height - yTop - r.FrameH, r.FrameW, r.FrameH);
                e.Sprites[i] = NewSprite(tex, rect, pivot);
                t += r.DelaysMs[i] / 1000f;
                e.FrameEnds[i] = t;
            }
            e.Duration = t > 0f ? t : 1f;
        }

        private static Sprite NewSprite(Texture2D tex, Rect rect, Vector2 pivot)
        {
            Sprite s = Sprite.Create(tex, rect, pivot);
            s.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return s;
        }

        // ════════════════════════════════════════════════════════════
        //  Per frame
        // ════════════════════════════════════════════════════════════

        /// <summary>Called from ExScoring.OnUpdate.</summary>
        public static void Tick()
        {
            if (!initialized) return;
            try
            {
                FinishDecoded();
                StartLoads();
                if (queue.Count > 0) Flush();
                UpdateView();
                if (animated.Count > 0) AnimateVisible();
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "Tick failed: " + e.Message);
            }
        }

        private static void UpdateView()
        {
            if (view == null)
            {
                if (Time.unscaledTime < nextViewSearch) return;
                nextViewSearch = Time.unscaledTime + 2f;
                view = UnityEngine.Object.FindObjectOfType<StreamChatView>();
                if (view == null) return;
                titleOverride = null;
            }

            TwitchText text = view.twitchText;
            if (text != null && text.emoticonScaleFactor != EmoteScaleFactor)
                text.emoticonScaleFactor = EmoteScaleFactor;

            // While TwitchConnectorMod's chat is shown, the title names its channel.
            var title = view.channelName;
            if (title == null) return;
            string bridged = TwitchChatFix.BridgeActive ? TwitchConnectorRepair.JoinedChannel : null;
            if (!string.IsNullOrEmpty(bridged))
            {
                if (title.text != bridged) title.text = bridged;
                titleOverride = bridged;
            }
            else if (titleOverride != null)
            {
                titleOverride = null;
                string own = view.mConnectedToChannel;
                if (own != null) title.text = own;
            }
        }

        /// <summary>The game's StreamChatView, if it exists (for the options page).</summary>
        public static StreamChatView View
        {
            get
            {
                if (view == null) view = UnityEngine.Object.FindObjectOfType<StreamChatView>();
                return view;
            }
        }

        private static void AnimateVisible()
        {
            if (view == null) return;
            TwitchText text = view.twitchText;
            if (text == null) return;
            var active = text._activeEmotes;
            if (active == null) return;

            float now = Time.unscaledTime;
            int count = active.Count;
            for (int i = 0; i < count; i++)
            {
                TwitchText.Emote em = active[i];
                if (em == null) continue;
                TwitchEmoteImage img = em.image;
                if (img == null) continue;
                int id = img._emoteID;
                if (id < FirstFakeId) continue;
                Emote e;
                if (!emotesByFakeId.TryGetValue(id, out e) || !e.Animated) continue;

                int frame = 0;
                if (Animate)
                {
                    float t = now % e.Duration;
                    while (frame < e.FrameEnds.Length - 1 && t >= e.FrameEnds[frame]) frame++;
                }

                long key = ((long)id << 16) | (uint)frame;
                long last;
                IntPtr ptr = img.Pointer;
                if (shownFrame.TryGetValue(ptr, out last) && last == key) continue;
                shownFrame[ptr] = key;
                img.sprite = e.Sprites[frame];
            }

            if (shownFrame.Count > 512) shownFrame.Clear();
        }

        // ════════════════════════════════════════════════════════════
        //  Options
        // ════════════════════════════════════════════════════════════

        /// <summary>A provider was turned on: its lists load for the next lines.</summary>
        public static void OnSettingsChanged()
        {
            if (!initialized) return;
            EnsureGlobalSets();
            foreach (string room in new List<string>(roomIdByChannel.Values)) EnsureChannelSets(room);
        }

        /// <summary>Deletes the disk cache and reloads the emote lists. Emotes already shown stay loaded.</summary>
        public static void ClearCache()
        {
            Init();
            try
            {
                if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, true);
                Directory.CreateDirectory(cacheRoot);
            }
            catch (Exception e)
            {
                DebugLog.Log(Tag + "Couldn't clear the cache: " + e.Message);
            }

            // Lines still waiting on a list would wait on a set that's about to be replaced.
            foreach (PendingLine p in queue) p.Matched = true;
            sets.Clear();
            foreach (Emote e in emotesByKey.Values)
                if (e.State == State.Failed) e.State = State.Pending;   // retry next time it's used
            OnSettingsChanged();
        }

        public static long CacheSizeBytes()
        {
            try
            {
                if (cacheRoot == null || !Directory.Exists(cacheRoot)) return 0;
                long total = 0;
                foreach (string f in Directory.GetFiles(cacheRoot, "*", SearchOption.AllDirectories))
                    total += new FileInfo(f).Length;
                return total;
            }
            catch { return 0; }
        }
    }

    /// <summary>
    /// Minimal PNG writer (RGBA8, no compression: "stored" deflate blocks), so decoded GIF/WebP
    /// frames can go through ImageConversion.LoadImage like any downloaded image. Thread-safe.
    /// </summary>
    internal static class StoredPng
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        public static byte[] Encode(byte[] rgba, int w, int h)
        {
            int rowLen = w * 4 + 1;
            long rawLen = (long)rowLen * h;
            int blocks = (int)((rawLen + 65534) / 65535);
            long zlibLen = 2 + rawLen + 5L * blocks + 4;
            long total = 8 + (12 + 13) + (12 + zlibLen) + 12;
            if (total > int.MaxValue) throw new FormatException("image too large");

            var o = new byte[total];
            int p = 0;
            byte[] sig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            Buffer.BlockCopy(sig, 0, o, 0, 8);
            p = 8;

            // IHDR
            int chunk = p;
            p = BeginChunk(o, p, 13, "IHDR");
            p = Be32(o, p, (uint)w);
            p = Be32(o, p, (uint)h);
            o[p++] = 8; o[p++] = 6; o[p++] = 0; o[p++] = 0; o[p++] = 0;
            p = EndChunk(o, chunk, p);

            // IDAT
            chunk = p;
            p = BeginChunk(o, p, (uint)zlibLen, "IDAT");
            o[p++] = 0x78; o[p++] = 0x01;
            uint a = 1, b = 0;
            long remaining = rawLen;
            int row = 0, col = 0;   // position in the filtered stream: col 0 is the filter byte
            while (remaining > 0)
            {
                int len = (int)Math.Min(65535, remaining);
                remaining -= len;
                o[p++] = (byte)(remaining == 0 ? 1 : 0);
                o[p++] = (byte)len; o[p++] = (byte)(len >> 8);
                o[p++] = (byte)~len; o[p++] = (byte)(~len >> 8);
                while (len > 0)
                {
                    if (col == 0)
                    {
                        o[p++] = 0;   // filter: none
                        b = (b + a) % 65521;
                        col = 1;
                        len--;
                        continue;
                    }
                    int take = Math.Min(len, rowLen - col);
                    int src = row * w * 4 + (col - 1);
                    Buffer.BlockCopy(rgba, src, o, p, take);
                    for (int i = 0; i < take; i++)
                    {
                        a += o[p + i];
                        if (a >= 65521) a -= 65521;
                        b += a;
                        if (b >= 65521) b -= 65521;
                    }
                    p += take;
                    len -= take;
                    col += take;
                    if (col == rowLen) { col = 0; row++; }
                }
            }
            p = Be32(o, p, (b << 16) | a);
            p = EndChunk(o, chunk, p);

            // IEND
            chunk = p;
            p = BeginChunk(o, p, 0, "IEND");
            p = EndChunk(o, chunk, p);
            return o;
        }

        private static int BeginChunk(byte[] o, int p, uint len, string type)
        {
            p = Be32(o, p, len);
            for (int i = 0; i < 4; i++) o[p++] = (byte)type[i];
            return p;
        }

        // CRC over type + data (from chunkStart + 4), then appended.
        private static int EndChunk(byte[] o, int chunkStart, int p)
        {
            uint c = 0xFFFFFFFFu;
            for (int i = chunkStart + 4; i < p; i++) c = CrcTable[(c ^ o[i]) & 0xff] ^ (c >> 8);
            return Be32(o, p, c ^ 0xFFFFFFFFu);
        }

        private static int Be32(byte[] o, int p, uint v)
        {
            o[p] = (byte)(v >> 24); o[p + 1] = (byte)(v >> 16); o[p + 2] = (byte)(v >> 8); o[p + 3] = (byte)v;
            return p + 4;
        }
    }
}