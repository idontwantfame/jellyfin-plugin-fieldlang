using System.Text.Json;
using Jellyfin.Plugin.FieldLang.Tmdb;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FieldLang.Api;

/// <summary>The complete result of a preview.</summary>
/// <param name="Configuration">The settings it belongs to.</param>
/// <param name="Items">The previewed titles.</param>
/// <param name="Scopes">The rules that can be approved with it.</param>
internal sealed record PreviewRun(string Configuration, List<FieldLangApplier.OriginalTitlePreview> Items, List<string> Scopes);

/// <summary>The state of a preview that runs in the background.</summary>
/// <param name="Id">The id to ask for.</param>
/// <param name="State">Running, Completed or Failed.</param>
/// <param name="Processed">The number of finished items.</param>
/// <param name="Total">The number of items, or 0 while they are being collected.</param>
/// <param name="Message">What went wrong, if anything.</param>
/// <param name="Result">The same content as the response of a direct preview.</param>
public sealed record PreviewProgress(string Id, string State, int Processed, int Total, string? Message, object? Result);

/// <summary>
/// Runs a preview independently of the request that started it. A large library needs longer than a
/// browser or a reverse proxy waits for one response.
/// </summary>
public sealed class OriginalTitlePreviewJob : IDisposable
{
    private const string Running = "Running";

    private readonly ILibraryManager _libraryManager;
    private readonly FieldLangApplier _applier;
    private readonly ILogger<OriginalTitlePreviewJob> _logger;
    private readonly CancellationTokenSource _stopping;
    private readonly Lock _lock = new();
    private PreviewProgress? _progress;
    private string _configuration = string.Empty;
    private CancellationTokenSource? _current;

    /// <summary>Initializes a new instance of the <see cref="OriginalTitlePreviewJob"/> class.</summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="applier">Rule applier.</param>
    /// <param name="lifetime">Ends the preview when the server stops.</param>
    /// <param name="logger">Logger.</param>
    public OriginalTitlePreviewJob(
        ILibraryManager libraryManager,
        FieldLangApplier applier,
        IHostApplicationLifetime lifetime,
        ILogger<OriginalTitlePreviewJob> logger)
    {
        _libraryManager = libraryManager;
        _applier = applier;
        _logger = logger;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
    }

    /// <summary>Gets a preview by id.</summary>
    /// <param name="id">The id returned when it was started.</param>
    /// <returns>Its state, or null when a newer one replaced it.</returns>
    public PreviewProgress? Get(string id)
    {
        lock (_lock)
        {
            return _progress?.Id == id ? _progress : null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stopping.Cancel();
        _current?.Dispose();
        _stopping.Dispose();
    }

    /// <summary>Identifies the settings a preview belongs to.</summary>
    /// <returns>The rules and the API key as text.</returns>
    internal static string ConfigurationFingerprint() => JsonSerializer.Serialize(new
    {
        Plugin.Instance?.Configuration.Libraries,
        Plugin.Instance?.Configuration.TmdbApiKey,
    });

    /// <summary>
    /// Previews every movie and series with a display-title rule. The mutation gate is held for one
    /// item at a time, so settings can be saved meanwhile; that ends the preview.
    /// </summary>
    /// <param name="libraryManager">Library manager.</param>
    /// <param name="applier">Rule applier.</param>
    /// <param name="progress">Receives the number of finished items and of all items.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result, or null when the settings changed.</returns>
    internal static async Task<PreviewRun?> RunAsync(
        ILibraryManager libraryManager,
        FieldLangApplier applier,
        Action<int, int> progress,
        CancellationToken cancellationToken)
    {
        var run = await WithGateAsync(() =>
        {
            applier.BeginPreview();
            var scopes = Plugin.Instance is { } plugin ? Plugin.GetOriginalTitleScopes(plugin.Configuration).ToList() : [];
            return Task.FromResult(new PreviewRun(ConfigurationFingerprint(), [], scopes));
        }, cancellationToken).ConfigureAwait(false);
        var ids = Plugin.Instance is { } instance
            ? new RuleResolver(libraryManager).FindItems(RuleResolver.GetScope(instance.Configuration, ResolvedRule.IsDisplayTitleRule))
            : [];
        for (var i = 0; i < ids.Count; i++)
        {
            progress(i, ids.Count);
            var id = ids[i];
            var isCurrent = await WithGateAsync(async () =>
            {
                if (ConfigurationFingerprint() != run.Configuration)
                {
                    return false;
                }

                if (libraryManager.GetItemById(id) is { } item
                    && await applier.PreviewOriginalTitleAsync(item, cancellationToken).ConfigureAwait(false) is { } preview)
                {
                    run.Items.Add(preview);
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);
            if (!isCurrent)
            {
                return null;
            }
        }

        progress(ids.Count, ids.Count);
        applier.CompletePreview();
        return run;
    }

    /// <summary>Starts a preview, or returns the one that already runs with the same settings.</summary>
    /// <param name="complete">Turns the result into the response for the settings page.</param>
    /// <returns>The state of the preview.</returns>
    internal PreviewProgress Start(Func<PreviewRun, object> complete)
    {
        var configuration = ConfigurationFingerprint();
        lock (_lock)
        {
            if (_progress is { State: Running } running && _configuration == configuration)
            {
                return running;
            }

            _current?.Cancel();
            _current?.Dispose();
            _current = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            _configuration = configuration;
            _progress = new PreviewProgress(Guid.NewGuid().ToString("N"), Running, 0, 0, null, null);
            var (id, token) = (_progress.Id, _current.Token);
            _ = Task.Run(() => ExecuteAsync(id, complete, token), CancellationToken.None);
            return _progress;
        }
    }

    private static async Task<T> WithGateAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await Plugin.MutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            Plugin.MutationGate.Release();
        }
    }

    private async Task ExecuteAsync(string id, Func<PreviewRun, object> complete, CancellationToken cancellationToken)
    {
        try
        {
            var run = await RunAsync(
                _libraryManager,
                _applier,
                (processed, total) => Update(id, p => p with { Processed = processed, Total = total }),
                cancellationToken).ConfigureAwait(false);
            Update(id, p => run is null
                ? p with { State = "Failed", Message = FieldLangController.SettingsChangedMessage }
                : p with { State = "Completed", Result = complete(run) });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Update(id, p => p with { State = "Failed", Message = "The preview was stopped." });
        }
        catch (Exception ex)
        {
            // Nobody awaits this task, so the page and the log are the only places to report it.
            _logger.LogError(ex, "FieldLang: the title preview failed");
            Update(id, p => p with
            {
                State = "Failed",
                Message = ex is TmdbUnavailableException ? ex.Message : "The preview failed. The Jellyfin log has the details.",
            });
        }
    }

    private void Update(string id, Func<PreviewProgress, PreviewProgress> change)
    {
        lock (_lock)
        {
            if (_progress?.Id == id)
            {
                _progress = change(_progress);
            }
        }
    }
}
