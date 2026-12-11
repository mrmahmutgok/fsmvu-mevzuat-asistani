using System.Runtime.InteropServices;
using System.Text;
using FsmvuMevzuatAsistani.Services;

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

    [STAThread]
    private static int Main(string[] args)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); } catch { }

        if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            return RunSelfTest().GetAwaiter().GetResult();
        }

        using var mutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            PostMessage(HwndBroadcast, WmShowExisting, IntPtr.Zero, IntPtr.Zero);
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.Run(new MainForm());
        return 0;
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
            var parser = new DocumentParserService();
            var announcements = new AnnouncementSyncService(settings, baseDir);
            var kb = new KnowledgeBaseService(settings, parser, announcements, baseDir);
            var quota = new QuotaTrackerService(settings);
            var chat = new AiChatService(kb, settings, quota);
            var nb = new NotebookSessionService(settings);

            var officialDocs = kb.Documents.Where(d => !d.IsAnnouncement).ToList();
            Assert(officialDocs.Count >= 65, $"Pre-indexed FSMVU + YOK/Law documents loaded ({officialDocs.Count})");
            Assert(officialDocs.Any(d => d.Category.Contains("Kanunlar", StringComparison.OrdinalIgnoreCase)) &&
                   officialDocs.Any(d => d.Category.Contains("YÖK", StringComparison.OrdinalIgnoreCase)),
                "National higher-education laws & YOK upper legislation categories present");
            Assert(kb.Chunks.Count >= 1400, $"Pre-indexed RAG chunks loaded ({kb.Chunks.Count})");
            Assert(kb.Faqs.Count >= 16, $"Official FAQs loaded ({kb.Faqs.Count})");
            Assert(kb.Calendar.Events.Count == 90, $"2026-2027 Calendar loaded ({kb.Calendar.Events.Count})");
            Assert(string.IsNullOrEmpty(kb.Calendar.KnownNotice) && !kb.Calendar.Events.Any(e => e.HasTypoWarning),
                "Legacy 2026/2027 typo warnings cleanly removed");
            Assert(announcements.Cache.Items.Count >= 12, $"Live FSMVU/YOK announcements seeded ({announcements.Cache.Items.Count})");
            Assert(announcements.Cache.Items.All(a => !string.IsNullOrWhiteSpace(a.HtmlContent)) &&
                   !announcements.Cache.Items.Any(a => (a.Content ?? "").Contains("Bir Önceki Duyuruyu Oku", StringComparison.OrdinalIgnoreCase)),
                "All seeded announcements have rich HtmlContent and zero nav clutter");

            // Verify external upper-legislation retrieval (YOK Onlisans Diploma & 3071 Petition Law)
            var extHits1 = kb.RetrieveTopChunks("Lisansı tamamlamayanlar ön lisans diploması alabilir mi?", 4, 2.0);
            Assert(extHits1.Any(c => c.Category.Contains("YÖK", StringComparison.OrdinalIgnoreCase) || c.Title.Contains("Ön Lisans", StringComparison.OrdinalIgnoreCase)),
                "External YOK regulation retrieved for undergraduate-to-associate diploma query");
            var extHits2 = kb.RetrieveTopChunks("Öğrenci dilekçesine kaç gün içinde cevap verilmelidir 3071", 4, 2.0);
            Assert(extHits2.Any(c => c.Category.Contains("Kanun", StringComparison.OrdinalIgnoreCase) || c.Title.Contains("3071", StringComparison.OrdinalIgnoreCase)),
                "External Law (3071) retrieved for petition response deadline query");

            // Verify EmailService cid: inline image resolution & non-truncation > 65,000 chars
            var emailSvc = new EmailService(settings);
            var testMime = new MimeKit.MimeMessage();
            var testBuilder = new MimeKit.BodyBuilder();
            var fakePng = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13 };
            var linkedPart = testBuilder.LinkedResources.Add("sig.png", fakePng, new MimeKit.ContentType("image", "png"));
            linkedPart.ContentId = "sigtest123@fsmvu";
            testBuilder.HtmlBody = "<p>" + new string('A', 65000) + "</p><img src=\"cid:sigtest123@fsmvu\" />";
            testMime.Body = testBuilder.ToMessageBody();
            var resolvedHtml = await emailSvc.BuildRichPreviewHtmlAsync(testMime);
            Assert(resolvedHtml.Contains("data:image/png;base64,", StringComparison.OrdinalIgnoreCase) && resolvedHtml.Length > 65000,
                $"Email cid: signature image resolved cleanly without 60KB truncation (len={resolvedHtml.Length})");

            // Verify clean summaries (no raw markdown '#' or '**Resmî Kaynak URL**')
            var dirtySummaries = officialDocs.Where(d => d.Summary.StartsWith("#") || d.Summary.Contains("**Resmî")).ToList();
            Assert(dirtySummaries.Count == 0, $"All library card summaries clean (dirty={dirtySummaries.Count})");

            // Verify small talk NEVER attaches unrelated citations (like TUMER)
            var smallTalkResp = await chat.AskAsync("iyi misin nasıl olduğunu merak ediyorum", null);
            Assert(smallTalkResp.IsSmallTalk && smallTalkResp.Citations.Count == 0,
                $"Small-talk returned natural reply with ZERO unrelated citations (citations={smallTalkResp.Citations.Count})");

            // Verify real regulation question returns accurate citations
            var regResp = await chat.AskAsync("Bütünleme sınavına kimler girebilir?", null);
            Assert(!regResp.IsSmallTalk && regResp.Citations.Count >= 2,
                $"Regulation query answered with {regResp.Citations.Count} relevant citations");

            // Verify email classifier + drafter
            Assert(EmailService.ClassifyEmailCategory("Bütünleme sınavı hk.", "Finale giremedim") == "Sınav & Not",
                "Email category classifier accurately tagged 'Sınav & Not'");
            Assert(EmailService.ClassifyEmailCategory("Yatay geçiş ve burs", "Bursum kesilir mi?") == "Burs & Ücret",
                "Email category classifier accurately tagged 'Burs & Ücret'");

            var draft = await chat.DraftEmailReplyAsync("Bütünleme Hakkında", "Bütünleme sınavına kimler girebilir?", "Ahmet Yılmaz", "ogrenci", null);
            Assert(!string.IsNullOrWhiteSpace(draft.Subject) && !string.IsNullOrWhiteSpace(draft.Body),
                "Official email reply draft generated cleanly");

            // Verify Quota tracker
            var qStat = quota.GetStatus("gemini", "gemini-3.5-flash-lite");
            Assert(qStat.DailyLimit == 500 && qStat.RpmLimit == 15 && !string.IsNullOrWhiteSpace(qStat.ResetCountdownText),
                $"Quota tracker active ({qStat.UsedToday}/{qStat.DailyLimit}, reset in {qStat.ResetCountdownText})");

            // Verify live file import -> query -> delete
            var tmpMd = Path.Combine(Path.GetTempPath(), $"fsmvu_v2test_{Guid.NewGuid():N}.md");
            File.WriteAllText(tmpMd, "# Test Yönergesi\n\nMadde 77: ZümrütTestKodu2027 gereği başvuru 12 iş günüdür.", Encoding.UTF8);
            try
            {
                var imp = kb.ImportFiles(new[] { tmpMd }, "Test");
                Assert(imp.Success && imp.ImportedCount == 1, "Live file import succeeded");
                var impHits = kb.RetrieveTopChunks("ZümrütTestKodu2027", 3, 2.0);
                Assert(impHits.Any(c => c.Excerpt.Contains("12 iş günü")), "Imported file immediately indexed & retrieved");
                var addedDoc = kb.Documents.FirstOrDefault(d => d.IsUserAdded && d.Title.Contains("fsmvu v2test", StringComparison.OrdinalIgnoreCase));
                Assert(addedDoc is not null && kb.DeleteUserDocument(addedDoc.Id), "Cleanup of test document succeeded");
            }
            finally
            {
                if (File.Exists(tmpMd)) File.Delete(tmpMd);
            }

            var (_, browserName) = nb.DetectBrowser();
            Assert(!string.IsNullOrWhiteSpace(browserName), $"Browser app-mode ready: {browserName}");

            // Verify GitHub Auto-Updater SemVer logic
            Assert(UpdateService.IsNewerVersion("1.1.0", "1.0.0") && !UpdateService.IsNewerVersion("1.0.0", "1.0.0"),
                $"GitHub Auto-Updater SemVer check passed (current=v{UpdateService.GetCurrentVersion()})");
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
