using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MediaBrowser.Common.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.FieldLang.Tmdb;

/// <summary>
/// The localized values TMDb returned for one item in one language.
/// </summary>
/// <remarks>
/// Every property is nullable on purpose. TMDb answers a request for a language it has no data for
/// with the field present but empty, and blanking a populated field would be worse than leaving the
/// core provider's value in place. Null here means "TMDb gave us nothing usable, do not touch".
/// </remarks>
public sealed class LocalizedFields
{
    /// <summary>Gets or sets TMDb's original source language, independent of translation.</summary>
    public string? OriginalLanguage { get; set; }
    /// <summary>Gets or sets the localized title.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the localized description.</summary>
    public string? Overview { get; set; }

    /// <summary>Gets or sets the localized tagline.</summary>
    public string? Tagline { get; set; }

    /// <summary>Gets or sets the localized genre names.</summary>
    public string[]? Genres { get; set; }
}

/// <summary>
/// Minimal TMDb reader for per-language field values.
/// </summary>
public sealed class TmdbLocalizedClient
{
    private const string BaseUrl = "https://api.themoviedb.org/3";
    private const int MaxRateLimitRetries = 2;

    // One failing title is skipped. This many in a row mean that TMDb cannot be reached, and asking
    // for every remaining item would take hours without a result.
    private const int MaxConsecutiveFailures = 10;

    // All episodes of a season share a lookup, and each one would repeat it.
    private const int MaxAttemptsPerLookup = 2;

    private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _maxRateLimitDelay = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly ILogger<TmdbLocalizedClient> _logger;

    // A sweep over a whole library asks for the same series or season repeatedly (once per
    // episode), so this collapses a lot of identical requests. Failures are never stored.
    private readonly ConcurrentDictionary<string, object?> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failedAttempts = new(StringComparer.Ordinal);
    private int _consecutiveFailures;
    private int _missingKeyReported;

    /// <summary>Initializes a new instance of the <see cref="TmdbLocalizedClient"/> class.</summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="logger">Logger.</param>
    public TmdbLocalizedClient(IHttpClientFactory httpClientFactory, ILogger<TmdbLocalizedClient> logger)
    {
        _http = httpClientFactory.CreateClient(NamedClient.Default);
        _logger = logger;
    }

    /// <summary>Drops all cached responses.</summary>
    public void ClearCache()
    {
        _cache.Clear();
        ForgetFailures();
        Interlocked.Exchange(ref _missingKeyReported, 0);
    }

    /// <summary>Allows lookups that failed to be tried again.</summary>
    internal void ForgetFailures()
    {
        _failedAttempts.Clear();
        Interlocked.Exchange(ref _consecutiveFailures, 0);
    }

