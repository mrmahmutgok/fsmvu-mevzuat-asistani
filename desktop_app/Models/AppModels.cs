using System.Text.Json.Serialization;

namespace FsmvuMevzuatAsistani.Models;

public sealed class CorpusBundle
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0.0";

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

    [JsonPropertyName("normLevel")]
    public string NormLevel { get; set; } = "";

    [JsonPropertyName("normWeight")]
    public double NormWeight { get; set; } = 0.85;

    [JsonPropertyName("validityStatus")]
    public string ValidityStatus { get; set; } = "Yürürlükte";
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

    [JsonPropertyName("normLevel")]
    public string NormLevel { get; set; } = "";

    [JsonPropertyName("normWeight")]
    public double NormWeight { get; set; } = 0.85;

    [JsonPropertyName("validityStatus")]
    public string ValidityStatus { get; set; } = "Yürürlükte";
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

public sealed class VerifiedFaqItem
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("category")]
    public string Category { get; set; } = "";

    [JsonPropertyName("levels")]
    public List<string> Levels { get; set; } = new();

    [JsonPropertyName("excludeKeywords")]
    public List<string> ExcludeKeywords { get; set; } = new();

    [JsonPropertyName("keywords")]
    public List<string> Keywords { get; set; } = new();

    [JsonPropertyName("question")]
    public string Question { get; set; } = "";

    [JsonPropertyName("answerMarkdown")]
    public string AnswerMarkdown { get; set; } = "";

    [JsonPropertyName("legalBasis")]
    public string LegalBasis { get; set; } = "";

    [JsonPropertyName("articleRef")]
    public string ArticleRef { get; set; } = "";

    [JsonPropertyName("docId")]
    public string DocId { get; set; } = "";

    [JsonPropertyName("followUps")]
    public List<string> FollowUps { get; set; } = new();
}

public sealed class AnnouncementItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string DateDisplay { get; set; } = "";
    public string DateIso { get; set; } = "";
    public string SourceBoard { get; set; } = "Öğrenci İşleri";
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

public sealed class StaffSignatureProfile
{
    public string FullName { get; set; } = "";
    public string Title { get; set; } = "Öğrenci İşleri Büro Görevlisi";
    public string Department { get; set; } = "Öğrenci İşleri Direktörlüğü";
    public string Campus { get; set; } = "Topkapı Yerleşkesi";
    public string Phone { get; set; } = "0212 521 81 00";
    public string Extension { get; set; } = "";
    public string Email { get; set; } = "";
    public bool UseParametricCorporateHtml { get; set; } = true;
    public bool UseImageSignature { get; set; } = false;
    public string ImageFileName { get; set; } = "";
}

public sealed class AppSettings
{
    // AI provider: "local" | "gemini" | "groq" | "openrouter"
    public string AiProvider { get; set; } = "gemini";
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string FallbackGeminiModel { get; set; } = "gemini-4-hydrogen";
    public bool ModelExplicitlyChosen { get; set; } = false;
    public string GroqModel { get; set; } = "openai/gpt-oss-120b";
    public string OpenRouterModel { get; set; } = "google/gemma-3-27b-it:free";
    public string EncryptedApiKey { get; set; } = "";
    public string SharedEncryptedApiKey { get; set; } = "";
    public List<string> SharedEncryptedApiKeyPool { get; set; } = new();

    // Google Workspace Internal OAuth 2.0 (@fsm.edu.tr — zero App Password!)
    public string EncryptedOAuthRefreshToken { get; set; } = "";
    public string EncryptedOAuthAccessToken { get; set; } = "";
    public string OAuthAccessTokenExpiresUtc { get; set; } = "";
    public string OAuthUserEmail { get; set; } = "";
    public string OAuthUserName { get; set; } = "";
    public string SharedDriveLastSyncAt { get; set; } = "";
    public string AppsScriptWebAppUrl { get; set; } = "";

    public StaffSignatureProfile StaffSignature { get; set; } = new();
    public bool HideSystemMailAlerts { get; set; } = true;

