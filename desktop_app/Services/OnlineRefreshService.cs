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

    /// <summary>
    /// Automatically checks https://www.fsm.edu.tr/mevzuat for newly published official FSMVU PDFs
    /// not yet present in the knowledge base and imports them quietly in the background.
    /// </summary>
    public async Task<int> SyncNewOfficialMevzuatPdfsAsync(CancellationToken ct = default)
    {
        int newlyAdded = 0;
        try
        {
            var baseUri = new Uri("https://www.fsm.edu.tr/mevzuat");
            var html = await Http.GetStringAsync(baseUri, ct);
            var existingUrls = new HashSet<string>(
                _kb.Documents.Where(d => !string.IsNullOrWhiteSpace(d.SourceUrl)).Select(d => d.SourceUrl.Trim()),
                StringComparer.OrdinalIgnoreCase);
            var existingNames = new HashSet<string>(
                _kb.Documents.Select(d => KnowledgeBaseService.NormalizeTr(Path.GetFileNameWithoutExtension(d.NotebookFilename))),
                StringComparer.OrdinalIgnoreCase);

            var pdfMatches = Regex.Matches(html, @"href=[""']([^""']+\.pdf[^""']*)[""']", RegexOptions.IgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in pdfMatches)
            {
                if (newlyAdded >= 5) break;
                var href = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                if (!Uri.TryCreate(baseUri, href, out var absUri)) continue;
                var fullUrl = absUri.ToString();
                if (!seen.Add(fullUrl) || existingUrls.Contains(fullUrl)) continue;

                var stem = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(absUri.AbsolutePath));
                var normStem = KnowledgeBaseService.NormalizeTr(stem);
                if (string.IsNullOrWhiteSpace(normStem) || existingNames.Contains(normStem)) continue;

                var imp = await ImportFromUrlAsync(fullUrl, "Otomatik Güncellenen FSMVÜ Mevzuatı", ct);
                if (imp.Success && imp.ImportedCount > 0) newlyAdded += imp.ImportedCount;
            }
        }
        catch { }
        return newlyAdded;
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
