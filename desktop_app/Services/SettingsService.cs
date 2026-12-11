using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string AppDataDir { get; }
    public string UserSourcesDir { get; }
    public string SignaturesDir { get; }
    public string ProfilesDir { get; }
    public string WebViewCacheDir { get; }
    private readonly string _settingsPath;

    public AppSettings Current { get; private set; }

    public SettingsService()
    {
        AppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FSMVU_Mevzuat_Asistani"
        );
        UserSourcesDir = Path.Combine(AppDataDir, "UserSources");
        SignaturesDir = Path.Combine(AppDataDir, "Signatures");
        ProfilesDir = Path.Combine(AppDataDir, "Oturumlar");
        WebViewCacheDir = Path.Combine(AppDataDir, "WebView2Cache");
        _settingsPath = Path.Combine(AppDataDir, "settings.json");

        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(UserSourcesDir);
        Directory.CreateDirectory(SignaturesDir);
        Directory.CreateDirectory(ProfilesDir);
        Directory.CreateDirectory(WebViewCacheDir);

        Current = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);
                if (loaded is not null)
                {
                    bool mutated = false;
                    if (string.IsNullOrWhiteSpace(loaded.NotebookUrl))
                    {
                        loaded.NotebookUrl = "https://notebook.google.com/notebook/8ee91d5a-9c08-4081-af1f-65521589e8e1";
                        mutated = true;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.CorporateAccountHint))
                    {
                        loaded.CorporateAccountHint = "fsmvuoid@gmail.com";
                        mutated = true;
                    }
                    // Auto-migrate retired v1.0 models cleanly
                    if (string.IsNullOrWhiteSpace(loaded.GeminiModel) ||
                        loaded.GeminiModel.Equals("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.GeminiModel = "gemini-3.5-flash-lite";
                        mutated = true;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.GroqModel) ||
                        loaded.GroqModel.Equals("llama-3.3-70b-versatile", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.GroqModel = "openai/gpt-oss-120b";
                        mutated = true;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.ImapHost)) loaded.ImapHost = "imap.gmail.com";
                    if (loaded.ImapPort <= 0) loaded.ImapPort = 993;
                    if (string.IsNullOrWhiteSpace(loaded.SmtpHost)) loaded.SmtpHost = "smtp.gmail.com";
                    if (loaded.SmtpPort <= 0) loaded.SmtpPort = 587;
                    loaded.Signatures ??= new List<EmailSignatureItem>();
                    if (string.IsNullOrWhiteSpace(loaded.GithubRepo))
                    {
                        loaded.GithubRepo = UpdateService.DefaultRepo;
                        mutated = true;
                    }

                    if (mutated) Save(loaded);
                    return loaded;
                }
            }
        }
        catch { }

        var defaults = new AppSettings();
        Save(defaults);
        return defaults;
    }

    public void Save(AppSettings settings)
    {
        Current = settings;
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        File.WriteAllText(_settingsPath, json, new UTF8Encoding(false));
    }

    public void SetApiKey(string? rawApiKey)
    {
        Current.EncryptedApiKey = ProtectString(rawApiKey);
        Save(Current);
    }

    public string GetDecryptedApiKey() => UnprotectString(Current.EncryptedApiKey);

    public string GetMaskedApiKey()
    {
        var key = GetDecryptedApiKey();
        if (string.IsNullOrWhiteSpace(key)) return "";
        if (key.Length <= 8) return new string('*', key.Length);
        return $"{key[..4]}••••••••{key[^4..]}";
    }

    public void SetMailPassword(string? rawPassword)
    {
        Current.EncryptedMailPassword = ProtectString(rawPassword);
        Save(Current);
    }

    public string GetDecryptedMailPassword() => UnprotectString(Current.EncryptedMailPassword);

    private static string ProtectString(string? plain)
    {
        if (string.IsNullOrWhiteSpace(plain)) return "";
        var plainBytes = Encoding.UTF8.GetBytes(plain.Trim());
        var protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    private static string UnprotectString(string? encryptedBase64)
    {
        if (string.IsNullOrWhiteSpace(encryptedBase64)) return "";
        try
        {
            var protectedBytes = Convert.FromBase64String(encryptedBase64);
            var plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return "";
        }
    }
}
