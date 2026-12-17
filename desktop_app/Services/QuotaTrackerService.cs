using System.Text;
using System.Text.Json;
using FsmvuMevzuatAsistani.Models;

namespace FsmvuMevzuatAsistani.Services;

/// <summary>
/// Tracks local daily (RPD, resetting at midnight Pacific Time) and rolling 1-minute (RPM)
/// AI usage plus real token counts reported by Gemini usageMetadata.
/// </summary>
public sealed class QuotaTrackerService
{
    private sealed class QuotaStore
    {
        public string DayKeyPt { get; set; } = "";
        public int UsedToday { get; set; }
        public Dictionary<string, int> UsedTodayByModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public int LastPromptTokens { get; set; }
        public int LastOutputTokens { get; set; }
        public int TotalTokensToday { get; set; }
        public bool RateLimitedNow { get; set; }
        public List<long> RecentUtcTicks { get; set; } = new();
    }

    private readonly string _path;
    private readonly object _lock = new();
    private QuotaStore _store = new();

    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true };
    private static readonly TimeZoneInfo PacificTz = ResolvePacificTimeZone();

    public QuotaTrackerService(SettingsService settings)
    {
        _path = Path.Combine(settings.AppDataDir, "usage_quota.json");
        Load();
    }

    private static TimeZoneInfo ResolvePacificTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time"); }
        catch { return TimeZoneInfo.Utc; }
    }

    private static string GetCurrentPacificDayKey()
    {
        var ptNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PacificTz);
        return ptNow.ToString("yyyy-MM-dd");
    }

    private static string GetResetCountdownTurkish()
    {
        var ptNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PacificTz);
        var nextMidnight = ptNow.Date.AddDays(1);
        var diff = nextMidnight - ptNow;
        if (diff.TotalMinutes < 1) return "Az sonra sıfırlanır";
        return $"{(int)diff.TotalHours} sa {diff.Minutes} dk";
    }

    private static (int DailyLimit, int RpmLimit) GetLimitsForModel(string provider, string model)
    {
        var p = (provider ?? "local").ToLowerInvariant();
        var m = (model ?? "").ToLowerInvariant();

        if (p == "groq") return (1000, 30);
        if (p == "openrouter") return (200, 20);
        if (p == "ollama" || p == "local") return (99999, 999);

        // Gemini Free Tier interactive estimates
        if (m.Contains("hydrogen")) return (250, 10);
        if (m.Contains("3.8-flash") || m.Contains("3.6-flash")) return (350, 12);
        return (500, 15); // gemini-3.5-flash-lite / 3.1-flash-lite
    }

    private void Load()
    {
        lock (_lock)
        {
            try
            {
                if (File.Exists(_path))
                {
                    var json = File.ReadAllText(_path, Encoding.UTF8);
                    _store = JsonSerializer.Deserialize<QuotaStore>(json) ?? new QuotaStore();
                }
            }
            catch
            {
                _store = new QuotaStore();
            }
            EnsureDayRolloverLocked();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var json = JsonSerializer.Serialize(_store, WriteOpts);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { }
    }

    private void EnsureDayRolloverLocked()
    {
        var todayPt = GetCurrentPacificDayKey();
        if (_store.DayKeyPt != todayPt)
        {
            _store.DayKeyPt = todayPt;
            _store.UsedToday = 0;
            _store.UsedTodayByModel.Clear();
            _store.TotalTokensToday = 0;
            _store.LastPromptTokens = 0;
            _store.LastOutputTokens = 0;
            _store.RateLimitedNow = false;
            _store.RecentUtcTicks.Clear();
            SaveLocked();
        }
        var cutoff = DateTime.UtcNow.AddMinutes(-1).Ticks;
        _store.RecentUtcTicks.RemoveAll(t => t < cutoff);
    }

    public QuotaStatusDto RecordSuccess(string provider, string model, int promptTokens, int outputTokens)
    {
        lock (_lock)
        {
            EnsureDayRolloverLocked();
            _store.UsedToday++;
            var key = $"{provider}:{model}".ToLowerInvariant();
            _store.UsedTodayByModel.TryGetValue(key, out int modelCount);
            _store.UsedTodayByModel[key] = modelCount + 1;
            _store.LastPromptTokens = promptTokens;
            _store.LastOutputTokens = outputTokens;
            _store.TotalTokensToday += (promptTokens + outputTokens);
            _store.RateLimitedNow = false;
            _store.RecentUtcTicks.Add(DateTime.UtcNow.Ticks);
            SaveLocked();
            return BuildDtoLocked(provider, model);
        }
    }

    public QuotaStatusDto RecordRateLimit(string provider, string model)
    {
        lock (_lock)
        {
            EnsureDayRolloverLocked();
            _store.RateLimitedNow = true;
            SaveLocked();
            return BuildDtoLocked(provider, model);
        }
    }

    public QuotaStatusDto GetStatus(string provider, string model)
    {
        lock (_lock)
        {
            EnsureDayRolloverLocked();
            return BuildDtoLocked(provider, model);
        }
    }

    private QuotaStatusDto BuildDtoLocked(string provider, string model)
    {
        var (rpd, rpm) = GetLimitsForModel(provider, model);
        var key = $"{provider}:{model}".ToLowerInvariant();
        int modelUsed = _store.UsedTodayByModel.TryGetValue(key, out int mc) ? mc : 0;
        return new QuotaStatusDto
        {
            DayKeyPt = _store.DayKeyPt,
            UsedToday = modelUsed,
            DailyLimit = rpd,
            UsedLastMinute = _store.RecentUtcTicks.Count,
            RpmLimit = rpm,
            LastPromptTokens = _store.LastPromptTokens,
            LastOutputTokens = _store.LastOutputTokens,
            TotalTokensToday = _store.TotalTokensToday,
            RateLimitedNow = _store.RateLimitedNow,
            ResetCountdownText = GetResetCountdownTurkish(),
            ModelName = model
        };
    }
}
