using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using OdinFlashStudio.Core;

namespace OdinFlashStudio.UI
{
    public sealed class OtaUpdateDialog : Form
    {
        private readonly OtaUpdaterService _otaService;
        private readonly OtaReleaseInfo _release;
        private CancellationTokenSource? _downloadCts;
        private bool _isDownloading;

        private Label _lblStatus = null!;
        private Panel _progTrack = null!;
        private Panel _progFill = null!;
        private Button _btnUpdateNow = null!;
        private Button _btnOpenGitHub = null!;
        private Button _btnClose = null!;
        private int _pct;

        public bool UpdateTriggeredAndReadyToExit { get; private set; }

        public OtaUpdateDialog(OtaUpdaterService otaService, OtaReleaseInfo release)
        {
            _otaService = otaService;
            _release = release;
            BuildUi();
        }

        private void BuildUi()
        {
            Text = _release.IsUpdateAvailable
                ? $"⬆️ Có Bản Cập Nhật OTA Mới v{_release.LatestVersionText}"
                : $"☁️ Thông Tin Phiên Bản OTA (v{_release.CurrentVersionText})";

            Size = new Size(620, 470);
            MinimumSize = new Size(560, 420);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.FromArgb(18, 22, 31);
            ForeColor = Color.FromArgb(241, 245, 249);
            Font = new Font("Segoe UI", 9.3f, FontStyle.Regular);

            var pnlTop = new Panel
            {
                Dock = DockStyle.Top,
                Height = 94,
                Padding = new Padding(16, 12, 16, 10),
                BackColor = Color.FromArgb(26, 32, 46)
            };

            string headline = _release.IsUpdateAvailable
                ? $"🚀 Đã có bản cập nhật mới: v{_release.LatestVersionText} (Hiện tại: v{_release.CurrentVersionText})"
                : $"✅ Bạn đang dùng phiên bản mới nhất (v{_release.CurrentVersionText})";

            var lblHeadline = new Label
            {
                Text = headline,
                Font = new Font("Segoe UI", 11f, FontStyle.Bold),
                ForeColor = _release.IsUpdateAvailable
                    ? Color.FromArgb(74, 222, 128)
                    : Color.FromArgb(125, 211, 252),
                AutoSize = true,
                Location = new Point(16, 14)
            };

            string meta = $"Nguồn: {_release.SourceChannel}  •  Repo: {_otaService.RepoOwner}/{_otaService.RepoName}";
            if (!string.IsNullOrWhiteSpace(_release.PublishedAtText))
                meta += $"  •  Phát hành: {_release.PublishedAtText}";
            if (_release.AssetSizeBytes > 0)
                meta += $"  •  Gói: {TarPartitionEntry.FormatBytes(_release.AssetSizeBytes)}";

            var lblMeta = new Label
            {
                Text = meta,
                ForeColor = Color.FromArgb(148, 163, 184),
                AutoSize = true,
                Location = new Point(16, 44)
            };

            var lblTitle = new Label
            {
                Text = _release.ReleaseTitle,
                ForeColor = Color.FromArgb(226, 232, 240),
                Font = new Font("Segoe UI", 9f, FontStyle.Italic),
                AutoSize = true,
                Location = new Point(16, 66)
            };

            pnlTop.Controls.AddRange(new Control[] { lblHeadline, lblMeta, lblTitle });

            var pnlBottom = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 104,
                Padding = new Padding(16, 8, 16, 12),
                BackColor = Color.FromArgb(23, 27, 38)
            };

            _lblStatus = new Label
            {
                Text = _release.IsUpdateAvailable
                    ? "Nhấn 'Tải & Cập Nhật Ngay' để tự động nâng cấp và khởi động lại ứng dụng."
                    : "Ứng dụng đang ở bản mới nhất trên GitHub.",
                ForeColor = Color.FromArgb(186, 230, 253),
                Location = new Point(16, 8),
                Size = new Size(572, 20)
            };

            _progTrack = new Panel
            {
                Location = new Point(16, 32),
                Size = new Size(572, 12),
                BackColor = Color.FromArgb(35, 43, 61)
            };
            _progFill = new Panel
            {
                Dock = DockStyle.Left,
                Width = 0,
                BackColor = Color.FromArgb(14, 165, 233)
            };
            _progTrack.Controls.Add(_progFill);
            _progTrack.SizeChanged += (_, _) =>
            {
                _progFill.Width = (int)Math.Round(_progTrack.Width * (_pct / 100.0));
            };

