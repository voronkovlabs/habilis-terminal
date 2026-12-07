using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Habilis.Aws.Common;
using HabilisTerminal.Plugins;

namespace Habilis.Aws.Ssm;

/// <summary>A folder row: the full path, for operations that run after the panel moved on.</summary>
internal sealed record FolderTag(string Path, int Count);

/// <summary>A version row: the parameter's name and the version.</summary>
internal sealed record VersionTag(string Name, ParameterVersion Version);

/// <summary>
/// The parameters of one account and region (issue #448), in three views:
/// <list type="bullet">
/// <item>a folder: the parameters at this level and folders of deeper names, values decrypted;</item>
/// <item>a search (Alt+F7): every parameter matching the filters, by full name;</item>
/// <item>a parameter's versions (Enter on it): values, labels, who changed it and when.</item>
/// </list>
/// Create (Shift+F4), edit (F4), delete (F8), tags, labels, F5 to and from local files: SsmPanel.Edit.cs and
/// SsmPanel.Files.cs.
/// </summary>
internal sealed partial class SsmPanel : IPanelProvider, IPanelCommands, IViewEntry, IQuickViewEntry, IDeleteEntries, IMakeFolder, IGetFiles, IPutFiles
{
    public const string ValueKey = "value";
    public const string TypeKey = "type";
    public const string TierKey = "tier";
    public const string VersionKey = "version";
    public const string ModifiedByKey = "modifiedBy";
    public const string DescriptionKey = "description";
    public const string LabelsKey = "labels";
    private const int ParallelRequests = 4;
    private const int ValueColumnLength = 200;

    private readonly IPluginHost _host;
    private readonly Func<AwsSession, ISsmApi> _connect;
    private readonly Func<DateTime> _utcNow;
    private readonly HashSet<string> _virtualFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<PanelCommand> _folderCommands;
    private readonly IReadOnlyList<PanelCommand> _versionCommands;
    private SsmSettings _settings;
    private AwsSession _session;
    private ISsmApi? _api;
    private string _path;
    private ParameterQuery? _query;
    private ParameterInfo? _history;

    /// <summary>The parameters under a folder at any depth, from the last full read; navigation reuses it.</summary>
    private (string Path, List<ParameterInfo> Parameters)? _cache;

    /// <summary>Set by Enter and "..": the next listing comes from the cache when it covers the new folder.</summary>
    private bool _reuseCache;

    private Summary? _summary;

    public SsmPanel(IPluginHost host, SsmSettings settings, AwsSession session, Func<AwsSession, ISsmApi> connect, string path = ParameterPaths.Root, ParameterQuery? query = null, Func<DateTime>? utcNow = null)
    {
        _host = host;
        _settings = settings;
        _session = session;
        _connect = connect;
        _path = ParameterPaths.Normalize(path);
        _query = query;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _folderCommands =
        [
            new PanelCommand("Create parameter", "Shift+F4", CreateAsync),
            new PanelCommand("Edit parameter", "F4", EditAsync) { AppliesTo = (current, _) => current?.Tag is ParameterInfo },
            new PanelCommand("Version history", null, ShowHistoryAsync) { AppliesTo = (current, _) => current?.Tag is ParameterInfo },
            new PanelCommand("Edit tags", null, EditTagsAsync) { AppliesTo = (current, _) => current?.Tag is ParameterInfo },
            new PanelCommand("Go to parameter", "Ctrl+G", GoToAsync),
            new PanelCommand("Find parameters", "Alt+F7", FindAsync),
            new PanelCommand("Switch profile and region", "Shift+F2", SwitchAsync),
            new PanelCommand("Parameter Store account settings", null, AccountSettingsAsync),
            new PanelCommand("Settings", null, ConfigureAsync),
        ];
        _versionCommands =
        [
            new PanelCommand("Edit labels", "F4", EditLabelsAsync) { AppliesTo = (current, _) => current?.Tag is VersionTag },
            new PanelCommand("Restore this version (as a new version)", null, RestoreAsync) { AppliesTo = (current, _) => current?.Tag is VersionTag },
            new PanelCommand("Edit tags", null, EditTagsAsync),
            new PanelCommand("Go to parameter", "Ctrl+G", GoToAsync),
            new PanelCommand("Settings", null, ConfigureAsync),
        ];
    }

