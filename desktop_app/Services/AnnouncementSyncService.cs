using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Automatically crawls and indexes official live announcements & legislation notices from 4 live feeds:
/// 1) ogrenci.fsm.edu.tr (Ogrenci Isleri)
/// 2) www.fsm.edu.tr (FSMVU Genel)
/// 3) www.yok.gov.tr/tr/announcements (YOK Duyurulari)
/// 4) www.resmigazete.gov.tr (Higher-education & university regulations in daily Official Gazette)
/// Preserves clean sanitized HTML (including responsive exam schedule tables & clickable PDF links)
/// alongside clean structured plain text for BM25/AI retrieval.
/// </summary>
public sealed class AnnouncementSyncService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(22)
    };

    static AnnouncementSyncService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) FSMVU-Mevzuat-Asistani/1.0");
    }

    private static readonly Regex DuyuruLinkRegex = new(
        @"<a[^>]+href=[""']([^""']*\/duyuru\/[^""']+)[""'][^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly Regex YokAnnLinkRegex = new(
        @"<a[^>]+href=[""']([^""']*\/tr\/announcements\/[^""'?#]+)[""'][^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly Regex ResmiGazeteLinkRegex = new(
        @"<a[^>]+href=[""'](https?:\/\/www\.resmigazete\.gov\.tr\/eskiler\/[^""']+)[""'][^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline
    );

    private static readonly string[] HigherEdKeywords =
    {
        "yuksekogretim", "universite", "fatih sultan mehmet", "ogrenci", "lisans",
        "onlisans", "lisansustu", "enstitu", "yok", "osym", "burs", "yurt",
        "denklik", "yatay gecis", "egitim ogretim", "akademik", "diploma", "staj", "askeralma"
    };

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
                    var cached = JsonSerializer.Deserialize<AnnouncementCache>(File.ReadAllText(_cachePath, Encoding.UTF8), opts);
                    // Auto-upgrade legacy plain-text cache (missing HtmlContent or containing nav clutter)
                    if (cached is not null && cached.Items.Count > 0 &&
                        cached.Items.All(x => !string.IsNullOrWhiteSpace(x.HtmlContent)) &&
                        !cached.Items.Any(x => (x.Content ?? "").Contains("Bir Önceki Duyuruyu Oku", StringComparison.OrdinalIgnoreCase)))
                    {
                        Cache = cached;
                        return;
                    }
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
        int maxYok = 8,
        int maxResmiGazete = 8,
        CancellationToken ct = default)
    {
        try
        {
            var existingByUrl = new Dictionary<string, AnnouncementItem>(StringComparer.OrdinalIgnoreCase);
            lock (_lock)
            {
                foreach (var item in Cache.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Url) && !string.IsNullOrWhiteSpace(item.HtmlContent))
                        existingByUrl[item.Url] = item;
                }
            }

            var discoveredFsm = new List<(string Url, string FallbackTitle, string Board)>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1 & 2. Crawl FSMVU Ogrenci Isleri first (priority), then FSMVU General
            await DiscoverFsmLinksAsync("https://ogrenci.fsm.edu.tr/", "Öğrenci İşleri", maxOgrenci, seenPaths, discoveredFsm, ct);
            await DiscoverFsmLinksAsync("https://www.fsm.edu.tr/", "FSMVÜ Genel", maxGenel, seenPaths, discoveredFsm, ct);

            int updated = 0;
            var freshItems = new List<AnnouncementItem>();

            foreach (var (url, fallbackTitle, board) in discoveredFsm)
            {
                ct.ThrowIfCancellationRequested();

                if (existingByUrl.TryGetValue(url, out var cached) &&
                    !string.IsNullOrWhiteSpace(cached.HtmlContent) &&
                    !(cached.Content ?? "").Contains("Bir Önceki Duyuruyu Oku", StringComparison.OrdinalIgnoreCase))
                {
                    freshItems.Add(cached);
                    continue;
                }

                var detail = await FetchFsmDetailAsync(url, fallbackTitle, board, ct);
                if (detail is not null)
                {
                    freshItems.Add(detail);
                    updated++;
                }
            }

            // 3. Live YOK Announcements (https://www.yok.gov.tr/tr/announcements)
            var yokItems = await FetchYokAnnouncementsAsync(maxYok, existingByUrl, ct);
            foreach (var yi in yokItems)
            {
                if (!existingByUrl.ContainsKey(yi.Url)) updated++;
                freshItems.Add(yi);
            }

            // 4. Live Daily Resmi Gazete Higher-Education & University Legislation Monitor
            var rgItems = await FetchResmiGazeteHigherEdAsync(maxResmiGazete, ct);
            foreach (var ri in rgItems)
            {
                if (!existingByUrl.ContainsKey(ri.Url)) updated++;
                freshItems.Add(ri);
            }

            // Preserve older cached items (up to 70 total)
            foreach (var old in existingByUrl.Values)
            {
                if (!freshItems.Any(x => x.Url.Equals(old.Url, StringComparison.OrdinalIgnoreCase)))
                {
                    freshItems.Add(old);
                }
            }

            // Deduplicate by normalized URL path + normalized title (Ogrenci Isleri priority)
            var deduped = new List<AnnouncementItem>();
            var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenUrlKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in freshItems
                .OrderByDescending(x => x.SourceBoard == "Öğrenci İşleri")
                .ThenByDescending(x => x.SourceBoard == "Resmî Gazete")
                .ThenByDescending(x => x.DateIso))
            {
                var pathKey = Uri.TryCreate(item.Url, UriKind.Absolute, out var u)
                    ? $"{u.Host.ToLowerInvariant()}{u.AbsolutePath.TrimEnd('/').ToLowerInvariant()}"
                    : item.Url;
                // Collapse ogrenci.fsm.edu.tr vs www.fsm.edu.tr duplicates on identical /duyuru/ path
                if (Uri.TryCreate(item.Url, UriKind.Absolute, out var fu) &&
                    fu.Host.EndsWith("fsm.edu.tr", StringComparison.OrdinalIgnoreCase))
                {
                    pathKey = fu.AbsolutePath.TrimEnd('/').ToLowerInvariant();
                }

                var titleKey = KnowledgeBaseService.NormalizeTr(item.Title);
                if (!seenUrlKeys.Add(pathKey) || !seenTitles.Add(titleKey)) continue;
                deduped.Add(item);
            }

            freshItems = deduped
                .OrderByDescending(x => x.DateIso)
                .ThenBy(x => x.Title)
                .Take(70)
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
                    ? $"{updated} yeni resmî duyuru/mevzuat kaydı indirildi ve dizine eklendi (Toplam: {freshItems.Count})."
                    : $"FSMVÜ, YÖK ve Resmî Gazete canlı akışları güncel ({freshItems.Count} kayıt).");
        }
        catch (Exception ex)
        {
            return (false, 0, Cache.Items.Count, $"Duyurular güncellenemedi (çevrimdışı önbellek aktif): {ex.Message}");
        }
    }

    private static async Task DiscoverFsmLinksAsync(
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
                var pathKey = absUri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
                if (!seen.Add(pathKey)) continue;

                var title = StripTags(m.Groups[2].Value);
                if (title.Length < 6) continue;

                output.Add((fullUrl, title, board));
                added++;
                if (added >= limit) break;
            }
        }
        catch { }
    }

    private static async Task<AnnouncementItem?> FetchFsmDetailAsync(string url, string fallbackTitle, string board, CancellationToken ct)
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

            var rawContentHtml = ExtractDivByClass(html, "fsm-page-news-content");
            // Hard guard: never include prev/next navigation links
            var navCut = rawContentHtml.IndexOf("fsm-page-news-navigation", StringComparison.OrdinalIgnoreCase);
            if (navCut > 0) rawContentHtml = rawContentHtml[..navCut];

            var pdfUrls = ExtractPdfUrls(rawContentHtml, baseUri);
            var sanitizedHtml = SanitizeAnnouncementHtml(rawContentHtml, baseUri);
            var structuredText = HtmlToStructuredText(rawContentHtml, baseUri);
            if (string.IsNullOrWhiteSpace(structuredText)) structuredText = title;

            if (pdfUrls.Count > 0)
            {
                var pdfNames = pdfUrls.Select(u => Path.GetFileName(Uri.UnescapeDataString(new Uri(u).AbsolutePath)));
                structuredText += "\n\nEkli Resmî PDF Belgeleri:\n- " + string.Join("\n- ", pdfNames);
            }

            var summary = BuildCleanSummary(rawContentHtml, title);
            if (string.IsNullOrWhiteSpace(sanitizedHtml))
                sanitizedHtml = $"<p>{WebUtility.HtmlEncode(structuredText).Replace("\n", "<br/>")}</p>";

            return new AnnouncementItem
            {
                Id = "ann_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..10].ToLowerInvariant(),
                Title = title,
                DateDisplay = dateDisplay,
                DateIso = dateIso,
                SourceBoard = board,
                Category = category,
                Url = url,
                Summary = summary,
                Content = structuredText,
                HtmlContent = sanitizedHtml,
                AttachmentPdfUrls = pdfUrls,
                FetchedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
            };
        }
        catch
        {
            return null;
        }
    }

    private static async Task<List<AnnouncementItem>> FetchYokAnnouncementsAsync(
        int limit,
        Dictionary<string, AnnouncementItem> existingByUrl,
        CancellationToken ct)
    {
        var results = new List<AnnouncementItem>();
        try
        {
            var listUrl = "https://www.yok.gov.tr/tr/announcements";
            var html = await Http.GetStringAsync(listUrl, ct);
            var baseUri = new Uri(listUrl);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in YokAnnLinkRegex.Matches(html))
            {
                if (results.Count >= limit) break;
                var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                if (!Uri.TryCreate(baseUri, href, out var absUri)) continue;
                var fullUrl = absUri.GetLeftPart(UriPartial.Path);
                if (!seen.Add(fullUrl)) continue;

                var title = StripTags(m.Groups[2].Value);
                if (title.Length < 10) continue;

                if (existingByUrl.TryGetValue(fullUrl, out var cached) && !string.IsNullOrWhiteSpace(cached.HtmlContent))
                {
                    results.Add(cached);
                    continue;
                }

                // Fetch lightweight detail snippet
                string bodyHtml = "";
                string cleanText = title;
                var pdfs = new List<string>();
                try
                {
                    var dHtml = await Http.GetStringAsync(fullUrl, ct);
                    bodyHtml = ExtractDivByClass(dHtml, "page-content");
                    if (string.IsNullOrWhiteSpace(bodyHtml))
                        bodyHtml = ExtractDivByClass(dHtml, "content-wrapper");
                    if (string.IsNullOrWhiteSpace(bodyHtml))
                        bodyHtml = $"<p>{WebUtility.HtmlEncode(title)}</p><p><a class=\"ann-file-link\" href=\"{WebUtility.HtmlEncode(fullUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">YÖK Resmî Duyurusunu Aç ↗</a></p>";
                    else
                    {
                        pdfs = ExtractPdfUrls(bodyHtml, absUri);
                        bodyHtml = SanitizeAnnouncementHtml(bodyHtml, absUri);
                        cleanText = HtmlToStructuredText(bodyHtml, absUri);
                    }
                }
                catch
                {
                    bodyHtml = $"<p>{WebUtility.HtmlEncode(title)}</p><p><a class=\"ann-file-link\" href=\"{WebUtility.HtmlEncode(fullUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">YÖK Resmî Duyurusunu Aç ↗</a></p>";
                }

                var todayIso = DateTime.Today.ToString("yyyy-MM-dd");
                results.Add(new AnnouncementItem
                {
                    Id = "yok_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullUrl)))[..10].ToLowerInvariant(),
                    Title = title,
                    DateDisplay = DateTime.Today.ToString("d MMMM yyyy", new CultureInfo("tr-TR")),
                    DateIso = todayIso,
                    SourceBoard = "YÖK",
                    Category = "Yükseköğretim Kurulu (YÖK)",
                    Url = fullUrl,
                    Summary = BuildCleanSummary(bodyHtml, title),
                    Content = string.IsNullOrWhiteSpace(cleanText) ? title : cleanText,
                    HtmlContent = bodyHtml,
                    AttachmentPdfUrls = pdfs,
                    FetchedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                });
            }
        }
        catch { }
        return results;
    }

    private static async Task<List<AnnouncementItem>> FetchResmiGazeteHigherEdAsync(int limit, CancellationToken ct)
    {
        var results = new List<AnnouncementItem>();
        try
        {
            var rgUrl = "https://www.resmigazete.gov.tr/";
            var html = await Http.GetStringAsync(rgUrl, ct);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (Match m in ResmiGazeteLinkRegex.Matches(html))
            {
                if (results.Count >= limit) break;
                var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                if (!seen.Add(href)) continue;

                var title = StripTags(m.Groups[2].Value).TrimStart('–', '-', ' ');
                if (title.Length < 12 || title.Equals("PDF Görüntüle", StringComparison.OrdinalIgnoreCase)) continue;

                var normTitle = KnowledgeBaseService.NormalizeTr(title);
                if (!HigherEdKeywords.Any(k => normTitle.Contains(k, StringComparison.Ordinal))) continue;

                var todayIso = DateTime.Today.ToString("yyyy-MM-dd");
                var dateDisp = DateTime.Today.ToString("d MMMM yyyy", new CultureInfo("tr-TR"));
                var isPdf = href.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                var bodyHtml = $"<p><strong>Resmî Gazete Kaydı ({WebUtility.HtmlEncode(dateDisp)}):</strong></p>" +
                               $"<p>{WebUtility.HtmlEncode(title)}</p>" +
                               $"<p><a class=\"ann-file-link\" href=\"{WebUtility.HtmlEncode(href)}\" target=\"_blank\" rel=\"noopener noreferrer\">📄 Resmî Gazete Tam Metnini Aç ↗</a></p>";

                results.Add(new AnnouncementItem
                {
                    Id = "rg_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(href)))[..10].ToLowerInvariant(),
                    Title = title,
                    DateDisplay = dateDisp,
                    DateIso = todayIso,
                    SourceBoard = "Resmî Gazete",
                    Category = "Resmî Gazete · Yükseköğretim",
                    Url = href,
                    Summary = $"Resmî Gazete ({dateDisp}) — {title}",
                    Content = $"Resmî Gazete ({dateDisp})\n{title}\nTam metin: {href}",
                    HtmlContent = bodyHtml,
                    AttachmentPdfUrls = isPdf ? new List<string> { href } : new List<string>(),
                    FetchedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                });
            }
        }
        catch { }
        return results;
    }

    /// <summary>
    /// Extracts the complete inner HTML of the first &lt;div&gt; whose class attribute contains
    /// <paramref name="classSubstring"/> using balanced div tag depth counting.
    /// </summary>
    public static string ExtractDivByClass(string html, string classSubstring)
    {
        if (string.IsNullOrWhiteSpace(html) || string.IsNullOrWhiteSpace(classSubstring)) return "";
        var openMatch = Regex.Match(
            html,
            $@"<div\b[^>]*class=[""'][^""']*{Regex.Escape(classSubstring)}[^""']*[""'][^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (!openMatch.Success) return "";

        int contentStart = openMatch.Index + openMatch.Length;
        var tagRegex = new Regex(@"<(/?)div\b[^>]*>", RegexOptions.IgnoreCase);
        int depth = 1;

        foreach (Match tm in tagRegex.Matches(html, contentStart))
        {
            if (tm.Groups[1].Value == "/") depth--;
            else depth++;

            if (depth == 0)
            {
                return html.Substring(contentStart, tm.Index - contentStart);
            }
        }

        return html.Substring(contentStart, Math.Min(40000, html.Length - contentStart));
    }

    /// <summary>
    /// Sanitizes official announcement HTML for crisp corporate rendering inside WebView2:
    /// preserves semantic tables (including rowspan/colspan), resolves all relative href/src links,
    /// styles PDF/Word/Excel links as clean clickable pills, and strips unsafe tags or fixed widths.
    /// </summary>
    public static string SanitizeAnnouncementHtml(string rawHtml, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(rawHtml)) return "";

        var s = Regex.Replace(rawHtml, @"<(script|style|iframe|object|embed|form|noscript)[^>]*>.*?</\1>", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"\son\w+\s*=\s*([""']).*?\1", "", RegexOptions.IgnoreCase | RegexOptions.Singleline);

        // Strip prev/next nav if accidentally inside
        s = Regex.Replace(s, @"<div[^>]*fsm-page-news-navigation[^>]*>[\s\S]*$", "", RegexOptions.IgnoreCase);

        // Remove rigid inline styles / legacy table width/border attributes so CSS rules format cleanly
        s = Regex.Replace(s, @"\s(?:style|width|height|border|cellpadding|cellspacing|align|valign|bgcolor)\s*=\s*([""']).*?\1", "", RegexOptions.IgnoreCase);

        // Rewrite <a ... href="..."> to absolute HTTPS URL + target="_blank" + file link pill class
        s = Regex.Replace(s, @"<a\b([^>]*?)href\s*=\s*([""'])([^""']+)\2([^>]*)>(.*?)</a>", m =>
        {
            var hrefRaw = WebUtility.HtmlDecode(m.Groups[3].Value).Trim();
            var inner = m.Groups[5].Value;
            if (hrefRaw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)) return inner;
            string absUrl = Uri.TryCreate(baseUri, hrefRaw, out var abs) ? abs.ToString() : hrefRaw;
            var plainInner = StripTags(inner);
            bool isFile = absUrl.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                          absUrl.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ||
                          absUrl.EndsWith(".doc", StringComparison.OrdinalIgnoreCase) ||
                          absUrl.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                          plainInner.Equals("PDF", StringComparison.OrdinalIgnoreCase);

            var cls = isFile ? " class=\"ann-file-link\"" : "";
            var displayInner = plainInner.Equals("PDF", StringComparison.OrdinalIgnoreCase) ? "📄 PDF" : inner;
            return $"<a{cls} href=\"{WebUtility.HtmlEncode(absUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">{displayInner}</a>";
        }, RegexOptions.IgnoreCase | RegexOptions.Singleline);

        // Rewrite <img src="..."> to absolute URL with no-referrer
        s = Regex.Replace(s, @"<img\b([^>]*?)src\s*=\s*([""'])([^""']+)\2([^>]*)/?>", m =>
        {
            var srcRaw = WebUtility.HtmlDecode(m.Groups[3].Value).Trim();
            string absSrc = Uri.TryCreate(baseUri, srcRaw, out var abs) ? abs.ToString() : srcRaw;
            return $"<img src=\"{WebUtility.HtmlEncode(absSrc)}\" referrerpolicy=\"no-referrer\" loading=\"lazy\" />";
        }, RegexOptions.IgnoreCase | RegexOptions.Singleline);

        // Remove empty paragraphs containing only &nbsp; or whitespace
        s = Regex.Replace(s, @"<p[^>]*>(?:\s|&nbsp;|&#160;|<br\s*/?>)*</p>", "", RegexOptions.IgnoreCase);

        return s.Trim();
    }

    public static string BuildCleanSummary(string rawHtml, string title)
    {
        if (string.IsNullOrWhiteSpace(rawHtml)) return title;

        // Prefer paragraph text outside <table> blocks so table headers don't pollute card previews
        var withoutTables = Regex.Replace(rawHtml, @"<table\b[^>]*>.*?</table>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var text = StripTags(withoutTables);
        if (text.Length < 25) text = StripTags(rawHtml);

        // Strip redundant leading ALL-CAPS shouting headings
        text = Regex.Replace(text, @"^(?:FATİH SULTAN MEHMET VAKIF ÜNİVERSİTESİ|ÖĞRETİM ELEMANI ALIMI [A-ZÇĞİÖŞÜ\s]{8,80})\s*", "", RegexOptions.None);
        text = Regex.Replace(text, @"Bir Önceki Duyuruyu Oku.*$", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+", " ").Trim();

        if (text.Length > 220)
        {
            int cut = text.LastIndexOf(' ', 220);
            text = (cut > 120 ? text[..cut] : text[..220]).Trim() + "…";
        }
        return string.IsNullOrWhiteSpace(text) ? title : text;
    }

    public static string HtmlToStructuredText(string rawHtml, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(rawHtml)) return "";
        var s = Regex.Replace(rawHtml, @"<(script|style|noscript)[^>]*>.*?</\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = Regex.Replace(s, @"<div[^>]*fsm-page-news-navigation[^>]*>[\s\S]*$", "", RegexOptions.IgnoreCase);

        // Convert <a href="...pdf">text</a> into "text (URL)" so AI knows exact PDF links
        s = Regex.Replace(s, @"<a\b[^>]*href\s*=\s*([""'])([^""']+)\1[^>]*>(.*?)</a>", m =>
        {
            var hrefRaw = WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
            var label = StripTags(m.Groups[3].Value);
            if (Uri.TryCreate(baseUri, hrefRaw, out var abs) &&
                (abs.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || label.Equals("PDF", StringComparison.OrdinalIgnoreCase)))
            {
                return $"{label} ({abs})";
            }
            return label;
        }, RegexOptions.IgnoreCase | RegexOptions.Singleline);

        // Convert <tr>...</tr> rows into clean pipe-separated lines
        s = Regex.Replace(s, @"<tr\b[^>]*>(.*?)</tr>", m =>
        {
            var cells = new List<string>();
            foreach (Match cm in Regex.Matches(m.Groups[1].Value, @"<t[hd]\b[^>]*>(.*?)</t[hd]>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                var c = StripTags(cm.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(c)) cells.Add(c);
            }
            return cells.Count > 0 ? "\n| " + string.Join(" | ", cells) + " |\n" : "\n";
        }, RegexOptions.IgnoreCase | RegexOptions.Singleline);

        s = Regex.Replace(s, @"<(br|p|div|li|h[1-6])[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", " ");
        s = WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"Bir Önceki Duyuruyu Oku[\s\S]*$", "", RegexOptions.IgnoreCase);
        return DocumentParserService.CleanText(s);
    }

    private static List<string> ExtractPdfUrls(string html, Uri baseUri)
    {
        var pdfUrls = new List<string>();
        foreach (Match pm in PdfHrefRegex.Matches(html))
        {
            var pHref = WebUtility.HtmlDecode(pm.Groups[1].Value).Trim();
            if (Uri.TryCreate(baseUri, pHref, out var absPdf))
            {
                var pUrl = absPdf.ToString();
                if (!pdfUrls.Contains(pUrl, StringComparer.OrdinalIgnoreCase))
                    pdfUrls.Add(pUrl);
            }
        }
        return pdfUrls;
    }

    private static string StripTags(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var noTags = Regex.Replace(html, @"<[^>]+>", " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }
}
