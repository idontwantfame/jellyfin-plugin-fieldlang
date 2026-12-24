using System.Xml.Linq;
using MediaBrowser.Model.Entities;
using static FakeServer;

/// <summary>Who owns a field lock, and what happens to it when rules change.</summary>
public static class LockRegressions
{
    [Regression("AUDIT-003", "a field locked by a person is not overwritten")]
    public static async Task LockedFieldIsNotOverwritten(FakeServer server)
    {
        var movie = MovieWithOverview(server, locked: true);
        server.Edit(movie, item => { item.Overview = "Written by a person"; item.LockedFields = new[] { MetadataField.Overview }; });

        await server.Sweep();

        Expect.Equal("Written by a person", server.Stored(movie).Overview, "locked description");
        Expect.True(IsLocked(server, movie, MetadataField.Overview), "The person's lock was removed");
    }

    [Regression("AUDIT-003", "a rule without lock does not remove a person's lock")]
    public static async Task UnlockedRuleKeepsForeignLock(FakeServer server)
    {
        var movie = MovieWithOverview(server, locked: false);
        server.Edit(movie, item => { item.Overview = "Written by a person"; item.LockedFields = new[] { MetadataField.Overview }; });

        await server.Sweep();

        Expect.Equal("Written by a person", server.Stored(movie).Overview, "locked description");
        Expect.True(IsLocked(server, movie, MetadataField.Overview), "The person's lock was removed");
    }

    [Regression("AUDIT-003", "locked titles and genres are protected like descriptions")]
    public static async Task LockedTitleAndGenresAreProtected(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Name", "tr"), Rule("Movie", "Genres", "tr"));
        server.Tmdb[1].Titles["tr"] = "Türkçe başlık";
        server.Tmdb[1].Genres["tr"] = new[] { "Dram" };
        var movie = server.AddMovie("My title", 1, library);
        server.Edit(movie, item => { item.Genres = new[] { "Mine" }; item.LockedFields = new[] { MetadataField.Name, MetadataField.Genres }; });

        await server.Sweep();

        Expect.Equal("My title", server.Stored(movie).Name, "locked title");
        Expect.Equal("Mine", server.Stored(movie).Genres.Single(), "locked genre");
    }

    [Regression("AUDIT-003", "the plugin still updates and releases the locks it set itself")]
    public static async Task OwnLockIsManaged(FakeServer server)
    {
        var movie = MovieWithOverview(server, locked: true);
        await server.Sweep();
        Expect.True(IsLocked(server, movie, MetadataField.Overview), "The rule did not lock the field");

        server.Tmdb[1].Overviews["tr"] = "Daha iyi çeviri";
        server.Restart();
        await server.Sweep();
        Expect.Equal("Daha iyi çeviri", server.Stored(movie).Overview, "description after an upstream correction");

        server.SaveSettings(c => c.Libraries[0].Rules[0].Lock = false);
        await server.Sweep();
        Expect.True(!IsLocked(server, movie, MetadataField.Overview), "Unticking the lock did not release it");
    }

    [Regression("AUDIT-003", "a field edited under the plugin's own lock belongs to the person")]
    public static async Task EditUnderOwnLockIsKept(FakeServer server)
    {
        var movie = MovieWithOverview(server, locked: true);
        await server.Sweep();
        server.Edit(movie, item => item.Overview = "Corrected by a person");

        await server.Sweep();

        Expect.Equal("Corrected by a person", server.Stored(movie).Overview, "edited description");
        server.SaveSettings(c => c.Libraries[0].Rules[0].Lock = false);
        await server.Sweep();
        Expect.True(IsLocked(server, movie, MetadataField.Overview), "The lock on the person's text was removed");
    }

    [Regression("AUDIT-003", "after an upgrade, locks on localized values are still managed and other locks are kept")]
    public static async Task UpgradeAdoptsOnlyMatchingLocks(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe 1";
        server.Tmdb[2].Overviews["tr"] = "Türkçe 2";
        var ours = server.AddMovie("Movie 1", 1, library);
        var theirs = server.AddMovie("Movie 2", 2, library);
        server.Edit(ours, item => { item.Overview = "Türkçe 1"; item.LockedFields = new[] { MetadataField.Overview }; });
        server.Edit(theirs, item => { item.Overview = "Written by a person"; item.LockedFields = new[] { MetadataField.Overview }; });
        server.Plugin.SaveConfiguration();
        KeepOnlyVersion241Elements(server);

        await server.Sweep();
        server.Restart();
        server.SaveSettings(c => c.Libraries[0].Rules[0].Lock = false);
        await server.Sweep();

        Expect.True(!IsLocked(server, ours, MetadataField.Overview), "The plugin's earlier lock can no longer be released");
        Expect.Equal("Written by a person", server.Stored(theirs).Overview, "locked description");
        Expect.True(IsLocked(server, theirs, MetadataField.Overview), "The person's lock was removed");
    }

