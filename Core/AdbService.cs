using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OdinFlashStudio.Core
{
    public sealed class AdbDeviceRaw
    {
        public string Serial { get; set; } = "";
        public string State { get; set; } = "";
        public string Model { get; set; } = "";
        public string Product { get; set; } = "";
        public string Device { get; set; } = "";
        public string TransportId { get; set; } = "";
        public int ServerPort { get; set; } = 5037;
    }

    public sealed class AdbService
    {
        public string AdbExePath { get; set; }
        private readonly ConcurrentDictionary<string, int> _serialToPort = new(StringComparer.OrdinalIgnoreCase);

        public AdbService()
        {
            AdbExePath = DetectBestAdbPath();
        }

        public int GetPortForSerial(string serial)
        {
            return _serialToPort.TryGetValue(serial, out int p) ? p : 5037;
        }

        public static string DetectBestAdbPath()
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName("adb"))
                {
                    try
                    {
                        string? mainMod = proc.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(mainMod) && File.Exists(mainMod))
                            return mainMod;
                    }
                    catch
                    {
                    }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch
            {
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] candidates =
            {
                Path.Combine(localAppData, @"Android\Sdk\platform-tools\adb.exe"),
                Path.Combine(AppContext.BaseDirectory, @"platform-tools\adb.exe"),
                @"D:\ROM_Flash_Tool\platform-tools\adb.exe",
                @"C:\Users\Public\SuperPhoneFarm\platform-tools\adb.exe"
            };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (string dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        string full = Path.Combine(dir.Trim(), "adb.exe");
                        if (File.Exists(full))
                            return full;
                    }
                    catch
                    {
                    }
                }
            }

            return "adb.exe";
        }

        private static bool IsTcpPortListening(int port)
        {
            try
            {
                using var client = new TcpClient();
                var ar = client.BeginConnect("127.0.0.1", port, null, null);
                bool ok = ar.AsyncWaitHandle.WaitOne(25);
                if (ok && client.Connected)
                {
                    client.EndConnect(ar);
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        public async Task<List<AdbDeviceRaw>> ListDevicesAsync(CancellationToken ct = default)
        {
            var bySerial = new Dictionary<string, AdbDeviceRaw>(StringComparer.OrdinalIgnoreCase);

            // Always query primary port 5037
            string out5037 = await RunAdbInternalAsync(5037, "devices -l", 4500, ct);
            ParseDevicesOutput(out5037, 5037, bySerial);

            // Only query port 5038 if a secondary ADB server is ALREADY listening (never spawn a competing daemon!)
            if (IsTcpPortListening(5038))
            {
                string out5038 = await RunAdbInternalAsync(5038, "devices -l", 3000, ct);
                ParseDevicesOutput(out5038, 5038, bySerial);
            }

            return new List<AdbDeviceRaw>(bySerial.Values);
        }

        private void ParseDevicesOutput(string output, int port, Dictionary<string, AdbDeviceRaw> sink)
        {
            foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("*", StringComparison.Ordinal) ||
                    line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string[] tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 2)
                    continue;

                string state = tokens[1].ToLowerInvariant();
                if (state is not ("device" or "recovery" or "sideload" or "unauthorized" or "offline"))
                    continue;

                var item = new AdbDeviceRaw
                {
                    Serial = tokens[0],
                    State = state,
                    ServerPort = port
                };

                for (int i = 2; i < tokens.Length; i++)
                {
                    int colon = tokens[i].IndexOf(':');
                    if (colon <= 0) continue;
                    string k = tokens[i][..colon].ToLowerInvariant();
                    string v = tokens[i][(colon + 1)..];
                    switch (k)
                    {
                        case "model": item.Model = v; break;
                        case "product": item.Product = v; break;
                        case "device": item.Device = v; break;
                        case "transport_id": item.TransportId = v; break;
                    }
                }

                _serialToPort[item.Serial] = port;
                sink[item.Serial] = item;
            }
        }

        /// <summary>
        /// Đưa thiết bị về chế độ Download Boot thuần bằng lệnh `adb -s &lt;serial&gt; reboot download` (tuyệt đối không cài APK).
        /// </summary>
        public Task<(bool Success, string Output)> RebootToDownloadBootAsync(string serial, CancellationToken ct = default)
        {
            int port = GetPortForSerial(serial);
            return RunDeviceCommandOnPortAsync(port, $"-s {QuoteArg(serial)} reboot download", 8000, ct);
        }

        public Task<(bool Success, string Output)> RebootNormalAsync(string serial, CancellationToken ct = default)
        {
            int port = GetPortForSerial(serial);
            return RunDeviceCommandOnPortAsync(port, $"-s {QuoteArg(serial)} reboot", 8000, ct);
        }

        public Task<(bool Success, string Output)> RebootRecoveryAsync(string serial, CancellationToken ct = default)
        {
            int port = GetPortForSerial(serial);
            return RunDeviceCommandOnPortAsync(port, $"-s {QuoteArg(serial)} reboot recovery", 8000, ct);
        }

        public Task<(bool Success, string Output)> PushFileAsync(string serial, string localPath, string remotePath, int timeoutMs, CancellationToken ct = default)
        {
            int port = GetPortForSerial(serial);
            return RunDeviceCommandOnPortAsync(port, $"-s {QuoteArg(serial)} push {QuoteArg(localPath)} {QuoteArg(remotePath)}", timeoutMs, ct);
        }

        public Task<(bool Success, string Output)> ShellAsync(string serial, string shellCmd, int timeoutMs, CancellationToken ct = default)
        {
            int port = GetPortForSerial(serial);
            return RunDeviceCommandOnPortAsync(port, $"-s {QuoteArg(serial)} shell \"{shellCmd}\"", timeoutMs, ct);
        }

        public async Task<(bool Success, string Output)> ExecInStreamFileAsync(
            string serial,
            string localFilePath,
            string remoteCmd,
            int timeoutMs,
            double maxMegabytesPerSec = 12.0,
            CancellationToken ct = default)
        {
            int port = GetPortForSerial(serial);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = AdbExePath,
                    Arguments = $"-P {port} -s {QuoteArg(serial)} exec-in \"{remoteCmd}\"",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (false, "Không thể khởi chạy adb exec-in");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);

                byte[] buf = new byte[65536]; // 64 KB smooth chunks
                long totalSent = 0;
                var sw = Stopwatch.StartNew();

                await using (var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true))
                {
                    while (true)
                    {
                        int n = await fs.ReadAsync(buf, timeoutCts.Token);
                        if (n <= 0) break;

                        await proc.StandardInput.BaseStream.WriteAsync(buf.AsMemory(0, n), timeoutCts.Token);
                        totalSent += n;

                        // Smooth token-bucket pacing (~12 MB/s default) prevents cheap 20-port Box USB 2.0 hub ICs from overheating/resetting!
                        if (maxMegabytesPerSec > 0)
                        {
                            double expectedSec = (totalSent / 1048576.0) / maxMegabytesPerSec;
                            double aheadMs = (expectedSec - sw.Elapsed.TotalSeconds) * 1000.0;
                            if (aheadMs >= 12)
                            {
                                await Task.Delay((int)Math.Min(aheadMs, 100), timeoutCts.Token);
                            }
                        }
                    }
                    await proc.StandardInput.BaseStream.FlushAsync(timeoutCts.Token);
                }
                proc.StandardInput.Close();

                string stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                string stderr = await proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token);
                return (proc.ExitCode == 0, (stdout + "\n" + stderr).Trim());
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private async Task<(bool Success, string Output)> RunDeviceCommandOnPortAsync(int port, string args, int timeoutMs, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = AdbExePath,
                    Arguments = $"-P {port} {args}",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return (false, "Không thể khởi chạy tiến trình adb.exe");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);

                Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

                await proc.WaitForExitAsync(timeoutCts.Token);
                string combined = ((await outTask) + "\n" + (await errTask)).Trim();
                return (proc.ExitCode == 0, combined);
            }
            catch (OperationCanceledException)
            {
                if (ct.IsCancellationRequested)
                    throw;
                return (true, "Lệnh ADB đã gửi (kết nối USB đang chuyển chế độ).");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private async Task<string> RunAdbInternalAsync(int port, string args, int timeoutMs, CancellationToken ct)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = AdbExePath,
                        Arguments = $"-P {port} {args}",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    using var proc = Process.Start(psi);
                    if (proc == null) return "";

                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(timeoutMs);

                    string stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token);
                    string stderr = await proc.StandardError.ReadToEndAsync(cts.Token);
                    await proc.WaitForExitAsync(cts.Token);
                    return (stdout + "\n" + stderr).Trim();
                }
                catch (Exception ex)
                {
                    return "ERROR: " + ex.Message;
                }
            }, ct);
        }

        private static string QuoteArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return value.Contains(' ') ? $"\"{value}\"" : value;
        }
    }
}
