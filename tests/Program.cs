using System.Reflection;
using System.Net;
using System.Text;
using System.Xml.Serialization;
using Jellyfin.Plugin.FieldLang;
using Jellyfin.Plugin.FieldLang.Api;
using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.Tmdb;
using Jellyfin.Plugin.FieldLang.ScheduledTasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

var passed = 0;
BaseItem.ConfigurationManager = Stub<IServerConfigurationManager>.Create((method, args) =>
    method.Name == "get_Configuration" ? new ServerConfiguration() : null);
void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
    passed++;
}

var config = new PluginConfiguration();
var serialized = new List<string>();
var failNextConfigSave = false;
using var workspace = new TestWorkspace();
var paths = Stub<IApplicationPaths>.Create((method, args) => method.Name.StartsWith("get_") ? workspace.Path : null);
var serializer = Stub<IXmlSerializer>.Create((method, args) =>
{
    if (method.Name == "DeserializeFromFile")
    {
        var file = (string)args![1]!;
        if (!File.Exists(file)) return config;
        using var input = File.OpenRead(file);
        return new XmlSerializer((Type)args[0]!).Deserialize(input);
    }
    if (method.Name == "SerializeToFile")
    {
        if (failNextConfigSave)
        {
            failNextConfigSave = false;
            throw new IOException("Simulated configuration write failure");
        }
        var file = (string)args![1]!;
        if (!file.StartsWith(workspace.Path + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new Exception("Test configuration must stay in its own temporary directory");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        using var output = File.Create(file);
        new XmlSerializer(args[0]!.GetType()).Serialize(output, args[0]);
        serialized.Add(System.Text.Json.JsonSerializer.Serialize(args[0]));
    }
    return null;
});
var plugin = new Plugin(paths, serializer);
plugin.UpdateConfiguration(config);
config = plugin.Configuration;
var folder = new CollectionFolder { Id = Guid.NewGuid() };
var items = new List<BaseItem>();
var libraryQueries = 0;
var library = Stub<ILibraryManager>.Create((method, args) =>
{
    if (method.Name is "GetItemList" or "GetItemIds") libraryQueries++;
    return method.Name switch
    {
        "GetCollectionFolders" => new List<Folder> { folder },
        "GetItemList" => items,
        "GetItemIds" => items.Select(i => i.Id).ToList(),
        "GetItemById" => items.Append(folder).FirstOrDefault(i => i.Id == (Guid)args![0]!),
        _ => null,
    };
});
var handler = new TmdbHandler();
var tmdb = new TmdbLocalizedClient(new ClientFactory(handler), NullLogger<TmdbLocalizedClient>.Instance);
var applier = new FieldLangApplier(library, tmdb, NullLogger<FieldLangApplier>.Instance);
var controller = new FieldLangController(library);
config.TmdbApiKey = "test-key";
config.Libraries.Add(new() { LibraryId = folder.Id.ToString("N"), Rules = new()
{
    new() { ItemType = "Movie", Field = "OriginalTitle", Lock = false },
    new() { ItemType = "Movie", Field = "Name", Language = "en" },
    new() { ItemType = "Movie", Field = "Overview", Language = "en" },
} });

var polish = new TestMovie { Id = Guid.NewGuid(), Name = "English translation", OriginalTitle = "Zażółć gęślą jaźń", Overview = "Unchanged description", ForcedSortName = "My custom sorting" };
polish.SetProviderId(MetadataProvider.Tmdb, "333");
items.Add(polish);
Check(!await applier.ApplyOriginalTitleOnlyAsync(polish, default) && polish.Writes == 0 && polish.LockedFields.Length == 0,
    "Unapproved rules must not change titles or locks");

// Samples use only the original-title rule even with unrelated field rules configured.
var dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(applier, default)).Result!;
var json = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value);
var token = json.GetProperty("Token").GetString()!;
Check(polish.Writes == 0 && config.OriginalTitleBackups.Count == 0, "Dry-run must be read-only");
await controller.ApproveOriginalTitles(new() { Token = token, ItemIds = new() { polish.Id.ToString("N") } }, applier, default);
Check(polish.Name == polish.OriginalTitle && polish.Writes == 1, "Selected sample should use its original title");
Check(polish.Overview == "Unchanged description" && polish.ForcedSortName == "My custom sorting", "Samples must preserve description and manual sort title");
Check(polish.LockedFields.Contains(MetadataField.Name), "Original title must be locked even with legacy Lock=false");
Check(serialized.Any(s => s.Contains("English translation") && s.Contains("\"PendingWrite\":true")), "Backup must be saved before title update");
Check(File.ReadAllText(plugin.ConfigurationFilePath).Contains("Zażółć gęślą jaźń"), "XML configuration must preserve Polish title text");
plugin = new Plugin(paths, serializer);
config = plugin.Configuration;
Check(config.OriginalTitleBackups.Single().LastAppliedName == polish.Name
    && config.OriginalTitleApprovals.Single().RuleScopes.Count == 1,
    "Restart must restore XML-backed journal and sample approval scopes");
var unchanged = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
unchanged.OriginalTitleApprovals.Clear();
plugin.UpdateConfiguration(unchanged);
config = plugin.Configuration;
Check(config.OriginalTitleApprovals.Count == 1, "Unchanged dashboard saves must preserve server-owned sample approvals");
unchanged = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
unchanged.Libraries[0].LibraryName = "Renamed library";
unchanged.TmdbApiKey = "another-test-key";
unchanged.Libraries[0].Rules.First(r => r.Field == "Overview").Language = "pl";
plugin.UpdateConfiguration(unchanged);
config = plugin.Configuration;
Check(config.OriginalTitleApprovals.Count == 1, "Library renames, API key changes, and unrelated field rules must preserve sample approvals");
Check(!await applier.ApplyOriginalTitleOnlyAsync(polish, default) && polish.Writes == 1, "Repeat application must be idempotent");

polish.Name = "My deliberate title";
Check(!await applier.ApplyOriginalTitleOnlyAsync(polish, default) && polish.Name == "My deliberate title", "Later manual title must be preserved");
Check((await applier.PreviewOriginalTitleAsync(polish, default))!.ProposedTitle is null, "Preview must match manual-edit preservation");

var manual = new TestMovie { Id = Guid.NewGuid(), Name = "Existing custom title", OriginalTitle = "Provider original", LockedFields = new[] { MetadataField.Name } };
items.Add(manual);
Check((await applier.PreviewOriginalTitleAsync(manual, default))!.ProposedTitle is null, "Existing manual title locks must be skipped");

// Library approval permits new imports but still respects manual locks.
dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(applier, default)).Result!;
token = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value).GetProperty("Token").GetString()!;
await controller.ApproveOriginalTitles(new() { Token = token, ApproveLibraries = true }, applier, default);
Check(!await applier.ApplyOriginalTitleOnlyAsync(manual, default), "Library approval must not override manual locks");
var english = new TestMovie { Id = Guid.NewGuid(), Name = "English original", OriginalTitle = "English original" };
items.Add(english);
Check((await applier.PreviewOriginalTitleAsync(english, default))!.WouldChange, "Preview must disclose a lock-only metadata change");
Check(await applier.ApplyOriginalTitleOnlyAsync(english, default) && english.Name == "English original", "Already-correct imported titles must be tracked and locked");
Check(!await applier.ApplyOriginalTitleOnlyAsync(english, default) && english.Writes == 1, "Already-correct titles must be idempotent after locking");
var japanese = new TestMovie { Id = Guid.NewGuid(), Name = "Translation", OriginalTitle = "\0invalid" };
japanese.SortName = "translation";
japanese.SetProviderId(MetadataProvider.Tmdb, "123");
items.Add(japanese);
Check(await applier.ApplyOriginalTitleOnlyAsync(japanese, default) && japanese.Name == "日本語の原題", "Invalid local original title must fall back to TMDb original_title");
Check(japanese.SortName != "translation", "Changing display title must invalidate cached automatic sorting");
japanese.ForcedSortName = "Later manual sort";

