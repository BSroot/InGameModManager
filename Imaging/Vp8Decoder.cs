// VP8 (lossy WebP) key-frame decoder, ported from golang.org/x/image/vp8.
//
// Copyright 2011 The Go Authors. All rights reserved.
// Use of this source code is governed by a BSD-style license; see Imaging/LICENSE-golang-image.txt.

using System;
using static InGameModBrowser.Imaging.WebPTables;

namespace InGameModBrowser.Imaging
{
    /// <summary>Boolean (arithmetic) decoder for one VP8 partition (RFC 6386, chapter 7).</summary>
    internal sealed class Vp8Partition
    {
        private byte[] _buf;
        private int _r, _end;
        private uint _rangeM1, _bits;
        private int _nBits;
        public bool UnexpectedEof;

        public void Init(byte[] buf, int offset, int length)
        {
            _buf = buf;
            _r = offset;
            _end = offset + length;
            _rangeM1 = 254;
            _bits = 0;
            _nBits = 0;
            UnexpectedEof = false;
        }

        public bool ReadBit(int prob)
        {
            if (_nBits < 8)
            {
                if (_r >= _end)
                {
                    UnexpectedEof = true;
                    return false;
                }
                _bits |= (uint)_buf[_r] << (8 - _nBits);
                _r++;
                _nBits += 8;
            }
            uint split = ((_rangeM1 * (uint)prob) >> 8) + 1;
            bool bit = _bits >= (split << 8);
            if (bit)
            {
                _rangeM1 -= split;
                _bits -= split << 8;
            }
            else
            {
                _rangeM1 = split - 1;
            }
            if (_rangeM1 < 127)
            {
                int shift = LutShift[_rangeM1];
                _rangeM1 = LutRangeM1[_rangeM1];
                _bits <<= shift;
                _nBits -= shift;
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

        public int ReadOptionalInt(int prob, int n) => ReadBit(prob) ? ReadInt(prob, n) : 0;
    }

    /// <summary>Decodes one VP8 key frame into Y, Cb and Cr planes (4:2:0, padded to whole macroblocks).</summary>
    internal sealed class Vp8Decoder
    {
        private const int Uniform = 128;
        private const int NSegment = 4;

        // Prediction modes.
        private const int PredDC = 0, PredTM = 1, PredVE = 2, PredHE = 3, PredRD = 4, PredVR = 5,
            PredLD = 6, PredVL = 7, PredHD = 8, PredHU = 9, PredDCTop = 10, PredDCLeft = 11, PredDCTopLeft = 12;

        // Token planes.
        private const int PlaneY1WithY2 = 0, PlaneY2 = 1, PlaneUV = 2, PlaneY1SansY2 = 3;

        // Coefficient layout and the ybr workspace (rows of 32 bytes).
        private const int BCoeffBase = 256, RCoeffBase = 256 + 64, WhtCoeffBase = 256 + 128;
        private const int YbrYX = 8, YbrYY = 1, YbrBX = 8, YbrBY = 18, YbrRX = 24, YbrRY = 18;
        private const int W = 32;

        private static readonly byte[] Bands = { 0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7, 0 };
        private static readonly byte[] Zigzag = { 0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15 };
        private static readonly byte[][] Cat3456 =
        {
            new byte[] { 173, 148, 140, 0 },
            new byte[] { 176, 155, 140, 135, 0 },
            new byte[] { 180, 157, 141, 134, 130, 0 },
            new byte[] { 254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129, 0 },
        };

        private sealed class Mb
        {
            public readonly byte[] Pred = new byte[4];
            public byte NzMask, NzY16;

            public void Clear()
            {
                Pred[0] = Pred[1] = Pred[2] = Pred[3] = 0;
                NzMask = NzY16 = 0;
            }
        }

        private struct FilterParam
        {
            public byte Level, ILevel, HLevel;
            public bool Inner;
        }

        public int Width, Height;
        public byte[] Y, Cb, Cr;
        public int YStride, CStride;

        private byte[] _data;
        private int _pos, _end;

        private bool _keyFrame;
        private int _firstPartitionLen;
        private int _mbw, _mbh;

        // Segment header.
        private bool _useSegment, _updateMap, _relativeDelta;
        private readonly sbyte[] _segQuantizer = new sbyte[NSegment];
        private readonly sbyte[] _segFilterStrength = new sbyte[NSegment];
        private readonly byte[] _segProb = new byte[3];

        // Filter header.
        private bool _filterSimple, _useLFDelta;
        private sbyte _filterLevel;
        private byte _sharpness;
        private readonly sbyte[] _refLFDelta = new sbyte[4];
        private readonly sbyte[] _modeLFDelta = new sbyte[4];

        private readonly Vp8Partition _fp = new Vp8Partition();
        private readonly Vp8Partition[] _op = new Vp8Partition[8];
        private int _nOP;

        // Per segment: y1 DC, y1 AC, y2 DC, y2 AC, uv DC, uv AC.
        private readonly int[] _quant = new int[NSegment * 6];

        private readonly byte[] _tokenProb = new byte[4 * 8 * 3 * 11];
        private bool _useSkipProb;
        private int _skipProb;

        private readonly FilterParam[] _filterParams = new FilterParam[NSegment * 2];
        private FilterParam[] _perMBFilterParams;

        private int _segment;
        private readonly Mb _leftMB = new Mb();
        private Mb[] _upMB;

        private uint _nzDCMask, _nzACMask;
        private bool _usePredY16;
        private int _predY16, _predC8;
        private readonly byte[] _predY4 = new byte[16];

        private readonly short[] _coeff = new short[256 + 128 + 16];
        private readonly byte[] _ybr = new byte[26 * W];

        public Vp8Decoder()
        {
            for (int i = 0; i < _op.Length; i++) _op[i] = new Vp8Partition();
        }

        /// <summary>Decodes the VP8 frame in data[offset, offset+length).</summary>
        public void Decode(byte[] data, int offset, int length)
        {
            _data = data;
            _pos = offset;
            _end = offset + length;

            DecodeFrameHeader();
            EnsureImg();
            ParseOtherHeaders();

            for (int mbx = 0; mbx < _mbw; mbx++) _upMB[mbx].Clear();
            for (int mby = 0; mby < _mbh; mby++)
            {
                _leftMB.Clear();
                for (int mbx = 0; mbx < _mbw; mbx++)
                {
                    bool skip = Reconstruct(mbx, mby);
                    var fs = _filterParams[_segment * 2 + (_usePredY16 ? 0 : 1)];
                    fs.Inner = fs.Inner || !skip;
                    _perMBFilterParams[_mbw * mby + mbx] = fs;
                }
            }
            if (_fp.UnexpectedEof) throw new FormatException("vp8: unexpected end of data");
            for (int i = 0; i < _nOP; i++)
                if (_op[i].UnexpectedEof) throw new FormatException("vp8: unexpected end of data");

            if (_filterLevel != 0)
            {
                if (_filterSimple) SimpleFilter();
                else NormalFilter();
            }
        }

        private void Need(int n)
        {
            if (_end - _pos < n) throw new FormatException("vp8: unexpected end of data");
        }

        private void DecodeFrameHeader()
        {
            Need(3);
            int b0 = _data[_pos], b1 = _data[_pos + 1], b2 = _data[_pos + 2];
            _pos += 3;
            _keyFrame = (b0 & 1) == 0;
            _firstPartitionLen = (b0 >> 5) | (b1 << 3) | (b2 << 11);
            if (!_keyFrame) throw new FormatException("vp8: not a key frame");

            Need(7);
            var d = _data;
            int p = _pos;
            if (d[p] != 0x9d || d[p + 1] != 0x01 || d[p + 2] != 0x2a) throw new FormatException("vp8: invalid format");
            Width = ((d[p + 4] & 0x3f) << 8) | d[p + 3];
            Height = ((d[p + 6] & 0x3f) << 8) | d[p + 5];
            _pos += 7;
            if (Width == 0 || Height == 0) throw new FormatException("vp8: invalid size");
            _mbw = (Width + 0x0f) >> 4;
            _mbh = (Height + 0x0f) >> 4;

            _useSegment = _updateMap = _relativeDelta = false;
            Array.Clear(_segQuantizer, 0, NSegment);
            Array.Clear(_segFilterStrength, 0, NSegment);
            _segProb[0] = _segProb[1] = _segProb[2] = 0xff;
            Buffer.BlockCopy(DefaultTokenProb, 0, _tokenProb, 0, _tokenProb.Length);
            _segment = 0;
        }

        private void EnsureImg()
        {
            YStride = 16 * _mbw;
            CStride = 8 * _mbw;
            Y = new byte[YStride * 16 * _mbh];
            Cb = new byte[CStride * 8 * _mbh];
            Cr = new byte[CStride * 8 * _mbh];
            _perMBFilterParams = new FilterParam[_mbw * _mbh];
            _upMB = new Mb[_mbw];
            for (int i = 0; i < _mbw; i++) _upMB[i] = new Mb();
        }

        private void ParseSegmentHeader()
        {
            _useSegment = _fp.ReadBit(Uniform);
            if (!_useSegment)
            {
                _updateMap = false;
                return;
            }
            _updateMap = _fp.ReadBit(Uniform);
            if (_fp.ReadBit(Uniform))
            {
                _relativeDelta = !_fp.ReadBit(Uniform);
                for (int i = 0; i < NSegment; i++) _segQuantizer[i] = (sbyte)_fp.ReadOptionalInt(Uniform, 7);
                for (int i = 0; i < NSegment; i++) _segFilterStrength[i] = (sbyte)_fp.ReadOptionalInt(Uniform, 6);
            }
            if (!_updateMap) return;
            for (int i = 0; i < 3; i++)
                _segProb[i] = _fp.ReadBit(Uniform) ? (byte)_fp.ReadUint(Uniform, 8) : (byte)0xff;
        }

        private void ParseFilterHeader()
        {
            _filterSimple = _fp.ReadBit(Uniform);
            _filterLevel = (sbyte)_fp.ReadUint(Uniform, 6);
            _sharpness = (byte)_fp.ReadUint(Uniform, 3);
            _useLFDelta = _fp.ReadBit(Uniform);
            if (_useLFDelta && _fp.ReadBit(Uniform))
            {
                for (int i = 0; i < 4; i++) _refLFDelta[i] = (sbyte)_fp.ReadOptionalInt(Uniform, 6);
                for (int i = 0; i < 4; i++) _modeLFDelta[i] = (sbyte)_fp.ReadOptionalInt(Uniform, 6);
            }
            if (_filterLevel == 0) return;
            ComputeFilterParams();
        }

        private void ParseOtherPartitions()
        {
            var partLens = new int[8];
            _nOP = 1 << (int)_fp.ReadUint(Uniform, 2);
            int n = 3 * (_nOP - 1);
            int remaining = _end - _pos;
            partLens[_nOP - 1] = remaining - n;
            if (partLens[_nOP - 1] < 0) throw new FormatException("vp8: unexpected end of data");
            if (n > 0)
            {
                for (int i = 0; i < _nOP - 1; i++)
                {
                    int q = _pos + 3 * i;
                    int pl = _data[q] | (_data[q + 1] << 8) | (_data[q + 2] << 16);
                    if (pl > partLens[_nOP - 1]) throw new FormatException("vp8: unexpected end of data");
                    partLens[i] = pl;
                    partLens[_nOP - 1] -= pl;
                }
                _pos += n;
            }
            if ((1 << 24) <= partLens[_nOP - 1]) throw new FormatException("vp8: too much data to decode");

            int at = _pos;
            for (int i = 0; i < _nOP; i++)
            {
                _op[i].Init(_data, at, partLens[i]);
                at += partLens[i];
            }
            _pos = _end;
        }

        private void ParseOtherHeaders()
        {
            Need(_firstPartitionLen);
            _fp.Init(_data, _pos, _firstPartitionLen);
            _pos += _firstPartitionLen;

            _fp.ReadBit(Uniform); // color space
            _fp.ReadBit(Uniform); // clamping type
            ParseSegmentHeader();
            ParseFilterHeader();
            ParseOtherPartitions();
            ParseQuant();
            _fp.ReadBit(Uniform); // refresh entropy probs (ignored for a single key frame)
            ParseTokenProb();
            _useSkipProb = _fp.ReadBit(Uniform);
            if (_useSkipProb) _skipProb = (int)_fp.ReadUint(Uniform, 8);
            if (_fp.UnexpectedEof) throw new FormatException("vp8: unexpected end of data");
        }

        private static int Clip(int x, int min, int max) => x < min ? min : x > max ? max : x;

        private void ParseQuant()
        {
            int baseQ0 = (int)_fp.ReadUint(Uniform, 7);
            int dqy1DC = _fp.ReadOptionalInt(Uniform, 4);
            const int dqy1AC = 0;
            int dqy2DC = _fp.ReadOptionalInt(Uniform, 4);
            int dqy2AC = _fp.ReadOptionalInt(Uniform, 4);
            int dquvDC = _fp.ReadOptionalInt(Uniform, 4);
            int dquvAC = _fp.ReadOptionalInt(Uniform, 4);
            for (int i = 0; i < NSegment; i++)
            {
                int q = baseQ0;
                if (_useSegment)
                {
                    if (_relativeDelta) q += _segQuantizer[i];
                    else q = _segQuantizer[i];
                }
                int o = i * 6;
                _quant[o + 0] = DequantDC[Clip(q + dqy1DC, 0, 127)];
                _quant[o + 1] = DequantAC[Clip(q + dqy1AC, 0, 127)];
                _quant[o + 2] = (ushort)(DequantDC[Clip(q + dqy2DC, 0, 127)] * 2);
                _quant[o + 3] = (ushort)(DequantAC[Clip(q + dqy2AC, 0, 127)] * 155 / 100);
                if (_quant[o + 3] < 8) _quant[o + 3] = 8;
                // 117 is not a typo: the reference decoder clamps the value at 132 = DequantDC[117].
                _quant[o + 4] = DequantDC[Clip(q + dquvDC, 0, 117)];
                _quant[o + 5] = DequantAC[Clip(q + dquvAC, 0, 127)];
            }
        }

        private void ParseTokenProb()
        {
            for (int i = 0; i < _tokenProb.Length; i++)
                if (_fp.ReadBit(TokenProbUpdateProb[i]))
                    _tokenProb[i] = (byte)_fp.ReadUint(Uniform, 8);
        }

        // ---- Prediction modes (chapter 11) ----

        private void ParsePredModeY16(int mbx)
        {
            int p;
            if (!_fp.ReadBit(156)) p = !_fp.ReadBit(163) ? PredDC : PredVE;
            else if (!_fp.ReadBit(128)) p = PredHE;
            else p = PredTM;
            for (int i = 0; i < 4; i++)
            {
                _upMB[mbx].Pred[i] = (byte)p;
                _leftMB.Pred[i] = (byte)p;
            }
            _predY16 = p;
        }

        private void ParsePredModeC8()
        {
            if (!_fp.ReadBit(142)) _predC8 = PredDC;
            else if (!_fp.ReadBit(114)) _predC8 = PredVE;
            else if (!_fp.ReadBit(183)) _predC8 = PredHE;
            else _predC8 = PredTM;
        }

        private void ParsePredModeY4(int mbx)
        {
            for (int j = 0; j < 4; j++)
            {
                int p = _leftMB.Pred[j];
                for (int i = 0; i < 4; i++)
                {
                    int o = (_upMB[mbx].Pred[i] * 10 + p) * 9;
                    var prob = PredProb;
                    if (!_fp.ReadBit(prob[o + 0])) p = PredDC;
                    else if (!_fp.ReadBit(prob[o + 1])) p = PredTM;
                    else if (!_fp.ReadBit(prob[o + 2])) p = PredVE;
                    else if (!_fp.ReadBit(prob[o + 3]))
                    {
                        if (!_fp.ReadBit(prob[o + 4])) p = PredHE;
                        else if (!_fp.ReadBit(prob[o + 5])) p = PredRD;
                        else p = PredVR;
                    }
                    else if (!_fp.ReadBit(prob[o + 6])) p = PredLD;
                    else if (!_fp.ReadBit(prob[o + 7])) p = PredVL;
                    else if (!_fp.ReadBit(prob[o + 8])) p = PredHD;
                    else p = PredHU;
                    _predY4[j * 4 + i] = (byte)p;
                    _upMB[mbx].Pred[i] = (byte)p;
                }
                _leftMB.Pred[j] = (byte)p;
            }
        }

        // ---- Residuals (chapter 13) ----

        private static int ProbOffset(int plane, int band, int ctx) => ((plane * 8 + band) * 3 + ctx) * 11;

        private static uint Pack(byte[] x, int shift) =>
            (uint)(x[0] | (x[1] << 1) | (x[2] << 2) | (x[3] << 3)) << shift;

        private static void Unpack(uint mask, byte[] dst)
        {
            dst[0] = (byte)(mask & 1);
            dst[1] = (byte)((mask >> 1) & 1);
            dst[2] = (byte)((mask >> 2) & 1);
            dst[3] = (byte)((mask >> 3) & 1);
        }

        private byte ParseResiduals4(Vp8Partition r, int plane, int context, int qdc, int qac, bool skipFirstCoeff, int coeffBase)
        {
            var prob = _tokenProb;
            int n = skipFirstCoeff ? 1 : 0;
            int p = ProbOffset(plane, Bands[n], context);
            if (!r.ReadBit(prob[p + 0])) return 0;
            while (n != 16)
            {
                n++;
                if (!r.ReadBit(prob[p + 1]))
                {
                    p = ProbOffset(plane, Bands[n], 0);
                    continue;
                }
                uint v;
                if (!r.ReadBit(prob[p + 2]))
                {
                    v = 1;
                    p = ProbOffset(plane, Bands[n], 1);
                }
                else
                {
                    if (!r.ReadBit(prob[p + 3]))
                    {
                        if (!r.ReadBit(prob[p + 4])) v = 2;
                        else v = 3 + r.ReadUint(prob[p + 5], 1);
                    }
                    else if (!r.ReadBit(prob[p + 6]))
                    {
                        if (!r.ReadBit(prob[p + 7])) v = 5 + r.ReadUint(159, 1);
                        else v = 7 + 2 * r.ReadUint(165, 1) + r.ReadUint(145, 1);
                    }
                    else
                    {
                        uint b1 = r.ReadUint(prob[p + 8], 1);
                        uint b0 = r.ReadUint(prob[p + 9 + (int)b1], 1);
                        int cat = (int)(2 * b1 + b0);
                        var tab = Cat3456[cat];
                        v = 0;
                        for (int i = 0; tab[i] != 0; i++)
                        {
                            v *= 2;
                            v += r.ReadUint(tab[i], 1);
                        }
                        v += 3 + (8u << cat);
                    }
                    p = ProbOffset(plane, Bands[n], 2);
                }
                int z = Zigzag[n - 1];
                int c = (int)v * (z > 0 ? qac : qdc);
                if (r.ReadBit(Uniform)) c = -c;
                _coeff[coeffBase + z] = (short)c;
                if (n == 16 || !r.ReadBit(prob[p + 0])) return 1;
            }
            return 1;
        }

        private readonly byte[] _lnz = new byte[4], _unz = new byte[4], _nzDC = new byte[4], _nzAC = new byte[4];

        private bool ParseResiduals(int mbx, int mby)
        {
            var partition = _op[mby & (_nOP - 1)];
            int plane = PlaneY1SansY2;
            int qo = _segment * 6;
            if (_usePredY16)
            {
                byte nz = ParseResiduals4(partition, PlaneY2, _leftMB.NzY16 + _upMB[mbx].NzY16,
                    _quant[qo + 2], _quant[qo + 3], false, WhtCoeffBase);
                _leftMB.NzY16 = nz;
                _upMB[mbx].NzY16 = nz;
                InverseWHT16();
                plane = PlaneY1WithY2;
            }

            uint nzDCMask = 0, nzACMask = 0;
            int coeffBase = 0;
            var lnz = _lnz;
            var unz = _unz;
            var nzDC = _nzDC;
            var nzAC = _nzAC;
            Unpack(_leftMB.NzMask & 0x0fu, lnz);
            Unpack(_upMB[mbx].NzMask & 0x0fu, unz);
            for (int y = 0; y < 4; y++)
            {
                byte nz = lnz[y];
                for (int x = 0; x < 4; x++)
                {
                    nz = ParseResiduals4(partition, plane, nz + unz[x], _quant[qo + 0], _quant[qo + 1], _usePredY16, coeffBase);
                    unz[x] = nz;
                    nzAC[x] = nz;
                    nzDC[x] = (byte)(_coeff[coeffBase] != 0 ? 1 : 0);
                    coeffBase += 16;
                }
                lnz[y] = nz;
                nzDCMask |= Pack(nzDC, y * 4);
                nzACMask |= Pack(nzAC, y * 4);
            }
            uint lnzMask = Pack(lnz, 0);
            uint unzMask = Pack(unz, 0);

            Unpack((uint)_leftMB.NzMask >> 4, lnz);
            Unpack((uint)_upMB[mbx].NzMask >> 4, unz);
            for (int c = 0; c < 4; c += 2)
            {
                for (int y = 0; y < 2; y++)
                {
                    byte nz = lnz[y + c];
                    for (int x = 0; x < 2; x++)
                    {
                        nz = ParseResiduals4(partition, PlaneUV, nz + unz[x + c], _quant[qo + 4], _quant[qo + 5], false, coeffBase);
                        unz[x + c] = nz;
                        nzAC[y * 2 + x] = nz;
                        nzDC[y * 2 + x] = (byte)(_coeff[coeffBase] != 0 ? 1 : 0);
                        coeffBase += 16;
                    }
                    lnz[y + c] = nz;
                }
                nzDCMask |= Pack(nzDC, 16 + c * 2);
                nzACMask |= Pack(nzAC, 16 + c * 2);
            }
            lnzMask |= Pack(lnz, 4);
            unzMask |= Pack(unz, 4);

            _leftMB.NzMask = (byte)lnzMask;
            _upMB[mbx].NzMask = (byte)unzMask;
            _nzDCMask = nzDCMask;
            _nzACMask = nzACMask;
            return nzDCMask == 0 && nzACMask == 0;
        }

        // ---- Reconstruction ----

        private void PrepareYBR(int mbx, int mby)
        {
            var ybr = _ybr;
            if (mbx == 0)
            {
                for (int y = 0; y < 17; y++) ybr[y * W + 7] = 0x81;
                for (int y = 17; y < 26; y++)
                {
                    ybr[y * W + 7] = 0x81;
                    ybr[y * W + 23] = 0x81;
                }
            }
            else
            {
                for (int y = 0; y < 17; y++) ybr[y * W + 7] = ybr[y * W + 7 + 16];
                for (int y = 17; y < 26; y++)
                {
                    ybr[y * W + 7] = ybr[y * W + 15];
                    ybr[y * W + 23] = ybr[y * W + 31];
                }
            }
            if (mby == 0)
            {
                for (int x = 7; x < 28; x++) ybr[0 * W + x] = 0x7f;
                for (int x = 7; x < 16; x++) ybr[17 * W + x] = 0x7f;
                for (int x = 23; x < 32; x++) ybr[17 * W + x] = 0x7f;
            }
            else
            {
                int yRow = (16 * mby - 1) * YStride + 16 * mbx;
                int cRow = (8 * mby - 1) * CStride + 8 * mbx;
                for (int i = 0; i < 16; i++) ybr[0 * W + 8 + i] = Y[yRow + i];
                for (int i = 0; i < 8; i++) ybr[17 * W + 8 + i] = Cb[cRow + i];
                for (int i = 0; i < 8; i++) ybr[17 * W + 24 + i] = Cr[cRow + i];
                if (mbx == _mbw - 1)
                {
                    for (int i = 16; i < 20; i++) ybr[0 * W + 8 + i] = Y[yRow + 15];
                }
                else
                {
                    for (int i = 16; i < 20; i++) ybr[0 * W + 8 + i] = Y[yRow + i];
                }
            }
            for (int y = 4; y < 16; y += 4)
            {
                ybr[y * W + 24] = ybr[24];
                ybr[y * W + 25] = ybr[25];
                ybr[y * W + 26] = ybr[26];
                ybr[y * W + 27] = ybr[27];
            }
        }

        private static int CheckTopLeftPred(int mbx, int mby, int p)
        {
            if (p != PredDC) return p;
            if (mbx == 0) return mby == 0 ? PredDCTopLeft : PredDCLeft;
            return mby == 0 ? PredDCTop : PredDC;
        }

        private void ReconstructMacroblock(int mbx, int mby)
        {
            if (_usePredY16)
            {
                int p = CheckTopLeftPred(mbx, mby, _predY16);
                Pred16(p, 1, 8);
                for (int j = 0; j < 4; j++)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        int n = 4 * j + i;
                        int y = 4 * j + 1;
                        int x = 4 * i + 8;
                        uint mask = 1u << n;
                        if ((_nzACMask & mask) != 0) InverseDCT4(y, x, 16 * n);
                        else if ((_nzDCMask & mask) != 0) InverseDCT4DCOnly(y, x, 16 * n);
                    }
                }
            }
            else
            {
                for (int j = 0; j < 4; j++)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        int n = 4 * j + i;
                        int y = 4 * j + 1;
                        int x = 4 * i + 8;
                        Pred4(_predY4[j * 4 + i], y, x);
                        uint mask = 1u << n;
                        if ((_nzACMask & mask) != 0) InverseDCT4(y, x, 16 * n);
                        else if ((_nzDCMask & mask) != 0) InverseDCT4DCOnly(y, x, 16 * n);
                    }
                }
            }
            int pc = CheckTopLeftPred(mbx, mby, _predC8);
            Pred8(pc, YbrBY, YbrBX);
            if ((_nzACMask & 0x0f0000) != 0) InverseDCT8(YbrBY, YbrBX, BCoeffBase);
            else if ((_nzDCMask & 0x0f0000) != 0) InverseDCT8DCOnly(YbrBY, YbrBX, BCoeffBase);
            Pred8(pc, YbrRY, YbrRX);
            if ((_nzACMask & 0xf00000) != 0) InverseDCT8(YbrRY, YbrRX, RCoeffBase);
            else if ((_nzDCMask & 0xf00000) != 0) InverseDCT8DCOnly(YbrRY, YbrRX, RCoeffBase);
        }

        private bool Reconstruct(int mbx, int mby)
        {
            if (_updateMap)
            {
                if (!_fp.ReadBit(_segProb[0])) _segment = (int)_fp.ReadUint(_segProb[1], 1);
                else _segment = (int)_fp.ReadUint(_segProb[2], 1) + 2;
            }
            bool skip = false;
            if (_useSkipProb) skip = _fp.ReadBit(_skipProb);

            Array.Clear(_coeff, 0, _coeff.Length);
            PrepareYBR(mbx, mby);

            _usePredY16 = _fp.ReadBit(145);
            if (_usePredY16) ParsePredModeY16(mbx);
            else ParsePredModeY4(mbx);
            ParsePredModeC8();

            if (!skip)
            {
                skip = ParseResiduals(mbx, mby);
            }
            else
            {
                if (_usePredY16)
                {
                    _leftMB.NzY16 = 0;
                    _upMB[mbx].NzY16 = 0;
                }
                _leftMB.NzMask = 0;
                _upMB[mbx].NzMask = 0;
                _nzDCMask = 0;
                _nzACMask = 0;
            }

            ReconstructMacroblock(mbx, mby);

            for (int y = 0, i = (mby * YStride + mbx) * 16; y < 16; y++, i += YStride)
                Buffer.BlockCopy(_ybr, (YbrYY + y) * W + YbrYX, Y, i, 16);
            for (int y = 0, i = (mby * CStride + mbx) * 8; y < 8; y++, i += CStride)
            {
                Buffer.BlockCopy(_ybr, (YbrBY + y) * W + YbrBX, Cb, i, 8);
                Buffer.BlockCopy(_ybr, (YbrRY + y) * W + YbrRX, Cr, i, 8);
            }
            return skip;
        }

        // ---- Inverse transforms (chapter 14) ----

        private static byte Clip8(int i) => i < 0 ? (byte)0 : i > 255 ? (byte)255 : (byte)i;

        private void InverseDCT4(int y, int x, int coeffBase)
        {
            const int c1 = 85627; // 65536 * cos(pi/8) * sqrt(2)
            const int c2 = 35468; // 65536 * sin(pi/8) * sqrt(2)
            var m = new int[16];
            var co = _coeff;
            for (int i = 0; i < 4; i++)
            {
                int a = co[coeffBase + 0] + co[coeffBase + 8];
                int b = co[coeffBase + 0] - co[coeffBase + 8];
                int c = ((co[coeffBase + 4] * c2) >> 16) - ((co[coeffBase + 12] * c1) >> 16);
                int d = ((co[coeffBase + 4] * c1) >> 16) + ((co[coeffBase + 12] * c2) >> 16);
                m[i * 4 + 0] = a + d;
                m[i * 4 + 1] = b + c;
                m[i * 4 + 2] = b - c;
                m[i * 4 + 3] = a - d;
                coeffBase++;
            }
            var ybr = _ybr;
            for (int j = 0; j < 4; j++)
            {
                int dc = m[0 * 4 + j] + 4;
                int a = dc + m[2 * 4 + j];
                int b = dc - m[2 * 4 + j];
                int c = ((m[1 * 4 + j] * c2) >> 16) - ((m[3 * 4 + j] * c1) >> 16);
                int d = ((m[1 * 4 + j] * c1) >> 16) + ((m[3 * 4 + j] * c2) >> 16);
                int o = (y + j) * W + x;
                ybr[o + 0] = Clip8(ybr[o + 0] + ((a + d) >> 3));
                ybr[o + 1] = Clip8(ybr[o + 1] + ((b + c) >> 3));
                ybr[o + 2] = Clip8(ybr[o + 2] + ((b - c) >> 3));
                ybr[o + 3] = Clip8(ybr[o + 3] + ((a - d) >> 3));
            }
        }

        private void InverseDCT4DCOnly(int y, int x, int coeffBase)
        {
            int dc = (_coeff[coeffBase] + 4) >> 3;
            for (int j = 0; j < 4; j++)
            for (int i = 0; i < 4; i++)
            {
                int o = (y + j) * W + x + i;
                _ybr[o] = Clip8(_ybr[o] + dc);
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
            var co = _coeff;
            for (int i = 0; i < 4; i++)
            {
                int a0 = co[384 + 0 + i] + co[384 + 12 + i];
                int a1 = co[384 + 4 + i] + co[384 + 8 + i];
                int a2 = co[384 + 4 + i] - co[384 + 8 + i];
                int a3 = co[384 + 0 + i] - co[384 + 12 + i];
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
                co[outp + 0] = (short)((a0 + a1) >> 3);
                co[outp + 16] = (short)((a3 + a2) >> 3);
                co[outp + 32] = (short)((a0 - a1) >> 3);
                co[outp + 48] = (short)((a3 - a2) >> 3);
                outp += 64;
            }
        }

        // ---- Intra predictors ----

        private byte At(int y, int x) => _ybr[y * W + x];
        private void Set(int y, int x, int v) => _ybr[y * W + x] = (byte)v;

        private void Fill(int y, int x, int size, int v)
        {
            for (int j = 0; j < size; j++)
            for (int i = 0; i < size; i++)
                _ybr[(y + j) * W + x + i] = (byte)v;
        }

        private void PredTrueMotion(int y, int x, int size)
        {
            int delta0 = -At(y - 1, x - 1);
            for (int j = 0; j < size; j++)
            {
                int delta1 = delta0 + At(y + j, x - 1);
                for (int i = 0; i < size; i++)
                    Set(y + j, x + i, Clip(delta1 + At(y - 1, x + i), 0, 255));
            }
        }

        private void PredVertical(int y, int x, int size)
        {
            for (int j = 0; j < size; j++)
            for (int i = 0; i < size; i++)
                Set(y + j, x + i, At(y - 1, x + i));
        }

        private void PredHorizontal(int y, int x, int size)
        {
            for (int j = 0; j < size; j++)
            for (int i = 0; i < size; i++)
                Set(y + j, x + i, At(y + j, x - 1));
        }

        private int SumTop(int y, int x, int size)
        {
            int s = 0;
            for (int i = 0; i < size; i++) s += At(y - 1, x + i);
            return s;
        }

        private int SumLeft(int y, int x, int size)
        {
            int s = 0;
            for (int j = 0; j < size; j++) s += At(y + j, x - 1);
            return s;
        }

        private void Pred16(int mode, int y, int x)
        {
            switch (mode)
            {
                case PredDC: Fill(y, x, 16, (16 + SumTop(y, x, 16) + SumLeft(y, x, 16)) / 32); break;
                case PredTM: PredTrueMotion(y, x, 16); break;
                case PredVE: PredVertical(y, x, 16); break;
                case PredHE: PredHorizontal(y, x, 16); break;
                case PredDCTop: Fill(y, x, 16, (8 + SumLeft(y, x, 16)) / 16); break;
                case PredDCLeft: Fill(y, x, 16, (8 + SumTop(y, x, 16)) / 16); break;
                case PredDCTopLeft: Fill(y, x, 16, 0x80); break;
                default: throw new FormatException("vp8: invalid 16x16 prediction mode");
            }
        }

        private void Pred8(int mode, int y, int x)
        {
            switch (mode)
            {
                case PredDC: Fill(y, x, 8, (8 + SumTop(y, x, 8) + SumLeft(y, x, 8)) / 16); break;
                case PredTM: PredTrueMotion(y, x, 8); break;
                case PredVE: PredVertical(y, x, 8); break;
                case PredHE: PredHorizontal(y, x, 8); break;
                case PredDCTop: Fill(y, x, 8, (4 + SumLeft(y, x, 8)) / 8); break;
                case PredDCLeft: Fill(y, x, 8, (4 + SumTop(y, x, 8)) / 8); break;
                case PredDCTopLeft: Fill(y, x, 8, 0x80); break;
                default: throw new FormatException("vp8: invalid 8x8 prediction mode");
            }
        }

        private static int Avg3(int a, int b, int c) => (a + 2 * b + c + 2) / 4;
        private static int Avg2(int a, int b) => (a + b + 1) / 2;

        private void Pred4(int mode, int y, int x)
        {
            switch (mode)
            {
                case PredDC:
                    Fill(y, x, 4, (4 + SumTop(y, x, 4) + SumLeft(y, x, 4)) / 8);
                    return;
                case PredTM:
                    PredTrueMotion(y, x, 4);
                    return;
                case PredVE:
                {
                    int a = At(y - 1, x - 1), b = At(y - 1, x), c = At(y - 1, x + 1), d = At(y - 1, x + 2),
                        e = At(y - 1, x + 3), f = At(y - 1, x + 4);
                    int abc = Avg3(a, b, c), bcd = Avg3(b, c, d), cde = Avg3(c, d, e), def = Avg3(d, e, f);
                    for (int j = 0; j < 4; j++)
                    {
                        Set(y + j, x + 0, abc);
                        Set(y + j, x + 1, bcd);
                        Set(y + j, x + 2, cde);
                        Set(y + j, x + 3, def);
                    }
                    return;
                }
                case PredHE:
                {
                    int s = At(y + 3, x - 1), r = At(y + 2, x - 1), q = At(y + 1, x - 1), p = At(y, x - 1),
                        a = At(y - 1, x - 1);
                    int ssr = Avg3(s, s, r), srq = Avg3(s, r, q), rqp = Avg3(r, q, p), apq = Avg3(a, p, q);
                    for (int i = 0; i < 4; i++)
                    {
                        Set(y + 0, x + i, apq);
                        Set(y + 1, x + i, rqp);
                        Set(y + 2, x + i, srq);
                        Set(y + 3, x + i, ssr);
                    }
                    return;
                }
                case PredRD:
                {
                    int s = At(y + 3, x - 1), r = At(y + 2, x - 1), q = At(y + 1, x - 1), p = At(y, x - 1),
                        a = At(y - 1, x - 1), b = At(y - 1, x), c = At(y - 1, x + 1), d = At(y - 1, x + 2),
                        e = At(y - 1, x + 3);
                    int srq = Avg3(s, r, q), rqp = Avg3(r, q, p), qpa = Avg3(q, p, a), pab = Avg3(p, a, b),
                        abc = Avg3(a, b, c), bcd = Avg3(b, c, d), cde = Avg3(c, d, e);
                    Row(y + 0, x, pab, abc, bcd, cde);
                    Row(y + 1, x, qpa, pab, abc, bcd);
                    Row(y + 2, x, rqp, qpa, pab, abc);
                    Row(y + 3, x, srq, rqp, qpa, pab);
                    return;
                }
                case PredVR:
                {
                    int r = At(y + 2, x - 1), q = At(y + 1, x - 1), p = At(y, x - 1),
                        a = At(y - 1, x - 1), b = At(y - 1, x), c = At(y - 1, x + 1), d = At(y - 1, x + 2),
                        e = At(y - 1, x + 3);
                    int ab = Avg2(a, b), bc = Avg2(b, c), cd = Avg2(c, d), de = Avg2(d, e);
                    int rqp = Avg3(r, q, p), qpa = Avg3(q, p, a), pab = Avg3(p, a, b),
                        abc = Avg3(a, b, c), bcd = Avg3(b, c, d), cde = Avg3(c, d, e);
                    Row(y + 0, x, ab, bc, cd, de);
                    Row(y + 1, x, pab, abc, bcd, cde);
                    Row(y + 2, x, qpa, ab, bc, cd);
                    Row(y + 3, x, rqp, pab, abc, bcd);
                    return;
                }
                case PredLD:
                {
                    int a = At(y - 1, x), b = At(y - 1, x + 1), c = At(y - 1, x + 2), d = At(y - 1, x + 3),
                        e = At(y - 1, x + 4), f = At(y - 1, x + 5), g = At(y - 1, x + 6), h = At(y - 1, x + 7);
                    int abc = Avg3(a, b, c), bcd = Avg3(b, c, d), cde = Avg3(c, d, e), def = Avg3(d, e, f),
                        efg = Avg3(e, f, g), fgh = Avg3(f, g, h), ghh = Avg3(g, h, h);
                    Row(y + 0, x, abc, bcd, cde, def);
                    Row(y + 1, x, bcd, cde, def, efg);
                    Row(y + 2, x, cde, def, efg, fgh);
                    Row(y + 3, x, def, efg, fgh, ghh);
                    return;
                }
                case PredVL:
                {
                    int a = At(y - 1, x), b = At(y - 1, x + 1), c = At(y - 1, x + 2), d = At(y - 1, x + 3),
                        e = At(y - 1, x + 4), f = At(y - 1, x + 5), g = At(y - 1, x + 6), h = At(y - 1, x + 7);
                    int ab = Avg2(a, b), bc = Avg2(b, c), cd = Avg2(c, d), de = Avg2(d, e);
                    int abc = Avg3(a, b, c), bcd = Avg3(b, c, d), cde = Avg3(c, d, e), def = Avg3(d, e, f),
                        efg = Avg3(e, f, g), fgh = Avg3(f, g, h);
                    Row(y + 0, x, ab, bc, cd, de);
                    Row(y + 1, x, abc, bcd, cde, def);
                    Row(y + 2, x, bc, cd, de, efg);
                    Row(y + 3, x, bcd, cde, def, fgh);
                    return;
                }
                case PredHD:
                {
                    int s = At(y + 3, x - 1), r = At(y + 2, x - 1), q = At(y + 1, x - 1), p = At(y, x - 1),
                        a = At(y - 1, x - 1), b = At(y - 1, x), c = At(y - 1, x + 1), d = At(y - 1, x + 2);
                    int sr = Avg2(s, r), rq = Avg2(r, q), qp = Avg2(q, p), pa = Avg2(p, a);
                    int srq = Avg3(s, r, q), rqp = Avg3(r, q, p), qpa = Avg3(q, p, a), pab = Avg3(p, a, b),
                        abc = Avg3(a, b, c), bcd = Avg3(b, c, d);
                    Row(y + 0, x, pa, pab, abc, bcd);
                    Row(y + 1, x, qp, qpa, pa, pab);
                    Row(y + 2, x, rq, rqp, qp, qpa);
                    Row(y + 3, x, sr, srq, rq, rqp);
                    return;
                }
                case PredHU:
                {
                    int s = At(y + 3, x - 1), r = At(y + 2, x - 1), q = At(y + 1, x - 1), p = At(y, x - 1);
                    int pq = Avg2(p, q), qr = Avg2(q, r), rs = Avg2(r, s);
                    int pqr = Avg3(p, q, r), qrs = Avg3(q, r, s), rss = Avg3(r, s, s), sss = s;
                    Row(y + 0, x, pq, pqr, qr, qrs);
                    Row(y + 1, x, qr, qrs, rs, rss);
                    Row(y + 2, x, rs, rss, sss, sss);
                    Row(y + 3, x, sss, sss, sss, sss);
                    return;
                }
                default:
                    throw new FormatException("vp8: invalid 4x4 prediction mode");
            }
        }

        private void Row(int y, int x, int v0, int v1, int v2, int v3)
        {
            int o = y * W + x;
            _ybr[o] = (byte)v0;
            _ybr[o + 1] = (byte)v1;
            _ybr[o + 2] = (byte)v2;
            _ybr[o + 3] = (byte)v3;
        }

        // ---- Loop filter (chapter 15) ----

        private void ComputeFilterParams()
        {
            for (int i = 0; i < NSegment; i++)
            {
                sbyte baseLevel = _filterLevel;
                if (_useSegment)
                {
                    baseLevel = _segFilterStrength[i];
                    if (_relativeDelta) baseLevel = (sbyte)(baseLevel + _filterLevel);
                }
                for (int j = 0; j < 2; j++)
                {
                    var p = new FilterParam { Inner = j != 0 };
                    sbyte level = baseLevel;
                    if (_useLFDelta)
                    {
                        level = (sbyte)(level + _refLFDelta[0]);
                        if (j != 0) level = (sbyte)(level + _modeLFDelta[0]);
                    }
                    if (level <= 0)
                    {
                        p.Level = 0;
                        _filterParams[i * 2 + j] = p;
                        continue;
                    }
                    if (level > 63) level = 63;
                    int ilevel = level;
                    if (_sharpness > 0)
                    {
                        ilevel >>= _sharpness > 4 ? 2 : 1;
                        int lim = 9 - _sharpness;
                        if (ilevel > lim) ilevel = lim;
                    }
                    if (ilevel < 1) ilevel = 1;
                    p.ILevel = (byte)ilevel;
                    p.Level = (byte)(2 * level + ilevel);
                    p.HLevel = (byte)(level < 15 ? 0 : level < 40 ? 1 : 2); // key frame thresholds
                    _filterParams[i * 2 + j] = p;
                }
            }
        }

        private static int Abs(int x) => x < 0 ? -x : x;
        private static int Clamp15(int x) => x < -16 ? -16 : x > 15 ? 15 : x;
        private static int Clamp127(int x) => x < -128 ? -128 : x > 127 ? 127 : x;
        private static byte Clamp255(int x) => x < 0 ? (byte)0 : x > 255 ? (byte)255 : (byte)x;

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
                    Abs(q1 - q0) > ilevel || Abs(q2 - q1) > ilevel || Abs(q3 - q2) > ilevel)
                    continue;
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
            for (int mby = 0; mby < _mbh; mby++)
            for (int mbx = 0; mbx < _mbw; mbx++)
            {
                var f = _perMBFilterParams[_mbw * mby + mbx];
                if (f.Level == 0) continue;
                int l = f.Level;
                int yIndex = (mby * YStride + mbx) * 16;
                if (mbx > 0) Filter2(Y, l + 4, yIndex, YStride, 1);
                if (f.Inner)
                {
                    Filter2(Y, l, yIndex + 0x4, YStride, 1);
                    Filter2(Y, l, yIndex + 0x8, YStride, 1);
                    Filter2(Y, l, yIndex + 0xc, YStride, 1);
                }
                if (mby > 0) Filter2(Y, l + 4, yIndex, 1, YStride);
                if (f.Inner)
                {
                    Filter2(Y, l, yIndex + YStride * 0x4, 1, YStride);
                    Filter2(Y, l, yIndex + YStride * 0x8, 1, YStride);
                    Filter2(Y, l, yIndex + YStride * 0xc, 1, YStride);
                }
            }
        }

        private void NormalFilter()
        {
            for (int mby = 0; mby < _mbh; mby++)
            for (int mbx = 0; mbx < _mbw; mbx++)
            {
                var f = _perMBFilterParams[_mbw * mby + mbx];
                if (f.Level == 0) continue;
                int l = f.Level, il = f.ILevel, hl = f.HLevel;
                int yIndex = (mby * YStride + mbx) * 16;
                int cIndex = (mby * CStride + mbx) * 8;
                if (mbx > 0)
                {
                    Filter246(Y, 16, l + 4, il, hl, yIndex, YStride, 1, false);
                    Filter246(Cb, 8, l + 4, il, hl, cIndex, CStride, 1, false);
                    Filter246(Cr, 8, l + 4, il, hl, cIndex, CStride, 1, false);
                }
                if (f.Inner)
                {
                    Filter246(Y, 16, l, il, hl, yIndex + 0x4, YStride, 1, true);
                    Filter246(Y, 16, l, il, hl, yIndex + 0x8, YStride, 1, true);
                    Filter246(Y, 16, l, il, hl, yIndex + 0xc, YStride, 1, true);
                    Filter246(Cb, 8, l, il, hl, cIndex + 0x4, CStride, 1, true);
                    Filter246(Cr, 8, l, il, hl, cIndex + 0x4, CStride, 1, true);
                }
                if (mby > 0)
                {
                    Filter246(Y, 16, l + 4, il, hl, yIndex, 1, YStride, false);
                    Filter246(Cb, 8, l + 4, il, hl, cIndex, 1, CStride, false);
                    Filter246(Cr, 8, l + 4, il, hl, cIndex, 1, CStride, false);
                }
                if (f.Inner)
                {
                    Filter246(Y, 16, l, il, hl, yIndex + YStride * 0x4, 1, YStride, true);
                    Filter246(Y, 16, l, il, hl, yIndex + YStride * 0x8, 1, YStride, true);
                    Filter246(Y, 16, l, il, hl, yIndex + YStride * 0xc, 1, YStride, true);
                    Filter246(Cb, 8, l, il, hl, cIndex + CStride * 0x4, 1, CStride, true);
                    Filter246(Cr, 8, l, il, hl, cIndex + CStride * 0x4, 1, CStride, true);
                }
            }
        }
    }
}
