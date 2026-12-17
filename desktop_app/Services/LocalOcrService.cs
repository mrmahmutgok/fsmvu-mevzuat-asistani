using System.Diagnostics;
using System.Text;

namespace FsmvuMevzuatAsistani.Services;

public sealed class LocalOcrResult
{
    public bool Success { get; set; }
    public string LanguageUsed { get; set; } = "";
    public string RawText { get; set; } = "";
    public string MaskedText { get; set; } = "";
    public int MaskedItemCount { get; set; }
    public List<string> CategoriesDetected { get; set; } = new();
    public Dictionary<string, string> Vault { get; set; } = new();
    public string Error { get; set; } = "";
}

/// <summary>
/// 0 TL / 0 MB model offline OCR bridge backed by built-in Windows 10/11 Windows.Media.Ocr (Turkish 'tr').
/// Ensures raw screenshot / scanned petition pixels NEVER leave the local PC:
/// Image -> Windows.Media.Ocr (local) -> KvkkMaskingService (local) -> masked plain text only.
/// </summary>
public sealed class LocalOcrService
{
    private readonly KvkkMaskingService _kvkk;

    public LocalOcrService(KvkkMaskingService kvkk)
    {
        _kvkk = kvkk;
    }

    /// <summary>
    /// Verifies Windows.Media.Ocr availability and Turkish ('tr') language support on this machine.
    /// </summary>
    public async Task<(bool Available, string LanguageTag, string Detail)> CheckAvailabilityAsync(CancellationToken ct = default)
    {
        const string script = @"
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
$langs = @([Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | ForEach-Object { $_.LanguageTag })
$tr = $langs | Where-Object { $_ -like 'tr*' } | Select-Object -First 1
if ($tr) {
    Write-Output ('OK|' + $tr + '|' + ($langs -join ','))
} elseif ($langs.Count -gt 0) {
    Write-Output ('OK|' + $langs[0] + '|' + ($langs -join ','))
} else {
    Write-Output 'NO_LANG||'
}
";
        try
        {
            var (exitCode, stdout, stderr) = await RunPowerShellAsync(script, null, ct);
            if (exitCode != 0)
                return (false, "", string.IsNullOrWhiteSpace(stderr) ? "PowerShell OCR kontrolü başarısız." : stderr.Trim());

            var line = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
            var parts = line.Split('|');
            if (parts.Length >= 2 && parts[0] == "OK")
                return (true, parts[1], parts.Length >= 3 ? parts[2] : parts[1]);

            return (false, "", "Windows OCR dil paketi yüklü değil.");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    /// <summary>
    /// Runs offline Windows.Media.Ocr on a base64 image (from Ctrl+V paste or file upload),
    /// masks PII immediately via KvkkMaskingService, deletes the temporary image in finally, and returns masked text.
    /// </summary>
    public async Task<LocalOcrResult> ExtractAndMaskFromBase64Async(
        string imageBase64,
        string mimeType = "image/png",
        KvkkMaskContext? kvkkContext = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imageBase64))
            return new LocalOcrResult { Success = false, Error = "Görsel verisi boş." };

        var comma = imageBase64.IndexOf(',');
        var pureB64 = comma >= 0 ? imageBase64[(comma + 1)..] : imageBase64;
        if (pureB64.Length > 20 * 1024 * 1024)
            return new LocalOcrResult { Success = false, Error = "Görsel verisi 15 MB güvenlik sınırını aşıyor." };

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(pureB64);
        }
        catch
        {
            return new LocalOcrResult { Success = false, Error = "Geçersiz görsel Base64 verisi." };
        }

        if (bytes.Length > 15 * 1024 * 1024)
            return new LocalOcrResult { Success = false, Error = "Görsel boyutu 15 MB sınırını aşıyor." };

        var ext = mimeType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) || mimeType.Contains("jpg", StringComparison.OrdinalIgnoreCase)
            ? ".jpg"
            : mimeType.Contains("bmp", StringComparison.OrdinalIgnoreCase)
                ? ".bmp"
                : mimeType.Contains("webp", StringComparison.OrdinalIgnoreCase) ? ".webp" : ".png";

