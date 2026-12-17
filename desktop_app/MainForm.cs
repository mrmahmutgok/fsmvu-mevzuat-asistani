using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FsmvuMevzuatAsistani.Models;
using FsmvuMevzuatAsistani.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace FsmvuMevzuatAsistani;

public sealed class MainForm : Form
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    // Win32 / DWM Custom Chrome & Theme Sync interop (Windows 10 1809+ and Windows 11 safe)
    private const int WM_SETTINGCHANGE = 0x001A;
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NCCALCSIZE_PARAMS
    {
        public RECT rgrc0;
        public RECT rgrc1;
        public RECT rgrc2;
        public IntPtr lppos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight; }

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hWnd, ref MARGINS pMarInset);

    private readonly SettingsService _settings;
    private readonly KvkkMaskingService _kvkk;
    private readonly LocalOcrService _ocr;
    private readonly DocumentParserService _parser;
    private readonly AnnouncementSyncService _announcements;
    private readonly KnowledgeBaseService _kb;
    private readonly QuotaTrackerService _quota;
    private readonly AiChatService _chat;
    private readonly GoogleWorkspaceService _workspace;
    private readonly CalculatorsService _calculators;
    private readonly OnlineRefreshService _onlineRefresh;
    private readonly UpdateService _updater;

    // Legacy macro-capable Office formats (.doc, .xls, .rtf) are intentionally EXCLUDED from direct shell open (D8)
    private static readonly HashSet<string> SafeAttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".xlsx", ".csv", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".txt", ".odt", ".ods"
    };

    private static readonly HashSet<string> AllowedDropImportExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".md", ".txt"
    };

    private readonly WebView2 _webView;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private Font? _trayBoldFont;
    private readonly Icon? _appIcon;
    private readonly System.Windows.Forms.Timer _annSyncTimer;
    private readonly System.Windows.Forms.Timer _updateCheckTimer;
    private readonly SemaphoreSlim _updateCheckGate = new(1, 1);
    private DateTime _lastUpdateCheckUtc = DateTime.MinValue;
    private string _lastTrayNotifiedBuildKey = "";
    private bool _pendingUpdateFromBalloon;
    private readonly bool _startMinimized;
    private bool _allowRealExit;

    public MainForm(bool startMinimized = false)
    {
        _startMinimized = startMinimized;
        var baseDir = AppContext.BaseDirectory;
        _settings = new SettingsService();
        _kvkk = new KvkkMaskingService();
        _ocr = new LocalOcrService(_kvkk);
        _parser = new DocumentParserService(_ocr);
        _announcements = new AnnouncementSyncService(_settings, baseDir);
        _kb = new KnowledgeBaseService(_settings, _parser, _announcements, baseDir);
        _quota = new QuotaTrackerService(_settings);
        _chat = new AiChatService(_kb, _settings, _quota, _kvkk, _ocr);
        _workspace = new GoogleWorkspaceService(_settings, _kvkk);
        _calculators = new CalculatorsService();
        _onlineRefresh = new OnlineRefreshService(_kb);
        _updater = new UpdateService(_settings);

        bool initialDark = _settings.ResolveEffectiveDarkMode();
        _settings.Current.DarkMode = initialDark;

        Text = "FSMVÜ Öğrenci İşleri — Mevzuat ve Prosedür Asistanı";
        Width = 1420;
        Height = 880;
        MinimumSize = new Size(920, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = GetThemeCanvasColor(initialDark);
        DoubleBuffered = true;
        AllowDrop = true;

        _appIcon = LoadAppIcon(baseDir);
        if (_appIcon is not null) Icon = _appIcon;

        _trayMenu = BuildTrayMenu();
        _trayIcon = new NotifyIcon
        {
            Icon = _appIcon ?? SystemIcons.Application,
            Text = $"FSMVÜ Mevzuat Asistanı v{BuildConfig.VisibleVersion}",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = BackColor
        };
        _webView.KeyDown += (_, e) =>
        {
            if (e.Control && e.Shift && e.KeyCode == Keys.H)
            {
                try
                {
                    _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        type = "hostShortcut",
                        shortcut = "togglePrivacy"
                    }, JsonOpts));
                    e.Handled = true;
                }
                catch { }
            }
            else if (e.KeyCode == Keys.Escape)
            {
                try
                {
                    _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        type = "hostShortcut",
                        shortcut = "escape"
                    }, JsonOpts));
                }
                catch { }
            }
        };
        Controls.Add(_webView);

        _trayIcon.BalloonTipClosed += (_, _) => _pendingUpdateFromBalloon = false;
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            RestoreFromTray();
            if (_pendingUpdateFromBalloon)
            {
                _pendingUpdateFromBalloon = false;
                try
                {
                    _webView?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        type = "focusUpdateBanner"
                    }, JsonOpts));
                }
                catch { }
            }
        };

        _annSyncTimer = new System.Windows.Forms.Timer { Interval = 20 * 60 * 1000 };
        _annSyncTimer.Tick += async (_, _) => await RunBackgroundSyncAsync();

        _updateCheckTimer = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 };
        _updateCheckTimer.Tick += async (_, _) => await RunBackgroundUpdateCheckAsync();

        _workspace.NewMailDetected += OnWorkspaceNewMailDetected;

        Resize += (_, _) => PushWindowState();
        HandleCreated += (_, _) => ApplyNativeWindowEffects(_settings.ResolveEffectiveDarkMode());
        SystemEvents.UserPreferenceChanged += OnSystemUserPreferenceChanged;

        Load += async (_, _) =>
        {
            // Sweep any crash-leftover temporary PII/OCR/installer files in background
            _ = Task.Run(CleanupOrphanTempFiles);

            if (_startMinimized)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = true;
                Hide();
            }

            await InitializeWebViewAsync(baseDir);

            if (_workspace.IsConnected)
            {
                _workspace.StartLiveListener();
            }

            if (_settings.Current.AutoSyncAnnouncements)
            {
                _annSyncTimer.Start();
            }

            if (_workspace.IsConnected || _settings.Current.AutoSyncAnnouncements)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2200);
                    await RunBackgroundSyncAsync();
                });
            }

            if (_settings.Current.AutoCheckUpdates)
            {
                _updateCheckTimer.Start();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(4500);
                    await RunBackgroundUpdateCheckAsync();
                });
            }
        };
        FormClosing += OnMainFormClosing;
    }

    private static Color GetThemeCanvasColor(bool darkMode) =>
        darkMode ? Color.FromArgb(10, 19, 24) : Color.FromArgb(244, 247, 250);

    private void ApplyNativeWindowEffects(bool darkMode)
    {
        try
        {
            if (!IsHandleCreated) return;
            // Subtle 1px frame shadow extension so borderless window retains native Windows drop shadow
            var margins = new MARGINS { cxLeftWidth = 0, cxRightWidth = 0, cyTopHeight = 1, cyBottomHeight = 0 };
            _ = DwmExtendFrameIntoClientArea(Handle, ref margins);

            int darkVal = darkMode ? 1 : 0;
            _ = DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

            // Windows 11 (Build 22000+) native rounded corners — cleanly skipped on Windows 10
            if (Environment.OSVersion.Version.Build >= 22000)
            {
                int cornerPref = DWMWCP_ROUND;
                _ = DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));
            }
        }
        catch { /* Old Windows 10 builds cleanly ignore unsupported DWM attributes */ }
    }

    private void ApplyWebViewPreferredColorScheme(string? themeMode)
    {
        try
        {
            var profile = _webView.CoreWebView2?.Profile;
            if (profile is null) return;
            var m = (themeMode ?? "system").Trim().ToLowerInvariant();
            profile.PreferredColorScheme = m switch
            {
                "dark" => CoreWebView2PreferredColorScheme.Dark,
                "light" => CoreWebView2PreferredColorScheme.Light,
                _ => CoreWebView2PreferredColorScheme.Auto
            };
        }
        catch { }
    }

    private void SyncWindowThemeFromSettings(bool notifyWebView = false)
    {
        bool effectiveDark = _settings.ResolveEffectiveDarkMode();
        _settings.Current.DarkMode = effectiveDark;
        var canvas = GetThemeCanvasColor(effectiveDark);
        BackColor = canvas;
        _webView.DefaultBackgroundColor = canvas;
        ApplyNativeWindowEffects(effectiveDark);
        ApplyWebViewPreferredColorScheme(_settings.Current.ThemeMode);

        if (notifyWebView)
        {
            try
            {
                _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "systemThemeChanged",
                    themeMode = _settings.Current.ThemeMode,
                    systemPrefersDark = SettingsService.IsWindowsDarkTheme(),
                    darkMode = effectiveDark
                }, JsonOpts));
            }
            catch { }
        }
    }

    private void OnSystemUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color) return;
        try
        {
            if (IsHandleCreated && !IsDisposed)
                BeginInvoke(() => SyncWindowThemeFromSettings(notifyWebView: true));
        }
        catch { }
    }

    private void PushWindowState()
    {
        try
        {
            _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "windowStateChanged",
                isMaximized = WindowState == FormWindowState.Maximized
            }, JsonOpts));
        }
        catch { }
    }

    private void CleanupOrphanTempFiles()
    {
        try
        {
            _workspace.ClearTempAttachments();
            var ocrDir = Path.Combine(_settings.AppDataDir, "OcrTemp");
            if (Directory.Exists(ocrDir))
            {
                foreach (var f in Directory.GetFiles(ocrDir))
                    try { File.Delete(f); } catch { }
            }
            var stageDir = Path.Combine(_settings.AppDataDir, "UpdateStaging");
            if (Directory.Exists(stageDir))
            {
                var cutoff = DateTime.UtcNow.AddHours(-2);
                foreach (var f in Directory.GetFiles(stageDir))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(f) < cutoff)
                            File.Delete(f);
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private void OnWorkspaceNewMailDetected(string message, int addedCount)
    {
        try
        {
            BeginInvoke(() =>
            {
                try
                {
                    _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        type = "mailLiveDelta",
                        addedCount,
                        message
                    }, JsonOpts));

                    if (!Visible || WindowState == FormWindowState.Minimized)
                    {
                        _pendingUpdateFromBalloon = false;
                        _trayIcon.BalloonTipTitle = "Yeni @fsm.edu.tr E-Postası";
                        _trayIcon.BalloonTipText = $"{addedCount} yeni ileti geldi. E-Posta Merkezi'nde inceleyebilirsiniz.";
                        _trayIcon.BalloonTipIcon = ToolTipIcon.Info;
                        _trayIcon.ShowBalloonTip(5000);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    private async Task RunBackgroundSyncAsync()
    {
        try
        {
            if (_workspace.IsConnected)
            {
                var driveSync = await _workspace.SyncSharedDriveSystemAsync(_announcements, _kb);
                if (driveSync.AnnouncementsLoaded || driveSync.CalendarLoaded || driveSync.FaqCacheLoaded)
                {
                    _kb.RefreshAnnouncementsIndex();
                    PushBootstrapRefresh("announcementsUpdated", driveSync.Message);
                    return;
                }
            }

            var (ok, _, _, msg) = await _announcements.SyncNowAsync();
            if (ok)
            {
                _kb.RefreshAnnouncementsIndex();
                PushBootstrapRefresh("announcementsUpdated", msg);
            }
        }
        catch { }
    }

    private void PushBootstrapRefresh(string eventType, string message)
    {
        try
        {
            BeginInvoke(() =>
            {
                try
                {
                    _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                    {
                        type = eventType,
                        message,
                        bootstrap = BuildBootstrapPayload()
                    }, JsonOpts));
                }
                catch { }
            });
        }
        catch { }
    }

    private async Task RunBackgroundUpdateCheckAsync()
    {
        if (!await _updateCheckGate.WaitAsync(0)) return;
        try
        {
            var res = await _updater.CheckForUpdateAsync();
            _lastUpdateCheckUtc = DateTime.UtcNow;
            if (res.CheckedOk && res.HasUpdate && res.SignatureVerified)
            {
                var buildKey = $"{res.LatestVersion}|{res.LatestBuildTimestamp}|{res.Sha256}";
                BeginInvoke(() =>
                {
                    try
                    {
                        _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        {
                            type = "updateAvailable",
                            update = res
                        }, JsonOpts));

                        if ((!Visible || WindowState == FormWindowState.Minimized) &&
                            !string.Equals(_lastTrayNotifiedBuildKey, buildKey, StringComparison.OrdinalIgnoreCase))
                        {
                            _lastTrayNotifiedBuildKey = buildKey;
                            _pendingUpdateFromBalloon = true;
                            _trayIcon.BalloonTipTitle = "FSMVÜ Mevzuat Asistanı";
                            _trayIcon.BalloonTipText = "FSMVÜ Mevzuat Asistanı — Yeni güncelleme hazır. Yüklemek için tıklayın.";
                            _trayIcon.BalloonTipIcon = ToolTipIcon.Info;
                            _trayIcon.ShowBalloonTip(6000);
                        }
                    }
                    catch { }
                });
            }
        }
        catch { }
        finally
        {
            _updateCheckGate.Release();
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Program.WmShowExisting)
        {
            RestoreFromTray();
            return;
        }

        if (m.Msg == WM_SETTINGCHANGE && m.LParam != IntPtr.Zero)
        {
            try
            {
                var param = Marshal.PtrToStringAuto(m.LParam);
                if (string.Equals(param, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
                {
                    BeginInvoke(() => SyncWindowThemeFromSettings(notifyWebView: true));
                }
            }
            catch { }
        }

        // Seamless Custom Chrome: remove legacy Win32 title bar while preserving native Aero Snap & resize borders
        if (m.Msg == WM_NCCALCSIZE && m.WParam != IntPtr.Zero)
        {
            if (WindowState == FormWindowState.Maximized)
            {
                var nccsp = Marshal.PtrToStructure<NCCALCSIZE_PARAMS>(m.LParam);
                int padX = GetSystemMetrics(SM_CXSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
                int padY = GetSystemMetrics(SM_CYSIZEFRAME) + GetSystemMetrics(SM_CXPADDEDBORDER);
                nccsp.rgrc0.Left += padX;
                nccsp.rgrc0.Top += padY;
                nccsp.rgrc0.Right -= padX;
                nccsp.rgrc0.Bottom -= padY;
                Marshal.StructureToPtr(nccsp, m.LParam, false);
            }
            m.Result = IntPtr.Zero;
            return;
        }

        if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
        {
            base.WndProc(ref m);
            if ((int)m.Result == 1) // HTCLIENT
            {
                var pt = PointToClient(new Point((int)(short)(m.LParam.ToInt64() & 0xFFFF), (int)(short)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
                const int grip = 6;
                if (pt.X <= grip && pt.Y <= grip) { m.Result = (IntPtr)HTTOPLEFT; return; }
                if (pt.X >= ClientSize.Width - grip && pt.Y <= grip) { m.Result = (IntPtr)HTTOPRIGHT; return; }
                if (pt.X <= grip && pt.Y >= ClientSize.Height - grip) { m.Result = (IntPtr)HTBOTTOMLEFT; return; }
                if (pt.X >= ClientSize.Width - grip && pt.Y >= ClientSize.Height - grip) { m.Result = (IntPtr)HTBOTTOMRIGHT; return; }
                if (pt.X <= grip) { m.Result = (IntPtr)HTLEFT; return; }
                if (pt.X >= ClientSize.Width - grip) { m.Result = (IntPtr)HTRIGHT; return; }
                if (pt.Y <= grip) { m.Result = (IntPtr)HTTOP; return; }
                if (pt.Y >= ClientSize.Height - grip) { m.Result = (IntPtr)HTBOTTOM; return; }
            }
            return;
        }

        base.WndProc(ref m);
    }

    private static Icon? LoadAppIcon(string baseDir)
    {
        var candidates = new[]
        {
            Path.Combine(baseDir, "Assets", "fsmvu.ico"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "Assets", "fsmvu.ico"))
        };
        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                try { return new Icon(path); } catch { }
            }
        }
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath)) return Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }
        return null;
    }

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip();

        _trayBoldFont = new Font(menu.Font, FontStyle.Bold);
        var mOpen = new ToolStripMenuItem("Pencereyi Göster") { Font = _trayBoldFont };
        mOpen.Click += (_, _) => RestoreFromTray();

        var mChat = new ToolStripMenuItem("Mevzuat Danışmanına Sor");
        mChat.Click += (_, _) => NavigateUiTab("asistan");

        var mMail = new ToolStripMenuItem("E-Posta Merkezi (@fsm.edu.tr)");
        mMail.Click += (_, _) => NavigateUiTab("eposta");

        var mCalc = new ToolStripMenuItem("Resmî Hesaplayıcılar (2547 / Burs / YÖK)");
        mCalc.Click += (_, _) => NavigateUiTab("hesaplayicilar");

        var mCal = new ToolStripMenuItem("2026–2027 Akademik Takvim");
        mCal.Click += (_, _) => NavigateUiTab("takvim");

        var mExit = new ToolStripMenuItem("Uygulamadan Tamamen Çık");
        mExit.Click += (_, _) =>
        {
            _allowRealExit = true;
            Application.Exit();
        };

        menu.Items.Add(mOpen);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(mChat);
        menu.Items.Add(mMail);
        menu.Items.Add(mCalc);
        menu.Items.Add(mCal);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(mExit);
        return menu;
    }

    private void NavigateUiTab(string tabName)
    {
        RestoreFromTray();
        try
        {
            _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "navigateTab",
                tab = tabName
            }));
        }
        catch { }
    }

    private void RestoreFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();

        if (_settings.Current.AutoCheckUpdates &&
            (DateTime.UtcNow - _lastUpdateCheckUtc).TotalMinutes >= 15)
        {
            _ = Task.Run(RunBackgroundUpdateCheckAsync);
        }
    }

    private void OnMainFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_allowRealExit && e.CloseReason == CloseReason.UserClosing && _settings.Current.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            if (!_settings.Current.TrayBalloonShown)
            {
                _pendingUpdateFromBalloon = false;
                _trayIcon.BalloonTipTitle = "FSMVÜ Mevzuat Asistanı";
                _trayIcon.BalloonTipText = "Uygulama görev çubuğu simgesinde çalışmaya devam ediyor. Açmak için çift tıklayın.";
                _trayIcon.BalloonTipIcon = ToolTipIcon.Info;
                _trayIcon.ShowBalloonTip(4000);
                _settings.Current.TrayBalloonShown = true;
                _settings.Save(_settings.Current);
            }
            return;
        }

        SystemEvents.UserPreferenceChanged -= OnSystemUserPreferenceChanged;
        _workspace.NewMailDetected -= OnWorkspaceNewMailDetected;
        _annSyncTimer.Stop();
        _annSyncTimer.Dispose();
        _updateCheckTimer.Stop();
        _updateCheckTimer.Dispose();
        _workspace.StopLiveListener();
        CleanupOrphanTempFiles();
        _kvkk.ClearSessionVault();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayMenu.Dispose();
        _trayBoldFont?.Dispose();
        _appIcon?.Dispose();
        _updateCheckGate.Dispose();
    }

    private async Task InitializeWebViewAsync(string baseDir)
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _settings.WebViewCacheDir);
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;
            ApplyWebViewPreferredColorScheme(_settings.Current.ThemeMode);
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
#if DEBUG
            core.Settings.AreDevToolsEnabled = true;
