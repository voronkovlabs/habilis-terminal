using System.Text.Json.Nodes;

namespace Habilis.PowerShell;

/// <summary>The folders at the top of the panel.</summary>
internal enum ContextCategory
{
    Variables,
    Functions,
    Aliases,
    Modules,
    Environment,
}

/// <summary>
/// Where the panel is: the top (no category), a category, its folder of what the session had at the start, and inside
/// a variable the way into its value.
/// </summary>
internal sealed class ContextLocation
{
    /// <summary>The folder of what the session had when it started (built-in and from the profile).</summary>
    public const string StartFolder = "(at start)";

    public ContextCategory? Category { get; set; }

    public bool Start { get; set; }

    /// <summary>The variable whose value is shown, or null at the category's top.</summary>
    public string? Variable { get; set; }

    /// <summary>Steps into the variable's value, each with the name its row had.</summary>
    public List<(string Name, JsonNode Step)> Path { get; } = [];

    public static string Folder(ContextCategory category) => category switch
    {
        ContextCategory.Variables => "Variables",
        ContextCategory.Functions => "Functions",
        ContextCategory.Aliases => "Aliases",
        ContextCategory.Modules => "Modules",
        _ => "Environment",
    };

    public static string Key(ContextCategory category) => category.ToString().ToLowerInvariant();

    /// <summary>"psctx:variables/(at start)" gives Variables; "psctx:" or an unknown name gives the top.</summary>
    public static ContextCategory? CategoryOf(string address)
    {
        var rest = address.Trim();
        var colon = rest.IndexOf(':', StringComparison.Ordinal);
        rest = colon >= 0 ? rest[(colon + 1)..] : rest;
        var name = rest.TrimStart('/').Split('/')[0];
        return Enum.TryParse<ContextCategory>(name, ignoreCase: true, out var category) && Enum.IsDefined(category) ? category : null;
    }

    /// <summary>
    /// The address of this place, one segment per row name: "psctx:variables/(at start)/order/Lines/[2]". The category
    /// opens again; the rest is for reading. Going up, the host puts the cursor on the last segment's row (issue #430),
    /// so a name that holds a separator is percent-escaped, which the host undoes.
    /// </summary>
    public string Address
    {
        get
        {
            if (Category is not { } category)
            {
                return PowerShellContextPlugin.Prefix + ":";
            }

            var address = new System.Text.StringBuilder($"{PowerShellContextPlugin.Prefix}:{Key(category)}");
            if (Start)
            {
                address.Append('/').Append(StartFolder);
            }

            if (Variable is not null)
            {
                address.Append('/').Append(Segment(Variable));
                foreach (var (name, _) in Path)
                {
                    address.Append('/').Append(Segment(name));
                }
            }

            return address.ToString();
        }
    }

    private static string Segment(string name) =>
        name.AsSpan().IndexOfAny("/\\:%") >= 0 ? Uri.EscapeDataString(name) : name;

    /// <summary>"$obj.Items[2]", as it would be typed.</summary>
    public string Expression => Variable is null ? string.Empty : "$" + Variable + string.Concat(Path.Select(p => p.Name.StartsWith('[') ? p.Name : "." + p.Name));
}
