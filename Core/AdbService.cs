using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
    }

    public sealed class AdbService
    {
        public string AdbExePath { get; set; }
        private int _activeServerPort = 5037;

        public AdbService()
        {
            AdbExePath = DetectBestAdbPath();
        }

        public static string DetectBestAdbPath()
        {
            // 1. Prefer the exact adb.exe binary of an already-running ADB server to prevent version-mismatch daemon restarts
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
                        // Ignore permission error if process runs elevated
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

            // 2. Check standard Android SDK & local paths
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

            // 3. Search PATH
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

        public async Task<List<AdbDeviceRaw>> ListDevicesAsync(CancellationToken ct = default)
        {
            var result = new List<AdbDeviceRaw>();

            string output = await RunAdbInternalAsync(5037, "devices -l", 4500, ct);
            if (!ContainsAnyDeviceLine(output))
            {
                string out5038 = await RunAdbInternalAsync(5038, "devices -l", 3500, ct);
                if (ContainsAnyDeviceLine(out5038))
                {
                    _activeServerPort = 5038;
                    output = out5038;
                }
                else
                {
                    _activeServerPort = 5037;
                }
            }
            else
            {
                _activeServerPort = 5037;
            }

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
                    State = state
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

                result.Add(item);
            }

            return result;
        }

        /// <summary>
        /// Đưa thiết bị về chế độ Download Boot thuần bằng lệnh `adb -s &lt;serial&gt; reboot download` (tuyệt đối không cài APK).
        /// </summary>
        public Task<(bool Success, string Output)> RebootToDownloadBootAsync(string serial, CancellationToken ct = default)
        {
            return RunDeviceCommandAsync($"-s {QuoteArg(serial)} reboot download", 8000, ct);
        }

        public Task<(bool Success, string Output)> RebootNormalAsync(string serial, CancellationToken ct = default)
        {
            return RunDeviceCommandAsync($"-s {QuoteArg(serial)} reboot", 8000, ct);
        }

        public Task<(bool Success, string Output)> RebootRecoveryAsync(string serial, CancellationToken ct = default)
        {
            return RunDeviceCommandAsync($"-s {QuoteArg(serial)} reboot recovery", 8000, ct);
        }

        private async Task<(bool Success, string Output)> RunDeviceCommandAsync(string args, int timeoutMs, CancellationToken ct)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = AdbExePath,
                    Arguments = $"-P {_activeServerPort} {args}",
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
                // `adb reboot download` occasionally drops USB before sending exit packet; treat timeout after command dispatch carefully
                return (true, "Lệnh reboot download đã gửi (kết nối USB đang chuyển chế độ).");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private async Task<string> RunAdbInternalAsync(int port, string args, int timeoutMs, CancellationToken ct)
        {
            var res = await Task.Run(async () =>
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

            return res;
        }

        private static bool ContainsAnyDeviceLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) || line.StartsWith("*"))
                    continue;
                if (line.Contains("\tdevice") || line.Contains(" device ") ||
                    line.Contains("\trecovery") || line.Contains(" recovery") ||
                    line.Contains("\tunauthorized") || line.Contains(" unauthorized"))
                {
                    return true;
                }
            }
            return false;
        }

        private static string QuoteArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return value.Contains(' ') ? $"\"{value}\"" : value;
        }
    }
}
