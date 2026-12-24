using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Data.Enums;
using Microsoft.Extensions.Logging;
using static FakeServer;

/// <summary>TMDb failures, request counts, the preview and what is logged about them.</summary>
public static class TmdbRegressions
{
    [Regression("AUDIT-011", "settings can be saved while a preview runs")]
    public static async Task PreviewReleasesTheGate(FakeServer server)
    {
        Titles(server, 5);
        Task? waiter = null;
        var finished = false;
        var overtaken = false;
        server.Tmdb.Intercept = _ =>
        {
            waiter ??= Gate.WaitAsync().ContinueWith(_ => { overtaken = !finished; Gate.Release(); }, TaskScheduler.Default);
            return null;
        };

        await server.Preview();
        finished = true;
        await waiter!;

        Expect.True(overtaken, "The preview kept the gate until it was finished");
    }

    [Regression("AUDIT-011", "a repeated preview continues after an interrupted one")]
    public static async Task InterruptedPreviewContinues(FakeServer server)
    {
        Titles(server, 6);
        using var connection = new CancellationTokenSource();
        server.Tmdb.Intercept = _ =>
        {
            if (server.Tmdb.Requests.Count == 4)
            {
                connection.Cancel();
            }

            return null;
        };
        await Expect.Throws(() => server.Preview(connection.Token), "The preview ignored the closed connection");
        server.Tmdb.Intercept = null;
        server.Tmdb.Requests.Clear();

        await server.Preview();

        Expect.True(server.Tmdb.Requests.Count <= 3, $"The second preview repeated finished lookups ({server.Tmdb.Requests.Count} requests)");
        server.Tmdb.Requests.Clear();
        await server.Preview();
        Expect.Equal(6, server.Tmdb.Requests.Count, "requests of a preview after a finished one");
    }

    [Regression("AUDIT-013", "a rejected API key stops the sweep and fails the task")]
    public static async Task RejectedKeyFailsTheTask(FakeServer server)
    {
        Titles(server, 20);
        await server.ApproveLibraries();
        server.Tmdb.Requests.Clear();
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        await Expect.Throws(() => server.Sweep(), "The sweep reported success with a rejected key");

        Expect.Equal(1, server.Tmdb.Requests.Count, "requests with a rejected key");
        Expect.True(server.Log.Any(l => l.Level == LogLevel.Error && l.Message.Contains("API key", StringComparison.Ordinal)),
            "The log does not name the API key");
    }

    [Regression("AUDIT-013", "a rejected API key is reported by the preview")]
    public static async Task RejectedKeyIsReportedByPreview(FakeServer server)
    {
        Titles(server, 3);
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized);

        var preview = await server.Preview();

