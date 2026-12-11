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
        RegexOptions.Compiled | RegexOptions.Multiline
    );

    private static readonly Regex MultiSpaceRegex = new(@"[ \t]+", RegexOptions.Compiled);
    private static readonly Regex MultiNewlineRegex = new(@"\n{3,}", RegexOptions.Compiled);

    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".md", ".txt"
    };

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
        {
            throw new FileNotFoundException("Dosya bulunamadı.", filePath);
        }

        var ext = info.Extension.ToLowerInvariant();
        if (!SupportedExtensions.Contains(ext))
        {
            throw new NotSupportedException($"Desteklenmeyen dosya türü: {ext}. Desteklenenler: PDF, DOCX, MD, TXT.");
        }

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

            for (int p = 1; p <= pdf.NumberOfPages; p++)
            {
                var page = pdf.GetPage(p);
                var raw = CleanText(page.Text ?? "");
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    extractedPages++;
                    if (sbSummary.Length < 450)
                    {
                        sbSummary.Append(raw).Append(' ');
                    }
                    chunks.AddRange(ChunkText(raw, p, docId, title, category, "PDF", relativePath, sourceUrl, isUserAdded));
                }
            }

            summary = sbSummary.ToString().Trim();
            if (summary.Length > 420) summary = summary[..420].Trim() + "...";

            if (extractedPages == 0 || chunks.Count == 0)
            {
                warning = $"'{info.Name}' dosyasında aranabilir metin bulunamadı (taranmış görsel PDF olabilir). Kütüphaneye eklendi ancak metin araması sınırlı olacaktır.";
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
            chunks.AddRange(ChunkText(raw, 1, docId, title, category, "DOCX", relativePath, sourceUrl, isUserAdded));
            summary = raw.Length > 420 ? raw[..420].Trim() + "..." : raw;
        }
        else
        {
            var raw = CleanText(File.ReadAllText(filePath, Encoding.UTF8));
            var fType = ext.TrimStart('.').ToUpperInvariant();
            chunks.AddRange(ChunkText(raw, 1, docId, title, category, fType, relativePath, sourceUrl, isUserAdded));
            summary = raw.Length > 420 ? raw[..420].Trim() + "..." : raw;
        }

        // Re-index chunk IDs sequentially
        for (int i = 0; i < chunks.Count; i++)
        {
            chunks[i].Id = $"{docId}_c{(i + 1):D4}";
        }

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

    private static List<TextChunk> ChunkText(
        string text,
        int page,
        string docId,
        string docTitle,
        string category,
        string fileType,
        string relativePath,
        string sourceUrl,
        bool isUserAdded,
        int maxChars = 900,
        int overlap = 160)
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
                heading = m.Groups[1].Value.Trim();
            }
            else if (para.StartsWith('#'))
            {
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

                while (buf.Length > maxChars + 200)
                {
                    int cut = buf.LastIndexOf(' ', Math.Min(maxChars, buf.Length - 1));
                    if (cut < maxChars / 2) cut = maxChars;
                    Flush(buf[..cut], heading);
                    buf = buf[Math.Max(0, cut - overlap)..].Trim();
                }
            }
        }

        if (!string.IsNullOrEmpty(buf))
        {
            Flush(buf, heading);
        }

        return results;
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
