using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.FieldLang.Api;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static FakeServer;

/// <summary>Behaviour that did not exist before the corrections, so it cannot run against older sources.</summary>
public static class EndpointRegressions
{
    [Regression("AUDIT-002", "a damaged configuration file is kept for inspection")]
    public static Task DamagedFileIsKept(FakeServer server)
    {
        server.Plugin.SaveConfiguration();
        File.WriteAllText(server.Plugin.ConfigurationFilePath, "<PluginConfiguration><TmdbApi");

        server.Restart();

        Expect.Equal("<PluginConfiguration><TmdbApi", File.ReadAllText(server.Plugin.ConfigurationFilePath + ".unreadable"), "kept file");
        return Task.CompletedTask;
    }

    [Regression("AUDIT-003", "a lock is still recognized after a stop between the item write and its record")]
    public static async Task LockSurvivesAbruptStop(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        var movie = server.AddMovie("Movie", 1, library);
        var snapshot = Directory.CreateTempSubdirectory("fieldlang-crash-");
        try
        {
            server.BeforeItemWrite = _ => CopyDirectory(server.ConfigurationDirectory, snapshot.FullName);
            await server.Sweep();
            server.BeforeItemWrite = null;
            CopyDirectory(snapshot.FullName, server.ConfigurationDirectory);
        }
        finally
        {
            snapshot.Delete(recursive: true);
        }

        server.Restart();
        server.SaveSettings(c => c.Libraries[0].Rules[0].Lock = false);
        await server.Sweep();

        Expect.True(!server.Stored(movie).LockedFields.Contains(MetadataField.Overview), "The plugin no longer recognizes its own lock");
    }

    [Regression("AUDIT-003", "the settings page does not receive or replace lock records")]
    public static async Task LockRecordsStayOnTheServer(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        server.AddMovie("Movie", 1, library);
        await server.Sweep();
        Expect.Equal(1, server.Config.FieldLocks.Count, "lock records after the sweep");

        Expect.True(!JsonSerializer.Serialize(server.Config).Contains("FieldLock", StringComparison.Ordinal), "The page receives lock records");
        server.SaveSettings(_ => { });

        Expect.Equal(1, server.Config.FieldLocks.Count, "lock records after saving settings");
        Expect.True(server.Config.FieldLockOwnershipTracked, "The marker was lost when saving settings");
    }

    [Regression("AUDIT-011", "a background preview returns the same result as a direct one")]
    public static async Task BackgroundPreviewCompletes(FakeServer server)
    {
        var movies = Titles(server, 3);
        using var job = CreateJob(server, CancellationToken.None);

        var progress = await Finish(server, job, Start(server, job).Id);

        Expect.Equal("Completed", progress.State, "state");
        Expect.Equal(3, progress.Processed, "finished items");
        var result = JsonSerializer.SerializeToElement(progress.Result);
        Expect.Equal(3, result.GetProperty("WouldChange").GetInt32(), "titles that would change");
        Expect.Equal(200, (await server.Approve(result.GetProperty("Token").GetString()!, movies[0])).Status, "approval with its token");
        Expect.Equal("Oryginał 1", server.Stored(movies[0]).Name, "approved title");
    }

    [Regression("AUDIT-011", "starting a running preview again does not start a second one")]
    public static async Task RunningPreviewIsReused(FakeServer server)
    {
        Titles(server, 2);
        using var release = new ManualResetEventSlim();
        server.Tmdb.Intercept = _ => { release.Wait(TimeSpan.FromSeconds(10)); return null; };
        using var job = CreateJob(server, CancellationToken.None);

        var first = Start(server, job);
        var second = Start(server, job);
        release.Set();
        await Finish(server, job, first.Id);

        Expect.Equal(first.Id, second.Id, "id of the running preview");
        Expect.Equal(2, server.Tmdb.Requests.Count, "requests");
        Expect.True(server.Controller.GetDryRunProgress("unknown", job).Result is NotFoundObjectResult, "An unknown id was accepted");
    }

    [Regression("AUDIT-011", "changed settings end a running preview with a reason")]
    public static async Task ChangedSettingsEndPreview(FakeServer server)
    {
        Titles(server, 3);
        Task? save = null;
        server.Tmdb.Intercept = _ =>
        {
            save ??= Task.Run(() => server.SaveSettings(c => c.TmdbApiKey = "another-key"));
            Thread.Sleep(50);
            return null;
        };
        using var job = CreateJob(server, CancellationToken.None);

        var progress = await Finish(server, job, Start(server, job).Id);
        await save!;

        Expect.Equal("Failed", progress.State, "state");
        Expect.True(progress.Message!.Contains("settings changed", StringComparison.Ordinal), progress.Message);
    }

    [Regression("AUDIT-011", "a running preview stops with the server")]
    public static async Task PreviewStopsWithTheServer(FakeServer server)
    {
        Titles(server, 50);
        using var stopping = new CancellationTokenSource();
        server.Tmdb.Intercept = _ => { stopping.Cancel(); return null; };
        using var job = CreateJob(server, stopping.Token);

        var progress = await Finish(server, job, Start(server, job).Id);

        Expect.Equal("Failed", progress.State, "state");
        Expect.True(server.Tmdb.Requests.Count <= 2, "The preview continued after the server began to stop");
        Expect.Equal(1, Gate.CurrentCount, "free gate after the stop");
    }

