using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

public sealed class KnowledgeBaseService
{
    private static readonly CultureInfo TrCulture = new("tr-TR");
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private static readonly Regex TokenRegex = new(@"[\p{L}\p{N}]+", RegexOptions.Compiled);

    private static readonly HashSet<string> TurkishStopWords = new(StringComparer.Ordinal)
    {
        "ve", "veya", "ile", "icin", "gibi", "daha", "cok", "az", "bir", "bu", "su", "o",
        "ne", "nedir", "nasil", "neden", "niye", "kim", "kimler", "hangi", "kac", "mi",
        "mu", "da", "de", "ta", "te", "ki", "ise", "ama", "fakat", "ancak", "lakin",
        "ya", "hem", "olarak", "gore", "uzere", "kadar", "sonra", "once", "icinde", "hakkinda",
        "ilgili", "olan", "olur", "oldugu", "var", "yok", "eder", "edilir", "yapilir", "yapabilir",
        "alabilir", "girebilir", "bana", "benim", "bizim", "fsm", "fsmvu", "universite", "universitesi",
        "iyi", "misin", "merak", "ediyorum", "selam", "ver", "bey", "hanim", "merhaba", "tesekkur"
    };

    private static readonly string[] Suffixes =
    {
        "larindan", "lerinden", "larina", "lerine", "larini", "lerini", "larda", "lerde",
        "lardan", "lerden", "larin", "lerin", "lara", "lere", "lari", "leri",
        "sinden", "sindan", "undan", "unden", "indan", "inden",
        "sine", "sina", "sini", "unda", "unde", "inda", "inde",
        "nin", "nun", "dan", "den", "tan", "ten",
        "lar", "ler", "lik", "luk", "sal", "sel",
        "ya", "ye", "da", "de", "ta", "te", "na", "ne", "ni", "nu",
        "in", "un", "im", "um", "si", "su",
        "a", "e", "i", "u"
    };

    private readonly SettingsService _settings;
    private readonly DocumentParserService _parser;
    private readonly AnnouncementSyncService _announcements;
    private readonly string _appBaseDir;
    private readonly string _userCorpusPath;
    private readonly object _syncLock = new();

    public string BundledSourcesDir { get; }
    public string UserSourcesDir => _settings.UserSourcesDir;
    public CalendarData Calendar { get; private set; } = new();
    public List<DocumentEntry> Documents { get; private set; } = new();
    public List<TextChunk> Chunks { get; private set; } = new();
    public List<FaqEntry> Faqs { get; private set; } = new();
    public List<VerifiedFaqItem> VerifiedFaqs { get; private set; } = new();
    public string IndexUpdatedAt { get; private set; } = DateTime.Now.ToString("yyyy-MM-dd");

    // Higher-education legal synonym expansion (0 MB local model)
    private static readonly (string Trigger, string[] Expansion)[] LegalSynonyms =
    {
        ("kayit dondur", new[] { "izinli", "kayit dondurma", "mazeretli izin" }),
        ("izinli sayil", new[] { "kayit dondur", "kayit dondurma" }),
        ("azami sure", new[] { "ek sinav", "44", "sinirsiz sinav", "ilisik" }),
        ("ek madde 1", new[] { "merkezi yerlestirme", "yatay gecis", "taban puan", "myp" }),
        ("myp", new[] { "merkezi yerlestirme", "ek madde 1", "yatay gecis" }),
        ("cap", new[] { "cift anadal", "basari dilimi", "yuzde 20" }),
        ("cift anadal", new[] { "cap", "anadal", "yuzde 20" }),
        ("engelli", new[] { "engelsiz", "burs", "indirim", "ozurlu", "rapor" }),
        ("tek ders", new[] { "mezuniyet", "tek ders sinav" }),
        ("askerlik", new[] { "askeralma", "tecil", "erteleme", "7179" }),
        ("veli", new[] { "kvkk", "6698", "kisisel veri", "ucuncu kisi", "acik riza" }),
        ("harc", new[] { "ogrenim ucret", "taksit", "burs" }),
        ("muafiyet", new[] { "intibak", "kredi transfer", "esdeger" })
    };

    private readonly List<Dictionary<string, int>> _chunkTermFreqs = new();
    private readonly List<int> _chunkLengths = new();
    private readonly List<string> _chunkNormTexts = new();
    private readonly List<string> _chunkNormTitles = new();
    private readonly List<string> _chunkNormHeads = new();
    private readonly Dictionary<string, int> _docFreq = new(StringComparer.Ordinal);
    private double _avgChunkLen = 100.0;

    private CorpusBundle _officialCorpus = new();
    private CorpusBundle _userCorpus = new();

    public KnowledgeBaseService(
        SettingsService settings,
        DocumentParserService parser,
        AnnouncementSyncService announcements,
        string appBaseDir)
    {
        _settings = settings;
        _parser = parser;
        _announcements = announcements;
        _appBaseDir = appBaseDir;
        _userCorpusPath = Path.Combine(_settings.AppDataDir, "user_corpus.json");

        var installedSources = Path.Combine(_appBaseDir, "Sources");
        var devSources = Path.GetFullPath(Path.Combine(_appBaseDir, "..", "..", "..", "..", "01_NotDefteri_Kaynaklari"));
        if (Directory.Exists(installedSources))
            BundledSourcesDir = installedSources;
        else if (Directory.Exists(devSources))
            BundledSourcesDir = devSources;
        else
        {
            Directory.CreateDirectory(installedSources);
            BundledSourcesDir = installedSources;
        }

        LoadAll();
    }