var interrupted = new TestMovie { Id = Guid.NewGuid(), Name = "Before", OriginalTitle = "After", FailNextWrite = true };
items.Add(interrupted);
try { await applier.ApplyOriginalTitleOnlyAsync(interrupted, default); } catch (IOException) { }
Check(config.OriginalTitleBackups.Single(b => b.ItemId == interrupted.Id.ToString("N")).PendingWrite, "Failed metadata write must retain its recovery journal");
plugin = new Plugin(paths, serializer);
config = plugin.Configuration;
Check(config.OriginalTitleBackups.Single(b => b.ItemId == interrupted.Id.ToString("N")).PendingWrite,
    "Pending writes must survive a real XML-backed plugin restart");
interrupted.OriginalTitle = "Updated upstream original";
interrupted.FailNextWrite = true;
try { await applier.ApplyOriginalTitleOnlyAsync(interrupted, default); } catch (IOException) { }
Check(config.OriginalTitleBackups.Single(b => b.ItemId == interrupted.Id.ToString("N")).PendingPreviousName == "Before",
    "Repeated failed writes must not replace the last committed title with a cached uncommitted title");
// Simulate reloading the unchanged database row after a restart.
interrupted.Name = "Before";
interrupted.LockedFields = Array.Empty<MetadataField>();
Check(await applier.ApplyOriginalTitleOnlyAsync(interrupted, default), "Interrupted write must be retryable");

config.Libraries[0].Rules.Add(new() { ItemType = "Series", Field = "OriginalTitle" });
config.Libraries[0].Rules.Add(new() { ItemType = "Series", Field = "Name", Language = "en" });
var series = new TestSeries { Id = Guid.NewGuid(), Name = "Series translation" };
series.SetProviderId(MetadataProvider.Tmdb, "456");
items.Add(series);
dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(applier, default)).Result!;
token = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value).GetProperty("Token").GetString()!;
await controller.ApproveOriginalTitles(new() { Token = token, ApproveLibraries = true }, applier, default);
Check(await applier.ApplyAsync(series, default) && series.Name == "Série originale", "Series must use original_name and suppress conflicting localized titles");
Check(!await applier.ApplyAsync(series, default) && series.Writes == 1, "Conflicting title rules must not cause repeat writes");

var lockedLater = new TestMovie { Id = Guid.NewGuid(), Name = "Before lock", OriginalTitle = "Managed title" };
items.Add(lockedLater);
await applier.ApplyOriginalTitleOnlyAsync(lockedLater, default);
lockedLater.IsLocked = true;
lockedLater.OriginalTitle = "Upstream changed title";
lockedLater.Overview = "Manually locked description";
lockedLater.SetProviderId(MetadataProvider.Tmdb, "987");
Check((await applier.PreviewOriginalTitleAsync(lockedLater, default))!.ProposedTitle is null,
    "Preview must respect a full item lock added after initial management");
Check(!await applier.ApplyOriginalTitleOnlyAsync(lockedLater, default)
    && lockedLater.Name == "Managed title" && lockedLater.Writes == 1,
    "Application must not overwrite a managed item that is now fully locked");
Check(!await applier.ApplyAsync(lockedLater, default) && lockedLater.Overview == "Manually locked description",
    "Full item locks must block every configured field rule, including descriptions");

var missing = new TestMovie { Id = Guid.NewGuid(), Name = "Keep existing title" };
missing.SetProviderId(MetadataProvider.Tmdb, "404");
items.Add(missing);
Check(!await applier.ApplyOriginalTitleOnlyAsync(missing, default)
    && missing.Name == "Keep existing title" && missing.LockedFields.Length == 0,
    "Missing original titles must preserve the display title without locking it");

// Removing the title lock relinquishes ownership, even before another application detects it.
var unlockedTitle = new TestMovie { Id = Guid.NewGuid(), Name = "Before unlocking", OriginalTitle = "Original unlocked title" };
items.Add(unlockedTitle);
await applier.ApplyOriginalTitleOnlyAsync(unlockedTitle, default);
unlockedTitle.LockedFields = Array.Empty<MetadataField>();

// Metadata APIs may send a stale copy of server-owned state along with edited settings.
var incoming = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
incoming.OriginalTitleBackups.Clear();
incoming.OriginalTitleApprovedScopes.Clear();
plugin.UpdateConfiguration(incoming);
config = plugin.Configuration;
Check(config.OriginalTitleBackups.Count > 0 && config.OriginalTitleApprovedScopes.Count > 0,
    "Stale dashboard saves must preserve journal and library approvals");
Check(!config.Libraries[0].Rules.Any(r => r.Field == "Name"), "Saved original-title rules must remove conflicting localized title rules");
Check(config.Libraries[0].Rules.Where(r => r.Field == "OriginalTitle").All(r => r.Lock), "Saved original-title rules must enforce lock protection");
var staleApproval = await controller.ApproveOriginalTitles(new() { Token = token, ApproveLibraries = true }, applier, default);
Check(staleApproval.Result is ConflictObjectResult, "Settings changes must invalidate reviewed tokens");

// An interrupted rollback can safely resume without mistaking its own restored title for an edit.
japanese.FailNextWrite = true;
try { await controller.RollbackOriginalTitles(default); } catch (IOException) { }
Check(config.OriginalTitleBackups.Single(b => b.ItemId == japanese.Id.ToString("N")).PendingRollback,
    "Interrupted rollback must retain a durable recovery marker");
plugin = new Plugin(paths, serializer);
config = plugin.Configuration;
Check(config.OriginalTitleBackups.Single(b => b.ItemId == japanese.Id.ToString("N")).PendingRollback,
    "Pending rollback must survive a real XML-backed plugin restart");

await controller.RollbackOriginalTitles(default);
Check(japanese.Name == "Translation" && japanese.ForcedSortName == "Later manual sort", "Rollback must restore display title and preserve subsequent manual sorting");
Check(!japanese.LockedFields.Contains(MetadataField.Name), "Rollback must remove only the title lock it added");
Check(manual.LockedFields.Contains(MetadataField.Name) && polish.Name == "My deliberate title", "Rollback must preserve manual edits and pre-existing locks");
Check(!await applier.ApplyOriginalTitleOnlyAsync(japanese, default) && config.OriginalTitleApprovedScopes.Count == 0, "Rollback must prevent the next task reapplying titles");
Check(lockedLater.Name == "Managed title" && lockedLater.Writes == 1
    && lockedLater.LockedFields.Contains(MetadataField.Name),
    "Rollback must preserve titles and locks of fully locked items");
Check(config.OriginalTitleBackups.Any(b => b.ItemId == lockedLater.Id.ToString("N")),
    "Rollback must retain the backup for an item skipped because it is fully locked");
Check(unlockedTitle.Name == "Original unlocked title" && unlockedTitle.Writes == 1
    && config.OriginalTitleBackups.Any(b => b.ItemId == unlockedTitle.Id.ToString("N")),
    "Rollback must preserve a title whose lock was removed without requiring an intervening task run");
