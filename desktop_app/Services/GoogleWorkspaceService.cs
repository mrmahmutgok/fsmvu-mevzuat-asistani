using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;
using MimeKit;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Internal Google Workspace OAuth 2.0 (@fsm.edu.tr), Shared Drive v3 Sync (supportsAllDrives=true),
/// Gmail API v1 (Read-Only + Draft-Only with zero direct send, Base64Url attachment decode,
/// historyId delta listener with HTTP 404 fallback, Group Forward Guard) and Zero-PII 10-Staff Lock client.
/// </summary>
public sealed class GoogleWorkspaceService
{
    private const string GoogleAuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string GoogleTokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string GoogleRevokeEndpoint = "https://oauth2.googleapis.com/revoke";
    private const string GoogleUserInfoEndpoint = "https://www.googleapis.com/oauth2/v2/userinfo";
    private const string GmailApiBase = "https://gmail.googleapis.com/gmail/v1/users/me";
    private const string DriveApiBase = "https://www.googleapis.com/drive/v3";
    private const string SheetsApiBase = "https://sheets.googleapis.com/v4/spreadsheets";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static readonly string[] Scopes =
    {
        "https://www.googleapis.com/auth/gmail.readonly",
        "https://www.googleapis.com/auth/gmail.compose",
        "https://www.googleapis.com/auth/drive.readonly",
        "https://www.googleapis.com/auth/spreadsheets",
        "openid",
        "email",
        "profile"
    };

    private static readonly HashSet<string> BlockedGroupAddresses = new(StringComparer.OrdinalIgnoreCase)
    {
        "ogrenci@fsm.edu.tr",
        "oidb@fsm.edu.tr",
        "ogrenciisleri@fsm.edu.tr",
        "ogrenci.isleri@fsm.edu.tr"
    };

    private readonly SettingsService _settings;
    private readonly KvkkMaskingService _kvkk;
    private readonly string _attachmentsTempDir;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _sheetLock = new(1, 1);
    private string _resolvedLockSheetTab = "";

    private string _lastHistoryId = "";
    private CancellationTokenSource? _pollCts;

    public event Action<string, int>? NewMailDetected;

    public GoogleWorkspaceService(SettingsService settings, KvkkMaskingService kvkk)
    {
        _settings = settings;
        _kvkk = kvkk;
        _attachmentsTempDir = Path.Combine(settings.AppDataDir, "MailAttachments");
        Directory.CreateDirectory(_attachmentsTempDir);
    }