        var ocrDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FSMVU_Mevzuat_Asistani", "OcrTemp");
        Directory.CreateDirectory(ocrDir);
        var tempFile = Path.Combine(ocrDir, $"ocr_{Guid.NewGuid():N}{ext}");
        try
        {
            await File.WriteAllBytesAsync(tempFile, bytes, ct);
            return await ExtractAndMaskFromFileAsync(tempFile, kvkkContext, ct);
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    /// <summary>
    /// Runs offline Windows.Media.Ocr on raw image bytes (used for scanned PDF embedded images).
    /// </summary>
    public async Task<string> ExtractRawTextFromImageBytesAsync(byte[] imageBytes, string ext = ".png", CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0) return "";
        var tempFile = Path.Combine(Path.GetTempPath(), $"fsmvu_pdf_ocr_{Guid.NewGuid():N}{ext}");
        try
        {
            await File.WriteAllBytesAsync(tempFile, imageBytes, ct);
            var (ok, _, rawText, _) = await RunWindowsOcrOnFileAsync(tempFile, ct);
            return ok ? rawText : "";
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    public async Task<LocalOcrResult> ExtractAndMaskFromFileAsync(
        string imagePath,
        KvkkMaskContext? kvkkContext = null,
        CancellationToken ct = default)
    {
        var (ok, lang, rawText, error) = await RunWindowsOcrOnFileAsync(imagePath, ct);
        if (!ok)
        {
            return new LocalOcrResult
            {
                Success = false,
                LanguageUsed = lang,
                Error = string.IsNullOrWhiteSpace(error) ? "Yerel OCR metin okuyamadı." : error
            };
        }

        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new LocalOcrResult
            {
                Success = false,
                LanguageUsed = lang,
                Error = "Görsel içinde okunabilir metin tespit edilemedi."
            };
        }

        var masked = _kvkk.MaskTextIsolated(rawText, kvkkContext);
        return new LocalOcrResult
        {
            Success = true,
            LanguageUsed = lang,
            RawText = rawText,
            MaskedText = masked.MaskedText,
            MaskedItemCount = masked.MaskedItemCount,
            CategoriesDetected = masked.CategoriesDetected,
            Vault = masked.Vault
        };
    }

    private static async Task<(bool Ok, string Lang, string Text, string Error)> RunWindowsOcrOnFileAsync(string imagePath, CancellationToken ct)
    {
        if (!File.Exists(imagePath))
            return (false, "", "", "Görsel dosyası bulunamadı.");

        const string script = @"
param([string]$ImgPath)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName System.Runtime.WindowsRuntime

$asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
})[0]

function Await-WinRT($WinRtTask, $ResultType) {
    $netTask = $asTaskGeneric.MakeGenericMethod($ResultType).Invoke($null, @($WinRtTask))
    $netTask.Wait(-1) | Out-Null
    return $netTask.Result
}

$null = [Windows.Storage.StorageFile, Windows.Storage, ContentType=WindowsRuntime]
$null = [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
$null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Graphics.Imaging, ContentType=WindowsRuntime]
$null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType=WindowsRuntime]
$null = [Windows.Media.Ocr.OcrResult, Windows.Foundation, ContentType=WindowsRuntime]

$trLang = [Windows.Media.Ocr.OcrEngine]::AvailableRecognizerLanguages | Where-Object { $_.LanguageTag -like 'tr*' } | Select-Object -First 1
if ($trLang) {
    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($trLang)
    $langTag = $trLang.LanguageTag
} else {
    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    $langTag = if ($engine) { $engine.RecognizerLanguage.LanguageTag } else { 'unknown' }
}

if (-not $engine) {
    Write-Error 'Windows.Media.Ocr motoru başlatılamadı.'
    exit 2
}

$file = Await-WinRT ([Windows.Storage.StorageFile]::GetFileFromPathAsync($ImgPath)) ([Windows.Storage.StorageFile])
$stream = Await-WinRT ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
$bitmap = $null
try {
    $decoder = Await-WinRT ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $bitmap = Await-WinRT ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
    $ocrRes = Await-WinRT ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
    Write-Output ('__LANG__:' + $langTag)
    foreach ($line in $ocrRes.Lines) {
        Write-Output $line.Text
    }
} finally {
    if ($bitmap) { $bitmap.Dispose() }
    if ($stream) { $stream.Dispose() }
}
";
        var (exitCode, stdout, stderr) = await RunPowerShellAsync(script, imagePath, ct);
        if (exitCode != 0)
            return (false, "", "", string.IsNullOrWhiteSpace(stderr) ? "Yerel OCR hatası." : stderr.Trim());

        string lang = "tr";
        var lines = new List<string>();
        foreach (var rawLine in stdout.Replace("\r\n", "\n").Split('\n'))
        {
            if (rawLine.StartsWith("__LANG__:", StringComparison.Ordinal))
            {
                lang = rawLine["__LANG__:".Length..].Trim();
                continue;
            }
            if (!string.IsNullOrWhiteSpace(rawLine))
                lines.Add(rawLine.Trim());
        }

        return (true, lang, string.Join("\n", lines), "");
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunPowerShellAsync(string scriptContent, string? imageArg, CancellationToken ct)
    {
        var tempPs1 = Path.Combine(Path.GetTempPath(), $"fsmvu_ocr_{Guid.NewGuid():N}.ps1");
        try
        {
            await File.WriteAllTextAsync(tempPs1, scriptContent, new UTF8Encoding(false), ct);
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(tempPs1);
            if (!string.IsNullOrEmpty(imageArg))
                psi.ArgumentList.Add(imageArg);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("powershell.exe başlatılamadı.");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await proc.WaitForExitAsync(timeoutCts.Token);
                return (proc.ExitCode, await outTask, await errTask);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return (-1, "", "Yerel OCR zaman aşımına uğradı (30 sn).");
            }
        }
        finally
        {
            try { if (File.Exists(tempPs1)) File.Delete(tempPs1); } catch { }
        }
    }
}