    public string Title => _history is { } parameter
        ? $"SSM · {_session.Profile} · {_session.Region} · versions of {parameter.Name}"
        : _query is not null
            ? $"SSM · {_session.Profile} · {_session.Region} · search in {_path}"
            : $"SSM · {_session.Profile} · {_session.Region} · {_path}";

    /// <summary>
    /// The folder, with the search when there is one. Inside a parameter's versions: the parameter's own name, which
    /// opens its folder with the cursor on it.
    /// </summary>
    public string Location => _history is { } parameter && parameter.Name.StartsWith('/')
        ? SsmLocation.Format(_session.Profile, _session.Region, parameter.Name, null)
        : SsmLocation.Format(_session.Profile, _session.Region, _path, _query);

    /// <summary>
    /// "cd /app/prod/db", "cd db", "cd ../x" with this panel active (issue #452): that place in this profile and region. A
    /// parameter's path opens its folder with the cursor on it (see ListFolderAsync). An ARN keeps the profile and takes
    /// the ARN's region.
    /// </summary>
    public string? ResolveAddress(string text)
    {
        if (ParameterPaths.ParseArn(text) is { } arn)
        {
            return SsmLocation.Format(_session.Profile, arn.Region, ParameterPaths.Normalize(arn.Name), null);
        }

        return ParameterPaths.Resolve(Folder, text) is { } path ? SsmLocation.Format(_session.Profile, _session.Region, path, null) : null;
    }

    /// <summary>The folder relative paths start from: inside a parameter's versions, the parameter's folder.</summary>
    private string Folder => _history is { } parameter ? ParameterPaths.FolderOf(ParameterPaths.Normalize(parameter.Name)) : _path;

    /// <summary>The name the cursor goes to on the first listing: a parameter opened by its ARN or name.</summary>
    public string? InitialCursor { get; set; }

    public IReadOnlyList<PanelLayout> Layouts => _history is null ? ParameterLayouts : VersionLayouts;

    public IReadOnlyList<PanelSortKey> SortKeys => _history is null ? ParameterSortKeys : VersionSortKeys;

    public string? DefaultSortKey => _history is null ? null : VersionKey;

    public bool DefaultSortDescending => _history is not null;

    public IReadOnlyList<PanelCommand> Commands => _history is null ? _folderCommands : _versionCommands;

    /// <summary>The folder the panel shows (the root "/" at the top).</summary>
    internal string CurrentPath => _path;

    internal ParameterQuery? Query => _query;

    internal ParameterInfo? HistoryOf => _history;

    private static readonly PanelLayout[] ParameterLayouts =
    [
        new("Values", [new PanelColumn(ValueKey, "Value", 320), new PanelColumn(TypeKey, "Type", 100), new PanelColumn(VersionKey, "Version", 64, AlignRight: true)]),
        new("Details", [new PanelColumn(TypeKey, "Type", 100), new PanelColumn(TierKey, "Tier", 80), new PanelColumn(VersionKey, "Version", 64, AlignRight: true), new PanelColumn(PanelColumn.ModifiedKey, "Modified", 130), new PanelColumn(ModifiedByKey, "Modified by", 180), new PanelColumn(DescriptionKey, "Description", 240)]),
        new("Names", []),
    ];

    private static readonly PanelLayout[] VersionLayouts =
    [
        new("Versions", [new PanelColumn(ValueKey, "Value", 300), new PanelColumn(LabelsKey, "Labels", 160), new PanelColumn(PanelColumn.ModifiedKey, "Modified", 130), new PanelColumn(ModifiedByKey, "Modified by", 180)]),
        new("Details", [new PanelColumn(TypeKey, "Type", 100), new PanelColumn(TierKey, "Tier", 80), new PanelColumn(LabelsKey, "Labels", 160), new PanelColumn(DescriptionKey, "Description", 240)]),
    ];