    public void ClearTempAttachments()
    {
        try
        {
            if (Directory.Exists(_attachmentsTempDir))
            {
                foreach (var dir in Directory.GetDirectories(_attachmentsTempDir))
                    try { Directory.Delete(dir, true); } catch { }
                foreach (var file in Directory.GetFiles(_attachmentsTempDir))
                    try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    public bool IsConnected => _settings.HasOAuthSession();

    // =========================================================================
    // 1. OAuth 2.0 Loopback + PKCE (S256) Login (@fsm.edu.tr Internal Only)
    // =========================================================================

    public async Task<(bool Ok, string Message, string Email, string Name)> SignInInteractiveAsync(CancellationToken ct = default)
    {
        if (!BuildConfig.HasOAuthCredentials)
        {
            return (false,
                "Kurumsal OAuth istemci kimliği bu derlemede tanımlı değil. Lütfen yetkili kurulum paketini kullanın veya .env.local ayarlayın.",
                "", "");
        }

        int port = FindFreeLoopbackPort();
        string redirectUri = $"http://127.0.0.1:{port}/";
        string state = GenerateCryptoToken(24);
        string codeVerifier = GenerateCryptoToken(48);
        string codeChallenge = EncodeBase64Url(SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier)));

        string authUrl = $"{GoogleAuthEndpoint}" +
            $"?client_id={Uri.EscapeDataString(BuildConfig.OAuthClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
            $"&response_type=code" +
            $"&scope={Uri.EscapeDataString(string.Join(" ", Scopes))}" +
            $"&access_type=offline" +
            $"&prompt=consent" +
            $"&hd={Uri.EscapeDataString(BuildConfig.CorporateDomain)}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        try
        {
            Process.Start(new ProcessStartInfo { FileName = authUrl, UseShellExecute = true });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

            var contextTask = listener.GetContextAsync();
            var completed = await Task.WhenAny(contextTask, Task.Delay(Timeout.Infinite, timeoutCts.Token));
            if (completed != contextTask)
                return (false, "Oturum açma zaman aşımına uğradı (3 dakika). Lütfen tekrar deneyin.", "", "");

            var httpCtx = await contextTask;
            var query = httpCtx.Request.QueryString;
            var returnedState = query["state"] ?? "";
            var code = query["code"] ?? "";
            var err = query["error"] ?? "";

            string htmlResp = string.IsNullOrEmpty(err) && !string.IsNullOrEmpty(code)
                ? "<!doctype html><html lang='tr'><head><meta charset='utf-8'><title>FSMVÜ Oturum Açıldı</title></head><body style='font-family:Segoe UI,sans-serif;text-align:center;padding:48px;background:#f5f8fa;color:#02141C;'><h2 style='color:#006580;'>✓ FSMVÜ Kurumsal Oturumu Doğrulandı</h2><p>Bu sekmeyi kapatıp <b>FSMVÜ Mevzuat Asistanı</b> uygulamasına dönebilirsiniz.</p></body></html>"
                : $"<!doctype html><html lang='tr'><head><meta charset='utf-8'><title>Oturum İptal</title></head><body style='font-family:Segoe UI,sans-serif;text-align:center;padding:48px;color:#b42318;'><h2>Oturum Açılamadı</h2><p>{WebUtility.HtmlEncode(err)}</p></body></html>";

            var respBytes = Encoding.UTF8.GetBytes(htmlResp);
            httpCtx.Response.ContentType = "text/html; charset=utf-8";
            httpCtx.Response.ContentLength64 = respBytes.Length;
            await httpCtx.Response.OutputStream.WriteAsync(respBytes, ct);
            httpCtx.Response.Close();

            if (!string.IsNullOrEmpty(err))
                return (false, $"Kurumsal oturum açma iptal edildi: {err}", "", "");
            bool stateOk = !string.IsNullOrEmpty(returnedState) &&
                           CryptographicOperations.FixedTimeEquals(
                               Encoding.UTF8.GetBytes(returnedState),
                               Encoding.UTF8.GetBytes(state));
            if (!stateOk || string.IsNullOrEmpty(code))
                return (false, "Kurumsal oturum güvenlik doğrulaması uyuşmadı. Lütfen tekrar deneyin.", "", "");

            // Exchange authorization code for access + refresh tokens
            var form = new Dictionary<string, string>
            {
                ["code"] = code,
                ["client_id"] = BuildConfig.OAuthClientId,
                ["client_secret"] = BuildConfig.OAuthClientSecret,
                ["redirect_uri"] = redirectUri,
                ["grant_type"] = "authorization_code",
                ["code_verifier"] = codeVerifier
            };

            using var tokenResp = await Http.PostAsync(GoogleTokenEndpoint, new FormUrlEncodedContent(form), ct);
            var tokenJson = await tokenResp.Content.ReadAsStringAsync(ct);
            if (!tokenResp.IsSuccessStatusCode)
                return (false, $"Kurumsal oturum doğrulaması başarısız oldu (HTTP {(int)tokenResp.StatusCode}).", "", "");

            using var doc = JsonDocument.Parse(tokenJson);
            var root = doc.RootElement;
            string accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() ?? "" : "";
            string refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
            int expiresIn = root.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3500;

            if (string.IsNullOrWhiteSpace(accessToken))
                return (false, "Google erişim anahtarı döndürmedi.", "", "");

            // Verify identity and strictly enforce @fsm.edu.tr domain
            var (email, displayName) = await FetchUserInfoAsync(accessToken, ct);
            if (string.IsNullOrWhiteSpace(email) || !email.EndsWith("@" + BuildConfig.CorporateDomain, StringComparison.OrdinalIgnoreCase))
            {
                return (false,
                    $"Yalnızca kurumsal @{BuildConfig.CorporateDomain} hesapları kabul edilir (seçilen hesap: {email}).",
                    "", "");
            }

            _settings.SetOAuthTokens(
                accessToken,
                refreshToken,
                DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 120)),
                email,
                displayName);

            return (true, $"{email} kurumsal hesabı başarıyla bağlandı.", email, displayName);
        }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    public void SignOut()
    {
        StopLiveListener();
        var revokeToken = _settings.GetDecryptedOAuthRefreshToken();
        if (string.IsNullOrWhiteSpace(revokeToken))
            revokeToken = _settings.GetDecryptedOAuthAccessToken();
        if (!string.IsNullOrWhiteSpace(revokeToken))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Http.PostAsync(GoogleRevokeEndpoint,
                        new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = revokeToken }));
                }
                catch { }
            });
        }
        _lastHistoryId = "";
        _resolvedLockSheetTab = "";
        _settings.ClearOAuthTokens();
        ClearTempAttachments();
    }

    public async Task<string?> GetValidAccessTokenAsync(CancellationToken ct = default)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            var currentToken = _settings.GetDecryptedOAuthAccessToken();
            if (!string.IsNullOrWhiteSpace(currentToken) &&
                DateTime.TryParse(_settings.Current.OAuthAccessTokenExpiresUtc, null, DateTimeStyles.RoundtripKind, out var expUtc) &&
                expUtc > DateTime.UtcNow.AddMinutes(1))
            {
                return currentToken;
            }

            var refreshToken = _settings.GetDecryptedOAuthRefreshToken();
            if (string.IsNullOrWhiteSpace(refreshToken) || !BuildConfig.HasOAuthCredentials)
                return string.IsNullOrWhiteSpace(currentToken) ? null : currentToken;

            var form = new Dictionary<string, string>
            {
                ["client_id"] = BuildConfig.OAuthClientId,
                ["client_secret"] = BuildConfig.OAuthClientSecret,
                ["refresh_token"] = refreshToken,
                ["grant_type"] = "refresh_token"
            };

            using var resp = await Http.PostAsync(GoogleTokenEndpoint, new FormUrlEncodedContent(form), ct);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string newAccess = root.TryGetProperty("access_token", out var at) ? at.GetString() ?? "" : "";
            int expiresIn = root.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3500;
            if (string.IsNullOrWhiteSpace(newAccess)) return null;

            _settings.SetOAuthTokens(
                newAccess,
                null,
                DateTime.UtcNow.AddSeconds(Math.Max(60, expiresIn - 120)),
                null,
                null);
            return newAccess;
        }
        catch
        {
            return null;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<(string Email, string Name)> FetchUserInfoAsync(string accessToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, GoogleUserInfoEndpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return ("", "");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        string email = root.TryGetProperty("email", out var em) ? em.GetString() ?? "" : "";
        string name = root.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
        return (email, name);
    }

    // =========================================================================
    // 2. Shared Drive v3 Sync (supportsAllDrives=true & includeItemsFromAllDrives=true)
    // =========================================================================

    public async Task<SharedDriveSyncResultDto> SyncSharedDriveSystemAsync(
        AnnouncementSyncService announcements,
        KnowledgeBaseService kb,
        CancellationToken ct = default)
    {
        var result = new SharedDriveSyncResultDto();
        var token = await GetValidAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(token))
        {
            result.Message = "Ortak Drive senkronizasyonu için @fsm.edu.tr oturumu gerekli.";
            return result;
        }

        var notes = new List<string>();

        // A) team-config.json -> DPAPI SharedEncryptedApiKey (+ optional key pool) + models (isolated try/catch)
        try
        {
            var teamConfigJson = await DownloadSharedDriveFileTextAsync(token, BuildConfig.DefaultSystemJsonFolderId, "team-config.json", ct);
            if (!string.IsNullOrWhiteSpace(teamConfigJson))
            {
                using var doc = JsonDocument.Parse(teamConfigJson);
                var root = doc.RootElement;
                string primaryKey = "";
                if (root.TryGetProperty("gemini_api_key", out var gk))
                {
                    var keyVal = (gk.GetString() ?? "").Trim();
                    if (!string.IsNullOrWhiteSpace(keyVal) && !keyVal.Contains("BURAYA_"))
                        primaryKey = keyVal;
                }
                var poolKeys = new List<string>();
                if (root.TryGetProperty("gemini_api_keys", out var gpool) && gpool.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in gpool.EnumerateArray())
                    {
                        var kv = (el.GetString() ?? "").Trim();
                        if (!string.IsNullOrWhiteSpace(kv) && !kv.Contains("BURAYA_"))
                            poolKeys.Add(kv);
                    }
                }
                if (!string.IsNullOrWhiteSpace(primaryKey) || poolKeys.Count > 0)
                {
                    _settings.SetSharedApiKey(string.IsNullOrWhiteSpace(primaryKey) ? poolKeys[0] : primaryKey, poolKeys);
                    if (_settings.Current.AiProvider == "local")
                    {
                        _settings.Current.AiProvider = "gemini";
                        _settings.Save(_settings.Current);
                    }
                }
                if (root.TryGetProperty("primary_model", out var pm) && !string.IsNullOrWhiteSpace(pm.GetString()))
                    _settings.Current.GeminiModel = pm.GetString()!.Trim();
                if (root.TryGetProperty("fallback_model", out var fm) && !string.IsNullOrWhiteSpace(fm.GetString()))
                    _settings.Current.FallbackGeminiModel = fm.GetString()!.Trim();
                if (root.TryGetProperty("shared_notebooklm_url", out var nb) && !string.IsNullOrWhiteSpace(nb.GetString()))
                    _settings.Current.NotebookUrl = nb.GetString()!.Trim();

                result.TeamConfigLoaded = true;
            }
        }
        catch (Exception ex) { notes.Add($"team-config uyarısı: {ex.Message}"); }

        // B) guncel_duyurular.json (7/24 scraper output — isolated try/catch)
        try
        {
            var annJson = await DownloadSharedDriveFileTextAsync(token, BuildConfig.DefaultSystemJsonFolderId, "guncel_duyurular.json", ct);
            if (!string.IsNullOrWhiteSpace(annJson))
            {
                int imported = announcements.ImportFromSharedDriveJson(annJson);
                result.AnnouncementsLoaded = imported > 0;
                result.AnnouncementsCount = imported;
            }
        }
        catch (Exception ex) { notes.Add($"duyuru uyarısı: {ex.Message}"); }

        // C) verified_faq_cache.json (Golden Q&A cache — isolated try/catch)
        try
        {
            var faqJson = await DownloadSharedDriveFileTextAsync(token, BuildConfig.DefaultSystemJsonFolderId, "verified_faq_cache.json", ct);
            if (!string.IsNullOrWhiteSpace(faqJson))
            {
                int count = kb.ImportVerifiedFaqCacheJson(faqJson);
                result.FaqCacheLoaded = count > 0;
                result.FaqCacheCount = count;
            }
        }
        catch (Exception ex) { notes.Add($"hazır cevap uyarısı: {ex.Message}"); }

        result.SyncedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        _settings.Current.SharedDriveLastSyncAt = result.SyncedAt;
        _settings.Save(_settings.Current);

        result.Success = result.TeamConfigLoaded || result.AnnouncementsLoaded || result.FaqCacheLoaded || notes.Count == 0;
        result.Message = $"Ortak Drive eşitlendi ({(result.TeamConfigLoaded ? "Kurum yapılandırması ✓, " : "")}{(result.AnnouncementsLoaded ? $"{result.AnnouncementsCount} duyuru ✓" : "Yerel önbellek aktif")}).";
        return result;
    }

    private async Task<string?> DownloadSharedDriveFileTextAsync(string accessToken, string folderId, string fileName, CancellationToken ct)
    {
        var escaped = fileName.Replace("'", "\\'");
        var q = $"'{folderId}' in parents and name = '{escaped}' and trashed = false";
        var listUrl = $"{DriveApiBase}/files" +
            $"?q={Uri.EscapeDataString(q)}" +
            "&fields=files(id,name,modifiedTime)" +
            "&supportsAllDrives=true" +
            "&includeItemsFromAllDrives=true" +
            "&corpora=allDrives" +
            "&pageSize=1";

        using var listReq = new HttpRequestMessage(HttpMethod.Get, listUrl);
        listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var listResp = await Http.SendAsync(listReq, ct);
        if (!listResp.IsSuccessStatusCode) return null;

        using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct));
        if (!listDoc.RootElement.TryGetProperty("files", out var files) || files.GetArrayLength() == 0)
            return null;

        var fileId = files[0].GetProperty("id").GetString();
        if (string.IsNullOrWhiteSpace(fileId)) return null;

        var dlUrl = $"{DriveApiBase}/files/{Uri.EscapeDataString(fileId)}?alt=media&supportsAllDrives=true";
        using var dlReq = new HttpRequestMessage(HttpMethod.Get, dlUrl);
        dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var dlResp = await Http.SendAsync(dlReq, ct);
        if (!dlResp.IsSuccessStatusCode) return null;
        return await dlResp.Content.ReadAsStringAsync(ct);
    }

    // =========================================================================
    // 3. Gmail API v1: Inbox/Drafts/Sent + historyId Delta (404 Safe) + Base64Url Attachments + Group Guard
    // =========================================================================

    public async Task<(bool Ok, string Message, List<EmailMessageDto> Messages, int UnreadCount)> FetchMessagesAsync(
        string folderKey = "inbox",
        int limit = 30,
        CancellationToken ct = default)
    {
        var token = await GetValidAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(token))
            return (false, "Kurumsal @fsm.edu.tr oturumu açık değil. Lütfen '@fsm.edu.tr ile Giriş Yap' düğmesine basın.", new(), 0);

        try
        {
            string label = folderKey.ToLowerInvariant() switch
            {
                "sent" => "SENT",
                "drafts" => "DRAFT",
                _ => "INBOX"
            };

            // Fetch current profile historyId on inbox load for delta listening
            if (label == "INBOX")
            {
                await RefreshCurrentHistoryIdAsync(token, ct);
            }

            var listUrl = $"{GmailApiBase}/messages?labelIds={label}&maxResults={Math.Clamp(limit, 5, 45)}";
            using var listReq = new HttpRequestMessage(HttpMethod.Get, listUrl);
            listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var listResp = await Http.SendAsync(listReq, ct);
            if (!listResp.IsSuccessStatusCode)
                return (false, $"Gmail API erişim hatası (HTTP {(int)listResp.StatusCode}).", new(), 0);

            using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct));
            if (!listDoc.RootElement.TryGetProperty("messages", out var msgArr) || msgArr.GetArrayLength() == 0)
                return (true, "Bu klasörde ileti bulunamadı.", new(), 0);

            var ids = new List<string>();
            foreach (var item in msgArr.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl) && !string.IsNullOrEmpty(idEl.GetString()))
                    ids.Add(idEl.GetString()!);
            }

            // Fetch active 10-staff collision locks in parallel (zero PII!)
            var locksTask = FetchActiveThreadLocksAsync(token, ct);

            // Fetch full messages with bounded parallelism (6 concurrent)
            var sem = new SemaphoreSlim(6);
            var tasks = ids.Select(async id =>
            {
                await sem.WaitAsync(ct);
                try { return await FetchSingleMessageDetailAsync(token, id, folderKey, ct); }
                finally { sem.Release(); }
            }).ToArray();

            var detailed = await Task.WhenAll(tasks);
            var locks = await locksTask;

            var messages = detailed
                .Where(m => m != null)
                .Select(m => m!)
                .OrderByDescending(m => m.DateIso)
                .ToList();

            foreach (var m in messages)
            {
                if (locks.TryGetValue(m.ThreadIdHash, out var lk))
                {
                    m.LockStatus = lk.Status;
                    m.LockedByName = lk.StaffName;
                    m.LockedByEmail = lk.StaffEmail;
                }
            }

            int unread = messages.Count(m => m.IsUnread);
            return (true, $"{messages.Count} ileti yüklendi.", messages, unread);
        }
        catch (Exception ex)
        {
            return (false, $"E-postalar yüklenemedi: {ex.Message}", new(), 0);
        }
    }

    private async Task<EmailMessageDto?> FetchSingleMessageDetailAsync(string token, string messageId, string folderKey, CancellationToken ct)
    {
        var url = $"{GmailApiBase}/messages/{Uri.EscapeDataString(messageId)}?format=full";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;

        string id = root.GetProperty("id").GetString() ?? "";
        string threadId = root.TryGetProperty("threadId", out var tid) ? tid.GetString() ?? id : id;
        string snippet = root.TryGetProperty("snippet", out var sn) ? WebUtility.HtmlDecode(sn.GetString() ?? "") : "";
        bool isUnread = root.TryGetProperty("labelIds", out var lbls) &&
            lbls.EnumerateArray().Any(l => string.Equals(l.GetString(), "UNREAD", StringComparison.OrdinalIgnoreCase));

        long internalDateMs = 0;
        if (root.TryGetProperty("internalDate", out var idate) && long.TryParse(idate.GetString(), out var parsedMs))
            internalDateMs = parsedMs;
        var dtLocal = internalDateMs > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(internalDateMs).ToLocalTime()
            : DateTimeOffset.Now;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var attachments = new List<EmailAttachmentDto>();
        var plainParts = new List<string>();
        var htmlParts = new List<string>();

        if (root.TryGetProperty("payload", out var payload))
        {
            if (payload.TryGetProperty("headers", out var hdrs))
            {
                foreach (var h in hdrs.EnumerateArray())
                {
                    var name = h.TryGetProperty("name", out var hn) ? hn.GetString() ?? "" : "";
                    var val = h.TryGetProperty("value", out var hv) ? hv.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(name) && !headers.ContainsKey(name))
                        headers[name] = val;
                }
            }
            WalkGmailParts(payload, plainParts, htmlParts, attachments);
        }

        string rawFrom = headers.GetValueOrDefault("From", "");
        var (fromName, fromAddr) = ParseMailboxHeader(rawFrom);
        var (_, replyToAddr) = ParseMailboxHeader(headers.GetValueOrDefault("Reply-To", ""));
        var (_, origSenderAddr) = ParseMailboxHeader(headers.GetValueOrDefault("X-Original-Sender", ""));
        string subject = headers.GetValueOrDefault("Subject", "(Konusuz)");
        string toDisplay = headers.GetValueOrDefault("To", "");
        string rfcMessageId = headers.GetValueOrDefault("Message-ID", "");

        string bodyText = string.Join("\n", plainParts).Trim();
        string htmlBody = string.Join("\n", htmlParts).Trim();
        if (string.IsNullOrWhiteSpace(bodyText) && !string.IsNullOrWhiteSpace(htmlBody))
            bodyText = StripHtmlToPlain(htmlBody);
        if (string.IsNullOrWhiteSpace(bodyText))
            bodyText = snippet;

        // Rule 2c: Group Forward ("via Ogrenci Isleri") Hard Guard
        var (safeRecipient, isGroupFwd, groupWarning) = ResolveSafeReplyRecipient(
            rawFrom, fromAddr, replyToAddr, origSenderAddr, bodyText);

        bool isSystemAlert = IsSystemSecurityNotification(fromName, fromAddr, subject);
        string category = ClassifySingleCategory(subject, bodyText, isSystemAlert);

        return new EmailMessageDto
        {
            Uid = id,
            ThreadId = threadId,
            ThreadIdHash = ComputeSha256Hex(threadId),
            FolderKey = folderKey,
            FromName = string.IsNullOrWhiteSpace(fromName) ? fromAddr : fromName,
            FromAddress = fromAddr,
            ReplyToAddress = replyToAddr,
            OriginalSenderAddress = origSenderAddr,
            SafeReplyRecipient = safeRecipient,
            IsGroupForwarded = isGroupFwd,
            GroupWarning = groupWarning,
            IsSystemNotification = isSystemAlert,
            ToDisplay = toDisplay,
            Subject = subject,
            DateDisplay = dtLocal.ToString("dd.MM.yyyy HH:mm"),
            DateIso = dtLocal.ToString("yyyy-MM-ddTHH:mm:ss"),
            Preview = snippet.Length > 180 ? snippet[..180] + "..." : snippet,
            BodyText = bodyText,
            HtmlBody = htmlBody,
            Category = category,
            IsUnread = isUnread,
            MessageId = rfcMessageId,
            Attachments = attachments
        };
    }

    private static void WalkGmailParts(
        JsonElement part,
        List<string> plainParts,
        List<string> htmlParts,
        List<EmailAttachmentDto> attachments)
    {
        string mime = part.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "" : "";
        string fileName = part.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";

        if (part.TryGetProperty("body", out var body))
        {
            string attId = body.TryGetProperty("attachmentId", out var aid) ? aid.GetString() ?? "" : "";
            long size = body.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
            string data = body.TryGetProperty("data", out var dt) ? dt.GetString() ?? "" : "";

            if (!string.IsNullOrWhiteSpace(fileName) && string.IsNullOrWhiteSpace(attId) && !string.IsNullOrWhiteSpace(data))
            {
                attId = "inline:" + data;
            }
            if (!string.IsNullOrWhiteSpace(fileName) && (!string.IsNullOrWhiteSpace(attId) || size > 0))
            {
                attachments.Add(new EmailAttachmentDto
                {
                    Index = attachments.Count,
                    AttachmentId = attId,
                    FileName = fileName,
                    ContentType = mime,
                    Extension = Path.GetExtension(fileName).ToLowerInvariant(),
                    SizeBytes = size
                });
            }
            else if (!string.IsNullOrWhiteSpace(data))
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(DecodeBase64Url(data));
                    if (mime.Equals("text/plain", StringComparison.OrdinalIgnoreCase))
                        plainParts.Add(decoded);
                    else if (mime.Equals("text/html", StringComparison.OrdinalIgnoreCase))
                        htmlParts.Add(decoded);
                }
                catch { }
            }
        }

        if (part.TryGetProperty("parts", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
                WalkGmailParts(child, plainParts, htmlParts, attachments);
        }
    }

    /// <summary>
    /// Rule 2b: Exact Gmail Base64Url decoder ('-' -> '+', '_' -> '/', proper '=' padding).
    /// Prevents FormatException when downloading PDF/XLSX/DOCX attachments from Gmail API!
    /// </summary>
    public static byte[] DecodeBase64Url(string base64Url)
    {
        if (string.IsNullOrWhiteSpace(base64Url)) return Array.Empty<byte>();
        string s = base64Url.Trim().Replace('-', '+').Replace('_', '/');
        int mod = s.Length % 4;
        if (mod == 2) s += "==";
        else if (mod == 3) s += "=";
        else if (mod == 1) throw new FormatException("Geçersiz Base64Url uzunluğu.");
        return Convert.FromBase64String(s);
    }

    public static string EncodeBase64Url(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>
    /// Downloads a Gmail attachment using Base64Url decoding to local MailAttachments folder for native opening/analysis.
    /// </summary>
    public async Task<(bool Ok, string FilePath, string Message)> DownloadAttachmentAsync(
        string messageId,
        string attachmentId,
        string fileName,
        CancellationToken ct = default)
    {
        var token = await GetValidAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(token))
            return (false, "", "Oturum kapalı.");

        try
        {
            byte[] bytes;
            string uniquePrefix;
            if (!string.IsNullOrWhiteSpace(attachmentId) && attachmentId.StartsWith("inline:", StringComparison.Ordinal))
            {
                bytes = DecodeBase64Url(attachmentId["inline:".Length..]);
                uniquePrefix = "inline";
            }
            else
            {
                var url = $"{GmailApiBase}/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(attachmentId)}";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, "", $"Ek indirilemedi (HTTP {(int)resp.StatusCode}).");

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var data = doc.RootElement.TryGetProperty("data", out var d) ? d.GetString() ?? "" : "";
                bytes = DecodeBase64Url(data);
                uniquePrefix = ComputeSha256Hex(attachmentId)[..6];
            }

            var safeName = Regex.Replace(Path.GetFileName(fileName), @"[<>:""/\\|?*]", "_");
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "ek_dosya.bin";
            var folder = Path.Combine(_attachmentsTempDir, Regex.Replace(messageId, @"[^a-zA-Z0-9_-]", ""));
            Directory.CreateDirectory(folder);
            var outPath = Path.Combine(folder, $"{uniquePrefix}_{safeName}");
            await File.WriteAllBytesAsync(outPath, bytes, ct);
            return (true, outPath, $"{safeName} indirildi ({Math.Max(1, bytes.Length / 1024)} KB).");
        }
        catch (Exception ex)
        {
            return (false, "", $"Ek açılırken hata: {ex.Message}");
        }
    }

    /// <summary>
    /// Rule 2c: Group Forward ("via Ogrenci Isleri") Recipient Hard Guard.
    /// Never allows drafting a reply to ogrenci@fsm.edu.tr / oidb@fsm.edu.tr group list!
    /// </summary>
    public static (string SafeRecipient, bool IsGroupForwarded, string Warning) ResolveSafeReplyRecipient(
        string rawFromHeader,
        string fromAddress,
        string replyToAddress,
        string originalSenderAddress,
        string bodyText)
    {
        bool looksGroup = rawFromHeader.Contains(" via ", StringComparison.OrdinalIgnoreCase) ||
                          BlockedGroupAddresses.Contains(fromAddress);

        bool IsValidDirect(string addr) =>
            !string.IsNullOrWhiteSpace(addr) &&
            addr.Contains('@') &&
            !BlockedGroupAddresses.Contains(addr.Trim());

        if (!looksGroup && IsValidDirect(fromAddress))
            return (fromAddress.Trim(), false, "");

        // Priority order when forwarded through Google Group ("via Ogrenci Isleri"):
        // 1) Reply-To (if not group address), 2) X-Original-Sender, 3) @stu.fsm.edu.tr in body, 4) non-group email in body
        if (IsValidDirect(replyToAddress))
        {
            return (replyToAddress.Trim(), true,
                $"🛡️ Grup Koruması Aktif: Bu ileti grup yönlendirmesiyle geldi. Yanıt alıcısı grup listesi yerine gerçek gönderen ({replyToAddress.Trim()}) olarak kilitlendi.");
        }
        if (IsValidDirect(originalSenderAddress))
        {
            return (originalSenderAddress.Trim(), true,
                $"🛡️ Grup Koruması Aktif: Yanıt alıcısı grup listesi yerine gerçek gönderen ({originalSenderAddress.Trim()}) olarak kilitlendi.");
        }

        // Extract student @stu.fsm.edu.tr address from body
        var stuMatch = Regex.Match(bodyText ?? "", @"\b[A-Za-z0-9._%+\-]+@stu\.fsm\.edu\.tr\b", RegexOptions.IgnoreCase);
        if (stuMatch.Success)
        {
            return (stuMatch.Value, true,
                $"🛡️ Grup Koruması Aktif: Grup listesine toplu yanıt engellendi; ileti içindeki öğrenci adresi ({stuMatch.Value}) alıcı seçildi.");
        }

        var anyEmail = Regex.Matches(bodyText ?? "", @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")
            .Select(m => m.Value)
            .FirstOrDefault(IsValidDirect);

        if (!string.IsNullOrWhiteSpace(anyEmail))
        {
            return (anyEmail, true,
                $"🛡️ Grup Koruması Aktif: Grup listesine toplu yanıt engellendi; gerçek alıcı ({anyEmail}) seçildi.");
        }

        return ("", true,
            "⛔ Grup Koruması: Bu ileti 'ogrenci@fsm.edu.tr' grubundan yönlendirilmiş ancak gerçek öğrenci e-postası başlıklarda bulunamadı. Taslak alıcı boş bırakılarak grup listesine yanlış gönderim engellendi.");
    }

    /// <summary>
    /// Rule 2: DRAFT-ONLY Gmail API Integration (ZERO direct external send!).
    /// Enforces OutboundPlaceholderGuard + Group Recipient Guard + Parametric FSMVÜ Corporate HTML Signature,
    /// saves draft into the exact Gmail thread, marks thread as DRAFTED in 10-staff lock sheet,
    /// and returns official Webmail URL for human review & final click.
    /// </summary>
    public async Task<GmailDraftCreatedDto> CreateGmailDraftAsync(
        string toAddress,
        string subject,
        string plainBody,
        string threadId = "",
        string inReplyToMessageId = "",
        string? customHtmlSignature = null,
        CancellationToken ct = default)
    {
        // 1) OutboundPlaceholderGuard: block unresolved [AD_SOYAD_1], [TC_KIMLIK], XXXXX tokens!
        var guard = _kvkk.CheckOutboundGuard(plainBody + "\n" + subject);
        if (!guard.IsClean)
        {
            return new GmailDraftCreatedDto
            {
                Success = false,
                BlockedPlaceholders = guard.UnresolvedTokens,
                Message = guard.WarningMessage
            };
        }

        // 2) Hard block group list addresses across ALL parsed recipients (prevents "Name <ogrenci@fsm.edu.tr>" bypass!)
        var cleanTo = (toAddress ?? "").Trim();
        InternetAddressList? parsedRecipients = null;
        if (!string.IsNullOrWhiteSpace(cleanTo))
        {
            if (!InternetAddressList.TryParse(cleanTo, out parsedRecipients) || !parsedRecipients.Mailboxes.Any())
            {
                return new GmailDraftCreatedDto
                {
                    Success = false,
                    Message = $"Geçersiz alıcı e-posta adresi: '{cleanTo}'. Lütfen geçerli bir e-posta adresi girin."
                };
            }
            foreach (var mb in parsedRecipients.Mailboxes)
            {
                if (BlockedGroupAddresses.Contains((mb.Address ?? "").Trim()))
                {
                    return new GmailDraftCreatedDto
                    {
                        Success = false,
                        Message = $"⛔ Grup Koruması: '{mb.Address}' birim grup adresidir; toplu yanıt riskini önlemek için bu adrese taslak oluşturulamaz. Lütfen öğrencinin kişisel/@stu.fsm.edu.tr adresini girin."
                    };
                }
            }
        }

        var token = await GetValidAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(token))
            return new GmailDraftCreatedDto { Success = false, Message = "Kurumsal @fsm.edu.tr oturumu açık değil." };

        try
        {
            var mime = new MimeMessage();
            var senderEmail = _settings.Current.OAuthUserEmail;
            var senderName = _settings.Current.StaffSignature.FullName;
            if (string.IsNullOrWhiteSpace(senderName)) senderName = _settings.Current.OAuthUserName;
            if (!string.IsNullOrWhiteSpace(senderEmail))
                mime.From.Add(new MailboxAddress(senderName, senderEmail));

            if (parsedRecipients != null)
            {
                foreach (var addr in parsedRecipients)
                    mime.To.Add(addr);
            }

            mime.Subject = string.IsNullOrWhiteSpace(subject) ? "FSMVÜ Öğrenci İşleri Yanıtı" : subject.Trim();

            if (!string.IsNullOrWhiteSpace(inReplyToMessageId))
            {
                mime.InReplyTo = inReplyToMessageId.Trim();
                mime.References.Add(inReplyToMessageId.Trim());
            }

            var builder = new BodyBuilder();
            string sigHtml = !string.IsNullOrWhiteSpace(customHtmlSignature)
                ? customHtmlSignature
                : ResolveEffectiveSignatureHtml(builder);
            string sigPlain = ResolveEffectiveSignaturePlain();

            builder.TextBody = string.IsNullOrWhiteSpace(sigPlain) ? plainBody : $"{plainBody}\n\n{sigPlain}";
            builder.HtmlBody = $"<div style=\"font-family:'Segoe UI',Arial,sans-serif;font-size:14px;line-height:1.6;color:#102A36;\">{ConvertPlainToSafeHtml(plainBody)}</div>" +
                               (string.IsNullOrWhiteSpace(sigHtml) ? "" : $"<br/>{sigHtml}");
            mime.Body = builder.ToMessageBody();

            using var ms = new MemoryStream();
            await mime.WriteToAsync(ms, ct);
            var rawBase64Url = EncodeBase64Url(ms.ToArray());

            var draftPayload = new Dictionary<string, object>
            {
                ["message"] = string.IsNullOrWhiteSpace(threadId)
                    ? new Dictionary<string, object> { ["raw"] = rawBase64Url }
                    : new Dictionary<string, object> { ["raw"] = rawBase64Url, ["threadId"] = threadId }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{GmailApiBase}/drafts");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(JsonSerializer.Serialize(draftPayload), Encoding.UTF8, "application/json");

            using var resp = await Http.SendAsync(req, ct);
            var respJson = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                return new GmailDraftCreatedDto
                {
                    Success = false,
                    Message = $"Gmail Taslağı oluşturulamadı (HTTP {(int)resp.StatusCode})."
                };
            }

            using var doc = JsonDocument.Parse(respJson);
            string draftId = doc.RootElement.TryGetProperty("id", out var did) ? did.GetString() ?? "" : "";
            string resThreadId = threadId;
            if (doc.RootElement.TryGetProperty("message", out var msgEl) && msgEl.TryGetProperty("threadId", out var tidEl))
                resThreadId = tidEl.GetString() ?? threadId;

            // Record DRAFTED status in 10-staff Google Sheet lock table (zero PII!)
            if (!string.IsNullOrWhiteSpace(resThreadId))
                _ = UpsertThreadLockAsync(ComputeSha256Hex(resThreadId), "drafted", ct);

            var authQuery = string.IsNullOrWhiteSpace(senderEmail) ? "" : $"?authuser={Uri.EscapeDataString(senderEmail)}";
            string webmailUrl = !string.IsNullOrWhiteSpace(resThreadId)
                ? $"https://mail.google.com/mail/{authQuery}#drafts/{resThreadId}"
                : $"https://mail.google.com/mail/{authQuery}#drafts";

            return new GmailDraftCreatedDto
            {
                Success = true,
                DraftId = draftId,
                ThreadId = resThreadId,
                WebmailUrl = webmailUrl,
                Recipient = cleanTo,
                Subject = mime.Subject,
                Message = "Yanıt kurumsal imzanızla Gmail Taslaklar klasörüne kaydedildi. Son kontrol ve gönderim için Webmail açılıyor."
            };
        }
        catch (Exception ex)
        {
            return new GmailDraftCreatedDto { Success = false, Message = $"Taslak oluşturma hatası: {ex.Message}" };
        }
    }

    /// <summary>
    /// Rule 2a: 15-second live Gmail historyId delta listener with graceful HTTP 404 expired-historyId fallback!
    /// </summary>
    public void StartLiveListener()
    {
        StopLiveListener();
        if (!IsConnected) return;

        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), token);
                    if (token.IsCancellationRequested || !IsConnected) break;
                    int added = await PollHistoryDeltaSafeAsync(token);
                    if (added > 0)
                        NewMailDetected?.Invoke("Yeni e-posta geldi!", added);
                    else if (added < 0)
                        NewMailDetected?.Invoke("Gelen kutusu eşitlendi.", 1);
                }
                catch (OperationCanceledException) { break; }
                catch { /* transient network hiccup - retry next tick */ }
            }
        }, token);
    }

    public void StopLiveListener()
    {
        try { _pollCts?.Cancel(); _pollCts?.Dispose(); } catch { }
        _pollCts = null;
    }

    public async Task<int> PollHistoryDeltaSafeAsync(CancellationToken ct = default)
    {
        var accessToken = await GetValidAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(accessToken)) return 0;

        if (string.IsNullOrWhiteSpace(_lastHistoryId))
        {
            await RefreshCurrentHistoryIdAsync(accessToken, ct);
            return 0;
        }

        var url = $"{GmailApiBase}/history?startHistoryId={Uri.EscapeDataString(_lastHistoryId)}&historyTypes=messageAdded&labelId=INBOX";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var resp = await Http.SendAsync(req, ct);

        // Rule 2a: Expired historyId (e.g. PC was off for several days) -> HTTP 404 -> graceful reset & trigger UI refresh!
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            await FallbackResetHistoryIdViaMessagesListAsync(accessToken, ct);
            return -1;
        }

        if (!resp.IsSuccessStatusCode) return 0;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("historyId", out var newHid) && !string.IsNullOrWhiteSpace(newHid.GetString()))
            _lastHistoryId = newHid.GetString()!;

        int addedCount = 0;
        if (doc.RootElement.TryGetProperty("history", out var histArr) && histArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in histArr.EnumerateArray())
            {
                if (h.TryGetProperty("messagesAdded", out var ma) && ma.ValueKind == JsonValueKind.Array)
                    addedCount += ma.GetArrayLength();
            }
        }
        return addedCount;
    }

    private async Task RefreshCurrentHistoryIdAsync(string accessToken, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{GmailApiBase}/profile");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return;
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.TryGetProperty("historyId", out var hid) && !string.IsNullOrWhiteSpace(hid.GetString()))
            _lastHistoryId = hid.GetString()!;
    }

    private async Task FallbackResetHistoryIdViaMessagesListAsync(string accessToken, CancellationToken ct)
    {
        using var listReq = new HttpRequestMessage(HttpMethod.Get, $"{GmailApiBase}/messages?labelIds=INBOX&maxResults=1");
        listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var _ = await Http.SendAsync(listReq, ct);
        await RefreshCurrentHistoryIdAsync(accessToken, ct);
    }

    // =========================================================================
    // 4. Zero-PII 10-Staff Collision Locks (Direct Google Sheets API v4 — zero Apps Script 302!)
    // =========================================================================

    private static string SanitizeSheetCell(string? val)
    {
        var s = (val ?? "").Trim();
        if (s.Length > 0 && (s[0] == '=' || s[0] == '+' || s[0] == '-' || s[0] == '@' || s[0] == '\t' || s[0] == '\r'))
            return "'" + s;
        return s;
    }

    private async Task<string> ResolveLockSheetTabNameAsync(string accessToken, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_resolvedLockSheetTab)) return _resolvedLockSheetTab;
        try
        {
            var metaUrl = $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}?fields=sheets.properties.title";
            using var req = new HttpRequestMessage(HttpMethod.Get, metaUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await Http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.TryGetProperty("sheets", out var sheets) && sheets.GetArrayLength() > 0)
                {
                    string? preferred = null;
                    string? first = null;
                    foreach (var sh in sheets.EnumerateArray())
                    {
                        var title = sh.GetProperty("properties").GetProperty("title").GetString();
                        if (string.IsNullOrWhiteSpace(title)) continue;
                        first ??= title;
                        if (title.Equals("EpostaKilitleri", StringComparison.OrdinalIgnoreCase))
                        {
                            preferred = title;
                            break;
                        }
                    }
                    _resolvedLockSheetTab = preferred ?? first ?? "Sayfa1";
                    return _resolvedLockSheetTab;
                }
            }
        }
        catch { }
        return "EpostaKilitleri";
    }

    public async Task<Dictionary<string, StaffThreadLockDto>> FetchActiveThreadLocksAsync(string? accessToken = null, CancellationToken ct = default)
    {
        var map = new Dictionary<string, StaffThreadLockDto>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(BuildConfig.DefaultLockSheetId)) return map;

        try
        {
            accessToken ??= await GetValidAccessTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(accessToken)) return map;

            var tab = await ResolveLockSheetTabNameAsync(accessToken, ct);
            var range = Uri.EscapeDataString($"'{tab}'!A1:F500");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{range}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return map;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("values", out var rows) || rows.ValueKind != JsonValueKind.Array)
                return map;

            var nowUtc = DateTime.UtcNow;
            bool firstRow = true;
            foreach (var row in rows.EnumerateArray())
            {
                if (firstRow)
                {
                    firstRow = false;
                    var firstCell = row.GetArrayLength() > 0 ? row[0].GetString() ?? "" : "";
                    if (firstCell.Equals("thread_id_hash", StringComparison.OrdinalIgnoreCase)) continue;
                }
                string Cell(int i) => i < row.GetArrayLength() ? (row[i].GetString() ?? "").Trim() : "";
                var hash = Cell(0);
                var status = Cell(1).ToUpperInvariant();
                var staffName = Cell(2);
                var staffEmail = Cell(3);
                var updatedAt = Cell(4);
                var expiresAt = Cell(5);

                if (string.IsNullOrWhiteSpace(hash) || status == "RELEASED") continue;
                if (status == "LOCKED" && DateTime.TryParse(expiresAt, null, DateTimeStyles.RoundtripKind, out var expDt) && expDt < nowUtc)
                    continue;
                if (status == "DRAFTED" && DateTime.TryParse(updatedAt, null, DateTimeStyles.RoundtripKind, out var updDt) && (nowUtc - updDt).TotalDays > 7)
                    continue;

                map[hash] = new StaffThreadLockDto
                {
                    ThreadIdHash = hash,
                    Status = status,
                    StaffName = staffName,
                    StaffEmail = staffEmail,
                    UpdatedAt = updatedAt,
                    ExpiresAt = expiresAt
                };
            }
        }
        catch { }
        return map;
    }

    public async Task<(bool Ok, bool Conflict, string Message)> UpsertThreadLockAsync(
        string threadIdHash,
        string action, // "acquire" | "drafted" | "release"
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(BuildConfig.DefaultLockSheetId) || string.IsNullOrWhiteSpace(threadIdHash))
            return (true, false, "");

        await _sheetLock.WaitAsync(ct);
        try
        {
            var token = await GetValidAccessTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(token)) return (false, false, "");

            var staffEmail = (_settings.Current.OAuthUserEmail ?? "").Trim().ToLowerInvariant();
            if (!staffEmail.EndsWith("@" + BuildConfig.CorporateDomain, StringComparison.OrdinalIgnoreCase))
                return (false, false, "");

            var staffName = string.IsNullOrWhiteSpace(_settings.Current.StaffSignature.FullName)
                ? _settings.Current.OAuthUserName
                : _settings.Current.StaffSignature.FullName;
            staffName = SanitizeSheetCell(string.IsNullOrWhiteSpace(staffName) ? "ÖİDB Personeli" : staffName);

            string safeStatus = action.ToLowerInvariant() switch
            {
                "drafted" => "DRAFTED",
                "release" => "RELEASED",
                _ => "LOCKED"
            };

            var tab = await ResolveLockSheetTabNameAsync(token, ct);
            var readRange = Uri.EscapeDataString($"'{tab}'!A1:F500");
            using var getReq = new HttpRequestMessage(HttpMethod.Get, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{readRange}");
            getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var getResp = await Http.SendAsync(getReq, ct);
            if (!getResp.IsSuccessStatusCode) return (false, false, "");

            int targetRowIndex = -1;
            int totalRows = 0;
            bool hasHeader = false;
            var nowUtc = DateTime.UtcNow;

            using (var doc = JsonDocument.Parse(await getResp.Content.ReadAsStringAsync(ct)))
            {
                if (doc.RootElement.TryGetProperty("values", out var rows) && rows.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var row in rows.EnumerateArray())
                    {
                        idx++;
                        totalRows = idx;
                        string Cell(int i) => i < row.GetArrayLength() ? (row[i].GetString() ?? "").Trim() : "";
                        var c0 = Cell(0);
                        if (idx == 1 && c0.Equals("thread_id_hash", StringComparison.OrdinalIgnoreCase))
                        {
                            hasHeader = true;
                            continue;
                        }
                        if (c0.Equals(threadIdHash, StringComparison.OrdinalIgnoreCase))
                        {
                            targetRowIndex = idx;
                            var exStatus = Cell(1).ToUpperInvariant();
                            var exEmail = Cell(3).ToLowerInvariant();
                            var exExpStr = Cell(5);
                            if (safeStatus == "LOCKED" && exStatus == "LOCKED" &&
                                !string.IsNullOrEmpty(exEmail) && exEmail != staffEmail &&
                                DateTime.TryParse(exExpStr, null, DateTimeStyles.RoundtripKind, out var exExp) &&
                                exExp > nowUtc)
                            {
                                var byName = string.IsNullOrWhiteSpace(Cell(2)) ? exEmail : Cell(2);
                                return (false, true, $"Bu e-posta şu an {byName} tarafından inceleniyor.");
                            }
                            break;
                        }
                    }
                }
            }

            if (totalRows == 0 || !hasHeader)
            {
                var hdrRange = Uri.EscapeDataString($"'{tab}'!A1:F1");
                var hdrPayload = JsonSerializer.Serialize(new
                {
                    values = new[] { new[] { "thread_id_hash", "status", "staff_name", "staff_email", "updated_at", "expires_at" } }
                });
                using var hdrReq = new HttpRequestMessage(HttpMethod.Put, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{hdrRange}?valueInputOption=RAW");
                hdrReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                hdrReq.Content = new StringContent(hdrPayload, Encoding.UTF8, "application/json");
                using var _ = await Http.SendAsync(hdrReq, ct);
                if (totalRows == 0) totalRows = 1;
            }

            var nowIso = nowUtc.ToString("O");
            var expIso = safeStatus == "LOCKED" ? nowUtc.AddMinutes(30).ToString("O") : "";
            var rowVals = new[] { threadIdHash, safeStatus, staffName, SanitizeSheetCell(staffEmail), nowIso, expIso };

            if (targetRowIndex > 0)
            {
                var putRange = Uri.EscapeDataString($"'{tab}'!A{targetRowIndex}:F{targetRowIndex}");
                using var putReq = new HttpRequestMessage(HttpMethod.Put, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{putRange}?valueInputOption=RAW");
                putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                putReq.Content = new StringContent(JsonSerializer.Serialize(new { values = new[] { rowVals } }), Encoding.UTF8, "application/json");
                using var putResp = await Http.SendAsync(putReq, ct);
                return (putResp.IsSuccessStatusCode, false, putResp.IsSuccessStatusCode ? "Kilit güncellendi." : "");
            }
            else
            {
                var appRange = Uri.EscapeDataString($"'{tab}'!A:F");
                using var postReq = new HttpRequestMessage(HttpMethod.Post, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{appRange}:append?valueInputOption=RAW&insertDataOption=INSERT_ROWS");
                postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                postReq.Content = new StringContent(JsonSerializer.Serialize(new { values = new[] { rowVals } }), Encoding.UTF8, "application/json");
                using var postResp = await Http.SendAsync(postReq, ct);
                return (postResp.IsSuccessStatusCode, false, postResp.IsSuccessStatusCode ? "Kilit oluşturuldu." : "");
            }
        }
        catch
        {
            return (false, false, "");
        }
        finally
        {
            _sheetLock.Release();
        }
    }

    // =========================================================================
    // 5. Corporate Email Signature Builder (Visual PNG/JPG CID + FSMVÜ Logo HTML)
    // =========================================================================

    public string ResolveEffectiveSignatureHtml(BodyBuilder? mimeBuilder = null)
    {
        var prof = _settings.Current.StaffSignature;

        // Priority 1: Staff's uploaded official visual signature image (PNG/JPG) embedded via CID
        if (prof.UseImageSignature && !string.IsNullOrWhiteSpace(prof.ImageFileName))
        {
            var imgFullPath = Path.Combine(_settings.SignaturesDir, Path.GetFileName(prof.ImageFileName));
            if (File.Exists(imgFullPath))
            {
                if (mimeBuilder != null)
                {
                    var linked = mimeBuilder.LinkedResources.Add(imgFullPath);
                    linked.ContentId = "fsmvu_sig_img";
                    return "<div style=\"margin-top:12px;\"><img src=\"cid:fsmvu_sig_img\" alt=\"FSMVÜ Kurumsal İmza\" style=\"max-width:520px;height:auto;border:0;\" /></div>";
                }
                return $"<div style=\"margin-top:12px;\"><img src=\"https://imzalar.fsmvu.local/{Uri.EscapeDataString(Path.GetFileName(prof.ImageFileName))}\" alt=\"FSMVÜ Kurumsal İmza\" style=\"max-width:520px;height:auto;border:0;\" /></div>";
            }
        }

        // Priority 2: Parametric FSMVÜ Corporate HTML Signature with official FSMVÜ Logo
        if (prof.UseParametricCorporateHtml && !string.IsNullOrWhiteSpace(prof.FullName))
        {
            string? logoSrc = null;
            if (mimeBuilder != null)
            {
                var logoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "fsmvu-logo.png");
                if (File.Exists(logoPath))
                {
                    var linkedLogo = mimeBuilder.LinkedResources.Add(logoPath);
                    linkedLogo.ContentId = "fsmvu_logo";
                    logoSrc = "cid:fsmvu_logo";
                }
            }
            return BuildParametricCorporateHtmlSignature(prof, logoSrc);
        }

        var sig = _settings.Current.Signatures.FirstOrDefault(s => s.Id == _settings.Current.DefaultSignatureId)
                  ?? _settings.Current.Signatures.FirstOrDefault();
        if (sig == null) return "";
        if (!string.IsNullOrWhiteSpace(sig.HtmlBody)) return sig.HtmlBody;
        return ConvertPlainToSafeHtml(sig.TextBody);
    }

    public string ResolveEffectiveSignaturePlain()
    {
        var prof = _settings.Current.StaffSignature;
        if (!string.IsNullOrWhiteSpace(prof.FullName))
        {
            var ext = string.IsNullOrWhiteSpace(prof.Extension) ? "" : $" (Dahili: {prof.Extension})";
            return $"{prof.FullName}\n{prof.Title}\nFatih Sultan Mehmet Vakıf Üniversitesi — {prof.Department}\n{prof.Campus} · Tel: {prof.Phone}{ext}\n{prof.Email} | ogrenci.fsm.edu.tr";
        }
        var sig = _settings.Current.Signatures.FirstOrDefault(s => s.Id == _settings.Current.DefaultSignatureId)
                  ?? _settings.Current.Signatures.FirstOrDefault();
        return sig?.TextBody ?? "";
    }

    public static string BuildParametricCorporateHtmlSignature(StaffSignatureProfile p, string? logoImgSrc = null)
    {
        var name = WebUtility.HtmlEncode(p.FullName);
        var title = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(p.Title) ? "Öğrenci İşleri Büro Görevlisi" : p.Title);
        var dept = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(p.Department) ? "Öğrenci İşleri Direktörlüğü" : p.Department);
        var campus = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(p.Campus) ? "Haliç Yerleşkesi" : p.Campus);
        var phone = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(p.Phone) ? "0212 521 81 00" : p.Phone);
        var ext = string.IsNullOrWhiteSpace(p.Extension) ? "" : $" / Dahili: {WebUtility.HtmlEncode(p.Extension)}";
        var email = WebUtility.HtmlEncode(p.Email);
        var resolvedLogo = string.IsNullOrWhiteSpace(logoImgSrc) ? "assets/fsmvu-logo.png" : logoImgSrc;

        return $@"<table cellpadding=""0"" cellspacing=""0"" border=""0"" style=""font-family:'Segoe UI',Arial,sans-serif;border-collapse:collapse;margin-top:8px;"">
  <tr>
    <td style=""padding-right:14px;vertical-align:middle;"">
      <img src=""{resolvedLogo}"" alt=""FSMVÜ"" width=""56"" height=""56"" style=""display:block;border:0;width:56px;height:56px;"" />
    </td>
    <td style=""border-left:3px solid #006580;padding-left:14px;vertical-align:middle;"">
      <div style=""font-size:15px;font-weight:700;color:#02141C;margin-bottom:2px;"">{name}</div>
      <div style=""font-size:13px;font-weight:600;color:#006580;margin-bottom:5px;"">{title}</div>
      <div style=""font-size:12px;font-weight:600;color:#004E63;"">Fatih Sultan Mehmet Vakıf Üniversitesi · {dept}</div>
      <div style=""font-size:12px;color:#475467;margin-top:3px;"">{campus} · Tel: {phone}{ext}</div>
      <div style=""font-size:12px;margin-top:3px;"">
        {(string.IsNullOrEmpty(email) ? "" : $@"<a href=""mailto:{email}"" style=""color:#006580;text-decoration:none;"">{email}</a> · ")}
        <a href=""https://ogrenci.fsm.edu.tr"" style=""color:#006580;text-decoration:none;"">ogrenci.fsm.edu.tr</a>
      </div>
    </td>
  </tr>
