using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace MedalClone
{
    public class LevelMeterBar : Control
    {
        private float _level;
        public float Level
        {
            get { return _level; }
            set
            {
                float clamped = Math.Max(0f, Math.Min(1f, value));
                if (Math.Abs(_level - clamped) > 0.005f)
                {
                    _level = clamped;
                    Invalidate();
                }
            }
        }

        public LevelMeterBar()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Height = 8;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle rect = new Rectangle(0, 0, Width - 1, Height - 1);

            using (var bgBrush = new SolidBrush(Color.FromArgb(18, 20, 26)))
            {
                g.FillRectangle(bgBrush, ClientRectangle);
            }

            int fillW = (int)(Width * _level);
            if (fillW > 0)
            {
                Color barColor = _level > 0.85f
                    ? Color.FromArgb(239, 68, 68)
                    : (_level > 0.65f ? Color.FromArgb(245, 158, 11) : Color.FromArgb(16, 185, 129));
                using (var fgBrush = new SolidBrush(barColor))
                {
                    g.FillRectangle(fgBrush, 0, 0, fillW, Height);
                }
            }

            using (var pen = new Pen(Color.FromArgb(42, 47, 58)))
            {
                g.DrawRectangle(pen, rect);
            }
        }
    }

    public class MainForm : Form
    {
        private const int HOTKEY_ID_CLIP = 9001;
        private const int HOTKEY_ID_RECORD = 9002;
        private const int HOTKEY_ID_MUTEMIC = 9003;

        private static readonly Color BgDark = Color.FromArgb(17, 19, 24);
        private static readonly Color CardBg = Color.FromArgb(26, 29, 36);
        private static readonly Color CardBorder = Color.FromArgb(42, 47, 58);
        private static readonly Color InputBg = Color.FromArgb(19, 21, 27);
        private static readonly Color TextPrimary = Color.FromArgb(243, 244, 246);
        private static readonly Color TextSecondary = Color.FromArgb(156, 163, 175);
        private static readonly Color AccentOrange = Color.FromArgb(255, 87, 34);
        private static readonly Color AccentIndigo = Color.FromArgb(99, 102, 241);
        private static readonly Color AccentGreen = Color.FromArgb(16, 185, 129);
        private static readonly Color AccentRed = Color.FromArgb(239, 68, 68);

        private AppConfig _config;
        private ReplayEngine _engine;
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private System.Windows.Forms.Timer _uiTimer;
        private bool _allowExit;
        private bool _suppressEvents;

        // Top Bar Controls
        private Label _lblStatusBadge;
        private Label _lblBufferStats;
        private Button _btnSaveClipNow;
        private Button _btnManualRecord;
        private Button _btnToggleEngine;

        // Navigation Tabs
        private Button _btnTabCapture;
        private Button _btnTabAudio;
        private Button _btnTabHotkeys;
        private Panel _panelCaptureTab;
        private Panel _panelAudioTab;
        private Panel _panelHotkeysTab;

        // Capture & Quality Controls
        private ComboBox _cmbTargetMode;
        private ComboBox _cmbCaptureBackend;
        private ComboBox _cmbMonitors;
        private ComboBox _cmbWindows;
        private CheckBox _chkCropWindow;
        private CheckBox _chkCaptureCursor;
        private NumericUpDown _numClipSeconds;
        private ComboBox _cmbResolution;
        private ComboBox _cmbFps;
        private TrackBar _trkBitrate;
        private Label _lblBitrateVal;
        private ComboBox _cmbAudioBitrate;
        private Button _btnApplyCaptureSettings;

        // Audio & Discord Mixer Controls
        private ComboBox _cmbIsolationMode;
        private CheckBox _chkSysAudio;
        private ComboBox _cmbSysAudioDevice;
        private TrackBar _trkSysVolume;
        private Label _lblSysVolumeVal;
        private LevelMeterBar _meterSys;

        private CheckBox _chkAppAudio;
        private TextBox _txtAppProcesses;
        private ComboBox _cmbRunningApps;
        private ComboBox _cmbSecondaryDevice;
        private TrackBar _trkAppVolume;
        private Label _lblAppVolumeVal;
        private Label _lblAppStreamStatus;
        private LevelMeterBar _meterApp;

        private CheckBox _chkMicAudio;
        private CheckBox _chkMicMuted;
        private ComboBox _cmbMicDevice;
        private TrackBar _trkMicVolume;
        private Label _lblMicVolumeVal;
        private LevelMeterBar _meterMic;
        private Button _btnApplyAudioDevices;

        // Hotkeys & Storage Controls
        private Button _btnBindClipKey;
        private Button _btnBindRecKey;
        private Button _btnBindMuteKey;
        private int _bindingTargetId = 0; // 0 = none, 1 = clip, 2 = rec, 3 = mute

        private TextBox _txtSaveFolder;
        private CheckBox _chkPlaySound;
        private CheckBox _chkShowToast;
        private CheckBox _chkMinimizeToTray;
        private CheckBox _chkStartMinimized;
        private CheckBox _chkStartWithWindows;

        // Recent Clips Panel
        private ListBox _lstClips;
        private Label _lblClipDetails;
        private readonly List<FileInfo> _clipFiles = new List<FileInfo>();

        // Cached Lists
        private List<MonitorInfo> _monitors = new List<MonitorInfo>();
        private List<WindowTargetInfo> _windows = new List<WindowTargetInfo>();
        private List<AudioDeviceInfo> _renderDevices = new List<AudioDeviceInfo>();
        private List<AudioDeviceInfo> _captureDevices = new List<AudioDeviceInfo>();

        public MainForm(bool startMinimizedOverride)
        {
            _config = AppConfig.Load();
            _engine = new ReplayEngine(_config);
            _engine.OnClipSaved += Engine_OnClipSaved;
            _engine.OnStatusChanged += Engine_OnStatusChanged;

            InitializeWindowStyle();
            BuildUserInterface();
            InitializeTrayIcon();

            PopulateHardwareLists();
            LoadConfigIntoControls();
            RefreshClipsList();

            RegisterAllHotkeys();

            _uiTimer = new System.Windows.Forms.Timer { Interval = 50 };
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            if (_config.AutoStartBuffer)
            {
                _engine.Start();
            }

            if (startMinimizedOverride || _config.StartMinimizedToTray)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = false;
                Load += (s, e) => Hide();
            }
        }

        private void InitializeWindowStyle()
        {
            Text = "MedalClone — Lightweight Desktop & Gameplay Clipper";
            Size = new Size(1060, 720);
            MinimumSize = new Size(980, 660);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgDark;
            ForeColor = TextPrimary;
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular);
            KeyPreview = true;
            Icon = CreateAppIcon(AccentOrange);

            try
            {
                int darkMode = 1;
                NativeInterop.DwmSetWindowAttribute(Handle, 20, ref darkMode, sizeof(int));
            }
            catch { }
        }

        private static Icon CreateAppIcon(Color badgeColor)
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                using (var bgBrush = new SolidBrush(Color.FromArgb(28, 31, 40)))
                using (var borderPen = new Pen(badgeColor, 2.5f))
                {
                    g.FillEllipse(bgBrush, 2, 2, 28, 28);
                    g.DrawEllipse(borderPen, 2, 2, 28, 28);
                }

                using (var centerBrush = new SolidBrush(badgeColor))
                {
                    g.FillEllipse(centerBrush, 10, 10, 12, 12);
                }

                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        private void BuildUserInterface()
        {
            // 1. Top Header Bar
            var topBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 68,
                BackColor = Color.FromArgb(22, 25, 32),
                Padding = new Padding(18, 10, 18, 10)
            };
            topBar.Paint += (s, e) =>
            {
                using (var p = new Pen(CardBorder))
                    e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
            };

            var lblBrand = new Label
            {
                Text = "MEDALCLONE",
                Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                ForeColor = TextPrimary,
                Location = new Point(18, 12),
                AutoSize = true
            };
            var lblSubBrand = new Label
            {
                Text = "Native Instant Replay & Gameplay Clipper",
                Font = new Font("Segoe UI", 8.25f, FontStyle.Regular),
                ForeColor = TextSecondary,
                Location = new Point(20, 38),
                AutoSize = true
            };

            _lblStatusBadge = new Label
            {
                Text = "● BUFFERING",
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = AccentGreen,
                Location = new Point(265, 13),
                AutoSize = true
            };
            _lblBufferStats = new Label
            {
                Text = "Buffer: 0.0s / 30s  |  RAM: 0.0 MB  |  Target: Desktop",
                Font = new Font("Segoe UI", 8.75f, FontStyle.Regular),
                ForeColor = TextSecondary,
                Location = new Point(265, 36),
                AutoSize = true
            };

            var topRightPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Right,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Padding = new Padding(0, 6, 0, 0)
            };

            _btnSaveClipNow = CreateStyledButton("Save Clip (F8)", AccentOrange, 145, 36);
            _btnSaveClipNow.Click += (s, e) => TriggerClipSave();

            _btnManualRecord = CreateStyledButton("Record (F9)", AccentIndigo, 135, 36);
            _btnManualRecord.Click += (s, e) => TriggerManualRecordToggle();

            _btnToggleEngine = CreateStyledButton("Pause Buffer", Color.FromArgb(55, 65, 81), 115, 36);
            _btnToggleEngine.Click += (s, e) =>
            {
                if (_engine.IsRunning) _engine.Stop();
                else _engine.Start();
                UpdateEngineStatusUi();
            };

            topRightPanel.Controls.Add(_btnSaveClipNow);
            topRightPanel.Controls.Add(_btnManualRecord);
            topRightPanel.Controls.Add(_btnToggleEngine);

            topBar.Controls.Add(topRightPanel);
            topBar.Controls.Add(lblBrand);
            topBar.Controls.Add(lblSubBrand);
            topBar.Controls.Add(_lblStatusBadge);
            topBar.Controls.Add(_lblBufferStats);

            // 2. Main Split Body (Left: Settings Tabs, Right: Recent Clips Library)
            var mainContainer = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(16)
            };

            var rightClipsPanel = BuildClipsSidebar();
            rightClipsPanel.Dock = DockStyle.Right;
            rightClipsPanel.Width = 325;

            var leftSettingsHost = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(0, 0, 16, 0)
            };

            // Navigation Tab Strip
            var tabStrip = new Panel
            {
                Dock = DockStyle.Top,
                Height = 44,
                BackColor = BgDark
            };

            _btnTabCapture = CreateTabButton("1. Capture & Quality", 0, 195);
            _btnTabAudio = CreateTabButton("2. Audio & Discord Mixer", 202, 210);
            _btnTabHotkeys = CreateTabButton("3. Hotkeys & Storage", 419, 195);

            _btnTabCapture.Click += (s, e) => SwitchTab(0);
            _btnTabAudio.Click += (s, e) => SwitchTab(1);
            _btnTabHotkeys.Click += (s, e) => SwitchTab(2);

            tabStrip.Controls.Add(_btnTabCapture);
            tabStrip.Controls.Add(_btnTabAudio);
            tabStrip.Controls.Add(_btnTabHotkeys);

            var tabContentArea = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = CardBg,
                Padding = new Padding(18)
            };
            tabContentArea.Paint += (s, e) =>
            {
                using (var pen = new Pen(CardBorder))
                    e.Graphics.DrawRectangle(pen, 0, 0, tabContentArea.Width - 1, tabContentArea.Height - 1);
            };

            _panelCaptureTab = BuildCaptureAndQualityTab();
            _panelAudioTab = BuildAudioAndDiscordTab();
            _panelHotkeysTab = BuildHotkeysAndStorageTab();

            tabContentArea.Controls.Add(_panelCaptureTab);
            tabContentArea.Controls.Add(_panelAudioTab);
            tabContentArea.Controls.Add(_panelHotkeysTab);

            leftSettingsHost.Controls.Add(tabContentArea);
            leftSettingsHost.Controls.Add(tabStrip);

            mainContainer.Controls.Add(leftSettingsHost);
            mainContainer.Controls.Add(rightClipsPanel);

            Controls.Add(mainContainer);
            Controls.Add(topBar);

            SwitchTab(0);
        }

        private Panel BuildCaptureAndQualityTab()
        {
            var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            int y = 4;

            AddSectionHeader(p, "VIDEO CAPTURE SOURCE", "Choose whether to capture your full monitor, active fullscreen game, or a specific window.", ref y);

            AddLabel(p, "Capture Target Mode:", 8, y + 4);
            _cmbTargetMode = CreateComboBox(200, y, 360);
            _cmbTargetMode.Items.AddRange(new object[]
            {
                "Desktop / Monitor (Full Display Capture)",
                "Active Foreground Game (Auto-Tag Active Game)",
                "Specific Application / Game Window"
            });
            _cmbTargetMode.SelectedIndexChanged += (s, e) =>
            {
                UpdateCaptureModeVisibility();
                SaveAndSyncLiveSettings();
            };
            p.Controls.Add(_cmbTargetMode);
            y += 36;

            AddLabel(p, "Capture Engine / Backend:", 8, y + 4);
            _cmbCaptureBackend = CreateComboBox(200, y, 360);
            _cmbCaptureBackend.Items.AddRange(new object[]
            {
                "DXGI Desktop Duplication (Lowest Latency)",
                "Windows Graphics Capture — WGC (Best for DX12 / Borderless)"
            });
            _cmbCaptureBackend.SelectedIndexChanged += (s, e) =>
            {
                UpdateCaptureModeVisibility();
                SaveAndSyncLiveSettings();
            };
            p.Controls.Add(_cmbCaptureBackend);
            y += 36;

            AddLabel(p, "Display / Monitor:", 8, y + 4);
            _cmbMonitors = CreateComboBox(200, y, 285);
            _cmbMonitors.SelectedIndexChanged += (s, e) =>
            {
                if (!_suppressEvents) ApplyFullSettingsAndRestartEngine();
            };
            var btnRefreshMon = CreateSmallButton("Refresh", 492, y, 68);
            btnRefreshMon.Click += (s, e) => PopulateMonitors();
            p.Controls.Add(_cmbMonitors);
            p.Controls.Add(btnRefreshMon);
            y += 36;

            AddLabel(p, "Target Window / Game:", 8, y + 4);
            _cmbWindows = CreateComboBox(200, y, 285);
            _cmbWindows.SelectedIndexChanged += (s, e) => SaveAndSyncLiveSettings();
            var btnRefreshWin = CreateSmallButton("Refresh", 492, y, 68);
            btnRefreshWin.Click += (s, e) => PopulateWindows();
            p.Controls.Add(_cmbWindows);
            p.Controls.Add(btnRefreshWin);
            y += 34;

            _chkCropWindow = CreateCheckBox("Crop video to active window bounds when in Foreground Game mode", 200, y);
            _chkCropWindow.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkCropWindow);
            y += 26;

            _chkCaptureCursor = CreateCheckBox("Include mouse cursor in captured clips", 200, y);
            _chkCaptureCursor.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkCaptureCursor);
            y += 34;

            AddDivider(p, ref y);
            AddSectionHeader(p, "CLIP LENGTH & ENCODING QUALITY", "Configure instant replay duration, resolution, frame rate, and hardware H.264 bitrate.", ref y);

            AddLabel(p, "Clip Length (Seconds):", 8, y + 4);
            _numClipSeconds = new NumericUpDown
            {
                Location = new Point(200, y),
                Width = 80,
                Minimum = 5,
                Maximum = 600,
                Value = 30,
                BackColor = InputBg,
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
            };
            _numClipSeconds.ValueChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_numClipSeconds);

            // Quick preset buttons for clip length
            int[] presets = new int[] { 15, 30, 60, 120, 180, 300 };
            int px = 290;
            foreach (int sec in presets)
            {
                int capturedSec = sec;
                string label = sec >= 60 ? (sec / 60) + "m" : sec + "s";
                var btnPre = CreateSmallButton(label, px, y, 42);
                btnPre.Click += (s, e) => { _numClipSeconds.Value = capturedSec; };
                p.Controls.Add(btnPre);
                px += 46;
            }
            y += 38;

            AddLabel(p, "Video Resolution:", 8, y + 4);
            _cmbResolution = CreateComboBox(200, y, 180);
            _cmbResolution.Items.AddRange(new object[]
            {
                "Native (Monitor Resolution)",
                "1440p (2560 x 1440)",
                "1080p (1920 x 1080)",
                "720p (1280 x 720)"
            });
            _cmbResolution.SelectedIndexChanged += (s, e) =>
            {
                if (!_suppressEvents) ApplyFullSettingsAndRestartEngine();
            };
            p.Controls.Add(_cmbResolution);

            AddLabel(p, "Frame Rate:", 395, y + 4);
            _cmbFps = CreateComboBox(475, y, 90);
            _cmbFps.Items.AddRange(new object[] { "30 FPS", "60 FPS", "120 FPS" });
            _cmbFps.SelectedIndexChanged += (s, e) =>
            {
                if (!_suppressEvents) ApplyFullSettingsAndRestartEngine();
            };
            p.Controls.Add(_cmbFps);
            y += 38;

            AddLabel(p, "Video Bitrate (Mbps):", 8, y + 4);
            _trkBitrate = new TrackBar
            {
                Location = new Point(195, y),
                Width = 290,
                Minimum = 5,
                Maximum = 80,
                TickFrequency = 5,
                Value = 15,
                AutoSize = false,
                Height = 28
            };
            _lblBitrateVal = new Label
            {
                Text = "15 Mbps",
                Location = new Point(492, y + 4),
                AutoSize = true,
                Font = new Font("Segoe UI", 9.25f, FontStyle.Bold),
                ForeColor = AccentOrange
            };
            _trkBitrate.ValueChanged += (s, e) =>
            {
                _lblBitrateVal.Text = _trkBitrate.Value + " Mbps";
            };
            _trkBitrate.MouseUp += (s, e) =>
            {
                if (!_suppressEvents && _config.VideoBitrateMbps != _trkBitrate.Value)
                    ApplyFullSettingsAndRestartEngine();
            };
            p.Controls.Add(_trkBitrate);
            p.Controls.Add(_lblBitrateVal);
            y += 36;

            AddLabel(p, "Audio Bitrate:", 8, y + 4);
            _cmbAudioBitrate = CreateComboBox(200, y, 180);
            _cmbAudioBitrate.Items.AddRange(new object[] { "128 kbps (Standard)", "160 kbps (High)", "192 kbps (Studio)" });
            _cmbAudioBitrate.SelectedIndexChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_cmbAudioBitrate);

            _btnApplyCaptureSettings = CreateStyledButton("Restart Capture Engine", AccentIndigo, 235, 34);
            _btnApplyCaptureSettings.Location = new Point(395, y - 2);
            _btnApplyCaptureSettings.Click += (s, e) => ApplyFullSettingsAndRestartEngine();
            p.Controls.Add(_btnApplyCaptureSettings);

            return p;
        }

        private Panel BuildAudioAndDiscordTab()
        {
            var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            int y = 4;

            AddSectionHeader(p, "AUDIO ISOLATION & DESKTOP AUDIO", "Control desktop/game audio and isolate specific applications like Discord using Windows Process Loopback.", ref y);

            AddLabel(p, "Audio Capture Mode:", 8, y + 4);
            _cmbIsolationMode = CreateComboBox(180, y, 395);
            _cmbIsolationMode.Items.AddRange(new object[]
            {
                "All System Audio + Independent App Volume (Recommended)",
                "Target Game + Selected Apps Only (Exclude Browser/Music)"
            });
            _cmbIsolationMode.SelectedIndexChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_cmbIsolationMode);
            y += 36;

            // 1. System / Game Audio
            _chkSysAudio = CreateCheckBox("Enable System / Game Audio", 8, y);
            _chkSysAudio.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _chkSysAudio.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkSysAudio);

            _cmbSysAudioDevice = CreateComboBox(245, y - 2, 330);
            _cmbSysAudioDevice.SelectedIndexChanged += (s, e) =>
            {
                if (!_suppressEvents) ApplyFullSettingsAndRestartEngine();
            };
            p.Controls.Add(_cmbSysAudioDevice);
            y += 30;

            AddLabel(p, "System Volume:", 26, y + 2);
            _trkSysVolume = CreateVolumeSlider(145, y, out _lblSysVolumeVal);
            _trkSysVolume.ValueChanged += (s, e) =>
            {
                _lblSysVolumeVal.Text = _trkSysVolume.Value + "%";
                SaveAndSyncLiveSettings();
            };
            p.Controls.Add(_trkSysVolume);
            p.Controls.Add(_lblSysVolumeVal);

            _meterSys = new LevelMeterBar { Location = new Point(405, y + 8), Width = 170 };
            p.Controls.Add(_meterSys);
            y += 32;

            AddDivider(p, ref y);

            // 2. Configurable Application Audio (Discord, TeamSpeak, etc.)
            _chkAppAudio = CreateCheckBox("Enable Application Audio (e.g. Discord Voice Chat)", 8, y);
            _chkAppAudio.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _chkAppAudio.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkAppAudio);

            _lblAppStreamStatus = new Label
            {
                Text = "Process Loopback Ready",
                Location = new Point(365, y + 2),
                AutoSize = true,
                ForeColor = AccentGreen,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold)
            };
            p.Controls.Add(_lblAppStreamStatus);
            y += 28;

            AddLabel(p, "Included App Names:", 26, y + 4);
            _txtAppProcesses = new TextBox
            {
                Location = new Point(165, y),
                Width = 175,
                BackColor = InputBg,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Text = "Discord"
            };
            _txtAppProcesses.TextChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_txtAppProcesses);

            _cmbRunningApps = CreateComboBox(348, y, 155);
            var btnAddApp = CreateSmallButton("+ Add", 509, y, 65);
            btnAddApp.Click += (s, e) =>
            {
                if (_cmbRunningApps.SelectedItem != null)
                {
                    string proc = _cmbRunningApps.SelectedItem.ToString();
                    if (string.IsNullOrWhiteSpace(_txtAppProcesses.Text))
                        _txtAppProcesses.Text = proc;
                    else if (_txtAppProcesses.Text.IndexOf(proc, StringComparison.OrdinalIgnoreCase) < 0)
                        _txtAppProcesses.Text = _txtAppProcesses.Text.Trim() + ", " + proc;
                    SaveAndSyncLiveSettings();
                }
            };
            p.Controls.Add(_cmbRunningApps);
            p.Controls.Add(btnAddApp);
            y += 32;

            AddLabel(p, "Chat Output Device:", 26, y + 4);
            _cmbSecondaryDevice = CreateComboBox(165, y, 410);
            _cmbSecondaryDevice.SelectedIndexChanged += (s, e) =>
            {
                if (!_suppressEvents) ApplyFullSettingsAndRestartEngine();
            };
            p.Controls.Add(_cmbSecondaryDevice);
            y += 30;

            AddLabel(p, "App Audio Volume:", 26, y + 2);
            _trkAppVolume = CreateVolumeSlider(145, y, out _lblAppVolumeVal);
            _trkAppVolume.ValueChanged += (s, e) =>
            {
                _lblAppVolumeVal.Text = _trkAppVolume.Value + "%";
                SaveAndSyncLiveSettings();
            };
            p.Controls.Add(_trkAppVolume);
            p.Controls.Add(_lblAppVolumeVal);

            _meterApp = new LevelMeterBar { Location = new Point(405, y + 8), Width = 170 };
            p.Controls.Add(_meterApp);
            y += 32;

            AddDivider(p, ref y);

            // 3. Microphone Capture
            _chkMicAudio = CreateCheckBox("Enable Microphone Capture", 8, y);
            _chkMicAudio.Font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            _chkMicAudio.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkMicAudio);

            _chkMicMuted = CreateCheckBox("Mute Mic (F10)", 215, y);
            _chkMicMuted.ForeColor = AccentOrange;
            _chkMicMuted.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkMicMuted);

            _cmbMicDevice = CreateComboBox(340, y - 2, 235);
            _cmbMicDevice.SelectedIndexChanged += (s, e) =>
            {
                if (!_suppressEvents) ApplyFullSettingsAndRestartEngine();
            };
            p.Controls.Add(_cmbMicDevice);
            y += 30;

            AddLabel(p, "Mic Volume:", 26, y + 2);
            _trkMicVolume = CreateVolumeSlider(145, y, out _lblMicVolumeVal);
            _trkMicVolume.ValueChanged += (s, e) =>
            {
                _lblMicVolumeVal.Text = _trkMicVolume.Value + "%";
                SaveAndSyncLiveSettings();
            };
            p.Controls.Add(_trkMicVolume);
            p.Controls.Add(_lblMicVolumeVal);

            _meterMic = new LevelMeterBar { Location = new Point(405, y + 8), Width = 170 };
            p.Controls.Add(_meterMic);
            y += 34;

            var btnRefreshAudio = CreateSmallButton("Refresh Audio & Apps", 26, y, 160);
            btnRefreshAudio.Height = 32;
            btnRefreshAudio.Click += (s, e) => PopulateAudioDevicesAndApps();
            p.Controls.Add(btnRefreshAudio);

            _btnApplyAudioDevices = CreateStyledButton("Restart Audio Streams", AccentIndigo, 260, 32);
            _btnApplyAudioDevices.Location = new Point(315, y);
            _btnApplyAudioDevices.Click += (s, e) => ApplyFullSettingsAndRestartEngine();
            p.Controls.Add(_btnApplyAudioDevices);

            return p;
        }

        private Panel BuildHotkeysAndStorageTab()
        {
            var p = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            int y = 4;

            AddSectionHeader(p, "GLOBAL IN-GAME HOTKEYS", "Click any hotkey button below and press your desired key or key combination.", ref y);

            AddLabel(p, "Save Instant Replay Clip:", 8, y + 6);
            _btnBindClipKey = CreateStyledButton("F8", Color.FromArgb(45, 52, 66), 210, 34);
            _btnBindClipKey.Location = new Point(220, y);
            _btnBindClipKey.Click += (s, e) => StartHotkeyBinding(1, _btnBindClipKey);
            p.Controls.Add(_btnBindClipKey);
            y += 42;

            AddLabel(p, "Start / Stop Manual Recording:", 8, y + 6);
            _btnBindRecKey = CreateStyledButton("F9", Color.FromArgb(45, 52, 66), 210, 34);
            _btnBindRecKey.Location = new Point(220, y);
            _btnBindRecKey.Click += (s, e) => StartHotkeyBinding(2, _btnBindRecKey);
            p.Controls.Add(_btnBindRecKey);
            y += 42;

            AddLabel(p, "Toggle Microphone Mute:", 8, y + 6);
            _btnBindMuteKey = CreateStyledButton("F10", Color.FromArgb(45, 52, 66), 210, 34);
            _btnBindMuteKey.Location = new Point(220, y);
            _btnBindMuteKey.Click += (s, e) => StartHotkeyBinding(3, _btnBindMuteKey);
            p.Controls.Add(_btnBindMuteKey);
            y += 44;

            AddDivider(p, ref y);
            AddSectionHeader(p, "CLIP SAVE LOCATION & SYSTEM PREFERENCES", "Choose where your MP4 clips are saved and how MedalClone behaves in the background.", ref y);

            AddLabel(p, "Clips Save Folder:", 8, y + 4);
            _txtSaveFolder = new TextBox
            {
                Location = new Point(145, y),
                Width = 285,
                BackColor = InputBg,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            _txtSaveFolder.TextChanged += (s, e) =>
            {
                if (!_suppressEvents)
                {
                    SaveAndSyncLiveSettings();
                    RefreshClipsList();
                }
            };

            var btnBrowse = CreateSmallButton("Browse...", 436, y - 1, 72);
            btnBrowse.Click += (s, e) =>
            {
                using (var fbd = new FolderBrowserDialog())
                {
                    fbd.SelectedPath = _config.GetEffectiveSaveFolder();
                    fbd.Description = "Select folder where clips will be saved:";
                    if (fbd.ShowDialog(this) == DialogResult.OK)
                    {
                        _txtSaveFolder.Text = fbd.SelectedPath;
                        SaveAndSyncLiveSettings();
                        RefreshClipsList();
                    }
                }
            };

            var btnOpenDir = CreateSmallButton("Open", 514, y - 1, 60);
            btnOpenDir.Click += (s, e) => OpenSaveFolder();

            p.Controls.Add(_txtSaveFolder);
            p.Controls.Add(btnBrowse);
            p.Controls.Add(btnOpenDir);
            y += 38;

            _chkPlaySound = CreateCheckBox("Play audio confirmation chime when a clip is saved", 8, y);
            _chkPlaySound.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkPlaySound);
            y += 28;

            _chkShowToast = CreateCheckBox("Show system tray notification when a clip is saved", 8, y);
            _chkShowToast.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkShowToast);
            y += 28;

            _chkMinimizeToTray = CreateCheckBox("Keep running in System Tray when closing window", 8, y);
            _chkMinimizeToTray.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkMinimizeToTray);
            y += 28;

            _chkStartMinimized = CreateCheckBox("Start minimized in System Tray on launch", 8, y);
            _chkStartMinimized.CheckedChanged += (s, e) => SaveAndSyncLiveSettings();
            p.Controls.Add(_chkStartMinimized);
            y += 28;

            _chkStartWithWindows = CreateCheckBox("Launch MedalClone automatically when Windows starts", 8, y);
            _chkStartWithWindows.CheckedChanged += (s, e) =>
            {
                if (!_suppressEvents)
                    AppConfig.SetStartWithWindows(_chkStartWithWindows.Checked);
            };
            p.Controls.Add(_chkStartWithWindows);

            return p;
        }

        private Panel BuildClipsSidebar()
        {
            var card = new Panel
            {
                Size = new Size(325, 580),
                BackColor = CardBg,
                Padding = new Padding(14)
            };
            card.Paint += (s, e) =>
            {
                using (var pen = new Pen(CardBorder))
                    e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
            };

            var lblHeader = new Label
            {
                Text = "RECENT CLIPS",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                ForeColor = TextPrimary,
                Location = new Point(14, 14),
                AutoSize = true
            };

            var btnRefreshClips = CreateSmallButton("Refresh", 242, 11, 68);
            btnRefreshClips.Click += (s, e) => RefreshClipsList();

            _lstClips = new ListBox
            {
                Location = new Point(14, 44),
                Width = 296,
                Height = 385,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = InputBg,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 9f),
                IntegralHeight = false
            };
            _lstClips.SelectedIndexChanged += (s, e) => UpdateSelectedClipDetails();
            _lstClips.DoubleClick += (s, e) => PlaySelectedClip();

            var bottomPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 140
            };

            _lblClipDetails = new Label
            {
                Text = "Select a clip to view details or double-click to play.",
                ForeColor = TextSecondary,
                Font = new Font("Segoe UI", 8.25f),
                Location = new Point(0, 4),
                Size = new Size(296, 34)
            };

            var btnPlay = CreateStyledButton("▶ Play Clip", AccentOrange, 144, 32);
            btnPlay.Location = new Point(0, 42);
            btnPlay.Click += (s, e) => PlaySelectedClip();

            var btnCopyDiscord = CreateStyledButton("Copy for Discord", AccentIndigo, 144, 32);
            btnCopyDiscord.Location = new Point(152, 42);
            btnCopyDiscord.Click += (s, e) => CopySelectedClipToClipboard();

            var btnExplorer = CreateSmallButton("Show in Folder", 0, 82, 144);
            btnExplorer.Height = 30;
            btnExplorer.Click += (s, e) => ShowSelectedClipInExplorer();

            var btnDelete = CreateSmallButton("Delete Clip", 152, 82, 144);
            btnDelete.Height = 30;
            btnDelete.ForeColor = AccentRed;
            btnDelete.Click += (s, e) => DeleteSelectedClip();

            bottomPanel.Controls.Add(_lblClipDetails);
            bottomPanel.Controls.Add(btnPlay);
            bottomPanel.Controls.Add(btnCopyDiscord);
            bottomPanel.Controls.Add(btnExplorer);
            bottomPanel.Controls.Add(btnDelete);

            card.Controls.Add(lblHeader);
            card.Controls.Add(btnRefreshClips);
            card.Controls.Add(_lstClips);
            card.Controls.Add(bottomPanel);

            return card;
        }

        private void InitializeTrayIcon()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Items.Add("Save Instant Replay Clip", null, (s, e) => TriggerClipSave());
            _trayMenu.Items.Add("Start / Stop Manual Recording", null, (s, e) => TriggerManualRecordToggle());
            _trayMenu.Items.Add("-");
            _trayMenu.Items.Add("Open Clips Folder", null, (s, e) => OpenSaveFolder());
            _trayMenu.Items.Add("Open MedalClone Settings", null, (s, e) => RestoreFromTray());
            _trayMenu.Items.Add("-");
            _trayMenu.Items.Add("Exit MedalClone", null, (s, e) =>
            {
                _allowExit = true;
                Close();
            });

            _trayIcon = new NotifyIcon
            {
                Icon = Icon,
                Text = "MedalClone — Buffering Instant Replay",
                ContextMenuStrip = _trayMenu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
        }

        private void RestoreFromTray()
        {
            Show();
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Activate();
        }

        private void SwitchTab(int index)
        {
            _panelCaptureTab.Visible = (index == 0);
            _panelAudioTab.Visible = (index == 1);
            _panelHotkeysTab.Visible = (index == 2);

            StyleTabButton(_btnTabCapture, index == 0);
            StyleTabButton(_btnTabAudio, index == 1);
            StyleTabButton(_btnTabHotkeys, index == 2);
        }

        private void StyleTabButton(Button btn, bool active)
        {
            btn.BackColor = active ? CardBg : Color.FromArgb(20, 22, 28);
            btn.ForeColor = active ? AccentOrange : TextSecondary;
            btn.Font = new Font("Segoe UI", 9.25f, active ? FontStyle.Bold : FontStyle.Regular);
        }

        private void PopulateHardwareLists()
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try
            {
                PopulateMonitors();
                PopulateWindows();
                PopulateAudioDevicesAndApps();
            }
            finally
            {
                _suppressEvents = prev;
            }
        }

        private void PopulateMonitors()
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try
            {
                _monitors = AppConfig.EnumerateMonitors();
                _cmbMonitors.Items.Clear();
                int selIdx = 0;
                for (int i = 0; i < _monitors.Count; i++)
                {
                    _cmbMonitors.Items.Add(_monitors[i]);
                    if (!string.IsNullOrEmpty(_config.SelectedMonitorDevice) &&
                        string.Equals(_monitors[i].DeviceName, _config.SelectedMonitorDevice, StringComparison.OrdinalIgnoreCase))
                    {
                        selIdx = i;
                    }
                }
                if (_cmbMonitors.Items.Count > 0)
                    _cmbMonitors.SelectedIndex = selIdx;
            }
            finally
            {
                _suppressEvents = prev;
            }
        }

        private void PopulateWindows()
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try
            {
                _windows = AppConfig.EnumerateVisibleWindows();
                _cmbWindows.Items.Clear();
                int selIdx = 0;
                for (int i = 0; i < _windows.Count; i++)
                {
                    _cmbWindows.Items.Add(_windows[i]);
                    if (!string.IsNullOrEmpty(_config.SpecificWindowProcess) &&
                        string.Equals(_windows[i].ProcessName, _config.SpecificWindowProcess, StringComparison.OrdinalIgnoreCase))
                    {
                        selIdx = i;
                    }
                }
                if (_cmbWindows.Items.Count > 0)
                    _cmbWindows.SelectedIndex = selIdx;
            }
            finally
            {
                _suppressEvents = prev;
            }
        }

        private void PopulateAudioDevicesAndApps()
        {
            bool prev = _suppressEvents;
            _suppressEvents = true;
            try
            {
                _renderDevices = AppConfig.EnumerateAudioDevices(false);
                _captureDevices = AppConfig.EnumerateAudioDevices(true);

                _cmbSysAudioDevice.Items.Clear();
                _cmbSecondaryDevice.Items.Clear();
                _cmbSecondaryDevice.Items.Add("None (Use Process Loopback Only)");

                int sysSel = 0;
                int secSel = 0;
                for (int i = 0; i < _renderDevices.Count; i++)
                {
                    var d = _renderDevices[i];
                    _cmbSysAudioDevice.Items.Add(d);
                    if (!string.IsNullOrEmpty(_config.SystemAudioDeviceId) && d.Id == _config.SystemAudioDeviceId)
                        sysSel = i;

                    if (!d.IsDefault)
                    {
                        int idx = _cmbSecondaryDevice.Items.Add(d);
                        if (!string.IsNullOrEmpty(_config.SecondaryAudioDeviceId) && d.Id == _config.SecondaryAudioDeviceId)
                            secSel = idx;
                    }
                }
                if (_cmbSysAudioDevice.Items.Count > 0) _cmbSysAudioDevice.SelectedIndex = sysSel;
                _cmbSecondaryDevice.SelectedIndex = secSel;

                _cmbMicDevice.Items.Clear();
                int micSel = 0;
                for (int i = 0; i < _captureDevices.Count; i++)
                {
                    var d = _captureDevices[i];
                    _cmbMicDevice.Items.Add(d);
                    if (!string.IsNullOrEmpty(_config.MicDeviceId) && d.Id == _config.MicDeviceId)
                        micSel = i;
                }
                if (_cmbMicDevice.Items.Count > 0) _cmbMicDevice.SelectedIndex = micSel;

                // Populate running processes for quick Application Audio selection
                _cmbRunningApps.Items.Clear();
                var seenProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string[] commonVoiceApps = new string[] { "Discord", "TeamSpeak3", "Spotify", "chrome", "msedge", "firefox", "vlc" };
                foreach (string c in commonVoiceApps)
                {
                    if (Process.GetProcessesByName(c).Length > 0 && seenProcs.Add(c))
                        _cmbRunningApps.Items.Add(c);
                }
                foreach (var w in AppConfig.EnumerateVisibleWindows())
                {
                    if (seenProcs.Add(w.ProcessName))
                        _cmbRunningApps.Items.Add(w.ProcessName);
                }
                if (_cmbRunningApps.Items.Count == 0)
                {
                    _cmbRunningApps.Items.Add("Discord");
                }
                _cmbRunningApps.SelectedIndex = 0;
            }
            finally
            {
                _suppressEvents = prev;
            }
        }

        private void LoadConfigIntoControls()
        {
            _suppressEvents = true;
            try
            {
                _cmbTargetMode.SelectedIndex = (int)_config.TargetMode;
                _cmbCaptureBackend.SelectedIndex = (int)_config.CaptureBackend;
                _chkCropWindow.Checked = _config.CropToWindowInGameMode;
                _chkCaptureCursor.Checked = _config.CaptureMouseCursor;
                _numClipSeconds.Value = Math.Max(5, Math.Min(600, _config.ClipLengthSeconds));

                if (_config.OutputHeight <= 0) _cmbResolution.SelectedIndex = 0;
                else if (_config.OutputHeight >= 1440) _cmbResolution.SelectedIndex = 1;
                else if (_config.OutputHeight >= 1080) _cmbResolution.SelectedIndex = 2;
                else _cmbResolution.SelectedIndex = 3;

                if (_config.Fps <= 30) _cmbFps.SelectedIndex = 0;
                else if (_config.Fps >= 120) _cmbFps.SelectedIndex = 2;
                else _cmbFps.SelectedIndex = 1;

                _trkBitrate.Value = Math.Max(5, Math.Min(80, _config.VideoBitrateMbps));
                _lblBitrateVal.Text = _trkBitrate.Value + " Mbps";

                if (_config.AudioBitrateKbps <= 128) _cmbAudioBitrate.SelectedIndex = 0;
                else if (_config.AudioBitrateKbps >= 192) _cmbAudioBitrate.SelectedIndex = 2;
                else _cmbAudioBitrate.SelectedIndex = 1;

                _cmbIsolationMode.SelectedIndex = (int)_config.IsolationMode;
                _chkSysAudio.Checked = _config.EnableSystemAudio;
                _trkSysVolume.Value = Math.Max(0, Math.Min(200, _config.SystemAudioVolumePercent));
                _lblSysVolumeVal.Text = _trkSysVolume.Value + "%";

                _chkAppAudio.Checked = _config.EnableAppAudio;
                _txtAppProcesses.Text = _config.AppAudioProcesses;
                _trkAppVolume.Value = Math.Max(0, Math.Min(200, _config.AppAudioVolumePercent));
                _lblAppVolumeVal.Text = _trkAppVolume.Value + "%";

                _chkMicAudio.Checked = _config.EnableMicAudio;
                _chkMicMuted.Checked = _config.MicMuted;
                _trkMicVolume.Value = Math.Max(0, Math.Min(200, _config.MicVolumePercent));
                _lblMicVolumeVal.Text = _trkMicVolume.Value + "%";

                UpdateHotkeyButtonTexts();

                _txtSaveFolder.Text = _config.GetEffectiveSaveFolder();
                _chkPlaySound.Checked = _config.PlaySoundOnClip;
                _chkShowToast.Checked = _config.ShowNotificationOnClip;
                _chkMinimizeToTray.Checked = _config.MinimizeToTrayOnClose;
                _chkStartMinimized.Checked = _config.StartMinimizedToTray;
                _chkStartWithWindows.Checked = AppConfig.GetStartWithWindows();

                UpdateCaptureModeVisibility();
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        private void UpdateCaptureModeVisibility()
        {
            int mode = _cmbTargetMode.SelectedIndex;
            _cmbWindows.Enabled = (mode == 2);
            _chkCropWindow.Enabled = (mode == 1 && _cmbCaptureBackend.SelectedIndex == 0);
        }

        private void ReadControlsIntoConfig()
        {
            _config.TargetMode = (CaptureTargetMode)Math.Max(0, _cmbTargetMode.SelectedIndex);
            _config.CaptureBackend = (CaptureBackendMode)Math.Max(0, _cmbCaptureBackend.SelectedIndex);
            if (_cmbMonitors.SelectedItem is MonitorInfo)
                _config.SelectedMonitorDevice = ((MonitorInfo)_cmbMonitors.SelectedItem).DeviceName;

            if (_cmbWindows.SelectedItem is WindowTargetInfo)
            {
                var wt = (WindowTargetInfo)_cmbWindows.SelectedItem;
                _config.SpecificWindowProcess = wt.ProcessName;
                _config.SpecificWindowTitle = wt.Title;
            }

            _config.CropToWindowInGameMode = _chkCropWindow.Checked;
            _config.CaptureMouseCursor = _chkCaptureCursor.Checked;
            _config.ClipLengthSeconds = (int)_numClipSeconds.Value;

            switch (_cmbResolution.SelectedIndex)
            {
                case 0: _config.OutputHeight = 0; break;
                case 1: _config.OutputHeight = 1440; break;
                case 2: _config.OutputHeight = 1080; break;
                case 3: _config.OutputHeight = 720; break;
            }

            switch (_cmbFps.SelectedIndex)
            {
                case 0: _config.Fps = 30; break;
                case 1: _config.Fps = 60; break;
                case 2: _config.Fps = 120; break;
            }

            _config.VideoBitrateMbps = _trkBitrate.Value;
            switch (_cmbAudioBitrate.SelectedIndex)
            {
                case 0: _config.AudioBitrateKbps = 128; break;
                case 1: _config.AudioBitrateKbps = 160; break;
                case 2: _config.AudioBitrateKbps = 192; break;
            }

            _config.IsolationMode = (AudioIsolationMode)Math.Max(0, _cmbIsolationMode.SelectedIndex);
            _config.EnableSystemAudio = _chkSysAudio.Checked;
            if (_cmbSysAudioDevice.SelectedItem is AudioDeviceInfo)
                _config.SystemAudioDeviceId = ((AudioDeviceInfo)_cmbSysAudioDevice.SelectedItem).Id;
            _config.SystemAudioVolumePercent = _trkSysVolume.Value;

            _config.EnableAppAudio = _chkAppAudio.Checked;
            _config.AppAudioProcesses = _txtAppProcesses.Text.Trim();
            if (_cmbSecondaryDevice.SelectedItem is AudioDeviceInfo)
                _config.SecondaryAudioDeviceId = ((AudioDeviceInfo)_cmbSecondaryDevice.SelectedItem).Id;
            else
                _config.SecondaryAudioDeviceId = "";
            _config.AppAudioVolumePercent = _trkAppVolume.Value;

            _config.EnableMicAudio = _chkMicAudio.Checked;
            _config.MicMuted = _chkMicMuted.Checked;
            if (_cmbMicDevice.SelectedItem is AudioDeviceInfo)
                _config.MicDeviceId = ((AudioDeviceInfo)_cmbMicDevice.SelectedItem).Id;
            _config.MicVolumePercent = _trkMicVolume.Value;

            string folderInput = _txtSaveFolder.Text.Trim();
            _config.SaveFolder = string.IsNullOrEmpty(folderInput) ? AppConfig.GetDefaultSaveFolder() : folderInput;
            _config.PlaySoundOnClip = _chkPlaySound.Checked;
            _config.ShowNotificationOnClip = _chkShowToast.Checked;
            _config.MinimizeToTrayOnClose = _chkMinimizeToTray.Checked;
            _config.StartMinimizedToTray = _chkStartMinimized.Checked;
        }

        private void SaveAndSyncLiveSettings()
        {
            if (_suppressEvents) return;
            ReadControlsIntoConfig();
            _config.Save();
            _engine.UpdateLiveAudioSettings(_config);
        }

        private void ApplyFullSettingsAndRestartEngine()
        {
            ReadControlsIntoConfig();
            _config.Save();
            _engine.RestartWithConfig(_config);
            UpdateEngineStatusUi();
        }

        private void StartHotkeyBinding(int targetId, Button btn)
        {
            _bindingTargetId = targetId;
            btn.Text = "Press any key... (Esc to cancel)";
            btn.BackColor = AccentOrange;
            Focus();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (_bindingTargetId != 0)
            {
                Keys keyCode = keyData & Keys.KeyCode;
                if (keyCode == Keys.ControlKey || keyCode == Keys.ShiftKey || keyCode == Keys.Menu || keyCode == Keys.LWin || keyCode == Keys.RWin)
                {
                    return true;
                }

                if (keyCode != Keys.Escape)
                {
                    uint mods = 0;
                    if ((keyData & Keys.Control) != 0) mods |= NativeInterop.MOD_CONTROL;
                    if ((keyData & Keys.Alt) != 0) mods |= NativeInterop.MOD_ALT;
                    if ((keyData & Keys.Shift) != 0) mods |= NativeInterop.MOD_SHIFT;

                    if (_bindingTargetId == 1)
                    {
                        _config.ClipHotkeyModifiers = mods;
                        _config.ClipHotkeyKey = keyCode;
                    }
                    else if (_bindingTargetId == 2)
                    {
                        _config.RecordHotkeyModifiers = mods;
                        _config.RecordHotkeyKey = keyCode;
                    }
                    else if (_bindingTargetId == 3)
                    {
                        _config.MuteMicHotkeyModifiers = mods;
                        _config.MuteMicHotkeyKey = keyCode;
                    }

                    _config.Save();
                    RegisterAllHotkeys();
                }

                _bindingTargetId = 0;
                UpdateHotkeyButtonTexts();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void UpdateHotkeyButtonTexts()
        {
            string clipHk = AppConfig.FormatHotkey(_config.ClipHotkeyModifiers, _config.ClipHotkeyKey);
            string recHk = AppConfig.FormatHotkey(_config.RecordHotkeyModifiers, _config.RecordHotkeyKey);
            string muteHk = AppConfig.FormatHotkey(_config.MuteMicHotkeyModifiers, _config.MuteMicHotkeyKey);

            _btnBindClipKey.Text = clipHk;
            _btnBindClipKey.BackColor = Color.FromArgb(45, 52, 66);

            _btnBindRecKey.Text = recHk;
            _btnBindRecKey.BackColor = Color.FromArgb(45, 52, 66);

            _btnBindMuteKey.Text = muteHk;
            _btnBindMuteKey.BackColor = Color.FromArgb(45, 52, 66);

            _btnSaveClipNow.Text = string.Format("Save Clip ({0})", clipHk);
            if (!_engine.IsManualRecording)
                _btnManualRecord.Text = string.Format("Record ({0})", recHk);
            _chkMicMuted.Text = string.Format("Mute Mic ({0})", muteHk);
        }

        private bool _clipKeyWasDown;
        private bool _recKeyWasDown;
        private bool _muteKeyWasDown;
        private int _lastClipTriggerTick;
        private int _lastRecTriggerTick;
        private int _lastMuteTriggerTick;
        private DateTime _clipSavedFlashUntil = DateTime.MinValue;
        private string _lastSavedClipName = "";

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterAllHotkeys();
        }

        private void RegisterAllHotkeys()
        {
            try
            {
                if (!IsHandleCreated) return;
                NativeInterop.UnregisterHotKey(Handle, HOTKEY_ID_CLIP);
                NativeInterop.UnregisterHotKey(Handle, HOTKEY_ID_RECORD);
                NativeInterop.UnregisterHotKey(Handle, HOTKEY_ID_MUTEMIC);

                if (_config.ClipHotkeyKey != Keys.None)
                    NativeInterop.RegisterHotKey(Handle, HOTKEY_ID_CLIP, _config.ClipHotkeyModifiers | NativeInterop.MOD_NOREPEAT, (uint)_config.ClipHotkeyKey);
                if (_config.RecordHotkeyKey != Keys.None)
                    NativeInterop.RegisterHotKey(Handle, HOTKEY_ID_RECORD, _config.RecordHotkeyModifiers | NativeInterop.MOD_NOREPEAT, (uint)_config.RecordHotkeyKey);
                if (_config.MuteMicHotkeyKey != Keys.None)
                    NativeInterop.RegisterHotKey(Handle, HOTKEY_ID_MUTEMIC, _config.MuteMicHotkeyModifiers | NativeInterop.MOD_NOREPEAT, (uint)_config.MuteMicHotkeyKey);
            }
            catch { }
        }

        private static bool IsHotkeyCurrentlyPressed(uint modifiers, Keys key)
        {
            if (key == Keys.None) return false;
            if ((NativeInterop.GetAsyncKeyState((int)key) & 0x8000) == 0) return false;

            if ((modifiers & NativeInterop.MOD_CONTROL) != 0 && (NativeInterop.GetAsyncKeyState((int)Keys.ControlKey) & 0x8000) == 0)
                return false;
            if ((modifiers & NativeInterop.MOD_ALT) != 0 && (NativeInterop.GetAsyncKeyState((int)Keys.Menu) & 0x8000) == 0)
                return false;
            if ((modifiers & NativeInterop.MOD_SHIFT) != 0 && (NativeInterop.GetAsyncKeyState((int)Keys.ShiftKey) & 0x8000) == 0)
                return false;

            return true;
        }

        private void PollGlobalHotkeys()
        {
            if (_bindingTargetId != 0) return;

            int now = Environment.TickCount;

            bool clipDown = IsHotkeyCurrentlyPressed(_config.ClipHotkeyModifiers, _config.ClipHotkeyKey);
            if (clipDown && !_clipKeyWasDown && unchecked(now - _lastClipTriggerTick) > 450)
            {
                _lastClipTriggerTick = now;
                TriggerClipSave();
            }
            _clipKeyWasDown = clipDown;

            bool recDown = IsHotkeyCurrentlyPressed(_config.RecordHotkeyModifiers, _config.RecordHotkeyKey);
            if (recDown && !_recKeyWasDown && unchecked(now - _lastRecTriggerTick) > 450)
            {
                _lastRecTriggerTick = now;
                TriggerManualRecordToggle();
            }
            _recKeyWasDown = recDown;

            bool muteDown = IsHotkeyCurrentlyPressed(_config.MuteMicHotkeyModifiers, _config.MuteMicHotkeyKey);
            if (muteDown && !_muteKeyWasDown && unchecked(now - _lastMuteTriggerTick) > 450)
            {
                _lastMuteTriggerTick = now;
                _chkMicMuted.Checked = !_chkMicMuted.Checked;
                SaveAndSyncLiveSettings();
            }
            _muteKeyWasDown = muteDown;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == NativeInterop.WM_HOTKEY && _bindingTargetId == 0)
            {
                int now = Environment.TickCount;
                int id = m.WParam.ToInt32();
                if (id == HOTKEY_ID_CLIP)
                {
                    if (unchecked(now - _lastClipTriggerTick) > 450)
                    {
                        _lastClipTriggerTick = now;
                        TriggerClipSave();
                    }
                    return;
                }
                else if (id == HOTKEY_ID_RECORD)
                {
                    if (unchecked(now - _lastRecTriggerTick) > 450)
                    {
                        _lastRecTriggerTick = now;
                        TriggerManualRecordToggle();
                    }
                    return;
                }
                else if (id == HOTKEY_ID_MUTEMIC)
                {
                    if (unchecked(now - _lastMuteTriggerTick) > 450)
                    {
                        _lastMuteTriggerTick = now;
                        _chkMicMuted.Checked = !_chkMicMuted.Checked;
                        SaveAndSyncLiveSettings();
                    }
                    return;
                }
            }
            base.WndProc(ref m);
        }

        private void TriggerClipSave()
        {
            if (!_engine.IsRunning)
            {
                MessageBox.Show(this, "Instant Replay buffer is currently paused. Click 'Resume Buffer' first.", "MedalClone", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _lblStatusBadge.Text = "● SAVING CLIP...";
            _lblStatusBadge.ForeColor = Color.FromArgb(245, 158, 11);
            _engine.TriggerInstantClipSave();
        }

        private void TriggerManualRecordToggle()
        {
            if (!_engine.IsRunning) _engine.Start();
            _engine.ToggleManualRecording();
            UpdateEngineStatusUi();
        }

        private void Engine_OnClipSaved(object sender, ClipSavedEventArgs e)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => Engine_OnClipSaved(sender, e)));
                return;
            }

            _lastSavedClipName = Path.GetFileName(e.FilePath);
            _clipSavedFlashUntil = DateTime.UtcNow.AddSeconds(2.5);
            UpdateEngineStatusUi();
            RefreshClipsList();

            if (_config.ShowNotificationOnClip && _trayIcon != null)
            {
                string title = e.IsManualRecording ? "Recording Saved!" : "Instant Replay Clip Saved!";
                string body = string.Format("{0} ({1:F1}s, {2:F1} MB)", Path.GetFileName(e.FilePath), e.DurationSeconds, e.FileSizeBytes / (1024.0 * 1024.0));
                _trayIcon.ShowBalloonTip(3000, title, body, ToolTipIcon.Info);
            }
        }

        private void Engine_OnStatusChanged(object sender, string status)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => UpdateEngineStatusUi()));
                return;
            }
            UpdateEngineStatusUi();
        }

        private void UpdateEngineStatusUi()
        {
            string recHk = AppConfig.FormatHotkey(_config.RecordHotkeyModifiers, _config.RecordHotkeyKey);
            if (DateTime.UtcNow < _clipSavedFlashUntil)
            {
                _lblStatusBadge.Text = "✔ CLIP SAVED!";
                _lblStatusBadge.ForeColor = AccentGreen;
            }
            else if (!_engine.IsRunning)
            {
                _lblStatusBadge.Text = "⏸ BUFFER PAUSED";
                _lblStatusBadge.ForeColor = TextSecondary;
                _btnToggleEngine.Text = "Resume Buffer";
                _btnManualRecord.Text = string.Format("Record ({0})", recHk);
                _btnManualRecord.BackColor = AccentIndigo;
            }
            else if (_engine.IsManualRecording)
            {
                _lblStatusBadge.Text = "● RECORDING LIVE";
                _lblStatusBadge.ForeColor = AccentRed;
                _btnToggleEngine.Text = "Pause Buffer";
                _btnManualRecord.Text = string.Format("Stop Rec ({0})", recHk);
                _btnManualRecord.BackColor = AccentRed;
            }
            else
            {
                _lblStatusBadge.Text = string.Format("● BUFFERING ({0:F0} FPS)", _engine.CurrentFps);
                _lblStatusBadge.ForeColor = AccentGreen;
                _btnToggleEngine.Text = "Pause Buffer";
                _btnManualRecord.Text = string.Format("Record ({0})", recHk);
                _btnManualRecord.BackColor = AccentIndigo;
            }
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            PollGlobalHotkeys();

            // Update Audio Peak Meters
            _meterSys.Level = _engine.SystemPeakLevel;
            _meterApp.Level = _engine.AppPeakLevel;
            _meterMic.Level = _engine.MicPeakLevel;

            int activeAppStreams = _engine.ActiveAppStreamCount;
            _lblAppStreamStatus.Text = activeAppStreams > 0
                ? string.Format("● Capturing {0} App Audio Source(s)", activeAppStreams)
                : "Waiting for target app (e.g. Discord)...";
            _lblAppStreamStatus.ForeColor = activeAppStreams > 0 ? AccentGreen : TextSecondary;

            double bufSec, recSec;
            long memBytes;
            _engine.GetBufferStats(out bufSec, out memBytes, out recSec);

            UpdateEngineStatusUi();

            string recInfo = _engine.IsManualRecording ? string.Format("  |  REC: {0:F1}s", recSec) : "";
            _lblBufferStats.Text = string.Format(
                "Buffer: {0:F1}s / {1}s  |  RAM: {2:F1} MB  |  Target: {3}{4}  |  Path: {5}",
                bufSec, _config.ClipLengthSeconds, memBytes / (1024.0 * 1024.0), _engine.ActiveTargetName, recInfo, _engine.CapturePathStatus);
        }

        private void RefreshClipsList()
        {
            try
            {
                _lstClips.BeginUpdate();
                try
                {
                    _clipFiles.Clear();
                    _lstClips.Items.Clear();

                    string dir = _config.GetEffectiveSaveFolder();
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    {
                        var di = new DirectoryInfo(dir);
                        FileInfo[] files = di.GetFiles("*.mp4");
                        Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));

                        foreach (var f in files)
                        {
                            _clipFiles.Add(f);
                            double mb = f.Length / (1024.0 * 1024.0);
                            _lstClips.Items.Add(string.Format("{0}  ({1:F1} MB)", f.Name, mb));
                        }
                    }
                }
                finally
                {
                    _lstClips.EndUpdate();
                }

                if (_lstClips.Items.Count > 0)
                {
                    _lstClips.SelectedIndex = 0;
                    UpdateSelectedClipDetails();
                }
                else
                {
                    _lblClipDetails.ForeColor = TextSecondary;
                    _lblClipDetails.Text = "No clips saved yet. Press " + AppConfig.FormatHotkey(_config.ClipHotkeyModifiers, _config.ClipHotkeyKey) + " to save your first clip!";
                }
            }
            catch { }
        }

        private FileInfo GetSelectedClipFile()
        {
            int idx = _lstClips.SelectedIndex;
            if (idx >= 0 && idx < _clipFiles.Count)
                return _clipFiles[idx];
            return null;
        }

        private void UpdateSelectedClipDetails()
        {
            FileInfo f = GetSelectedClipFile();
            if (f == null) return;
            _lblClipDetails.ForeColor = TextSecondary;
            _lblClipDetails.Text = string.Format("{0}\nCreated: {1:g}   Size: {2:F2} MB",
                f.Name, f.CreationTime, f.Length / (1024.0 * 1024.0));
        }

        private void PlaySelectedClip()
        {
            FileInfo f = GetSelectedClipFile();
            if (f != null && f.Exists)
            {
                try { Process.Start(new ProcessStartInfo(f.FullName) { UseShellExecute = true }); } catch { }
            }
        }

        private void CopySelectedClipToClipboard()
        {
            FileInfo f = GetSelectedClipFile();
            if (f != null && f.Exists)
            {
                try
                {
                    var files = new StringCollection { f.FullName };
                    Clipboard.SetFileDropList(files);
                    _lblClipDetails.Text = "✔ Copied clip file to clipboard! Press Ctrl+V in Discord to share.";
                    _lblClipDetails.ForeColor = AccentGreen;
                }
                catch { }
            }
        }

        private void ShowSelectedClipInExplorer()
        {
            FileInfo f = GetSelectedClipFile();
            if (f != null && f.Exists)
            {
                try { Process.Start("explorer.exe", "/select,\"" + f.FullName + "\""); } catch { }
            }
            else
            {
                OpenSaveFolder();
            }
        }

        private void DeleteSelectedClip()
        {
            FileInfo f = GetSelectedClipFile();
            if (f != null && f.Exists)
            {
                if (MessageBox.Show(this, "Delete '" + f.Name + "' permanently?", "Delete Clip", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                {
                    try { f.Delete(); } catch { }
                    RefreshClipsList();
                }
            }
        }

        private void OpenSaveFolder()
        {
            try
            {
                string dir = _config.GetEffectiveSaveFolder();
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing && _config.MinimizeToTrayOnClose)
            {
                e.Cancel = true;
                Hide();
                ShowInTaskbar = false;
                if (_trayIcon != null)
                {
                    _trayIcon.ShowBalloonTip(2000, "MedalClone Running in Background",
                        "Press " + AppConfig.FormatHotkey(_config.ClipHotkeyModifiers, _config.ClipHotkeyKey) + " anytime to save a clip.",
                        ToolTipIcon.Info);
                }
                return;
            }

            _uiTimer.Stop();
            NativeInterop.UnregisterHotKey(Handle, HOTKEY_ID_CLIP);
            NativeInterop.UnregisterHotKey(Handle, HOTKEY_ID_RECORD);
            NativeInterop.UnregisterHotKey(Handle, HOTKEY_ID_MUTEMIC);
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            if (_engine != null)
            {
                _engine.Dispose();
            }
            base.OnFormClosing(e);
        }

        // =====================================================================
        // UI Helper Builders
        // =====================================================================
        private static void AddSectionHeader(Panel parent, string title, string subtitle, ref int y)
        {
            var lblT = new Label
            {
                Text = title,
                Font = new Font("Segoe UI", 9.75f, FontStyle.Bold),
                ForeColor = AccentOrange,
                Location = new Point(8, y),
                AutoSize = true
            };
            var lblS = new Label
            {
                Text = subtitle,
                Font = new Font("Segoe UI", 8.25f),
                ForeColor = TextSecondary,
                Location = new Point(8, y + 19),
                AutoSize = true
            };
            parent.Controls.Add(lblT);
            parent.Controls.Add(lblS);
            y += 44;
        }

        private static void AddDivider(Panel parent, ref int y)
        {
            var div = new Panel
            {
                Location = new Point(8, y),
                Size = new Size(575, 1),
                BackColor = CardBorder
            };
            parent.Controls.Add(div);
            y += 14;
        }

        private static Label AddLabel(Panel parent, string text, int x, int y)
        {
            var lbl = new Label
            {
                Text = text,
                Location = new Point(x, y),
                AutoSize = true,
                ForeColor = TextPrimary
            };
            parent.Controls.Add(lbl);
            return lbl;
        }

        private static ComboBox CreateComboBox(int x, int y, int width)
        {
            return new ComboBox
            {
                Location = new Point(x, y),
                Width = width,
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = InputBg,
                ForeColor = TextPrimary,
                FlatStyle = FlatStyle.Flat
            };
        }

        private static CheckBox CreateCheckBox(string text, int x, int y)
        {
            return new CheckBox
            {
                Text = text,
                Location = new Point(x, y),
                AutoSize = true,
                ForeColor = TextPrimary
            };
        }

        private static Button CreateStyledButton(string text, Color bg, int width, int height)
        {
            var btn = new Button
            {
                Text = text,
                Size = new Size(width, height),
                BackColor = bg,
                ForeColor = Color.White,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Margin = new Padding(6, 0, 0, 0)
            };
            btn.FlatAppearance.BorderSize = 0;
            return btn;
        }

        private static Button CreateSmallButton(string text, int x, int y, int width)
        {
            var btn = new Button
            {
                Text = text,
                Location = new Point(x, y),
                Size = new Size(width, 25),
                BackColor = Color.FromArgb(40, 45, 56),
                ForeColor = TextPrimary,
                FlatStyle = FlatStyle.Flat,
                Font = new Font("Segoe UI", 8.25f, FontStyle.Regular),
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderColor = CardBorder;
            btn.FlatAppearance.BorderSize = 1;
            return btn;
        }

        private static Button CreateTabButton(string text, int x, int width)
        {
            var btn = new Button
            {
                Text = text,
                Location = new Point(x, 4),
                Size = new Size(width, 38),
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = CardBorder;
            return btn;
        }

        private static TrackBar CreateVolumeSlider(int x, int y, out Label valueLabel)
        {
            var trk = new TrackBar
            {
                Location = new Point(x, y),
                Width = 195,
                Minimum = 0,
                Maximum = 200,
                TickFrequency = 25,
                Value = 100,
                AutoSize = false,
                Height = 26
            };
            valueLabel = new Label
            {
                Text = "100%",
                Location = new Point(x + 200, y + 3),
                AutoSize = true,
                ForeColor = TextPrimary,
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold)
            };
            return trk;
        }
    }
}