    private static readonly PanelSortKey[] ParameterSortKeys = [new(TypeKey, "Type"), new(TierKey, "Tier"), new(VersionKey, "Version"), new(ModifiedByKey, "Modified by")];

    private static readonly PanelSortKey[] VersionSortKeys = [new(VersionKey, "Version"), new(LabelsKey, "Labels")];

    public IReadOnlyList<InfoLine> Info
    {
        get
        {
            var lines = new List<InfoLine> { new("Profile", _session.Profile), new("Region", _session.Region) };
            if (_history is { } parameter)
            {
                lines.Add(new("Parameter", parameter.Name));
                lines.Add(new("Current version", parameter.Version.ToString(CultureInfo.InvariantCulture)));
                lines.Add(new("Versions", _summary is { } versions ? ParameterPaths.Count(versions.Parameters) : "loading…"));
            }
            else
            {
                lines.Add(new("Folder", _path));
                if (_query is { } query)
                {
                    lines.Add(new("Search", Describe(query)));
                }

                if (_summary is { } summary)
                {
                    lines.Add(new(_query is null ? "Parameters here" : "Parameters found", ParameterPaths.Count(summary.Parameters)));
                    if (_query is null)
                    {
                        lines.Add(new("Folders here", ParameterPaths.Count(summary.Folders)));
                        lines.Add(new("Parameters under", ParameterPaths.Count(summary.Under)));
                    }

                    lines.Add(new("Loaded at", summary.LoadedAt.ToLocalTime().ToString("T", CultureInfo.CurrentCulture)));
                }
                else
                {
                    lines.Add(new("Parameters", "loading…"));
                }
            }

            lines.Add(new("Credentials", _session.CredentialsDescription));
            return lines;
        }
    }

    private ISsmApi Api => _api ??= _connect(_session);

    public string? EntryAddress(PanelEntry entry) => entry.Tag switch
    {
        ParameterInfo parameter => parameter.Name,
        FolderTag folder => folder.Path,
        VersionTag version => $"{version.Name}:{version.Version.Version.ToString(CultureInfo.InvariantCulture)}",
        _ => null,
    };

    public IAsyncEnumerable<IReadOnlyList<PanelEntry>> ListAsync(CancellationToken cancellationToken)
    {
        var reuse = _reuseCache;
        _reuseCache = false;
        return _history is { } parameter ? ListVersionsAsync(parameter, cancellationToken)
            : _query is { } query ? SearchAsync(query, cancellationToken)
            : ListFolderAsync(reuse, cancellationToken);
    }

    public Task<bool> EnterAsync(PanelEntry entry, CancellationToken cancellationToken)
    {
        switch (entry.Tag)
        {
            case FolderTag folder:
                _path = folder.Path;
                _reuseCache = true;
                return Task.FromResult(true);
            case ParameterInfo parameter:
                _history = parameter;
                return Task.FromResult(true);
            default:
                // A version: the host views it, as F3 does.
                return Task.FromResult(false);
        }
    }

    public Task<bool> GoUpAsync(CancellationToken cancellationToken)
    {
        if (_history is { } parameter)
        {
            _history = null;
            _reuseCache = _query is null;
            InitialCursor = _query is null ? ParameterPaths.LeafOf(parameter.Name) : parameter.Name;
            return Task.FromResult(true);
        }

        if (_query is not null)
        {
            _query = null;
            _reuseCache = true;
            return Task.FromResult(true);
        }

        if (ParameterPaths.ParentOf(_path) is not { } parent)
        {
            return Task.FromResult(false);
        }

        InitialCursor = ParameterPaths.LeafOf(_path);
        _path = parent;
        _reuseCache = true;
        return Task.FromResult(true);
    }

