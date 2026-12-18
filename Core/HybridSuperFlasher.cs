using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using K4os.Compression.LZ4.Streams;

namespace OdinFlashStudio.Core
{
    public sealed class SuperExtentSlice
    {
        public int SliceIndex { get; set; }
        public long StartBlock4K { get; set; }
        public long SizeBytes { get; set; }
        public string LocalFilePath { get; set; } = "";
    }

    public sealed class HybridPackageCache
    {
        public string BaseNoSuperTarPath { get; set; } = "";
        public List<SuperExtentSlice> SuperSlices { get; set; } = new();
        public long TotalSuperPayloadBytes { get; set; }
    }

    /// <summary>
    /// Chế độ Hybrid 2-Giai Đoạn chuyên trị các main Box Samsung A51 Revision 8 (không màn hình / bị treo SBOOT ở mốc 12% super.img):
    /// - Giai đoạn 1 (6 giây): Nạp gói Base TAR (gồm boot, recovery, dtbo, vbmeta, metadata, cache, userdata — tách bỏ super.img) qua Odin3 -> PASS 100% và tự boot vào Root Recovery.
    /// - Giai đoạn 2 (~85 giây): Đẩy thẳng các lát cắt (slices) 200MB của super.img qua `adb push` tốc độ cao vào RAM `/tmp` rồi ghi `dd` trực tiếp xuống `/dev/block/by-name/super` -> `sync &amp;&amp; reboot` lên thẳng Android!
    /// </summary>
    public static class HybridSuperFlasher
    {
        private const uint SparseMagic = 0xED26FF3A;
        private const ushort ChunkTypeRaw = 0xCAC1;
        private const ushort ChunkTypeFill = 0xCAC2;
        private const ushort ChunkTypeDontCare = 0xCAC3;
        private const ushort ChunkTypeCrc32 = 0xCAC4;
        private const long MaxSliceBytes = 64L * 1024 * 1024; // 64 MB slices prevent USB 2.0 Box Hub SYNC packet timeouts

