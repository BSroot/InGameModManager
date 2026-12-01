// VP8L (lossless WebP) decoder, ported from golang.org/x/image/vp8l.
//
// Copyright 2014 The Go Authors. All rights reserved.
// Use of this source code is governed by a BSD-style license; see Imaging/LICENSE-golang-image.txt.

using System;
using static InGameModBrowser.Imaging.WebPTables;

namespace InGameModBrowser.Imaging
{
    internal sealed class Vp8LDecoder
    {
        private const uint ColorCacheMultiplier = 0x1e35a7bd;
        private const int NLiteralCodes = 256, NLengthCodes = 24, NDistanceCodes = 40;
        private const int HuffGreen = 0, HuffRed = 1, HuffBlue = 2, HuffAlpha = 3, HuffDistance = 4, NHuff = 5;
        private static readonly uint[] AlphabetSizes =
            { NLiteralCodes + NLengthCodes, NLiteralCodes, NLiteralCodes, NLiteralCodes, NDistanceCodes };

        private static readonly byte[] CodeLengthCodeOrder = { 17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        private static readonly byte[] RepeatBits = { 2, 3, 7 };
        private static readonly byte[] RepeatOffsets = { 3, 3, 11 };

        private readonly byte[] _buf;
        private int _pos;
        private readonly int _end;
        internal uint Bits;
        internal int NBits;

        private Vp8LDecoder(byte[] buf, int offset, int length)
        {
            _buf = buf;
            _pos = offset;
            _end = offset + length;
        }

        private static FormatException Error(string msg) => new FormatException("vp8l: " + msg);

        /// <summary>Returns the next byte, or -1 at the end of the data.</summary>
        internal int ReadByte() => _pos < _end ? _buf[_pos++] : -1;

        private uint Read(int n)
        {
            while (NBits < n)
            {
                int c = ReadByte();
                if (c < 0) throw Error("unexpected end of data");
                Bits |= (uint)c << NBits;
                NBits += 8;
            }
            uint u = Bits & (uint)((1L << n) - 1);
            Bits = n == 32 ? 0 : Bits >> n;
            NBits -= n;
            return u;
        }

        /// <summary>Decodes a VP8L bitstream (starting with the 0x2f signature) into RGBA bytes.</summary>
        public static byte[] Decode(byte[] data, int offset, int length, out int width, out int height)
        {
            var d = new Vp8LDecoder(data, offset, length);
            if (d.Read(8) != 0x2f) throw Error("invalid header");
            int w = (int)d.Read(14) + 1;
            int h = (int)d.Read(14) + 1;
            d.Read(1); // alpha hint
            if (d.Read(3) != 0) throw Error("invalid version");

            int originalW = w;
            var transforms = new Transform[4];
            var seen = new bool[4];
            int nTransforms = 0;
            while (d.Read(1) != 0)
            {
                var t = d.DecodeTransform(w, h, out w);
                if (seen[t.Type]) throw Error("repeated transform");
                seen[t.Type] = true;
                transforms[nTransforms++] = t;
            }

            var pix = d.DecodePix(w, h, 0, true);
            for (int i = nTransforms - 1; i >= 0; i--)
                pix = transforms[i].Inverse(pix, h);

            width = originalW;
            height = h;
            return pix;
        }

        // ---- Transforms ----

        private const int TransformPredictor = 0, TransformCrossColor = 1, TransformSubtractGreen = 2, TransformColorIndexing = 3;

        private static int NTiles(int size, int bits) => (size + (1 << bits) - 1) >> bits;

        private sealed class Transform
        {
            public int Type;
            public int OldWidth;
            public int Bits;
            public byte[] Pix;

            public byte[] Inverse(byte[] pix, int h)
            {
                switch (Type)
                {
                    case TransformPredictor: return InversePredictor(pix, h);
                    case TransformCrossColor: return InverseCrossColor(pix, h);
                    case TransformSubtractGreen: return InverseSubtractGreen(pix);
                    default: return InverseColorIndexing(pix, h);
                }
            }

            private static byte Avg2(int a, int b) => (byte)((a + b) / 2);

            private static byte ClampAddSubtractFull(int a, int b, int c)
            {
                int x = a + b - c;
                return x < 0 ? (byte)0 : x > 255 ? (byte)255 : (byte)x;
            }

            private static byte ClampAddSubtractHalf(int a, int b)
            {
                int x = a + (a - b) / 2;
                return x < 0 ? (byte)0 : x > 255 ? (byte)255 : (byte)x;
            }

            private byte[] InversePredictor(byte[] pix, int h)
            {
                if (OldWidth == 0 || h == 0) return pix;
                pix[3] += 0xff;
                int p = 4, mask = (1 << Bits) - 1;
                for (int x = 1; x < OldWidth; x++)
                {
                    pix[p + 0] += pix[p - 4];
                    pix[p + 1] += pix[p - 3];
                    pix[p + 2] += pix[p - 2];
                    pix[p + 3] += pix[p - 1];
                    p += 4;
                }
                int top = 0, tilesPerRow = NTiles(OldWidth, Bits);
                for (int y = 1; y < h; y++)
                {
                    pix[p + 0] += pix[top + 0];
                    pix[p + 1] += pix[top + 1];
                    pix[p + 2] += pix[top + 2];
                    pix[p + 3] += pix[top + 3];
                    p += 4;
                    top += 4;

                    int q = 4 * (y >> Bits) * tilesPerRow;
                    int predictorMode = Pix[q + 1] & 0x0f;
                    q += 4;
                    for (int x = 1; x < OldWidth; x++)
                    {
                        if ((x & mask) == 0)
                        {
                            predictorMode = Pix[q + 1] & 0x0f;
                            q += 4;
                        }
                        for (int k = 0; k < 4; k++)
                        {
                            int l = pix[p - 4 + k], t = pix[top + k], tl = pix[top - 4 + k], tr = pix[top + 4 + k];
                            byte pred;
                            switch (predictorMode)
                            {
                                case 0: pred = (byte)(k == 3 ? 0xff : 0); break;
                                case 1: pred = (byte)l; break;
                                case 2: pred = (byte)t; break;
                                case 3: pred = (byte)tr; break;
                                case 4: pred = (byte)tl; break;
                                case 5: pred = Avg2(Avg2(l, tr), t); break;
                                case 6: pred = Avg2(l, tl); break;
                                case 7: pred = Avg2(l, t); break;
                                case 8: pred = Avg2(tl, t); break;
                                case 9: pred = Avg2(t, tr); break;
                                case 10: pred = Avg2(Avg2(l, tl), Avg2(t, tr)); break;
                                case 11:
                                    pred = Select(pix, p, top) ? (byte)l : (byte)t;
                                    break;
                                case 12: pred = ClampAddSubtractFull(l, t, tl); break;
                                case 13: pred = ClampAddSubtractHalf(Avg2(l, t), tl); break;
                                default: pred = 0; break;
                            }
                            pix[p + k] += pred;
                        }
                        p += 4;
                        top += 4;
                    }
                }
                return pix;
            }

            /// <summary>Predictor 11: true to use L, false to use T (decided on all four channels).</summary>
            private static bool Select(byte[] pix, int p, int top)
            {
                int lsum = 0, tsum = 0;
                for (int k = 0; k < 4; k++)
                {
                    int l = pix[p - 4 + k], c = pix[top - 4 + k], t = pix[top + k];
                    lsum += Math.Abs(c - t);
                    tsum += Math.Abs(c - l);
                }
                return lsum < tsum;
            }

            private byte[] InverseCrossColor(byte[] pix, int h)
            {
                int greenToRed = 0, greenToBlue = 0, redToBlue = 0;
                int p = 0, mask = (1 << Bits) - 1, tilesPerRow = NTiles(OldWidth, Bits);
                for (int y = 0; y < h; y++)
                {
                    int q = 4 * (y >> Bits) * tilesPerRow;
                    for (int x = 0; x < OldWidth; x++)
                    {
                        if ((x & mask) == 0)
                        {
                            redToBlue = (sbyte)Pix[q + 0];
                            greenToBlue = (sbyte)Pix[q + 1];
                            greenToRed = (sbyte)Pix[q + 2];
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
                return pix;
            }

            private static byte[] InverseSubtractGreen(byte[] pix)
            {
                for (int p = 0; p < pix.Length; p += 4)
                {
                    byte green = pix[p + 1];
                    pix[p + 0] += green;
                    pix[p + 2] += green;
                }
                return pix;
            }

            private byte[] InverseColorIndexing(byte[] pix, int h)
            {
                if (Bits == 0)
                {
                    for (int p = 0; p < pix.Length; p += 4)
                    {
                        int i = 4 * pix[p + 1];
                        pix[p + 0] = Pix[i + 0];
                        pix[p + 1] = Pix[i + 1];
                        pix[p + 2] = Pix[i + 2];
                        pix[p + 3] = Pix[i + 3];
                    }
                    return pix;
                }

                uint vMask = 0;
                int xMask = 0, bitsPerPixel = 8 >> Bits;
                switch (Bits)
                {
                    case 1: vMask = 0x0f; xMask = 0x01; break;
                    case 2: vMask = 0x03; xMask = 0x03; break;
                    case 3: vMask = 0x01; xMask = 0x07; break;
                }
                var dst = new byte[4 * OldWidth * h];
                int d = 0, src = 0;
                uint v = 0;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < OldWidth; x++)
                    {
                        if ((x & xMask) == 0)
                        {
                            v = pix[src + 1];
                            src += 4;
                        }
                        int i = (int)(4 * (v & vMask));
                        dst[d + 0] = Pix[i + 0];
                        dst[d + 1] = Pix[i + 1];
                        dst[d + 2] = Pix[i + 2];
                        dst[d + 3] = Pix[i + 3];
                        d += 4;
                        v >>= bitsPerPixel;
                    }
                }
                return dst;
            }
        }

        private Transform DecodeTransform(int w, int h, out int newWidth)
        {
            var t = new Transform { OldWidth = w, Type = (int)Read(2) };
            switch (t.Type)
            {
                case TransformPredictor:
                case TransformCrossColor:
                    t.Bits = (int)Read(3) + 2;
                    t.Pix = DecodePix(NTiles(w, t.Bits), NTiles(h, t.Bits), 0, false);
                    break;
                case TransformSubtractGreen:
                    break;
                case TransformColorIndexing:
                {
                    int nColors = (int)Read(8) + 1;
                    t.Bits = nColors <= 2 ? 3 : nColors <= 4 ? 2 : nColors <= 16 ? 1 : 0;
                    w = NTiles(w, t.Bits);
                    var pix = DecodePix(nColors, 1, 4 * 256, false);
                    for (int p = 4; p < pix.Length; p += 4)
                    {
                        pix[p + 0] += pix[p - 4];
                        pix[p + 1] += pix[p - 3];
                        pix[p + 2] += pix[p - 2];
                        pix[p + 3] += pix[p - 1];
                    }
                    var palette = new byte[4 * 256];
                    Buffer.BlockCopy(pix, 0, palette, 0, Math.Min(pix.Length, palette.Length));
                    t.Pix = palette;
                    break;
                }
            }
            newWidth = w;
            return t;
        }

        // ---- Huffman codes ----

        private sealed class HTree
        {
            private const int LutSize = 7, LutMask = (1 << LutSize) - 1;
            private const int LeafNode = -1;

            private uint[] _symbol;
            private int[] _children;
            private int _count;
            private readonly uint[] _lut = new uint[1 << LutSize];

            private void Insert(uint symbol, uint code, int codeLength)
            {
                if (symbol > 0xffff || codeLength > 0xfe) throw Error("invalid Huffman tree");
                uint baseCode;
                if (codeLength > LutSize)
                {
                    baseCode = (uint)ReverseBits[(code >> (codeLength - LutSize)) & 0xff] >> (8 - LutSize);
                }
                else
                {
                    baseCode = (uint)ReverseBits[code & 0xff] >> (8 - codeLength);
                    for (int i = 0; i < 1 << (LutSize - codeLength); i++)
                        _lut[baseCode | ((uint)i << codeLength)] = (symbol << 8) | (uint)(codeLength + 1);
                }

                int n = 0;
                for (int jump = LutSize; codeLength > 0;)
                {
                    codeLength--;
                    if (n >= _count) throw Error("invalid Huffman tree");
                    switch (_children[n])
                    {
                        case LeafNode:
                            throw Error("invalid Huffman tree");
                        case 0:
                            if (_count + 2 > _children.Length) throw Error("invalid Huffman tree");
                            _children[n] = _count;
                            _count += 2;
                            break;
                    }
                    n = _children[n] + (int)((code >> codeLength) & 1);
                    jump--;
                    if (jump == 0 && _lut[baseCode] == 0) _lut[baseCode] = (uint)n << 8;
                }

                switch (_children[n])
                {
                    case LeafNode:
                        break;
                    case 0:
                        _children[n] = LeafNode;
                        break;
                    default:
                        throw Error("invalid Huffman tree");
                }
                _symbol[n] = symbol;
            }

            private void Alloc(int nSymbols)
            {
                int cap = 2 * nSymbols - 1;
                _symbol = new uint[cap];
                _children = new int[cap];
                _count = 1;
            }

            private static uint[] CodeLengthsToCodes(uint[] codeLengths)
            {
                const int maxAllowedCodeLength = 15;
                uint maxCodeLength = 0;
                foreach (var cl in codeLengths)
                    if (maxCodeLength < cl) maxCodeLength = cl;
                if (codeLengths.Length == 0 || maxCodeLength > maxAllowedCodeLength) throw Error("invalid Huffman tree");

                var histogram = new uint[maxAllowedCodeLength + 1];
                foreach (var cl in codeLengths) histogram[cl]++;
                uint currCode = 0;
                var nextCodes = new uint[maxAllowedCodeLength + 1];
                for (int cl = 1; cl < nextCodes.Length; cl++)
                {
                    currCode = (currCode + histogram[cl - 1]) << 1;
                    nextCodes[cl] = currCode;
                }
                var codes = new uint[codeLengths.Length];
                for (int symbol = 0; symbol < codeLengths.Length; symbol++)
                {
                    uint cl = codeLengths[symbol];
                    if (cl > 0) codes[symbol] = nextCodes[cl]++;
                }
                return codes;
            }

            public void Build(uint[] codeLengths)
            {
                int nSymbols = 0;
                uint lastSymbol = 0;
                for (int symbol = 0; symbol < codeLengths.Length; symbol++)
                {
                    if (codeLengths[symbol] != 0)
                    {
                        nSymbols++;
                        lastSymbol = (uint)symbol;
                    }
                }
                if (nSymbols == 0) throw Error("invalid Huffman tree");
                Alloc(nSymbols);
                if (nSymbols == 1)
                {
                    Insert(lastSymbol, 0, 0);
                    return;
                }
                var codes = CodeLengthsToCodes(codeLengths);
                for (int symbol = 0; symbol < codeLengths.Length; symbol++)
                    if (codeLengths[symbol] > 0)
                        Insert((uint)symbol, codes[symbol], (int)codeLengths[symbol]);
            }

            public void BuildSimple(int nSymbols, uint[] symbols, uint alphabetSize)
            {
                Alloc(nSymbols);
                for (int i = 0; i < nSymbols; i++)
                {
                    if (symbols[i] >= alphabetSize) throw Error("invalid Huffman tree");
                    Insert(symbols[i], (uint)i, nSymbols - 1);
                }
            }

            public uint Next(Vp8LDecoder d)
            {
                uint n = 0;
                bool slow = false;
                if (d.NBits < LutSize)
                {
                    int c = d.ReadByte();
                    if (c < 0) slow = true;
                    else
                    {
                        d.Bits |= (uint)c << d.NBits;
                        d.NBits += 8;
                    }
                }
                if (!slow)
                {
                    n = _lut[d.Bits & LutMask];
                    int b = (int)(n & 0xff);
                    if (b != 0)
                    {
                        b--;
                        d.Bits >>= b;
                        d.NBits -= b;
                        return n >> 8;
                    }
                    n >>= 8;
                    d.Bits >>= LutSize;
                    d.NBits -= LutSize;
                }
                while (_children[n] != LeafNode)
                {
                    if (d.NBits == 0)
                    {
                        int c = d.ReadByte();
                        if (c < 0) throw Error("unexpected end of data");
                        d.Bits = (uint)c;
                        d.NBits = 8;
                    }
                    n = (uint)_children[n] + (d.Bits & 1);
                    d.Bits >>= 1;
                    d.NBits--;
                }
                return _symbol[n];
            }
        }

        private void DecodeCodeLengths(uint[] dst, uint[] codeLengthCodeLengths)
        {
            var h = new HTree();
            h.Build(codeLengthCodeLengths);

            int maxSymbol = dst.Length;
            if (Read(1) != 0)
            {
                int n = 2 + 2 * (int)Read(3);
                maxSymbol = (int)Read(n) + 2;
                if (maxSymbol > dst.Length) throw Error("invalid code lengths");
            }

            uint prevCodeLength = 8;
            for (int symbol = 0; symbol < dst.Length;)
            {
                if (maxSymbol == 0) break;
                maxSymbol--;
                uint codeLength = h.Next(this);
                if (codeLength < 16)
                {
                    dst[symbol++] = codeLength;
                    if (codeLength != 0) prevCodeLength = codeLength;
                    continue;
                }
                int repeat = (int)Read(RepeatBits[codeLength - 16]) + RepeatOffsets[codeLength - 16];
                if (symbol + repeat > dst.Length) throw Error("invalid code lengths");
                uint cl = codeLength == 16 ? prevCodeLength : 0;
                for (; repeat > 0; repeat--) dst[symbol++] = cl;
            }
        }

        private void DecodeHuffmanTree(HTree h, uint alphabetSize)
        {
            if (Read(1) != 0)
            {
                int nSymbols = (int)Read(1) + 1;
                int firstSymbolLengthCode = 7 * (int)Read(1) + 1;
                var symbols = new uint[2];
                symbols[0] = Read(firstSymbolLengthCode);
                if (nSymbols == 2) symbols[1] = Read(8);
                h?.BuildSimple(nSymbols, symbols, alphabetSize);
                return;
            }

            int nCodes = (int)Read(4) + 4;
            if (nCodes > CodeLengthCodeOrder.Length) throw Error("invalid Huffman tree");
            var codeLengthCodeLengths = new uint[CodeLengthCodeOrder.Length];
            for (int i = 0; i < nCodes; i++) codeLengthCodeLengths[CodeLengthCodeOrder[i]] = Read(3);
            var codeLengths = new uint[alphabetSize];
            DecodeCodeLengths(codeLengths, codeLengthCodeLengths);
            h?.Build(codeLengths);
        }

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
                int tileW = NTiles(w, hBits), tileH = NTiles(h, hBits);
                int numTiles = tileW * tileH;
                hPix = DecodePix(tileW, tileH, 0, false);
                for (int p = 0; p < hPix.Length; p += 4)
                {
                    int i = (hPix[p] << 8) | hPix[p + 1];
                    if (maxHGroupIndex < i) maxHGroupIndex = i;
                }
                const int maxHuffImageSize = 2600;
                if (maxHGroupIndex >= maxHuffImageSize) throw Error("too many Huffman trees");
                if (maxHGroupIndex >= 1000 || maxHGroupIndex >= numTiles)
                {
                    mapping = new short[maxHGroupIndex + 1];
                    for (int i = 0; i < mapping.Length; i++) mapping[i] = -1;
                    numHGroups = 0;
                    for (int p = 0; p < hPix.Length; p += 4)
                    {
                        int i = (hPix[p] << 8) | hPix[p + 1];
                        if (mapping[i] == -1) mapping[i] = (short)numHGroups++;
                        hPix[p] = (byte)(mapping[i] >> 8);
                        hPix[p + 1] = (byte)mapping[i];
                    }
                }
                else
                {
                    numHGroups = maxHGroupIndex + 1;
                }
            }

            var groups = new HTree[numHGroups][];
            for (int i = 0; i <= maxHGroupIndex; i++)
            {
                HTree[] hg = null;
                if (mapping == null) hg = groups[i] = new HTree[NHuff];
                else if (mapping[i] != -1) hg = groups[mapping[i]] = new HTree[NHuff];
                for (int j = 0; j < NHuff; j++)
                {
                    uint alphabetSize = AlphabetSizes[j];
                    if (j == 0 && ccBits > 0) alphabetSize += 1u << ccBits;
                    HTree dst = null;
                    if (hg != null) dst = hg[j] = new HTree();
                    DecodeHuffmanTree(dst, alphabetSize);
                }
            }
            return groups;
        }