    private async IAsyncEnumerable<IReadOnlyList<PanelEntry>> ListFolderAsync(bool reuse, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _summary = null;
        var parameters = reuse && _cache is { } cache && ParameterPaths.IsUnderOrSelf(_path, cache.Path)
            ? cache.Parameters
            : await ReadAllAsync(_path, cancellationToken).ConfigureAwait(false);

        var nodes = ParameterPaths.Children(parameters, _path);
        if (nodes.Count == 0 && _path != ParameterPaths.Root && !_virtualFolders.Any(f => ParameterPaths.IsUnderOrSelf(f, _path)))
        {
            // "ssm:prof/region/app/db" where /app/db is a parameter (its versions' location, or typed): its folder with
            // the cursor on it.
            // A name without folders ("db") sits at the top as "/db" does: ask for both.
            string[] names = ParameterPaths.FolderOf(_path) == ParameterPaths.Root ? [_path, _path[1..]] : [_path];
            var exists = await GuardAsync(() => Api.GetValuesAsync(names, cancellationToken), $"Reading {_path}").ConfigureAwait(false);
            if (exists.Count > 0)
            {
                InitialCursor = ParameterPaths.LeafOf(_path);
                _path = ParameterPaths.FolderOf(_path);
                parameters = await ReadAllAsync(_path, cancellationToken).ConfigureAwait(false);
                nodes = ParameterPaths.Children(parameters, _path);
            }
            else
            {
                // Nothing by that path (#453): the nearest folder above with something in it, the cursor on the name
                // closest to what was typed.
                var missing = _path;
                while (nodes.Count == 0 && ParameterPaths.ParentOf(_path) is { } parent && !_virtualFolders.Any(f => ParameterPaths.IsUnderOrSelf(f, _path)))
                {
                    _path = parent;
                    parameters = await ReadAllAsync(_path, cancellationToken).ConfigureAwait(false);
                    nodes = ParameterPaths.Children(parameters, _path);
                }

                InitialCursor = ParameterPaths.Closest(ParameterPaths.NextSegment(missing, _path), nodes.Select(n => n.Name));
                _host.ShowStatus($"Not found: {missing}. This is the nearest folder.");
            }
        }

        var folders = nodes.Where(n => n.IsFolder).Select(n => FolderEntry(ParameterPaths.Join(_path, n.Name), n.Name, n.Count)).ToList();
        foreach (var folder in _virtualFolders.Where(f => ParameterPaths.FolderOf(f) == _path))
        {
            var leaf = ParameterPaths.LeafOf(folder);
            if (!folders.Any(e => e.Name == leaf))
            {
                folders.Add(FolderEntry(folder, leaf, 0));
            }
        }

        if (folders.Count > 0)
        {
            yield return folders;
        }

        var leaves = nodes.Where(n => !n.IsFolder).Select(n => n.Parameter!).ToList();
        await foreach (var batch in WithValuesAsync(leaves, full: false, cancellationToken).ConfigureAwait(false))
        {
            yield return batch;
        }

        _summary = new Summary(leaves.Count, folders.Count, parameters.Count(p => ParameterPaths.IsUnder(p.Name, _path)), DateTime.UtcNow);
    }

    /// <summary>Every parameter under <paramref name="path"/>, kept as the cache for navigation inside it.</summary>
    private async Task<List<ParameterInfo>> ReadAllAsync(string path, CancellationToken cancellationToken)
    {
        var all = new List<ParameterInfo>();
        await using var pages = Api.DescribeAsync(path, null, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await pages.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw AwsErrors.Describe(ex, "Listing the parameters", _session);
            }

            all.AddRange(pages.Current);
        }

