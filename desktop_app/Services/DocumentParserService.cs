using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FsmvuMevzuatAsistani.Models;
using UglyToad.PdfPig;

namespace FsmvuMevzuatAsistani.Services;

public sealed class DocumentParserService
{
    private static readonly Regex ArticleRegex = new(
        @"(?:^|\n)\s*((?:MADDE|Madde|GEÇİCİ MADDE|Geçici Madde|EK MADDE|Ek Madde)\s+\d+[^\n]{0,90})",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex MultiSpaceRegex = new(@"[ \t]+", RegexOptions.Compiled);
    private static readonly Regex MultiNewlineRegex = new(@"\n{3,}", RegexOptions.Compiled);
    private static readonly Regex PdfHeaderNoiseRegex = new(
        @"(?im)^(?:Sayfa\s+\d+\s*/\s*\d+|\d+\s*/\s*\d+\s*$|T\.C\.\s*$|FATİH SULTAN MEHMET VAKIF ÜNİVERSİTESİ\s*$|Senato Karar[^\n]*$|Mütevelli Heyet[^\n]*$)",
        RegexOptions.Compiled);

    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".md", ".txt"
    };

    private readonly LocalOcrService? _ocrService;

    public DocumentParserService(LocalOcrService? ocrService = null)
    {
        _ocrService = ocrService;
    }

    public (DocumentEntry Document, List<TextChunk> Chunks, string? Warning) ParseFile(
        string filePath,
        string relativePath,
        string docId,
        string category = "Kullanıcı Kaynakları",
        string? customTitle = null,
        string sourceUrl = "",
        bool isUserAdded = true)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
            throw new FileNotFoundException("Dosya bulunamadı.", filePath);

        var ext = info.Extension.ToLowerInvariant();
        if (!SupportedExtensions.Contains(ext))
            throw new NotSupportedException($"Desteklenmeyen dosya türü: {ext}. Desteklenenler: PDF, DOCX, MD, TXT.");

        var title = string.IsNullOrWhiteSpace(customTitle)
            ? FormatTitleFromFilename(Path.GetFileNameWithoutExtension(info.Name))
            : customTitle.Trim();

        var chunks = new List<TextChunk>();
        int pageCount = 1;
        string summary = "";
        string? warning = null;

        if (ext == ".pdf")
        {
            var sbSummary = new StringBuilder();
            using var pdf = PdfDocument.Open(filePath);
            pageCount = pdf.NumberOfPages;
            int extractedPages = 0;
            int ocrPages = 0;

            for (int p = 1; p <= pdf.NumberOfPages; p++)
            {
                var page = pdf.GetPage(p);
                var raw = CleanText(page.Text ?? "");

                // Offline Windows.Media.Ocr fallback for scanned image-only PDF pages (up to first 12 pages)
                if (string.IsNullOrWhiteSpace(raw) && _ocrService != null && p <= 12)
                {
                    var ocrText = TryOcrScannedPdfPage(page);
                    if (!string.IsNullOrWhiteSpace(ocrText))
                    {
                        raw = CleanText(ocrText);
                        ocrPages++;
                    }
                }

                if (!string.IsNullOrWhiteSpace(raw))
                {
                    extractedPages++;
                    if (sbSummary.Length < 480)
                        sbSummary.Append(raw).Append(' ');
                    chunks.AddRange(ChunkByArticleBoundary(raw, p, docId, title, category, "PDF", relativePath, sourceUrl, isUserAdded));
                }
            }

            summary = BuildCleanDocumentSummary(sbSummary.ToString());
            if (ocrPages > 0)
                warning = $"'{info.Name}' belgesinde {ocrPages} taranmış sayfa Windows Yerel OCR (çevrimdışı) ile metne dönüştürüldü.";

            if (extractedPages == 0 || chunks.Count == 0)
            {
                warning = $"'{info.Name}' dosyasında aranabilir metin bulunamadı (taranmış görsel PDF olabilir).";
                chunks.Add(new TextChunk
                {
                    Id = $"{docId}_c0001",
                    DocId = docId,
                    DocTitle = title,
                    Category = category,
                    FileType = "PDF",
                    RelativePath = relativePath,
                    SourceUrl = sourceUrl,
                    IsUserAdded = isUserAdded,
                    Page = 1,
                    Heading = "Görsel / Taranmış PDF",
                    Text = $"Belge adı: {title}. Bu PDF dosyası görsel ağırlıklıdır veya OCR metin katmanı içermemektedir."
                });
            }
        }
        else if (ext == ".docx")
        {
            var raw = CleanText(ExtractDocxText(filePath));
            chunks.AddRange(ChunkByArticleBoundary(raw, 1, docId, title, category, "DOCX", relativePath, sourceUrl, isUserAdded));
            summary = BuildCleanDocumentSummary(raw);
        }
        else
        {
            var raw = CleanText(File.ReadAllText(filePath, Encoding.UTF8));
            var fType = ext.TrimStart('.').ToUpperInvariant();
            chunks.AddRange(ChunkByArticleBoundary(raw, 1, docId, title, category, fType, relativePath, sourceUrl, isUserAdded));
            summary = BuildCleanDocumentSummary(raw);
        }

