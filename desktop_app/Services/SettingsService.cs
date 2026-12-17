using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FsmvuMevzuatAsistani.Models;
using Microsoft.Win32;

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
        WebViewCacheDir = Path.Combine(AppDataDir, "WebView2Cache");
        _settingsPath = Path.Combine(AppDataDir, "settings.json");

        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(UserSourcesDir);
        Directory.CreateDirectory(SignaturesDir);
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
                    if (string.IsNullOrWhiteSpace(loaded.GeminiModel) ||
                        loaded.GeminiModel.Equals("gemini-2.5-flash", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.GeminiModel = "gemini-3.5-flash-lite";
                        mutated = true;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.FallbackGeminiModel))
                    {
                        loaded.FallbackGeminiModel = "gemini-4-hydrogen";
                        mutated = true;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.GroqModel) ||
                        loaded.GroqModel.Equals("llama-3.3-70b-versatile", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.GroqModel = "openai/gpt-oss-120b";
                        mutated = true;
                    }
                    // Hard-lock GitHub repository to prevent supply-chain tampering via settings.json
                    if (!string.Equals(loaded.GithubRepo, BuildConfig.LockedGithubRepo, StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.GithubRepo = BuildConfig.LockedGithubRepo;
                        mutated = true;
                    }
                    loaded.StaffSignature ??= new StaffSignatureProfile();
                    loaded.SharedEncryptedApiKeyPool ??= new List<string>();

                    // Migrate legacy theme default to native Windows "system" sync unless user explicitly locked a mode
                    if (!loaded.ThemeExplicitlyChosen ||
                        string.IsNullOrWhiteSpace(loaded.ThemeMode) ||
                        (loaded.ThemeMode is not ("system" or "light" or "dark")))
                    {
                        loaded.ThemeMode = "system";
                        mutated = true;
                    }
                    bool effectiveDark = ResolveEffectiveDarkMode(loaded.ThemeMode);
                    if (loaded.DarkMode != effectiveDark)
                    {
                        loaded.DarkMode = effectiveDark;
                        mutated = true;
                    }

                    // Clear stuck automatic "lite" / "auto" perfMode unless user explicitly selected "lite" in Settings
                    if (!loaded.PerfModeExplicitlyChosen)
                    {
                        if (!string.Equals(loaded.PerfMode, "standard", StringComparison.OrdinalIgnoreCase))
                        {
                            loaded.PerfMode = "standard";
                            mutated = true;
                        }
                    }
                    else if (loaded.PerfMode is not ("standard" or "lite"))
                    {
                        loaded.PerfMode = "standard";
                        mutated = true;
                    }

                    // Fix ASCII Turkish fallback in saved signature defaults
                    if (string.Equals(loaded.StaffSignature.FullName?.Trim(), "Mahmut GOK", StringComparison.Ordinal))
                    {
                        loaded.StaffSignature.FullName = "Mahmut GÖK";
                        mutated = true;
                    }
                    if (string.IsNullOrWhiteSpace(loaded.StaffSignature.Campus))
                    {
                        loaded.StaffSignature.Campus = "Topkapı Yerleşkesi";
                        mutated = true;
                    }

                    if (mutated) Save(loaded);
                    return loaded;
                }
            }
        }
        catch { }

        var defaults = new AppSettings
        {
            GithubRepo = BuildConfig.LockedGithubRepo,
            ThemeMode = "system",
            DarkMode = IsWindowsDarkTheme(),
            PerfMode = "standard"
        };
        Save(defaults);
        return defaults;
    }

    /// <summary>
    /// Reads Windows Personalize AppsUseLightTheme registry key (0 = Dark, 1 = Light).
    /// </summary>
    public static bool IsWindowsDarkTheme()
    {
        try
        {
            var raw = Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme",
                1);
            if (raw is int i) return i == 0;
            if (raw is long l) return l == 0;
            if (raw != null && int.TryParse(raw.ToString(), out var parsed)) return parsed == 0;
        }
        catch { }
        return false;
    }

    public static bool ResolveEffectiveDarkMode(string? themeMode)
    {
        var m = (themeMode ?? "system").Trim().ToLowerInvariant();
        return m switch
        {
            "dark" => true,
            "light" => false,
            _ => IsWindowsDarkTheme()
        };
    }

    public bool ResolveEffectiveDarkMode() => ResolveEffectiveDarkMode(Current.ThemeMode);

    public void Save(AppSettings settings)
    {
        settings.GithubRepo = BuildConfig.LockedGithubRepo;
        Current = settings;
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        var tmpPath = _settingsPath + ".tmp";
        File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
        File.Move(tmpPath, _settingsPath, overwrite: true);
    }

    // Personal API key (user-entered override, DPAPI encrypted)
    public void SetApiKey(string? rawApiKey)
    {
        Current.EncryptedApiKey = ProtectString(rawApiKey);
        Save(Current);
    }

    // Shared corporate API key + optional multi-key pool (loaded from Shared Drive team-config.json)
    public void SetSharedApiKey(string? rawApiKey, IEnumerable<string>? additionalKeys = null)
    {
        Current.SharedEncryptedApiKey = ProtectString(rawApiKey);
        if (additionalKeys != null)
        {
            Current.SharedEncryptedApiKeyPool = additionalKeys
                .Where(k => !string.IsNullOrWhiteSpace(k) && !k.Contains("BURAYA_", StringComparison.OrdinalIgnoreCase))
                .Select(ProtectString)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .ToList();
        }
        Save(Current);
    }

    public bool HasPersonalApiKey() => !string.IsNullOrWhiteSpace(UnprotectString(Current.EncryptedApiKey));
    public bool HasSharedApiKey() =>
        !string.IsNullOrWhiteSpace(UnprotectString(Current.SharedEncryptedApiKey)) ||
        (Current.SharedEncryptedApiKeyPool?.Any(e => !string.IsNullOrWhiteSpace(UnprotectString(e))) ?? false);

    /// <summary>
    /// Returns all available decrypted API keys in priority order: personal override first, then shared key(s).
    /// </summary>
    public List<string> GetDecryptedApiKeys()
    {
        var keys = new List<string>();
        var personal = UnprotectString(Current.EncryptedApiKey);
        if (!string.IsNullOrWhiteSpace(personal)) keys.Add(personal);

        var shared = UnprotectString(Current.SharedEncryptedApiKey);
        if (!string.IsNullOrWhiteSpace(shared) && !keys.Contains(shared)) keys.Add(shared);

        if (Current.SharedEncryptedApiKeyPool != null)
        {
            foreach (var enc in Current.SharedEncryptedApiKeyPool)
            {
                var dec = UnprotectString(enc);
                if (!string.IsNullOrWhiteSpace(dec) && !keys.Contains(dec))
                    keys.Add(dec);
            }
        }
        return keys;
    }

    /// <summary>
    /// Returns the effective decrypted API key: personal override first, then Shared Drive corporate key.
    /// </summary>
    public string GetDecryptedApiKey() => GetDecryptedApiKeys().FirstOrDefault() ?? "";

    /// <summary>
    /// Returns a clean plain-Turkish status label without exposing raw key characters or DPAPI ciphertext prefixes.
    /// </summary>
    public string GetApiKeyStatusLabel()
    {
        if (HasPersonalApiKey()) return "Şifreli ve Güvende · Kişisel Anahtar Aktif";
        if (HasSharedApiKey()) return "Şifreli ve Güvende · Kurumsal Ortak Anahtar Aktif";
        return "Anahtar tanımlı değil (Çevrimdışı ve Hazır Cevap Modu)";
    }

    // Google OAuth 2.0 Tokens (DPAPI encrypted, never plaintext on disk)
    public void SetOAuthTokens(string? accessToken, string? refreshToken, DateTime? expiresUtc, string? email, string? displayName)
    {
        if (!string.IsNullOrWhiteSpace(accessToken))
            Current.EncryptedOAuthAccessToken = ProtectString(accessToken);
        if (!string.IsNullOrWhiteSpace(refreshToken))
            Current.EncryptedOAuthRefreshToken = ProtectString(refreshToken);
        if (expiresUtc.HasValue)
            Current.OAuthAccessTokenExpiresUtc = expiresUtc.Value.ToString("O");
        if (!string.IsNullOrWhiteSpace(email))
        {
            Current.OAuthUserEmail = email.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(Current.StaffSignature.Email))
                Current.StaffSignature.Email = Current.OAuthUserEmail;
        }
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            Current.OAuthUserName = displayName.Trim();
            if (string.IsNullOrWhiteSpace(Current.StaffSignature.FullName))
                Current.StaffSignature.FullName = Current.OAuthUserName;
        }
        Save(Current);
    }

    public void ClearOAuthTokens()
    {
        Current.EncryptedOAuthAccessToken = "";
        Current.EncryptedOAuthRefreshToken = "";
        Current.OAuthAccessTokenExpiresUtc = "";
        Current.OAuthUserEmail = "";
        Current.OAuthUserName = "";
        Current.SharedEncryptedApiKey = "";
        Current.SharedEncryptedApiKeyPool.Clear();
        Save(Current);
    }

    public string GetDecryptedOAuthAccessToken() => UnprotectString(Current.EncryptedOAuthAccessToken);
    public string GetDecryptedOAuthRefreshToken() => UnprotectString(Current.EncryptedOAuthRefreshToken);
    public bool HasOAuthSession() =>
        !string.IsNullOrWhiteSpace(Current.OAuthUserEmail) &&
        (!string.IsNullOrWhiteSpace(GetDecryptedOAuthRefreshToken()) || !string.IsNullOrWhiteSpace(GetDecryptedOAuthAccessToken()));

    public static string ProtectString(string? plain)
    {
        if (string.IsNullOrWhiteSpace(plain)) return "";
        var plainBytes = Encoding.UTF8.GetBytes(plain.Trim());
        var protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    public static string UnprotectString(string? encryptedBase64)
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
