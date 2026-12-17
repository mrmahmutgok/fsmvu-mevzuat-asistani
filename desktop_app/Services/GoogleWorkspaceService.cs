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

    private const int MaxAttachmentDownloadBytes = 25 * 1024 * 1024;
    private const int MaxInlineImageBytes = 3 * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static readonly HashSet<string> ReservedDosNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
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
    public string LastLockWarning { get; private set; } = "";
    public const string LockPermissionWarningText =
        "Canlı kilit için oturumu yenileyin veya kilit tablosu düzenleme yetkisini kontrol edin.";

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

            HttpListenerContext? httpCtx = null;
            while (httpCtx == null)
            {
                var contextTask = listener.GetContextAsync();
                var completed = await Task.WhenAny(contextTask, Task.Delay(Timeout.Infinite, timeoutCts.Token));
                if (completed != contextTask)
                    return (false, "Oturum açma zaman aşımına uğradı (3 dakika). Lütfen tekrar deneyin.", "", "");

                var candidate = await contextTask;
                var reqPath = candidate.Request.Url?.AbsolutePath ?? "/";
                if (!reqPath.Equals("/", StringComparison.Ordinal))
                {
                    // Ignore browser /favicon.ico or probe requests without consuming the real OAuth callback
                    candidate.Response.StatusCode = 204;
                    candidate.Response.Close();
                    continue;
                }
                httpCtx = candidate;
            }
            var query = httpCtx.Request.QueryString;
            var returnedState = query["state"] ?? "";
            var code = query["code"] ?? "";
            var err = query["error"] ?? "";

            string htmlResp = string.IsNullOrEmpty(err) && !string.IsNullOrEmpty(code)
                ? "<!doctype html><html lang='tr'><head><meta charset='utf-8'><title>FSMVÜ Oturum Açıldı</title></head><body style='font-family:Segoe UI,sans-serif;text-align:center;padding:48px;background:#f4f5f7;color:#0b3540;'><h2 style='color:#0b3540;'>FSMVÜ Kurumsal Oturumu Doğrulandı</h2><p>Bu sekmeyi kapatıp <b>FSMVÜ Mevzuat Asistanı</b> uygulamasına dönebilirsiniz.</p></body></html>"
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

            // Verify identity and strictly enforce @fsm.edu.tr domain (revoke rejected tokens immediately!)
            var (email, displayName) = await FetchUserInfoAsync(accessToken, ct);
            if (string.IsNullOrWhiteSpace(email) || !email.EndsWith("@" + BuildConfig.CorporateDomain, StringComparison.OrdinalIgnoreCase))
            {
                var toRevoke = !string.IsNullOrWhiteSpace(refreshToken) ? refreshToken : accessToken;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Http.PostAsync(GoogleRevokeEndpoint,
                            new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = toRevoke }));
                    }
                    catch { }
                });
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
                // Apply team-config.json models unless staff explicitly locked a personal override
                if ((!_settings.Current.ModelExplicitlyChosen || string.IsNullOrWhiteSpace(_settings.Current.GeminiModel)) &&
                    root.TryGetProperty("primary_model", out var pm) && !string.IsNullOrWhiteSpace(pm.GetString()))
                    _settings.Current.GeminiModel = pm.GetString()!.Trim();
                if ((!_settings.Current.ModelExplicitlyChosen || string.IsNullOrWhiteSpace(_settings.Current.FallbackGeminiModel)) &&
                    root.TryGetProperty("fallback_model", out var fm) && !string.IsNullOrWhiteSpace(fm.GetString()))
                    _settings.Current.FallbackGeminiModel = fm.GetString()!.Trim();
                if (root.TryGetProperty("apps_script_webapp_url", out var gasEl))
                {
                    var gasVal = (gasEl.GetString() ?? "").Trim();
                    if (gasVal.StartsWith("https://script.google.com/", StringComparison.OrdinalIgnoreCase))
                        _settings.Current.AppsScriptWebAppUrl = gasVal;
                }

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

        // D) takvim_2026_2027.json & aktif_takvim_uyarilari.json (7/24 calendar sync & alerts)
        try
        {
            var calJson = await DownloadSharedDriveFileTextAsync(token, BuildConfig.DefaultSystemJsonFolderId, "takvim_2026_2027.json", ct);
            if (!string.IsNullOrWhiteSpace(calJson))
                result.CalendarLoaded = kb.ImportCalendarJson(calJson);
        }
        catch (Exception ex) { notes.Add($"takvim uyarısı: {ex.Message}"); }

        try
        {
            var alertsJson = await DownloadSharedDriveFileTextAsync(token, BuildConfig.DefaultSystemJsonFolderId, "aktif_takvim_uyarilari.json", ct);
            if (!string.IsNullOrWhiteSpace(alertsJson))
                result.ActiveAlertsCount = kb.ImportCalendarAlertsJson(alertsJson);
        }
        catch (Exception ex) { notes.Add($"takvim uyarı bildirimi: {ex.Message}"); }

        result.SyncedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        _settings.Current.SharedDriveLastSyncAt = result.SyncedAt;
        _settings.Save(_settings.Current);

        result.Success = result.TeamConfigLoaded || result.AnnouncementsLoaded || result.FaqCacheLoaded || result.CalendarLoaded || notes.Count == 0;
        result.Message = $"Ortak Drive eşitlendi ({(result.TeamConfigLoaded ? "Kurum yapılandırması güncel, " : "")}{(result.AnnouncementsLoaded ? $"{result.AnnouncementsCount} duyuru" : "Yerel önbellek aktif")}).";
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

    /// <summary>
    /// Computes inbox unread count over the exact same INBOX window (default 30) and HideSystemMailAlerts filter
    /// as FetchMessagesAsync so #navMailBadge matches "Okunmamış (X)" 1:1 from startup with zero jump.
    /// </summary>
    public async Task<(bool Ok, int UnreadCount)> GetInboxUnreadCountAsync(int limit = 30, CancellationToken ct = default)
    {
        var token = await GetValidAccessTokenAsync(ct);
        if (string.IsNullOrWhiteSpace(token)) return (false, 0);
        try
        {
            var listUrl = $"{GmailApiBase}/messages?labelIds=INBOX&maxResults={Math.Clamp(limit, 5, 45)}";
            using var listReq = new HttpRequestMessage(HttpMethod.Get, listUrl);
            listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var listResp = await Http.SendAsync(listReq, ct);
            if (!listResp.IsSuccessStatusCode) return (false, 0);

            using var listDoc = JsonDocument.Parse(await listResp.Content.ReadAsStringAsync(ct));
            if (!listDoc.RootElement.TryGetProperty("messages", out var msgArr) || msgArr.GetArrayLength() == 0)
                return (true, 0);

            var ids = new List<string>();
            foreach (var item in msgArr.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl) && !string.IsNullOrEmpty(idEl.GetString()))
                    ids.Add(idEl.GetString()!);
            }

            bool hideSys = _settings.Current.HideSystemMailAlerts;
            using var sem = new SemaphoreSlim(6);
            var checks = ids.Select(async id =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    var metaUrl = $"{GmailApiBase}/messages/{Uri.EscapeDataString(id)}?format=metadata&metadataHeaders=From&metadataHeaders=Subject";
                    using var mReq = new HttpRequestMessage(HttpMethod.Get, metaUrl);
                    mReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var mResp = await Http.SendAsync(mReq, ct);
                    if (!mResp.IsSuccessStatusCode) return false;

                    using var mDoc = JsonDocument.Parse(await mResp.Content.ReadAsStringAsync(ct));
                    var root = mDoc.RootElement;
                    bool isUnread = root.TryGetProperty("labelIds", out var lbls) &&
                        lbls.EnumerateArray().Any(l => string.Equals(l.GetString(), "UNREAD", StringComparison.OrdinalIgnoreCase));
                    if (!isUnread) return false;
                    if (!hideSys) return true;

                    string rawFrom = "";
                    string subject = "";
                    if (root.TryGetProperty("payload", out var payload) &&
                        payload.TryGetProperty("headers", out var hdrs) &&
                        hdrs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var h in hdrs.EnumerateArray())
                        {
                            var hn = h.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                            var hv = h.TryGetProperty("value", out var vEl) ? vEl.GetString() ?? "" : "";
                            if (hn.Equals("From", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(rawFrom)) rawFrom = hv;
                            else if (hn.Equals("Subject", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(subject)) subject = hv;
                        }
                    }
                    var (fromName, fromAddr) = ParseMailboxHeader(rawFrom);
                    return !IsSystemSecurityNotification(fromName, fromAddr, subject);
                }
                catch { return false; }
                finally { sem.Release(); }
            }).ToArray();

            var flags = await Task.WhenAll(checks);
            return (true, flags.Count(x => x));
        }
        catch { return (false, 0); }
    }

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
            using var sem = new SemaphoreSlim(6);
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

            bool hideSys = _settings.Current.HideSystemMailAlerts;
            int unread = messages.Count(m => m.IsUnread && (!hideSys || !m.IsSystemNotification));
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
        if (!string.IsNullOrWhiteSpace(htmlBody))
        {
            htmlBody = await ResolveInlineCidImagesAsync(token, id, htmlBody, attachments, ct);
            htmlBody = SanitizeIncomingMailHtml(htmlBody);
        }
        if (string.IsNullOrWhiteSpace(bodyText) && !string.IsNullOrWhiteSpace(htmlBody))
            bodyText = StripHtmlToPlain(htmlBody);
        if (string.IsNullOrWhiteSpace(bodyText))
            bodyText = snippet;

        // Rule 2c + D3: Group Forward ("via Ogrenci Isleri") AND Staff Forwarded ("Fwd:/İlt:") Recipient Hard Guard
        var (safeRecipient, isGroupFwd, groupWarning) = ResolveSafeReplyRecipient(
            rawFrom, fromAddr, replyToAddr, origSenderAddr, bodyText, subject);

        bool isSystemAlert = IsSystemSecurityNotification(fromName, fromAddr, subject);
        string category = ClassifySingleCategory(subject, bodyText, isSystemAlert);
        var (fwdSenderName, fwdCleanPreview) = ExtractForwardedDisplayInfo(subject, bodyText, fromName, fromAddr, safeRecipient);
        string effectiveSenderEmail = !string.IsNullOrWhiteSpace(safeRecipient) ? safeRecipient : fromAddr;
        string senderRole = ClassifySenderRole(effectiveSenderEmail, fromAddr, replyToAddr, origSenderAddr, bodyText, isSystemAlert);
        bool isInternalStaff = senderRole == "staff";
        bool isStudentSender = senderRole == "student";
        string cleanPreview = !string.IsNullOrWhiteSpace(fwdCleanPreview)
            ? fwdCleanPreview
            : (snippet.Length > 180 ? snippet[..180] + "..." : snippet);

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
            ForwardedSenderName = fwdSenderName,
            ForwardedPreview = fwdCleanPreview,
            SenderRole = senderRole,
            IsInternalStaff = isInternalStaff,
            IsStudentSender = isStudentSender,
            IsGroupForwarded = isGroupFwd,
            GroupWarning = groupWarning,
            IsSystemNotification = isSystemAlert,
            ToDisplay = toDisplay,
            Subject = subject,
            DateDisplay = dtLocal.ToString("dd.MM.yyyy HH:mm"),
            DateIso = dtLocal.ToString("yyyy-MM-ddTHH:mm:ss"),
            Preview = cleanPreview,
            BodyText = bodyText,
            HtmlBody = htmlBody,
            Category = category,
            IsUnread = isUnread,
            MessageId = rfcMessageId,
            Attachments = attachments
        };
    }

    private static readonly HashSet<string> PersonalWebmailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "googlemail.com", "hotmail.com", "outlook.com", "outlook.com.tr",
        "live.com", "windowslive.com", "icloud.com", "me.com", "yahoo.com", "yandex.com", "yandex.com.tr"
    };

    /// <summary>
    /// Classifies email sender into 3 unambiguous institutional badges:
    /// - "student"  : @stu.fsm.edu.tr OR forwarded/extracted real student (personal mail + student ID/declaration)
    /// - "staff"    : @fsm.edu.tr institutional staff/unit (excluding group list aliases)
    /// - "external" : All other external domains (companies like @devbilisim.com.tr, agencies, etc.)
    /// </summary>
    public static string ClassifySenderRole(
        string effectiveSenderEmail,
        string fromAddress,
        string replyToAddress,
        string originalSenderAddress,
        string bodyText,
        bool isSystemAlert)
    {
        static string Norm(string? s) => (s ?? "").Trim().ToLowerInvariant();
        var eff = Norm(effectiveSenderEmail);
        var from = Norm(fromAddress);
        var rep = Norm(replyToAddress);
        var orig = Norm(originalSenderAddress);

        bool IsStudentDomain(string addr) => addr.EndsWith("@stu.fsm.edu.tr", StringComparison.OrdinalIgnoreCase);
        bool IsStaffDomain(string addr) =>
            addr.EndsWith("@fsm.edu.tr", StringComparison.OrdinalIgnoreCase) &&
            !IsStudentDomain(addr) &&
            !BlockedGroupAddresses.Contains(addr);

        if (IsStudentDomain(eff) || IsStudentDomain(from) || IsStudentDomain(rep) || IsStudentDomain(orig))
            return "student";

        if (!string.IsNullOrWhiteSpace(bodyText) &&
            Regex.IsMatch(bodyText, @"\b[A-Za-z0-9._%+\-]+@stu\.fsm\.edu\.tr\b", RegexOptions.IgnoreCase))
            return "student";

        if (!isSystemAlert)
        {
            if (IsStaffDomain(eff) || (string.IsNullOrEmpty(eff) && IsStaffDomain(from)))
                return "staff";

            var candidate = !string.IsNullOrEmpty(eff) ? eff : from;
            var atIdx = candidate.LastIndexOf('@');
            var domain = atIdx >= 0 && atIdx < candidate.Length - 1 ? candidate[(atIdx + 1)..] : "";
            if (PersonalWebmailDomains.Contains(domain) && !string.IsNullOrWhiteSpace(bodyText))
            {
                bool hasStudentEvidence =
                    Regex.IsMatch(bodyText, @"\b2[0-6]\d{7,8}\b") ||
                    Regex.IsMatch(bodyText, @"(?:öğrenci\s*(?:no|numara\w*)|numaram)\s*[:=]?\s*\d{8,11}", RegexOptions.IgnoreCase) ||
                    Regex.IsMatch(bodyText, @"\b(?:öğrencinizim|öğrencisiyim|bölümü\s+öğrencisi|fakültesi\s+öğrencisi)\b", RegexOptions.IgnoreCase);
                if (hasStudentEvidence)
                    return "student";
            }
        }

        return "external";
    }

    private static void WalkGmailParts(
        JsonElement part,
        List<string> plainParts,
        List<string> htmlParts,
        List<EmailAttachmentDto> attachments)
    {
        string mime = part.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "" : "";
        string fileName = part.TryGetProperty("filename", out var fn) ? fn.GetString() ?? "" : "";
        string contentId = "";
        bool isInlineDisposition = false;

        if (part.TryGetProperty("headers", out var hdrs) && hdrs.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in hdrs.EnumerateArray())
            {
                var hName = h.TryGetProperty("name", out var hn) ? hn.GetString() ?? "" : "";
                var hVal = h.TryGetProperty("value", out var hv) ? hv.GetString() ?? "" : "";
                if (hName.Equals("Content-ID", StringComparison.OrdinalIgnoreCase))
                    contentId = hVal.Trim().Trim('<', '>');
                else if (hName.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase) &&
                         hVal.StartsWith("inline", StringComparison.OrdinalIgnoreCase))
                    isInlineDisposition = true;
            }
        }

        if (part.TryGetProperty("body", out var body))
        {
            string attId = body.TryGetProperty("attachmentId", out var aid) ? aid.GetString() ?? "" : "";
            long size = body.TryGetProperty("size", out var sz) ? sz.GetInt64() : 0;
            string data = body.TryGetProperty("data", out var dt) ? dt.GetString() ?? "" : "";

            if ((!string.IsNullOrWhiteSpace(fileName) || !string.IsNullOrWhiteSpace(contentId)) &&
                string.IsNullOrWhiteSpace(attId) && !string.IsNullOrWhiteSpace(data))
            {
                attId = "inline:" + data;
            }
            if ((!string.IsNullOrWhiteSpace(fileName) || !string.IsNullOrWhiteSpace(contentId)) &&
                (!string.IsNullOrWhiteSpace(attId) || size > 0))
            {
                var resolvedName = string.IsNullOrWhiteSpace(fileName)
                    ? $"inline_{attachments.Count + 1}.png"
                    : fileName;
                attachments.Add(new EmailAttachmentDto
                {
                    Index = attachments.Count,
                    AttachmentId = attId,
                    FileName = resolvedName,
                    ContentType = mime,
                    Extension = Path.GetExtension(resolvedName).ToLowerInvariant(),
                    SizeBytes = size,
                    IsInline = isInlineDisposition || !string.IsNullOrWhiteSpace(contentId),
                    ContentId = contentId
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

    private async Task<string> ResolveInlineCidImagesAsync(
        string token,
        string messageId,
        string htmlBody,
        List<EmailAttachmentDto> attachments,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(htmlBody) || !htmlBody.Contains("cid:", StringComparison.OrdinalIgnoreCase))
            return htmlBody;

        var cidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inlineImgs = attachments
            .Where(a => !string.IsNullOrWhiteSpace(a.ContentId) &&
                        a.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                        !a.ContentType.Contains("svg", StringComparison.OrdinalIgnoreCase) &&
                        a.SizeBytes <= MaxInlineImageBytes)
            .Take(16)
            .ToList();

        foreach (var img in inlineImgs)
        {
            try
            {
                byte[]? bytes = null;
                if (img.AttachmentId.StartsWith("inline:", StringComparison.Ordinal))
                {
                    bytes = DecodeBase64Url(img.AttachmentId["inline:".Length..]);
                }
                else if (!string.IsNullOrWhiteSpace(img.AttachmentId))
                {
                    var url = $"{GmailApiBase}/messages/{Uri.EscapeDataString(messageId)}/attachments/{Uri.EscapeDataString(img.AttachmentId)}";
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var resp = await Http.SendAsync(req, ct);
                    if (resp.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                        var d = doc.RootElement.TryGetProperty("data", out var de) ? de.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(d)) bytes = DecodeBase64Url(d);
                    }
                }

                if (bytes is { Length: > 0 and <= MaxInlineImageBytes })
                {
                    var safeMime = img.ContentType.Split(';')[0].Trim().ToLowerInvariant();
                    if (safeMime is "image/jpeg" or "image/jpg" or "image/png" or "image/gif" or "image/webp")
                    {
                        cidMap[img.ContentId] = $"data:{safeMime};base64,{Convert.ToBase64String(bytes)}";
                    }
                }
            }
            catch { }
        }

        if (cidMap.Count == 0) return htmlBody;

        // Exclude resolved inline cid: images (e.g. corporate signature logos) from downloadable attachment list
        attachments.RemoveAll(a => a.IsInline && !string.IsNullOrWhiteSpace(a.ContentId) && cidMap.ContainsKey(a.ContentId));

        return Regex.Replace(
            htmlBody,
            @"cid:([^""'\s>]+)",
            m =>
            {
                var cid = WebUtility.HtmlDecode(m.Groups[1].Value).Trim('<', '>');
                return cidMap.TryGetValue(cid, out var dataUri) ? dataUri : m.Value;
            },
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Strips ONLY executable XSS vectors (script/iframe/object/embed/form/base/meta, javascript: URIs, on* handlers).
    /// Preserves all external https/http corporate signature logos, inline data: images, tables, and inline CSS layouts.
    /// </summary>
    public static string SanitizeIncomingMailHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var s = Regex.Replace(html, @"<(script|iframe|object|embed|form|base|meta|svg|math|link)\b[^>]*>[\s\S]*?</\1\s*>", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<(script|iframe|object|embed|form|base|meta|svg|math|link)\b[^>]*\/?>", "", RegexOptions.IgnoreCase);
        // Strip both whitespace- and slash-separated inline event handlers (<img/onerror=...>)
        s = Regex.Replace(s, @"[\s/]+on[a-z0-9_\-]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", "", RegexOptions.IgnoreCase);
        // Neutralize quoted, unquoted, or HTML-entity-obfuscated dangerous URI schemes (javascript/vbscript/data:text/html)
        s = Regex.Replace(
            s,
            @"\b(href|src)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
            m =>
            {
                var attr = m.Groups[1].Value;
                var val = m.Groups[2].Success ? m.Groups[2].Value
                    : (m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value);
                var decoded = Regex.Replace(WebUtility.HtmlDecode(val), @"[\x00-\x20]+", "").ToLowerInvariant();
                if (decoded.StartsWith("javascript:", StringComparison.Ordinal) ||
                    decoded.StartsWith("vbscript:", StringComparison.Ordinal) ||
                    decoded.StartsWith("data:text/html", StringComparison.Ordinal))
                {
                    return $"{attr}=\"#\"";
                }
                return m.Value;
            },
            RegexOptions.IgnoreCase);
        return s;
    }

    /// <summary>
    /// Extracts real forwarded student/sender name and clean body preview on Fwd:/İlt: emails
    /// so the inbox list never displays repetitive "Fatih Sultan Mehmet Vakıf Üniversitesi" + "Forwarded message" noise.
    /// </summary>
    public static (string SenderName, string CleanPreview) ExtractForwardedDisplayInfo(
        string subject,
        string bodyText,
        string fromName,
        string fromAddress,
        string safeRecipient)
    {
        bool looksFwd = Regex.IsMatch(subject ?? "", @"^\s*(?:fwd|fw|ilt|İlt)\s*:", RegexOptions.IgnoreCase) ||
                        (bodyText ?? "").Contains("Forwarded message", StringComparison.OrdinalIgnoreCase) ||
                        (bodyText ?? "").Contains("İletilen ileti", StringComparison.OrdinalIgnoreCase);
        if (!looksFwd) return ("", "");

        string resolvedName = "";
        var mSender = Regex.Match(
            bodyText ?? "",
            @"(?:^|\n)\s*(?:Gönderen|Kimden|From)\s*:\s*([^\r\n<]{2,80}?)(?:\s*<([^>\r\n]+)>|\r|\n|$)",
            RegexOptions.IgnoreCase);
        if (mSender.Success)
        {
            var candidate = mSender.Groups[1].Value.Trim(' ', '"', '\'', ':', '-');
            if (!string.IsNullOrWhiteSpace(candidate) &&
                !candidate.Contains("Fatih Sultan Mehmet", StringComparison.OrdinalIgnoreCase) &&
                !candidate.Contains("Ogrenci Isleri", StringComparison.OrdinalIgnoreCase) &&
                !candidate.Contains("Öğrenci İşleri", StringComparison.OrdinalIgnoreCase))
            {
                resolvedName = candidate;
            }
        }
        if (string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(safeRecipient) && safeRecipient.Contains('@'))
        {
            var localPart = safeRecipient.Split('@')[0].Replace('.', ' ').Replace('_', ' ').Trim();
            if (localPart.Length >= 3)
                resolvedName = System.Globalization.CultureInfo.GetCultureInfo("tr-TR").TextInfo.ToTitleCase(localPart.ToLowerInvariant());
        }

        // Strip forwarded header block lines to obtain the real message preview
        var lines = (bodyText ?? "").Replace("\r\n", "\n").Split('\n');
        var cleanLines = new List<string>();
        foreach (var rawLine in lines)
        {
            var t = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(t)) continue;
            if (t.Contains("Forwarded message", StringComparison.OrdinalIgnoreCase) ||
                t.Contains("İletilen ileti", StringComparison.OrdinalIgnoreCase)) continue;
            if (Regex.IsMatch(t, @"^(?:From|Gönderen|Kimden|Date|Tarih|Subject|Konu|To|Kime|Cc)\s*:", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(t, @"^[-_=]{4,}$")) continue;
            cleanLines.Add(t);
            if (string.Join(" ", cleanLines).Length >= 175) break;
        }
        var preview = string.Join(" ", cleanLines).Trim();
        if (preview.Length > 180) preview = preview[..180].TrimEnd() + "...";
        return (resolvedName, preview);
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

            if (bytes.Length > MaxAttachmentDownloadBytes)
                return (false, "", "Güvenlik reddi: Ek dosya boyutu 25 MB sınırını aşıyor.");

            var safeName = Regex.Replace(Path.GetFileName(fileName), @"[<>:""/\\|?*]", "_").Trim();
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "ek_dosya.bin";
            var stemNoExt = Path.GetFileNameWithoutExtension(safeName);
            if (ReservedDosNames.Contains(stemNoExt))
                safeName = "_" + safeName;

            var folder = Path.Combine(_attachmentsTempDir, Regex.Replace(messageId, @"[^a-zA-Z0-9_-]", ""));
            Directory.CreateDirectory(folder);
            var outPath = Path.Combine(folder, $"{uniquePrefix}_{safeName}");
            await File.WriteAllBytesAsync(outPath, bytes, ct);

            // Write NTFS Mark-of-the-Web (ZoneId=3 Internet) so Office/Windows enforces Protected View on email attachments!
            try
            {
                File.WriteAllText(outPath + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", Encoding.ASCII);
            }
            catch { }

            return (true, outPath, $"{safeName} indirildi ({Math.Max(1, bytes.Length / 1024)} KB).");
        }
        catch (Exception ex)
        {
            return (false, "", $"Ek açılırken hata: {ex.Message}");
        }
    }

    /// <summary>
    /// Rule 2c + D3: Group Forward ("via Ogrenci Isleri") AND Staff Forwarded ("Fwd:/İlt:") Recipient Hard Guard.
    /// Never allows drafting a reply to ogrenci@fsm.edu.tr / oidb@fsm.edu.tr group list, and resolves the real student address on forwarded unit mails!
    /// </summary>
    public static (string SafeRecipient, bool IsGroupForwarded, string Warning) ResolveSafeReplyRecipient(
        string rawFromHeader,
        string fromAddress,
        string replyToAddress,
        string originalSenderAddress,
        string bodyText,
        string subject = "")
    {
        bool looksGroup = rawFromHeader.Contains(" via ", StringComparison.OrdinalIgnoreCase) ||
                          BlockedGroupAddresses.Contains(fromAddress);

        bool looksForwarded = Regex.IsMatch(subject ?? "", @"^\s*(?:fwd|fw|ilt|İlt)\s*:", RegexOptions.IgnoreCase) ||
                              (bodyText ?? "").Contains("Forwarded message", StringComparison.OrdinalIgnoreCase) ||
                              (bodyText ?? "").Contains("İletilen ileti", StringComparison.OrdinalIgnoreCase);

        bool IsValidDirect(string addr) =>
            !string.IsNullOrWhiteSpace(addr) &&
            addr.Contains('@') &&
            !BlockedGroupAddresses.Contains(addr.Trim());

        if (!looksGroup && looksForwarded)
        {
            // When unit/staff forwards a student's email ("Fwd: ..."), prefer the @stu.fsm.edu.tr address inside the forwarded body!
            var stuFwd = Regex.Match(bodyText ?? "", @"\b[A-Za-z0-9._%+\-]+@stu\.fsm\.edu\.tr\b", RegexOptions.IgnoreCase);
            if (stuFwd.Success && !stuFwd.Value.Equals(fromAddress, StringComparison.OrdinalIgnoreCase))
            {
                return (stuFwd.Value, true,
                    $"İletilen Öğrenci Postası: Bu ileti birim/personel tarafından yönlendirilmiş. Yanıt alıcısı otomatik olarak gerçek öğrenci adresi ({stuFwd.Value}) seçildi.");
            }
            var fwdFrom = Regex.Match(bodyText ?? "", @"(?im)(?:Gönderen|Kimden|From)\s*:\s*[^<\r\n]*<([A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,})>");
            if (fwdFrom.Success && IsValidDirect(fwdFrom.Groups[1].Value) &&
                !fwdFrom.Groups[1].Value.Equals(fromAddress, StringComparison.OrdinalIgnoreCase))
            {
                var realAddr = fwdFrom.Groups[1].Value.Trim();
                return (realAddr, true,
                    $"İletilen Posta Koruması: Yanıt alıcısı ileten adres yerine özgün gönderen ({realAddr}) olarak seçildi.");
            }
        }

        if (!looksGroup && IsValidDirect(fromAddress))
            return (fromAddress.Trim(), false, "");

        // Priority order when forwarded through Google Group ("via Ogrenci Isleri"):
        // 1) Reply-To (if not group address), 2) X-Original-Sender, 3) @stu.fsm.edu.tr in body, 4) non-group email in body
        if (IsValidDirect(replyToAddress))
        {
            return (replyToAddress.Trim(), true,
                $"Grup Koruması Aktif: Bu ileti grup yönlendirmesiyle geldi. Yanıt alıcısı grup listesi yerine gerçek gönderen ({replyToAddress.Trim()}) olarak kilitlendi.");
        }
        if (IsValidDirect(originalSenderAddress))
        {
            return (originalSenderAddress.Trim(), true,
                $"Grup Koruması Aktif: Yanıt alıcısı grup listesi yerine gerçek gönderen ({originalSenderAddress.Trim()}) olarak kilitlendi.");
        }

        var stuMatch = Regex.Match(bodyText ?? "", @"\b[A-Za-z0-9._%+\-]+@stu\.fsm\.edu\.tr\b", RegexOptions.IgnoreCase);
        if (stuMatch.Success)
        {
            return (stuMatch.Value, true,
                $"Grup Koruması Aktif: Grup listesine toplu yanıt engellendi; ileti içindeki öğrenci adresi ({stuMatch.Value}) alıcı seçildi.");
        }

        var anyEmail = Regex.Matches(bodyText ?? "", @"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")
            .Select(m => m.Value)
            .FirstOrDefault(IsValidDirect);

        if (!string.IsNullOrWhiteSpace(anyEmail))
        {
            return (anyEmail, true,
                $"Grup Koruması Aktif: Grup listesine toplu yanıt engellendi; gerçek alıcı ({anyEmail}) seçildi.");
        }

        return ("", true,
            "Grup Koruması: Bu ileti birim grubundan yönlendirilmiş ancak gerçek öğrenci e-postası başlıklarda bulunamadı. Taslak alıcı boş bırakılarak grup listesine yanlış gönderim engellendi.");
    }

    /// <summary>
    /// Rule 2: DRAFT-ONLY Gmail API Integration (ZERO direct external send!).
    /// Enforces OutboundPlaceholderGuard + Group Recipient Guard + Parametric FSMVÜ Corporate HTML Signature,
    /// saves draft into the exact Gmail thread, and marks thread as DRAFTED in 10-staff lock sheet.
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
                        Message = $"Grup Koruması: '{mb.Address}' birim grup adresidir; toplu yanıt riskini önlemek için bu adrese taslak oluşturulamaz. Lütfen öğrencinin kişisel/@stu.fsm.edu.tr adresini girin."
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

            return new GmailDraftCreatedDto
            {
                Success = true,
                DraftId = draftId,
                ThreadId = resThreadId,
                Recipient = cleanTo,
                Subject = mime.Subject,
                Message = "Yanıt Gmail Taslaklar klasörünüze kaydedildi."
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
            int delaySeconds = 15;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token);
                    if (token.IsCancellationRequested || !IsConnected) break;
                    int added = await PollHistoryDeltaSafeAsync(token);
                    delaySeconds = 15; // Reset backoff on success
                    if (added > 0)
                        NewMailDetected?.Invoke("Yeni e-posta geldi!", added);
                    else if (added < 0)
                        NewMailDetected?.Invoke("Gelen kutusu eşitlendi.", 1);
                }
                catch (OperationCanceledException) { break; }
                catch
                {
                    // Exponential backoff on offline/network errors (15 -> 30 -> 60 -> 120s)
                    delaySeconds = Math.Min(120, delaySeconds * 2);
                }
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

    private string ResolveEffectiveAppsScriptUrl()
    {
        var cfgUrl = (_settings.Current.AppsScriptWebAppUrl ?? "").Trim();
        if (cfgUrl.StartsWith("https://script.google.com/", StringComparison.OrdinalIgnoreCase))
            return cfgUrl;
        var builtUrl = (BuildConfig.DefaultAppsScriptUrl ?? "").Trim();
        if (builtUrl.StartsWith("https://script.google.com/", StringComparison.OrdinalIgnoreCase))
            return builtUrl;
        return "";
    }

    private async Task<Dictionary<string, StaffThreadLockDto>?> TryFetchLocksViaAppsScriptAsync(string gasUrl, string accessToken, CancellationToken ct)
    {
        try
        {
            var sep = gasUrl.Contains('?') ? "&" : "?";
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{gasUrl}{sep}action=locks");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                return null;

            var map = new Dictionary<string, StaffThreadLockDto>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("locks", out var locksEl) && locksEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in locksEl.EnumerateObject())
                {
                    var v = prop.Value;
                    var hash = v.TryGetProperty("threadIdHash", out var hEl) ? hEl.GetString() ?? prop.Name : prop.Name;
                    map[hash] = new StaffThreadLockDto
                    {
                        ThreadIdHash = hash,
                        Status = v.TryGetProperty("status", out var sEl) ? (sEl.GetString() ?? "").ToUpperInvariant() : "",
                        StaffName = v.TryGetProperty("staffName", out var nEl) ? nEl.GetString() ?? "" : "",
                        StaffEmail = v.TryGetProperty("staffEmail", out var eEl) ? eEl.GetString() ?? "" : "",
                        UpdatedAt = v.TryGetProperty("updatedAt", out var uEl) ? uEl.GetString() ?? "" : "",
                        ExpiresAt = v.TryGetProperty("expiresAt", out var xEl) ? xEl.GetString() ?? "" : ""
                    };
                }
            }
            return map;
        }
        catch
        {
            return null;
        }
    }

    private async Task<ThreadLockResultDto?> TryUpsertLockViaAppsScriptAsync(
        string gasUrl,
        string accessToken,
        string threadIdHash,
        string action,
        string staffName,
        string staffEmail,
        CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                action = action.ToLowerInvariant(),
                threadIdHash,
                staffName,
                staffEmail
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, gasUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            bool ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
            bool conflict = root.TryGetProperty("conflict", out var cEl) && cEl.GetBoolean();
            string byName = root.TryGetProperty("lockedByName", out var ln) ? ln.GetString() ?? "" : "";
            string byEmail = root.TryGetProperty("lockedByEmail", out var le) ? le.GetString() ?? "" : "";
            if (conflict)
            {
                var who = string.IsNullOrWhiteSpace(byName) ? byEmail : byName;
                return new ThreadLockResultDto
                {
                    Ok = false,
                    Conflict = true,
                    UsedAppsScriptFallback = true,
                    Status = "OTHER_LOCKED",
                    LockedByName = who,
                    LockedByEmail = byEmail,
                    Message = $"Bu ileti şu an {who} tarafından inceleniyor."
                };
            }
            if (ok)
            {
                var st = action.ToLowerInvariant() switch
                {
                    "drafted" => "DRAFTED",
                    "release" => "RELEASED",
                    _ => "SELF_LOCKED"
                };
                return new ThreadLockResultDto
                {
                    Ok = true,
                    Conflict = false,
                    UsedAppsScriptFallback = true,
                    Status = st,
                    LockedByName = staffName,
                    LockedByEmail = staffEmail,
                    Message = st == "SELF_LOCKED" ? "İnceleme Kilidi Sizde" : "Kilit güncellendi."
                };
            }
            return null;
        }
        catch
        {
            return null;
        }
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
            var range = Uri.EscapeDataString($"'{tab}'!A:F");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{range}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            var resp = await Http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.BadRequest)
            {
                resp.Dispose();
                _resolvedLockSheetTab = "";
                tab = await ResolveLockSheetTabNameAsync(accessToken, ct);
                range = Uri.EscapeDataString($"'{tab}'!A:F");
                using var retryReq = new HttpRequestMessage(HttpMethod.Get, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{range}");
                retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                resp = await Http.SendAsync(retryReq, ct);
            }
            using (resp)
            {
                if (resp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                {
                    var gasUrl = ResolveEffectiveAppsScriptUrl();
                    if (!string.IsNullOrWhiteSpace(gasUrl))
                    {
                        var fallbackMap = await TryFetchLocksViaAppsScriptAsync(gasUrl, accessToken, ct);
                        if (fallbackMap != null)
                        {
                            LastLockWarning = "";
                            return fallbackMap;
                        }
                    }
                    LastLockWarning = LockPermissionWarningText;
                    return map;
                }
                if (!resp.IsSuccessStatusCode) return map;
                LastLockWarning = "";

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
        }
        catch { }
        return map;
    }

    public async Task<(bool Ok, bool Conflict, string Message)> UpsertThreadLockAsync(
        string threadIdHash,
        string action, // "acquire" | "drafted" | "release"
        CancellationToken ct = default)
    {
        var r = await UpsertThreadLockDetailedAsync(threadIdHash, action, ct);
        return (r.Ok, r.Conflict, r.Message);
    }

    public async Task<ThreadLockResultDto> UpsertThreadLockDetailedAsync(
        string threadIdHash,
        string action, // "acquire" | "drafted" | "release"
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(BuildConfig.DefaultLockSheetId) || string.IsNullOrWhiteSpace(threadIdHash))
            return new ThreadLockResultDto { Ok = true, Status = "SELF_LOCKED", Message = "İnceleme Kilidi Sizde" };

        await _sheetLock.WaitAsync(ct);
        try
        {
            var token = await GetValidAccessTokenAsync(ct);
            if (string.IsNullOrWhiteSpace(token))
                return new ThreadLockResultDto { Ok = false, PermissionError = true, Status = "AUTH_WARNING", Message = LockPermissionWarningText };

            var staffEmail = (_settings.Current.OAuthUserEmail ?? "").Trim().ToLowerInvariant();
            if (!staffEmail.EndsWith("@" + BuildConfig.CorporateDomain, StringComparison.OrdinalIgnoreCase))
                return new ThreadLockResultDto { Ok = false, PermissionError = true, Status = "AUTH_WARNING", Message = LockPermissionWarningText };

            var staffName = string.IsNullOrWhiteSpace(_settings.Current.StaffSignature.FullName)
                ? _settings.Current.OAuthUserName
                : _settings.Current.StaffSignature.FullName;
            staffName = SanitizeSheetCell(string.IsNullOrWhiteSpace(staffName) ? "Öğrenci İşleri Personeli" : staffName);

            string safeStatus = action.ToLowerInvariant() switch
            {
                "drafted" => "DRAFTED",
                "release" => "RELEASED",
                _ => "LOCKED"
            };

            var tab = await ResolveLockSheetTabNameAsync(token, ct);
            var readRange = Uri.EscapeDataString($"'{tab}'!A:F");
            using var getReq = new HttpRequestMessage(HttpMethod.Get, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{readRange}");
            getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var getResp = await Http.SendAsync(getReq, ct);
            if (getResp.StatusCode == HttpStatusCode.BadRequest)
            {
                getResp.Dispose();
                _resolvedLockSheetTab = "";
                tab = await ResolveLockSheetTabNameAsync(token, ct);
                readRange = Uri.EscapeDataString($"'{tab}'!A:F");
                using var retryGetReq = new HttpRequestMessage(HttpMethod.Get, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{readRange}");
                retryGetReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                getResp = await Http.SendAsync(retryGetReq, ct);
            }
            if (getResp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                getResp.Dispose();
                var gasUrl = ResolveEffectiveAppsScriptUrl();
                if (!string.IsNullOrWhiteSpace(gasUrl))
                {
                    var fb = await TryUpsertLockViaAppsScriptAsync(gasUrl, token, threadIdHash, action, staffName, staffEmail, ct);
                    if (fb != null)
                    {
                        LastLockWarning = "";
                        return fb;
                    }
                }
                LastLockWarning = LockPermissionWarningText;
                return new ThreadLockResultDto
                {
                    Ok = false,
                    PermissionError = true,
                    Status = "AUTH_WARNING",
                    Message = LockPermissionWarningText
                };
            }
            if (!getResp.IsSuccessStatusCode)
            {
                getResp.Dispose();
                return new ThreadLockResultDto { Ok = false, Message = "" };
            }

            int targetRowIndex = -1;
            int totalRows = 0;
            var nowUtc = DateTime.UtcNow;

            using (getResp)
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
                            continue;
                        if (c0.Equals(threadIdHash, StringComparison.OrdinalIgnoreCase))
                        {
                            targetRowIndex = idx;
                            var exStatus = Cell(1).ToUpperInvariant();
                            var exEmail = Cell(3).ToLowerInvariant();
                            var exExpStr = Cell(5);
                            if (exStatus == "DRAFTED" && (safeStatus == "LOCKED" || safeStatus == "RELEASED"))
                            {
                                var draftedBy = string.IsNullOrWhiteSpace(Cell(2)) ? exEmail : Cell(2);
                                return new ThreadLockResultDto
                                {
                                    Ok = true,
                                    Conflict = false,
                                    Status = "DRAFTED",
                                    LockedByName = draftedBy,
                                    LockedByEmail = exEmail,
                                    Message = $"Bu ileti için taslak zaten hazır ({draftedBy})."
                                };
                            }
                            bool activeOtherLock = exStatus == "LOCKED" &&
                                                   !string.IsNullOrEmpty(exEmail) && exEmail != staffEmail &&
                                                   DateTime.TryParse(exExpStr, null, DateTimeStyles.RoundtripKind, out var exExp) &&
                                                   exExp > nowUtc;
                            if (safeStatus == "LOCKED" && activeOtherLock)
                            {
                                var byName = string.IsNullOrWhiteSpace(Cell(2)) ? exEmail : Cell(2);
                                return new ThreadLockResultDto
                                {
                                    Ok = false,
                                    Conflict = true,
                                    Status = "OTHER_LOCKED",
                                    LockedByName = byName,
                                    LockedByEmail = exEmail,
                                    Message = $"Bu ileti şu an {byName} tarafından inceleniyor."
                                };
                            }
                            if (safeStatus == "RELEASED" && activeOtherLock)
                            {
                                return new ThreadLockResultDto
                                {
                                    Ok = false,
                                    Conflict = true,
                                    Status = "OTHER_LOCKED",
                                    LockedByName = string.IsNullOrWhiteSpace(Cell(2)) ? exEmail : Cell(2),
                                    LockedByEmail = exEmail,
                                    Message = "Başka bir personelin aktif kilidi serbest bırakılamaz."
                                };
                            }
                            break;
                        }
                    }
                }
            }

            if (totalRows == 0)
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
            }

            var nowIso = nowUtc.ToString("O");
            var expIso = safeStatus == "LOCKED" ? nowUtc.AddMinutes(30).ToString("O") : "";
            var rowVals = new[] { threadIdHash, safeStatus, staffName, SanitizeSheetCell(staffEmail), nowIso, expIso };

            HttpResponseMessage writeResp;
            if (targetRowIndex > 0)
            {
                var putRange = Uri.EscapeDataString($"'{tab}'!A{targetRowIndex}:F{targetRowIndex}");
                using var putReq = new HttpRequestMessage(HttpMethod.Put, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{putRange}?valueInputOption=RAW");
                putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                putReq.Content = new StringContent(JsonSerializer.Serialize(new { values = new[] { rowVals } }), Encoding.UTF8, "application/json");
                writeResp = await Http.SendAsync(putReq, ct);
            }
            else
            {
                var appRange = Uri.EscapeDataString($"'{tab}'!A:F");
                using var postReq = new HttpRequestMessage(HttpMethod.Post, $"{SheetsApiBase}/{BuildConfig.DefaultLockSheetId}/values/{appRange}:append?valueInputOption=RAW&insertDataOption=INSERT_ROWS");
                postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                postReq.Content = new StringContent(JsonSerializer.Serialize(new { values = new[] { rowVals } }), Encoding.UTF8, "application/json");
                writeResp = await Http.SendAsync(postReq, ct);
            }

            using (writeResp)
            {
                if (writeResp.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                {
                    var gasUrl = ResolveEffectiveAppsScriptUrl();
                    if (!string.IsNullOrWhiteSpace(gasUrl))
                    {
                        var fb = await TryUpsertLockViaAppsScriptAsync(gasUrl, token, threadIdHash, action, staffName, staffEmail, ct);
                        if (fb != null)
                        {
                            LastLockWarning = "";
                            return fb;
                        }
                    }
                    LastLockWarning = LockPermissionWarningText;
                    return new ThreadLockResultDto
                    {
                        Ok = false,
                        PermissionError = true,
                        Status = "AUTH_WARNING",
                        Message = LockPermissionWarningText
                    };
                }

                if (writeResp.IsSuccessStatusCode)
                {
                    LastLockWarning = "";
                    var st = safeStatus switch
                    {
                        "DRAFTED" => "DRAFTED",
                        "RELEASED" => "RELEASED",
                        _ => "SELF_LOCKED"
                    };
                    return new ThreadLockResultDto
                    {
                        Ok = true,
                        Conflict = false,
                        Status = st,
                        LockedByName = staffName,
                        LockedByEmail = staffEmail,
                        Message = st == "SELF_LOCKED" ? "İnceleme Kilidi Sizde" : "Kilit güncellendi."
                    };
                }
                return new ThreadLockResultDto { Ok = false, Message = "" };
            }
        }
        catch
        {
            return new ThreadLockResultDto { Ok = false, Message = "" };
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

        return "";
    }

    public string ResolveEffectiveSignaturePlain()
    {
        var prof = _settings.Current.StaffSignature;
        if (!string.IsNullOrWhiteSpace(prof.FullName))
        {
            var ext = string.IsNullOrWhiteSpace(prof.Extension) ? "" : $" (Dahili: {prof.Extension})";
            return $"{prof.FullName}\n{prof.Title}\nFatih Sultan Mehmet Vakıf Üniversitesi — {prof.Department}\n{prof.Campus} · Tel: {prof.Phone}{ext}\n{prof.Email} | ogrenci.fsm.edu.tr";
        }
        return "";
    }

    public static string GetCampusAddress(string? campus)
    {
        var c = (campus ?? "").Trim();
        if (string.IsNullOrWhiteSpace(c) || c.Contains("Topkapı", StringComparison.OrdinalIgnoreCase))
            return "Merkezefendi Mah. Mevlevihane Cad. No:25 Zeytinburnu/İstanbul";
        if (c.Contains("Haliç", StringComparison.OrdinalIgnoreCase))
            return "Sütlüce Mah. Karaağaç Cad. No:12 Beyoğlu/İstanbul";
        if (c.Contains("Üsküdar", StringComparison.OrdinalIgnoreCase) || c.Contains("Atik Valide", StringComparison.OrdinalIgnoreCase))
            return "Mimar Sinan Mah. Çavuşdere Cad. No:35 Üsküdar/İstanbul";
        if (c.Contains("Fatih", StringComparison.OrdinalIgnoreCase))
            return "Zeyrek Mah. İbadethane Arkası Sk. No:2 Fatih/İstanbul";
        if (c.Contains("Çamlıca", StringComparison.OrdinalIgnoreCase))
            return "Küçük Çamlıca Mah. Çilehane Yolu Cad. No:6 Üsküdar/İstanbul";
        return "";
    }

    public static string BuildParametricCorporateHtmlSignature(StaffSignatureProfile p, string? logoImgSrc = null)
    {
        var name = WebUtility.HtmlEncode(p.FullName);
        var title = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(p.Title) ? "Öğrenci İşleri Büro Görevlisi" : p.Title);
        var dept = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(p.Department) ? "Öğrenci İşleri Direktörlüğü" : p.Department);
        var rawCampus = string.IsNullOrWhiteSpace(p.Campus) ? "Topkapı Yerleşkesi" : p.Campus;
        var campus = WebUtility.HtmlEncode(rawCampus);
        var campusAddr = WebUtility.HtmlEncode(GetCampusAddress(rawCampus));
        var phone = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(p.Phone) ? "0212 521 81 00" : p.Phone);
        var ext = string.IsNullOrWhiteSpace(p.Extension) ? "" : $" / Dahili: {WebUtility.HtmlEncode(p.Extension)}";
        var email = WebUtility.HtmlEncode(p.Email);
        var resolvedLogo = string.IsNullOrWhiteSpace(logoImgSrc) ? "assets/fsmvu-logo.png" : logoImgSrc;

        return $@"<table cellpadding=""0"" cellspacing=""0"" border=""0"" style=""font-family:'Segoe UI',Arial,sans-serif;border-collapse:collapse;margin-top:8px;"">
  <tr>
    <td style=""padding-right:14px;vertical-align:middle;"">
      <img src=""{resolvedLogo}"" alt=""FSMVÜ"" width=""56"" height=""56"" style=""display:block;border:0;width:56px;height:56px;"" />
    </td>
    <td style=""border-left:3px solid #0B3540;padding-left:14px;vertical-align:middle;"">
      <div style=""font-size:15px;font-weight:700;color:#0B3540;margin-bottom:2px;"">{name}</div>
      <div style=""font-size:13px;font-weight:600;color:#0F4C5C;margin-bottom:5px;"">{title}</div>
      <div style=""font-size:12px;font-weight:600;color:#1E293B;"">Fatih Sultan Mehmet Vakıf Üniversitesi · {dept}</div>
      <div style=""font-size:12px;color:#475467;margin-top:3px;"">{campus} · Tel: {phone}{ext}</div>
      {(string.IsNullOrEmpty(campusAddr) ? "" : $@"<div style=""font-size:11px;color:#64748B;margin-top:2px;"">{campusAddr}</div>")}
      <div style=""font-size:12px;margin-top:3px;"">
        {(string.IsNullOrEmpty(email) ? "" : $@"<a href=""mailto:{email}"" style=""color:#0F4C5C;text-decoration:none;"">{email}</a> · ")}
        <a href=""https://ogrenci.fsm.edu.tr"" style=""color:#0F4C5C;text-decoration:none;"">ogrenci.fsm.edu.tr</a>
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
