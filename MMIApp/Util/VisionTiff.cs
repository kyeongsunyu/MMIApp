using System;
using System.IO;

namespace MMI
{
    // A scan or SNAP as the camera sent it: the 9..16 bit values, before they
    // are shifted down to 8 bit for the screen. Pixels may be longer than
    // Width * Height; the lines are packed.
    sealed class VisionRaw
    {
        public ushort[] Pixels;
        public int Width, Height;
        public int Bits;

        // The top nLines off, as the scan's lead-in is cut from the image.
        public void CutTop(int nLines)
        {
            if (nLines <= 0 || nLines >= Height) return;
            Array.Copy(Pixels, (long)nLines * Width, Pixels, 0, (long)(Height - nLines) * Width);
            Height -= nLines;
        }

        // The 8 bit grey the screen shows, as VisionGrabber makes it.
        public byte[] ToGrey()
        {
            int n = Width * Height;
            int nShift = Math.Max(0, Bits - 8);
            byte[] d = new byte[n];
            for (int i = 0; i < n; i++)
            {
                int v = Pixels[i] >> nShift;
                d[i] = v > 255 ? (byte)255 : (byte)v;
            }
            return d;
        }
    }

    // Grey TIFF, uncompressed: 8 bit, or 16 bit words holding the camera's own
    // values. A 12 bit image is written as 0..4095, not stretched to 65535, so
    // the numbers in the file are the numbers the camera gave; MaxSampleValue
    // says how far they go. Written here because GDI+ cannot save 16 bit grey
    // and turns it into 8 bit on loading.
    static class VisionTiff
    {
        private const int RowsPerStrip = 64;

        public static void Save16(string path, VisionRaw raw)
        {
            Save(path, raw.Width, raw.Height, 2, (1 << raw.Bits) - 1,
                 (y, n, buf) => Buffer.BlockCopy(raw.Pixels, y * raw.Width * 2, buf, 0, n * raw.Width * 2));
        }

        public static void Save8(string path, byte[] px, int w, int h)
        {
            Save(path, w, h, 1, 255, (y, n, buf) => Buffer.BlockCopy(px, y * w, buf, 0, n * w));
        }

        private static void Save(string path, int w, int h, int nBytes, int nMax, Action<int, int, byte[]> copyRows)
        {
            int nStrips = (h + RowsPerStrip - 1) / RowsPerStrip;
            long nRow = (long)w * nBytes;

            // header 8, 13 tags, the two resolutions, the strip tables, pixels
            const int Tags = 13;
            uint nAfterIfd = 8 + 2 + Tags * 12 + 4;
            uint nRes = nAfterIfd;
            uint nOffsets = nRes + 16;
            uint nCounts = nOffsets + (uint)nStrips * 4;
            uint nData = nCounts + (uint)nStrips * 4;
            if (nData + nRow * h > uint.MaxValue) throw new IOException("The image is too large for a TIFF file (4 GB).");

            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                using (BinaryWriter bw = new BinaryWriter(fs))
                {
                    bw.Write((byte)'I'); bw.Write((byte)'I'); bw.Write((ushort)42); bw.Write((uint)8);
                    bw.Write((ushort)Tags);
                    Tag(bw, 256, 4, 1, (uint)w);
                    Tag(bw, 257, 4, 1, (uint)h);
                    Tag(bw, 258, 3, 1, (uint)(nBytes * 8));     // BitsPerSample
                    Tag(bw, 259, 3, 1, 1);                      // no compression
                    Tag(bw, 262, 3, 1, 1);                      // 0 is black
                    Tag(bw, 273, 4, (uint)nStrips, nStrips == 1 ? nData : nOffsets);
                    Tag(bw, 277, 3, 1, 1);                      // SamplesPerPixel
                    Tag(bw, 278, 4, 1, RowsPerStrip);
                    Tag(bw, 279, 4, (uint)nStrips, nStrips == 1 ? (uint)(nRow * h) : nCounts);
                    Tag(bw, 281, 3, 1, (uint)nMax);             // MaxSampleValue
                    Tag(bw, 282, 5, 1, nRes);
                    Tag(bw, 283, 5, 1, nRes + 8);
                    Tag(bw, 296, 3, 1, 1);                      // resolution without a unit
                    bw.Write((uint)0);
                    bw.Write((uint)1); bw.Write((uint)1);
                    bw.Write((uint)1); bw.Write((uint)1);
                    for (int i = 0; i < nStrips; i++) bw.Write((uint)(nData + i * nRow * RowsPerStrip));
                    for (int i = 0; i < nStrips; i++) bw.Write((uint)(nRow * Math.Min(RowsPerStrip, h - i * RowsPerStrip)));

                    byte[] buf = new byte[nRow * RowsPerStrip];
                    for (int y = 0; y < h; y += RowsPerStrip)
                    {
                        int n = Math.Min(RowsPerStrip, h - y);
                        copyRows(y, n, buf);
                        bw.Write(buf, 0, (int)(nRow * n));
                    }
                }
            }
            catch (Exception)
            {
                // half a file (disk full) must not pass for an image
                try { if (File.Exists(path) && new FileInfo(path).Length < nData + nRow * h) File.Delete(path); } catch (Exception) { }
                throw;
            }
        }

