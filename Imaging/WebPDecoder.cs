// WebP container decoding, ported from golang.org/x/image/webp. The YUV to RGB conversion and
// chroma upsampling follow libwebp so the output matches what other decoders produce.
//
// Copyright 2011 The Go Authors. All rights reserved.
// Use of this source code is governed by a BSD-style license; see Imaging/LICENSE-golang-image.txt.

using System;

namespace InGameModBrowser.Imaging
{
    /// <summary>
    /// Decodes still WebP images (lossy, lossless, and lossy with alpha). Unity's Texture2D.LoadImage
    /// only reads PNG and JPG, and Nexus Mods serves its thumbnails as WebP.
    /// </summary>
    public static class WebPDecoder
    {
        public static bool IsWebP(byte[] data) =>
            data != null && data.Length >= 16 &&
            data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P';

        /// <summary>
        /// Decodes to RGBA, 4 bytes per pixel, rows from top to bottom (straight, not premultiplied, alpha).
        /// Throws FormatException for invalid or unsupported (animated) files.
        /// </summary>
        public static byte[] Decode(byte[] data, out int width, out int height)
        {
            if (!IsWebP(data)) throw new FormatException("webp: invalid format");
            int riffEnd = (int)Math.Min(data.Length, 8L + (uint)(data[4] | (data[5] << 8) | (data[6] << 16) | (data[7] << 24)));

            byte[] alpha = null;
            bool wantAlpha = false, seenVP8X = false;
            int vp8xW = 0, vp8xH = 0;

            int p = 12;
            while (p + 8 <= riffEnd)
            {
                uint len = (uint)(data[p + 4] | (data[p + 5] << 8) | (data[p + 6] << 16) | (data[p + 7] << 24));
                int body = p + 8;
                if (len > riffEnd - body) throw new FormatException("webp: truncated chunk");
                int n = (int)len;
                string id = new string(new[] { (char)data[p], (char)data[p + 1], (char)data[p + 2], (char)data[p + 3] });
                p = body + n + (n & 1);

                switch (id)
                {
                    case "VP8X":
                    {
                        if (seenVP8X || n != 10) throw new FormatException("webp: invalid format");
                        seenVP8X = true;
                        byte flags = data[body];
                        if ((flags & (1 << 1)) != 0) throw new FormatException("webp: animated images are not supported");
                        wantAlpha = (flags & (1 << 4)) != 0;
                        vp8xW = (data[body + 4] | (data[body + 5] << 8) | (data[body + 6] << 16)) + 1;
                        vp8xH = (data[body + 7] | (data[body + 8] << 8) | (data[body + 9] << 16)) + 1;
                        if ((long)vp8xW * vp8xH > 1 << 26) throw new FormatException("webp: image too large");
                        break;
                    }
                    case "ALPH":
                    {
                        if (!wantAlpha || n < 1) throw new FormatException("webp: invalid format");
                        wantAlpha = false;
                        alpha = ReadAlpha(data, body + 1, n - 1, vp8xW, vp8xH, data[body] & 0x03);
                        UnfilterAlpha(alpha, vp8xW, (data[body] >> 2) & 0x03);
                        break;
                    }
                    case "VP8 ":
                    {
                        if (wantAlpha) throw new FormatException("webp: invalid format");
                        var d = new Vp8Decoder();
                        d.Decode(data, body, n);
                        if (seenVP8X && (d.Width != vp8xW || d.Height != vp8xH)) throw new FormatException("webp: invalid format");
                        width = d.Width;
                        height = d.Height;
                        var rgba = YuvToRgba(d);
                        if (alpha != null)
                            for (int i = 0, a = 0; a < width * height; i += 4, a++)
                                rgba[i + 3] = alpha[a];
                        return rgba;
                    }
                    case "VP8L":
                    {
                        if (alpha != null) throw new FormatException("webp: invalid format");
                        var rgba = Vp8LDecoder.Decode(data, body, n, out width, out height);
                        if (seenVP8X && (width != vp8xW || height != vp8xH)) throw new FormatException("webp: invalid format");
                        return rgba;
                    }
                }
            }
            throw new FormatException("webp: no image data");
        }

