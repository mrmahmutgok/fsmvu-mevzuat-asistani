using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Crawls and filters official live announcements & legislation notices from:
/// 1) ogrenci.fsm.edu.tr (Öğrenci İşleri)
/// 2) www.fsm.edu.tr (FSMVÜ Genel — Student Affairs relevant only)
/// 3) www.yok.gov.tr/tr/announcements (YÖK — Student Affairs whitelist only)
/// 4) www.resmigazete.gov.tr (Resmî Gazete — Higher-Education whitelist only)
/// Also imports 7/24 Apps Script Shared Drive guncel_duyurular.json cleanly.
/// </summary>
public sealed class AnnouncementSyncService
{
    private static readonly JsonSerializerOptions ReadJsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteJsonOpts = new() { WriteIndented = true };

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(22)
    };

    static AnnouncementSyncService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) FSMVU-Mevzuat-Asistani/1.0");
    }

    private static readonly Regex DuyuruLinkRegex = new(
        @"<a[^>]+href=[""']([^""']*\/duyuru\/[^""']+)[""'][^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex YokAnnLinkRegex = new(
        @"<a[^>]+href=[""']([^""']*\/tr\/announcements\/[^""'?#]+)[""'][^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex ResmiGazeteLinkRegex = new(
        @"<a[^>]+href=[""'](https?:\/\/www\.resmigazete\.gov\.tr\/eskiler\/[^""']+)[""'][^>]*>(.*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    // Strict Student Affairs / Higher-Education Whitelist (no bare "lisans" or generic "fsmvu")
    private static readonly string[] HigherEdWhitelist =
    {
        "2547", "yuksekogretim",
        "ogrenci", "onlisans", "on lisans", "lisansustu", "lisans egitim", "lisans program",
        "yatay gecis", "dikey gecis", "dgs", "yks", "osym", "burs", "kayit dondurma",
        "azami sure", "askeralma", "diploma", "mezuniyet", "cift anadal", "yandal",
        "yaz okulu", "yaz ogretimi", "akademik takvim", "butunleme", "mazeret sinav",
        "final sinav", "vize sinav", "vakif yuksekogretim", "uluslararasi ogrenci",
        "muafiyet", "intibak", "staj yonergesi", "disiplin yonetmeligi", "ders kayit",
        "denklik", "erasmus", "farabi", "mevlana", "hazirlik sinifi", "ek yerlestirme",
        "ozel yetenek", "tek ders", "ek sinav"
    };

    // Strict Noise Blacklist (blocks agriculture, customs, IT/faculty hiring, publisher, diplomacy, patents, strategic plans)
    private static readonly string[] NoiseBlacklist =
    {
        "tarim urunleri", "lisansli depoculuk", "gumruk", "ithalat", "ihracat",
        "vergi usul", "sozlesmeli bilisim personeli", "sozlesmeli personel alim",
        "ogretim elemani alim", "ogretim elemani ilani", "ogretim uyesi alim",
        "personel alim ilani", "sozlu sinav tarihleri", "buyukelciligi",
        "uruguay", "azerbaycan", "tunus", "misir hukumeti", "nizami gencevi",
        "arapca hat sanati", "ibero-amerikan", "guneyde surdurulebilir",
        "turk patent", "stratejik plan", "organizasyon semasi", "ihale ilani",
        "dogrudan temin", "milli emlak", "enerji piyasasi", "bankacilik duzenleme",
        "sermaye piyasasi", "idari para cezalarina iliskin teblig",
        "taninmis uluslararasi yayinevi", "yayinevi beyani", "akademik tesvik",
        "docentlik basvuru", "radyoaktif atik"
    };

    private static readonly Regex SlugDateRegex = new(@"(20\d{2}-\d{2}-\d{2})", RegexOptions.Compiled);
    private static readonly Regex TitleDivRegex = new(@"<div[^>]+class=[""'][^""']*fsm-page-news-title[^""']*[""'][^>]*>(.*?)</div>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex DateDivRegex = new(@"<div[^>]+class=[""'][^""']*fsm-page-news-date[^""']*[""'][^>]*>(.*?)</div>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex CatDivRegex = new(@"<div[^>]+class=[""'][^""']*fsm-page-news-category[^""']*[""'][^>]*>(.*?)</div>", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);
    private static readonly Regex PdfHrefRegex = new(@"href=[""']([^""']+\.pdf[^""']*)[""']", RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

    public static bool IsHigherEdRelevant(string title, string summary, string sourceBoard)
    {
        var hay = KnowledgeBaseService.NormalizeTr($"{title} {summary}");
        if (string.IsNullOrWhiteSpace(hay)) return false;

        foreach (var bad in NoiseBlacklist)
        {
            if (hay.Contains(bad, StringComparison.Ordinal))
                return false;
        }

        // FSMVÜ Öğrenci İşleri board is always relevant unless explicitly blacklisted
        if (string.Equals(sourceBoard, "Öğrenci İşleri", StringComparison.OrdinalIgnoreCase))
            return true;

        // FSMVÜ Genel, YÖK, Resmî Gazete MUST match Student Affairs / Higher-Education whitelist
        foreach (var good in HigherEdWhitelist)
        {
            if (hay.Contains(good, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private void LoadFromDisk()
    {
        lock (_lock)
        {
            if (File.Exists(_cachePath))
            {
                try
                {
                    var cached = JsonSerializer.Deserialize<AnnouncementCache>(File.ReadAllText(_cachePath, Encoding.UTF8), ReadJsonOpts);
                    if (cached is not null && cached.Items.Count > 0)
                    {
                        cached.Items = FilterAndSortItems(cached.Items);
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
                    var seed = JsonSerializer.Deserialize<AnnouncementCache>(File.ReadAllText(_prebuiltPath, Encoding.UTF8), ReadJsonOpts)
                        ?? new AnnouncementCache();
                    seed.Items = FilterAndSortItems(seed.Items);
                    Cache = seed;
                }
                catch { }
            }
        }
    }

    public static string DecodeHtmlDeep(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string cur = input;
        for (int i = 0; i < 3; i++)
        {
            var next = WebUtility.HtmlDecode(cur)
                .Replace("&gbreve;", "ğ", StringComparison.Ordinal)
                .Replace("&Gbreve;", "Ğ", StringComparison.Ordinal)
                .Replace("&scedil;", "ş", StringComparison.Ordinal)
                .Replace("&Scedil;", "Ş", StringComparison.Ordinal)
                .Replace("&imath;", "ı", StringComparison.Ordinal)
                .Replace("&inodot;", "ı", StringComparison.Ordinal)
                .Replace("&Idot;", "İ", StringComparison.Ordinal)
                .Replace("&Dot;", "İ", StringComparison.Ordinal)
                .Replace('\u00A0', ' ');
            if (next == cur) break;
            cur = next;
        }
        return cur.Normalize(NormalizationForm.FormC);
    }

    private static void NormalizeAndSanitizeItem(AnnouncementItem item)
    {
        item.Title = Regex.Replace(DecodeHtmlDeep(item.Title), @"\s+", " ").Trim();
        item.Summary = Regex.Replace(DecodeHtmlDeep(item.Summary), @"\s+", " ").Trim();
        item.Category = Regex.Replace(DecodeHtmlDeep(item.Category), @"\s+", " ").Trim();
        item.DateDisplay = Regex.Replace(DecodeHtmlDeep(item.DateDisplay), @"\s+", " ").Trim();
        item.Content = DecodeHtmlDeep(item.Content).Trim();

        if (!string.IsNullOrEmpty(item.Summary) && item.Summary.StartsWith("niversitemiz", StringComparison.Ordinal))
            item.Summary = "Ü" + item.Summary;

        var baseUri = Uri.TryCreate(item.Url, UriKind.Absolute, out var u) &&
                      (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? u
            : new Uri("https://ogrenci.fsm.edu.tr/");

        if (string.IsNullOrWhiteSpace(item.HtmlContent))
        {
            item.HtmlContent = $"<p>{WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(item.Content) ? item.Summary : item.Content).Replace("\n", "<br/>")}</p>";
        }
        else
        {
            item.HtmlContent = SanitizeAnnouncementHtml(item.HtmlContent, baseUri);
        }

        if (item.AttachmentPdfUrls is not null)
        {
            item.AttachmentPdfUrls = item.AttachmentPdfUrls
                .Where(uStr => Uri.TryCreate(uStr, UriKind.Absolute, out var pu) &&
                               (pu.Scheme == Uri.UriSchemeHttp || pu.Scheme == Uri.UriSchemeHttps))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Merges announcements produced by the 7/24 Google Apps Script Shared Drive bot (guncel_duyurular.json),
    /// deep-decoding HTML entities, preserving rich local HTML tables & PDF attachments, and sanitizing all HTML.
    /// </summary>
    public int ImportFromSharedDriveJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            var incoming = JsonSerializer.Deserialize<AnnouncementCache>(json, ReadJsonOpts);
            if (incoming?.Items == null || incoming.Items.Count == 0) return 0;

            lock (_lock)
            {
                var existingByUrl = Cache.Items
                    .Where(x => !string.IsNullOrWhiteSpace(x.Url))
                    .GroupBy(x => x.Url.TrimEnd('/').ToLowerInvariant())
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var merged = new List<AnnouncementItem>();
                foreach (var item in incoming.Items)
                {
                    if (item == null) continue;
                    NormalizeAndSanitizeItem(item);
                    if (!IsHigherEdRelevant(item.Title ?? "", item.Summary ?? "", item.SourceBoard ?? ""))
                        continue;

                    var baseUri = Uri.TryCreate(item.Url, UriKind.Absolute, out var u) ? u : new Uri("https://ogrenci.fsm.edu.tr/");
                    var urlKey = (item.Url ?? "").TrimEnd('/').ToLowerInvariant();

                    if (existingByUrl.TryGetValue(urlKey, out var existing))
                    {
                        NormalizeAndSanitizeItem(existing);
                        if ((existing.HtmlContent?.Length ?? 0) > (item.HtmlContent?.Length ?? 0))
                            item.HtmlContent = SanitizeAnnouncementHtml(existing.HtmlContent!, baseUri);
                        if ((existing.AttachmentPdfUrls?.Count ?? 0) > (item.AttachmentPdfUrls?.Count ?? 0))
                            item.AttachmentPdfUrls = existing.AttachmentPdfUrls!;
                        if ((existing.Content?.Length ?? 0) > (item.Content?.Length ?? 0))
                            item.Content = existing.Content!;
                        if (!string.IsNullOrWhiteSpace(existing.Summary) && existing.Summary.Length > (item.Summary?.Length ?? 0) && !existing.Summary.Contains('&'))
                            item.Summary = existing.Summary;
                    }
                    merged.Add(item);
                }

                merged.AddRange(Cache.Items);
                var clean = FilterAndSortItems(merged);
                Cache = new AnnouncementCache
                {
                    LastSyncAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm") + " (Ortak Drive)",
                    Items = clean
                };
                SaveToDiskLocked();
                return clean.Count;
            }
        }
        catch
        {
            return 0;
        }
    }

    private void SaveToDiskLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(Cache, WriteJsonOpts);
            var tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _cachePath, overwrite: true);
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
                    if (!string.IsNullOrWhiteSpace(item.Url) && !string.IsNullOrWhiteSpace(item.HtmlContent) &&
                        IsHigherEdRelevant(item.Title, item.Summary, item.SourceBoard))
                    {
                        existingByUrl[item.Url] = item;
                    }
                }
            }

            var discoveredFsm = new List<(string Url, string FallbackTitle, string Board)>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            await DiscoverFsmLinksAsync("https://ogrenci.fsm.edu.tr/", "Öğrenci İşleri", maxOgrenci, seenPaths, discoveredFsm, ct);
            await DiscoverFsmLinksAsync("https://www.fsm.edu.tr/", "FSMVÜ Genel", maxGenel, seenPaths, discoveredFsm, ct);

            int updated = 0;
            var freshItems = new List<AnnouncementItem>();
            var toFetch = new List<(string Url, string FallbackTitle, string Board)>();

            foreach (var (url, fallbackTitle, board) in discoveredFsm)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsHigherEdRelevant(fallbackTitle, "", board)) continue;

                if (existingByUrl.TryGetValue(url, out var cached) &&
                    !string.IsNullOrWhiteSpace(cached.HtmlContent) &&
                    !(cached.Summary ?? "").StartsWith("niversitemiz", StringComparison.Ordinal) &&
                    !(cached.Summary ?? "").Contains("&ouml;", StringComparison.OrdinalIgnoreCase) &&
                    !(cached.Summary ?? "").Contains("&uuml;", StringComparison.OrdinalIgnoreCase))
                {
                    freshItems.Add(cached);
                    continue;
                }
                toFetch.Add((url, fallbackTitle, board));
            }

            using (var sem = new SemaphoreSlim(4, 4))
            {
                var detailTasks = toFetch.Select(async item =>
                {
                    await sem.WaitAsync(ct);
                    try { return await FetchFsmDetailAsync(item.Url, item.FallbackTitle, item.Board, ct); }
                    finally { sem.Release(); }
                });
                var details = await Task.WhenAll(detailTasks);
                foreach (var detail in details)
                {
                    if (detail is not null && IsHigherEdRelevant(detail.Title, detail.Summary, detail.SourceBoard))
                    {
                        freshItems.Add(detail);
                        updated++;
                    }
                }
            }

            var yokItems = await FetchYokAnnouncementsAsync(maxYok, existingByUrl, ct);
            foreach (var yi in yokItems)
            {
                if (!existingByUrl.ContainsKey(yi.Url)) updated++;
                freshItems.Add(yi);
            }

            var rgItems = await FetchResmiGazeteHigherEdAsync(maxResmiGazete, ct);
            foreach (var ri in rgItems)
            {
                if (!existingByUrl.ContainsKey(ri.Url)) updated++;
                freshItems.Add(ri);
            }

            foreach (var old in existingByUrl.Values)
            {
                if (!freshItems.Any(x => x.Url.Equals(old.Url, StringComparison.OrdinalIgnoreCase)))
                    freshItems.Add(old);
            }

            freshItems = FilterAndSortItems(freshItems);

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
                    ? $"{updated} yeni yükseköğretim duyurusu indirildi (Toplam: {freshItems.Count})."
                    : $"FSMVÜ, YÖK ve Resmî Gazete yükseköğretim akışları güncel ({freshItems.Count} kayıt).");
        }
        catch (Exception ex)
        {
            return (false, 0, Cache.Items.Count, $"Duyurular güncellenemedi (çevrimdışı önbellek aktif): {ex.Message}");
        }
    }

    private static List<AnnouncementItem> FilterAndSortItems(IEnumerable<AnnouncementItem> items)
    {
        var deduped = new List<AnnouncementItem>();
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenUrlKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in items
            .Where(x => x != null)
            .OrderByDescending(x => x.SourceBoard == "Öğrenci İşleri")
            .ThenByDescending(x => x.SourceBoard == "FSMVÜ Genel")
            .ThenByDescending(x => x.DateIso))
        {
            NormalizeAndSanitizeItem(item);
            if (!IsHigherEdRelevant(item.Title, item.Summary, item.SourceBoard))
                continue;

            var pathKey = Uri.TryCreate(item.Url, UriKind.Absolute, out var u)
                ? (u.Host.EndsWith("fsm.edu.tr", StringComparison.OrdinalIgnoreCase)
                    ? u.AbsolutePath.TrimEnd('/').ToLowerInvariant()
                    : $"{u.Host.ToLowerInvariant()}{u.AbsolutePath.TrimEnd('/').ToLowerInvariant()}")
                : item.Url;

            var titleKey = KnowledgeBaseService.NormalizeTr(item.Title);
            if (!seenUrlKeys.Add(pathKey) || !seenTitles.Add(titleKey)) continue;
            deduped.Add(item);
        }

        // Keep FSMVÜ Öğrenci İşleri & FSMVÜ Genel chronologically prioritized without noisy same-day YÖK flooding
        return deduped
            .OrderByDescending(x => x.DateIso)
            .ThenBy(x => x.SourceBoard == "Öğrenci İşleri" ? 0 : (x.SourceBoard == "FSMVÜ Genel" ? 1 : (x.SourceBoard == "Resmî Gazete" ? 2 : 3)))
            .ThenBy(x => x.Title)
            .Take(60)
            .ToList();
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
                var href = DecodeHtmlDeep(m.Groups[1].Value).Trim();
                if (!Uri.TryCreate(baseUri, href, out var absUri)) continue;
                if (absUri.Scheme != Uri.UriSchemeHttps && absUri.Scheme != Uri.UriSchemeHttp) continue;
                if (!absUri.Host.EndsWith("fsm.edu.tr", StringComparison.OrdinalIgnoreCase)) continue;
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
        catch { return null; }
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
                var href = DecodeHtmlDeep(m.Groups[1].Value).Trim();
                if (!Uri.TryCreate(baseUri, href, out var absUri)) continue;
                if (absUri.Scheme != Uri.UriSchemeHttps && absUri.Scheme != Uri.UriSchemeHttp) continue;
                if (!absUri.Host.EndsWith("yok.gov.tr", StringComparison.OrdinalIgnoreCase)) continue;
                var fullUrl = absUri.GetLeftPart(UriPartial.Path);
                if (!seen.Add(fullUrl)) continue;

                var title = StripTags(m.Groups[2].Value);
                if (title.Length < 10) continue;
                if (!IsHigherEdRelevant(title, "", "YÖK")) continue;

                if (existingByUrl.TryGetValue(fullUrl, out var cached) && !string.IsNullOrWhiteSpace(cached.HtmlContent))
                {
                    results.Add(cached);
                    continue;
                }

                string bodyHtml = $"<p>{WebUtility.HtmlEncode(title)}</p><p><a class=\"ann-file-link\" href=\"{WebUtility.HtmlEncode(fullUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">YÖK Resmî Duyurusunu Aç</a></p>";
                string cleanText = title;
                var pdfs = new List<string>();
                try
                {
                    var dHtml = await Http.GetStringAsync(fullUrl, ct);
                    var extracted = ExtractDivByClass(dHtml, "page-content");
                    if (string.IsNullOrWhiteSpace(extracted))
                        extracted = ExtractDivByClass(dHtml, "content-wrapper");
                    if (!string.IsNullOrWhiteSpace(extracted))
                    {
                        pdfs = ExtractPdfUrls(extracted, absUri);
                        bodyHtml = SanitizeAnnouncementHtml(extracted, absUri);
                        cleanText = HtmlToStructuredText(extracted, absUri);
                    }
                }
                catch { }

                results.Add(new AnnouncementItem
                {
                    Id = "yok_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullUrl)))[..10].ToLowerInvariant(),
                    Title = title,
                    DateDisplay = DateTime.Today.ToString("d MMMM yyyy", new CultureInfo("tr-TR")),
                    DateIso = DateTime.Today.ToString("yyyy-MM-dd"),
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
                if (title.Length < 14 || title.Equals("PDF Görüntüle", StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsHigherEdRelevant(title, "", "Resmî Gazete")) continue;

                var todayIso = DateTime.Today.ToString("yyyy-MM-dd");
                var dateDisp = DateTime.Today.ToString("d MMMM yyyy", new CultureInfo("tr-TR"));
                var isPdf = href.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                var bodyHtml = $"<p><strong>Resmî Gazete Kaydı ({WebUtility.HtmlEncode(dateDisp)}):</strong></p>" +
                               $"<p>{WebUtility.HtmlEncode(title)}</p>" +
                               $"<p><a class=\"ann-file-link\" href=\"{WebUtility.HtmlEncode(href)}\" target=\"_blank\" rel=\"noopener noreferrer\">Resmî Gazete Tam Metnini Aç</a></p>";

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
                return html.Substring(contentStart, tm.Index - contentStart);
        }

        return html.Substring(contentStart, Math.Min(40000, html.Length - contentStart));
    }

    private static readonly HashSet<string> AllowedHtmlTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "br", "b", "strong", "i", "em", "u", "ul", "ol", "li",
        "table", "thead", "tbody", "tr", "th", "td",
        "h1", "h2", "h3", "h4", "h5", "h6", "a", "img", "div", "span", "blockquote", "hr"
    };

    public static string SanitizeAnnouncementHtml(string rawHtml, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(rawHtml)) return "";
        // Strip dangerous container elements completely (including whitespace before closing >)
        var s = Regex.Replace(rawHtml, @"<(script|style|iframe|object|embed|form|noscript|svg|math|template|base|meta|link)\b[^>]*>[\s\S]*?</\1\s*>", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<(script|style|iframe|object|embed|form|noscript|svg|math|template|base|meta|link|input|button|textarea|select)\b[^>]*\/?>", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<div[^>]*fsm-page-news-navigation[^>]*>[\s\S]*$", "", RegexOptions.IgnoreCase);

        // Strip ALL event handlers (quoted, single-quoted, AND unquoted: onerror=alert(1))
        s = Regex.Replace(s, @"\s+on[a-z0-9_\-]+\s*=\s*(?:""[^""]*""|'[^']*'|[^\s>]+)", "", RegexOptions.IgnoreCase);

        // Rebuild tags strictly against whitelist (drops unknown tags & strips all unsafe attributes)
        s = Regex.Replace(s, @"<(/?)([a-zA-Z][a-zA-Z0-9]*)\b([^>]*)>", m =>
        {
            var slash = m.Groups[1].Value;
            var tag = m.Groups[2].Value.ToLowerInvariant();
            var attrs = m.Groups[3].Value;

            if (!AllowedHtmlTags.Contains(tag))
                return "";

            if (slash == "/")
                return $"</{tag}>";

            if (tag == "br" || tag == "hr")
                return $"<{tag} />";

            if (tag == "a")
            {
                var hm = Regex.Match(attrs, @"href\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase);
                var hrefRaw = hm.Success ? WebUtility.HtmlDecode(hm.Groups[1].Success ? hm.Groups[1].Value : hm.Groups[2].Success ? hm.Groups[2].Value : hm.Groups[3].Value).Trim() : "";
                if (!Uri.TryCreate(baseUri, hrefRaw, out var abs) || (abs.Scheme != Uri.UriSchemeHttp && abs.Scheme != Uri.UriSchemeHttps))
                    return "<span>";
                var absUrl = abs.ToString();
                bool isFile = absUrl.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                              absUrl.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ||
                              absUrl.EndsWith(".doc", StringComparison.OrdinalIgnoreCase) ||
                              absUrl.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase);
                var cls = isFile ? " class=\"ann-file-link\"" : "";
                return $"<a{cls} href=\"{WebUtility.HtmlEncode(absUrl)}\" target=\"_blank\" rel=\"noopener noreferrer\">";
            }

            if (tag == "img")
            {
                var sm = Regex.Match(attrs, @"src\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", RegexOptions.IgnoreCase);
                var srcRaw = sm.Success ? WebUtility.HtmlDecode(sm.Groups[1].Success ? sm.Groups[1].Value : sm.Groups[2].Success ? sm.Groups[2].Value : sm.Groups[3].Value).Trim() : "";
                if (srcRaw.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
                    !Uri.TryCreate(baseUri, srcRaw, out var abs) ||
                    (abs.Scheme != Uri.UriSchemeHttp && abs.Scheme != Uri.UriSchemeHttps))
                    return "";
                return $"<img src=\"{WebUtility.HtmlEncode(abs.ToString())}\" referrerpolicy=\"no-referrer\" loading=\"lazy\" />";
            }

            if (tag == "td" || tag == "th")
            {
                var sbCell = new StringBuilder("<").Append(tag);
                var colM = Regex.Match(attrs, @"\bcolspan\s*=\s*[""']?(\d{1,2})[""']?", RegexOptions.IgnoreCase);
                if (colM.Success) sbCell.Append(" colspan=\"").Append(colM.Groups[1].Value).Append('"');
                var rowM = Regex.Match(attrs, @"\browspan\s*=\s*[""']?(\d{1,2})[""']?", RegexOptions.IgnoreCase);
                if (rowM.Success) sbCell.Append(" rowspan=\"").Append(rowM.Groups[1].Value).Append('"');
                return sbCell.Append('>').ToString();
            }

            return $"<{tag}>";
        }, RegexOptions.IgnoreCase | RegexOptions.Singleline);

        s = Regex.Replace(s, @"<p>(?:\s|&nbsp;|&#160;|<br\s*/?>)*</p>", "", RegexOptions.IgnoreCase);
        return s.Trim();
    }

    public static string BuildCleanSummary(string rawHtml, string title)
    {
        if (string.IsNullOrWhiteSpace(rawHtml)) return title;

        var withoutTables = Regex.Replace(rawHtml, @"<table\b[^>]*>.*?</table>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var text = StripTags(withoutTables);
        if (text.Length < 25) text = StripTags(rawHtml);

        // Safe word-boundary leading banner strip (NEVER eats the first 'Ü' of 'Üniversitemiz'!)
        text = Regex.Replace(text, @"^FATİH SULTAN MEHMET VAKIF ÜNİVERSİTESİ(?:\s+REKTÖRLÜĞÜNDEN)?\s+", "", RegexOptions.None);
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
                if (!pdfUrls.Any(u => u.Equals(pUrl, StringComparison.OrdinalIgnoreCase)))
                    pdfUrls.Add(pUrl);
            }
        }
        return pdfUrls;
    }

    private static string StripTags(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var noTags = Regex.Replace(html, @"<[^>]+>", " ");
        var decoded = DecodeHtmlDeep(noTags);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }
}