        for (int i = 0; i < chunks.Count; i++)
            chunks[i].Id = $"{docId}_c{(i + 1):D4}";

        var doc = new DocumentEntry
        {
            Id = docId,
            Title = title,
            Category = category,
            FileType = ext.TrimStart('.').ToUpperInvariant(),
            RelativePath = relativePath.Replace('\\', '/'),
            NotebookFilename = info.Name,
            SourceUrl = sourceUrl,
            SizeBytes = info.Length,
            PageCount = pageCount,
            ChunkCount = chunks.Count,
            IsUserAdded = isUserAdded,
            AddedAt = DateTime.Now.ToString("yyyy-MM-dd"),
            Summary = summary
        };

        return (doc, chunks, warning);
    }

    private string TryOcrScannedPdfPage(UglyToad.PdfPig.Content.Page page)
    {
        if (_ocrService == null) return "";
        try
        {
            var sb = new StringBuilder();
            foreach (var img in page.GetImages().Take(3))
            {
                byte[]? imgBytes = null;
                string ext = ".png";
                if (img.TryGetPng(out var pngBytes) && pngBytes is { Length: > 100 })
                {
                    imgBytes = pngBytes;
                    ext = ".png";
                }
                else if (img.RawBytes.Length > 100)
                {
                    imgBytes = img.RawBytes.ToArray();
                    ext = ".jpg";
                }

                if (imgBytes == null) continue;
                var txt = _ocrService.ExtractRawTextFromImageBytesAsync(imgBytes, ext).GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(txt))
                    sb.AppendLine(txt);
            }
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Extracts clean plain text from an email attachment (PDF, DOCX, TXT/MD) or schema-only summary from XLSX
    /// (preventing bulk student spreadsheet data from leaking to cloud LLM APIs!).
    /// </summary>
    public static (string Text, bool BlockedBulkSpreadsheet, string? Notice) ExtractSafeAttachmentPreview(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".xlsx")
        {
            return ExtractSafeXlsxSchemaSummary(filePath);
        }
        if (ext == ".docx")
        {
            return (CleanText(ExtractDocxText(filePath)), false, null);
        }
        if (ext == ".pdf")
        {
            var sb = new StringBuilder();
            using var pdf = PdfDocument.Open(filePath);
            for (int p = 1; p <= Math.Min(pdf.NumberOfPages, 6); p++)
            {
                var t = CleanText(pdf.GetPage(p).Text ?? "");
                if (!string.IsNullOrWhiteSpace(t))
                    sb.AppendLine(t);
            }
            return (sb.ToString().Trim(), false, null);
        }
        if (ext is ".txt" or ".md" or ".csv")
        {
            var lines = File.ReadAllLines(filePath, Encoding.UTF8);
            if (ext == ".csv" && lines.Length > 15)
            {
                return ($"CSV Dosyası ({lines.Length} satır) — KVKK koruması gereği yalnızca sütun başlıkları aktarıldı:\n{lines.FirstOrDefault()}",
                    true,
                    "Toplu öğrenci listesi içeren CSV tablosunun ham satırları bulut API'ye gönderilmedi (yalnızca başlık şeması okundu).");
            }
            return (CleanText(string.Join("\n", lines.Take(200))), false, null);
        }
        return ("", false, null);
    }

    private static readonly Regex HeaderPiiHintRegex = new(
        @"(?i)\b(ad[ıi]?\s*soyad[ıi]?|tc\s*kimlik|t\.?c\.?\s*no|öğrenci\s*no|ogrenci\s*no|telefon|e-?posta|mail)\b",
        RegexOptions.Compiled);

    /// <summary>
    /// Inspects an Excel (.xlsx) workbook locally using streaming XmlReader (capped at 60 rows / 4 sheets).
    /// Blocks bulk row extraction (>15 rows, >=3 student/TCKN numbers, OR PII-bearing column headers with >=3 rows)
    /// and returns ONLY sheet names + column headers (KVKK protection).
    /// </summary>
    private static (string Text, bool BlockedBulkSpreadsheet, string? Notice) ExtractSafeXlsxSchemaSummary(string xlsxPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(xlsxPath);
            var sharedStrings = new List<string>();
            var ssEntry = archive.GetEntry("xl/sharedStrings.xml");
            if (ssEntry != null)
            {
                using var ssStream = ssEntry.Open();
                using var reader = System.Xml.XmlReader.Create(ssStream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit });
                while (reader.Read() && sharedStrings.Count < 20000)
                {
                    if (reader.NodeType == System.Xml.XmlNodeType.Element && reader.LocalName == "si")
                    {
                        using var sub = reader.ReadSubtree();
                        var sbSi = new StringBuilder();
                        while (sub.Read())
                        {
                            if (sub.NodeType == System.Xml.XmlNodeType.Element && sub.LocalName == "t")
                                sbSi.Append(sub.ReadElementContentAsString());
                        }
                        sharedStrings.Add(sbSi.ToString());
                    }
                }
            }

            var sheetEntries = archive.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName)
                .ToList();

            var sb = new StringBuilder();
            bool blocked = false;

            foreach (var se in sheetEntries.Take(4))
            {
                using var sStream = se.Open();
                using var xr = System.Xml.XmlReader.Create(sStream, new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit });
                int totalRowCount = 0;
                int studentIdCount = 0;
                var extractedRows = new List<string>();

                while (xr.Read())
                {
                    if (xr.NodeType != System.Xml.XmlNodeType.Element || xr.LocalName != "row") continue;
                    totalRowCount++;
                    if (totalRowCount > 60)
                    {
                        // Count up to 61+ without loading DOM into memory
                        if (totalRowCount > 500) break;
                        continue;
                    }

                    using var rowSub = xr.ReadSubtree();
                    var cells = new List<string>();
                    while (rowSub.Read())
                    {
                        if (rowSub.NodeType != System.Xml.XmlNodeType.Element || rowSub.LocalName != "c") continue;
                        var tAttr = rowSub.GetAttribute("t");
                        string vVal = "";
                        if (!rowSub.IsEmptyElement)
                        {
                            using var cSub = rowSub.ReadSubtree();
                            while (cSub.Read())
                            {
                                if (cSub.NodeType == System.Xml.XmlNodeType.Element && (cSub.LocalName == "v" || cSub.LocalName == "t"))
                                {
                                    vVal = cSub.ReadElementContentAsString();
                                    break;
                                }
                            }
                        }

                        string cellText = vVal;
                        if (tAttr == "s" && int.TryParse(vVal, out int sIdx) && sIdx >= 0 && sIdx < sharedStrings.Count)
                            cellText = sharedStrings[sIdx];
                        if (Regex.IsMatch(cellText, @"^(?:1[5-9]|2[0-9])\d{7,8}$") || KvkkMaskingService.IsValidTckn(cellText))
                            studentIdCount++;
                        if (!string.IsNullOrWhiteSpace(cellText))
                            cells.Add(cellText.Trim());
                    }
                    if (cells.Count > 0)
                        extractedRows.Add(string.Join(" | ", cells));
                }

                var header = extractedRows.FirstOrDefault() ?? "(Başlık bulunamadı)";
                bool headerHasPiiColumns = HeaderPiiHintRegex.IsMatch(header) && extractedRows.Count >= 3;
                if (totalRowCount > 15 || studentIdCount >= 3 || headerHasPiiColumns)
                {
                    blocked = true;
                    var rowLabel = totalRowCount > 500 ? "500+" : totalRowCount.ToString();
                    sb.AppendLine($"[Excel Sayfası: {Path.GetFileNameWithoutExtension(se.Name)} · Toplam {rowLabel} satır]");
                    sb.AppendLine($"Sütun Başlıkları: {header}");
                    sb.AppendLine("(KVKK koruması: Kişisel veri içeren tablo satırları yerel bilgisayarda tutuldu, buluta gönderilmedi.)");
                }
                else
                {
                    sb.AppendLine($"[Excel Sayfası: {Path.GetFileNameWithoutExtension(se.Name)}]");
                    foreach (var line in extractedRows.Take(15))
                        sb.AppendLine(line);
                }
            }

            string? notice = blocked
                ? "Excel ekinde toplu öğrenci/kayıt tablosu tespit edildi. KVKK koruması gereği yalnızca sütun başlıkları ve satır sayısı analiz edildi; ham tablo satırları buluta gönderilmedi."
                : null;
            return (sb.ToString().Trim(), blocked, notice);
        }
        catch (Exception ex)
        {
            return ($"Excel eki okunamadı: {ex.Message}", false, null);
        }
    }

    private static string ExtractDocxText(string docxPath)
    {
        using var archive = ZipFile.OpenRead(docxPath);
        var entry = archive.GetEntry("word/document.xml");
        if (entry is null) return "";

        using var stream = entry.Open();
        var xdoc = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var sb = new StringBuilder();
        foreach (var para in xdoc.Descendants(w + "p"))
        {
            var line = string.Concat(para.Descendants(w + "t").Select(t => t.Value)).Trim();
            if (!string.IsNullOrEmpty(line))
            {
                sb.AppendLine(line);
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Article-boundary legal chunker: splits strictly on MADDE / GEÇİCİ MADDE / EK MADDE boundaries first
    /// so legal clauses remain intact and concise (~850 chars) instead of bleeding across articles.
    /// </summary>
    private static List<TextChunk> ChunkByArticleBoundary(
        string text,
        int page,
        string docId,
        string docTitle,
        string category,
        string fileType,
        string relativePath,
        string sourceUrl,
        bool isUserAdded,
        int maxChars = 850,
        int overlap = 120)
    {
        var results = new List<TextChunk>();
        if (string.IsNullOrWhiteSpace(text)) return results;

        var paragraphs = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var buf = "";
        var heading = "";

        void Flush(string content, string h)
        {
            var cleaned = content.Trim();
            if (cleaned.Length >= 30)
            {
                results.Add(new TextChunk
                {
                    DocId = docId,
                    DocTitle = docTitle,
                    Category = category,
                    FileType = fileType,
                    RelativePath = relativePath.Replace('\\', '/'),
                    SourceUrl = sourceUrl,
                    IsUserAdded = isUserAdded,
                    Page = page,
                    Heading = h.Length > 120 ? h[..120] : h,
                    Text = cleaned
                });
            }
        }

        foreach (var para in paragraphs)
        {
            var m = ArticleRegex.Match(para);
            if (m.Success)
            {
                // Always flush previous article cleanly before starting a new MADDE
                if (!string.IsNullOrEmpty(buf))
                {
                    Flush(buf, heading);
                    buf = "";
                }
                heading = m.Groups[1].Value.Trim();
            }
            else if (para.StartsWith('#'))
            {
                if (!string.IsNullOrEmpty(buf))
                {
                    Flush(buf, heading);
                    buf = "";
                }
                heading = para.TrimStart('#').Trim();
            }

            if (buf.Length + para.Length + 2 <= maxChars)
            {
                buf = string.IsNullOrEmpty(buf) ? para : $"{buf}\n\n{para}";
            }
            else
            {
                if (!string.IsNullOrEmpty(buf))
                {
                    Flush(buf, heading);
                    var tail = buf.Length > overlap ? buf[^overlap..] : buf;
                    buf = $"{tail}\n\n{para}";
                }
                else
                {
                    buf = para;
                }

                while (buf.Length > maxChars + 180)
                {
                    int cut = buf.LastIndexOf(' ', Math.Min(maxChars, buf.Length - 1));
                    if (cut < maxChars / 2) cut = maxChars;
                    Flush(buf[..cut], heading);
                    buf = buf[Math.Max(0, cut - overlap)..].Trim();
                }
            }
        }

        if (!string.IsNullOrEmpty(buf))
            Flush(buf, heading);

        return results;
    }

    public static string BuildCleanDocumentSummary(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var cleaned = PdfHeaderNoiseRegex.Replace(raw, " ");
        cleaned = Regex.Replace(cleaned, @"(?m)^#+\s*.*$", " ");
        cleaned = Regex.Replace(cleaned, @"https?://\S+", " ");
        cleaned = Regex.Replace(cleaned, @"\*\*|__", "");
        cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim();
        var maddeIdx = cleaned.IndexOf("MADDE 1", StringComparison.OrdinalIgnoreCase);
        if (maddeIdx > 0 && maddeIdx < 320)
            cleaned = cleaned[maddeIdx..];
        return cleaned.Length > 340 ? cleaned[..340].Trim() + "..." : cleaned;
    }

    public static string CleanText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        text = text.Replace("\r\n", "\n").Replace("\r", "\n");
        text = text.Replace("/i.dot", "i").Replace("\u00a0", " ");
        text = MultiSpaceRegex.Replace(text, " ");
        text = MultiNewlineRegex.Replace(text, "\n\n");
        return text.Trim();
    }

    private static string FormatTitleFromFilename(string name)
    {
        var cleaned = name.Replace('_', ' ').Replace('-', ' ');
        cleaned = MultiSpaceRegex.Replace(cleaned, " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Yeni Kaynak Belge" : cleaned;
    }
}