        private static byte[] ReadAlpha(byte[] data, int offset, int length, int w, int h, int compression)
        {
            switch (compression)
            {
                case 0:
                {
                    if (length < w * h) throw new FormatException("webp: truncated alpha");
                    var alpha = new byte[w * h];
                    Buffer.BlockCopy(data, offset, alpha, 0, alpha.Length);
                    return alpha;
                }
                case 1:
                {
                    int wm1 = w - 1, hm1 = h - 1;
                    if (wm1 > 0x3fff || hm1 > 0x3fff) throw new FormatException("webp: invalid format");
                    // The ALPH chunk is a VP8L stream without its header; add one.
                    var stream = new byte[5 + length];
                    stream[0] = 0x2f;
                    stream[1] = (byte)wm1;
                    stream[2] = (byte)((wm1 >> 8) | (hm1 << 6));
                    stream[3] = (byte)(hm1 >> 2);
                    stream[4] = (byte)(hm1 >> 10);
                    Buffer.BlockCopy(data, offset, stream, 5, length);
                    var pix = Vp8LDecoder.Decode(stream, 0, stream.Length, out _, out _);
                    var alpha = new byte[pix.Length / 4];
                    for (int i = 0; i < alpha.Length; i++) alpha[i] = pix[4 * i + 1];
                    return alpha;
                }
                default:
                    throw new FormatException("webp: invalid alpha compression");
            }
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
                        for (int j = 1; j < stride; j++) alpha[i + j] += alpha[i + j - 1];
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
                        for (int j = 1; j < stride; j++)
                        {
                            int c = alpha[i + j - stride - 1];
                            int b = alpha[i + j - stride];
                            int a = alpha[i + j - 1];
                            int x = a + b - c;
                            alpha[i + j] += (byte)(x < 0 ? 0 : x > 255 ? 255 : x);
                        }
                    }
                    break;
            }
        }

        // ---- YUV 4:2:0 to RGBA (libwebp's "fancy" upsampler and fixed-point conversion) ----

        private static int MultHi(int v, int coeff) => (v * coeff) >> 8;

        private static byte Clip8(int v) =>
            (v & ~((256 << 6) - 1)) == 0 ? (byte)(v >> 6) : v < 0 ? (byte)0 : (byte)255;

        private static void Put(byte[] dst, int o, int y, int u, int v)
        {
            int yy = MultHi(y, 19077);
            dst[o + 0] = Clip8(yy + MultHi(v, 26149) - 14234);
            dst[o + 1] = Clip8(yy - MultHi(u, 6419) - MultHi(v, 13320) + 8708);
            dst[o + 2] = Clip8(yy + MultHi(u, 33050) - 17685);
            dst[o + 3] = 0xff;
        }

        private static byte[] YuvToRgba(Vp8Decoder d)
        {
            int w = d.Width, h = d.Height;
            var dst = new byte[w * h * 4];
            int uvRows = (h + 1) / 2;

            // First row: only one chroma row to interpolate from.
            UpsampleRows(d, 0, -1, 0, 0, dst, w);
            for (int k = 1; 2 * k - 1 < h; k++)
            {
                int top = 2 * k - 1, bottom = 2 * k;
                if (bottom < h) UpsampleRows(d, top, bottom, k - 1, k, dst, w);
                else UpsampleRows(d, top, -1, Math.Min(k - 1, uvRows - 1), Math.Min(k - 1, uvRows - 1), dst, w);
            }
            return dst;
        }

        private static uint LoadUV(Vp8Decoder d, int row, int x) =>
            d.Cb[row * d.CStride + x] | ((uint)d.Cr[row * d.CStride + x] << 16);

        /// <summary>Port of libwebp's UpsampleRgbaLinePair: two luma rows between chroma rows topUV and curUV.</summary>
        private static void UpsampleRows(Vp8Decoder d, int topRow, int bottomRow, int topUV, int curUV, byte[] dst, int len)
        {
            int topY = topRow * d.YStride, botY = bottomRow * d.YStride;
            int topDst = topRow * len * 4, botDst = bottomRow * len * 4;
            int lastPixelPair = (len - 1) >> 1;
            uint tlUV = LoadUV(d, topUV, 0);
            uint lUV = LoadUV(d, curUV, 0);
            {
                uint uv0 = (3 * tlUV + lUV + 0x00020002u) >> 2;
                Put(dst, topDst, d.Y[topY], (int)(uv0 & 0xff), (int)(uv0 >> 16));
            }
            if (bottomRow >= 0)
            {
                uint uv0 = (3 * lUV + tlUV + 0x00020002u) >> 2;
                Put(dst, botDst, d.Y[botY], (int)(uv0 & 0xff), (int)(uv0 >> 16));
            }
            for (int x = 1; x <= lastPixelPair; x++)
            {
                uint tUV = LoadUV(d, topUV, x);
                uint uv = LoadUV(d, curUV, x);
                uint avg = tlUV + tUV + lUV + uv + 0x00080008u;
                uint diag12 = (avg + 2 * (tUV + lUV)) >> 3;
                uint diag03 = (avg + 2 * (tlUV + uv)) >> 3;
                {
                    uint uv0 = (diag12 + tlUV) >> 1;
                    uint uv1 = (diag03 + tUV) >> 1;
                    Put(dst, topDst + (2 * x - 1) * 4, d.Y[topY + 2 * x - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16));
                    Put(dst, topDst + (2 * x) * 4, d.Y[topY + 2 * x], (int)(uv1 & 0xff), (int)(uv1 >> 16));
                }
                if (bottomRow >= 0)
                {
                    uint uv0 = (diag03 + lUV) >> 1;
                    uint uv1 = (diag12 + uv) >> 1;
                    Put(dst, botDst + (2 * x - 1) * 4, d.Y[botY + 2 * x - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16));
                    Put(dst, botDst + (2 * x) * 4, d.Y[botY + 2 * x], (int)(uv1 & 0xff), (int)(uv1 >> 16));
                }
                tlUV = tUV;
                lUV = uv;
            }
            if ((len & 1) == 0)
            {
                {
                    uint uv0 = (3 * tlUV + lUV + 0x00020002u) >> 2;
                    Put(dst, topDst + (len - 1) * 4, d.Y[topY + len - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16));
                }
                if (bottomRow >= 0)
                {
                    uint uv0 = (3 * lUV + tlUV + 0x00020002u) >> 2;
                    Put(dst, botDst + (len - 1) * 4, d.Y[botY + len - 1], (int)(uv0 & 0xff), (int)(uv0 >> 16));
                }
            }
        }
    }
}
