using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FsmvuMevzuatAsistani.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using MimeKit.Utils;
using UglyToad.PdfPig;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Full-featured @fsm.edu.tr (Google Workspace Gmail IMAP/SMTP) client built on MailKit 5.1.
/// Features:
/// - Real-time RFC 2177 IMAP IDLE live inbox listener with resilient auto-reconnect
/// - Full inline cid: MIME image & external Gmail signature image rendering (no broken boxes)
/// - Folder browsing (Inbox/Sent/Drafts/Starred), attachment open/save & PDF/DOCX/XLSX text extraction for AI
/// - Gmail HTML/image signature auto-detection from Sent folder
/// - Human-approved SMTP sending with rich HTML+CID image signatures & outbound attachments
/// </summary>
public sealed class EmailService
{
    private static readonly HttpClient ImgHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(5)
    };

    static EmailService()
    {
        ImgHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    }

    private readonly SettingsService _settings;
    private readonly string _attachmentsCacheDir;
    private readonly string _imgCacheDir;
    private readonly object _monitorLock = new();
    private CancellationTokenSource? _monitorCts;
    private uint _highestSeenInboxUid;

    /// <summary>
    /// Fired whenever new emails arrive in Inbox (or on initial live sync / unread count update).
    /// Parameters: (newMessages, totalUnreadCount, isInitialSync).
    /// </summary>
    public event Action<List<EmailMessageDto>, int, bool>? InboxLiveUpdated;

    public EmailService(SettingsService settings)
    {
        _settings = settings;
        _attachmentsCacheDir = Path.Combine(Path.GetTempPath(), "FSMVU_MailAttachments");
        _imgCacheDir = Path.Combine(_attachmentsCacheDir, "img_cache");
        Directory.CreateDirectory(_attachmentsCacheDir);
        Directory.CreateDirectory(_imgCacheDir);
    }

    public void StartOrRestartLiveMonitor()
    {
        StopLiveMonitor();

        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
            return;

        lock (_monitorLock)
        {
            _monitorCts = new CancellationTokenSource();
            var ct = _monitorCts.Token;
            _ = Task.Run(() => RunLiveMonitorLoopAsync(ct), ct);
        }
    }

    public void StopLiveMonitor()
    {
        lock (_monitorLock)
        {
            if (_monitorCts is not null)
            {
                try { _monitorCts.Cancel(); } catch { }
                try { _monitorCts.Dispose(); } catch { }
                _monitorCts = null;
            }
        }
    }

    private async Task RunLiveMonitorLoopAsync(CancellationToken ct)
    {
        bool initialSent = false;
        int lastUnread = -1;

        while (!ct.IsCancellationRequested)
        {
            var cfg = _settings.Current;
            var email = (cfg.MailAddress ?? "").Trim();
            var pass = _settings.GetDecryptedMailPassword();
            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
                return;

            try
            {
                using var client = new ImapClient { Timeout = 25000 };
                await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
                await client.AuthenticateAsync(email, pass, ct);

                var inbox = client.Inbox;
                await inbox.OpenAsync(FolderAccess.ReadOnly, ct);

                var unreadUids = await inbox.SearchAsync(SearchQuery.NotSeen, ct);
                int unreadCount = unreadUids.Count;

                // Initial bootstrap load so badge & inbox list are warm immediately
                if (!initialSent)
                {
                    int total = inbox.Count;
                    var initialMsgs = new List<EmailMessageDto>();
                    if (total > 0)
                    {
                        int start = Math.Max(0, total - 35);
                        var sums = await inbox.FetchAsync(start, total - 1,
                            MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope, ct);
                        foreach (var s in sums.OrderByDescending(x => x.Date))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (s.UniqueId.Id > _highestSeenInboxUid) _highestSeenInboxUid = s.UniqueId.Id;
                            var mime = await inbox.GetMessageAsync(s.UniqueId, ct);
                            initialMsgs.Add(await BuildEmailDtoAsync(mime, s.UniqueId.Id, "inbox",
                                !(s.Flags?.HasFlag(MessageFlags.Seen) ?? true), ct));
                        }
                    }
                    initialSent = true;
                    lastUnread = unreadCount;
                    InboxLiveUpdated?.Invoke(initialMsgs, unreadCount, true);
                }
                else
                {
                    // Catch any messages arrived while disconnected
                    lastUnread = await CheckAndEmitNewInboxMessagesAsync(inbox, lastUnread, ct);
                }

                // Live IMAP IDLE loop (wakes instantly on Gmail EXISTS / EXPUNGE push, cycles every 3.5 min)
                while (!ct.IsCancellationRequested && client.IsConnected)
                {
                    using var idleDone = new CancellationTokenSource(TimeSpan.FromMinutes(3.5));

                    void OnFolderChanged(object? sender, EventArgs e)
                    {
                        try { idleDone.Cancel(); } catch { }
                    }

                    inbox.CountChanged += OnFolderChanged;
                    inbox.MessageExpunged += OnFolderChanged;
                    try
                    {
                        if (client.Capabilities.Contains(ImapCapability.Idle))
                        {
                            await client.IdleAsync(idleDone.Token, ct);
                        }
                        else
                        {
                            await Task.Delay(TimeSpan.FromSeconds(15), ct);
                            await client.NoOpAsync(ct);
                        }
                    }
                    finally
                    {
                        inbox.CountChanged -= OnFolderChanged;
                        inbox.MessageExpunged -= OnFolderChanged;
                    }

                    if (ct.IsCancellationRequested) break;
                    lastUnread = await CheckAndEmitNewInboxMessagesAsync(inbox, lastUnread, ct);
                }

                if (client.IsConnected)
                    await client.DisconnectAsync(true, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (AuthenticationException)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch { break; }
            }
            catch
            {
                try { await Task.Delay(TimeSpan.FromSeconds(8), ct); } catch { break; }
            }
        }
    }

    private async Task<int> CheckAndEmitNewInboxMessagesAsync(IMailFolder inbox, int lastUnread, CancellationToken ct)
    {
        var newMsgs = new List<EmailMessageDto>();
        if (_highestSeenInboxUid > 0)
        {
            var range = new UniqueIdRange(new UniqueId(_highestSeenInboxUid + 1), UniqueId.MaxValue);
            var uids = await inbox.SearchAsync(SearchQuery.Uids(range), ct);
            var strictlyNew = uids.Where(u => u.Id > _highestSeenInboxUid).OrderBy(u => u.Id).ToList();

            if (strictlyNew.Count > 0)
            {
                var sums = await inbox.FetchAsync(strictlyNew, MessageSummaryItems.UniqueId | MessageSummaryItems.Flags, ct);
                var flagByUid = sums.ToDictionary(s => s.UniqueId.Id, s => !(s.Flags?.HasFlag(MessageFlags.Seen) ?? true));

                foreach (var u in strictlyNew)
                {
                    var mime = await inbox.GetMessageAsync(u, ct);
                    bool isUnread = flagByUid.TryGetValue(u.Id, out var ur) ? ur : true;
                    newMsgs.Add(await BuildEmailDtoAsync(mime, u.Id, "inbox", isUnread, ct));
                    if (u.Id > _highestSeenInboxUid) _highestSeenInboxUid = u.Id;
                }
                newMsgs = newMsgs.OrderByDescending(m => m.DateIso).ToList();
            }
        }
        else if (inbox.Count > 0)
        {
            var lastSum = (await inbox.FetchAsync(inbox.Count - 1, inbox.Count - 1, MessageSummaryItems.UniqueId, ct)).FirstOrDefault();
            if (lastSum is not null) _highestSeenInboxUid = lastSum.UniqueId.Id;
        }

        var unreadCount = (await inbox.SearchAsync(SearchQuery.NotSeen, ct)).Count;
        if (newMsgs.Count > 0)
        {
            InboxLiveUpdated?.Invoke(newMsgs, unreadCount, false);
            return unreadCount;
        }
        if (unreadCount != lastUnread)
        {
            InboxLiveUpdated?.Invoke(new List<EmailMessageDto>(), unreadCount, true);
            return unreadCount;
        }
        return lastUnread;
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        string address, string? rawPassword, string imapHost, int imapPort, CancellationToken ct = default)
    {
        var email = (address ?? "").Trim();
        var pass = !string.IsNullOrWhiteSpace(rawPassword)
            ? rawPassword.Trim()
            : _settings.GetDecryptedMailPassword();

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
            return (false, "E-posta adresi ve Google Uygulama Şifresi gereklidir.");

        try
        {
            using var client = new ImapClient { Timeout = 15000 };
            await client.ConnectAsync(imapHost, imapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);
            var inbox = client.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct);
            int total = inbox.Count;
            await client.DisconnectAsync(true, ct);
            return (true, $"@fsm.edu.tr bağlantısı doğrulandı! Gelen kutusunda {total} ileti görünüyor.");
        }
        catch (Exception ex)
        {
            return (false, $"Bağlantı başarısız: {ex.Message}");
        }
    }

    public async Task<(bool Ok, List<EmailMessageDto> Messages, string Message)> FetchFolderAsync(
        string folderKey = "inbox", int limit = 35, CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
            return (false, new List<EmailMessageDto>(), "E-posta hesabı henüz bağlanmadı.");

        try
        {
            using var client = new ImapClient { Timeout = 25000 };
            await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);

            var folder = ResolveFolder(client, folderKey);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);

            var count = folder.Count;
            if (count == 0)
            {
                await client.DisconnectAsync(true, ct);
                return (true, new List<EmailMessageDto>(), "Bu klasör boş.");
            }

            int start = Math.Max(0, count - limit);
            var summaries = await folder.FetchAsync(start, count - 1,
                MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope, ct);

            var results = new List<EmailMessageDto>();
            foreach (var sum in summaries.OrderByDescending(s => s.Date))
            {
                ct.ThrowIfCancellationRequested();
                if (folderKey.Equals("inbox", StringComparison.OrdinalIgnoreCase) && sum.UniqueId.Id > _highestSeenInboxUid)
                    _highestSeenInboxUid = sum.UniqueId.Id;

                var mime = await folder.GetMessageAsync(sum.UniqueId, ct);
                var dto = await BuildEmailDtoAsync(mime, sum.UniqueId.Id, folderKey,
                    !(sum.Flags?.HasFlag(MessageFlags.Seen) ?? true), ct);
                results.Add(dto);
            }

            await client.DisconnectAsync(true, ct);
            return (true, results, $"{results.Count} ileti yüklendi.");
        }
        catch (Exception ex)
        {
            return (false, new List<EmailMessageDto>(), $"Klasör okunamadı: {ex.Message}");
        }
    }

    private async Task<EmailMessageDto> BuildEmailDtoAsync(
        MimeMessage mime, uint uid, string folderKey, bool isUnread, CancellationToken ct)
    {
        var from = mime.From.Mailboxes.FirstOrDefault();
        var toList = string.Join(", ", mime.To.Mailboxes.Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Address : $"{m.Name} <{m.Address}>"));
        var body = ExtractPlainBody(mime);
        var inlinedCids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var htmlBody = await BuildRichPreviewHtmlAsync(mime, inlinedCids, ct);
        var subject = mime.Subject ?? "(Konusuz)";

        var preview = Regex.Replace(body.Replace("\n", " "), @"\[image:[^\]]*\]", "", RegexOptions.IgnoreCase);
        preview = Regex.Replace(preview, @"\s+", " ").Trim();
        if (preview.Length > 165) preview = preview[..165] + "…";

        var attachments = new List<EmailAttachmentDto>();
        int rawIdx = 0;
        foreach (var entity in mime.Attachments)
        {
            int curIdx = rawIdx++;
            if (entity is MimePart part)
            {
                var cid = (part.ContentId ?? "").Trim().Trim('<', '>', ' ');
                bool isInlineOnly = !string.IsNullOrEmpty(cid) && inlinedCids.Contains(cid) &&
                                    !string.Equals(part.ContentDisposition?.Disposition, ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase);
                if (isInlineOnly) continue;

                var fileName = part.FileName ?? $"ek_{curIdx + 1}";
                long size = part.ContentDisposition?.Size ?? 0;
                if (size <= 0 && part.Content is not null)
                {
                    using var ms = new MemoryStream();
                    part.Content.DecodeTo(ms);
                    size = ms.Length;
                }
                attachments.Add(new EmailAttachmentDto
                {
                    Index = curIdx,
                    FileName = fileName,
                    ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                    Extension = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant(),
                    SizeBytes = size
                });
            }
            else if (entity is MessagePart rfc822)
            {
                var fileName = rfc822.ContentDisposition?.FileName ?? $"ileti_{curIdx + 1}.eml";
                attachments.Add(new EmailAttachmentDto
                {
                    Index = curIdx,
                    FileName = fileName,
                    ContentType = "message/rfc822",
                    Extension = "EML",
                    SizeBytes = 0
                });
            }
        }

        return new EmailMessageDto
        {
            Uid = uid.ToString(),
            FolderKey = folderKey,
            FromName = string.IsNullOrWhiteSpace(from?.Name) ? (from?.Address ?? "Bilinmeyen") : from.Name,
            FromAddress = from?.Address ?? "",
            ToDisplay = toList,
            Subject = subject,
            DateDisplay = mime.Date.LocalDateTime.ToString("dd.MM.yyyy HH:mm"),
            DateIso = mime.Date.LocalDateTime.ToString("yyyy-MM-ddTHH:mm:ss"),
            Preview = preview,
            BodyText = body.Length > 14000 ? body[..14000] : body,
            HtmlBody = htmlBody,
            Category = ClassifyEmailCategory(subject, body),
            IsUnread = isUnread,
            MessageId = mime.MessageId ?? "",
            Attachments = attachments
        };
    }

    /// <summary>
    /// Builds rich, safe HTML preview for an email message:
    /// 1) Resolves all inline cid: MIME parts from BodyParts into data:image/...;base64,... URIs
    /// 2) Proxies & disk-caches external http/https signature images to prevent WebView2 mixed-content/referrer breaks
    /// 3) Preserves full HTML up to 4 MB so base64 corporate signatures are never truncated!
    /// </summary>
    public async Task<string> BuildRichPreviewHtmlAsync(
        MimeMessage mime, HashSet<string>? inlinedContentIds = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mime.HtmlBody)) return "";

        var clean = Regex.Replace(mime.HtmlBody, @"<(script|iframe|object|embed|form)[^>]*>.*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        clean = Regex.Replace(clean, @"\son\w+\s*=\s*([""']).*?\1", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);

        // 1. Build Content-Id -> data URI dictionary from all MIME BodyParts
        var cidMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var bp in mime.BodyParts)
        {
            if (bp is not MimePart part || string.IsNullOrWhiteSpace(part.ContentId) || part.Content is null) continue;
            var key = part.ContentId.Trim().Trim('<', '>', ' ');
            if (string.IsNullOrEmpty(key)) continue;

            try
            {
                using var ms = new MemoryStream();
                part.Content.DecodeTo(ms);
                if (ms.Length is <= 0 or > 3_000_000) continue;
                var mimeType = part.ContentType?.MimeType;
                if (string.IsNullOrWhiteSpace(mimeType) || mimeType == "application/octet-stream")
                {
                    var ext = Path.GetExtension(part.FileName ?? "").ToLowerInvariant();
                    mimeType = ext switch
                    {
                        ".jpg" or ".jpeg" => "image/jpeg",
                        ".gif" => "image/gif",
                        ".webp" => "image/webp",
                        ".svg" => "image/svg+xml",
                        _ => "image/png"
                    };
                }
                var dataUri = $"data:{mimeType};base64,{Convert.ToBase64String(ms.ToArray())}";
                cidMap[key] = dataUri;
                cidMap[Uri.UnescapeDataString(key)] = dataUri;
            }
            catch { }
        }

        if (cidMap.Count > 0)
        {
            clean = Regex.Replace(clean, @"src\s*=\s*([""'])cid:([^""']+)\1", m =>
            {
                var q = m.Groups[1].Value;
                var rawCid = WebUtility.HtmlDecode(m.Groups[2].Value).Trim().Trim('<', '>', ' ');
                if (cidMap.TryGetValue(rawCid, out var dataUri) || cidMap.TryGetValue(Uri.UnescapeDataString(rawCid), out dataUri))
                {
                    inlinedContentIds?.Add(rawCid);
                    return $"src={q}{dataUri}{q}";
                }
                return m.Value;
            }, RegexOptions.IgnoreCase);
        }

        // 2. Proxy & disk-cache up to 6 external signature/body images (fixes http:// mixed-content & Google mail-sig referrer!)
        var extMatches = Regex.Matches(clean, @"<img\b[^>]*?\bsrc\s*=\s*([""'])(https?://[^""']+)\1", RegexOptions.IgnoreCase);
        var uniqueExtUrls = new List<string>();
        foreach (Match em in extMatches)
        {
            var u = WebUtility.HtmlDecode(em.Groups[2].Value).Trim();
            if (!uniqueExtUrls.Contains(u, StringComparer.OrdinalIgnoreCase))
                uniqueExtUrls.Add(u);
            if (uniqueExtUrls.Count >= 6) break;
        }

        foreach (var extUrl in uniqueExtUrls)
        {
            var dataUri = await TryFetchCachedImageDataUriAsync(extUrl, ct);
            if (!string.IsNullOrEmpty(dataUri))
            {
                clean = clean.Replace($"\"{extUrl}\"", $"\"{dataUri}\"", StringComparison.OrdinalIgnoreCase)
                             .Replace($"'{extUrl}'", $"'{dataUri}'", StringComparison.OrdinalIgnoreCase)
                             .Replace($"\"{WebUtility.HtmlEncode(extUrl)}\"", $"\"{dataUri}\"", StringComparison.OrdinalIgnoreCase);
            }
        }

        // Add referrerpolicy="no-referrer" to any remaining external <img> tags
        clean = Regex.Replace(clean, @"<img\b(?![^>]*referrerpolicy)", "<img referrerpolicy=\"no-referrer\"", RegexOptions.IgnoreCase);

        return clean.Length > 4_000_000 ? clean[..4_000_000] : clean;
    }

    private async Task<string?> TryFetchCachedImageDataUriAsync(string url, CancellationToken ct)
    {
        try
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16].ToLowerInvariant();
            var dataFile = Path.Combine(_imgCacheDir, hash + ".bin");
            var mimeFile = Path.Combine(_imgCacheDir, hash + ".mime");

            if (File.Exists(dataFile) && File.Exists(mimeFile))
            {
                var cachedMime = await File.ReadAllTextAsync(mimeFile, ct);
                var cachedBytes = await File.ReadAllBytesAsync(dataFile, ct);
                if (cachedBytes.Length > 0 && cachedMime.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                    return $"data:{cachedMime};base64,{Convert.ToBase64String(cachedBytes)}";
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await ImgHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var ctHeader = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (!ctHeader.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return null;
            if (resp.Content.Headers.ContentLength > 2_000_000) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length is <= 0 or > 2_000_000) return null;

            try
            {
                await File.WriteAllBytesAsync(dataFile, bytes, ct);
                await File.WriteAllTextAsync(mimeFile, ctHeader, ct);
            }
            catch { }

            return $"data:{ctHeader};base64,{Convert.ToBase64String(bytes)}";
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Ok, string? LocalPath, string FileName, string Message)> DownloadAttachmentAsync(
        string folderKey, uint uid, int attachmentIndex, string? customSavePath = null, CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
            return (false, null, "", "E-posta oturumu bağlı değil.");

        try
        {
            using var client = new ImapClient { Timeout = 30000 };
            await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);

            var folder = ResolveFolder(client, folderKey);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            var mime = await folder.GetMessageAsync(new UniqueId(uid), ct);
            await client.DisconnectAsync(true, ct);

            var attList = mime.Attachments.ToList();
            if (attachmentIndex < 0 || attachmentIndex >= attList.Count)
                return (false, null, "", "Ek dosya bulunamadı.");

            var entity = attList[attachmentIndex];
            string fileName = (entity as MimePart)?.FileName ?? $"ek_{attachmentIndex + 1}";
            var safeName = SanitizeFileName(fileName);
            var outPath = string.IsNullOrWhiteSpace(customSavePath)
                ? Path.Combine(_attachmentsCacheDir, $"{uid}_{attachmentIndex}_{safeName}")
                : customSavePath;

            await using var fs = File.Create(outPath);
            if (entity is MimePart part && part.Content is not null)
                await part.Content.DecodeToAsync(fs, ct);
            else if (entity is MessagePart rfc && rfc.Message is not null)
                await rfc.Message.WriteToAsync(fs, ct);

            return (true, outPath, fileName, "Ek dosya indirildi.");
        }
        catch (Exception ex)
        {
            return (false, null, "", $"Ek indirilemedi: {ex.Message}");
        }
    }

    public async Task<string> ExtractAttachmentsTextForAiAsync(
        string folderKey, uint uid, CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass)) return "";

        try
        {
            using var client = new ImapClient { Timeout = 25000 };
            await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);
            var folder = ResolveFolder(client, folderKey);
            await folder.OpenAsync(FolderAccess.ReadOnly, ct);
            var mime = await folder.GetMessageAsync(new UniqueId(uid), ct);
            await client.DisconnectAsync(true, ct);

            var sb = new StringBuilder();
            int idx = 0;
            foreach (var entity in mime.Attachments.Take(4))
            {
                if (entity is not MimePart part || part.Content is null) continue;
                var fileName = part.FileName ?? $"ek_{++idx}";
                var ext = Path.GetExtension(fileName).ToLowerInvariant();
                if (ext is not (".pdf" or ".docx" or ".xlsx" or ".txt" or ".csv" or ".md")) continue;

                var tmp = Path.Combine(_attachmentsCacheDir, $"ai_{uid}_{idx}_{SanitizeFileName(fileName)}");
                await using (var fs = File.Create(tmp))
                    await part.Content.DecodeToAsync(fs, ct);

                try
                {
                    var extracted = ext switch
                    {
                        ".pdf" => ExtractPdfPreview(tmp, 4000),
                        ".docx" => ExtractDocxPreview(tmp, 4000),
                        ".xlsx" => ExtractXlsxPreview(tmp, 4000),
                        _ => File.ReadAllText(tmp, Encoding.UTF8)
                    };
                    extracted = DocumentParserService.CleanText(extracted);
                    if (extracted.Length > 3800) extracted = extracted[..3800] + "…";
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        sb.AppendLine($"--- EKLİ DOSYA: {fileName} ---");
                        sb.AppendLine(extracted);
                        sb.AppendLine();
                    }
                }
                catch { }
            }
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    public async Task<(bool Ok, string Message)> SetReadFlagAsync(
        string folderKey, uint uid, bool markAsRead, CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
            return (false, "E-posta bağlı değil.");

        try
        {
            using var client = new ImapClient { Timeout = 15000 };
            await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);
            var folder = ResolveFolder(client, folderKey);
            await folder.OpenAsync(FolderAccess.ReadWrite, ct);
            if (markAsRead)
                await folder.AddFlagsAsync(new UniqueId(uid), MessageFlags.Seen, true, ct);
            else
                await folder.RemoveFlagsAsync(new UniqueId(uid), MessageFlags.Seen, true, ct);
            await client.DisconnectAsync(true, ct);
            return (true, markAsRead ? "Okundu işaretlendi." : "Okunmadı işaretlendi.");
        }
        catch (Exception ex)
        {
            return (false, $"Durum güncellenemedi: {ex.Message}");
        }
    }

    /// <summary>
    /// Scans user's Sent folder on @fsm.edu.tr to auto-detect their real existing Gmail HTML/Image or Text signature!
    /// Extracts gmail_signature blocks, saves embedded cid: or hosted signature images locally into SignaturesDir.
    /// </summary>
    public async Task<(bool Ok, string DetectedText, string DetectedHtml, string ImagePath, string Message)> DetectSignatureFromSentAsync(
        CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
            return (false, "", "", "", "Önce @fsm.edu.tr hesabınızı bağlayın.");

        try
        {
            using var client = new ImapClient { Timeout = 25000 };
            await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);
            var sent = ResolveFolder(client, "sent");
            await sent.OpenAsync(FolderAccess.ReadOnly, ct);
            int cnt = sent.Count;
            if (cnt == 0)
            {
                await client.DisconnectAsync(true, ct);
                return (false, "", "", "", "Gönderilenler klasöründe ileti bulunamadı.");
            }

            int start = Math.Max(0, cnt - 15);
            var sums = await sent.FetchAsync(start, cnt - 1, MessageSummaryItems.UniqueId, ct);

            string foundText = "";
            string foundHtml = "";
            string savedImgPath = "";

            foreach (var s in sums.OrderByDescending(x => x.UniqueId.Id))
            {
                var mime = await sent.GetMessageAsync(s.UniqueId, ct);

                // 1. Check HTML for real Gmail / Outlook signature div (including corporate banner image signatures!)
                if (!string.IsNullOrWhiteSpace(mime.HtmlBody))
                {
                    var sigHtml = AnnouncementSyncService.ExtractDivByClass(mime.HtmlBody, "gmail_signature");
                    if (string.IsNullOrWhiteSpace(sigHtml))
                    {
                        var smartM = Regex.Match(mime.HtmlBody, @"<div[^>]*data-smartmail=[""']gmail_signature[""'][^>]*>", RegexOptions.IgnoreCase);
                        if (smartM.Success)
                            sigHtml = ExtractBalancedDivFromIndex(mime.HtmlBody, smartM.Index + smartM.Length);
                    }
                    if (string.IsNullOrWhiteSpace(sigHtml))
                    {
                        var outM = Regex.Match(mime.HtmlBody, @"<div[^>]*id=[""']Signature[""'][^>]*>", RegexOptions.IgnoreCase);
                        if (outM.Success)
                            sigHtml = ExtractBalancedDivFromIndex(mime.HtmlBody, outM.Index + outM.Length);
                    }

                    if (!string.IsNullOrWhiteSpace(sigHtml))
                    {
                        // Extract embedded cid: or external signature image to disk
                        var cidImgM = Regex.Match(sigHtml, @"src\s*=\s*[""']cid:([^""']+)[""']", RegexOptions.IgnoreCase);
                        if (cidImgM.Success)
                        {
                            var targetCid = WebUtility.HtmlDecode(cidImgM.Groups[1].Value).Trim().Trim('<', '>', ' ');
                            var matchingPart = mime.BodyParts.OfType<MimePart>().FirstOrDefault(p =>
                                !string.IsNullOrWhiteSpace(p.ContentId) &&
                                p.ContentId.Trim().Trim('<', '>', ' ').Equals(targetCid, StringComparison.OrdinalIgnoreCase));
                            if (matchingPart?.Content is not null)
                            {
                                var ext = Path.GetExtension(matchingPart.FileName ?? "");
                                if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                                savedImgPath = Path.Combine(_settings.SignaturesDir, $"sig_auto_{DateTime.Now:yyyyMMddHHmmss}{ext}");
                                await using var fs = File.Create(savedImgPath);
                                await matchingPart.Content.DecodeToAsync(fs, ct);
                            }
                        }
                        else
                        {
                            var extImgM = Regex.Match(sigHtml, @"<img\b[^>]*\bsrc\s*=\s*[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase);
                            if (extImgM.Success)
                            {
                                var imgUrl = WebUtility.HtmlDecode(extImgM.Groups[1].Value).Trim();
                                try
                                {
                                    var resp = await ImgHttp.GetAsync(imgUrl, ct);
                                    if (resp.IsSuccessStatusCode)
                                    {
                                        var ctImg = resp.Content.Headers.ContentType?.MediaType ?? "image/png";
                                        if (ctImg.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                                        {
                                            var ext = ctImg.Contains("jpeg") ? ".jpg" : ctImg.Contains("gif") ? ".gif" : ".png";
                                            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                                            if (bytes.Length is > 0 and < 2_500_000)
                                            {
                                                savedImgPath = Path.Combine(_settings.SignaturesDir, $"sig_auto_{DateTime.Now:yyyyMMddHHmmss}{ext}");
                                                await File.WriteAllBytesAsync(savedImgPath, bytes, ct);
                                            }
                                        }
                                    }
                                }
                                catch { }
                            }
                        }

                        var plainFromSig = Regex.Replace(sigHtml, @"<(br|p|div|tr)[^>]*>", "\n", RegexOptions.IgnoreCase);
                        plainFromSig = Regex.Replace(plainFromSig, @"<[^>]+>", " ");
                        foundText = DocumentParserService.CleanText(WebUtility.HtmlDecode(plainFromSig));
                        foundHtml = Regex.Replace(sigHtml, @"<img\b[^>]*>", "", RegexOptions.IgnoreCase).Trim();
                        if (!string.IsNullOrWhiteSpace(foundText) || !string.IsNullOrWhiteSpace(savedImgPath))
                            break;
                    }
                }

                // 2. Fallback: plain-text signature detection
                var body = ExtractPlainBody(mime);
                var cutIdx = Regex.Match(body, @"(?m)^(?:>|---+\s*Original|On .+ wrote:|.+ tarihinde .+ yazdı:)", RegexOptions.IgnoreCase);
                var ownPart = cutIdx.Success ? body[..cutIdx.Index].Trim() : body.Trim();

                var dashIdx = ownPart.LastIndexOf("\n--", StringComparison.Ordinal);
                if (dashIdx >= 0 && ownPart.Length - dashIdx <= 600)
                {
                    foundText = ownPart[(dashIdx + 3)..].Trim();
                    break;
                }

                var signMatch = Regex.Match(ownPart,
                    @"(?is)((?:Saygılar[ıi]mla|İyi çalışmalar|Kolaylıklar|Sevgiler|Best regards)[^\z]{15,480})$");
                if (signMatch.Success)
                {
                    foundText = signMatch.Groups[1].Value.Trim();
                    break;
                }
            }

            await client.DisconnectAsync(true, ct);
            if (!string.IsNullOrWhiteSpace(foundText) || !string.IsNullOrWhiteSpace(savedImgPath))
            {
                var detail = !string.IsNullOrWhiteSpace(savedImgPath)
                    ? "Gönderilmiş maillerinizdeki görsel/HTML kurumsal imzanız otomatik algılandı! İnceleyip kaydedebilirsiniz."
                    : "Gönderilmiş maillerinizdeki metin imzanız otomatik bulundu! İnceleyip kaydedebilirsiniz.";
                return (true, foundText, foundHtml, savedImgPath, detail);
            }
            return (false, "", "", "", "Gönderilmiş son maillerde kayıtlı imza algılanamadı — aşağıdan metin veya görsel imzanızı yükleyebilirsiniz.");
        }
        catch (Exception ex)
        {
            return (false, "", "", "", $"Gönderilenler klasörü taranamadı: {ex.Message}");
        }
    }

    private static string ExtractBalancedDivFromIndex(string html, int contentStart)
    {
        var tagRegex = new Regex(@"<(/?)div\b[^>]*>", RegexOptions.IgnoreCase);
        int depth = 1;
        foreach (Match tm in tagRegex.Matches(html, contentStart))
        {
            if (tm.Groups[1].Value == "/") depth--;
            else depth++;
            if (depth == 0)
                return html.Substring(contentStart, tm.Index - contentStart);
        }
        return "";
    }

    public async Task<(bool Ok, string Message)> SendApprovedReplyAsync(
        string toAddress,
        string? ccAddress,
        string subject,
        string bodyText,
        string? signatureId,
        List<string>? attachmentPaths,
        string? inReplyToMessageId = null,
        CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var fromEmail = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();

        if (string.IsNullOrWhiteSpace(fromEmail) || string.IsNullOrWhiteSpace(pass))
            return (false, "SMTP gönderimi için @fsm.edu.tr hesabı ve Uygulama Şifresi kayıtlı olmalıdır.");
        if (string.IsNullOrWhiteSpace(toAddress) || !toAddress.Contains('@'))
            return (false, "Geçerli bir alıcı e-posta adresi girin.");

        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("", fromEmail));
            foreach (var addr in toAddress.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (addr.Contains('@')) message.To.Add(MailboxAddress.Parse(addr));
            }
            if (!string.IsNullOrWhiteSpace(ccAddress))
            {
                foreach (var addr in ccAddress.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (addr.Contains('@')) message.Cc.Add(MailboxAddress.Parse(addr));
                }
            }

            message.Subject = string.IsNullOrWhiteSpace(subject) ? "Bilgilendirme" : subject.Trim();
            if (!string.IsNullOrWhiteSpace(inReplyToMessageId))
            {
                message.InReplyTo = inReplyToMessageId;
                message.References.Add(inReplyToMessageId);
            }

            var sig = ResolveSignature(cfg, signatureId);
            var builder = new BodyBuilder();

            var plainFinal = (bodyText ?? "").TrimEnd();
            if (sig is not null && !string.IsNullOrWhiteSpace(sig.TextBody))
            {
                plainFinal += "\n\n" + sig.TextBody.Trim();
            }
            builder.TextBody = plainFinal;

            if (sig is not null && (!string.IsNullOrWhiteSpace(sig.HtmlBody) || !string.IsNullOrWhiteSpace(sig.ImagePath)))
            {
                var htmlMain = WebUtility.HtmlEncode(bodyText ?? "").Replace("\r\n", "\n").Replace("\n", "<br/>");
                var sigHtml = !string.IsNullOrWhiteSpace(sig.HtmlBody)
                    ? sig.HtmlBody
                    : WebUtility.HtmlEncode(sig.TextBody ?? "").Replace("\r\n", "\n").Replace("\n", "<br/>");

                string imgTag = "";
                if (!string.IsNullOrWhiteSpace(sig.ImagePath) && File.Exists(sig.ImagePath))
                {
                    var linked = builder.LinkedResources.Add(sig.ImagePath);
                    linked.ContentId = MimeUtils.GenerateMessageId();
                    imgTag = $"<div style=\"margin-top:8px;\"><img src=\"cid:{linked.ContentId}\" style=\"max-width:480px;height:auto;\" alt=\"İmza\" /></div>";
                }

                builder.HtmlBody = $"<div style=\"font-family:Calibri,Arial,sans-serif;font-size:14px;color:#1E293B;line-height:1.55;\">{htmlMain}<br/><br/><div class=\"gmail_signature\">{sigHtml}{imgTag}</div></div>";
            }

            if (attachmentPaths is not null)
            {
                foreach (var p in attachmentPaths)
                {
                    if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                        builder.Attachments.Add(p);
                }
            }

            message.Body = builder.ToMessageBody();

            using var smtp = new SmtpClient { Timeout = 25000 };
            await smtp.ConnectAsync(cfg.SmtpHost, cfg.SmtpPort, SecureSocketOptions.StartTls, ct);
            await smtp.AuthenticateAsync(fromEmail, pass, ct);
            await smtp.SendAsync(message, ct);
            await smtp.DisconnectAsync(true, ct);

            return (true, $"E-posta onayınızla başarıyla gönderildi → {toAddress}");
        }
        catch (Exception ex)
        {
            return (false, $"E-posta gönderilemedi: {ex.Message}");
        }
    }

    private static EmailSignatureItem? ResolveSignature(AppSettings cfg, string? signatureId)
    {
        if (string.Equals(signatureId, "none", StringComparison.OrdinalIgnoreCase)) return null;
        if (!string.IsNullOrWhiteSpace(signatureId))
            return cfg.Signatures.FirstOrDefault(s => s.Id == signatureId);
        if (!string.IsNullOrWhiteSpace(cfg.DefaultSignatureId))
            return cfg.Signatures.FirstOrDefault(s => s.Id == cfg.DefaultSignatureId);
        return null;
    }

    private static IMailFolder ResolveFolder(ImapClient client, string folderKey)
    {
        return (folderKey ?? "inbox").ToLowerInvariant() switch
        {
            "sent" => TrySpecial(client, SpecialFolder.Sent) ?? client.Inbox,
            "drafts" => TrySpecial(client, SpecialFolder.Drafts) ?? client.Inbox,
            "starred" => TrySpecial(client, SpecialFolder.Flagged) ?? client.Inbox,
            "all" => TrySpecial(client, SpecialFolder.All) ?? client.Inbox,
            _ => client.Inbox
        };
    }

    private static IMailFolder? TrySpecial(ImapClient client, SpecialFolder sf)
    {
        try { return client.GetFolder(sf); } catch { return null; }
    }

    private static string ExtractPdfPreview(string path, int maxChars)
    {
        var sb = new StringBuilder();
        using var pdf = PdfDocument.Open(path);
        for (int p = 1; p <= Math.Min(pdf.NumberOfPages, 8); p++)
        {
            sb.AppendLine(pdf.GetPage(p).Text);
            if (sb.Length >= maxChars) break;
        }
        return sb.ToString();
    }

    private static string ExtractDocxPreview(string path, int maxChars)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("word/document.xml");
        if (entry is null) return "";
        using var s = entry.Open();
        var xdoc = XDocument.Load(s);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var sb = new StringBuilder();
        foreach (var p in xdoc.Descendants(w + "p"))
        {
            var line = string.Concat(p.Descendants(w + "t").Select(t => t.Value)).Trim();
            if (!string.IsNullOrEmpty(line)) sb.AppendLine(line);
            if (sb.Length >= maxChars) break;
        }
        return sb.ToString();
    }

    private static string ExtractXlsxPreview(string path, int maxChars)
    {
        using var zip = ZipFile.OpenRead(path);
        var sharedStrings = new List<string>();
        var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
        if (ssEntry is not null)
        {
            using var ssStream = ssEntry.Open();
            var ssDoc = XDocument.Load(ssStream);
            foreach (var si in ssDoc.Descendants().Where(e => e.Name.LocalName == "si"))
            {
                sharedStrings.Add(string.Concat(si.Descendants().Where(t => t.Name.LocalName == "t").Select(t => t.Value)));
            }
        }

        var sheetEntry = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml"));
        if (sheetEntry is null) return "";

        using var shStream = sheetEntry.Open();
        var shDoc = XDocument.Load(shStream);
        var sb = new StringBuilder();
        int rowCount = 0;

        foreach (var row in shDoc.Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cells = new List<string>();
            foreach (var c in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var tAttr = c.Attribute("t")?.Value ?? "";
                var vEl = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v");
                var val = vEl?.Value ?? "";
                if (tAttr == "s" && int.TryParse(val, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                    val = sharedStrings[idx];
                else if (tAttr == "inlineStr")
                    val = string.Concat(c.Descendants().Where(x => x.Name.LocalName == "t").Select(x => x.Value));
                if (!string.IsNullOrWhiteSpace(val)) cells.Add(val.Trim());
            }
            if (cells.Count > 0)
            {
                sb.AppendLine(string.Join(" | ", cells));
                rowCount++;
            }
            if (rowCount >= 45 || sb.Length >= maxChars) break;
        }
        return sb.ToString();
    }

    public static string ClassifyEmailCategory(string subject, string body)
    {
        var text = KnowledgeBaseService.NormalizeTr($"{subject} {body}");
        if (ContainsAny(text, "butunleme", "final", "vize", "mazeret sinav", "tek ders", "ek sinav", "not itiraz", "harf not", "sinav"))
            return "Sınav & Not";
        if (ContainsAny(text, "burs", "ucret", "taksit", "odeme", "indirim", "harc", "dekont", "fatura"))
            return "Burs & Ücret";
        if (ContainsAny(text, "yatay gecis", "cap", "cift anadal", "yandal", "dgs", "dikey gecis", "ek madde 1", "intibak", "muafiyet"))
            return "Yatay Geçiş / ÇAP";
        if (ContainsAny(text, "kayit dondur", "izinli sayil", "kayit sil", "ilisik kes", "gecici ayril"))
            return "Kayıt Dondurma / İlişik";
        if (ContainsAny(text, "mezuniyet", "diploma", "transkript", "cikis belgesi", "mezun"))
            return "Mezuniyet & Diploma";
        if (ContainsAny(text, "hazirlik", "ingilizce", "arapca", "tumer", "dil yeterlilik"))
            return "Hazırlık & Dil";
        if (ContainsAny(text, "ders kayit", "ekle birak", "danisman onay", "yaz okulu", "staj", "devam zorunlulugu"))
            return "Kayıt & Ders";
        if (ContainsAny(text, "uluslararasi", "yabanci uyruk", "ikamet", "pasaport", "international", "erasmus"))
            return "Uluslararası";
        return "Genel";
    }

    private static bool ContainsAny(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));

    private static string ExtractPlainBody(MimeMessage mime)
    {
        if (!string.IsNullOrWhiteSpace(mime.TextBody))
            return DocumentParserService.CleanText(mime.TextBody);
        if (!string.IsNullOrWhiteSpace(mime.HtmlBody))
        {
            var s = Regex.Replace(mime.HtmlBody, @"<(script|style)[^>]*>.*?</\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            s = Regex.Replace(s, @"<(br|p|div|li|tr)[^>]*>", "\n", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"<[^>]+>", " ");
            return DocumentParserService.CleanText(WebUtility.HtmlDecode(s));
        }
        return "";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
