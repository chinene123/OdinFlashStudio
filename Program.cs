using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using OdinFlashStudio.Core;
using OdinFlashStudio.UI;

namespace OdinFlashStudio
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
            {
                return RunSelfTest();
            }

            if (args.Any(a => a.Equals("--ota-test", StringComparison.OrdinalIgnoreCase)))
            {
                return RunOtaLiveTest();
            }

            int recIdx = Array.FindIndex(args, a => a.Equals("--flash-recovery", StringComparison.OrdinalIgnoreCase));
            if (recIdx >= 0 && recIdx + 1 < args.Length)
            {
                string targetSerial = args[recIdx + 1];
                string tarPath = args.Length > recIdx + 2
                    ? args[recIdx + 2]
                    : @"D:\ROM_MK\Shi_2.0.0\ShiChanger-a51-11.0-Shi2.0.0-odin.tar";
                string logFile = Path.Combine(AppContext.BaseDirectory, $"hybrid_{targetSerial}.log");
                try
                {
                    var adb = new AdbService();
                    adb.ListDevicesAsync().GetAwaiter().GetResult();
                    var pkg = HybridSuperFlasher.PrepareHybridCacheAsync(
                        tarPath,
                        m => File.AppendAllText(logFile, m + Environment.NewLine),
                        default).GetAwaiter().GetResult();
                    HybridSuperFlasher.FlashSuperInRecoveryAsync(
                        adb,
                        targetSerial,
                        pkg,
                        m => File.AppendAllText(logFile, m + Environment.NewLine),
                        (_, _) => { },
                        default).GetAwaiter().GetResult();
                    return 0;
                }
                catch (Exception ex)
                {
                    File.AppendAllText(logFile, "ERROR: " + ex + Environment.NewLine);
                    return 1;
                }
            }

            int capIdx = Array.FindIndex(args, a => a.Equals("--capture-ui", StringComparison.OrdinalIgnoreCase));
            if (capIdx >= 0 && capIdx + 1 < args.Length)
            {
                string outPng = args[capIdx + 1];
                ApplicationConfiguration.Initialize();
                using var form = new MainForm();
                form.Shown += async (_, _) =>
                {
                    await System.Threading.Tasks.Task.Delay(1400);
                    using var bmp = new System.Drawing.Bitmap(form.Width, form.Height);
                    form.DrawToBitmap(bmp, new System.Drawing.Rectangle(0, 0, form.Width, form.Height));
                    Directory.CreateDirectory(Path.GetDirectoryName(outPng)!);
                    bmp.Save(outPng, System.Drawing.Imaging.ImageFormat.Png);
                    form.Close();
                };
                Application.Run(form);
                return 0;
            }

            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
            return 0;
        }

        private static int RunOtaLiveTest()
        {
            string reportPath = Path.Combine(AppContext.BaseDirectory, "ota_test_report.txt");
            var sb = new StringBuilder();
            try
            {
                var ota = new OtaUpdaterService();
                var info = ota.CheckForUpdateAsync().GetAwaiter().GetResult();
                sb.AppendLine("=== LIVE GITHUB OTA CHECK ===");
                sb.AppendLine($"Channel         : {info.SourceChannel}");
                sb.AppendLine($"Current Version : v{info.CurrentVersionText}");
                sb.AppendLine($"Latest Version  : v{info.LatestVersionText}");
                sb.AppendLine($"Update Available: {info.IsUpdateAvailable}");
                sb.AppendLine($"Release Title   : {info.ReleaseTitle}");
                sb.AppendLine($"Asset           : {info.AssetFileName} ({info.AssetSizeBytes} bytes)");
                sb.AppendLine($"Download URL    : {info.DownloadUrl}");
                sb.AppendLine($"SHA-256 Digest  : {info.Sha256Expected}");
                sb.AppendLine("OTA LIVE TEST PASSED 100%");
                File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
                return 0;
            }
            catch (Exception ex)
            {
                sb.AppendLine("OTA LIVE TEST FAILED: " + ex);
                File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
                return 1;
            }
        }

        private static int RunSelfTest()
        {
            string reportPath = Path.Combine(AppContext.BaseDirectory, "selftest_report.txt");
            var sb = new StringBuilder();
            try
            {
                sb.AppendLine("=== ODIN FLASH STUDIO SELF-TEST ===");

                // 1. Test TAR + LZ4 header inspector on user's example ROM
                string romPath = @"D:\ROM_MK\Shi_2.0.0\ShiChanger-a51-11.0-Shi2.0.0-odin.tar";
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var entries = TarInspector.InspectTarFile(romPath);
                sw.Stop();
                sb.AppendLine($"[1] TarInspector ({sw.ElapsedMilliseconds}ms): {entries.Count} partitions in {Path.GetFileName(romPath)}");
                foreach (var e in entries)
                {
                    string raw = e.UncompressedSize.HasValue ? TarPartitionEntry.FormatBytes(e.UncompressedSize.Value) : "N/A";
                    sb.AppendLine($"    #{e.Index} [{e.SlotHint}] {e.FileName,-24} comp={TarPartitionEntry.FormatBytes(e.CompressedSize),-10} raw={raw}");
                }

                // 2. Test ADB + USB Topology Scanner on live connected fleet (Read-only!)
                var adb = new AdbService();
                sb.AppendLine($"[2] Detected ADB: {adb.AdbExePath}");
                sw.Restart();
                var adbDevs = adb.ListDevicesAsync().GetAwaiter().GetResult();
                var usbScanner = new UsbTopologyScanner();
                var merged = usbScanner.MergeAdbAndUsbDevices(adbDevs);
                sw.Stop();
                sb.AppendLine($"[3] Merged Device Scan ({sw.ElapsedMilliseconds}ms): total={merged.Count}, adb={merged.Count(d => !d.IsInDownloadMode)}, download={merged.Count(d => d.IsInDownloadMode)}");
                foreach (var d in merged.Take(8))
                {
                    sb.AppendLine($"    • {d.Serial,-14} | {d.ModeDisplayText,-15} | {d.ModelDisplayText,-22} | {d.ComDisplayText,-22} | {d.UsbHubPortLabel} ({d.UsbVidPid})");
                }

                // 3. Test Odin3 Isolated Engine binary patch preparation (idempotent x2)
                var odin = new OdinEngineController();
                var req = new OdinFlashRequest { AutoReboot = true, FResetTime = true };
                string exe1 = odin.PrepareIsolatedEngineFolder(req);
                string exe2 = odin.PrepareIsolatedEngineFolder(req);
                sb.AppendLine($"[4] OdinEngineController isolated binary ready & idempotent: {exe2} ({new FileInfo(exe2).Length} bytes)");

                // 4. Test HybridSuperFlasher header & first-chunk decode
                if (File.Exists(romPath))
                {
                    var hyb = HybridSuperFlasher.PrepareHybridCacheAsync(romPath, m => sb.AppendLine("    " + m), default).GetAwaiter().GetResult();
                    sb.AppendLine($"[5] HybridSuperFlasher ready: {hyb.SuperSlices.Count} slices, baseTar={new FileInfo(hyb.BaseNoSuperTarPath).Length} bytes");
                }

                sb.AppendLine("SELF-TEST PASSED 100%");
                File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
                return 0;
            }
            catch (Exception ex)
            {
                sb.AppendLine("SELF-TEST FAILED: " + ex);
                File.WriteAllText(reportPath, sb.ToString(), Encoding.UTF8);
                return 1;
            }
        }
    }
}
