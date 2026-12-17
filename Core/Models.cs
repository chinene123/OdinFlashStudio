using System;
using System.Collections.Generic;

namespace OdinFlashStudio.Core
{
    public enum DeviceConnectionMode
    {
        AdbAndroid,
        AdbRecovery,
        AdbSideload,
        AdbUnauthorized,
        AdbOffline,
        OdinDownload
    }

    public sealed class PhoneDeviceInfo
    {
        public string UniqueKey { get; set; } = "";
        public bool IsSelected { get; set; }
        public string Serial { get; set; } = "";
        public DeviceConnectionMode Mode { get; set; } = DeviceConnectionMode.AdbAndroid;
        public string Model { get; set; } = "";
        public string Product { get; set; } = "";
        public string DeviceCodename { get; set; } = "";
        public string DownloadComPort { get; set; } = "";
        public string NormalModemComPort { get; set; } = "";
        public string UsbLocationPath { get; set; } = "";
        public string UsbHubPortLabel { get; set; } = "";
        public string UsbVidPid { get; set; } = "";
        public string TransportId { get; set; } = "";

        public bool IsInDownloadMode =>
            Mode == DeviceConnectionMode.OdinDownload && !string.IsNullOrWhiteSpace(DownloadComPort);

        public bool CanSendAdbRebootDownload =>
            (Mode == DeviceConnectionMode.AdbAndroid || Mode == DeviceConnectionMode.AdbRecovery)
            && !string.IsNullOrWhiteSpace(Serial);

        public string ModeDisplayText => Mode switch
        {
            DeviceConnectionMode.OdinDownload => "DOWNLOAD (ODIN)",
            DeviceConnectionMode.AdbAndroid => "ANDROID (ADB)",
            DeviceConnectionMode.AdbRecovery => "RECOVERY (ADB)",
            DeviceConnectionMode.AdbSideload => "SIDELOAD (ADB)",
            DeviceConnectionMode.AdbUnauthorized => "CHƯA CHO PHÉP ADB",
            DeviceConnectionMode.AdbOffline => "ADB OFFLINE",
            _ => Mode.ToString()
        };

        public string ComDisplayText
        {
            get
            {
                if (IsInDownloadMode)
                    return $"⚡ {DownloadComPort} (Odin)";
                if (!string.IsNullOrWhiteSpace(NormalModemComPort))
                    return $"Modem {NormalModemComPort}";
                return "ADB Only";
            }
        }

        public string ModelDisplayText
        {
            get
            {
                string m = string.IsNullOrWhiteSpace(Model) ? "Samsung Device" : Model.Replace('_', '-');
                if (!string.IsNullOrWhiteSpace(Product) && !m.Contains(Product, StringComparison.OrdinalIgnoreCase))
                    return $"{m} ({Product})";
                return m;
            }
        }
    }

    public sealed class TarPartitionEntry
    {
        public int Index { get; set; }
        public string FileName { get; set; } = "";
        public string PartitionName { get; set; } = "";
        public string SlotHint { get; set; } = "AP";
        public long CompressedSize { get; set; }
        public long? UncompressedSize { get; set; }
        public bool IsLz4 { get; set; }

        public static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
            if (bytes >= 1024L * 1024)
                return $"{bytes / (1024.0 * 1024):F2} MB";
            if (bytes >= 1024L)
                return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }
    }

    public sealed class OdinFlashRequest
    {
        public string? BlPath { get; set; }
        public string? ApPath { get; set; }
        public string? CpPath { get; set; }
        public string? CscPath { get; set; }
        public string? UserDataPath { get; set; }
        public string? PitPath { get; set; }

        public bool AutoReboot { get; set; } = true;
        public bool FResetTime { get; set; } = true;
        public bool NandErase { get; set; } = false;
        public bool RePartition { get; set; } = false;
        public bool ShowNativeOdinWindow { get; set; } = false;

        public List<string> TargetComPorts { get; set; } = new();
    }

    public sealed class OdinSlotStatus
    {
        public int SlotIndex { get; set; }
        public string ComLabel { get; set; } = "";
        public string StageText { get; set; } = "";
        public string TimerText { get; set; } = "";
        public int ProgressPercent { get; set; }
    }
}
