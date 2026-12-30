using ComposeWellness.Configuration;
using Microsoft.Extensions.Options;

namespace ComposeWellness.Services;

public sealed record DiskStatus(string Path, long? FreeBytes, int? UsedPercent, string Level, bool CleanupEnabled);

public sealed class DiskMaintenance(IOptions<ComposeWellnessOptions> options, IProcessRunner runner)
{
    private readonly ComposeWellnessOptions _settings = options.Value;
    private bool Enabled => _settings.AutoCleanup && (_settings.PruneImages || _settings.PruneBuildCache);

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

    private DiskStatus Unknown() => new(_settings.DiskPath, null, null, "unknown", Enabled);

    internal DiskStatus Measure(long total, long free, long available)
    {
        // Like df, exclude blocks reserved for root from usable capacity.
        var used = Math.Max(0, total - free);
        if (total <= 0 || used + available <= 0) return Unknown();
        var percent = (int)Math.Ceiling(100m * used / (used + available));
        var level = percent >= _settings.DiskCriticalPercent ? "critical"
            : percent >= _settings.DiskWarningPercent ? "warning" : "normal";
        return new(_settings.DiskPath, available, percent, level, Enabled);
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

    public async Task CleanupAsync(IUpdateLog log, CancellationToken token)
    {
        if (!Enabled) return;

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
                if (result.ExitCode != 0)
                    log.App($"Warning: {target} cleanup exited with code {result.ExitCode}.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.App($"Warning: {target} cleanup failed: {ex.Message}");
            }
        }
    }
}
