using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FsmvuMevzuatAsistani.Models;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Locked, cryptographically signed (SHA-256 + Ed25519 via BouncyCastle.Cryptography) GitHub Releases auto-updater.
/// Repository is compile-time locked to mrmahmutgok/fsmvu-mevzuat-asistani.
/// Supports same-version (v1.0.0) updates via UTC buildTimestamp + SHA-256 comparison.
/// </summary>
public sealed class UpdateService
{
    private const long MaxInstallerBytes = 300L * 1024 * 1024;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    private UpdateCheckResultDto? _lastVerifiedUpdate;
    private readonly object _checkLock = new();

    static UpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("FSMVU-Mevzuat-Asistani-Updater/1.0");
    }

    private readonly SettingsService _settings;

    public UpdateService(SettingsService settings)
    {
        _settings = settings;
    }

    public static string GetCurrentVersion() => BuildConfig.VisibleVersion;
    public static long GetCurrentBuildTimestamp() => BuildConfig.BuildTimestampUtc;

    /// <summary>
    /// Rule 1: Exact same-version build-timestamp update predicate:
    /// (remoteVer > localVer) || (remoteVer == localVer && remote.BuildTimestamp > local.BuildTimestamp && remote.Sha256 != local.Sha256)
    /// </summary>
    public static bool IsUpdateAvailable(
        string remoteVer,
        long remoteBuildTimestamp,
        string remoteSha256,
        string localVer,
        long localBuildTimestamp,
        string localSha256 = "")
    {
        var r = CleanVersion(remoteVer);
        var l = CleanVersion(localVer);

        if (Version.TryParse(r, out var rv) && Version.TryParse(l, out var lv))
        {
            if (rv > lv) return true;
            if (rv < lv) return false;
            return remoteBuildTimestamp > localBuildTimestamp &&
                   !string.IsNullOrWhiteSpace(remoteSha256) &&
                   !string.Equals(remoteSha256.Trim(), (localSha256 ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return remoteBuildTimestamp > localBuildTimestamp;
    }

    public static string BuildSignedPayloadString(string version, long buildTimestamp, string sha256Hex) =>
        $"{CleanVersion(version)}|{buildTimestamp.ToString(CultureInfo.InvariantCulture)}|{(sha256Hex ?? "").Trim().ToLowerInvariant()}";

    /// <summary>
    /// Verifies Ed25519 signature over "{version}|{buildTimestamp}|{sha256}" using BouncyCastle Ed25519Signer.
    /// </summary>
    public static bool VerifyEd25519Signature(
        string version,
        long buildTimestamp,
        string sha256Hex,
        string signatureBase64,
        string? publicKeyBase64 = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(signatureBase64) || string.IsNullOrWhiteSpace(sha256Hex))
                return false;

            var pubB64 = string.IsNullOrWhiteSpace(publicKeyBase64) ? BuildConfig.ReleasePublicKeyBase64 : publicKeyBase64.Trim();
            var pubBytes = Convert.FromBase64String(pubB64);
            var sigBytes = Convert.FromBase64String(signatureBase64.Trim());
            var payloadBytes = Encoding.UTF8.GetBytes(BuildSignedPayloadString(version, buildTimestamp, sha256Hex));

            var pubParam = new Ed25519PublicKeyParameters(pubBytes, 0);
            var verifier = new Ed25519Signer();
            verifier.Init(false, pubParam);
            verifier.BlockUpdate(payloadBytes, 0, payloadBytes.Length);
            return verifier.VerifySignature(sigBytes);
        }
        catch
        {
            return false;
        }
    }

    private static string CleanVersion(string v)
    {
        var s = (v ?? "").Trim().TrimStart('v', 'V');
        var dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return s;
    }

    public async Task<UpdateCheckResultDto> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var currentVer = GetCurrentVersion();
        var currentTs = GetCurrentBuildTimestamp();
        const string repo = BuildConfig.LockedGithubRepo;

        var result = new UpdateCheckResultDto
        {
            CurrentVersion = currentVer,
            CurrentBuildTimestamp = currentTs,
            LatestVersion = currentVer,
            LatestBuildTimestamp = currentTs,
            Repo = repo,
            ReleasePageUrl = $"https://github.com/{repo}/releases/latest"
        };

        try
        {
            UpdateManifestDto? manifest = null;
            var cacheBust = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var manifestUrls = new[]
            {
                $"https://github.com/{repo}/releases/latest/download/latest.json?t={cacheBust}",
                $"https://github.com/{repo}/releases/download/v{currentVer}/latest.json?t={cacheBust}",
                $"https://github.com/{repo}/releases/latest/download/update.json?t={cacheBust}"
            };

            foreach (var url in manifestUrls)
            {
                try
                {
                    using var resp = await GetWithSafeGithubRedirectsAsync(url, HttpCompletionOption.ResponseContentRead, ct);
                    if (resp == null || !resp.IsSuccessStatusCode) continue;
                    var json = await resp.Content.ReadAsStringAsync(ct);
                    var parsed = JsonSerializer.Deserialize<UpdateManifestDto>(json, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                    if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Version))
                    {
                        manifest = parsed;
                        break;
                    }
                }
                catch { }
            }

            if (manifest is null)
            {
                result.CheckedOk = false;
                result.Message = "Güncelleme sunucusuna şu an ulaşılamıyor veya henüz yeni sürüm yayınlanmadı.";
                return result;
            }

            bool sigValid = VerifyEd25519Signature(
                manifest.Version,
                manifest.BuildTimestamp,
                manifest.Sha256,
                manifest.SignatureEd25519);

            result.CheckedOk = true;
            result.LatestVersion = CleanVersion(manifest.Version);
            result.LatestBuildTimestamp = manifest.BuildTimestamp;
            result.DownloadUrl = manifest.DownloadUrl ?? "";
            result.Sha256 = manifest.Sha256 ?? "";
            result.SignatureEd25519 = manifest.SignatureEd25519 ?? "";
            result.SignatureVerified = sigValid;
            result.SizeBytes = manifest.SizeBytes;
            result.ReleaseDate = manifest.ReleaseDate ?? "";
            result.ReleaseNotes = manifest.ReleaseNotes ?? "";
            if (!string.IsNullOrWhiteSpace(manifest.ReleasePageUrl) &&
                IsAllowedGithubUrl(manifest.ReleasePageUrl, requireRepoPath: true))
                result.ReleasePageUrl = manifest.ReleasePageUrl;

            bool newer = IsUpdateAvailable(
                result.LatestVersion,
                result.LatestBuildTimestamp,
                result.Sha256,
                currentVer,
                currentTs);

            if (newer && !sigValid)
            {
                result.HasUpdate = false;
                result.Message = "Güvenlik Uyarısı: Güncelleme paketinin dijital imzası doğrulanamadı. İşlem engellendi.";
                return result;
            }

            result.HasUpdate = newer && sigValid && !string.IsNullOrWhiteSpace(result.DownloadUrl) && IsAllowedGithubUrl(result.DownloadUrl, requireRepoPath: true, requireReleaseDownloadPath: true);
            if (result.HasUpdate)
            {
                lock (_checkLock) { _lastVerifiedUpdate = result; }
            }
            result.Message = result.HasUpdate
                ? $"Doğrulanmış yeni sürüm hazır: v{result.LatestVersion} ({result.ReleaseDate})"
                : $"Uygulamanız güncel (Sürüm {currentVer} · {BuildConfig.BuildTimestampFormatted}).";
            return result;
        }
        catch (Exception ex)
        {
            result.CheckedOk = false;
            result.Message = $"Güncelleme kontrol edilemedi (çevrimdışı olabilirsiniz): {ex.Message}";
            return result;
        }
    }

    private static bool IsAllowedGithubHost(string host)
    {
        var h = (host ?? "").ToLowerInvariant();
        return h == "github.com" ||
               h == "objects.githubusercontent.com" ||
               h == "release-assets.githubusercontent.com" ||
               h.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }

    private static bool IsAllowedGithubUrl(string url, bool requireRepoPath, bool requireReleaseDownloadPath = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!IsAllowedGithubHost(uri.Host)) return false;
        if (requireRepoPath)
        {
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                return false;
            var expectedPrefix = requireReleaseDownloadPath
                ? $"/{BuildConfig.LockedGithubRepo}/releases/download/"
                : $"/{BuildConfig.LockedGithubRepo}/";
            return uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    private static async Task<HttpResponseMessage?> GetWithSafeGithubRedirectsAsync(string url, HttpCompletionOption completion, CancellationToken ct)
    {
        var current = url;
        for (int hops = 0; hops < 5; hops++)
        {
            if (!IsAllowedGithubUrl(current, requireRepoPath: hops == 0))
                throw new InvalidOperationException($"Güvenlik reddi: İzin verilmeyen yönlendirme adresi ({current}).");

            var resp = await Http.GetAsync(current, completion, ct);
            int status = (int)resp.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                var nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(new Uri(current), resp.Headers.Location);
                resp.Dispose();
                current = nextUri.ToString();
                continue;
            }
            return resp;
        }
        return null;
    }

    /// <summary>
    /// Installs strictly the last C#-verified update (never trusts JS-supplied URL/hash/signature, prevents signed downgrade).
    /// </summary>
    public async Task<(bool Ok, string Message)> DownloadAndInstallUpdateAsync(
        Action<int, double, double, string> onProgress,
        CancellationToken ct = default)
    {
        UpdateCheckResultDto? verified;
        lock (_checkLock) { verified = _lastVerifiedUpdate; }
        if (verified == null || !verified.HasUpdate)
        {
            verified = await CheckForUpdateAsync(ct);
            if (!verified.HasUpdate)
                return (false, verified.Message);
        }

        var downloadUrl = verified.DownloadUrl;
        var version = verified.LatestVersion;
        var buildTimestamp = verified.LatestBuildTimestamp;
        var expectedSha256 = verified.Sha256;
        var signatureEd25519 = verified.SignatureEd25519;

        // 0. Re-enforce monotonic version/buildTimestamp check (prevents downgrade attacks!)
        if (!IsUpdateAvailable(version, buildTimestamp, expectedSha256, GetCurrentVersion(), GetCurrentBuildTimestamp()))
            return (false, "Uygulamanız zaten güncel veya daha yeni bir sürümde.");

        // 1. Mandatory pre-download Ed25519 signature check!
        if (!VerifyEd25519Signature(version, buildTimestamp, expectedSha256, signatureEd25519))
            return (false, "Güvenlik Reddi: Dijital imzası doğrulanamayan güncelleme indirilemez.");

        // 2. Strict GitHub host + locked repo release download path enforcement
        if (!IsAllowedGithubUrl(downloadUrl, requireRepoPath: true, requireReleaseDownloadPath: true))
            return (false, "Güvenlik Reddi: Güncelleme adresi kurumsal kilitli depoya ait değil.");

        var stageDir = Path.Combine(_settings.AppDataDir, "UpdateStaging");
        Directory.CreateDirectory(stageDir);
        var setupPath = Path.Combine(stageDir, $"FSMVU_Update_{Guid.NewGuid():N}.exe");

        try
        {
            onProgress(0, 0, 0, "Doğrulanmış güncelleme paketi indiriliyor...");

            using var resp = await GetWithSafeGithubRedirectsAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp == null) return (false, "Güncelleme yönlendirmesi başarısız oldu.");
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? 0;
            if (totalBytes > MaxInstallerBytes)
                return (false, "Güvenlik Reddi: Güncelleme paketi 300 MB üst sınırını aşıyor.");

            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            await using (var fs = new FileStream(setupPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long readTotal = 0;
                int lastReportedPct = -1;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    readTotal += read;
                    if (readTotal > MaxInstallerBytes)
                        throw new InvalidOperationException("İndirilen güncelleme 300 MB güvenlik sınırını aştı.");
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);

                    int pct = totalBytes > 0 ? (int)Math.Min(98, (readTotal * 100L) / totalBytes) : 50;
                    if (pct != lastReportedPct)
                    {
                        lastReportedPct = pct;
                        onProgress(pct, Math.Round(readTotal / 1048576.0, 1), Math.Round(totalBytes / 1048576.0, 1), "İndiriliyor...");
                    }
                }
            }

            // 3. Mandatory SHA-256 + Ed25519 verification on downloaded binary!
            var fileMb = Math.Round(new FileInfo(setupPath).Length / 1048576.0, 1);
            onProgress(99, fileMb, fileMb, "Güvenlik ve bütünlük doğrulanıyor...");
            await using var verifyStream = File.OpenRead(setupPath);
            var hashBytes = await SHA256.HashDataAsync(verifyStream, ct);
            var actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
            if (!actualHash.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(setupPath); } catch { }
                return (false, "Güvenlik doğrulaması başarısız! İndirilen dosya bozuk olabilir, kurulum iptal edildi.");
            }

            if (!VerifyEd25519Signature(version, buildTimestamp, actualHash, signatureEd25519))
            {
                try { File.Delete(setupPath); } catch { }
                return (false, "Dijital imza doğrulanamadı! Kurulum güvenlik gerekçesiyle durduruldu.");
            }

            onProgress(100, fileMb, fileMb, "Doğrulandı. Kurulum başlatılıyor...");

            Process.Start(new ProcessStartInfo
            {
                FileName = setupPath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS /NORESTART /RELAUNCH=1",
                UseShellExecute = true
            });

            return (true, "Güncelleme kurulumu başlatıldı.");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(setupPath)) File.Delete(setupPath); } catch { }
            return (false, $"Güncelleme indirilemedi: {ex.Message}");
        }
    }
}
