using System.Text.Json;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Claude;

public sealed record RateWindow(double UsedPercent, DateTimeOffset ResetsAt);

/// <summary>
/// Account-wide usage, mirroring the terminal status line: 5-hour and 7-day utilisation with reset
/// times, plus a projected end-of-week burn. Per-session token/context numbers live on the Session.
/// </summary>
public sealed class UsageService
{
    private const double WeekSeconds = 604800;
    private readonly AppPaths _paths;

    public UsageService(AppPaths paths)
    {
        _paths = paths;
        try
        {
            if (File.Exists(paths.UsageFile))
            {
                var snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(paths.UsageFile));
                if (snap is not null)
                {
                    FiveHour = snap.FiveHour;
                    SevenDay = snap.SevenDay;
                    UpdatedAt = snap.UpdatedAt;
                }
            }
        }
        catch { /* stale snapshot is optional */ }
    }

    public RateWindow? FiveHour { get; private set; }
    public RateWindow? SevenDay { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }
    public string? Warning { get; private set; }

    public event Action? Changed;

    /// <summary>Cost-weighted tokens: cache reads at 0.1×, cache writes at 1.25× (same as the status line).</summary>
    public static double Weighted(long input, long cacheCreation, long cacheRead, long output) =>
        input + 1.25 * cacheCreation + 0.1 * cacheRead + output;

    /// <summary>Projected % of the weekly limit used by reset time if the current pace holds.</summary>
    public double? BurnPercent
    {
        get
        {
            if (SevenDay is null) return null;
            var elapsed = WeekSeconds - (SevenDay.ResetsAt - DateTimeOffset.UtcNow).TotalSeconds;
            return elapsed > 60 ? SevenDay.UsedPercent * (WeekSeconds / elapsed) : null;
        }
    }

    public void ReportRateLimits(JsonElement info)
    {
        if (!info.TryGetProperty("unifiedWindows", out var w) || w.ValueKind != JsonValueKind.Object) return;
        var five = Read(w, "five_hour");
        var seven = Read(w, "seven_day");
        if (five is null && seven is null) return;
        FiveHour = five ?? FiveHour;
        SevenDay = seven ?? SevenDay;
        UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            File.WriteAllText(_paths.UsageFile, JsonSerializer.Serialize(new Snapshot(FiveHour, SevenDay, UpdatedAt)));
        }
        catch { /* non-critical */ }
        Changed?.Invoke();
    }

    public void ReportWarning(string? warning)
    {
        Warning = warning;
        Changed?.Invoke();
    }

    private static RateWindow? Read(JsonElement w, string name)
    {
        if (!w.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.Object) return null;
        if (!e.TryGetProperty("utilization", out var u) || u.ValueKind != JsonValueKind.Number) return null;
        var resets = e.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds(r.GetInt64())
            : DateTimeOffset.UtcNow;
        var pct = u.GetDouble();
        // utilization arrives as a 0–1 fraction
        return new RateWindow(pct <= 1.0 ? pct * 100 : pct, resets);
    }

    private sealed record Snapshot(RateWindow? FiveHour, RateWindow? SevenDay, DateTimeOffset? UpdatedAt);
}