    public void LoadAll()
    {
        lock (_syncLock)
        {
            var prebuiltCorpusPath = FindDataFile("preindexed_corpus.json");
            if (prebuiltCorpusPath is not null && File.Exists(prebuiltCorpusPath))
            {
                var json = File.ReadAllText(prebuiltCorpusPath, Encoding.UTF8);
                _officialCorpus = JsonSerializer.Deserialize<CorpusBundle>(json, JsonOpts) ?? new CorpusBundle();
                IndexUpdatedAt = string.IsNullOrWhiteSpace(_officialCorpus.GeneratedAt)
                    ? DateTime.Now.ToString("yyyy-MM-dd")
                    : _officialCorpus.GeneratedAt;
            }

            var calPath = FindDataFile("akademik_takvim_2026_2027.json");
            if (calPath is not null && File.Exists(calPath))
            {
                var calJson = File.ReadAllText(calPath, Encoding.UTF8);
                Calendar = JsonSerializer.Deserialize<CalendarData>(calJson, JsonOpts) ?? new CalendarData();
                // User confirmed 2026-2027 calendar typo is fixed -> suppress legacy warning flags
                Calendar.KnownNotice = "";
                foreach (var ev in Calendar.Events)
                {
                    ev.HasTypoWarning = false;
                    ev.WarningNote = "";
                }
            }

            if (File.Exists(_userCorpusPath))
            {
                try
                {
                    var uJson = File.ReadAllText(_userCorpusPath, Encoding.UTF8);
                    _userCorpus = JsonSerializer.Deserialize<CorpusBundle>(uJson, JsonOpts) ?? new CorpusBundle();
                }
                catch
                {
                    _userCorpus = new CorpusBundle();
                }
            }
            else
            {
                _userCorpus = new CorpusBundle();
            }

            var localFaqCachePath = Path.Combine(_settings.AppDataDir, "verified_faq_cache.json");
            var faqCachePath = File.Exists(localFaqCachePath) ? localFaqCachePath : FindDataFile("verified_faq_cache.json");
            if (faqCachePath is not null && File.Exists(faqCachePath))
            {
                try
                {
                    var fqJson = File.ReadAllText(faqCachePath, Encoding.UTF8);
                    VerifiedFaqs = JsonSerializer.Deserialize<List<VerifiedFaqItem>>(fqJson, JsonOpts) ?? new();
                    RebuildFaqTokenIndexLocked();
                }
                catch { VerifiedFaqs = new(); }
            }

            var localCalPath = Path.Combine(_settings.AppDataDir, "takvim_2026_2027.json");
            if (File.Exists(localCalPath))
            {
                try
                {
                    var cal = JsonSerializer.Deserialize<CalendarData>(File.ReadAllText(localCalPath, Encoding.UTF8), JsonOpts);
                    if (cal?.Events is { Count: > 0 }) Calendar = cal;
                }
                catch { }
            }

            var localAlertsPath = Path.Combine(_settings.AppDataDir, "aktif_takvim_uyarilari.json");
            if (File.Exists(localAlertsPath))
            {
                try
                {
                    ActiveCalendarAlerts = JsonSerializer.Deserialize<CalendarAlertsPayload>(File.ReadAllText(localAlertsPath, Encoding.UTF8), JsonOpts) ?? new();
                }
                catch { }
            }

            NormalizeOperationalDataLocked();
            RebuildInMemoryIndexLocked();
        }
    }

    /// <summary>
    /// Normalizes legacy unit names into the current official name ("Öğrenci İşleri Direktörlüğü")
    /// on operational calendar, FAQ, and alert payloads (never modifying Official Gazette corpus PDFs).
    /// </summary>
    public static string NormalizeInstitutionalTerminology(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";
        var s = text;
        s = Regex.Replace(s, @"\b\u00D6\u0130DB[\u2019']ye\b", "Öğrenci İşleri Direktörlüğüne", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b\u00D6\u0130DB[\u2019']nin\b", "Öğrenci İşleri Direktörlüğünün", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b\u00D6\u0130DB[\u2019']den\b", "Öğrenci İşleri Direktörlüğünden", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b\u00D6\u0130DB[\u2019']de\b", "Öğrenci İşleri Direktörlüğünde", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b\u00D6\u0130DB\s+\u0130\u015Flemi\b", "Direktörlük İşlemi", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b\u00D6\u011Frenci\s+\u0130\u015Fleri\s+Daire\s+Ba\u015Fkanl\u0131\u011F\u0131nca\b", "Öğrenci İşleri Direktörlüğünce", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b\u00D6\u011Frenci\s+\u0130\u015Fleri\s+Daire\s+Ba\u015Fkanl\u0131\u011F\u0131\b", "Öğrenci İşleri Direktörlüğü", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bMali\s+\u0130\u015Fler\s+Daire\s+Ba\u015Fkanl\u0131\u011F\u0131nca\b", "Mali İşler Direktörlüğünce", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bMali\s+\u0130\u015Fler\s+Daire\s+Ba\u015Fkanl\u0131\u011F\u0131\b", "Mali İşler Direktörlüğü", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"SKS-\u00D6\u0130DB", "Sağlık, Kültür ve Spor / Öğrenci İşleri Direktörlüğü", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"Fak\u00FClte/\u00D6\u0130DB", "Fakülte / Öğrenci İşleri Direktörlüğü", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b\u00D6\u0130DB\b", "Öğrenci İşleri Direktörlüğü", RegexOptions.IgnoreCase);
        return s;
    }

