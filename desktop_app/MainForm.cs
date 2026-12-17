using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FsmvuMevzuatAsistani.Models;
using FsmvuMevzuatAsistani.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace FsmvuMevzuatAsistani;

public sealed class MainForm : Form
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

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

    private static readonly HashSet<string> SafeAttachmentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".doc", ".xlsx", ".xls", ".csv", ".png", ".jpg", ".jpeg", ".gif", ".txt", ".rtf", ".odt", ".ods"
    };

    private readonly WebView2 _webView;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly System.Windows.Forms.Timer _annSyncTimer;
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

        Text = "FSMVÜ Öğrenci İşleri — Mevzuat ve Prosedür Asistanı";
        Width = 1420;
        Height = 880;
        MinimumSize = new Size(960, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = _settings.Current.DarkMode ? Color.FromArgb(15, 23, 30) : Color.FromArgb(244, 247, 250);
        AllowDrop = true;

        var appIcon = LoadAppIcon(baseDir);
        if (appIcon is not null) Icon = appIcon;

        _trayMenu = BuildTrayMenu();
        _trayIcon = new NotifyIcon
        {
            Icon = appIcon ?? SystemIcons.Application,
            Text = "FSMVÜ Mevzuat ve Prosedür Asistanı v1.0.0",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = BackColor
        };
        Controls.Add(_webView);

        _annSyncTimer = new System.Windows.Forms.Timer { Interval = 20 * 60 * 1000 };
        _annSyncTimer.Tick += async (_, _) => await RunBackgroundSyncAsync();

        _workspace.NewMailDetected += OnWorkspaceNewMailDetected;

        Load += async (_, _) =>
        {
            if (_startMinimized)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = true;
                Hide();
            }

            await InitializeWebViewAsync(baseDir);

            // Start 15-second live Gmail delta listener + ONE coordinated background sync (avoids triple index rebuild!)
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
                _ = Task.Run(async () =>
                {
                    await Task.Delay(4500);
                    await RunBackgroundUpdateCheckAsync();
                });
            }
        };
        FormClosing += OnMainFormClosing;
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
            // Prefer 7/24 Shared Drive JSON if signed in, fallback to direct whitelist-filtered crawl
            if (_workspace.IsConnected)
            {
                var driveSync = await _workspace.SyncSharedDriveSystemAsync(_announcements, _kb);
                if (driveSync.AnnouncementsLoaded)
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
        try
        {
            var res = await _updater.CheckForUpdateAsync();
            if (res.CheckedOk && res.HasUpdate && res.SignatureVerified)
            {
                BeginInvoke(() =>
                {
                    try
                    {
                        _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        {
                            type = "updateAvailable",
                            update = res
                        }, JsonOpts));
                    }
                    catch { }
                });
            }
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Program.WmShowExisting)
        {
            RestoreFromTray();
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

        var mOpen = new ToolStripMenuItem("Pencereyi Göster") { Font = new Font(menu.Font, FontStyle.Bold) };
        mOpen.Click += (_, _) => RestoreFromTray();

        var mChat = new ToolStripMenuItem("Yapay Zekâ Asistanına Sor");
        mChat.Click += (_, _) => NavigateUiTab("asistan");

        var mMail = new ToolStripMenuItem("E-Posta Merkezi (@fsm.edu.tr)");
        mMail.Click += (_, _) => NavigateUiTab("eposta");

        var mCalc = new ToolStripMenuItem("ÖİDB Hesaplayıcılar (2547 / Burs / YÖK)");
        mCalc.Click += (_, _) => NavigateUiTab("hesaplayicilar");

        var mCal = new ToolStripMenuItem("2026–2027 Akademik Takvim");
        mCal.Click += (_, _) => NavigateUiTab("takvim");

        var mWebMail = new ToolStripMenuItem("FSMVÜ Webmail (@fsm.edu.tr)");
        mWebMail.Click += (_, _) => OpenExternalUrl("https://mail.google.com/");

        var mExit = new ToolStripMenuItem("Uygulamadan Tamamen Çık");
        mExit.Click += (_, _) =>
        {
            _allowRealExit = true;
            _annSyncTimer.Stop();
            _workspace.StopLiveListener();
            _workspace.ClearTempAttachments();
            _kvkk.ClearSessionVault();
            _trayIcon.Visible = false;
            Application.Exit();
        };

        menu.Items.Add(mOpen);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(mChat);
        menu.Items.Add(mMail);
        menu.Items.Add(mCalc);
        menu.Items.Add(mCal);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(mWebMail);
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
    }

    private void OnMainFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_allowRealExit && e.CloseReason == CloseReason.UserClosing && _settings.Current.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            if (!_settings.Current.TrayBalloonShown)
            {
                _trayIcon.BalloonTipTitle = "FSMVÜ Mevzuat Asistanı";
                _trayIcon.BalloonTipText = "Uygulama görev çubuğu simgesinde çalışmaya devam ediyor. Açmak için çift tıklayın.";
                _trayIcon.BalloonTipIcon = ToolTipIcon.Info;
                _trayIcon.ShowBalloonTip(4000);
                _settings.Current.TrayBalloonShown = true;
                _settings.Save(_settings.Current);
            }
            return;
        }

        _annSyncTimer.Stop();
        _workspace.StopLiveListener();
        _workspace.ClearTempAttachments();
        _kvkk.ClearSessionVault();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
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
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
#if DEBUG
            core.Settings.AreDevToolsEnabled = true;
