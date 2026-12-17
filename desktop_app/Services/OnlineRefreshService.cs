using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Allows staff to fetch a new official FSMVU PDF/document directly by URL
/// (e.g. a newly published directive on fsm.edu.tr or ogrenci.fsm.edu.tr) and
/// automatically parse & index it into the local knowledge base.
/// </summary>
public sealed class OnlineRefreshService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    static OnlineRefreshService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("FSMVU-Mevzuat-Asistani/1.0 (+https://ogrenci.fsm.edu.tr)");
    }

    private readonly KnowledgeBaseService _kb;

    public OnlineRefreshService(KnowledgeBaseService kb)
    {
        _kb = kb;
    }

    public async Task<ImportResultDto> ImportFromUrlAsync(string url, string category, CancellationToken ct = default)
    {
        var result = new ImportResultDto();
        var cleanUrl = (url ?? "").Trim();

        if (!Uri.TryCreate(cleanUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            result.Success = false;
            result.Warnings.Add("Geçerli bir http:// veya https:// bağlantısı girin.");
            return result;
        }

        if (!await IsPublicExternalHostAsync(uri.Host))
        {
            result.Success = false;
            result.Warnings.Add("Güvenlik reddi: Yerel ağ veya iç sunucu adreslerinden belge indirilemez.");
            return result;
        }

        try
        {
            using var resp = await Http.GetAsync(uri, ct);
            resp.EnsureSuccessStatusCode();

            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);

            string ext;
            byte[] fileBytes = bytes;
            string fileStem = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath));
            if (string.IsNullOrWhiteSpace(fileStem) || fileStem.Length < 2)
            {
                fileStem = $"FSMVU_Web_{DateTime.Now:yyyyMMdd_HHmm}";
            }

            if (contentType.Contains("pdf", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                ext = ".pdf";
            }
            else if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                // Check if FSMVU page embeds an official PDF inside an <iframe>
                var html = System.Text.Encoding.UTF8.GetString(bytes);
                var iframePdf = Regex.Match(html, @"<iframe[^>]+src=[""']([^""']+\.pdf[^""']*)[""']", RegexOptions.IgnoreCase);
                if (iframePdf.Success)
                {
                    var pdfUrl = new Uri(uri, iframePdf.Groups[1].Value).ToString();
                    using var pdfResp = await Http.GetAsync(pdfUrl, ct);
                    pdfResp.EnsureSuccessStatusCode();
                    fileBytes = await pdfResp.Content.ReadAsByteArrayAsync(ct);
                    ext = ".pdf";
                }
                else
                {
                    // Clean HTML into readable Markdown
                    var stripped = StripHtmlToMarkdown(html, cleanUrl);
                    fileBytes = System.Text.Encoding.UTF8.GetBytes(stripped);
                    ext = ".md";
                }
            }
            else
            {
                ext = ".txt";
            }

            var tempPath = Path.Combine(Path.GetTempPath(), $"{SanitizeStem(fileStem)}{ext}");
            await File.WriteAllBytesAsync(tempPath, fileBytes, ct);
            try
            {
                return _kb.ImportFiles(new[] { tempPath }, string.IsNullOrWhiteSpace(category) ? "Web'den İçe Aktarılan" : category);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Warnings.Add($"Bağlantı indirilemedi: {ex.Message}");
            return result;
        }
    }

    private static async Task<bool> IsPublicExternalHostAsync(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
            return false;
        try
        {
            var ips = await Dns.GetHostAddressesAsync(host);
            if (ips.Length == 0) return false;
            foreach (var ip in ips)
            {
                if (IPAddress.IsLoopback(ip)) return false;
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    var b = ip.GetAddressBytes();
                    if (b[0] == 10 || b[0] == 127 || b[0] == 0 ||
                        (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                        (b[0] == 192 && b[1] == 168) ||
                        (b[0] == 169 && b[1] == 254))
                        return false;
                }
                else if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal)
                {
                    return false;
                }
            }
            return true;
        }
        catch { return false; }
    }

    private static string StripHtmlToMarkdown(string html, string sourceUrl)
    {
        var titleMatch = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var title = titleMatch.Success
            ? System.Net.WebUtility.HtmlDecode(titleMatch.Groups[1].Value).Trim()
            : "FSMVÜ Web Kaynağı";

        var body = Regex.Replace(html, @"<(script|style|nav|header|footer)[^>]*>.*?</\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        body = Regex.Replace(body, @"<(br|p|div|li|h[1-6]|tr)[^>]*>", "\n", RegexOptions.IgnoreCase);
        body = Regex.Replace(body, @"<[^>]+>", " ");
        body = System.Net.WebUtility.HtmlDecode(body);
        body = DocumentParserService.CleanText(body);

        return $"# {title}\n\n- **Kaynak URL:** {sourceUrl}\n- **İçe Aktarma Tarihi:** {DateTime.Now:yyyy-MM-dd}\n\n---\n\n{body}";
    }

    private static string SanitizeStem(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length > 80 ? cleaned[..80] : (cleaned.Length == 0 ? "web_kaynak" : cleaned);
    }
}
