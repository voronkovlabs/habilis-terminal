using System.Text.RegularExpressions;

namespace HabilisTerminal.Core.Reporting;

/// <summary>
/// Hides who the user is before a report leaves the machine: the profile folder becomes <c>%USERPROFILE%</c>, the bare
/// user name <c>%USERNAME%</c> and the computer name <c>%COMPUTERNAME%</c>.
/// </summary>
public sealed partial class ReportMasking(string? userProfile, string? userName, string? machineName)
{
    /// <summary>The plugins this repository ships; any other plugin's id is the user's own business (issue #248).</summary>
    public static IReadOnlySet<string> PublicPluginIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "habi.archives", "aws.s3", "aws.sagemaker", "aws.sqs", "aws.ssm", "github", "gpu.monitor", "net.ftp", "powershell.context", "samples.demo", "samples.fileformat", "task.manager", "windows.network",
    };

    /// <summary>What a report says for a plugin: its id when it is one of ours, else "third-party plugin".</summary>
    public static string Plugin(string? id) => id is not null && PublicPluginIds.Contains(id) ? id : "third-party plugin";

    /// <summary>
    /// Crash and performance reports go to a public tracker (issue #248): a full path names the user's folders, projects
    /// and tickets. Each path keeps only its last part, "&lt;path&gt;\name", enough to tell a file from a folder.
    /// </summary>
    public static string HidePaths(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        // Cloud names say whose account and buckets they are (issue #375): an ARN goes whole, an S3 address keeps its
        // last part as a path does.
        text = ArnPattern().Replace(text, "<arn>");
        text = S3Pattern().Replace(text, match =>
        {
            var parts = match.Groups["rest"].Value.TrimEnd('/').Split('/');
            return parts.Length > 1 ? "s3://<path>/" + parts[^1] : "s3://<bucket>" + (match.Value.EndsWith('/') ? "/" : string.Empty);
        });

        // A server's address says whose it is, and may have a password in it (issue #499).
        text = ServerPattern().Replace(text, "${scheme}://<server>");

        text = PathPattern().Replace(text, match =>
        {
            var parts = match.Value.TrimEnd('\\').Split('\\');
            return parts.Length > 1 ? "<path>\\" + parts[^1] : "<path>";
        });

        text = ComputerPattern().Replace(text, @"\\<computer>");

        // A Mac or Linux path (#260): "/Users/me/work/notes.txt" becomes "<path>/notes.txt".
        return UnixPathPattern().Replace(text, match =>
        {
            var line = match.Groups["line"].Value;
            var path = match.Value[..^line.Length];
            return "<path>/" + path[(path.LastIndexOf('/') + 1)..] + line;
        });
    }

    /// <summary>
    /// For the messages panels show, after <see cref="HidePaths"/>: they name queues, buckets, parameters, files and
    /// accounts outside any path. What is left of a path goes, and so does all that is quoted, follows a phrase that
    /// introduces a name, or looks like an identifier. It hides too much rather than too little: the report is public.
    /// </summary>
    public static string HideNames(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        text = PathTailPattern().Replace(text, "<path>");
        text = QuotedPattern().Replace(text, match => match.Groups["name"].Value == "<path>" ? match.Value : $"{match.Value[0]}<name>{match.Value[^1]}");
        text = ProviderPattern().Replace(text, match => PublicPanelNames.Contains(match.Value) ? match.Value : "<name>");
        text = IntroducedPattern().Replace(text, "<name>");
        return TokenPattern().Replace(text, match =>
        {
            var token = match.Value.TrimEnd('.');
            return IsIdentifier(token) ? "<name>" + match.Value[token.Length..] : match.Value;
        });
    }

    /// <summary>The names the panels of our own plugins go by in messages.</summary>
    private static readonly HashSet<string> PublicPanelNames = new(StringComparer.Ordinal)
    {
        "Archives", "FTP and SFTP", "GitHub", "GPU Monitor", "Network", "Parameter Store", "S3 Browser", "SageMaker Training Jobs", "SQS Queues", "Task Manager",
    };

    private static readonly System.Buffers.SearchValues<char> IdentifierMarks = System.Buffers.SearchValues.Create(@"-_/\.@");

    private static bool IsIdentifier(string token) =>
        !KeepPattern().IsMatch(token) &&
        (token.AsSpan().IndexOfAny(IdentifierMarks) >= 0 || (token.Any(char.IsDigit) && token.Any(char.IsLetter)));

    // A Windows name may have spaces, so it runs to a character that ends it; the others run to a space.
    [GeneratedRegex(@"(?:s3://)?<(?:path|bucket)>(?:\\[^'""“”<>|*?:`(\r\n]+|/[^\s'""“”<>|]*)", RegexOptions.CultureInvariant)]
    private static partial Regex PathTailPattern();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:'(?<name>[^']+)'|""(?<name>[^""]+)""|“(?<name>[^”]+)”|‘(?<name>[^’]+)’)(?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex QuotedPattern();

    [GeneratedRegex(@"(?<=\b(?:supported by|Moving from|Moving to|Copying from|Copying to) )[^<].*?(?=\.?$| is not\b)", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderPattern();

    [GeneratedRegex(@"(?<=\b(?:Sent to|settings of|bucket|queue|GitHub as|Signed in as|Saved|Created|Deleted|Renamed|Downloading|Uploading|Deleting|Creating|Saving) )(?!<)[^\s,:;()]+", RegexOptions.CultureInvariant)]
    private static partial Regex IntroducedPattern();

    [GeneratedRegex(@"[^\s'""“”‘’()<>,;:|%]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    // Plain numbers, key names such as Alt+F7, and S3.
    [GeneratedRegex(@"^(?:\d+|F\d{1,2}|S3|(?:(?:Ctrl|Alt|Shift|Win)\+)+\S{1,9})$", RegexOptions.CultureInvariant)]
    private static partial Regex KeepPattern();

    [GeneratedRegex(@"\barn:aws[a-z-]*:[^\s'""<>|`,;)]+", RegexOptions.CultureInvariant)]
    private static partial Regex ArnPattern();

    [GeneratedRegex(@"\bs3://(?<rest>[^\s'""<>|`,;)]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex S3Pattern();

    [GeneratedRegex(@"\b(?<scheme>sftp|ftpes|ftps|ftp)://[^\s'""“”<>|`]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ServerPattern();

    // A drive, a UNC share or an environment variable such as %USERPROFILE%, then one or more parts. A part ends at a
    // backslash, a quote, a line end or a character no file name has.
    [GeneratedRegex(@"(?:(?<![\p{L}\p{N}])[A-Za-z]:|\\\\[^\\\s'""<>|*?]+|%[A-Za-z_][A-Za-z0-9_]*%)(?:\\[^\\\r\n'""<>|*?:`]+)+(?::line \d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();

    // A computer alone, as in "\\nas does not answer" (#496); with a share it is a path.
    [GeneratedRegex(@"(?:(?<![\p{L}\p{N}:\\>])|(?<=net:))\\\\[\p{L}\p{N}][\p{L}\p{N}._-]*", RegexOptions.CultureInvariant)]
    private static partial Regex ComputerPattern();

    // At least two parts after a slash, "~" or a %VARIABLE%, not inside a word, a URL ("https://a/b") or a date (1/2/3).
    [GeneratedRegex(@"(?<![\p{L}\p{N}_/:.~%\\-])(?:~|%[A-Za-z_][A-Za-z0-9_]*%)?(?:/[^/\s'""<>|*?:`]+){2,}(?<line>:line \d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex UnixPathPattern();

    public static ReportMasking Current { get; } = new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.UserName, Environment.MachineName);

    public string Mask(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        if (!string.IsNullOrEmpty(userProfile))
        {
            var profile = userProfile.TrimEnd('\\', '/');
            // As written in paths, in forward-slash paths and in JSON / C# escaped strings.
            foreach (var variant in new[] { profile, profile.Replace('\\', '/'), profile.Replace("\\", "\\\\", StringComparison.Ordinal) })
            {
                text = text.Replace(variant, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
            }
        }

        text = ReplaceWord(text, userName, "%USERNAME%");
        return ReplaceWord(text, machineName, "%COMPUTERNAME%");
    }

    /// <summary>Whole words only, so a short name does not eat parts of other words.</summary>
    private static string ReplaceWord(string text, string? word, string replacement) =>
        string.IsNullOrWhiteSpace(word) ? text
            : Regex.Replace(text, $@"(?<![\p{{L}}\p{{N}}_]){Regex.Escape(word)}(?![\p{{L}}\p{{N}}_])", replacement.Replace("$", "$$", StringComparison.Ordinal), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
