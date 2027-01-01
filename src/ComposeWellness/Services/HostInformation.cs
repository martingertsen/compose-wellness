using System.Runtime.InteropServices;
using ComposeWellness.Configuration;
using Microsoft.Extensions.Options;

namespace ComposeWellness.Services;

public sealed class HostInformation(IProcessRunner runner, IOptions<ComposeWellnessOptions> options,
    IRootDirectoryProvider folders, DiskMaintenance disk, ISelfUpdateTrigger trigger)
{
    private async Task<string?> VersionAsync(string[] arguments, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var result = await runner.RunAsync(new ProcessRequest("docker", arguments, AppContext.BaseDirectory),
                null, timeout.Token);
            return result.ExitCode == 0 ? result.StandardOutput.Trim() : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is ProcessStartException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<object> ReadAsync(CancellationToken token)
    {
        var engine = VersionAsync(["version", "--format", "{{.Server.Version}}"], token);
        var compose = VersionAsync(["compose", "version", "--short"], token);
        await Task.WhenAll(engine, compose);
        var config = options.Value;
        var settings = disk.Settings;
        // Only expose explicitly selected values, never environment variables or Docker inspect output.
        return new
        {
            hostname = Environment.MachineName,
            os = RuntimeInformation.OSDescription,
            architecture = RuntimeInformation.OSArchitecture.ToString(),
            uptimeSeconds = Environment.TickCount64 / 1000,
            dockerEngine = await engine,
            dockerCompose = await compose,
            rootDirectory = folders.Current,
            allowRootDirectoryChange = folders.CanChange,
            dataDirectory = Path.GetDirectoryName(DashboardSettings.FilePath(config)),
            config.LogDirectory,
            config.UpdateRepository,
            config.SelfUpdateTriggerFile,
            selfUpdateSupported = trigger.Enabled,
            selfUpdateEnabled = trigger.Enabled && settings.AllowSelfUpdate,
            cleanupEnabled = disk.Available && settings.AutoCleanup,
            settings,
            lastAutomaticCleanup = disk.LastAutomatic
        };
    }
}
