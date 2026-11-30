using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using HabilisTerminal.Plugins;

namespace Habilis.PowerShell;

/// <summary>
/// The panel (issue #428). Every listing asks the console through <see cref="IPluginConsole.EvaluateAsync"/> with
/// Context.ps1, and the panel lists again by itself whenever a command finished or another console tab came to the front.
/// </summary>
internal sealed class ContextPanel : IPanelProvider, IViewEntry, IDeleteEntries
{
    internal const string TypeKey = "type";
    internal const string ValueKey = "value";
    internal const string SourceKey = "source";

    private static readonly Lazy<string> Library = new(LoadLibrary);

    private readonly IPluginHost _host;
    private readonly IPluginConsole _console;
    private readonly ContextLocation _location = new();
    private int _startCount;
    private bool _tracked = true;
    private DateTime? _listedAt;

    public ContextPanel(IPluginHost host, IPluginConsole console, ContextCategory? category)
    {
        _host = host;
        _console = console;
        _location.Category = category;
        _console.Changed += OnConsoleChanged;
    }

    public string Title => _location.Category is not { } category
        ? "PowerShell context"
        : "PowerShell · " + ContextLocation.Folder(category) + (_location.Start ? " · at start" : string.Empty) +
          (_location.Variable is null ? string.Empty : " · " + _location.Expression);

    public string Location => _location.Address;

    public IReadOnlyList<PanelLayout> Layouts => _location.Category switch
    {
        null => [new("Context", [new(ValueKey, "", 260)])],
        ContextCategory.Variables => [new("Variables", [new(TypeKey, "Type", 110), new(ValueKey, "Value", 240)])],
        ContextCategory.Functions => [new("Functions", [new(SourceKey, "Module", 100), new(ValueKey, "Definition", 240)])],
        ContextCategory.Aliases => [new("Aliases", [new(ValueKey, "Command", 200), new(SourceKey, "Module", 110)])],
        ContextCategory.Modules => [new("Modules", [new(ValueKey, "Version", 70, AlignRight: true), new(TypeKey, "Type", 70), new(SourceKey, "Path", 220)])],
        _ => [new("Environment", [new(ValueKey, "Value", 300)])],
    };

    public IReadOnlyList<PanelSortKey> SortKeys { get; } = [new(TypeKey, "Type"), new(ValueKey, "Value")];

    public bool ShowsParent => _location.Category is not null;

