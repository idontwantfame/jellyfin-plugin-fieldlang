using System.Globalization;
using Jellyfin.Plugin.FieldLang.Configuration;
using Jellyfin.Plugin.FieldLang.Persistence;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.FieldLang;

/// <summary>
/// Per-field metadata language plugin.
/// </summary>
public partial class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    internal static SemaphoreSlim MutationGate { get; } = new(1, 1);

    /// <inheritdoc />
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // Wait() does not queue behind asynchronous waiters. A running sweep takes the gate again at
        // once for its next item and could keep a settings save waiting until the sweep has finished.
        MutationGate.WaitAsync().GetAwaiter().GetResult();
        try
        {
            var incoming = (PluginConfiguration)configuration;
            var previousScopes = GetOriginalTitleScopes(Configuration);
            var enabledScopes = GetOriginalTitleScopes(incoming);
            // Journal and approvals belong to the server. A dashboard save may be based on an
            // older config response and must not erase backups created by the running task.
            incoming.OriginalTitleBackups = Configuration.OriginalTitleBackups;
            incoming.FieldLockOwnershipTracked = Configuration.FieldLockOwnershipTracked;
            incoming.UncheckedLockItems = Configuration.UncheckedLockItems;
            incoming.OriginalTitleApprovals = Configuration.OriginalTitleApprovals
                .Where(a => a.RuleScopes.Count == 0
                    ? previousScopes.SetEquals(enabledScopes)
                    : a.RuleScopes.Any(enabledScopes.Contains))
                .Select(a => new OriginalTitleApproval
                {
                    ItemId = a.ItemId,
                    CurrentTitle = a.CurrentTitle,
                    ProposedTitle = a.ProposedTitle,
                    RuleScopes = a.RuleScopes.Where(enabledScopes.Contains).ToList(),
                })
                .ToList();
            incoming.OriginalTitleApprovedScopes = Configuration.OriginalTitleApprovedScopes
                .Where(enabledScopes.Contains)
                .ToList();
            foreach (var library in incoming.Libraries)
            {
                foreach (var type in new[] { "Movie", "Series" })
                {
                    if (library.Rules.Any(r => r.ItemType == type && r.Field == "OriginalTitle"))
                    {
                        library.Rules.RemoveAll(r => r.ItemType == type && r.Field == "Name");
                        foreach (var rule in library.Rules.Where(r => r.ItemType == type && r.Field == "OriginalTitle"))
                        {
                            rule.Lock = true;
                        }
                    }
                }
            }

            // The base method activates the settings before it saves them. If saving failed, the
            // server would then run with settings that the dashboard reported as not saved.
            SaveConfiguration(incoming);
            Configuration = incoming;
            ConfigurationChanged?.Invoke(this, incoming);
        }
        finally
        {
            MutationGate.Release();
        }
    }

    internal static string OriginalTitleScope(string libraryId, string itemType, FieldLanguageRule rule)
    {
        var scope = libraryId.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant() + ":" + itemType;
        var conditions = OriginalTitlePolicy.LanguageRuleIdentity(rule);
        return conditions.Length == 0 ? scope : scope + ":" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(conditions)));
    }

    internal static HashSet<string> GetOriginalTitleScopes(PluginConfiguration config) => config.Libraries
        .SelectMany(l => l.Rules.Where(r => r.Field == "OriginalTitle" && r.ItemType is "Movie" or "Series")
            // Only the first rule of a type is used and previewed.
            .DistinctBy(r => r.ItemType, StringComparer.Ordinal)
            .Select(r => OriginalTitleScope(l.LibraryId, r.ItemType, r)))
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>Initializes a new instance of the <see cref="Plugin"/> class.</summary>
    /// <param name="applicationPaths">Application paths.</param>
    /// <param name="xmlSerializer">XML serializer.</param>
    /// <param name="logger">Logger.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin>? logger = null)
        : base(applicationPaths, xmlSerializer)
    {
        _logger = logger ?? NullLogger<Plugin>.Instance;
        _pending = new PendingItemJournal(xmlSerializer, ConfigurationFilePath, _logger);
        LoadState();
        Instance = this;
    }

    /// <summary>Gets the singleton instance.</summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Field Language";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("6b2f4a3c-9d51-4f27-8a6e-1c0d7b5e93a4");

    /// <inheritdoc />
    public override string Description =>
        "Pull individual metadata fields in different languages -- English titles with Turkish descriptions, or any other combination, per library.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = string.Format(
                CultureInfo.InvariantCulture,
                "{0}.Configuration.configPage.html",
                GetType().Namespace),
        };
    }
}
