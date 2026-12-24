using MediaBrowser.Model.Entities;
using static FakeServer;

/// <summary>Stale items, the configuration file and the title journal.</summary>
public static class StateRegressions
{
    [Regression("AUDIT-001", "an edit made while a sweep runs survives the sweep")]
    public static async Task EditDuringSweepSurvives(FakeServer server)
    {
        var (first, second) = TwoMoviesWithOverviewRule(server);
        Once(server, () => server.Edit(second, item => item.Name = "Edited by a person"));

        await server.Sweep();

        Expect.Equal("Edited by a person", server.Stored(second).Name, "stored title");
        Expect.Equal("Türkçe 2", server.Stored(second).Overview, "stored description");
        Expect.Equal("Türkçe 1", server.Stored(first).Overview, "stored description of the first movie");
    }

    [Regression("AUDIT-001", "a full item lock set while a sweep runs is respected")]
    public static async Task LockDuringSweepIsRespected(FakeServer server)
    {
        var (_, second) = TwoMoviesWithOverviewRule(server);
        Once(server, () => server.Edit(second, item => item.IsLocked = true));

        await server.Sweep();

        Expect.True(server.Stored(second).IsLocked, "The lock was written back as unlocked");
        Expect.Equal(0, server.Writes.GetValueOrDefault(second), "writes to the locked movie");
    }

    [Regression("AUDIT-001", "a rollback during a sweep is not undone by the sweep")]
    public static async Task RollbackDuringSweepIsNotUndone(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        var ids = Enumerable.Range(1, 3).Select(n =>
        {
            server.Tmdb[n].OriginalTitle = "Oryginał " + n;
            server.Tmdb[n].Overviews["tr"] = "Türkçe " + n;
            return server.AddMovie("Title " + n, n, library);
        }).ToList();
        await server.ApproveLibraries();
        await server.Sweep();
        Expect.Equal("Oryginał 3", server.Stored(ids[2]).Name, "title before the rollback");
        server.SaveSettings(c => c.Libraries[0].Rules.Add(Rule("Movie", "Overview", "tr")));
        Task? rollback = null;
        // The sweep holds the gate during a lookup, so the rollback runs before the next item.
        Once(server, () => rollback = server.Rollback());

        await server.Sweep();
        await rollback!;

        for (var n = 0; n < ids.Count; n++)
        {
            Expect.Equal("Title " + (n + 1), server.Stored(ids[n]).Name, "title after the rollback");
            Expect.True(!server.Stored(ids[n]).LockedFields.Contains(MetadataField.Name), "The title lock came back");
        }
    }

    [Regression("AUDIT-001", "an item deleted while a sweep runs is not created again")]
    public static async Task DeletedItemIsNotRecreated(FakeServer server)
    {
        var (_, second) = TwoMoviesWithOverviewRule(server);
        Once(server, () => server.Delete(second));

        await server.Sweep();

        Expect.True(!server.Exists(second), "The deleted movie was written back");
    }

    [Regression("AUDIT-001", "an item deleted while the sweep waits for its turn is not created again")]
    public static async Task ItemDeletedWhileWaitingIsNotRecreated(FakeServer server)
    {
        var (_, second) = TwoMoviesWithOverviewRule(server);
        Task? deletion = null;
        // Queued behind the first movie, and therefore before the sweep's request for the second one.
        Once(server, () => deletion = Gate.WaitAsync().ContinueWith(_ =>
        {
            Thread.Sleep(50);
            server.Delete(second);
            Gate.Release();
        }));

        await server.Sweep();
        await deletion!;

        Expect.True(!server.Exists(second), "The deleted movie was written back");
    }

    [Regression("AUDIT-001", "a failed item write is repeated by the next sweep")]
    public static async Task FailedWriteIsRepeated(FakeServer server)
    {
        var (first, _) = TwoMoviesWithOverviewRule(server);
        server.BeforeItemWrite = item =>
        {
            if (item.Id == first)
            {
                server.BeforeItemWrite = null;
                throw new IOException("Simulated repository failure");
            }
        };

        await server.Sweep();
        Expect.True(server.Stored(first).Overview is null, "The failed write reached the database");
        await server.Sweep();

        Expect.Equal("Türkçe 1", server.Stored(first).Overview, "stored description after the second sweep");
    }

    [Regression("AUDIT-012", "saving settings waits for one item, not for the whole sweep")]
    public static async Task SettingsSaveDoesNotStarve(FakeServer server)
    {
        server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        for (var round = 0; round < 15; round++)
        {
            var key = "key-" + round;
            await Gate.WaitAsync();
            var save = new Thread(() => server.SaveSettings(c => c.TmdbApiKey = key));
            save.Start();
            WaitUntilBlocked(save);
            // What a sweep does between two items.
            Gate.Release();
            await Gate.WaitAsync();
            var isSaved = server.Config.TmdbApiKey == key;
            Gate.Release();
            save.Join();

            Expect.True(isSaved, "The sweep went first although the save was already waiting");
            Expect.Equal(key, server.Config.TmdbApiKey, "key after the save");
        }
    }

