using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ExScoringMod.Authorable
{
    /// <summary>
    /// Reads modifiers.json from a .audica and builds the modifier objects (original mod's Decoder).
    /// Uses Newtonsoft like the rest of EX; missing keys read as 0 / "" / false, the same as
    /// SimpleJSON did in the original. Options turned off on the Authorable Modifiers page are
    /// skipped here. Unknown modifier types are skipped (the original failed the whole file).
    ///
    /// Side effects (as in the original): zOffset modifiers go to AuthorableModifiers.zOffsetList,
    /// automatic lighting to autoLightings, preloaded ones to preloadModifiers, single-use ones to
    /// singleUseModifiers. Returns null when the file has no modifiers.json or an empty list.
    /// </summary>
    internal static class AuthorableDecoder
    {
        private const string Tag = "[Authorable] ";
        private const float P = 100f;

        public static List<Modifier> GetModifierCues(string audicaFilePath)
        {
            List<Modifier> modifiers = new List<Modifier>();
            string data;

            using (FileStream audicaFile = new FileStream(audicaFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                ZipReader zip = new ZipReader(audicaFile);
                ZipReader.Entry entry = zip.Find("modifiers.json"); // any folder, like the original
                if (entry == null) return null;

                using (Stream stream = zip.Open(entry))
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                    data = reader.ReadToEnd();
            }

            JArray list = JObject.Parse(data)["modifiers"] as JArray;
            if (list == null || list.Count == 0)
            {
                DebugLog.Log(Tag + "modifiers.json has no modifiers.");
                return null;
            }

            int skippedUnknown = 0;
            for (int i = 0; i < list.Count; i++)
            {
                JObject o = list[i] as JObject;
                if (o == null) continue;

                string typeName = S(o["type"]);
                ModifierType type;
                try { type = (ModifierType)Enum.Parse(typeof(ModifierType), typeName); }
                catch { skippedUnknown++; continue; }

                float startTick = F(o["startTick"]);
                float endTick = F(o["endTick"]);
                float amount = F(o["amount"]);
                float amountPercentage = amount / P;
                Color leftHandColor = ColorOf(o["leftHandColor"]);
                Color rightHandColor = ColorOf(o["rightHandColor"]);
                string value1 = S(o["value1"]);
                string value2 = S(o["value2"]);
                bool option1 = B(o["option1"]);
                bool option2 = B(o["option2"]);
                bool independantBool = B(o["independantBool"]);
                string xOffset = S(o["xoffset"]);
                string yOffset = S(o["yoffset"]);
                string zOffset = S(o["zoffset"]);

                Modifier modifierCue = null;
                bool preload = false;
                switch (type)
                {
                    case ModifierType.AimAssist:
                        modifierCue = new AimAssistChange { Type = type, StartTick = startTick, EndTick = endTick, Amount = amountPercentage };
                        break;

                    case ModifierType.ColorChange:
                        if (!AuthorableConfig.EnableColorChange) continue;
                        modifierCue = new ColorChange { Type = type, StartTick = startTick, EndTick = endTick, LeftHandColor = leftHandColor, RightHandColor = rightHandColor };
                        break;

                    case ModifierType.ColorUpdate:
                        if (!AuthorableConfig.EnableColorChange) continue;
                        modifierCue = new ColorUpdate { Type = type, StartTick = startTick, LeftHandColor = leftHandColor, RightHandColor = rightHandColor, IsSingleUse = true };
                        break;

                    case ModifierType.ColorSwap:
                        if (!AuthorableConfig.EnableColorChange) continue;
                        modifierCue = new ColorSwap { Type = type, StartTick = startTick, EndTick = endTick };
                        break;

                    case ModifierType.HiddenTelegraphs:
                        modifierCue = new HiddenTelegraphs { Type = type, StartTick = startTick, EndTick = endTick };
                        break;

                    case ModifierType.InvisibleGuns:
                        modifierCue = new InvisibleGuns { Type = type, StartTick = startTick, EndTick = endTick };
                        break;

                    case ModifierType.Particles:
                        modifierCue = new Particles { Type = type, StartTick = startTick, EndTick = endTick, Amount = amountPercentage };
                        break;

                    case ModifierType.Psychedelia:
                        if (!AuthorableConfig.EnablePsychedelia || (!AuthorableConfig.EnableFlashingLights && amount > 500f)) continue;
                        modifierCue = new Psychedelia { Type = type, StartTick = startTick, EndTick = endTick, Amount = amount };
                        break;

                    case ModifierType.PsychedeliaUpdate:
                        if (!AuthorableConfig.EnablePsychedelia || (!AuthorableConfig.EnableFlashingLights && amount > 500f)) continue;
                        modifierCue = new PsychedeliaUpdate { Type = type, StartTick = startTick, Amount = amount, IsSingleUse = true };
                        break;

                    case ModifierType.Speed:
                        // The original compared the raw percentage to 1, so slowdowns were never filtered.
                        if (amountPercentage < 1f && !AuthorableConfig.EnableSpeedSlowdowns) continue;
                        modifierCue = new SpeedChange { Type = type, StartTick = startTick, EndTick = endTick, Amount = amountPercentage };
                        break;

                    case ModifierType.zOffset:
                        if (option1) continue;
                        float.TryParse(value1, NumberStyles.Float, CultureInfo.InvariantCulture, out float transitionAmount);
                        modifierCue = new ZOffset
                        {
                            Type = type,
                            StartTick = startTick,
                            EndTick = endTick,
                            Amount = amountPercentage,
                            transitionNumberOfTargets = transitionAmount,
                            IsSingleUse = true
                        };
                        AuthorableModifiers.zOffsetList.Add(modifierCue);
                        continue;

                    case ModifierType.ArenaRotation:
                        if (!AuthorableConfig.EnableArenaRotation) continue;
                        modifierCue = new ArenaRotation
                        {
                            Type = type,
                            StartTick = startTick,
                            EndTick = endTick,
                            Amount = amount,
                            Continuous = option1,
                            Incremental = option2,
                            IsSingleUse = !option1 && !option2
                        };
                        break;

                    case ModifierType.ArenaBrightness:
                        if (!AuthorableConfig.EnableFlashingLights) continue;
                        modifierCue = new ArenaBrightness
                        {
                            Type = type,
                            StartTick = startTick,
                            EndTick = endTick,
                            Amount = amountPercentage,
                            Continuous = option1,
                            Strobo = option2,
                            IsSingleUse = !option1 && !option2
                        };
                        break;

                    case ModifierType.SkyboxLimiter:
                        modifierCue = new SkyboxLimiter { Type = type, StartTick = startTick, EndTick = 0f, Amount = amountPercentage, IsSingleUse = true };
                        break;

                    case ModifierType.Fader:
                        if (!AuthorableConfig.EnableFlashingLights) continue;
                        modifierCue = new Fader { Type = type, StartTick = startTick, EndTick = endTick, Amount = amountPercentage };
                        break;

                    case ModifierType.ArenaChange:
                        List<string> arenaOptions = new List<string>();
                        if (value1 != "") arenaOptions.Add(value1);
                        if (value2 != "") arenaOptions.Add(value2);
                        modifierCue = new ArenaChange { Type = type, StartTick = startTick, ArenaOptions = arenaOptions, Preload = option1, IsSingleUse = true };
                        preload = option1;
                        break;

                    case ModifierType.OverlaySetter:
                        modifierCue = new OverlaySetter { Type = type, StartTick = startTick, EndTick = endTick, SongInfo = value1, Mapper = value2, IsSingleUse = true };
                        break;

                    case ModifierType.TextPopup:
                        modifierCue = new TextPopup(type, startTick, endTick,
                            value1,                 // text
                            F(o["value2"]),         // size
                            F(o["xoffset"]),        // x offset
                            F(o["yoffset"]),        // y offset
                            F(o["zoffset"]),        // z offset
                            option1,                // glow
                            independantBool);       // face forward
                        break;

                    case ModifierType.AutoLighting:
                        if (!AuthorableConfig.EnableFlashingLights) continue;
                        AutoLighting al = new AutoLighting
                        {
                            Type = type,
                            StartTick = startTick,
                            EndTick = endTick,
                            Amount = amountPercentage,
                            PulseMode = option1,
                            OriginalMaxBrightness = amountPercentage
                        };
                        modifierCue = al;
                        AuthorableModifiers.autoLightings.Add(al);
                        break;

                    case ModifierType.ArenaScale:
                    case ModifierType.ArenaPosition:
                    case ModifierType.ArenaSpin:
                        if (!AuthorableConfig.EnableArenaManipulation) continue;
                        modifierCue = new ArenaManipulation
                        {
                            Type = type,
                            StartTick = startTick,
                            EndTick = endTick,
                            AmountX = xOffset,
                            AmountY = yOffset,
                            AmountZ = zOffset,
                            Reset = option1,
                            Preload = option2,
                            ShortestRoute = independantBool
                        };
                        preload = option2;
                        break;

                    case ModifierType.SkyboxColor:
                        if (!AuthorableConfig.EnableSkyboxColorChange) continue;
                        modifierCue = new SkyboxColor(type, amount, startTick, endTick,
                            leftHandColor.r, leftHandColor.g, leftHandColor.b, option2);
                        if (startTick == endTick || endTick == 0) modifierCue.IsSingleUse = true;
                        break;
                }

                if (modifierCue == null) continue;

                if (modifierCue.EndTick == 0)
                {
                    modifierCue.IsSingleUse = true;
                    AuthorableModifiers.singleUseModifiers.Add(modifierCue);
                }

                if (preload) AuthorableModifiers.preloadModifiers.Add(modifierCue);
                else modifiers.Add(modifierCue);
            }

            if (skippedUnknown > 0)
                DebugLog.Log(Tag + "skipped " + skippedUnknown + " modifier(s) of an unknown type.");

            return modifiers;
        }

        // ── SimpleJSON-like reads ────────────────────────────────────────────

        private static float F(JToken t)
        {
            if (t == null) return 0f;
            switch (t.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    return t.Value<float>();
                case JTokenType.Boolean:
                    return t.Value<bool>() ? 1f : 0f;
                case JTokenType.String:
                    return float.TryParse(t.Value<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : 0f;
                default:
                    return 0f;
            }
        }

        private static string S(JToken t)
        {
            if (t == null) return "";
            switch (t.Type)
            {
                case JTokenType.String:
                    return t.Value<string>() ?? "";
                case JTokenType.Integer:
                    return t.Value<long>().ToString(CultureInfo.InvariantCulture);
                case JTokenType.Float:
                    return t.Value<double>().ToString("R", CultureInfo.InvariantCulture);
                case JTokenType.Boolean:
                    return t.Value<bool>() ? "true" : "false";
                case JTokenType.Null:
                case JTokenType.Undefined:
                    return "";
                default:
                    return t.ToString();
            }
        }

        private static bool B(JToken t)
        {
            if (t == null) return false;
            switch (t.Type)
            {
                case JTokenType.Boolean:
                    return t.Value<bool>();
                case JTokenType.Integer:
                case JTokenType.Float:
                    return t.Value<double>() != 0d;
                case JTokenType.String:
                    string s = t.Value<string>();
                    if (bool.TryParse(s, out bool b)) return b;
                    return !string.IsNullOrEmpty(s);
                default:
                    return false;
            }
        }

        private static Color ColorOf(JToken t)
        {
            JArray a = t as JArray;
            if (a == null) return new Color(0f, 0f, 0f);
            float r = a.Count > 0 ? F(a[0]) : 0f;
            float g = a.Count > 1 ? F(a[1]) : 0f;
            float b = a.Count > 2 ? F(a[2]) : 0f;
            return new Color(r, g, b);
        }

        // ── Minimal zip reader (central directory, stored / deflate, no zip64) ──
        // Own copy of AlbumArt's (EX doesn't reference System.IO.Compression's ZipArchive).

        private sealed class ZipReader
        {
            public sealed class Entry
            {
                public string Name;
                public int Method;
                public long CompressedSize;
                public long UncompressedSize;
                public long LocalHeaderOffset;
            }

            private readonly Stream stream;
            private readonly List<Entry> entries = new List<Entry>();

            public ZipReader(Stream s)
            {
                stream = s;
                long length = s.Length;
                int tail = (int)Math.Min(length, 65536 + 22);
                byte[] buf = new byte[tail];
                s.Seek(length - tail, SeekOrigin.Begin);
                ReadFully(s, buf, tail);

                int eocd = -1;
                for (int i = tail - 22; i >= 0; i--)
                {
                    if (buf[i] == 0x50 && buf[i + 1] == 0x4b && buf[i + 2] == 0x05 && buf[i + 3] == 0x06)
                    {
                        eocd = i;
                        break;
                    }
                }
                if (eocd < 0) throw new Exception("not a zip (no end of central directory)");

                int count = BitConverter.ToUInt16(buf, eocd + 10);
                long cdOffset = BitConverter.ToUInt32(buf, eocd + 16);
                long cdSize = BitConverter.ToUInt32(buf, eocd + 12);
                if (cdOffset == 0xFFFFFFFF) throw new Exception("zip64 not supported");

                byte[] cd = new byte[cdSize];
                s.Seek(cdOffset, SeekOrigin.Begin);
                ReadFully(s, cd, (int)cdSize);

                int p = 0;
                for (int i = 0; i < count && p + 46 <= cd.Length; i++)
                {
                    if (BitConverter.ToUInt32(cd, p) != 0x02014b50) throw new Exception("bad central directory");
                    int method = BitConverter.ToUInt16(cd, p + 10);
                    long compSize = BitConverter.ToUInt32(cd, p + 20);
                    long uncompSize = BitConverter.ToUInt32(cd, p + 24);
                    int nameLen = BitConverter.ToUInt16(cd, p + 28);
                    int extraLen = BitConverter.ToUInt16(cd, p + 30);
                    int commentLen = BitConverter.ToUInt16(cd, p + 32);
                    long localOffset = BitConverter.ToUInt32(cd, p + 42);
                    string name = Encoding.UTF8.GetString(cd, p + 46, nameLen);
                    entries.Add(new Entry
                    {
                        Name = name,
                        Method = method,
                        CompressedSize = compSize,
                        UncompressedSize = uncompSize,
                        LocalHeaderOffset = localOffset
                    });
                    p += 46 + nameLen + extraLen + commentLen;
                }
            }

            /// <summary>Exact name first, then a match on the file name alone (any folder). Case ignored.</summary>
            public Entry Find(string name)
            {
                name = name.Replace('\\', '/');
                for (int i = 0; i < entries.Count; i++)
                    if (string.Equals(entries[i].Name, name, StringComparison.OrdinalIgnoreCase)) return entries[i];
                string file = Path.GetFileName(name);
                for (int i = 0; i < entries.Count; i++)
                    if (string.Equals(Path.GetFileName(entries[i].Name), file, StringComparison.OrdinalIgnoreCase)) return entries[i];
                return null;
            }

            public Stream Open(Entry e)
            {
                byte[] local = new byte[30];
                stream.Seek(e.LocalHeaderOffset, SeekOrigin.Begin);
                ReadFully(stream, local, 30);
                if (BitConverter.ToUInt32(local, 0) != 0x04034b50) throw new Exception($"bad local header for '{e.Name}'");
                int nameLen = BitConverter.ToUInt16(local, 26);
                int extraLen = BitConverter.ToUInt16(local, 28);
                long dataStart = e.LocalHeaderOffset + 30 + nameLen + extraLen;

                Stream raw = new SubStream(stream, dataStart, e.CompressedSize);
                if (e.Method == 0) return raw;
                if (e.Method == 8) return new DeflateStream(raw, CompressionMode.Decompress);
                throw new Exception($"zip method {e.Method} not supported for '{e.Name}'");
            }

            private static void ReadFully(Stream s, byte[] buf, int count)
            {
                int read = 0;
                while (read < count)
                {
                    int n = s.Read(buf, read, count - read);
                    if (n <= 0) throw new EndOfStreamException();
                    read += n;
                }
            }
        }

        /// <summary>Read-only window over part of another stream.</summary>
        private sealed class SubStream : Stream
        {
            private readonly Stream inner;
            private readonly long start;
            private readonly long length;
            private long position;

            public SubStream(Stream inner, long start, long length)
            {
                this.inner = inner;
                this.start = start;
                this.length = length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => length;
            public override long Position { get => position; set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                long left = length - position;
                if (left <= 0) return 0;
                if (count > left) count = (int)left;
                inner.Seek(start + position, SeekOrigin.Begin);
                int n = inner.Read(buffer, offset, count);
                if (n > 0) position += n;
                return n;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }
    }
}