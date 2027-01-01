using System.Text.Json;
using System.Text.Json.Serialization;
using ComposeWellness.Configuration;
using ComposeWellness.Models;
using ComposeWellness.Services;
using ComposeWellness.Web;

// The root self-update helper runs "ComposeWellness --version" to learn the installed version
// without talking to the web service, which may be stopped at that point.
var applicationVersion = ApplicationVersion.FromAssembly();
if (args.Contains("--version"))
{
    Console.WriteLine(applicationVersion.Text);
    return;
}

var builder = WebApplication.CreateBuilder(args);

// Listen on localhost only unless ASPNETCORE_URLS, a "Urls" setting or --Urls says otherwise.
// The default is deliberately not in appsettings.json: a value there would take precedence over
// the ASPNETCORE_URLS environment variable that the systemd drop-in uses.
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
{
    builder.WebHost.UseUrls("http://127.0.0.1:5000");
}

builder.Services.AddOptions<ComposeWellnessOptions>()
    .Bind(builder.Configuration.GetSection(ComposeWellnessOptions.SectionName))
    .Validate(o => Path.IsPathRooted(o.RootDirectory), "ComposeWellness:RootDirectory must be an absolute path.")
    .Validate(o => o.MaxLogLines > 0, "ComposeWellness:MaxLogLines must be greater than zero.")
    .Validate(o => o.RetainedLogFiles >= 0, "ComposeWellness:RetainedLogFiles must not be negative.")
    .Validate(o => ComposeWellnessOptions.IsValidRepository(o.UpdateRepository), "ComposeWellness:UpdateRepository must be empty or \"owner/repo\".")
    .Validate(o => o.CleanupAgeDays is >= 1 and <= 3650, "CleanupAgeDays must be 1–3650.")
    .Validate(o => Path.IsPathFullyQualified(o.DiskPath), "DiskPath must be absolute.")
    .Validate(o => o.DiskWarningPercent > 0 && o.DiskWarningPercent < o.DiskCriticalPercent &&
        o.DiskCriticalPercent <= 100, "Disk thresholds must satisfy 0 < warning < critical <= 100.")
    .ValidateOnStart();

builder.Services.AddSingleton<DiskMaintenance>();
builder.Services.AddSingleton<HostInformation>();

builder.Services.AddSingleton<IRootDirectoryProvider, RootDirectoryProvider>();
builder.Services.AddSingleton<IProcessRunner, ProcessRunner>();
builder.Services.AddSingleton<IStackDiscoveryService, StackDiscoveryService>();
builder.Services.AddSingleton<IStackUpdateService, StackUpdateService>();
builder.Services.AddSingleton<IUpdateLogArchive, UpdateLogArchive>();
builder.Services.AddSingleton<UpdateCoordinator>();

builder.Services.AddSingleton(applicationVersion);
builder.Services.AddSingleton<ISelfUpdateTrigger, SelfUpdateTrigger>();
// One instance serves both as the hosted service and as the read model for the API.
builder.Services.AddSingleton(sp => new ReleaseChecker(
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ComposeWellnessOptions>>(),
    applicationVersion,
    new HttpClient { Timeout = TimeSpan.FromSeconds(15) },
    sp.GetRequiredService<ILogger<ReleaseChecker>>()));
builder.Services.AddSingleton<IReleaseChecker>(sp => sp.GetRequiredService<ReleaseChecker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<ReleaseChecker>());

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

var app = builder.Build();

var coordinator = app.Services.GetRequiredService<UpdateCoordinator>();
var rootDirectory = app.Services.GetRequiredService<IRootDirectoryProvider>();

// A running update is cancelled on shutdown so child processes do not outlive the service.
app.Lifetime.ApplicationStopping.Register(coordinator.CancelRunningUpdate);

app.Lifetime.ApplicationStarted.Register(() =>
{
    app.Logger.LogInformation("Docker root directory: {RootDirectory}", rootDirectory.Current);
    if (!Directory.Exists(rootDirectory.Current))
    {
        app.Logger.LogWarning("Docker root directory {RootDirectory} does not exist. Updates will fail until it does.", rootDirectory.Current);
    }
});

app.UseDefaultFiles();
// After a self-update the page reloads itself; without this header the browser could keep the
// previous release's scripts and styles for days. ETags are still sent, so unchanged files cost
// one 304 round trip on a localhost connection.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
});

var api = app.MapGroup("/api");