            _btnUpdateNow = MakeBtn(
                _release.IsUpdateAvailable ? "⬇️ Tải & Cập Nhật Ngay" : "🔄 Cài Đặt Lại Bản Này",
                new Point(16, 54),
                new Size(225, 36),
                _release.IsUpdateAvailable ? Color.FromArgb(22, 163, 74) : Color.FromArgb(51, 65, 85),
                bold: true);
            _btnUpdateNow.Enabled = !string.IsNullOrWhiteSpace(_release.DownloadUrl);
            _btnUpdateNow.Click += async (_, _) => await StartDownloadAndInstallAsync();

            _btnOpenGitHub = MakeBtn("🌐 Xem Trên GitHub", new Point(250, 54), new Size(175, 36), Color.FromArgb(37, 99, 235));
            _btnOpenGitHub.Click += (_, _) =>
            {
                string url = !string.IsNullOrWhiteSpace(_release.HtmlReleaseUrl)
                    ? _release.HtmlReleaseUrl
                    : _otaService.RepoHtmlUrl;
                try
                {
                    Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
                }
                catch
                {
                }
            };

            _btnClose = MakeBtn("Đóng", new Point(498, 54), new Size(90, 36), Color.FromArgb(71, 85, 105));
            _btnClose.Click += (_, _) =>
            {
                if (_isDownloading)
                    _downloadCts?.Cancel();
                else
                    Close();
            };

            pnlBottom.Controls.AddRange(new Control[]
            {
                _lblStatus, _progTrack, _btnUpdateNow, _btnOpenGitHub, _btnClose
            });

            var pnlMid = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(16, 10, 16, 10)
            };

            var lblNotes = new Label
            {
                Text = "📋 Nội dung cập nhật (Changelog):",
                Dock = DockStyle.Top,
                Height = 22,
                Font = new Font("Segoe UI", 9.2f, FontStyle.Bold),
                ForeColor = Color.FromArgb(125, 211, 252)
            };

            var txtNotes = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(12, 15, 22),
                ForeColor = Color.FromArgb(226, 232, 240),
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 9.2f, FontStyle.Regular),
                Text = (_release.Changelog ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n")
            };

            pnlMid.Controls.Add(txtNotes);
            pnlMid.Controls.Add(lblNotes);

            Controls.Add(pnlMid);
            Controls.Add(pnlBottom);
            Controls.Add(pnlTop);

            FormClosing += (_, e) =>
            {
                if (_isDownloading && !UpdateTriggeredAndReadyToExit)
                {
                    _downloadCts?.Cancel();
                }
            };
        }

        private async System.Threading.Tasks.Task StartDownloadAndInstallAsync()
        {
            if (_isDownloading) return;
            _isDownloading = true;
            _btnUpdateNow.Enabled = false;
            _btnClose.Text = "Hủy Tải";
            _downloadCts = new CancellationTokenSource();

            var prog = new Progress<OtaDownloadProgress>(p =>
            {
                _pct = Math.Clamp(p.Percent, 0, 100);
                _progFill.Width = (int)Math.Round(_progTrack.Width * (_pct / 100.0));
                _lblStatus.Text = p.StatusText;
            });

            try
            {
                await _otaService.DownloadAndStageSelfUpdateAsync(_release, prog, _downloadCts.Token);
                UpdateTriggeredAndReadyToExit = true;
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (OperationCanceledException)
            {
                _lblStatus.Text = "⚠️ Đã hủy tải gói cập nhật OTA.";
                _pct = 0;
                _progFill.Width = 0;
            }
            catch (Exception ex)
            {
                _lblStatus.Text = "❌ Lỗi cập nhật: " + ex.Message;
                MessageBox.Show(
                    $"Không thể tải hoặc cài đặt bản cập nhật OTA:\n\n{ex.Message}",
                    "Lỗi OTA Update",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                _isDownloading = false;
                _btnUpdateNow.Enabled = true;
                _btnClose.Text = "Đóng";
            }
        }

        private static Button MakeBtn(string text, Point loc, Size sz, Color bg, bool bold = false)
        {
            var b = new Button
            {
                Text = text,
                Location = loc,
                Size = sz,
                BackColor = bg,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 9.1f, bold ? FontStyle.Bold : FontStyle.Regular)
            };
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.BorderColor = Color.FromArgb(
                Math.Min(255, bg.R + 28),
                Math.Min(255, bg.G + 28),
                Math.Min(255, bg.B + 28));
            return b;
        }
    }
}
