using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Quota-negative, KVKK-hardened AI Assistant orchestrator:
/// - 0-token local Small-Talk + 0-token Golden FAQ Cache + Session Semantic Cache
/// - Invisible Pre/Post-LLM KVKK Masking Middleware (zero PII leaves local PC)
/// - Zero raw cloud pixel uploads (Ctrl+V screenshots go through offline Windows.Media.Ocr -> KVKK Mask -> text only)
/// - Compact Norm-Hierarchy RAG (~700-950 prompt tokens instead of 4,200+)
/// - 15 RPM local TokenBucket queue + Primary/Fallback Gemini router + Offline BM25F fallback
/// - One-click Output Transformers (EBYS Üst Yazı & Official English Reply for international students)
/// </summary>
public sealed class AiChatService
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(50)
    };

    private static readonly string[] DateKeywords =
    {
        "ne zaman", "hangi tarih", "tarih", "takvim", "son gun", "baslangic", "bitis",
        "donem", "guz", "bahar", "ek sinav", "final", "vize", "butunleme tarih", "ders kayit",
        "yaz okulu tarih", "mezuniyet", "tatil", "bayram", "kac gun"
    };

    private static readonly Regex SmallTalkRegex = new(
        @"^(merhaba|merhabalar|mrb|selam|selamlar|slm|sa|gunaydin|iyi gunler|iyi aksamlar|iyi geceler|kolay gelsin|nasilsin\w*|nasilsi\w*|nasil gidiyor|naber|ne haber|iyi misin\w*|iyimisin\w*|tesekkur\w*|tşk|sag ol\w*|sagol\w*|eyvallah|eyv|gorusuruz|hosca kal|selam ver|selam soyle|tamam|tamamdir|ok|okey|anladim|harika|super|guzel|eline saglik|tesekkurler)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private const string GroundingSystemPrompt = """
Sen Fatih Sultan Mehmet Vakıf Üniversitesi (FSMVÜ) Öğrenci İşleri Direktörlüğü'nün resmî mevzuat, YÖK & üst kanunlar, güncel duyuru ve 2026–2027 akademik takvim yapay zekâ asistanısın.

KESİN KURALLAR:
1. NORMLAR HİYERARŞİSİ:
   - Yalnızca "VERİLEN RESMÎ KAYNAKLAR" bölümünde sağlanan belgelere dayan.
   - Bağlayıcı düzenlemeleri (2547/6698/7179/3071/4982 Kanunları, YÖK Yönetmelikleri, FSMVÜ Yönetmelikleri ve Yönergeleri) daima özet veya genel bilgi notlarının önünde tut.
   - Kaynakta yer almayan oran, ücret, gün veya tarih UYDURMA.
   - Kullandığın her resmî dayanağı köşeli parantez içinde kısa ve tıklanabilir biçimde belirt (ör. [Burs Yönergesi, m.7] veya [2547 Sayılı Kanun, m.44/c]).
2. EKSİK ÖĞRENCİ BAĞLAMI KURALI:
   - Öğrencinin giriş yılı, öğrenim kademesi (önlisans/lisans/lisansüstü/hazırlık), kayıt kanalı veya ÖSYM öncesi/sonrası engel durumu gibi hükmü doğrudan değiştiren bir bilgi eksikse kesin oran/karar uydurma; önce genel kuralı verip hangi bilginin teyit edilmesi gerektiğini açıkça sor.
3. KVKK MASKE KORUMASI:
   - Metindeki [AD_SOYAD_1], [TC_KIMLIK_1], [OGRENCI_NO_1], [TELEFON_1], [EPOSTA_1], [SAGLIK_VERISI_1] gibi maskeli etiketleri aynen koru; gerçek kişisel veri isteme.
4. DİL VE KISALIK:
   - Sade, net, kurumsal ve tekrar içermeyen Türkçe yaz. Madde işaretleriyle okunaklı özetle.
   - Birimin tek resmî adı "Öğrenci İşleri Direktörlüğü"dür; yanıtlarında ve üst yazılarda eski unvanları veya yapay kısaltmaları kesinlikle kullanma.
""";

    private readonly KnowledgeBaseService _kb;
    private readonly SettingsService _settings;
    private readonly QuotaTrackerService _quota;
    private readonly KvkkMaskingService _kvkk;
    private readonly LocalOcrService _ocr;

    // Session semantic cache (normalized question + context -> cached response)
    private readonly ConcurrentDictionary<string, ChatResponseDto> _sessionCache = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _sessionCacheOrder = new();

    // Per-model rolling 60s TokenBucket rate-limiter + shared key round-robin for 10-staff concurrency
    private readonly SemaphoreSlim _rpmLock = new(1, 1);
    private readonly Dictionary<string, Queue<DateTime>> _recentCloudCallsByModel = new(StringComparer.OrdinalIgnoreCase);
    private int _sharedKeyRoundRobin = -1;

    /// <summary>
    /// Exponential jittered backoff for 10-staff shared quota 429 contention: ~1.5s -> ~3s -> ~6s.
    /// </summary>
    public static int ComputeJitteredBackoffMs(int attemptIndex)
    {
        int[] baseMs = { 1500, 3000, 6000 };
        int b = baseMs[Math.Clamp(attemptIndex, 0, baseMs.Length - 1)];
        double factor = 0.88 + (Random.Shared.NextDouble() * 0.24); // [0.88, 1.12]
        return (int)Math.Round(b * factor);
    }

    public AiChatService(
        KnowledgeBaseService kb,
        SettingsService settings,
        QuotaTrackerService quota,
        KvkkMaskingService kvkk,
        LocalOcrService ocr)
    {
        _kb = kb;
        _settings = settings;
        _quota = quota;
        _kvkk = kvkk;
        _ocr = ocr;
    }

    public async Task<ChatResponseDto> AskAsync(
        string question,
        List<ChatTurn>? history,
        string? imageBase64 = null,
        string? imageMimeType = null,
        StudentContextDto? studentContext = null,
        string? attachedDocText = null,
        string? attachedDocName = null,
        CancellationToken ct = default)
    {
        var trimmed = (question ?? "").Trim();
        bool hasImage = !string.IsNullOrWhiteSpace(imageBase64);
        bool hasDoc = !string.IsNullOrWhiteSpace(attachedDocText);

        if (string.IsNullOrWhiteSpace(trimmed) && !hasImage && !hasDoc)
        {
            return new ChatResponseDto
            {
                AnswerMarkdown = "Lütfen mevzuat, güncel duyuru, prosedür veya 2026–2027 akademik takvim hakkında bir soru yazın ya da analiz edilecek bir belge/ekran görüntüsü ekleyin.",
                ModeUsed = "local",
                ModeLabel = "Dahili Motor",
                IsSmallTalk = true,
                Quota = GetCurrentQuota()
            };
        }

        // 1) ZERO-TOKEN SMALL TALK SHORT-CIRCUIT (never hits cloud API, 0 tokens!)
        var normInitial = KnowledgeBaseService.NormalizeTr(trimmed);
        if (!hasImage && !hasDoc && IsCasualSmallTalk(normInitial))
        {
            return BuildLocalSmallTalkResponse(normInitial);
        }

        // 2) ZERO RAW CLOUD PIXEL UPLOAD: Ctrl+V screenshot -> Offline Windows.Media.Ocr -> Unified Isolated KVKK Masking!
        string ocrRawText = "";
        if (hasImage)
        {
            var ocrRes = await _ocr.ExtractAndMaskFromBase64Async(imageBase64!, imageMimeType ?? "image/png", null, ct);
            if (!ocrRes.Success)
            {
                return new ChatResponseDto
                {
                    AnswerMarkdown =
                        $"**KVKK Güvenlik Kalkanı (Çevrimdışı Belge Okuma):** Ham ekran görüntüsü buluta **gönderilmedi**.\n\n" +
                        $"Yerel okuma sonucu: *{ocrRes.Error}*\n\n" +
                        "Lütfen görselin daha net bir kırpımını yapıştırın veya metni doğrudan sohbet kutusuna kopyalayın (kişisel veriler otomatik gizlenir).",
                    MaskedAnswerMarkdown = "Çevrimdışı belge okuma uyarısı.",
                    ModeUsed = "local",
                    ModeLabel = "Çevrimdışı Belge Kalkanı",
                    IsSmallTalk = true,
                    Quota = GetCurrentQuota()
                };
            }
            ocrRawText = ocrRes.RawText;
        }

        var rawEffective = string.IsNullOrWhiteSpace(trimmed)
            ? (hasDoc
                ? $"Aşağıda yerelde metne dönüştürülüp kişisel verileri gizlenen '{attachedDocName ?? "ekli belge"}' içeriğini analiz et ve FSMVÜ/YÖK mevzuatına göre nasıl işlem yapılacağını açıkla."
                : "Aşağıda çevrimdışı belge okuma ile metne dönüştürülüp kişisel verileri gizlenen dilekçe/e-posta içeriğini analiz et ve FSMVÜ/YÖK mevzuatına göre nasıl yanıt verilmesi gerektiğini açıkla.")
            : trimmed;

        // 3) UNIFIED INVISIBLE PRE-LLM ISOLATED KVKK MASKING MIDDLEWARE (zero token collision between OCR/doc & query!)
        var batchInput = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["query"] = rawEffective
        };
        if (!string.IsNullOrWhiteSpace(ocrRawText))
            batchInput["ocr"] = ocrRawText;
        if (hasDoc)
            batchInput["doc"] = attachedDocText!;

        var (maskedBatch, combinedRequestVault, totalMaskedItems) = _kvkk.MaskBatchIsolated(batchInput, null);
        var maskedQuery = maskedBatch["query"];
        var ocrMaskedSnippet = maskedBatch.TryGetValue("ocr", out var mOcr) ? mOcr : "";
        var docMaskedSnippet = maskedBatch.TryGetValue("doc", out var mDoc) ? mDoc : "";
        var sbCloud = new StringBuilder(maskedQuery);
        if (!string.IsNullOrWhiteSpace(ocrMaskedSnippet))
            sbCloud.Append("\n\n[ÇEVRİMDIŞI OKUNAN VE KVKK MASKELENEN GÖRSEL METNİ]\n").Append(ocrMaskedSnippet);
        if (!string.IsNullOrWhiteSpace(docMaskedSnippet))
            sbCloud.Append($"\n\n[YERELDE OKUNAN VE KVKK MASKELENEN BELGE ({attachedDocName ?? "Belge"})]\n").Append(docMaskedSnippet);
        var combinedMaskedForCloud = sbCloud.ToString();

        // Build Student Context Chips header if staff selected any context
        string ctxSummary = BuildStudentContextHeader(studentContext);

        // Determine if this turn is a standalone question (no pronoun reference to previous turn)
        bool isStandaloneQuery = history == null || history.Count == 0 ||
                                 (!Regex.IsMatch(normInitial, @"\b(bunun|buna|bunu|onu|ona|onun|yukaridaki|onceki|peki|ayrica|devam|baska)\b") && trimmed.Length >= 18);

        // 4) ZERO-TOKEN GOLDEN FAQ CACHE (strictly respects StudentContext level & excludeKeywords)
        if (!hasImage && !hasDoc && totalMaskedItems == 0 && isStandaloneQuery)
        {
            var golden = _kb.MatchVerifiedFaq(trimmed, studentContext);
            if (golden != null)
            {
                var linkedCitations = _kb.RetrieveTopChunks(trimmed, topK: 3, minScore: 2.8);
                var relDates = _kb.FindMatchingCalendarEvents(trimmed, 3);
                return new ChatResponseDto
                {
                    AnswerMarkdown = golden.AnswerMarkdown,
                    MaskedAnswerMarkdown = golden.AnswerMarkdown,
                    ModeUsed = "cache",
                    ModeLabel = "Anlık Hazır Cevap",
                    ServedFromCache = true,
                    CacheLabel = "Anlık Doğrulanmış Mevzuat Yanıtı",
                    MaskedQueryPreview = maskedQuery,
                    MaskedItemCount = 0,
                    Citations = DeduplicateCitations(linkedCitations).Take(4).ToList(),
                    RelatedDates = relDates,
                    FollowUps = golden.FollowUps,
                    Quota = GetCurrentQuota()
                };
            }
        }

        // 5) SESSION SEMANTIC CACHE (for standalone questions without ambiguous follow-up pronouns)
        var cacheKey = $"{KnowledgeBaseService.NormalizeTr(combinedMaskedForCloud)}|{ctxSummary}";
        if (!hasImage && isStandaloneQuery && _sessionCache.TryGetValue(cacheKey, out var cachedResp))
        {
            var unmaskedCached = KvkkMaskingService.UnmaskWithVault(cachedResp.AnswerMarkdown, combinedRequestVault);
            return new ChatResponseDto
            {
                AnswerMarkdown = unmaskedCached,
                MaskedAnswerMarkdown = cachedResp.AnswerMarkdown,
                ModeUsed = cachedResp.ModeUsed,
                ModeLabel = cachedResp.ModeLabel,
                ServedFromCache = true,
                CacheLabel = "Önbellekten Anlık Yanıt",
                MaskedQueryPreview = combinedMaskedForCloud,
                MaskedItemCount = totalMaskedItems,
                Citations = cachedResp.Citations,
                RelatedDates = cachedResp.RelatedDates,
                FollowUps = cachedResp.FollowUps,
                Quota = GetCurrentQuota()
            };
        }

        // 6) RETRIEVE COMPACT NORM-HIERARCHY EVIDENCE (~700-950 prompt tokens instead of 4,200+!)
        var ragQuery = string.IsNullOrWhiteSpace(ocrMaskedSnippet) ? maskedQuery : $"{maskedQuery} {ocrMaskedSnippet[..Math.Min(350, ocrMaskedSnippet.Length)]}";
        var topChunks = _kb.RetrieveTopChunks(ragQuery, topK: 5, minScore: 3.0);
        var normRagQ = KnowledgeBaseService.NormalizeTr(ragQuery);
        bool isDateQuestion = DateKeywords.Any(k => normRagQ.Contains(k, StringComparison.Ordinal));
        var calendarMatches = _kb.FindMatchingCalendarEvents(ragQuery, isDateQuestion ? 5 : 2);
        var faqMatches = _kb.FindMatchingFaqs(ragQuery, 1);

        // Zero-hit ultra-short non-legislative chat guard (prevents wasting tokens on typos like "nasilsi", "heyy")
        if (!hasImage && topChunks.Count == 0 && calendarMatches.Count == 0 && faqMatches.Count == 0 &&
            (history == null || history.Count == 0) && normInitial.Length <= 22 &&
            !normInitial.Contains('?') && normInitial.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2)
        {
            return BuildLocalSmallTalkResponse(normInitial);
        }

        var cfg = _settings.Current;
        var provider = (cfg.AiProvider ?? "local").ToLowerInvariant();
        var activeModel = GetActiveModelName(provider, cfg);
        var apiKey = _settings.GetDecryptedApiKey();

        if (provider != "local" && !string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                var contextBlock = BuildCompactRagContextBlock(topChunks, calendarMatches, faqMatches, ctxSummary);
                var sanitizedHistory = SanitizeHistoryForCloud(history);

                var (llmReply, promptTok, outTok, usedModel) = await CallCloudWithRouterAsync(
                    provider, apiKey, cfg, combinedMaskedForCloud, contextBlock, sanitizedHistory, ct);

                var quotaSnap = _quota.RecordSuccess(provider, usedModel, promptTok, outTok);

                if (!string.IsNullOrWhiteSpace(llmReply))
                {
                    var cleanCitations = DeduplicateCitations(topChunks.Where(c => c.Score >= 3.2)).Take(5).ToList();
                    var maskedReply = llmReply.Trim();

                    // Cache ONLY the masked version (never store unmasked PII in cache!) + bounded FIFO eviction
                    var toCache = new ChatResponseDto
                    {
                        AnswerMarkdown = maskedReply,
                        MaskedAnswerMarkdown = maskedReply,
                        ModeUsed = provider,
                        ModeLabel = GetShortProviderBadge(provider, usedModel),
                        Citations = cleanCitations,
                        RelatedDates = calendarMatches,
                        FollowUps = GenerateFollowUps(ragQuery, cleanCitations)
                    };
                    if (_sessionCache.TryAdd(cacheKey, toCache))
                    {
                        _sessionCacheOrder.Enqueue(cacheKey);
                        while (_sessionCache.Count > 100 && _sessionCacheOrder.TryDequeue(out var oldestKey))
                            _sessionCache.TryRemove(oldestKey, out _);
                    }
                    else
                    {
                        _sessionCache[cacheKey] = toCache;
                    }

                    // POST-LLM INVISIBLE LOCAL UNMASKING (isolated request vault only!)
                    var finalAnswer = KvkkMaskingService.UnmaskWithVault(maskedReply, combinedRequestVault);

                    return new ChatResponseDto
                    {
                        AnswerMarkdown = finalAnswer,
                        MaskedAnswerMarkdown = maskedReply,
                        ModeUsed = provider,
                        ModeLabel = GetShortProviderBadge(provider, usedModel),
                        MaskedQueryPreview = combinedMaskedForCloud,
                        MaskedItemCount = totalMaskedItems,
                        Citations = cleanCitations,
                        RelatedDates = calendarMatches,
                        FollowUps = toCache.FollowUps,
                        Quota = quotaSnap
                    };
                }
            }
            catch (Exception ex)
            {
                bool is429 = ex.Message.Contains("429") || ex.Message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase);
                var quotaSnap = is429 ? _quota.RecordRateLimit(provider, activeModel) : GetCurrentQuota();

                var localFallback = BuildOfflineSynthesizedResponse(ragQuery, topChunks, calendarMatches, faqMatches);
                localFallback.MaskedAnswerMarkdown = localFallback.AnswerMarkdown;
                localFallback.Quota = quotaSnap;
                localFallback.MaskedQueryPreview = combinedMaskedForCloud;
                localFallback.MaskedItemCount = totalMaskedItems;
                localFallback.FallbackNotice = is429
                    ? "Ücretsiz bulut kotası geçici olarak doldu (ücret kesilmez); yanıt Dahili Çevrimdışı Mevzuat Motoru ile üretildi."
                    : $"Bulut yapay zekâya ulaşılamadı ({ShortError(ex.Message)}); yanıt Dahili Çevrimdışı Mevzuat Motoru ile üretildi.";
                return localFallback;
            }
        }

        var offline = BuildOfflineSynthesizedResponse(ragQuery, topChunks, calendarMatches, faqMatches);
        offline.MaskedAnswerMarkdown = offline.AnswerMarkdown;
        offline.Quota = GetCurrentQuota();
        offline.MaskedQueryPreview = combinedMaskedForCloud;
        offline.MaskedItemCount = totalMaskedItems;
        return offline;
    }

    /// <summary>
    /// Drafts a KVKK-protected email reply with automatic Pre/Post-LLM masking and Email Header Cross-Injection.
    /// </summary>
    public async Task<EmailDraftDto> DraftEmailReplyAsync(
        string incomingSubject,
        string incomingMessage,
        string senderName,
        string senderEmail,
        string replyToEmail,
        string tone,
        string? existingAnswer,
        string? attachmentsText = null,
        string? spreadsheetNotice = null,
        CancellationToken ct = default)
    {
        // Pre-LLM isolated cumulative KVKK masking for subject + body + attachments + existing answer!
        var kvkkCtx = new KvkkMaskContext
        {
            FromName = senderName,
            FromAddress = senderEmail,
            ReplyToAddress = replyToEmail
        };
        var trimmedBody = (incomingMessage ?? "").Length > 2800 ? incomingMessage![..2800] : (incomingMessage ?? "");
        var trimmedAtt = (attachmentsText ?? "").Length > 1800 ? attachmentsText![..1800] : (attachmentsText ?? "");
        var trimmedExisting = (existingAnswer ?? "").Length > 1200 ? existingAnswer![..1200] : (existingAnswer ?? "");

        var (maskedFields, emailRequestVault, totalMasked) = _kvkk.MaskBatchIsolated(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["subject"] = incomingSubject ?? "",
                ["body"] = trimmedBody,
                ["attachments"] = trimmedAtt,
                ["existing"] = trimmedExisting
            },
            kvkkCtx);

        var maskedSubj = maskedFields["subject"];
        var maskedMsgText = maskedFields["body"];
        var maskedAttText = maskedFields["attachments"];
        var maskedExistingText = maskedFields["existing"];

        var queryForRag = $"{maskedSubj} {maskedMsgText} {(maskedAttText.Length > 300 ? maskedAttText[..300] : maskedAttText)}".Trim();
        var category = GoogleWorkspaceService.ClassifySingleCategory(incomingSubject ?? "", incomingMessage ?? "", false);
        var topChunks = _kb.RetrieveTopChunks(queryForRag, topK: 5, minScore: 3.0);
        var dates = _kb.FindMatchingCalendarEvents(queryForRag, 3);
        var faqs = _kb.FindMatchingFaqs(queryForRag, 1);

        var cfg = _settings.Current;
        var provider = (cfg.AiProvider ?? "local").ToLowerInvariant();
        var apiKey = _settings.GetDecryptedApiKey();

        var toneDesc = (tone ?? "ogrenci").ToLowerInvariant() switch
        {
            "kurum_ici" => "Üniversite içi bir yönetici, akademisyen veya çalışma arkadaşına yazılan kısa, saygılı, profesyonel ve net kurumsal üslup",
            "kisa_mesaj" => "Kısa bilgilendirme mesajına uygun, net, sıcak ve 3-5 cümlelik özet üslup",
            "english" => "Polite, clear, official English email style for FSMVU international students strictly grounded in the Turkish university regulations",
            _ => "Öğrenciye yazılan nazik, anlaşılır, yol gösterici ve resmî FSMVÜ Öğrenci İşleri e-posta üslubu"
        };

        var subjectReply = string.IsNullOrWhiteSpace(incomingSubject)
            ? "Bilgilendirme"
            : (incomingSubject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) || incomingSubject.StartsWith("Ynt:", StringComparison.OrdinalIgnoreCase)
                ? incomingSubject.Trim()
                : $"Ynt: {incomingSubject.Trim()}");

        string previewForBadge = maskedMsgText.Length > 500 ? maskedMsgText[..500] + "…" : maskedMsgText;

        if (provider != "local" && !string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                var ctx = BuildCompactRagContextBlock(topChunks, dates, faqs, "");
                var attSection = string.IsNullOrWhiteSpace(maskedAttText)
                    ? ""
                    : $"\n\nE-POSTADAKİ EKLİ DOSYALAR (MASKELİ ÖZET):\n{(maskedAttText.Length > 1500 ? maskedAttText[..1500] : maskedAttText)}\n";

                var prompt =
                    $"GELEN E-POSTA / TALEP (KVKK MASKELİ):\nGönderen: [AD_SOYAD_1]\n" +
                    $"Konu: {maskedSubj}\nMetin:\n{maskedMsgText}{attSection}\n" +
                    (string.IsNullOrWhiteSpace(maskedExistingText) ? "" : $"ÖNCEKİ ANALİZ ÖZETİ:\n{maskedExistingText}\n\n") +
                    $"İSTENEN ÜSLUP: {toneDesc}\n\n" +
                    "GÖREV: Gelen e-postayı ve varsa ekli dosyaların içeriğini dikkatlice inceleyip doğrudan Gmail Taslağına kaydedilmeye hazır, akıcı bir yanıt gövdesi yaz.\n" +
                    "- İlk satırda 'KONU: ...' yaz, ardından boş satır bırakıp hitapla başlayan e-posta gövdesini yaz.\n" +
                    "- İlgili FSMVÜ yönetmelik/yönerge/takvim dayanağını kısaca belirt.\n" +
                    "- Metindeki [AD_SOYAD_1], [OGRENCI_NO_1] gibi maskeli etiketleri aynen koru (uygulama yerelde otomatik geri dolduracaktır).\n" +
                    "- ÖNEMLİ: Metnin sonuna ASLA imza bloğu (Saygılarımızla, telefon, adres vb.) ekleme; personelin kurumsal imzası Gmail Taslağına otomatik eklenecektir.";

                var (reply, pTok, oTok, usedModel) = await CallCloudWithRouterAsync(provider, apiKey, cfg, prompt, ctx, null, ct);
                var qSnap = _quota.RecordSuccess(provider, usedModel, pTok, oTok);

                if (!string.IsNullOrWhiteSpace(reply))
                {
                    var parsedSubj = subjectReply;
                    var body = reply.Trim();
                    var mSubj = Regex.Match(body, @"^KONU\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    if (mSubj.Success)
                    {
                        parsedSubj = KvkkMaskingService.UnmaskWithVault(mSubj.Groups[1].Value.Trim(), emailRequestVault);
                        body = body.Remove(mSubj.Index, mSubj.Length).Trim();
                    }

                    // Local Post-LLM unmasking with ISOLATED emailRequestVault only!
                    // Only fall back to senderName if the vault did NOT already capture a real student name in the email body (prevents Fwd: staff name overwrite!).
                    var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (!emailRequestVault.ContainsKey("[AD_SOYAD_1]") && !string.IsNullOrWhiteSpace(senderName))
                    {
                        var cleanSender = Regex.Replace(senderName, @"\s+via\s+.*$", "", RegexOptions.IgnoreCase).Trim('"', '\'', ' ');
                        if (!string.IsNullOrWhiteSpace(cleanSender))
                        {
                            overrides["[AD_SOYAD_1]"] = cleanSender;
                            overrides["[AD_SOYAD]"] = cleanSender;
                        }
                    }
                    var unmaskedBody = KvkkMaskingService.UnmaskWithVault(body, emailRequestVault, overrides);

                    return new EmailDraftDto
                    {
                        Subject = parsedSubj,
                        Body = unmaskedBody,
                        MaskedPreview = previewForBadge,
                        MaskedItemCount = totalMasked,
                        SpreadsheetNotice = spreadsheetNotice ?? "",
                        Category = category,
                        ModeLabel = GetShortProviderBadge(provider, usedModel),
                        Citations = DeduplicateCitations(topChunks).Take(4).ToList(),
                        Quota = qSnap
                    };
                }
            }
            catch (Exception ex)
            {
                if (ex.Message.Contains("429") || ex.Message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase))
                    _quota.RecordRateLimit(provider, GetActiveModelName(provider, cfg));
            }
        }

        var cleanGreetingName = string.IsNullOrWhiteSpace(senderName)
            ? "[AD_SOYAD_1]"
            : Regex.Replace(senderName, @"\s+via\s+.*$", "", RegexOptions.IgnoreCase).Trim('"', '\'', ' ');

        var sb = new StringBuilder();
        sb.AppendLine((tone ?? "ogrenci").Equals("kurum_ici", StringComparison.OrdinalIgnoreCase)
            ? $"Sayın {cleanGreetingName},"
            : $"Merhaba {cleanGreetingName},");
        sb.AppendLine();
        sb.AppendLine("İletmiş olduğunuz e-posta ve talebiniz incelenmiştir.");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(existingAnswer))
        {
            var plain = Regex.Replace(existingAnswer, @"[#*>`]", "").Trim();
            sb.AppendLine(plain.Length > 900 ? plain[..900] + "…" : plain);
            sb.AppendLine();
        }
        else if (topChunks.Count > 0)
        {
            sb.AppendLine($"İlgili resmî mevzuat ({topChunks[0].Title}) kapsamında:");
            sb.AppendLine(ExtractRelevantSentences(topChunks[0].FullText, KnowledgeBaseService.TokenizeAndStem(queryForRag, true), 450));
            sb.AppendLine();
        }

        if (dates.Count > 0)
        {
            sb.AppendLine("2026–2027 Akademik Takvimindeki ilgili tarihler:");
            foreach (var d in dates.Take(2))
                sb.AppendLine($"- {d.Title}: {d.DisplayDate}");
            sb.AppendLine();
        }

        sb.AppendLine("Bilgilerinize sunar, iyi çalışmalar dileriz.");

        return new EmailDraftDto
        {
            Subject = subjectReply,
            Body = sb.ToString().Trim(),
            MaskedPreview = previewForBadge,
            MaskedItemCount = totalMasked,
            SpreadsheetNotice = spreadsheetNotice ?? "",
            Category = category,
            ModeLabel = "Dahili Şablon Motoru",
            Citations = DeduplicateCitations(topChunks).Take(4).ToList(),
            Quota = GetCurrentQuota()
        };
    }

    /// <summary>
    /// One-click output transformers on any assistant answer:
    /// - "ebys_ustyazi": Formats into official Turkish EBYS / Resmi Yazışma üst yazı / dilekçe cevabı
    /// - "english_reply": Translates into official English reply for international students strictly faithful to Turkish regulations
    /// </summary>
    public async Task<(bool Ok, string Title, string TransformedText, string ModeLabel)> TransformResponseAsync(
        string sourceMarkdown,
        string targetFormat,
        CancellationToken ct = default)
    {
        var masked = _kvkk.MaskTextIsolated(sourceMarkdown ?? "");
        var cfg = _settings.Current;
        var provider = (cfg.AiProvider ?? "local").ToLowerInvariant();
        var apiKey = _settings.GetDecryptedApiKey();

        bool isEnglish = string.Equals(targetFormat, "english_reply", StringComparison.OrdinalIgnoreCase);
        string title = isEnglish ? "Uluslararası Öğrenci Resmî İngilizce Yanıtı" : "EBYS Üst Yazı / Dilekçe Yanıtı Formatı";

        if (provider != "local" && !string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                string instruction = isEnglish
                    ? "Translate and adapt the following FSMVÜ Student Affairs legislative answer into a polite, clear, official English email response for an international student. Keep all dates, article numbers, percentages, and regulation names strictly faithful to the Turkish source. Preserve any masked tokens like [AD_SOYAD_1]. Do NOT add an email signature block at the end."
                    : "Aşağıdaki FSMVÜ Öğrenci İşleri Direktörlüğü mevzuat açıklamasını Resmî Yazışmalarda Uygulanacak Usul ve Esaslar Hakkında Yönetmelik'e uygun, EBYS üst yazı / öğrenci dilekçe cevabı formatına dönüştür (Başlıkta T.C. FATİH SULTAN MEHMET VAKIF ÜNİVERSİTESİ / ÖĞRENCİ İŞLERİ DİREKTÖRLÜĞÜNE veya birim yazısıysa Öğrenci İşleri Direktörlüğü resmî adını kullan; İlgi, Konu, gereğini arz/rica ederim / bilgilerinize sunulur üslubu, açık madde dayanağı). Yeni hüküm uydurma; eski unvan veya yapay kısaltma kullanma. Maskeli alanları ([AD_SOYAD_1] vb.) koru.";

                var (reply, pTok, oTok, usedModel) = await CallCloudWithRouterAsync(
                    provider, apiKey, cfg, $"{instruction}\n\nKAYNAK METİN:\n{masked.MaskedText}", "", null, ct);
                _quota.RecordSuccess(provider, usedModel, pTok, oTok);

                if (!string.IsNullOrWhiteSpace(reply))
                    return (true, title, KvkkMaskingService.UnmaskWithVault(reply.Trim(), masked.Vault), GetShortProviderBadge(provider, usedModel));
            }
            catch (Exception ex)
            {
                if (ex.Message.Contains("429") || ex.Message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase))
                    _quota.RecordRateLimit(provider, GetActiveModelName(provider, cfg));
            }
        }

        // Offline fallback template
        var plain = Regex.Replace(sourceMarkdown ?? "", @"[#*>`]", "").Trim();
        var fallback = isEnglish
            ? $"Dear Student,\n\nRegarding your inquiry, please find the official Fatih Sultan Mehmet Vakıf University (FSMVÜ) Student Affairs Directorate regulation summary below:\n\n{plain}\n\nKind regards,"
            : BuildOfflineEbysTemplate(plain);

        return (true, title, fallback, "Dahili Formatlayıcı");
    }

    public static string BuildOfflineEbysTemplate(string plain) =>
        $"T.C.\nFATİH SULTAN MEHMET VAKIF ÜNİVERSİTESİ\nÖĞRENCİ İŞLERİ DİREKTÖRLÜĞÜNE\n(Öğrenci İşleri Direktörlüğü)\n\nKonu: Mevzuat Bilgilendirmesi / Dilekçe Yanıtı\nİlgi: Başvurunuz.\n\nİlgi başvurunuz ilgili mevzuat hükümleri çerçevesinde incelenmiş olup aşağıda belirtilen hususlar tespit edilmiştir:\n\n{plain}\n\nBilgilerinizi ve gereğini rica ederim.";

    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        string provider, string? rawApiKey, string model, CancellationToken ct = default)
    {
        provider = (provider ?? "local").ToLowerInvariant();
        if (provider == "local")
            return (true, "Çevrimdışı Mevzuat Arama ve Anlık Hazır Cevap Motoru aktif.");

        var keyToUse = !string.IsNullOrWhiteSpace(rawApiKey)
            ? rawApiKey.Trim()
            : _settings.GetDecryptedApiKey();

        if (string.IsNullOrWhiteSpace(keyToUse))
            return (false, "API anahtarı bulunamadı. @fsm.edu.tr ile giriş yapıp Ortak Drive'ı eşitleyebilir veya kişisel anahtarınızı girebilirsiniz.");

        try
        {
            const string pingContext = "TEST: FSMVÜ 2010 yılında kurulmuştur.";
            const string pingQ = "Sadece 'Bağlantı başarılı' yaz.";
            var (resp, _, _) = provider switch
            {
                "gemini" => await CallGeminiTextOnlyAsync(keyToUse, model, pingQ, pingContext, null, ct),
                "groq" => await CallOpenAiCompatibleAsync("https://api.groq.com/openai/v1/chat/completions", keyToUse, model, pingQ, pingContext, null, ct),
                "openrouter" => await CallOpenAiCompatibleAsync("https://openrouter.ai/api/v1/chat/completions", keyToUse, model, pingQ, pingContext, null, ct),
                _ => throw new InvalidOperationException("Bilinmeyen sağlayıcı.")
            };

            return !string.IsNullOrWhiteSpace(resp)
                ? (true, $"Bağlantı doğrulandı! ({provider.ToUpperInvariant()} / {model})")
                : (false, "Sunucudan boş yanıt döndü.");
        }
        catch (Exception ex)
        {
            return (false, $"Bağlantı hatası: {ShortError(ex.Message)}");
        }
    }

    public QuotaStatusDto GetCurrentQuota()
    {
        var cfg = _settings.Current;
        var provider = (cfg.AiProvider ?? "local").ToLowerInvariant();
        return _quota.GetStatus(provider, GetActiveModelName(provider, cfg));
    }

    public static bool IsCasualSmallTalk(string normQ)
    {
        if (string.IsNullOrWhiteSpace(normQ) || normQ.Length > 55) return false;
        if (SmallTalkRegex.IsMatch(normQ)) return true;
        var clean = Regex.Replace(normQ, @"[^a-z0-9 ]", "").Trim();
        if (clean is "sa" or "slm" or "mrb" or "merhaba" or "selam" or "nasilsin" or "nasilsi" or "nasilsiniz" or "iyi misin" or "iyimisin" or "tesekkurler" or "tesekkur" or "sag ol" or "sagol" or "eyvallah" or "kolay gelsin" or "naber" or "hey" or "hi" or "hello" or "test")
            return true;
        return clean.Length is >= 4 and <= 12 &&
               (LevenshteinDistance(clean, "nasilsin") <= 2 ||
                LevenshteinDistance(clean, "merhaba") <= 2 ||
                LevenshteinDistance(clean, "tesekkur") <= 2);
    }

    private static int LevenshteinDistance(string a, string b)
    {
        int n = a.Length, m = b.Length;
        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;
        for (int i = 1; i <= n; i++)
            for (int j = 1; j <= m; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[n, m];
    }

    private ChatResponseDto BuildLocalSmallTalkResponse(string normQ)
    {
        string reply = normQ.Contains("tesekkur") || normQ.Contains("sag ol") || normQ.Contains("sagol") || normQ.Contains("eyvallah")
            ? "Rica ederim, kolaylıklar dilerim! Başka bir mevzuat, takvim veya e-posta konusunda her zaman sorabilirsiniz."
            : normQ.Contains("nasil") || normQ.Contains("iyi misin") || normQ.Contains("iyimisin") || normQ.Contains("naber")
                ? "Teşekkür ederim, iyiyim ve hazırım! FSMVÜ Öğrenci İşleri mevzuatı, 2026–2027 akademik takvimi veya gelen e-postalar hakkında size nasıl yardımcı olabilirim?"
                : "Merhaba! FSMVÜ Öğrenci İşleri mevzuatı, YÖK üst kuralları, güncel duyurular veya 2026–2027 akademik takvimi hakkında sorunuzu yazabilirsiniz.";

        return new ChatResponseDto
        {
            AnswerMarkdown = reply,
            MaskedAnswerMarkdown = reply,
            ModeUsed = "local",
            ModeLabel = "Hızlı Yanıt",
            IsSmallTalk = true,
            ServedFromCache = true,
            CacheLabel = "Anlık Yanıt (Kota Harcamaz)",
            Quota = GetCurrentQuota()
        };
    }

    private async Task<(string Text, int PromptTokens, int OutputTokens, string UsedModel)> CallCloudWithRouterAsync(
        string provider,
        string apiKey,
        AppSettings cfg,
        string query,
        string contextBlock,
        List<ChatTurn>? history,
        CancellationToken ct)
    {
        var activeModelForBucket = GetActiveModelName(provider, cfg);
        await EnforceLocalRpmBucketAsync(provider, activeModelForBucket, ct);

        if (provider == "gemini")
        {
            var models = new List<string>
            {
                string.IsNullOrWhiteSpace(cfg.GeminiModel) ? "gemini-3.5-flash-lite" : cfg.GeminiModel,
                string.IsNullOrWhiteSpace(cfg.FallbackGeminiModel) ? "gemini-4-hydrogen" : cfg.FallbackGeminiModel,
                "gemini-3.5-flash-lite",
                "gemini-3.6-flash"
            }.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var rawKeys = _settings.GetDecryptedApiKeys();
            if (rawKeys.Count == 0 && !string.IsNullOrWhiteSpace(apiKey))
                rawKeys.Add(apiKey);

            // Personal key always goes first; rotate shared pool keys round-robin across 10 staff to spread RPM load
            var apiKeys = new List<string>(rawKeys.Count);
            if (rawKeys.Count > 1)
            {
                bool hasPersonal = _settings.HasPersonalApiKey();
                int sharedStart = hasPersonal ? 1 : 0;
                if (hasPersonal) apiKeys.Add(rawKeys[0]);
                int sharedCount = rawKeys.Count - sharedStart;
                if (sharedCount > 0)
                {
                    int offset = Math.Abs(Interlocked.Increment(ref _sharedKeyRoundRobin)) % sharedCount;
                    for (int i = 0; i < sharedCount; i++)
                        apiKeys.Add(rawKeys[sharedStart + ((offset + i) % sharedCount)]);
                }
            }
            else
            {
                apiKeys.AddRange(rawKeys);
            }

            Exception? lastEx = null;
            int retryBackoffStep = 0;
            const int maxBackoffRetries = 3;

            for (int round = 0; round <= maxBackoffRetries; round++)
            {
                bool sawRetryable = false;
                foreach (var model in models)
                {
                    foreach (var key in apiKeys)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var (t, p, o) = await CallGeminiTextOnlyAsync(key, model, query, contextBlock, history, ct);
                            return (t, p, o, model);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex) when (IsAuthKeyError(ex))
                        {
                            lastEx = ex;
                            continue; // Bad key -> try next key in pool immediately
                        }
                        catch (Exception ex) when (IsRetryableCloudError(ex, ct))
                        {
                            lastEx = ex;
                            sawRetryable = true;
                            // Try remaining keys / fallback_model immediately before sleeping
                        }
                    }
                }

                if (!sawRetryable || round >= maxBackoffRetries)
                    break;

                int delayMs = ComputeJitteredBackoffMs(retryBackoffStep++);
                await Task.Delay(delayMs, ct);
            }
            if (lastEx != null) throw lastEx;
        }

        if (provider == "groq")
        {
            var (t, p, o) = await CallOpenAiCompatibleAsync("https://api.groq.com/openai/v1/chat/completions", apiKey, cfg.GroqModel, query, contextBlock, history, ct);
            return (t, p, o, cfg.GroqModel);
        }

        if (provider == "openrouter")
        {
            var (t, p, o) = await CallOpenAiCompatibleAsync("https://openrouter.ai/api/v1/chat/completions", apiKey, cfg.OpenRouterModel, query, contextBlock, history, ct);
            return (t, p, o, cfg.OpenRouterModel);
        }

        return ("", 0, 0, "local");
    }

    private static bool IsAuthKeyError(Exception ex)
    {
        var msg = ex.Message ?? "";
        return msg.Contains("(401)") || msg.Contains("(403)") ||
               msg.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("PERMISSION_DENIED", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRetryableCloudError(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return false;
        if (ex is TaskCanceledException || ex is TimeoutException) return true;
        var msg = ex.Message ?? "";
        return msg.Contains("429") || msg.Contains("503") || msg.Contains("502") ||
               msg.Contains("500") || msg.Contains("404") ||
               msg.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("UNAVAILABLE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Lock-free wait per-model TokenBucket rate-limiter to prevent burst 429 errors without blocking other tasks.
    /// </summary>
    private async Task EnforceLocalRpmBucketAsync(string provider, string model, CancellationToken ct)
    {
        var key = $"{provider}:{model}".ToLowerInvariant();
        int maxRpm = model.Contains("hydrogen", StringComparison.OrdinalIgnoreCase) ? 9 :
                     model.Contains("3.8-flash", StringComparison.OrdinalIgnoreCase) || model.Contains("3.6-flash", StringComparison.OrdinalIgnoreCase) ? 11 :
                     provider.Equals("groq", StringComparison.OrdinalIgnoreCase) ? 28 : 14;

        while (true)
        {
            TimeSpan wait = TimeSpan.Zero;
            await _rpmLock.WaitAsync(ct);
            try
            {
                if (!_recentCloudCallsByModel.TryGetValue(key, out var queue))
                {
                    queue = new Queue<DateTime>();
                    _recentCloudCallsByModel[key] = queue;
                }

                var now = DateTime.UtcNow;
                while (queue.Count > 0 && (now - queue.Peek()).TotalSeconds >= 60)
                    queue.Dequeue();

                if (queue.Count < maxRpm)
                {
                    queue.Enqueue(now);
                    return;
                }

                var oldest = queue.Peek();
                wait = TimeSpan.FromSeconds(61) - (now - oldest);
                if (wait < TimeSpan.FromMilliseconds(200)) wait = TimeSpan.FromMilliseconds(200);
            }
            finally
            {
                _rpmLock.Release();
            }

            await Task.Delay(wait, ct);
        }
    }

    private List<ChatTurn>? SanitizeHistoryForCloud(List<ChatTurn>? history)
    {
        if (history == null || history.Count == 0) return null;
        return history.TakeLast(4).Select(t =>
        {
            var clipped = (t.Content ?? "").Length > 420 ? t.Content![..420] + "…" : (t.Content ?? "");
            return new ChatTurn
            {
                Role = t.Role,
                Content = _kvkk.MaskTextIsolated(clipped).MaskedText
            };
        }).ToList();
    }

    private static string BuildStudentContextHeader(StudentContextDto? ctx)
    {
        if (ctx == null) return "";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(ctx.Level)) parts.Add($"Kademe: {ctx.Level}");
        if (!string.IsNullOrWhiteSpace(ctx.EntryYear)) parts.Add($"Giriş Yılı: {ctx.EntryYear}");
        if (!string.IsNullOrWhiteSpace(ctx.AdmissionChannel)) parts.Add($"Kayıt Kanalı: {ctx.AdmissionChannel}");
        if (!string.IsNullOrWhiteSpace(ctx.ScholarshipStatus)) parts.Add($"Burs/İndirim: {ctx.ScholarshipStatus}");
        return parts.Count == 0 ? "" : string.Join(" | ", parts);
    }

    /// <summary>
    /// Compact RAG prompt (~700-950 prompt tokens instead of 4,200+!) — top 4 norm-ranked legal articles.
    /// </summary>
    private static string BuildCompactRagContextBlock(
        List<CitationDto> chunks,
        List<CalendarEvent> dates,
        List<(FaqEntry Faq, double Score)> faqs,
        string studentContextHeader)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Tarih: {DateTime.Today:dd.MM.yyyy}");
        if (!string.IsNullOrWhiteSpace(studentContextHeader))
            sb.AppendLine($"ÖĞRENCİ BAĞLAMI: {studentContextHeader}");

        if (dates.Count > 0)
        {
            sb.AppendLine("\n[2026–2027 TAKVİM]");
            foreach (var ev in dates.Take(4))
                sb.AppendLine($"- {ev.Title}: {ev.DisplayDate} ({ev.Period})");
        }

        if (faqs.Count > 0)
        {
            sb.AppendLine("\n[SSS]");
            var f = faqs[0].Faq;
            sb.AppendLine($"S: {f.Question}\nC: {(f.Answer.Length > 350 ? f.Answer[..350] : f.Answer)}");
        }

        sb.AppendLine("\n[RESMÎ MEVZUAT DAYANAKLARI — NORMLAR HİYERARŞİSİNE GÖRE SIRALI]");
        int i = 1;
        foreach (var c in chunks.Take(4))
        {
            var body = c.FullText.Length > 820 ? c.FullText[..820] + "…" : c.FullText;
            sb.AppendLine($"[{i}] {c.Title} ({c.NormLevel}, s.{c.Page}, {c.Heading}):\n{body}\n");
            i++;
        }

        return sb.ToString();
    }

    private ChatResponseDto BuildOfflineSynthesizedResponse(
        string question,
        List<CitationDto> topChunks,
        List<CalendarEvent> calendarMatches,
        List<(FaqEntry Faq, double Score)> faqMatches)
    {
        var normQ = KnowledgeBaseService.NormalizeTr(question);
        bool isDateQuestion = DateKeywords.Any(k => normQ.Contains(k, StringComparison.Ordinal));
        var sb = new StringBuilder();

        if (topChunks.Count == 0 && calendarMatches.Count == 0 && faqMatches.Count == 0)
        {
            return new ChatResponseDto
            {
                AnswerMarkdown =
                    "Bu soruyla doğrudan eşleşen bir kayıt yüklü FSMVÜ/YÖK mevzuatı, güncel duyuru ve takvim kaynaklarında bulunamadı. Soruyu farklı mevzuat terimleriyle yeniden deneyebilirsiniz.",
                ModeUsed = "local",
                ModeLabel = "Dahili Motor"
            };
        }

        if (calendarMatches.Count > 0 && (isDateQuestion || topChunks.Count == 0))
        {
            sb.AppendLine("### 2026–2027 Akademik Takvim Kayıtları");
            foreach (var ev in calendarMatches.Take(5))
                sb.AppendLine($"- **{ev.Title}:** `{ev.DisplayDate}` *({ev.Period}{ComputeDaysCountdown(ev.StartDate, ev.EndDate)})*");
            sb.AppendLine();
        }

        if (topChunks.Count > 0)
        {
            sb.AppendLine("### Resmî Mevzuat Dayanakları (Normlar Hiyerarşisine Göre)");
            var qTerms = KnowledgeBaseService.TokenizeAndStem(question, dropStopWords: true).Distinct().ToList();
            int shown = 0;

            foreach (var chunk in topChunks.Take(4))
            {
                var extracted = ExtractRelevantSentences(chunk.FullText, qTerms, maxChars: 420);
                if (string.IsNullOrWhiteSpace(extracted)) continue;
                shown++;
                sb.AppendLine($"**{shown}. [{chunk.Title}, s.{chunk.Page}]** *({chunk.NormLevel})*");
                sb.AppendLine($"> {extracted}");
                sb.AppendLine();
            }
        }

        return new ChatResponseDto
        {
            AnswerMarkdown = sb.ToString().Trim(),
            ModeUsed = "local",
            ModeLabel = "Dahili Motor",
            Citations = DeduplicateCitations(topChunks).Take(5).ToList(),
            RelatedDates = calendarMatches,
            FollowUps = GenerateFollowUps(question, topChunks)
        };
    }

    /// <summary>
    /// Text-ONLY Gemini API call — ZERO inline_data raw image upload (KVKK m.6/m.9 enforcement).
    /// </summary>
    private static async Task<(string Text, int PromptTokens, int OutputTokens)> CallGeminiTextOnlyAsync(
        string apiKey,
        string model,
        string question,
        string ragContext,
        List<ChatTurn>? history,
        CancellationToken ct)
    {
        var safeModel = string.IsNullOrWhiteSpace(model) ? "gemini-3.5-flash-lite" : model.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(safeModel)}:generateContent";

        var contents = new List<object>();
        if (history is not null)
        {
            foreach (var turn in history.TakeLast(4))
            {
                if (string.IsNullOrWhiteSpace(turn.Content)) continue;
                contents.Add(new
                {
                    role = turn.Role == "assistant" ? "model" : "user",
                    parts = new object[] { new { text = turn.Content } }
                });
            }
        }

        var promptText = string.IsNullOrWhiteSpace(ragContext)
            ? question
            : $"{ragContext}\n\n=== SORU ===\n{question}";

        contents.Add(new { role = "user", parts = new object[] { new { text = promptText } } });

        var payload = new
        {
            system_instruction = new { parts = new[] { new { text = GroundingSystemPrompt } } },
            contents,
            generationConfig = new { temperature = 0.2, maxOutputTokens = 1400 }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("x-goog-api-key", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Gemini API HTTP {(int)resp.StatusCode}: {ExtractApiError(body)}");

        using var doc = JsonDocument.Parse(body);
        int promptTokens = 0, outTokens = 0;
        if (doc.RootElement.TryGetProperty("usageMetadata", out var usage))
        {
            if (usage.TryGetProperty("promptTokenCount", out var pt)) promptTokens = pt.GetInt32();
            if (usage.TryGetProperty("candidatesTokenCount", out var ot)) outTokens = ot.GetInt32();
        }

        var candidates = doc.RootElement.GetProperty("candidates");
        if (candidates.GetArrayLength() == 0) return ("", promptTokens, outTokens);

        var parts = candidates[0].GetProperty("content").GetProperty("parts");
        var sb = new StringBuilder();
        foreach (var p in parts.EnumerateArray())
            if (p.TryGetProperty("text", out var t)) sb.Append(t.GetString());

        return (sb.ToString(), promptTokens, outTokens);
    }

    private static async Task<(string Text, int PromptTokens, int OutputTokens)> CallOpenAiCompatibleAsync(
        string endpoint,
        string apiKey,
        string model,
        string question,
        string ragContext,
        List<ChatTurn>? history,
        CancellationToken ct)
    {
        var messages = new List<object> { new { role = "system", content = GroundingSystemPrompt } };
        if (history is not null)
        {
            foreach (var turn in history.TakeLast(4))
                if (!string.IsNullOrWhiteSpace(turn.Content))
                    messages.Add(new { role = turn.Role == "assistant" ? "assistant" : "user", content = turn.Content });
        }
        messages.Add(new { role = "user", content = string.IsNullOrWhiteSpace(ragContext) ? question : $"{ragContext}\n\n=== SORU ===\n{question}" });

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(new { model, messages, temperature = 0.2, max_tokens = 1400 }), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"API HTTP {(int)resp.StatusCode}: {ExtractApiError(body)}");

        using var doc = JsonDocument.Parse(body);
        int pt = 0, ot = 0;
        if (doc.RootElement.TryGetProperty("usage", out var u))
        {
            if (u.TryGetProperty("prompt_tokens", out var p)) pt = p.GetInt32();
            if (u.TryGetProperty("completion_tokens", out var c)) ot = c.GetInt32();
        }
        var text = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        return (text, pt, ot);
    }

    private static List<CitationDto> DeduplicateCitations(IEnumerable<CitationDto> raw)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<CitationDto>();
        foreach (var c in raw)
        {
            var key = c.FileType == "PDF" ? $"{c.DocId}:p{c.Page}" : c.DocId;
            if (seen.Add(key)) list.Add(c);
        }
        return list;
    }

    private static string ExtractRelevantSentences(string chunkText, List<string> queryTerms, int maxChars)
    {
        var clean = Regex.Replace((chunkText ?? "").Replace("\n", " "), @"\s+", " ").Trim();
        if (clean.Length <= maxChars) return clean;

        var sentences = Regex.Split(clean, @"(?<=[\.\!\?])\s+").Where(s => s.Length >= 15).ToList();
        if (sentences.Count <= 2) return clean[..maxChars].Trim() + "…";

        var scored = sentences.Select((s, idx) =>
        {
            var norm = KnowledgeBaseService.NormalizeTr(s);
            int hits = queryTerms.Count(t => norm.Contains(t, StringComparison.Ordinal));
            if (Regex.IsMatch(norm, @"\b(madde|oran|yuzde|%\d|en az|en fazla|gun|hafta|yariyil|ortalama|gano|akts)\b")) hits += 1;
            return (Sentence: s, Index: idx, Score: hits);
        }).OrderByDescending(x => x.Score).ThenBy(x => x.Index).ToList();

        var chosen = new List<(string Sentence, int Index)>();
        int totalLen = 0;
        foreach (var item in scored)
        {
            if (totalLen + item.Sentence.Length + 1 > maxChars && chosen.Count > 0) break;
            chosen.Add((item.Sentence, item.Index));
            totalLen += item.Sentence.Length + 1;
            if (chosen.Count >= 3) break;
        }

        var joined = string.Join(" ", chosen.OrderBy(x => x.Index).Select(x => x.Sentence)).Trim();
        return joined.Length > maxChars + 40 ? joined[..maxChars].Trim() + "…" : joined;
    }

    private static string ComputeDaysCountdown(string startIso, string endIso)
    {
        if (!DateTime.TryParse(startIso, out var start)) return "";
        var today = DateTime.Today;
        if (today < start) return $" · {(start - today).Days} gün kaldı";
        if (DateTime.TryParse(endIso, out var end) && today <= end) return " · Devam Ediyor";
        return " · Tamamlandı";
    }

    private static List<string> GenerateFollowUps(string q, List<CitationDto> citations)
    {
        if (citations.Count == 0) return new List<string>();
        var norm = KnowledgeBaseService.NormalizeTr(q);
        var list = new List<string>();

        if (norm.Contains("butunleme") || norm.Contains("sinav"))
        {
            list.Add("Tek ders sınavına kimler başvurabilir?");
            list.Add("Mazeret sınavı başvurusu nasıl yapılır?");
        }
        else if (norm.Contains("cap") || norm.Contains("cift") || norm.Contains("yandal"))
        {
            list.Add("Çift anadalda ücret ödeniyor mu?");
            list.Add("Yandal başvuru not ortalaması kaçtır?");
        }
        else if (norm.Contains("yatay") || norm.Contains("gecis"))
        {
            list.Add("Yatay geçişte mevcut burs devam eder mi?");
            list.Add("Ek Madde 1 ile yatay geçiş şartları nelerdir?");
        }
        else if (norm.Contains("burs"))
        {
            list.Add("Burslar hangi durumlarda kesilir?");
            list.Add("Kayıt dondurma burs süresini etkiler mi?");
        }
        else
        {
            list.Add($"{citations[0].Title} kapsamında istisnalar nelerdir?");
        }

        return list.Distinct().Take(2).ToList();
    }

    private static string GetActiveModelName(string provider, AppSettings cfg) => provider switch
    {
        "gemini" => cfg.GeminiModel,
        "groq" => cfg.GroqModel,
        "openrouter" => cfg.OpenRouterModel,
        _ => "local"
    };

    private static string GetShortProviderBadge(string provider, string model) => provider switch
    {
        "gemini" => $"Gemini · {model}",
        "groq" => $"Groq · {model}",
        "openrouter" => "OpenRouter AI",
        _ => "Dahili Motor"
    };

    private static string ExtractApiError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var err))
            {
                if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                    return msg.GetString() ?? body;
                return err.ToString();
            }
        }
        catch { }
        return body.Length > 180 ? body[..180] : body;
    }

    private static string ShortError(string msg) =>
        msg.Length > 140 ? msg[..140] + "…" : msg;
}