unlockedTitle.LockedFields = new[] { MetadataField.Name };
lockedLater.IsLocked = false;
await controller.RollbackOriginalTitles(default);
Check(lockedLater.Name == "Before lock" && !lockedLater.LockedFields.Contains(MetadataField.Name),
    "Unlocking a previously skipped item must allow a later deliberate rollback");
Check(unlockedTitle.Name == "Before unlocking" && unlockedTitle.LockedFields.Length == 0,
    "Restoring title protection must allow a deliberate rollback of the retained backup");

// Approvals survive unrelated settings changes, but removing their title rule revokes them.
config.Libraries[0].Rules.Add(new() { ItemType = "Movie", Field = "OriginalTitle" });
var reapprove = new TestMovie { Id = Guid.NewGuid(), Name = "Translation", OriginalTitle = "Unknown" };
items.Add(reapprove);
dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(applier, default)).Result!;
token = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value).GetProperty("Token").GetString()!;
await controller.ApproveOriginalTitles(new() { Token = token, ItemIds = new() { reapprove.Id.ToString("N") } }, applier, default);
Check(reapprove.Name == "Unknown", "An original title named Unknown must not be discarded as a placeholder");
unchanged = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
unchanged.Libraries[0].Rules.Add(new() { ItemType = "Series", Field = "OriginalTitle" });
plugin.UpdateConfiguration(unchanged);
config = plugin.Configuration;
Check(config.OriginalTitleApprovals.Count == 1, "Adding another item type's rule must preserve the approved movie sample");
unchanged = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
unchanged.Libraries[0].Rules.RemoveAll(r => r.Field == "OriginalTitle" && r.ItemType == "Series");
plugin.UpdateConfiguration(unchanged);
config = plugin.Configuration;
Check(config.OriginalTitleApprovals.Count == 1, "Removing another item type's rule must preserve the approved movie sample");
unchanged = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
unchanged.Libraries[0].Rules.RemoveAll(r => r.Field == "OriginalTitle");
plugin.UpdateConfiguration(unchanged);
config = plugin.Configuration;
Check(config.OriginalTitleApprovals.Count == 0, "Removing the approving title rule must revoke its sample approvals");

// Regression for the existing count-based lock comparison: one removal plus one addition. The lock
// comes from a version that did not record its locks, which is what this setting means.
config.FieldLockOwnershipTracked = false;
config.Libraries[0].Rules = new()
{
    new() { ItemType = "Movie", Field = "Name", Language = "en", Lock = false },
    new() { ItemType = "Movie", Field = "Overview", Language = "en", Lock = true },
};
var lockSwap = new TestMovie { Id = Guid.NewGuid(), Name = "Localized title", Overview = "Provider description", LockedFields = new[] { MetadataField.Name } };
lockSwap.SetProviderId(MetadataProvider.Tmdb, "999");
Check(await applier.ApplyAsync(lockSwap, default)
    && lockSwap.LockedFields.SequenceEqual(new[] { MetadataField.Overview }),
    "Equal-sized lock swaps must actually be persisted");
var backup = new OriginalTitleBackup { OriginalName = "First", LastAppliedName = "Third", PendingPreviousName = "Second", PendingWrite = true };
Check(OriginalTitlePolicy.PreservationReason("Second", true, false, null, backup) is null, "Second interrupted title update must recover from its immediately previous title");
Check(OriginalTitlePolicy.PreservationReason("Custom", true, false, null, backup) is not null, "Interrupted writes must protect unrelated edits");
Check(!OriginalTitlePolicy.IsValidTitle("\nBad title"), "Malformed titles must be rejected");
Check(OriginalTitlePolicy.IsValidTitle("Unknown") && OriginalTitlePolicy.IsValidTitle("Null")
    && OriginalTitlePolicy.IsValidTitle("N/A"), "Valid title words must not be blacklisted");
Check(!OriginalTitlePolicy.IsValidTitle("   "), "Whitespace-only title data must be rejected");
var timeoutHandler = new TimeoutOnceHandler();
var timeoutClient = new TmdbLocalizedClient(new ClientFactory(timeoutHandler), NullLogger<TmdbLocalizedClient>.Instance);
Check(await timeoutClient.GetMovieOriginalTitleAsync("1", default) is null, "TMDb original-title timeout must skip the item rather than cancel the task");
Check(await timeoutClient.GetMovieOriginalTitleAsync("1", default) == "Recovered original", "TMDb timeout must not cache failure and must be retryable");
timeoutHandler.FailNext = true;
Check(await timeoutClient.GetMovieAsync("2", "en", default) is null, "Localized-field timeout must also skip the item");
Check((await timeoutClient.GetMovieAsync("2", "en", default))?.Name == "Recovered localized", "Localized-field timeout must be retryable");
using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
var cancellationPropagated = false;
try { await timeoutClient.GetMovieOriginalTitleAsync("3", cancelled.Token); }
catch (OperationCanceledException) { cancellationPropagated = true; }
Check(cancellationPropagated, "Actual user cancellation must still propagate");
Check(OriginalTitlePolicy.EffectiveRules(new[] { new FieldLanguageRule { ItemType = "Episode", Field = "OriginalTitle" } }, "Episode").Count == 0, "Episode original-title rules must be rejected server-side");
// Exercise the scheduled task itself to verify later items still run after a timeout.
config.Libraries[0].Rules = new() { new() { ItemType = "Movie", Field = "OriginalTitle" } };
config.OriginalTitleApprovedScopes.Add(folder.Id.ToString("N") + ":Movie");
items.Clear();
var timedOutItem = new TestMovie { Id = Guid.NewGuid(), Name = "Timed out item" };
timedOutItem.SetProviderId(MetadataProvider.Tmdb, "900");
var afterTimeout = new TestMovie { Id = Guid.NewGuid(), Name = "Translated title", OriginalTitle = "Original after timeout" };
items.Add(timedOutItem);
items.Add(afterTimeout);
timeoutHandler.FailNext = true;
var timeoutApplier = new FieldLangApplier(library, timeoutClient, NullLogger<FieldLangApplier>.Instance);
var sweep = new ApplyFieldLanguagesTask(library, timeoutApplier, timeoutClient, NullLogger<ApplyFieldLanguagesTask>.Instance);
var progress = new RecordedProgress();
await sweep.ExecuteAsync(progress, default);
Check(timedOutItem.Writes == 0 && afterTimeout.Writes == 1 && progress.Last == 100,
    "A TMDb timeout must not stop the scheduled task from applying later items");

items.Clear();
var emptyProgress = new RecordedProgress();
await sweep.ExecuteAsync(emptyProgress, default);
Check(emptyProgress.Last == 100, "An empty library sweep must report completion");

var repositoryTimeout = new TestMovie { Id = Guid.NewGuid(), Name = "Before repository timeout", OriginalTitle = "After repository timeout", CancelNextWrite = true };
var afterRepositoryTimeout = new TestMovie { Id = Guid.NewGuid(), Name = "Next translation", OriginalTitle = "Next original" };
items.Add(repositoryTimeout);
items.Add(afterRepositoryTimeout);
await sweep.ExecuteAsync(progress, default);
Check(repositoryTimeout.Writes == 0 && afterRepositoryTimeout.Writes == 1 && progress.Last == 100,
    "Repository cancellation without task cancellation must skip only the failing item");
Check(config.OriginalTitleBackups.Single(b => b.ItemId == repositoryTimeout.Id.ToString("N")).PendingWrite,
    "A repository timeout must retain the pending recovery record");