#else
            core.Settings.AreDevToolsEnabled = false;
#endif
            core.Settings.IsZoomControlEnabled = true;

            var wwwrootDir = FindWwwRoot(baseDir);
            core.SetVirtualHostNameToFolderMapping("app.fsmvu.local", wwwrootDir, CoreWebView2HostResourceAccessKind.DenyCors);
            core.SetVirtualHostNameToFolderMapping("kaynaklar.fsmvu.local", _kb.BundledSourcesDir, CoreWebView2HostResourceAccessKind.DenyCors);
            core.SetVirtualHostNameToFolderMapping("kullanici.fsmvu.local", _kb.UserSourcesDir, CoreWebView2HostResourceAccessKind.DenyCors);
            core.SetVirtualHostNameToFolderMapping("imzalar.fsmvu.local", _settings.SignaturesDir, CoreWebView2HostResourceAccessKind.DenyCors);

            static bool IsAllowedInternalHost(string rawUri)
            {
                if (!Uri.TryCreate(rawUri, UriKind.Absolute, out var u)) return false;
                if (u.Scheme != Uri.UriSchemeHttps) return false;
                var h = u.Host.ToLowerInvariant();
                return h is "app.fsmvu.local" or "kaynaklar.fsmvu.local" or "kullanici.fsmvu.local" or "imzalar.fsmvu.local";
            }

            core.NavigationStarting += (_, args) =>
            {
                if (!string.IsNullOrEmpty(args.Uri) &&
                    !args.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) &&
                    !IsAllowedInternalHost(args.Uri))
                {
                    args.Cancel = true;
                    OpenExternalUrl(args.Uri);
                }
            };

            core.NewWindowRequested += (_, args) =>
            {
                if (!IsAllowedInternalHost(args.Uri))
                {
                    args.Handled = true;
                    OpenExternalUrl(args.Uri);
                }
            };

            core.WebMessageReceived += async (_, args) =>
            {
                if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var srcUri) ||
                    srcUri.Scheme != Uri.UriSchemeHttps ||
                    !srcUri.Host.Equals("app.fsmvu.local", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                await HandleWebMessageAsync(args.WebMessageAsJson);
            };
            core.Navigate("https://app.fsmvu.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Microsoft Edge WebView2 başlatılamadı.\n\nDetay: {ex.Message}",
                "FSMVÜ Mevzuat Asistanı — Başlatma Hatası",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private static string FindWwwRoot(string baseDir)
    {
        var candidates = new[]
        {
            Path.Combine(baseDir, "wwwroot"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "wwwroot"))
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? Path.Combine(baseDir, "wwwroot");
    }

    private async Task HandleWebMessageAsync(string rawJson)
    {
        string requestId = "";
        try
        {
            var node = JsonNode.Parse(rawJson)?.AsObject();
            if (node is null) return;

            requestId = node["requestId"]?.GetValue<string>() ?? "";
            var action = node["action"]?.GetValue<string>() ?? "";
            var payload = node["payload"]?.AsObject();

            object? data = action switch
            {
                "bootstrap" => BuildBootstrapPayload(),
                "windowStartDrag" => HandleWindowStartDrag(),
                "windowMinimize" => HandleWindowMinimize(),
                "windowToggleMaximize" => HandleWindowToggleMaximize(),
                "windowClose" => HandleWindowClose(),
                "chatAsk" => await HandleChatAskAsync(payload),
                "transformAnswer" => await HandleTransformAnswerAsync(payload),
                "draftEmail" => await HandleDraftEmailAsync(payload),
                "createGmailDraft" => await HandleCreateGmailDraftAsync(payload),
                "oauthSignIn" => await HandleOAuthSignInAsync(),
                "oauthSignOut" => HandleOAuthSignOut(),
                "syncSharedDrive" => await HandleSyncSharedDriveAsync(),
                "fetchInbox" => await HandleFetchInboxAsync(payload),
                "getInboxUnreadCount" => await HandleGetInboxUnreadCountAsync(),
                "openMailAttachment" => await HandleOpenMailAttachmentAsync(payload),
                "saveMailAttachment" => await HandleSaveMailAttachmentAsync(payload),
                "saveAllMailAttachments" => await HandleSaveAllMailAttachmentsAsync(payload),
                "acquireMailLock" => await HandleThreadLockAsync(payload, "acquire"),
                "releaseMailLock" => await HandleThreadLockAsync(payload, "release"),
                "kvkkMask" => HandleKvkkMask(payload),
                "kvkkUnmask" => HandleKvkkUnmask(payload),
                "kvkkClearVault" => HandleKvkkClearVault(),
                "calculateAzamiSure" => HandleCalcAzamiSure(payload),
                "calculateBurs" => HandleCalcBurs(payload),
                "calculateYatayGecis" => HandleCalcYatayGecis(payload),
                "convertYokGrade" => HandleConvertYokGrade(payload),
                "search" => await Task.Run(() => _kb.GlobalSearch(payload?["query"]?.GetValue<string>() ?? "")),
                "readDocument" => await HandleReadDocumentAsync(payload),
                "openDocumentExternal" => OpenDocumentExternal(payload?["docId"]?.GetValue<string>() ?? ""),
                "openUrl" => OpenExternalUrl(payload?["url"]?.GetValue<string>() ?? ""),
                "syncAnnouncements" => await HandleSyncAnnouncementsAsync(),
                "checkForUpdates" => await _updater.CheckForUpdateAsync(),
                "installUpdate" => await HandleInstallUpdateAsync(),
                "pickSignatureImage" => HandlePickSignatureImage(),
                "saveSignatures" => HandleSaveSignatures(payload),
                "previewCorporateSignature" => new { html = GoogleWorkspaceService.BuildParametricCorporateHtmlSignature(ParseSignatureProfile(payload)) },
                "importFilesDialog" => await HandleImportFilesDialogAsync(payload?["category"]?.GetValue<string>() ?? "Kullanıcı Kaynakları"),
                "importFolderDialog" => await HandleImportFolderDialogAsync(payload?["category"]?.GetValue<string>() ?? "Kullanıcı Kaynakları"),
                "importDroppedFiles" => await HandleImportDroppedFilesAsync(payload),
                "importFromUrl" => await HandleImportFromUrlAsync(payload),
                "deleteUserDoc" => await HandleDeleteUserDocAsync(payload?["docId"]?.GetValue<string>() ?? ""),
                "saveIcsFile" => HandleSaveIcs(payload),
                "saveSettings" => HandleSaveSettings(payload),
                "testAiConnection" => await HandleTestAiAsync(payload),
                "openDataFolder" => OpenFolderInExplorer(payload?["which"]?.GetValue<string>() ?? "sources"),
                "copyText" => HandleCopyToClipboard(payload),
                _ => new { ok = false, message = $"Bilinmeyen komut: {action}" }
            };

            SendResponse(requestId, ok: true, data, null);
        }
        catch (Exception ex)
        {
            SendResponse(requestId, ok: false, null, ex.Message);
        }
    }

    private object HandleWindowStartDrag()
    {
        try
        {
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
        }
        catch { }
        return new { ok = true };
    }

    private object HandleWindowMinimize()
    {
        WindowState = FormWindowState.Minimized;
        return new { ok = true };
    }

    private object HandleWindowToggleMaximize()
    {
        WindowState = WindowState == FormWindowState.Maximized
            ? FormWindowState.Normal
            : FormWindowState.Maximized;
        return new { ok = true, isMaximized = WindowState == FormWindowState.Maximized };
    }

    private object HandleWindowClose()
    {
        Close();
        return new { ok = true };
    }

    private void SendResponse(string requestId, bool ok, object? data, string? error)
    {
        if (_webView.CoreWebView2 is null) return;
        var envelope = JsonSerializer.Serialize(new
        {
            type = "response",
            requestId,
            ok,
            data,
            error
        }, JsonOpts);
        _webView.CoreWebView2.PostWebMessageAsJson(envelope);
    }

    private object BuildBootstrapPayload()
    {
        var cfg = _settings.Current;
        var docsSnap = _kb.Documents;
        var libraryDocs = docsSnap.Where(d => !d.IsAnnouncement).ToList();

        return new
        {
            appVersion = BuildConfig.VisibleVersion,
            buildTimestampFormatted = BuildConfig.BuildTimestampFormatted,
            authorAttribution = BuildConfig.AuthorAttribution,
            isMaximized = WindowState == FormWindowState.Maximized,
            indexUpdatedAt = _kb.IndexUpdatedAt,
            stats = new
            {
                totalDocs = libraryDocs.Count,
                officialDocs = libraryDocs.Count(d => !d.IsUserAdded),
                userDocs = libraryDocs.Count(d => d.IsUserAdded),
                pdfCount = libraryDocs.Count(d => d.FileType == "PDF"),
                chunkCount = _kb.Chunks.Count,
                faqCount = _kb.Faqs.Count,
                verifiedFaqCount = _kb.VerifiedFaqs.Count,
                calendarCount = _kb.Calendar.Events.Count,
                announcementCount = _announcements.Cache.Items.Count
            },
            documents = libraryDocs,
            announcements = _announcements.Cache.Items,
            announcementsLastSync = _announcements.Cache.LastSyncAt,
            calendarAlerts = _kb.ActiveCalendarAlerts.Alerts,
            faqs = _kb.Faqs,
            calendar = _kb.Calendar,
            quota = _chat.GetCurrentQuota(),
            settings = new SettingsViewDto
            {
                AiProvider = cfg.AiProvider,
                GeminiModel = cfg.GeminiModel,
                FallbackGeminiModel = cfg.FallbackGeminiModel,
                GroqModel = cfg.GroqModel,
                OpenRouterModel = cfg.OpenRouterModel,
                HasApiKey = !string.IsNullOrWhiteSpace(_settings.GetDecryptedApiKey()),
                HasPersonalApiKey = _settings.HasPersonalApiKey(),
                HasSharedApiKey = _settings.HasSharedApiKey(),
                ApiKeyStatusLabel = _settings.GetApiKeyStatusLabel(),
                OAuthConnected = _workspace.IsConnected,
                OAuthUserEmail = cfg.OAuthUserEmail,
                OAuthUserName = cfg.OAuthUserName,
                HasOAuthClientConfig = BuildConfig.HasOAuthCredentials,
                SharedDriveLastSyncAt = cfg.SharedDriveLastSyncAt,
                ThemeMode = cfg.ThemeMode,
                SystemPrefersDark = SettingsService.IsWindowsDarkTheme(),
                DarkMode = _settings.ResolveEffectiveDarkMode(),
                PerfMode = cfg.PerfMode,
                SidebarCollapsed = cfg.SidebarCollapsed,
                MinimizeToTrayOnClose = cfg.MinimizeToTrayOnClose,
                HideSystemMailAlerts = cfg.HideSystemMailAlerts,
                StaffSignature = cfg.StaffSignature,
                AutoSyncAnnouncements = cfg.AutoSyncAnnouncements,
                AutoCheckUpdates = cfg.AutoCheckUpdates,
                GithubRepo = BuildConfig.LockedGithubRepo,
                GithubRepoLocked = true,
                VisibleVersion = BuildConfig.VisibleVersion,
                BuildTimestampFormatted = BuildConfig.BuildTimestampFormatted,
                AuthorAttribution = BuildConfig.AuthorAttribution
            }
        };
    }

    private async Task<object> HandleReadDocumentAsync(JsonObject? payload)
    {
        var docId = payload?["docId"]?.GetValue<string>() ?? "";
        var content = await Task.Run(() => _kb.ReadDocumentText(docId));
        return new { docId, content };
    }

    private async Task<object> HandleOAuthSignInAsync()
    {
        var (ok, message, email, name) = await _workspace.SignInInteractiveAsync();
        SharedDriveSyncResultDto? syncRes = null;
        if (ok)
        {
            _workspace.StartLiveListener();
            syncRes = await _workspace.SyncSharedDriveSystemAsync(_announcements, _kb);
            if (syncRes.AnnouncementsLoaded) _kb.RefreshAnnouncementsIndex();
        }
        return new { ok, message, email, name, sync = syncRes, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleOAuthSignOut()
    {
        _workspace.SignOut();
        return new { ok = true, message = "Kurumsal @fsm.edu.tr oturumu kapatıldı.", bootstrap = BuildBootstrapPayload() };
    }

    private async Task<object> HandleSyncSharedDriveAsync()
    {
        var res = await _workspace.SyncSharedDriveSystemAsync(_announcements, _kb);
        if (res.AnnouncementsLoaded) _kb.RefreshAnnouncementsIndex();
        return new { ok = res.Success, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private async Task<ChatResponseDto> HandleChatAskAsync(JsonObject? payload)
    {
        var q = payload?["question"]?.GetValue<string>() ?? "";
        var imgB64 = payload?["imageBase64"]?.GetValue<string>();
        var imgMime = payload?["imageMimeType"]?.GetValue<string>();
        var docB64 = payload?["documentBase64"]?.GetValue<string>();
        var docName = payload?["documentFileName"]?.GetValue<string>();
        List<ChatTurn>? history = null;
        if (payload?["history"] is JsonArray arr)
            history = JsonSerializer.Deserialize<List<ChatTurn>>(arr.ToJsonString(), JsonOpts);

        StudentContextDto? sCtx = null;
        if (payload?["studentContext"] is JsonObject scObj)
            sCtx = JsonSerializer.Deserialize<StudentContextDto>(scObj.ToJsonString(), JsonOpts);

        string? extractedDocText = null;
        if (!string.IsNullOrWhiteSpace(docB64) && !string.IsNullOrWhiteSpace(docName))
        {
            var ext = Path.GetExtension(docName).ToLowerInvariant();
            if (ext is ".pdf" or ".docx" or ".xlsx" or ".txt" or ".md" or ".csv")
            {
                var rawB64 = docB64.Contains(',') ? docB64[(docB64.IndexOf(',') + 1)..] : docB64;
                if (rawB64.Length <= 34_000_000)
                {
                    var tmpDir = Path.Combine(Path.GetTempPath(), "fsmvu_chatdoc_" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(tmpDir);
                    try
                    {
                        var safeName = Path.GetFileName(docName);
                        var tmpFile = Path.Combine(tmpDir, string.IsNullOrWhiteSpace(safeName) ? ("belge" + ext) : safeName);
                        await File.WriteAllBytesAsync(tmpFile, Convert.FromBase64String(rawB64));
                        var (preview, _, _) = await Task.Run(() => DocumentParserService.ExtractSafeAttachmentPreview(tmpFile));
                        if (!string.IsNullOrWhiteSpace(preview))
                            extractedDocText = preview;
                    }
                    finally
                    {
                        try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
                    }
                }
            }
        }

        return await Task.Run(() => _chat.AskAsync(q, history, imgB64, imgMime, sCtx, extractedDocText, docName));
    }

    private async Task<object> HandleTransformAnswerAsync(JsonObject? payload)
    {
        var src = payload?["sourceMarkdown"]?.GetValue<string>() ?? "";
        var format = payload?["format"]?.GetValue<string>() ?? "ebys_ustyazi";
        var (ok, title, text, modeLabel) = await _chat.TransformResponseAsync(src, format);
        return new { ok, title, text, modeLabel };
    }

    private async Task<object> HandleFetchInboxAsync(JsonObject? payload)
    {
        int limit = payload?["limit"]?.GetValue<int>() ?? 30;
        string folderKey = payload?["folderKey"]?.GetValue<string>() ?? "inbox";
        var (ok, message, messages, unreadCount) = await _workspace.FetchMessagesAsync(folderKey, limit);
        return new { ok, messages, message, folderKey, unreadCount, lockWarning = _workspace.LastLockWarning };
    }

    private async Task<object> HandleGetInboxUnreadCountAsync()
    {
        var (ok, unreadCount) = await _workspace.GetInboxUnreadCountAsync();
        return new { ok, unreadCount };
    }

    private async Task<object> HandleOpenMailAttachmentAsync(JsonObject? payload)
    {
        var msgId = payload?["uid"]?.GetValue<string>() ?? "";
        var attId = payload?["attachmentId"]?.GetValue<string>() ?? "";
        var fileName = payload?["fileName"]?.GetValue<string>() ?? "ek_dosya";
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!SafeAttachmentExtensions.Contains(ext))
        {
            return new
            {
                ok = false,
                message = $"Güvenlik Koruması: '{ext}' uzantılı dosya (makro/betik riski) doğrudan açılamaz. Gerekirse 'Kaydet' ile indirip inceleyin."
            };
        }
        var (ok, localPath, message) = await _workspace.DownloadAttachmentAsync(msgId, attId, fileName);
        if (ok && File.Exists(localPath))
        {
            Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
            return new { ok = true, message = $"Açıldı: {fileName}", localPath };
        }
        return new { ok = false, message };
    }

    private async Task<object> HandleSaveMailAttachmentAsync(JsonObject? payload)
    {
        var msgId = payload?["uid"]?.GetValue<string>() ?? "";
        var attId = payload?["attachmentId"]?.GetValue<string>() ?? "";
        var fileName = payload?["fileName"]?.GetValue<string>() ?? "ek_dosya";
        var (ok, localPath, message) = await _workspace.DownloadAttachmentAsync(msgId, attId, fileName);
        if (!ok || !File.Exists(localPath))
            return new { cancelled = false, ok = false, message };

        using var dlg = new SaveFileDialog
        {
            Title = "E-Posta Ekini Kaydet",
            FileName = fileName,
            Filter = "Tüm Dosyalar (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };
        File.Copy(localPath, dlg.FileName, overwrite: true);
        try { File.WriteAllText(dlg.FileName + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII); } catch { }
        return new { cancelled = false, ok = true, message = $"Kaydedildi: {Path.GetFileName(dlg.FileName)}" };
    }

    private async Task<object> HandleSaveAllMailAttachmentsAsync(JsonObject? payload)
    {
        var msgId = payload?["uid"]?.GetValue<string>() ?? "";
        if (string.IsNullOrWhiteSpace(msgId) || payload?["attachments"] is not JsonArray arr || arr.Count == 0)
            return new { cancelled = false, ok = false, message = "İndirilecek ek bulunamadı." };

        using var dlg = new FolderBrowserDialog
        {
            Description = "Tüm e-posta eklerini kaydetmek için bir klasör seçin",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return new { cancelled = true };

        int savedCount = 0;
        int failedCount = 0;
        foreach (var item in arr)
        {
            var attId = item?["attachmentId"]?.GetValue<string>() ?? "";
            var fileName = item?["fileName"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(attId) || string.IsNullOrWhiteSpace(fileName)) continue;

            var (ok, localPath, _) = await _workspace.DownloadAttachmentAsync(msgId, attId, fileName);
            if (!ok || !File.Exists(localPath))
            {
                failedCount++;
                continue;
            }
            var safeName = System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(fileName), @"[<>:""/\\|?*]", "_").Trim();
            if (string.IsNullOrWhiteSpace(safeName)) safeName = $"ek_{savedCount + 1}.bin";
            var dest = Path.Combine(dlg.SelectedPath, safeName);
            int dup = 1;
            while (File.Exists(dest))
            {
                dest = Path.Combine(dlg.SelectedPath, $"{Path.GetFileNameWithoutExtension(safeName)}_{dup++}{Path.GetExtension(safeName)}");
            }
            File.Copy(localPath, dest, overwrite: false);
            try { File.WriteAllText(dest + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII); } catch { }
            savedCount++;
        }

        return new
        {
            cancelled = false,
            ok = savedCount > 0,
            savedCount,
            failedCount,
            folderPath = dlg.SelectedPath,
            message = failedCount == 0
                ? $"{savedCount} ek dosya seçilen klasöre kaydedildi."
                : $"{savedCount} ek kaydedildi, {failedCount} ek indirilemedi."
        };
    }

    private async Task<ThreadLockResultDto> HandleThreadLockAsync(JsonObject? payload, string action)
    {
        var hash = payload?["threadIdHash"]?.GetValue<string>() ?? "";
        return await _workspace.UpsertThreadLockDetailedAsync(hash, action);
    }

    private async Task<EmailDraftDto> HandleDraftEmailAsync(JsonObject? payload)
    {
        var subj = payload?["subject"]?.GetValue<string>() ?? "";
        var body = payload?["message"]?.GetValue<string>() ?? "";
        var senderName = payload?["senderName"]?.GetValue<string>() ?? "";
        var senderEmail = payload?["senderEmail"]?.GetValue<string>() ?? "";
        var replyTo = payload?["replyToEmail"]?.GetValue<string>() ?? "";
        var tone = payload?["tone"]?.GetValue<string>() ?? "ogrenci";
        var existing = payload?["existingAnswer"]?.GetValue<string>();
        var msgId = payload?["uid"]?.GetValue<string>() ?? "";

        string attCombined = "";
        string spreadsheetNotice = "";
        if (!string.IsNullOrWhiteSpace(msgId) && payload?["attachments"] is JsonArray attArr)
        {
            var sbAtt = new StringBuilder();
            foreach (var item in attArr.Take(3))
            {
                var attId = item?["attachmentId"]?.GetValue<string>() ?? "";
                var fn = item?["fileName"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(attId) || string.IsNullOrWhiteSpace(fn)) continue;
                var (ok, localPath, _) = await _workspace.DownloadAttachmentAsync(msgId, attId, fn);
                if (!ok || !File.Exists(localPath)) continue;
                var (extracted, _, notice) = await Task.Run(() => DocumentParserService.ExtractSafeAttachmentPreview(localPath));
                if (!string.IsNullOrWhiteSpace(notice)) spreadsheetNotice = notice;
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    sbAtt.AppendLine($"--- Ek Dosya: {fn} ---");
                    sbAtt.AppendLine(extracted);
                }
            }
            attCombined = sbAtt.ToString().Trim();
        }

        return await Task.Run(() => _chat.DraftEmailReplyAsync(
            subj, body, senderName, senderEmail, replyTo, tone, existing, attCombined, spreadsheetNotice));
    }

    private async Task<GmailDraftCreatedDto> HandleCreateGmailDraftAsync(JsonObject? payload)
    {
        var to = payload?["to"]?.GetValue<string>() ?? "";
        var subject = payload?["subject"]?.GetValue<string>() ?? "";
        var body = payload?["body"]?.GetValue<string>() ?? "";
        var threadId = payload?["threadId"]?.GetValue<string>() ?? "";
        var inReplyTo = payload?["inReplyTo"]?.GetValue<string>() ?? "";

        return await _workspace.CreateGmailDraftAsync(to, subject, body, threadId, inReplyTo);
    }

    private object HandleKvkkMask(JsonObject? payload)
    {
        var text = payload?["text"]?.GetValue<string>() ?? "";
        bool legacy = payload?["useLegacyXxxxx"]?.GetValue<bool>() ?? false;
        var extra = payload?["extraTerm"]?.GetValue<string>() ?? "";
        bool ephemeral = payload?["ephemeral"]?.GetValue<bool>() ?? false;
        var ctx = new KvkkMaskContext { UseLegacyXxxxx = legacy };
        if (!string.IsNullOrWhiteSpace(extra)) ctx.ExtraSensitiveTerms.Add(extra);
        return ephemeral ? _kvkk.MaskTextIsolated(text, ctx) : _kvkk.MaskText(text, ctx);
    }

    private object HandleKvkkUnmask(JsonObject? payload)
    {
        var text = payload?["text"]?.GetValue<string>() ?? "";
        Dictionary<string, string>? overrides = null;
        if (payload?["overrides"] is JsonObject ovObj)
        {
            overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in ovObj)
                if (kv.Value != null) overrides[kv.Key] = kv.Value.GetValue<string>();
        }
        var unmasked = _kvkk.UnmaskText(text, overrides);
        var guard = _kvkk.CheckOutboundGuard(unmasked);
        return new { text = unmasked, guard };
    }

    private object HandleKvkkClearVault()
    {
        _kvkk.ClearSessionVault();
        return new { ok = true };
    }

    private static int GetIntSafe(JsonObject? p, string key, int fallback)
    {
        var node = p?[key];
        if (node == null) return fallback;
        try
        {
            var raw = node.ToString().Trim().Replace(',', '.');
            if (double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d))
                return (int)Math.Round(d);
        }
        catch { }
        return fallback;
    }

    private static double GetDoubleSafe(JsonObject? p, string key, double fallback)
    {
        var node = p?[key];
        if (node == null) return fallback;
        try
        {
            var raw = node.ToString().Trim().Replace(',', '.');
            if (double.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d))
                return d;
        }
        catch { }
        return fallback;
    }

    private CalculatorResultDto HandleCalcAzamiSure(JsonObject? p)
    {
        int defaultAcadYear = DateTime.Now.Month >= 9 ? DateTime.Now.Year : DateTime.Now.Year - 1;
        return _calculators.CalculateAzamiSure(
            GetIntSafe(p, "normalYears", 4),
            GetIntSafe(p, "entryYear", 2020),
            GetIntSafe(p, "currentAcademicYear", defaultAcadYear),
            GetIntSafe(p, "prepYearsSpent", 0),
            GetIntSafe(p, "frozenSemesters", 0),
            GetIntSafe(p, "remainingFailedCourses", 0));
    }

    private CalculatorResultDto HandleCalcBurs(JsonObject? p) => _calculators.CalculateScholarshipContinuity(
        p?["scholarshipType"]?.GetValue<string>() ?? "OSYM_Tam",
        GetIntSafe(p, "normalYears", 4),
        GetIntSafe(p, "completedProgramYears", 2),
        GetIntSafe(p, "prepYearsSpent", 0),
        p?["hasDisciplinaryPenalty"]?.GetValue<bool>() ?? false,
        p?["isFrozenSemester"]?.GetValue<bool>() ?? false,
        p?["isCapOrYandal"]?.GetValue<bool>() ?? false);

    private CalculatorResultDto HandleCalcYatayGecis(JsonObject? p) => _calculators.CalculateYatayGecisEligibility(
        p?["transferType"]?.GetValue<string>() ?? "EkMadde1",
        GetIntSafe(p, "currentSemester", 3),
        GetIntSafe(p, "totalProgramSemesters", 8),
        GetDoubleSafe(p, "gano4", 3.0),
        GetDoubleSafe(p, "studentYksScore", 0),
        GetDoubleSafe(p, "targetBaseScore", 0),
        p?["usedEkMadde1Before"]?.GetValue<bool>() ?? false,
        p?["hasDisciplinaryPenalty"]?.GetValue<bool>() ?? false);

    private CalculatorResultDto HandleConvertYokGrade(JsonObject? p) => _calculators.ConvertYokGrade(
        p?["direction"]?.GetValue<string>() ?? "4to100",
        GetDoubleSafe(p, "value", 3.0));

    private async Task<object> HandleInstallUpdateAsync()
    {
        var (ok, message) = await _updater.DownloadAndInstallUpdateAsync(
            (pct, dlMb, totMb, status) =>
            {
                try
                {
                    BeginInvoke(() =>
                    {
                        _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        {
                            type = "updateProgress",
                            percent = pct,
                            downloadedMb = dlMb,
                            totalMb = totMb,
                            status
                        }, JsonOpts));
                    });
                }
                catch { }
            },
            beforeLaunchInstaller: () =>
            {
                try
                {
                    _workspace.StopLiveListener();
                    if (IsHandleCreated && !IsDisposed)
                    {
                        Invoke(() =>
                        {
                            _annSyncTimer.Stop();
                            _updateCheckTimer.Stop();
                        });
                    }
                    Program.ReleaseSingleInstanceMutex();
                }
                catch { }
            });

        if (ok)
        {
            BeginInvoke(() =>
            {
                _allowRealExit = true;
                Application.Exit();
            });
        }

        return new { ok, message };
    }

    private async Task<object> HandleSyncAnnouncementsAsync()
    {
        if (_workspace.IsConnected)
        {
            var ds = await _workspace.SyncSharedDriveSystemAsync(_announcements, _kb);
            if (ds.AnnouncementsLoaded)
            {
                await Task.Run(() => _kb.RefreshAnnouncementsIndex());
                return new { ok = true, added = ds.AnnouncementsCount, total = _announcements.Cache.Items.Count, message = ds.Message, bootstrap = BuildBootstrapPayload() };
            }
        }
        var (ok, added, total, message) = await _announcements.SyncNowAsync();
        if (ok) await Task.Run(() => _kb.RefreshAnnouncementsIndex());
        return new { ok, added, total, message, bootstrap = BuildBootstrapPayload() };
    }

    private object HandlePickSignatureImage()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Kurumsal E-Posta İmza Görseli Seçin",
            Filter = "Görsel Dosyaları (*.png;*.jpg;*.jpeg;*.gif)|*.png;*.jpg;*.jpeg;*.gif"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };
        var safeName = $"sig_{DateTime.Now:yyyyMMddHHmmss}_{System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(dlg.FileName), @"[^a-zA-Z0-9._-]", "_")}";
        var dest = Path.Combine(_settings.SignaturesDir, safeName);
        File.Copy(dlg.FileName, dest, overwrite: true);
        return new
        {
            cancelled = false,
            ok = true,
            savedFileName = safeName,
            previewUrl = $"https://imzalar.fsmvu.local/{Uri.EscapeDataString(safeName)}",
            fileName = Path.GetFileName(dlg.FileName)
        };
    }

    private object HandleSaveSignatures(JsonObject? payload)
    {
        if (payload is null) return new { ok = false };
        var cfg = _settings.Current;
        if (payload["staffSignature"] is JsonObject spObj)
            cfg.StaffSignature = ParseSignatureProfile(spObj);
        _settings.Save(cfg);
        return new { ok = true, bootstrap = BuildBootstrapPayload() };
    }

    private static StaffSignatureProfile ParseSignatureProfile(JsonObject? obj)
    {
        if (obj is null) return new StaffSignatureProfile();
        return JsonSerializer.Deserialize<StaffSignatureProfile>(obj.ToJsonString(), JsonOpts) ?? new StaffSignatureProfile();
    }

    private async Task<object> HandleImportFilesDialogAsync(string category)
    {
        using var dlg = new OpenFileDialog
        {
            Title = "İçe Aktarılacak Mevzuat veya Kılavuz Dosyalarını Seçin",
            Filter = "Desteklenen Belgeler (*.pdf;*.docx;*.md;*.txt)|*.pdf;*.docx;*.md;*.txt",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.FileNames.Length == 0) return new { cancelled = true };
        var selected = dlg.FileNames.ToArray();
        var res = await Task.Run(() => _kb.ImportFiles(selected, category));
        return new { cancelled = false, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private async Task<object> HandleImportFolderDialogAsync(string category)
    {
        using var dlg = new FolderBrowserDialog { Description = "Taranacak Klasörü Seçin", UseDescriptionForTitle = true };
        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return new { cancelled = true };
        var folder = dlg.SelectedPath;
        var res = await Task.Run(() => _kb.ImportFolder(folder, category));
        return new { cancelled = false, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private async Task<object> HandleImportDroppedFilesAsync(JsonObject? payload)
    {
        var category = payload?["category"]?.GetValue<string>() ?? "Yönetici Eklenen Kaynaklar";
        var filesArr = payload?["files"]?.AsArray();
        if (filesArr is null || filesArr.Count == 0) return new { ok = false };

        var dropDir = Path.Combine(Path.GetTempPath(), $"fsmvu_drop_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dropDir);
        var tempPaths = new List<string>();
        try
        {
            foreach (var item in filesArr.Take(15))
            {
                var rawName = Path.GetFileName(item?["name"]?.GetValue<string>() ?? "belge.txt");
                var ext = Path.GetExtension(rawName).ToLowerInvariant();
                if (!AllowedDropImportExtensions.Contains(ext)) continue;
                var b64 = item?["base64"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(b64) || b64.Length > 34 * 1024 * 1024) continue;
                var bytes = Convert.FromBase64String(b64);
                if (bytes.Length > 25 * 1024 * 1024) continue;
                var safeName = System.Text.RegularExpressions.Regex.Replace(rawName, @"[<>:""/\\|?*]", "_");
                var tmp = Path.Combine(dropDir, safeName);
                await File.WriteAllBytesAsync(tmp, bytes);
                tempPaths.Add(tmp);
            }
            if (tempPaths.Count == 0)
                return new { ok = false, message = "Desteklenen biçimde (.pdf, .docx, .md, .txt, <=25 MB) dosya bulunamadı." };

            var res = await Task.Run(() => _kb.ImportFiles(tempPaths, category));
            return new { ok = true, result = res, bootstrap = BuildBootstrapPayload() };
        }
        finally
        {
            try { if (Directory.Exists(dropDir)) Directory.Delete(dropDir, recursive: true); } catch { }
        }
    }

    private async Task<object> HandleImportFromUrlAsync(JsonObject? payload)
    {
        var url = payload?["url"]?.GetValue<string>() ?? "";
        var category = payload?["category"]?.GetValue<string>() ?? "Web'den İçe Aktarılan";
        var res = await _onlineRefresh.ImportFromUrlAsync(url, category);
        return new { result = res, bootstrap = BuildBootstrapPayload() };
    }

    private async Task<object> HandleDeleteUserDocAsync(string docId)
    {
        var ok = await Task.Run(() => _kb.DeleteUserDocument(docId));
        return new { ok, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleSaveIcs(JsonObject? payload)
    {
        var content = payload?["content"]?.GetValue<string>() ?? "";
        var suggested = payload?["fileName"]?.GetValue<string>() ?? "FSMVU_Akademik_Takvim_2026_2027.ics";
        using var dlg = new SaveFileDialog { Title = "Takvim Dosyasını (.ics) Kaydet", Filter = "iCalendar (*.ics)|*.ics", FileName = suggested };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };
        File.WriteAllText(dlg.FileName, content, new UTF8Encoding(false));
        return new { cancelled = false, ok = true, path = dlg.FileName };
    }

    private object HandleSaveSettings(JsonObject? payload)
    {
        if (payload is null) return new { ok = false };
        var cfg = _settings.Current;

        if (payload["aiProvider"] is not null) cfg.AiProvider = payload["aiProvider"]!.GetValue<string>();
        if (payload["geminiModel"] is not null)
        {
            var nextModel = payload["geminiModel"]!.GetValue<string>().Trim();
            if (!string.Equals(nextModel, cfg.GeminiModel, StringComparison.OrdinalIgnoreCase))
                cfg.ModelExplicitlyChosen = true;
            cfg.GeminiModel = nextModel;
        }
        if (payload["fallbackGeminiModel"] is not null)
        {
            var nextFb = payload["fallbackGeminiModel"]!.GetValue<string>().Trim();
            if (!string.Equals(nextFb, cfg.FallbackGeminiModel, StringComparison.OrdinalIgnoreCase))
                cfg.ModelExplicitlyChosen = true;
            cfg.FallbackGeminiModel = nextFb;
        }
        if (payload["groqModel"] is not null) cfg.GroqModel = payload["groqModel"]!.GetValue<string>();
        if (payload["openRouterModel"] is not null) cfg.OpenRouterModel = payload["openRouterModel"]!.GetValue<string>();
        if (payload["themeMode"] is not null)
        {
            var tm = payload["themeMode"]!.GetValue<string>().Trim().ToLowerInvariant();
            cfg.ThemeMode = tm is "system" or "light" or "dark" ? tm : "system";
            cfg.ThemeExplicitlyChosen = true;
            SyncWindowThemeFromSettings(notifyWebView: false);
        }
        else if (payload["darkMode"] is not null)
        {
            bool dm = payload["darkMode"]!.GetValue<bool>();
            cfg.ThemeMode = dm ? "dark" : "light";
            cfg.ThemeExplicitlyChosen = true;
            SyncWindowThemeFromSettings(notifyWebView: false);
        }
        if (payload["perfMode"] is not null)
        {
            var pm = payload["perfMode"]!.GetValue<string>().Trim().ToLowerInvariant();
            cfg.PerfMode = pm == "lite" ? "lite" : "standard";
            cfg.PerfModeExplicitlyChosen = true;
        }
        if (payload["sidebarCollapsed"] is not null)
            cfg.SidebarCollapsed = payload["sidebarCollapsed"]!.GetValue<bool>();
        if (payload["minimizeToTrayOnClose"] is not null) cfg.MinimizeToTrayOnClose = payload["minimizeToTrayOnClose"]!.GetValue<bool>();
        if (payload["hideSystemMailAlerts"] is not null) cfg.HideSystemMailAlerts = payload["hideSystemMailAlerts"]!.GetValue<bool>();
        if (payload["autoSyncAnnouncements"] is not null)
        {
            cfg.AutoSyncAnnouncements = payload["autoSyncAnnouncements"]!.GetValue<bool>();
            if (cfg.AutoSyncAnnouncements) _annSyncTimer.Start();
            else _annSyncTimer.Stop();
        }
        if (payload["autoCheckUpdates"] is not null)
        {
            cfg.AutoCheckUpdates = payload["autoCheckUpdates"]!.GetValue<bool>();
            if (cfg.AutoCheckUpdates) _updateCheckTimer.Start();
            else _updateCheckTimer.Stop();
        }
        if (payload["staffSignature"] is JsonObject spObj) cfg.StaffSignature = ParseSignatureProfile(spObj);

        cfg.GithubRepo = BuildConfig.LockedGithubRepo;

        if (payload["clearApiKey"]?.GetValue<bool>() == true)
            _settings.SetApiKey("");
        else if (payload["newApiKey"] is not null && !string.IsNullOrWhiteSpace(payload["newApiKey"]!.GetValue<string>()))
            _settings.SetApiKey(payload["newApiKey"]!.GetValue<string>());

        _settings.Save(cfg);
        return new { ok = true, bootstrap = BuildBootstrapPayload() };
    }

    private async Task<object> HandleTestAiAsync(JsonObject? payload)
    {
        var provider = payload?["aiProvider"]?.GetValue<string>() ?? "local";
        var apiKey = payload?["newApiKey"]?.GetValue<string>();
        var model = payload?["model"]?.GetValue<string>() ?? "gemini-3.5-flash-lite";
        var (ok, message) = await _chat.TestConnectionAsync(provider, apiKey, model);
        return new { ok, message };
    }

    private object OpenDocumentExternal(string docId)
    {
        var path = _kb.ResolveAbsoluteFilePath(docId);
        if (path is null) return new { ok = false, message = "Dosya diskte bulunamadı." };
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return new { ok = true, message = "Belge varsayılan uygulamada açıldı." };
    }

    private static object OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return new { ok = false };
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return new { ok = true };
        }
        return new { ok = false, message = "Geçersiz bağlantı." };
    }

    private object OpenFolderInExplorer(string which)
    {
        var dir = which switch
        {
            "user" => _kb.UserSourcesDir,
            _ => _kb.BundledSourcesDir
        };
        if (Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            return new { ok = true, path = dir };
        }
        return new { ok = false, message = "Klasör bulunamadı." };
    }

    private object HandleCopyToClipboard(JsonObject? payload)
    {
        var text = payload?["text"]?.GetValue<string>() ?? "";
        bool enforceGuard = payload?["enforceGuard"]?.GetValue<bool>() ?? false;
        if (enforceGuard)
        {
            var guard = _kvkk.CheckOutboundGuard(text);
            if (!guard.IsClean)
                return new { ok = false, blocked = true, unresolved = guard.UnresolvedTokens, message = guard.WarningMessage };
        }
        if (!string.IsNullOrEmpty(text))
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Clipboard.SetText(text);
                    break;
                }
                catch (ExternalException) when (attempt < 2)
                {
                    Thread.Sleep(40);
                }
            }
        }
        return new { ok = true, blocked = false };
    }
}
