using Jellyfin.Data.Enums;
using Jellyfin.Plugin.FieldLang.Tmdb;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FieldLang.ScheduledTasks;

/// <summary>
/// Sweeps every library that has rules and applies them.
/// </summary>
/// <remarks>
/// This task is the plugin's only application mechanism. It applies configured rules to existing
/// items and new imports, and repairs metadata after refreshes when the rules allow it.
/// </remarks>
public class ApplyFieldLanguagesTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly FieldLangApplier _applier;
    private readonly TmdbLocalizedClient _tmdb;
    private readonly ILogger<ApplyFieldLanguagesTask> _logger;

    /// <summary>Initializes a new instance of the <see cref="ApplyFieldLanguagesTask"/> class.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="applier">Rule applier.</param>
    /// <param name="tmdb">TMDb reader.</param>
    /// <param name="logger">Logger.</param>
    public ApplyFieldLanguagesTask(
        ILibraryManager libraryManager,
        FieldLangApplier applier,
        TmdbLocalizedClient tmdb,
        ILogger<ApplyFieldLanguagesTask> logger)
    {
        _libraryManager = libraryManager;
        _applier = applier;
        _tmdb = tmdb;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Apply per-field metadata languages";

    /// <inheritdoc />
    public string Key => "FieldLangApplyTask";

    /// <inheritdoc />
    public string Description => "Re-applies the configured per-field language rules across all libraries.";

    /// <inheritdoc />
    public string Category => "Field Language";

    /// <inheritdoc />
    /// <remarks>
    /// This task is the plugin's only mechanism, so it has to carry a real default trigger --
    /// with none, a fresh install would sit there doing nothing until someone pressed play by hand.
    /// Daily is the compromise: newly added items keep the core provider's language until the next
    /// run, which is the tradeoff for not hooking every library update. Add more triggers in
    /// Dashboard -> Scheduled Tasks if you want it tighter.
    /// </remarks>
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.IntervalTrigger,
            IntervalTicks = TimeSpan.FromHours(24).Ticks,
        };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string LibraryId, BaseItemKind[] Kinds)> scope;
        IReadOnlyList<string> itemsWithLocks;
        // A settings save or a rollback changes the rules. Snapshot them under the mutation gate,
        // then release it before item application (which acquires the same gate for each item).
        await Plugin.MutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            scope = Plugin.Instance is { } plugin ? RuleResolver.GetScope(plugin.Configuration, _ => true) : [];
            // Items without a rule are visited once more to release the locks this plugin set.
            itemsWithLocks = Plugin.Instance?.GetFieldLockItems() ?? [];
            if (scope.Count == 0 && itemsWithLocks.Count == 0)
            {
                _logger.LogInformation("FieldLang: no enabled rules, nothing to do");
                progress.Report(100);
                return;
            }

            // Start from a clean cache so a manual run picks up upstream TMDb edits.
            _tmdb.ClearCache();
        }
        finally
        {
            Plugin.MutationGate.Release();
        }

        var items = new RuleResolver(_libraryManager).FindItems(scope)
            .Union(itemsWithLocks.Where(key => Guid.TryParse(key, out _)).Select(Guid.Parse))
            .ToList();
        _logger.LogInformation("FieldLang: sweeping {Count} items", items.Count);

        var totals = new Totals();
        try
        {
            foreach (var item in items)
            {
                await ApplyAsync(item, totals, cancellationToken).ConfigureAwait(false);
                progress.Report(totals.Processed * 100.0 / items.Count);
            }

            await CompleteAsync(totals).ConfigureAwait(false);
        }
        catch (TmdbUnavailableException ex)
        {
            // Thrown again, so that Jellyfin shows the task as failed.
            _logger.LogError("FieldLang: stopped after {Processed} of {Total} items. {Reason}", totals.Processed, items.Count, ex.Message);
            throw;
        }
        finally
        {
            await SaveAsync().ConfigureAwait(false);
            // The next run asks again anyway; until then the responses would only occupy memory.
            _tmdb.ClearCache();
        }

        progress.Report(100);
        _logger.LogInformation(
            "FieldLang: sweep complete, {Updated} of {Total} items updated. Kept as they are: {LockedFields} locked fields, {LockedItems} locked items, "
            + "{WithoutData} fields without data in the chosen language, {Numbering} seasons or episodes with other numbers than on TMDb. "
            + "To be repeated: {Failed} failed items, {FailedLookups} items with a failed TMDb lookup",
            totals.Updated,
            items.Count,
            totals.LockedFields,
            totals.LockedItems,
            totals.FieldsWithoutData,
            totals.OtherNumbering,
            totals.Failed,
            totals.FailedLookups);
    }

    private async Task ApplyAsync(Guid item, Totals totals, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            totals.Add(item, await _applier.ApplyItemAsync(item, false, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not TmdbUnavailableException && !cancellationToken.IsCancellationRequested)
        {
            totals.Failed++;
            totals.UncheckedItems.Add(FieldLangApplier.ItemKey(item));
            _logger.LogError(ex, "FieldLang: failed on {Item}", FieldLangApplier.ItemKey(item));
        }

        totals.Processed++;
    }

    private async Task CompleteAsync(Totals totals)
    {
        await Plugin.MutationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (Plugin.Instance is not { } plugin)
            {
                return;
            }

            plugin.ForgetMissingItems(
                key => Guid.TryParse(key, out var id) && (totals.Found.Contains(id) || _libraryManager.GetItemById(id) is not null),
                DateTime.UtcNow);
            if (!totals.IsMissingApiKey)
            {
                plugin.CompleteLockOwnership(totals.UncheckedItems);
            }
        }
        finally
        {
            Plugin.MutationGate.Release();
        }
    }

    private static async Task SaveAsync()
    {
        // Also after a cancellation: this only writes one file.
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

    private sealed class Totals
    {
        public HashSet<Guid> Found { get; } = new();

        /// <summary>Gets the items whose fields could not be compared with TMDb.</summary>
        public HashSet<string> UncheckedItems { get; } = new(StringComparer.Ordinal);

        public bool IsMissingApiKey { get; private set; }

        public int Processed { get; set; }

        public int Failed { get; set; }

        public int Updated { get; private set; }

        public int LockedFields { get; private set; }

        public int LockedItems { get; private set; }

        public int FieldsWithoutData { get; private set; }

        public int OtherNumbering { get; private set; }

        public int FailedLookups { get; private set; }

        public void Add(Guid item, ApplyOutcome outcome)
        {
            if (!outcome.Missing)
            {
                Found.Add(item);
            }

            Updated += outcome.Updated ? 1 : 0;
            LockedItems += outcome.ItemLocked ? 1 : 0;
            OtherNumbering += outcome.OtherNumbering ? 1 : 0;
            if (outcome.LookupFailed || outcome.Replaced)
            {
                FailedLookups++;
                UncheckedItems.Add(FieldLangApplier.ItemKey(item));
            }

            LockedFields += outcome.LockedFields;
            FieldsWithoutData += outcome.FieldsWithoutData;
            IsMissingApiKey |= outcome.MissingApiKey;
        }
    }
}