    [Regression("AUDIT-013", "a background preview names a rejected API key")]
    public static async Task BackgroundPreviewNamesRejectedKey(FakeServer server)
    {
        Titles(server, 2);
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        using var job = CreateJob(server, CancellationToken.None);

        var progress = await Finish(server, job, Start(server, job).Id);

        Expect.True(progress.Message!.Contains("API key", StringComparison.Ordinal), progress.Message);
    }

    [Regression("AUDIT-013", "a missing API key is logged once for each run")]
    public static async Task MissingKeyIsLoggedOnce(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        foreach (var n in Enumerable.Range(1, 5))
        {
            server.AddMovie("Movie " + n, n, library);
        }

        server.Config.TmdbApiKey = string.Empty;
        await server.Sweep();

        Expect.Equal(1, server.Log.Count(l => l.Level == LogLevel.Warning && l.Message.Contains("API key", StringComparison.Ordinal)), "warnings");
    }

    [Regression("AUDIT-014", "records of missing items are kept for a while and then removed")]
    public static async Task MissingItemsAreForgotten(FakeServer server)
    {
        var movies = await ManagedTitles(server, 2);
        server.Delete(movies[0]);

        await server.Sweep();
        Expect.True(server.Backup(movies[0])?.MissingSince is not null, "The missing item was not noticed");
        Expect.True(server.Backup(movies[1])?.MissingSince is null, "An existing item was marked as missing");

        server.Backup(movies[0])!.MissingSince = DateTime.UtcNow.AddDays(-31);
        await server.Sweep();
        Expect.True(server.Backup(movies[0]) is null, "The record of an item that is gone for 31 days was kept");
        Expect.True(server.Backup(movies[1]) is not null, "The record of an existing item was removed");
    }

    [Regression("AUDIT-014", "a long run is saved in between and leaves no small files behind")]
    public static async Task LongRunIsCheckpointed(FakeServer server)
    {
        const int Count = 520;
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        foreach (var n in Enumerable.Range(1, Count))
        {
            server.Tmdb[n].OriginalTitle = "Oryginał " + n;
            server.AddMovie("Title " + n, n, library);
        }

        await server.ApproveLibraries();
        server.Saves.Clear();
        await server.Sweep();

        var full = server.Saves.Count(s => s.File.Contains("Jellyfin.Plugin.FieldLang.xml", StringComparison.Ordinal));
        Expect.Equal(2, full, "saves of the whole configuration");
        Expect.Equal(0, Directory.EnumerateFiles(server.ConfigurationDirectory, "*", SearchOption.AllDirectories)
            .Count(f => Path.GetDirectoryName(f) != server.ConfigurationDirectory), "files left behind");
        server.Restart();
        Expect.Equal(Count, server.Config.OriginalTitleBackups.Count, "journal entries after a restart");
    }

    [Regression("AUDIT-022", "a suspended title can be resumed with the person's title as the new starting point")]
    public static async Task SuspendedTitleCanBeResumed(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.Edit(movie, item => item.Name = "Chosen by a person");
        await server.Sweep();
        var row = (await server.Preview()).Body.GetProperty("Items")[0];
        Expect.True(row.GetProperty("Suspended").GetBoolean(), "The preview does not show the suspension");

        var result = Read(await server.Controller.ResumeOriginalTitles(new() { ItemIds = new() { movie.ToString("N") } }, default));
        Expect.Equal(1, result.Body.GetProperty("Resumed").GetInt32(), "resumed titles");
        await server.Sweep();
        Expect.Equal("Oryginał 1", server.Stored(movie).Name, "title after resuming");

        await server.Rollback();
        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "title after the rollback");
        Expect.True(!server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback left the plugin's lock behind");
    }

    [Regression("AUDIT-022", "only suspended titles can be resumed")]
    public static async Task OnlySuspendedTitlesAreResumed(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];

        var result = Read(await server.Controller.ResumeOriginalTitles(new() { ItemIds = new() { movie.ToString("N") } }, default));

        Expect.Equal(0, result.Body.GetProperty("Resumed").GetInt32(), "resumed titles");
        Expect.Equal("Title 1", server.Backup(movie)!.OriginalName, "title a rollback restores");
    }

    private static OriginalTitlePreviewJob CreateJob(FakeServer server, CancellationToken stopping) => new(
        server.Library,
        server.Applier,
        Stub<IHostApplicationLifetime>.Create((method, _) => method.Name == "get_ApplicationStopping" ? stopping : null),
        new RecordingLogger<OriginalTitlePreviewJob>(server.Log));

    private static PreviewProgress Start(FakeServer server, OriginalTitlePreviewJob job) =>
        (PreviewProgress)((ObjectResult)server.Controller.StartDryRun(job).Result!).Value!;

    private static async Task<PreviewProgress> Finish(FakeServer server, OriginalTitlePreviewJob job, string id)
    {
        while (true)
        {
            var progress = (PreviewProgress)((ObjectResult)server.Controller.GetDryRunProgress(id, job).Result!).Value!;
            if (progress.State != "Running")
            {
                return progress;
            }

            await Task.Delay(5);
        }
    }

    private static List<Guid> Titles(FakeServer server, int count)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        return Enumerable.Range(1, count).Select(n =>
        {
            server.Tmdb[n].OriginalTitle = "Oryginał " + n;
            return server.AddMovie("Title " + n, n, library);
        }).ToList();
    }

    private static async Task<List<Guid>> ManagedTitles(FakeServer server, int count)
    {
        var movies = Titles(server, count);
        await server.ApproveLibraries();
        await server.Sweep();
        return movies;
    }
}
