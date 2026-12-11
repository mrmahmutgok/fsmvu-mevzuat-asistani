using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Zero-cost, rate-limit-free GitHub Releases auto-updater.
/// Primary check uses GitHub CDN (releases/latest/download/update.json — no 60 req/hr campus NAT IP limit),
/// falls back to GitHub REST API, verifies SHA-256 integrity before execution, and performs a seamless
/// Inno Setup silent in-place upgrade with automatic relaunch.
/// </summary>
public sealed class UpdateService
{
    public const string DefaultRepo = "mrmahmutgok/fsmvu-mevzuat-asistani";

    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };

    static UpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("FSMVU-Mevzuat-Asistani-Updater/2.1");
    }

    private readonly SettingsService _settings;

    public UpdateService(SettingsService settings)
    {
        _settings = settings;
    }

    public static string GetCurrentVersion()
    {
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v is null ? "1.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public static bool IsNewerVersion(string remoteVer, string currentVer)
    {
        var r = CleanVersion(remoteVer);
        var c = CleanVersion(currentVer);
        if (Version.TryParse(r, out var rv) && Version.TryParse(c, out var cv))
        {
            return rv > cv;
        }
        return !string.Equals(r, c, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(r);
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
        var repo = string.IsNullOrWhiteSpace(_settings.Current.GithubRepo)
            ? DefaultRepo
            : _settings.Current.GithubRepo.Trim().Trim('/');

        var result = new UpdateCheckResultDto
        {
            CurrentVersion = currentVer,
            LatestVersion = currentVer,
            Repo = repo,
            ReleasePageUrl = $"https://github.com/{repo}/releases/latest"
        };

        try
        {
            // 1. Primary: Rate-limit-free GitHub Releases CDN manifest
            var manifestUrl = $"https://github.com/{repo}/releases/latest/download/update.json?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            using var resp = await Http.GetAsync(manifestUrl, ct);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                var manifest = JsonSerializer.Deserialize<UpdateManifestDto>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Version))
                {
                    result.CheckedOk = true;
                    result.LatestVersion = CleanVersion(manifest.Version);
                    result.HasUpdate = IsNewerVersion(result.LatestVersion, currentVer);
                    result.DownloadUrl = manifest.DownloadUrl ?? "";
                    result.Sha256 = manifest.Sha256 ?? "";
                    result.SizeBytes = manifest.SizeBytes;
                    result.ReleaseDate = manifest.ReleaseDate ?? "";
                    result.ReleaseNotes = manifest.ReleaseNotes ?? "";
                    if (!string.IsNullOrWhiteSpace(manifest.ReleasePageUrl))
                        result.ReleasePageUrl = manifest.ReleasePageUrl;

                    result.Message = result.HasUpdate
                        ? $"Yeni sürüm hazır: v{result.LatestVersion} (Mevcut: v{currentVer})"
                        : $"Uygulamanız güncel (v{currentVer}).";
                    return result;
                }
            }

            // 2. Fallback: GitHub REST API latest release
            using var apiReq = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
            apiReq.Headers.Add("Accept", "application/vnd.github+json");
            using var apiResp = await Http.SendAsync(apiReq, ct);
            if (!apiResp.IsSuccessStatusCode)
            {
                result.CheckedOk = false;
                result.Message = apiResp.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "GitHub deposunda henüz yayınlanmış bir sürüm bulunamadı."
                    : $"Güncelleme sunucusuna ulaşılamadı (HTTP {(int)apiResp.StatusCode}).";
                return result;
            }

            var apiJson = await apiResp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(apiJson);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
            var body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            var htmlUrl = root.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : "";
            var pub = root.TryGetProperty("published_at", out var p) ? p.GetString() ?? "" : "";

            string exeUrl = "";
            long exeSize = 0;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        exeUrl = a.TryGetProperty("browser_download_url", out var d) ? d.GetString() ?? "" : "";
                        exeSize = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                        break;
                    }
                }
            }

            result.CheckedOk = true;
            result.LatestVersion = CleanVersion(tag);
            result.HasUpdate = IsNewerVersion(result.LatestVersion, currentVer) && !string.IsNullOrWhiteSpace(exeUrl);
            result.DownloadUrl = exeUrl;
            result.SizeBytes = exeSize;
            result.ReleaseNotes = body;
            result.ReleaseDate = pub.Length >= 10 ? pub[..10] : pub;
            if (!string.IsNullOrWhiteSpace(htmlUrl)) result.ReleasePageUrl = htmlUrl;
            result.Message = result.HasUpdate
                ? $"Yeni sürüm hazır: v{result.LatestVersion} (Mevcut: v{currentVer})"
                : $"Uygulamanız güncel (v{currentVer}).";
            return result;
        }
        catch (Exception ex)
        {
            result.CheckedOk = false;
            result.Message = $"Güncelleme kontrol edilemedi (çevrimdışı olabilirsiniz): {ex.Message}";
            return result;
        }
    }

    public async Task<(bool Ok, string Message)> DownloadAndInstallUpdateAsync(
        string downloadUrl,
        string? expectedSha256,
        Action<int, double, double, string> onProgress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl) || !downloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Geçerli bir HTTPS güncelleme bağlantısı bulunamadı.");
        }

        // Security check: only allow official GitHub release download hosts
        var uri = new Uri(downloadUrl);
        var host = uri.Host.ToLowerInvariant();
        if (!host.EndsWith("github.com") && !host.EndsWith("githubusercontent.com"))
        {
            return (false, $"Güvenlik reddi: Güncelleme dosyası yalnızca GitHub sunucularından indirilebilir ({host}).");
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "FSMVU_Mevzuat_Update");
        Directory.CreateDirectory(tempDir);
        var setupPath = Path.Combine(tempDir, $"FSMVU_Update_{DateTime.Now:yyyyMMdd_HHmmss}.exe");

        try
        {
            onProgress(0, 0, 0, "Güncelleme paketi indiriliyor...");

            using var resp = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? 0;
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
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                    readTotal += read;

                    int pct = totalBytes > 0 ? (int)Math.Min(99, (readTotal * 100L) / totalBytes) : 50;
                    if (pct != lastReportedPct)
                    {
                        lastReportedPct = pct;
                        onProgress(pct, Math.Round(readTotal / 1048576.0, 1), Math.Round(totalBytes / 1048576.0, 1), "İndiriliyor...");
                    }
                }
            }

            // Verify cryptographic SHA-256 integrity if provided in update.json
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                onProgress(99, Math.Round(new FileInfo(setupPath).Length / 1048576.0, 1), Math.Round(new FileInfo(setupPath).Length / 1048576.0, 1), "SHA-256 güvenlik bütünlüğü doğrulanıyor...");
                await using var verifyStream = File.OpenRead(setupPath);
                var hashBytes = await SHA256.HashDataAsync(verifyStream, ct);
                var actualHash = Convert.ToHexString(hashBytes);
                if (!actualHash.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(setupPath); } catch { }
                    return (false, "Güvenlik doğrulaması (SHA-256) başarısız oldu! İndirilen dosya bozuk olabilir, kurulum iptal edildi.");
                }
            }

            onProgress(100, 0, 0, "Kurulum başlatılıyor, uygulama güncellenip yeniden açılacak...");

            // Launch Inno Setup silently with automatic relaunch after upgrade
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
