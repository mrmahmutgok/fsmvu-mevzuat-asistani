using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

public sealed class AiChatService
{
    private static readonly HttpClient Http = new()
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
        @"^(merhaba|selam|selamlar|gunaydin|iyi gunler|iyi aksamlar|kolay gelsin|nasilsin|iyi misin|tesekkur|sag ol|eyvallah|gorusuruz|hosca kal|selam ver|selam soyle)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase
    );

    private const string GroundingSystemPrompt = """
Sen Fatih Sultan Mehmet Vakıf Üniversitesi (FSMVÜ) Öğrenci İşleri Direktörlüğü'nün resmî mevzuat, YÖK & üst kanunlar, güncel duyuru, prosedür ve 2026–2027 akademik takvim yapay zekâ asistanısın.

KESİN KURALLAR:
1. GÜNLÜK SOHBET / SELAMLAŞMA: Kullanıcı sadece selamlaşıyorsa, hal hatır soruyorsa veya birine selam gönderiyorsa ("nasılsın", "iyi misin", "selam", "teşekkürler" vb.), kısa, doğal, samimi ve profesyonel Türkçe yanıt ver. Bu tür günlük mesajlarda ASLA parantez içinde belge adı, alakasız takvim tarihi veya mevzuat maddesi yazma.
2. NORMLAR HİYERARŞİSİ VE RESMÎ KAYNAKLAR:
   - Yalnızca aşağıda "VERİLEN RESMÎ KAYNAKLAR" bölümünde sağlanan FSMVÜ belgelerine, 2547/6698/7179/3071/4982/5510 sayılı Kanunlara, YÖK Çerçeve Yönetmeliklerine, canlı FSMVÜ/YÖK/Resmî Gazete duyurularına ve 2026–2027 Akademik Takvimine dayanarak cevap ver.
   - Önce FSMVÜ'nün özel Yönetmelik/Yönerge/Usul-Esas/Takvim/Duyuru hükmünü esas al; FSMVÜ belgesinde hüküm bulunmayan veya "2547 sayılı Kanun / YÖK kararları uygulanır" denilen konularda (örn. Ek Madde-1, azami süre, disiplin Madde 54, lisans tamamlamayanların ön lisans diploması, askerlik tecil, staj/GSS, KVKK veli paylaşımı, dilekçe 30 gün süresi) ilgili Kanun veya YÖK Üst Mevzuatını dayanak göstererek eksiksiz yanıtla.
   - Kaynakta yer almayan kural, oran, tarih veya ücret UYDURMA. Kaynakta yoksa bunu açıkça belirt.
   - Yalnızca gerçekten kullandığın resmî belge, kanun veya duyuru adını kısa ve temiz biçimde belirt (ör. [Ön Lisans ve Lisans Yönetmeliği, s.5] veya [2547 Sayılı Kanun, m.44]).
3. EKRAN GÖRÜNTÜSÜ / GELEN MESAJ ANALİZİ: Kullanıcı bir ekran görüntüsü, öğrenci mesajı veya e-posta paylaştıysa, önce gelen talebi kısaca özetle, ardından ilgili FSMVÜ ve YÖK mevzuatı doğrultusunda net çözümü ve yapılması gereken adımları sun.
4. KVKK KORUMASI: Metinde [AD_SOYAD], [AD_SOYAD_2], [TC_KIMLIK], [YABANCI_KIMLIK], [PASAPORT_NO], [OGRENCI_NO], [TELEFON], [EPOSTA], [IBAN], [KART_NO], [ADRES], [DOGUM_TARIHI], [SAGLIK_VERISI], [BELGE_NO], [SIFRE], [OZEL_VERI] veya XXXXX gibi maskeli alanlar varsa bunları aynen koru; gerçek kişisel veri isteme.
5. DİL: Sade, doğal, akıcı ve kurumsal Türkçe kullan. Gereksiz tekrar yapma.
""";

    private readonly KnowledgeBaseService _kb;
    private readonly SettingsService _settings;
    private readonly QuotaTrackerService _quota;

    public AiChatService(KnowledgeBaseService kb, SettingsService settings, QuotaTrackerService quota)
    {
        _kb = kb;
        _settings = settings;
        _quota = quota;
    }

    public async Task<ChatResponseDto> AskAsync(
        string question,
        List<ChatTurn>? history,
        string? imageBase64 = null,
        string? imageMimeType = null,
        CancellationToken ct = default)
    {
        var trimmed = (question ?? "").Trim();
        bool hasImage = !string.IsNullOrWhiteSpace(imageBase64);

        if (string.IsNullOrWhiteSpace(trimmed) && !hasImage)
        {
            return new ChatResponseDto
            {
                AnswerMarkdown = "Lütfen mevzuat, güncel duyuru, prosedür veya 2026–2027 akademik takvim hakkında bir soru yazın ya da bir ekran görüntüsü yapıştırın.",
                ModeUsed = "local",
                ModeLabel = "Dahili Mevzuat Motoru",
                IsSmallTalk = true,
                Quota = GetCurrentQuota()
            };
        }

        var effectiveQuery = string.IsNullOrWhiteSpace(trimmed)
            ? "Bu ekran görüntüsündeki e-posta veya mesajı incele, öğrencinin/kişinin talebini analiz et ve FSMVÜ mevzuatına göre nasıl yanıt verilmesi gerektiğini açıkla."
            : trimmed;

        var normQ = KnowledgeBaseService.NormalizeTr(effectiveQuery);
        bool isSmallTalk = !hasImage && IsCasualSmallTalk(normQ);

        // Retrieve relevant evidence only for real questions (skip for casual greetings!)
        List<CitationDto> topChunks = new();
        List<CalendarEvent> calendarMatches = new();
        List<(FaqEntry Faq, double Score)> faqMatches = new();

        if (!isSmallTalk)
        {
            topChunks = _kb.RetrieveTopChunks(effectiveQuery, topK: 8, minScore: 3.4);
            bool isDateQuestion = DateKeywords.Any(k => normQ.Contains(k, StringComparison.Ordinal));
            calendarMatches = _kb.FindMatchingCalendarEvents(effectiveQuery, isDateQuestion ? 6 : 3);
            faqMatches = _kb.FindMatchingFaqs(effectiveQuery, 2);
        }

        var cfg = _settings.Current;
        var provider = (cfg.AiProvider ?? "local").ToLowerInvariant();
        var activeModel = GetActiveModelName(provider, cfg);
        var apiKey = _settings.GetDecryptedApiKey();

        if (provider != "local" && (provider == "ollama" || !string.IsNullOrWhiteSpace(apiKey)))
        {
            try
            {
                var contextBlock = isSmallTalk
                    ? "(Bu bir günlük selamlaşma / sohbet mesajıdır. Doğal ve kısa yanıt ver, belge adı ekleme.)"
                    : BuildRagContextBlock(topChunks, calendarMatches, faqMatches);

                var (llmReply, promptTok, outTok) = provider switch
                {
                    "gemini" => await CallGeminiAsync(apiKey, cfg.GeminiModel, effectiveQuery, contextBlock, history, imageBase64, imageMimeType, ct),
                    "groq" => await CallOpenAiCompatibleAsync(
                        "https://api.groq.com/openai/v1/chat/completions", apiKey, cfg.GroqModel, effectiveQuery, contextBlock, history, ct),
                    "openrouter" => await CallOpenAiCompatibleAsync(
                        "https://openrouter.ai/api/v1/chat/completions", apiKey, cfg.OpenRouterModel, effectiveQuery, contextBlock, history, ct),
                    "ollama" => await CallOllamaAsync(cfg.OllamaUrl, cfg.OllamaModel, effectiveQuery, contextBlock, history, ct),
                    _ => ("", 0, 0)
                };

                var quotaSnap = _quota.RecordSuccess(provider, activeModel, promptTok, outTok);

                if (!string.IsNullOrWhiteSpace(llmReply))
                {
                    // Deduplicate citations by (DocId, Page for PDF / 0 for MD) so same doc never repeats!
                    var cleanCitations = isSmallTalk
                        ? new List<CitationDto>()
                        : DeduplicateCitations(topChunks.Where(c => c.Score >= 4.0)).Take(5).ToList();

                    return new ChatResponseDto
                    {
                        AnswerMarkdown = llmReply.Trim(),
                        ModeUsed = provider,
                        ModeLabel = GetShortProviderBadge(provider, cfg),
                        IsSmallTalk = isSmallTalk,
                        Citations = cleanCitations,
                        RelatedDates = isSmallTalk ? new List<CalendarEvent>() : calendarMatches,
                        FollowUps = isSmallTalk ? new List<string>() : GenerateFollowUps(effectiveQuery, cleanCitations),
                        SuggestNotebookLm = !isSmallTalk && !hasImage && cleanCitations.Count == 0 && calendarMatches.Count == 0,
                        Quota = quotaSnap
                    };
                }
            }
            catch (Exception ex)
            {
                bool is429 = ex.Message.Contains("429") || ex.Message.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase);
                var quotaSnap = is429 ? _quota.RecordRateLimit(provider, activeModel) : GetCurrentQuota();

                var localFallback = BuildOfflineSynthesizedResponse(effectiveQuery, isSmallTalk, hasImage, topChunks, calendarMatches, faqMatches);
                localFallback.Quota = quotaSnap;
                localFallback.FallbackNotice = is429
                    ? "Günlük/dakikalık ücretsiz bulut kotası geçici olarak doldu (ücret kesilmez); yanıt Dahili Çevrimdışı Mevzuat Motoru ile üretildi."
                    : $"Bulut yapay zekâya ulaşılamadı ({ShortError(ex.Message)}); yanıt Dahili Çevrimdışı Mevzuat Motoru ile üretildi.";
                return localFallback;
            }
        }

        var offline = BuildOfflineSynthesizedResponse(effectiveQuery, isSmallTalk, hasImage, topChunks, calendarMatches, faqMatches);
        offline.Quota = GetCurrentQuota();
        return offline;
    }

    public async Task<EmailDraftDto> DraftEmailReplyAsync(
        string incomingSubject,
        string incomingMessage,
        string senderName,
        string tone,
        string? existingAnswer,
        string? attachmentsText = null,
        CancellationToken ct = default)
    {
        var queryForRag = $"{incomingSubject} {incomingMessage} {(attachmentsText is not null && attachmentsText.Length > 400 ? attachmentsText[..400] : attachmentsText)}".Trim();
        var category = EmailService.ClassifyEmailCategory(incomingSubject, incomingMessage);
        var topChunks = _kb.RetrieveTopChunks(queryForRag, topK: 7, minScore: 3.0);
        var dates = _kb.FindMatchingCalendarEvents(queryForRag, 4);
        var faqs = _kb.FindMatchingFaqs(queryForRag, 2);

        var cfg = _settings.Current;
        var provider = (cfg.AiProvider ?? "local").ToLowerInvariant();
        var activeModel = GetActiveModelName(provider, cfg);
        var apiKey = _settings.GetDecryptedApiKey();

        var toneDesc = (tone ?? "ogrenci").ToLowerInvariant() switch
        {
            "kurum_ici" => "Üniversite içi bir yönetici, akademisyen veya çalışma arkadaşına yazılan kısa, saygılı, profesyonel ve net kurumsal üslup",
            "kisa_mesaj" => "Kısa bilgilendirme mesajına uygun, net, sıcak ve 3-5 cümlelik özet üslup",
            _ => "Öğrenciye yazılan nazik, anlaşılır, yol gösterici ve resmî FSMVÜ Öğrenci İşleri e-posta üslubu"
        };

        var subjectReply = string.IsNullOrWhiteSpace(incomingSubject)
            ? "Bilgilendirme"
            : (incomingSubject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) || incomingSubject.StartsWith("Ynt:", StringComparison.OrdinalIgnoreCase)
                ? incomingSubject.Trim()
                : $"Ynt: {incomingSubject.Trim()}");

        if (provider != "local" && (provider == "ollama" || !string.IsNullOrWhiteSpace(apiKey)))
        {
            try
            {
                var ctx = BuildRagContextBlock(topChunks, dates, faqs);
                var attSection = string.IsNullOrWhiteSpace(attachmentsText)
                    ? ""
                    : $"\n\nE-POSTADAKİ EKLİ DOSYALARIN İÇERİĞİ:\n{attachmentsText}\n";

                var prompt =
                    $"GELEN E-POSTA / TALEP:\nGönderen: {(string.IsNullOrWhiteSpace(senderName) ? "[AD_SOYAD]" : senderName)}\n" +
                    $"Konu: {incomingSubject}\nMetin:\n{incomingMessage}{attSection}\n" +
                    (string.IsNullOrWhiteSpace(existingAnswer) ? "" : $"ÖNCEKİ ANALİZ ÖZETİ:\n{existingAnswer}\n\n") +
                    $"İSTENEN ÜSLUP: {toneDesc}\n\n" +
                    "GÖREV: Gelen e-postayı ve varsa ekli dosyaların (Excel/PDF/Word) içeriğini dikkatlice inceleyip doğrudan gönderilmeye hazır, akıcı ve işlevsel bir Türkçe yanıt taslağı yaz.\n" +
                    "- İlk satırda 'KONU: ...' yaz, ardından boş satır bırakıp doğrudan hitapla başlayan e-posta gövdesini yaz.\n" +
                    "- Eğer konu FSMVÜ mevzuatı, duyurusu veya takvimiyle ilgiliyse dayanağını kısaca belirt.\n" +
                    "- Eğer konu kurum içi bir tablo/liste/evrak paylaşımı ise yapay mevzuat cümlesi uydurma; ekli dosyada gördüğün başlık/sütunlara göre gerçekçi, pratik ve net bir yanıt taslağı oluştur.\n" +
                    "- Metinde [AD_SOYAD], [OGRENCI_NO], [TC_KIMLIK], XXXXX gibi maskeli alanlar varsa aynen koru.\n" +
                    "- ÖNEMLİ: Metnin sonuna ASLA kurumsal imza bloğu (Saygılarımızla, telefon, adres vb.) ekleme; kullanıcının kendi seçtiği imza gönderim sırasında otomatik eklenecektir.";

                var (reply, pTok, oTok) = provider switch
                {
                    "gemini" => await CallGeminiAsync(apiKey, cfg.GeminiModel, prompt, ctx, null, null, null, ct),
                    "groq" => await CallOpenAiCompatibleAsync("https://api.groq.com/openai/v1/chat/completions", apiKey, cfg.GroqModel, prompt, ctx, null, ct),
                    "openrouter" => await CallOpenAiCompatibleAsync("https://openrouter.ai/api/v1/chat/completions", apiKey, cfg.OpenRouterModel, prompt, ctx, null, ct),
                    "ollama" => await CallOllamaAsync(cfg.OllamaUrl, cfg.OllamaModel, prompt, ctx, null, ct),
                    _ => ("", 0, 0)
                };

                var qSnap = _quota.RecordSuccess(provider, activeModel, pTok, oTok);
                if (!string.IsNullOrWhiteSpace(reply))
                {
                    var parsedSubj = subjectReply;
                    var body = reply.Trim();
                    var mSubj = Regex.Match(body, @"^KONU\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                    if (mSubj.Success)
                    {
                        parsedSubj = mSubj.Groups[1].Value.Trim();
                        body = body.Remove(mSubj.Index, mSubj.Length).Trim();
                    }

                    return new EmailDraftDto
                    {
                        Subject = parsedSubj,
                        Body = body,
                        Category = category,
                        ModeLabel = GetShortProviderBadge(provider, cfg),
                        Citations = DeduplicateCitations(topChunks).Take(4).ToList(),
                        Quota = qSnap
                    };
                }
            }
            catch { /* fall back cleanly to offline template */ }
        }

        var sb = new StringBuilder();
        var greeting = (tone ?? "ogrenci").Equals("kurum_ici", StringComparison.OrdinalIgnoreCase)
            ? $"Sayın {(string.IsNullOrWhiteSpace(senderName) ? "Yetkili" : senderName)},"
            : $"Merhaba {(string.IsNullOrWhiteSpace(senderName) ? "[AD_SOYAD]" : senderName)},";
        sb.AppendLine(greeting);
        sb.AppendLine();
        sb.AppendLine("İletmiş olduğunuz e-posta ve ekleri incelenmiştir.");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(existingAnswer))
        {
            var plain = Regex.Replace(existingAnswer, @"[#*>`]", "").Trim();
            sb.AppendLine(plain.Length > 900 ? plain[..900] + "…" : plain);
            sb.AppendLine();
        }
        else if (topChunks.Count > 0)
        {
            sb.AppendLine($"İlgili resmî kaynak ({topChunks[0].Title}) kapsamında:");
            sb.AppendLine(ExtractRelevantSentences(topChunks[0].Excerpt, KnowledgeBaseService.TokenizeAndStem(queryForRag, true), 450));
            sb.AppendLine();
        }

        if (dates.Count > 0)
        {
            sb.AppendLine("2026–2027 Akademik Takvimindeki ilgili tarihler:");
            foreach (var d in dates.Take(2))
                sb.AppendLine($"- {d.Title}: {d.DisplayDate}");
            sb.AppendLine();
        }

        sb.AppendLine("Bilgilerinize sunar, iyi çalışmalar dilerim.");

        return new EmailDraftDto
        {
            Subject = subjectReply,
            Body = sb.ToString().Trim(),
            Category = category,
            ModeLabel = "Dahili Şablon Motoru",
            Citations = DeduplicateCitations(topChunks).Take(4).ToList(),
            Quota = GetCurrentQuota()
        };
    }

    public async Task<(bool Ok, string Message)> TestConnectionAsync(
        string provider, string? rawApiKey, string model, string? ollamaUrl, CancellationToken ct = default)
    {
        provider = (provider ?? "local").ToLowerInvariant();
        if (provider == "local")
            return (true, "Dahili Çevrimdışı Mevzuat Motoru aktif ve internet olmadan anında çalışmaya hazır.");

        var keyToUse = !string.IsNullOrWhiteSpace(rawApiKey)
            ? rawApiKey.Trim()
            : _settings.GetDecryptedApiKey();

        try
        {
            const string pingContext = "TEST: FSMVÜ 2010 yılında kurulmuştur.";
            const string pingQ = "Sadece 'Bağlantı başarılı' yaz.";
            var (resp, _, _) = provider switch
            {
                "gemini" => await CallGeminiAsync(keyToUse, model, pingQ, pingContext, null, null, null, ct),
                "groq" => await CallOpenAiCompatibleAsync("https://api.groq.com/openai/v1/chat/completions", keyToUse, model, pingQ, pingContext, null, ct),
                "openrouter" => await CallOpenAiCompatibleAsync("https://openrouter.ai/api/v1/chat/completions", keyToUse, model, pingQ, pingContext, null, ct),
                "ollama" => await CallOllamaAsync(ollamaUrl ?? "http://localhost:11434", model, pingQ, pingContext, null, ct),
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

    private static bool IsCasualSmallTalk(string normQ)
    {
        if (normQ.Length > 70) return false;
        if (SmallTalkRegex.IsMatch(normQ)) return true;
        if (normQ.Contains("selam ver") || normQ.Contains("selam soyle") || normQ.Contains("iyi misin") ||
            normQ.Contains("nasilsin") || normQ.Contains("gunun nasil") || normQ == "sa" || normQ == "slm" ||
            normQ == "merhaba" || normQ == "tesekkurler" || normQ == "sag ol")
        {
            return true;
        }
        return false;
    }

    private ChatResponseDto BuildOfflineSynthesizedResponse(
        string question,
        bool isSmallTalk,
        bool hasImage,
        List<CitationDto> topChunks,
        List<CalendarEvent> calendarMatches,
        List<(FaqEntry Faq, double Score)> faqMatches)
    {
        if (isSmallTalk)
        {
            return new ChatResponseDto
            {
                AnswerMarkdown =
                    "Merhaba! İyiyim, teşekkür ederim. FSMVÜ Öğrenci İşleri mevzuatı, güncel üniversite duyuruları, 2026–2027 akademik takvimi veya gelen e-postalar hakkında size nasıl yardımcı olabilirim?",
                ModeUsed = "local",
                ModeLabel = "Dahili Motor",
                IsSmallTalk = true
            };
        }

        if (hasImage && topChunks.Count == 0)
        {
            return new ChatResponseDto
            {
                AnswerMarkdown =
                    "Ekran görüntüsü/görsel analizi için **Yapay Zekâ & Ayarlar** sekmesinden ücretsiz **Google Gemini (`gemini-3.5-flash-lite`)** bağlantısının aktif olması gerekir. Metin soruları ise çevrimdışı motorda her zaman yanıtlanır.",
                ModeUsed = "local",
                ModeLabel = "Dahili Motor",
                SuggestNotebookLm = false
            };
        }

        var normQ = KnowledgeBaseService.NormalizeTr(question);
        bool isDateQuestion = DateKeywords.Any(k => normQ.Contains(k, StringComparison.Ordinal));
        var sb = new StringBuilder();

        bool hasStrongEvidence = topChunks.Count > 0 || calendarMatches.Count > 0 || faqMatches.Count > 0;
        if (!hasStrongEvidence)
        {
            return new ChatResponseDto
            {
                AnswerMarkdown =
                    "Bu soruyla doğrudan eşleşen bir kayıt yüklü FSMVÜ/YÖK mevzuatı, güncel duyuru ve takvim kaynaklarında bulunamadı.\n\n" +
                    "- Soruyu farklı anahtar kelimelerle yeniden deneyebilir,\n" +
                    "- Yeni bir belge, kanun veya yönerge eklemek için **Kaynak Ekle & Güncelle** sekmesini kullanabilirsiniz.",
                ModeUsed = "local",
                ModeLabel = "Dahili Motor",
                SuggestNotebookLm = false
            };
        }

        if (calendarMatches.Count > 0 && (isDateQuestion || topChunks.Count == 0))
        {
            sb.AppendLine("### 📅 2026–2027 Akademik Takvim Kayıtları");
            foreach (var ev in calendarMatches.Take(5))
            {
                var daysBadge = ComputeDaysCountdown(ev.StartDate, ev.EndDate);
                sb.AppendLine($"- **{ev.Title}:** `{ev.DisplayDate}` *({ev.Period}{daysBadge})*");
            }
            sb.AppendLine();
        }

        if (faqMatches.Count > 0 && faqMatches[0].Score >= 5.5)
        {
            var bestFaq = faqMatches[0].Faq;
            sb.AppendLine("### 📌 Resmî S.S.S. Özeti");
            sb.AppendLine($"**{bestFaq.Question}**");
            sb.AppendLine();
            sb.AppendLine(bestFaq.Answer);
            sb.AppendLine();
        }

        if (topChunks.Count > 0)
        {
            sb.AppendLine("### 📖 Resmî Mevzuat ve Duyuru Dayanakları");
            var qTerms = KnowledgeBaseService.TokenizeAndStem(question, dropStopWords: true).Distinct().ToList();
            int shown = 0;

            foreach (var chunk in topChunks.Take(4))
            {
                var extracted = ExtractRelevantSentences(chunk.Excerpt, qTerms, maxChars: 420);
                if (string.IsNullOrWhiteSpace(extracted)) continue;

                shown++;
                var locParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(chunk.Heading)) locParts.Add(chunk.Heading);
                if (chunk.FileType == "PDF") locParts.Add($"Sayfa {chunk.Page}");
                var locSuffix = locParts.Count > 0 ? $" — *{string.Join(" · ", locParts)}*" : "";

                sb.AppendLine($"**{shown}. {chunk.Title}**{locSuffix}");
                sb.AppendLine($"> {extracted}");
                sb.AppendLine();
            }
        }

        if (calendarMatches.Count > 0 && !isDateQuestion && topChunks.Count > 0)
        {
            sb.AppendLine("### 📅 İlgili 2026–2027 Takvim Tarihleri");
            foreach (var ev in calendarMatches.Take(3))
                sb.AppendLine($"- **{ev.Title}:** `{ev.DisplayDate}` *({ev.Period})*");
        }

        return new ChatResponseDto
        {
            AnswerMarkdown = sb.ToString().Trim(),
            ModeUsed = "local",
            ModeLabel = "Dahili Motor",
            Citations = DeduplicateCitations(topChunks).Take(5).ToList(),
            RelatedDates = calendarMatches,
            FollowUps = GenerateFollowUps(question, topChunks),
            SuggestNotebookLm = false
        };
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
        var clean = Regex.Replace(chunkText.Replace("\n", " "), @"\s+", " ").Trim();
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

    private static string BuildRagContextBlock(
        List<CitationDto> chunks,
        List<CalendarEvent> dates,
        List<(FaqEntry Faq, double Score)> faqs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== VERİLEN RESMÎ KAYNAKLAR (FSMVÜ MEVZUAT + GÜNCEL DUYURULAR + TAKVİM) ===");
        sb.AppendLine($"Bugünün Tarihi: {DateTime.Today:dd.MM.yyyy}");
        sb.AppendLine();

        if (dates.Count > 0)
        {
            sb.AppendLine("[2026–2027 AKADEMİK TAKVİM KAYITLARI]");
            foreach (var ev in dates)
                sb.AppendLine($"- {ev.Title} | Tarih: {ev.DisplayDate} | Dönem: {ev.Period}");
            sb.AppendLine();
        }

        if (faqs.Count > 0)
        {
            sb.AppendLine("[RESMÎ SIKÇA SORULAN SORULAR]");
            foreach (var (f, _) in faqs)
                sb.AppendLine($"Soru: {f.Question}\nCevap: {f.Answer}\n");
        }

        int i = 1;
        foreach (var c in chunks)
        {
            sb.AppendLine($"[KAYNAK {i}] Belge: {c.Title} | Kategori: {c.Category} | Sayfa: {c.Page} | Bölüm: {c.Heading}");
            sb.AppendLine(c.Excerpt);
            sb.AppendLine();
            i++;
        }

        return sb.ToString();
    }

    private static async Task<(string Text, int PromptTokens, int OutputTokens)> CallGeminiAsync(
        string apiKey,
        string model,
        string question,
        string ragContext,
        List<ChatTurn>? history,
        string? imageBase64,
        string? imageMimeType,
        CancellationToken ct)
    {
        var safeModel = string.IsNullOrWhiteSpace(model) ? "gemini-3.5-flash-lite" : model.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(safeModel)}:generateContent";

        var contents = new List<object>();
        if (history is not null)
        {
            foreach (var turn in history.TakeLast(6))
            {
                if (string.IsNullOrWhiteSpace(turn.Content)) continue;
                contents.Add(new
                {
                    role = turn.Role == "assistant" ? "model" : "user",
                    parts = new object[] { new { text = turn.Content } }
                });
            }
        }

        var userParts = new List<object>
        {
            new { text = $"{ragContext}\n\n=== KULLANICI SORUSU ===\n{question}" }
        };

        if (!string.IsNullOrWhiteSpace(imageBase64))
        {
            var cleanB64 = imageBase64.Contains(',') ? imageBase64[(imageBase64.IndexOf(',') + 1)..] : imageBase64;
            userParts.Add(new
            {
                inline_data = new
                {
                    mime_type = string.IsNullOrWhiteSpace(imageMimeType) ? "image/png" : imageMimeType,
                    data = cleanB64
                }
            });
        }

        contents.Add(new { role = "user", parts = userParts });

        var payload = new
        {
            system_instruction = new { parts = new[] { new { text = GroundingSystemPrompt } } },
            contents,
            generationConfig = new { temperature = 0.25, maxOutputTokens = 1600 }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Add("x-goog-api-key", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Gemini API HTTP {(int)resp.StatusCode}: {ExtractApiError(body)}");
        }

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
        {
            if (p.TryGetProperty("text", out var t)) sb.Append(t.GetString());
        }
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
            foreach (var turn in history.TakeLast(6))
            {
                if (string.IsNullOrWhiteSpace(turn.Content)) continue;
                messages.Add(new { role = turn.Role == "assistant" ? "assistant" : "user", content = turn.Content });
            }
        }
        messages.Add(new { role = "user", content = $"{ragContext}\n\n=== KULLANICI SORUSU ===\n{question}" });

        var payload = new { model, messages, temperature = 0.25, max_tokens = 1500 };
        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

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

    private static async Task<(string Text, int PromptTokens, int OutputTokens)> CallOllamaAsync(
        string ollamaBaseUrl,
        string model,
        string question,
        string ragContext,
        List<ChatTurn>? history,
        CancellationToken ct)
    {
        var baseUrl = (ollamaBaseUrl ?? "http://localhost:11434").TrimEnd('/');
        var messages = new List<object> { new { role = "system", content = GroundingSystemPrompt } };
        if (history is not null)
        {
            foreach (var turn in history.TakeLast(6))
                messages.Add(new { role = turn.Role == "assistant" ? "assistant" : "user", content = turn.Content });
        }
        messages.Add(new { role = "user", content = $"{ragContext}\n\n=== KULLANICI SORUSU ===\n{question}" });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/chat");
        req.Content = new StringContent(JsonSerializer.Serialize(new { model, messages, stream = false }), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Ollama HTTP {(int)resp.StatusCode}: {ExtractApiError(body)}");

        using var doc = JsonDocument.Parse(body);
        var text = doc.RootElement.GetProperty("message").GetProperty("content").GetString() ?? "";
        return (text, 0, 0);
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
            list.Add("Hazırlık sınıfı burs süresine dahil mi?");
        }
        else if (norm.Contains("duyuru"))
        {
            list.Add("Güz yarıyılı final sınav takvimi duyurusunda neler var?");
            list.Add("Son eklenen öğrenci işleri duyurularını özetle");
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
        "ollama" => cfg.OllamaModel,
        _ => "local"
    };

    private static string GetShortProviderBadge(string provider, AppSettings cfg) => provider switch
    {
        "gemini" => $"Gemini ({cfg.GeminiModel})",
        "groq" => $"Groq ({cfg.GroqModel})",
        "openrouter" => "OpenRouter AI",
        "ollama" => $"Ollama ({cfg.OllamaModel})",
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
