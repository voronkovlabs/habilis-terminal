namespace Habilis.Network;

/// <summary>A place in the network panel: the list of computers, a computer, or a computer with a share to put the cursor on.</summary>
internal sealed record NetworkAddress(string? Server, string? Share = null)
{
    public const string Prefix = "net:";

    public string Text => Server is null ? Prefix : $@"{Prefix}\\{Server}";

    /// <summary><c>net:</c>, <c>net:nas</c>, <c>net:\\nas\media</c>, <c>\\nas</c>; null for a name no computer can have.</summary>
    public static NetworkAddress? Parse(string text)
    {
        var rest = text.Trim();
        if (rest.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            rest = rest[Prefix.Length..];
        }

        var parts = rest.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 0 ? new NetworkAddress(Server: null)
            : IsServerName(parts[0]) ? new NetworkAddress(parts[0], parts.Length > 1 ? parts[1] : null)
            : null;
    }

    public static bool IsServerName(string name) =>
        name.Length is > 0 and <= 255 && name[0] is not ('.' or '?') && !name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "\"<>|*?/\\,;=+".Contains(c));
}
