using System.Text.Json.Serialization;

namespace FsmvuMevzuatAsistani.Models;

public sealed class CorpusBundle
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "2.0.0";

    [JsonPropertyName("generatedAt")]
    public string GeneratedAt { get; set; } = "";

    [JsonPropertyName("documentCount")]
    public int DocumentCount { get; set; }

    [JsonPropertyName("chunkCount")]
    public int ChunkCount { get; set; }

    [JsonPropertyName("faqCount")]
    public int FaqCount { get; set; }

    [JsonPropertyName("documents")]
    public List<DocumentEntry> Documents { get; set; } = new();

    [JsonPropertyName("chunks")]
    public List<TextChunk> Chunks { get; set; } = new();

    [JsonPropertyName("faqs")]
    public List<FaqEntry> Faqs { get; set; } = new();
}

public sealed class DocumentEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "Genel";

    [JsonPropertyName("fileType")]
    public string FileType { get; set; } = "PDF";

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = "";

    [JsonPropertyName("notebookFilename")]
    public string NotebookFilename { get; set; } = "";

    [JsonPropertyName("sourceUrl")]
    public string SourceUrl { get; set; } = "";

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; } = 1;

    [JsonPropertyName("chunkCount")]
    public int ChunkCount { get; set; }

    [JsonPropertyName("isUserAdded")]
    public bool IsUserAdded { get; set; }

    [JsonPropertyName("isAnnouncement")]
    public bool IsAnnouncement { get; set; }

    [JsonPropertyName("addedAt")]
    public string AddedAt { get; set; } = "";

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";
}

public sealed class TextChunk
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("docId")]
    public string DocId { get; set; } = "";

    [JsonPropertyName("docTitle")]
    public string DocTitle { get; set; } = "";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "";

    [JsonPropertyName("fileType")]
    public string FileType { get; set; } = "";

    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = "";

    [JsonPropertyName("sourceUrl")]
    public string SourceUrl { get; set; } = "";

    [JsonPropertyName("isUserAdded")]
    public bool IsUserAdded { get; set; }

    [JsonPropertyName("isAnnouncement")]
    public bool IsAnnouncement { get; set; }

    [JsonPropertyName("page")]
    public int Page { get; set; } = 1;

    [JsonPropertyName("heading")]
    public string Heading { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";
}

public sealed class FaqEntry
{
    [JsonPropertyName("question")]
    public string Question { get; set; } = "";

    [JsonPropertyName("answer")]
    public string Answer { get; set; } = "";

    [JsonPropertyName("docId")]
    public string DocId { get; set; } = "";
}

public sealed class AnnouncementItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string DateDisplay { get; set; } = "";
    public string DateIso { get; set; } = "";
    public string SourceBoard { get; set; } = "Öğrenci İşleri"; // "Öğrenci İşleri" | "FSMVÜ Genel" | "YÖK" | "Resmî Gazete"
    public string Category { get; set; } = "Öğrenci İşleri Direktörlüğü";
    public string Url { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Content { get; set; } = "";
    public string HtmlContent { get; set; } = "";
    public List<string> AttachmentPdfUrls { get; set; } = new();
    public string FetchedAt { get; set; } = "";
}

public sealed class AnnouncementCache
{
    public string LastSyncAt { get; set; } = "";
    public List<AnnouncementItem> Items { get; set; } = new();
}

public sealed class CalendarData
{
    [JsonPropertyName("academic_year")]
    public string AcademicYear { get; set; } = "2026-2027";

    [JsonPropertyName("senate_decision")]
    public string SenateDecision { get; set; } = "";

    [JsonPropertyName("source_url")]
    public string SourceUrl { get; set; } = "";

    [JsonPropertyName("updated_at")]
    public string UpdatedAt { get; set; } = "";

    [JsonPropertyName("known_notice")]
    public string KnownNotice { get; set; } = "";

    [JsonPropertyName("total_events")]
    public int TotalEvents { get; set; }

