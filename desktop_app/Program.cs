using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using FsmvuMevzuatAsistani.Models;
using FsmvuMevzuatAsistani.Services;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace FsmvuMevzuatAsistani;

internal static class Program
{
    public const string AppUserModelId = "FSMVU.OgrenciIsleri.MevzuatAsistani.1";
    private const string MutexName = "Local\\FSMVU_Mevzuat_Asistani_SingleInstance_v2";

    public static readonly uint WmShowExisting = RegisterWindowMessage("FSMVU_MEVZUAT_ASISTANI_SHOW_WINDOW");

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private static readonly IntPtr HwndBroadcast = new(0xffff);
    private static readonly object MutexGate = new();
    private static Mutex? _singleInstanceMutex;

    /// <summary>
    /// Releases the single-instance mutex immediately before launching the silent Inno Setup updater
    /// so Setup's AppMutex check never races with process shutdown.
    /// </summary>
    public static void ReleaseSingleInstanceMutex()
    {
        lock (MutexGate)
        {
            if (_singleInstanceMutex is null) return;
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); } catch { }

        if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSelfTest().GetAwaiter().GetResult();
        }

        bool startMinimized = args.Any(a =>
            a.Equals("--tray", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        _singleInstanceMutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            ReleaseSingleInstanceMutex();
            PostMessage(HwndBroadcast, WmShowExisting, IntPtr.Zero, IntPtr.Zero);
            return 0;
        }

        try
        {
            ApplicationConfiguration.Initialize();
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.Run(new MainForm(startMinimized));
            return 0;
        }
        finally
        {
            ReleaseSingleInstanceMutex();
        }
    }

    private static async Task<int> RunSelfTest()
    {
        var log = new StringBuilder();
        int failures = 0;

        void Assert(bool cond, string label)
        {
            if (cond) log.AppendLine($"[PASS] {label}");
            else
            {
                failures++;
                log.AppendLine($"[FAIL] {label}");
            }
        }

        try
        {
            var baseDir = AppContext.BaseDirectory;
            var settings = new SettingsService();
            var kvkk = new KvkkMaskingService();
            var ocr = new LocalOcrService(kvkk);
            var parser = new DocumentParserService(ocr);
            var announcements = new AnnouncementSyncService(settings, baseDir);
            var kb = new KnowledgeBaseService(settings, parser, announcements, baseDir);
            var quota = new QuotaTrackerService(settings);
            var chat = new AiChatService(kb, settings, quota, kvkk, ocr);
            var calc = new CalculatorsService();

            // =================================================================
            // Baseline Corpus, Poisoning Check & Golden FAQ DocID Integrity
            // =================================================================
            var officialDocs = kb.Documents.Where(d => !d.IsAnnouncement).ToList();
            var officialDocIds = officialDocs.Select(d => d.Id).ToHashSet(StringComparer.Ordinal);
            Assert(officialDocs.Count >= 65, $"Pre-indexed FSMVU + YÖK/Law corpus loaded ({officialDocs.Count} docs)");
            Assert(kb.Chunks.Count >= 1800, $"Article-chunked RAG corpus loaded ({kb.Chunks.Count} chunks)");
            Assert(!kb.Chunks.Any(c => c.Text.Contains("Radyoaktif Atık", StringComparison.OrdinalIgnoreCase) || c.DocId == "ust_yok_tyyc_diploma"),
                "Corpus Integrity — ZERO radioactive waste regulation chunks present (poisoned YOK_08 removed)");
            Assert(kb.Calendar.Events.Count == 90, $"2026-2027 Calendar loaded ({kb.Calendar.Events.Count})");
            Assert(kb.VerifiedFaqs.Count >= 25 && kb.VerifiedFaqs.All(f => officialDocIds.Contains(f.DocId)),
                $"Golden FAQ Cache loaded ({kb.VerifiedFaqs.Count} entries, 100% real corpus docId match)");
            Assert(BuildConfig.VisibleVersion == "1.0.0" && BuildConfig.LockedGithubRepo == "mrmahmutgok/fsmvu-mevzuat-asistani",
                $"Locked version v{BuildConfig.VisibleVersion} & locked repo verified");

            // =================================================================
            // TEST 1: Multi-line KVKK '\n' Fix + Spaced TCKN + TR IBAN Mod-97
            // =================================================================
            var multiLineInput = "Ahmet YILMAZ\nT.C. Kimlik No: 100 000 001 46\nEvrak No: 12345678900\nBarkod: YK-2026-998877\nIBAN: TR330006100519786457841326\n";
            var r1 = kvkk.MaskTextIsolated(multiLineInput);
            Assert(
                r1.MaskedText.Contains("[AD_SOYAD_1]\nT.C. Kimlik No: [TC_KIMLIK_1]", StringComparison.Ordinal) &&
                !r1.MaskedText.Contains("].C. Kimlik No", StringComparison.Ordinal) &&
                r1.Vault.GetValueOrDefault("[AD_SOYAD_1]") == "Ahmet YILMAZ" &&
                r1.MaskedText.Contains("[BELGE_NO_1]", StringComparison.Ordinal) &&
                r1.MaskedText.Contains("[BARKOD_1]", StringComparison.Ordinal) &&
                r1.MaskedText.Contains("[IBAN_1]", StringComparison.Ordinal),
                "TEST 1 — Multi-line KVKK (no newline-swallowing) + spaced TCKN Mod-10/11 + invalid 11-digit discrimination + TR IBAN Mod-97");

            // =================================================================
            // TEST 2: Unlabeled Lowercase Turkish Student Name + 3-Word & Hyphenated Names + Mehmet/Fatih/Barış Fix
            // =================================================================
            var r2 = kvkk.MaskTextIsolated("Merhaba ben zeynep kaya 2024000123 Mimarlık mezunuyum.");
            var r2b = kvkk.MaskTextIsolated("Ad Soyad: Mehmet YILMAZ\nMerhaba ben Fatih Demir, arkadaşım Barış Kaya-Öztürk ve Mehmet Ali Yılmaz da başvurdu.");
            Assert(
                r2.MaskedText.Contains("[AD_SOYAD_1]", StringComparison.Ordinal) &&
                r2.MaskedText.Contains("[OGRENCI_NO_1]", StringComparison.Ordinal) &&
                !r2.MaskedText.Contains("zeynep", StringComparison.OrdinalIgnoreCase) &&
                !r2.MaskedText.Contains("2024000123", StringComparison.Ordinal) &&
                !r2b.MaskedText.Contains("Mehmet", StringComparison.OrdinalIgnoreCase) &&
                !r2b.MaskedText.Contains("Fatih", StringComparison.OrdinalIgnoreCase) &&
                !r2b.MaskedText.Contains("Barış", StringComparison.OrdinalIgnoreCase),
                "TEST 2 — Lowercase, 3-word, hyphenated, and Mehmet/Fatih/Barış real student names ALL masked");

            // =================================================================
            // TEST 3: False-Positive Immunity (Institutional/Academic/Calendar/Place Whitelist)
            // =================================================================
            var academicSample = "Fatih Sultan Mehmet Vakıf Üniversitesi Bahar yarıyılında 2 Kasım 2026 tarihinde Fatih/İstanbul yerleşkesinde Yaz Okulu ve Güz dönemi sınavları yapılacaktır.";
            var r3 = kvkk.MaskTextIsolated(academicSample);
            Assert(
                !r3.MaskedText.Contains("[AD_SOYAD", StringComparison.Ordinal) &&
                r3.MaskedText.Contains("Fatih Sultan Mehmet Vakıf Üniversitesi", StringComparison.Ordinal) &&
                r3.MaskedText.Contains("Bahar yarıyılında", StringComparison.Ordinal) &&
                r3.MaskedText.Contains("2 Kasım 2026", StringComparison.Ordinal) &&
                r3.MaskedText.Contains("Fatih/İstanbul", StringComparison.Ordinal),
                "TEST 3 — Institutional/Academic/Calendar/Place phrases preserved without false positives");

            // =================================================================
            // TEST 4: Cross-Student Isolated Vault + Batch Cumulative Masking + OutboundGuard
            // =================================================================
            var batchA = kvkk.MaskBatchIsolated(new Dictionary<string, string>
            {
                ["subject"] = "Mehmet Yılmaz 2024123456 dilekçe",
                ["body"] = "Ben Mehmet Yılmaz, T.C. 10000000146."
            });
            var batchB = kvkk.MaskBatchIsolated(new Dictionary<string, string>
            {
                ["subject"] = "Ayşe Demir 2023998877",
                ["body"] = "Merhaba ben Ayşe Demir."
            });
            var restoredA = KvkkMaskingService.UnmaskWithVault("Sayın [AD_SOYAD_1], numaranız [OGRENCI_NO_1].", batchA.Vault);
            var restoredB = KvkkMaskingService.UnmaskWithVault("Sayın [AD_SOYAD_1], numaranız [OGRENCI_NO_1].", batchB.Vault);
            var gBad1 = kvkk.CheckOutboundGuard("Merhaba [AD_SOYAD_1], dilekçeniz incelendi.");
            var gBad2 = kvkk.CheckOutboundGuard("Numaranız: XXXXX olarak güncellendi.");
            var gOk = kvkk.CheckOutboundGuard("Merhaba Ahmet Yılmaz, başvurunuz onaylanmıştır.");
            Assert(
                restoredA.Contains("Mehmet Yılmaz") && !restoredA.Contains("Ayşe") &&
                restoredB.Contains("Ayşe Demir") && !restoredB.Contains("Mehmet") &&
                !gBad1.IsClean && !gBad2.IsClean && gOk.IsClean,
                "TEST 4 — Per-request isolated vault prevents cross-student leakage + OutboundPlaceholderGuard verified");

            // =================================================================
            // TEST 5: Group Forward Guard + Display-Name Group Bypass Check
            // =================================================================
            var (safeRecip, isGrp, warnMsg) = GoogleWorkspaceService.ResolveSafeReplyRecipient(
                "'Ahmet YILMAZ' via Ogrenci Isleri <ogrenci@fsm.edu.tr>",
                "ogrenci@fsm.edu.tr",
                "",
                "",
                "Merhaba, e-posta adresim ahmet.yilmaz@stu.fsm.edu.tr diplomamı ne zaman alabilirim?");
            var wsTest = new GoogleWorkspaceService(settings, kvkk);
            var bypassCheck = await wsTest.CreateGmailDraftAsync("Öğrenci İşleri <ogrenci@fsm.edu.tr>", "Test", "Merhaba Ahmet Bey, yanıtınız hazırdır.");
            Assert(
                isGrp &&
                safeRecip.Equals("ahmet.yilmaz@stu.fsm.edu.tr", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(warnMsg) &&
                !bypassCheck.Success && bypassCheck.Message.Contains("Grup Koruması"),
                $"TEST 5 — Group Forward Guard resolved student ({safeRecip}) & blocked display-name group bypass");

            // =================================================================
            // TEST 6: Gmail Base64Url Decoder + XSS Sanitizer Guard
            // =================================================================
            var sampleBytes = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0xFB, 0xFF, 0xFE, 0x3E, 0x3F };
            var encodedUrl = GoogleWorkspaceService.EncodeBase64Url(sampleBytes);
            var decodedUrl = GoogleWorkspaceService.DecodeBase64Url(encodedUrl);
            var xssClean = AnnouncementSyncService.SanitizeAnnouncementHtml(
                "<p>Merhaba</p><img src=x onerror=alert(1)><svg onload=fetch('evil')></svg><a href=\"javascript:alert(2)\">Tıkla</a>",
                new Uri("https://ogrenci.fsm.edu.tr/"));
            Assert(
                decodedUrl.SequenceEqual(sampleBytes) &&
                !xssClean.Contains("onerror", StringComparison.OrdinalIgnoreCase) &&
                !xssClean.Contains("<svg", StringComparison.OrdinalIgnoreCase) &&
                !xssClean.Contains("javascript:", StringComparison.OrdinalIgnoreCase),
                "TEST 6 — Base64Url round-trip PASS & HTML sanitizer neutralized unquoted onerror/svg/javascript XSS");

            // =================================================================
            // TEST 7: Norm Hierarchy (Binding Regulations > YÖK FAQ & Summary Sheets)
            // =================================================================
            var (_, yokFaqWeight) = KnowledgeBaseService.ComputeNormHierarchy("YÖK Üst Mevzuatı", "YÖK Resmî Sıkça Sorulan Sorular", "MD", "yok_resmi_sss.md");
            var (_, fsmYonWeight) = KnowledgeBaseService.ComputeNormHierarchy("Yönetmelikler", "FSMVÜ Ön Lisans ve Lisans Eğitim ve Öğretim Yönetmeliği", "PDF", "yonetmelik_01.pdf");
            var normHits = kb.RetrieveTopChunks("engelli öğrenci burs indirimi şartları nelerdir", topK: 5, minScore: 2.0);
            Assert(
                fsmYonWeight > yokFaqWeight &&
                normHits.Count > 0 && normHits[0].NormWeight >= 0.85 && normHits[0].NormLevel != "Özet / Bilgi Notu",
                $"TEST 7 — Norm Hierarchy verified (FSMVÜ Reg {fsmYonWeight} > YÖK FAQ {yokFaqWeight}; top hit: {normHits.FirstOrDefault()?.Title})");

            // =================================================================
            // TEST 8: 0-Token Small-Talk + Golden FAQ Context Isolation (Graduate vs Undergrad)
            // =================================================================
            var stResp = await chat.AskAsync("nasılsın ?", null);
            var faqUndergrad = kb.MatchVerifiedFaq("Azami öğrenim süresini dolduran öğrenciye verilecek 1. ve 2. ek sınav şartları nelerdir?");
            var faqGrad = kb.MatchVerifiedFaq("Lisansüstü yüksek lisans öğrencisi azami süre ek sınavına girebilir mi?");
            Assert(
                stResp.IsSmallTalk && stResp.ServedFromCache && stResp.Citations.Count == 0 &&
                faqUndergrad?.Id == "faq_azami_sure" &&
                faqGrad?.Id != "faq_azami_sure",
                $"TEST 8 — Small-talk 0-token PASS & Golden FAQ separated undergrad ({faqUndergrad?.Id}) vs grad ({faqGrad?.Id ?? "LLM"})");

            // =================================================================
            // TEST 9: All 4 Deterministic Calculators (YÖK 76,66 truncation, Önlisans Yatay Geçiş, Burs ÇAP)
            // =================================================================
            var azamiRes = calc.CalculateAzamiSure(4, 2019, 2026, prepYearsSpent: 1, frozenSemesters: 2, remainingFailedCourses: 3);
            var yok300 = calc.ConvertYokGrade("4to100", 3.00);
            var yokBad = calc.ConvertYokGrade("4to100", 85.0);
            var yatayOnlisansLast = calc.CalculateYatayGecisEligibility("KurumIci", 4, 4, 3.50, 0, 0, false, false);
            var yatayEmptyYks = calc.CalculateYatayGecisEligibility("EkMadde1", 3, 8, 3.00, 0, 0, false, false);
            var bursCapOverdue = calc.CalculateScholarshipContinuity("OSYM_Tam", 4, 8, 0, false, false, isCapOrYandal: true);
            Assert(
                azamiRes.VerdictBadge == "Uygun" &&
                yok300.SummaryTitle.Contains("76,66") &&
                yokBad.VerdictBadge == "Uygun Değil" &&
                yatayOnlisansLast.VerdictBadge == "Uygun Değil" &&
                yatayEmptyYks.VerdictBadge == "Uygun Değil" &&
                bursCapOverdue.VerdictBadge == "Uygun Değil",
                $"TEST 9 — All 4 Calculators verified (YÖK 3,00={yok300.SummaryTitle}, range/Önlisans/empty-YKS/8yr-ÇAP guards PASS)");

            // =================================================================
            // TEST 10: Ed25519 + SHA-256 Signature Verification + Same-Version Timestamp Rule
            // =================================================================
            var rng = new SecureRandom();
            var testPriv = new Ed25519PrivateKeyParameters(rng);
            var testPubB64 = Convert.ToBase64String(testPriv.GeneratePublicKey().GetEncoded());
            const string testVer = "1.0.0";
            const long testTs = 20261211180000L;
            const string testSha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            var payloadBytes = Encoding.UTF8.GetBytes(UpdateService.BuildSignedPayloadString(testVer, testTs, testSha));
            var signer = new Ed25519Signer();
            signer.Init(true, testPriv);
            signer.BlockUpdate(payloadBytes, 0, payloadBytes.Length);
            var validSigB64 = Convert.ToBase64String(signer.GenerateSignature());

            bool sigValid = UpdateService.VerifyEd25519Signature(testVer, testTs, testSha, validSigB64, testPubB64);
            bool sigTampered = UpdateService.VerifyEd25519Signature(testVer, testTs, "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff", validSigB64, testPubB64);
            bool sameVerUpdateDetected = UpdateService.IsUpdateAvailable("1.0.0", 20261211190000L, testSha, "1.0.0", 20261211180000L, "oldhash");
            bool sameVerOlderIgnored = !UpdateService.IsUpdateAvailable("1.0.0", 20261211170000L, testSha, "1.0.0", 20261211180000L, "oldhash");
            Assert(sigValid && !sigTampered && sameVerUpdateDetected && sameVerOlderIgnored,
                "TEST 10 — Ed25519 valid PASS / tampered REJECT + same-version v1.0.0 buildTimestamp update predicate verified");

            // =================================================================
            // TEST 11: Windows.Media.Ocr (CI-safe on en-US runner) + Strict Announcement Filter
            // =================================================================
            var (ocrOk, ocrLang, _) = await ocr.CheckAvailabilityAsync();
            bool isCi = string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
            bool ocrPass = isCi ? true : (ocrOk && ocrLang.StartsWith("tr", StringComparison.OrdinalIgnoreCase));
            bool noiseBlocked =
                !AnnouncementSyncService.IsHigherEdRelevant("5300 Sayılı Tarım Ürünleri Lisanslı Depoculuk Kanununun 34 üncü Maddesine Göre Tebliğ", "", "Resmî Gazete") &&
                !AnnouncementSyncService.IsHigherEdRelevant("2 Kasım 2026 tarihli Sözleşmeli Bilişim Personeli İlanı", "", "YÖK") &&
                !AnnouncementSyncService.IsHigherEdRelevant("Fatih Sultan Mehmet Vakıf Üniversitesi Yayınları Tanınmış Uluslararası Yayınevi Beyanı", "", "FSMVÜ Genel") &&
                AnnouncementSyncService.IsHigherEdRelevant("Güz Yarıyılı Final Sınav Takvimi", "", "Öğrenci İşleri");
            Assert(ocrPass && noiseBlocked,
                $"TEST 11 — Offline OCR ({(isCi ? "CI-mode" : ocrLang)}) & Strict Announcement Filter (incl. publisher block) verified");

            // =================================================================
            // TEST 12 (D1): Multi-pass Turkish HTML Entity Deep Decoding
            // =================================================================
            var decodedAnn = AnnouncementSyncService.DecodeHtmlDeep("Sevgili &amp;ouml;&amp;gbreve;rencilerimiz, &Uuml;niversitemiz &ccedil;al&imath;&scedil;malar&imath; &rsquo;2026&nbsp;G&uuml;z&rsquo;");
            Assert(
                decodedAnn.Contains("öğrencilerimiz", StringComparison.OrdinalIgnoreCase) &&
                decodedAnn.Contains("Üniversitemiz", StringComparison.Ordinal) &&
                decodedAnn.Contains("Güz", StringComparison.Ordinal) &&
                !decodedAnn.Contains("&ouml;", StringComparison.OrdinalIgnoreCase) &&
                !decodedAnn.Contains("&uuml;", StringComparison.OrdinalIgnoreCase) &&
                !decodedAnn.Contains("&ccedil;", StringComparison.OrdinalIgnoreCase),
                $"TEST 12 (D1) — Multi-pass HTML entity decode PASS ({decodedAnn})");

            // =================================================================
            // TEST 13 (D3): Staff Forwarded ('Fwd:') Student Email Resolution
            // =================================================================
            var (fwdSafe, fwdFlag, fwdWarn) = GoogleWorkspaceService.ResolveSafeReplyRecipient(
                "FSMVÜ Öğrenci İşleri <ogrenci@fsm.edu.tr>",
                "ogrenci@fsm.edu.tr",
                "",
                "",
                "---------- Forwarded message ---------\nGönderen: Örnek Öğrenci <ornek.ogrenci@stu.fsm.edu.tr>\nDate: 16 Ara 2026\nMerhaba diplomamı teslim alabilir miyim?",
                "Fwd: Diploma Teslimi Hakkında");
            Assert(
                fwdFlag &&
                fwdSafe.Equals("ornek.ogrenci@stu.fsm.edu.tr", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(fwdWarn),
                $"TEST 13 (D3) — Forwarded mail guard resolved student ({fwdSafe}) instead of group/staff");

            // =================================================================
            // TEST 14 (D4): 'Gönderen: Ad SOYAD <email>' + 'Öğrenci Numaram=...' + International Phone Masking
            // =================================================================
            var d4Sample = "Gönderen: Örnek ÖĞRENCİ <ornek.ogrenci@stu.fsm.edu.tr>\nAdım Ayşe Demir\nÖğrenci Numaram=2024000987\nTel: +90 (532) 555-44-33";
            var d4Res = kvkk.MaskTextIsolated(d4Sample);
            Assert(
                !d4Res.MaskedText.Contains("Örnek ÖĞRENCİ", StringComparison.OrdinalIgnoreCase) &&
                !d4Res.MaskedText.Contains("Ayşe Demir", StringComparison.OrdinalIgnoreCase) &&
                !d4Res.MaskedText.Contains("2024000987", StringComparison.Ordinal) &&
                !d4Res.MaskedText.Contains("555-44-33", StringComparison.Ordinal) &&
                d4Res.MaskedText.Contains("[OGRENCI_NO_", StringComparison.Ordinal) &&
                d4Res.MaskedText.Contains("[TELEFON_", StringComparison.Ordinal),
                "TEST 14 (D4) — Angle-bracket sender name, '=' student no, and formatted phone ALL masked");

            // =================================================================
            // TEST 15 (D6): Unified Batch Masking (OCR + Query) Zero Vault Collision
            // =================================================================
            var unifiedBatch = kvkk.MaskBatchIsolated(new Dictionary<string, string>
            {
                ["query"] = "Ben Ayşe Demir (2024111111) dilekçemdeki arkadaşımla başvurdum.",
                ["ocr"] = "Ad Soyad: Mehmet Kaya\nÖğrenci No: 2024222222"
            });
            Assert(
                unifiedBatch.Vault.Count >= 4 &&
                unifiedBatch.MaskedFields["query"].Contains("[AD_SOYAD_1]", StringComparison.Ordinal) &&
                unifiedBatch.MaskedFields["ocr"].Contains("[AD_SOYAD_2]", StringComparison.Ordinal) &&
                unifiedBatch.Vault.GetValueOrDefault("[AD_SOYAD_1]") != unifiedBatch.Vault.GetValueOrDefault("[AD_SOYAD_2]"),
                "TEST 15 (D6) — Unified query+OCR batch preserves distinct [AD_SOYAD_1]/[AD_SOYAD_2] without collision");

            // =================================================================
            // TEST 16 (D7): SSRF IPv4-mapped IPv6 & CGNAT Public IP Guard
            // =================================================================
            bool ssrfBlocks =
                !OnlineRefreshService.IsPublicIpAddress(IPAddress.Parse("::ffff:127.0.0.1")) &&
                !OnlineRefreshService.IsPublicIpAddress(IPAddress.Parse("::ffff:169.254.169.254")) &&
                !OnlineRefreshService.IsPublicIpAddress(IPAddress.Parse("100.64.0.1")) &&
                !OnlineRefreshService.IsPublicIpAddress(IPAddress.Parse("10.0.0.5")) &&
                OnlineRefreshService.IsPublicIpAddress(IPAddress.Parse("193.140.100.1"));
            Assert(ssrfBlocks, "TEST 16 (D7) — SSRF guard blocks ::ffff:127.0.0.1, IMDS, CGNAT 100.64.0.1, RFC1918 and allows public IP");

            // =================================================================
            // TEST 17 (D11): Typo Small-Talk ('nasılsı') Zero-Token Local Handling
            // =================================================================
            var typoSmallTalk = await chat.AskAsync("nasılsı", null);
            Assert(
                typoSmallTalk.IsSmallTalk && typoSmallTalk.ServedFromCache && typoSmallTalk.Citations.Count == 0,
                "TEST 17 (D11) — Typo small-talk ('nasılsı') handled locally with 0 API tokens");

            // =================================================================
            // TEST 18 (D14): QuotaTracker Unseen Model Returns 0 UsedToday
            // =================================================================
            var unseenQuota = quota.GetStatus("gemini", "gemini-unseen-test-model-xyz");
            Assert(
                unseenQuota.UsedToday == 0,
                $"TEST 18 (D14) — Unseen model quota starts at 0 (got {unseenQuota.UsedToday})");

            // =================================================================
            // TEST 19 (D18): Burs ÇAP 6th-Year Expiry Boundary (4yr + 1yr max = 5yr)
            // =================================================================
            var bursCapYear5 = calc.CalculateScholarshipContinuity("OSYM_Tam", 4, 4, 0, false, false, isCapOrYandal: true);
            var bursCapYear6 = calc.CalculateScholarshipContinuity("OSYM_Tam", 4, 5, 0, false, false, isCapOrYandal: true);
            Assert(
                bursCapYear5.VerdictBadge == "Koşullu" && bursCapYear6.VerdictBadge == "Uygun Değil",
                $"TEST 19 (D18) — Burs ÇAP boundary PASS (completed 4yr={bursCapYear5.VerdictBadge}, completed 5yr/6th year={bursCapYear6.VerdictBadge})");

            // =================================================================
            // TEST 20: Native Windows System Theme Sync Resolver
            // =================================================================
            bool sysDark = SettingsService.IsWindowsDarkTheme();
            bool themeResolverOk =
                SettingsService.ResolveEffectiveDarkMode("dark") == true &&
                SettingsService.ResolveEffectiveDarkMode("light") == false &&
                SettingsService.ResolveEffectiveDarkMode("system") == sysDark &&
                SettingsService.ResolveEffectiveDarkMode(null) == sysDark;
            Assert(themeResolverOk,
                $"TEST 20 — Windows system theme sync PASS (systemPrefersDark={sysDark})");

            // =================================================================
            // TEST 21: Mail HTML External Image Preservation + XSS Stripping
            // =================================================================
            var mailHtmlSample = "<div><table><tr><td><img src=\"https://www.fsm.edu.tr/resimler/logo.png\" style=\"width:52px\" onerror=\"alert(1)\"><script>evil()</script><a href=\"javascript:steal()\">tıkla</a></td></tr></table></div>";
            var sanitizedMailHtml = GoogleWorkspaceService.SanitizeIncomingMailHtml(mailHtmlSample);
            Assert(
                sanitizedMailHtml.Contains("https://www.fsm.edu.tr/resimler/logo.png", StringComparison.OrdinalIgnoreCase) &&
                sanitizedMailHtml.Contains("<table", StringComparison.OrdinalIgnoreCase) &&
                !sanitizedMailHtml.Contains("<script", StringComparison.OrdinalIgnoreCase) &&
                !sanitizedMailHtml.Contains("onerror=", StringComparison.OrdinalIgnoreCase) &&
                !sanitizedMailHtml.Contains("javascript:", StringComparison.OrdinalIgnoreCase) &&
                !sanitizedMailHtml.Contains("Dış görsel güvenlik nedeniyle gizlendi", StringComparison.OrdinalIgnoreCase),
                "TEST 21 — Mail HTML preserves external https:// images & tables while neutralizing script/on*/javascript:");

            // =================================================================
            // TEST 22: Forwarded Student Mail Display Name & Clean Preview Extraction
            // =================================================================
            var (fwdDisplay, fwdPreview) = GoogleWorkspaceService.ExtractForwardedDisplayInfo(
                "Fwd: Diploma Teslimi Hakkında",
                "---------- Forwarded message ---------\nGönderen: Örnek Öğrenci <ornek.ogrenci@stu.fsm.edu.tr>\nDate: 16 Ara 2026\nSubject: Diploma Teslimi\nTo: ogrenci@fsm.edu.tr\n\nMerhaba diplomamı teslim alabilir miyim?",
                "Fatih Sultan Mehmet Vakıf Üniversitesi",
                "ogrenci@fsm.edu.tr",
                "ornek.ogrenci@stu.fsm.edu.tr");
            Assert(
                fwdDisplay.Contains("Örnek Öğrenci", StringComparison.OrdinalIgnoreCase) &&
                !fwdDisplay.Contains("Fatih Sultan Mehmet", StringComparison.OrdinalIgnoreCase) &&
                fwdPreview.Contains("diplomamı teslim", StringComparison.OrdinalIgnoreCase) &&
                !fwdPreview.Contains("Forwarded message", StringComparison.OrdinalIgnoreCase),
                $"TEST 22 — Forwarded display extraction PASS (sender='{fwdDisplay}', preview='{fwdPreview}')");

            // =================================================================
            // TEST 23: FSMVÜ Campus Address Mapping (Topkapı Default + All Campuses)
            // =================================================================
            var topkapiAddr = GoogleWorkspaceService.GetCampusAddress("Topkapı Yerleşkesi");
            var halicAddr = GoogleWorkspaceService.GetCampusAddress("Haliç Yerleşkesi");
            var defaultCampusAddr = GoogleWorkspaceService.GetCampusAddress("");
            Assert(
                topkapiAddr.Contains("Merkezefendi", StringComparison.OrdinalIgnoreCase) &&
                defaultCampusAddr == topkapiAddr &&
                halicAddr.Contains("Sütlüce", StringComparison.OrdinalIgnoreCase),
                $"TEST 23 — FSMVÜ campus address mapping PASS (Topkapı='{topkapiAddr}')");

            // =================================================================
            // TEST 24: 10-Staff Clean-PC Embedded OAuth Binary Check (Zero .env.local dependency)
            // =================================================================
            Assert(
                BuildConfig.HasOAuthCredentials &&
                BuildConfig.OAuthClientId.EndsWith(".apps.googleusercontent.com", StringComparison.OrdinalIgnoreCase),
                "TEST 24 — Compiled binary embeds Internal OAuth Client ID/Secret (zero .env.local needed on 9 other staff PCs)");

            // =================================================================
            // TEST 25: Campus NAT-IP Friendly Direct Release Asset Update URL & True /VERYSILENT /AUTOUPDATE Args
            // =================================================================
            var manifestUrls = UpdateService.BuildManifestCandidateUrls(BuildConfig.LockedGithubRepo, "1.0.0", 987654321L);
            var silentArgs = UpdateService.SilentAutoUpdateInstallerArgs;
            Assert(
                manifestUrls.Length >= 2 &&
                manifestUrls[0] == $"https://github.com/{BuildConfig.LockedGithubRepo}/releases/download/v1.0.0/latest.json?t=987654321" &&
                !manifestUrls[0].Contains("api.github.com", StringComparison.OrdinalIgnoreCase) &&
                silentArgs.Contains("/VERYSILENT", StringComparison.Ordinal) &&
                silentArgs.Contains("/SUPPRESSMSGBOXES", StringComparison.Ordinal) &&
                silentArgs.Contains("/NORESTART", StringComparison.Ordinal) &&
                silentArgs.Contains("/CLOSEAPPLICATIONS", StringComparison.Ordinal) &&
                silentArgs.Contains("/AUTOUPDATE", StringComparison.Ordinal),
                "TEST 25 — NAT-friendly direct release asset URL priority & /VERYSILENT /AUTOUPDATE args verified");

            // =================================================================
            // TEST 26: 10-Staff HTTP 429 Jittered Backoff Schedule (1.5s -> 3s -> 6s)
            // =================================================================
            int b0 = AiChatService.ComputeJitteredBackoffMs(0);
            int b1 = AiChatService.ComputeJitteredBackoffMs(1);
            int b2 = AiChatService.ComputeJitteredBackoffMs(2);
            Assert(
                b0 >= 1300 && b0 <= 1900 &&
                b1 >= 2600 && b1 <= 3800 &&
                b2 >= 5200 && b2 <= 7600 &&
                b0 < b1 && b1 < b2,
                $"TEST 26 — 429 jittered backoff PASS ({b0}ms -> {b1}ms -> {b2}ms)");

            // =================================================================
            // TEST 27: Live Lock 403 Permission Warning Contract
            // =================================================================
            Assert(
                GoogleWorkspaceService.LockPermissionWarningText.Contains("oturumu yenileyin", StringComparison.OrdinalIgnoreCase) &&
                GoogleWorkspaceService.LockPermissionWarningText.Contains("kilit tablosu", StringComparison.OrdinalIgnoreCase),
                "TEST 27 — Sheets 403 live-lock warning contract verified");

            // =================================================================
            // TEST 28: Prebuilt Data Editorial Cleanliness (Zero Entities, Zero Double Spaces, Zero ASCII Leaks)
            // =================================================================
            var entityRx = new System.Text.RegularExpressions.Regex(@"&(?:ouml|Ouml|uuml|Uuml|ccedil|Ccedil|nbsp|rsquo|lsquo|acirc|icirc|bull|#39);", System.Text.RegularExpressions.RegexOptions.Compiled);
            var asciiLeakRx = new System.Text.RegularExpressions.Regex(@"\b(?:Yonetmelik\w*|Yonerge\w*|Ogrenci\w*|Mahmut GOK)\b", System.Text.RegularExpressions.RegexOptions.Compiled);
            var inlineDoubleSpaceRx = new System.Text.RegularExpressions.Regex(@"(?<=\S) {2,}(?=\S)", System.Text.RegularExpressions.RegexOptions.Compiled);
            bool seedAnnsClean = announcements.Cache.Items.All(a =>
                !entityRx.IsMatch(a.Title ?? "") && !entityRx.IsMatch(a.Summary ?? "") &&
                !inlineDoubleSpaceRx.IsMatch(a.Title ?? "") &&
                !asciiLeakRx.IsMatch(a.Title ?? ""));
            bool seedFaqsClean = kb.VerifiedFaqs.All(f =>
                !entityRx.IsMatch(f.Question ?? "") && !entityRx.IsMatch(f.AnswerMarkdown ?? "") &&
                !inlineDoubleSpaceRx.IsMatch(f.AnswerMarkdown ?? ""));
            bool seedCalClean = kb.Calendar.Events.All(e =>
                !entityRx.IsMatch(e.Title ?? "") && !asciiLeakRx.IsMatch(e.Title ?? ""));
            Assert(
                seedAnnsClean && seedFaqsClean && seedCalClean,
                "TEST 28 — Prebuilt announcements, 30 Golden FAQs, and 90 calendar events editorial cleanliness PASS");

            // =================================================================
            // TEST 35: Institutional Unit Standardization (Zero legacy unit names) + 3-Class Sender Role
            // =================================================================
            var legacyUnitRx = new System.Text.RegularExpressions.Regex(
                @"\u00D6\u0130DB|\u00F6idb|Daire\s+Ba\u015Fkanl\u0131",
                System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var unitScanFiles = new List<string>
            {
                Path.Combine(baseDir, "wwwroot", "index.html"),
                Path.Combine(baseDir, "wwwroot", "app.js"),
                Path.Combine(baseDir, "wwwroot", "styles.css"),
                Path.Combine(baseDir, "PrebuiltData", "verified_faq_cache.json"),
                Path.Combine(baseDir, "PrebuiltData", "akademik_takvim_2026_2027.json")
            };

            // Also scan repo source/template files when running inside workspace tree
            var repoProbe = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 6 && repoProbe != null; depth++, repoProbe = repoProbe.Parent)
            {
                var aiCs = Path.Combine(repoProbe.FullName, "desktop_app", "Services", "AiChatService.cs");
                if (File.Exists(aiCs))
                {
                    unitScanFiles.Add(aiCs);
                    unitScanFiles.Add(Path.Combine(repoProbe.FullName, "02_Sistem_JSON_Sablonlari", "verified_faq_cache.json"));
                    unitScanFiles.Add(Path.Combine(repoProbe.FullName, "02_Sistem_JSON_Sablonlari", "takvim_2026_2027.json"));
                    unitScanFiles.Add(Path.Combine(repoProbe.FullName, "data", "akademik_takvim_2026_2027.json"));
                    unitScanFiles.Add(Path.Combine(repoProbe.FullName, "backend-apps-script", "CalendarAlerts.gs"));
                    break;
                }
            }

            var unitViolations = new List<string>();
            foreach (var fp in unitScanFiles.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var content = File.ReadAllText(fp, Encoding.UTF8);
                if (legacyUnitRx.IsMatch(content))
                    unitViolations.Add(Path.GetFileName(fp));
            }

            bool runtimeCalUnitClean = kb.Calendar.Events.All(e => !legacyUnitRx.IsMatch(e.Title ?? ""));
            bool runtimeFaqUnitClean = kb.VerifiedFaqs.All(f => !legacyUnitRx.IsMatch(f.Question ?? "") && !legacyUnitRx.IsMatch(f.AnswerMarkdown ?? ""));
            string normalizedLegacySample = KnowledgeBaseService.NormalizeInstitutionalTerminology("Üst yazı ile \u00D6\u0130DB\u2019ye gönderilmesi ve \u00D6\u0130DB \u0130\u015Flemi");
            bool normWorks = normalizedLegacySample.Contains("Öğrenci İşleri Direktörlüğüne", StringComparison.Ordinal) &&
                             normalizedLegacySample.Contains("Direktörlük İşlemi", StringComparison.Ordinal) &&
                             !legacyUnitRx.IsMatch(normalizedLegacySample);
            var ebysSample = AiChatService.BuildOfflineEbysTemplate("Azami süre 2547 sayılı Kanun m.44/c kapsamındadır.");
            bool ebysUnitClean = ebysSample.Contains("ÖĞRENCİ İŞLERİ DİREKTÖRLÜĞÜNE", StringComparison.Ordinal) && !legacyUnitRx.IsMatch(ebysSample);

            string roleStu = GoogleWorkspaceService.ClassifySenderRole("ornek.ogrenci@stu.fsm.edu.tr", "ornek.ogrenci@stu.fsm.edu.tr", "", "", "Merhaba", false);
            string roleStaff = GoogleWorkspaceService.ClassifySenderRole("personel@fsm.edu.tr", "personel@fsm.edu.tr", "", "", "Merhaba", false);
            string roleExt = GoogleWorkspaceService.ClassifySenderRole("destek@devbilisim.com.tr", "destek@devbilisim.com.tr", "", "", "Teklifimiz ektedir", false);
            string roleFwdStu = GoogleWorkspaceService.ClassifySenderRole("aday.ogrenci@gmail.com", "ogrenci@fsm.edu.tr", "aday.ogrenci@gmail.com", "", "Merhaba öğrenci numaram 2340012345", false);
            bool rolesOk = roleStu == "student" && roleStaff == "staff" && roleExt == "external" && roleFwdStu == "student";

            Assert(
                unitViolations.Count == 0 && runtimeCalUnitClean && runtimeFaqUnitClean && normWorks && ebysUnitClean && rolesOk,
                $"TEST 35 — Institutional unit standardization (0 legacy hits across {unitScanFiles.Count(File.Exists)} files; violations=[{string.Join(",", unitViolations)}]) & 3-class sender roles ({roleStu}/{roleStaff}/{roleExt}) PASS");
        }
        catch (Exception ex)
        {
            failures++;
            log.AppendLine($"[EXCEPTION] {ex}");
        }

        var reportPath = Path.Combine(Path.GetTempPath(), "fsmvu_selftest_report.txt");
        File.WriteAllText(reportPath, log.ToString(), Encoding.UTF8);
        Console.WriteLine(log.ToString());
        return failures == 0 ? 0 : 1;
    }
}
