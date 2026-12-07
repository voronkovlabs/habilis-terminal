using System.Globalization;
using System.Text.RegularExpressions;

namespace Habilis.Aws.Ssm;

/// <summary>A row of a folder: a parameter at this level, or a folder named after the next segment of deeper names.</summary>
/// <param name="Count">For a folder: the parameters under it at any depth.</param>
internal sealed record ParameterNode(string Name, bool IsFolder, ParameterInfo? Parameter, int Count);

/// <summary>
/// Parameter names as folders (issue #448): "/app/prod/db" is the parameter "db" in the folder /app/prod. A name with no
/// slash ("plain") sits at the top, as does "/plain". Folders exist only as the paths of the names under them.
/// </summary>
internal static partial class ParameterPaths
{
    public const string Root = "/";

    /// <summary>"/a/b/" and "a/b" → "/a/b"; "", "/" → "/".</summary>
    public static string Normalize(string? path)
    {
        var trimmed = (path ?? string.Empty).Trim().Trim('/');
        return trimmed.Length == 0 ? Root : "/" + trimmed;
    }

    /// <summary>The folder a parameter sits in: "/a/b/c" → "/a/b"; "/c" and "c" → "/".</summary>
    public static string FolderOf(string name)
    {
        var slash = name.LastIndexOf('/');
        return slash <= 0 ? Root : name[..slash];
    }

    /// <summary>The last segment: "/a/b/c" → "c".</summary>
    public static string LeafOf(string name) => name[(name.LastIndexOf('/') + 1)..];

    /// <summary>The parent of a folder; the root's parent is null.</summary>
    public static string? ParentOf(string path) => path == Root ? null : FolderOf(path);

    /// <summary>A name in a folder: ("/a", "b") → "/a/b"; ("/", "b") → "/b".</summary>
    public static string Join(string path, string leaf) => path == Root ? "/" + leaf.Trim('/') : path + "/" + leaf.Trim('/');

    /// <summary>
    /// A typed path from folder <paramref name="from"/> (issue #452): "/a/b" from the top, "b" and "../c" from here, as
    /// "cd" does. Null for text that cannot be a parameter's path, such as "C:\x" or a name with a space.
    /// </summary>
    public static string? Resolve(string from, string text)
    {
        var typed = text.Trim().Replace('\\', '/');
        var parts = typed.StartsWith('/') ? [] : from.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var segment in typed.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (segment != ".")
            {
                if (!NamePattern().IsMatch(segment))
                {
                    return null;
                }

                parts.Add(segment);
            }
        }

        return Normalize(string.Join('/', parts));
    }

    /// <summary>The segment of <paramref name="name"/> right under folder <paramref name="path"/>: ("/a/b/c", "/a") → "b".</summary>
    public static string NextSegment(string name, string path)
    {
        var rest = (path == Root ? name : name[Math.Min(name.Length, path.Length)..]).TrimStart('/');
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? rest : rest[..slash];
    }

    /// <summary>
    /// The name most like <paramref name="wanted"/>, for the cursor after a typing mistake (#453): fewest edits, case
    /// ignored; on a tie the one sharing the longer start. Null when there are no names.
    /// </summary>
    public static string? Closest(string wanted, IEnumerable<string> names) =>
        names
            .Select(n => (Name: n, Edits: Distance(wanted.ToUpperInvariant(), n.ToUpperInvariant()), Start: CommonStart(wanted, n)))
            .OrderBy(c => c.Edits).ThenByDescending(c => c.Start).ThenBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => c.Name)
            .FirstOrDefault();

    private static int CommonStart(string a, string b)
    {
        var i = 0;
        while (i < a.Length && i < b.Length && char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[i]))
        {
            i++;
        }

        return i;
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    /// <summary>Whether <paramref name="name"/> is under <paramref name="path"/> at any depth.</summary>
    public static bool IsUnder(string name, string path) =>
        path == Root || name.StartsWith(path + "/", StringComparison.Ordinal);

    /// <summary>Whether folder <paramref name="path"/> is <paramref name="ancestor"/> or inside it.</summary>
    public static bool IsUnderOrSelf(string path, string ancestor) => path == ancestor || IsUnder(path, ancestor);

    /// <summary>The rows of <paramref name="path"/>:its parameters and the folders of deeper names, each folder once.</summary>
    public static List<ParameterNode> Children(IEnumerable<ParameterInfo> parameters, string path)
    {
        var nodes = new List<ParameterNode>();
        var folders = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            var rest = RestUnder(parameter.Name, path);
            if (rest is null)
            {
                continue;
            }

            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash < 0)
            {
                nodes.Add(new ParameterNode(rest, false, parameter, 0));
            }
            else
            {
                var folder = rest[..slash];
                folders[folder] = folders.GetValueOrDefault(folder) + 1;
            }
        }

        nodes.AddRange(folders.Select(f => new ParameterNode(f.Key, true, null, f.Value)));
        return nodes;
    }

    /// <summary>What follows <paramref name="path"/> in a name under it; null for a name elsewhere.</summary>
    private static string? RestUnder(string name, string path)
    {
        if (path == Root)
        {
            return name.StartsWith('/') ? name[1..] : name;
        }

        return name.StartsWith(path + "/", StringComparison.Ordinal) ? name[(path.Length + 1)..] : null;
    }

    /// <summary>Why a name cannot be a parameter's, or null. AWS checks again; this catches typing mistakes early.</summary>
    public static string? Invalid(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Type the parameter's name.";
        }

        if (name.Length > 2048)
        {
            return "A parameter name can be at most 2048 characters long.";
        }

        if (!NamePattern().IsMatch(name))
        {
            return "A parameter name may contain only letters, digits and . - _ /";
        }

        if (name.Contains('/', StringComparison.Ordinal) && !name.StartsWith('/'))
        {
            return "A name with folders must start with /, e.g. /app/prod/db-url.";
        }

        if (name.EndsWith('/') || name.Contains("//", StringComparison.Ordinal))
        {
            return "A parameter name cannot end with / or have an empty folder (//).";
        }

        if (name.Count(c => c == '/') > 15)
        {
            return "A parameter name can have at most 15 levels.";
        }

        var first = name.TrimStart('/');
        if (first.StartsWith("aws", StringComparison.OrdinalIgnoreCase) || first.StartsWith("ssm", StringComparison.OrdinalIgnoreCase))
        {
            return "A parameter name cannot start with aws or ssm (these are reserved by AWS).";
        }

        return null;
    }

    /// <summary>A file name as a parameter's leaf: characters a name cannot have become "_".</summary>
    public static string LeafFromFileName(string fileName) =>
        InvalidCharacters().Replace(fileName, "_");

    /// <summary>A parameter's ARN: arn:aws:ssm:REGION:ACCOUNT:parameter/a/b → (region, "/a/b"); a plain name keeps no slash.</summary>
    public static (string Region, string Name)? ParseArn(string address)
    {
        var match = ArnPattern().Match(address.Trim());
        if (!match.Success)
        {
            return null;
        }

        var rest = match.Groups["name"].Value;
        return (match.Groups["region"].Value, rest.Contains('/', StringComparison.Ordinal) ? "/" + rest : rest);
    }

    public static string Count(int count) => count.ToString("N0", CultureInfo.CurrentCulture);

    [GeneratedRegex(@"^[A-Za-z0-9_.\-/]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"[^A-Za-z0-9_.\-]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidCharacters();

    [GeneratedRegex(@"^arn:aws[a-z-]*:ssm:(?<region>[a-z0-9-]+):\d{12}:parameter/(?<name>[A-Za-z0-9_.\-/]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ArnPattern();
}
