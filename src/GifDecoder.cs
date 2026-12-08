using System;
using System.Collections.Generic;

namespace ExScoringMod
{
    /// <summary>
    /// Decoded image frames: RGBA, 4 bytes per pixel, rows top-down, every frame the full canvas size.
    /// DelaysMs[i] is how long frame i stays on screen (as stored in the file; 0 for a still image).
    /// </summary>
    internal sealed class DecodedFrames
    {
        public int Width, Height;
        public readonly List<byte[]> Frames = new List<byte[]>();
        public readonly List<int> DelaysMs = new List<int>();
    }

    internal enum ImageKind { Unknown, Png, Jpeg, Gif, WebP }

    internal static class ImageSniffer
    {
        public static ImageKind Detect(byte[] d)
        {
            if (d == null || d.Length < 12) return ImageKind.Unknown;
            if (d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G') return ImageKind.Png;
            if (d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF) return ImageKind.Jpeg;
            if (d[0] == 'G' && d[1] == 'I' && d[2] == 'F' && d[3] == '8') return ImageKind.Gif;
            if (WebPDecoder.IsWebP(d)) return ImageKind.WebP;
            return ImageKind.Unknown;
        }
    }

    /// <summary>
    /// GIF87a/GIF89a decoder (all frames, transparency, disposal methods, interlacing). Pure managed
    /// code, safe on a worker thread. Throws on invalid data.
    /// </summary>
    internal static class GifDecoder
    {
        public static DecodedFrames Decode(byte[] d, bool firstFrameOnly, int maxFrames)
        {
            if (ImageSniffer.Detect(d) != ImageKind.Gif) throw new FormatException("gif: bad signature");
            int pos = 6;
            int w = d[pos] | d[pos + 1] << 8;
            int h = d[pos + 2] | d[pos + 3] << 8;
            byte flags = d[pos + 4];
            pos += 7;
            if (w <= 0 || h <= 0 || (long)w * h > 16 * 1024 * 1024) throw new FormatException("gif: bad size");

            byte[] globalTable = null;
            if ((flags & 0x80) != 0)
            {
                int n = 2 << (flags & 0x07);
                globalTable = new byte[n * 3];
                Need(d, pos, n * 3);
                Buffer.BlockCopy(d, pos, globalTable, 0, n * 3);
                pos += n * 3;
            }

            var result = new DecodedFrames { Width = w, Height = h };
            var canvas = new byte[w * h * 4];
            byte[] restore = null;

            int delayMs = 0, transparent = -1, disposal = 0;

            while (pos < d.Length)
            {
                byte block = d[pos++];
                if (block == 0x3B) break; // trailer

                if (block == 0x21) // extension
                {
                    Need(d, pos, 1);
                    byte label = d[pos++];
                    if (label == 0xF9) // graphic control
                    {
                        Need(d, pos, 1);
                        int size = d[pos];
                        if (size >= 4)
                        {
                            Need(d, pos, 5);
                            byte gflags = d[pos + 1];
                            disposal = (gflags >> 2) & 0x07;
                            delayMs = (d[pos + 2] | d[pos + 3] << 8) * 10;
                            transparent = (gflags & 0x01) != 0 ? d[pos + 4] : -1;
                        }
                    }
                    pos = SkipSubBlocks(d, pos);
                    continue;
                }

                if (block != 0x2C) throw new FormatException("gif: unknown block");

                Need(d, pos, 9);
                int fx = d[pos] | d[pos + 1] << 8;
                int fy = d[pos + 2] | d[pos + 3] << 8;
                int fw = d[pos + 4] | d[pos + 5] << 8;
                int fh = d[pos + 6] | d[pos + 7] << 8;
                byte iflags = d[pos + 8];
                pos += 9;

                byte[] table = globalTable;
                if ((iflags & 0x80) != 0)
                {
                    int n = 2 << (iflags & 0x07);
                    table = new byte[n * 3];
                    Need(d, pos, n * 3);
                    Buffer.BlockCopy(d, pos, table, 0, n * 3);
                    pos += n * 3;
                }
                if (table == null) throw new FormatException("gif: no color table");
                bool interlaced = (iflags & 0x40) != 0;

                Need(d, pos, 1);
                int minCodeSize = d[pos++];
                int dataEnd;
                byte[] lzw = CollectSubBlocks(d, pos, out dataEnd);
                pos = dataEnd;

                byte[] indices = Lzw(lzw, minCodeSize, fw * fh);

                if (disposal == 3) restore = (byte[])canvas.Clone();

                // Draw the frame.
                int colors = table.Length / 3;
                for (int row = 0; row < fh; row++)
                {
                    int srcRow = interlaced ? InterlacedRow(row, fh) : row;
                    int cy = fy + srcRow;
                    if (cy < 0 || cy >= h) continue;
                    for (int col = 0; col < fw; col++)
                    {
                        int cx = fx + col;
                        if (cx < 0 || cx >= w) continue;
                        int idx = indices[row * fw + col];
                        if (idx == transparent || idx >= colors) continue;
                        int o = (cy * w + cx) * 4;
                        canvas[o] = table[idx * 3];
                        canvas[o + 1] = table[idx * 3 + 1];
                        canvas[o + 2] = table[idx * 3 + 2];
                        canvas[o + 3] = 255;
                    }
                }

                result.Frames.Add((byte[])canvas.Clone());
                result.DelaysMs.Add(delayMs);
                if (firstFrameOnly || result.Frames.Count >= maxFrames) return result;

                // Disposal for the next frame.
                if (disposal == 2)
                {
                    for (int y = Math.Max(0, fy); y < Math.Min(h, fy + fh); y++)
                    {
                        int start = (y * w + Math.Max(0, fx)) * 4;
                        int end = (y * w + Math.Min(w, fx + fw)) * 4;
                        if (end > start) Array.Clear(canvas, start, end - start);
                    }
                }
                else if (disposal == 3 && restore != null)
                {
                    Buffer.BlockCopy(restore, 0, canvas, 0, canvas.Length);
                }

                delayMs = 0; transparent = -1; disposal = 0;
            }

            if (result.Frames.Count == 0) throw new FormatException("gif: no frames");
            return result;
        }

