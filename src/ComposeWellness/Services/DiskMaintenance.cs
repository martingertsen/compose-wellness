using ComposeWellness.Configuration;
using Microsoft.Extensions.Options;

namespace ComposeWellness.Services;

public sealed record DiskStatus(string Path, long? FreeBytes, int? UsedPercent, string Level, bool CleanupEnabled, bool CleanupAvailable, bool ShowHostDisk);

public sealed class DiskMaintenance(IOptions<ComposeWellnessOptions> options, IProcessRunner runner)
{
    private volatile DashboardSettings _settings = DashboardSettings.Load(options.Value).Apply(options.Value);
    public DashboardSettings Settings => _settings;
    private volatile CleanupReport? _lastAutomatic = CleanupReport.Load(options.Value);
    public CleanupReport? LastAutomatic => _lastAutomatic;
    public bool TargetsAllowed => options.Value.PruneImages || options.Value.PruneBuildCache;
    public bool Available => TargetsAllowed && (_settings.PruneImages || _settings.PruneBuildCache);
    internal bool Enabled => Available && _settings.AutoCleanup;

    public string[] Mounts() => DriveInfo.GetDrives().Select(d => d.Name)
        .Where(p => !p.StartsWith("/proc") && !p.StartsWith("/sys") && !p.StartsWith("/dev")
            && !p.StartsWith("/run/") && !p.Contains("/overlay") && !p.StartsWith("/var/lib/docker/containers/"))
        .Append(options.Value.DiskPath).Distinct().Order().ToArray();

    internal void SavePreference(DashboardSettings settings)
    {
        var path = DashboardSettings.FilePath(options.Value);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", System.Text.Json.JsonSerializer.Serialize(settings));
        File.Move(path + ".tmp", path, overwrite: true);
        _settings = settings.Apply(options.Value);
    }

    public DiskStatus Read()
    {
        try
        {
            var drive = new DriveInfo(_settings.DiskPath);
            return Measure(drive.TotalSize, drive.TotalFreeSpace, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Unknown();
        }
    }

    private DiskStatus Unknown() => new(_settings.DiskPath, null, null, "unknown", Enabled, Available, _settings.ShowHostDisk);

    internal DiskStatus Measure(long total, long free, long available)
    {
        // Like df, exclude blocks reserved for root from usable capacity.
        var used = Math.Max(0, total - free);
        if (total <= 0 || used + available <= 0) return Unknown();
        var percent = (int)Math.Ceiling(100m * used / (used + available));
        var level = percent >= _settings.DiskCriticalPercent ? "critical"
            : percent >= _settings.DiskWarningPercent ? "warning" : "normal";
        return new(_settings.DiskPath, available, percent, level, Enabled, Available, _settings.ShowHostDisk);
    }

    internal static void Check(DiskStatus disk, IUpdateLog log)
    {
        if (disk.FreeBytes is not long free)
        {
            log.App($"Warning: cannot check disk space on {disk.Path}.");
            return;
        }

        log.App($"Disk {disk.Path} ({disk.Level}): {disk.UsedPercent}% used, {free / 1073741824d:F2} GiB available.");
        if (free == 0)
            throw new IOException($"No space available on {disk.Path}. Free space before retrying.");
    }

    public async Task<CleanupReport?> CleanupAsync(IUpdateLog log, CancellationToken token, bool manual = false)
    {
        if (!Available || (!manual && !Enabled)) return null;
        var success = true;
        string? images = null, cache = null;

        foreach (var target in new[] { "image", "builder" })
        {
            if (target == "image" ? !_settings.PruneImages : !_settings.PruneBuildCache) continue;
            token.ThrowIfCancellationRequested();
            var request = new ProcessRequest("docker",
                [target, "prune", "-f", "--filter", $"until={_settings.CleanupAgeDays * 24}h"],
                AppContext.BaseDirectory);
            log.App($"Cleanup: {request.DisplayCommand}");
            try
            {
                // Stream Docker's own reclaimed-space totals, including builder's Total line.
                var result = await runner.RunAsync(request, log.Process, token);
                if (target == "image") images = CleanupReport.Total(result.StandardOutput);
                else cache = CleanupReport.Total(result.StandardOutput);
                success &= result.ExitCode == 0;
                if (result.ExitCode != 0)
                    log.App($"Warning: {target} cleanup exited with code {result.ExitCode}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                success = false;
                log.App($"Warning: {target} cleanup failed: {ex.Message}");
            }
        }
        var report = new CleanupReport(DateTimeOffset.UtcNow, success, images, cache);
        if (!manual)
        {
            _lastAutomatic = report;
            report.Save(options.Value, log);
        }
        return report;
    }
}
