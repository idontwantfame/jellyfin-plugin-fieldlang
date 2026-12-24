using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Serialization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.FieldLang;
using Jellyfin.Plugin.FieldLang.Api;
using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.ScheduledTasks;
using Jellyfin.Plugin.FieldLang.Tmdb;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

/// <summary>
/// A stand-in for the parts of Jellyfin 12 this plugin depends on.
/// </summary>
/// <remarks>
/// It keeps the host behaviour that matters for data safety: a database, a separate item cache,
/// lists that are read from the database as detached copies, item lookups that return the shared
/// cached object, saves that do not refresh the cache, and configuration files that are truncated
/// before they are written.
/// </remarks>
public sealed class FakeServer : IDisposable
{
    private readonly DirectoryInfo _directory;
    private readonly IXmlSerializer _serializer;
    private readonly Dictionary<Guid, StoredItem> _database = new();
    private readonly Dictionary<Guid, BaseItem> _cache = new();
    private readonly Dictionary<Guid, List<CollectionFolder>> _membership = new();
    private readonly List<CollectionFolder> _folders = new();

    public FakeServer()
        : this(null)
    {
    }

    /// <summary>Starts a server, optionally with configuration files copied from another one.</summary>
    public FakeServer(string? configurationSource)
    {
        _directory = Directory.CreateTempSubdirectory("fieldlang-regression-");
        if (configurationSource is not null)
        {
            CopyDirectory(configurationSource, _directory.FullName);
        }

        _serializer = Stub<IXmlSerializer>.Create(Serialize);
        Library = Stub<ILibraryManager>.Create(CallLibrary);
        BaseItem.LibraryManager = Library;
        Plugin = Start();
        Client = new TmdbLocalizedClient(new ClientFactory(Tmdb), new RecordingLogger<TmdbLocalizedClient>(Log));
        Applier = new FieldLangApplier(Library, Client, new RecordingLogger<FieldLangApplier>(Log));
        Controller = new FieldLangController(Library);
        if (configurationSource is null)
        {
            Config.TmdbApiKey = "test-key";
        }
    }

    public Plugin Plugin { get; private set; }

    public PluginConfiguration Config => Plugin.Configuration;

    public string ConfigurationDirectory => _directory.FullName;

    public FakeTmdb Tmdb { get; } = new();

    public ConcurrentQueue<(LogLevel Level, string Message)> Log { get; } = new();

    public ILibraryManager Library { get; }

    public TmdbLocalizedClient Client { get; }

    public FieldLangApplier Applier { get; }

    public FieldLangController Controller { get; set; }

    /// <summary>Gets or sets a hook that runs before an item is stored and may throw.</summary>
    public Action<BaseItem>? BeforeItemWrite { get; set; }

    /// <summary>Gets or sets a hook that runs after a configuration file was truncated and may throw.</summary>
    public Action<string>? AfterTruncation { get; set; }

    public List<InternalItemsQuery> Queries { get; } = new();

    public List<(string File, long Bytes)> Saves { get; } = new();

    public Dictionary<Guid, int> Writes { get; } = new();

    /// <summary>Restarts the plugin on the files that are on disk.</summary>
    public void Restart()
    {
        Plugin = Start();
        _cache.Clear();
    }

    public CollectionFolder AddLibrary(string name, params FieldLanguageRule[] rules)
    {
        var folder = new CollectionFolder { Id = Guid.NewGuid(), Name = name, PhysicalFolderIds = new[] { Guid.NewGuid() } };
        _folders.Add(folder);
        Config.Libraries.Add(new() { LibraryId = folder.Id.ToString("N"), LibraryName = name, Rules = rules.ToList() });
        Plugin.SaveConfiguration();
        return folder;
    }

    public static FieldLanguageRule Rule(string type, string field, string language = "", bool locked = true) =>
        new() { ItemType = type, Field = field, Language = language, Lock = locked };

