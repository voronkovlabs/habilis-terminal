using System.Text;

namespace Habilis.Aws.Ssm;

/// <summary>
/// A panel's place as text, for folder history and the command line: "ssm:profile/region/app/prod", and for a search
/// "ssm:profile/region/app?name=db&amp;type=SecureString" (the search runs under that folder).
/// </summary>
internal sealed record SsmLocation(string? Profile, string? Region, string Path, ParameterQuery? Query)
{
    private static readonly (string Key, Func<ParameterQuery, string?> Get)[] Keys =
    [
        ("name", q => q.NameContains),
        ("type", q => q.Type),
        ("tier", q => q.Tier),
        ("label", q => q.Label),
        ("datatype", q => q.DataType),
        ("keyid", q => q.KeyId),
    ];

    public static string Format(string profile, string region, string path, ParameterQuery? query)
    {
        var text = new StringBuilder("ssm:").Append(profile).Append('/').Append(region);
        if (path != ParameterPaths.Root)
        {
            text.Append(path);
        }

        if (query is { IsEmpty: false })
        {
            var separator = '?';
            foreach (var (key, get) in Keys)
            {
                if (get(query) is { Length: > 0 } value)
                {
                    text.Append(separator).Append(key).Append('=').Append(Uri.EscapeDataString(value));
                    separator = '&';
                }
            }
        }

        return text.ToString();
    }

    /// <summary>"ssm:", "ssm:prod", "ssm:prod/eu-west-1", "ssm:prod/eu-west-1/app/prod?name=db".</summary>
    public static SsmLocation Parse(string address)
    {
        var colon = address.IndexOf(':', StringComparison.Ordinal);
        var rest = (colon >= 0 ? address[(colon + 1)..] : address).Trim();
        ParameterQuery? query = null;
        var question = rest.IndexOf('?', StringComparison.Ordinal);
        if (question >= 0)
        {
            query = ParseQuery(rest[(question + 1)..]);
            rest = rest[..question];
        }

        var parts = rest.Trim('/').Split('/', 3, StringSplitOptions.TrimEntries);
        var profile = parts.Length > 0 && parts[0].Length > 0 ? parts[0] : null;
        var region = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
        var path = ParameterPaths.Normalize(parts.Length > 2 ? parts[2] : null);
        return new SsmLocation(profile, region, path, query is { IsEmpty: false } ? query : null);
    }

    private static ParameterQuery ParseQuery(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                values[pair[..equals]] = Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
        }

        return new ParameterQuery(
            values.GetValueOrDefault("name"),
            values.GetValueOrDefault("type"),
            values.GetValueOrDefault("tier"),
            values.GetValueOrDefault("label"),
            values.GetValueOrDefault("datatype"),
            values.GetValueOrDefault("keyid"));
    }
}