    [Regression("AUDIT-005", "display-title rules take over titles that a Title rule wrote")]
    public static async Task DisplayTitleRuleTakesOver(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Name", "tr"));
        server.Tmdb[1].OriginalLanguage = "pl";
        server.Tmdb[1].OriginalTitle = "Polski tytuł";
        server.Tmdb[1].Titles["tr"] = "Türkçe başlık";
        var movie = server.AddMovie("English title", 1, library);
        await server.Sweep();
        Expect.Equal("Türkçe başlık", server.Stored(movie).Name, "title after the Title rule");

        server.SaveSettings(c => c.Libraries[0].Rules = new() { Rule("Movie", "OriginalTitle") });
        await server.Sweep();
        Expect.Equal("Türkçe başlık", server.Stored(movie).Name, "title before the approval");
        await server.ApproveLibraries();
        await server.Sweep();
        Expect.Equal("Polski tytuł", server.Stored(movie).Name, "title after the approval");

        await server.Rollback();
        Expect.Equal("Türkçe başlık", server.Stored(movie).Name, "title after the rollback");
        Expect.True(!IsLocked(server, movie, MetadataField.Name), "The rollback left the plugin's lock behind");
    }

    [Regression("AUDIT-005", "removing a rule releases the lock it set, and only that lock")]
    public static async Task RemovedRuleReleasesItsLock(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"), Rule("Movie", "Genres", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        server.Tmdb[1].Genres["tr"] = new[] { "Dram" };
        var movie = server.AddMovie("Movie", 1, library);
        server.Edit(movie, item => item.LockedFields = new[] { MetadataField.Genres });
        await server.Sweep();
        Expect.True(IsLocked(server, movie, MetadataField.Overview), "The rule did not lock the field");

        server.SaveSettings(c => c.Libraries.Clear());
        await server.Sweep();

        Expect.True(!IsLocked(server, movie, MetadataField.Overview), "The removed rule left its lock behind");
        Expect.True(IsLocked(server, movie, MetadataField.Genres), "The person's lock was removed");
        Expect.Equal("Türkçe", server.Stored(movie).Overview, "description after removing the rule");
    }

    [Regression("AUDIT-005", "a Title rule can follow a display-title rule")]
    public static async Task TitleRuleFollowsDisplayTitleRule(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalLanguage = "pl";
        server.Tmdb[1].OriginalTitle = "Polski tytuł";
        server.Tmdb[1].Titles["tr"] = "Türkçe başlık";
        var movie = server.AddMovie("English title", 1, library);
        await server.ApproveLibraries();
        await server.Sweep();
        Expect.Equal("Polski tytuł", server.Stored(movie).Name, "title after the display-title rule");

        server.SaveSettings(c => c.Libraries[0].Rules = new() { Rule("Movie", "Name", "tr") });
        await server.Sweep();

        Expect.Equal("Türkçe başlık", server.Stored(movie).Name, "title after the Title rule");
    }

    [Regression("AUDIT-010", "a field without data is not locked")]
    public static async Task FieldWithoutDataIsNotLocked(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"), Rule("Movie", "Genres", "tr"));
        server.Tmdb[1].Genres["tr"] = new[] { "Dram" };
        var movie = server.AddMovie("Movie", 1, library);
        server.Edit(movie, item => item.Overview = "English description");

        await server.Sweep();

        Expect.True(!IsLocked(server, movie, MetadataField.Overview), "A field without a translation was locked");
        Expect.True(IsLocked(server, movie, MetadataField.Genres), "A localized field was not locked");
        Expect.Equal("English description", server.Stored(movie).Overview, "description without a translation");
    }

    private static Guid MovieWithOverview(FakeServer server, bool locked)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr", locked));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        return server.AddMovie("Movie", 1, library);
    }

    private static bool IsLocked(FakeServer server, Guid id, MetadataField field) => server.Stored(id).LockedFields.Contains(field);

    /// <summary>Turns the saved file into one that version 2.4.1 could have written.</summary>
    private static void KeepOnlyVersion241Elements(FakeServer server)
    {
        var known = new[] { "TmdbApiKey", "Libraries", "OriginalTitleBackups", "OriginalTitleApprovals", "OriginalTitleApprovedScopes" };
        var document = XDocument.Load(server.Plugin.ConfigurationFilePath);
        document.Root!.Elements().Where(e => !known.Contains(e.Name.LocalName)).Remove();
        document.Save(server.Plugin.ConfigurationFilePath);
        server.Restart();
    }
}