    /// <summary>Reads an explicit translated title in a chosen language, with an optional preferred region.</summary>
    public async Task<string?> GetTranslatedTitleAsync(string tmdbId, bool series, string language, CancellationToken cancellationToken) =>
        (await LookupTranslatedTitleAsync(tmdbId, series, language, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Fetches TMDb's language-independent original title for a movie.</summary>
    public async Task<string?> GetMovieOriginalTitleAsync(string tmdbId, CancellationToken cancellationToken) =>
        (await LookupOriginalTitleAsync(tmdbId, false, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Fetches TMDb's language-independent original name for a series.</summary>
    public async Task<string?> GetSeriesOriginalTitleAsync(string tmdbId, CancellationToken cancellationToken) =>
        (await LookupOriginalTitleAsync(tmdbId, true, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Fetches localized fields for a movie.</summary>
    /// <param name="tmdbId">TMDb movie id.</param>
    /// <param name="language">Requested language.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Localized fields, or null on failure.</returns>
    public async Task<LocalizedFields?> GetMovieAsync(string tmdbId, string language, CancellationToken cancellationToken)
        => (await LookupTitleAsync(tmdbId, false, language, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Fetches localized fields for a series.</summary>
    /// <param name="tmdbId">TMDb series id.</param>
    /// <param name="language">Requested language.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Localized fields, or null on failure.</returns>
    public async Task<LocalizedFields?> GetSeriesAsync(string tmdbId, string language, CancellationToken cancellationToken)
        => (await LookupTitleAsync(tmdbId, true, language, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Fetches localized fields for a season.</summary>
    /// <param name="seriesTmdbId">TMDb id of the parent series.</param>
    /// <param name="seasonNumber">Season number.</param>
    /// <param name="language">Requested language.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Localized fields, or null on failure.</returns>
    public async Task<LocalizedFields?> GetSeasonAsync(string seriesTmdbId, int seasonNumber, string language, CancellationToken cancellationToken)
        => (await LookupSeasonAsync(seriesTmdbId, seasonNumber, language, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Fetches localized fields for an episode.</summary>
    /// <param name="seriesTmdbId">TMDb id of the parent series.</param>
    /// <param name="seasonNumber">Season number.</param>
    /// <param name="episodeNumber">Episode number.</param>
    /// <param name="language">Requested language.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Localized fields, or null on failure.</returns>
    public async Task<LocalizedFields?> GetEpisodeAsync(string seriesTmdbId, int seasonNumber, int episodeNumber, string language, CancellationToken cancellationToken)
        => (await LookupEpisodeAsync(seriesTmdbId, seasonNumber, episodeNumber, language, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>Looks up the localized fields of a movie or series.</summary>
    internal Task<TmdbLookup<LocalizedFields>> LookupTitleAsync(string tmdbId, bool series, string language, CancellationToken cancellationToken) =>
        LookupAsync(
            "fields",
            TitlePath(tmdbId, series),
            $"language={Uri.EscapeDataString(language)}&append_to_response=translations",
            root => TmdbResponseReader.ReadTitle(root, series, language),
            cancellationToken);

    /// <summary>Looks up the localized fields of a season.</summary>
    internal async Task<TmdbLookup<LocalizedFields>> LookupSeasonAsync(string seriesTmdbId, int seasonNumber, string language, CancellationToken cancellationToken) =>
        (await LookupSeasonResponseAsync(seriesTmdbId, seasonNumber, language, cancellationToken).ConfigureAwait(false))
            .Select(season => season.Fields);

    /// <summary>Looks up the localized fields of an episode. All episodes of a season share one request.</summary>
    internal async Task<TmdbLookup<LocalizedFields>> LookupEpisodeAsync(string seriesTmdbId, int seasonNumber, int episodeNumber, string language, CancellationToken cancellationToken) =>
        (await LookupSeasonResponseAsync(seriesTmdbId, seasonNumber, language, cancellationToken).ConfigureAwait(false))
            .Select(season => season.Episodes.GetValueOrDefault(episodeNumber));

    /// <summary>Looks up the original title of a movie or series.</summary>
    internal Task<TmdbLookup<string>> LookupOriginalTitleAsync(string tmdbId, bool series, CancellationToken cancellationToken) =>
        // Deliberately without a language: this is source metadata, not a translation chosen from
        // the library's configured metadata language.
        LookupAsync(
            "original",
            TitlePath(tmdbId, series),
            string.Empty,
            root => TmdbResponseReader.ReadString(root, series ? "original_name" : "original_title"),
            cancellationToken);

    /// <summary>Looks up an explicit translation of a title.</summary>
    internal Task<TmdbLookup<string>> LookupTranslatedTitleAsync(string tmdbId, bool series, string language, CancellationToken cancellationToken)
    {
        var target = OriginalTitlePolicy.NormalizeLanguage(language).Split('-');
        if (target.Length > 2 || target.Any(p => p.Length != 2 || !p.All(char.IsAsciiLetter)))
        {
            return Task.FromResult(new TmdbLookup<string>(TmdbLookupStatus.NoData, null));
        }

        return LookupAsync(
            "translation:" + string.Join('-', target),
            TitlePath(tmdbId, series) + "/translations",
            string.Empty,
            root => TmdbResponseReader.ReadTranslatedTitles(root, series, target).FirstOrDefault(),
            cancellationToken);
    }

    private static string TitlePath(string tmdbId, bool series) =>
        (series ? "tv/" : "movie/") + Uri.EscapeDataString(tmdbId);

    private Task<TmdbLookup<SeasonFields>> LookupSeasonResponseAsync(string seriesTmdbId, int seasonNumber, string language, CancellationToken cancellationToken) =>
        LookupAsync(
            "season",
            TitlePath(seriesTmdbId, true) + "/season/" + seasonNumber.ToString(CultureInfo.InvariantCulture),
            "language=" + Uri.EscapeDataString(language),
            TmdbResponseReader.ReadSeason,
            cancellationToken);

    private async Task<TmdbLookup<T>> LookupAsync<T>(
        string kind,
        string path,
        string parameters,
        Func<JsonElement, T?> read,
        CancellationToken cancellationToken)
        where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = $"{kind}:{path}?{parameters}";
        if (_cache.TryGetValue(key, out var cached))
        {
            return Answer((T?)cached);
        }

        if (_failedAttempts.GetValueOrDefault(key) >= MaxAttemptsPerLookup)
        {
            return new TmdbLookup<T>(TmdbLookupStatus.Failed, null);
        }

        var apiKey = Plugin.Instance?.Configuration.TmdbApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            if (Interlocked.Exchange(ref _missingKeyReported, 1) == 0)
            {
                _logger.LogWarning("No TMDb API key configured; fields and titles that need TMDb are skipped");
            }

            return new TmdbLookup<T>(TmdbLookupStatus.MissingApiKey, null);
        }

        var url = $"{BaseUrl}/{path}?api_key={Uri.EscapeDataString(apiKey)}" + (parameters.Length == 0 ? string.Empty : "&" + parameters);
        try
        {
            var value = await RequestAsync(url, path, read, cancellationToken).ConfigureAwait(false);
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            // This includes null for data that is genuinely absent upstream, which is common for
            // episodes of loosely tracked shows.
            _cache[key] = value;
            return Answer(value);
        }
        catch (Exception ex) when (ex is not TmdbUnavailableException)
        {
            // A timeout also ends in a cancellation error; only the caller's own request ends the run.
            cancellationToken.ThrowIfCancellationRequested();

            // Transient, so it is not cached and the next run asks again.
            _logger.LogWarning(ex, "TMDb lookup failed for {Path}", path);
            // A repeated failure of one lookup says nothing about the others.
            var isFirstFailure = _failedAttempts.AddOrUpdate(key, 1, (_, attempts) => attempts + 1) == 1;
            if (isFirstFailure && Interlocked.Increment(ref _consecutiveFailures) >= MaxConsecutiveFailures)
            {
                throw new TmdbUnavailableException(
                    $"TMDb did not answer {MaxConsecutiveFailures} requests in a row. Try again later.", ex);
            }

            return new TmdbLookup<T>(TmdbLookupStatus.Failed, null);
        }
    }

    private async Task<T?> RequestAsync<T>(string url, string path, Func<JsonElement, T?> read, CancellationToken cancellationToken)
        where T : class
    {
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_requestTimeout);
            using var response = await _http.GetAsync(url, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new TmdbUnavailableException("TMDb rejected the API key. Check it in the Field Language settings.");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests
                && attempt < MaxRateLimitRetries
                && RequestedDelay(response.Headers.RetryAfter) is { } delay
                && delay <= _maxRateLimitDelay)
            {
                _logger.LogDebug("TMDb rate-limited the request for {Path}; repeating it in {Delay}", path, delay);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                continue;
            }

            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            return read(document.RootElement);
        }
    }

    private static TimeSpan? RequestedDelay(RetryConditionHeaderValue? header)
    {
        var delay = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow);
        return delay < TimeSpan.Zero ? TimeSpan.Zero : delay;
    }

    private static TmdbLookup<T> Answer<T>(T? value)
        where T : class =>
        new(value is null ? TmdbLookupStatus.NoData : TmdbLookupStatus.Found, value);
}
