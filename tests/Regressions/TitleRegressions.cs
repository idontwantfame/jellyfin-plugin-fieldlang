using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using static FakeServer;

/// <summary>Which title rule applies, what it may write, and how titles are restored.</summary>
public static class TitleRegressions
{
    [Regression("AUDIT-006", "one library's approval does not cover another library's rule")]
    public static async Task ApprovalBelongsToOneRule(FakeServer server)
    {
        var first = server.AddLibrary("All titles", Rule("Movie", "OriginalTitle"));
        var polishOnly = Rule("Movie", "OriginalTitle");
        polishOnly.UseLanguageRules = true;
        polishOnly.LanguageRules.Add(new() { Language = "pl", UpdateDisplayTitle = true });
        var second = server.AddLibrary("Polish titles", polishOnly);
        server.Tmdb[1].OriginalLanguage = "ja";
        server.Tmdb[1].OriginalTitle = "日本語";
        var shared = server.AddMovie("Shared", 1, first, second);
        await server.ApproveLibraries();
        // Changing the first rule revokes its approval; the approval of the second one remains.
        server.SaveSettings(c =>
        {
            c.Libraries[0].Rules[0].UseLanguageRules = true;
            c.Libraries[0].Rules[0].DefaultUpdateDisplayTitle = true;
        });
        Expect.Equal(1, server.Config.OriginalTitleApprovedScopes.Count, "remaining approvals");

        await server.Sweep();

        Expect.Equal("Shared", server.Stored(shared).Name, "title without an approval for its rule");
    }