        public static async Task<HybridPackageCache> PrepareHybridCacheAsync(
            string apTarPath,
            Action<string> onLog,
            CancellationToken ct)
        {
            return await Task.Run(() =>
            {
                var fi = new FileInfo(apTarPath);
                if (!fi.Exists)
                    throw new FileNotFoundException("Không tìm thấy gói AP TAR!", apTarPath);

                string cacheKey = $"{Path.GetFileNameWithoutExtension(fi.Name)}_{fi.Length}_{fi.LastWriteTimeUtc.Ticks}_v3";
                foreach (char invalid in Path.GetInvalidFileNameChars())
                    cacheKey = cacheKey.Replace(invalid, '_');

                string cacheRoot = Path.Combine(Path.GetTempPath(), "OdinFlashStudio_HybridCache", cacheKey);
                Directory.CreateDirectory(cacheRoot);

                string baseTarPath = Path.Combine(cacheRoot, "base_nosuper.tar");
                string slicesDir = Path.Combine(cacheRoot, "slices");
                string readyMarker = Path.Combine(cacheRoot, "ready.txt");

                // Reuse cache if already prepared for this exact TAR file
                if (File.Exists(readyMarker) && File.Exists(baseTarPath) && Directory.Exists(slicesDir))
                {
                    var cachedSlices = LoadCachedSlices(slicesDir);
                    if (cachedSlices.Count > 0)
                    {
                        onLog($"⚡ [HYBRID] Sử dụng bộ đệm gói tách sẵn ({cachedSlices.Count} lát cắt super, {TarPartitionEntry.FormatBytes(cachedSlices.Sum(s => s.SizeBytes))}).");
                        return new HybridPackageCache
                        {
                            BaseNoSuperTarPath = baseTarPath,
                            SuperSlices = cachedSlices,
                            TotalSuperPayloadBytes = cachedSlices.Sum(s => s.SizeBytes)
                        };
                    }
                }

                onLog("🔧 [HYBRID] Đang tách gói Base TAR (không super) và giải nén lát cắt super.img tốc độ cao (chỉ chạy 1 lần đầu)...");
                if (Directory.Exists(slicesDir))
                    Directory.Delete(slicesDir, recursive: true);
                Directory.CreateDirectory(slicesDir);

                long superDataOffset = -1;
                long superDataLength = 0;
                bool superIsLz4 = false;

                using (var srcFs = new FileStream(apTarPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var baseOutFs = new FileStream(baseTarPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] hdr = new byte[512];
                    byte[] copyBuf = new byte[1024 * 1024];

                    while (srcFs.Position + 512 <= srcFs.Length)
                    {
                        ct.ThrowIfCancellationRequested();
                        int r = ReadExact(srcFs, hdr, 512);
                        if (r < 512 || IsAllZero(hdr))
                            break;

                        string name = ReadAsciiZ(hdr, 0, 100);
                        long size = ParseOctal(hdr, 124, 12);
                        long dataPos = srcFs.Position;
                        long alignedSize = ((size + 511) / 512) * 512;

                        string baseName = Path.GetFileName(name);
                        if (baseName.StartsWith("super.img", StringComparison.OrdinalIgnoreCase))
                        {
                            superDataOffset = dataPos;
                            superDataLength = size;
                            superIsLz4 = baseName.EndsWith(".lz4", StringComparison.OrdinalIgnoreCase);
                        }
                        else if (baseName.StartsWith("userdata.img", StringComparison.OrdinalIgnoreCase) ||
                                 baseName.StartsWith("cache.img", StringComparison.OrdinalIgnoreCase) ||
                                 baseName.StartsWith("metadata.img", StringComparison.OrdinalIgnoreCase))
                        {
                            // Skip sparse data/cache/metadata in Odin Stage 1 (userdata sparse unmap causes SBOOT RQT_CLOSE hang on Rev8 boards).
                            // These are formatted directly via mke2fs in Stage 2 Recovery in ~1.5s!
                        }
                        else
                        {
                            // Copy header + padded payload directly into base_nosuper.tar
                            baseOutFs.Write(hdr, 0, 512);
                            long rem = alignedSize;
                            while (rem > 0)
                            {
                                int step = (int)Math.Min(rem, copyBuf.Length);
                                int got = ReadExact(srcFs, copyBuf, step);
                                if (got <= 0) break;
                                baseOutFs.Write(copyBuf, 0, got);
                                rem -= got;
                            }
                        }

                        srcFs.Seek(dataPos + alignedSize, SeekOrigin.Begin);
                    }

                    // Write standard 1024-byte zero EOF trailer for USTAR archive
                    baseOutFs.Write(new byte[1024], 0, 1024);
                }

                if (superDataOffset < 0)
                    throw new InvalidDataException("Gói AP TAR không chứa phân vùng super.img / super.img.lz4!");

                var slices = ExtractSparseSuperSlices(apTarPath, superDataOffset, superDataLength, superIsLz4, slicesDir, onLog, ct);
                File.WriteAllText(readyMarker, DateTime.UtcNow.ToString("O"));

                long totalBytes = slices.Sum(s => s.SizeBytes);
                onLog($"✅ [HYBRID] Đã chuẩn bị xong Base TAR ({TarPartitionEntry.FormatBytes(new FileInfo(baseTarPath).Length)}) + {slices.Count} lát cắt super ({TarPartitionEntry.FormatBytes(totalBytes)}).");

                return new HybridPackageCache
                {
                    BaseNoSuperTarPath = baseTarPath,
                    SuperSlices = slices,
                    TotalSuperPayloadBytes = totalBytes
                };
            }, ct);
        }

        public static async Task FlashSuperInRecoveryAsync(
            AdbService adb,
            string serial,
            HybridPackageCache pkg,
            Action<string> onLog,
            Action<int, string> onProgress,
            CancellationToken ct)
        {
            var (idOk, idOut) = await adb.ShellAsync(serial, "id; ls -l /dev/block/by-name/super", 8000, ct);
            if (!idOk || !idOut.Contains("uid=0", StringComparison.OrdinalIgnoreCase) || !idOut.Contains("/dev/block/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"[{serial}] Recovery chưa có quyền root uid=0 hoặc thiếu /dev/block/by-name/super ({idOut}).");
            }

            long doneBytes = 0;
            int totalSlices = pkg.SuperSlices.Count;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            for (int i = 0; i < totalSlices; i++)
            {
                ct.ThrowIfCancellationRequested();
                var slice = pkg.SuperSlices[i];
                string remoteTmp = "/tmp/odin_super_slice.bin";

                int pctBefore = pkg.TotalSuperPayloadBytes > 0
                    ? (int)Math.Round(doneBytes * 100.0 / pkg.TotalSuperPayloadBytes)
                    : (i * 100 / Math.Max(1, totalSlices));
                onProgress(pctBefore, $"SUPER {pctBefore}%");

                // 1. High-speed `adb push` (64MB slice) with 3x retry + automatic `adb exec-in dd` fallback for noisy Box USB hubs
                bool sliceWritten = false;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (pushOk, _) = await adb.PushFileAsync(serial, slice.LocalFilePath, remoteTmp, 90000, ct);
                    if (pushOk)
                    {
                        string ddCmd = $"dd if={remoteTmp} of=/dev/block/by-name/super bs=4096 seek={slice.StartBlock4K} conv=fsync 2>&1 && rm -f {remoteTmp}";
                        var (ddOk, ddOut) = await adb.ShellAsync(serial, ddCmd, 90000, ct);
                        if (ddOk)
                        {
                            sliceWritten = true;
                            break;
                        }
                        onLog($"⚠️ [{serial}] Thử lại ghi dd lát cắt #{i + 1} (lần {attempt}): {ddOut}");
                    }
                    else
                    {
                        await adb.ShellAsync(serial, $"rm -f {remoteTmp}", 5000, ct);
                        await Task.Delay(600, ct);
                    }
                }

                if (!sliceWritten)
                {
                    onLog($"🔄 [{serial}] Chuyển lát cắt #{i + 1} sang luồng stream trực tiếp (exec-in dd)...");
                    var (streamOk, streamOut) = await adb.ExecInStreamFileAsync(
                        serial,
                        slice.LocalFilePath,
                        $"dd of=/dev/block/by-name/super bs=4096 seek={slice.StartBlock4K} conv=fsync 2>&1",
                        150000,
                        ct);
                    if (!streamOk)
                        throw new IOException($"[{serial}] Không thể ghi lát cắt #{i + 1} qua cả push lẫn stream: {streamOut}");
                }

                doneBytes += slice.SizeBytes;
                int pctAfter = pkg.TotalSuperPayloadBytes > 0
                    ? Math.Clamp((int)Math.Round(doneBytes * 100.0 / pkg.TotalSuperPayloadBytes), 1, 99)
                    : 99;
                double mbps = sw.Elapsed.TotalSeconds > 0.2 ? (doneBytes / 1048576.0) / sw.Elapsed.TotalSeconds : 0;

                onProgress(pctAfter, $"SUPER {pctAfter}%");
                if ((i + 1) % 3 == 0 || i + 1 == totalSlices)
                {
                    onLog($"⚡ [{serial}] Đã nạp lát cắt super {i + 1}/{totalSlices} ({TarPartitionEntry.FormatBytes(doneBytes)} / {TarPartitionEntry.FormatBytes(pkg.TotalSuperPayloadBytes)} — {mbps:F1} MB/s)");
                }
            }

            onLog($"🧹 [{serial}] Đang khởi tạo sạch phân vùng ext4 (metadata, cache, userdata)...");
            string fmtCmd =
                "/system/bin/mke2fs -t ext4 -F -b 4096 /dev/block/by-name/metadata >/dev/null 2>&1; " +
                "/system/bin/mke2fs -t ext4 -F -b 4096 /dev/block/by-name/cache >/dev/null 2>&1; " +
                "/system/bin/mke2fs -t ext4 -F -b 4096 /dev/block/by-name/userdata >/dev/null 2>&1; echo FMT_DONE";
            await adb.ShellAsync(serial, fmtCmd, 45000, ct);

            onLog($"🔄 [{serial}] Đang đồng bộ UFS (sync) và khởi động lên hệ điều hành Android...");
            await adb.ShellAsync(serial, "rm -f /tmp/odin_super_slice.bin; sync; sync; reboot", 10000, ct);
            onProgress(100, "PASS!");
            onLog($"✅ [{serial}] ĐÃ HOÀN TẤT HYBRID FLASH 100% TRONG {sw.Elapsed.TotalSeconds:F1}s!");
        }

        private static List<SuperExtentSlice> ExtractSparseSuperSlices(
            string tarPath,
            long offset,
            long length,
            bool isLz4,
            string slicesDir,
            Action<string> onLog,
            CancellationToken ct)
        {
            var slices = new List<SuperExtentSlice>();
            using var fs = new FileStream(tarPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(offset, SeekOrigin.Begin);

            using var subStream = new BoundedReadStream(fs, length);
            using Stream rawStream = isLz4 ? LZ4Stream.Decode(subStream) : subStream;

            byte[] shdr = new byte[28];
            if (ReadExact(rawStream, shdr, 28) < 28)
                throw new InvalidDataException("Không đọc được header của super.img!");

            uint magic = BitConverter.ToUInt32(shdr, 0);
            ushort fileHdrSz = BitConverter.ToUInt16(shdr, 8);
            ushort chunkHdrSz = BitConverter.ToUInt16(shdr, 10);
            uint blkSz = BitConverter.ToUInt32(shdr, 12);
            uint totalChunks = BitConverter.ToUInt32(shdr, 20);

            if (magic != SparseMagic || blkSz != 4096)
            {
                throw new InvalidDataException($"Định dạng super.img không phải Android Sparse 4KB (magic=0x{magic:X8}, blk={blkSz})!");
            }

            if (fileHdrSz > 28)
                SkipExact(rawStream, fileHdrSz - 28);

            long curBlk = 0;
            FileStream? activeSliceFs = null;
            long activeStartBlk = 0;
            long activeBytes = 0;
            int sliceIdx = 0;
            byte[] chdr = new byte[12];
            byte[] ioBuf = new byte[1024 * 1024];

            void CloseCurrentSlice()
            {
                if (activeSliceFs != null)
                {
                    string path = activeSliceFs.Name;
                    activeSliceFs.Flush();
                    activeSliceFs.Dispose();
                    activeSliceFs = null;

                    slices.Add(new SuperExtentSlice
                    {
                        SliceIndex = sliceIdx - 1,
                        StartBlock4K = activeStartBlk,
                        SizeBytes = activeBytes,
                        LocalFilePath = path
                    });
                    activeBytes = 0;
                }
            }

            void EnsureSliceAt(long targetBlk)
            {
                if (activeSliceFs != null &&
                    (activeStartBlk + (activeBytes / 4096) != targetBlk || activeBytes >= MaxSliceBytes))
                {
                    CloseCurrentSlice();
                }

                if (activeSliceFs == null)
                {
                    activeStartBlk = targetBlk;
                    activeBytes = 0;
                    string fn = Path.Combine(slicesDir, $"slice_{sliceIdx:D3}_seek_{targetBlk}.bin");
                    sliceIdx++;
                    activeSliceFs = new FileStream(fn, FileMode.Create, FileAccess.Write, FileShare.None, 262144);
                }
            }

            try
            {
                for (uint ci = 0; ci < totalChunks; ci++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (ReadExact(rawStream, chdr, 12) < 12)
                        break;

                    ushort ctype = BitConverter.ToUInt16(chdr, 0);
                    uint cblks = BitConverter.ToUInt32(chdr, 4);
                    uint totalSz = BitConverter.ToUInt32(chdr, 8);
                    if (chunkHdrSz > 12)
                        SkipExact(rawStream, chunkHdrSz - 12);

                    long payloadSz = (long)totalSz - chunkHdrSz;

                    if (ctype == ChunkTypeRaw)
                    {
                        long rem = payloadSz;
                        while (rem > 0)
                        {
                            EnsureSliceAt(curBlk);
                            long spaceInSlice = MaxSliceBytes - activeBytes;
                            // Keep 4KB block alignment when splitting large RAW chunks across slices
                            long alignedSpace = (spaceInSlice / 4096) * 4096;
                            if (alignedSpace <= 0) alignedSpace = 4096;

                            int step = (int)Math.Min(rem, Math.Min(alignedSpace, ioBuf.Length));
                            int got = ReadExact(rawStream, ioBuf, step);
                            if (got <= 0) throw new EndOfStreamException("Thiếu dữ liệu trong chunk RAW của super.img!");

                            activeSliceFs!.Write(ioBuf, 0, got);
                            activeBytes += got;
                            rem -= got;
                            curBlk += got / 4096;
                        }
                    }
                    else if (ctype == ChunkTypeFill)
                    {
                        byte[] fill4 = new byte[4];
                        ReadExact(rawStream, fill4, 4);
                        if (payloadSz > 4) SkipExact(rawStream, payloadSz - 4);

                        byte[] fillBlk = new byte[4096];
                        for (int b = 0; b < 4096; b += 4)
                            Buffer.BlockCopy(fill4, 0, fillBlk, b, 4);

                        for (uint b = 0; b < cblks; b++)
                        {
                            EnsureSliceAt(curBlk);
                            activeSliceFs!.Write(fillBlk, 0, 4096);
                            activeBytes += 4096;
                            curBlk += 1;
                        }
                    }
                    else if (ctype == ChunkTypeDontCare)
                    {
                        if (payloadSz > 0) SkipExact(rawStream, payloadSz);
                        CloseCurrentSlice();
                        curBlk += cblks;
                    }
                    else if (ctype == ChunkTypeCrc32)
                    {
                        if (payloadSz > 0) SkipExact(rawStream, payloadSz);
                    }
                    else
                    {
                        throw new InvalidDataException($"Loại chunk sparse không xác định: 0x{ctype:X4} tại ci={ci}/{totalChunks}, curBlk={curBlk}, activeBytes={activeBytes}, superLen={length}");
                    }
                }

                CloseCurrentSlice();
            }
            finally
            {
                activeSliceFs?.Dispose();
            }

            return slices;
        }

        private static List<SuperExtentSlice> LoadCachedSlices(string slicesDir)
        {
            var list = new List<SuperExtentSlice>();
            foreach (string fp in Directory.GetFiles(slicesDir, "slice_*_seek_*.bin").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string name = Path.GetFileNameWithoutExtension(fp);
                int idxPos = name.LastIndexOf("_seek_", StringComparison.OrdinalIgnoreCase);
                if (idxPos <= 0) continue;
                if (!long.TryParse(name[(idxPos + 6)..], out long seekBlk)) continue;

                var fi = new FileInfo(fp);
                list.Add(new SuperExtentSlice
                {
                    SliceIndex = list.Count,
                    StartBlock4K = seekBlk,
                    SizeBytes = fi.Length,
                    LocalFilePath = fp
                });
            }
            return list;
        }

        private static int ReadExact(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static void SkipExact(Stream s, long bytes)
        {
            byte[] tmp = new byte[65536];
            long rem = bytes;
            while (rem > 0)
            {
                int n = s.Read(tmp, 0, (int)Math.Min(rem, tmp.Length));
                if (n <= 0) break;
                rem -= n;
            }
        }

        private static bool IsAllZero(byte[] b)
        {
            for (int i = 0; i < b.Length; i++)
                if (b[i] != 0) return false;
            return true;
        }

        private static string ReadAsciiZ(byte[] b, int off, int maxLen)
        {
            int len = 0;
            while (len < maxLen && b[off + len] != 0) len++;
            return Encoding.UTF8.GetString(b, off, len).Trim();
        }

        private static long ParseOctal(byte[] b, int off, int len)
        {
            string s = ReadAsciiZ(b, off, len).Trim(' ', '\0');
            return string.IsNullOrEmpty(s) ? 0 : Convert.ToInt64(s, 8);
        }

        private sealed class BoundedReadStream : Stream
        {
            private readonly Stream _inner;
            private long _remaining;

            public BoundedReadStream(Stream inner, long length)
            {
                _inner = inner;
                _remaining = length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _remaining;
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_remaining <= 0) return 0;
                int toRead = (int)Math.Min(count, _remaining);
                int got = _inner.Read(buffer, offset, toRead);
                _remaining -= got;
                return got;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