    // A fixed delay is not enough on a busy machine, where the thread may not even have started.
    private static void WaitUntilBlocked(Thread thread)
    {
        const int RequiredSamples = 5;
        var deadline = DateTime.UtcNow.AddSeconds(30);
        for (var blocked = 0; blocked < RequiredSamples;)
        {
            Expect.True(DateTime.UtcNow < deadline && thread.IsAlive, "The save did not wait for the gate");
            Thread.Sleep(2);
            blocked = thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin) ? blocked + 1 : 0;
        }
    }

    [Regression("AUDIT-002", "a truncated configuration file is restored from the previous save")]
    public static Task TruncatedConfigurationIsRestored(FakeServer server)
    {
        ManagedMovie(server);
        server.Plugin.SaveConfiguration();
        server.Plugin.SaveConfiguration();
        File.WriteAllText(server.Plugin.ConfigurationFilePath, string.Empty);

        server.Restart();

        ExpectState(server);
        return Task.CompletedTask;
    }

    [Regression("AUDIT-002", "a save that fails half way leaves the previous file intact")]
    public static Task FailedSaveKeepsThePreviousFile(FakeServer server)
    {
        ManagedMovie(server);
        server.Plugin.SaveConfiguration();
        server.AfterTruncation = _ => throw new IOException("Simulated full disk");
        try { server.Plugin.SaveConfiguration(); } catch (IOException) { }
        server.AfterTruncation = null;

        server.Restart();

        ExpectState(server);
        return Task.CompletedTask;
    }

    [Regression("AUDIT-002", "a configuration file that cannot be opened is not replaced with defaults")]
    public static Task InaccessibleFileIsNotReplaced(FakeServer server)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
        {
            return Task.CompletedTask;
        }

        ManagedMovie(server);
        server.Plugin.SaveConfiguration();
        var path = server.Plugin.ConfigurationFilePath;
        File.SetUnixFileMode(path, UnixFileMode.None);
        try { server.Restart(); _ = server.Config; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        server.Restart();

        ExpectState(server);
        return Task.CompletedTask;
    }

    [Regression("AUDIT-002", "the configuration file keeps its permissions")]
    public static Task PermissionsAreKept(FakeServer server)
    {
        if (OperatingSystem.IsWindows())
        {
            return Task.CompletedTask;
        }

        server.Plugin.SaveConfiguration();
        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(server.Plugin.ConfigurationFilePath, Private);
        server.Plugin.SaveConfiguration();

        foreach (var file in Directory.EnumerateFiles(server.ConfigurationDirectory))
        {
            Expect.Equal(Private, File.GetUnixFileMode(file), Path.GetFileName(file));
        }

        return Task.CompletedTask;
    }

    [Regression("AUDIT-014", "a sweep does not rewrite the whole journal for every title")]
    public static async Task JournalWritesGrowLinearly(FakeServer server)
    {
        var small = await BytesWrittenFor(40);
        var large = await BytesWrittenFor(160);

        Expect.True(large < small * 6, $"Four times as many titles wrote {(double)large / small:F1} times as many bytes");
    }

    [Regression("AUDIT-014", "journal entries survive a stop in the middle of a sweep")]
    public static async Task JournalSurvivesAbruptStop(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        var ids = Enumerable.Range(1, 3).Select(n =>
        {
            server.Tmdb[n].OriginalTitle = "Oryginał " + n;
            return server.AddMovie("Title " + n, n, library);
        }).ToList();
        await server.ApproveLibraries();
        var snapshot = Directory.CreateTempSubdirectory("fieldlang-crash-");
        try
        {
            var writes = 0;
            server.BeforeItemWrite = _ =>
            {
                if (++writes == 2)
                {
                    CopyDirectory(server.ConfigurationDirectory, snapshot.FullName);
                }
            };
            await server.Sweep();

            using var restarted = new FakeServer(snapshot.FullName);
            Expect.Equal(2, restarted.Config.OriginalTitleBackups.Count, "journal entries after the restart");
            Expect.True(restarted.Backup(ids[0]) is { OriginalName: "Title 1", PendingWrite: false }, "The finished title is missing");
            Expect.True(restarted.Backup(ids[1]) is { OriginalName: "Title 2", PendingWrite: true }, "The unfinished title is missing");
        }
        finally
        {
            snapshot.Delete(recursive: true);
        }
    }

    [Regression("AUDIT-015", "a control character in a current title does not damage the configuration")]
    public static async Task ControlCharacterInTitleIsSkipped(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalTitle = "Oryginał 1";
        server.Tmdb[2].OriginalTitle = "Oryginał 2";
        server.Tmdb[3].OriginalTitle = "Oryginał 3";
        var broken = server.AddMovie("Broken\u0001title", 1, library);
        var brokenSort = server.AddMovie("Title 2", 2, library);
        server.Edit(brokenSort, item => item.ForcedSortName = "half \ud83d pair");
        var good = server.AddMovie("Title 3 \ud83d\ude00", 3, library);
        await server.ApproveLibraries();

        await server.Sweep();
        server.Restart();

        Expect.Equal(1, server.Config.Libraries.Count, "libraries after the restart");
        Expect.Equal("Oryginał 3", server.Stored(good).Name, "title of the normal movie");
        Expect.Equal("Title 3 \ud83d\ude00", server.Backup(good)?.OriginalName, "journaled title");
        Expect.Equal("Broken\u0001title", server.Stored(broken).Name, "title that cannot be backed up");
        Expect.Equal("Title 2", server.Stored(brokenSort).Name, "title whose sort name cannot be backed up");
    }

    [Regression("AUDIT-015", "settings that could not be read back are refused and the file stays intact")]
    public static async Task UnreadableSettingsAreRefused(FakeServer server)
    {
        server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));

        // Accepted by the XML writer, but not by the reader that Jellyfin uses at the next start.
        await Expect.Throws(
            () => Task.Run(() => server.SaveSettings(c => c.Libraries[0].LibraryName = "Bad\u0001name")),
            "Settings that cannot be read back were accepted");
        server.Restart();

        Expect.Equal("Movies", server.Config.Libraries.Single().LibraryName, "library after the restart");
        Expect.Equal("test-key", server.Config.TmdbApiKey, "API key after the restart");
    }

    [Regression("AUDIT-016", "settings that could not be saved do not take effect")]
    public static async Task FailedSettingsSaveDoesNotTakeEffect(FakeServer server)
    {
        server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Plugin.SaveConfiguration();
        server.AfterTruncation = _ => throw new IOException("Simulated full disk");

        await Expect.Throws(() => { server.SaveSettings(c => c.Libraries[0].Rules[0].Language = "de"); return Task.CompletedTask; },
            "The failed save was reported as a success");

        Expect.Equal("tr", server.Config.Libraries[0].Rules[0].Language, "active language after the failed save");
    }

    [Regression("AUDIT-016", "an approval that could not be saved does not take effect")]
    public static async Task FailedApprovalDoesNotTakeEffect(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.Tmdb[1].OriginalTitle = "Oryginał";
        var movie = server.AddMovie("Title", 1, library);
        server.Plugin.SaveConfiguration();
        var token = (await server.Preview()).Body.GetProperty("Token").GetString()!;
        server.AfterTruncation = _ => throw new IOException("Simulated full disk");
        await Expect.Throws(() => server.Approve(token), "The failed approval was reported as a success");
        server.AfterTruncation = null;

        await server.Sweep();

        Expect.Equal("Title", server.Stored(movie).Name, "title after the failed approval");
    }

    [Regression("AUDIT-016", "a rollback that could not be saved keeps rules and approvals")]
    public static async Task FailedRollbackKeepsRules(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        server.AddMovie("Title", 1, library);
        server.Tmdb[1].OriginalTitle = "Oryginał";
        await server.ApproveLibraries();
        server.AfterTruncation = _ => throw new IOException("Simulated full disk");

        await Expect.Throws(server.Rollback, "The failed rollback was reported as a success");

        Expect.Equal(1, server.Config.Libraries[0].Rules.Count, "rules after the failed rollback");
        Expect.Equal(1, server.Config.OriginalTitleApprovedScopes.Count, "approvals after the failed rollback");
    }

    private static (Guid First, Guid Second) TwoMoviesWithOverviewRule(FakeServer server)
    {
        var library = server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Tmdb[1].Overviews["tr"] = "Türkçe 1";
        server.Tmdb[2].Overviews["tr"] = "Türkçe 2";
        return (server.AddMovie("Movie 1", 1, library), server.AddMovie("Movie 2", 2, library));
    }

    /// <summary>Runs an action during the next TMDb request, while the sweep handles its first item.</summary>
    private static void Once(FakeServer server, Action action) => server.Tmdb.Intercept = _ =>
    {
        server.Tmdb.Intercept = null;
        action();
        return null;
    };

    private static void ManagedMovie(FakeServer server)
    {
        server.AddLibrary("Movies", Rule("Movie", "Overview", "tr"));
        server.Config.OriginalTitleBackups.Add(new() { ItemId = "00000000000000000000000000000001", OriginalName = "Zażółć" });
    }

    private static void ExpectState(FakeServer server)
    {
        Expect.Equal("test-key", server.Config.TmdbApiKey, "API key after the restart");
        Expect.Equal(1, server.Config.Libraries.Count, "libraries after the restart");
        Expect.Equal("Zażółć", server.Config.OriginalTitleBackups.SingleOrDefault()?.OriginalName, "journaled title after the restart");
    }

    private static async Task<long> BytesWrittenFor(int titles)
    {
        using var server = new FakeServer();
        var library = server.AddLibrary("Movies", Rule("Movie", "OriginalTitle"));
        for (var n = 1; n <= titles; n++)
        {
            server.Tmdb[n].OriginalTitle = "Oryginał " + n;
            server.AddMovie("Title " + n, n, library);
        }

        await server.ApproveLibraries();
        server.Saves.Clear();
        await server.Sweep();
        return server.Saves.Sum(s => s.Bytes);
    }
}