    [Regression("AUDIT-006", "conflicting rules of two libraries do not rewrite an item on every run")]
    public static async Task ConflictingLibrariesAreStable(FakeServer server)
    {
        var first = server.AddLibrary("Turkish", Rule("Movie", "Overview", "tr"));
        var second = server.AddLibrary("German", Rule("Movie", "Overview", "de"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        server.Tmdb[1].Overviews["de"] = "Deutsch";
        var shared = server.AddMovie("Shared", 1, first, second);

        await server.Sweep();
        var writes = server.Writes[shared];
        await server.Sweep();

        Expect.Equal("Türkçe", server.Stored(shared).Overview, "description chosen by the first library");
        Expect.Equal(1, writes, "writes in the first run");
        Expect.Equal(writes, server.Writes[shared], "writes after the second run");
    }

    [Regression("AUDIT-006", "an unapproved display-title rule does not disable an earlier library's Title rule")]
    public static async Task UnapprovedRuleKeepsOtherTitleRule(FakeServer server)
    {
        var first = server.AddLibrary("Turkish", Rule("Movie", "Name", "tr"));
        var second = server.AddLibrary("Originals", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].Titles["tr"] = "Türkçe başlık";
        var shared = server.AddMovie("Shared", 1, first, second);

        await server.Sweep();

        Expect.Equal("Türkçe başlık", server.Stored(shared).Name, "title written by the first library's rule");
    }

    [Regression("AUDIT-007", "one failing item does not block the rollback of the others")]
    public static async Task FailingItemDoesNotBlockRollback(FakeServer server)
    {
        var ids = await ManagedTitles(server, 3);
        server.BeforeItemWrite = item =>
        {
            if (item.Id == ids[1])
            {
                throw new IOException("Simulated repository failure");
            }
        };

        var result = await server.Rollback();

        Expect.Equal(200, result.Status, "rollback status");
        Expect.Equal(2, result.Body.GetProperty("Restored").GetInt32(), "restored titles");
        Expect.Equal(1, result.Body.GetProperty("Failed").GetInt32(), "failed titles");
        Expect.Equal("Title 3", server.Stored(ids[2]).Name, "title after the failing one");
        Expect.Equal(server.Stored(ids[1]).Name, server.Library.GetItemById(ids[1])!.Name, "failed title as Jellyfin shows it");
        server.BeforeItemWrite = null;
        await server.Rollback();
        Expect.Equal("Title 2", server.Stored(ids[1]).Name, "failed title after another rollback");
        Expect.Equal(0, server.Config.OriginalTitleBackups.Count, "journal entries after all titles were restored");
    }

    [Regression("AUDIT-008", "a Title rule does not write TMDb's fallback title")]
    public static async Task FallbackTitleIsNotWritten(FakeServer server)
    {
        var library = server.AddLibrary("All", Rule("Movie", "Name", "tr"), Rule("Series", "Name", "tr"));
        server.Tmdb[1].OriginalLanguage = "ja";
        server.Tmdb[1].OriginalTitle = "日本語";
        server.Tmdb[1].Titles["en"] = "English title";
        server.Tmdb[2].OriginalLanguage = "ja";
        server.Tmdb[2].OriginalTitle = "連続ドラマ";
        var movie = server.AddMovie("English title", 1, library);
        var series = server.AddSeries("English series", 2, library);

        await server.Sweep();

        Expect.Equal("English title", server.Stored(movie).Name, "movie title without a Turkish translation");
        Expect.Equal("English series", server.Stored(series).Name, "series title without a Turkish translation");
        Expect.True(!server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The untranslated title was locked");
    }

    [Regression("AUDIT-008", "a Title rule still writes real translations and original-language titles")]
    public static async Task RealTitlesAreWritten(FakeServer server)
    {
        var library = server.AddLibrary("All", Rule("Movie", "Name", "tr"));
        server.Tmdb[1].OriginalLanguage = "en";
        server.Tmdb[1].Titles["tr"] = "Türkçe başlık";
        server.Tmdb[2].OriginalLanguage = "tr";
        server.Tmdb[2].OriginalTitle = "Türk filmi";
        server.Tmdb[3].OriginalLanguage = "en";
        server.Tmdb[3].OriginalTitle = "Inception";
        server.Tmdb[3].Titles["tr"] = "Inception";
        var translated = server.AddMovie("English title", 1, library);
        var native = server.AddMovie("Turkish movie", 2, library);
        var sameName = server.AddMovie("Wrong", 3, library);

        await server.Sweep();

        Expect.Equal("Türkçe başlık", server.Stored(translated).Name, "translated title");
        Expect.Equal("Türk filmi", server.Stored(native).Name, "title in the original language");
        Expect.Equal("Inception", server.Stored(sameName).Name, "translation that equals the original title");
    }

    [Regression("AUDIT-008", "a regional Title rule uses another region of the same language, not the fallback")]
    public static async Task RegionalTitleUsesSameLanguage(FakeServer server)
    {
        var library = server.AddLibrary("All", Rule("Movie", "Name", "pt-BR"));
        server.Tmdb[1].OriginalLanguage = "ja";
        server.Tmdb[1].OriginalTitle = "日本語";
        server.Tmdb[1].Titles["pt-PT"] = "Título português";
        var movie = server.AddMovie("English title", 1, library);

        await server.Sweep();

        Expect.Equal("Título português", server.Stored(movie).Name, "title from the other region");
    }

    [Regression("AUDIT-008", "a generic episode name does not replace a real one")]
    public static async Task PlaceholderEpisodeNameIsSkipped(FakeServer server)
    {
        var library = server.AddLibrary("Shows", Rule("Episode", "Name", "tr"), Rule("Season", "Name", "tr"));
        var series = server.AddSeries("Show", 10, library);
        var show = server.Tmdb[10];
        show.Episodes["1:1:tr"] = ("1. Bölüm", string.Empty);
        show.Episodes["1:2:tr"] = ("2. Bölüm", string.Empty);
        show.Episodes["1:3:tr"] = ("Gerçek ad", string.Empty);
        show.Episodes["1:4:tr"] = ("第4話", string.Empty);
        show.Episodes["1:5:tr"] = ("5 Aralık", string.Empty);
        show.Seasons["1:tr"] = ("1. Sezon", string.Empty);
        show.Seasons["2:tr"] = ("2. Sezon", string.Empty);
        var real = server.AddEpisode("Ozymandias", series, 1, 1, library);
        var generic = server.AddEpisode("Episode 2", series, 1, 2, library);
        var translated = server.AddEpisode("Pilot", series, 1, 3, library);
        var japanese = server.AddEpisode("Real name", series, 1, 4, library);
        var namedSeason = server.AddSeason("Asylum", series, 2, library);
        var plainSeason = server.AddSeason("Season 1", series, 1, library);

        await server.Sweep();

        Expect.Equal("Ozymandias", server.Stored(real).Name, "real episode name");
        Expect.Equal("2. Bölüm", server.Stored(generic).Name, "generic episode name");
        Expect.Equal("Gerçek ad", server.Stored(translated).Name, "translated episode name");
        Expect.Equal("Real name", server.Stored(japanese).Name, "real episode name with a Japanese placeholder");
        Expect.Equal("Asylum", server.Stored(namedSeason).Name, "real season name");
        Expect.Equal("1. Sezon", server.Stored(plainSeason).Name, "generic season name");
    }

    [Regression("AUDIT-009", "episodes are not matched by number when the series uses another order")]
    public static async Task OtherDisplayOrderIsSkipped(FakeServer server)
    {
        var library = server.AddLibrary("Shows", Rule("Episode", "Overview", "tr"), Rule("Season", "Overview", "tr"));
        var dvd = server.AddSeries("DVD order", 10, library);
        server.Edit(dvd, item => ((Series)item).DisplayOrder = "dvd");
        var aired = server.AddSeries("Aired order", 11, library);
        foreach (var show in new[] { server.Tmdb[10], server.Tmdb[11] })
        {
            show.Episodes["1:1:tr"] = ("Ad", "Türkçe bölüm");
            show.Seasons["1:tr"] = ("Sezon", "Türkçe sezon");
        }

        var episode = server.AddEpisode("Pilot", dvd, 1, 1, library);
        var season = server.AddSeason("Season 1", dvd, 1, library);
        var normal = server.AddEpisode("Pilot", aired, 1, 1, library);

        await server.Sweep();

        Expect.True(server.Stored(episode).Overview is null, "An episode in DVD order got the text of the aired order");
        Expect.True(server.Stored(season).Overview is null, "A season in DVD order got the text of the aired order");
        Expect.Equal("Türkçe bölüm", server.Stored(normal).Overview, "description in aired order");
    }

    [Regression("AUDIT-009", "a file with several episodes does not get the text of the first one only")]
    public static async Task MultiEpisodeFileIsSkipped(FakeServer server)
    {
        var library = server.AddLibrary("Shows", Rule("Episode", "Overview", "tr"));
        var series = server.AddSeries("Show", 10, library);
        server.Tmdb[10].Episodes["1:1:tr"] = ("Ad", "Yalnızca ilk bölüm");
        var both = server.AddEpisode("Pilot 1+2", series, 1, 1, library);
        server.Edit(both, item => { item.Overview = "Both parts"; ((Episode)item).IndexNumberEnd = 2; });

        await server.Sweep();

        Expect.Equal("Both parts", server.Stored(both).Overview, "description of a two-episode file");
    }

    [Regression("AUDIT-016", "sample results are reported per title when one fails")]
    public static async Task SampleFailureIsReported(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalTitle = "Oryginał 1";
        server.Tmdb[2].OriginalTitle = "Oryginał 2";
        var failing = server.AddMovie("Title 1", 1, library);
        var working = server.AddMovie("Title 2", 2, library);
        var token = (await server.Preview()).Body.GetProperty("Token").GetString()!;
        server.BeforeItemWrite = item =>
        {
            if (item.Id == failing)
            {
                throw new IOException("Simulated repository failure");
            }
        };

        var result = await server.Approve(token, failing, working);

        Expect.Equal(200, result.Status, "approval status");
        Expect.Equal(1, result.Body.GetProperty("Updated").GetInt32(), "updated samples");
        Expect.Equal(1, result.Body.GetProperty("Failed").GetInt32(), "failed samples");
        Expect.Equal("Oryginał 2", server.Stored(working).Name, "title of the working sample");
    }

    [Regression("AUDIT-021", "a sample approval does not cover a different later title")]
    public static async Task SampleApprovalCoversOneTitle(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalTitle = "Reviewed title";
        var movie = server.AddMovie("Title", 1, library);
        var token = (await server.Preview()).Body.GetProperty("Token").GetString()!;
        await server.Approve(token, movie);
        Expect.Equal("Reviewed title", server.Stored(movie).Name, "title after the approval");

        server.Tmdb[1].OriginalTitle = "Never reviewed";
        await server.Sweep();

        Expect.Equal("Reviewed title", server.Stored(movie).Name, "title after an upstream change");
    }

    [Regression("AUDIT-022", "a suspended title can be rolled back once it is locked again")]
    public static async Task SuspendedTitleCanBeRolledBack(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.Edit(movie, item => item.LockedFields = Array.Empty<MetadataField>());
        await server.Sweep();
        Expect.True(server.Backup(movie)!.ManualOverrideDetected, "The missing lock did not suspend the title");
        server.Edit(movie, item => item.LockedFields = new[] { MetadataField.Name });

        await server.Rollback();

        Expect.Equal("Title 1", server.Stored(movie).Name, "title after the rollback");
        Expect.True(server.Backup(movie) is null, "The journal entry was kept");
    }

    [Regression("AUDIT-022", "a rollback still keeps a title that a person changed")]
    public static async Task EditedTitleIsNotRolledBack(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.Edit(movie, item => item.Name = "Chosen by a person");
        await server.Sweep();

        await server.Rollback();

        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "edited title after the rollback");
    }

    internal static async Task<List<Guid>> ManagedTitles(FakeServer server, int count)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        var ids = Enumerable.Range(1, count).Select(n =>
        {
            server.Tmdb[n].OriginalTitle = "Oryginał " + n;
            return server.AddMovie("Title " + n, n, library);
        }).ToList();
        await server.ApproveLibraries();
        await server.Sweep();
        Expect.Equal(count, server.Config.OriginalTitleBackups.Count, "managed titles");
        return ids;
    }
}
