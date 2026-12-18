using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OdinFlashStudio.Core;

namespace OdinFlashStudio.UI
{
    public sealed class MainForm : Form
    {
        private const string DefaultExampleRomPath = @"D:\ROM_MK\Shi_2.0.0\ShiChanger-a51-11.0-Shi2.0.0-odin.tar";
        private const int WM_DEVICECHANGE = 0x0219;

        // Core services
        private readonly AdbService _adb = new();
        private readonly UsbTopologyScanner _usbScanner = new();
        private readonly OdinEngineController _odinEngine = new();
        private readonly OtaUpdaterService _ota = new();
        private OtaReleaseInfo? _cachedOtaRelease;

        // State
        private List<PhoneDeviceInfo> _allDevices = new();
        private readonly HashSet<string> _selectedKeys = new(StringComparer.OrdinalIgnoreCase);
        private bool _isScanning;
        private bool _isBusyFlashingOrRebooting;
        private bool _suppressGridEvents;
        private CancellationTokenSource? _activeJobCts;
        private DateTime _lastUsbEventRefreshUtc = DateTime.MinValue;

        // Palette (Odin3 Pro Dark Theme)
        private static readonly Color BgRoot = Color.FromArgb(15, 18, 25);
        private static readonly Color BgCard = Color.FromArgb(23, 27, 38);
        private static readonly Color BgHeader = Color.FromArgb(30, 36, 51);
        private static readonly Color BgInput = Color.FromArgb(16, 20, 29);
        private static readonly Color BorderSubtle = Color.FromArgb(48, 57, 79);
        private static readonly Color AccentOdinCyan = Color.FromArgb(14, 165, 233);
        private static readonly Color AccentOdinBlue = Color.FromArgb(37, 99, 235);
        private static readonly Color AccentDownloadAmber = Color.FromArgb(217, 119, 6);
        private static readonly Color AccentPassGreen = Color.FromArgb(22, 163, 74);
        private static readonly Color AccentFailRed = Color.FromArgb(220, 38, 38);
        private static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
        private static readonly Color TextMuted = Color.FromArgb(148, 163, 184);

        // UI Controls - Top ID:COM Slot Strip
        private Button _btnOtaHeader = null!;
        private Label _lblGlobalBanner = null!;
        private readonly SlotCardWidgets[] _slotCards = new SlotCardWidgets[8];

        // UI Controls - Left Device Selector
        private TextBox _txtSearchDevice = null!;
        private CheckBox _chkOnlyDownloadMode = null!;
        private CheckBox _chkAutoWatchUsb = null!;
        private Button _btnScanDevices = null!;
        private Button _btnSelectAll = null!;
        private Button _btnClearSelect = null!;
        private Button _btnDownloadBootTop = null!;
        private Button _btnRebootNormal = null!;
        private DataGridView _dgvDevices = null!;
        private Label _lblDeviceSummary = null!;

        // UI Controls - Right Odin Firmware Slots & Tabs
        private readonly Dictionary<string, FirmwareSlotRow> _fwRows = new(StringComparer.OrdinalIgnoreCase);
        private ComboBox _cmbMaxConcurrent = null!;
        private Label _lblRomQuickInfo = null!;
        private CheckBox _chkHybridSuperMode = null!;
        private TabControl _tabRightBottom = null!;
        private RichTextBox _rtbLog = null!;
        private DataGridView _dgvTarEntries = null!;
        private Label _lblTarSummary = null!;

        // Options Tab Controls
        private CheckBox _chkAutoReboot = null!;
        private CheckBox _chkFResetTime = null!;
        private CheckBox _chkAutoRebootAdbBeforeStart = null!;
        private CheckBox _chkNandErase = null!;
        private CheckBox _chkRePartition = null!;
        private CheckBox _chkShowNativeOdin = null!;
        private TextBox _txtPitPath = null!;
        private TextBox _txtAdbPath = null!;

        // Bottom Odin Action Buttons
        private Button _btnBottomDownloadBoot = null!;
        private Button _btnStartFlash = null!;
        private Button _btnResetOdin = null!;
        private Button _btnToggleOdinWindow = null!;
        private Button _btnAbortJob = null!;

        // Auto-watch timer
        private System.Windows.Forms.Timer _watchTimer = null!;

        private sealed class SlotCardWidgets
        {
            public Panel Container = null!;
            public Label StageLabel = null!;
            public Label TimerLabel = null!;
            public Panel ProgressTrack = null!;
            public Panel ProgressFill = null!;
            public Label ComBadge = null!;
            public int ProgressPercent;
        }

        private sealed class FirmwareSlotRow
        {
            public string SlotName = "";
            public CheckBox EnabledCheck = null!;
            public Button SlotButton = null!;
            public TextBox PathTextBox = null!;
            public Button ClearButton = null!;
        }

        public MainForm()
        {
            BuildUi();
            SetupAutoWatchTimer();

            Shown += async (_, _) =>
            {
                TryPreloadExampleRom();
                await RefreshDeviceListAsync(logActivity: true);
                _ = CheckOtaSilentlyOnStartupAsync();
            };

            FormClosing += (_, _) =>
            {
                _watchTimer?.Stop();
                _activeJobCts?.Cancel();
                _odinEngine.AbortActiveFlash();
            };
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_DEVICECHANGE && !_isBusyFlashingOrRebooting && _chkAutoWatchUsb != null && _chkAutoWatchUsb.Checked)
            {
                if ((DateTime.UtcNow - _lastUsbEventRefreshUtc).TotalMilliseconds > 900)
                {
                    _lastUsbEventRefreshUtc = DateTime.UtcNow;
                    _ = DelayedUsbRefreshAsync();
                }
            }
        }

        private async Task DelayedUsbRefreshAsync()
        {
            await Task.Delay(650);
            if (!IsDisposed && !_isBusyFlashingOrRebooting)
                await RefreshDeviceListAsync(logActivity: false);
        }

        private void SetupAutoWatchTimer()
        {
            _watchTimer = new System.Windows.Forms.Timer { Interval = 2800 };
            _watchTimer.Tick += async (_, _) =>
            {
                if (_chkAutoWatchUsb.Checked && !_isBusyFlashingOrRebooting && !_isScanning)
                {
                    await RefreshDeviceListAsync(logActivity: false);
                }
            };
            _watchTimer.Start();
        }

        private void BuildUi()
        {
            string curVer = OtaUpdaterService.GetCurrentVersionString();
            Text = $"Odin3 Multi-Device Flash Studio v{curVer} — Chọn Thiết Bị, Download Boot & GitHub OTA";
            Size = new Size(1460, 900);
            MinimumSize = new Size(1220, 760);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgRoot;
            ForeColor = TextPrimary;
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular);

            // ===================== 1. TOP PANEL: HEADER + 8 ODIN ID:COM SLOTS =====================
            var pnlTop = new Panel
            {
                Dock = DockStyle.Top,
                Height = 148,
                Padding = new Padding(12, 8, 12, 8),
                BackColor = BgCard
            };

