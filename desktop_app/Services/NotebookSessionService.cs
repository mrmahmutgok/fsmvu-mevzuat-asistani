using System.Diagnostics;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Manages persistent, isolated app-mode browser sessions (--app + --user-data-dir)
/// using genuine Microsoft Edge / Google Chrome for:
/// 1. Corporate NotebookLM (fsmvuoid@gmail.com)
/// 2. Personal NotebookLM (personal Gmail)
/// 3. FSMVU Corporate Webmail (@fsm.edu.tr -> Google Workspace)
/// </summary>
public sealed class NotebookSessionService
{
    private readonly SettingsService _settings;

    public NotebookSessionService(SettingsService settings)
    {
        _settings = settings;
    }

    public string GetProfileDir(string profileKey)
    {
        var folder = profileKey.ToLowerInvariant() switch
        {
            "personal" => "Kisisel_Gmail",
            "mail" => "FSMVU_Mail",
            _ => "Kurumsal_fsmvuoid"
        };
        return Path.Combine(_settings.ProfilesDir, folder);
    }

    public bool IsProfileInitialized(string profileKey)
    {
        var dir = GetProfileDir(profileKey);
        return Directory.Exists(Path.Combine(dir, "Default"));
    }

    public (string? ExePath, string DisplayName) DetectBrowser()
    {
        var pref = (_settings.Current.PreferredBrowser ?? "auto").ToLowerInvariant();
        var edge = FindEdgePath();
        var chrome = FindChromePath();

        if (pref == "chrome" && chrome is not null) return (chrome, "Google Chrome");
        if (pref == "edge" && edge is not null) return (edge, "Microsoft Edge");
        if (edge is not null) return (edge, "Microsoft Edge");
        if (chrome is not null) return (chrome, "Google Chrome");
        return (null, "Varsayılan Sistem Tarayıcısı");
    }

    public (bool Ok, string Message) LaunchNotebookSession(string profileKey, string? overrideUrl = null)
    {
        var url = profileKey.Equals("mail", StringComparison.OrdinalIgnoreCase)
            ? "https://mail.fsm.edu.tr"
            : (string.IsNullOrWhiteSpace(overrideUrl) ? _settings.Current.NotebookUrl : overrideUrl.Trim());

        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://notebook.google.com/notebook/8ee91d5a-9c08-4081-af1f-65521589e8e1";
        }

        var (browserExe, browserName) = DetectBrowser();
        if (browserExe is null)
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return (true, "Bağlantı varsayılan tarayıcınızda açıldı.");
        }

        var profileDir = GetProfileDir(profileKey);
        Directory.CreateDirectory(profileDir);

        var args = $"--app=\"{url}\" --user-data-dir=\"{profileDir}\" --no-first-run --no-default-browser-check --window-size=1280,820";
        Process.Start(new ProcessStartInfo
        {
            FileName = browserExe,
            Arguments = args,
            UseShellExecute = false
        });

        var label = profileKey.ToLowerInvariant() switch
        {
            "personal" => "Kişisel Gmail",
            "mail" => "FSMVÜ Kurumsal E-Posta (@fsm.edu.tr)",
            _ => $"Kurumsal ({_settings.Current.CorporateAccountHint})"
        };

        return (true, $"{label} oturumu {browserName} uygulama penceresinde açıldı. Giriş yaptıktan sonra oturumunuz kalıcı olarak aktif kalır.");
    }

    public (bool Ok, string Message) OpenInDefaultBrowser(string? overrideUrl = null)
    {
        var url = string.IsNullOrWhiteSpace(overrideUrl)
            ? _settings.Current.NotebookUrl
            : overrideUrl.Trim();
        if (string.IsNullOrWhiteSpace(url)) url = "https://notebook.google.com/";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return (true, "Bağlantı varsayılan tarayıcınızda açıldı.");
    }

    public (bool Ok, string Message) ResetProfile(string profileKey)
    {
        var dir = GetProfileDir(profileKey);
        if (!Directory.Exists(dir))
        {
            return (true, "Bu profil için kayıtlı oturum zaten temiz.");
        }

        try
        {
            Directory.Delete(dir, recursive: true);
            return (true, "Profil oturumu başarıyla sıfırlandı. Bir sonraki açılışta yeniden giriş yapabilirsiniz.");
        }
        catch (Exception ex)
        {
            return (false, $"Profil sıfırlanamadı — önce açık olan pencereyi kapatıp tekrar deneyin. ({ex.Message})");
        }
    }

    private static string? FindEdgePath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string? FindChromePath()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }
}
