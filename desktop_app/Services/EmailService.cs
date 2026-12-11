using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FsmvuMevzuatAsistani.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using MimeKit.Utils;
using UglyToad.PdfPig;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Full-featured @fsm.edu.tr (Google Workspace Gmail IMAP/SMTP) client built on MailKit 5.1.
/// Supports Inbox/Sent/Drafts/Starred folders, attachment listing/downloading/opening,
/// automatic text extraction from PDF/DOCX/XLSX/TXT/CSV attachments for AI analysis,
/// signature auto-detection from user's Sent folder, rich HTML+image signatures, and
/// human-approved SMTP sending with outbound attachments.
/// </summary>
public sealed class EmailService
{
    private readonly SettingsService _settings;
    private readonly string _attachmentsCacheDir;

    public EmailService(SettingsService settings)
    {
        _settings = settings;
        _attachmentsCacheDir = Path.Combine(Path.GetTempPath(), "FSMVU_MailAttachments");
        Directory.CreateDirectory(_attachmentsCacheDir);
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
                var mime = await folder.GetMessageAsync(sum.UniqueId, ct);
                var from = mime.From.Mailboxes.FirstOrDefault();
                var toList = string.Join(", ", mime.To.Mailboxes.Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Address : $"{m.Name} <{m.Address}>"));
                var body = ExtractPlainBody(mime);
                var htmlBody = SanitizeHtmlForPreview(mime.HtmlBody);
                var subject = mime.Subject ?? "(Konusuz)";
                var preview = Regex.Replace(body.Replace("\n", " "), @"\s+", " ").Trim();
                if (preview.Length > 165) preview = preview[..165] + "…";

                var attachments = new List<EmailAttachmentDto>();
                int attIdx = 0;
                foreach (var entity in mime.Attachments)
                {
                    attIdx++;
                    if (entity is MimePart part)
                    {
                        var fileName = part.FileName ?? $"ek_{attIdx}";
                        long size = part.ContentDisposition?.Size ?? 0;
                        if (size <= 0 && part.Content is not null)
                        {
                            using var ms = new MemoryStream();
                            part.Content.DecodeTo(ms);
                            size = ms.Length;
                        }
                        attachments.Add(new EmailAttachmentDto
                        {
                            Index = attIdx - 1,
                            FileName = fileName,
                            ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                            Extension = Path.GetExtension(fileName).TrimStart('.').ToUpperInvariant(),
                            SizeBytes = size
                        });
                    }
                    else if (entity is MessagePart rfc822)
                    {
                        var fileName = rfc822.ContentDisposition?.FileName ?? $"ileti_{attIdx}.eml";
                        attachments.Add(new EmailAttachmentDto
                        {
                            Index = attIdx - 1,
                            FileName = fileName,
                            ContentType = "message/rfc822",
                            Extension = "EML",
                            SizeBytes = 0
                        });
                    }
                }

