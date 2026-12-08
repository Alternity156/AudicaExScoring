// WebP decoder (lossy VP8, lossless VP8L, alpha, animation) for the in-game Twitch chat emotes.
//
// The VP8 and VP8L decoders are a C# port of the Go implementation in golang.org/x/image
// (packages vp8, vp8l, webp), used under its BSD licence:
//
//   Copyright 2011 The Go Authors. All rights reserved.
//   Redistribution and use in source and binary forms, with or without modification, are permitted
//   provided that the following conditions are met:
//     * Redistributions of source code must retain the above copyright notice, this list of
//       conditions and the following disclaimer.
//     * Redistributions in binary form must reproduce the above copyright notice, this list of
//       conditions and the following disclaimer in the documentation and/or other materials provided
//       with the distribution.
//     * Neither the name of Google Inc. nor the names of its contributors may be used to endorse or
//       promote products derived from this software without specific prior written permission.
//   THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND ANY EXPRESS OR
//   IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND
//   FITNESS FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR
//   CONTRIBUTORS BE LIABLE FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
//   DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES; LOSS OF USE,
//   DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER
//   IN CONTRACT, STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT
//   OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.
//
// Added here: YUV to RGBA with libwebp's conversion constants, and the animation container (ANIM /
// ANMF frames, blending and disposal), which the Go package doesn't decode.

using System;
using System.Collections.Generic;

namespace ExScoringMod
{
    /// <summary>
    /// Decodes WebP files (still or animated, lossy or lossless, with or without alpha) into RGBA
    /// frames. Pure managed code: safe to run on a worker thread. Throws on invalid data.
    /// </summary>
    internal static class WebPDecoder
    {
        public static bool IsWebP(byte[] d)
        {
            return d != null && d.Length >= 12 && d[0] == 'R' && d[1] == 'I' && d[2] == 'F' && d[3] == 'F'
                && d[8] == 'W' && d[9] == 'E' && d[10] == 'B' && d[11] == 'P';
        }

        /// <summary>Decodes all frames (or only the first when firstFrameOnly).</summary>
        public static DecodedFrames Decode(byte[] data, bool firstFrameOnly, int maxFrames)
        {
            if (!IsWebP(data)) throw new FormatException("webp: not a RIFF WEBP file");
            int riffEnd = Math.Min(data.Length, 8 + (int)ReadU32(data, 4));
            int pos = 12;

            bool seenVp8x = false, animated = false;
            int canvasW = 0, canvasH = 0;
            var result = new DecodedFrames();

            byte[] canvas = null;
            int prevX = 0, prevY = 0, prevW = 0, prevH = 0;
            bool prevDispose = false;

            // Non-animated VP8X: ALPH then VP8 (or VP8L) at top level.
            int alphOff = -1, alphLen = 0;

            while (pos + 8 <= riffEnd)
            {
                string id = FourCC(data, pos);
                int len = (int)ReadU32(data, pos + 4);
                int off = pos + 8;
                if (len < 0 || off + len > riffEnd) throw new FormatException("webp: chunk runs past the end");
                pos = off + len + (len & 1);

                switch (id)
                {
                    case "VP8X":
                        if (len < 10) throw new FormatException("webp: bad VP8X");
                        seenVp8x = true;
                        animated = (data[off] & 0x02) != 0;
                        canvasW = 1 + (data[off + 4] | data[off + 5] << 8 | data[off + 6] << 16);
                        canvasH = 1 + (data[off + 7] | data[off + 8] << 8 | data[off + 9] << 16);
                        if ((long)canvasW * canvasH > 16 * 1024 * 1024) throw new FormatException("webp: image too large");
                        break;

                    case "ALPH":
                        alphOff = off; alphLen = len;
                        break;

                    case "VP8 ":
                    case "VP8L":
                        if (animated) break; // stray image chunk in an animation: ignore
                        {
                            int w, h;
                            byte[] rgba = DecodeImage(data, id, off, len, alphOff, alphLen, out w, out h);
                            result.Width = w; result.Height = h;
                            result.Frames.Add(rgba);
                            result.DelaysMs.Add(0);
                            return result;
                        }

                    case "ANMF":
                        if (!seenVp8x || !animated) break;
                        if (len < 16) throw new FormatException("webp: bad ANMF");
                        {
                            if (canvas == null)
                            {
                                canvas = new byte[canvasW * canvasH * 4]; // starts transparent
                                result.Width = canvasW; result.Height = canvasH;
                            }

                            // The previous frame's "dispose to background" happens before this one is drawn.
                            if (prevDispose) ClearRect(canvas, canvasW, canvasH, prevX, prevY, prevW, prevH);

                            int fx = 2 * (data[off] | data[off + 1] << 8 | data[off + 2] << 16);
                            int fy = 2 * (data[off + 3] | data[off + 4] << 8 | data[off + 5] << 16);
                            int fw = 1 + (data[off + 6] | data[off + 7] << 8 | data[off + 8] << 16);
                            int fh = 1 + (data[off + 9] | data[off + 10] << 8 | data[off + 11] << 16);
                            int duration = data[off + 12] | data[off + 13] << 8 | data[off + 14] << 16;
                            byte flags = data[off + 15];
                            bool noBlend = (flags & 0x02) != 0;
                            bool dispose = (flags & 0x01) != 0;

                            // Sub-chunks of this frame.
                            int sub = off + 16, subEnd = off + len;
                            int fAlphOff = -1, fAlphLen = 0;
                            byte[] frameRgba = null;
                            int frw = 0, frh = 0;
                            while (sub + 8 <= subEnd)
                            {
                                string sid = FourCC(data, sub);
                                int slen = (int)ReadU32(data, sub + 4);
                                int soff = sub + 8;
                                if (slen < 0 || soff + slen > subEnd) throw new FormatException("webp: frame chunk runs past the end");
                                sub = soff + slen + (slen & 1);
                                if (sid == "ALPH") { fAlphOff = soff; fAlphLen = slen; }
                                else if (sid == "VP8 " || sid == "VP8L")
                                {
                                    frameRgba = DecodeImage(data, sid, soff, slen, fAlphOff, fAlphLen, out frw, out frh);
                                    break;
                                }
                            }
                            if (frameRgba == null) throw new FormatException("webp: animation frame without image data");
                            if (frw != fw || frh != fh) { fw = frw; fh = frh; }

                            DrawFrame(canvas, canvasW, canvasH, frameRgba, fw, fh, fx, fy, !noBlend);

                            result.Frames.Add((byte[])canvas.Clone());
                            result.DelaysMs.Add(duration);

                            prevDispose = dispose; prevX = fx; prevY = fy; prevW = fw; prevH = fh;

                            if (firstFrameOnly || result.Frames.Count >= maxFrames) return result;
                        }
                        break;
                }
            }

            if (result.Frames.Count == 0) throw new FormatException("webp: no image data");
            return result;
        }

        private static byte[] DecodeImage(byte[] data, string id, int off, int len, int alphOff, int alphLen, out int w, out int h)
        {
            if (id == "VP8L")
            {
                return Vp8lDecoder.Decode(data, off, len, out w, out h);
            }

            var vp8 = new Vp8Decoder();
            vp8.Decode(data, off, len);
            w = vp8.Width; h = vp8.Height;

            byte[] alpha = null;
            if (alphOff >= 0 && alphLen > 0)
                alpha = DecodeAlpha(data, alphOff, alphLen, w, h);

            return vp8.ToRgba(alpha);
        }

        private static byte[] DecodeAlpha(byte[] data, int off, int len, int w, int h)
        {
            byte header = data[off];
            int compression = header & 0x03;
            int filter = (header >> 2) & 0x03;
            byte[] alpha;
            if (compression == 0)
            {
                alpha = new byte[w * h];
                Buffer.BlockCopy(data, off + 1, alpha, 0, Math.Min(alpha.Length, len - 1));
            }
            else if (compression == 1)
            {
                byte[] argb = Vp8lDecoder.DecodeHeaderless(data, off + 1, len - 1, w, h);
                alpha = new byte[w * h];
                for (int i = 0; i < alpha.Length; i++) alpha[i] = argb[4 * i + 1]; // green channel
            }
            else throw new FormatException("webp: unknown alpha compression");
            UnfilterAlpha(alpha, w, filter);
            return alpha;
        }

        private static void UnfilterAlpha(byte[] alpha, int stride, int filter)
        {
            if (alpha.Length == 0 || stride == 0) return;
            switch (filter)
            {
                case 1: // horizontal
                    for (int i = 1; i < stride; i++) alpha[i] += alpha[i - 1];
                    for (int i = stride; i < alpha.Length; i += stride)
                    {
                        alpha[i] += alpha[i - stride];
                        for (int j = 1; j < stride && i + j < alpha.Length; j++) alpha[i + j] += alpha[i + j - 1];
                    }
                    break;
                case 2: // vertical
                    for (int i = 1; i < stride; i++) alpha[i] += alpha[i - 1];
                    for (int i = stride; i < alpha.Length; i++) alpha[i] += alpha[i - stride];
                    break;
                case 3: // gradient
                    for (int i = 1; i < stride; i++) alpha[i] += alpha[i - 1];
                    for (int i = stride; i < alpha.Length; i += stride)
                    {
                        alpha[i] += alpha[i - stride];
                        for (int j = 1; j < stride && i + j < alpha.Length; j++)
                        {
                            int c = alpha[i + j - stride - 1];
                            int b = alpha[i + j - stride];
                            int a = alpha[i + j - 1];
                            int x = a + b - c;
                            if (x < 0) x = 0; else if (x > 255) x = 255;
                            alpha[i + j] += (byte)x;
                        }
                    }
                    break;
            }
        }

        private static void ClearRect(byte[] canvas, int cw, int ch, int x0, int y0, int w, int h)
        {
            for (int y = Math.Max(0, y0); y < Math.Min(ch, y0 + h); y++)
            {
                int start = (y * cw + Math.Max(0, x0)) * 4;
                int end = (y * cw + Math.Min(cw, x0 + w)) * 4;
                if (end > start) Array.Clear(canvas, start, end - start);
            }
        }

        // Draws a frame onto the canvas: alpha-blended ("src over", non-premultiplied) or copied.
        private static void DrawFrame(byte[] canvas, int cw, int ch, byte[] src, int fw, int fh, int fx, int fy, bool blend)
        {
            for (int y = 0; y < fh; y++)
            {
                int cy = fy + y;
                if (cy < 0 || cy >= ch) continue;
                for (int x = 0; x < fw; x++)
                {
                    int cx = fx + x;
                    if (cx < 0 || cx >= cw) continue;
                    int s = (y * fw + x) * 4;
                    int d = (cy * cw + cx) * 4;
                    int sa = src[s + 3];
                    if (!blend || sa == 255)
                    {
                        canvas[d] = src[s]; canvas[d + 1] = src[s + 1]; canvas[d + 2] = src[s + 2]; canvas[d + 3] = (byte)sa;
                        continue;
                    }
                    if (sa == 0) continue;
                    int da = canvas[d + 3];
                    int dstFactor = da * (255 - sa);           // scaled by 255
                    int outA = sa * 255 + dstFactor;           // scaled by 255
                    if (outA == 0) { canvas[d] = canvas[d + 1] = canvas[d + 2] = canvas[d + 3] = 0; continue; }
                    for (int c = 0; c < 3; c++)
                        canvas[d + c] = (byte)((src[s + c] * sa * 255 + canvas[d + c] * dstFactor + outA / 2) / outA);
                    canvas[d + 3] = (byte)((outA + 127) / 255);
                }
            }
        }

        private static string FourCC(byte[] d, int p)
        {
            return new string(new[] { (char)d[p], (char)d[p + 1], (char)d[p + 2], (char)d[p + 3] });
        }