        private static void Tag(BinaryWriter bw, int nTag, int nType, uint nCount, uint nValue)
        {
            bw.Write((ushort)nTag);
            bw.Write((ushort)nType);
            bw.Write(nCount);
            bw.Write(nValue);       // little endian: a SHORT sits in the first two bytes
        }

        // A 16 bit grey, uncompressed, little endian TIFF with its values; null
        // for any other file, which GDI+ then opens.
        public static VisionRaw Load16(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16))
            using (BinaryReader br = new BinaryReader(fs))
            {
                if (fs.Length < 8 || br.ReadUInt16() != 0x4949 || br.ReadUInt16() != 42) return null;
                fs.Position = br.ReadUInt32();

                long w = 0, h = 0, nBits = 1, nCompression = 1, nPhoto = -1, nSamples = 1, nMax = 0, nFormat = 1;
                long nPosOffsets = -1, nPosCounts = -1;
                int nTypeOffsets = 0, nTypeCounts = 0, nStrips = 0;
                int nTags = br.ReadUInt16();
                for (int i = 0; i < nTags; i++)
                {
                    int nTag = br.ReadUInt16(), nType = br.ReadUInt16();
                    uint nCount = br.ReadUInt32();
                    long nPos = fs.Position;
                    uint nValue = br.ReadUInt32();
                    if (nType == 3 && nCount == 1) nValue &= 0xFFFF;
                    switch (nTag)
                    {
                        case 256: w = nValue; break;
                        case 257: h = nValue; break;
                        case 258: nBits = nValue; break;
                        case 259: nCompression = nValue; break;
                        case 262: nPhoto = nValue; break;
                        case 277: nSamples = nValue; break;
                        case 281: nMax = nValue; break;
                        case 339: nFormat = nValue; break;
                        case 273:
                            nStrips = (int)nCount; nTypeOffsets = nType;
                            nPosOffsets = nCount * (nType == 3 ? 2 : 4) <= 4 ? nPos : nValue;
                            break;
                        case 279:
                            nTypeCounts = nType;
                            nPosCounts = nCount * (nType == 3 ? 2 : 4) <= 4 ? nPos : nValue;
                            break;
                    }
                }
                if (nBits != 16 || nSamples != 1 || nCompression != 1 || nPhoto != 1 || nFormat != 1) return null;
                if (w <= 0 || h <= 0 || w * h > int.MaxValue / 2 || nPosOffsets < 0 || nPosCounts < 0) return null;

                long[] offsets = Table(br, nPosOffsets, nTypeOffsets, nStrips);
                long[] counts = Table(br, nPosCounts, nTypeCounts, nStrips);

                VisionRaw raw = new VisionRaw { Pixels = new ushort[w * h], Width = (int)w, Height = (int)h };
                long nAt = 0, nTotal = w * h * 2;
                byte[] buf = new byte[1 << 20];
                for (int i = 0; i < nStrips && nAt < nTotal; i++)
                {
                    fs.Position = offsets[i];
                    long nLeft = Math.Min(counts[i], nTotal - nAt);
                    while (nLeft > 0)
                    {
                        int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, nLeft));
                        if (n <= 0) throw new EndOfStreamException("The TIFF file is cut short.");
                        Buffer.BlockCopy(buf, 0, raw.Pixels, (int)nAt, n);
                        nAt += n;
                        nLeft -= n;
                    }
                }
                if (nAt < nTotal) throw new EndOfStreamException("The TIFF file is cut short.");

                // The depth from MaxSampleValue; without it, or when a value
                // goes past it, the smallest camera depth that holds them all.
                int nTop = 0;
                foreach (ushort v in raw.Pixels) if (v > nTop) nTop = v;
                raw.Bits = 16;
                foreach (int b in new[] { 8, 10, 12, 14 })
                {
                    if ((1 << b) - 1 >= Math.Max(nTop, nMax)) { raw.Bits = b; break; }
                }
                return raw;
            }
        }

        private static long[] Table(BinaryReader br, long nPos, int nType, int nCount)
        {
            br.BaseStream.Position = nPos;
            long[] t = new long[nCount];
            for (int i = 0; i < nCount; i++) t[i] = nType == 3 ? br.ReadUInt16() : br.ReadUInt32();
            return t;
        }
    }
}
