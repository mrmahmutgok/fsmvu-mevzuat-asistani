using System.Globalization;

namespace FsmvuMevzuatAsistani.Models;

/// <summary>
/// Compile-time locked application identity, update verification public key, and Shared Drive resource IDs.
/// OAuth Client ID/Secret and UTC build timestamp are injected at build time via git-ignored
/// Generated/BuildSecrets.g.cs (never tracked in git). Gemini API keys are NEVER embedded in binaries.
/// </summary>
public static partial class BuildConfig
{
    public const string VisibleVersion = "1.0.0";
    public const string LockedGithubRepo = "mrmahmutgok/fsmvu-mevzuat-asistani";
    public const string AuthorAttribution = "Mahmut GÖK — Öğrenci İşleri Büro Görevlisi (Dijitalleştirme ve Teknoloji Süreçleri)";
    public const string AuthorShort = "Mahmut GÖK";
    public const string AuthorRole = "Öğrenci İşleri Büro Görevlisi (Dijitalleştirme ve Teknoloji Süreçleri)";
    public const string CorporateDomain = "fsm.edu.tr";

    // Ed25519 32-byte public key (Base64) paired with untracked .secrets/release_ed25519.key
    public const string ReleasePublicKeyBase64 = "VySiCesVzGEP/9mOo0KsOq9bFSaPDRjqtu0z10asBmw=";

    // Shared Drive ("Öğrenci İşleri Direktörlüğü - FSMVÜ") resource IDs (non-secret structural IDs)
    public const string DefaultSharedDriveId = "0AB0IPOKxKwQfUk9PVA";
    public const string DefaultMevzuatFolderId = "1XABe_u6vSaLwRFKr3efKIkcTlrIaQB-q";
    public const string DefaultSystemJsonFolderId = "12pZtmHPs1lUAZthVVP_8s4rznsznrEAY";
    public const string DefaultLockSheetId = "1UPyAeNuUJsj0T4GvTSBFclxzTnQYHZiqJF0-sMcyYAg";

    private static string _oauthClientId = "";
    private static string _oauthClientSecret = "";
    private static string _appsScriptWebAppUrl = "";
    private static long _buildTimestampUtc = 20261211170000L;
    private static bool _initialized;

    public static string OAuthClientId { get { EnsureInit(); return _oauthClientId; } }
    public static string OAuthClientSecret { get { EnsureInit(); return _oauthClientSecret; } }
    public static string DefaultAppsScriptWebAppUrl { get { EnsureInit(); return _appsScriptWebAppUrl; } }
    public static long BuildTimestampUtc { get { EnsureInit(); return _buildTimestampUtc; } }

    public static bool HasOAuthCredentials =>
        !string.IsNullOrWhiteSpace(OAuthClientId) && !string.IsNullOrWhiteSpace(OAuthClientSecret);

    static partial void LoadGenerated(
        ref string clientId,
        ref string clientSecret,
        ref string appsScriptUrl,
        ref long buildTimestampUtc);

    private static void EnsureInit()
    {
        if (_initialized) return;
        _initialized = true;

        string cid = "";
        string csec = "";
        string gasUrl = "";
        long ts = _buildTimestampUtc;

        LoadGenerated(ref cid, ref csec, ref gasUrl, ref ts);

        // Optional local developer fallback from .env.local (never bundled in release)
        if (string.IsNullOrWhiteSpace(cid) || string.IsNullOrWhiteSpace(csec))
        {
            var envMap = TryReadDevEnvLocal();
            if (string.IsNullOrWhiteSpace(cid) && envMap.TryGetValue("GOOGLE_OAUTH_CLIENT_ID", out var eCid))
                cid = eCid;
            if (string.IsNullOrWhiteSpace(csec) && envMap.TryGetValue("GOOGLE_OAUTH_CLIENT_SECRET", out var eCsec))
                csec = eCsec;
            if (string.IsNullOrWhiteSpace(gasUrl) && envMap.TryGetValue("APPS_SCRIPT_WEBAPP_URL", out var eGas))
                gasUrl = eGas;
        }

        _oauthClientId = (cid ?? "").Trim();
        _oauthClientSecret = (csec ?? "").Trim();
        _appsScriptWebAppUrl = (gasUrl ?? "").Trim();
        if (ts > 20200101000000L)
            _buildTimestampUtc = ts;
    }

    private static Dictionary<string, string> TryReadDevEnvLocal()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int depth = 0; depth < 6 && dir != null; depth++, dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, ".env.local");
                if (!File.Exists(candidate)) continue;
                foreach (var raw in File.ReadAllLines(candidate))
                {
                    var line = raw.Trim();
                    if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
                    var eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    var k = line[..eq].Trim();
                    var v = line[(eq + 1)..].Trim().Trim('"');
                    result[k] = v;
                }
                break;
            }
        }
        catch { }
        return result;
    }

    public static string BuildTimestampFormatted =>
        DateTime.TryParseExact(
            BuildTimestampUtc.ToString(CultureInfo.InvariantCulture),
            "yyyyMMddHHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var dt)
            ? dt.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
            : BuildTimestampUtc.ToString(CultureInfo.InvariantCulture);
}