    [JsonPropertyName("events")]
    public List<CalendarEvent> Events { get; set; } = new();
}

public sealed class CalendarEvent
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("period")]
    public string Period { get; set; } = "";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "";

    [JsonPropertyName("display_date")]
    public string DisplayDate { get; set; } = "";

    [JsonPropertyName("start_date")]
    public string StartDate { get; set; } = "";

    [JsonPropertyName("end_date")]
    public string EndDate { get; set; } = "";

    [JsonPropertyName("title")]
    public string Title { get; set; } = "";

    [JsonPropertyName("is_critical")]
    public bool IsCritical { get; set; }

    [JsonPropertyName("has_typo_warning")]
    public bool HasTypoWarning { get; set; }

    [JsonPropertyName("warning_note")]
    public string WarningNote { get; set; } = "";
}

public sealed class AppSettings
{
    // AI provider: "local" | "gemini" | "groq" | "openrouter" | "ollama"
    public string AiProvider { get; set; } = "local";
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string GroqModel { get; set; } = "openai/gpt-oss-120b";
    public string OpenRouterModel { get; set; } = "google/gemma-3-27b-it:free";
    public string OllamaUrl { get; set; } = "http://localhost:11434";
    public string OllamaModel { get; set; } = "gemma2:9b";
    public string EncryptedApiKey { get; set; } = "";

    // NotebookLM configuration
    public string NotebookUrl { get; set; } = "https://notebook.google.com/notebook/8ee91d5a-9c08-4081-af1f-65521589e8e1";
    public string CorporateAccountHint { get; set; } = "fsmvuoid@gmail.com";
    public string PreferredBrowser { get; set; } = "auto";

    // Corporate FSMVU Email (Google Workspace IMAP/SMTP) + User-Managed Signatures
    public string MailAddress { get; set; } = "";
    public string EncryptedMailPassword { get; set; } = "";
    public string ImapHost { get; set; } = "imap.gmail.com";
    public int ImapPort { get; set; } = 993;
    public string SmtpHost { get; set; } = "smtp.gmail.com";
    public int SmtpPort { get; set; } = 587;
    public string DefaultSignatureId { get; set; } = "";
    public List<EmailSignatureItem> Signatures { get; set; } = new();

