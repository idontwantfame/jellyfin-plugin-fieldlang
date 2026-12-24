using System.Collections;
using System.Net;
using System.Reflection;
using Jellyfin.Plugin.FieldLang.Api;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using static FakeServer;

/// <summary>Safety rules that the first suite did not check: a change that broke them went unnoticed.</summary>
public static class SafetyGapRegressions
{
    [Regression("AUDIT-019", "rules apply only to their own library")]
    public static async Task RulesStayInTheirLibrary(FakeServer server)
    {
        var configured = server.AddLibrary("Configured", Rule("Movie", "Overview", "tr"));
        var other = server.AddLibrary("Other", Rule("Movie", "Tagline", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe 1";
        server.Tmdb[2].Overviews["tr"] = "Türkçe 2";
        var inside = server.AddMovie("Inside", 1, configured);
        var outside = server.AddMovie("Outside", 2, other);

        await server.Sweep();

        Expect.Equal("Türkçe 1", server.Stored(inside).Overview, "description inside the library");
        Expect.True(server.Stored(outside).Overview is null, "A rule changed an item of another library");
    }

    [Regression("AUDIT-019", "every endpoint requires an administrator")]
    public static Task EndpointsRequireAnAdministrator(FakeServer server)
    {
        var controller = typeof(FieldLangController);
        Expect.True(controller.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == "RequiresElevation"),
            "The controller does not require elevation");
        Expect.True(controller.GetMethods().All(m => m.GetCustomAttribute<AllowAnonymousAttribute>() is null),
            "An endpoint allows anonymous access");
        Expect.True(typeof(ControllerBase).IsAssignableFrom(controller), "The controller type changed");
        return Task.CompletedTask;
    }

    [Regression("AUDIT-019", "a preview token expires")]
    public static async Task PreviewTokenExpires(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.AddMovie("Title", 1, library);
        var token = (await server.Preview()).Body.GetProperty("Token").GetString()!;
        var reviews = (IDictionary)typeof(FieldLangController).GetField("Reviews", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var review = reviews[token]!;
        review.GetType().GetProperty("Created")!.SetValue(review, DateTime.UtcNow - TimeSpan.FromMinutes(31));

        Expect.Equal(409, (await server.Approve(token)).Status, "approval with an expired token");
        Expect.Equal(0, server.Config.OriginalTitleApprovedScopes.Count, "approvals after an expired token");
    }

    [Regression("AUDIT-019", "a rate limit is not remembered as missing data")]
    public static async Task RateLimitIsNotCached(FakeServer server)
    {
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Expect.True(await server.Client.GetMovieAsync("1", "tr", default) is null, "A rate-limited request returned data");
        server.Tmdb.Intercept = null;

        Expect.Equal("Türkçe", (await server.Client.GetMovieAsync("1", "tr", default))?.Overview, "description after the rate limit");
    }

    [Regression("AUDIT-019", "an episode is looked up by its own season and number")]
    public static async Task EpisodeNumbersAreNotSwapped(FakeServer server)
    {
        var library = server.AddLibrary("Shows", Rule("Episode", "Overview", "tr"));
        var series = server.AddSeries("Show", 10, library);
        server.Tmdb[10].Episodes["2:5:tr"] = ("Doğru", "S02E05");
        server.Tmdb[10].Episodes["5:2:tr"] = ("Yanlış", "S05E02");
        var episode = server.AddEpisode("Episode", series, 2, 5, library);

        await server.Sweep();

        Expect.Equal("S02E05", server.Stored(episode).Overview, "description of season 2 episode 5");
    }

    [Regression("AUDIT-019", "a rollback skips an item that was identified again")]
    public static async Task RollbackSkipsChangedIdentity(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalTitle = "Oryginał";
        var movie = server.AddMovie("Title", 1, library);
        await server.ApproveLibraries();
        await server.Sweep();
        server.Edit(movie, item => item.SetProviderId(MetadataProvider.Tmdb, "2"));

        var result = await server.Rollback();

        Expect.Equal(1, result.Body.GetProperty("Skipped").GetInt32(), "skipped titles");
        Expect.Equal("Oryginał", server.Stored(movie).Name, "title of the item with a new identity");
    }

    [Regression("AUDIT-019", "genres are written in the requested language")]
    public static async Task GenresAreWritten(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Genres", "tr"));
        server.Tmdb[1].Genres["tr"] = new[] { "Dram", "Gerilim" };
        var movie = server.AddMovie("Movie", 1, library);

        await server.Sweep();

        Expect.Equal("Dram,Gerilim", string.Join(',', server.Stored(movie).Genres), "stored genres");
    }

    [Regression("AUDIT-019", "a sample run accepts at most 50 titles")]
    public static async Task SampleSizeIsLimited(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        var ids = Enumerable.Range(1, 51).Select(n =>
        {
            server.Tmdb[n].OriginalTitle = "Oryginał " + n;
            return server.AddMovie("Title " + n, n, library);
        }).ToArray();
        var token = (await server.Preview()).Body.GetProperty("Token").GetString()!;

        Expect.Equal(400, (await server.Approve(token, ids)).Status, "approval of 51 samples");
        Expect.Equal(0, server.Writes.Count, "writes after a refused sample run");
        Expect.Equal(200, (await server.Approve(token, ids[..50])).Status, "approval of 50 samples");
        Expect.Equal(50, server.Writes.Count, "writes after an accepted sample run");
    }
}