    public Guid AddMovie(string name, int tmdbId, params CollectionFolder[] libraries) =>
        Add(new ServerMovie { Name = name }, tmdbId, libraries);

    public Guid AddSeries(string name, int tmdbId, params CollectionFolder[] libraries) =>
        Add(new ServerSeries { Name = name }, tmdbId, libraries);

    public Guid AddEpisode(string name, Guid series, int season, int episode, params CollectionFolder[] libraries) =>
        Add(new ServerEpisode { Name = name, SeriesId = series, ParentIndexNumber = season, IndexNumber = episode }, null, libraries);

    public Guid AddSeason(string name, Guid series, int season, params CollectionFolder[] libraries) =>
        Add(new ServerSeason { Name = name, SeriesId = series, IndexNumber = season }, null, libraries);

    /// <summary>Reads the values that are in the database, not the cached object.</summary>
    public StoredItem Stored(Guid id) => _database[id];

    public bool Exists(Guid id) => _database.ContainsKey(id);

    /// <summary>Changes an item the way the dashboard does: on the cached object, followed by a save.</summary>
    public void Edit(Guid id, Action<BaseItem> change)
    {
        var item = Find(id)!;
        change(item);
        _database[id] = StoredItem.Read(item);
    }

    public void Delete(Guid id)
    {
        _database.Remove(id);
        _cache.Remove(id);
    }

    public void ForgetCachedItems() => _cache.Clear();

    public Task Sweep(CancellationToken cancellationToken = default) => new ApplyFieldLanguagesTask(
        Library, Applier, Client, new RecordingLogger<ApplyFieldLanguagesTask>(Log)).ExecuteAsync(new RecordedProgress(), cancellationToken);

    public async Task<(int Status, JsonElement Body)> Preview(CancellationToken cancellationToken = default) =>
        Read(await Controller.DryRunOriginalTitles(Applier, cancellationToken));

    public async Task<(int Status, JsonElement Body)> Approve(string token, params Guid[] samples) =>
        Read(await Controller.ApproveOriginalTitles(new()
        {
            Token = token,
            ApproveLibraries = samples.Length == 0,
            ItemIds = samples.Select(s => s.ToString("N")).ToList(),
        }, Applier, default));

    public async Task<(int Status, JsonElement Body)> Rollback() => Read(await Controller.RollbackOriginalTitles(default));

    /// <summary>Previews and approves every configured library.</summary>
    public async Task ApproveLibraries()
    {
        var preview = await Preview();
        Expect.Equal(200, preview.Status, "preview status");
        Expect.Equal(200, (await Approve(preview.Body.GetProperty("Token").GetString()!)).Status, "approval status");
    }

    /// <summary>Sends the current settings back the way the settings page does.</summary>
    public void SaveSettings(Action<PluginConfiguration> change)
    {
        var copy = JsonSerializer.Deserialize<PluginConfiguration>(JsonSerializer.Serialize(Config))!;
        change(copy);
        Plugin.UpdateConfiguration(copy);
    }

    public OriginalTitleBackup? Backup(Guid id) =>
        Config.OriginalTitleBackups.SingleOrDefault(b => b.ItemId == id.ToString("N"));

    public static (int Status, JsonElement Body) Read(ActionResult<object> result)
    {
        var response = result.Result as ObjectResult ?? new ObjectResult(result.Value);
        return (response.StatusCode ?? 200, JsonSerializer.SerializeToElement(response.Value));
    }