        _cache = (path, all);
        return all;
    }

    private async IAsyncEnumerable<IReadOnlyList<PanelEntry>> SearchAsync(ParameterQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _summary = null;
        var found = 0;
        await using var pages = Api.DescribeAsync(null, query, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await pages.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw AwsErrors.Describe(ex, "Searching the parameters", _session);
            }

            // The search runs under the panel's folder: the Path filter cannot go with "name contains", so it is applied here.
            var page = pages.Current.Where(p => ParameterPaths.IsUnder(p.Name, _path)).ToList();
            found += page.Count;
            await foreach (var batch in WithValuesAsync(page, full: true, cancellationToken).ConfigureAwait(false))
            {
                yield return batch;
            }
        }

        _summary = new Summary(found, 0, found, DateTime.UtcNow);
    }

    /// <summary>The rows for parameters, with their values read 10 per request, a few requests at a time.</summary>
    private async IAsyncEnumerable<IReadOnlyList<PanelEntry>> WithValuesAsync(List<ParameterInfo> parameters, bool full, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (parameters.Count == 0)
        {
            yield break;
        }

        using var gate = new SemaphoreSlim(ParallelRequests);
        var tasks = parameters.Chunk(10).Select(async chunk =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var values = await GuardAsync(() => Api.GetValuesAsync([.. chunk.Select(p => p.Name)], cancellationToken), "Reading the values").ConfigureAwait(false);
                return (Chunk: chunk, Values: values);
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        foreach (var task in tasks)
        {
            var (chunk, values) = await task.ConfigureAwait(false);
            lock (_values)
            {
                foreach (var value in values)
                {
                    _values[value.Key] = value.Value;
                }
            }

            yield return chunk.Select(p => ParameterEntry(p, values.GetValueOrDefault(p.Name), full)).ToList();
        }
    }

    private async IAsyncEnumerable<IReadOnlyList<PanelEntry>> ListVersionsAsync(ParameterInfo parameter, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        _summary = null;
        var versions = await GuardAsync(() => Api.HistoryAsync(parameter.Name, cancellationToken), $"Reading the history of {parameter.Name}").ConfigureAwait(false);
        yield return versions.Select(v => VersionEntry(parameter.Name, v, v.Version == versions[^1].Version)).ToList();
        _summary = new Summary(versions.Count, 0, versions.Count, DateTime.UtcNow);
    }

    internal static PanelEntry FolderEntry(string path, string leaf, int count) => new(leaf, IsFolder: true)
    {
        Tag = new FolderTag(path, count),
        Cells = new Dictionary<string, CellValue>
        {
            [ValueKey] = new(count == 0 ? "(empty)" : count == 1 ? "1 parameter" : $"{ParameterPaths.Count(count)} parameters", (long)count),
        },
    };

    internal static PanelEntry ParameterEntry(ParameterInfo parameter, string? value, bool fullName) => new(fullName ? parameter.Name : ParameterPaths.LeafOf(parameter.Name), Modified: parameter.Modified)
    {
        Tag = parameter,
        Cells = new Dictionary<string, CellValue>
        {
            [ValueKey] = new(OneLine(value ?? string.Empty)),
            [TypeKey] = new(parameter.Type),
            [TierKey] = new(parameter.Tier),
            [VersionKey] = new(parameter.Version.ToString(CultureInfo.InvariantCulture), parameter.Version),
            [ModifiedByKey] = new(ShortUser(parameter.ModifiedBy)),
            [DescriptionKey] = new(OneLine(parameter.Description ?? string.Empty)),
        },
        Tone = parameter.PolicyList.Any(p => p.Type == ParameterPolicies.Expiration && p.Status is "Finished")
            ? RowTone.Bad
            : parameter.Type == "SecureString" ? RowTone.Accent : RowTone.Normal,
    };

    internal static PanelEntry VersionEntry(string name, ParameterVersion version, bool current) => new($"v{version.Version.ToString(CultureInfo.InvariantCulture)}", Modified: version.Modified)
    {
        Tag = new VersionTag(name, version),
        Cells = new Dictionary<string, CellValue>
        {
            [ValueKey] = new(OneLine(version.Value)),
            [LabelsKey] = new(string.Join(", ", version.Labels)),
            [ModifiedByKey] = new(ShortUser(version.ModifiedBy)),
            [TypeKey] = new(version.Type),
            [TierKey] = new(version.Tier),
            [DescriptionKey] = new(OneLine(version.Description ?? string.Empty)),
            [VersionKey] = new(version.Version.ToString(CultureInfo.InvariantCulture), version.Version),
        },
        Tone = current ? RowTone.Accent : RowTone.Normal,
    };

    /// <summary>F3: a parameter with its value, metadata, labels and tags; a folder's summary; a version.</summary>
    public async Task<(string Title, string Text)?> ViewAsync(PanelEntry entry, CancellationToken cancellationToken)
    {
        switch (entry.Tag)
        {
            case ParameterInfo parameter:
            {
                var value = await ValueOfAsync(parameter.Name, cancellationToken).ConfigureAwait(false);
                var tags = await GuardAsync(() => Api.GetTagsAsync(parameter.Name, cancellationToken), $"Reading the tags of {parameter.Name}").ConfigureAwait(false);
                return (parameter.Name, ParameterText(parameter, value, tags));
            }

            case VersionTag version:
                return ($"{version.Name} v{version.Version.Version.ToString(CultureInfo.InvariantCulture)}", VersionText(version.Name, version.Version));
            case FolderTag folder:
                return (folder.Path, $"Folder:     {folder.Path}\nParameters: {ParameterPaths.Count(folder.Count)} (at any depth)\n\nProfile {_session.Profile}, region {_session.Region}. Folders are the paths of parameter names; they exist while a parameter is in them.\n");
            default:
                return null;
        }
    }

    /// <summary>Ctrl+Q: the value, JSON indented.</summary>
    public Task<string?> QuickViewAsync(PanelEntry entry, CancellationToken cancellationToken) => Task.FromResult(entry.Tag switch
    {
        ParameterInfo parameter => _values.TryGetValue(parameter.Name, out var value) ? Pretty(value) : null,
        VersionTag version => Pretty(version.Version.Value),
        FolderTag folder => $"{folder.Path}\n{ParameterPaths.Count(folder.Count)} parameters under it",
        _ => null,
    });

    private async Task<string> ValueOfAsync(string name, CancellationToken cancellationToken)
    {
        var values = await GuardAsync(() => Api.GetValuesAsync([name], cancellationToken), $"Reading {name}").ConfigureAwait(false);
        if (!values.TryGetValue(name, out var value))
        {
            throw new PluginException($"The parameter {name} no longer exists. Press Ctrl+R.");
        }

        lock (_values)
        {
            _values[name] = value;
        }

        return value;
    }

    internal static string ParameterText(ParameterInfo parameter, string value, IReadOnlyDictionary<string, string> tags)
    {
        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Name:          {parameter.Name}")
            .AppendLine(CultureInfo.InvariantCulture, $"Type:          {parameter.Type}")
            .AppendLine(CultureInfo.InvariantCulture, $"Tier:          {parameter.Tier}")
            .AppendLine(CultureInfo.InvariantCulture, $"Data type:     {parameter.DataType}")
            .AppendLine(CultureInfo.InvariantCulture, $"Version:       {parameter.Version}")
            .AppendLine(CultureInfo.InvariantCulture, $"Modified:      {Time(parameter.Modified)}")
            .AppendLine(CultureInfo.InvariantCulture, $"Modified by:   {parameter.ModifiedBy}");
        if (!string.IsNullOrEmpty(parameter.Description))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Description:   {parameter.Description}");
        }

        if (parameter.Type == "SecureString")
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"KMS key:       {parameter.KeyId}");
        }

        if (!string.IsNullOrEmpty(parameter.AllowedPattern))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Allowed:       {parameter.AllowedPattern}");
        }

        foreach (var policy in parameter.PolicyList)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Policy:        {policy.Type} ({policy.Status}) {policy.Text}");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"Tags:          {(tags.Count == 0 ? "(none)" : string.Join(", ", tags.Select(t => $"{t.Key}={t.Value}")))}");
        return text.AppendLine().AppendLine("Value:").AppendLine(Pretty(value)).ToString();
    }

    internal static string VersionText(string name, ParameterVersion version)
    {
        var text = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Name:          {name}")
            .AppendLine(CultureInfo.InvariantCulture, $"Version:       {version.Version}")
            .AppendLine(CultureInfo.InvariantCulture, $"Labels:        {(version.Labels.Count == 0 ? "(none)" : string.Join(", ", version.Labels))}")
            .AppendLine(CultureInfo.InvariantCulture, $"Type:          {version.Type}")
            .AppendLine(CultureInfo.InvariantCulture, $"Tier:          {version.Tier}")
            .AppendLine(CultureInfo.InvariantCulture, $"Data type:     {version.DataType}")
            .AppendLine(CultureInfo.InvariantCulture, $"Modified:      {Time(version.Modified)}")
            .AppendLine(CultureInfo.InvariantCulture, $"Modified by:   {version.ModifiedBy}");
        if (!string.IsNullOrEmpty(version.Description))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Description:   {version.Description}");
        }

        foreach (var policy in version.Policies ?? [])
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"Policy:        {policy.Type} ({policy.Status}) {policy.Text}");
        }

        return text.AppendLine().AppendLine("Value:").AppendLine(Pretty(version.Value)).ToString();
    }

    /// <summary>A value as it is, or indented when it is a JSON object or array.</summary>
    internal static string Pretty(string value)
    {
        var trimmed = value.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var json = JsonDocument.Parse(value);
                return JsonSerializer.Serialize(json.RootElement, PrettyJson);
            }
            catch (JsonException)
            {
            }
        }

        return value;
    }

    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A value or description on one line for a column: line breaks shown as ↵, cut at 200 characters.</summary>
    internal static string OneLine(string text)
    {
        var line = text.Replace("\r\n", " ↵ ", StringComparison.Ordinal).Replace('\n', '↵').Replace('\r', '↵').Replace('\t', ' ');
        return line.Length > ValueColumnLength ? line[..ValueColumnLength] + "…" : line;
    }

    /// <summary>"arn:aws:sts::123:assumed-role/Admin/jane" → "Admin/jane"; "arn:aws:iam::123:user/bob" → "bob".</summary>
    internal static string ShortUser(string? arn)
    {
        if (string.IsNullOrEmpty(arn))
        {
            return string.Empty;
        }

        var colon = arn.LastIndexOf(':');
        var resource = colon >= 0 ? arn[(colon + 1)..] : arn;
        var slash = resource.IndexOf('/', StringComparison.Ordinal);
        return slash >= 0 ? resource[(slash + 1)..] : resource;
    }

    private static string Time(DateTime? time) => time is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : string.Empty;

    private static string Describe(ParameterQuery query)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(query.NameContains))
        {
            parts.Add($"name contains \"{query.NameContains}\"");
        }

        if (!string.IsNullOrEmpty(query.Type))
        {
            parts.Add($"type {query.Type}");
        }

        if (!string.IsNullOrEmpty(query.Tier))
        {
            parts.Add($"tier {query.Tier}");
        }

        if (!string.IsNullOrEmpty(query.Label))
        {
            parts.Add($"label {query.Label}");
        }

        if (!string.IsNullOrEmpty(query.DataType))
        {
            parts.Add($"data type {query.DataType}");
        }

        if (!string.IsNullOrEmpty(query.KeyId))
        {
            parts.Add($"KMS key {query.KeyId}");
        }

        return string.Join(", ", parts);
    }

    /// <summary>Runs an AWS call; its failure becomes a plain message.</summary>
    private async Task<T> GuardAsync<T>(Func<Task<T>> call, string action)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PluginException)
        {
            throw AwsErrors.Describe(ex, action, _session);
        }
    }

    private async Task GuardAsync(Func<Task> call, string action)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not PluginException)
        {
            throw AwsErrors.Describe(ex, action, _session);
        }
    }

    /// <summary>Called by the plugin after the settings changed: the next listing uses them.</summary>
    internal void Apply(SsmSettings settings)
    {
        _settings = settings;
        Reconnect(settings.Session(_session.Profile, _session.Region));
    }

    private void Reconnect(AwsSession session)
    {
        _api?.Dispose();
        _api = null;
        _session = session;
        _summary = null;
        _cache = null;
        _values.Clear();
    }

    public ValueTask DisposeAsync()
    {
        _api?.Dispose();
        _api = null;
        _values.Clear();
        return ValueTask.CompletedTask;
    }

    private sealed record Summary(int Parameters, int Folders, int Under, DateTime LoadedAt);
}
