using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Automatically crawls and indexes official live announcements from both
/// ogrenci.fsm.edu.tr (Ogrenci Isleri) and www.fsm.edu.tr (University-wide)
/// so the chatbot and email assistant always stay up to date with zero manual effort.
/// </summary>
public sealed class AnnouncementSyncService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(22)
    };

    static AnnouncementSyncService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("FSMVU-Mevzuat-Asistani/2.0 (+https://ogrenci.fsm.edu.tr)");
    }

    private static readonly Regex DuyuruLinkRegex = new(
        @"<a[^>]+href=[""']([^""']*\/duyuru\/[^""']+)[""'][^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly Regex SlugDateRegex = new(
        @"(20\d{2}-\d{2}-\d{2})",
        RegexOptions.Compiled
    );

    private static readonly Regex TitleDivRegex = new(
        @"<div[^>]+class=[""'][^""']*fsm-page-news-title[^""']*[""'][^>]*>(.*?)</div>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly Regex DateDivRegex = new(
        @"<div[^>]+class=[""'][^""']*fsm-page-news-date[^""']*[""'][^>]*>(.*?)</div>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly Regex CatDivRegex = new(
        @"<div[^>]+class=[""'][^""']*fsm-page-news-category[^""']*[""'][^>]*>(.*?)</div>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly Regex ContentDivRegex = new(
        @"<div[^>]+class=[""'][^""']*fsm-page-news-content[^""']*[""'][^>]*>(.*?)</div>\s*(?:</div>|</section>|<div[^>]+class=[""'][^""']*fsm-page-news)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly Regex PdfHrefRegex = new(
        @"href=[""']([^""']+\.pdf[^""']*)[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private readonly string _cachePath;
    private readonly string _prebuiltPath;
    private readonly object _lock = new();

    public AnnouncementCache Cache { get; private set; } = new();

    public AnnouncementSyncService(SettingsService settings, string appBaseDir)
    {
        _cachePath = Path.Combine(settings.AppDataDir, "announcements_cache.json");
        _prebuiltPath = Path.Combine(appBaseDir, "PrebuiltData", "announcements_seed.json");
        LoadFromDisk();
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            if (File.Exists(_cachePath))
            {
                try
                {
                    Cache = JsonSerializer.Deserialize<AnnouncementCache>(File.ReadAllText(_cachePath, Encoding.UTF8), opts)
                        ?? new AnnouncementCache();
                    return;
                }
                catch { }
            }

            if (File.Exists(_prebuiltPath))
            {
                try
                {
                    Cache = JsonSerializer.Deserialize<AnnouncementCache>(File.ReadAllText(_prebuiltPath, Encoding.UTF8), opts)
                        ?? new AnnouncementCache();
                }
                catch { }
            }
        }
    }

    private void SaveToDiskLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(Cache, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_cachePath, json, new UTF8Encoding(false));
        }
        catch { }
    }

    public async Task<(bool Ok, int AddedOrUpdated, int TotalCount, string Message)> SyncNowAsync(
        int maxOgrenci = 18,
        int maxGenel = 10,
        CancellationToken ct = default)
    {
        try
        {
            var existingByUrl = new Dictionary<string, AnnouncementItem>(StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                foreach (var item in Cache.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Url))
                        existingByUrl[item.Url] = item;
                }
            }

            var discovered = new List<(string Url, string FallbackTitle, string Board)>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Crawl Ogrenci Isleri first (priority board), then University-wide deduplicated by /duyuru/ path!
            await DiscoverLinksAsync("https://ogrenci.fsm.edu.tr/", "Öğrenci İşleri", maxOgrenci, seenPaths, discovered, ct);
            await DiscoverLinksAsync("https://www.fsm.edu.tr/", "FSMVÜ Genel", maxGenel, seenPaths, discovered, ct);

            int updated = 0;
            var freshItems = new List<AnnouncementItem>();

            foreach (var (url, fallbackTitle, board) in discovered)
            {
                ct.ThrowIfCancellationRequested();

                if (existingByUrl.TryGetValue(url, out var cached) && !string.IsNullOrWhiteSpace(cached.Content))
                {
                    freshItems.Add(cached);
                    continue;
                }

                var detail = await FetchDetailAsync(url, fallbackTitle, board, ct);
                if (detail is not null)
                {
                    freshItems.Add(detail);
                    updated++;
                }
            }

            // Preserve older cached items not in current frontpage window (up to 60 total)
            foreach (var old in existingByUrl.Values)
            {
                if (!freshItems.Any(x => x.Url.Equals(old.Url, StringComparison.OrdinalIgnoreCase)))
                {
                    freshItems.Add(old);
                }
            }

            // Deduplicate by normalized URL path + normalized title (Ogrenci Isleri takes priority)
            var deduped = new List<AnnouncementItem>();
            var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenUrlPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in freshItems
                .OrderByDescending(x => x.SourceBoard == "Öğrenci İşleri")
                .ThenByDescending(x => x.DateIso))
            {
                var pathKey = Uri.TryCreate(item.Url, UriKind.Absolute, out var u) ? u.AbsolutePath.TrimEnd('/') : item.Url;
                var titleKey = KnowledgeBaseService.NormalizeTr(item.Title);
                if (!seenUrlPaths.Add(pathKey) || !seenTitles.Add(titleKey)) continue;
                deduped.Add(item);
            }

            freshItems = deduped
                .OrderByDescending(x => x.DateIso)
                .ThenBy(x => x.Title)
                .Take(60)
                .ToList();

            lock (_lock)
            {
                Cache = new AnnouncementCache
                {
                    LastSyncAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm"),
                    Items = freshItems
                };
                SaveToDiskLocked();
            }

            return (true, updated, freshItems.Count,
                updated > 0
                    ? $"{updated} yeni resmî FSMVÜ duyurusu indirildi ve dizine eklendi (Toplam: {freshItems.Count})."
                    : $"Tüm güncel FSMVÜ duyuruları senkronize ({freshItems.Count} duyuru).");
        }
        catch (Exception ex)
        {
            return (false, 0, Cache.Items.Count, $"Duyurular güncellenemedi (çevrimdışı önbellek aktif): {ex.Message}");
        }
    }

    private static async Task DiscoverLinksAsync(
        string baseUrl,
        string board,
        int limit,
        HashSet<string> seen,
        List<(string Url, string FallbackTitle, string Board)> output,
        CancellationToken ct)
    {
        try
        {
            var html = await Http.GetStringAsync(baseUrl, ct);
            var baseUri = new Uri(baseUrl);
            int added = 0;

            foreach (Match m in DuyuruLinkRegex.Matches(html))
            {
                var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                if (!Uri.TryCreate(baseUri, href, out var absUri)) continue;
                var fullUrl = absUri.GetLeftPart(UriPartial.Path);
                var pathKey = absUri.AbsolutePath.TrimEnd('/');
                if (!seen.Add(pathKey)) continue;

                var title = StripTags(m.Groups[2].Value);
                if (title.Length < 6) continue;

                output.Add((fullUrl, title, board));
                added++;
                if (added >= limit) break;
            }
        }
        catch
        {
            // Keep resilient if one host times out
        }
    }

    private static async Task<AnnouncementItem?> FetchDetailAsync(string url, string fallbackTitle, string board, CancellationToken ct)
    {
        try
        {
            var html = await Http.GetStringAsync(url, ct);
            var baseUri = new Uri(url);

            var titleM = TitleDivRegex.Match(html);
            var title = titleM.Success ? StripTags(titleM.Groups[1].Value) : fallbackTitle;
            if (string.IsNullOrWhiteSpace(title)) title = fallbackTitle;

            var dateM = DateDivRegex.Match(html);
            var dateDisplay = dateM.Success ? StripTags(dateM.Groups[1].Value) : "";

            var slugDateM = SlugDateRegex.Match(url);
            var dateIso = slugDateM.Success ? slugDateM.Groups[1].Value : DateTime.Today.ToString("yyyy-MM-dd");
            if (string.IsNullOrWhiteSpace(dateDisplay)) dateDisplay = dateIso;

            var catM = CatDivRegex.Match(html);
            var category = catM.Success ? StripTags(catM.Groups[1].Value) : board;
            if (string.IsNullOrWhiteSpace(category)) category = board;

            string contentHtml = "";
            var bodyM = ContentDivRegex.Match(html);
            if (bodyM.Success)
            {
                contentHtml = bodyM.Groups[1].Value;
            }
            else
            {
                var startIdx = html.IndexOf("fsm-page-news-content", StringComparison.OrdinalIgnoreCase);
                if (startIdx > 0)
                {
                    var slice = html.Substring(startIdx, Math.Min(12000, html.Length - startIdx));
                    var endIdx = slice.IndexOf("</section>", StringComparison.OrdinalIgnoreCase);
                    contentHtml = endIdx > 0 ? slice[..endIdx] : slice;
                }
            }

            var pdfUrls = new List<string>();
            foreach (Match pm in PdfHrefRegex.Matches(contentHtml))
            {
                var pHref = WebUtility.HtmlDecode(pm.Groups[1].Value).Trim();
                if (Uri.TryCreate(baseUri, pHref, out var absPdf))
                {
                    var pUrl = absPdf.ToString();
                    if (!pdfUrls.Contains(pUrl, StringComparer.OrdinalIgnoreCase))
                        pdfUrls.Add(pUrl);
                }
            }

            var cleanBody = HtmlToReadableText(contentHtml);
            if (string.IsNullOrWhiteSpace(cleanBody))
            {
                cleanBody = title;
            }
            if (pdfUrls.Count > 0)
            {
                var pdfNames = pdfUrls.Select(u => Path.GetFileName(Uri.UnescapeDataString(new Uri(u).AbsolutePath)));
                cleanBody += "\n\nEkli Resmî PDF Belgeleri:\n- " + string.Join("\n- ", pdfNames);
            }

            var summary = cleanBody.Replace("\n", " ");
            summary = Regex.Replace(summary, @"\s+", " ").Trim();
            if (summary.Length > 260) summary = summary[..260].Trim() + "…";

            return new AnnouncementItem
            {
                Id = "ann_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..10].ToLowerInvariant(),
                Title = title,
                DateDisplay = dateDisplay,
                DateIso = dateIso,
                SourceBoard = board,
                Category = category,
                Url = url,
                Summary = summary,
                Content = cleanBody,
                AttachmentPdfUrls = pdfUrls,
                FetchedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            };
        }
        catch
        {
            return null;
        }
    }

    private static string StripTags(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var noTags = Regex.Replace(html, @"<[^>]+>", " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    private static string HtmlToReadableText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var s = Regex.Replace(html, @"<(script|style)[^>]*>.*?</\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"<(br|p|div|li|tr|h[1-6])[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", " ");
        s = WebUtility.HtmlDecode(s);
        return DocumentParserService.CleanText(s);
    }
}