                results.Add(new EmailMessageDto
                {
                    Uid = sum.UniqueId.Id.ToString(),
                    FolderKey = folderKey,
                    FromName = string.IsNullOrWhiteSpace(from?.Name) ? (from?.Address ?? "Bilinmeyen") : from.Name,
                    FromAddress = from?.Address ?? "",
                    ToDisplay = toList,
                    Subject = subject,
                    DateDisplay = mime.Date.LocalDateTime.ToString("dd.MM.yyyy HH:mm"),
                    DateIso = mime.Date.LocalDateTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    Preview = preview,
                    BodyText = body.Length > 12000 ? body[..12000] : body,
                    HtmlBody = htmlBody,
                    Category = ClassifyEmailCategory(subject, body),
                    IsUnread = !(sum.Flags?.HasFlag(MessageFlags.Seen) ?? true),
                    MessageId = mime.MessageId ?? "",
                    Attachments = attachments
                });
            }

            await client.DisconnectAsync(true, ct);
            return (true, results, $"{results.Count} ileti yüklendi.");
        }
        catch (Exception ex)
        {
            return (false, new List<EmailMessageDto>(), $"Klasör okunamadı: {ex.Message}");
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
            if (entity is MimePart part)
                await part.Content.DecodeToAsync(fs, ct);
            else if (entity is MessagePart rfc)
                await rfc.Message.WriteToAsync(fs, ct);

            return (true, outPath, fileName, "Ek dosya indirildi.");
        }
        catch (Exception ex)
        {
            return (false, null, "", $"Ek indirilemedi: {ex.Message}");
        }
    }

    /// <summary>
    /// Extracts readable text from all supported attachments (PDF, DOCX, XLSX, TXT, CSV)
    /// of a selected email so AI can truly read and analyze the attached files!
    /// </summary>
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
                if (entity is not MimePart part) continue;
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
    /// Scans the user's Sent folder on @fsm.edu.tr to auto-detect their real existing email signature!
    /// </summary>
    public async Task<(bool Ok, string DetectedText, string Message)> DetectSignatureFromSentAsync(CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
            return (false, "", "Önce @fsm.edu.tr hesabınızı bağlayın.");

        try
        {
            using var client = new ImapClient { Timeout = 20000 };
            await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);
            var sent = ResolveFolder(client, "sent");
            await sent.OpenAsync(FolderAccess.ReadOnly, ct);
            int cnt = sent.Count;
            if (cnt == 0)
            {
                await client.DisconnectAsync(true, ct);
                return (false, "", "Gönderilenler klasöründe ileti bulunamadı.");
            }

            int start = Math.Max(0, cnt - 12);
            var sums = await sent.FetchAsync(start, cnt - 1, MessageSummaryItems.UniqueId, ct);
            string foundSig = "";

            foreach (var s in sums.OrderByDescending(x => x.UniqueId.Id))
            {
                var mime = await sent.GetMessageAsync(s.UniqueId, ct);
                var body = ExtractPlainBody(mime);
                // Strip quoted previous replies (e.g., "On ... wrote:" or ">, ---")
                var cutIdx = Regex.Match(body, @"(?m)^(?:>|---+\s*Original|On .+ wrote:|.+ tarihinde .+ yazdı:)", RegexOptions.IgnoreCase);
                var ownPart = cutIdx.Success ? body[..cutIdx.Index].Trim() : body.Trim();

                // Look for Gmail "-- " signature separator or closing sign-off block
                var dashIdx = ownPart.LastIndexOf("\n--", StringComparison.Ordinal);
                if (dashIdx >= 0 && ownPart.Length - dashIdx <= 600)
                {
                    foundSig = ownPart[(dashIdx + 3)..].Trim();
                    break;
                }

                var signMatch = Regex.Match(ownPart,
                    @"(?is)((?:Saygılar[ıi]mla|İyi çalışmalar|Kolaylıklar|Sevgiler|Best regards)[^\z]{15,480})$");
                if (signMatch.Success)
                {
                    foundSig = signMatch.Groups[1].Value.Trim();
                    break;
                }
            }

            await client.DisconnectAsync(true, ct);
            if (!string.IsNullOrWhiteSpace(foundSig))
            {
                return (true, foundSig, "Gönderilmiş maillerinizdeki mevcut imzanız otomatik bulundu! İnceleyip kaydedebilirsiniz.");
            }
            return (false, "", "Gönderilmiş son maillerde standart metin imzası algılanamadı — aşağıdan metin veya görsel imzanızı ekleyebilirsiniz.");
        }
        catch (Exception ex)
        {
            return (false, "", $"Gönderilenler klasörü taranamadı: {ex.Message}");
        }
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

            // Build HTML body if user selected an HTML or Image signature
            if (sig is not null && (!string.IsNullOrWhiteSpace(sig.HtmlBody) || !string.IsNullOrWhiteSpace(sig.ImagePath)))
            {
                var htmlMain = System.Net.WebUtility.HtmlEncode(bodyText ?? "").Replace("\r\n", "\n").Replace("\n", "<br/>");
                var sigHtml = !string.IsNullOrWhiteSpace(sig.HtmlBody)
                    ? sig.HtmlBody
                    : System.Net.WebUtility.HtmlEncode(sig.TextBody ?? "").Replace("\r\n", "\n").Replace("\n", "<br/>");

                string imgTag = "";
                if (!string.IsNullOrWhiteSpace(sig.ImagePath) && File.Exists(sig.ImagePath))
                {
                    var linked = builder.LinkedResources.Add(sig.ImagePath);
                    linked.ContentId = MimeUtils.GenerateMessageId();
                    imgTag = $"<div style=\"margin-top:8px;\"><img src=\"cid:{linked.ContentId}\" style=\"max-width:480px;height:auto;\" alt=\"İmza\" /></div>";
                }

                builder.HtmlBody = $"<div style=\"font-family:Calibri,Arial,sans-serif;font-size:14px;color:#1E293B;line-height:1.55;\">{htmlMain}<br/><br/><div>{sigHtml}</div>{imgTag}</div>";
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

    private static string SanitizeHtmlForPreview(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        // Strip script/iframe/object/form tags for safe rendering inside sandboxed iframe
        var clean = Regex.Replace(html, @"<(script|iframe|object|embed|form)[^>]*>.*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        clean = Regex.Replace(clean, @"\son\w+\s*=\s*([""']).*?\1", "", RegexOptions.IgnoreCase);
        return clean.Length > 60000 ? clean[..60000] : clean;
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
            return DocumentParserService.CleanText(System.Net.WebUtility.HtmlDecode(s));
        }
        return "";
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
