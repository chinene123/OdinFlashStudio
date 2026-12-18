using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace OdinFlashStudio.Core
{
    public sealed class OdinFlashResult
    {
        public bool Success { get; set; }
        public bool StalledByUsbTimeout { get; set; }
        public string Summary { get; set; } = "";
        public string FullLog { get; set; } = "";
        public List<string> SucceededComPorts { get; set; } = new();
        public List<string> FailedOrStalledComPorts { get; set; } = new();
    }

    /// <summary>
    /// Bộ điều khiển Odin3 v3.14.1 cô lập cổng COM (Isolated HKCU SERIALCOMM):
    /// - Tự động patch Odin3 v3.14.1.exe + SS_DL.dll sang đọc HKCU\HARDWARE\DEVICEMAP\SERIALCOMM (idempotent).
    /// - Đảm bảo 100% chỉ flash ĐÚNG thiết bị (cổng COM Download Mode) mà người dùng tích chọn, không đụng chạm các máy khác đang cắm chung Hub.
    /// - Nạp đầy đủ các khe BL / AP / CP / CSC / USERDATA / PIT và đọc tiến trình + log thời gian thực.
    /// </summary>
    public sealed class OdinEngineController
    {
        private const string HkcuSerialCommSubKey = @"HARDWARE\DEVICEMAP\SERIALCOMM";
        private Process? _activeOdinProcess;
        private IntPtr _activeMainHwnd = IntPtr.Zero;

        // Odin3 v3.14.1 Dialog Control IDs
        private const int CID_REPARTITION = 1018;
        private const int CID_AUTOREBOOT = 1019;
        private const int CID_FRESETTIME = 1020;
        private const int CID_LOG_RICHEDIT = 1027;
        private const int CID_BTN_START = 1028;
        private const int CID_BTN_RESET = 1029;

        private const int CID_CHK_AP = 1031;
        private const int CID_CHK_CP = 1032;
        private const int CID_CHK_CSC = 1033;
        private const int CID_CHK_BL = 1034;
        private const int CID_CHK_USERDATA = 1047;

        private const int CID_BTN_PIT = 1035;
        private const int CID_BTN_AP = 1036;
        private const int CID_BTN_CP = 1037;
        private const int CID_BTN_CSC = 1038;
        private const int CID_BTN_BL = 1039;
        private const int CID_BTN_USERDATA = 1048;

        private const int CID_EDIT_PIT = 1041;
        private const int CID_EDIT_AP = 1042;
        private const int CID_EDIT_CP = 1043;
        private const int CID_EDIT_CSC = 1044;
        private const int CID_EDIT_BL = 1045;
        private const int CID_EDIT_USERDATA = 1049;

        private const int CID_NANDERASE = 1051;

        public bool IsRunning => _activeOdinProcess != null && !_activeOdinProcess.HasExited;

        public static string LocateSourceOdinFolder()
        {
            string[] candidates =
            {
                Path.Combine(AppContext.BaseDirectory, "OdinEngine"),
                @"d:\VibeCode\Odin\OdinEngine",
                @"D:\BoCai_ROM_S9_G960FXXUHFVG4\Odin",
                @"D:\ROM_MK\work\Odin"
            };

            foreach (string dir in candidates)
            {
                if (File.Exists(Path.Combine(dir, "Odin3 v3.14.1.exe")) &&
                    File.Exists(Path.Combine(dir, "SS_DL.dll")))
                {
                    return dir;
                }
            }

            throw new FileNotFoundException("Không tìm thấy bộ engine Odin3 v3.14.1.exe và SS_DL.dll trong thư mục OdinEngine!");
        }

        public string PrepareIsolatedEngineFolder(OdinFlashRequest req)
        {
            string srcDir = LocateSourceOdinFolder();
            string runtimeDir = Path.Combine(AppContext.BaseDirectory, "OdinRuntime");
            Directory.CreateDirectory(runtimeDir);

            // Terminate any leftover isolated Odin3 instance before writing binaries
            KillExistingIsolatedProcesses(runtimeDir);

            // 1. Patch Odin3 v3.14.1.exe (HKLM 0x80000002 -> HKCU 0x80000001) idempotently.
            // IMPORTANT: Keep exact filename "Odin3 v3.14.1.exe" because Odin splits module name at ' ' to locate "Odin3.ini"!
            byte[] exeBytes = File.ReadAllBytes(Path.Combine(srcDir, "Odin3 v3.14.1.exe"));
            PatchHklmToHkcuIdempotent(exeBytes, new byte[] { 0x68, 0x70, 0xC6, 0x62, 0x00, 0x68, 0x02, 0x00, 0x00, 0x80 }, 6, "Odin3.exe #1");
            PatchHklmToHkcuIdempotent(exeBytes, new byte[] { 0x68, 0x3C, 0xC7, 0x62, 0x00, 0x68, 0x02, 0x00, 0x00, 0x80 }, 6, "Odin3.exe #2");
            string outExe = Path.Combine(runtimeDir, "Odin3 v3.14.1.exe");
            File.WriteAllBytes(outExe, exeBytes);

            // 2. Patch SS_DL.dll (HKLM 0x80000002 -> HKCU 0x80000001) idempotently
            byte[] dllBytes = File.ReadAllBytes(Path.Combine(srcDir, "SS_DL.dll"));
            PatchHklmToHkcuIdempotent(dllBytes, new byte[] { 0x68, 0xF0, 0x13, 0x20, 0x10, 0x68, 0x02, 0x00, 0x00, 0x80 }, 6, "SS_DL.dll");
            File.WriteAllBytes(Path.Combine(runtimeDir, "SS_DL.dll"), dllBytes);

            // 3. Generate clean Odin3.ini matching original format & user options (no BOM)
            string iniContent =
                "[Option]\r\n" +
                "Title=odin\r\n" +
                "FactoryResetTime=1\r\n" +
                "OptionEnable=1\r\n" +
                "Warning=0\r\n\r\n" +
                "[APOption]\r\n" +
                $"RePartition={(req.RePartition ? 1 : 0)}\r\n" +
                $"AutoReboot={(req.AutoReboot ? 1 : 0)}\r\n" +
                $"FResetTime={(req.FResetTime ? 1 : 0)}\r\n" +
                "FlashLock=0\r\n" +
                "TFlash=0\r\n" +
                $"NandErase={(req.NandErase ? 1 : 0)}\r\n\r\n" +
                "[CPOption]\r\n" +
                "PhoneEFSClear=0\r\n" +
                "PhoneBootUpdate=0\r\n\r\n" +
                "[ButtonOption]\r\n" +
                "Bootloader=1\r\n" +
                "PDA=1\r\n" +
                "Phone=1\r\n" +
                "CSC=1\r\n" +
                "UMS/PATCH=1\r\n";

            File.WriteAllText(Path.Combine(runtimeDir, "Odin3.ini"), iniContent, Encoding.ASCII);
            return outExe;
        }

        public void SetNativeWindowVisibility(bool visible)
        {
            IntPtr hwnd = _activeMainHwnd;
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                return;

            if (visible)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetWindowPos(hwnd, IntPtr.Zero, 120, 120, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_SHOWWINDOW);
                SetForegroundWindow(hwnd);
            }
            else
            {
                SetWindowPos(hwnd, new IntPtr(1), -3200, -3200, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }

        public void AbortActiveFlash()
        {
            try
            {
                if (_activeOdinProcess != null && !_activeOdinProcess.HasExited)
                    _activeOdinProcess.Kill(entireProcessTree: true);
            }
            catch
            {
            }
            finally
            {
                _activeMainHwnd = IntPtr.Zero;
                ClearHkcuSerialComm();
            }
        }

        public async Task<OdinFlashResult> ExecuteFlashAsync(
            OdinFlashRequest req,
            Action<string> onLog,
            Action<IReadOnlyList<OdinSlotStatus>> onSlotsUpdated,
            CancellationToken ct)
        {
            if (req.TargetComPorts.Count == 0)
                throw new InvalidOperationException("Chưa có cổng COM Download Mode nào được chọn để nạp ROM!");

            var slotsToLoad = new List<(string Label, int BtnId, int EditId, int ChkId, string Path)>();
            if (!string.IsNullOrWhiteSpace(req.BlPath))
                slotsToLoad.Add(("BL", CID_BTN_BL, CID_EDIT_BL, CID_CHK_BL, req.BlPath));
            if (!string.IsNullOrWhiteSpace(req.ApPath))
                slotsToLoad.Add(("AP", CID_BTN_AP, CID_EDIT_AP, CID_CHK_AP, req.ApPath));
            if (!string.IsNullOrWhiteSpace(req.CpPath))
                slotsToLoad.Add(("CP", CID_BTN_CP, CID_EDIT_CP, CID_CHK_CP, req.CpPath));
            if (!string.IsNullOrWhiteSpace(req.CscPath))
                slotsToLoad.Add(("CSC", CID_BTN_CSC, CID_EDIT_CSC, CID_CHK_CSC, req.CscPath));
            if (!string.IsNullOrWhiteSpace(req.UserDataPath))
                slotsToLoad.Add(("USERDATA", CID_BTN_USERDATA, CID_EDIT_USERDATA, CID_CHK_USERDATA, req.UserDataPath));

            if (slotsToLoad.Count == 0)
                throw new InvalidOperationException("Vui lòng chọn ít nhất 1 file ROM (.tar / .tar.md5) ở mục BL / AP / CP / CSC / USERDATA!");

            foreach (var s in slotsToLoad)
            {
                if (!File.Exists(s.Path))
                    throw new FileNotFoundException($"Không tìm thấy file {s.Label}: {s.Path}");
            }

            return await Task.Run(async () =>
            {
                onLog("🔧 Đang chuẩn bị Odin3 Isolated Engine và khóa cô lập cổng COM...");
                string odinExePath = PrepareIsolatedEngineFolder(req);
                string runtimeDir = Path.GetDirectoryName(odinExePath)!;

                // Write ONLY the selected Download Mode COM ports to HKCU\HARDWARE\DEVICEMAP\SERIALCOMM
                List<string> targetComs = req.TargetComPorts
                    .Select(c => c.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(8)
                    .ToList();

                ConfigureHkcuSerialComm(targetComs);
                onLog($"🔒 Đã cô lập SERIALCOMM chỉ cho phép {targetComs.Count} cổng: {string.Join(", ", targetComs)}");

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = odinExePath,
                        WorkingDirectory = runtimeDir,
                        UseShellExecute = false
                    };

                    _activeOdinProcess = Process.Start(psi)
                        ?? throw new InvalidOperationException("Không thể khởi chạy Odin3 v3.14.1.exe!");

                    // Wait strictly for Odin3 main dialog window containing Start button (CID_BTN_START = 1028),
                    // while dismissing any auxiliary startup #32770 warning popup if present.
                    IntPtr mainHwnd = IntPtr.Zero;
                    for (int attempt = 0; attempt < 35; attempt++)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(250, ct);
                        foreach (var w in GetProcessTopWindows(_activeOdinProcess.Id))
                        {
                            if (w.ClassName == "#32770")
                            {
                                if (GetChildById(w.Hwnd, CID_BTN_START) != IntPtr.Zero)
                                {
                                    mainHwnd = w.Hwnd;
                                }
                                else
                                {
                                    // Dismiss modal startup info/warning box (IDOK=1 or IDCANCEL=2)
                                    IntPtr btnOk = GetChildById(w.Hwnd, 1);
                                    if (btnOk == IntPtr.Zero) btnOk = GetChildById(w.Hwnd, 2);
                                    if (btnOk != IntPtr.Zero)
                                        PostMessageW(btnOk, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                                }
                            }
                        }
                        if (mainHwnd != IntPtr.Zero)
                            break;
                    }

                    if (mainHwnd == IntPtr.Zero)
                        throw new TimeoutException("Không tìm thấy cửa sổ chính của Odin3 Engine!");

                    _activeMainHwnd = mainHwnd;
                    SetNativeWindowVisibility(req.ShowNativeOdinWindow);

                    // Poll up to 4 seconds until Odin3 populates all isolated ID:COM slots
                    List<OdinSlotStatus> detectedSlots = new();
                    List<string> activeOdinComs = new();
                    for (int poll = 0; poll < 12; poll++)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(300, ct);
                        detectedSlots = ReadOdinSlotStatuses(mainHwnd, Math.Max(8, targetComs.Count));
                        activeOdinComs = detectedSlots
                            .Where(s => !string.IsNullOrWhiteSpace(s.ComLabel))
                            .Select(s => s.ComLabel)
                            .ToList();

                        if (activeOdinComs.Count >= targetComs.Count)
                            break;
                    }

                    onSlotsUpdated(detectedSlots);
                    onLog($"🔌 Odin3 ID:COM nhận diện: {(activeOdinComs.Count > 0 ? string.Join(" | ", activeOdinComs) : "(trống)")}");

                    if (activeOdinComs.Count == 0)
                    {
                        throw new InvalidOperationException(
                            $"Odin3 chưa nhận được cổng {string.Join(", ", targetComs)}! Hãy kiểm tra máy còn ở màn hình xanh Download Mode không.");
                    }

                    // Safety verification: every COM slot seen by Odin3 MUST belong to targetComs
                    foreach (string slotTxt in activeOdinComs)
                    {
                        bool matched = targetComs.Any(tc =>
                            slotTxt.Contains($"[{tc}]", StringComparison.OrdinalIgnoreCase) ||
                            slotTxt.EndsWith(tc, StringComparison.OrdinalIgnoreCase));
                        if (!matched)
                        {
                            throw new InvalidOperationException(
                                $"CHỐT AN TOÀN: Phát hiện cổng lạ '{slotTxt}' không nằm trong danh sách chọn ({string.Join(", ", targetComs)}). Đã hủy nạp ngay lập tức!");
                        }
                    }

                    // Load optional PIT file if Re-Partition & PitPath specified
                    if (!string.IsNullOrWhiteSpace(req.PitPath) && File.Exists(req.PitPath))
                    {
                        onLog($"🗂️ Đang nạp file PIT: {Path.GetFileName(req.PitPath)}...");
                        await LoadFileIntoOdinSlotAsync(_activeOdinProcess.Id, mainHwnd, "PIT", CID_BTN_PIT, CID_EDIT_PIT, 0, req.PitPath, req.ShowNativeOdinWindow, onLog, ct);
                    }

                    // Load each selected TAR/MD5 slot (BL / AP / CP / CSC / USERDATA)
                    foreach (var slot in slotsToLoad)
                    {
                        onLog($"📦 Đang nạp gói [{slot.Label}]: {Path.GetFileName(slot.Path)} (Odin đang kiểm tra gói TAR/MD5)...");
                        await LoadFileIntoOdinSlotAsync(
                            _activeOdinProcess.Id,
                            mainHwnd,
                            slot.Label,
                            slot.BtnId,
                            slot.EditId,
                            slot.ChkId,
                            slot.Path,
                            req.ShowNativeOdinWindow,
                            onLog,
                            ct);
                    }

                    // Ensure checkbox options match request
                    SetCheckboxState(GetChildById(mainHwnd, CID_AUTOREBOOT), req.AutoReboot);
                    SetCheckboxState(GetChildById(mainHwnd, CID_FRESETTIME), req.FResetTime);
                    SetCheckboxState(GetChildById(mainHwnd, CID_REPARTITION), req.RePartition);
                    SetCheckboxState(GetChildById(mainHwnd, CID_NANDERASE), req.NandErase);

                    // Click START!
                    IntPtr startBtn = GetChildById(mainHwnd, CID_BTN_START);
                    if (startBtn == IntPtr.Zero)
                        throw new InvalidOperationException("Không tìm thấy nút Start trên Odin3 Engine!");

                    onLog("🚀 BẮT ĐẦU FLASH ROM (Odin3 START)...");
                    PostMessageW(startBtn, BM_CLICK, IntPtr.Zero, IntPtr.Zero);

                    IntPtr logHwnd = GetChildById(mainHwnd, CID_LOG_RICHEDIT);
                    var seenLines = new HashSet<string>(StringComparer.Ordinal);
                    var logSlotStages = new Dictionary<int, string>();
                    var slotIndexToCom = new Dictionary<int, string>();
                    var succeededComs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var rqtCloseComs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var failedComs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    DateTime? allReachedRqtCloseUtc = null;

                    for (int idx = 0; idx < detectedSlots.Count; idx++)
                    {
                        var mSlotCom = System.Text.RegularExpressions.Regex.Match(detectedSlots[idx].ComLabel, @"COM\d+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                        if (mSlotCom.Success)
                            slotIndexToCom[idx] = mSlotCom.Value.ToUpperInvariant();
                    }

                    string latestLog = "";
                    ulong lastWriteBytes = GetProcessWriteBytes(_activeOdinProcess);
                    DateTime lastActivityUtc = DateTime.UtcNow;
                    var idLineRegex = new System.Text.RegularExpressions.Regex(@"^<ID:(\d+)/(\d+)>\s*(.+)$");

                    // Monitor flashing progress up to 18 minutes (with 50s real-time USB I/O stall watchdog)
                    DateTime deadline = DateTime.UtcNow.AddMinutes(18);
                    while (DateTime.UtcNow < deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        await Task.Delay(350, ct);

                        if (_activeOdinProcess.HasExited)
                            throw new InvalidOperationException("Tiến trình Odin3 đã đóng bất ngờ trước khi hoàn tất!");

                        ulong curWriteBytes = GetProcessWriteBytes(_activeOdinProcess);
                        if (curWriteBytes > lastWriteBytes)
                        {
                            lastWriteBytes = curWriteBytes;
                            lastActivityUtc = DateTime.UtcNow;
                        }

                        latestLog = logHwnd != IntPtr.Zero ? GetControlText(logHwnd) : "";
                        foreach (string rawLn in latestLog.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string ln = rawLn.Trim();
                            if (ln.Length > 0 && seenLines.Add(ln))
                            {
                                lastActivityUtc = DateTime.UtcNow;
                                onLog($"[ODIN] {ln}");

                                var mId = idLineRegex.Match(ln);
                                if (mId.Success && int.TryParse(mId.Groups[1].Value, out int sIdx))
                                {
                                    string comName = "COM" + mId.Groups[2].Value;
                                    slotIndexToCom[sIdx] = comName;
                                    string detail = mId.Groups[3].Value.Trim();

                                    if (detail.Contains("RES OK", StringComparison.OrdinalIgnoreCase))
                                    {
                                        logSlotStages[sIdx] = "PASS!";
                                        succeededComs.Add(comName);
                                    }
                                    else if (detail.Contains("RQT_CLOSE", StringComparison.OrdinalIgnoreCase))
                                    {
                                        logSlotStages[sIdx] = "CLOSING...";
                                        rqtCloseComs.Add(comName);
                                        if (rqtCloseComs.Count >= targetComs.Count && allReachedRqtCloseUtc == null)
                                            allReachedRqtCloseUtc = DateTime.UtcNow;
                                    }
                                    else if (detail.Contains("FAIL", StringComparison.OrdinalIgnoreCase))
                                    {
                                        logSlotStages[sIdx] = "FAIL!";
                                        failedComs.Add(comName);
                                    }
                                    else if (detail.EndsWith(".img", StringComparison.OrdinalIgnoreCase) ||
                                             detail.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) ||
                                             detail.EndsWith(".lz4", StringComparison.OrdinalIgnoreCase))
                                    {
                                        logSlotStages[sIdx] = detail.ToUpperInvariant();
                                    }
                                    else if (detail.Contains("SetupConnection", StringComparison.OrdinalIgnoreCase))
                                    {
                                        logSlotStages[sIdx] = "HANDSHAKE";
                                    }
                                    else if (detail.Contains("Get PIT", StringComparison.OrdinalIgnoreCase))
                                    {
                                        logSlotStages[sIdx] = "READ PIT";
                                    }
                                }
                            }
                        }

                        var slots = ReadOdinSlotStatuses(mainHwnd, 8);
                        foreach (var st in slots)
                        {
                            if (logSlotStages.TryGetValue(st.SlotIndex, out string? parsedStage) &&
                                (string.IsNullOrWhiteSpace(st.StageText) ||
                                 parsedStage is "PASS!" or "FAIL!" ||
                                 parsedStage.EndsWith(".IMG", StringComparison.Ordinal) ||
                                 parsedStage.EndsWith(".LZ4", StringComparison.Ordinal)))
                            {
                                st.StageText = parsedStage;
                                if (parsedStage == "PASS!") st.ProgressPercent = 100;
                            }
                        }
                        onSlotsUpdated(slots);

                        if (latestLog.Contains("All threads completed", StringComparison.OrdinalIgnoreCase))
                        {
                            await Task.Delay(500, ct);
                            var finalSlots = ReadOdinSlotStatuses(mainHwnd, 8);
                            foreach (var st in finalSlots)
                            {
                                if (logSlotStages.TryGetValue(st.SlotIndex, out string? parsedStage))
                                {
                                    st.StageText = parsedStage;
                                    if (parsedStage == "PASS!") st.ProgressPercent = 100;
                                }
                            }
                            onSlotsUpdated(finalSlots);

                            foreach (string tc in targetComs)
                            {
                                if (!succeededComs.Contains(tc))
                                    failedComs.Add(tc);
                            }

                            bool anyFailSlot = finalSlots.Any(s =>
                                s.StageText.Contains("FAIL", StringComparison.OrdinalIgnoreCase));
                            bool zeroSucceeded = latestLog.Contains("succeed 0", StringComparison.OrdinalIgnoreCase);
                            bool hasFailedCount = !latestLog.Contains("failed 0", StringComparison.OrdinalIgnoreCase) &&
                                                  latestLog.Contains("failed ", StringComparison.OrdinalIgnoreCase);

                            bool ok = !anyFailSlot && !zeroSucceeded && !hasFailedCount && failedComs.Count == 0;

                            string summary = ok
                                ? $"✅ FLASH THÀNH CÔNG ({string.Join(", ", succeededComs.Count > 0 ? succeededComs : targetComs)})!"
                                : $"⚠️ Hoàn tất: {succeededComs.Count} thành công ({string.Join(", ", succeededComs)}), {failedComs.Count} lỗi ({string.Join(", ", failedComs)}).";

                            onLog(summary);
                            return new OdinFlashResult
                            {
                                Success = ok,
                                Summary = summary,
                                FullLog = latestLog,
                                SucceededComPorts = succeededComs.ToList(),
                                FailedOrStalledComPorts = failedComs.ToList()
                            };
                        }

                        // Fast completion if all ports already reached RQT_CLOSE (all images sent) and waited > 12s for reboot ACK
                        if (allReachedRqtCloseUtc.HasValue && (DateTime.UtcNow - allReachedRqtCloseUtc.Value).TotalSeconds >= 12)
                        {
                            foreach (string c in rqtCloseComs)
                                succeededComs.Add(c);

                            foreach (var kv in slotIndexToCom)
                            {
                                if (succeededComs.Contains(kv.Value))
                                    logSlotStages[kv.Key] = "PASS!";
                            }

                            var doneSlots = ReadOdinSlotStatuses(mainHwnd, 8);
                            foreach (var st in doneSlots)
                            {
                                if (logSlotStages.TryGetValue(st.SlotIndex, out string? ps))
                                {
                                    st.StageText = ps;
                                    if (ps == "PASS!") st.ProgressPercent = 100;
                                }
                            }
                            onSlotsUpdated(doneSlots);

                            string msgDone = $"✅ Đã ghi xong các phân vùng và đóng phiên RQT_CLOSE ({string.Join(", ", succeededComs)}).";
                            onLog(msgDone);
                            return new OdinFlashResult
                            {
                                Success = true,
                                Summary = msgDone,
                                FullLog = latestLog,
                                SucceededComPorts = succeededComs.ToList(),
                                FailedOrStalledComPorts = new List<string>()
                            };
                        }

                        // Real-Time USB Bulk Stall Watchdog:
                        // IMPORTANT: Galaxy A51 SBOOT pauses USB RX for ~60-110s right after the first super.img chunk while erasing the 6.84 GB UFS super partition!
                        // Therefore, only trigger stall recovery after 240 seconds (4 full minutes) of 0 bytes written.
                        if ((DateTime.UtcNow - lastActivityUtc).TotalSeconds >= 240)
                        {
                            var stalledList = targetComs.Where(c => !succeededComs.Contains(c)).ToList();
                            foreach (var kv in slotIndexToCom)
                            {
                                if (!succeededComs.Contains(kv.Value))
                                    logSlotStages[kv.Key] = "TREO USB!";
                            }

                            var stalledSlots = ReadOdinSlotStatuses(mainHwnd, 8);
                            foreach (var st in stalledSlots)
                            {
                                if (logSlotStages.TryGetValue(st.SlotIndex, out string? parsedStage))
                                    st.StageText = parsedStage;
                            }
                            onSlotsUpdated(stalledSlots);

                            string stallMsg =
                                $"⚠️ WATCHDOG USB: Phát hiện treo cứng truyền tải (0 MB/s suốt 4 phút) tại cổng [{string.Join(", ", stalledList)}]! " +
                                $"Đã hoàn tất trước đó: {(succeededComs.Count > 0 ? string.Join(", ", succeededComs) : "0 máy")}. Tự động giải phóng phiên Odin bị kẹt.";
                            onLog(stallMsg);

                            return new OdinFlashResult
                            {
                                Success = false,
                                StalledByUsbTimeout = true,
                                Summary = stallMsg,
                                FullLog = latestLog,
                                SucceededComPorts = succeededComs.ToList(),
                                FailedOrStalledComPorts = stalledList
                            };
                        }
                    }

                    throw new TimeoutException("Quá thời gian chờ (18 phút) khi nạp ROM qua Odin3!");
                }
                finally
                {
                    try
                    {
                        if (_activeOdinProcess != null && !_activeOdinProcess.HasExited)
                            _activeOdinProcess.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                    }
                    _activeMainHwnd = IntPtr.Zero;
                    ClearHkcuSerialComm();
                }
            }, ct);
        }

        private async Task LoadFileIntoOdinSlotAsync(
            int odinPid,
            IntPtr mainHwnd,
            string slotLabel,
            int btnCid,
            int editCid,
            int chkCid,
            string filePath,
            bool showNativeWindow,
            Action<string> onLog,
            CancellationToken ct)
        {
            IntPtr slotBtn = GetChildById(mainHwnd, btnCid);
            IntPtr slotEdit = GetChildById(mainHwnd, editCid);
            if (slotBtn == IntPtr.Zero || slotEdit == IntPtr.Zero)
                throw new InvalidOperationException($"Không tìm thấy khe {slotLabel} trên Odin3!");

            PostMessageW(slotBtn, BM_CLICK, IntPtr.Zero, IntPtr.Zero);

            // Wait for standard Win32 File Open Dialog (#32770)
            IntPtr dlgHwnd = IntPtr.Zero;
            for (int i = 0; i < 40; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(150, ct);
                foreach (var w in GetProcessTopWindows(odinPid))
                {
                    if (w.Hwnd != mainHwnd && w.ClassName == "#32770")
                    {
                        dlgHwnd = w.Hwnd;
                        break;
                    }
                }
                if (dlgHwnd != IntPtr.Zero)
                    break;
            }

            if (dlgHwnd == IntPtr.Zero)
                throw new TimeoutException($"Hộp thoại chọn file của khe {slotLabel} không phản hồi!");

            if (!showNativeWindow)
            {
                SetWindowPos(dlgHwnd, new IntPtr(1), -3200, -3200, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
            }

            IntPtr fileEdit = FindFileDialogEditControl(dlgHwnd);
            IntPtr openBtn = GetChildById(dlgHwnd, 1); // IDOK = 1
            if (fileEdit == IntPtr.Zero || openBtn == IntPtr.Zero)
                throw new InvalidOperationException($"Không tìm thấy ô nhập đường dẫn trong hộp thoại {slotLabel}!");

            SendMessageStringW(fileEdit, WM_SETTEXT, IntPtr.Zero, filePath);
            await Task.Delay(250, ct);
            PostMessageW(openBtn, BM_CLICK, IntPtr.Zero, IntPtr.Zero);

            // Wait until Odin3 finishes parsing/verifying the TAR/MD5 and populates slotEdit
            string expectedPrefix = Path.GetFileName(filePath);
            if (expectedPrefix.Length > 10)
                expectedPrefix = expectedPrefix[..10];

            for (int sec = 0; sec < 180; sec++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(500, ct);

                // Dismiss any unexpected Odin3 popup info box if it appears
                foreach (var w in GetProcessTopWindows(odinPid))
                {
                    if (w.Hwnd != mainHwnd && w.Hwnd != dlgHwnd && w.ClassName == "#32770")
                    {
                        IntPtr okPopup = GetChildById(w.Hwnd, 1);
                        if (okPopup == IntPtr.Zero) okPopup = GetChildById(w.Hwnd, 2);
                        if (okPopup != IntPtr.Zero)
                            PostMessageW(okPopup, BM_CLICK, IntPtr.Zero, IntPtr.Zero);
                    }
                }

                string curVal = GetControlText(slotEdit);
                if (!string.IsNullOrWhiteSpace(curVal) &&
                    curVal.Contains(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (chkCid > 0)
                        SetCheckboxState(GetChildById(mainHwnd, chkCid), true);
                    onLog($"✅ Đã nạp sẵn sàng khe [{slotLabel}]: {Path.GetFileName(filePath)}");
                    return;
                }
            }

            throw new TimeoutException($"Quá thời gian chờ Odin3 phân tích gói {slotLabel}: {Path.GetFileName(filePath)}");
        }

        private static List<OdinSlotStatus> ReadOdinSlotStatuses(IntPtr mainHwnd, int count)
        {
            var list = new List<OdinSlotStatus>(count);
            for (int i = 0; i < count; i++)
            {
                IntPtr comHwnd = GetChildById(mainHwnd, 1500 + i);
                IntPtr stageHwnd = GetChildById(mainHwnd, 1300 + i);
                IntPtr timerHwnd = GetChildById(mainHwnd, 1400 + i);
                IntPtr progHwnd = GetChildById(mainHwnd, 1100 + i);

                string comTxt = comHwnd != IntPtr.Zero ? GetControlText(comHwnd).Trim() : "";
                string stageTxt = stageHwnd != IntPtr.Zero ? GetControlText(stageHwnd).Trim() : "";
                string timerTxt = timerHwnd != IntPtr.Zero ? GetControlText(timerHwnd).Trim() : "";
                int pct = 0;

                if (progHwnd != IntPtr.Zero)
                {
                    int pos = (int)SendMessageW(progHwnd, PBM_GETPOS, IntPtr.Zero, IntPtr.Zero);
                    int high = (int)SendMessageW(progHwnd, PBM_GETRANGE, IntPtr.Zero, IntPtr.Zero); // wParam=0 returns high limit
                    if (high > 0 && pos >= 0)
                        pct = Math.Clamp((int)Math.Round(pos * 100.0 / high), 0, 100);
                }

                if (stageTxt.Contains("PASS", StringComparison.OrdinalIgnoreCase) ||
                    stageTxt.Contains("RESET", StringComparison.OrdinalIgnoreCase))
                {
                    pct = 100;
                }

                list.Add(new OdinSlotStatus
                {
                    SlotIndex = i,
                    ComLabel = comTxt,
                    StageText = stageTxt,
                    TimerText = timerTxt,
                    ProgressPercent = pct
                });
            }
            return list;
        }

        private static void PatchHklmToHkcuIdempotent(byte[] binary, byte[] hklmPattern, int patchOffset, string tag)
        {
            int pos = IndexOfSequence(binary, hklmPattern);
            if (pos >= 0)
            {
                binary[pos + patchOffset] = 0x01; // 0x80000002 (HKLM) -> 0x80000001 (HKCU)
                return;
            }

            byte[] alreadyPatched = (byte[])hklmPattern.Clone();
            alreadyPatched[patchOffset] = 0x01;
            if (IndexOfSequence(binary, alreadyPatched) >= 0)
                return;

            throw new InvalidDataException($"Không tìm thấy mẫu byte SERIALCOMM để cô lập cổng COM trong {tag}!");
        }

        private static int IndexOfSequence(byte[] haystack, byte[] needle)
        {
            int limit = haystack.Length - needle.Length;
            for (int i = 0; i <= limit; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) return i;
            }
            return -1;
        }

        private static void ConfigureHkcuSerialComm(IReadOnlyList<string> targetComPorts)
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(HkcuSerialCommSubKey, writable: true);
            foreach (string existing in key.GetValueNames())
            {
                key.DeleteValue(existing, throwOnMissingValue: false);
            }

            for (int i = 0; i < targetComPorts.Count; i++)
            {
                key.SetValue($@"\Device\ssudmdm{i:D4}", targetComPorts[i], RegistryValueKind.String);
            }
        }

        private static void ClearHkcuSerialComm()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(HkcuSerialCommSubKey, writable: true);
                if (key != null)
                {
                    foreach (string existing in key.GetValueNames())
                        key.DeleteValue(existing, throwOnMissingValue: false);
                }
            }
            catch
            {
            }
        }

        private static void KillExistingIsolatedProcesses(string runtimeDir)
        {
            foreach (string procName in new[] { "Odin3_Isolated", "Odin3 v3.14.1" })
            {
                foreach (var p in Process.GetProcessesByName(procName))
                {
                    try
                    {
                        string? modPath = null;
                        try { modPath = p.MainModule?.FileName; } catch { }
                        if (modPath == null ||
                            modPath.StartsWith(runtimeDir, StringComparison.OrdinalIgnoreCase) ||
                            procName == "Odin3_Isolated")
                        {
                            p.Kill(entireProcessTree: true);
                            p.WaitForExit(1500);
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
        }

        #region Win32 Window Automation Helpers

        private const uint WM_SETTEXT = 0x000C;
        private const uint WM_GETTEXT = 0x000D;
        private const uint WM_GETTEXTLENGTH = 0x000E;
        private const uint BM_GETCHECK = 0x00F0;
        private const uint BM_SETCHECK = 0x00F1;
        private const uint BM_CLICK = 0x00F5;
        private const uint PBM_GETRANGE = 0x0407;
        private const uint PBM_GETPOS = 0x0408;

        private const int SW_RESTORE = 9;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS lpIoCounters);

        private static ulong GetProcessWriteBytes(Process proc)
        {
            try
            {
                if (!proc.HasExited && GetProcessIoCounters(proc.Handle, out IO_COUNTERS io))
                    return io.WriteTransferCount;
            }
            catch
            {
            }
            return 0;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern int GetDlgCtrlID(IntPtr hwndCtl);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessageBufferW(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessageStringW(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private static string GetClassNameStr(IntPtr hWnd)
        {
            var sb = new StringBuilder(256);
            GetClassNameW(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static string GetControlText(IntPtr hWnd)
        {
            int len = (int)SendMessageW(hWnd, WM_GETTEXTLENGTH, IntPtr.Zero, IntPtr.Zero);
            int cap = Math.Max(len + 8, 1024);
            if (cap > 262144) cap = 262144;
            var sb = new StringBuilder(cap);
            SendMessageBufferW(hWnd, WM_GETTEXT, new IntPtr(cap), sb);
            if (sb.Length == 0)
                GetWindowTextW(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        private static List<(IntPtr Hwnd, string ClassName, string Title)> GetProcessTopWindows(int pid)
        {
            var list = new List<(IntPtr, string, string)>();
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint wpid);
                if (wpid == (uint)pid)
                {
                    list.Add((hwnd, GetClassNameStr(hwnd), GetControlText(hwnd)));
                }
                return true;
            }, IntPtr.Zero);
            return list;
        }

        private static IntPtr GetChildById(IntPtr parent, int targetId)
        {
            IntPtr found = IntPtr.Zero;
            EnumChildWindows(parent, (chwnd, _) =>
            {
                if (GetDlgCtrlID(chwnd) == targetId)
                {
                    found = chwnd;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static IntPtr FindFileDialogEditControl(IntPtr dlgHwnd)
        {
            IntPtr fallback = IntPtr.Zero;
            IntPtr exact = IntPtr.Zero;
            EnumChildWindows(dlgHwnd, (chwnd, _) =>
            {
                if (GetClassNameStr(chwnd) == "Edit")
                {
                    if (fallback == IntPtr.Zero) fallback = chwnd;
                    if (GetDlgCtrlID(chwnd) == 1148)
                    {
                        exact = chwnd;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            return exact != IntPtr.Zero ? exact : fallback;
        }

        private static void SetCheckboxState(IntPtr chkHwnd, bool shouldCheck)
        {
            if (chkHwnd == IntPtr.Zero) return;
            int cur = (int)SendMessageW(chkHwnd, BM_GETCHECK, IntPtr.Zero, IntPtr.Zero);
            int target = shouldCheck ? 1 : 0;
            if (cur != target)
            {
                SendMessageW(chkHwnd, BM_SETCHECK, new IntPtr(target), IntPtr.Zero);
            }
        }

        #endregion
    }
}