        private static uint ReadU32(byte[] d, int p)
        {
            return (uint)(d[p] | d[p + 1] << 8 | d[p + 2] << 16 | d[p + 3] << 24);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  VP8 (lossy) — port of golang.org/x/image/vp8, key frames only.
    // ═══════════════════════════════════════════════════════════════════════
    internal sealed class Vp8Decoder
    {
        private sealed class Partition
        {
            private byte[] buf;
            private int r, end;
            private uint rangeM1, bits;
            private int nBits;
            public bool UnexpectedEof;

            public void Init(byte[] b, int start, int length)
            {
                buf = b; r = start; end = start + length;
                rangeM1 = 254; bits = 0; nBits = 0; UnexpectedEof = false;
            }

            public bool ReadBit(int prob)
            {
                if (nBits < 8)
                {
                    if (r >= end) { UnexpectedEof = true; return false; }
                    uint x = buf[r];
                    bits |= x << (8 - nBits);
                    r++;
                    nBits += 8;
                }
                uint split = ((rangeM1 * (uint)prob) >> 8) + 1;
                bool bit = bits >= split << 8;
                if (bit) { rangeM1 -= split; bits -= split << 8; }
                else rangeM1 = split - 1;
                if (rangeM1 < 127)
                {
                    int shift = Vp8Tables.LutShift[rangeM1];
                    rangeM1 = Vp8Tables.LutRangeM1[rangeM1];
                    bits <<= shift;
                    nBits -= shift;
                }
                return bit;
            }

            public uint ReadUint(int prob, int n)
            {
                uint u = 0;
                while (n > 0)
                {
                    n--;
                    if (ReadBit(prob)) u |= 1u << n;
                }
                return u;
            }

            public int ReadInt(int prob, int n)
            {
                int u = (int)ReadUint(prob, n);
                return ReadBit(prob) ? -u : u;
            }

            public int ReadOptionalInt(int prob, int n)
            {
                if (!ReadBit(prob)) return 0;
                return ReadInt(prob, n);
            }
        }

        private struct FilterParam { public byte level, ilevel, hlevel; public bool inner; }

        private sealed class MB
        {
            public readonly byte[] pred = new byte[4];
            public byte nzMask, nzY16;
            public void Clear() { pred[0] = pred[1] = pred[2] = pred[3] = 0; nzMask = 0; nzY16 = 0; }
        }

        private const int UniformProb = 128;
        private const int NSegment = 4;

        // Planes.
        private const int PlaneY1WithY2 = 0, PlaneY2 = 1, PlaneUV = 2, PlaneY1SansY2 = 3;

        // Prediction modes.
        private const byte PredDC = 0, PredTM = 1, PredVE = 2, PredHE = 3, PredRD = 4, PredVR = 5, PredLD = 6,
            PredVL = 7, PredHD = 8, PredHU = 9, PredDCTop = 10, PredDCLeft = 11, PredDCTopLeft = 12;

        public int Width, Height;
        private int mbw, mbh;
        private bool keyFrame;
        private int firstPartitionLen;

        // Image planes (4:2:0), sized to whole macroblocks.
        private byte[] imgY, imgCb, imgCr;
        private int yStride, cStride;

        // Segment header.
        private bool useSegment, updateMap, relativeDelta;
        private readonly sbyte[] segQuantizer = new sbyte[NSegment];
        private readonly sbyte[] segFilterStrength = new sbyte[NSegment];
        private readonly byte[] segProb = { 0xff, 0xff, 0xff };

        // Filter header.
        private bool filterSimple, useLFDelta;
        private sbyte filterLevel;
        private byte sharpness;
        private readonly sbyte[] refLFDelta = new sbyte[4];
        private readonly sbyte[] modeLFDelta = new sbyte[4];

        private readonly Partition fp = new Partition();
        private readonly Partition[] op = { new Partition(), new Partition(), new Partition(), new Partition(),
                                            new Partition(), new Partition(), new Partition(), new Partition() };
        private int nOP;

        // quant[segment][kind] with kind = 0..5: y1 dc, y1 ac, y2 dc, y2 ac, uv dc, uv ac
        private readonly int[,] quant = new int[NSegment, 6];

        private readonly byte[] tokenProb = new byte[4 * 8 * 3 * 11];
        private bool useSkipProb;
        private int skipProb;

        private readonly FilterParam[,] filterParams = new FilterParam[NSegment, 2];
        private FilterParam[] perMBFilterParams;

        private int segment;
        private MB leftMB = new MB();
        private MB[] upMB;
        private uint nzDCMask, nzACMask;
        private bool usePredY16;
        private byte predY16, predC8;
        private readonly byte[,] predY4 = new byte[4, 4];

        private readonly short[] coeff = new short[1 * 16 * 16 + 2 * 8 * 8 + 1 * 4 * 4];
        private readonly byte[] ybr = new byte[26 * 32]; // [1 + 16 + 1 + 8][32]

        private byte[] data;
        private int pos, endPos;

        public void Decode(byte[] d, int offset, int length)
        {
            data = d; pos = offset; endPos = offset + length;
            DecodeFrameHeader();
            EnsureImg();
            ParseOtherHeaders();

            for (int mbx = 0; mbx < mbw; mbx++) upMB[mbx].Clear();
            for (int mby = 0; mby < mbh; mby++)
            {
                leftMB.Clear();
                for (int mbx = 0; mbx < mbw; mbx++)
                {
                    bool skip = Reconstruct(mbx, mby);
                    FilterParam fs = filterParams[segment, usePredY16 ? 0 : 1];
                    fs.inner = fs.inner || !skip;
                    perMBFilterParams[mbw * mby + mbx] = fs;
                }
            }
            if (fp.UnexpectedEof) throw new FormatException("vp8: unexpected end of data");
            for (int i = 0; i < nOP; i++)
                if (op[i].UnexpectedEof) throw new FormatException("vp8: unexpected end of data");

            if (filterLevel != 0)
            {
                if (filterSimple) SimpleFilter(); else NormalFilter();
            }
        }

        // ── Headers ──

        private void ReadFull(int n)
        {
            if (pos + n > endPos) throw new FormatException("vp8: unexpected end of data");
        }

        private void DecodeFrameHeader()
        {
            ReadFull(3);
            byte b0 = data[pos], b1 = data[pos + 1], b2 = data[pos + 2];
            pos += 3;
            keyFrame = (b0 & 1) == 0;
            firstPartitionLen = (b0 >> 5) | (b1 << 3) | (b2 << 11);
            if (!keyFrame) throw new FormatException("vp8: not a key frame");
            ReadFull(7);
            if (data[pos] != 0x9d || data[pos + 1] != 0x01 || data[pos + 2] != 0x2a)
                throw new FormatException("vp8: invalid format");
            Width = ((data[pos + 4] & 0x3f) << 8) | data[pos + 3];
            Height = ((data[pos + 6] & 0x3f) << 8) | data[pos + 5];
            pos += 7;
            if (Width <= 0 || Height <= 0) throw new FormatException("vp8: invalid size");
            mbw = (Width + 0x0f) >> 4;
            mbh = (Height + 0x0f) >> 4;
            segProb[0] = segProb[1] = segProb[2] = 0xff;
            Buffer.BlockCopy(Vp8Tables.DefaultTokenProb, 0, tokenProb, 0, tokenProb.Length);
            segment = 0;
        }

        private void EnsureImg()
        {
            yStride = 16 * mbw;
            cStride = 8 * mbw;
            imgY = new byte[yStride * 16 * mbh];
            imgCb = new byte[cStride * 8 * mbh];
            imgCr = new byte[cStride * 8 * mbh];
            perMBFilterParams = new FilterParam[mbw * mbh];
            upMB = new MB[mbw];
            for (int i = 0; i < mbw; i++) upMB[i] = new MB();
        }

        private void ParseSegmentHeader()
        {
            useSegment = fp.ReadBit(UniformProb);
            if (!useSegment) { updateMap = false; return; }
            updateMap = fp.ReadBit(UniformProb);
            if (fp.ReadBit(UniformProb))
            {
                relativeDelta = !fp.ReadBit(UniformProb);
                for (int i = 0; i < NSegment; i++) segQuantizer[i] = (sbyte)fp.ReadOptionalInt(UniformProb, 7);
                for (int i = 0; i < NSegment; i++) segFilterStrength[i] = (sbyte)fp.ReadOptionalInt(UniformProb, 6);
            }
            if (!updateMap) return;
            for (int i = 0; i < 3; i++)
                segProb[i] = fp.ReadBit(UniformProb) ? (byte)fp.ReadUint(UniformProb, 8) : (byte)0xff;
        }

        private void ParseFilterHeader()
        {
            filterSimple = fp.ReadBit(UniformProb);
            filterLevel = (sbyte)fp.ReadUint(UniformProb, 6);
            sharpness = (byte)fp.ReadUint(UniformProb, 3);
            useLFDelta = fp.ReadBit(UniformProb);
            if (useLFDelta && fp.ReadBit(UniformProb))
            {
                for (int i = 0; i < 4; i++) refLFDelta[i] = (sbyte)fp.ReadOptionalInt(UniformProb, 6);
                for (int i = 0; i < 4; i++) modeLFDelta[i] = (sbyte)fp.ReadOptionalInt(UniformProb, 6);
            }
            if (filterLevel == 0) return;
            ComputeFilterParams();
        }

        private void ParseOtherPartitions()
        {
            nOP = 1 << (int)fp.ReadUint(UniformProb, 2);
            int n = 3 * (nOP - 1);
            var partLens = new int[8];
            int remaining = endPos - pos;
            partLens[nOP - 1] = remaining - n;
            if (partLens[nOP - 1] < 0) throw new FormatException("vp8: unexpected end of data");
            if (n > 0)
            {
                int b = pos;
                pos += n;
                for (int i = 0; i < nOP - 1; i++)
                {
                    int pl = data[b + 3 * i] | data[b + 3 * i + 1] << 8 | data[b + 3 * i + 2] << 16;
                    if (pl > partLens[nOP - 1]) throw new FormatException("vp8: unexpected end of data");
                    partLens[i] = pl;
                    partLens[nOP - 1] -= pl;
                }
            }
            if (1 << 24 <= partLens[nOP - 1]) throw new FormatException("vp8: too much data to decode");
            int p = pos;
            for (int i = 0; i < nOP; i++)
            {
                op[i].Init(data, p, partLens[i]);
                p += partLens[i];
            }
            pos = endPos;
        }

        private void ParseOtherHeaders()
        {
            ReadFull(firstPartitionLen);
            fp.Init(data, pos, firstPartitionLen);
            pos += firstPartitionLen;
            if (keyFrame)
            {
                fp.ReadBit(UniformProb); // color space
                fp.ReadBit(UniformProb); // clamping type
            }
            ParseSegmentHeader();
            ParseFilterHeader();
            ParseOtherPartitions();
            ParseQuant();
            fp.ReadBit(UniformProb); // refresh entropy probs (ignored, single frame)
            ParseTokenProb();
            useSkipProb = fp.ReadBit(UniformProb);
            if (useSkipProb) skipProb = (int)fp.ReadUint(UniformProb, 8);
            if (fp.UnexpectedEof) throw new FormatException("vp8: unexpected end of data");
        }

        private static int Clip(int x, int min, int max) { return x < min ? min : (x > max ? max : x); }

        private void ParseQuant()
        {
            int baseQ0 = (int)fp.ReadUint(UniformProb, 7);
            int dqy1DC = fp.ReadOptionalInt(UniformProb, 4);
            const int dqy1AC = 0;
            int dqy2DC = fp.ReadOptionalInt(UniformProb, 4);
            int dqy2AC = fp.ReadOptionalInt(UniformProb, 4);
            int dquvDC = fp.ReadOptionalInt(UniformProb, 4);
            int dquvAC = fp.ReadOptionalInt(UniformProb, 4);
            for (int i = 0; i < NSegment; i++)
            {
                int q = baseQ0;
                if (useSegment)
                {
                    if (relativeDelta) q += segQuantizer[i];
                    else q = segQuantizer[i];
                }
                quant[i, 0] = Vp8Tables.DequantTableDC[Clip(q + dqy1DC, 0, 127)];
                quant[i, 1] = Vp8Tables.DequantTableAC[Clip(q + dqy1AC, 0, 127)];
                quant[i, 2] = (ushort)(Vp8Tables.DequantTableDC[Clip(q + dqy2DC, 0, 127)] * 2);
                int y2ac = (ushort)(Vp8Tables.DequantTableAC[Clip(q + dqy2AC, 0, 127)] * 155 / 100);
                if (y2ac < 8) y2ac = 8;
                quant[i, 3] = y2ac;
                quant[i, 4] = Vp8Tables.DequantTableDC[Clip(q + dquvDC, 0, 117)];
                quant[i, 5] = Vp8Tables.DequantTableAC[Clip(q + dquvAC, 0, 127)];
            }
        }

        private void ParseTokenProb()
        {
            for (int i = 0; i < tokenProb.Length; i++)
                if (fp.ReadBit(Vp8Tables.TokenProbUpdateProb[i]))
                    tokenProb[i] = (byte)fp.ReadUint(UniformProb, 8);
        }

        // ── Prediction modes ──

        private void ParsePredModeY16(int mbx)
        {
            byte p;
            if (!fp.ReadBit(156)) p = !fp.ReadBit(163) ? PredDC : PredVE;
            else if (!fp.ReadBit(128)) p = PredHE;
            else p = PredTM;
            for (int i = 0; i < 4; i++) { upMB[mbx].pred[i] = p; leftMB.pred[i] = p; }
            predY16 = p;
        }

        private void ParsePredModeC8()
        {
            if (!fp.ReadBit(142)) predC8 = PredDC;
            else if (!fp.ReadBit(114)) predC8 = PredVE;
            else if (!fp.ReadBit(183)) predC8 = PredHE;
            else predC8 = PredTM;
        }

        private void ParsePredModeY4(int mbx)
        {
            for (int j = 0; j < 4; j++)
            {
                byte p = leftMB.pred[j];
                for (int i = 0; i < 4; i++)
                {
                    int pb = (upMB[mbx].pred[i] * 10 + p) * 9; // predProb[up][left][9]
                    byte[] t = Vp8Tables.PredProb;
                    if (!fp.ReadBit(t[pb + 0])) p = PredDC;
                    else if (!fp.ReadBit(t[pb + 1])) p = PredTM;
                    else if (!fp.ReadBit(t[pb + 2])) p = PredVE;
                    else if (!fp.ReadBit(t[pb + 3]))
                    {
                        if (!fp.ReadBit(t[pb + 4])) p = PredHE;
                        else if (!fp.ReadBit(t[pb + 5])) p = PredRD;
                        else p = PredVR;
                    }
                    else if (!fp.ReadBit(t[pb + 6])) p = PredLD;
                    else if (!fp.ReadBit(t[pb + 7])) p = PredVL;
                    else if (!fp.ReadBit(t[pb + 8])) p = PredHD;
                    else p = PredHU;
                    predY4[j, i] = p;
                    upMB[mbx].pred[i] = p;
                }
                leftMB.pred[j] = p;
            }
        }

        // ── Residuals ──

        private const int BCoeffBase = 1 * 16 * 16 + 0 * 8 * 8;
        private const int RCoeffBase = 1 * 16 * 16 + 1 * 8 * 8;
        private const int WhtCoeffBase = 1 * 16 * 16 + 2 * 8 * 8;

        private const int YbrYX = 8, YbrYY = 1, YbrBX = 8, YbrBY = 18, YbrRX = 24, YbrRY = 18;

        private static readonly byte[] Bands = { 0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7, 0 };
        private static readonly byte[][] Cat3456 =
        {
            new byte[] { 173, 148, 140, 0 },
            new byte[] { 176, 155, 140, 135, 0 },
            new byte[] { 180, 157, 141, 134, 130, 0 },
            new byte[] { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129, 0 },
        };
        private static readonly byte[] Zigzag = { 0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15 };

        private static readonly byte[][] Unpack =
        {
            new byte[] {0,0,0,0}, new byte[] {1,0,0,0}, new byte[] {0,1,0,0}, new byte[] {1,1,0,0},
            new byte[] {0,0,1,0}, new byte[] {1,0,1,0}, new byte[] {0,1,1,0}, new byte[] {1,1,1,0},
            new byte[] {0,0,0,1}, new byte[] {1,0,0,1}, new byte[] {0,1,0,1}, new byte[] {1,1,0,1},
            new byte[] {0,0,1,1}, new byte[] {1,0,1,1}, new byte[] {0,1,1,1}, new byte[] {1,1,1,1},
        };

        private static uint Pack(byte[] x, int shift)
        {
            uint u = (uint)x[0] | (uint)x[1] << 1 | (uint)x[2] << 2 | (uint)x[3] << 3;
            return u << shift;
        }

        private static int ProbBase(int plane, int band, int ctx) { return ((plane * 8 + band) * 3 + ctx) * 11; }

        private byte ParseResiduals4(Partition r, int plane, int context, int qDC, int qAC, bool skipFirstCoeff, int coeffBase)
        {
            int n = skipFirstCoeff ? 1 : 0;
            int p = ProbBase(plane, Bands[n], context);
            if (!r.ReadBit(tokenProb[p + 0])) return 0;
            while (n != 16)
            {
                n++;
                if (!r.ReadBit(tokenProb[p + 1]))
                {
                    p = ProbBase(plane, Bands[n], 0);
                    continue;
                }
                uint v;
                if (!r.ReadBit(tokenProb[p + 2]))
                {
                    v = 1;
                    p = ProbBase(plane, Bands[n], 1);
                }
                else
                {
                    if (!r.ReadBit(tokenProb[p + 3]))
                    {
                        if (!r.ReadBit(tokenProb[p + 4])) v = 2;
                        else v = 3 + r.ReadUint(tokenProb[p + 5], 1);
                    }
                    else if (!r.ReadBit(tokenProb[p + 6]))
                    {
                        if (!r.ReadBit(tokenProb[p + 7])) v = 5 + r.ReadUint(159, 1);
                        else v = 7 + 2 * r.ReadUint(165, 1) + r.ReadUint(145, 1);
                    }
                    else
                    {
                        uint b1 = r.ReadUint(tokenProb[p + 8], 1);
                        uint b0 = r.ReadUint(tokenProb[p + 9 + (int)b1], 1);
                        uint cat = 2 * b1 + b0;
                        byte[] tab = Cat3456[cat];
                        v = 0;
                        for (int i = 0; tab[i] != 0; i++)
                        {
                            v *= 2;
                            v += r.ReadUint(tab[i], 1);
                        }
                        v += 3 + (8u << (int)cat);
                    }
                    p = ProbBase(plane, Bands[n], 2);
                }
                int z = Zigzag[n - 1];
                int c = (int)v * (z > 0 ? qAC : qDC);
                if (r.ReadBit(UniformProb)) c = -c;
                coeff[coeffBase + z] = (short)c;
                if (n == 16 || !r.ReadBit(tokenProb[p + 0])) return 1;
            }
            return 1;
        }

        private bool ParseResiduals(int mbx, int mby)
        {
            Partition partition = op[mby & (nOP - 1)];
            int plane = PlaneY1SansY2;

            if (usePredY16)
            {
                byte nz = ParseResiduals4(partition, PlaneY2, leftMB.nzY16 + upMB[mbx].nzY16,
                    quant[segment, 2], quant[segment, 3], false, WhtCoeffBase);
                leftMB.nzY16 = nz;
                upMB[mbx].nzY16 = nz;
                InverseWHT16();
                plane = PlaneY1WithY2;
            }

            var nzDC = new byte[4];
            var nzAC = new byte[4];
            uint dcMask = 0, acMask = 0;
            int coeffBase = 0;

            byte[] lnz = (byte[])Unpack[leftMB.nzMask & 0x0f].Clone();
            byte[] unz = (byte[])Unpack[upMB[mbx].nzMask & 0x0f].Clone();
            for (int y = 0; y < 4; y++)
            {
                byte nz = lnz[y];
                for (int x = 0; x < 4; x++)
                {
                    nz = ParseResiduals4(partition, plane, nz + unz[x], quant[segment, 0], quant[segment, 1], usePredY16, coeffBase);
                    unz[x] = nz;
                    nzAC[x] = nz;
                    nzDC[x] = (byte)(coeff[coeffBase] != 0 ? 1 : 0);
                    coeffBase += 16;
                }
                lnz[y] = nz;
                dcMask |= Pack(nzDC, y * 4);
                acMask |= Pack(nzAC, y * 4);
            }
            uint lnzMask = Pack(lnz, 0);
            uint unzMask = Pack(unz, 0);

            lnz = (byte[])Unpack[leftMB.nzMask >> 4].Clone();
            unz = (byte[])Unpack[upMB[mbx].nzMask >> 4].Clone();
            for (int c = 0; c < 4; c += 2)
            {
                for (int y = 0; y < 2; y++)
                {
                    byte nz = lnz[y + c];
                    for (int x = 0; x < 2; x++)
                    {
                        nz = ParseResiduals4(partition, PlaneUV, nz + unz[x + c], quant[segment, 4], quant[segment, 5], false, coeffBase);
                        unz[x + c] = nz;
                        nzAC[y * 2 + x] = nz;
                        nzDC[y * 2 + x] = (byte)(coeff[coeffBase] != 0 ? 1 : 0);
                        coeffBase += 16;
                    }
                    lnz[y + c] = nz;
                }
                dcMask |= Pack(nzDC, 16 + c * 2);
                acMask |= Pack(nzAC, 16 + c * 2);
            }
            lnzMask |= Pack(lnz, 4);
            unzMask |= Pack(unz, 4);

            leftMB.nzMask = (byte)lnzMask;
            upMB[mbx].nzMask = (byte)unzMask;
            nzDCMask = dcMask;
            nzACMask = acMask;
            return dcMask == 0 && acMask == 0;
        }

        // ── Reconstruction ──

        private void PrepareYBR(int mbx, int mby)
        {
            if (mbx == 0)
            {
                for (int y = 0; y < 17; y++) ybr[y * 32 + 7] = 0x81;
                for (int y = 17; y < 26; y++) { ybr[y * 32 + 7] = 0x81; ybr[y * 32 + 23] = 0x81; }
            }
            else
            {
                for (int y = 0; y < 17; y++) ybr[y * 32 + 7] = ybr[y * 32 + 7 + 16];
                for (int y = 17; y < 26; y++) { ybr[y * 32 + 7] = ybr[y * 32 + 15]; ybr[y * 32 + 23] = ybr[y * 32 + 31]; }
            }
            if (mby == 0)
            {
                for (int x = 7; x < 28; x++) ybr[0 * 32 + x] = 0x7f;
                for (int x = 7; x < 16; x++) ybr[17 * 32 + x] = 0x7f;
                for (int x = 23; x < 32; x++) ybr[17 * 32 + x] = 0x7f;
            }
            else
            {
                for (int i = 0; i < 16; i++) ybr[8 + i] = imgY[(16 * mby - 1) * yStride + 16 * mbx + i];
                for (int i = 0; i < 8; i++) ybr[17 * 32 + 8 + i] = imgCb[(8 * mby - 1) * cStride + 8 * mbx + i];
                for (int i = 0; i < 8; i++) ybr[17 * 32 + 24 + i] = imgCr[(8 * mby - 1) * cStride + 8 * mbx + i];
                if (mbx == mbw - 1)
                {
                    for (int i = 16; i < 20; i++) ybr[8 + i] = imgY[(16 * mby - 1) * yStride + 16 * mbx + 15];
                }
                else
                {
                    for (int i = 16; i < 20; i++) ybr[8 + i] = imgY[(16 * mby - 1) * yStride + 16 * mbx + i];
                }
            }
            for (int y = 4; y < 16; y += 4)
            {
                ybr[y * 32 + 24] = ybr[24];
                ybr[y * 32 + 25] = ybr[25];
                ybr[y * 32 + 26] = ybr[26];
                ybr[y * 32 + 27] = ybr[27];
            }
        }

        private static byte CheckTopLeftPred(int mbx, int mby, byte p)
        {
            if (p != PredDC) return p;
            if (mbx == 0) return mby == 0 ? PredDCTopLeft : PredDCLeft;
            return mby == 0 ? PredDCTop : PredDC;
        }

        private void ReconstructMacroblock(int mbx, int mby)
        {
            if (usePredY16)
            {
                byte p = CheckTopLeftPred(mbx, mby, predY16);
                PredFunc16(p, 1, 8);
                for (int j = 0; j < 4; j++)
                    for (int i = 0; i < 4; i++)
                    {
                        int n = 4 * j + i;
                        int y = 4 * j + 1;
                        int x = 4 * i + 8;
                        uint mask = 1u << n;
                        if ((nzACMask & mask) != 0) InverseDCT4(y, x, 16 * n);
                        else if ((nzDCMask & mask) != 0) InverseDCT4DCOnly(y, x, 16 * n);
                    }
            }
            else
            {
                for (int j = 0; j < 4; j++)
                    for (int i = 0; i < 4; i++)
                    {
                        int n = 4 * j + i;
                        int y = 4 * j + 1;
                        int x = 4 * i + 8;
                        PredFunc4(predY4[j, i], y, x);
                        uint mask = 1u << n;
                        if ((nzACMask & mask) != 0) InverseDCT4(y, x, 16 * n);
                        else if ((nzDCMask & mask) != 0) InverseDCT4DCOnly(y, x, 16 * n);
                    }
            }
            byte pc = CheckTopLeftPred(mbx, mby, predC8);
            PredFunc8(pc, YbrBY, YbrBX);
            if ((nzACMask & 0x0f0000) != 0) InverseDCT8(YbrBY, YbrBX, BCoeffBase);
            else if ((nzDCMask & 0x0f0000) != 0) InverseDCT8DCOnly(YbrBY, YbrBX, BCoeffBase);
            PredFunc8(pc, YbrRY, YbrRX);
            if ((nzACMask & 0xf00000) != 0) InverseDCT8(YbrRY, YbrRX, RCoeffBase);
            else if ((nzDCMask & 0xf00000) != 0) InverseDCT8DCOnly(YbrRY, YbrRX, RCoeffBase);
        }

        private bool Reconstruct(int mbx, int mby)
        {
            if (updateMap)
            {
                if (!fp.ReadBit(segProb[0])) segment = (int)fp.ReadUint(segProb[1], 1);
                else segment = (int)fp.ReadUint(segProb[2], 1) + 2;
            }
            bool skip = false;
            if (useSkipProb) skip = fp.ReadBit(skipProb);
            Array.Clear(coeff, 0, coeff.Length);
            PrepareYBR(mbx, mby);
            usePredY16 = fp.ReadBit(145);
            if (usePredY16) ParsePredModeY16(mbx); else ParsePredModeY4(mbx);
            ParsePredModeC8();
            if (!skip)
            {
                skip = ParseResiduals(mbx, mby);
            }
            else
            {
                if (usePredY16) { leftMB.nzY16 = 0; upMB[mbx].nzY16 = 0; }
                leftMB.nzMask = 0;
                upMB[mbx].nzMask = 0;
                nzDCMask = 0;
                nzACMask = 0;
            }
            ReconstructMacroblock(mbx, mby);
            for (int y = 0; y < 16; y++)
                Buffer.BlockCopy(ybr, (YbrYY + y) * 32 + YbrYX, imgY, (mby * 16 + y) * yStride + mbx * 16, 16);
            for (int y = 0; y < 8; y++)
            {
                Buffer.BlockCopy(ybr, (YbrBY + y) * 32 + YbrBX, imgCb, (mby * 8 + y) * cStride + mbx * 8, 8);
                Buffer.BlockCopy(ybr, (YbrRY + y) * 32 + YbrRX, imgCr, (mby * 8 + y) * cStride + mbx * 8, 8);
            }
            return skip;
        }

        // ── Inverse transforms ──

        private static byte Clip8(int i) { return i < 0 ? (byte)0 : (i > 255 ? (byte)255 : (byte)i); }

        private readonly int[] idctM = new int[16];

        private void InverseDCT4(int y, int x, int coeffBase)
        {
            const int c1 = 85627; // 65536 * cos(pi/8) * sqrt(2)
            const int c2 = 35468; // 65536 * sin(pi/8) * sqrt(2)
            int[] m = idctM;
            for (int i = 0; i < 4; i++)
            {
                int a = coeff[coeffBase + 0] + coeff[coeffBase + 8];
                int b = coeff[coeffBase + 0] - coeff[coeffBase + 8];
                int c = ((coeff[coeffBase + 4] * c2) >> 16) - ((coeff[coeffBase + 12] * c1) >> 16);
                int d = ((coeff[coeffBase + 4] * c1) >> 16) + ((coeff[coeffBase + 12] * c2) >> 16);
                m[i * 4 + 0] = a + d;
                m[i * 4 + 1] = b + c;
                m[i * 4 + 2] = b - c;
                m[i * 4 + 3] = a - d;
                coeffBase++;
            }
            for (int j = 0; j < 4; j++)
            {
                int dc = m[0 * 4 + j] + 4;
                int a = dc + m[2 * 4 + j];
                int b = dc - m[2 * 4 + j];
                int c = ((m[1 * 4 + j] * c2) >> 16) - ((m[3 * 4 + j] * c1) >> 16);
                int d = ((m[1 * 4 + j] * c1) >> 16) + ((m[3 * 4 + j] * c2) >> 16);
                int row = (y + j) * 32 + x;
                ybr[row + 0] = Clip8(ybr[row + 0] + ((a + d) >> 3));
                ybr[row + 1] = Clip8(ybr[row + 1] + ((b + c) >> 3));
                ybr[row + 2] = Clip8(ybr[row + 2] + ((b - c) >> 3));
                ybr[row + 3] = Clip8(ybr[row + 3] + ((a - d) >> 3));
            }
        }

        private void InverseDCT4DCOnly(int y, int x, int coeffBase)
        {
            int dc = (coeff[coeffBase + 0] + 4) >> 3;
            for (int j = 0; j < 4; j++)
                for (int i = 0; i < 4; i++)
                {
                    int k = (y + j) * 32 + x + i;
                    ybr[k] = Clip8(ybr[k] + dc);
                }
        }

        private void InverseDCT8(int y, int x, int coeffBase)
        {
            InverseDCT4(y + 0, x + 0, coeffBase + 0 * 16);
            InverseDCT4(y + 0, x + 4, coeffBase + 1 * 16);
            InverseDCT4(y + 4, x + 0, coeffBase + 2 * 16);
            InverseDCT4(y + 4, x + 4, coeffBase + 3 * 16);
        }

        private void InverseDCT8DCOnly(int y, int x, int coeffBase)
        {
            InverseDCT4DCOnly(y + 0, x + 0, coeffBase + 0 * 16);
            InverseDCT4DCOnly(y + 0, x + 4, coeffBase + 1 * 16);
            InverseDCT4DCOnly(y + 4, x + 0, coeffBase + 2 * 16);
            InverseDCT4DCOnly(y + 4, x + 4, coeffBase + 3 * 16);
        }

        private void InverseWHT16()
        {
            var m = new int[16];
            for (int i = 0; i < 4; i++)
            {
                int a0 = coeff[384 + 0 + i] + coeff[384 + 12 + i];
                int a1 = coeff[384 + 4 + i] + coeff[384 + 8 + i];
                int a2 = coeff[384 + 4 + i] - coeff[384 + 8 + i];
                int a3 = coeff[384 + 0 + i] - coeff[384 + 12 + i];
                m[0 + i] = a0 + a1;
                m[8 + i] = a0 - a1;
                m[4 + i] = a3 + a2;
                m[12 + i] = a3 - a2;
            }
            int outp = 0;
            for (int i = 0; i < 4; i++)
            {
                int dc = m[0 + i * 4] + 3;
                int a0 = dc + m[3 + i * 4];
                int a1 = m[1 + i * 4] + m[2 + i * 4];
                int a2 = m[1 + i * 4] - m[2 + i * 4];
                int a3 = dc - m[3 + i * 4];
                coeff[outp + 0] = (short)((a0 + a1) >> 3);
                coeff[outp + 16] = (short)((a3 + a2) >> 3);
                coeff[outp + 32] = (short)((a0 - a1) >> 3);
                coeff[outp + 48] = (short)((a3 - a2) >> 3);
                outp += 64;
            }
        }

        // ── Intra prediction ──

        private byte Y(int y, int x) { return ybr[y * 32 + x]; }
        private void S(int y, int x, int v) { ybr[y * 32 + x] = (byte)v; }

        private void PredFunc4(byte mode, int y, int x)
        {
            switch (mode)
            {
                case PredDC:
                    {
                        int sum = 4;
                        for (int i = 0; i < 4; i++) sum += Y(y - 1, x + i);
                        for (int j = 0; j < 4; j++) sum += Y(y + j, x - 1);
                        int avg = sum / 8;
                        for (int j = 0; j < 4; j++) for (int i = 0; i < 4; i++) S(y + j, x + i, avg);
                        break;
                    }
                case PredTM:
                    {
                        int delta0 = -Y(y - 1, x - 1);
                        for (int j = 0; j < 4; j++)
                        {
                            int delta1 = delta0 + Y(y + j, x - 1);
                            for (int i = 0; i < 4; i++) S(y + j, x + i, Clip(delta1 + Y(y - 1, x + i), 0, 255));
                        }
                        break;
                    }
                case PredVE:
                    {
                        int a = Y(y - 1, x - 1), b = Y(y - 1, x), c = Y(y - 1, x + 1), d = Y(y - 1, x + 2), e = Y(y - 1, x + 3), f = Y(y - 1, x + 4);
                        int abc = (a + 2 * b + c + 2) / 4, bcd = (b + 2 * c + d + 2) / 4, cde = (c + 2 * d + e + 2) / 4, def = (d + 2 * e + f + 2) / 4;
                        for (int j = 0; j < 4; j++) { S(y + j, x, abc); S(y + j, x + 1, bcd); S(y + j, x + 2, cde); S(y + j, x + 3, def); }
                        break;
                    }
                case PredHE:
                    {
                        int s = Y(y + 3, x - 1), r = Y(y + 2, x - 1), q = Y(y + 1, x - 1), p = Y(y, x - 1), a = Y(y - 1, x - 1);
                        int ssr = (s + 2 * s + r + 2) / 4, srq = (s + 2 * r + q + 2) / 4, rqp = (r + 2 * q + p + 2) / 4, apq = (a + 2 * p + q + 2) / 4;
                        for (int i = 0; i < 4; i++) { S(y, x + i, apq); S(y + 1, x + i, rqp); S(y + 2, x + i, srq); S(y + 3, x + i, ssr); }
                        break;
                    }
                case PredRD:
                    {
                        int s = Y(y + 3, x - 1), r = Y(y + 2, x - 1), q = Y(y + 1, x - 1), p = Y(y, x - 1), a = Y(y - 1, x - 1);
                        int b = Y(y - 1, x), c = Y(y - 1, x + 1), d = Y(y - 1, x + 2), e = Y(y - 1, x + 3);
                        int srq = (s + 2 * r + q + 2) / 4, rqp = (r + 2 * q + p + 2) / 4, qpa = (q + 2 * p + a + 2) / 4, pab = (p + 2 * a + b + 2) / 4;
                        int abc = (a + 2 * b + c + 2) / 4, bcd = (b + 2 * c + d + 2) / 4, cde = (c + 2 * d + e + 2) / 4;
                        S(y, x, pab); S(y, x + 1, abc); S(y, x + 2, bcd); S(y, x + 3, cde);
                        S(y + 1, x, qpa); S(y + 1, x + 1, pab); S(y + 1, x + 2, abc); S(y + 1, x + 3, bcd);
                        S(y + 2, x, rqp); S(y + 2, x + 1, qpa); S(y + 2, x + 2, pab); S(y + 2, x + 3, abc);
                        S(y + 3, x, srq); S(y + 3, x + 1, rqp); S(y + 3, x + 2, qpa); S(y + 3, x + 3, pab);
                        break;
                    }
                case PredVR:
                    {
                        int r = Y(y + 2, x - 1), q = Y(y + 1, x - 1), p = Y(y, x - 1), a = Y(y - 1, x - 1);
                        int b = Y(y - 1, x), c = Y(y - 1, x + 1), d = Y(y - 1, x + 2), e = Y(y - 1, x + 3);
                        int ab = (a + b + 1) / 2, bc = (b + c + 1) / 2, cd = (c + d + 1) / 2, de = (d + e + 1) / 2;
                        int rqp = (r + 2 * q + p + 2) / 4, qpa = (q + 2 * p + a + 2) / 4, pab = (p + 2 * a + b + 2) / 4;
                        int abc = (a + 2 * b + c + 2) / 4, bcd = (b + 2 * c + d + 2) / 4, cde = (c + 2 * d + e + 2) / 4;
                        S(y, x, ab); S(y, x + 1, bc); S(y, x + 2, cd); S(y, x + 3, de);
                        S(y + 1, x, pab); S(y + 1, x + 1, abc); S(y + 1, x + 2, bcd); S(y + 1, x + 3, cde);
                        S(y + 2, x, qpa); S(y + 2, x + 1, ab); S(y + 2, x + 2, bc); S(y + 2, x + 3, cd);
                        S(y + 3, x, rqp); S(y + 3, x + 1, pab); S(y + 3, x + 2, abc); S(y + 3, x + 3, bcd);
                        break;
                    }
                case PredLD:
                    {
                        int a = Y(y - 1, x), b = Y(y - 1, x + 1), c = Y(y - 1, x + 2), d = Y(y - 1, x + 3);
                        int e = Y(y - 1, x + 4), f = Y(y - 1, x + 5), g = Y(y - 1, x + 6), h = Y(y - 1, x + 7);
                        int abc = (a + 2 * b + c + 2) / 4, bcd = (b + 2 * c + d + 2) / 4, cde = (c + 2 * d + e + 2) / 4, def = (d + 2 * e + f + 2) / 4;
                        int efg = (e + 2 * f + g + 2) / 4, fgh = (f + 2 * g + h + 2) / 4, ghh = (g + 2 * h + h + 2) / 4;
                        S(y, x, abc); S(y, x + 1, bcd); S(y, x + 2, cde); S(y, x + 3, def);
                        S(y + 1, x, bcd); S(y + 1, x + 1, cde); S(y + 1, x + 2, def); S(y + 1, x + 3, efg);
                        S(y + 2, x, cde); S(y + 2, x + 1, def); S(y + 2, x + 2, efg); S(y + 2, x + 3, fgh);
                        S(y + 3, x, def); S(y + 3, x + 1, efg); S(y + 3, x + 2, fgh); S(y + 3, x + 3, ghh);
                        break;
                    }
                case PredVL:
                    {
                        int a = Y(y - 1, x), b = Y(y - 1, x + 1), c = Y(y - 1, x + 2), d = Y(y - 1, x + 3);
                        int e = Y(y - 1, x + 4), f = Y(y - 1, x + 5), g = Y(y - 1, x + 6), h = Y(y - 1, x + 7);
                        int ab = (a + b + 1) / 2, bc = (b + c + 1) / 2, cd = (c + d + 1) / 2, de = (d + e + 1) / 2;
                        int abc = (a + 2 * b + c + 2) / 4, bcd = (b + 2 * c + d + 2) / 4, cde = (c + 2 * d + e + 2) / 4, def = (d + 2 * e + f + 2) / 4;
                        int efg = (e + 2 * f + g + 2) / 4, fgh = (f + 2 * g + h + 2) / 4;
                        S(y, x, ab); S(y, x + 1, bc); S(y, x + 2, cd); S(y, x + 3, de);
                        S(y + 1, x, abc); S(y + 1, x + 1, bcd); S(y + 1, x + 2, cde); S(y + 1, x + 3, def);
                        S(y + 2, x, bc); S(y + 2, x + 1, cd); S(y + 2, x + 2, de); S(y + 2, x + 3, efg);
                        S(y + 3, x, bcd); S(y + 3, x + 1, cde); S(y + 3, x + 2, def); S(y + 3, x + 3, fgh);
                        break;
                    }
                case PredHD:
                    {
                        int s = Y(y + 3, x - 1), r = Y(y + 2, x - 1), q = Y(y + 1, x - 1), p = Y(y, x - 1), a = Y(y - 1, x - 1);
                        int b = Y(y - 1, x), c = Y(y - 1, x + 1), d = Y(y - 1, x + 2);
                        int sr = (s + r + 1) / 2, rq = (r + q + 1) / 2, qp = (q + p + 1) / 2, pa = (p + a + 1) / 2;
                        int srq = (s + 2 * r + q + 2) / 4, rqp = (r + 2 * q + p + 2) / 4, qpa = (q + 2 * p + a + 2) / 4, pab = (p + 2 * a + b + 2) / 4;
                        int abc = (a + 2 * b + c + 2) / 4, bcd = (b + 2 * c + d + 2) / 4;
                        S(y, x, pa); S(y, x + 1, pab); S(y, x + 2, abc); S(y, x + 3, bcd);
                        S(y + 1, x, qp); S(y + 1, x + 1, qpa); S(y + 1, x + 2, pa); S(y + 1, x + 3, pab);
                        S(y + 2, x, rq); S(y + 2, x + 1, rqp); S(y + 2, x + 2, qp); S(y + 2, x + 3, qpa);
                        S(y + 3, x, sr); S(y + 3, x + 1, srq); S(y + 3, x + 2, rq); S(y + 3, x + 3, rqp);
                        break;
                    }
                case PredHU:
                    {
                        int s = Y(y + 3, x - 1), r = Y(y + 2, x - 1), q = Y(y + 1, x - 1), p = Y(y, x - 1);
                        int pq = (p + q + 1) / 2, qr = (q + r + 1) / 2, rs = (r + s + 1) / 2;
                        int pqr = (p + 2 * q + r + 2) / 4, qrs = (q + 2 * r + s + 2) / 4, rss = (r + 2 * s + s + 2) / 4, sss = s;
                        S(y, x, pq); S(y, x + 1, pqr); S(y, x + 2, qr); S(y, x + 3, qrs);
                        S(y + 1, x, qr); S(y + 1, x + 1, qrs); S(y + 1, x + 2, rs); S(y + 1, x + 3, rss);
                        S(y + 2, x, rs); S(y + 2, x + 1, rss); S(y + 2, x + 2, sss); S(y + 2, x + 3, sss);
                        S(y + 3, x, sss); S(y + 3, x + 1, sss); S(y + 3, x + 2, sss); S(y + 3, x + 3, sss);
                        break;
                    }
                default:
                    throw new FormatException("vp8: bad 4x4 prediction mode");
            }
        }

        // Shared by the 8x8 (chroma) and 16x16 (luma) predictions.
        private void PredFuncN(byte mode, int y, int x, int size)
        {
            int log2 = size == 8 ? 3 : 4;
            switch (mode)
            {
                case PredDC:
                    {
                        int sum = size;
                        for (int i = 0; i < size; i++) sum += Y(y - 1, x + i);
                        for (int j = 0; j < size; j++) sum += Y(y + j, x - 1);
                        Fill(y, x, size, sum >> (log2 + 1));
                        break;
                    }
                case PredTM:
                    {
                        int delta0 = -Y(y - 1, x - 1);
                        for (int j = 0; j < size; j++)
                        {
                            int delta1 = delta0 + Y(y + j, x - 1);
                            for (int i = 0; i < size; i++) S(y + j, x + i, Clip(delta1 + Y(y - 1, x + i), 0, 255));
                        }
                        break;
                    }
                case PredVE:
                    for (int j = 0; j < size; j++) for (int i = 0; i < size; i++) S(y + j, x + i, Y(y - 1, x + i));
                    break;
                case PredHE:
                    for (int j = 0; j < size; j++) for (int i = 0; i < size; i++) S(y + j, x + i, Y(y + j, x - 1));
                    break;
                case PredDCTop: // no row above: average of the left column
                    {
                        int sum = size / 2;
                        for (int j = 0; j < size; j++) sum += Y(y + j, x - 1);
                        Fill(y, x, size, sum >> log2);
                        break;
                    }
                case PredDCLeft: // no column to the left: average of the row above
                    {
                        int sum = size / 2;
                        for (int i = 0; i < size; i++) sum += Y(y - 1, x + i);
                        Fill(y, x, size, sum >> log2);
                        break;
                    }
                case PredDCTopLeft:
                    Fill(y, x, size, 0x80);
                    break;
                default:
                    throw new FormatException("vp8: bad prediction mode");
            }
        }

        private void Fill(int y, int x, int size, int v)
        {
            for (int j = 0; j < size; j++) for (int i = 0; i < size; i++) S(y + j, x + i, v);
        }

        private void PredFunc8(byte mode, int y, int x) { PredFuncN(mode, y, x, 8); }
        private void PredFunc16(byte mode, int y, int x) { PredFuncN(mode, y, x, 16); }

        // ── Loop filter ──

        private static int Abs(int x) { return x < 0 ? -x : x; }
        private static int Clamp15(int x) { return x < -16 ? -16 : (x > 15 ? 15 : x); }
        private static int Clamp127(int x) { return x < -128 ? -128 : (x > 127 ? 127 : x); }
        private static byte Clamp255(int x) { return x < 0 ? (byte)0 : (x > 255 ? (byte)255 : (byte)x); }

        private static void Filter2(byte[] pix, int level, int index, int iStep, int jStep)
        {
            for (int n = 16; n > 0; n--, index += iStep)
            {
                int p1 = pix[index - 2 * jStep];
                int p0 = pix[index - 1 * jStep];
                int q0 = pix[index];
                int q1 = pix[index + 1 * jStep];
                if ((Abs(p0 - q0) << 1) + (Abs(p1 - q1) >> 1) > level) continue;
                int a = 3 * (q0 - p0) + Clamp127(p1 - q1);
                int a1 = Clamp15((a + 4) >> 3);
                int a2 = Clamp15((a + 3) >> 3);
                pix[index - 1 * jStep] = Clamp255(p0 + a2);
                pix[index] = Clamp255(q0 - a1);
            }
        }

        private static void Filter246(byte[] pix, int n, int level, int ilevel, int hlevel, int index, int iStep, int jStep, bool fourNotSix)
        {
            for (; n > 0; n--, index += iStep)
            {
                int p3 = pix[index - 4 * jStep];
                int p2 = pix[index - 3 * jStep];
                int p1 = pix[index - 2 * jStep];
                int p0 = pix[index - 1 * jStep];
                int q0 = pix[index];
                int q1 = pix[index + 1 * jStep];
                int q2 = pix[index + 2 * jStep];
                int q3 = pix[index + 3 * jStep];
                if ((Abs(p0 - q0) << 1) + (Abs(p1 - q1) >> 1) > level) continue;
                if (Abs(p3 - p2) > ilevel || Abs(p2 - p1) > ilevel || Abs(p1 - p0) > ilevel ||
                    Abs(q1 - q0) > ilevel || Abs(q2 - q1) > ilevel || Abs(q3 - q2) > ilevel) continue;
                if (Abs(p1 - p0) > hlevel || Abs(q1 - q0) > hlevel)
                {
                    int a = 3 * (q0 - p0) + Clamp127(p1 - q1);
                    int a1 = Clamp15((a + 4) >> 3);
                    int a2 = Clamp15((a + 3) >> 3);
                    pix[index - 1 * jStep] = Clamp255(p0 + a2);
                    pix[index] = Clamp255(q0 - a1);
                }
                else if (fourNotSix)
                {
                    int a = 3 * (q0 - p0);
                    int a1 = Clamp15((a + 4) >> 3);
                    int a2 = Clamp15((a + 3) >> 3);
                    int a3 = (a1 + 1) >> 1;
                    pix[index - 2 * jStep] = Clamp255(p1 + a3);
                    pix[index - 1 * jStep] = Clamp255(p0 + a2);
                    pix[index] = Clamp255(q0 - a1);
                    pix[index + 1 * jStep] = Clamp255(q1 - a3);
                }
                else
                {
                    int a = Clamp127(3 * (q0 - p0) + Clamp127(p1 - q1));
                    int a1 = (27 * a + 63) >> 7;
                    int a2 = (18 * a + 63) >> 7;
                    int a3 = (9 * a + 63) >> 7;
                    pix[index - 3 * jStep] = Clamp255(p2 + a3);
                    pix[index - 2 * jStep] = Clamp255(p1 + a2);
                    pix[index - 1 * jStep] = Clamp255(p0 + a1);
                    pix[index] = Clamp255(q0 - a1);
                    pix[index + 1 * jStep] = Clamp255(q1 - a2);
                    pix[index + 2 * jStep] = Clamp255(q2 - a3);
                }
            }
        }

        private void SimpleFilter()
        {
            for (int mby = 0; mby < mbh; mby++)
                for (int mbx = 0; mbx < mbw; mbx++)
                {
                    FilterParam f = perMBFilterParams[mbw * mby + mbx];
                    if (f.level == 0) continue;
                    int l = f.level;
                    int yIndex = (mby * yStride + mbx) * 16;
                    if (mbx > 0) Filter2(imgY, l + 4, yIndex, yStride, 1);
                    if (f.inner)
                    {
                        Filter2(imgY, l, yIndex + 0x4, yStride, 1);
                        Filter2(imgY, l, yIndex + 0x8, yStride, 1);
                        Filter2(imgY, l, yIndex + 0xc, yStride, 1);
                    }
                    if (mby > 0) Filter2(imgY, l + 4, yIndex, 1, yStride);
                    if (f.inner)
                    {
                        Filter2(imgY, l, yIndex + yStride * 0x4, 1, yStride);
                        Filter2(imgY, l, yIndex + yStride * 0x8, 1, yStride);
                        Filter2(imgY, l, yIndex + yStride * 0xc, 1, yStride);
                    }
                }
        }

        private void NormalFilter()
        {
            for (int mby = 0; mby < mbh; mby++)
                for (int mbx = 0; mbx < mbw; mbx++)
                {
                    FilterParam f = perMBFilterParams[mbw * mby + mbx];
                    if (f.level == 0) continue;
                    int l = f.level, il = f.ilevel, hl = f.hlevel;
                    int yIndex = (mby * yStride + mbx) * 16;
                    int cIndex = (mby * cStride + mbx) * 8;
                    if (mbx > 0)
                    {
                        Filter246(imgY, 16, l + 4, il, hl, yIndex, yStride, 1, false);
                        Filter246(imgCb, 8, l + 4, il, hl, cIndex, cStride, 1, false);
                        Filter246(imgCr, 8, l + 4, il, hl, cIndex, cStride, 1, false);
                    }
                    if (f.inner)
                    {
                        Filter246(imgY, 16, l, il, hl, yIndex + 0x4, yStride, 1, true);
                        Filter246(imgY, 16, l, il, hl, yIndex + 0x8, yStride, 1, true);
                        Filter246(imgY, 16, l, il, hl, yIndex + 0xc, yStride, 1, true);
                        Filter246(imgCb, 8, l, il, hl, cIndex + 0x4, cStride, 1, true);
                        Filter246(imgCr, 8, l, il, hl, cIndex + 0x4, cStride, 1, true);
                    }
                    if (mby > 0)
                    {
                        Filter246(imgY, 16, l + 4, il, hl, yIndex, 1, yStride, false);
                        Filter246(imgCb, 8, l + 4, il, hl, cIndex, 1, cStride, false);
                        Filter246(imgCr, 8, l + 4, il, hl, cIndex, 1, cStride, false);
                    }
                    if (f.inner)
                    {
                        Filter246(imgY, 16, l, il, hl, yIndex + yStride * 0x4, 1, yStride, true);
                        Filter246(imgY, 16, l, il, hl, yIndex + yStride * 0x8, 1, yStride, true);
                        Filter246(imgY, 16, l, il, hl, yIndex + yStride * 0xc, 1, yStride, true);
                        Filter246(imgCb, 8, l, il, hl, cIndex + cStride * 0x4, 1, cStride, true);
                        Filter246(imgCr, 8, l, il, hl, cIndex + cStride * 0x4, 1, cStride, true);
                    }
                }
        }

        private void ComputeFilterParams()
        {
            for (int i = 0; i < NSegment; i++)
            {
                sbyte baseLevel = filterLevel;
                if (useSegment)
                {
                    baseLevel = segFilterStrength[i];
                    if (relativeDelta) baseLevel = (sbyte)(baseLevel + filterLevel);
                }
                for (int j = 0; j < 2; j++)
                {
                    FilterParam p = new FilterParam();
                    p.inner = j != 0;
                    sbyte level = baseLevel;
                    if (useLFDelta)
                    {
                        level = (sbyte)(level + refLFDelta[0]);
                        if (j != 0) level = (sbyte)(level + modeLFDelta[0]);
                    }
                    if (level <= 0)
                    {
                        p.level = 0;
                        filterParams[i, j] = p;
                        continue;
                    }
                    if (level > 63) level = 63;
                    sbyte ilevel = level;
                    if (sharpness > 0)
                    {
                        if (sharpness > 4) ilevel = (sbyte)(ilevel >> 2);
                        else ilevel = (sbyte)(ilevel >> 1);
                        sbyte x = (sbyte)(9 - sharpness);
                        if (ilevel > x) ilevel = x;
                    }
                    if (ilevel < 1) ilevel = 1;
                    p.ilevel = (byte)ilevel;
                    p.level = (byte)(2 * level + ilevel);
                    if (level < 15) p.hlevel = 0;
                    else if (level < 40) p.hlevel = 1;
                    else p.hlevel = 2;
                    filterParams[i, j] = p;
                }
            }
        }

        // ── Output ──

        // libwebp's YUV -> RGB (src/dsp/yuv.h): BT.601, 14-bit fixed point.
        private static int MultHi(int v, int coeff) { return (v * coeff) >> 8; }
        private static byte YuvClip8(int v) { return (v & ~16383) == 0 ? (byte)(v >> 6) : (v < 0 ? (byte)0 : (byte)255); }

        // libwebp's "fancy" chroma upsampling (src/dsp/upsampling.c): each output chroma value is
        // ~(9*near + 3*horizontal + 3*vertical + diagonal) / 16, with libwebp's exact rounding.
        private static int Upsample(int n, int h, int v, int d, bool hClamped)
        {
            if (hClamped) return (3 * n + v + 2) >> 2;
            int diag = (n + h + v + d + 8 + 2 * (h + v)) >> 3;
            return (diag + n) >> 1;
        }

        /// <summary>RGBA (top-down) of the visible image; alpha from the ALPH chunk, or opaque.</summary>
        public byte[] ToRgba(byte[] alpha)
        {
            var outp = new byte[Width * Height * 4];
            int cw = (Width + 1) >> 1, ch = (Height + 1) >> 1;
            for (int y = 0; y < Height; y++)
            {
                int yRow = y * yStride;
                int nr = y >> 1;
                int fr = (y & 1) != 0 ? nr + 1 : nr - 1;
                if (fr < 0) fr = 0;
                if (fr >= ch) fr = ch - 1;
                int nRow = nr * cStride, fRow = fr * cStride;
                for (int x = 0; x < Width; x++)
                {
                    int nc = x >> 1;
                    int fc = (x & 1) != 0 ? nc + 1 : nc - 1;
                    bool hClamped = fc < 0 || fc >= cw;
                    if (hClamped) fc = nc;
                    int u = Upsample(imgCb[nRow + nc], imgCb[nRow + fc], imgCb[fRow + nc], imgCb[fRow + fc], hClamped);
                    int v = Upsample(imgCr[nRow + nc], imgCr[nRow + fc], imgCr[fRow + nc], imgCr[fRow + fc], hClamped);
                    int yy = imgY[yRow + x];
                    int o = (y * Width + x) * 4;
                    int my = MultHi(yy, 19077);
                    outp[o] = YuvClip8(my + MultHi(v, 26149) - 14234);
                    outp[o + 1] = YuvClip8(my - MultHi(u, 6419) - MultHi(v, 13320) + 8708);
                    outp[o + 2] = YuvClip8(my + MultHi(u, 33050) - 17685);
                    outp[o + 3] = alpha != null ? alpha[y * Width + x] : (byte)255;
                }
            }
            return outp;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  VP8L (lossless) — port of golang.org/x/image/vp8l.
    // ═══════════════════════════════════════════════════════════════════════
    internal sealed class Vp8lDecoder
    {
        private readonly byte[] buf;
        private int r;
        private readonly int end;
        private uint bits;
        private int nBits;

        private Vp8lDecoder(byte[] data, int offset, int length)
        {
            buf = data; r = offset; end = offset + length;
        }

        /// <summary>A whole VP8L chunk (with its 5-byte header). Returns RGBA, top-down.</summary>
        public static byte[] Decode(byte[] data, int offset, int length, out int width, out int height)
        {
            var d = new Vp8lDecoder(data, offset, length);
            if (d.Read(8) != 0x2f) throw new FormatException("vp8l: invalid header");
            width = (int)d.Read(14) + 1;
            height = (int)d.Read(14) + 1;
            d.Read(1); // alpha hint
            if (d.Read(3) != 0) throw new FormatException("vp8l: invalid version");
            return d.DecodeBody(width, height);
        }

        /// <summary>The image stream of a lossless ALPH chunk (no header). Returns RGBA.</summary>
        public static byte[] DecodeHeaderless(byte[] data, int offset, int length, int width, int height)
        {
            var d = new Vp8lDecoder(data, offset, length);
            return d.DecodeBody(width, height);
        }

        private int ReadByte()
        {
            if (r >= end) return -1;
            return buf[r++];
        }

        private uint Read(int n)
        {
            while (nBits < n)
            {
                int c = ReadByte();
                if (c < 0) throw new FormatException("vp8l: unexpected end of data");
                bits |= (uint)c << nBits;
                nBits += 8;
            }
            uint u = n == 32 ? bits : bits & ((1u << n) - 1);
            bits = n == 32 ? 0 : bits >> n;
            nBits -= n;
            return u;
        }

        // ── Huffman ──

        private const int LeafNode = -1;
        private const int LutSize = 7, LutMask = (1 << 7) - 1;

        private static readonly byte[] ReverseBits = BuildReverseBits();

        private static byte[] BuildReverseBits()
        {
            var t = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                int v = 0;
                for (int b = 0; b < 8; b++) if ((i & (1 << b)) != 0) v |= 1 << (7 - b);
                t[i] = (byte)v;
            }
            return t;
        }

        private sealed class HTree
        {
            public uint[] symbol;
            public int[] children;
            public int count;
            public readonly uint[] lut = new uint[1 << LutSize];

            public void Init(int capacity)
            {
                symbol = new uint[capacity];
                children = new int[capacity];
                count = 1;
            }

            public void Insert(uint sym, uint code, uint codeLength)
            {
                if (sym > 0xffff || codeLength > 0xfe) throw new FormatException("vp8l: invalid Huffman tree");
                uint baseCode;
                if (codeLength > LutSize)
                {
                    baseCode = (uint)ReverseBits[(code >> (int)(codeLength - LutSize)) & 0xff] >> (8 - LutSize);
                }
                else
                {
                    baseCode = (uint)ReverseBits[code & 0xff] >> (8 - (int)codeLength);
                    for (int i = 0; i < 1 << (LutSize - (int)codeLength); i++)
                        lut[baseCode | (uint)i << (int)codeLength] = sym << 8 | (codeLength + 1);
                }

                uint n = 0;
                for (int jump = LutSize; codeLength > 0;)
                {
                    codeLength--;
                    if ((int)n > count) throw new FormatException("vp8l: invalid Huffman tree");
                    switch (children[n])
                    {
                        case LeafNode:
                            throw new FormatException("vp8l: invalid Huffman tree");
                        case 0:
                            if (count + 2 > children.Length) throw new FormatException("vp8l: invalid Huffman tree");
                            children[n] = count;
                            count += 2;
                            break;
                    }
                    n = (uint)children[n] + (1 & (code >> (int)codeLength));
                    jump--;
                    if (jump == 0 && lut[baseCode] == 0) lut[baseCode] = n << 8;
                }

                switch (children[n])
                {
                    case LeafNode: break;
                    case 0: children[n] = LeafNode; break;
                    default: throw new FormatException("vp8l: invalid Huffman tree");
                }
                symbol[n] = sym;
            }

            public void Build(uint[] codeLengths)
            {
                uint nSymbols = 0, lastSymbol = 0;
                for (int s = 0; s < codeLengths.Length; s++)
                    if (codeLengths[s] != 0) { nSymbols++; lastSymbol = (uint)s; }
                if (nSymbols == 0) throw new FormatException("vp8l: invalid Huffman tree");
                Init((int)(2 * nSymbols - 1));
                if (nSymbols == 1)
                {
                    Insert(lastSymbol, 0, 0);
                    return;
                }
                uint[] codes = CodeLengthsToCodes(codeLengths);
                for (int s = 0; s < codeLengths.Length; s++)
                    if (codeLengths[s] > 0) Insert((uint)s, codes[s], codeLengths[s]);
            }

            public void BuildSimple(uint nSymbols, uint[] symbols, uint alphabetSize)
            {
                Init((int)(2 * nSymbols - 1));
                for (uint i = 0; i < nSymbols; i++)
                {
                    if (symbols[i] >= alphabetSize) throw new FormatException("vp8l: invalid Huffman tree");
                    Insert(symbols[i], i, nSymbols - 1);
                }
            }

            private static uint[] CodeLengthsToCodes(uint[] codeLengths)
            {
                const int maxAllowedCodeLength = 15;
                uint maxCodeLength = 0;
                foreach (uint cl in codeLengths) if (maxCodeLength < cl) maxCodeLength = cl;
                if (codeLengths.Length == 0 || maxCodeLength > maxAllowedCodeLength)
                    throw new FormatException("vp8l: invalid Huffman tree");
                var histogram = new uint[maxAllowedCodeLength + 1];
                foreach (uint cl in codeLengths) histogram[cl]++;
                uint currCode = 0;
                var nextCodes = new uint[maxAllowedCodeLength + 1];
                for (int cl = 1; cl < nextCodes.Length; cl++)
                {
                    currCode = (currCode + histogram[cl - 1]) << 1;
                    nextCodes[cl] = currCode;
                }
                var codes = new uint[codeLengths.Length];
                for (int s = 0; s < codeLengths.Length; s++)
                {
                    uint cl = codeLengths[s];
                    if (cl > 0) { codes[s] = nextCodes[cl]; nextCodes[cl]++; }
                }
                return codes;
            }

            public uint Next(Vp8lDecoder d)
            {
                uint n = 0;
                bool slow = false;
                if (d.nBits < LutSize)
                {
                    int c = d.ReadByte();
                    if (c < 0) slow = true;
                    else
                    {
                        d.bits |= (uint)c << d.nBits;
                        d.nBits += 8;
                    }
                }
                if (!slow)
                {
                    n = lut[d.bits & LutMask];
                    uint b = n & 0xff;
                    if (b != 0)
                    {
                        b--;
                        d.bits >>= (int)b;
                        d.nBits -= (int)b;
                        return n >> 8;
                    }
                    n >>= 8;
                    d.bits >>= LutSize;
                    d.nBits -= LutSize;
                }
                while (children[n] != LeafNode)
                {
                    if (d.nBits == 0)
                    {
                        int c = d.ReadByte();
                        if (c < 0) throw new FormatException("vp8l: unexpected end of data");
                        d.bits = (uint)c;
                        d.nBits = 8;
                    }
                    n = (uint)children[n] + (1 & d.bits);
                    d.bits >>= 1;
                    d.nBits--;
                }
                return symbol[n];
            }
        }

        // ── Transforms ──

        private const int TransformPredictor = 0, TransformCrossColor = 1, TransformSubtractGreen = 2, TransformColorIndexing = 3;

        private sealed class Transform
        {
            public uint type;
            public int oldWidth;
            public int bits;
            public byte[] pix;
        }

        private static int NTiles(int size, int bits) { return (size + (1 << bits) - 1) >> bits; }

        private Transform DecodeTransform(int w, int h, out int newWidth)
        {
            var t = new Transform { oldWidth = w, type = Read(2) };
            switch (t.type)
            {
                case TransformPredictor:
                case TransformCrossColor:
                    t.bits = (int)Read(3) + 2;
                    t.pix = DecodePix(NTiles(w, t.bits), NTiles(h, t.bits), 0, false);
                    break;
                case TransformSubtractGreen:
                    break;
                case TransformColorIndexing:
                    {
                        int nColors = (int)Read(8) + 1;
                        t.bits = 0;
                        if (nColors <= 2) t.bits = 3;
                        else if (nColors <= 4) t.bits = 2;
                        else if (nColors <= 16) t.bits = 1;
                        w = NTiles(w, t.bits);
                        byte[] pix = DecodePix(nColors, 1, 4 * 256, false);
                        for (int p = 4; p < 4 * nColors; p += 4)
                        {
                            pix[p + 0] += pix[p - 4];
                            pix[p + 1] += pix[p - 3];
                            pix[p + 2] += pix[p - 2];
                            pix[p + 3] += pix[p - 1];
                        }
                        t.pix = pix; // at least 4 * 256 bytes, zero padded
                        break;
                    }
            }
            newWidth = w;
            return t;
        }

        private static readonly byte[] CodeLengthCodeOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        private static readonly int[] RepeatBits = { 2, 3, 7 };
        private static readonly int[] RepeatOffsets = { 3, 3, 11 };

        private void DecodeCodeLengths(uint[] dst, uint[] codeLengthCodeLengths)
        {
            var h = new HTree();
            h.Build(codeLengthCodeLengths);

            int maxSymbol = dst.Length;
            if (Read(1) != 0)
            {
                int n = 2 + 2 * (int)Read(3);
                maxSymbol = (int)Read(n) + 2;
                if (maxSymbol > dst.Length) throw new FormatException("vp8l: invalid code lengths");
            }

            uint prevCodeLength = 8;
            for (int sym = 0; sym < dst.Length;)
            {
                if (maxSymbol == 0) break;
                maxSymbol--;
                uint codeLength = h.Next(this);
                if (codeLength < 16)
                {
                    dst[sym++] = codeLength;
                    if (codeLength != 0) prevCodeLength = codeLength;
                    continue;
                }
                uint repeat = Read(RepeatBits[codeLength - 16]) + (uint)RepeatOffsets[codeLength - 16];
                if (sym + (int)repeat > dst.Length) throw new FormatException("vp8l: invalid code lengths");
                uint cl = codeLength == 16 ? prevCodeLength : 0;
                for (; repeat > 0; repeat--) dst[sym++] = cl;
            }
        }

        // h may be null: the tree's bits are read and dropped.
        private void DecodeHuffmanTree(HTree h, uint alphabetSize)
        {
            if (Read(1) != 0)
            {
                uint nSymbols = Read(1) + 1;
                int firstSymbolLengthCode = 7 * (int)Read(1) + 1;
                var symbols = new uint[2];
                symbols[0] = Read(firstSymbolLengthCode);
                if (nSymbols == 2) symbols[1] = Read(8);
                if (h != null) h.BuildSimple(nSymbols, symbols, alphabetSize);
                return;
            }
            int nCodes = (int)Read(4) + 4;
            if (nCodes > CodeLengthCodeOrder.Length) throw new FormatException("vp8l: invalid Huffman tree");
            var codeLengthCodeLengths = new uint[CodeLengthCodeOrder.Length];
            for (int i = 0; i < nCodes; i++) codeLengthCodeLengths[CodeLengthCodeOrder[i]] = Read(3);
            var codeLengths = new uint[alphabetSize];
            DecodeCodeLengths(codeLengths, codeLengthCodeLengths);
            if (h != null) h.Build(codeLengths);
        }

        private const int HuffGreen = 0, HuffRed = 1, HuffBlue = 2, HuffAlpha = 3, HuffDistance = 4, NHuff = 5;
        private const int NLiteralCodes = 256, NLengthCodes = 24, NDistanceCodes = 40;
        private static readonly uint[] AlphabetSizes = { NLiteralCodes + NLengthCodes, NLiteralCodes, NLiteralCodes, NLiteralCodes, NDistanceCodes };

        private HTree[][] DecodeHuffmanGroups(int w, int h, bool topLevel, int ccBits, out byte[] hPix, out int hBits)
        {
            hPix = null;
            hBits = 0;
            short[] mapping = null;
            int maxHGroupIndex = 0;
            int numHGroups = 1;

            if (topLevel && Read(1) != 0)
            {
                hBits = (int)Read(3) + 2;
                int tileW = NTiles(w, hBits);
                int tileH = NTiles(h, hBits);
                int numTiles = tileH * tileW;
                hPix = DecodePix(tileW, tileH, 0, false);
                int len = 4 * tileW * tileH;
                for (int p = 0; p < len; p += 4)
                {
                    int i = hPix[p] << 8 | hPix[p + 1];
                    if (maxHGroupIndex < i) maxHGroupIndex = i;
                }
                const int maxHuffImageSize = 2600;
                if (maxHGroupIndex >= maxHuffImageSize) throw new FormatException("vp8l: too many Huffman trees");
                if (maxHGroupIndex >= 1000 || maxHGroupIndex >= numTiles)
                {
                    mapping = new short[maxHGroupIndex + 1];
                    for (int i = 0; i < mapping.Length; i++) mapping[i] = -1;
                    numHGroups = 0;
                    for (int p = 0; p < len; p += 4)
                    {
                        int i = hPix[p] << 8 | hPix[p + 1];
                        if (mapping[i] == -1) mapping[i] = (short)numHGroups++;
                        hPix[p] = (byte)(mapping[i] >> 8);
                        hPix[p + 1] = (byte)mapping[i];
                    }
                }
                else numHGroups = maxHGroupIndex + 1;
            }

            var hGroups = new HTree[numHGroups][];
            for (int i = 0; i < numHGroups; i++)
            {
                hGroups[i] = new HTree[NHuff];
                for (int j = 0; j < NHuff; j++) hGroups[i][j] = new HTree();
            }
            for (int i = 0; i <= maxHGroupIndex; i++)
            {
                HTree[] hg = null;
                if (mapping == null) hg = hGroups[i];
                else if (mapping[i] != -1) hg = hGroups[mapping[i]];
                for (int j = 0; j < NHuff; j++)
                {
                    uint alphabetSize = AlphabetSizes[j];
                    if (j == 0 && ccBits > 0) alphabetSize += 1u << ccBits;
                    DecodeHuffmanTree(hg != null ? hg[j] : null, alphabetSize);
                }
            }
            return hGroups;
        }

        private static readonly byte[] DistanceMapTable = Vp8Tables.DistanceMapTable;

        private static int DistanceMap(int w, uint code)
        {
            if ((int)code > DistanceMapTable.Length) return (int)code - DistanceMapTable.Length;
            int distCode = DistanceMapTable[code - 1];
            int yOffset = distCode >> 4;
            int xOffset = 8 - (distCode & 0xf);
            int d = yOffset * w + xOffset;
            return d >= 1 ? d : 1;
        }

        private uint Lz77Param(uint sym)
        {
            if (sym < 4) return sym + 1;
            int extraBits = (int)((sym - 2) >> 1);
            uint offset = (2 + (sym & 1)) << extraBits;
            return offset + Read(extraBits) + 1;
        }

        private const uint ColorCacheMultiplier = 0x1e35a7bd;

        private byte[] DecodePix(int w, int h, int minCap, bool topLevel)
        {
            int ccBits = 0, ccShift = 0;
            uint[] ccEntries = null;
            if (Read(1) != 0)
            {
                ccBits = (int)Read(4);
                if (ccBits < 1 || 11 < ccBits) throw new FormatException("vp8l: invalid color cache parameters");
                ccShift = 32 - ccBits;
                ccEntries = new uint[1 << ccBits];
            }

            byte[] hPix;
            int hBits;
            HTree[][] hGroups = DecodeHuffmanGroups(w, h, topLevel, ccBits, out hPix, out hBits);
            int hMask = 0, tilesPerRow = 0;
            if (hBits != 0) { hMask = (1 << hBits) - 1; tilesPerRow = NTiles(w, hBits); }

            long needed = 4L * w * h;
            if (needed > int.MaxValue / 2) throw new FormatException("vp8l: image too large");
            int len = (int)needed;
            var pix = new byte[Math.Max(len, minCap)];
            int p = 0, cachedP = 0;
            int x = 0, y = 0;
            HTree[] hg = hGroups[0];
            bool lookupHG = hMask != 0;
            while (p < len)
            {
                if (lookupHG)
                {
                    int i = 4 * (tilesPerRow * (y >> hBits) + (x >> hBits));
                    hg = hGroups[hPix[i] << 8 | hPix[i + 1]];
                }

                uint green = hg[HuffGreen].Next(this);
                if (green < NLiteralCodes)
                {
                    uint red = hg[HuffRed].Next(this);
                    uint blue = hg[HuffBlue].Next(this);
                    uint alpha = hg[HuffAlpha].Next(this);
                    pix[p + 0] = (byte)red;
                    pix[p + 1] = (byte)green;
                    pix[p + 2] = (byte)blue;
                    pix[p + 3] = (byte)alpha;
                    p += 4;
                    x++;
                    if (x == w) { x = 0; y++; }
                    lookupHG = hMask != 0 && (x & hMask) == 0;
                }
                else if (green < NLiteralCodes + NLengthCodes)
                {
                    uint length = Lz77Param(green - NLiteralCodes);
                    uint distSym = hg[HuffDistance].Next(this);
                    uint distCode = Lz77Param(distSym);
                    int dist = DistanceMap(w, distCode);
                    long pEnd = p + 4L * length;
                    long q = p - 4L * dist;
                    long qEnd = pEnd - 4L * dist;
                    if (p < 0 || len < pEnd || q < 0 || len < qEnd) throw new FormatException("vp8l: invalid LZ77 parameters");
                    int qi = (int)q;
                    for (; p < pEnd; p++, qi++) pix[p] = pix[qi];
                    x += (int)length;
                    while (x >= w) { x -= w; y++; }
                    lookupHG = hMask != 0;
                }
                else
                {
                    for (; cachedP < p; cachedP += 4)
                    {
                        uint argb = (uint)pix[cachedP + 0] << 16 | (uint)pix[cachedP + 1] << 8 |
                                    (uint)pix[cachedP + 2] | (uint)pix[cachedP + 3] << 24;
                        ccEntries[(argb * ColorCacheMultiplier) >> ccShift] = argb;
                    }
                    green -= NLiteralCodes + NLengthCodes;
                    if (ccEntries == null || green >= ccEntries.Length) throw new FormatException("vp8l: invalid color cache index");
                    uint c = ccEntries[green];
                    pix[p + 0] = (byte)(c >> 16);
                    pix[p + 1] = (byte)(c >> 8);
                    pix[p + 2] = (byte)c;
                    pix[p + 3] = (byte)(c >> 24);
                    p += 4;
                    x++;
                    if (x == w) { x = 0; y++; }
                    lookupHG = hMask != 0 && (x & hMask) == 0;
                }
            }
            return pix;
        }

        private byte[] DecodeBody(int width, int height)
        {
            int w = width;
            var transforms = new Transform[4];
            var seen = new bool[4];
            int nTransforms = 0;
            while (Read(1) != 0)
            {
                int nw;
                Transform t = DecodeTransform(w, height, out nw);
                w = nw;
                if (seen[t.type]) throw new FormatException("vp8l: repeated transform");
                seen[t.type] = true;
                transforms[nTransforms++] = t;
            }
            byte[] pix = DecodePix(w, height, 0, true);
            for (int i = nTransforms - 1; i >= 0; i--)
            {
                Transform t = transforms[i];
                switch (t.type)
                {
                    case TransformPredictor: InversePredictor(t, pix, height); break;
                    case TransformCrossColor: InverseCrossColor(t, pix, height); break;
                    case TransformSubtractGreen: InverseSubtractGreen(pix, 4 * w * height); break;
                    case TransformColorIndexing: pix = InverseColorIndexing(t, pix, height); break;
                }
                w = t.oldWidth;
            }
            if (pix.Length != 4 * width * height)
            {
                var trimmed = new byte[4 * width * height];
                Buffer.BlockCopy(pix, 0, trimmed, 0, trimmed.Length);
                pix = trimmed;
            }
            return pix;
        }

        private static byte Avg2(byte a, byte b) { return (byte)((a + b) / 2); }

        private static byte ClampAddSubtractFull(byte a, byte b, byte c)
        {
            int x = a + b - c;
            return x < 0 ? (byte)0 : (x > 255 ? (byte)255 : (byte)x);
        }

        private static byte ClampAddSubtractHalf(byte a, byte b)
        {
            int x = a + (a - b) / 2;
            return x < 0 ? (byte)0 : (x > 255 ? (byte)255 : (byte)x);
        }

        private static void InversePredictor(Transform t, byte[] pix, int h)
        {
            if (t.oldWidth == 0 || h == 0) return;
            pix[3] += 0xff;
            int p = 4, mask = (1 << t.bits) - 1;
            for (int x = 1; x < t.oldWidth; x++)
            {
                pix[p + 0] += pix[p - 4];
                pix[p + 1] += pix[p - 3];
                pix[p + 2] += pix[p - 2];
                pix[p + 3] += pix[p - 1];
                p += 4;
            }
            int top = 0, tilesPerRow = NTiles(t.oldWidth, t.bits);
            for (int y = 1; y < h; y++)
            {
                pix[p + 0] += pix[top + 0];
                pix[p + 1] += pix[top + 1];
                pix[p + 2] += pix[top + 2];
                pix[p + 3] += pix[top + 3];
                p += 4; top += 4;

                int q = 4 * (y >> t.bits) * tilesPerRow;
                int predictorMode = t.pix[q + 1] & 0x0f;
                q += 4;
                for (int x = 1; x < t.oldWidth; x++)
                {
                    if ((x & mask) == 0)
                    {
                        predictorMode = t.pix[q + 1] & 0x0f;
                        q += 4;
                    }
                    for (int c = 0; c < 4; c++)
                    {
                        byte l = pix[p + c - 4];
                        byte tt = pix[top + c];
                        byte tl = pix[top + c - 4];
                        byte tr = pix[top + c + 4];
                        byte pred;
                        switch (predictorMode)
                        {
                            case 0: pred = c == 3 ? (byte)0xff : (byte)0; break;
                            case 1: pred = l; break;
                            case 2: pred = tt; break;
                            case 3: pred = tr; break;
                            case 4: pred = tl; break;
                            case 5: pred = Avg2(Avg2(l, tr), tt); break;
                            case 6: pred = Avg2(l, tl); break;
                            case 7: pred = Avg2(l, tt); break;
                            case 8: pred = Avg2(tl, tt); break;
                            case 9: pred = Avg2(tt, tr); break;
                            case 10: pred = Avg2(Avg2(l, tl), Avg2(tt, tr)); break;
                            case 11: pred = 0; break; // whole-pixel select below
                            case 12: pred = ClampAddSubtractFull(l, tt, tl); break;
                            case 13: pred = ClampAddSubtractHalf(Avg2(l, tt), tl); break;
                            default: pred = 0; break;
                        }
                        if (predictorMode != 11) pix[p + c] += pred;
                    }
                    if (predictorMode == 11)
                    {
                        int lSum = 0, tSum = 0;
                        for (int c = 0; c < 4; c++)
                        {
                            int l0 = pix[p + c - 4], c0 = pix[top + c - 4], t0 = pix[top + c];
                            lSum += Math.Abs(c0 - t0);
                            tSum += Math.Abs(c0 - l0);
                        }
                        for (int c = 0; c < 4; c++)
                            pix[p + c] += lSum < tSum ? pix[p + c - 4] : pix[top + c];
                    }
                    p += 4; top += 4;
                }
            }
        }

        private static void InverseCrossColor(Transform t, byte[] pix, int h)
        {
            int greenToRed = 0, greenToBlue = 0, redToBlue = 0;
            int p = 0, mask = (1 << t.bits) - 1, tilesPerRow = NTiles(t.oldWidth, t.bits);
            for (int y = 0; y < h; y++)
            {
                int q = 4 * (y >> t.bits) * tilesPerRow;
                for (int x = 0; x < t.oldWidth; x++)
                {
                    if ((x & mask) == 0)
                    {
                        redToBlue = (sbyte)t.pix[q + 0];
                        greenToBlue = (sbyte)t.pix[q + 1];
                        greenToRed = (sbyte)t.pix[q + 2];
                        q += 4;
                    }
                    byte red = pix[p + 0];
                    byte green = pix[p + 1];
                    byte blue = pix[p + 2];
                    red += (byte)((uint)(greenToRed * (sbyte)green) >> 5);
                    blue += (byte)((uint)(greenToBlue * (sbyte)green) >> 5);
                    blue += (byte)((uint)(redToBlue * (sbyte)red) >> 5);
                    pix[p + 0] = red;
                    pix[p + 2] = blue;
                    p += 4;
                }
            }
        }

        private static void InverseSubtractGreen(byte[] pix, int len)
        {
            for (int p = 0; p < len; p += 4)
            {
                byte green = pix[p + 1];
                pix[p + 0] += green;
                pix[p + 2] += green;
            }
        }

        private static byte[] InverseColorIndexing(Transform t, byte[] pix, int h)
        {
            if (t.bits == 0)
            {
                int len = 4 * t.oldWidth * h;
                for (int p = 0; p < len; p += 4)
                {
                    int i = 4 * pix[p + 1];
                    pix[p + 0] = t.pix[i + 0];
                    pix[p + 1] = t.pix[i + 1];
                    pix[p + 2] = t.pix[i + 2];
                    pix[p + 3] = t.pix[i + 3];
                }
                return pix;
            }

            uint vMask = 0;
            int xMask = 0, bitsPerPixel = 8 >> t.bits;
            switch (t.bits)
            {
                case 1: vMask = 0x0f; xMask = 0x01; break;
                case 2: vMask = 0x03; xMask = 0x03; break;
                case 3: vMask = 0x01; xMask = 0x07; break;
            }
            int d = 0, src = 0;
            uint v = 0;
            var dst = new byte[4 * t.oldWidth * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < t.oldWidth; x++)
                {
                    if ((x & xMask) == 0)
                    {
                        v = pix[src + 1];
                        src += 4;
                    }
                    int i = (int)(4 * (v & vMask));
                    dst[d + 0] = t.pix[i + 0];
                    dst[d + 1] = t.pix[i + 1];
                    dst[d + 2] = t.pix[i + 2];
                    dst[d + 3] = t.pix[i + 3];
                    d += 4;
                    v >>= bitsPerPixel;
                }
            return dst;
        }
    }

    internal static class Vp8Tables
    {
        internal static readonly byte[] TokenProbUpdateProb = {
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 176, 246, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            223, 241, 252, 255, 255, 255, 255, 255, 255, 255, 255, 249, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 244, 252, 255, 255, 255, 255, 255, 255, 255, 255, 234, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 246, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            239, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255, 251, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            251, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 254, 253, 255, 254, 255, 255, 255, 255, 255, 255, 250, 255, 254, 255, 254, 255, 255, 255, 255, 255, 255,
            254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            217, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 225, 252, 241, 253, 255, 255, 254, 255, 255, 255, 255,
            234, 250, 241, 250, 253, 255, 253, 254, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            223, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 238, 253, 254, 254, 255, 255, 255, 255, 255, 255, 255,
            255, 248, 254, 255, 255, 255, 255, 255, 255, 255, 255, 249, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            247, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 252, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            253, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255, 250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            186, 251, 250, 255, 255, 255, 255, 255, 255, 255, 255, 234, 251, 244, 254, 255, 255, 255, 255, 255, 255, 255,
            251, 251, 243, 253, 254, 255, 254, 255, 255, 255, 255, 255, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            236, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255, 251, 253, 253, 254, 254, 255, 255, 255, 255, 255, 255,
            255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 254, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            248, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 250, 254, 252, 254, 255, 255, 255, 255, 255, 255, 255,
            248, 254, 249, 253, 255, 255, 255, 255, 255, 255, 255, 255, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255,
            246, 253, 253, 255, 255, 255, 255, 255, 255, 255, 255, 252, 254, 251, 254, 254, 255, 255, 255, 255, 255, 255,
            255, 254, 252, 255, 255, 255, 255, 255, 255, 255, 255, 248, 254, 253, 255, 255, 255, 255, 255, 255, 255, 255,
            253, 255, 254, 254, 255, 255, 255, 255, 255, 255, 255, 255, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            245, 251, 254, 255, 255, 255, 255, 255, 255, 255, 255, 253, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 251, 253, 255, 255, 255, 255, 255, 255, 255, 255, 252, 253, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 252, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            249, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 254, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 253, 255, 255, 255, 255, 255, 255, 255, 255, 250, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
            254, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255, 255,
        };
        internal static readonly byte[] DefaultTokenProb = {
            128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
            128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 253, 136, 254, 255, 228, 219, 128, 128, 128, 128, 128,
            189, 129, 242, 255, 227, 213, 255, 219, 128, 128, 128, 106, 126, 227, 252, 214, 209, 255, 255, 128, 128, 128,
            1, 98, 248, 255, 236, 226, 255, 255, 128, 128, 128, 181, 133, 238, 254, 221, 234, 255, 154, 128, 128, 128,
            78, 134, 202, 247, 198, 180, 255, 219, 128, 128, 128, 1, 185, 249, 255, 243, 255, 128, 128, 128, 128, 128,
            184, 150, 247, 255, 236, 224, 128, 128, 128, 128, 128, 77, 110, 216, 255, 236, 230, 128, 128, 128, 128, 128,
            1, 101, 251, 255, 241, 255, 128, 128, 128, 128, 128, 170, 139, 241, 252, 236, 209, 255, 255, 128, 128, 128,
            37, 116, 196, 243, 228, 255, 255, 255, 128, 128, 128, 1, 204, 254, 255, 245, 255, 128, 128, 128, 128, 128,
            207, 160, 250, 255, 238, 128, 128, 128, 128, 128, 128, 102, 103, 231, 255, 211, 171, 128, 128, 128, 128, 128,
            1, 152, 252, 255, 240, 255, 128, 128, 128, 128, 128, 177, 135, 243, 255, 234, 225, 128, 128, 128, 128, 128,
            80, 129, 211, 255, 194, 224, 128, 128, 128, 128, 128, 1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
            246, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128, 255, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
            198, 35, 237, 223, 193, 187, 162, 160, 145, 155, 62, 131, 45, 198, 221, 172, 176, 220, 157, 252, 221, 1,
            68, 47, 146, 208, 149, 167, 221, 162, 255, 223, 128, 1, 149, 241, 255, 221, 224, 255, 255, 128, 128, 128,
            184, 141, 234, 253, 222, 220, 255, 199, 128, 128, 128, 81, 99, 181, 242, 176, 190, 249, 202, 255, 255, 128,
            1, 129, 232, 253, 214, 197, 242, 196, 255, 255, 128, 99, 121, 210, 250, 201, 198, 255, 202, 128, 128, 128,
            23, 91, 163, 242, 170, 187, 247, 210, 255, 255, 128, 1, 200, 246, 255, 234, 255, 128, 128, 128, 128, 128,
            109, 178, 241, 255, 231, 245, 255, 255, 128, 128, 128, 44, 130, 201, 253, 205, 192, 255, 255, 128, 128, 128,
            1, 132, 239, 251, 219, 209, 255, 165, 128, 128, 128, 94, 136, 225, 251, 218, 190, 255, 255, 128, 128, 128,
            22, 100, 174, 245, 186, 161, 255, 199, 128, 128, 128, 1, 182, 249, 255, 232, 235, 128, 128, 128, 128, 128,
            124, 143, 241, 255, 227, 234, 128, 128, 128, 128, 128, 35, 77, 181, 251, 193, 211, 255, 205, 128, 128, 128,
            1, 157, 247, 255, 236, 231, 255, 255, 128, 128, 128, 121, 141, 235, 255, 225, 227, 255, 255, 128, 128, 128,
            45, 99, 188, 251, 195, 217, 255, 224, 128, 128, 128, 1, 1, 251, 255, 213, 255, 128, 128, 128, 128, 128,
            203, 1, 248, 255, 255, 128, 128, 128, 128, 128, 128, 137, 1, 177, 255, 224, 255, 128, 128, 128, 128, 128,
            253, 9, 248, 251, 207, 208, 255, 192, 128, 128, 128, 175, 13, 224, 243, 193, 185, 249, 198, 255, 255, 128,
            73, 17, 171, 221, 161, 179, 236, 167, 255, 234, 128, 1, 95, 247, 253, 212, 183, 255, 255, 128, 128, 128,
            239, 90, 244, 250, 211, 209, 255, 255, 128, 128, 128, 155, 77, 195, 248, 188, 195, 255, 255, 128, 128, 128,
            1, 24, 239, 251, 218, 219, 255, 205, 128, 128, 128, 201, 51, 219, 255, 196, 186, 128, 128, 128, 128, 128,
            69, 46, 190, 239, 201, 218, 255, 228, 128, 128, 128, 1, 191, 251, 255, 255, 128, 128, 128, 128, 128, 128,
            223, 165, 249, 255, 213, 255, 128, 128, 128, 128, 128, 141, 124, 248, 255, 255, 128, 128, 128, 128, 128, 128,
            1, 16, 248, 255, 255, 128, 128, 128, 128, 128, 128, 190, 36, 230, 255, 236, 255, 128, 128, 128, 128, 128,
            149, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128, 1, 226, 255, 128, 128, 128, 128, 128, 128, 128, 128,
            247, 192, 255, 128, 128, 128, 128, 128, 128, 128, 128, 240, 128, 255, 128, 128, 128, 128, 128, 128, 128, 128,
            1, 134, 252, 255, 255, 128, 128, 128, 128, 128, 128, 213, 62, 250, 255, 255, 128, 128, 128, 128, 128, 128,
            55, 93, 255, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
            128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128, 128,
            202, 24, 213, 235, 186, 191, 220, 160, 240, 175, 255, 126, 38, 182, 232, 169, 184, 228, 174, 255, 187, 128,
            61, 46, 138, 219, 151, 178, 240, 170, 255, 216, 128, 1, 112, 230, 250, 199, 191, 247, 159, 255, 255, 128,
            166, 109, 228, 252, 211, 215, 255, 174, 128, 128, 128, 39, 77, 162, 232, 172, 180, 245, 178, 255, 255, 128,
            1, 52, 220, 246, 198, 199, 249, 220, 255, 255, 128, 124, 74, 191, 243, 183, 193, 250, 221, 255, 255, 128,
            24, 71, 130, 219, 154, 170, 243, 182, 255, 255, 128, 1, 182, 225, 249, 219, 240, 255, 224, 128, 128, 128,
            149, 150, 226, 252, 216, 205, 255, 171, 128, 128, 128, 28, 108, 170, 242, 183, 194, 254, 223, 255, 255, 128,
            1, 81, 230, 252, 204, 203, 255, 192, 128, 128, 128, 123, 102, 209, 247, 188, 196, 255, 233, 128, 128, 128,
            20, 95, 153, 243, 164, 173, 255, 203, 128, 128, 128, 1, 222, 248, 255, 216, 213, 128, 128, 128, 128, 128,
            168, 175, 246, 252, 235, 205, 255, 255, 128, 128, 128, 47, 116, 215, 255, 211, 212, 255, 255, 128, 128, 128,
            1, 121, 236, 253, 212, 214, 255, 255, 128, 128, 128, 141, 84, 213, 252, 201, 202, 255, 219, 128, 128, 128,
            42, 80, 160, 240, 162, 185, 255, 205, 128, 128, 128, 1, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
            244, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128, 238, 1, 255, 128, 128, 128, 128, 128, 128, 128, 128,
        };
        internal static readonly byte[] PredProb = {
            231, 120, 48, 89, 115, 113, 120, 152, 112, 152, 179, 64, 126, 170, 118, 46, 70, 95, 175, 69, 143, 80,
            85, 82, 72, 155, 103, 56, 58, 10, 171, 218, 189, 17, 13, 152, 114, 26, 17, 163, 44, 195, 21, 10,
            173, 121, 24, 80, 195, 26, 62, 44, 64, 85, 144, 71, 10, 38, 171, 213, 144, 34, 26, 170, 46, 55,
            19, 136, 160, 33, 206, 71, 63, 20, 8, 114, 114, 208, 12, 9, 226, 81, 40, 11, 96, 182, 84, 29,
            16, 36, 134, 183, 89, 137, 98, 101, 106, 165, 148, 72, 187, 100, 130, 157, 111, 32, 75, 80, 66, 102,
            167, 99, 74, 62, 40, 234, 128, 41, 53, 9, 178, 241, 141, 26, 8, 107, 74, 43, 26, 146, 73, 166,
            49, 23, 157, 65, 38, 105, 160, 51, 52, 31, 115, 128, 104, 79, 12, 27, 217, 255, 87, 17, 7, 87,
            68, 71, 44, 114, 51, 15, 186, 23, 47, 41, 14, 110, 182, 183, 21, 17, 194, 66, 45, 25, 102, 197,
            189, 23, 18, 22, 88, 88, 147, 150, 42, 46, 45, 196, 205, 43, 97, 183, 117, 85, 38, 35, 179, 61,
            39, 53, 200, 87, 26, 21, 43, 232, 171, 56, 34, 51, 104, 114, 102, 29, 93, 77, 39, 28, 85, 171,
            58, 165, 90, 98, 64, 34, 22, 116, 206, 23, 34, 43, 166, 73, 107, 54, 32, 26, 51, 1, 81, 43,
            31, 68, 25, 106, 22, 64, 171, 36, 225, 114, 34, 19, 21, 102, 132, 188, 16, 76, 124, 62, 18, 78,
            95, 85, 57, 50, 48, 51, 193, 101, 35, 159, 215, 111, 89, 46, 111, 60, 148, 31, 172, 219, 228, 21,
            18, 111, 112, 113, 77, 85, 179, 255, 38, 120, 114, 40, 42, 1, 196, 245, 209, 10, 25, 109, 88, 43,
            29, 140, 166, 213, 37, 43, 154, 61, 63, 30, 155, 67, 45, 68, 1, 209, 100, 80, 8, 43, 154, 1,
            51, 26, 71, 142, 78, 78, 16, 255, 128, 34, 197, 171, 41, 40, 5, 102, 211, 183, 4, 1, 221, 51,
            50, 17, 168, 209, 192, 23, 25, 82, 138, 31, 36, 171, 27, 166, 38, 44, 229, 67, 87, 58, 169, 82,
            115, 26, 59, 179, 63, 59, 90, 180, 59, 166, 93, 73, 154, 40, 40, 21, 116, 143, 209, 34, 39, 175,
            47, 15, 16, 183, 34, 223, 49, 45, 183, 46, 17, 33, 183, 6, 98, 15, 32, 183, 57, 46, 22, 24,
            128, 1, 54, 17, 37, 65, 32, 73, 115, 28, 128, 23, 128, 205, 40, 3, 9, 115, 51, 192, 18, 6,
            223, 87, 37, 9, 115, 59, 77, 64, 21, 47, 104, 55, 44, 218, 9, 54, 53, 130, 226, 64, 90, 70,
            205, 40, 41, 23, 26, 57, 54, 57, 112, 184, 5, 41, 38, 166, 213, 30, 34, 26, 133, 152, 116, 10,
            32, 134, 39, 19, 53, 221, 26, 114, 32, 73, 255, 31, 9, 65, 234, 2, 15, 1, 118, 73, 75, 32,
            12, 51, 192, 255, 160, 43, 51, 88, 31, 35, 67, 102, 85, 55, 186, 85, 56, 21, 23, 111, 59, 205,
            45, 37, 192, 55, 38, 70, 124, 73, 102, 1, 34, 98, 125, 98, 42, 88, 104, 85, 117, 175, 82, 95,
            84, 53, 89, 128, 100, 113, 101, 45, 75, 79, 123, 47, 51, 128, 81, 171, 1, 57, 17, 5, 71, 102,
            57, 53, 41, 49, 38, 33, 13, 121, 57, 73, 26, 1, 85, 41, 10, 67, 138, 77, 110, 90, 47, 114,
            115, 21, 2, 10, 102, 255, 166, 23, 6, 101, 29, 16, 10, 85, 128, 101, 196, 26, 57, 18, 10, 102,
            102, 213, 34, 20, 43, 117, 20, 15, 36, 163, 128, 68, 1, 26, 102, 61, 71, 37, 34, 53, 31, 243,
            192, 69, 60, 71, 38, 73, 119, 28, 222, 37, 68, 45, 128, 34, 1, 47, 11, 245, 171, 62, 17, 19,
            70, 146, 85, 55, 62, 70, 37, 43, 37, 154, 100, 163, 85, 160, 1, 63, 9, 92, 136, 28, 64, 32,
            201, 85, 75, 15, 9, 9, 64, 255, 184, 119, 16, 86, 6, 28, 5, 64, 255, 25, 248, 1, 56, 8,
            17, 132, 137, 255, 55, 116, 128, 58, 15, 20, 82, 135, 57, 26, 121, 40, 164, 50, 31, 137, 154, 133,
            25, 35, 218, 51, 103, 44, 131, 131, 123, 31, 6, 158, 86, 40, 64, 135, 148, 224, 45, 183, 128, 22,
            26, 17, 131, 240, 154, 14, 1, 209, 45, 16, 21, 91, 64, 222, 7, 1, 197, 56, 21, 39, 155, 60,
            138, 23, 102, 213, 83, 12, 13, 54, 192, 255, 68, 47, 28, 85, 26, 85, 85, 128, 128, 32, 146, 171,
            18, 11, 7, 63, 144, 171, 4, 4, 246, 35, 27, 10, 146, 174, 171, 12, 26, 128, 190, 80, 35, 99,
            180, 80, 126, 54, 45, 85, 126, 47, 87, 176, 51, 41, 20, 32, 101, 75, 128, 139, 118, 146, 116, 128,
            85, 56, 41, 15, 176, 236, 85, 37, 9, 62, 71, 30, 17, 119, 118, 255, 17, 18, 138, 101, 38, 60,
            138, 55, 70, 43, 26, 142, 146, 36, 19, 30, 171, 255, 97, 27, 20, 138, 45, 61, 62, 219, 1, 81,
            188, 64, 32, 41, 20, 117, 151, 142, 20, 21, 163, 112, 19, 12, 61, 195, 128, 48, 4, 24,
        };
        internal static readonly byte[] LutShift = {
            7, 6, 6, 5, 5, 5, 5, 4, 4, 4, 4, 4, 4, 4, 4, 3, 3, 3, 3, 3, 3, 3,
            3, 3, 3, 3, 3, 3, 3, 3, 3, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2,
            2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 2, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1,
        };
        internal static readonly byte[] LutRangeM1 = {
            127, 127, 191, 127, 159, 191, 223, 127, 143, 159, 175, 191, 207, 223, 239, 127, 135, 143, 151, 159, 167, 175,
            183, 191, 199, 207, 215, 223, 231, 239, 247, 127, 131, 135, 139, 143, 147, 151, 155, 159, 163, 167, 171, 175,
            179, 183, 187, 191, 195, 199, 203, 207, 211, 215, 219, 223, 227, 231, 235, 239, 243, 247, 251, 127, 129, 131,
            133, 135, 137, 139, 141, 143, 145, 147, 149, 151, 153, 155, 157, 159, 161, 163, 165, 167, 169, 171, 173, 175,
            177, 179, 181, 183, 185, 187, 189, 191, 193, 195, 197, 199, 201, 203, 205, 207, 209, 211, 213, 215, 217, 219,
            221, 223, 225, 227, 229, 231, 233, 235, 237, 239, 241, 243, 245, 247, 249, 251, 253,
        };
        internal static readonly byte[] DistanceMapTable = {
            24, 7, 23, 25, 40, 6, 39, 41, 22, 26, 38, 42, 56, 5, 55, 57, 21, 27, 54, 58, 37, 43,
            72, 4, 71, 73, 20, 28, 53, 59, 70, 74, 36, 44, 88, 69, 75, 52, 60, 3, 87, 89, 19, 29,
            86, 90, 35, 45, 68, 76, 85, 91, 51, 61, 104, 2, 103, 105, 18, 30, 102, 106, 34, 46, 84, 92,
            67, 77, 101, 107, 50, 62, 120, 1, 119, 121, 83, 93, 17, 31, 100, 108, 66, 78, 118, 122, 33, 47,
            117, 123, 49, 63, 99, 109, 82, 94, 0, 116, 124, 65, 79, 16, 32, 98, 110, 48, 115, 125, 81, 95,
            64, 114, 126, 97, 111, 80, 113, 127, 96, 112,
        };
        internal static readonly ushort[] DequantTableDC = {
            4, 5, 6, 7, 8, 9, 10, 10, 11, 12, 13, 14, 15, 16, 17, 17,
            18, 19, 20, 20, 21, 21, 22, 22, 23, 23, 24, 25, 25, 26, 27, 28,
            29, 30, 31, 32, 33, 34, 35, 36, 37, 37, 38, 39, 40, 41, 42, 43,
            44, 45, 46, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56, 57, 58,
            59, 60, 61, 62, 63, 64, 65, 66, 67, 68, 69, 70, 71, 72, 73, 74,
            75, 76, 76, 77, 78, 79, 80, 81, 82, 83, 84, 85, 86, 87, 88, 89,
            91, 93, 95, 96, 98, 100, 101, 102, 104, 106, 108, 110, 112, 114, 116, 118,
            122, 124, 126, 128, 130, 132, 134, 136, 138, 140, 143, 145, 148, 151, 154, 157,
        };
        internal static readonly ushort[] DequantTableAC = {
            4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19,
            20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35,
            36, 37, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51,
            52, 53, 54, 55, 56, 57, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76,
            78, 80, 82, 84, 86, 88, 90, 92, 94, 96, 98, 100, 102, 104, 106, 108,
            110, 112, 114, 116, 119, 122, 125, 128, 131, 134, 137, 140, 143, 146, 149, 152,
            155, 158, 161, 164, 167, 170, 173, 177, 181, 185, 189, 193, 197, 201, 205, 209,
            213, 217, 221, 225, 229, 234, 239, 245, 249, 254, 259, 264, 269, 274, 279, 284,
        };
    }
}