await sweep.ExecuteAsync(progress, default);
Check(repositoryTimeout.Writes == 1 && afterRepositoryTimeout.Writes == 1,
    "The next sweep must recover the timed-out write without rewriting successful items");
var sweepCancelled = false;
try { await sweep.ExecuteAsync(progress, cancelled.Token); }
catch (OperationCanceledException) { sweepCancelled = true; }
Check(sweepCancelled, "Actual scheduled-task cancellation must still propagate");
Check(typeof(Plugin).Assembly.GetName().Version?.ToString()
    == System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Plugin).Assembly.Location).FileVersion,
    "Plugin assembly and file release versions must agree");

// Remote lookups may overlap a dashboard metadata lock. Stage responses before any item edits.
config.Libraries[0].Rules = new()
{
    new() { ItemType = "Movie", Field = "Name", Language = "en" },
    new() { ItemType = "Movie", Field = "Overview", Language = "pl" },
};
var lockDuringLookup = new TestMovie { Id = Guid.NewGuid(), Name = "Before lookup", Overview = "Before description" };
lockDuringLookup.SetProviderId(MetadataProvider.Tmdb, "990");
var raceHandler = new CallbackTmdbHandler(requestNumber =>
{
    if (requestNumber == 2) lockDuringLookup.IsLocked = true;
});
var raceClient = new TmdbLocalizedClient(new ClientFactory(raceHandler), NullLogger<TmdbLocalizedClient>.Instance);
var raceApplier = new FieldLangApplier(library, raceClient, NullLogger<FieldLangApplier>.Instance);
Check(!await raceApplier.ApplyAsync(lockDuringLookup, default) && raceHandler.Requests == 2,
    "A full lock arriving during a later lookup must stop the entire application");
Check(lockDuringLookup.Name == "Before lookup" && lockDuringLookup.Overview == "Before description"
    && lockDuringLookup.Writes == 0 && lockDuringLookup.LockedFields.Length == 0,
    "Earlier fetched rules must not leave cached metadata edits when a later lookup observes a full lock");

config.Libraries[0].Rules = new()
{
    new() { ItemType = "Movie", Field = "OriginalTitle" },
    new() { ItemType = "Movie", Field = "Overview", Language = "en" },
};
var originalDuringLock = new TestMovie { Id = Guid.NewGuid(), Name = "Before original lookup", Overview = "Original description" };
originalDuringLock.SetProviderId(MetadataProvider.Tmdb, "991");
var originalRaceHandler = new CallbackTmdbHandler(requestNumber =>
{
    if (requestNumber == 2) originalDuringLock.IsLocked = true;
});
var originalRaceClient = new TmdbLocalizedClient(new ClientFactory(originalRaceHandler), NullLogger<TmdbLocalizedClient>.Instance);
var originalRaceApplier = new FieldLangApplier(library, originalRaceClient, NullLogger<FieldLangApplier>.Instance);
var backupsBeforeRace = config.OriginalTitleBackups.Count;
Check(!await originalRaceApplier.ApplyAsync(originalDuringLock, default)
    && originalRaceHandler.Requests == 2 && originalDuringLock.Writes == 0,
    "A full lock arriving during the original-title lookup must also block previously fetched description rules");
Check(originalDuringLock.Name == "Before original lookup" && originalDuringLock.Overview == "Original description"
    && config.OriginalTitleBackups.Count == backupsBeforeRace,
    "A blocked lookup must not create partial titles, descriptions, or backups");

config.Libraries[0].Rules = new() { new() { ItemType = "Movie", Field = "Name", Language = "en" } };
var newLockDuringLookup = new TestMovie { Id = Guid.NewGuid(), Name = "Before new lock" };
newLockDuringLookup.SetProviderId(MetadataProvider.Tmdb, "992");
var newLockHandler = new CallbackTmdbHandler(_ => newLockDuringLookup.LockedFields = new[] { MetadataField.Genres });
var newLockClient = new TmdbLocalizedClient(new ClientFactory(newLockHandler), NullLogger<TmdbLocalizedClient>.Instance);
var newLockApplier = new FieldLangApplier(library, newLockClient, NullLogger<FieldLangApplier>.Instance);
Check(await newLockApplier.ApplyAsync(newLockDuringLookup, default)
    && newLockDuringLookup.LockedFields.Contains(MetadataField.Name)
    && newLockDuringLookup.LockedFields.Contains(MetadataField.Genres),
    "Lock arrays must preserve unrelated locks added while a request is in flight");

// Re-enable the rule while an interrupted rollback is pending, then resume rollback after restart.
items.Clear();
config.Libraries[0].Rules = new() { new() { ItemType = "Movie", Field = "OriginalTitle" } };
config.OriginalTitleApprovedScopes = new() { folder.Id.ToString("N") + ":Movie" };
var resumeRollback = new TestMovie { Id = Guid.NewGuid(), Name = "Before interrupted rollback", OriginalTitle = "Managed original" };
items.Add(resumeRollback);
await applier.ApplyOriginalTitleOnlyAsync(resumeRollback, default);
resumeRollback.FailNextWrite = true;
try { await controller.RollbackOriginalTitles(default); } catch (IOException) { }
var pendingRecovery = config.OriginalTitleBackups.Single(b => b.ItemId == resumeRollback.Id.ToString("N"));
Check(pendingRecovery.PendingRollback && !pendingRecovery.ManualOverrideDetected, "Interrupted rollback must start as recoverable, not a manual edit");
config.Libraries[0].Rules.Add(new() { ItemType = "Movie", Field = "OriginalTitle" });
dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(applier, default)).Result!;
token = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value).GetProperty("Token").GetString()!;
Check((await applier.PreviewOriginalTitleAsync(resumeRollback, default))!.Reason.Contains("rollback", StringComparison.OrdinalIgnoreCase),
    "Preview must explain that a pending rollback temporarily blocks title application");
await controller.ApproveOriginalTitles(new() { Token = token, ApproveLibraries = true }, applier, default);
Check(!await applier.ApplyOriginalTitleOnlyAsync(resumeRollback, default)
    && pendingRecovery.PendingRollback && !pendingRecovery.ManualOverrideDetected,
    "Reapproval must not convert pending rollback into a permanent manual override");
plugin = new Plugin(paths, serializer);
config = plugin.Configuration;
Check(config.OriginalTitleBackups.Single(b => b.ItemId == resumeRollback.Id.ToString("N")) is
    { PendingRollback: true, ManualOverrideDetected: false },
    "Recovery state must remain correct in the on-disk XML after reapproval");
await controller.RollbackOriginalTitles(default);
Check(resumeRollback.Name == "Before interrupted rollback"
    && !resumeRollback.LockedFields.Contains(MetadataField.Name)
    && !config.OriginalTitleBackups.Any(b => b.ItemId == resumeRollback.Id.ToString("N")),
    "Rollback must finish after reapproval and restart without losing its recovery record");
// A metadata correction may change the provider identity while TMDb is responding.
config.Libraries[0].Rules = new() { new() { ItemType = "Movie", Field = "OriginalTitle" } };
config.OriginalTitleApprovedScopes = new() { folder.Id.ToString("N") + ":Movie" };
var identityMovie = new TestMovie { Id = Guid.NewGuid(), Name = "Keep corrected movie" };
identityMovie.SetProviderId(MetadataProvider.Tmdb, "1001");
var identityHandler = new CallbackTmdbHandler(_ => identityMovie.SetProviderId(MetadataProvider.Tmdb, "1002"));
var identityClient = new TmdbLocalizedClient(new ClientFactory(identityHandler), NullLogger<TmdbLocalizedClient>.Instance);
var identityApplier = new FieldLangApplier(library, identityClient, NullLogger<FieldLangApplier>.Instance);
var journalCountBeforeIdentity = config.OriginalTitleBackups.Count;
Check(!await identityApplier.ApplyOriginalTitleOnlyAsync(identityMovie, default)
    && identityMovie.Name == "Keep corrected movie" && identityMovie.Writes == 0,
    "A provider correction during lookup must not apply the old movie's original title");
