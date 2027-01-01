using System.Net;
using System.Net.Http.Json;
using ComposeWellness.Services;
using ComposeWellness.Tests.Fakes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ComposeWellness.Tests;

/// <summary>Exercises the HTTP surface through the real pipeline against an empty root directory.</summary>
public sealed class ApiTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly FakeReleaseChecker _releases = new();
    private readonly string _triggerFile;
    private readonly WebApplicationFactory<Program> _factory;

    public ApiTests()
    {
        _triggerFile = Path.Combine(_root.CreateDirectory("state"), "self-update.request");
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ComposeWellness:RootDirectory"] = _root.Path,
                ["ComposeWellness:LogDirectory"] = null,
                ["ComposeWellness:DataDirectory"] = _root.CreateDirectory("data"),
                ["ComposeWellness:AllowRootDirectoryChange"] = "true",
                // Never call GitHub from the tests; the fake below is what the endpoints see.
                ["ComposeWellness:UpdateRepository"] = "",
                ["ComposeWellness:SelfUpdateTriggerFile"] = _triggerFile,
            }));
            builder.ConfigureTestServices(services => services.AddSingleton<IReleaseChecker>(_releases));
        });
    }

    [Fact]
    public async Task Cleanup_switch_requires_header_and_persists_both_choices_across_restarts()
    {
        const string url = "/api/settings/auto-cleanup";
        using var client = _factory.CreateClient();
        Assert.False((await client.GetFromJsonAsync<DiskStatus>("/api/disk"))!.CleanupEnabled);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, new { enabled = true })).StatusCode);
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, new { })).StatusCode);

        foreach (var enabled in new[] { true, false })
        {
            (await client.PutAsJsonAsync(url, new { enabled })).EnsureSuccessStatusCode();
            Assert.Equal(enabled, (await client.GetFromJsonAsync<DiskStatus>("/api/disk"))!.CleanupEnabled);
            using var restarted = _factory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ComposeWellness:AutoCleanup"] = (!enabled).ToString() })));
            using var fresh = restarted.CreateClient();
            Assert.Equal(enabled, (await fresh.GetFromJsonAsync<DiskStatus>("/api/disk"))!.CleanupEnabled);
        }
    }

    [Fact]
    public async Task Failed_cleanup_save_preserves_previous_setting()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        Directory.CreateDirectory(Path.Combine(_root.Path, "data", "auto-cleanup.json.tmp"));
        var result = await client.PutAsJsonAsync("/api/settings/auto-cleanup", new { enabled = true });
        Assert.Equal(HttpStatusCode.InternalServerError, result.StatusCode);
        Assert.False((await client.GetFromJsonAsync<DiskStatus>("/api/disk"))!.CleanupEnabled);
    }

    [Fact]
    public async Task Preferences_migrate_legacy_choice_validate_and_survive_restart()
    {
        File.WriteAllText(Path.Combine(_root.CreateDirectory("data"), "auto-cleanup.json"), "true");
        using var client = _factory.CreateClient();
        var original = _factory.Services.GetRequiredService<DiskMaintenance>().Settings;
        Assert.True(original.AutoCleanup);
        var next = original with { CleanupAgeDays = 15, MaxLogLines = 100, RemoveOrphans = true };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync("/api/preferences", next)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/cleanup", original)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/check-release", null)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        foreach (var invalid in new[] { next with { DiskPath = "relative" }, next with { DiskWarningPercent = 90 },
            next with { CleanupAgeDays = 0 }, next with { RetainedLogFiles = -1 }, next with { MaxLogLines = 0 },
            next with { PruneImages = false, PruneBuildCache = false } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync("/api/preferences", invalid)).StatusCode);
        Assert.Equal(original, _factory.Services.GetRequiredService<DiskMaintenance>().Settings);
        (await client.PutAsJsonAsync("/api/preferences", next)).EnsureSuccessStatusCode();
        using var restart = _factory.WithWebHostBuilder(_ => { });
        Assert.Equal(next, restart.Services.GetRequiredService<DiskMaintenance>().Settings);
        (await client.PostAsync("/api/check-release", null)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(0, "finished")]
    [InlineData(1, "failed")]
    public async Task Manual_cleanup_uses_only_confirmed_targets_without_enabling_auto(int exitCode, string state)
    {
        var runner = new FakeProcessRunner().On("image prune", exitCode);
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IProcessRunner>(runner)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        var disk = factory.Services.GetRequiredService<DiskMaintenance>();
        var original = disk.Settings;
        var next = original with { PruneBuildCache = false, CleanupAgeDays = 3 };
        (await client.PutAsJsonAsync("/api/preferences", next)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/cleanup", original)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/cleanup", next)).StatusCode);
        await factory.Services.GetRequiredService<UpdateCoordinator>().CurrentRun!;
        Assert.Equal("docker image prune -f --filter until=72h", Assert.Single(runner.Requests).DisplayCommand);
        Assert.False(disk.Read().CleanupEnabled);
        var status = await client.GetStringAsync("/api/status");
        Assert.Contains("\"cleanupOnly\":true", status);
        Assert.Contains($"\"state\":\"{state}\"", status);
    }

    [Fact]
    public async Task Manual_cleanup_excludes_updates_and_settings_changes()
    {
        var runner = new BlockingProcessRunner();
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IProcessRunner>(runner)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        var settings = factory.Services.GetRequiredService<DiskMaintenance>().Settings;
        try
        {
            Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("/api/cleanup", settings)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/api/update", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/cleanup", settings)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync("/api/preferences", settings)).StatusCode);
        }
        finally { runner.Release(); }
        await factory.Services.GetRequiredService<UpdateCoordinator>().CurrentRun!;
    }

    [Fact]
    public async Task Disk_visibility_is_saved_without_disabling_measurement()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        Assert.True((await client.GetFromJsonAsync<DiskStatus>("/api/disk"))!.ShowHostDisk);
        var settings = _factory.Services.GetRequiredService<DiskMaintenance>().Settings;
        (await client.PutAsJsonAsync("/api/preferences", settings with { ShowHostDisk = false })).EnsureSuccessStatusCode();
        using var restart = _factory.WithWebHostBuilder(_ => { });
        using var fresh = restart.CreateClient();
        var status = await fresh.GetFromJsonAsync<DiskStatus>("/api/disk");
        Assert.False(status!.ShowHostDisk);
        Assert.NotNull(status.FreeBytes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task System_information_handles_missing_engine_and_reports_active_configuration(int exitCode)
    {
        var runner = new FakeProcessRunner().On("version --format", exitCode, "28.1.0\n")
            .On("compose version --short", 0, "2.35.0\n");
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IProcessRunner>(runner)));
        using var client = factory.CreateClient();
        var info = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/system-info");
        Assert.Equal(Environment.MachineName, info.GetProperty("hostname").GetString());
        Assert.Equal(exitCode == 0 ? "28.1.0" : null, info.GetProperty("dockerEngine").GetString());
        Assert.Equal("2.35.0", info.GetProperty("dockerCompose").GetString());
        Assert.Equal(_root.Path, info.GetProperty("rootDirectory").GetString());
        Assert.True(info.GetProperty("settings").GetProperty("showHostDisk").GetBoolean());
        Assert.Equal(2, runner.Requests.Count);
    }

    [Fact]
    public async Task Last_automatic_cleanup_survives_restart_and_manual_runs()
    {
        var runner = new FakeProcessRunner()
            .OnSequence("image prune", "Deleted Images:\nTotal reclaimed space: 123.5MB\n", "Total reclaimed space: 0B")
            .OnSequence("builder prune", "Total:\t1.2GiB\n", "Total: 0B");
        var options = Microsoft.Extensions.Options.Options.Create(new ComposeWellness.Configuration.ComposeWellnessOptions
        {
            AutoCleanup = true, DataDirectory = _root.Path
        });
        var disk = new DiskMaintenance(options, runner);
        Assert.Null(disk.LastAutomatic);
        Assert.True((await disk.CleanupAsync(new RecordingUpdateLog(), CancellationToken.None))?.Success);
        Assert.Equal("123.5MB", disk.LastAutomatic!.Images);
        Assert.Equal("1.2GiB", disk.LastAutomatic.Cache);
        Assert.True((await disk.CleanupAsync(new RecordingUpdateLog(), CancellationToken.None, manual: true))?.Success);
        Assert.Equal(disk.LastAutomatic, new DiskMaintenance(options, runner).LastAutomatic);
    }

    [Fact]
    public async Task Status_is_available_without_special_headers()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"state\":\"idle\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Static_files_are_served_with_a_no_cache_header()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/app.js");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoCache);
    }

    [Fact]
    public async Task Stacks_endpoint_lists_only_directories_the_update_will_process()
    {
        _root.CreateFile("webapp/compose.yml");
        _root.CreateFile("custom-app/update.sh");
        _root.CreateFile("backend/docker-compose.yaml");
        _root.CreateDirectory("misc-files");
        _root.CreateFile("_Archive/old/compose.yml");
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/stacks");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"name\":\"backend\",\"kind\":\"compose\",\"composeFile\":\"docker-compose.yaml\"", body);
        Assert.Contains("\"name\":\"custom-app\",\"kind\":\"customScript\"", body);
        Assert.Contains("\"name\":\"webapp\"", body);
        Assert.DoesNotContain("misc-files", body);
        Assert.DoesNotContain("_Archive", body);
        Assert.True(body.IndexOf("backend", StringComparison.Ordinal) < body.IndexOf("webapp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Changing_the_root_directory_persists_and_changes_the_stack_list()
    {
        _root.CreateFile("webapp/compose.yml");
        var other = new TempDirectory();
        other.CreateFile("proxy/compose.yml");
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var response = await client.PutAsJsonAsync("/api/settings/root-directory", new { rootDirectory = other.Path });
        var stacks = await client.GetStringAsync("/api/stacks");
        var settings = await client.GetStringAsync("/api/settings");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("proxy", stacks);
        Assert.DoesNotContain("webapp", stacks);
        Assert.Contains("\"canChangeRootDirectory\":true", settings);
        Assert.True(File.Exists(Path.Combine(_root.Path, "data", "settings.json")));
        other.Dispose();
    }

    [Fact]
    public async Task Settings_report_the_application_version()
    {
        using var client = _factory.CreateClient();

        var settings = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/settings");

        var version = settings.GetProperty("version").GetString();
        Assert.Matches(@"^\d+\.\d+\.\d+$", version);
    }

    [Fact]
    public async Task Changing_the_root_directory_to_a_missing_path_is_a_bad_request()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var response = await client.PutAsJsonAsync("/api/settings/root-directory", new { rootDirectory = Path.Combine(_root.Path, "nope") });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Changing_the_root_directory_requires_the_request_header()
    {
        using var client = _factory.CreateClient();

        var response = await client.PutAsJsonAsync("/api/settings/root-directory", new { rootDirectory = _root.Path });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Update_without_the_request_header_is_rejected()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostAsync("/api/update", content: null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/status")).StatusCode);
        Assert.Contains("\"state\":\"idle\"", await (await client.GetAsync("/api/status")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Update_with_the_request_header_is_accepted()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var response = await client.PostAsync("/api/update", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task Settings_report_update_information()
    {
        _releases.LatestVersion = new Version(9, 9, 9);
        _releases.ReleaseUrl = "https://example.test/release";
        _releases.UpdateAvailable = true;
        using var client = _factory.CreateClient();

        var settings = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/settings");

        Assert.Equal("owner/repo", settings.GetProperty("updateRepository").GetString());
        Assert.Equal("9.9.9", settings.GetProperty("latestVersion").GetString());
        Assert.Equal("https://example.test/release", settings.GetProperty("releaseUrl").GetString());
        Assert.True(settings.GetProperty("updateAvailable").GetBoolean());
        Assert.True(settings.GetProperty("canSelfUpdate").GetBoolean());
        Assert.False(settings.GetProperty("checking").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, settings.GetProperty("updateCheckError").ValueKind);
    }

    [Fact]
    public async Task Self_update_requires_the_request_header()
    {
        _releases.UpdateAvailable = true;
        using var client = _factory.CreateClient();

        var response = await client.PostAsync("/api/self-update", content: null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(File.Exists(_triggerFile));
    }

    [Fact]
    public async Task Self_update_without_a_newer_version_is_a_conflict()
    {
        _releases.UpdateAvailable = false;
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var response = await client.PostAsync("/api/self-update", content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("No newer version", await response.Content.ReadAsStringAsync());
        Assert.False(File.Exists(_triggerFile));
    }

    [Fact]
    public async Task Self_update_writes_the_trigger_file()
    {
        _releases.LatestVersion = new Version(9, 9, 9);
        _releases.UpdateAvailable = true;
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var response = await client.PostAsync("/api/self-update", content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Contains("\"latestVersion\":\"9.9.9\"", await response.Content.ReadAsStringAsync());
        Assert.True(File.Exists(_triggerFile));
    }

    [Fact]
    public async Task Single_stack_update_of_an_unknown_folder_is_not_found()
    {
        _root.CreateFile("webapp/compose.yml");
        _root.CreateDirectory("misc-files");
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var unknown = await client.PostAsync("/api/update?stack=nope", content: null);
        var notAStack = await client.PostAsync("/api/update?stack=misc-files", content: null);
        var traversal = await client.PostAsync("/api/update?stack=..%2Fetc", content: null);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, notAStack.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);
        Assert.Contains("\"state\":\"idle\"", await client.GetStringAsync("/api/status"));
    }

    [Fact]
    public async Task Single_stack_update_runs_only_the_named_folder()
    {
        _root.CreateFile("backend/compose.yml");
        _root.CreateFile("webapp/compose.yml");
        // "ps -q --status running" returns nothing, so the stack is skipped as stopped: enough to
        // prove which folders the run touched without starting Docker.
        var runner = new FakeProcessRunner().On("ps", 0, "");
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IProcessRunner>(runner)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var response = await client.PostAsync("/api/update?stack=webapp", content: null);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        await factory.Services.GetRequiredService<UpdateCoordinator>().CurrentRun!;

        var status = await client.GetStringAsync("/api/status");
        Assert.Contains("\"name\":\"webapp\"", status);
        Assert.DoesNotContain("\"name\":\"backend\"", status);
        Assert.All(runner.Requests, r => Assert.EndsWith("webapp", r.WorkingDirectory));
    }

    [Fact]
    public async Task Self_update_is_a_conflict_while_an_update_runs()
    {
        _root.CreateFile("webapp/compose.yml");
        _releases.UpdateAvailable = true;
        _releases.LatestVersion = new Version(9, 9, 9);
        var blockingRunner = new BlockingProcessRunner();
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IProcessRunner>(blockingRunner)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var updateResponse = await client.PostAsync("/api/update", content: null);
        Assert.Equal(HttpStatusCode.Accepted, updateResponse.StatusCode);

        // The update starts on a background task, so give it a short moment to actually reach the
        // "running" state before asserting the interlock against it.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        string status;
        do
        {
            status = await client.GetStringAsync("/api/status");
            if (status.Contains("\"state\":\"running\"", StringComparison.Ordinal))
            {
                break;
            }

            await Task.Delay(20);
        } while (DateTime.UtcNow < deadline);
        Assert.Contains("\"state\":\"running\"", status);

        var selfUpdateResponse = await client.PostAsync("/api/self-update", content: null);
        var body = await selfUpdateResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, selfUpdateResponse.StatusCode);
        Assert.Contains("Wait for the running update", body);
        Assert.False(File.Exists(_triggerFile));

        // Let the blocked update finish so the host can shut down cleanly at the end of the test.
        blockingRunner.Release();
        var coordinator = factory.Services.GetRequiredService<UpdateCoordinator>();
        if (coordinator.CurrentRun is { } run)
        {
            await run;
        }
    }

    [Fact]
    public async Task Self_update_preference_survives_restart_and_can_be_reenabled()
    {
        _releases.UpdateAvailable = true;
        _releases.LatestVersion = new Version(9, 0, 0);
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        var settings = _factory.Services.GetRequiredService<DiskMaintenance>().Settings;
        Assert.True(settings.AllowSelfUpdate);
        (await client.PutAsJsonAsync("/api/preferences", settings with { AllowSelfUpdate = false })).EnsureSuccessStatusCode();

        using var restart = _factory.WithWebHostBuilder(_ => { });
        using var fresh = restart.CreateClient();
        fresh.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");
        var info = await fresh.GetStringAsync("/api/settings");
        Assert.Contains("\"selfUpdateSupported\":true", info);
        Assert.Contains("\"canSelfUpdate\":false", info);
        Assert.Contains("\"updateAvailable\":true", info);
        Assert.Equal(HttpStatusCode.Forbidden, (await fresh.PostAsync("/api/self-update", null)).StatusCode);
        Assert.False(File.Exists(_triggerFile));

        (await fresh.PutAsJsonAsync("/api/preferences", settings)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Accepted, (await fresh.PostAsync("/api/self-update", null)).StatusCode);
        Assert.True(File.Exists(_triggerFile));
    }

    [Fact]
    public void Older_preferences_keep_existing_values_and_allow_self_update()
    {
        var options = new ComposeWellness.Configuration.ComposeWellnessOptions { DataDirectory = _root.Path };
        var old = System.Text.Json.JsonSerializer.SerializeToNode(DashboardSettings.Load(options) with { CleanupAgeDays = 17 })!.AsObject();
        old.Remove("AllowSelfUpdate");
        old.Remove("ShowHostDisk");
        File.WriteAllText(DashboardSettings.FilePath(options), old.ToJsonString());
        var loaded = DashboardSettings.Load(options);
        Assert.True(loaded.AllowSelfUpdate);
        Assert.True(loaded.ShowHostDisk);
        Assert.Equal(17, loaded.CleanupAgeDays);
    }

    [Fact]
    public async Task Self_update_is_forbidden_when_disabled()
    {
        _releases.UpdateAvailable = true;
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ComposeWellness:AllowSelfUpdate"] = "false",
            })));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Requested-With", "ComposeWellness");

        var response = await client.PostAsync("/api/self-update", content: null);
        var settings = await client.GetStringAsync("/api/settings");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("\"canSelfUpdate\":false", settings);
        Assert.False(File.Exists(_triggerFile));
    }

    public void Dispose()
    {
        _factory.Dispose();
        _root.Dispose();
    }
}