    private void NormalizeOperationalDataLocked()
    {
        if (Calendar?.Events != null)
        {
            foreach (var ev in Calendar.Events)
            {
                if (ev == null) continue;
                ev.Title = NormalizeInstitutionalTerminology(ev.Title);
                ev.Period = NormalizeInstitutionalTerminology(ev.Period);
            }
        }
        if (VerifiedFaqs != null)
        {
            foreach (var f in VerifiedFaqs)
            {
                if (f == null) continue;
                f.Question = NormalizeInstitutionalTerminology(f.Question);
                f.AnswerMarkdown = NormalizeInstitutionalTerminology(f.AnswerMarkdown);
                f.LegalBasis = NormalizeInstitutionalTerminology(f.LegalBasis);
            }
        }
        if (ActiveCalendarAlerts?.Alerts != null)
        {
            foreach (var a in ActiveCalendarAlerts.Alerts)
            {
                if (a == null) continue;
                a.Title = NormalizeInstitutionalTerminology(a.Title);
                a.EbysDraftText = NormalizeInstitutionalTerminology(a.EbysDraftText);
            }
        }
    }

    public CalendarAlertsPayload ActiveCalendarAlerts { get; private set; } = new();
    private readonly Dictionary<string, HashSet<string>> _faqTokenCache = new(StringComparer.Ordinal);

    private void RebuildFaqTokenIndexLocked()
    {
        _faqTokenCache.Clear();
        foreach (var item in VerifiedFaqs)
        {
            var key = item.Id ?? item.Question ?? "";
            _faqTokenCache[key] = TokenizeAndStem(item.Question ?? "", dropStopWords: true).ToHashSet();
        }
    }

    public int ImportVerifiedFaqCacheJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            var items = JsonSerializer.Deserialize<List<VerifiedFaqItem>>(json, JsonOpts);
            if (items == null || items.Count == 0) return 0;
            lock (_syncLock)
            {
                VerifiedFaqs = items;
                NormalizeOperationalDataLocked();
                RebuildFaqTokenIndexLocked();
                try
                {
                    var dst = Path.Combine(_settings.AppDataDir, "verified_faq_cache.json");
                    var tmp = dst + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(VerifiedFaqs, JsonOpts), new UTF8Encoding(false));
                    File.Move(tmp, dst, overwrite: true);
                }
                catch { }
                return VerifiedFaqs.Count;
            }
        }
        catch { return 0; }
    }

    public bool ImportCalendarJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            var cal = JsonSerializer.Deserialize<CalendarData>(json, JsonOpts);
            if (cal?.Events is null || cal.Events.Count == 0) return false;
            lock (_syncLock)
            {
                Calendar = cal;
                NormalizeOperationalDataLocked();
                try
                {
                    var dst = Path.Combine(_settings.AppDataDir, "takvim_2026_2027.json");
                    var tmp = dst + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(Calendar, JsonOpts), new UTF8Encoding(false));
                    File.Move(tmp, dst, overwrite: true);
                }
                catch { }
                return true;
            }
        }
        catch { return false; }
    }

    public int ImportCalendarAlertsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            var payload = JsonSerializer.Deserialize<CalendarAlertsPayload>(json, JsonOpts);
            if (payload is null) return 0;
            // Filter strictly non-past alerts
            var todayIso = DateTime.Today.ToString("yyyy-MM-dd");
            payload.Alerts = (payload.Alerts ?? new())
                .Where(a => a != null && a.BusinessDaysLeft >= 0 && string.CompareOrdinal(a.StartDate ?? "", todayIso) >= 0)
                .ToList();
            lock (_syncLock)
            {
                ActiveCalendarAlerts = payload;
                NormalizeOperationalDataLocked();
                try
                {
                    var dst = Path.Combine(_settings.AppDataDir, "aktif_takvim_uyarilari.json");
                    var tmp = dst + ".tmp";
                    File.WriteAllText(tmp, JsonSerializer.Serialize(ActiveCalendarAlerts, JsonOpts), new UTF8Encoding(false));
                    File.Move(tmp, dst, overwrite: true);
                }
                catch { }
                return payload.Alerts.Count;
            }
        }
        catch { return 0; }
    }

    /// <summary>
    /// 0-Token Golden FAQ Cache matcher for standard, frequently-asked Student Affairs questions.
    /// Respects StudentContext level and item ExcludeKeywords so graduate/prep/exception queries are never misrouted.
    /// </summary>
    public VerifiedFaqItem? MatchVerifiedFaq(string query, StudentContextDto? studentContext = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        lock (_syncLock)
        {
            if (VerifiedFaqs.Count == 0) return null;
            var normQ = NormalizeTr(query);
            // Never short-circuit very long personalized petitions/emails through generic FAQ cache
            if (normQ.Length > 155) return null;
            var qTokens = TokenizeAndStem(query, dropStopWords: true).Distinct().ToList();
            if (qTokens.Count < 2) return null;

            string selectedLevel = NormalizeTr(studentContext?.Level ?? "");
            bool hasSpecificCtx = !string.IsNullOrWhiteSpace(studentContext?.EntryYear) ||
                                  !string.IsNullOrWhiteSpace(studentContext?.AdmissionChannel) ||
                                  !string.IsNullOrWhiteSpace(studentContext?.ScholarshipStatus);
            if (hasSpecificCtx) return null;

            VerifiedFaqItem? best = null;
            double bestScore = 0;

            foreach (var item in VerifiedFaqs)
            {
                // Respect ExcludeKeywords (e.g. do not return undergraduate azami süre FAQ when query mentions lisansüstü/doktora)
                if (item.ExcludeKeywords != null && item.ExcludeKeywords.Any(ex => !string.IsNullOrWhiteSpace(ex) && normQ.Contains(NormalizeTr(ex), StringComparison.Ordinal)))
                    continue;

                // Respect selected Level chip if specified
                if (!string.IsNullOrWhiteSpace(selectedLevel) && item.Levels != null && item.Levels.Count > 0)
                {
                    bool levelMatches = item.Levels.Any(lv =>
                    {
                        var nlv = NormalizeTr(lv);
                        return selectedLevel.Contains(nlv, StringComparison.Ordinal) ||
                               (nlv == "lisansustu" && (selectedLevel.Contains("yuksek") || selectedLevel.Contains("doktora") || selectedLevel.Contains("tez")));
                    });
                    if (!levelMatches) continue;
                }

                double score = 0;
                int kwHits = 0;
                foreach (var kw in item.Keywords)
                {
                    var nkw = NormalizeTr(kw);
                    if (!string.IsNullOrEmpty(nkw) && normQ.Contains(nkw, StringComparison.Ordinal))
                    {
                        kwHits++;
                        score += nkw.Contains(' ') ? 3.5 : 2.0;
                    }
                }

                var faqKey = item.Id ?? item.Question ?? "";
                if (!_faqTokenCache.TryGetValue(faqKey, out var itemTokens))
                {
                    itemTokens = TokenizeAndStem(item.Question ?? "", dropStopWords: true).ToHashSet();
                    _faqTokenCache[faqKey] = itemTokens;
                }
                int overlap = qTokens.Count(t => itemTokens.Contains(t));
                double jaccard = (double)overlap / Math.Max(1, qTokens.Count + itemTokens.Count - overlap);
                score += jaccard * 6.0;

                if (kwHits >= 2 || (kwHits >= 1 && jaccard >= 0.35))
                {
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = item;
                    }
                }
            }

            return bestScore >= 4.2 ? best : null;
        }
    }

    /// <summary>
    /// Norm Hierarchy weighting: Kanun (1.00) > YÖK Yönetmelik (0.98) > FSMVÜ Yönetmelik (0.95)
    /// > FSMVÜ Yönerge (0.90) > Usul-Esas/Kılavuz (0.82) > Duyuru (0.78) > Özet/SSS/Rehber (0.50).
    /// Summary/FAQ check runs BEFORE YÖK category so YÖK FAQ sheets NEVER outrank binding FSMVÜ regulations!
    /// </summary>
    public static (string Level, double Weight) ComputeNormHierarchy(string category, string title, string fileType, string relativePath)
    {
        var cat = NormalizeTr(category);
        var tit = NormalizeTr(title);
        var rel = NormalizeTr(relativePath);

        if (cat.Contains("kanun") || tit.Contains("sayili kanun") ||
            tit.Contains("2547") || tit.Contains("6698") || tit.Contains("7179") ||
            tit.Contains("3071") || tit.Contains("4982") || tit.Contains("5510"))
            return ("Kanun / Üst Mevzuat", 1.00);

        if (tit.Contains("ozeti") || tit.Contains("ozet") || tit.Contains("sikca sorulan") ||
            cat.Contains("genel bilgiler") || cat.Contains("sikca sorulan") ||
            rel.Contains("fsmvu_burslari") || rel.Contains("resmi_sss"))
            return ("Özet / Bilgi Notu", 0.50);

        if (tit.Contains("uygulama esaslari") && cat.Contains("yok ust"))
            return ("YÖK Uygulama Rehberi", 0.84);

        if (cat.Contains("yok ust") || (tit.Contains("yok") && tit.Contains("yonetmelig")))
            return ("YÖK Çerçeve Yönetmeliği", 0.98);
        if (cat.Contains("yonetmelik") || tit.Contains("yonetmelig"))
            return ("FSMVÜ Yönetmeliği", 0.95);
        if (cat.Contains("yonerge") || tit.Contains("yonerges"))
            return ("FSMVÜ Yönergesi", 0.90);
        if (cat.Contains("usul") || cat.Contains("kilavuz") || tit.Contains("usul") || tit.Contains("esaslar"))
            return ("Uygulama Esası / Kılavuz", 0.82);
        if (cat.Contains("duyuru") || fileType == "DUYURU")
            return ("Resmî Duyuru", 0.78);
        return ("Kurumsal Kaynak", 0.75);
    }

    public void RefreshAnnouncementsIndex()
    {
        lock (_syncLock)
        {
            RebuildInMemoryIndexLocked();
        }
    }

    private string? FindDataFile(string fileName)
    {
        var candidates = new[]
        {
            Path.Combine(_appBaseDir, "PrebuiltData", fileName),
            Path.Combine(_appBaseDir, "data", fileName),
            Path.GetFullPath(Path.Combine(_appBaseDir, "..", "..", "..", "PrebuiltData", fileName)),
            Path.GetFullPath(Path.Combine(_appBaseDir, "..", "..", "..", "..", "data", fileName))
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private void RebuildInMemoryIndexLocked()
    {
        var annItems = _announcements.Cache.Items;

        // Build local collections first, then publish atomically to prevent Collection-was-modified races!
        var newDocs = new List<DocumentEntry>(_officialCorpus.Documents.Count + _userCorpus.Documents.Count + annItems.Count);
        newDocs.AddRange(_officialCorpus.Documents);
        newDocs.AddRange(_userCorpus.Documents);

        var newChunks = new List<TextChunk>(_officialCorpus.Chunks.Count + _userCorpus.Chunks.Count + annItems.Count * 2);
        newChunks.AddRange(_officialCorpus.Chunks);
        newChunks.AddRange(_userCorpus.Chunks);

        // Index live university & Ogrenci Isleri announcements into the unified RAG corpus!
        foreach (var ann in annItems)
        {
            var doc = new DocumentEntry
            {
                Id = ann.Id,
                Title = ann.Title,
                Category = $"Güncel Duyuru · {ann.SourceBoard}",
                FileType = "DUYURU",
                RelativePath = "",
                NotebookFilename = ann.Title,
                SourceUrl = ann.Url,
                SizeBytes = Encoding.UTF8.GetByteCount(ann.Content ?? ""),
                PageCount = 1,
                ChunkCount = 1,
                IsUserAdded = false,
                IsAnnouncement = true,
                AddedAt = ann.DateIso,
                Summary = ann.Summary
            };
            newDocs.Add(doc);

            var annText = $"Duyuru Başlığı: {ann.Title}\nTarih: {ann.DateDisplay}\nBirim: {ann.Category}\n\n{ann.Content}";
            newChunks.Add(new TextChunk
            {
                Id = $"{ann.Id}_c0001",
                DocId = ann.Id,
                DocTitle = $"{ann.Title} ({ann.DateDisplay})",
                Category = $"Güncel Duyuru · {ann.SourceBoard}",
                FileType = "DUYURU",
                RelativePath = "",
                SourceUrl = ann.Url,
                IsUserAdded = false,
                IsAnnouncement = true,
                Page = 1,
                Heading = $"Resmî Duyuru · {ann.DateDisplay}",
                Text = annText.Length > 4000 ? annText[..4000] : annText
            });
        }

        var newFaqs = new List<FaqEntry>(_officialCorpus.Faqs);

        _chunkTermFreqs.Clear();
        _chunkLengths.Clear();
        _chunkNormTexts.Clear();
        _chunkNormTitles.Clear();
        _chunkNormHeads.Clear();
        _docFreq.Clear();

        long totalLen = 0;
        foreach (var d in newDocs)
        {
            var (lvl, w) = ComputeNormHierarchy(d.Category, d.Title, d.FileType, d.RelativePath);
            d.NormLevel = lvl;
            d.NormWeight = w;
            if (string.IsNullOrWhiteSpace(d.ValidityStatus)) d.ValidityStatus = "Yürürlükte";
        }

        foreach (var ch in newChunks)
        {
            var (lvl, w) = ComputeNormHierarchy(ch.Category, ch.DocTitle, ch.FileType, ch.RelativePath);
            ch.NormLevel = lvl;
            ch.NormWeight = w;
            if (string.IsNullOrWhiteSpace(ch.ValidityStatus)) ch.ValidityStatus = "Yürürlükte";

            _chunkNormTexts.Add(NormalizeTr(ch.Text));
            _chunkNormTitles.Add(NormalizeTr(ch.DocTitle));
            _chunkNormHeads.Add(NormalizeTr(ch.Heading));

            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            var combined = $"{ch.DocTitle} {ch.Category} {ch.Heading} {ch.Text}";
            var tokens = TokenizeAndStem(combined, dropStopWords: false);
            foreach (var tok in tokens)
            {
                tf.TryGetValue(tok, out int count);
                tf[tok] = count + 1;
            }
            foreach (var term in tf.Keys)
            {
                _docFreq.TryGetValue(term, out int df);
                _docFreq[term] = df + 1;
            }

            _chunkTermFreqs.Add(tf);
            _chunkLengths.Add(tokens.Count);
            totalLen += tokens.Count;
        }

        // Atomic reference publish so concurrent readers never observe partially-mutated lists
        Documents = newDocs;
        Chunks = newChunks;
        Faqs = newFaqs;
        _avgChunkLen = newChunks.Count > 0 ? Math.Max(1.0, (double)totalLen / newChunks.Count) : 100.0;
    }

    private void SaveUserCorpusLocked()
    {
        _userCorpus.GeneratedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        _userCorpus.DocumentCount = _userCorpus.Documents.Count;
        _userCorpus.ChunkCount = _userCorpus.Chunks.Count;
        var json = JsonSerializer.Serialize(_userCorpus, JsonOpts);
        File.WriteAllText(_userCorpusPath, json, new UTF8Encoding(false));
    }

    public ImportResultDto ImportFiles(IEnumerable<string> filePaths, string category = "Kullanıcı Kaynakları")
    {
        var result = new ImportResultDto { Success = true };

        lock (_syncLock)
        {
            foreach (var srcPath in filePaths)
            {
                try
                {
                    if (!File.Exists(srcPath))
                    {
                        result.SkippedCount++;
                        continue;
                    }

                    var ext = Path.GetExtension(srcPath).ToLowerInvariant();
                    if (!DocumentParserService.SupportedExtensions.Contains(ext))
                    {
                        result.SkippedCount++;
                        result.Warnings.Add($"Desteklenmeyen dosya atlandı: {Path.GetFileName(srcPath)}");
                        continue;
                    }

                    var safeName = SanitizeFileName(Path.GetFileName(srcPath));
                    var docId = $"user_{DateTime.Now:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
                    var storedFileName = $"{docId}_{safeName}";
                    var destPath = Path.Combine(UserSourcesDir, storedFileName);
                    File.Copy(srcPath, destPath, overwrite: true);

                    var (doc, chunks, warning) = _parser.ParseFile(
                        destPath,
                        storedFileName,
                        docId,
                        category: string.IsNullOrWhiteSpace(category) ? "Kullanıcı Kaynakları" : category.Trim(),
                        customTitle: Path.GetFileNameWithoutExtension(srcPath).Replace('_', ' ').Replace('-', ' '),
                        sourceUrl: "",
                        isUserAdded: true
                    );

                    var existing = _userCorpus.Documents.FirstOrDefault(
                        d => NormalizeTr(d.Title) == NormalizeTr(doc.Title));
                    if (existing is not null)
                    {
                        RemoveUserDocumentLocked(existing.Id);
                    }

                    _userCorpus.Documents.Add(doc);
                    _userCorpus.Chunks.AddRange(chunks);

                    result.ImportedCount++;
                    result.TotalChunksAdded += chunks.Count;
                    result.ImportedTitles.Add(doc.Title);
                    if (!string.IsNullOrWhiteSpace(warning))
                    {
                        result.Warnings.Add(warning);
                    }
                }
                catch (Exception ex)
                {
                    result.SkippedCount++;
                    result.Warnings.Add($"{Path.GetFileName(srcPath)} okunamadı: {ex.Message}");
                }
            }

            if (result.ImportedCount > 0)
            {
                SaveUserCorpusLocked();
                RebuildInMemoryIndexLocked();
            }
        }

        return result;
    }

    public ImportResultDto ImportFolder(string folderPath, string category = "Kullanıcı Kaynakları")
    {
        if (!Directory.Exists(folderPath))
        {
            return new ImportResultDto { Success = false, Warnings = { "Seçilen klasör bulunamadı." } };
        }

        var files = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
            .Where(f => DocumentParserService.SupportedExtensions.Contains(Path.GetExtension(f)))
            .ToList();

        return ImportFiles(files, category);
    }

    public bool DeleteUserDocument(string docId)
    {
        lock (_syncLock)
        {
            var removed = RemoveUserDocumentLocked(docId);
            if (removed)
            {
                SaveUserCorpusLocked();
                RebuildInMemoryIndexLocked();
            }
            return removed;
        }
    }

    private bool RemoveUserDocumentLocked(string docId)
    {
        var doc = _userCorpus.Documents.FirstOrDefault(d => d.Id == docId);
        if (doc is null) return false;

        _userCorpus.Documents.Remove(doc);
        _userCorpus.Chunks.RemoveAll(c => c.DocId == docId);

        var filePath = Path.Combine(UserSourcesDir, doc.RelativePath);
        try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
        return true;
    }

    public string? ResolveAbsoluteFilePath(string docId)
    {
        lock (_syncLock)
        {
            var doc = Documents.FirstOrDefault(d => d.Id == docId);
            if (doc is null || doc.IsAnnouncement) return null;

            var rel = doc.RelativePath.Replace('/', Path.DirectorySeparatorChar);
            var full = doc.IsUserAdded
                ? Path.Combine(UserSourcesDir, rel)
                : Path.Combine(BundledSourcesDir, rel);

            return File.Exists(full) ? full : null;
        }
    }

    public string ReadDocumentText(string docId, int maxChars = 120000)
    {
        lock (_syncLock)
        {
            var doc = Documents.FirstOrDefault(d => d.Id == docId);
            if (doc is null) return "";

            if (doc.IsAnnouncement)
            {
                var ann = _announcements.Cache.Items.FirstOrDefault(a => a.Id == docId);
                if (ann is not null)
                {
                    return $"{ann.Title}\nTarih: {ann.DateDisplay} | Birim: {ann.Category}\nKaynak: {ann.Url}\n\n{ann.Content}";
                }
            }

            var abs = ResolveAbsoluteFilePath(docId);
            if (abs is not null && (doc.FileType == "MD" || doc.FileType == "TXT"))
            {
                var content = File.ReadAllText(abs, Encoding.UTF8);
                return content.Length > maxChars ? content[..maxChars] : content;
            }

            var sb = new StringBuilder();
            foreach (var ch in Chunks.Where(c => c.DocId == docId))
            {
                sb.AppendLine(!string.IsNullOrWhiteSpace(ch.Heading)
                    ? $"### {ch.Heading} (Sayfa {ch.Page})"
                    : $"### Sayfa {ch.Page}");
                sb.AppendLine(ch.Text);
                sb.AppendLine();
                if (sb.Length >= maxChars) break;
            }
            return sb.ToString();
        }
    }

    public List<CitationDto> RetrieveTopChunks(string query, int topK = 8, double minScore = 3.2)
    {
        lock (_syncLock)
        {
            if (string.IsNullOrWhiteSpace(query) || Chunks.Count == 0)
                return new List<CitationDto>();

            var normQuery = NormalizeTr(query);
            var queryTokens = TokenizeAndStem(query, dropStopWords: true);
            if (queryTokens.Count == 0)
                return new List<CitationDto>();

            // Expand with domain-specific Student Affairs legal synonyms (0 MB local model)
            foreach (var (trigger, expansions) in LegalSynonyms)
            {
                if (normQuery.Contains(trigger, StringComparison.Ordinal))
                {
                    foreach (var exp in expansions)
                        queryTokens.AddRange(TokenizeAndStem(exp, dropStopWords: true));
                }
            }

            var uniqueQueryTerms = queryTokens.Distinct(StringComparer.Ordinal).ToList();
            var maddeMatch = Regex.Match(normQuery, @"madde\s+(\d+)");
            string? requestedMadde = maddeMatch.Success ? $"madde {maddeMatch.Groups[1].Value}" : null;

            int totalDocs = Chunks.Count;
            const double k1 = 1.5;
            const double b = 0.75;

            var scored = new List<(int Index, double Score)>(64);

            for (int i = 0; i < totalDocs; i++)
            {
                var tfMap = _chunkTermFreqs[i];
                double score = 0.0;
                int matchedTerms = 0;

                foreach (var term in uniqueQueryTerms)
                {
                    if (tfMap.TryGetValue(term, out int tf) && tf > 0)
                    {
                        matchedTerms++;
                        _docFreq.TryGetValue(term, out int df);
                        double idf = Math.Log(1.0 + (totalDocs - df + 0.5) / (df + 0.5));
                        double denom = tf + k1 * (1.0 - b + b * (_chunkLengths[i] / _avgChunkLen));
                        score += idf * ((tf * (k1 + 1.0)) / denom);
                    }
                }

                if (score <= 0) continue;

                var ch = Chunks[i];
                var normText = _chunkNormTexts[i];
                var normTitle = _chunkNormTitles[i];
                var normHead = _chunkNormHeads[i];

                if (uniqueQueryTerms.Count > 1)
                {
                    double coverage = (double)matchedTerms / uniqueQueryTerms.Count;
                    score *= (0.65 + 0.9 * coverage);
                }

                if (normQuery.Length >= 5 && normText.Contains(normQuery, StringComparison.Ordinal))
                    score *= 1.55;

                foreach (var term in uniqueQueryTerms)
                {
                    if (term.Length >= 3 && normTitle.Contains(term, StringComparison.Ordinal)) score += 1.6;
                    if (term.Length >= 3 && normHead.Contains(term, StringComparison.Ordinal)) score += 1.2;
                }

                if (requestedMadde is not null &&
                    (normHead.Contains(requestedMadde, StringComparison.Ordinal) ||
                     normText.Contains(requestedMadde, StringComparison.Ordinal)))
                {
                    score *= 2.1;
                }

                // Apply Norm Hierarchy weight so Kanun/Yönetmelik/Yönerge outrank Summary/FAQ sheets!
                double normBoost = 0.45 + (0.95 * ch.NormWeight);
                score *= normBoost;

                // Slight freshness boost for recent official announcements when query mentions duyuru/takvim/güncel
                if (ch.IsAnnouncement && (normQuery.Contains("duyuru") || normQuery.Contains("sinav takvim") || normQuery.Contains("aciklandi") || normQuery.Contains("guncel")))
                {
                    score *= 1.35;
                }

                if (score >= minScore)
                {
                    scored.Add((i, score));
                }
            }

            var results = new List<CitationDto>();
            var docCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var (idx, sc) in scored.OrderByDescending(x => x.Score))
            {
                var ch = Chunks[idx];
                docCounts.TryGetValue(ch.DocId, out int dCount);
                if (dCount >= 3 && results.Count < topK) continue;

                docCounts[ch.DocId] = dCount + 1;
                results.Add(new CitationDto
                {
                    DocId = ch.DocId,
                    Title = ch.DocTitle,
                    Category = ch.Category,
                    FileType = ch.FileType,
                    Page = ch.Page,
                    Heading = ch.Heading,
                    Excerpt = ch.Text.Length > 480 ? ch.Text[..480] + "…" : ch.Text,
                    FullText = ch.Text,
                    NormLevel = ch.NormLevel,
                    NormWeight = ch.NormWeight,
                    ValidityStatus = ch.ValidityStatus,
                    RelativePath = ch.RelativePath,
                    SourceUrl = ch.SourceUrl,
                    IsUserAdded = ch.IsUserAdded,
                    IsAnnouncement = ch.IsAnnouncement,
                    Score = Math.Round(sc, 2)
                });

                if (results.Count >= topK) break;
            }

            return results;
        }
    }

    public List<CalendarEvent> FindMatchingCalendarEvents(string query, int maxResults = 6)
    {
        lock (_syncLock)
        {
            if (Calendar.Events.Count == 0 || string.IsNullOrWhiteSpace(query))
                return new List<CalendarEvent>();

            var normQ = NormalizeTr(query);
            var qTokens = TokenizeAndStem(query, dropStopWords: true);
            if (qTokens.Count == 0) return new List<CalendarEvent>();

            var scored = new List<(CalendarEvent Ev, double Score)>();
            foreach (var ev in Calendar.Events)
            {
                var hay = NormalizeTr($"{ev.Title} {ev.Period} {ev.Category} {ev.DisplayDate}");
                double sc = 0;

                if (normQ.Length >= 4 && hay.Contains(normQ, StringComparison.Ordinal)) sc += 6.0;
                foreach (var tok in qTokens)
                {
                    if (tok.Length >= 3 && hay.Contains(tok, StringComparison.Ordinal)) sc += 2.0;
                }

                if (sc >= 2.0)
                {
                    if (ev.IsCritical) sc += 0.5;
                    scored.Add((ev, sc));
                }
            }

            return scored
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Ev.StartDate)
                .Take(maxResults)
                .Select(x => x.Ev)
                .ToList();
        }
    }

    public List<(FaqEntry Faq, double Score)> FindMatchingFaqs(string query, int maxResults = 3)
    {
        lock (_syncLock)
        {
            var qTokens = TokenizeAndStem(query, dropStopWords: true).Distinct().ToList();
            if (qTokens.Count == 0) return new();

            var matches = new List<(FaqEntry Faq, double Score)>();
            foreach (var faq in Faqs)
            {
                var qHay = NormalizeTr(faq.Question);
                var aHay = NormalizeTr(faq.Answer);
                double sc = 0;
                int hits = 0;
                foreach (var t in qTokens)
                {
                    if (qHay.Contains(t, StringComparison.Ordinal)) { sc += 3.0; hits++; }
                    else if (aHay.Contains(t, StringComparison.Ordinal)) { sc += 1.2; hits++; }
                }
                if (hits > 0 && sc >= 3.5)
                {
                    double coverage = (double)hits / Math.Max(1, qTokens.Count);
                    matches.Add((faq, sc * (0.6 + coverage)));
                }
            }

            return matches.OrderByDescending(x => x.Score).Take(maxResults).ToList();
        }
    }

    public List<SearchResultDto> GlobalSearch(string query, int limit = 30)
    {
        var results = new List<SearchResultDto>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        foreach (var ev in FindMatchingCalendarEvents(query, 6))
        {
            results.Add(new SearchResultDto
            {
                Kind = "calendar",
                DocId = ev.Id,
                Title = ev.Title,
                Category = $"2026–2027 Takvim · {ev.Period}",
                FileType = "TAKVİM",
                Snippet = ev.DisplayDate,
                SourceUrl = Calendar.SourceUrl,
                Score = 100
            });
        }

        foreach (var (faq, sc) in FindMatchingFaqs(query, 4))
        {
            results.Add(new SearchResultDto
            {
                Kind = "faq",
                DocId = faq.DocId,
                Title = faq.Question,
                Category = "Resmî Sıkça Sorulan Sorular",
                FileType = "SSS",
                Snippet = faq.Answer.Length > 260 ? faq.Answer[..260] + "..." : faq.Answer,
                Score = sc * 10
            });
        }

        var chunks = RetrieveTopChunks(query, 24, minScore: 2.0);
        var seenDocs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in chunks)
        {
            if (!seenDocs.Add(c.DocId)) continue;
            results.Add(new SearchResultDto
            {
                Kind = "document",
                DocId = c.DocId,
                Title = c.Title,
                Category = c.Category,
                FileType = c.FileType,
                Snippet = BuildBestSnippet(c.Excerpt, query, 260),
                Page = c.Page,
                Heading = c.Heading,
                RelativePath = c.RelativePath,
                SourceUrl = c.SourceUrl,
                IsUserAdded = c.IsUserAdded,
                Score = c.Score
            });
            if (results.Count >= limit) break;
        }

        return results;
    }

    public static string BuildBestSnippet(string text, string query, int maxLen = 280)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var clean = text.Replace("\n", " ").Trim();
        if (clean.Length <= maxLen) return clean;

        var normClean = NormalizeTr(clean);
        var terms = TokenizeAndStem(query, dropStopWords: true);
        int bestPos = 0;

        foreach (var t in terms)
        {
            int pos = normClean.IndexOf(t, StringComparison.Ordinal);
            if (pos >= 0)
            {
                bestPos = Math.Max(0, pos - 60);
                break;
            }
        }

        int len = Math.Min(maxLen, clean.Length - bestPos);
        var slice = clean.Substring(bestPos, len).Trim();
        if (bestPos > 0) slice = "…" + slice;
        if (bestPos + len < clean.Length) slice += "…";
        return slice;
    }

    public static string NormalizeTr(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        var lower = input.ToLower(TrCulture);
        var sb = new StringBuilder(lower.Length);
        foreach (var ch in lower)
        {
            sb.Append(ch switch
            {
                'ç' => 'c',
                'ğ' => 'g',
                'ı' => 'i',
                'ö' => 'o',
                'ş' => 's',
                'ü' => 'u',
                'â' => 'a',
                'î' => 'i',
                'û' => 'u',
                '\u0307' => '\0',
                _ => ch
            });
        }
        return sb.ToString().Replace("\0", "");
    }

    public static List<string> TokenizeAndStem(string input, bool dropStopWords)
    {
        var norm = NormalizeTr(input);
        var matches = TokenRegex.Matches(norm);
        var list = new List<string>(matches.Count);

        foreach (Match m in matches)
        {
            var tok = m.Value;
            if (tok.Length < 2) continue;
            if (dropStopWords && TurkishStopWords.Contains(tok)) continue;

            var stemmed = StemTurkishToken(tok);
            if (dropStopWords && TurkishStopWords.Contains(stemmed)) continue;

            list.Add(stemmed);
            if (stemmed != tok && tok.Length >= 5) list.Add(tok);
        }
        return list;
    }

    private static string StemTurkishToken(string token)
    {
        if (token.Length <= 4 || token.All(char.IsDigit)) return token;
        foreach (var suf in Suffixes)
        {
            if (token.EndsWith(suf, StringComparison.Ordinal) && token.Length - suf.Length >= 4)
                return token[..^suf.Length];
        }
        return token;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(invalid.Contains(ch) ? '_' : ch);
        return sb.ToString();
    }
}
