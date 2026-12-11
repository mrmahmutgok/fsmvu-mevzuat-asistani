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
    private readonly DocumentParserService _parser;
    private readonly AnnouncementSyncService _announcements;
    private readonly KnowledgeBaseService _kb;
    private readonly QuotaTrackerService _quota;
    private readonly AiChatService _chat;
    private readonly NotebookSessionService _notebook;
    private readonly OnlineRefreshService _onlineRefresh;
    private readonly EmailService _email;
    private readonly UpdateService _updater;

    private readonly WebView2 _webView;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly System.Windows.Forms.Timer _annSyncTimer;
    private bool _allowRealExit;

    public MainForm()
    {
        var baseDir = AppContext.BaseDirectory;
        _settings = new SettingsService();
        _parser = new DocumentParserService();
        _announcements = new AnnouncementSyncService(_settings, baseDir);
        _kb = new KnowledgeBaseService(_settings, _parser, _announcements, baseDir);
        _quota = new QuotaTrackerService(_settings);
        _chat = new AiChatService(_kb, _settings, _quota);
        _notebook = new NotebookSessionService(_settings);
        _onlineRefresh = new OnlineRefreshService(_kb);
        _email = new EmailService(_settings);
        _updater = new UpdateService(_settings);

        Text = "FSMVÜ Öğrenci İşleri — Mevzuat ve Prosedür Asistanı";
        Width = 1400;
        Height = 870;
        MinimumSize = new Size(940, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(244, 247, 250);
        AllowDrop = true;

        var appIcon = LoadAppIcon(baseDir);
        if (appIcon is not null) Icon = appIcon;

        _trayMenu = BuildTrayMenu();
        _trayIcon = new NotifyIcon
        {
            Icon = appIcon ?? SystemIcons.Application,
            Text = "FSMVÜ Mevzuat ve Prosedür Asistanı",
            Visible = true,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(244, 247, 250)
        };
        Controls.Add(_webView);

        // Background auto-sync of official FSMVU, YOK, and Resmi Gazete feeds every 30 minutes
        _annSyncTimer = new System.Windows.Forms.Timer { Interval = 30 * 60 * 1000 };
        _annSyncTimer.Tick += async (_, _) => await RunBackgroundAnnouncementSyncAsync();

        _email.InboxLiveUpdated += OnInboxLiveUpdated;

        Load += async (_, _) =>
        {
            await InitializeWebViewAsync(baseDir);
            // Start real-time IMAP IDLE mail listener immediately if @fsm.edu.tr account is saved
            _ = Task.Run(async () =>
            {
                await Task.Delay(1800);
                _email.StartOrRestartLiveMonitor();
            });
            if (_settings.Current.AutoSyncAnnouncements)
            {
                _annSyncTimer.Start();
                _ = Task.Run(async () =>
                {
                    await Task.Delay(2500);
                    await RunBackgroundAnnouncementSyncAsync();
                    // Check for brand-new FSMVU mevzuat PDFs once per session
                    var newPdfs = await _onlineRefresh.SyncNewOfficialMevzuatPdfsAsync();
                    if (newPdfs > 0)
                    {
                        BeginInvoke(() =>
                        {
                            try
                            {
                                _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new
                                {
                                    type = "announcementsUpdated",
                                    added = newPdfs,
                                    total = _announcements.Cache.Items.Count,
                                    message = $"{newPdfs} yeni resmî FSMVÜ mevzuat belgesi otomatik indirildi.",
                                    bootstrap = BuildBootstrapPayload()
                                }, JsonOpts));
                            }
                            catch { }
                        });
                    }
                });
            }
            if (_settings.Current.AutoCheckUpdates)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(4000);
                    await RunBackgroundUpdateCheckAsync();
                });
            }
        };
        FormClosing += OnMainFormClosing;
    }

    private void OnInboxLiveUpdated(List<EmailMessageDto> newMessages, int unreadCount, bool isInitial)
    {
        try
        {
            BeginInvoke(() =>
            {
                try
                {
                    if (_webView.CoreWebView2 is not null)
                    {
                        var payload = JsonSerializer.Serialize(new
                        {
                            type = "mailLiveDelta",
                            newMessages,
                            unreadCount,
                            isInitial
                        }, JsonOpts);
                        _webView.CoreWebView2.PostWebMessageAsJson(payload);
                    }

                    if (!isInitial && newMessages.Count > 0 && (!Visible || WindowState == FormWindowState.Minimized))
                    {
                        var latest = newMessages[0];
                        _trayIcon.BalloonTipTitle = $"Yeni @fsm.edu.tr E-Postası ({latest.FromName})";
                        _trayIcon.BalloonTipText = latest.Subject;
                        _trayIcon.BalloonTipIcon = ToolTipIcon.Info;
                        _trayIcon.ShowBalloonTip(5000);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    private async Task RunBackgroundAnnouncementSyncAsync()
    {
        try
        {
            var (ok, added, total, msg) = await _announcements.SyncNowAsync();
            if (ok)
            {
                _kb.RefreshAnnouncementsIndex();
                BeginInvoke(() =>
                {
                    try
                    {
                        if (_webView.CoreWebView2 is not null)
                        {
                            var payload = JsonSerializer.Serialize(new
                            {
                                type = "announcementsUpdated",
                                added,
                                total,
                                message = msg,
                                bootstrap = BuildBootstrapPayload()
                            }, JsonOpts);
                            _webView.CoreWebView2.PostWebMessageAsJson(payload);
                        }
                    }
                    catch { }
                });
            }
        }
        catch { }
    }

    private async Task RunBackgroundUpdateCheckAsync()
    {
        try
        {
            var res = await _updater.CheckForUpdateAsync();
            if (res.CheckedOk && res.HasUpdate)
            {
                BeginInvoke(() =>
                {
                    try
                    {
                        if (_webView.CoreWebView2 is not null)
                        {
                            var payload = JsonSerializer.Serialize(new
                            {
                                type = "updateAvailable",
                                update = res
                            }, JsonOpts);
                            _webView.CoreWebView2.PostWebMessageAsJson(payload);
                        }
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

        var mAnn = new ToolStripMenuItem("Güncel Üniversite Duyuruları");
        mAnn.Click += (_, _) => NavigateUiTab("duyurular");

        var mCal = new ToolStripMenuItem("2026–2027 Akademik Takvim");
        mCal.Click += (_, _) => NavigateUiTab("takvim");

        var mKvkk = new ToolStripMenuItem("KVKK Kişisel Veri Gizle");
        mKvkk.Click += (_, _) => NavigateUiTab("kvkk");

        var mWebMail = new ToolStripMenuItem("FSMVÜ Mail (@fsm.edu.tr)");
        mWebMail.Click += (_, _) => _notebook.LaunchNotebookSession("mail");

        var mExit = new ToolStripMenuItem("Uygulamadan Tamamen Çık");
        mExit.Click += (_, _) =>
        {
            _allowRealExit = true;
            _annSyncTimer.Stop();
            _email.StopLiveMonitor();
            _trayIcon.Visible = false;
            Application.Exit();
        };

        menu.Items.Add(mOpen);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(mChat);
        menu.Items.Add(mMail);
        menu.Items.Add(mAnn);
        menu.Items.Add(mCal);
        menu.Items.Add(mKvkk);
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
            if (_webView.CoreWebView2 is not null)
            {
                _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "navigateTab",
                    tab = tabName
                }));
            }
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
                _trayIcon.BalloonTipText = "Uygulama görev çubuğu simgesinde çalışmaya devam ediyor. Açmak için çift tıklayın, çıkmak için sağ tıklayın.";
                _trayIcon.BalloonTipIcon = ToolTipIcon.Info;
                _trayIcon.ShowBalloonTip(4000);
                _settings.Current.TrayBalloonShown = true;
                _settings.Save(_settings.Current);
            }
            return;
        }

        _annSyncTimer.Stop();
        _email.StopLiveMonitor();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
    }

    private async Task InitializeWebViewAsync(string baseDir)
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _settings.WebViewCacheDir
            );
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsZoomControlEnabled = true;

            var wwwrootDir = FindWwwRoot(baseDir);
            core.SetVirtualHostNameToFolderMapping("app.fsmvu.local", wwwrootDir, CoreWebView2HostResourceAccessKind.Allow);
            core.SetVirtualHostNameToFolderMapping("kaynaklar.fsmvu.local", _kb.BundledSourcesDir, CoreWebView2HostResourceAccessKind.Allow);
            core.SetVirtualHostNameToFolderMapping("kullanici.fsmvu.local", _kb.UserSourcesDir, CoreWebView2HostResourceAccessKind.Allow);
            core.SetVirtualHostNameToFolderMapping("imzalar.fsmvu.local", _settings.SignaturesDir, CoreWebView2HostResourceAccessKind.Allow);

            core.NewWindowRequested += (_, args) =>
            {
                if (!args.Uri.StartsWith("https://app.fsmvu.local", StringComparison.OrdinalIgnoreCase) &&
                    !args.Uri.StartsWith("https://kaynaklar.fsmvu.local", StringComparison.OrdinalIgnoreCase) &&
                    !args.Uri.StartsWith("https://kullanici.fsmvu.local", StringComparison.OrdinalIgnoreCase))
                {
                    args.Handled = true;
                    OpenExternalUrl(args.Uri);
                }
            };

            core.WebMessageReceived += async (_, args) =>
            {
                await HandleWebMessageAsync(args.WebMessageAsJson);
            };

            core.Navigate("https://app.fsmvu.local/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Microsoft Edge WebView2 çalışma zamanı başlatılamadı.\n\nDetay: {ex.Message}",
                "FSMVÜ Mevzuat Asistanı — Başlatma Hatası",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            );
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
                "draftEmail" => await HandleDraftEmailAsync(payload),
                "search" => _kb.GlobalSearch(payload?["query"]?.GetValue<string>() ?? ""),
                "readDocument" => new
                {
                    docId = payload?["docId"]?.GetValue<string>() ?? "",
                    content = _kb.ReadDocumentText(payload?["docId"]?.GetValue<string>() ?? "")
                },
                "openDocumentExternal" => OpenDocumentExternal(payload?["docId"]?.GetValue<string>() ?? ""),
                "openUrl" => OpenExternalUrl(payload?["url"]?.GetValue<string>() ?? ""),
                "openNotebook" => _notebook.LaunchNotebookSession(
                    payload?["profile"]?.GetValue<string>() ?? "corporate",
                    payload?["url"]?.GetValue<string>()),
                "openNotebookDefaultBrowser" => _notebook.OpenInDefaultBrowser(payload?["url"]?.GetValue<string>()),
                "resetNotebookProfile" => ResetNotebookProfile(payload?["profile"]?.GetValue<string>() ?? "corporate"),
                "syncAnnouncements" => await HandleSyncAnnouncementsAsync(),
                "checkForUpdates" => await _updater.CheckForUpdateAsync(),
                "installUpdate" => await HandleInstallUpdateAsync(payload),
                "testMailConnection" => await HandleTestMailAsync(payload),
                "fetchInbox" => await HandleFetchInboxAsync(payload),
                "openMailAttachment" => await HandleOpenMailAttachmentAsync(payload),
                "saveMailAttachment" => await HandleSaveMailAttachmentAsync(payload),
                "setMailReadFlag" => await HandleSetMailReadFlagAsync(payload),
                "detectMailSignature" => await HandleDetectMailSignatureAsync(),
                "pickSignatureImage" => HandlePickSignatureImage(),
                "saveSignatures" => HandleSaveSignatures(payload),
                "pickOutboundAttachments" => HandlePickOutboundAttachments(),
                "sendApprovedEmail" => await HandleSendApprovedEmailAsync(payload),
                "importFilesDialog" => HandleImportFilesDialog(payload?["category"]?.GetValue<string>() ?? "Kullanıcı Kaynakları"),
                "importFolderDialog" => HandleImportFolderDialog(payload?["category"]?.GetValue<string>() ?? "Kullanıcı Kaynakları"),
                "importDroppedFiles" => HandleImportDroppedFiles(payload),
                "importFromUrl" => await HandleImportFromUrlAsync(payload),
                "deleteUserDoc" => HandleDeleteUserDoc(payload?["docId"]?.GetValue<string>() ?? ""),
                "exportUserZip" => HandleExportUserZip(),
                "importZipDialog" => HandleImportZipDialog(),
                "saveIcsFile" => HandleSaveIcs(payload),
                "saveSettings" => HandleSaveSettings(payload),
                "testAiConnection" => await HandleTestAiAsync(payload),
                "openDataFolder" => OpenFolderInExplorer(payload?["which"]?.GetValue<string>() ?? "sources"),
                "copyText" => CopyToClipboard(payload?["text"]?.GetValue<string>() ?? ""),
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
        var (_, browserName) = _notebook.DetectBrowser();
        var cfg = _settings.Current;

        var libraryDocs = _kb.Documents.Where(d => !d.IsAnnouncement).ToList();

        return new
        {
            appVersion = UpdateService.GetCurrentVersion(),
            indexUpdatedAt = _kb.IndexUpdatedAt,
            stats = new
            {
                totalDocs = libraryDocs.Count,
                officialDocs = libraryDocs.Count(d => !d.IsUserAdded),
                userDocs = libraryDocs.Count(d => d.IsUserAdded),
                pdfCount = libraryDocs.Count(d => d.FileType == "PDF"),
                chunkCount = _kb.Chunks.Count,
                faqCount = _kb.Faqs.Count,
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
                GroqModel = cfg.GroqModel,
                OpenRouterModel = cfg.OpenRouterModel,
                OllamaUrl = cfg.OllamaUrl,
                OllamaModel = cfg.OllamaModel,
                HasApiKey = !string.IsNullOrWhiteSpace(cfg.EncryptedApiKey),
                ApiKeyMasked = _settings.GetMaskedApiKey(),
                NotebookUrl = cfg.NotebookUrl,
                CorporateAccountHint = cfg.CorporateAccountHint,
                PreferredBrowser = cfg.PreferredBrowser,
                MinimizeToTrayOnClose = cfg.MinimizeToTrayOnClose,
                CorporateProfileActive = _notebook.IsProfileInitialized("corporate"),
                PersonalProfileActive = _notebook.IsProfileInitialized("personal"),
                MailProfileActive = _notebook.IsProfileInitialized("mail"),
                DetectedBrowserName = browserName,
                MailAddress = cfg.MailAddress,
                HasMailPassword = !string.IsNullOrWhiteSpace(cfg.EncryptedMailPassword),
                ImapHost = cfg.ImapHost,
                ImapPort = cfg.ImapPort,
                SmtpHost = cfg.SmtpHost,
                SmtpPort = cfg.SmtpPort,
                DefaultSignatureId = cfg.DefaultSignatureId,
                Signatures = cfg.Signatures,
                AutoSyncAnnouncements = cfg.AutoSyncAnnouncements,
                AutoCheckUpdates = cfg.AutoCheckUpdates,
                GithubRepo = cfg.GithubRepo
            }
        };
    }

    private async Task<object> HandleInstallUpdateAsync(JsonObject? payload)
    {
        var url = payload?["downloadUrl"]?.GetValue<string>() ?? "";
        var sha = payload?["sha256"]?.GetValue<string>() ?? "";

        var (ok, message) = await _updater.DownloadAndInstallUpdateAsync(url, sha, (pct, dlMb, totMb, status) =>
        {
            try
            {
                BeginInvoke(() =>
                {
                    if (_webView.CoreWebView2 is not null)
                    {
                        _webView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                        {
                            type = "updateProgress",
                            percent = pct,
                            downloadedMb = dlMb,
                            totalMb = totMb,
                            status
                        }, JsonOpts));
                    }
                });
            }
            catch { }
        });

        if (ok)
        {
            // Exit cleanly after 600ms so Inno Setup can replace binaries smoothly
            _ = Task.Run(async () =>
            {
                await Task.Delay(600);
                BeginInvoke(() =>
                {
                    _allowRealExit = true;
                    _annSyncTimer.Stop();
                    _trayIcon.Visible = false;
                    Application.Exit();
                });
            });
        }

        return new { ok, message };
    }

    private async Task<ChatResponseDto> HandleChatAskAsync(JsonObject? payload)
    {
        var q = payload?["question"]?.GetValue<string>() ?? "";
        var imgB64 = payload?["imageBase64"]?.GetValue<string>();
        var imgMime = payload?["imageMimeType"]?.GetValue<string>();
        List<ChatTurn>? history = null;
        if (payload?["history"] is JsonArray arr)
        {
            history = JsonSerializer.Deserialize<List<ChatTurn>>(arr.ToJsonString(), JsonOpts);
        }
        return await Task.Run(() => _chat.AskAsync(q, history, imgB64, imgMime));
    }

    private async Task<EmailDraftDto> HandleDraftEmailAsync(JsonObject? payload)
    {
        var subj = payload?["subject"]?.GetValue<string>() ?? "";
        var body = payload?["message"]?.GetValue<string>() ?? "";
        var sender = payload?["senderName"]?.GetValue<string>() ?? "";
        var tone = payload?["tone"]?.GetValue<string>() ?? "ogrenci";
        var existing = payload?["existingAnswer"]?.GetValue<string>();
        var folderKey = payload?["folderKey"]?.GetValue<string>() ?? "inbox";
        var uidStr = payload?["uid"]?.GetValue<string>() ?? "";

        string? attText = null;
        if (uint.TryParse(uidStr, out uint uid) && uid > 0)
        {
            attText = await _email.ExtractAttachmentsTextForAiAsync(folderKey, uid);
        }

        return await Task.Run(() => _chat.DraftEmailReplyAsync(subj, body, sender, tone, existing, attText));
    }

    private async Task<object> HandleSyncAnnouncementsAsync()
    {
        var (ok, added, total, message) = await _announcements.SyncNowAsync();
        if (ok) _kb.RefreshAnnouncementsIndex();
        return new { ok, added, total, message, bootstrap = BuildBootstrapPayload() };
    }

    private async Task<object> HandleTestMailAsync(JsonObject? payload)
    {
        var addr = payload?["mailAddress"]?.GetValue<string>() ?? _settings.Current.MailAddress;
        var pass = payload?["newMailPassword"]?.GetValue<string>();
        var host = payload?["imapHost"]?.GetValue<string>() ?? _settings.Current.ImapHost;
        var port = payload?["imapPort"]?.GetValue<int>() ?? _settings.Current.ImapPort;
        var (ok, message) = await _email.TestConnectionAsync(addr, pass, host, port);
        return new { ok, message };
    }

    private async Task<object> HandleFetchInboxAsync(JsonObject? payload)
    {
        int limit = payload?["limit"]?.GetValue<int>() ?? 35;
        string folderKey = payload?["folderKey"]?.GetValue<string>() ?? "inbox";
        var (ok, messages, message) = await _email.FetchFolderAsync(folderKey, limit);
        return new { ok, messages, message, folderKey };
    }

    private async Task<object> HandleOpenMailAttachmentAsync(JsonObject? payload)
    {
        var folderKey = payload?["folderKey"]?.GetValue<string>() ?? "inbox";
        var uid = uint.TryParse(payload?["uid"]?.GetValue<string>(), out var u) ? u : 0;
        var attIdx = payload?["index"]?.GetValue<int>() ?? 0;

        var (ok, localPath, fileName, message) = await _email.DownloadAttachmentAsync(folderKey, uid, attIdx);
        if (ok && !string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
        {
            Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
            return new { ok = true, message = $"Açıldı: {fileName}", localPath };
        }
        return new { ok = false, message };
    }

    private async Task<object> HandleSaveMailAttachmentAsync(JsonObject? payload)
    {
        var folderKey = payload?["folderKey"]?.GetValue<string>() ?? "inbox";
        var uid = uint.TryParse(payload?["uid"]?.GetValue<string>(), out var u) ? u : 0;
        var attIdx = payload?["index"]?.GetValue<int>() ?? 0;
        var suggested = payload?["fileName"]?.GetValue<string>() ?? "ek_dosya";

        using var dlg = new SaveFileDialog
        {
            Title = "E-Posta Ekini Kaydet",
            FileName = suggested,
            Filter = "Tüm Dosyalar (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };

        var (ok, _, fileName, message) = await _email.DownloadAttachmentAsync(folderKey, uid, attIdx, dlg.FileName);
        return new { cancelled = false, ok, message = ok ? $"Kaydedildi: {fileName}" : message };
    }

    private async Task<object> HandleSetMailReadFlagAsync(JsonObject? payload)
    {
        var folderKey = payload?["folderKey"]?.GetValue<string>() ?? "inbox";
        var uid = uint.TryParse(payload?["uid"]?.GetValue<string>(), out var u) ? u : 0;
        var markAsRead = payload?["markAsRead"]?.GetValue<bool>() ?? true;
        var (ok, message) = await _email.SetReadFlagAsync(folderKey, uid, markAsRead);
        return new { ok, message };
    }

    private async Task<object> HandleDetectMailSignatureAsync()
    {
        var (ok, detectedText, detectedHtml, imagePath, message) = await _email.DetectSignatureFromSentAsync();
        string imageFileName = !string.IsNullOrWhiteSpace(imagePath) ? Path.GetFileName(imagePath) : "";
        return new { ok, detectedText, detectedHtml, imagePath, imageFileName, message };
    }

    private object HandlePickSignatureImage()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Kurumsal E-Posta İmza Görseli Seçin",
            Filter = "Görsel Dosyaları (*.png;*.jpg;*.jpeg;*.gif)|*.png;*.jpg;*.jpeg;*.gif"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };

        var safeName = $"sig_{DateTime.Now:yyyyMMddHHmmss}_{Path.GetFileName(dlg.FileName)}";
        var dest = Path.Combine(_settings.SignaturesDir, safeName);
        File.Copy(dlg.FileName, dest, overwrite: true);
        return new { cancelled = false, ok = true, imagePath = dest, fileName = Path.GetFileName(dlg.FileName) };
    }

    private object HandleSaveSignatures(JsonObject? payload)
    {
        if (payload is null) return new { ok = false };
        var cfg = _settings.Current;
        if (payload["signatures"] is JsonArray arr)
        {
            cfg.Signatures = JsonSerializer.Deserialize<List<EmailSignatureItem>>(arr.ToJsonString(), JsonOpts) ?? new();
        }
        if (payload["defaultSignatureId"] is not null)
        {
            cfg.DefaultSignatureId = payload["defaultSignatureId"]!.GetValue<string>();
        }
        _settings.Save(cfg);
        if (payload["mailAddress"] is not null || payload["newMailPassword"] is not null || payload["clearMailPassword"] is not null)
        {
            _email.StartOrRestartLiveMonitor();
        }
        return new { ok = true, bootstrap = BuildBootstrapPayload() };
    }

    private object HandlePickOutboundAttachments()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "E-Postaya Eklenecek Dosyaları Seçin",
            Filter = "Tüm Dosyalar (*.*)|*.*|Belgeler (*.pdf;*.docx;*.xlsx;*.pptx)|*.pdf;*.docx;*.xlsx;*.pptx",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };
        var files = dlg.FileNames.Select(f => new
        {
            path = f,
            name = Path.GetFileName(f),
            sizeBytes = new FileInfo(f).Length
        }).ToList();
        return new { cancelled = false, files };
    }

    private async Task<object> HandleSendApprovedEmailAsync(JsonObject? payload)
    {
        var to = payload?["to"]?.GetValue<string>() ?? "";
        var cc = payload?["cc"]?.GetValue<string>();
        var subject = payload?["subject"]?.GetValue<string>() ?? "";
        var body = payload?["body"]?.GetValue<string>() ?? "";
        var sigId = payload?["signatureId"]?.GetValue<string>();
        var inReplyTo = payload?["inReplyTo"]?.GetValue<string>();
        List<string>? atts = null;
        if (payload?["attachments"] is JsonArray arr)
        {
            atts = arr.Select(x => x?.GetValue<string>() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        }
        var (ok, message) = await _email.SendApprovedReplyAsync(to, cc, subject, body, sigId, atts, inReplyTo);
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

    private object ResetNotebookProfile(string profile)
    {
        var (ok, msg) = _notebook.ResetProfile(profile);
        return new
        {
            ok,
            message = msg,
            corporateProfileActive = _notebook.IsProfileInitialized("corporate"),
            personalProfileActive = _notebook.IsProfileInitialized("personal"),
            mailProfileActive = _notebook.IsProfileInitialized("mail")
        };
    }

    private object HandleImportFilesDialog(string category)
    {
        using var dlg = new OpenFileDialog
        {
            Title = "İçe Aktarılacak Mevzuat veya Kılavuz Dosyalarını Seçin",
            Filter = "Desteklenen Belgeler (*.pdf;*.docx;*.md;*.txt)|*.pdf;*.docx;*.md;*.txt|PDF Belgeleri (*.pdf)|*.pdf|Word Belgeleri (*.docx)|*.docx|Metin / Markdown (*.md;*.txt)|*.md;*.txt",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK || dlg.FileNames.Length == 0)
            return new { cancelled = true };

        var res = _kb.ImportFiles(dlg.FileNames, category);
        return new { cancelled = false, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleImportFolderDialog(string category)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Taranacak ve İçe Aktarılacak Belgelerin Bulunduğu Klasörü Seçin",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dlg.SelectedPath))
            return new { cancelled = true };

        var res = _kb.ImportFolder(dlg.SelectedPath, category);
        return new { cancelled = false, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleImportDroppedFiles(JsonObject? payload)
    {
        var category = payload?["category"]?.GetValue<string>() ?? "Yeni Eklenen Kaynaklar";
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
                var bytes = Convert.FromBase64String(b64);
                var tmp = Path.Combine(Path.GetTempPath(), Path.GetFileName(name));
                File.WriteAllBytes(tmp, bytes);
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

    private object HandleDeleteUserDoc(string docId)
    {
        var deleted = _kb.DeleteUserDocument(docId);
        return new { ok = deleted, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleExportUserZip()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Eklenen Kaynakları Paket (.zip) Olarak Dışa Aktar",
            Filter = "ZIP Arşivi (*.zip)|*.zip",
            FileName = $"FSMVU_Kaynak_Paketi_{DateTime.Now:yyyyMMdd}.zip"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };
        _kb.ExportUserSourcesZip(dlg.FileName);
        return new { cancelled = false, ok = true, path = dlg.FileName };
    }

    private object HandleImportZipDialog()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Kaynak Güncelleme Paketi (.zip) Seçin",
            Filter = "ZIP Arşivi (*.zip)|*.zip"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return new { cancelled = true };
        var res = _kb.ImportZipPackage(dlg.FileName);
        return new { cancelled = false, result = res, bootstrap = BuildBootstrapPayload() };
    }

    private object HandleSaveIcs(JsonObject? payload)
    {
        var content = payload?["content"]?.GetValue<string>() ?? "";
        var suggested = payload?["fileName"]?.GetValue<string>() ?? "FSMVU_Akademik_Takvim_2026_2027.ics";

        using var dlg = new SaveFileDialog
        {
            Title = "Takvim Dosyasını (.ics) Kaydet",
            Filter = "iCalendar Dosyası (*.ics)|*.ics",
            FileName = suggested
        };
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
        if (payload["groqModel"] is not null) cfg.GroqModel = payload["groqModel"]!.GetValue<string>();
        if (payload["openRouterModel"] is not null) cfg.OpenRouterModel = payload["openRouterModel"]!.GetValue<string>();
        if (payload["ollamaUrl"] is not null) cfg.OllamaUrl = payload["ollamaUrl"]!.GetValue<string>();
        if (payload["ollamaModel"] is not null) cfg.OllamaModel = payload["ollamaModel"]!.GetValue<string>();
        if (payload["notebookUrl"] is not null) cfg.NotebookUrl = payload["notebookUrl"]!.GetValue<string>().Trim();
        if (payload["corporateAccountHint"] is not null) cfg.CorporateAccountHint = payload["corporateAccountHint"]!.GetValue<string>().Trim();
        if (payload["preferredBrowser"] is not null) cfg.PreferredBrowser = payload["preferredBrowser"]!.GetValue<string>();
        if (payload["minimizeToTrayOnClose"] is not null) cfg.MinimizeToTrayOnClose = payload["minimizeToTrayOnClose"]!.GetValue<bool>();
        if (payload["autoSyncAnnouncements"] is not null) cfg.AutoSyncAnnouncements = payload["autoSyncAnnouncements"]!.GetValue<bool>();
        if (payload["autoCheckUpdates"] is not null) cfg.AutoCheckUpdates = payload["autoCheckUpdates"]!.GetValue<bool>();
        if (payload["githubRepo"] is not null) cfg.GithubRepo = payload["githubRepo"]!.GetValue<string>().Trim();

        if (payload["mailAddress"] is not null) cfg.MailAddress = payload["mailAddress"]!.GetValue<string>().Trim();
        if (payload["imapHost"] is not null) cfg.ImapHost = payload["imapHost"]!.GetValue<string>().Trim();
        if (payload["imapPort"] is not null) cfg.ImapPort = payload["imapPort"]!.GetValue<int>();
        if (payload["smtpHost"] is not null) cfg.SmtpHost = payload["smtpHost"]!.GetValue<string>().Trim();
        if (payload["smtpPort"] is not null) cfg.SmtpPort = payload["smtpPort"]!.GetValue<int>();

        if (payload["clearApiKey"]?.GetValue<bool>() == true)
            _settings.SetApiKey("");
        else if (payload["newApiKey"] is not null && !string.IsNullOrWhiteSpace(payload["newApiKey"]!.GetValue<string>()))
            _settings.SetApiKey(payload["newApiKey"]!.GetValue<string>());

        if (payload["clearMailPassword"]?.GetValue<bool>() == true)
            _settings.SetMailPassword("");
        else if (payload["newMailPassword"] is not null && !string.IsNullOrWhiteSpace(payload["newMailPassword"]!.GetValue<string>()))
            _settings.SetMailPassword(payload["newMailPassword"]!.GetValue<string>());

        _settings.Save(cfg);
        if (payload["mailAddress"] is not null || payload["newMailPassword"] is not null || payload["clearMailPassword"] is not null)
        {
            _email.StartOrRestartLiveMonitor();
        }
        return new { ok = true, bootstrap = BuildBootstrapPayload() };
    }

    private async Task<object> HandleTestAiAsync(JsonObject? payload)
    {
        var provider = payload?["aiProvider"]?.GetValue<string>() ?? "local";
        var apiKey = payload?["newApiKey"]?.GetValue<string>();
        var model = payload?["model"]?.GetValue<string>() ?? "gemini-3.5-flash-lite";
        var ollamaUrl = payload?["ollamaUrl"]?.GetValue<string>();
        var (ok, message) = await _chat.TestConnectionAsync(provider, apiKey, model, ollamaUrl);
        return new { ok, message };
    }

    private object OpenFolderInExplorer(string which)
    {
        var dir = which switch
        {
            "user" => _kb.UserSourcesDir,
            "profiles" => _settings.ProfilesDir,
            "notebook_ready" => FindNotebookReadyDir(),
            _ => _kb.BundledSourcesDir
        };
        if (Directory.Exists(dir))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            return new { ok = true, path = dir };
        }
        return new { ok = false, message = "Klasör bulunamadı." };
    }

    private string FindNotebookReadyDir()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "NotebookLM_Hazir"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "03_NotebookLM_Yuklemeye_Hazir")),
            _kb.BundledSourcesDir
        };
        return candidates.FirstOrDefault(Directory.Exists) ?? _kb.BundledSourcesDir;
    }

    private static object CopyToClipboard(string text)
    {
        if (!string.IsNullOrEmpty(text)) Clipboard.SetText(text);
        return new { ok = true };
    }
}