#else
            core.Settings.AreDevToolsEnabled = false;
#endif
            core.Settings.IsZoomControlEnabled = true;

            var wwwrootDir = FindWwwRoot(baseDir);
            core.SetVirtualHostNameToFolderMapping("app.fsmvu.local", wwwrootDir, CoreWebView2HostResourceAccessKind.Allow);
            core.SetVirtualHostNameToFolderMapping("kaynaklar.fsmvu.local", _kb.BundledSourcesDir, CoreWebView2HostResourceAccessKind.Allow);
            core.SetVirtualHostNameToFolderMapping("kullanici.fsmvu.local", _kb.UserSourcesDir, CoreWebView2HostResourceAccessKind.Allow);
            core.SetVirtualHostNameToFolderMapping("imzalar.fsmvu.local", _settings.SignaturesDir, CoreWebView2HostResourceAccessKind.Allow);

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
                    !args.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) &&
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
                "chatAsk" => await HandleChatAskAsync(payload),
                "transformAnswer" => await HandleTransformAnswerAsync(payload),
                "draftEmail" => await HandleDraftEmailAsync(payload),
                "createGmailDraft" => await HandleCreateGmailDraftAsync(payload),
                "oauthSignIn" => await HandleOAuthSignInAsync(),
                "oauthSignOut" => HandleOAuthSignOut(),
                "syncSharedDrive" => await HandleSyncSharedDriveAsync(),
                "fetchInbox" => await HandleFetchInboxAsync(payload),
                "openMailAttachment" => await HandleOpenMailAttachmentAsync(payload),
                "saveMailAttachment" => await HandleSaveMailAttachmentAsync(payload),
                "acquireMailLock" => await HandleThreadLockAsync(payload, "acquire"),
                "releaseMailLock" => await HandleThreadLockAsync(payload, "release"),
                "kvkkMask" => HandleKvkkMask(payload),
                "kvkkUnmask" => HandleKvkkUnmask(payload),
                "kvkkCheckGuard" => _kvkk.CheckOutboundGuard(payload?["text"]?.GetValue<string>() ?? ""),
                "kvkkClearVault" => HandleKvkkClearVault(),
                "ocrImageLocal" => await HandleOcrImageLocalAsync(payload),
                "calculateAzamiSure" => HandleCalcAzamiSure(payload),
                "calculateBurs" => HandleCalcBurs(payload),
                "calculateYatayGecis" => HandleCalcYatayGecis(payload),
                "convertYokGrade" => HandleConvertYokGrade(payload),
                "search" => _kb.GlobalSearch(payload?["query"]?.GetValue<string>() ?? ""),
                "readDocument" => new
                {
                    docId = payload?["docId"]?.GetValue<string>() ?? "",
                    content = _kb.ReadDocumentText(payload?["docId"]?.GetValue<string>() ?? "")
                },
                "openDocumentExternal" => OpenDocumentExternal(payload?["docId"]?.GetValue<string>() ?? ""),
                "openUrl" => OpenExternalUrl(payload?["url"]?.GetValue<string>() ?? ""),
                "syncAnnouncements" => await HandleSyncAnnouncementsAsync(),
                "checkForUpdates" => await _updater.CheckForUpdateAsync(),
                "installUpdate" => await HandleInstallUpdateAsync(payload),
                "pickSignatureImage" => HandlePickSignatureImage(),
                "saveSignatures" => HandleSaveSignatures(payload),
                "previewCorporateSignature" => new { html = GoogleWorkspaceService.BuildParametricCorporateHtmlSignature(ParseSignatureProfile(payload)) },
                "importFilesDialog" => HandleImportFilesDialog(payload?["category"]?.GetValue<string>() ?? "Kullanıcı Kaynakları"),
                "importFolderDialog" => HandleImportFolderDialog(payload?["category"]?.GetValue<string>() ?? "Kullanıcı Kaynakları"),
                "importDroppedFiles" => HandleImportDroppedFiles(payload),
                "importFromUrl" => await HandleImportFromUrlAsync(payload),
                "deleteUserDoc" => HandleDeleteUserDoc(payload?["docId"]?.GetValue<string>() ?? ""),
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
        var libraryDocs = _kb.Documents.Where(d => !d.IsAnnouncement).ToList();

        return new
        {
            appVersion = BuildConfig.VisibleVersion,
            buildTimestampFormatted = BuildConfig.BuildTimestampFormatted,
            authorAttribution = BuildConfig.AuthorAttribution,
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
                NotebookUrl = cfg.NotebookUrl,
                DarkMode = cfg.DarkMode,
                MinimizeToTrayOnClose = cfg.MinimizeToTrayOnClose,
                HideSystemMailAlerts = cfg.HideSystemMailAlerts,
                DefaultSignatureId = cfg.DefaultSignatureId,
                Signatures = cfg.Signatures,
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
        List<ChatTurn>? history = null;
        if (payload?["history"] is JsonArray arr)
            history = JsonSerializer.Deserialize<List<ChatTurn>>(arr.ToJsonString(), JsonOpts);

        StudentContextDto? sCtx = null;
        if (payload?["studentContext"] is JsonObject scObj)
            sCtx = JsonSerializer.Deserialize<StudentContextDto>(scObj.ToJsonString(), JsonOpts);

        return await Task.Run(() => _chat.AskAsync(q, history, imgB64, imgMime, sCtx));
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
        return new { ok, messages, message, folderKey, unreadCount };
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
                message = $"⛔ Güvenlik Koruması: '{ext}' uzantılı dosya doğrudan çalıştırılamaz. Yalnızca belge/tablo/görsel dosyaları açılabilir; gerekirse 'Kaydet' ile inceleyin."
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
        return new { cancelled = false, ok = true, message = $"Kaydedildi: {Path.GetFileName(dlg.FileName)}" };
    }

    private async Task<object> HandleThreadLockAsync(JsonObject? payload, string action)
    {
        var hash = payload?["threadIdHash"]?.GetValue<string>() ?? "";
        var (ok, conflict, msg) = await _workspace.UpsertThreadLockAsync(hash, action);
        return new { ok, conflict, message = msg };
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

        // Safely extract attachment text (blocking bulk multi-row student .xlsx data from cloud API!)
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
                var (extracted, blocked, notice) = DocumentParserService.ExtractSafeAttachmentPreview(localPath);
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
        bool openWebmail = payload?["openWebmail"]?.GetValue<bool>() ?? true;

        var res = await _workspace.CreateGmailDraftAsync(to, subject, body, threadId, inReplyTo);
        if (res.Success && openWebmail && !string.IsNullOrWhiteSpace(res.WebmailUrl))
        {
            OpenExternalUrl(res.WebmailUrl);
        }
        return res;
    }

    private object HandleKvkkMask(JsonObject? payload)
    {
        var text = payload?["text"]?.GetValue<string>() ?? "";
        bool legacy = payload?["useLegacyXxxxx"]?.GetValue<bool>() ?? false;
        var extra = payload?["extraTerm"]?.GetValue<string>() ?? "";
        var ctx = new KvkkMaskContext { UseLegacyXxxxx = legacy };
        if (!string.IsNullOrWhiteSpace(extra)) ctx.ExtraSensitiveTerms.Add(extra);
        return _kvkk.MaskText(text, ctx);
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

    private async Task<LocalOcrResult> HandleOcrImageLocalAsync(JsonObject? payload)
    {
        var b64 = payload?["imageBase64"]?.GetValue<string>() ?? "";
        var mime = payload?["imageMimeType"]?.GetValue<string>() ?? "image/png";
        return await _ocr.ExtractAndMaskFromBase64Async(b64, mime);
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

    private async Task<object> HandleInstallUpdateAsync(JsonObject? unusedPayload)
    {
        var (ok, message) = await _updater.DownloadAndInstallUpdateAsync((pct, dlMb, totMb, status) =>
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
        });

        if (ok)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(600);
                BeginInvoke(() =>
                {
                    _allowRealExit = true;
                    _annSyncTimer.Stop();
                    _workspace.StopLiveListener();
                    _trayIcon.Visible = false;
                    Application.Exit();
                });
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
                _kb.RefreshAnnouncementsIndex();
                return new { ok = true, added = ds.AnnouncementsCount, total = _announcements.Cache.Items.Count, message = ds.Message, bootstrap = BuildBootstrapPayload() };
            }
        }
        var (ok, added, total, message) = await _announcements.SyncNowAsync();
        if (ok) _kb.RefreshAnnouncementsIndex();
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
        if (payload["signatures"] is JsonArray arr)
            cfg.Signatures = JsonSerializer.Deserialize<List<EmailSignatureItem>>(arr.ToJsonString(), JsonOpts) ?? new();
        if (payload["defaultSignatureId"] is not null)
            cfg.DefaultSignatureId = payload["defaultSignatureId"]!.GetValue<string>();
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

    private object HandleImportFilesDialog(string category)
    {
        using var dlg = new OpenFileDialog
        {
            Title = "İçe Aktarılacak Mevzuat veya Kılavuz Dosyalarını Seçin",
            Filter = "Desteklenen Belgeler (*.pdf;*.docx;*.md;*.txt)|*.pdf;*.docx;*.md;*.txt",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.FileNames.Length == 0) return new { cancelled = true };
        var res = _kb.ImportFiles(dlg.FileNames, category);
        return new { cancelled = false, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleImportFolderDialog(string category)
    {
        using var dlg = new FolderBrowserDialog { Description = "Taranacak Klasörü Seçin", UseDescriptionForTitle = true };
        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath)) return new { cancelled = true };
        var res = _kb.ImportFolder(dlg.SelectedPath, category);
        return new { cancelled = false, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleImportDroppedFiles(JsonObject? payload)
    {
        var category = payload?["category"]?.GetValue<string>() ?? "Yönetici Eklenen Kaynaklar";
        var filesArr = payload?["files"]?.AsArray();
        if (filesArr is null || filesArr.Count == 0) return new { ok = false };
        var tempPaths = new List<string>();
        try
        {
            foreach (var item in filesArr)
            {
                var name = item?["name"]?.GetValue<string>() ?? "belge.txt";
                var b64 = item?["base64"]?.GetValue<string>() ?? "";
                if (string.IsNullOrWhiteSpace(b64)) continue;
                var tmp = Path.Combine(Path.GetTempPath(), Path.GetFileName(name));
                File.WriteAllBytes(tmp, Convert.FromBase64String(b64));
                tempPaths.Add(tmp);
            }
            var res = _kb.ImportFiles(tempPaths, category);
            return new { ok = true, result = res, bootstrap = BuildBootstrapPayload() };
        }
        finally
        {
            foreach (var p in tempPaths) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
        }
    }

    private async Task<object> HandleImportFromUrlAsync(JsonObject? payload)
    {
        var url = payload?["url"]?.GetValue<string>() ?? "";
        var category = payload?["category"]?.GetValue<string>() ?? "Web'den İçe Aktarılan";
        var res = await _onlineRefresh.ImportFromUrlAsync(url, category);
        return new { result = res, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleDeleteUserDoc(string docId) => new
    {
        ok = _kb.DeleteUserDocument(docId),
        bootstrap = BuildBootstrapPayload()
    };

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
        if (payload["geminiModel"] is not null) cfg.GeminiModel = payload["geminiModel"]!.GetValue<string>();
        if (payload["fallbackGeminiModel"] is not null) cfg.FallbackGeminiModel = payload["fallbackGeminiModel"]!.GetValue<string>();
        if (payload["groqModel"] is not null) cfg.GroqModel = payload["groqModel"]!.GetValue<string>();
        if (payload["openRouterModel"] is not null) cfg.OpenRouterModel = payload["openRouterModel"]!.GetValue<string>();
        if (payload["notebookUrl"] is not null) cfg.NotebookUrl = payload["notebookUrl"]!.GetValue<string>().Trim();
        if (payload["darkMode"] is not null) cfg.DarkMode = payload["darkMode"]!.GetValue<bool>();
        if (payload["minimizeToTrayOnClose"] is not null) cfg.MinimizeToTrayOnClose = payload["minimizeToTrayOnClose"]!.GetValue<bool>();
        if (payload["hideSystemMailAlerts"] is not null) cfg.HideSystemMailAlerts = payload["hideSystemMailAlerts"]!.GetValue<bool>();
        if (payload["autoSyncAnnouncements"] is not null)
        {
            cfg.AutoSyncAnnouncements = payload["autoSyncAnnouncements"]!.GetValue<bool>();
            if (cfg.AutoSyncAnnouncements) _annSyncTimer.Start();
            else _annSyncTimer.Stop();
        }
        if (payload["autoCheckUpdates"] is not null) cfg.AutoCheckUpdates = payload["autoCheckUpdates"]!.GetValue<bool>();
        if (payload["staffSignature"] is JsonObject spObj) cfg.StaffSignature = ParseSignatureProfile(spObj);

        // GitHub Repo is compile-time locked — NEVER accept overrides from UI!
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
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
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
        if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text);
        return new { ok = true, blocked = false };
    }
}
