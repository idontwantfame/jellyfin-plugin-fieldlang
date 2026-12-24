using System.Collections.Concurrent;
using System.Net.Mime;
using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.Tmdb;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.FieldLang.Api;

/// <summary>
/// Feeds the configuration page the data it needs to render itself.
/// </summary>
/// <remarks>
/// The config page is generic -- it draws a control for every library crossed with every field the
/// catalog supports. Rather than hardcoding that grid in JavaScript, it asks the server, so adding
/// a field to <see cref="FieldCatalog"/> updates the UI with no page edit.
/// </remarks>
[ApiController]
[Authorize(Policy = "RequiresElevation")]
[Route("FieldLang")]
[Produces(MediaTypeNames.Application.Json)]
public class FieldLangController : ControllerBase
{
    /// <summary>Explains why a preview can no longer be used.</summary>
    internal const string SettingsChangedMessage = "The settings changed during the dry-run. Run another dry-run.";

    private const int MaxSamples = 50;
    private const int MaxReviews = 8;

    private static readonly TimeSpan _reviewLifetime = TimeSpan.FromMinutes(30);
    private static readonly ConcurrentDictionary<string, ReviewedRun> Reviews = new();

    private readonly ILibraryManager _libraryManager;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="FieldLangController"/> class.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="logger">Logger.</param>
    public FieldLangController(ILibraryManager libraryManager, ILogger<FieldLangController>? logger = null)
    {
        _libraryManager = libraryManager;
        _logger = logger ?? NullLogger<FieldLangController>.Instance;
    }

    private string UserName => User?.Identity?.Name ?? "unknown";