// The custom header cannot be attached by a plain cross-site form post or a no-cors fetch, so
// requiring it on every state-changing request stops other websites open in the same browser
// from triggering actions (CSRF).
static bool HasRequestHeader(HttpRequest request) => request.Headers["X-Requested-With"] == "ComposeWellness";
static IResult MissingHeader() => Results.Json(new { error = "Missing X-Requested-With: ComposeWellness header." }, statusCode: StatusCodes.Status403Forbidden);

api.MapGet("/system-info", (HostInformation host, CancellationToken token) => host.ReadAsync(token));

api.MapGet("/preferences", (DiskMaintenance disk) => new
{
    settings = disk.Settings,
    mounts = disk.Mounts(),
    targetsAllowed = disk.TargetsAllowed
});

api.MapPut("/preferences", (HttpRequest request, DiskMaintenance disk, DashboardSettings settings) =>
{
    if (!HasRequestHeader(request)) return MissingHeader();
    if (settings.Validate() is { } error) return Results.BadRequest(new { error });
    if (!disk.TargetsAllowed && (settings.PruneImages || settings.PruneBuildCache || settings.AutoCleanup))
        return Results.BadRequest(new { error = "Cleanup is disabled on this host." });
    if (!disk.Mounts().Contains(settings.DiskPath))
        return Results.BadRequest(new { error = "Select a mounted filesystem." });
    try
    {
        if (!coordinator.TrySaveSettings(settings))
            return Results.Conflict(new { error = "Wait for the running operation to finish." });
        return Results.Ok(settings);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        app.Logger.LogError(ex, "Saving dashboard preferences failed.");
        return Results.Json(new { error = "Cannot save settings. Check disk space and permissions." }, statusCode: 500);
    }
});

api.MapPost("/cleanup", (HttpRequest request, DashboardSettings settings) =>
{
    if (!HasRequestHeader(request)) return MissingHeader();
    // Require the exact policy the operator saw when confirming the cleanup.
    return coordinator.TryStartUpdate(cleanup: settings)
        ? Results.Accepted("/api/status", coordinator.GetStatus())
        : Results.Conflict(new { error = "Busy, cleanup disabled or settings changed. Reopen Settings and retry." });
});

api.MapPost("/check-release", (HttpRequest request, IReleaseChecker releases) =>
{
    if (!HasRequestHeader(request)) return MissingHeader();
    return Results.Ok(new { checking = releases.RequestCheckIfStale(TimeSpan.Zero) });
});

api.MapGet("/disk", (DiskMaintenance disk) => disk.Read());
api.MapGet("/status", () => coordinator.GetStatus());

// Without a query string every stack folder is updated. With ?stack=<name> only that folder is,
// and only if discovery currently lists it as a stack: the browser can name a folder, never a path.
api.MapPost("/update", (HttpRequest request, string? stack, IStackDiscoveryService discovery) =>
{
    if (!HasRequestHeader(request))
    {
        return MissingHeader();
    }

    if (stack is not null)
    {
        bool known;
        try
        {
            known = discovery.DiscoverStacks().Any(s => s.Kind != StackKind.None && string.Equals(s.Name, stack, StringComparison.Ordinal));
        }
        catch (DirectoryNotFoundException)
        {
            known = false;
        }

        if (!known)
        {
            return Results.NotFound(new { error = $"No stack folder named '{stack}' was found." });
        }
    }

    return coordinator.TryStartUpdate(stack)
        ? Results.Accepted("/api/status", coordinator.GetStatus())
        : Results.Conflict(new { error = "An update is already running." });
});

api.MapGet("/log", (long? after) => new { entries = coordinator.GetLog(after ?? 0) });

api.MapGet("/events", (HttpContext context, long? after, Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json) =>
    EventStream.WriteAsync(context, coordinator, after, json.Value.SerializerOptions));

// Preview of what "Update All" would process right now: directories with an update.sh or a
// Compose file. Whether a stack is stopped is only known once Docker is asked during the update.
api.MapGet("/stacks", (IStackDiscoveryService discovery) =>
{
    try
    {
        var stacks = discovery.DiscoverStacks()
            .Where(s => s.Kind != StackKind.None)
            .Select(s => new { s.Name, s.Kind, s.ComposeFile });
        return Results.Ok(new { rootDirectory = discovery.RootDirectory, stacks, error = (string?)null });
    }
    catch (DirectoryNotFoundException ex)
    {
        return Results.Ok(new { rootDirectory = discovery.RootDirectory, stacks = Array.Empty<object>(), error = ex.Message });
    }
});