        Expect.Equal(503, preview.Status, "preview status");
        Expect.True(preview.Body.ToString().Contains("API key", StringComparison.Ordinal), "The message does not name the API key");
    }

    [Regression("AUDIT-013", "an outage stops the sweep after a limited number of failures")]
    public static async Task OutageStopsTheSweep(FakeServer server)
    {
        Titles(server, 100);
        await server.ApproveLibraries();
        server.Tmdb.Requests.Clear();
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);

        await Expect.Throws(() => server.Sweep(), "The sweep reported success during an outage");

        Expect.True(server.Tmdb.Requests.Count <= 20, $"The sweep sent {server.Tmdb.Requests.Count} requests during an outage");
    }

    [Regression("AUDIT-013", "single failures do not stop the sweep")]
    public static async Task SingleFailuresAreSkipped(FakeServer server)
    {
        var ids = Titles(server, 30);
        await server.ApproveLibraries();
        server.Tmdb.Requests.Clear();
        server.Tmdb.Intercept = _ => server.Tmdb.Requests.Count % 2 == 0 ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;

        await server.Sweep();

        Expect.Equal(15, ids.Count(id => server.Writes.ContainsKey(id)), "titles written between failures");
    }

    [Regression("AUDIT-013", "a rate-limited request is repeated after the requested delay")]
    public static async Task RateLimitIsRetried(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        var movie = server.AddMovie("Movie", 1, library);
        server.Tmdb.Intercept = _ =>
        {
            server.Tmdb.Intercept = null;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        };

        await server.Sweep();

        Expect.Equal("Türkçe", server.Stored(movie).Overview, "description after a short rate limit");
    }

    [Regression("AUDIT-013", "the preview says when TMDb did not answer")]
    public static async Task PreviewNamesFailedLookups(FakeServer server)
    {
        Titles(server, 1);
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);

        var preview = await server.Preview();

        var reason = preview.Body.GetProperty("Items")[0].GetProperty("Reason").GetString()!;
        Expect.True(reason.Contains("TMDb", StringComparison.Ordinal) && reason.Contains("fail", StringComparison.OrdinalIgnoreCase),
            $"The reason does not mention the failure: {reason}");
    }

    [Regression("AUDIT-020", "the episodes of a season share one request")]
    public static async Task SeasonIsRequestedOnce(FakeServer server)
    {
        var library = server.AddLibrary("Shows", Rule("Episode", "Overview", "tr"));
        var series = server.AddSeries("Show", 10, library);
        var episodes = Enumerable.Range(1, 8).Select(n =>
        {
            server.Tmdb[10].Episodes[$"1:{n}:tr"] = ("Ad " + n, "Türkçe " + n);
            return server.AddEpisode("Episode " + n, series, 1, n, library);
        }).ToList();
        var unknown = server.AddEpisode("Bonus", series, 1, 99, library);

        await server.Sweep();

        Expect.Equal(1, server.Tmdb.Requests.Count, "requests for one season");
        for (var n = 1; n <= episodes.Count; n++)
        {
            Expect.Equal("Türkçe " + n, server.Stored(episodes[n - 1]).Overview, "episode description");
        }

        Expect.True(server.Stored(unknown).Overview is null, "An episode TMDb does not know was changed");
    }

    [Regression("AUDIT-020", "only libraries with rules are read")]
    public static async Task OnlyConfiguredLibrariesAreRead(FakeServer server)
    {
        var configured = server.AddLibrary("Configured", Rule("Movie", "Overview", "tr"));
        var other = server.AddLibrary("Without rules");
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        var movie = server.AddMovie("Movie", 1, configured);
        server.AddMovie("Other", 2, other);

        await server.Sweep();

        Expect.Equal("Türkçe", server.Stored(movie).Overview, "description in the configured library");
        Expect.True(server.Queries.Count > 0 && server.Queries.All(q => q.TopParentIds.SequenceEqual(configured.PhysicalFolderIds)
                && q.IncludeItemTypes.SequenceEqual(new[] { BaseItemKind.Movie })),
            "The sweep read items outside the configured library");
    }

    [Regression("AUDIT-025", "the log shows each changed field and a summary of the run")]
    public static async Task ChangesAreLogged(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        var movie = server.AddMovie("Movie", 1, library);
        server.AddMovie("Unknown", 404, library);

        await server.Sweep();

        Expect.True(server.Log.Any(l => l.Level == LogLevel.Information && l.Message.Contains(movie.ToString("N"), StringComparison.Ordinal)
            && l.Message.Contains("Overview", StringComparison.Ordinal) && l.Message.Contains("tr", StringComparison.Ordinal)),
            "The changed field was not logged");
        Expect.True(server.Log.Any(l => l.Level == LogLevel.Information && l.Message.Contains("1 of 2", StringComparison.Ordinal)
            && l.Message.Contains("failed", StringComparison.Ordinal) && l.Message.Contains("locked", StringComparison.Ordinal)),
            "The summary does not count failed and locked items");
        Expect.True(!server.Log.Any(l => l.Message.Contains("test-key", StringComparison.Ordinal)), "The API key was logged");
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
}