Check(config.OriginalTitleBackups.Count == journalCountBeforeIdentity && identityMovie.LockedFields.Length == 0,
    "A changed provider identity must not acquire title ownership or create a backup");
identityMovie.SetProviderId(MetadataProvider.Tmdb, "1001");
identityApplier.ClearCache();
var identityPreview = await identityApplier.PreviewOriginalTitleAsync(identityMovie, default);
Check(identityPreview is { ProposedTitle: null, WouldChange: false },
    "Dry-run must not propose the old identity's title after an in-flight provider correction");
Check(identityPreview!.Reason.Contains("changed during lookup", StringComparison.Ordinal),
    "Dry-run must explain the changed metadata identity rather than report missing upstream data");
Check(await identityApplier.ApplyOriginalTitleOnlyAsync(identityMovie, default)
    && config.OriginalTitleBackups.Single(b => b.ItemId == identityMovie.Id.ToString("N")).TmdbId == "1002",
    "A subsequent lookup must be able to manage the corrected provider identity");

var populatedDuringLookup = new TestMovie { Id = Guid.NewGuid(), Name = "Before local metadata refresh" };
populatedDuringLookup.SetProviderId(MetadataProvider.Tmdb, "1005");
var populatedHandler = new CallbackTmdbHandler(_ => populatedDuringLookup.OriginalTitle = "Newly populated server original");
var populatedClient = new TmdbLocalizedClient(new ClientFactory(populatedHandler), NullLogger<TmdbLocalizedClient>.Instance);
var populatedApplier = new FieldLangApplier(library, populatedClient, NullLogger<FieldLangApplier>.Instance);
Check(!await populatedApplier.ApplyOriginalTitleOnlyAsync(populatedDuringLookup, default)
    && populatedDuringLookup.Name == "Before local metadata refresh" && populatedDuringLookup.Writes == 0,
    "A local original title populated during lookup must invalidate the stale fallback response");
Check(await populatedApplier.ApplyOriginalTitleOnlyAsync(populatedDuringLookup, default)
    && populatedDuringLookup.Name == "Newly populated server original" && populatedHandler.Requests == 1,
    "The next application must prefer refreshed server OriginalTitle without another TMDb request");

var lockedDuringPreview = new TestMovie { Id = Guid.NewGuid(), Name = "Protected during preview" };
lockedDuringPreview.SetProviderId(MetadataProvider.Tmdb, "1006");
var previewLockHandler = new CallbackTmdbHandler(_ => lockedDuringPreview.IsLocked = true);
var previewLockClient = new TmdbLocalizedClient(new ClientFactory(previewLockHandler), NullLogger<TmdbLocalizedClient>.Instance);
var previewLockApplier = new FieldLangApplier(library, previewLockClient, NullLogger<FieldLangApplier>.Instance);
var lockedPreview = await previewLockApplier.PreviewOriginalTitleAsync(lockedDuringPreview, default);
Check(lockedPreview is { ProposedTitle: null, WouldChange: false }
    && lockedPreview.Reason.Contains("locked", StringComparison.Ordinal),
    "Dry-run must recheck locks added while awaiting the original-title lookup");

var editedDuringPreview = new TestMovie { Id = Guid.NewGuid(), Name = "Before preview edit" };
editedDuringPreview.SetProviderId(MetadataProvider.Tmdb, "1007");
var previewEditHandler = new CallbackTmdbHandler(_ => editedDuringPreview.Name = "Manual edit during preview");
var previewEditClient = new TmdbLocalizedClient(new ClientFactory(previewEditHandler), NullLogger<TmdbLocalizedClient>.Instance);
var previewEditApplier = new FieldLangApplier(library, previewEditClient, NullLogger<FieldLangApplier>.Instance);
var editedPreview = await previewEditApplier.PreviewOriginalTitleAsync(editedDuringPreview, default);
Check(editedPreview is { ProposedTitle: null, WouldChange: false }
    && editedPreview.CurrentTitle == "Manual edit during preview",
    "Dry-run must not offer a concurrently edited title for immediate approval");
Check(lockedDuringPreview.Writes == 0 && editedDuringPreview.Writes == 0
    && !config.OriginalTitleBackups.Any(b => b.ItemId == lockedDuringPreview.Id.ToString("N")
        || b.ItemId == editedDuringPreview.Id.ToString("N")),
    "Concurrent-edit previews must remain non-mutating");

config.Libraries[0].Rules = new()
{
    new() { ItemType = "Movie", Field = "Name", Language = "en" },
    new() { ItemType = "Movie", Field = "Overview", Language = "pl" },
};
var localizedIdentity = new TestMovie { Id = Guid.NewGuid(), Name = "Corrected name", Overview = "Corrected description" };
localizedIdentity.SetProviderId(MetadataProvider.Tmdb, "1003");
var localizedIdentityHandler = new CallbackTmdbHandler(requestNumber =>
{
    if (requestNumber == 2) localizedIdentity.SetProviderId(MetadataProvider.Tmdb, "1004");
});
var localizedIdentityClient = new TmdbLocalizedClient(new ClientFactory(localizedIdentityHandler), NullLogger<TmdbLocalizedClient>.Instance);
var localizedIdentityApplier = new FieldLangApplier(library, localizedIdentityClient, NullLogger<FieldLangApplier>.Instance);
Check(!await localizedIdentityApplier.ApplyAsync(localizedIdentity, default)
    && localizedIdentity.Name == "Corrected name" && localizedIdentity.Overview == "Corrected description"
    && localizedIdentity.Writes == 0 && localizedIdentity.LockedFields.Length == 0,
    "Provider corrections during later localized lookups must discard all staged responses");
// Even lock-only writes require a durable journal after a failed first backup save.
config.Libraries[0].Rules = new() { new() { ItemType = "Movie", Field = "OriginalTitle" } };
config.OriginalTitleApprovedScopes = new() { folder.Id.ToString("N") + ":Movie" };
var failedBackupSave = new TestMovie { Id = Guid.NewGuid(), Name = "Already original", OriginalTitle = "Already original" };
failNextConfigSave = true;
var backupFailureObserved = false;
try { await applier.ApplyOriginalTitleOnlyAsync(failedBackupSave, default); }
catch (IOException) { backupFailureObserved = true; }
Check(backupFailureObserved && failedBackupSave.Writes == 0 && failedBackupSave.LockedFields.Length == 0,
    "A failed initial journal save must prevent even a lock-only metadata write");
var savedBeforeRetry = serialized.Count;
failedBackupSave.BeforeWrite = () => Check(serialized.Count > savedBeforeRetry
    && serialized.Last().Contains(failedBackupSave.Id.ToString("N")),
    "Retry must durably save the pending journal before a lock-only repository write");
Check(await applier.ApplyOriginalTitleOnlyAsync(failedBackupSave, default) && failedBackupSave.Writes == 1,
    "An initial journal save failure must remain retryable");

