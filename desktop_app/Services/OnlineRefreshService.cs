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
    private const int MaxDownloadBytes = 25 * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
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
            using var resp = await GetWithSafeRedirectsAsync(uri, ct);
            if (resp is null)
            {
                result.Success = false;
                result.Warnings.Add("Güvenlik reddi: Yönlendirme hedefi doğrulanamadı veya yerel ağa işaret ediyor.");
                return result;
            }
            resp.EnsureSuccessStatusCode();

            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
            var bytes = await ReadBoundedBytesAsync(resp.Content, MaxDownloadBytes, ct);
            if (bytes is null)
            {
                result.Success = false;
                result.Warnings.Add("Belge boyutu 25 MB güvenlik sınırını aşıyor.");
                return result;
            }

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
                // Check if FSMVU page embeds an official PDF inside an <iframe> (SSRF-validated!)
                var html = System.Text.Encoding.UTF8.GetString(bytes);
                var iframePdf = Regex.Match(html, @"<iframe[^>]+src=[""']([^""']+\.pdf[^""']*)[""']", RegexOptions.IgnoreCase);
                if (iframePdf.Success && Uri.TryCreate(uri, iframePdf.Groups[1].Value, out var pdfUri) &&
                    (pdfUri.Scheme == Uri.UriSchemeHttp || pdfUri.Scheme == Uri.UriSchemeHttps))
                {
                    using var pdfResp = await GetWithSafeRedirectsAsync(pdfUri, ct);
                    if (pdfResp is null)
                    {
                        result.Success = false;
                        result.Warnings.Add("Güvenlik reddi: Gömülü PDF bağlantısı yerel ağa veya izinsiz adrese işaret ediyor.");
                        return result;
                    }
                    pdfResp.EnsureSuccessStatusCode();
                    var pdfBytes = await ReadBoundedBytesAsync(pdfResp.Content, MaxDownloadBytes, ct);
                    if (pdfBytes is null)
                    {
                        result.Success = false;
                        result.Warnings.Add("Gömülü PDF dosyası 25 MB sınırını aşıyor.");
                        return result;
                    }
                    fileBytes = pdfBytes;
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

            var tempPath = Path.Combine(Path.GetTempPath(), $"{SanitizeStem(fileStem)}_{Guid.NewGuid():N}{ext}");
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

    private static async Task<HttpResponseMessage?> GetWithSafeRedirectsAsync(Uri initialUri, CancellationToken ct)
    {
        var current = initialUri;
        for (int hops = 0; hops < 5; hops++)
        {
            if (current.Scheme != Uri.UriSchemeHttp && current.Scheme != Uri.UriSchemeHttps)
                return null;
            if (!await IsPublicExternalHostAsync(current.Host))
                return null;

            var resp = await Http.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is not null)
            {
                var next = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(current, resp.Headers.Location);
                resp.Dispose();
                current = next;
                continue;
            }
            return resp;
        }
        return null;
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > 0 && content.Headers.ContentLength.Value > maxBytes)
            return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + read > maxBytes) return null;
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    public static bool IsPublicIpAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            return false;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 10 || b[0] == 127 || b[0] == 0 ||
                (b[0] == 100 && b[1] >= 64 && b[1] <= 127) || // CGNAT 100.64.0.0/10
                (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                (b[0] == 192 && b[1] == 168) ||
                (b[0] == 169 && b[1] == 254) ||
                b[0] >= 224)
                return false;
            return true;
        }

        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast)
            return false;
        return true;
    }

    public static async Task<bool> IsPublicExternalHostAsync(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literalIp))
            return IsPublicIpAddress(literalIp);
        try
        {
            var ips = await Dns.GetHostAddressesAsync(host);
            if (ips.Length == 0) return false;
            foreach (var ip in ips)
            {
                if (!IsPublicIpAddress(ip)) return false;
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