api.MapGet("/settings", (IReleaseChecker releases, ISelfUpdateTrigger selfUpdate, DiskMaintenance disk) => new
{
    rootDirectory = rootDirectory.Current,
    configuredRootDirectory = rootDirectory.Configured,
    canChangeRootDirectory = rootDirectory.CanChange,
    version = applicationVersion.Text,
    updateRepository = releases.Repository,
    latestVersion = releases.LatestVersion?.ToString(),
    releaseUrl = releases.ReleaseUrl,
    updateAvailable = releases.UpdateAvailable,
    selfUpdateSupported = selfUpdate.Enabled,
    canSelfUpdate = selfUpdate.Enabled && disk.Settings.AllowSelfUpdate,
    // Why the most recent release check failed, or null. Shown so a missing update notice can be explained.
    updateCheckError = releases.LastError,
    // Reading the settings also refreshes a stale release check in the background, so a page
    // opened minutes after a release shows the update without waiting for the 6 hour timer.
    checking = releases.RequestCheckIfStale(TimeSpan.FromMinutes(10)),
});

// Asks the root-owned helper unit to upgrade Compose Wellness to the latest release. The browser
// cannot choose what gets installed; it can only ask, and only when a newer release is known.
api.MapPost("/self-update", async (HttpRequest request, IReleaseChecker releases, ISelfUpdateTrigger selfUpdate, DiskMaintenance disk, CancellationToken cancellationToken) =>
{
    if (!HasRequestHeader(request))
    {
        return MissingHeader();
    }

    if (!selfUpdate.Enabled || !disk.Settings.AllowSelfUpdate)
    {
        return Results.Json(new { error = "Self-update is disabled." }, statusCode: StatusCodes.Status403Forbidden);
    }

    if (coordinator.GetStatus().State == UpdateState.Running)
    {
        return Results.Conflict(new { error = "Wait for the running update to finish." });
    }

    if (!releases.UpdateAvailable)
    {
        return Results.Conflict(new { error = "No newer version is known." });
    }

    try
    {
        await selfUpdate.RequestAsync(cancellationToken);
        app.Logger.LogInformation("Self-update to {Version} requested from the web UI.", releases.LatestVersion);
        return Results.Accepted((string?)null, new { latestVersion = releases.LatestVersion!.ToString() });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        app.Logger.LogError(ex, "Could not write the self-update trigger file.");
        return Results.Json(new { error = $"The update could not be requested: {ex.Message}" }, statusCode: StatusCodes.Status500InternalServerError);
    }
});

api.MapPut("/settings/auto-cleanup", (HttpRequest request, CleanupChange change, DiskMaintenance disk) =>
{
    if (!HasRequestHeader(request)) return MissingHeader();
    if (change.Enabled is not bool enabled)
        return Results.BadRequest(new { error = "Specify enabled as true or false." });
    if (enabled && !disk.Available)
        return Results.Conflict(new { error = "Both cleanup targets are disabled by configuration." });

    try
    {
        if (!coordinator.TrySetCleanup(enabled))
            return Results.Conflict(new { error = "Wait for the running update to finish." });
        app.Logger.LogInformation("Automatic cleanup set to {Enabled} from the web UI.", enabled);
        return Results.Ok(new { enabled });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        app.Logger.LogError(ex, "Could not save automatic cleanup preference.");
        return Results.Json(new { error = "Cannot save cleanup settings. Check disk space and permissions." },
            statusCode: StatusCodes.Status500InternalServerError);
    }
});

api.MapPut("/settings/root-directory", async (HttpRequest request, RootDirectoryChange change, CancellationToken cancellationToken) =>
{
    if (!HasRequestHeader(request))
    {
        return MissingHeader();
    }

    if (coordinator.GetStatus().State == UpdateState.Running)
    {
        return Results.Conflict(new { error = "The root directory cannot be changed while an update is running." });
    }

    try
    {
        await rootDirectory.SetAsync(change.RootDirectory ?? string.Empty, cancellationToken);
        return Results.Ok(new { rootDirectory = rootDirectory.Current });
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (InvalidOperationException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status403Forbidden);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        // Typically a data directory the service user cannot write to, for example a manual install
        // that did not set ComposeWellness:DataDirectory.
        app.Logger.LogError(ex, "Could not save settings.");
        return Results.Json(new { error = $"The new folder could not be saved: {ex.Message}" }, statusCode: StatusCodes.Status500InternalServerError);
    }
});

app.Run();

internal sealed record CleanupChange(bool? Enabled);

/// <summary>Request body for changing the root directory.</summary>
internal sealed record RootDirectoryChange(string? RootDirectory);
