using System.Text.Json;
using System.Text.RegularExpressions;
using ComposeWellness.Configuration;

namespace ComposeWellness.Services;

public sealed record CleanupReport(DateTimeOffset FinishedAt, bool Success, string? Images, string? Cache)
{
    // Keep Docker's units and report each target separately. An unknown format is not zero.
    internal static string? Total(string output)
    {
        foreach (var line in output.Split('\n').Reverse())
        {
            var match = Regex.Match(line.Trim(), @"^Total(?: reclaimed space)?:\s*([0-9.]+\s*[KMGTPE]?i?B)$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (match.Success) return match.Groups[1].Value;
        }
        return null;
    }

    internal long? ReclaimedBytes(bool includeImages, bool includeCache)
    {
        if (!Success) return null;
        var images = includeImages ? Bytes(Images) : 0L;
        var cache = includeCache ? Bytes(Cache) : 0L;
        if (images is null || cache is null || images > long.MaxValue - cache) return null;
        return images + cache;
    }

    private static long? Bytes(string? value)
    {
        if (value is null) return null;
        var match = Regex.Match(value, @"^(\d+(?:\.\d+)?)\s*([KMGTPE]?)(i?)B$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || !double.TryParse(match.Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture, out var number)) return null;

        var prefix = match.Groups[2].Value.ToUpperInvariant();
        var exponent = prefix.Length == 0 ? 0 : "KMGTPE".IndexOf(prefix, StringComparison.Ordinal) + 1;
        var bytes = number * Math.Pow(match.Groups[3].Length == 0 ? 1000 : 1024, exponent);
        return bytes < long.MaxValue ? (long)Math.Round(bytes) : null;
    }

    private static string ReportPath(ComposeWellnessOptions options) =>
        Path.Combine(Path.GetDirectoryName(DashboardSettings.FilePath(options))!, "last-automatic-cleanup.json");

    internal static CleanupReport? Load(ComposeWellnessOptions options)
    {
        try
        {
            var path = ReportPath(options);
            return File.Exists(path) ? JsonSerializer.Deserialize<CleanupReport>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void Save(ComposeWellnessOptions options, IUpdateLog log)
    {
        try
        {
            var path = ReportPath(options);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.App("Warning: could not save the last automatic cleanup report.");
        }
    }
}
