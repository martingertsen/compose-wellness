using System.Text.Json;
using System.Text.Json.Serialization;
using ComposeWellness.Configuration;

namespace ComposeWellness.Services;

public sealed record DashboardSettings(
    [property: JsonRequired] bool RemoveOrphans,
    [property: JsonRequired] bool AutoCleanup,
    [property: JsonRequired] bool PruneImages,
    [property: JsonRequired] bool PruneBuildCache,
    [property: JsonRequired] int CleanupAgeDays,
    [property: JsonRequired] string DiskPath,
    [property: JsonRequired] int DiskWarningPercent,
    [property: JsonRequired] int DiskCriticalPercent,
    [property: JsonRequired] int MaxLogLines,
    [property: JsonRequired] int RetainedLogFiles,
    bool AllowSelfUpdate = true,
    bool ShowHostDisk = true)
{
    internal string? Validate()
    {
        if (CleanupAgeDays is < 1 or > 3650) return "Choose an age from 1 to 3650 days.";
        if (AutoCleanup && !PruneImages && !PruneBuildCache) return "Select at least one cleanup target.";
        if (DiskWarningPercent < 1 || DiskWarningPercent >= DiskCriticalPercent || DiskCriticalPercent > 100)
            return "Warning must be below critical, between 1 and 100%.";
        if (MaxLogLines is < 1 or > 100000 || RetainedLogFiles is < 0 or > 1000)
            return "Choose 1–100000 live lines and 0–1000 archived files.";
        if (string.IsNullOrWhiteSpace(DiskPath) || !Path.IsPathFullyQualified(DiskPath))
            return "Select a filesystem.";
        return null;
    }

    internal static string FilePath(ComposeWellnessOptions o) =>
        Path.Combine(string.IsNullOrWhiteSpace(o.DataDirectory) ? AppContext.BaseDirectory : o.DataDirectory,
            "auto-cleanup.json");

    internal static DashboardSettings Load(ComposeWellnessOptions o)
    {
        var defaults = new DashboardSettings(o.RemoveOrphans, o.AutoCleanup, o.PruneImages, o.PruneBuildCache,
            o.CleanupAgeDays, o.DiskPath, o.DiskWarningPercent, o.DiskCriticalPercent, o.MaxLogLines, o.RetainedLogFiles);
        try
        {
            var json = File.ReadAllText(FilePath(o)).Trim();
            // v1.2.1 stored only a boolean.
            if (json is "true" or "false") return defaults with { AutoCleanup = json == "true" };
            var saved = JsonSerializer.Deserialize<DashboardSettings>(json);
            if (saved != null && saved.Validate() == null) return saved;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return defaults;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Do not enable pruning when the persisted choice is unreadable.
        }
        return defaults with { AutoCleanup = false };
    }

    // Existing stack and log services share this options instance. Apply only while idle.
    internal DashboardSettings Apply(ComposeWellnessOptions o)
    {
        // Keep host-level cleanup restrictions in effect after a configuration change.
        o.RemoveOrphans = RemoveOrphans;
        o.MaxLogLines = MaxLogLines;
        o.RetainedLogFiles = RetainedLogFiles;
        return o.PruneImages || o.PruneBuildCache
            ? this
            : this with { AutoCleanup = false, PruneImages = false, PruneBuildCache = false };
    }
}
