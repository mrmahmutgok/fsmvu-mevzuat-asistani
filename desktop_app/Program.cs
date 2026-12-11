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
            Assert(officialDocs.Count >= 50, $"Pre-indexed official documents loaded ({officialDocs.Count})");
            Assert(kb.Chunks.Count >= 1000, $"Pre-indexed RAG chunks loaded ({kb.Chunks.Count})");
            Assert(kb.Faqs.Count >= 16, $"Official FAQs loaded ({kb.Faqs.Count})");
            Assert(kb.Calendar.Events.Count == 90, $"2026-2027 Calendar loaded ({kb.Calendar.Events.Count})");
            Assert(string.IsNullOrEmpty(kb.Calendar.KnownNotice) && !kb.Calendar.Events.Any(e => e.HasTypoWarning),
                "Legacy 2026/2027 typo warnings cleanly removed");
            Assert(announcements.Cache.Items.Count >= 10, $"Live FSMVU announcements seeded ({announcements.Cache.Items.Count})");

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