</table>";
    }

    // =========================================================================
    // Helpers (0-Token Single-Category Classifier, Parsing, Hashing)
    // =========================================================================

    public static string ClassifySingleCategory(string subject, string body, bool isSystemNotification)
    {
        if (isSystemNotification) return "Sistem & Bildirim";
        var text = KvkkMaskingService.FoldTurkish($"{subject} {body}");
        if (text.Contains("diploma") || text.Contains("mezuniyet") || text.Contains("mezun") || text.Contains("ilisik"))
            return "Mezuniyet & Diploma";
        if (text.Contains("yatay gecis") || text.Contains("dikey gecis") || text.Contains("dgs") || text.Contains("cap") || text.Contains("cift anadal") || text.Contains("yandal") || text.Contains("intibak") || text.Contains("muafiyet"))
            return "Yatay Geçiş / ÇAP";
        if (text.Contains("burs") || text.Contains("indirim") || text.Contains("ucret") || text.Contains("taksit") || text.Contains("engelli"))
            return "Burs & Ücret";
        if (text.Contains("sinav") || text.Contains("butunleme") || text.Contains("mazeret") || text.Contains("final") || text.Contains("vize") || text.Contains("not ") || text.Contains("gano") || text.Contains("tek ders") || text.Contains("ek sinav"))
            return "Sınav & Not";
        if (text.Contains("kayit dondur") || text.Contains("izinli") || text.Contains("ders kayit") || text.Contains("ekle birak") || text.Contains("azami sure"))
            return "Kayıt & Ders İşlemleri";
        return "Genel";
    }

    public static bool IsSystemSecurityNotification(string fromName, string fromAddr, string subject)
    {
        var addr = (fromAddr ?? "").ToLowerInvariant();
        var subj = KvkkMaskingService.FoldTurkish(subject ?? "");
        if (addr.Contains("no-reply@accounts.google.com") || addr.Contains("noreply") || addr.Contains("mailer-daemon"))
            return true;
        if (fromName.Equals("Google", StringComparison.OrdinalIgnoreCase) &&
            (subj.Contains("guvenlik") || subj.Contains("uygulama sifresi") || subj.Contains("2 adimli") || subj.Contains("oturum")))
            return true;
        return false;
    }

    private static (string Name, string Address) ParseMailboxHeader(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("", "");
        var angle = Regex.Match(raw, @"^(.*?)<([^>]+)>");
        if (angle.Success)
            return (angle.Groups[1].Value.Trim(' ', '"', '\''), angle.Groups[2].Value.Trim());
        var plain = Regex.Match(raw, @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b");
        return plain.Success ? ("", plain.Value.Trim()) : (raw.Trim(), "");
    }

    private static string StripHtmlToPlain(string html)
    {
        var t = Regex.Replace(html, @"<style[\s\S]*?</style>|<script[\s\S]*?</script>", " ", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<br\s*/?>|</p>|</div>|</tr>", "\n", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<[^>]+>", " ");
        t = WebUtility.HtmlDecode(t);
        t = Regex.Replace(t, @"[ \t]+", " ");
        t = Regex.Replace(t, @"\n{3,}", "\n\n");
        return t.Trim();
    }

    private static string ConvertPlainToSafeHtml(string plain)
    {
        return WebUtility.HtmlEncode(plain ?? "").Replace("\r\n", "\n").Replace("\n", "<br/>");
    }

    public static string ComputeSha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input ?? ""));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static int FindFreeLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static string GenerateCryptoToken(int byteCount)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return EncodeBase64Url(bytes);
    }
}