    public IReadOnlyList<InfoLine> Info
    {
        get
        {
            var lines = new List<InfoLine>
            {
                new("Console", !_console.IsAvailable ? "not PowerShell" : _console.IsIdle ? "PowerShell, waiting for a command" : "PowerShell, busy"),
            };
            if (_location.Variable is not null)
            {
                lines.Add(new("Value", _location.Expression));
            }

            if (_location.Category is ContextCategory.Variables or ContextCategory.Functions or ContextCategory.Aliases && _location.Variable is null)
            {
                lines.Add(new("At start", _tracked ? $"{_startCount} in {ContextLocation.StartFolder}" : "not known: restart the console"));
            }

            if (_listedAt is { } at)
            {
                lines.Add(new("Updated", at.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture)));
            }

            return lines;
        }
    }

    public async IAsyncEnumerable<IReadOnlyList<PanelEntry>> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (_location.Category is not { } category)
        {
            yield return Enum.GetValues<ContextCategory>().Select(c => new PanelEntry(ContextLocation.Folder(c), IsFolder: true)
            {
                Cells = new Dictionary<string, CellValue> { [ValueKey] = Describe(c) },
                Tag = c,
            }).ToList();
            yield break;
        }

        JsonNode answer;
        try
        {
            answer = await AskAsync(ListRequest(), cancellationToken).ConfigureAwait(false);
        }
        catch (PluginException) when (_location.Variable is not null && _console.IsIdle)
        {
            // The value went away or changed shape since (a command assigned it again): back to the variables.
            _location.Variable = null;
            _location.Path.Clear();
            answer = await AskAsync(ListRequest(), cancellationToken).ConfigureAwait(false);
        }

        _listedAt = DateTime.Now;
        _startCount = answer["start"]?.GetValue<int>() ?? 0;
        _tracked = answer["tracked"]?.GetValue<bool>() ?? false;
        var entries = new List<PanelEntry>();
        if (category is ContextCategory.Variables or ContextCategory.Functions or ContextCategory.Aliases && !_location.Start && _location.Variable is null && _startCount > 0)
        {
            entries.Add(new PanelEntry(ContextLocation.StartFolder, IsFolder: true)
            {
                Group = -1,
                Tone = RowTone.Dim,
                Cells = new Dictionary<string, CellValue> { [ValueKey] = $"{_startCount} built-in or from the profile" },
            });
        }

        foreach (var node in answer["entries"]?.AsArray() ?? [])
        {
            if (node is null)
            {
                continue;
            }

            var name = (string?)node["name"] ?? "?";
            entries.Add(new PanelEntry(name, IsFolder: node["folder"]?.GetValue<bool>() ?? false)
            {
                Cells = new Dictionary<string, CellValue>
                {
                    [TypeKey] = (string?)node["type"] ?? string.Empty,
                    [ValueKey] = (string?)node["value"] ?? string.Empty,
                    [SourceKey] = (string?)node["source"] ?? string.Empty,
                },
                Tone = node["changed"]?.GetValue<bool>() == true ? RowTone.Accent : RowTone.Normal,
                Tag = node["step"]?.DeepClone(),
            });
        }

        yield return entries;
    }

    public Task<bool> EnterAsync(PanelEntry entry, CancellationToken cancellationToken)
    {
        if (entry.Tag is ContextCategory category)
        {
            _location.Category = category;
            return Task.FromResult(true);
        }

        if (entry.Name == ContextLocation.StartFolder && entry.IsFolder && _location.Variable is null)
        {
            _location.Start = true;
            return Task.FromResult(true);
        }

        if (!entry.IsFolder || _location.Category != ContextCategory.Variables)
        {
            return Task.FromResult(false);
        }

        if (_location.Variable is null)
        {
            _location.Variable = entry.Name;
        }
        else if (entry.Tag is JsonNode step)
        {
            _location.Path.Add((entry.Name, step));
        }
        else
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public Task<bool> GoUpAsync(CancellationToken cancellationToken)
    {
        if (_location.Path.Count > 0)
        {
            _location.Path.RemoveAt(_location.Path.Count - 1);
        }
        else if (_location.Variable is not null)
        {
            _location.Variable = null;
        }
        else if (_location.Start)
        {
            _location.Start = false;
        }
        else if (_location.Category is not null)
        {
            _location.Category = null;
        }
        else
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task<(string Title, string Text)?> ViewAsync(PanelEntry entry, CancellationToken cancellationToken)
    {
        if (_location.Category is not { } category || entry.Name == ContextLocation.StartFolder && entry.IsFolder)
        {
            return null;
        }

        var request = new JsonObject { ["op"] = "view", ["category"] = ContextLocation.Key(category) };
        string title;
        if (category == ContextCategory.Variables)
        {
            var (name, path) = Into(entry);
            request["name"] = name;
            request["path"] = path;
            title = ExpressionOf(name, path.Count == 0 ? null : entry.Name);
        }
        else
        {
            request["name"] = entry.Name;
            title = entry.Name;
        }

        var answer = await AskAsync(request, cancellationToken).ConfigureAwait(false);
        return (title, (string?)answer["text"] ?? string.Empty);
    }

    public async Task<OperationOutcome> DeleteAsync(IReadOnlyList<PanelEntry> entries, IOperationProgress progress, CancellationToken cancellationToken)
    {
        if (_location.Category is not { } category)
        {
            throw new PluginException("Choose a variable, a function, an alias, a module or an environment variable.");
        }

        if (_location.Variable is not null)
        {
            throw new PluginException("Only a variable itself can be removed, not what is inside its value.");
        }

        var names = entries.Where(e => !(e.Name == ContextLocation.StartFolder && e.IsFolder)).Select(e => (JsonNode?)e.Name).ToArray();
        if (names.Length == 0)
        {
            return new OperationOutcome(0, 0, 0);
        }

        var request = new JsonObject { ["op"] = "remove", ["category"] = ContextLocation.Key(category), ["names"] = new JsonArray(names) };
        var answer = await AskAsync(request, cancellationToken).ConfigureAwait(false);
        return new OperationOutcome(answer["removed"]?.GetValue<int>() ?? names.Length, 0, 0);
    }

    public ValueTask DisposeAsync()
    {
        _console.Changed -= OnConsoleChanged;
        return ValueTask.CompletedTask;
    }

    /// <summary>The script for one request: the request, then Context.ps1 (exposed for tests).</summary>
    internal static string Script(JsonObject request)
    {
        // Base64, so no quote of any kind in a name can end the string early.
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(request.ToJsonString()));
        return $"$Request = [System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{encoded}')) | ConvertFrom-Json\n" + Library.Value;
    }

    private static string Describe(ContextCategory category) => category switch
    {
        ContextCategory.Variables => "$name, its type and value; Enter goes inside",
        ContextCategory.Functions => "function: drive",
        ContextCategory.Aliases => "alias: drive",
        ContextCategory.Modules => "Get-Module",
        _ => "env: drive; changed in this session in colour",
    };

    private JsonObject ListRequest()
    {
        var request = new JsonObject
        {
            ["op"] = "list",
            ["category"] = ContextLocation.Key(_location.Category!.Value),
            ["start"] = _location.Start,
        };
        if (_location.Variable is not null)
        {
            request["name"] = _location.Variable;
            request["path"] = new JsonArray([.. _location.Path.Select(p => p.Step.DeepClone())]);
        }

        return request;
    }

    /// <summary>The variable and the steps to an entry of this listing.</summary>
    private (string Name, JsonArray Path) Into(PanelEntry entry)
    {
        if (_location.Variable is null)
        {
            return (entry.Name, []);
        }

        var path = new JsonArray([.. _location.Path.Select(p => p.Step.DeepClone())]);
        if (entry.Tag is JsonNode step)
        {
            path.Add(step.DeepClone());
        }

        return (_location.Variable, path);
    }

    private string ExpressionOf(string name, string? last) =>
        last is null ? "$" + name : _location.Expression + (last.StartsWith('[') ? last : "." + last);

    private async Task<JsonNode> AskAsync(JsonObject request, CancellationToken cancellationToken)
    {
        var text = await _console.EvaluateAsync(Script(request), cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(text) ?? throw new PluginException("The console gave no answer.");
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new PluginException("The console's answer was not understood: " + ex.Message, ex);
        }
    }

    private void OnConsoleChanged(object? sender, EventArgs e) => _host.Refresh(this);

    private static string LoadLibrary()
    {
        using var stream = typeof(ContextPanel).Assembly.GetManifestResourceStream("Context.ps1")
            ?? throw new InvalidOperationException("Context.ps1 is missing from the plugin.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