            var pnlHeaderBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 32
            };

            var lblTitle = new Label
            {
                Text = $"⚡ ODIN3 MULTI-DEVICE STUDIO v{curVer}",
                Font = new Font("Segoe UI", 11.8f, FontStyle.Bold),
                ForeColor = Color.FromArgb(125, 211, 252),
                AutoSize = true,
                Location = new Point(2, 3)
            };

            var lblSub = new Label
            {
                Text = "Cô lập cổng COM • Chọn từng máy trên Hub 20+ cổng • Download Boot & OTA GitHub",
                Font = new Font("Segoe UI", 8.8f, FontStyle.Regular),
                ForeColor = TextMuted,
                AutoSize = true,
                Location = new Point(358, 7)
            };

            _btnOtaHeader = MakeFlatButton($"☁️ OTA v{curVer}", new Size(176, 26), Color.FromArgb(30, 58, 95), bold: true);
            _btnOtaHeader.Font = new Font("Segoe UI", 8.7f, FontStyle.Bold);
            _btnOtaHeader.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnOtaHeader.Location = new Point(pnlTop.Width - 420, 2);
            _btnOtaHeader.Click += async (_, _) => await CheckAndOpenOtaDialogAsync();

            _lblGlobalBanner = new Label
            {
                Text = "READY / SẴN SÀNG",
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(30, 64, 175),
                TextAlign = ContentAlignment.MiddleCenter,
                Size = new Size(206, 26),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(pnlTop.Width - 236, 2)
            };

            pnlHeaderBar.Controls.Add(lblTitle);
            pnlHeaderBar.Controls.Add(lblSub);
            pnlHeaderBar.Controls.Add(_btnOtaHeader);
            pnlHeaderBar.Controls.Add(_lblGlobalBanner);

            var tblSlots = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 8,
                RowCount = 1,
                Padding = new Padding(0, 4, 0, 0)
            };
            for (int i = 0; i < 8; i++)
            {
                tblSlots.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 12.5f));
                var card = CreateOdinSlotCard(i);
                _slotCards[i] = card;
                tblSlots.Controls.Add(card.Container, i, 0);
            }

            pnlTop.Controls.Add(tblSlots);
            pnlTop.Controls.Add(pnlHeaderBar);

            // ===================== 2. MAIN SPLIT CONTAINER =====================
            var splitMain = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 8,
                BackColor = BgRoot,
                Padding = new Padding(10, 6, 10, 10)
            };

            // Configure safe SplitterDistance once layout initializes
            Shown += (_, _) =>
            {
                try
                {
                    splitMain.Panel1MinSize = 520;
                    splitMain.Panel2MinSize = 520;
                    splitMain.SplitterDistance = Math.Max(560, (int)(splitMain.Width * 0.51));
                }
                catch
                {
                }
            };

            BuildLeftDevicePanel(splitMain.Panel1);
            BuildRightOdinPanel(splitMain.Panel2);

            Controls.Add(splitMain);
            Controls.Add(pnlTop);
        }

        private SlotCardWidgets CreateOdinSlotCard(int slotIndex)
        {
            var box = new Panel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(3, 2, 3, 2),
                BackColor = BgInput,
                Padding = new Padding(5)
            };
            box.Paint += (_, e) =>
            {
                using var pen = new Pen(BorderSubtle, 1);
                e.Graphics.DrawRectangle(pen, 0, 0, box.Width - 1, box.Height - 1);
            };

            var lblStage = new Label
            {
                Text = $"SLOT {slotIndex}",
                Dock = DockStyle.Top,
                Height = 26,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = TextMuted,
                BackColor = Color.FromArgb(26, 32, 46)
            };

            var lblTimer = new Label
            {
                Text = "00:00",
                Dock = DockStyle.Top,
                Height = 17,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Consolas", 8.2f, FontStyle.Regular),
                ForeColor = TextMuted
            };

            var progTrack = new Panel
            {
                Dock = DockStyle.Top,
                Height = 10,
                BackColor = Color.FromArgb(30, 37, 52),
                Margin = new Padding(0, 2, 0, 2)
            };
            var progFill = new Panel
            {
                Dock = DockStyle.Left,
                Width = 0,
                BackColor = AccentOdinCyan
            };
            progTrack.Controls.Add(progFill);

            var lblCom = new Label
            {
                Text = $"ID:COM [{slotIndex}]",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 8.6f, FontStyle.Bold),
                ForeColor = Color.FromArgb(100, 116, 139),
                BackColor = Color.FromArgb(20, 24, 34)
            };

            var w = new SlotCardWidgets
            {
                Container = box,
                StageLabel = lblStage,
                TimerLabel = lblTimer,
                ProgressTrack = progTrack,
                ProgressFill = progFill,
                ComBadge = lblCom
            };

            progTrack.SizeChanged += (_, _) =>
            {
                w.ProgressFill.Width = (int)Math.Round(progTrack.Width * (w.ProgressPercent / 100.0));
            };

            box.Controls.Add(lblCom);
            box.Controls.Add(progTrack);
            box.Controls.Add(lblTimer);
            box.Controls.Add(lblStage);
            return w;
        }

        private void BuildLeftDevicePanel(SplitterPanel parent)
        {
            var card = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = BgCard,
                Padding = new Padding(10)
            };

            // Section Title + Filter Row
            var pnlHeader = new Panel
            {
                Dock = DockStyle.Top,
                Height = 66
            };

            var lblSec = new Label
            {
                Text = "1. CHỌN THIẾT BỊ KẾT NỐI (ADB / ODIN DOWNLOAD MODE)",
                UseMnemonic = false,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(125, 211, 252),
                AutoSize = true,
                Location = new Point(0, 2)
            };

            _chkAutoWatchUsb = new CheckBox
            {
                Text = "⚡ Tự theo dõi USB",
                Checked = true,
                AutoSize = true,
                ForeColor = Color.FromArgb(134, 239, 172),
                Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(card.Width - 155, 2)
            };

            var lblSearch = new Label
            {
                Text = "🔍 Lọc:",
                AutoSize = true,
                ForeColor = TextMuted,
                Location = new Point(0, 36)
            };

            _txtSearchDevice = new TextBox
            {
                Location = new Point(52, 33),
                Width = 220,
                BackColor = BgInput,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                PlaceholderText = "Serial, Model, COM, Hub..."
            };
            _txtSearchDevice.TextChanged += (_, _) => RenderDeviceGrid();

            _chkOnlyDownloadMode = new CheckBox
            {
                Text = "Chỉ hiện máy ở Download Mode",
                AutoSize = true,
                ForeColor = TextPrimary,
                Location = new Point(284, 35)
            };
            _chkOnlyDownloadMode.CheckedChanged += (_, _) => RenderDeviceGrid();

            pnlHeader.Controls.Add(lblSec);
            pnlHeader.Controls.Add(_chkAutoWatchUsb);
            pnlHeader.Controls.Add(lblSearch);
            pnlHeader.Controls.Add(_txtSearchDevice);
            pnlHeader.Controls.Add(_chkOnlyDownloadMode);

            // Action Toolbar (Responsive 5-column TableLayoutPanel: Scan, Select All, Clear, DOWNLOAD BOOT, Reboot)
            var pnlToolbar = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 42,
                ColumnCount = 5,
                RowCount = 1,
                Padding = new Padding(0, 2, 0, 5)
            };
            pnlToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 19f));
            pnlToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 17f));
            pnlToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 14f));
            pnlToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31f));
            pnlToolbar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 19f));

            _btnScanDevices = MakeFlatButton("🔄 Quét Máy", new Size(100, 33), AccentOdinBlue, bold: true);
            _btnScanDevices.Dock = DockStyle.Fill;
            _btnScanDevices.Margin = new Padding(0, 0, 4, 0);
            _btnScanDevices.Click += async (_, _) => await RefreshDeviceListAsync(logActivity: true);

            _btnSelectAll = MakeFlatButton("☑️ Chọn Hết", new Size(100, 33), Color.FromArgb(51, 65, 85));
            _btnSelectAll.Dock = DockStyle.Fill;
            _btnSelectAll.Margin = new Padding(2, 0, 4, 0);
            _btnSelectAll.Click += (_, _) => SetAllVisibleSelection(true);

            _btnClearSelect = MakeFlatButton("⬜ Bỏ Chọn", new Size(90, 33), Color.FromArgb(51, 65, 85));
            _btnClearSelect.Dock = DockStyle.Fill;
            _btnClearSelect.Margin = new Padding(2, 0, 4, 0);
            _btnClearSelect.Click += (_, _) => SetAllVisibleSelection(false);

            _btnDownloadBootTop = MakeFlatButton("⬇️ DOWNLOAD BOOT", new Size(180, 33), AccentDownloadAmber, bold: true);
            _btnDownloadBootTop.Dock = DockStyle.Fill;
            _btnDownloadBootTop.Margin = new Padding(2, 0, 4, 0);
            _btnDownloadBootTop.Click += async (_, _) => await RebootSelectedDevicesToDownloadBootAsync();

            _btnRebootNormal = MakeFlatButton("🔁 Reboot ADB", new Size(110, 33), Color.FromArgb(71, 85, 105));
            _btnRebootNormal.Dock = DockStyle.Fill;
            _btnRebootNormal.Margin = new Padding(2, 0, 0, 0);
            _btnRebootNormal.Click += async (_, _) => await RebootSelectedAdbDevicesNormalAsync();

            pnlToolbar.Controls.Add(_btnScanDevices, 0, 0);
            pnlToolbar.Controls.Add(_btnSelectAll, 1, 0);
            pnlToolbar.Controls.Add(_btnClearSelect, 2, 0);
            pnlToolbar.Controls.Add(_btnDownloadBootTop, 3, 0);
            pnlToolbar.Controls.Add(_btnRebootNormal, 4, 0);

            // Footer summary bar
            _lblDeviceSummary = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 28,
                Text = "Đang khởi tạo danh sách thiết bị...",
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                ForeColor = Color.FromArgb(186, 230, 253),
                BackColor = BgHeader,
                Padding = new Padding(8, 0, 8, 0)
            };

            // Device DataGridView
            _dgvDevices = new DataGridView
            {
                Dock = DockStyle.Fill,
                BackgroundColor = BgInput,
                BorderStyle = BorderStyle.FixedSingle,
                GridColor = Color.FromArgb(35, 43, 61),
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                MultiSelect = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                EnableHeadersVisualStyles = false
            };
            EnableDoubleBuffering(_dgvDevices);
            StyleGrid(_dgvDevices);

            var colCheck = new DataGridViewCheckBoxColumn
            {
                Name = "Selected",
                HeaderText = "Chọn",
                FillWeight = 9,
                MinimumWidth = 46,
                ReadOnly = false
            };
            var colMode = new DataGridViewTextBoxColumn
            {
                Name = "Mode",
                HeaderText = "Chế Độ",
                FillWeight = 19,
                ReadOnly = true
            };
            var colSerial = new DataGridViewTextBoxColumn
            {
                Name = "Serial",
                HeaderText = "Serial / ID",
                FillWeight = 21,
                ReadOnly = true
            };
            var colModel = new DataGridViewTextBoxColumn
            {
                Name = "Model",
                HeaderText = "Model / ROM",
                FillWeight = 28,
                ReadOnly = true
            };
            var colCom = new DataGridViewTextBoxColumn
            {
                Name = "ComPort",
                HeaderText = "Cổng Odin (ID:COM)",
                FillWeight = 20,
                ReadOnly = true
            };
            var colHub = new DataGridViewTextBoxColumn
            {
                Name = "UsbHub",
                HeaderText = "Vị Trí USB",
                FillWeight = 17,
                ReadOnly = true
            };

            _dgvDevices.Columns.AddRange(colCheck, colMode, colSerial, colModel, colCom, colHub);

            _dgvDevices.CurrentCellDirtyStateChanged += (_, _) =>
            {
                if (_dgvDevices.IsCurrentCellDirty)
                    _dgvDevices.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };

            _dgvDevices.CellValueChanged += (_, e) =>
            {
                if (_suppressGridEvents || e.RowIndex < 0 || e.ColumnIndex != 0)
                    return;

                if (_dgvDevices.Rows[e.RowIndex].Tag is PhoneDeviceInfo dev)
                {
                    bool isChecked = Convert.ToBoolean(_dgvDevices.Rows[e.RowIndex].Cells[0].Value);
                    SetDeviceSelected(dev, isChecked);
                    UpdateDeviceSummaryAndOdinSlots();
                }
            };

            _dgvDevices.CellDoubleClick += (_, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex == 0) return;
                if (_dgvDevices.Rows[e.RowIndex].Tag is PhoneDeviceInfo dev)
                {
                    bool next = !dev.IsSelected;
                    _suppressGridEvents = true;
                    _dgvDevices.Rows[e.RowIndex].Cells[0].Value = next;
                    _suppressGridEvents = false;
                    SetDeviceSelected(dev, next);
                    UpdateDeviceSummaryAndOdinSlots();
                }
            };

            card.Controls.Add(_dgvDevices);
            card.Controls.Add(_lblDeviceSummary);
            card.Controls.Add(pnlToolbar);
            card.Controls.Add(pnlHeader);
            parent.Controls.Add(card);
        }

        private void BuildRightOdinPanel(SplitterPanel parent)
        {
            var card = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = BgCard,
                Padding = new Padding(10)
            };

            // Top: Firmware Slots Panel (BL, AP, CP, CSC, USERDATA)
            var pnlFiles = new Panel
            {
                Dock = DockStyle.Top,
                Height = 278
            };

            var lblFwHeader = new Label
            {
                Text = "2. GÓI ROM ODIN (.TAR)",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = Color.FromArgb(125, 211, 252),
                AutoSize = true,
                Location = new Point(0, 3)
            };

            var lblWave = new Label
            {
                Text = "Luồng:",
                AutoSize = true,
                ForeColor = Color.FromArgb(253, 224, 71),
                Font = new Font("Segoe UI", 8.6f, FontStyle.Bold),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(pnlFiles.Width - 382, 5)
            };

            _cmbMaxConcurrent = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = BgInput,
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                Size = new Size(148, 25),
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Location = new Point(pnlFiles.Width - 332, 1)
            };
            _cmbMaxConcurrent.Items.AddRange(new object[]
            {
                "1 máy / đợt (An toàn Box)",
                "2 máy / đợt",
                "3 máy / đợt",
                "4 máy / đợt",
                "5 máy / đợt",
                "8 máy / đợt"
            });
            _cmbMaxConcurrent.SelectedIndex = 0; // Default: 1 máy / đợt (ổn định tuyệt đối không sập chip Hub USB 2.0 Box 20 cổng)

            var btnLoadExample = MakeFlatButton("⭐ ROM Ví Dụ (Shi 2.0.0)", new Size(176, 27), Color.FromArgb(30, 64, 175));
            btnLoadExample.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            btnLoadExample.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnLoadExample.Location = new Point(pnlFiles.Width - 178, 0);
            btnLoadExample.Click += (_, _) =>
            {
                if (File.Exists(DefaultExampleRomPath))
                {
                    AssignFirmwareSlotFile("AP", DefaultExampleRomPath, logLoad: true);
                }
                else
                {
                    MessageBox.Show(
                        $"Không tìm thấy file ROM ví dụ tại:\n{DefaultExampleRomPath}",
                        "Không tìm thấy file",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            };

            var tblFw = new TableLayoutPanel
            {
                Location = new Point(0, 32),
                Size = new Size(pnlFiles.Width, 190),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ColumnCount = 4,
                RowCount = 5
            };
            tblFw.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 30));
            tblFw.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
            tblFw.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            tblFw.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));

            string[] slotNames = { "BL", "AP", "CP", "CSC", "USERDATA" };
            for (int i = 0; i < slotNames.Length; i++)
            {
                tblFw.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
                string sName = slotNames[i];

                var chk = new CheckBox
                {
                    AutoSize = true,
                    Anchor = AnchorStyles.None,
                    Checked = false
                };

                var btnSlot = MakeFlatButton(sName, new Size(88, 30), sName == "AP" ? AccentOdinBlue : Color.FromArgb(51, 65, 85), bold: true);
                btnSlot.Anchor = AnchorStyles.Left | AnchorStyles.Right;
                btnSlot.Click += (_, _) => BrowseForFirmwareSlot(sName);

                var txtPath = new TextBox
                {
                    Dock = DockStyle.Fill,
                    Margin = new Padding(4, 6, 4, 4),
                    ReadOnly = true,
                    BackColor = BgInput,
                    ForeColor = TextPrimary,
                    BorderStyle = BorderStyle.FixedSingle,
                    AllowDrop = true,
                    PlaceholderText = $"Chọn hoặc kéo thả file {sName} (.tar / .tar.md5)..."
                };
                EnableFileDragDrop(txtPath, sName);

                var btnClr = MakeFlatButton("✖", new Size(30, 30), Color.FromArgb(63, 33, 43));
                btnClr.Anchor = AnchorStyles.None;
                btnClr.Click += (_, _) => ClearFirmwareSlot(sName);

                tblFw.Controls.Add(chk, 0, i);
                tblFw.Controls.Add(btnSlot, 1, i);
                tblFw.Controls.Add(txtPath, 2, i);
                tblFw.Controls.Add(btnClr, 3, i);

                _fwRows[sName] = new FirmwareSlotRow
                {
                    SlotName = sName,
                    EnabledCheck = chk,
                    SlotButton = btnSlot,
                    PathTextBox = txtPath,
                    ClearButton = btnClr
                };
            }

            _lblRomQuickInfo = new Label
            {
                Location = new Point(2, 225),
                Size = new Size(pnlFiles.Width - 4, 21),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = Color.FromArgb(134, 239, 172),
                Font = new Font("Segoe UI", 8.8f, FontStyle.Regular),
                Text = "Chưa nạp gói ROM."
            };

            _chkHybridSuperMode = new CheckBox
            {
                Location = new Point(4, 249),
                AutoSize = true,
                Checked = true,
                ForeColor = Color.FromArgb(253, 224, 71),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Text = "⚡ Chế độ Hybrid (Odin 6s + Recovery Super — Trị dứt điểm main Box treo 12% super.img)"
            };

            pnlFiles.Controls.Add(lblFwHeader);
            pnlFiles.Controls.Add(lblWave);
            pnlFiles.Controls.Add(_cmbMaxConcurrent);
            pnlFiles.Controls.Add(btnLoadExample);
            pnlFiles.Controls.Add(tblFw);
            pnlFiles.Controls.Add(_lblRomQuickInfo);
            pnlFiles.Controls.Add(_chkHybridSuperMode);

            // Bottom Big Odin Action Bar
            var pnlActions = new TableLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 58,
                ColumnCount = 5,
                RowCount = 1,
                Padding = new Padding(0, 8, 0, 0)
            };
            pnlActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 27f)); // Download Boot
            pnlActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 31f)); // START
            pnlActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 14f)); // RESET
            pnlActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 15f)); // ODIN3 WINDOW
            pnlActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 13f)); // ABORT

            _btnBottomDownloadBoot = MakeFlatButton("⬇️ DOWNLOAD BOOT", new Size(100, 46), AccentDownloadAmber, bold: true);
            _btnBottomDownloadBoot.Dock = DockStyle.Fill;
            _btnBottomDownloadBoot.Margin = new Padding(0, 0, 5, 0);
            _btnBottomDownloadBoot.Click += async (_, _) => await RebootSelectedDevicesToDownloadBootAsync();

            _btnStartFlash = MakeFlatButton("🚀 START (FLASH ROM)", new Size(100, 46), AccentPassGreen, bold: true);
            _btnStartFlash.Font = new Font("Segoe UI", 10.5f, FontStyle.Bold);
            _btnStartFlash.Dock = DockStyle.Fill;
            _btnStartFlash.Margin = new Padding(3, 0, 5, 0);
            _btnStartFlash.Click += async (_, _) => await StartOdinFlashWorkflowAsync();

            _btnResetOdin = MakeFlatButton("🔄 RESET", new Size(80, 46), Color.FromArgb(51, 65, 85), bold: true);
            _btnResetOdin.Dock = DockStyle.Fill;
            _btnResetOdin.Margin = new Padding(3, 0, 5, 0);
            _btnResetOdin.Click += (_, _) => ResetUiState();

            _btnToggleOdinWindow = MakeFlatButton("👁️ ODIN3 GỐC", new Size(80, 46), Color.FromArgb(51, 65, 85));
            _btnToggleOdinWindow.Dock = DockStyle.Fill;
            _btnToggleOdinWindow.Margin = new Padding(3, 0, 5, 0);
            _btnToggleOdinWindow.Click += (_, _) =>
            {
                _chkShowNativeOdin.Checked = !_chkShowNativeOdin.Checked;
                _odinEngine.SetNativeWindowVisibility(_chkShowNativeOdin.Checked);
                AppendLog(_chkShowNativeOdin.Checked
                    ? "👁️ Đã bật hiển thị cửa sổ Odin3 gốc."
                    : "🙈 Đã ẩn cửa sổ Odin3 gốc chạy nền.");
            };

            _btnAbortJob = MakeFlatButton("⛔ DỪNG", new Size(70, 46), AccentFailRed, bold: true);
            _btnAbortJob.Dock = DockStyle.Fill;
            _btnAbortJob.Margin = new Padding(3, 0, 0, 0);
            _btnAbortJob.Enabled = false;
            _btnAbortJob.Click += (_, _) =>
            {
                _activeJobCts?.Cancel();
                _odinEngine.AbortActiveFlash();
                AppendLog("⛔ Người dùng đã gửi yêu cầu dừng tác vụ!");
            };

            pnlActions.Controls.Add(_btnBottomDownloadBoot, 0, 0);
            pnlActions.Controls.Add(_btnStartFlash, 1, 0);
            pnlActions.Controls.Add(_btnResetOdin, 2, 0);
            pnlActions.Controls.Add(_btnToggleOdinWindow, 3, 0);
            pnlActions.Controls.Add(_btnAbortJob, 4, 0);

            // Middle Tabs: Log | TAR Partition Details | Options & PIT
            _tabRightBottom = new TabControl
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 9.2f, FontStyle.Regular)
            };

            var tabLog = new TabPage("📜 Nhật Ký Odin (Log)") { BackColor = BgCard, Padding = new Padding(4) };
            _rtbLog = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = Color.FromArgb(11, 14, 20),
                ForeColor = Color.FromArgb(226, 232, 240),
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9.4f, FontStyle.Regular),
                HideSelection = false
            };
            tabLog.Controls.Add(_rtbLog);

            var tabTar = new TabPage("📦 Chi Tiết Phân Vùng ROM (.tar)") { BackColor = BgCard, Padding = new Padding(4) };
            BuildTarInspectorTab(tabTar);

            var tabOptions = new TabPage("⚙️ Tùy Chọn Odin (Options & PIT)") { BackColor = BgCard, Padding = new Padding(10) };
            BuildOptionsTab(tabOptions);

            _tabRightBottom.TabPages.Add(tabLog);
            _tabRightBottom.TabPages.Add(tabTar);
            _tabRightBottom.TabPages.Add(tabOptions);

            card.Controls.Add(_tabRightBottom);
            card.Controls.Add(pnlActions);
            card.Controls.Add(pnlFiles);
            parent.Controls.Add(card);
        }

        private void BuildTarInspectorTab(TabPage tab)
        {
            _lblTarSummary = new Label
            {
                Dock = DockStyle.Bottom,
                Height = 26,
                Text = "Chọn file .tar / .tar.md5 để xem danh sách các phân vùng bên trong.",
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(186, 230, 253),
                BackColor = BgHeader,
                Padding = new Padding(8, 0, 8, 0)
            };

            _dgvTarEntries = new DataGridView
            {
                Dock = DockStyle.Fill,
                BackgroundColor = BgInput,
                BorderStyle = BorderStyle.None,
                GridColor = Color.FromArgb(35, 43, 61),
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                ReadOnly = true,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                EnableHeadersVisualStyles = false
            };
            EnableDoubleBuffering(_dgvTarEntries);
            StyleGrid(_dgvTarEntries);

            _dgvTarEntries.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "#", FillWeight = 8 });
            _dgvTarEntries.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Khe", FillWeight = 10 });
            _dgvTarEntries.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Phân Vùng", FillWeight = 24 });
            _dgvTarEntries.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Tên File Trong TAR", FillWeight = 28 });
            _dgvTarEntries.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Kích Thước Nén", FillWeight = 16 });
            _dgvTarEntries.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Kích Thước Gốc (Raw)", FillWeight = 18 });

            tab.Controls.Add(_dgvTarEntries);
            tab.Controls.Add(_lblTarSummary);
        }

        private void BuildOptionsTab(TabPage tab)
        {
            _chkAutoReboot = new CheckBox
            {
                Text = "Auto Reboot — Tự khởi động lại thiết bị sau khi nạp ROM thành công",
                Checked = true,
                AutoSize = true,
                ForeColor = TextPrimary,
                Location = new Point(12, 12)
            };

            _chkFResetTime = new CheckBox
            {
                Text = "F. Reset Time — Đặt lại bộ đếm thời gian flash Odin",
                Checked = true,
                AutoSize = true,
                ForeColor = TextPrimary,
                Location = new Point(12, 40)
            };

            _chkAutoRebootAdbBeforeStart = new CheckBox
            {
                Text = "Tự động gửi `adb reboot download` nếu bấm START khi máy đã chọn đang ở chế độ ADB",
                Checked = true,
                AutoSize = true,
                ForeColor = Color.FromArgb(134, 239, 172),
                Font = new Font("Segoe UI", 9.1f, FontStyle.Bold),
                Location = new Point(12, 68)
            };

            _chkNandErase = new CheckBox
            {
                Text = "Nand Erase — Xóa toàn bộ vùng NAND (Chỉ dùng khi cứu brick nặng, không khuyến nghị)",
                Checked = false,
                AutoSize = true,
                ForeColor = Color.FromArgb(252, 165, 165),
                Location = new Point(12, 98)
            };

            _chkRePartition = new CheckBox
            {
                Text = "Re-Partition — Chia lại bảng phân vùng theo file PIT bên dưới",
                Checked = false,
                AutoSize = true,
                ForeColor = Color.FromArgb(253, 224, 71),
                Location = new Point(12, 126)
            };

            _chkShowNativeOdin = new CheckBox
            {
                Text = "Hiện cửa sổ Odin3 v3.14.1 gốc trên màn hình trong lúc nạp ROM",
                Checked = false,
                AutoSize = true,
                ForeColor = TextPrimary,
                Location = new Point(12, 154)
            };

            var lblPit = new Label
            {
                Text = "File PIT (Tùy chọn):",
                AutoSize = true,
                ForeColor = TextMuted,
                Location = new Point(12, 192)
            };

            _txtPitPath = new TextBox
            {
                Location = new Point(140, 189),
                Width = 340,
                ReadOnly = true,
                BackColor = BgInput,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };

            var btnBrowsePit = MakeFlatButton("Chọn PIT...", new Size(88, 26), Color.FromArgb(51, 65, 85));
            btnBrowsePit.Location = new Point(488, 188);
            btnBrowsePit.Click += (_, _) =>
            {
                using var ofd = new OpenFileDialog
                {
                    Title = "Chọn file Samsung PIT",
                    Filter = "Samsung PIT (*.pit)|*.pit|Tất cả file (*.*)|*.*"
                };
                if (ofd.ShowDialog(this) == DialogResult.OK)
                    _txtPitPath.Text = ofd.FileName;
            };

            var btnClearPit = MakeFlatButton("Xóa", new Size(50, 26), Color.FromArgb(63, 33, 43));
            btnClearPit.Location = new Point(582, 188);
            btnClearPit.Click += (_, _) => _txtPitPath.Text = "";

            var lblAdb = new Label
            {
                Text = "Đường dẫn ADB:",
                AutoSize = true,
                ForeColor = TextMuted,
                Location = new Point(12, 228)
            };

            _txtAdbPath = new TextBox
            {
                Location = new Point(140, 225),
                Width = 340,
                Text = _adb.AdbExePath,
                BackColor = BgInput,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            _txtAdbPath.TextChanged += (_, _) => _adb.AdbExePath = _txtAdbPath.Text.Trim();

            var btnBrowseAdb = MakeFlatButton("Chọn ADB...", new Size(88, 26), Color.FromArgb(51, 65, 85));
            btnBrowseAdb.Location = new Point(488, 224);
            btnBrowseAdb.Click += (_, _) =>
            {
                using var ofd = new OpenFileDialog
                {
                    Title = "Chọn file adb.exe",
                    Filter = "ADB Executable (adb.exe)|adb.exe|Executable (*.exe)|*.exe"
                };
                if (ofd.ShowDialog(this) == DialogResult.OK)
                    _txtAdbPath.Text = ofd.FileName;
            };

            var btnCheckOtaOpt = MakeFlatButton("☁️ Kiểm Tra Cập Nhật OTA Trên GitHub Ngay", new Size(290, 32), AccentOdinBlue, bold: true);
            btnCheckOtaOpt.Location = new Point(140, 264);
            btnCheckOtaOpt.Click += async (_, _) => await CheckAndOpenOtaDialogAsync();

            var btnOpenRepoOpt = MakeFlatButton("🌐 Mở GitHub Repo", new Size(146, 32), Color.FromArgb(51, 65, 85));
            btnOpenRepoOpt.Location = new Point(438, 264);
            btnOpenRepoOpt.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo { FileName = _ota.RepoHtmlUrl, UseShellExecute = true }); } catch { }
            };

            tab.Controls.AddRange(new Control[]
            {
                _chkAutoReboot, _chkFResetTime, _chkAutoRebootAdbBeforeStart,
                _chkNandErase, _chkRePartition, _chkShowNativeOdin,
                lblPit, _txtPitPath, btnBrowsePit, btnClearPit,
                lblAdb, _txtAdbPath, btnBrowseAdb,
                btnCheckOtaOpt, btnOpenRepoOpt
            });
        }

        // ===================== FIRMWARE TAR SLOT LOGIC =====================

        private void TryPreloadExampleRom()
        {
            if (File.Exists(DefaultExampleRomPath))
            {
                AssignFirmwareSlotFile("AP", DefaultExampleRomPath, logLoad: true);
            }
            else
            {
                AppendLog($"ℹ️ Gợi ý: Chọn file ROM (.tar / .tar.md5) vào ô AP để bắt đầu.");
            }
        }

        private void BrowseForFirmwareSlot(string slotName)
        {
            using var ofd = new OpenFileDialog
            {
                Title = $"Chọn gói ROM cho khe {slotName} (Odin TAR / MD5)",
                Filter = "Odin Firmware (*.tar;*.tar.md5;*.md5)|*.tar;*.tar.md5;*.md5|Tất cả file (*.*)|*.*"
            };

            if (File.Exists(DefaultExampleRomPath))
            {
                string? dir = Path.GetDirectoryName(DefaultExampleRomPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    ofd.InitialDirectory = dir;
            }

            if (ofd.ShowDialog(this) == DialogResult.OK)
            {
                AssignFirmwareSlotFile(slotName, ofd.FileName, logLoad: true);
            }
        }

        private void EnableFileDragDrop(TextBox txt, string slotName)
        {
            txt.DragEnter += (_, e) =>
            {
                if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                    e.Effect = DragDropEffects.Copy;
            };
            txt.DragDrop += (_, e) =>
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0 && File.Exists(files[0]))
                {
                    AssignFirmwareSlotFile(slotName, files[0], logLoad: true);
                }
            };
        }

        private void AssignFirmwareSlotFile(string slotName, string filePath, bool logLoad)
        {
            if (!_fwRows.TryGetValue(slotName, out var row))
                return;

            row.PathTextBox.Text = filePath;
            row.EnabledCheck.Checked = true;

            try
            {
                var fi = new FileInfo(filePath);
                var entries = TarInspector.InspectTarFile(filePath);
                RenderTarEntriesTable(slotName, fi, entries);

                long totalRaw = entries.Sum(e => e.UncompressedSize ?? e.CompressedSize);
                _lblRomQuickInfo.Text =
                    $"✅ [{slotName}] {fi.Name} — {TarPartitionEntry.FormatBytes(fi.Length)} • {entries.Count} phân vùng " +
                    $"(Giải nén ~ {TarPartitionEntry.FormatBytes(totalRaw)})";

                if (logLoad)
                {
                    string partPreview = string.Join(", ", entries.Take(6).Select(e => e.FileName));
                    if (entries.Count > 6) partPreview += $", +{entries.Count - 6} file...";
                    AppendLog($"📦 Đã nạp [{slotName}]: {filePath} ({TarPartitionEntry.FormatBytes(fi.Length)}, {entries.Count} phân vùng: {partPreview})");
                }
            }
            catch (Exception ex)
            {
                _lblRomQuickInfo.Text = $"⚠️ Đã chọn [{slotName}] {Path.GetFileName(filePath)} (Không đọc được TAR header: {ex.Message})";
            }
        }

        private void ClearFirmwareSlot(string slotName)
        {
            if (!_fwRows.TryGetValue(slotName, out var row))
                return;

            row.PathTextBox.Text = "";
            row.EnabledCheck.Checked = false;
            RefreshCombinedTarOverview();
        }

        private void RefreshCombinedTarOverview()
        {
            var activeRow = _fwRows.Values.FirstOrDefault(r => r.EnabledCheck.Checked && File.Exists(r.PathTextBox.Text));
            if (activeRow != null)
            {
                var fi = new FileInfo(activeRow.PathTextBox.Text);
                var entries = TarInspector.InspectTarFile(activeRow.PathTextBox.Text);
                RenderTarEntriesTable(activeRow.SlotName, fi, entries);
            }
            else
            {
                _dgvTarEntries.Rows.Clear();
                _lblRomQuickInfo.Text = "Chưa nạp gói ROM.";
                _lblTarSummary.Text = "Chọn file .tar / .tar.md5 để xem danh sách các phân vùng bên trong.";
            }
        }

        private void RenderTarEntriesTable(string slotName, FileInfo fi, List<TarPartitionEntry> entries)
        {
            _dgvTarEntries.Rows.Clear();
            foreach (var e in entries)
            {
                string rawStr = e.UncompressedSize.HasValue
                    ? TarPartitionEntry.FormatBytes(e.UncompressedSize.Value)
                    : (e.IsLz4 ? "LZ4 Stream" : TarPartitionEntry.FormatBytes(e.CompressedSize));

                _dgvTarEntries.Rows.Add(
                    e.Index,
                    slotName,
                    e.PartitionName,
                    e.FileName,
                    TarPartitionEntry.FormatBytes(e.CompressedSize),
                    rawStr);
            }

            long sumComp = entries.Sum(x => x.CompressedSize);
            long sumRaw = entries.Sum(x => x.UncompressedSize ?? x.CompressedSize);
            _lblTarSummary.Text =
                $"Gói [{slotName}] {fi.Name}: {entries.Count} phân vùng  |  " +
                $"Dung lượng gói: {TarPartitionEntry.FormatBytes(sumComp)}  |  Tổng dung lượng phân vùng gốc: {TarPartitionEntry.FormatBytes(sumRaw)}";
        }

        // ===================== DEVICE SCANNING & SELECTION =====================

        private async Task RefreshDeviceListAsync(bool logActivity)
        {
            if (_isScanning) return;
            _isScanning = true;

            try
            {
                var sw = Stopwatch.StartNew();
                List<AdbDeviceRaw> adbList = await _adb.ListDevicesAsync();
                List<PhoneDeviceInfo> merged = await Task.Run(() =>
                    _usbScanner.MergeAdbAndUsbDevices(adbList, _selectedKeys));

                _allDevices = merged;
                RenderDeviceGrid();
                sw.Stop();

                if (logActivity)
                {
                    int dlCount = _allDevices.Count(d => d.IsInDownloadMode);
                    int adbCount = _allDevices.Count(d => !d.IsInDownloadMode);
                    AppendLog($"🔍 Đã quét xong {_allDevices.Count} thiết bị ({adbCount} ADB, {dlCount} Download Mode) trong {sw.ElapsedMilliseconds}ms.");
                }
            }
            catch (Exception ex)
            {
                if (logActivity)
                    AppendLog($"⚠️ Lỗi khi quét thiết bị: {ex.Message}");
            }
            finally
            {
                _isScanning = false;
            }
        }

        private void SetDeviceSelected(PhoneDeviceInfo dev, bool selected)
        {
            dev.IsSelected = selected;
            if (selected)
            {
                _selectedKeys.Add(dev.UniqueKey);
                if (!string.IsNullOrWhiteSpace(dev.Serial))
                    _selectedKeys.Add("SERIAL:" + dev.Serial);
                if (!string.IsNullOrWhiteSpace(dev.DownloadComPort))
                    _selectedKeys.Add("COM:" + dev.DownloadComPort);
            }
            else
            {
                _selectedKeys.Remove(dev.UniqueKey);
                if (!string.IsNullOrWhiteSpace(dev.Serial))
                    _selectedKeys.Remove("SERIAL:" + dev.Serial);
                if (!string.IsNullOrWhiteSpace(dev.DownloadComPort))
                    _selectedKeys.Remove("COM:" + dev.DownloadComPort);
            }
        }

        private void SetAllVisibleSelection(bool select)
        {
            _suppressGridEvents = true;
            foreach (DataGridViewRow row in _dgvDevices.Rows)
            {
                if (row.Tag is PhoneDeviceInfo dev)
                {
                    row.Cells[0].Value = select;
                    SetDeviceSelected(dev, select);
                }
            }
            _suppressGridEvents = false;
            UpdateDeviceSummaryAndOdinSlots();
        }

        private void RenderDeviceGrid()
        {
            string filter = _txtSearchDevice.Text.Trim();
            bool onlyDl = _chkOnlyDownloadMode.Checked;

            string? focusedKey = (_dgvDevices.CurrentRow?.Tag as PhoneDeviceInfo)?.UniqueKey;
            int firstScrollRow = _dgvDevices.FirstDisplayedScrollingRowIndex >= 0
                ? _dgvDevices.FirstDisplayedScrollingRowIndex
                : 0;

            _suppressGridEvents = true;
            _dgvDevices.Rows.Clear();

            foreach (var dev in _allDevices)
            {
                if (onlyDl && !dev.IsInDownloadMode)
                    continue;

                if (!string.IsNullOrEmpty(filter))
                {
                    bool hit =
                        dev.Serial.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        dev.ModelDisplayText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        dev.ComDisplayText.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                        dev.UsbHubPortLabel.Contains(filter, StringComparison.OrdinalIgnoreCase);
                    if (!hit) continue;
                }

                int rowIdx = _dgvDevices.Rows.Add(
                    dev.IsSelected,
                    dev.ModeDisplayText,
                    dev.Serial,
                    dev.ModelDisplayText,
                    dev.ComDisplayText,
                    dev.UsbHubPortLabel);

                var row = _dgvDevices.Rows[rowIdx];
                row.Tag = dev;

                // Colorize mode & COM cell cleanly
                if (dev.IsInDownloadMode)
                {
                    row.Cells[1].Style.ForeColor = Color.FromArgb(56, 189, 248);
                    row.Cells[1].Style.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
                    row.Cells[4].Style.ForeColor = Color.FromArgb(56, 189, 248);
                    row.Cells[4].Style.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
                }
                else if (dev.Mode == DeviceConnectionMode.AdbAndroid)
                {
                    row.Cells[1].Style.ForeColor = Color.FromArgb(74, 222, 128);
                    row.Cells[4].Style.ForeColor = TextMuted;
                }
                else if (dev.Mode == DeviceConnectionMode.AdbRecovery)
                {
                    row.Cells[1].Style.ForeColor = Color.FromArgb(250, 204, 21);
                }
                else
                {
                    row.Cells[1].Style.ForeColor = Color.FromArgb(248, 113, 113);
                }

                if (focusedKey != null && dev.UniqueKey == focusedKey)
                {
                    row.Selected = true;
                }
            }

            if (firstScrollRow > 0 && firstScrollRow < _dgvDevices.Rows.Count)
            {
                try { _dgvDevices.FirstDisplayedScrollingRowIndex = firstScrollRow; } catch { }
            }

            _suppressGridEvents = false;
            UpdateDeviceSummaryAndOdinSlots();
        }

        private List<PhoneDeviceInfo> GetCheckedOrHighlightedDevices()
        {
            var checkedList = _allDevices.Where(d => d.IsSelected).ToList();
            if (checkedList.Count > 0)
                return checkedList;

            // Convenience fallback: if user clicked a row without ticking checkbox, use highlighted row
            var selectedRows = new List<PhoneDeviceInfo>();
            foreach (DataGridViewRow r in _dgvDevices.SelectedRows)
            {
                if (r.Tag is PhoneDeviceInfo dev)
                    selectedRows.Add(dev);
            }
            return selectedRows;
        }

        private void UpdateDeviceSummaryAndOdinSlots()
        {
            int total = _allDevices.Count;
            int dlCount = _allDevices.Count(d => d.IsInDownloadMode);
            int adbCount = total - dlCount;
            int checkedCount = _allDevices.Count(d => d.IsSelected);

            _lblDeviceSummary.Text =
                $"Tổng: {total} máy   |   🟢 ADB: {adbCount}   |   🔵 Download Mode (Odin): {dlCount}   |   ☑️ Đang chọn: {checkedCount}";

            if (_isBusyFlashingOrRebooting)
                return;

            // Preview selected Download Mode devices in the 8 Odin ID:COM top slot cards!
            var selectedDl = _allDevices
                .Where(d => d.IsSelected && d.IsInDownloadMode)
                .Take(8)
                .ToList();

            for (int i = 0; i < 8; i++)
            {
                var card = _slotCards[i];
                if (i < selectedDl.Count)
                {
                    var dev = selectedDl[i];
                    card.StageLabel.Text = "ODIN READY";
                    card.StageLabel.BackColor = Color.FromArgb(3, 105, 161);
                    card.StageLabel.ForeColor = Color.White;
                    card.TimerLabel.Text = dev.Serial;
                    card.ComBadge.Text = $"{i}:[{dev.DownloadComPort}]";
                    card.ComBadge.BackColor = Color.FromArgb(186, 230, 253);
                    card.ComBadge.ForeColor = Color.FromArgb(12, 74, 110);
                    SetSlotCardProgress(card, 0, AccentOdinCyan);
                }
                else
                {
                    card.StageLabel.Text = $"SLOT {i}";
                    card.StageLabel.BackColor = Color.FromArgb(26, 32, 46);
                    card.StageLabel.ForeColor = TextMuted;
                    card.TimerLabel.Text = "00:00";
                    card.ComBadge.Text = $"ID:COM [{i}]";
                    card.ComBadge.BackColor = Color.FromArgb(20, 24, 34);
                    card.ComBadge.ForeColor = Color.FromArgb(100, 116, 139);
                    SetSlotCardProgress(card, 0, AccentOdinCyan);
                }
            }
        }

        // ===================== DOWNLOAD BOOT (`adb reboot download`) WORKFLOW =====================

        private async Task RebootSelectedDevicesToDownloadBootAsync()
        {
            if (_isBusyFlashingOrRebooting)
                return;

            var targets = GetCheckedOrHighlightedDevices();
            if (targets.Count == 0)
            {
                MessageBox.Show(
                    "Vui lòng tích chọn (hoặc bôi đen) ít nhất 1 thiết bị trong danh sách để đưa về chế độ Download Boot!",
                    "Chưa chọn thiết bị",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            var adbTargets = targets.Where(t => t.CanSendAdbRebootDownload).ToList();
            var alreadyDl = targets.Where(t => t.IsInDownloadMode).ToList();

            if (adbTargets.Count == 0)
            {
                if (alreadyDl.Count > 0)
                {
                    MessageBox.Show(
                        $"Thiết bị đã chọn ({string.Join(", ", alreadyDl.Select(d => $"{d.Serial} [{d.DownloadComPort}]"))}) ĐANG Ở SẴN chế độ Download Mode rồi!\nBạn có thể bấm nút START để flash ngay.",
                        "Đã ở Download Mode",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    MessageBox.Show(
                        "Thiết bị đã chọn chưa cấp quyền USB Debugging (unauthorized) hoặc đang offline nên không gửi được lệnh `adb reboot download`.",
                        "Không thể gửi lệnh ADB",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return;
            }

            string previewList = string.Join("\n", adbTargets.Select(d => $"  • {d.Serial} — {d.ModelDisplayText} ({d.UsbHubPortLabel})"));
            var confirm = MessageBox.Show(
                $"Đưa {adbTargets.Count} thiết bị sau về chế độ Download Boot bằng lệnh:\n" +
                $"`adb -s <serial> reboot download`?\n\n{previewList}",
                "Xác nhận đưa về Download Boot",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes)
                return;

            SetBusyUiState(true, "WAITING DOWNLOAD BOOT...");
            _activeJobCts = new CancellationTokenSource();

            try
            {
                await DispatchAndTrackDownloadBootAsync(adbTargets, _activeJobCts.Token);
                SetGlobalBanner("DOWNLOAD READY", AccentOdinBlue);
            }
            catch (OperationCanceledException)
            {
                AppendLog("⚠️ Đã hủy chờ thiết bị vào Download Mode.");
                SetGlobalBanner("CANCELED", AccentDownloadAmber);
            }
            catch (Exception ex)
            {
                AppendLog($"❌ Lỗi khi đưa máy về Download Boot: {ex.Message}");
                SetGlobalBanner("ERROR", AccentFailRed);
            }
            finally
            {
                SetBusyUiState(false);
                await RefreshDeviceListAsync(logActivity: false);
            }
        }

        /// <summary>
        /// Gửi thuần lệnh `adb -s &lt;serial&gt; reboot download` (không cài bất kỳ APK nào) và theo dõi cổng COM Download Mode xuất hiện đúng trên vị trí cổng USB vật lý của máy đó.
        /// </summary>
        private async Task<List<string>> DispatchAndTrackDownloadBootAsync(
            IReadOnlyList<PhoneDeviceInfo> adbTargets,
            CancellationToken ct)
        {
            // Snapshot existing real Odin Download Mode COM ports before rebooting
            var beforeNodes = await Task.Run(() => _usbScanner.ScanPresentPhoneUsbNodes(), ct);
            var existingDlComs = beforeNodes
                .Where(n => n.IsOdinDownloadMode && !string.IsNullOrWhiteSpace(n.ComPort))
                .Select(n => n.ComPort)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var expectedLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var dev in adbTargets)
            {
                SetDeviceSelected(dev, true);
                if (!string.IsNullOrWhiteSpace(dev.UsbLocationPath))
                {
                    _usbScanner.RememberDeviceAtLocation(dev.UsbLocationPath, dev.Serial, dev.Model, dev.Product, dev.DeviceCodename);
                    expectedLocations.Add(dev.UsbLocationPath);
                }

                AppendLog($"⬇️ [{dev.Serial}] Đang gửi lệnh: adb -s {dev.Serial} reboot download ...");
                var (ok, outMsg) = await _adb.RebootToDownloadBootAsync(dev.Serial, ct);
                if (!ok && !string.IsNullOrWhiteSpace(outMsg))
                {
                    AppendLog($"⚠️ [{dev.Serial}] Phản hồi ADB: {outMsg}");
                }
            }

            AppendLog($"⏳ Đang chờ {adbTargets.Count} thiết bị khởi động vào màn hình xanh Download Mode (tối đa 45 giây)...");

            var detectedComs = new List<string>();
            DateTime deadline = DateTime.UtcNow.AddSeconds(45);

            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(1200, ct);

                var adbNow = await _adb.ListDevicesAsync(ct);
                var mergedNow = await Task.Run(() => _usbScanner.MergeAdbAndUsbDevices(adbNow, _selectedKeys), ct);
                _allDevices = mergedNow;
                RenderDeviceGrid();

                // Match devices that entered Odin Download Mode either via exact physical USB LocationPath or newly appeared Download COM
                var matchedNow = new List<PhoneDeviceInfo>();
                foreach (var d in mergedNow.Where(x => x.IsInDownloadMode))
                {
                    bool byLocation = !string.IsNullOrWhiteSpace(d.UsbLocationPath) && expectedLocations.Contains(d.UsbLocationPath);
                    bool byNewCom = !existingDlComs.Contains(d.DownloadComPort);
                    if (byLocation || byNewCom)
                    {
                        SetDeviceSelected(d, true);
                        matchedNow.Add(d);
                    }
                }

                if (matchedNow.Count >= adbTargets.Count)
                {
                    RenderDeviceGrid();
                    foreach (var m in matchedNow)
                    {
                        detectedComs.Add(m.DownloadComPort);
                        AppendLog($"✅ [{m.Serial}] Đã vào Download Mode thành công tại cổng {m.DownloadComPort} ({m.UsbHubPortLabel})!");
                    }
                    // Brief stabilization pause for Windows ssudmdm modem driver initialization
                    await Task.Delay(1200, ct);
                    return detectedComs;
                }
            }

            // Collect partial successes if some entered Download Mode
            var partial = _allDevices
                .Where(d => d.IsInDownloadMode &&
                            ((!string.IsNullOrWhiteSpace(d.UsbLocationPath) && expectedLocations.Contains(d.UsbLocationPath)) ||
                             !existingDlComs.Contains(d.DownloadComPort)))
                .ToList();

            foreach (var p in partial)
            {
                SetDeviceSelected(p, true);
                detectedComs.Add(p.DownloadComPort);
            }

            if (detectedComs.Count > 0)
            {
                AppendLog($"⚠️ Đã nhận diện {detectedComs.Count}/{adbTargets.Count} máy vào Download Mode: {string.Join(", ", detectedComs)}.");
            }
            else
            {
                throw new TimeoutException(
                    "Không phát hiện cổng Samsung Download Mode (PID_685D) sau 45 giây! Hãy kiểm tra cáp USB hoặc màn hình điện thoại.");
            }

            return detectedComs;
        }

        private async Task RebootSelectedAdbDevicesNormalAsync()
        {
            if (_isBusyFlashingOrRebooting) return;
            var adbTargets = GetCheckedOrHighlightedDevices().Where(d => d.CanSendAdbRebootDownload).ToList();
            if (adbTargets.Count == 0)
            {
                MessageBox.Show("Chọn ít nhất 1 thiết bị đang ở chế độ ADB để khởi động lại!", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            foreach (var d in adbTargets)
            {
                AppendLog($"🔁 [{d.Serial}] Đang gửi lệnh: adb -s {d.Serial} reboot ...");
                await _adb.RebootNormalAsync(d.Serial);
            }
        }

        // ===================== ODIN FLASH (`START`) WORKFLOW =====================

        private async Task StartOdinFlashWorkflowAsync()
        {
            if (_isBusyFlashingOrRebooting)
                return;

            // 1. Validate selected ROM files
            string? GetCheckedSlotPath(string name)
            {
                if (_fwRows.TryGetValue(name, out var r) && r.EnabledCheck.Checked && !string.IsNullOrWhiteSpace(r.PathTextBox.Text))
                    return r.PathTextBox.Text.Trim();
                return null;
            }

            var flashReq = new OdinFlashRequest
            {
                BlPath = GetCheckedSlotPath("BL"),
                ApPath = GetCheckedSlotPath("AP"),
                CpPath = GetCheckedSlotPath("CP"),
                CscPath = GetCheckedSlotPath("CSC"),
                UserDataPath = GetCheckedSlotPath("USERDATA"),
                PitPath = string.IsNullOrWhiteSpace(_txtPitPath.Text) ? null : _txtPitPath.Text.Trim(),
                AutoReboot = _chkAutoReboot.Checked,
                FResetTime = _chkFResetTime.Checked,
                NandErase = _chkNandErase.Checked,
                RePartition = _chkRePartition.Checked,
                ShowNativeOdinWindow = _chkShowNativeOdin.Checked
            };

            if (string.IsNullOrWhiteSpace(flashReq.BlPath) &&
                string.IsNullOrWhiteSpace(flashReq.ApPath) &&
                string.IsNullOrWhiteSpace(flashReq.CpPath) &&
                string.IsNullOrWhiteSpace(flashReq.CscPath) &&
                string.IsNullOrWhiteSpace(flashReq.UserDataPath))
            {
                MessageBox.Show(
                    "Vui lòng tích chọn ít nhất 1 gói ROM (.tar / .tar.md5) ở mục BL / AP / CP / CSC / USERDATA!",
                    "Chưa chọn gói ROM",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            // 2. Validate selected devices (Unlimited total selection — automatically scheduled in safe rolling waves!)
            var selectedDevices = GetCheckedOrHighlightedDevices()
                .Where(d => d.IsInDownloadMode || d.CanSendAdbRebootDownload)
                .ToList();

            if (selectedDevices.Count == 0)
            {
                MessageBox.Show(
                    "Vui lòng tích chọn thiết bị cần flash (ở chế độ Download Mode hoặc ADB) trong bảng bên trái!\n\n" +
                    "(Cơ chế khóa cô lập cổng COM yêu cầu bạn chọn rõ máy muốn nạp để bảo vệ tuyệt đối các máy khác đang cắm chung Hub.)",
                    "Chưa chọn thiết bị hợp lệ",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            var dlDevices = selectedDevices.Where(d => d.IsInDownloadMode).ToList();
            var recDevices = selectedDevices.Where(d => d.Mode == DeviceConnectionMode.AdbRecovery).ToList();
            var adbDevicesToConvert = selectedDevices.Where(d => d.Mode == DeviceConnectionMode.AdbAndroid).ToList();

            bool apHasSuper = !string.IsNullOrWhiteSpace(flashReq.ApPath) &&
                              TarInspector.InspectTarFile(flashReq.ApPath).Any(e => e.FileName.StartsWith("super.img", StringComparison.OrdinalIgnoreCase));
            bool useHybrid = _chkHybridSuperMode.Checked && apHasSuper;

            if (adbDevicesToConvert.Count > 0 && !_chkAutoRebootAdbBeforeStart.Checked)
            {
                MessageBox.Show(
                    $"Có {adbDevicesToConvert.Count} máy bạn chọn hiện đang ở chế độ Android (ADB).\n" +
                    "Hãy bấm nút '⬇️ DOWNLOAD BOOT' trước (hoặc bật tùy chọn tự chuyển sang Download Boot trong tab Tùy Chọn)!",
                    "Máy chưa ở Download Mode",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            if (!useHybrid && recDevices.Count > 0 && !_chkAutoRebootAdbBeforeStart.Checked)
            {
                MessageBox.Show(
                    $"Có {recDevices.Count} máy đang ở Recovery. Hãy bật Chế độ Hybrid (nạp thẳng super qua Recovery) hoặc bật tự chuyển sang Download Boot!",
                    "Máy đang ở Recovery",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            int waveSize = GetSelectedMaxConcurrentWaveSize();
            // Interleave across physical sub-hubs (Hub 4, Hub 5, Hub 6...) so devices in the same wave sit on different 7-port hub ICs!
            List<PhoneDeviceInfo> interleavedQueue = InterleaveDevicesAcrossSubHubs(selectedDevices);
            int totalWaves = (interleavedQueue.Count + waveSize - 1) / waveSize;

            // Build confirmation message
            var activeRomLines = new List<string>();
            if (flashReq.BlPath != null) activeRomLines.Add($"  • [BL] {Path.GetFileName(flashReq.BlPath)}");
            if (flashReq.ApPath != null) activeRomLines.Add($"  • [AP] {Path.GetFileName(flashReq.ApPath)}");
            if (flashReq.CpPath != null) activeRomLines.Add($"  • [CP] {Path.GetFileName(flashReq.CpPath)}");
            if (flashReq.CscPath != null) activeRomLines.Add($"  • [CSC] {Path.GetFileName(flashReq.CscPath)}");
            if (flashReq.UserDataPath != null) activeRomLines.Add($"  • [USERDATA] {Path.GetFileName(flashReq.UserDataPath)}");

            string devLines = string.Join("\n", interleavedQueue.Take(12).Select((d, idx) =>
                d.IsInDownloadMode
                    ? $"  • [Đợt {(idx / waveSize) + 1}] {d.Serial} — DOWNLOAD [{d.DownloadComPort}] ({d.UsbHubPortLabel})"
                    : $"  • [Đợt {(idx / waveSize) + 1}] {d.Serial} ({d.UsbHubPortLabel}) — ADB -> Tự vào Download & Flash"));
            if (interleavedQueue.Count > 12)
                devLines += $"\n  ... và {interleavedQueue.Count - 12} máy tiếp theo.";

            string waveInfo = totalWaves > 1
                ? $"\n⚡ CHẾ ĐỘ CUỐN CHIẾU CHỐNG NGHẼN HUB: Tự chia thành {totalWaves} đợt ({waveSize} máy/đợt, ưu tiên khác Sub-Hub) để không treo gói super.img!"
                : $"\n⚡ Luồng nạp đồng thời: {Math.Min(waveSize, interleavedQueue.Count)} máy.";

            string nandWarn = flashReq.NandErase ? "\n\n⚠️ CẢNH BÁO: Bạn đang tích chọn NAND ERASE!" : "";

            var confirm = MessageBox.Show(
                $"XÁC NHẬN NẠP ROM ODIN CÔ LẬP CỔNG COM:\n\n" +
                $"📱 Tổng số máy ({interleavedQueue.Count} máy — {totalWaves} đợt):\n{devLines}\n{waveInfo}\n\n" +
                $"📦 Gói ROM sẽ nạp:\n{string.Join("\n", activeRomLines)}{nandWarn}\n\n" +
                $"Các máy không tích chọn sẽ được CÔ LẬP HOÀN TOÀN. Bắt đầu ngay?",
                "Xác nhận Flash ROM Odin",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirm != DialogResult.Yes)
                return;

            _tabRightBottom.SelectedIndex = 0; // Switch to live Log tab
            SetBusyUiState(true, "FLASHING...");
            _activeJobCts = new CancellationTokenSource();

            var totalSucceeded = new List<string>();
            var totalFailed = new List<string>();

            try
            {
                HybridPackageCache? hybridPkg = null;
                if (useHybrid && !string.IsNullOrWhiteSpace(flashReq.ApPath))
                {
                    SetGlobalBanner("HYBRID PREP...", AccentOdinBlue);
                    hybridPkg = await HybridSuperFlasher.PrepareHybridCacheAsync(
                        flashReq.ApPath,
                        msg => AppendLog(msg),
                        _activeJobCts.Token);
                }

                for (int waveIdx = 0; waveIdx < totalWaves; waveIdx++)
                {
                    _activeJobCts.Token.ThrowIfCancellationRequested();

                    var waveDevices = interleavedQueue
                        .Skip(waveIdx * waveSize)
                        .Take(waveSize)
                        .ToList();

                    AppendLog($"==================================================================");
                    AppendLog($"🚀 BẮT ĐẦU ĐỢT {waveIdx + 1}/{totalWaves} ({waveDevices.Count} máy{(useHybrid ? " — CHẾ ĐỘ HYBRID" : "")}): " +
                              string.Join(", ", waveDevices.Select(d => $"{d.Serial} [{d.UsbHubPortLabel}]")));

                    if (useHybrid && hybridPkg != null)
                    {
                        await ExecuteHybridWaveAsync(waveIdx, totalWaves, waveDevices, flashReq, hybridPkg, totalSucceeded, totalFailed, _activeJobCts.Token);
                    }
                    else
                    {
                        var waveTargetComs = waveDevices
                            .Where(d => d.IsInDownloadMode && !string.IsNullOrWhiteSpace(d.DownloadComPort))
                            .Select(d => d.DownloadComPort)
                            .ToList();

                        var waveAdbToConvert = waveDevices
                            .Where(d => !d.IsInDownloadMode && d.CanSendAdbRebootDownload)
                            .ToList();

                        if (waveAdbToConvert.Count > 0 && _chkAutoRebootAdbBeforeStart.Checked)
                        {
                            SetGlobalBanner($"ĐỢT {waveIdx + 1}/{totalWaves}: DOWNLOAD...", AccentDownloadAmber);
                            var newlyComs = await DispatchAndTrackDownloadBootAsync(waveAdbToConvert, _activeJobCts.Token);
                            foreach (string c in newlyComs)
                            {
                                if (!waveTargetComs.Contains(c, StringComparer.OrdinalIgnoreCase))
                                    waveTargetComs.Add(c);
                            }
                        }

                        if (waveTargetComs.Count == 0)
                        {
                            AppendLog($"⚠️ Đợt {waveIdx + 1}/{totalWaves}: Không có cổng COM Download Mode nào lên kịp, chuyển sang đợt kế tiếp.");
                            totalFailed.AddRange(waveDevices.Select(d => d.Serial));
                            continue;
                        }

                        var waveReq = new OdinFlashRequest
                        {
                            BlPath = flashReq.BlPath,
                            ApPath = flashReq.ApPath,
                            CpPath = flashReq.CpPath,
                            CscPath = flashReq.CscPath,
                            UserDataPath = flashReq.UserDataPath,
                            PitPath = flashReq.PitPath,
                            AutoReboot = flashReq.AutoReboot,
                            FResetTime = flashReq.FResetTime,
                            NandErase = flashReq.NandErase,
                            RePartition = flashReq.RePartition,
                            ShowNativeOdinWindow = _chkShowNativeOdin.Checked,
                            TargetComPorts = waveTargetComs
                        };

                        SetGlobalBanner($"ĐỢT {waveIdx + 1}/{totalWaves} ({waveTargetComs.Count} MÁY)...", AccentOdinBlue);

                        OdinFlashResult waveRes = await _odinEngine.ExecuteFlashAsync(
                            waveReq,
                            msg => AppendLog(msg),
                            slots => BeginInvoke(new Action(() => RenderLiveOdinSlots(slots))),
                            _activeJobCts.Token);

                        foreach (string okCom in waveRes.SucceededComPorts)
                        {
                            var matchedDev = _allDevices.FirstOrDefault(d =>
                                string.Equals(d.DownloadComPort, okCom, StringComparison.OrdinalIgnoreCase))
                                ?? waveDevices.FirstOrDefault(d => string.Equals(d.DownloadComPort, okCom, StringComparison.OrdinalIgnoreCase));

                            string tag = matchedDev != null ? $"{matchedDev.Serial} ({okCom})" : okCom;
                            totalSucceeded.Add(tag);
                            if (matchedDev != null)
                                SetDeviceSelected(matchedDev, false);
                        }

                        foreach (string badCom in waveRes.FailedOrStalledComPorts)
                        {
                            var matchedDev = _allDevices.FirstOrDefault(d =>
                                string.Equals(d.DownloadComPort, badCom, StringComparison.OrdinalIgnoreCase))
                                ?? waveDevices.FirstOrDefault(d => string.Equals(d.DownloadComPort, badCom, StringComparison.OrdinalIgnoreCase));

                            string tag = matchedDev != null ? $"{matchedDev.Serial} ({badCom})" : badCom;
                            totalFailed.Add(tag);
                        }
                    }

                    if (waveIdx + 1 < totalWaves)
                    {
                        AppendLog($"⏳ Nghỉ 2 giây ổn định dòng áp USB Hub trước khi sang Đợt {waveIdx + 2}/{totalWaves}...");
                        await Task.Delay(2000, _activeJobCts.Token);
                    }
                }

                if (totalFailed.Count == 0 && totalSucceeded.Count > 0)
                {
                    SetGlobalBanner($"PASS! ({totalSucceeded.Count}/{totalSucceeded.Count})", AccentPassGreen);
                    MessageBox.Show(
                        $"✅ ĐÃ NẠP THÀNH CÔNG TOÀN BỘ {totalSucceeded.Count} THIẾT BỊ!\n\n" +
                        $"Danh sách hoàn tất:\n  • {string.Join("\n  • ", totalSucceeded)}",
                        "Odin Multi-Device PASS!",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                else
                {
                    SetGlobalBanner($"XONG {totalSucceeded.Count} / LỖI {totalFailed.Count}", totalSucceeded.Count > 0 ? AccentDownloadAmber : AccentFailRed);
                    MessageBox.Show(
                        $"KẾT QUẢ NẠP CUỐN CHIẾU ({totalWaves} ĐỢT):\n\n" +
                        $"✅ Thành công ({totalSucceeded.Count} máy):\n  {(totalSucceeded.Count > 0 ? string.Join(", ", totalSucceeded) : "(chưa có)")}\n\n" +
                        $"⚠️ Treo USB / Cần vào lại Download Mode ({totalFailed.Count} máy):\n  {(totalFailed.Count > 0 ? string.Join(", ", totalFailed) : "(không)")}\n\n" +
                        $"Mẹo: Các máy thành công đã tự bỏ dấu tích; các máy bị kẹt USB vẫn giữ nguyên dấu tích để bạn đưa lại về Download Mode và nạp bù 1 click!",
                        "Kết quả Flash Odin",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
            catch (OperationCanceledException)
            {
                AppendLog("⛔ Quá trình nạp ROM đã bị hủy bởi người dùng.");
                SetGlobalBanner("ABORTED", AccentDownloadAmber);
            }
            catch (Exception ex)
            {
                AppendLog($"❌ LỖI FLASH: {ex.Message}");
                SetGlobalBanner("FAIL / ERROR", AccentFailRed);
                MessageBox.Show(
                    $"Xảy ra lỗi trong quá trình chuẩn bị hoặc nạp ROM:\n\n{ex.Message}",
                    "Lỗi Odin Flash Studio",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                SetBusyUiState(false);
                await Task.Delay(1000);
                await RefreshDeviceListAsync(logActivity: false);
            }
        }

        private async Task ExecuteHybridWaveAsync(
            int waveIdx,
            int totalWaves,
            List<PhoneDeviceInfo> waveDevices,
            OdinFlashRequest baseReq,
            HybridPackageCache hybridPkg,
            List<string> totalSucceeded,
            List<string> totalFailed,
            CancellationToken ct)
        {
            var recoveryReadySerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var expectedLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var expectedSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var d in waveDevices)
            {
                if (!string.IsNullOrWhiteSpace(d.UsbLocationPath))
                    expectedLocations.Add(d.UsbLocationPath);
                if (!string.IsNullOrWhiteSpace(d.Serial) && !d.Serial.StartsWith("ODIN-", StringComparison.OrdinalIgnoreCase))
                    expectedSerials.Add(d.Serial);

                if (d.Mode == DeviceConnectionMode.AdbRecovery)
                {
                    recoveryReadySerials.Add(d.Serial);
                    AppendLog($"⚡ [{d.Serial}] Đang ở sẵn Root Recovery — bỏ qua bước Odin Base, chuẩn bị bơm thẳng super.img!");
                }
            }

            var needOdinBase = waveDevices.Where(d => d.Mode != DeviceConnectionMode.AdbRecovery).ToList();
            if (needOdinBase.Count > 0)
            {
                var odinComs = needOdinBase
                    .Where(d => d.IsInDownloadMode && !string.IsNullOrWhiteSpace(d.DownloadComPort))
                    .Select(d => d.DownloadComPort)
                    .ToList();

                var adbToDl = needOdinBase
                    .Where(d => d.Mode == DeviceConnectionMode.AdbAndroid)
                    .ToList();

                if (adbToDl.Count > 0 && _chkAutoRebootAdbBeforeStart.Checked)
                {
                    SetGlobalBanner($"ĐỢT {waveIdx + 1}/{totalWaves}: DOWNLOAD...", AccentDownloadAmber);
                    var newComs = await DispatchAndTrackDownloadBootAsync(adbToDl, ct);
                    foreach (string c in newComs)
                    {
                        if (!odinComs.Contains(c, StringComparer.OrdinalIgnoreCase))
                            odinComs.Add(c);
                    }
                }

                if (odinComs.Count == 0)
                {
                    AppendLog($"⚠️ [HYBRID] Đợt {waveIdx + 1}: Không tìm thấy cổng COM Download Mode cho bước nạp Base TAR.");
                    if (recoveryReadySerials.Count == 0)
                    {
                        totalFailed.AddRange(needOdinBase.Select(d => d.Serial));
                        return;
                    }
                }
                else
                {
                    SetGlobalBanner($"ĐỢT {waveIdx + 1}/{totalWaves}: ODIN BASE (6s)...", AccentOdinBlue);
                    AppendLog($"⚡ [HYBRID GIAI ĐOẠN 1/2] Nạp Base TAR (50MB: boot + recovery + vbmeta + userdata) qua Odin cho [{string.Join(", ", odinComs)}]...");

                    var stage1Req = new OdinFlashRequest
                    {
                        BlPath = baseReq.BlPath,
                        ApPath = hybridPkg.BaseNoSuperTarPath,
                        CpPath = baseReq.CpPath,
                        CscPath = baseReq.CscPath,
                        UserDataPath = baseReq.UserDataPath,
                        PitPath = baseReq.PitPath,
                        AutoReboot = true, // Must reboot to enter newly flashed Root Recovery
                        FResetTime = baseReq.FResetTime,
                        NandErase = baseReq.NandErase,
                        RePartition = baseReq.RePartition,
                        ShowNativeOdinWindow = _chkShowNativeOdin.Checked,
                        TargetComPorts = odinComs
                    };

                    OdinFlashResult stage1Res = await _odinEngine.ExecuteFlashAsync(
                        stage1Req,
                        msg => AppendLog(msg),
                        slots => BeginInvoke(new Action(() => RenderLiveOdinSlots(slots))),
                        ct);

                    foreach (string badCom in stage1Res.FailedOrStalledComPorts)
                    {
                        var badDev = _allDevices.FirstOrDefault(d => string.Equals(d.DownloadComPort, badCom, StringComparison.OrdinalIgnoreCase))
                                     ?? needOdinBase.FirstOrDefault(d => string.Equals(d.DownloadComPort, badCom, StringComparison.OrdinalIgnoreCase));
                        totalFailed.Add(badDev != null ? $"{badDev.Serial} ({badCom})" : badCom);
                    }

                    if (stage1Res.SucceededComPorts.Count > 0)
                    {
                        int targetRecoveryCount = recoveryReadySerials.Count + stage1Res.SucceededComPorts.Count;
                        SetGlobalBanner($"ĐỢT {waveIdx + 1}/{totalWaves}: CHỜ RECOVERY...", AccentDownloadAmber);
                        AppendLog($"⏳ [HYBRID] Đang chờ {stage1Res.SucceededComPorts.Count} máy khởi động vào Root Recovery (tối đa 75 giây)...");

                        var redirectedToRec = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        DateTime recDeadline = DateTime.UtcNow.AddSeconds(75);

                        while (DateTime.UtcNow < recDeadline)
                        {
                            ct.ThrowIfCancellationRequested();
                            await Task.Delay(1800, ct);

                            var adbNow = await _adb.ListDevicesAsync(ct);
                            var mergedNow = await Task.Run(() => _usbScanner.MergeAdbAndUsbDevices(adbNow, _selectedKeys), ct);
                            _allDevices = mergedNow;
                            RenderDeviceGrid();

                            foreach (var d in mergedNow)
                            {
                                bool matchesWave =
                                    (!string.IsNullOrWhiteSpace(d.UsbLocationPath) && expectedLocations.Contains(d.UsbLocationPath)) ||
                                    expectedSerials.Contains(d.Serial);

                                if (!matchesWave) continue;

                                if (d.Mode == DeviceConnectionMode.AdbRecovery)
                                {
                                    recoveryReadySerials.Add(d.Serial);
                                }
                                else if (d.Mode == DeviceConnectionMode.AdbAndroid && redirectedToRec.Add(d.Serial))
                                {
                                    // Phone had a previous bootable super partition and booted Android -> bounce to Recovery so super is unmounted
                                    AppendLog($"🔄 [{d.Serial}] Máy vào Android cũ -> gửi `adb reboot recovery` để nạp super mới...");
                                    await _adb.RebootRecoveryAsync(d.Serial, ct);
                                }
                            }

                            if (recoveryReadySerials.Count >= targetRecoveryCount)
                                break;
                        }
                    }
                }
            }

            if (recoveryReadySerials.Count == 0)
            {
                AppendLog($"❌ [HYBRID] Không có máy nào vào được Root Recovery ở Đợt {waveIdx + 1}.");
                foreach (var d in needOdinBase)
                {
                    if (!totalFailed.Any(x => x.Contains(d.Serial, StringComparison.OrdinalIgnoreCase)))
                        totalFailed.Add(d.Serial);
                }
                return;
            }

            // Stage 2: High-speed `adb push` + `dd` of super slices in Root Recovery!
            SetGlobalBanner($"ĐỢT {waveIdx + 1}/{totalWaves}: HYBRID SUPER ({recoveryReadySerials.Count})...", AccentOdinBlue);
            var recList = recoveryReadySerials.ToList();
            AppendLog($"🚀 [HYBRID GIAI ĐOẠN 2/2] Bắt đầu bơm trực tiếp super.img tốc độ cao qua Root Recovery cho: {string.Join(", ", recList)}");

            var slotSnapshots = new OdinSlotStatus[8];
            for (int i = 0; i < 8; i++)
            {
                slotSnapshots[i] = new OdinSlotStatus
                {
                    SlotIndex = i,
                    ComLabel = i < recList.Count ? $"REC:[{recList[i]}]" : "",
                    StageText = i < recList.Count ? "SUPER 0%" : "",
                    TimerText = i < recList.Count ? "HYBRID" : "",
                    ProgressPercent = 0
                };
            }
            BeginInvoke(new Action(() => RenderLiveOdinSlots(slotSnapshots)));

            var tasks = recList.Select(async (serial, idx) =>
            {
                try
                {
                    await HybridSuperFlasher.FlashSuperInRecoveryAsync(
                        _adb,
                        serial,
                        hybridPkg,
                        msg => AppendLog(msg),
                        (pct, stage) =>
                        {
                            if (idx < 8)
                            {
                                slotSnapshots[idx].ProgressPercent = pct;
                                slotSnapshots[idx].StageText = stage;
                                BeginInvoke(new Action(() => RenderLiveOdinSlots(slotSnapshots)));
                            }
                        },
                        ct);

                    lock (totalSucceeded)
                    {
                        totalSucceeded.Add($"{serial} (HYBRID)");
                    }

                    var devObj = _allDevices.FirstOrDefault(d => string.Equals(d.Serial, serial, StringComparison.OrdinalIgnoreCase));
                    if (devObj != null)
                        SetDeviceSelected(devObj, false);
                }
                catch (Exception ex)
                {
                    AppendLog($"❌ [{serial}] Lỗi Hybrid Super: {ex.Message}");
                    if (idx < 8)
                    {
                        slotSnapshots[idx].StageText = "FAIL!";
                        BeginInvoke(new Action(() => RenderLiveOdinSlots(slotSnapshots)));
                    }
                    lock (totalFailed)
                    {
                        totalFailed.Add($"{serial} (HYBRID)");
                    }
                }
            }).ToArray();

            await Task.WhenAll(tasks);
        }

        private int GetSelectedMaxConcurrentWaveSize()
        {
            return _cmbMaxConcurrent.SelectedIndex switch
            {
                0 => 1,
                1 => 2,
                2 => 3,
                3 => 4,
                4 => 5,
                5 => 8,
                _ => 2
            };
        }

        /// <summary>
        /// Đảo chéo thứ tự máy theo từng Sub-Hub vật lý (Hub 4, Hub 5, Hub 6...) để trong mỗi đợt 2-3 máy,
        /// các máy không dồn tải 1.6GB super.img lên cùng 1 chip IC Hub 7-cổng.
        /// </summary>
        private static List<PhoneDeviceInfo> InterleaveDevicesAcrossSubHubs(IReadOnlyList<PhoneDeviceInfo> devices)
        {
            var buckets = devices
                .GroupBy(d =>
                {
                    if (string.IsNullOrWhiteSpace(d.UsbHubPortLabel)) return "HUB_UNKNOWN";
                    int dot = d.UsbHubPortLabel.IndexOf('•');
                    return dot > 0 ? d.UsbHubPortLabel[..dot].Trim() : d.UsbHubPortLabel;
                }, StringComparer.OrdinalIgnoreCase)
                .Select(g => new Queue<PhoneDeviceInfo>(g))
                .ToList();

            var result = new List<PhoneDeviceInfo>(devices.Count);
            while (buckets.Any(q => q.Count > 0))
            {
                foreach (var q in buckets)
                {
                    if (q.Count > 0)
                        result.Add(q.Dequeue());
                }
            }
            return result;
        }

        private void RenderLiveOdinSlots(IReadOnlyList<OdinSlotStatus> slots)
        {
            for (int i = 0; i < 8; i++)
            {
                var card = _slotCards[i];
                if (i < slots.Count && (!string.IsNullOrWhiteSpace(slots[i].ComLabel) || !string.IsNullOrWhiteSpace(slots[i].StageText)))
                {
                    var st = slots[i];
                    string stage = string.IsNullOrWhiteSpace(st.StageText) ? "CONNECTING" : st.StageText;
                    card.StageLabel.Text = stage;
                    card.TimerLabel.Text = string.IsNullOrWhiteSpace(st.TimerText) ? "00:00" : st.TimerText;
                    card.ComBadge.Text = string.IsNullOrWhiteSpace(st.ComLabel) ? $"ID:COM [{i}]" : st.ComLabel;
                    card.ComBadge.BackColor = Color.FromArgb(186, 230, 253);
                    card.ComBadge.ForeColor = Color.FromArgb(12, 74, 110);

                    if (stage.Contains("PASS", StringComparison.OrdinalIgnoreCase) ||
                        stage.Contains("RESET", StringComparison.OrdinalIgnoreCase))
                    {
                        card.StageLabel.BackColor = AccentPassGreen;
                        card.StageLabel.ForeColor = Color.White;
                        SetSlotCardProgress(card, 100, AccentPassGreen);
                    }
                    else if (stage.Contains("FAIL", StringComparison.OrdinalIgnoreCase) ||
                             stage.Contains("TREO", StringComparison.OrdinalIgnoreCase))
                    {
                        card.StageLabel.BackColor = AccentFailRed;
                        card.StageLabel.ForeColor = Color.White;
                        SetSlotCardProgress(card, st.ProgressPercent, AccentFailRed);
                    }
                    else
                    {
                        card.StageLabel.BackColor = AccentOdinBlue;
                        card.StageLabel.ForeColor = Color.White;
                        SetSlotCardProgress(card, st.ProgressPercent, AccentOdinCyan);
                    }
                }
                else
                {
                    card.StageLabel.Text = $"SLOT {i}";
                    card.StageLabel.BackColor = Color.FromArgb(26, 32, 46);
                    card.StageLabel.ForeColor = TextMuted;
                    card.TimerLabel.Text = "00:00";
                    card.ComBadge.Text = $"ID:COM [{i}]";
                    card.ComBadge.BackColor = Color.FromArgb(20, 24, 34);
                    card.ComBadge.ForeColor = Color.FromArgb(100, 116, 139);
                    SetSlotCardProgress(card, 0, AccentOdinCyan);
                }
            }
        }

        private void ResetUiState()
        {
            if (_isBusyFlashingOrRebooting) return;
            SetGlobalBanner("READY / SẴN SÀNG", Color.FromArgb(30, 64, 175));
            UpdateDeviceSummaryAndOdinSlots();
            AppendLog("🔄 Đã đặt lại trạng thái hiển thị khe Odin.");
        }

        // ===================== GITHUB OTA AUTO-UPDATE WORKFLOW =====================

        private async Task CheckOtaSilentlyOnStartupAsync()
        {
            try
            {
                OtaReleaseInfo info = await _ota.CheckForUpdateAsync();
                _cachedOtaRelease = info;

                if (IsDisposed) return;

                if (info.IsUpdateAvailable)
                {
                    _btnOtaHeader.Text = $"⬆️ Bản mới v{info.LatestVersionText}!";
                    _btnOtaHeader.BackColor = AccentPassGreen;
                    AppendLog($"⬆️ [OTA] Phát hiện bản cập nhật mới v{info.LatestVersionText} trên GitHub ({_ota.RepoOwner}/{_ota.RepoName})! Nhấn nút '⬆️ Bản mới v{info.LatestVersionText}!' ở góc trên để nâng cấp tự động.");
                }
                else
                {
                    _btnOtaHeader.Text = $"☁️ OTA v{info.CurrentVersionText} ✓";
                }
            }
            catch
            {
                // Silent on startup if offline or before initial release is published
            }
        }

        private async Task CheckAndOpenOtaDialogAsync()
        {
            if (_isBusyFlashingOrRebooting)
            {
                MessageBox.Show(
                    "Đang trong quá trình Flash ROM / chuyển Download Mode. Vui lòng chờ tác vụ hoàn tất trước khi cập nhật OTA!",
                    "Đang bận",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            string prevText = _btnOtaHeader.Text;
            _btnOtaHeader.Enabled = false;
            _btnOtaHeader.Text = "☁️ Đang kiểm tra...";

            try
            {
                AppendLog($"☁️ [OTA] Đang kiểm tra bản cập nhật từ GitHub ({_ota.RepoOwner}/{_ota.RepoName})...");
                OtaReleaseInfo info = await _ota.CheckForUpdateAsync();
                _cachedOtaRelease = info;

                if (info.IsUpdateAvailable)
                {
                    _btnOtaHeader.Text = $"⬆️ Bản mới v{info.LatestVersionText}!";
                    _btnOtaHeader.BackColor = AccentPassGreen;
                    AppendLog($"⬆️ [OTA] Đã có bản mới v{info.LatestVersionText} (Hiện tại: v{info.CurrentVersionText}).");
                }
                else
                {
                    _btnOtaHeader.Text = $"☁️ OTA v{info.CurrentVersionText} ✓";
                    _btnOtaHeader.BackColor = Color.FromArgb(30, 58, 95);
                    AppendLog($"✅ [OTA] Đang ở phiên bản mới nhất v{info.CurrentVersionText}.");
                }

                using var dlg = new OtaUpdateDialog(_ota, info);
                dlg.ShowDialog(this);

                if (dlg.UpdateTriggeredAndReadyToExit)
                {
                    AppendLog("🚀 [OTA] Đang đóng ứng dụng để trình cập nhật tự động tráo bản mới và khởi động lại...");
                    _watchTimer?.Stop();
                    Application.Exit();
                }
            }
            catch (Exception ex)
            {
                _btnOtaHeader.Text = prevText;
                AppendLog($"⚠️ [OTA] Không thể kiểm tra bản cập nhật từ GitHub: {ex.Message}");
                MessageBox.Show(
                    $"Không thể kết nối kiểm tra OTA trên GitHub ({_ota.RepoHtmlUrl}):\n\n{ex.Message}",
                    "Kiểm tra OTA",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            finally
            {
                if (!IsDisposed)
                    _btnOtaHeader.Enabled = true;
            }
        }

        // ===================== UI HELPERS =====================

        private void SetBusyUiState(bool busy, string? bannerText = null)
        {
            _isBusyFlashingOrRebooting = busy;
            _btnStartFlash.Enabled = !busy;
            _btnDownloadBootTop.Enabled = !busy;
            _btnBottomDownloadBoot.Enabled = !busy;
            _btnScanDevices.Enabled = !busy;
            _btnResetOdin.Enabled = !busy;
            _btnRebootNormal.Enabled = !busy;
            _btnAbortJob.Enabled = busy;

            if (!string.IsNullOrWhiteSpace(bannerText))
                SetGlobalBanner(bannerText, AccentOdinBlue);
        }

        private void SetGlobalBanner(string text, Color backColor)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => SetGlobalBanner(text, backColor)));
                return;
            }
            _lblGlobalBanner.Text = text;
            _lblGlobalBanner.BackColor = backColor;
        }

        private static void SetSlotCardProgress(SlotCardWidgets card, int pct, Color fillColor)
        {
            card.ProgressPercent = Math.Clamp(pct, 0, 100);
            card.ProgressFill.BackColor = fillColor;
            card.ProgressFill.Width = (int)Math.Round(card.ProgressTrack.Width * (card.ProgressPercent / 100.0));
        }

        private void AppendLog(string message)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => AppendLog(message)));
                return;
            }

            Color lineColor = Color.FromArgb(226, 232, 240);
            if (message.Contains("✅") || message.Contains("PASS") || message.Contains("RES OK"))
                lineColor = Color.FromArgb(74, 222, 128);
            else if (message.Contains("❌") || message.Contains("FAIL") || message.Contains("LỖI"))
                lineColor = Color.FromArgb(248, 113, 113);
            else if (message.Contains("⚠️") || message.Contains("⬇️") || message.Contains("⏳"))
                lineColor = Color.FromArgb(251, 191, 36);
            else if (message.StartsWith("[ODIN]", StringComparison.Ordinal))
                lineColor = Color.FromArgb(125, 211, 252);

            string line = $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
            _rtbLog.SelectionStart = _rtbLog.TextLength;
            _rtbLog.SelectionLength = 0;
            _rtbLog.SelectionColor = lineColor;
            _rtbLog.AppendText(line);
            _rtbLog.SelectionStart = _rtbLog.TextLength;
            _rtbLog.ScrollToCaret();
        }

        private static Button MakeFlatButton(string text, Size size, Color backColor, bool bold = false)
        {
            var btn = new Button
            {
                Text = text,
                Size = size,
                BackColor = backColor,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 9f, bold ? FontStyle.Bold : FontStyle.Regular)
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = Color.FromArgb(
                Math.Min(255, backColor.R + 28),
                Math.Min(255, backColor.G + 28),
                Math.Min(255, backColor.B + 28));
            return btn;
        }

        private static void StyleGrid(DataGridView dgv)
        {
            dgv.ColumnHeadersDefaultCellStyle.BackColor = BgHeader;
            dgv.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(125, 211, 252);
            dgv.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            dgv.ColumnHeadersDefaultCellStyle.SelectionBackColor = BgHeader;
            dgv.ColumnHeadersHeight = 32;
            dgv.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;

            dgv.DefaultCellStyle.BackColor = BgInput;
            dgv.DefaultCellStyle.ForeColor = TextPrimary;
            dgv.DefaultCellStyle.SelectionBackColor = Color.FromArgb(30, 58, 108);
            dgv.DefaultCellStyle.SelectionForeColor = Color.White;
            dgv.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(20, 25, 36);
            dgv.RowTemplate.Height = 30;
        }

        private static void EnableDoubleBuffering(Control ctrl)
        {
            typeof(Control)
                .GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.SetValue(ctrl, true, null);
        }
    }
}