        private uint Lz77Param(uint symbol)
        {
            if (symbol < 4) return symbol + 1;
            int extraBits = (int)((symbol - 2) >> 1);
            uint offset = (2 + (symbol & 1)) << extraBits;
            return offset + Read(extraBits) + 1;
        }

        private static int DistanceMapping(int w, uint code)
        {
            if ((int)code > DistanceMap.Length) return (int)code - DistanceMap.Length;
            int distCode = DistanceMap[code - 1];
            int yOffset = distCode >> 4;
            int xOffset = 8 - (distCode & 0xf);
            int d = yOffset * w + xOffset;
            return d >= 1 ? d : 1;
        }

        private byte[] DecodePix(int w, int h, int minCap, bool topLevel)
        {
            int ccBits = 0, ccShift = 0;
            uint[] ccEntries = null;
            if (Read(1) != 0)
            {
                ccBits = (int)Read(4);
                if (ccBits < 1 || 11 < ccBits) throw Error("invalid color cache parameters");
                ccShift = 32 - ccBits;
                ccEntries = new uint[1 << ccBits];
            }

            var hGroups = DecodeHuffmanGroups(w, h, topLevel, ccBits, out var hPix, out var hBits);
            int hMask = 0, tilesPerRow = 0;
            if (hBits != 0)
            {
                hMask = (1 << hBits) - 1;
                tilesPerRow = NTiles(w, hBits);
            }

            var pix = new byte[4 * w * h];
            int p = 0, cachedP = 0;
            int x = 0, y = 0;
            var hg = hGroups[0];
            bool lookupHG = hMask != 0;
            while (p < pix.Length)
            {
                if (lookupHG)
                {
                    int i = 4 * (tilesPerRow * (y >> hBits) + (x >> hBits));
                    hg = hGroups[(hPix[i] << 8) | hPix[i + 1]];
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
                    if (x == w)
                    {
                        x = 0;
                        y++;
                    }
                    lookupHG = hMask != 0 && (x & hMask) == 0;
                }
                else if (green < NLiteralCodes + NLengthCodes)
                {
                    uint length = Lz77Param(green - NLiteralCodes);
                    uint distSym = hg[HuffDistance].Next(this);
                    uint distCode = Lz77Param(distSym);
                    int dist = DistanceMapping(w, distCode);
                    long pEnd = p + 4L * length;
                    long q = p - 4L * dist;
                    long qEnd = pEnd - 4L * dist;
                    if (p < 0 || pix.Length < pEnd || q < 0 || pix.Length < qEnd) throw Error("invalid LZ77 parameters");
                    for (int qi = (int)q; p < pEnd; p++, qi++) pix[p] = pix[qi];
                    x += (int)length;
                    while (x >= w)
                    {
                        x -= w;
                        y++;
                    }
                    lookupHG = hMask != 0;
                }
                else
                {
                    if (ccEntries == null) throw Error("invalid color cache index");
                    for (; cachedP < p; cachedP += 4)
                    {
                        uint argb = ((uint)pix[cachedP + 0] << 16) | ((uint)pix[cachedP + 1] << 8) |
                                    pix[cachedP + 2] | ((uint)pix[cachedP + 3] << 24);
                        ccEntries[(argb * ColorCacheMultiplier) >> ccShift] = argb;
                    }
                    green -= NLiteralCodes + NLengthCodes;
                    if (green >= ccEntries.Length) throw Error("invalid color cache index");
                    uint c = ccEntries[green];
                    pix[p + 0] = (byte)(c >> 16);
                    pix[p + 1] = (byte)(c >> 8);
                    pix[p + 2] = (byte)c;
                    pix[p + 3] = (byte)(c >> 24);
                    p += 4;
                    x++;
                    if (x == w)
                    {
                        x = 0;
                        y++;
                    }
                    lookupHG = hMask != 0 && (x & hMask) == 0;
                }
            }
            return pix;
        }
    }
}