    // Announcements auto-sync & Locked GitHub Auto-Update
    public bool AutoSyncAnnouncements { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string GithubRepo { get; set; } = BuildConfig.LockedGithubRepo;

    // UI & Desktop behavior
    public string ThemeMode { get; set; } = "system"; // "system" | "light" | "dark"
    public bool ThemeExplicitlyChosen { get; set; } = false;
    public bool DarkMode { get; set; } = false;
    public string PerfMode { get; set; } = "standard"; // "standard" | "lite"
    public bool PerfModeExplicitlyChosen { get; set; } = false;
    public bool SidebarCollapsed { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool TrayBalloonShown { get; set; } = false;
}

public sealed class SettingsViewDto
{
    public string AiProvider { get; set; } = "gemini";
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public string FallbackGeminiModel { get; set; } = "gemini-4-hydrogen";
    public bool ModelExplicitlyChosen { get; set; } = false;
    public string GroqModel { get; set; } = "openai/gpt-oss-120b";
    public string OpenRouterModel { get; set; } = "google/gemma-3-27b-it:free";
    public bool HasApiKey { get; set; }
    public bool HasPersonalApiKey { get; set; }
    public bool HasSharedApiKey { get; set; }
    public string ApiKeyStatusLabel { get; set; } = "";
    public bool OAuthConnected { get; set; }
    public string OAuthUserEmail { get; set; } = "";
    public string OAuthUserName { get; set; } = "";
    public bool HasOAuthClientConfig { get; set; }
    public string SharedDriveLastSyncAt { get; set; } = "";
    public string ThemeMode { get; set; } = "system";
    public bool SystemPrefersDark { get; set; }
    public bool DarkMode { get; set; }
    public string PerfMode { get; set; } = "standard";
    public bool SidebarCollapsed { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool HideSystemMailAlerts { get; set; } = true;
    public StaffSignatureProfile StaffSignature { get; set; } = new();
    public bool AutoSyncAnnouncements { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public string GithubRepo { get; set; } = BuildConfig.LockedGithubRepo;
    public bool GithubRepoLocked { get; set; } = true;
    public string VisibleVersion { get; set; } = BuildConfig.VisibleVersion;
    public string BuildTimestampFormatted { get; set; } = BuildConfig.BuildTimestampFormatted;
    public string AuthorAttribution { get; set; } = BuildConfig.AuthorAttribution;
}

public sealed class UpdateManifestDto
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("buildTimestamp")]
    public long BuildTimestamp { get; set; }

    [JsonPropertyName("releaseDate")]
    public string ReleaseDate { get; set; } = "";

    [JsonPropertyName("downloadUrl")]
    public string DownloadUrl { get; set; } = "";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("signatureEd25519")]
    public string SignatureEd25519 { get; set; } = "";

    [JsonPropertyName("sizeBytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("releaseNotes")]
    public string ReleaseNotes { get; set; } = "";

    [JsonPropertyName("releasePageUrl")]
    public string ReleasePageUrl { get; set; } = "";
}

public sealed class UpdateCheckResultDto
{
    public bool CheckedOk { get; set; }
    public bool HasUpdate { get; set; }
    public string CurrentVersion { get; set; } = BuildConfig.VisibleVersion;
    public long CurrentBuildTimestamp { get; set; } = BuildConfig.BuildTimestampUtc;
    public string LatestVersion { get; set; } = "";
    public long LatestBuildTimestamp { get; set; }
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string SignatureEd25519 { get; set; } = "";
    public bool SignatureVerified { get; set; }
    public long SizeBytes { get; set; }
    public string ReleaseDate { get; set; } = "";
    public string ReleaseNotes { get; set; } = "";
    public string ReleasePageUrl { get; set; } = "";
    public string Repo { get; set; } = BuildConfig.LockedGithubRepo;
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

public sealed class StudentContextDto
{
    public string Level { get; set; } = "";           // Önlisans | Lisans | Tezli YL | Tezsiz YL | Doktora | Hazırlık
    public string EntryYear { get; set; } = "";       // 2019..2026
    public string AdmissionChannel { get; set; } = "";// YKS | DGS | Yatay Geçiş | Uluslararası-YÖS
    public string ScholarshipStatus { get; set; } = "";// Tam Burslu | %50 İndirimli | Ücretli | Engelli İndirimi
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
    public string FullText { get; set; } = "";
    public string NormLevel { get; set; } = "";
    public double NormWeight { get; set; } = 0.85;
    public string ValidityStatus { get; set; } = "Yürürlükte";
    public string RelativePath { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public bool IsUserAdded { get; set; }
    public bool IsAnnouncement { get; set; }
    public double Score { get; set; }
}

public sealed class ChatResponseDto
{
    public string AnswerMarkdown { get; set; } = "";
    public string MaskedAnswerMarkdown { get; set; } = "";
    public string ModeUsed { get; set; } = "local";
    public string ModeLabel { get; set; } = "";
    public string? FallbackNotice { get; set; }
    public bool IsSmallTalk { get; set; }
    public bool ServedFromCache { get; set; }
    public string CacheLabel { get; set; } = "";
    public string MaskedQueryPreview { get; set; } = "";
    public int MaskedItemCount { get; set; }
    public List<CitationDto> Citations { get; set; } = new();
    public List<CalendarEvent> RelatedDates { get; set; } = new();
    public List<string> FollowUps { get; set; } = new();
    public QuotaStatusDto? Quota { get; set; }
}

public sealed class EmailAttachmentDto
{
    public int Index { get; set; }
    public string AttachmentId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Extension { get; set; } = "";
    public long SizeBytes { get; set; }
    public bool IsInline { get; set; }
    public string ContentId { get; set; } = "";
}

public sealed class EmailMessageDto
{
    public string Uid { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public string ThreadIdHash { get; set; } = "";
    public string FolderKey { get; set; } = "inbox";
    public string FromName { get; set; } = "";
    public string FromAddress { get; set; } = "";
    public string ReplyToAddress { get; set; } = "";
    public string OriginalSenderAddress { get; set; } = "";
    public string SafeReplyRecipient { get; set; } = "";
    public string ForwardedSenderName { get; set; } = "";
    public string ForwardedPreview { get; set; } = "";
    public string SenderRole { get; set; } = "external"; // "student" | "staff" | "external"
    public bool IsInternalStaff { get; set; }
    public bool IsStudentSender { get; set; }
    public bool IsGroupForwarded { get; set; }
    public string GroupWarning { get; set; } = "";
    public bool IsSystemNotification { get; set; }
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
    public string LockStatus { get; set; } = "";
    public string LockedByName { get; set; } = "";
    public string LockedByEmail { get; set; } = "";
    public List<EmailAttachmentDto> Attachments { get; set; } = new();
}

public sealed class EmailDraftDto
{
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string MaskedPreview { get; set; } = "";
    public int MaskedItemCount { get; set; }
    public string SpreadsheetNotice { get; set; } = "";
    public string Category { get; set; } = "Genel";
    public string ModeLabel { get; set; } = "";
    public List<CitationDto> Citations { get; set; } = new();
    public QuotaStatusDto? Quota { get; set; }
}

public sealed class GmailDraftCreatedDto
{
    public bool Success { get; set; }
    public string DraftId { get; set; } = "";
    public string ThreadId { get; set; } = "";
    public string Recipient { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Message { get; set; } = "";
    public List<string> BlockedPlaceholders { get; set; } = new();
}

public sealed class StaffThreadLockDto
{
    public string ThreadIdHash { get; set; } = "";
    public string Status { get; set; } = "";
    public string StaffName { get; set; } = "";
    public string StaffEmail { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
}

public sealed class ThreadLockResultDto
{
    public bool Ok { get; set; }
    public bool Conflict { get; set; }
    public bool PermissionError { get; set; }
    public bool UsedAppsScriptFallback { get; set; }
    public string Status { get; set; } = ""; // "SELF_LOCKED" | "OTHER_LOCKED" | "DRAFTED" | "RELEASED" | "AUTH_WARNING"
    public string LockedByName { get; set; } = "";
    public string LockedByEmail { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class SharedDriveSyncResultDto
{
    public bool Success { get; set; }
    public bool TeamConfigLoaded { get; set; }
    public bool AnnouncementsLoaded { get; set; }
    public bool FaqCacheLoaded { get; set; }
    public bool CalendarLoaded { get; set; }
    public int AnnouncementsCount { get; set; }
    public int FaqCacheCount { get; set; }
    public int ActiveAlertsCount { get; set; }
    public string SyncedAt { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class CalendarAlertItem
{
    public string Title { get; set; } = "";
    public string DisplayDate { get; set; } = "";
    public string StartDate { get; set; } = "";
    public string Period { get; set; } = "";
    public int BusinessDaysLeft { get; set; }
    public string EbysDraftText { get; set; } = "";
}

public sealed class CalendarAlertsPayload
{
    public string UpdatedAt { get; set; } = "";
    public List<CalendarAlertItem> Alerts { get; set; } = new();
}

public sealed class CalculatorResultDto
{
    public string CalculatorName { get; set; } = "";
    public string VerdictBadge { get; set; } = ""; // "Uygun" | "Koşullu" | "Uygun Değil" | "Bilgi"
    public string SummaryTitle { get; set; } = "";
    public string ExplanationMarkdown { get; set; } = "";
    public string LegalBasis { get; set; } = "";
    public List<KeyValuePair<string, string>> Breakdown { get; set; } = new();
}

public sealed class SearchResultDto
{
    public string Kind { get; set; } = "document";
    public string DocId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Category { get; set; } = "";
    public string FileType { get; set; } = "";
    public string Snippet { get; set; } = "";
    public string FullText { get; set; } = "";
    public string NormLevel { get; set; } = "";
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