        // Row index in the image for the n-th stored row of an interlaced frame.
        private static int InterlacedRow(int n, int height)
        {
            int pass1 = (height + 7) / 8;
            if (n < pass1) return n * 8;
            n -= pass1;
            int pass2 = (height + 3) / 8;
            if (n < pass2) return n * 8 + 4;
            n -= pass2;
            int pass3 = (height + 1) / 4;
            if (n < pass3) return n * 4 + 2;
            n -= pass3;
            return n * 2 + 1;
        }

        private static void Need(byte[] d, int pos, int n)
        {
            if (pos + n > d.Length) throw new FormatException("gif: unexpected end of data");
        }

        private static int SkipSubBlocks(byte[] d, int pos)
        {
            while (true)
            {
                Need(d, pos, 1);
                int n = d[pos++];
                if (n == 0) return pos;
                pos += n;
            }
        }

        private static byte[] CollectSubBlocks(byte[] d, int pos, out int end)
        {
            int total = 0, p = pos;
            while (true)
            {
                if (p >= d.Length) break; // truncated: decode what we have
                int n = d[p++];
                if (n == 0) break;
                total += n;
                p += n;
            }
            var outBuf = new byte[total];
            int o = 0;
            p = pos;
            while (o < total && p < d.Length)
            {
                int n = d[p++];
                if (n == 0) break;
                int take = Math.Min(n, Math.Min(total - o, d.Length - p));
                Buffer.BlockCopy(d, p, outBuf, o, take);
                o += take;
                p += n;
            }
            end = Math.Min(d.Length, pos + (p - pos) + 1);
            // Re-scan to the real terminator, for the next block.
            p = pos;
            while (p < d.Length)
            {
                int n = d[p++];
                if (n == 0) break;
                p += n;
            }
            end = Math.Min(p, d.Length);
            return outBuf;
        }

        private static byte[] Lzw(byte[] data, int minCodeSize, int pixelCount)
        {
            if (minCodeSize < 2 || minCodeSize > 11) throw new FormatException("gif: bad LZW code size");
            var output = new byte[pixelCount];
            int clear = 1 << minCodeSize;
            int eoi = clear + 1;
            const int maxCodes = 4096;
            var prefix = new short[maxCodes];
            var suffix = new byte[maxCodes];
            var stack = new byte[maxCodes + 1];

            for (int i = 0; i < clear; i++) { prefix[i] = -1; suffix[i] = (byte)i; }

            int codeSize = minCodeSize + 1;
            int next = eoi + 1;
            int old = -1;
            byte first = 0;
            int bitBuf = 0, bitCount = 0, bytePos = 0, outPos = 0;

            while (outPos < pixelCount)
            {
                while (bitCount < codeSize)
                {
                    if (bytePos >= data.Length) return output; // truncated: leave the rest transparent
                    bitBuf |= data[bytePos++] << bitCount;
                    bitCount += 8;
                }
                int code = bitBuf & ((1 << codeSize) - 1);
                bitBuf >>= codeSize;
                bitCount -= codeSize;

                if (code == clear)
                {
                    codeSize = minCodeSize + 1;
                    next = eoi + 1;
                    old = -1;
                    continue;
                }
                if (code == eoi) break;

                if (old == -1)
                {
                    if (code >= clear) throw new FormatException("gif: bad first code");
                    output[outPos++] = suffix[code];
                    old = code;
                    first = suffix[code];
                    continue;
                }

                int inCode = code;
                int sp = 0;
                if (code >= next)
                {
                    if (code > next) throw new FormatException("gif: bad LZW code");
                    stack[sp++] = first;
                    code = old;
                }
                while (code >= clear)
                {
                    stack[sp++] = suffix[code];
                    code = prefix[code];
                    if (sp >= stack.Length) throw new FormatException("gif: LZW loop");
                }
                first = suffix[code];
                stack[sp++] = first;

                while (sp > 0 && outPos < pixelCount) output[outPos++] = stack[--sp];

                if (next < maxCodes)
                {
                    prefix[next] = (short)old;
                    suffix[next] = first;
                    next++;
                    if (next == (1 << codeSize) && codeSize < 12) codeSize++;
                }
                old = inCode;
            }
            return output;
        }
    }
}