// Task startup must snapshot rules under the same gate used by rollback and configuration saves.
items.Clear();
var mutationGate = (SemaphoreSlim)typeof(Plugin).GetProperty("MutationGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
var queriesBeforeSnapshot = libraryQueries;
var snapshotProgress = new RecordedProgress();
Task snapshotSweep;
bool waitedForConfiguration;
await mutationGate.WaitAsync();
try
{
    snapshotSweep = sweep.ExecuteAsync(snapshotProgress, default);
    waitedForConfiguration = !snapshotSweep.IsCompleted && libraryQueries == queriesBeforeSnapshot;
    // Simulate rollback disabling title rules while the task is waiting to start.
    config.Libraries[0].Rules.Clear();
}
finally { mutationGate.Release(); }
await snapshotSweep;
Check(waitedForConfiguration, "A sweep must wait for ongoing metadata/configuration mutations before reading its rules");
Check(libraryQueries == queriesBeforeSnapshot && snapshotProgress.Last == 100,
    "A sweep must use rules after rollback completes rather than querying stale enabled types");
var cancelledEmptySweep = false;
try { await sweep.ExecuteAsync(new RecordedProgress(), cancelled.Token); }
catch (OperationCanceledException) { cancelledEmptySweep = true; }
Check(cancelledEmptySweep, "Task cancellation must also propagate before an empty-rule sweep");

// Cancellation must not be bypassed just because a successful response is cached.
Check(await timeoutClient.GetMovieOriginalTitleAsync("1", default) == "Recovered original",
    "Cancellation regression must start with a populated original-title cache");
Check((await timeoutClient.GetMovieAsync("2", "en", default))?.Name == "Recovered localized",
    "Cancellation regression must start with a populated localized-field cache");
var cachedOriginalCancelled = false;
try { await timeoutClient.GetMovieOriginalTitleAsync("1", cancelled.Token); }
catch (OperationCanceledException) { cachedOriginalCancelled = true; }
Check(cachedOriginalCancelled, "Original-title cache hits must respect cancellation");
var cachedLocalizedCancelled = false;
try { await timeoutClient.GetMovieAsync("2", "en", cancelled.Token); }
catch (OperationCanceledException) { cachedLocalizedCancelled = true; }
Check(cachedLocalizedCancelled, "Localized metadata cache hits must respect cancellation");
// Conditional display titles use source language, never the language of a dubbed audio track.
var languageRule = new FieldLanguageRule
{
    ItemType = "Movie", Field = "OriginalTitle", UseLanguageRules = true,
    LanguageRules = new()
    {
        new() { Language = " PL ", UpdateDisplayTitle = true },
        new() { Language = "ja", UpdateDisplayTitle = false },
    },
};
Check(OriginalTitlePolicy.ShouldUpdateDisplayTitle(languageRule, "pl"), "Language codes must be case/whitespace insensitive");
Check(!OriginalTitlePolicy.ShouldUpdateDisplayTitle(languageRule, "ja"), "Explicit keep must exclude Japanese");
Check(!OriginalTitlePolicy.ShouldUpdateDisplayTitle(languageRule, "en"), "Unlisted languages must use the keep default");
languageRule.DefaultUpdateDisplayTitle = true;
Check(OriginalTitlePolicy.ShouldUpdateDisplayTitle(languageRule, "en"), "Unlisted known languages may use original titles");
Check(!OriginalTitlePolicy.ShouldUpdateDisplayTitle(languageRule, "ja"), "Explicit keep must override the default action");
foreach (var unknown in new string?[] { null, "", "xx", "und", "polish", "12" })
    Check(!OriginalTitlePolicy.ShouldUpdateDisplayTitle(languageRule, unknown), "Missing/invalid source language must keep titles even with default update");
languageRule.LanguageRules.Add(new() { Language = "pl", UpdateDisplayTitle = false });
Check(!OriginalTitlePolicy.ShouldUpdateDisplayTitle(languageRule, "pl"), "Conflicting duplicate decisions must keep the current title");
languageRule.LanguageRules.RemoveAt(2);
languageRule.DefaultUpdateDisplayTitle = false;
config.Libraries[0].Rules = new() { languageRule };
config.OriginalTitleApprovedScopes.Clear();
config.OriginalTitleApprovals.Clear();
items.Clear();
var languageHandler = new SourceLanguageHandler();
var languageClient = new TmdbLocalizedClient(new ClientFactory(languageHandler), NullLogger<TmdbLocalizedClient>.Instance);
var languageApplier = new FieldLangApplier(library, languageClient, NullLogger<FieldLangApplier>.Instance);
TestMovie LanguageMovie(string id, string original)
{
    var movie = new TestMovie { Id = Guid.NewGuid(), Name = "English " + id, OriginalTitle = original, Overview = "Keep description" };
    movie.SetProviderId(MetadataProvider.Tmdb, id);
    items.Add(movie);
    return movie;
}
var conditionalPolish = LanguageMovie("2001", "Polski tytuł");
var conditionalJapanese = LanguageMovie("2002", "日本語");
var conditionalEnglish = LanguageMovie("2003", "English original");
var conditionalUnknown = LanguageMovie("2004", "Unknown original");
var conditionalTimeout = LanguageMovie("2005", "Timeout original");
var conditionalNoProvider = new TestMovie { Id = Guid.NewGuid(), Name = "Unidentified", OriginalTitle = "Local original" };
items.Add(conditionalNoProvider);
dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(languageApplier, default)).Result!;
json = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value);
token = json.GetProperty("Token").GetString()!;
Check(json.GetProperty("WouldChange").GetInt32() == 1 && items.Cast<TestMovie>().All(m => m.Writes == 0),
    "Conditional preview must only offer the Polish film and write no metadata");
var rejectedSample = await controller.ApproveOriginalTitles(new() { Token = token, ItemIds = new() { conditionalJapanese.Id.ToString("N") } }, languageApplier, default);
Check(rejectedSample.Result is BadRequestObjectResult, "Excluded language rows cannot be approved as samples");
await controller.ApproveOriginalTitles(new() { Token = token, ApproveLibraries = true }, languageApplier, default);
Check(await languageApplier.ApplyAsync(conditionalPolish, default) && conditionalPolish.Name == "Polski tytuł"
    && conditionalPolish.Overview == "Keep description", "Approved language rules must change only the matching display title");
foreach (var excluded in new[] { conditionalJapanese, conditionalEnglish, conditionalUnknown, conditionalTimeout, conditionalNoProvider })
    Check(!await languageApplier.ApplyAsync(excluded, default) && excluded.Writes == 0 && excluded.LockedFields.Length == 0,
        "Excluded/unknown/failed source languages must not create title locks or backups");
var futurePolish = LanguageMovie("2007", "Nowy polski film");
Check(await languageApplier.ApplyAsync(futurePolish, default) && futurePolish.Name == "Nowy polski film",
    "Approved language rules must automatically apply to a later import");
Check(!await languageApplier.ApplyAsync(futurePolish, default) && futurePolish.Writes == 1,
    "Conditional title sweeps must be idempotent");
var driftMovie = LanguageMovie("2007", "Do not apply stale source language");
languageHandler.BeforeResponse = () => driftMovie.SetProviderId(MetadataProvider.Tmdb, "2002");
languageClient.ClearCache();
Check(!await languageApplier.ApplyAsync(driftMovie, default) && driftMovie.Writes == 0 && driftMovie.Name == "English 2007",
    "Provider corrections during a source-language lookup must discard the stale eligibility result");