    // Announcements auto-sync & GitHub Auto-Update
    public bool AutoSyncAnnouncements { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string GithubRepo { get; set; } = "mrmahmutgok/fsmvu-mevzuat-asistani";

    // Desktop behavior
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool TrayBalloonShown { get; set; } = false;
}

public sealed class SettingsViewDto
{
    public string AiProvider { get; set; } = "local";
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string GroqModel { get; set; } = "openai/gpt-oss-120b";
    public string OpenRouterModel { get; set; } = "google/gemma-3-27b-it:free";
    public string OllamaUrl { get; set; } = "http://localhost:11434";
    public string OllamaModel { get; set; } = "gemma2:9b";
    public bool HasApiKey { get; set; }
    public string ApiKeyMasked { get; set; } = "";
    public string NotebookUrl { get; set; } = "";
    public string CorporateAccountHint { get; set; } = "fsmvuoid@gmail.com";
    public string PreferredBrowser { get; set; } = "auto";
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool CorporateProfileActive { get; set; }
    public bool PersonalProfileActive { get; set; }
    public bool MailProfileActive { get; set; }
    public string DetectedBrowserName { get; set; } = "";
    public string MailAddress { get; set; } = "";
    public bool HasMailPassword { get; set; }
    public string ImapHost { get; set; } = "imap.gmail.com";
    public int ImapPort { get; set; } = 993;
    public string SmtpHost { get; set; } = "smtp.gmail.com";
    public int SmtpPort { get; set; } = 587;
    public string DefaultSignatureId { get; set; } = "";
    public List<EmailSignatureItem> Signatures { get; set; } = new();
    public bool AutoSyncAnnouncements { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string GithubRepo { get; set; } = "mrmahmutgok/fsmvu-mevzuat-asistani";
}

public sealed class UpdateManifestDto
{
    public string Version { get; set; } = "";
    public string ReleaseDate { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string ReleaseNotes { get; set; } = "";
    public string ReleasePageUrl { get; set; } = "";
}

public sealed class UpdateCheckResultDto
{
    public bool CheckedOk { get; set; }
    public bool HasUpdate { get; set; }
    public string CurrentVersion { get; set; } = "";
    public string LatestVersion { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string ReleaseDate { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string ReleasePageUrl { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class QuotaStatusDto
{
    public string DayKeyPt { get; set; } = "";
    public int UsedToday { get; set; }
    public int DailyLimit { get; set; } = 500;
    public int RemainingToday => Math.Max(0, DailyLimit - UsedToday);
    public int UsedLastMinute { get; set; }
    public int RpmLimit { get; set; } = 15;
    public int LastPromptTokens { get; set; }
    public int LastOutputTokens { get; set; }
    public int TotalTokensToday { get; set; }
    public bool RateLimitedNow { get; set; }
    public string ResetCountdownText { get; set; } = "";
    public string ModelName { get; set; } = "";
}

public sealed class ChatTurn
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";
}

public sealed class CitationDto
{
    public string DocId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Category { get; set; } = "";
    public string FileType { get; set; } = "";
    public int Page { get; set; } = 1;
    public string Heading { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public bool IsUserAdded { get; set; }
    public bool IsAnnouncement { get; set; }
    public double Score { get; set; }
}

public sealed class ChatResponseDto
{
    public string AnswerMarkdown { get; set; } = "";
    public string ModeUsed { get; set; } = "local";
    public string ModeLabel { get; set; } = "";
    public string? FallbackNotice { get; set; }
    public bool IsSmallTalk { get; set; }
    public List<CitationDto> Citations { get; set; } = new();
    public List<CalendarEvent> RelatedDates { get; set; } = new();
    public List<string> FollowUps { get; set; } = new();
    public bool SuggestNotebookLm { get; set; }
    public QuotaStatusDto? Quota { get; set; }
}

public sealed class EmailSignatureItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string TextBody { get; set; } = "";
    public string HtmlBody { get; set; } = "";
    public string ImagePath { get; set; } = "";
}

public sealed class EmailAttachmentDto
{
    public int Index { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Extension { get; set; } = "";
    public long SizeBytes { get; set; }
}

public sealed class EmailMessageDto
{
    public string Uid { get; set; } = "";
    public string FolderKey { get; set; } = "inbox";
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public string ToDisplay { get; set; } = "";
    public string Subject { get; set; } = "";
    public string DateDisplay { get; set; } = "";
    public string DateIso { get; set; } = "";
    public string Preview { get; set; } = "";
    public string BodyText { get; set; } = "";
    public string HtmlBody { get; set; } = "";
    public string Category { get; set; } = "Genel";
    public bool IsUnread { get; set; }
    public string MessageId { get; set; } = "";
    public List<EmailAttachmentDto> Attachments { get; set; } = new();
}

public sealed class EmailDraftDto
{
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string Category { get; set; } = "Genel";
    public string ModeLabel { get; set; } = "";
    public List<CitationDto> Citations { get; set; } = new();
    public QuotaStatusDto? Quota { get; set; }
}

public sealed class SearchResultDto
{
    public string Kind { get; set; } = "document";
    public string DocId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Category { get; set; } = "";
    public string FileType { get; set; } = "";
    public string Snippet { get; set; } = "";
    public int Page { get; set; } = 1;
    public string Heading { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public bool IsUserAdded { get; set; }
    public double Score { get; set; }
}

public sealed class ImportResultDto
{
    public bool Success { get; set; }
    public int ImportedCount { get; set; }
    public int SkippedCount { get; set; }
    public int TotalChunksAdded { get; set; }
    public List<string> ImportedTitles { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}
