using System.Net;
using Jellyfin.Plugin.FieldLang.Api;
using MediaBrowser.Model.Entities;
using static FakeServer;
using static TitleRegressions;

/// <summary>Defects that the review of the corrections found in the corrections themselves.</summary>
public static class ReviewRegressions
{
    [Regression("AUDIT-022", "a rollback after resuming keeps the lock that a person set")]
    public static async Task ResumedTitleKeepsThePersonsLock(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.Edit(movie, item => (item.Name, item.LockedFields) = ("Chosen by a person", []));
        await server.Sweep();
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);

        Expect.Equal(1, await Resume(server, movie), "resumed titles");
        await server.Sweep();
        Expect.Equal("Oryginał 1", server.Stored(movie).Name, "title after resuming");
        await server.Rollback();

        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "title after the rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    [Regression("AUDIT-022", "a title locked after resuming and before the next run is kept")]
    public static async Task LockAfterResumingIsKept(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.Edit(movie, item => (item.Name, item.LockedFields) = ("Chosen by a person", []));
        await server.Sweep();
        Expect.Equal(1, await Resume(server, movie), "resumed titles");
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);

        await server.Sweep();
        await server.Rollback();

        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "title after the next run and a rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The person's lock was removed");
    }

    [Regression("AUDIT-003", "a title locked by a person after a failed write is kept")]
    public static async Task LockAfterFailedWriteIsKept(FakeServer server)
    {
        var movie = await ApprovedTitle(server);
        server.BeforeItemWrite = _ => throw new IOException("Simulated repository failure");
        await server.Sweep();
        server.BeforeItemWrite = null;
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);

        await server.Sweep();
        Expect.Equal("Title 1", server.Stored(movie).Name, "title after the next sweep");
        await server.Rollback();

        Expect.Equal("Title 1", server.Stored(movie).Name, "title after the rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    [Regression("AUDIT-003", "a rollback right after a failed write keeps a person's lock")]
    public static async Task RollbackAfterFailedWriteKeepsTheLock(FakeServer server)
    {
        var movie = await ApprovedTitle(server);
        server.BeforeItemWrite = _ => throw new IOException("Simulated repository failure");
        await server.Sweep();
        server.BeforeItemWrite = null;
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);

        await server.Rollback();

        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    [Regression("AUDIT-003", "a rollback keeps an old version's title that a person locked after a failed write")]
    public static async Task LegacyTitleLockedAfterFailedWriteIsKept(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        // Entries of old versions do not say who locked the title, and allow a title without a lock.
        var entry = server.Backup(movie)!;
        (entry.LockOwnershipRecorded, entry.AddedNameLock) = (false, false);
        server.Edit(movie, item => item.LockedFields = []);
        server.Tmdb[1].OriginalTitle = "Inny tytuł";
        await FailedSweep(server);
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);

        await server.Rollback();

        Expect.Equal("Oryginał 1", server.Stored(movie).Name, "title after the rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    [Regression("AUDIT-003", "a lock set after a failed write is still the person's after resuming")]
    public static async Task LockAfterFailedWriteSurvivesResuming(FakeServer server)
    {
        var movie = await ApprovedTitle(server);
        await FailedSweep(server);
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);
        await server.Sweep();
        Expect.Equal(1, await Resume(server, movie), "resumed titles");

        await server.Sweep();
        await server.Rollback();

        Expect.Equal("Title 1", server.Stored(movie).Name, "title after the rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    [Regression("AUDIT-003", "a lock on a title that was right already is kept after a failed write")]
    public static async Task LockOnCorrectTitleIsKept(FakeServer server)
    {
        var movie = await ApprovedTitle(server);
        server.Tmdb[1].OriginalTitle = "Title 1";
        await FailedSweep(server);
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);

        await server.Sweep();
        await server.Rollback();

        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    [Regression("AUDIT-003", "a field locked by a person after a failed write stays locked")]
    public static async Task FieldLockAfterFailedWriteIsKept(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe";
        var movie = server.AddMovie("Title 1", 1, library);
        server.Edit(movie, item => item.Overview = "Türkçe");
        await FailedSweep(server);
        server.Edit(movie, item => item.LockedFields = [MetadataField.Overview]);

        server.SaveSettings(c => c.Libraries[0].Rules = [Rule("Movie", "Overview", "tr", false)]);
        await server.Sweep();

        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Overview), "The person's lock was released");
    }

    [Regression("AUDIT-022", "a title unlocked and locked again while suspended keeps its lock")]
    public static async Task RelockedWhileSuspendedIsKept(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.Edit(movie, item => item.Name = "Chosen by a person");
        await server.Sweep();
        server.Edit(movie, item => item.LockedFields = []);
        await server.Sweep();
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);
        Expect.Equal(1, await Resume(server, movie), "resumed titles");

        await server.Sweep();
        await server.Rollback();

        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "title after the rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    [Regression("AUDIT-007", "a lock set after an interrupted rollback is kept when it is repeated")]
    public static async Task LockAfterInterruptedRollbackIsKept(FakeServer server)
    {
        var movie = await InterruptedRollback(server);
        server.Edit(movie, item => item.LockedFields = [MetadataField.Name]);

        await server.Rollback();

        Expect.Equal("Title 1", server.Stored(movie).Name, "title after the second rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
        Expect.True(server.Backup(movie) is null, "The journal entry was kept");
    }

    [Regression("AUDIT-007", "a title locked and edited after an interrupted rollback keeps its lock")]
    public static async Task EditAfterInterruptedRollbackKeepsTheLock(FakeServer server)
    {
        var movie = await InterruptedRollback(server);
        server.Edit(movie, item => (item.Name, item.LockedFields) = ("Chosen by a person", [MetadataField.Name]));
        Expect.Equal(1, await Resume(server, movie), "resumed titles");

        await server.Rollback();

        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "title after the second rollback");
        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Name), "The rollback removed the person's lock");
    }

    private static async Task<Guid> InterruptedRollback(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        var isRestored = false;
        server.BeforeItemWrite = _ => isRestored = true;
        server.AfterTruncation = _ =>
        {
            if (isRestored)
            {
                throw new IOException("Simulated full disk");
            }
        };
        await server.Rollback();
        (server.BeforeItemWrite, server.AfterTruncation) = (null, null);
        server.Restart();
        Expect.True(server.Backup(movie) is { PendingRollback: true }, "The rollback was not interrupted");
        return movie;
    }

    [Regression("AUDIT-005", "taking over a title from a Title rule is repeated after a failed write")]
    public static async Task FailedTakeoverIsRepeated(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Name", "tr"));
        server.Tmdb[1].OriginalTitle = "Oryginał 1";
        server.Tmdb[1].Titles["tr"] = "Türkçe 1";
        var movie = server.AddMovie("Title 1", 1, library);
        await server.Sweep();
        server.SaveSettings(c => c.Libraries[0].Rules = [Rule("Movie", "OriginalTitle")]);
        await server.ApproveLibraries();
        server.BeforeItemWrite = _ => throw new IOException("Simulated repository failure");
        await server.Sweep();
        server.BeforeItemWrite = null;

        await server.Sweep();

        Expect.Equal("Oryginał 1", server.Stored(movie).Name, "title after the second attempt");
    }

    [Regression("AUDIT-003", "one item that always fails does not make the plugin adopt later locks of other items")]
    public static async Task FailingItemDoesNotExtendAdoption(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr", false));
        server.Tmdb[1].Overviews["tr"] = "Türkçe 1";
        server.Tmdb[2].Overviews["tr"] = "Türkçe 2";
        var movie = server.AddMovie("Title 1", 1, library);
        var failing = server.AddMovie("Title 2", 2, library);
        server.Config.FieldLockOwnershipTracked = false;
        server.BeforeItemWrite = item =>
        {
            if (item.Id == failing)
            {
                throw new IOException("Simulated repository failure");
            }
        };
        await server.Sweep();
        server.Edit(movie, item => item.LockedFields = [MetadataField.Overview]);

        await server.Sweep();

        Expect.True(server.Stored(movie).LockedFields.Contains(MetadataField.Overview), "The person's lock was removed");
    }

    [Regression("AUDIT-003", "an item that could not be checked after an upgrade is checked later")]
    public static async Task AdoptionIsMadeUpFor(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr", false));
        server.Tmdb[1].Overviews["tr"] = "Türkçe 1";
        var movie = server.AddMovie("Title 1", 1, library);
        // What an earlier version left behind.
        server.Edit(movie, item => (item.Overview, item.LockedFields) = ("Türkçe 1", [MetadataField.Overview]));
        server.Config.FieldLockOwnershipTracked = false;
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        await server.Sweep();
        server.Tmdb.Intercept = null;
        server.SaveSettings(_ => { });
        server.Restart();

        await server.Sweep();

        Expect.Equal(0, server.Stored(movie).LockedFields.Length, "locks of the earlier version");
    }

    [Regression("AUDIT-013", "a series whose seasons always fail does not end the sweep")]
    public static async Task BrokenSeasonsDoNotEndTheSweep(FakeServer server)
    {
        const int Seasons = 6;
        var shows = server.AddLibrary("Shows", Rule("Episode", "Overview", "tr"));
        var movies = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        var series = server.AddSeries("Series", 7, shows);
        foreach (var number in Enumerable.Range(0, Seasons * 4))
        {
            server.AddEpisode("Part " + number, series, 1 + (number / 4), 1 + (number % 4), shows);
        }

        server.Tmdb[1].Overviews["tr"] = "Türkçe 1";
        var movie = server.AddMovie("Title 1", 1, movies);
        server.Tmdb.Intercept = request => request.RequestUri!.AbsolutePath.Contains("/season/", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        await server.Sweep();

        Expect.Equal("Türkçe 1", server.Stored(movie).Overview, "description of the movie after the broken series");
        Expect.Equal(2 * Seasons, server.Tmdb.Requests.Count(r => r.Contains("/season/", StringComparison.Ordinal)), "requests for the broken seasons");
    }

    [Regression("AUDIT-013", "approving a sample works again after TMDb failed several times")]
    public static async Task ApprovalWorksAfterFailures(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalTitle = "Oryginał 1";
        var movie = server.AddMovie("Title 1", 1, library);
        var token = (await server.Preview()).Body.GetProperty("Token").GetString()!;
        // A run in between drops the responses of the preview.
        await server.Sweep();
        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        foreach (var _ in Enumerable.Range(1, 3))
        {
            Expect.Equal(503, (await server.Approve(token, movie)).Status, "approval during the outage");
        }

        server.Tmdb.Intercept = null;

        Expect.Equal(200, (await server.Approve(token, movie)).Status, "approval after the outage");
        Expect.Equal("Oryginał 1", server.Stored(movie).Name, "title of the sample");
    }

    [Regression("AUDIT-013", "a preview after an outage starts to count failures again")]
    public static async Task PreviewAfterOutageCountsAgain(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        foreach (var number in Enumerable.Range(1, 12))
        {
            server.Tmdb[number].OriginalTitle = "Oryginał " + number;
            server.AddMovie("Title " + number, number, library);
        }

        server.Tmdb.Intercept = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        Expect.Equal(503, (await server.Preview()).Status, "preview during the outage");
        Expect.Equal(503, (await server.Preview()).Status, "second preview during the outage");
        var isFirst = true;
        server.Tmdb.Intercept = _ =>
        {
            var response = isFirst ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
            isFirst = false;
            return response;
        };

        var preview = await server.Preview();

        Expect.Equal(200, preview.Status, "preview after the outage");
        Expect.Equal(1, preview.Body.GetProperty("LookupsFailed").GetInt32(), "failed lookups");
    }

    [Regression("AUDIT-022", "a resume that could not be saved does not take effect")]
    public static async Task FailedResumeDoesNotTakeEffect(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.Edit(movie, item => item.Name = "Chosen by a person");
        await server.Sweep();
        server.AfterTruncation = _ => throw new IOException("Simulated full disk");
        await Expect.Throws(() => Resume(server, movie), "The failed save was not reported");
        server.AfterTruncation = null;

        await server.Sweep();

        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "title after the next sweep");
    }

    [Regression("AUDIT-022", "a title edited after a failed rollback can be managed again")]
    public static async Task EditAfterFailedRollbackCanBeResumed(FakeServer server)
    {
        var movie = (await ManagedTitles(server, 1))[0];
        server.BeforeItemWrite = _ => throw new IOException("Simulated repository failure");
        await server.Rollback();
        server.BeforeItemWrite = null;
        Expect.Equal(0, await Resume(server, movie), "resumed titles while the rollback can still finish");
        server.Edit(movie, item => item.Name = "Chosen by a person");
        server.SaveSettings(c => c.Libraries[0].Rules = [Rule("Movie", "OriginalTitle")]);
        await server.ApproveLibraries();
        var row = (await server.Preview()).Body.GetProperty("Items")[0];
        Expect.True(row.GetProperty("Suspended").GetBoolean(), "The preview does not offer the title");

        Expect.Equal(1, await Resume(server, movie), "resumed titles");
        await server.Sweep();
        Expect.Equal("Oryginał 1", server.Stored(movie).Name, "title after resuming");
        await server.Rollback();

        Expect.Equal("Chosen by a person", server.Stored(movie).Name, "title after the rollback");
    }

    [Regression("AUDIT-014", "a journal file that could not be deleted is deleted after the next save")]
    public static async Task RemainingJournalFileIsDeletedLater(FakeServer server)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        await ApprovedTitle(server);
        var folder = Path.ChangeExtension(server.Plugin.ConfigurationFilePath, ".pending");
        const UnixFileMode ReadOnly = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        server.AfterTruncation = file =>
        {
            if (!OperatingSystem.IsWindows() && Directory.Exists(folder) && Path.GetDirectoryName(file) != folder)
            {
                File.SetUnixFileMode(folder, ReadOnly);
            }
        };
        await server.Sweep();
        server.AfterTruncation = null;
        File.SetUnixFileMode(folder, ReadOnly | UnixFileMode.UserWrite);

        server.Plugin.SaveConfiguration();

        Expect.Equal(0, Directory.GetFiles(folder).Length, "remaining journal files");
    }

    [Regression("AUDIT-016", "a sample that is gone is not reported as unchanged")]
    public static async Task MissingSampleIsReported(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        var movies = Enumerable.Range(1, 2).Select(number =>
        {
            server.Tmdb[number].OriginalTitle = "Oryginał " + number;
            return server.AddMovie("Title " + number, number, library);
        }).ToArray();
        var token = (await server.Preview()).Body.GetProperty("Token").GetString()!;
        server.BeforeItemWrite = _ => server.Delete(movies[1]);

        var result = await server.Approve(token, movies);

        Expect.Equal(1, result.Body.GetProperty("Updated").GetInt32(), "updated samples");
        Expect.Equal(1, result.Body.GetProperty("Failed").GetInt32(), "failed samples");
    }

    [Regression("AUDIT-002", "approvals from a restored backup have to be given again")]
    public static async Task RestoredBackupDoesNotApprove(FakeServer server)
    {
        var movie = await ApprovedTitle(server);
        // The backup still has the approval that the last save withdrew.
        server.SaveSettings(c => c.Libraries[0].Rules = []);
        File.WriteAllText(server.Plugin.ConfigurationFilePath, string.Empty);
        server.Restart();

        await server.Sweep();

        Expect.Equal(1, server.Config.Libraries[0].Rules.Count, "rules from the backup");
        Expect.Equal("Title 1", server.Stored(movie).Name, "title without a new approval");
    }

    [Regression("AUDIT-002", "withdrawn approvals do not return when restoring the backup is interrupted")]
    public static async Task InterruptedRestoreDoesNotApprove(FakeServer server)
    {
        var movie = await ApprovedTitle(server);
        server.Plugin.SaveConfiguration();
        File.WriteAllText(server.Plugin.ConfigurationFilePath, "<broken");
        server.AfterTruncation = _ => throw new IOException("Simulated full disk");
        server.Restart();
        server.AfterTruncation = null;
        server.Restart();

        await server.Sweep();

        Expect.Equal(1, server.Config.Libraries[0].Rules.Count, "rules from the backup");
        Expect.Equal(0, server.Config.OriginalTitleApprovedScopes.Count, "approvals from the backup");
        Expect.Equal("Title 1", server.Stored(movie).Name, "title without a new approval");
    }

    [Regression("AUDIT-006", "only the rule that is used and previewed is approved")]
    public static async Task UnusedDuplicateRuleIsNotApproved(FakeServer server)
    {
        var unused = Rule("Movie", "OriginalTitle");
        unused.UseLanguageRules = true;
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"), unused);
        server.AddMovie("Title 1", 1, library);

        await server.ApproveLibraries();

        Expect.Equal(1, server.Config.OriginalTitleApprovedScopes.Count, "approved rules");
    }

    private static async Task FailedSweep(FakeServer server)
    {
        server.BeforeItemWrite = _ => throw new IOException("Simulated repository failure");
        await server.Sweep();
        server.BeforeItemWrite = null;
    }

    private static async Task<Guid> ApprovedTitle(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalTitle = "Oryginał 1";
        var movie = server.AddMovie("Title 1", 1, library);
        await server.ApproveLibraries();
        return movie;
    }

    private static async Task<int> Resume(FakeServer server, Guid item)
    {
        var request = new FieldLangController.ResumeRequest { ItemIds = [item.ToString("N")] };
        return Read(await server.Controller.ResumeOriginalTitles(request, default)).Body.GetProperty("Resumed").GetInt32();
    }
}