languageHandler.BeforeResponse = null;
var normalizedSave = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
normalizedSave.Libraries[0].Rules[0].LanguageRules.Reverse();
normalizedSave.Libraries[0].Rules[0].LanguageRules.Single(r => r.UpdateDisplayTitle).Language = "pl";
plugin.UpdateConfiguration(normalizedSave);
config = plugin.Configuration;
Check(config.OriginalTitleApprovedScopes.Count == 1, "Equivalent reordered/normalized rules must retain approval");
var broadened = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
broadened.Libraries[0].Rules[0].DefaultUpdateDisplayTitle = true;
plugin.UpdateConfiguration(broadened);
config = plugin.Configuration;
Check(config.OriginalTitleApprovedScopes.Count == 0 && !await languageApplier.ApplyAsync(conditionalEnglish, default),
    "Changing language decisions must revoke old approvals before enabling other languages");
var oldReview = await controller.ApproveOriginalTitles(new() { Token = token, ApproveLibraries = true }, languageApplier, default);
Check(oldReview.Result is ConflictObjectResult, "Language condition edits must invalidate old preview tokens");
dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(languageApplier, default)).Result!;
json = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value);
await controller.ApproveOriginalTitles(new() { Token = json.GetProperty("Token").GetString()!, ApproveLibraries = true }, languageApplier, default);
Check(await languageApplier.ApplyAsync(conditionalEnglish, default), "Reapproved other-language update action must apply to known languages");
Check(!await languageApplier.ApplyAsync(conditionalUnknown, default) && !await languageApplier.ApplyAsync(conditionalJapanese, default),
    "Unknown language and explicit keep remain excluded even after approving the update default");
plugin = new Plugin(paths, serializer);
config = plugin.Configuration;
Check(config.Libraries[0].Rules[0].UseLanguageRules && config.Libraries[0].Rules[0].LanguageRules.Count == 2,
    "Language conditions must survive XML serialization and plugin restart");
var conditionalBackup = config.OriginalTitleBackups.Single(b => b.ItemId == conditionalPolish.Id.ToString("N"));
Check(conditionalBackup.OriginalName == "English 2001", "Conditional titles must retain the existing rollback journal");
var rollbackConditional = (OkObjectResult)(await controller.RollbackOriginalTitles(default)).Result!;
Check(conditionalPolish.Name == "English 2001" && !conditionalPolish.LockedFields.Contains(MetadataField.Name),
    "Rollback must restore a language-filtered title and release only the plugin title lock");
// Generic source -> target title rules share the same approval, lock and rollback protections.
var translatedRule = new FieldLanguageRule
{
    ItemType = "Movie", Field = "OriginalTitle", UseLanguageRules = true, DefaultTitleLanguage = "en",
    LanguageRules = new()
    {
        new() { Language = "pl", UpdateDisplayTitle = true },
        new() { Language = "en" },
        new() { Language = "fr", TitleLanguage = " PL " },
        new() { Language = "ja", TitleLanguage = "en" },
        new() { Language = "es", TitleLanguage = "pt-BR" },
    },
};
Check(OriginalTitlePolicy.GetDisplayTitleDecision(translatedRule, "fr") == (DisplayTitleAction.Localized, "pl"),
    "Source and target languages must be independent and normalized");
Check(OriginalTitlePolicy.GetDisplayTitleAction(translatedRule, "pl") == DisplayTitleAction.Original
    && OriginalTitlePolicy.GetDisplayTitleAction(translatedRule, "en") == DisplayTitleAction.Keep,
    "Polish original and English keep rules must override the translated-title default");
Check(OriginalTitlePolicy.GetDisplayTitleDecision(translatedRule, "ko") == (DisplayTitleAction.Localized, "en")
    && OriginalTitlePolicy.GetDisplayTitleAction(translatedRule, null) == DisplayTitleAction.Keep,
    "Unlisted known languages may translate while unknown languages remain untouched");
translatedRule.LanguageRules.Add(new() { Language = "fr", TitleLanguage = "en" });
Check(OriginalTitlePolicy.GetDisplayTitleAction(translatedRule, "fr") == DisplayTitleAction.Keep,
    "Conflicting target languages must keep the current title");
translatedRule.LanguageRules.RemoveAt(translatedRule.LanguageRules.Count - 1);
translatedRule.LanguageRules.Add(new() { Language = "de", TitleLanguage = "invalid" });
Check(OriginalTitlePolicy.GetDisplayTitleAction(translatedRule, "de") == DisplayTitleAction.Keep,
    "Malformed target languages must never trigger title changes");
translatedRule.LanguageRules.RemoveAt(translatedRule.LanguageRules.Count - 1);
config.Libraries[0].Rules = new() { translatedRule, new()
{
    ItemType = "Series", Field = "OriginalTitle", UseLanguageRules = true, DefaultTitleLanguage = "en",
} };
config.OriginalTitleApprovedScopes.Clear();
items.Clear();
var translationHandler = new TranslationHandler();
var translationClient = new TmdbLocalizedClient(new ClientFactory(translationHandler), NullLogger<TmdbLocalizedClient>.Instance);
var translationApplier = new FieldLangApplier(library, translationClient, NullLogger<FieldLangApplier>.Instance);
var keepPolish = LanguageMovie("3001", "Polski oryginał");
var toEnglish = LanguageMovie("3002", "日本語");
var frenchToPolish = LanguageMovie("3003", "Titre français");
var keepEnglish = LanguageMovie("3004", "English original");
var missingEnglish = LanguageMovie("3005", "Deutscher Titel");
var defaultEnglish = LanguageMovie("3006", "Chinese original");
var spanishToPortuguese = LanguageMovie("3007", "Título original");
var translatedSeries = new TestSeries { Id = Guid.NewGuid(), Name = "Old series title", OriginalTitle = "原題" };
translatedSeries.SetProviderId(MetadataProvider.Tmdb, "3008");items.Add(translatedSeries);
dryRun = (OkObjectResult)(await controller.DryRunOriginalTitles(translationApplier, default)).Result!;
json = System.Text.Json.JsonSerializer.SerializeToElement(dryRun.Value);
Check(items.OfType<TestMovie>().All(m => m.Writes == 0) && translatedSeries.Writes == 0,
    "Generic title previews must be read-only for movies and series");
await controller.ApproveOriginalTitles(new() { Token = json.GetProperty("Token").GetString()!, ApproveLibraries = true }, translationApplier, default);
Check(await translationApplier.ApplyAsync(keepPolish, default) && keepPolish.Name == "Polski oryginał",
    "A native-title action must remain available alongside translations");
Check(await translationApplier.ApplyAsync(toEnglish, default) && toEnglish.Name == "English GB",
    "An English target must prefer an explicit GB translation over US");
Check(await translationApplier.ApplyAsync(frenchToPolish, default) && frenchToPolish.Name == "Polskie tłumaczenie",
    "A French source must support a Polish target without changing descriptions");
Check(frenchToPolish.Overview == "Keep description" && !await translationApplier.ApplyAsync(keepEnglish, default)
    && keepEnglish.Name == "English 3004" && keepEnglish.LockedFields.Length == 0,
    "Generic title rules must preserve descriptions and explicitly excluded English items");
Check(!await translationApplier.ApplyAsync(missingEnglish, default) && missingEnglish.Writes == 0
    && missingEnglish.LockedFields.Length == 0,
    "Missing English translations must preserve the title instead of using a source-language fallback");
Check(await translationApplier.ApplyAsync(defaultEnglish, default) && defaultEnglish.Name == "English US",
    "Unlisted source languages must use the configured default target with regional fallback");
