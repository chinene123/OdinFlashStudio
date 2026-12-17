using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace OdinFlashStudio.Core
{
    public static class TarInspector
    {
        private static readonly byte[] Lz4FrameMagic = { 0x04, 0x22, 0x4D, 0x18 };

        public static List<TarPartitionEntry> InspectTarFile(string tarPath)
        {
            var entries = new List<TarPartitionEntry>();
            if (string.IsNullOrWhiteSpace(tarPath) || !File.Exists(tarPath))
                return entries;

            using var fs = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] header = new byte[512];
            byte[] lz4Peek = new byte[15];
            int idx = 1;

            while (fs.Position + 512 <= fs.Length)
            {
                int read = ReadExact(fs, header, 512);
                if (read < 512)
                    break;

                // Two consecutive zero blocks mark EOF in TAR (before optional .tar.md5 trailer)
                if (IsAllZero(header))
                    break;

                string name = ReadNullTerminatedAscii(header, 0, 100);
                string prefix = ReadNullTerminatedAscii(header, 345, 155);
                if (!string.IsNullOrEmpty(prefix))
                    name = prefix + "/" + name;

                byte typeFlag = header[156];
                long size = ParseTarOctalOrBinarySize(header, 124, 12);
                if (size < 0 || fs.Position + size > fs.Length)
                    break;

                long dataStart = fs.Position;

                if ((typeFlag == 0 || typeFlag == (byte)'0') && !string.IsNullOrWhiteSpace(name))
                {
                    string baseName = Path.GetFileName(name);
                    bool isLz4 = baseName.EndsWith(".lz4", StringComparison.OrdinalIgnoreCase);
                    long? rawSize = null;

                    if (isLz4 && size >= 15)
                    {
                        int peeked = ReadExact(fs, lz4Peek, 15);
                        if (peeked == 15 &&
                            lz4Peek[0] == Lz4FrameMagic[0] &&
                            lz4Peek[1] == Lz4FrameMagic[1] &&
                            lz4Peek[2] == Lz4FrameMagic[2] &&
                            lz4Peek[3] == Lz4FrameMagic[3])
                        {
                            byte flg = lz4Peek[4];
                            // Bit 3 (0x08) in LZ4 Frame FLG descriptor indicates 8-byte Content Size at offset 6..13
                            if ((flg & 0x08) != 0)
                            {
                                ulong contentSz = BitConverter.ToUInt64(lz4Peek, 6);
                                if (contentSz > 0 && contentSz < 200UL * 1024 * 1024 * 1024)
                                    rawSize = (long)contentSz;
                            }
                        }
                    }

                    string partName = StripExtensions(baseName);
                    entries.Add(new TarPartitionEntry
                    {
                        Index = idx++,
                        FileName = baseName,
                        PartitionName = partName,
                        SlotHint = GuessSlot(partName),
                        CompressedSize = size,
                        UncompressedSize = rawSize,
                        IsLz4 = isLz4
                    });
                }

                long alignedAdvance = ((size + 511) / 512) * 512;
                long nextPos = dataStart + alignedAdvance;
                if (nextPos > fs.Length)
                    break;
                fs.Seek(nextPos, SeekOrigin.Begin);
            }

            return entries;
        }

        private static int ReadExact(Stream s, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buffer, total, count - total);
                if (n <= 0)
                    break;
                total += n;
            }
            return total;
        }

        private static bool IsAllZero(byte[] buf)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                if (buf[i] != 0)
                    return false;
            }
            return true;
        }

        private static string ReadNullTerminatedAscii(byte[] buf, int offset, int maxLen)
        {
            int len = 0;
            while (len < maxLen && buf[offset + len] != 0)
                len++;
            return Encoding.UTF8.GetString(buf, offset, len).Trim();
        }

        private static long ParseTarOctalOrBinarySize(byte[] buf, int offset, int len)
        {
            // GNU base-256 extension
            if ((buf[offset] & 0x80) != 0)
            {
                long val = 0;
                for (int i = 0; i < len; i++)
                {
                    byte b = buf[offset + i];
                    if (i == 0) b &= 0x7F;
                    val = (val << 8) | b;
                }
                return val;
            }

            string oct = ReadNullTerminatedAscii(buf, offset, len).Trim(' ', '\0');
            if (string.IsNullOrEmpty(oct))
                return 0;

            try
            {
                return Convert.ToInt64(oct, 8);
            }
            catch
            {
                return long.TryParse(oct, NumberStyles.Integer, CultureInfo.InvariantCulture, out long dec) ? dec : 0;
            }
        }

        private static string StripExtensions(string fileName)
        {
            string s = fileName;
            if (s.EndsWith(".lz4", StringComparison.OrdinalIgnoreCase))
                s = s[..^4];
            if (s.EndsWith(".img", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                s = s[..^4];
            return s;
        }

        private static string GuessSlot(string partName)
        {
            string p = partName.ToLowerInvariant();
            if (p is "sboot" or "cm" or "param" or "up_param" or "keystorage" or "uh" or "tzsw" or "ldfw" or "abl" or "xbl")
                return "BL";
            if (p is "modem" or "modem_debug" or "cpefs" or "Persist")
                return "CP";
            if (p is "csc" or "optics" or "prism" or "omr" or "pit")
                return "CSC";
            return "AP";
        }
    }
}