    /// <summary>
    /// Gets the libraries and the field catalog.
    /// </summary>
    /// <response code="200">Schema returned.</response>
    /// <returns>The schema the config page renders from.</returns>
    [HttpGet("Schema")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<object> GetSchema()
    {
        var libraries = _libraryManager.GetVirtualFolders()
            .Select(f => new
            {
                Id = f.ItemId,
                Name = f.Name,
                CollectionType = f.CollectionType?.ToString(),
            })
            .ToList();

        var itemTypes = FieldCatalog.ItemTypes
            .Select(t => new
            {
                Name = t,
                Fields = FieldCatalog.ByItemType[t]
                    .Select(f => new { f.Name, f.Label, Lockable = f.LockField.HasValue, f.RequiresLanguage })
                    .ToList(),
            })
            .ToList();

        return Ok(new { Libraries = libraries, ItemTypes = itemTypes });
    }

    /// <summary>Shows every configured movie/series original-title change without writing it.</summary>
    /// <response code="200">Preview returned.</response>
    /// <response code="409">The settings changed meanwhile.</response>
    /// <response code="503">TMDb cannot be used at the moment.</response>
    [HttpPost("OriginalTitles/DryRun")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<object>> DryRunOriginalTitles(
        [FromServices] FieldLangApplier applier,
        CancellationToken cancellationToken)
    {
        try
        {
            var run = await OriginalTitlePreviewJob.RunAsync(_libraryManager, applier, (_, _) => { }, cancellationToken).ConfigureAwait(false);
            return run is null ? Conflict(SettingsChangedMessage) : Ok(StoreReview(run));
        }
        catch (TmdbUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
    }

    /// <summary>Starts the same preview in the background, for libraries that need longer than one request.</summary>
    /// <response code="200">The preview runs.</response>
    [HttpPost("OriginalTitles/DryRun/Start")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<PreviewProgress> StartDryRun([FromServices] OriginalTitlePreviewJob job) => Ok(job.Start(StoreReview));

    /// <summary>Gets the progress and finally the result of a preview in the background.</summary>
    /// <param name="id">The id returned when it was started.</param>
    /// <param name="job">The background preview.</param>
    /// <response code="200">State returned.</response>
    /// <response code="404">A newer preview or a restart replaced it.</response>
    [HttpGet("OriginalTitles/DryRun/Progress/{id}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<PreviewProgress> GetDryRunProgress([FromRoute] string id, [FromServices] OriginalTitlePreviewJob job) =>
        job.Get(id) is { } progress ? Ok(progress) : NotFound("This dry-run no longer exists. Run another dry-run.");

    /// <summary>Approves reviewed samples or reviewed library scopes. Samples apply immediately.</summary>
    [HttpPost("OriginalTitles/Approve")]
    public async Task<ActionResult<object>> ApproveOriginalTitles(
        [FromBody] ApprovalRequest request,
        [FromServices] FieldLangApplier applier,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<OriginalTitleApproval> samples = [];
        await Plugin.MutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Reviews.TryGetValue(request.Token, out var review)
                || DateTime.UtcNow - review.Created > _reviewLifetime
                || review.Run.Configuration != OriginalTitlePreviewJob.ConfigurationFingerprint())
            {
                return Conflict("Dry-run expired or settings changed. Run another dry-run.");
            }

            var plugin = Plugin.Instance!;
            var config = plugin.Configuration;
            if (request.ApproveLibraries)
            {
                if (review.Run.Scopes.Count == 0)
                {
                    return BadRequest("There are no movie/series original-title rules to approve.");
                }

                SaveApprovals(plugin, config.OriginalTitleApprovals, config.OriginalTitleApprovedScopes.Union(review.Run.Scopes).ToList());
                _logger.LogInformation("FieldLang: {User} approved the display-title rules of all libraries ({Count} rules)", UserName, review.Run.Scopes.Count);
            }
            else
            {
                if (request.ItemIds.Count is 0 or > MaxSamples)
                {
                    return BadRequest($"Select between 1 and {MaxSamples} reviewed items for a sample run.");
                }

                var (selected, problem) = await SelectSamplesAsync(request.ItemIds, review.Run, applier, cancellationToken).ConfigureAwait(false);
                if (problem is not null)
                {
                    return problem;
                }

                samples = selected;
                SaveApprovals(
                    plugin,
                    config.OriginalTitleApprovals.Where(a => samples.All(s => s.ItemId != a.ItemId)).Concat(samples).ToList(),
                    config.OriginalTitleApprovedScopes);
                _logger.LogInformation("FieldLang: {User} approved {Count} sample titles", UserName, samples.Count);
            }
        }
        catch (TmdbUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        finally
        {
            Plugin.MutationGate.Release();
        }

        var results = await ApplySamplesAsync(samples, applier, cancellationToken).ConfigureAwait(false);
        return Ok(new
        {
            Updated = results.Count(r => r.Result == SampleResult.Updated),
            Unchanged = results.Count(r => r.Result == SampleResult.Unchanged),
            Failed = results.Count(r => r.Result == SampleResult.Failed),
            LibrariesApproved = request.ApproveLibraries,
            Items = results,
        });
    }

    /// <summary>
    /// Resumes titles whose management stopped after a later edit. The current title becomes the one
    /// a rollback restores, and the approved rule applies again in the next run.
    /// </summary>
    /// <response code="200">Number of resumed titles returned.</response>
    /// <response code="400">No item was selected.</response>
    [HttpPost("OriginalTitles/Resume")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<object>> ResumeOriginalTitles([FromBody] ResumeRequest request, CancellationToken cancellationToken)
    {
        if (request.ItemIds.Count == 0)
        {
            return BadRequest("Select at least one suspended title.");
        }

        await Plugin.MutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = Plugin.Instance is { } plugin
                ? request.ItemIds.Select(id => CreateResumedEntry(plugin, id)).OfType<OriginalTitleBackup>().DistinctBy(e => e.ItemId).ToList()
                : [];
            if (entries.Count > 0)
            {
                SaveTitleEntries(Plugin.Instance!, entries);
                _logger.LogInformation("FieldLang: {User} resumed the management of {Count} titles", UserName, entries.Count);
            }

            return Ok(new { Resumed = entries.Count, Skipped = request.ItemIds.Count - entries.Count });
        }
        finally
        {
            Plugin.MutationGate.Release();
        }
    }

    /// <summary>Restores all original-title entries still owned by Field Language.</summary>
    /// <remarks>
    /// Titles are restored one by one. A title that cannot be written is counted and kept in the
    /// journal, so that the rollback can be repeated for it.
    /// </remarks>
    [HttpPost("OriginalTitles/Rollback")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<object>> RollbackOriginalTitles(CancellationToken cancellationToken)
    {
        await Plugin.MutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Plugin.Instance is not { } plugin)
            {
                return Ok(new { Restored = 0, Skipped = 0, Failed = 0 });
            }

            // Revoke first so neither the daily task nor a racing sample request can reapply restored
            // titles. Keep skipped backups for a later deliberate manual recovery.
            DisableTitleRules(plugin);
            Reviews.Clear();

            var (restored, skipped, failed) = (0, 0, 0);
            try
            {
                foreach (var backup in plugin.Configuration.OriginalTitleBackups.ToList())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (FindRestorableItem(backup) is not { } item)
                    {
                        skipped++;
                        continue;
                    }

                    try
                    {
                        await RestoreTitleAsync(plugin, item, backup, cancellationToken).ConfigureAwait(false);
                        restored++;
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        failed++;
                        _logger.LogError(ex, "FieldLang: cannot restore the title of {Item}", backup.ItemId);
                    }
                }
            }
            finally
            {
                // Includes partial runs that were cancelled.
                plugin.SaveRecordedItems();
                _logger.LogInformation(
                    "FieldLang: {User} rolled back display titles: {Restored} restored, {Skipped} skipped, {Failed} failed", UserName, restored, skipped, failed);
            }

            return Ok(new { Restored = restored, Skipped = skipped, Failed = failed });
        }
        finally
        {
            Plugin.MutationGate.Release();
        }
    }

    private static object StoreReview(PreviewRun run)
    {
        // Tokens are short-lived and held only in memory. A restart or settings change requires
        // another preview; the preview itself never changes metadata or persistent approvals.
        foreach (var old in Reviews.Where(r => DateTime.UtcNow - r.Value.Created > _reviewLifetime))
        {
            Reviews.TryRemove(old.Key, out _);
        }

        if (Reviews.Count >= MaxReviews)
        {
            Reviews.TryRemove(Reviews.OrderBy(r => r.Value.Created).First().Key, out _);
        }

        var token = Guid.NewGuid().ToString("N");
        Reviews[token] = new ReviewedRun(DateTime.UtcNow, run);
        return new
        {
            Token = token,
            Count = run.Items.Count,
            WouldChange = run.Items.Count(p => p.WouldChange),
            LookupsFailed = run.Items.Count(p => p.LookupFailed),
            Items = run.Items,
        };
    }

    private static void SaveApprovals(Plugin plugin, List<OriginalTitleApproval> approvals, List<string> scopes)
    {
        var config = plugin.Configuration;
        var previous = (config.OriginalTitleApprovals, config.OriginalTitleApprovedScopes);
        (config.OriginalTitleApprovals, config.OriginalTitleApprovedScopes) = (approvals, scopes);
        try
        {
            plugin.SaveConfiguration();
        }
        catch
        {
            // The request fails, so the approval must not take effect until the next restart either.
            (config.OriginalTitleApprovals, config.OriginalTitleApprovedScopes) = previous;
            throw;
        }
    }

    private static void SaveTitleEntries(Plugin plugin, IEnumerable<OriginalTitleBackup> entries)
    {
        // Every change creates a new list, so this one keeps the state from before the request.
        var previous = plugin.Configuration.OriginalTitleBackups;
        try
        {
            foreach (var entry in entries)
            {
                plugin.SetTitleBackup(entry.ItemId, entry);
            }

            plugin.SaveConfiguration();
        }
        catch
        {
            plugin.Configuration.OriginalTitleBackups = previous;
            throw;
        }
    }

    private static void DisableTitleRules(Plugin plugin)
    {
        var config = plugin.Configuration;
        var previousRules = config.Libraries.Select(l => (Library: l, l.Rules)).ToList();
        foreach (var library in config.Libraries)
        {
            library.Rules = library.Rules.Where(r => !ResolvedRule.IsDisplayTitleRule(r)).ToList();
        }

        try
        {
            SaveApprovals(plugin, [], []);
        }
        catch
        {
            foreach (var (library, rules) in previousRules)
            {
                library.Rules = rules;
            }

            throw;
        }
    }

    private static async Task RestoreTitleAsync(Plugin plugin, BaseItem item, OriginalTitleBackup backup, CancellationToken cancellationToken)
    {
        var removesLock = OriginalTitlePolicy.OwnsNameLock(item.Name, IsNameLocked(item), backup);
        backup.PendingRollback = true;
        plugin.RecordItem(backup.ItemId);
        var previous = (item.Name, item.LockedFields);
        item.Name = backup.OriginalName;
        // We never changed ForcedSortName. Restoring the old snapshot would overwrite a
        // sort title deliberately edited since the task ran, so leave its current value alone.
        if (removesLock)
        {
            item.LockedFields = (item.LockedFields ?? []).Where(f => f != MetadataField.Name).ToArray();
        }

        try
        {
            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The item is Jellyfin's shared object and must keep showing what the database holds.
            (item.Name, item.LockedFields) = previous;
            throw;
        }

        plugin.SetTitleBackup(backup.ItemId, null);
        plugin.RecordItem(backup.ItemId);
    }

    private static bool IsNameLocked(BaseItem item) => (item.LockedFields ?? []).Contains(MetadataField.Name);

    // The base class has a property that is also called MetadataProvider.
    private static string? TmdbIdOf(BaseItem item) => item.GetProviderId(MediaBrowser.Model.Entities.MetadataProvider.Tmdb);

    /// <summary>Creates the journal entry with which a suspended title starts again.</summary>
    /// <returns>The entry, or null when the title is not suspended.</returns>
    private OriginalTitleBackup? CreateResumedEntry(Plugin plugin, string id)
    {
        if (!Guid.TryParse(id, out var itemId)
            || plugin.GetTitleBackup(FieldLangApplier.ItemKey(itemId)) is not { } backup
            || _libraryManager.GetItemById(itemId) is not { } item
            || !OriginalTitlePolicy.CanResume(item.Name, IsNameLocked(item), item.IsLocked, TmdbIdOf(item), backup))
        {
            return null;
        }

        var isLocked = IsNameLocked(item);
        return new OriginalTitleBackup
        {
            ItemId = backup.ItemId,
            OriginalName = item.Name,
            OriginalForcedSortName = OriginalTitlePolicy.IsStorable(item.ForcedSortName) ? item.ForcedSortName : null,
            // Nothing was written since, so a lock that appears before the next run is a person's.
            LastAppliedName = string.Empty,
            PendingPreviousName = item.Name,
            PendingWrite = true,
            PendingAddsLock = !isLocked,
            AddedNameLock = !isLocked || OriginalTitlePolicy.OwnsNameLock(item.Name, isLocked, backup),
            LockOwnershipRecorded = true,
            TmdbId = TmdbIdOf(item),
        };
    }

    private BaseItem? FindRestorableItem(OriginalTitleBackup backup) =>
        Guid.TryParse(backup.ItemId, out var itemId)
        && _libraryManager.GetItemById(itemId) is { } item
        && OriginalTitlePolicy.CanRollback(item.Name, backup, item.IsLocked, IsNameLocked(item))
        && (backup.TmdbId is null || backup.TmdbId == TmdbIdOf(item))
            ? item : null;

    private async Task<(List<OriginalTitleApproval> Samples, ObjectResult? Problem)> SelectSamplesAsync(
        IEnumerable<string> itemIds,
        PreviewRun run,
        FieldLangApplier applier,
        CancellationToken cancellationToken)
    {
        var samples = new List<OriginalTitleApproval>();
        applier.RetryFailedLookups();
        foreach (var id in itemIds.Distinct())
        {
            if (!Guid.TryParse(id, out var itemId)
                || run.Items.FirstOrDefault(p => p.ItemId == FieldLangApplier.ItemKey(itemId)) is not { ProposedTitle: not null } row
                || _libraryManager.GetItemById(itemId) is not { } item)
            {
                return (samples, BadRequest("An item is not eligible in the reviewed dry-run."));
            }

            var current = await applier.PreviewOriginalTitleAsync(item, cancellationToken).ConfigureAwait(false);
            if (current is { LookupFailed: true })
            {
                return (samples, StatusCode(StatusCodes.Status503ServiceUnavailable, "TMDb did not answer. Try again in a moment."));
            }

            if (current?.CurrentTitle != row.CurrentTitle || current.ProposedTitle != row.ProposedTitle)
            {
                return (samples, Conflict("An item changed since the dry-run. Run another dry-run."));
            }

            var scope = applier.GetOriginalTitleScope(item, row.ItemType, Plugin.Instance!.Configuration);
            if (scope is null || !run.Scopes.Contains(scope, StringComparer.Ordinal))
            {
                return (samples, Conflict("The rule for an item changed since the dry-run. Run another dry-run."));
            }

            samples.Add(new OriginalTitleApproval
            {
                ItemId = row.ItemId,
                CurrentTitle = row.CurrentTitle,
                ProposedTitle = row.ProposedTitle,
                RuleScopes = [scope],
            });
        }

        return (samples, null);
    }

    private async Task<List<SampleResult>> ApplySamplesAsync(
        IReadOnlyList<OriginalTitleApproval> samples,
        FieldLangApplier applier,
        CancellationToken cancellationToken)
    {
        var results = new List<SampleResult>();
        try
        {
            foreach (var sample in samples)
            {
                try
                {
                    var outcome = await applier.ApplyItemAsync(Guid.Parse(sample.ItemId), true, cancellationToken).ConfigureAwait(false);
                    var isChecked = !(outcome.Missing || outcome.Replaced || outcome.LookupFailed);
                    if (!isChecked)
                    {
                        _logger.LogWarning("FieldLang: the sample title of {Item} was not applied; the item is gone or could not be checked", sample.ItemId);
                    }

                    results.Add(new SampleResult(
                        sample.ItemId,
                        outcome.Updated ? SampleResult.Updated : isChecked ? SampleResult.Unchanged : SampleResult.Failed));
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    results.Add(new SampleResult(sample.ItemId, SampleResult.Failed));
                    _logger.LogError(ex, "FieldLang: cannot apply the sample title of {Item}", sample.ItemId);
                }
            }
        }
        finally
        {
            if (samples.Count > 0)
            {
                await Plugin.MutationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    Plugin.Instance?.SaveRecordedItems();
                }
                finally
                {
                    Plugin.MutationGate.Release();
                }
            }
        }

        return results;
    }

    private sealed record ReviewedRun(DateTime Created, PreviewRun Run);

    private sealed record SampleResult(string ItemId, string Result)
    {
        public const string Updated = "Updated";
        public const string Unchanged = "Unchanged";
        public const string Failed = "Failed";
    }

    /// <summary>A dry-run token and the explicit scope to approve.</summary>
    public sealed class ApprovalRequest
    {
        /// <summary>Gets or sets the token returned by the dry-run.</summary>
        public string Token { get; set; } = string.Empty;
        /// <summary>Gets or sets specific reviewed item ids for a sample run.</summary>
        public List<string> ItemIds { get; set; } = new();
        /// <summary>Gets or sets whether all reviewed scopes and future imports are approved.</summary>
        public bool ApproveLibraries { get; set; }
    }

    /// <summary>The suspended titles to manage again.</summary>
    public sealed class ResumeRequest
    {
        /// <summary>Gets or sets the item ids.</summary>
        public List<string> ItemIds { get; set; } = new();
    }
}
