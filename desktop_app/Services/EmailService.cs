using System.Text;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Connects to @fsm.edu.tr (Google Workspace Gmail IMAP/SMTP) using MailKit,
/// categorizes incoming student/staff emails automatically, and sends human-approved replies.
/// Never sends any email automatically without explicit user confirmation.
/// </summary>
public sealed class EmailService
{
    private readonly SettingsService _settings;

    public EmailService(SettingsService settings)
    {
        _settings = settings;
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        string address, string? rawPassword, string imapHost, int imapPort, CancellationToken ct = default)
    {
        var email = (address ?? "").Trim();
        var pass = !string.IsNullOrWhiteSpace(rawPassword)
            ? rawPassword.Trim()
            : _settings.GetDecryptedMailPassword();

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
        {
            return (false, "E-posta adresi ve Google Uygulama Şifresi gereklidir.");
        }

        try
        {
            using var client = new ImapClient();
            client.Timeout = 15000;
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
            return (false, $"Bağlantı başarısız: {ex.Message} (Google hesabında 2 Adımlı Doğrulama açıkken 'Uygulama Şifresi' oluşturmanız gerekir.)");
        }
    }

    public async Task<(bool Ok, List<EmailMessageDto> Messages, string Message)> FetchInboxAsync(
        int limit = 30, CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var email = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();

        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pass))
        {
            return (false, new List<EmailMessageDto>(), "E-posta hesabı henüz bağlanmadı. Aşağıdan @fsm.edu.tr ve Uygulama Şifrenizi girin veya Webmail ile açın.");
        }

        try
        {
            using var client = new ImapClient();
            client.Timeout = 20000;
            await client.ConnectAsync(cfg.ImapHost, cfg.ImapPort, SecureSocketOptions.SslOnConnect, ct);
            await client.AuthenticateAsync(email, pass, ct);

            var inbox = client.Inbox;
            await inbox.OpenAsync(FolderAccess.ReadOnly, ct);

            var count = inbox.Count;
            if (count == 0)
            {
                await client.DisconnectAsync(true, ct);
                return (true, new List<EmailMessageDto>(), "Gelen kutusu boş.");
            }

            int start = Math.Max(0, count - limit);
            var summaries = await inbox.FetchAsync(start, count - 1,
                MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Envelope, ct);

            var results = new List<EmailMessageDto>();
            foreach (var sum in summaries.OrderByDescending(s => s.Date))
            {
                ct.ThrowIfCancellationRequested();
                var mime = await inbox.GetMessageAsync(sum.UniqueId, ct);
                var from = mime.From.Mailboxes.FirstOrDefault();
                var body = ExtractPlainBody(mime);
                var subject = mime.Subject ?? "(Konusuz)";
                var preview = body.Replace("\n", " ");
                preview = Regex.Replace(preview, @"\s+", " ").Trim();
                if (preview.Length > 170) preview = preview[..170] + "…";

                results.Add(new EmailMessageDto
                {
                    Uid = sum.UniqueId.Id.ToString(),
                    FromName = string.IsNullOrWhiteSpace(from?.Name) ? (from?.Address ?? "Bilinmeyen") : from.Name,
                    FromAddress = from?.Address ?? "",
                    Subject = subject,
                    DateDisplay = mime.Date.LocalDateTime.ToString("dd.MM.yyyy HH:mm"),
                    DateIso = mime.Date.LocalDateTime.ToString("yyyy-MM-ddTHH:mm:ss"),
                    Preview = preview,
                    BodyText = body.Length > 8000 ? body[..8000] : body,
                    Category = ClassifyEmailCategory(subject, body),
                    IsUnread = !(sum.Flags?.HasFlag(MessageFlags.Seen) ?? true),
                    MessageId = mime.MessageId ?? ""
                });
            }

            await client.DisconnectAsync(true, ct);
            return (true, results, $"Son {results.Count} ileti yüklendi ve konularına göre kategorilendi.");
        }
        catch (Exception ex)
        {
            return (false, new List<EmailMessageDto>(), $"Gelen kutusu okunamadı: {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> SendApprovedReplyAsync(
        string toAddress,
        string subject,
        string bodyText,
        string? inReplyToMessageId = null,
        CancellationToken ct = default)
    {
        var cfg = _settings.Current;
        var fromEmail = (cfg.MailAddress ?? "").Trim();
        var pass = _settings.GetDecryptedMailPassword();

        if (string.IsNullOrWhiteSpace(fromEmail) || string.IsNullOrWhiteSpace(pass))
        {
            return (false, "SMTP gönderimi için @fsm.edu.tr hesabı ve Uygulama Şifresi kayıtlı olmalıdır.");
        }
        if (string.IsNullOrWhiteSpace(toAddress) || !toAddress.Contains('@'))
        {
            return (false, "Geçerli bir alıcı e-posta adresi girin.");
        }

        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("FSMVÜ Öğrenci İşleri Direktörlüğü", fromEmail));
            message.To.Add(MailboxAddress.Parse(toAddress.Trim()));
            message.Subject = string.IsNullOrWhiteSpace(subject) ? "FSMVÜ Öğrenci İşleri Bilgilendirme" : subject.Trim();

            if (!string.IsNullOrWhiteSpace(inReplyToMessageId))
            {
                message.InReplyTo = inReplyToMessageId;
                message.References.Add(inReplyToMessageId);
            }

            message.Body = new TextPart("plain") { Text = bodyText ?? "" };

            using var smtp = new SmtpClient();
            smtp.Timeout = 20000;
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

    public static string ClassifyEmailCategory(string subject, string body)
    {
        var text = KnowledgeBaseService.NormalizeTr($"{subject} {body}");

        if (ContainsAny(text, "butunleme", "final", "vize", "mazeret sinav", "tek ders", "ek sinav", "not itiraz", "harf not", "sinav"))
            return "Sınav & Not";
        if (ContainsAny(text, "burs", "ucret", "taksit", "odeme", "indirim", "harc", "dekont", "fatura"))
            return "Burs & Ücret";
        if (ContainsAny(text, "yatay gecis", "cap", "cift anadal", "yandal", "dgs", "dikey gecis", "ek madde 1", "intibak", "muafiyet"))
            return "Yatay Geçiş / ÇAP";
        if (ContainsAny(text, "kayit dondur", "izinli sayil", "kayit sil", "iliskik kes", "ilisik kes", "gecici ayril"))
            return "Kayıt Dondurma / İlişik";
        if (ContainsAny(text, "mezuniyet", "diploma", "transkript", "cikis belgesi", "mezun"))
            return "Mezuniyet & Diploma";
        if (ContainsAny(text, "hazirlik", "ingilizce", "arapca", "tumer", "dil yeterlilik", "muafiyet sinav"))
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
}