    /// <summary>The gate that serialises configuration and metadata changes.</summary>
    public static SemaphoreSlim Gate => (SemaphoreSlim)typeof(Plugin)
        .GetProperty("MutationGate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    public void Dispose()
    {
        foreach (var file in _directory.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (!OperatingSystem.IsWindows())
            {
                file.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
        }

        _directory.Delete(recursive: true);
    }

    public static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    internal Task SaveItem(BaseItem item)
    {
        BeforeItemWrite?.Invoke(item);
        _database[item.Id] = StoredItem.Read(item);
        Writes[item.Id] = Writes.GetValueOrDefault(item.Id) + 1;
        return Task.CompletedTask;
    }

    private Plugin Start() => new(
        Stub<IApplicationPaths>.Create((method, _) => method.Name.StartsWith("get_", StringComparison.Ordinal) ? _directory.FullName : null),
        _serializer);

    private Guid Add(BaseItem item, int? tmdbId, CollectionFolder[] libraries)
    {
        item.Id = Guid.NewGuid();
        if (tmdbId is { } id)
        {
            item.SetProviderId(MetadataProvider.Tmdb, id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        _database[item.Id] = StoredItem.Read(item);
        _membership[item.Id] = libraries.ToList();
        return item.Id;
    }

    private BaseItem? Find(Guid id)
    {
        if (_cache.TryGetValue(id, out var cached))
        {
            return cached;
        }

        if (_folders.FirstOrDefault(f => f.Id == id) is { } folder)
        {
            return folder;
        }

        return _database.TryGetValue(id, out var stored) ? _cache[id] = stored.Create(this) : null;
    }

    private object? CallLibrary(MethodInfo method, object?[]? args)
    {
        switch (method.Name)
        {
            case "GetCollectionFolders":
                return _membership.TryGetValue(((BaseItem)args![0]!).Id, out var folders)
                    ? folders.Cast<Folder>().ToList() : new List<Folder>();
            case "GetItemById":
                return Find((Guid)args![0]!);
            case "GetItemIds":
                return Select((InternalItemsQuery)args![0]!).ToList();
            case "GetItemList":
                return Select((InternalItemsQuery)args![0]!).Select(id => _database[id].Create(this)).ToList();
            default:
                return null;
        }
    }

    private IEnumerable<Guid> Select(InternalItemsQuery query)
    {
        Queries.Add(query);
        return _database.Where(row => query.IncludeItemTypes.Contains(row.Value.Kind)
                && (query.TopParentIds.Length == 0
                    || _membership[row.Key].Any(f => f.PhysicalFolderIds.Intersect(query.TopParentIds).Any())))
            .Select(row => row.Key);
    }

    // The same steps as Jellyfin's MyXmlSerializer: FileMode.Create truncates first, reading validates characters.
    private object? Serialize(MethodInfo method, object?[]? args)
    {
        if (method.Name == "DeserializeFromFile")
        {
            using var input = File.OpenRead((string)args![1]!);
            using var reader = XmlReader.Create(input);
            return new XmlSerializer((Type)args[0]!).Deserialize(reader);
        }

        if (method.Name == "SerializeToFile")
        {
            var file = (string)args![1]!;
            using var output = new FileStream(file, FileMode.Create, FileAccess.Write);
            AfterTruncation?.Invoke(file);
            using (var text = new StreamWriter(output, null, -1, leaveOpen: true))
            using (var writer = new XmlTextWriter(text) { Formatting = Formatting.Indented })
            {
                new XmlSerializer(args[0]!.GetType()).Serialize(writer, args[0]);
            }

            Saves.Add((file, output.Length));
        }

        return null;
    }
}

/// <summary>The stored values of one item.</summary>
public sealed record StoredItem
{
    public required BaseItemKind Kind { get; init; }
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string? OriginalTitle { get; init; }
    public string? Overview { get; init; }
    public string? Tagline { get; init; }
    public string? ForcedSortName { get; init; }
    public string[] Genres { get; init; } = Array.Empty<string>();
    public MetadataField[] LockedFields { get; init; } = Array.Empty<MetadataField>();
    public bool IsLocked { get; init; }
    public Dictionary<string, string> ProviderIds { get; init; } = new();
    public int? IndexNumber { get; init; }
    public int? ParentIndexNumber { get; init; }
    public int? IndexNumberEnd { get; init; }
    public Guid SeriesId { get; init; }
    public string? DisplayOrder { get; init; }

    public static StoredItem Read(BaseItem item) => new()
    {
        Kind = item switch
        {
            Movie => BaseItemKind.Movie,
            Series => BaseItemKind.Series,
            Season => BaseItemKind.Season,
            _ => BaseItemKind.Episode,
        },
        Id = item.Id,
        Name = item.Name,
        OriginalTitle = item.OriginalTitle,
        Overview = item.Overview,
        Tagline = item.Tagline,
        ForcedSortName = item.ForcedSortName,
        Genres = item.Genres.ToArray(),
        LockedFields = (item.LockedFields ?? Array.Empty<MetadataField>()).ToArray(),
        IsLocked = item.IsLocked,
        ProviderIds = new(item.ProviderIds),
        IndexNumber = item.IndexNumber,
        ParentIndexNumber = item.ParentIndexNumber,
        IndexNumberEnd = (item as Episode)?.IndexNumberEnd,
        SeriesId = (item as Episode)?.SeriesId ?? (item as Season)?.SeriesId ?? Guid.Empty,
        DisplayOrder = (item as Series)?.DisplayOrder,
    };

    public BaseItem Create(FakeServer server)
    {
        BaseItem item = Kind switch
        {
            BaseItemKind.Movie => new ServerMovie { Server = server },
            BaseItemKind.Series => new ServerSeries { Server = server, DisplayOrder = DisplayOrder },
            BaseItemKind.Season => new ServerSeason { Server = server, SeriesId = SeriesId },
            _ => new ServerEpisode { Server = server, SeriesId = SeriesId, IndexNumberEnd = IndexNumberEnd },
        };
        item.Id = Id;
        item.Name = Name;
        item.OriginalTitle = OriginalTitle;
        item.Overview = Overview;
        item.Tagline = Tagline;
        item.ForcedSortName = ForcedSortName;
        item.Genres = Genres.ToArray();
        item.LockedFields = LockedFields.ToArray();
        item.IsLocked = IsLocked;
        item.ProviderIds = new(ProviderIds);
        item.IndexNumber = IndexNumber;
        item.ParentIndexNumber = ParentIndexNumber;
        return item;
    }
}

public sealed class ServerMovie : Movie
{
    public FakeServer? Server { get; init; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType updateReason, CancellationToken cancellationToken) => Server!.SaveItem(this);
}

public sealed class ServerSeries : Series
{
    public FakeServer? Server { get; init; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType updateReason, CancellationToken cancellationToken) => Server!.SaveItem(this);
}

public sealed class ServerSeason : Season
{
    public FakeServer? Server { get; init; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType updateReason, CancellationToken cancellationToken) => Server!.SaveItem(this);
}

public sealed class ServerEpisode : Episode
{
    public FakeServer? Server { get; init; }
    public override Task UpdateToRepositoryAsync(ItemUpdateType updateReason, CancellationToken cancellationToken) => Server!.SaveItem(this);
}

/// <summary>Records messages from every logger of one server in a single queue.</summary>
public sealed class RecordingLogger<T>(ConcurrentQueue<(LogLevel Level, string Message)> log) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        log.Enqueue((logLevel, formatter(state, exception)));
}

/// <summary>Answers with payloads shaped like TMDb v3, including its fallback for missing translations.</summary>
public sealed class FakeTmdb : HttpMessageHandler
{
    private readonly Dictionary<string, FakeTitle> _titles = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> Requests { get; } = new();

    /// <summary>Gets or sets a hook that runs first and may replace the response.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    public FakeTitle this[int id]
    {
        get
        {
            var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return _titles.TryGetValue(key, out var title) ? title : _titles[key] = new FakeTitle();
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests.Enqueue(request.RequestUri!.PathAndQuery);
        if (Intercept?.Invoke(request) is { } replacement)
        {
            return Task.FromResult(replacement);
        }

        var path = request.RequestUri.AbsolutePath.Trim('/').Split('/').Skip(1).ToArray();
        var query = request.RequestUri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[^1]));
        if (!_titles.TryGetValue(path[1], out var title))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }

        var body = title.Respond(path, query.GetValueOrDefault("language", "en-US"),
            query.GetValueOrDefault("append_to_response", string.Empty).Contains("translations", StringComparison.Ordinal));
        return Task.FromResult(body is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
    }
}

/// <summary>One movie or series in <see cref="FakeTmdb"/>.</summary>
public sealed class FakeTitle
{
    public string OriginalLanguage { get; set; } = "en";
    public string OriginalTitle { get; set; } = "Original title";

    /// <summary>Gets the translated titles by language, such as "tr" or "pt-BR".</summary>
    public Dictionary<string, string> Titles { get; } = new();
    public Dictionary<string, string> Overviews { get; } = new();
    public Dictionary<string, string[]> Genres { get; } = new();

    /// <summary>Gets season names and descriptions by "season:language".</summary>
    public Dictionary<string, (string Name, string Overview)> Seasons { get; } = new();

    /// <summary>Gets episode names and descriptions by "season:episode:language".</summary>
    public Dictionary<string, (string Name, string Overview)> Episodes { get; } = new();

    internal object? Respond(string[] path, string language, bool withTranslations)
    {
        var series = path[0] == "tv";
        if (path.Length > 2 && path[2] == "translations")
        {
            return new { translations = Translations(series) };
        }

        if (path.Length > 2 && path[2] == "season")
        {
            return path.Length > 4 ? Episode(path[3] + ":" + path[5], language) : Season(path[3], language);
        }

        // TMDb answers with the original title when the requested translation does not exist.
        var title = Titles.GetValueOrDefault(language) ?? Titles.GetValueOrDefault(language.Split('-')[0]) ?? OriginalTitle;
        var body = new Dictionary<string, object?>
        {
            ["original_language"] = OriginalLanguage,
            [series ? "original_name" : "original_title"] = OriginalTitle,
            [series ? "name" : "title"] = title,
            ["overview"] = Overviews.GetValueOrDefault(language) ?? string.Empty,
            ["tagline"] = string.Empty,
            ["genres"] = (Genres.GetValueOrDefault(language) ?? Array.Empty<string>()).Select(name => new { name }).ToArray(),
        };
        if (withTranslations)
        {
            body["translations"] = new { translations = Translations(series) };
        }

        return body;
    }

    private object[] Translations(bool series) => Titles.Keys.Union(Overviews.Keys).Append(OriginalLanguage).Distinct().Select(code =>
    {
        var parts = code.Split('-');
        var name = Titles.GetValueOrDefault(code) ?? string.Empty;
        return (object)new
        {
            iso_639_1 = parts[0],
            iso_3166_1 = parts.Length > 1 ? parts[1] : parts[0].ToUpperInvariant(),
            data = series ? (object)new { name } : new { title = name },
        };
    }).ToArray();

    private object? Season(string season, string language)
    {
        var known = Episodes.Where(e => e.Key.StartsWith(season + ":", StringComparison.Ordinal)
            && e.Key.EndsWith(":" + language, StringComparison.Ordinal)).ToList();
        if (known.Count == 0 && !Seasons.ContainsKey(season + ":" + language))
        {
            return null;
        }

        var (name, overview) = Seasons.GetValueOrDefault(season + ":" + language, ("Season " + season, string.Empty));
        return new
        {
            name,
            overview,
            season_number = int.Parse(season, System.Globalization.CultureInfo.InvariantCulture),
            episodes = known.Select(e => new
            {
                episode_number = int.Parse(e.Key.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture),
                name = e.Value.Name,
                overview = e.Value.Overview,
            }).ToArray(),
        };
    }

    private object? Episode(string number, string language) =>
        Episodes.TryGetValue(number + ":" + language, out var episode) ? new { name = episode.Name, overview = episode.Overview } : null;
}