Check(await translationApplier.ApplyAsync(spanishToPortuguese, default) && spanishToPortuguese.Name == "Título brasileiro",
    "An explicit target region must take precedence over other translations in the same language");
Check(await translationApplier.ApplyAsync(translatedSeries, default) && translatedSeries.Name == "English series",
    "Generic translations must use the series name field for series");
Check(!await translationApplier.ApplyAsync(toEnglish, default) && toEnglish.Writes == 1,
    "Translated display-title sweeps must be idempotent");
var laterTranslated = LanguageMovie("3006", "Later imported source title");
Check(await translationApplier.ApplyAsync(laterTranslated, default) && laterTranslated.Name == "English US",
    "Approved generic rules must apply to later imports");
var sourceCorrection = LanguageMovie("3009", "Original before provider correction");
translationHandler.BeforeResponse = request =>
{
    if (request.RequestUri!.AbsolutePath.EndsWith("/translations")) sourceCorrection.SetProviderId(MetadataProvider.Tmdb, "3010");
};
Check(!await translationApplier.ApplyAsync(sourceCorrection, default) && sourceCorrection.Writes == 0,
    "Provider corrections during translation lookup must discard the translated response");
translationHandler.BeforeResponse = null;
translationClient.ClearCache();translationHandler.FailNextTranslation = true;
Check(await translationClient.GetTranslatedTitleAsync("3002", false, "en", default) is null
    && await translationClient.GetTranslatedTitleAsync("3002", false, "en", default) == "English GB",
    "Transient translation failures must remain retryable");
var translatedCancelled = false;
try { await translationClient.GetTranslatedTitleAsync("3002", false, "en", cancelled.Token); }
catch (OperationCanceledException) { translatedCancelled = true; }
Check(translatedCancelled, "Translated-title cache hits must respect cancellation");
var targetChange = System.Text.Json.JsonSerializer.Deserialize<PluginConfiguration>(System.Text.Json.JsonSerializer.Serialize(config))!;
targetChange.Libraries[0].Rules[0].DefaultTitleLanguage = "de";
plugin.UpdateConfiguration(targetChange);config = plugin.Configuration;
Check(config.OriginalTitleApprovedScopes.Count == 1 && !await translationApplier.ApplyAsync(LanguageMovie("3006", "Do not use unapproved German"), default),
    "Changing the default target must revoke the affected approval while preserving unrelated series approval");
plugin = new Plugin(paths, serializer);config = plugin.Configuration;
Check(config.Libraries[0].Rules[0].DefaultTitleLanguage == "de"
    && config.Libraries[0].Rules[0].LanguageRules.Single(r => r.Language == "es").TitleLanguage == "pt-BR",
    "Generic target languages must survive XML reloads");
await controller.RollbackOriginalTitles(default);
Check(toEnglish.Name == "English 3002" && !toEnglish.LockedFields.Contains(MetadataField.Name),
    "The title journal must also roll back translated titles safely");
Console.WriteLine($"Passed {passed} safety checks.");
Console.WriteLine($"Passed {await RegressionRunner.RunAllAsync()} regression tests.");

public class Stub<T> : DispatchProxy where T : class
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    public static T Create(Func<MethodInfo, object?[]?, object?> handler)
    {
        var instance = DispatchProxy.Create<T, Stub<T>>();
        ((Stub<T>)(object)instance).Handler = handler;
        return instance;
    }
    protected override object? Invoke(MethodInfo? method, object?[]? args) => Handler(method!, args);
}

public class TestMovie : Movie
{
    public int Writes { get; private set; }
    public bool FailNextWrite { get; set; }
    public bool CancelNextWrite { get; set; }
    public Action? BeforeWrite { get; set; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType updateReason, CancellationToken cancellationToken)
    {
        BeforeWrite?.Invoke();
        if (CancelNextWrite) { CancelNextWrite = false; throw new TaskCanceledException("Simulated repository timeout"); }
        if (FailNextWrite) { FailNextWrite = false; throw new IOException("Simulated repository failure"); }
        Writes++;
        return Task.CompletedTask;
    }
}

public class TestSeries : MediaBrowser.Controller.Entities.TV.Series
{
    public int Writes { get; private set; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType updateReason, CancellationToken cancellationToken)
    {
        Writes++;
        return Task.CompletedTask;
    }
}

public class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler);
}

public class TmdbHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(request.RequestUri!.AbsolutePath.EndsWith("/404") ? HttpStatusCode.NotFound : HttpStatusCode.OK)
        {
            Content = new StringContent("{\"original_title\":\"日本語の原題\",\"original_name\":\"Série originale\",\"title\":\"Localized title\",\"overview\":\"Provider description\"}", Encoding.UTF8, "application/json")
        });
}

public sealed class TimeoutOnceHandler : HttpMessageHandler
{
    public bool FailNext { get; set; } = true;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (FailNext)
        {
            FailNext = false;
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("Simulated HTTP timeout", new TimeoutException()));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"original_title\":\"Recovered original\",\"title\":\"Recovered localized\"}")
        });
    }
}

public sealed class TestWorkspace : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("fieldlang-safety-");
    public string Path => _directory.FullName;
    public void Dispose() => _directory.Delete(recursive: true);
}

public sealed class RecordedProgress : IProgress<double>
{
    public double Last { get; private set; }
    public void Report(double value) => Last = value;
}

public sealed class CallbackTmdbHandler(Action<int> callback) : HttpMessageHandler
{
    public int Requests { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        callback(++Requests);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"title\":\"Localized during lookup\",\"overview\":\"Fetched description\",\"original_title\":\"Fetched original\"}")
        });
    }
}

public sealed class SourceLanguageHandler : HttpMessageHandler
{
    public Action? BeforeResponse { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = request.RequestUri!.Segments.Last();
        BeforeResponse?.Invoke();
        if (id == "2005") return Task.FromException<HttpResponseMessage>(new TaskCanceledException("TMDb timeout"));
        var language = id switch { "2001" or "2007" => "pl", "2002" => "ja", "2003" => "en", _ => null };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { original_language = language })),
        });
    }
}

public sealed class TranslationHandler : HttpMessageHandler
{
    public Action<HttpRequestMessage>? BeforeResponse { get; set; }
    public bool FailNextTranslation { get; set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        BeforeResponse?.Invoke(request);
        var path = request.RequestUri!.AbsolutePath;
        var isTranslation = path.EndsWith("/translations");
        var id = request.RequestUri.Segments[isTranslation ? ^2 : ^1].Trim('/');
        if (isTranslation && FailNextTranslation)
        {
            FailNextTranslation = false;
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("Temporary translation timeout"));
        }
        var language = id switch { "3001" => "pl", "3003" => "fr", "3004" => "en", "3005" => "de", "3006" => "zh", "3007" => "es", _ => "ja" };
        var translations = new List<object>();
        void Add(string lang, string region, string title) => translations.Add(new
        {
            iso_639_1 = lang, iso_3166_1 = region,
            data = new { title, name = title == "English GB" ? "English series" : title },
        });
        Add("ja", "JP", "日本語");
        if (id != "3005")
        {
            Add("en", "US", "English US");
            if (id != "3006") Add("en", "GB", "English GB");
        }
        Add("pl", "PL", "Polskie tłumaczenie");Add("pt", "PT", "Título português");Add("pt", "BR", "Título brasileiro");
        var payload = isTranslation
            ? System.Text.Json.JsonSerializer.Serialize(new { translations })
            : System.Text.Json.JsonSerializer.Serialize(new { original_language = language, title = "Unverified fallback title" });
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(payload) });
    }
}
