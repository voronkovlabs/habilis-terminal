namespace HabilisTerminal.Plugins;

/// <summary>
/// One open plugin panel: a location with a listing. The host owns sorting, selection, quick search and drawing;
/// the provider lists entries and navigates. Optional operations come from <see cref="IGetFiles"/>,
/// <see cref="IPutFiles"/>, <see cref="IDeleteEntries"/>, <see cref="IMakeFolder"/>, <see cref="IViewEntry"/> and
/// <see cref="IPanelCommands"/>. The host disposes the provider when the panel leaves it.
/// </summary>
public interface IPanelProvider : IAsyncDisposable
{
    /// <summary>The panel title, e.g. "SQS · prod · eu-west-1".</summary>
    string Title { get; }

    /// <summary>
    /// The current location as an address the plugin's <see cref="Plugin.OpenAddressAsync"/> accepts, e.g.
    /// "s3://bucket/folder/". Shown as the panel path and kept in folder history.
    /// </summary>
    string Location { get; }

    /// <summary>
    /// Layouts the user switches with Ctrl+1, Ctrl+2...; the first is the default. At least one. Asked after each
    /// listing, so a provider with levels may give each level its own columns; the user's choice is kept by number.
    /// </summary>
    IReadOnlyList<PanelLayout> Layouts { get; }

    /// <summary>Extra sort keys (Ctrl+F12 lists them with name, size and date). Usually custom columns.</summary>
    IReadOnlyList<PanelSortKey> SortKeys { get; }

    /// <summary>The custom column used when this panel first opens; null keeps the host's name sort.</summary>
    string? DefaultSortKey => null;

    /// <summary>Whether <see cref="DefaultSortKey"/> starts in descending order.</summary>
    bool DefaultSortDescending => false;

    /// <summary>Whether the panel opens without a highlighted row. The first cursor move or row click reveals it.</summary>
    bool StartsWithoutCursor => false;

    /// <summary>Whether revealing the cursor keeps the current row order stable until Escape hides it again.</summary>
    bool FreezeOrderWhileCursorVisible => false;

    /// <summary>
    /// The name the cursor goes to on the first listing (SDK 1.9), e.g. the object or queue an address named. Null: the
    /// first row. A provider that moves while listing (a typed path turned out to be a parameter, or does not exist) sets
    /// it during <see cref="ListAsync"/>: when <see cref="Location"/> changed, the host reads both again afterwards.
    /// </summary>
    string? InitialCursor => null;

    /// <summary>
    /// An entry's own address (SDK 1.9), copied by Ctrl+Shift+C instead of the location and the name, e.g. a queue's
    /// URL. Null: the location and the name.
    /// </summary>
    string? EntryAddress(PanelEntry entry) => null;

    /// <summary>
    /// "cd <paramref name="text"/>" in the console while this panel is active (SDK 1.12), when the text is no local place
    /// and no plugin's address: the address it leads to from here, which the plugin's
    /// <see cref="Plugin.OpenAddressAsync"/> accepts. Null: the host resolves it against <see cref="Location"/> when that
    /// looks like "scheme://a/b/", else reports it as not found. Answer from the text alone, without network calls.
    /// </summary>
    string? ResolveAddress(string text) => null;

    /// <summary>
    /// Lists the current location in batches: the host shows the first batch at once. Throw
    /// <see cref="PluginException"/> for errors; the host keeps the previous listing and shows the message.
    /// </summary>
    IAsyncEnumerable<IReadOnlyList<PanelEntry>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Enter on an entry. True: the location changed and the host lists it; false: nothing to enter.</summary>
    Task<bool> EnterAsync(PanelEntry entry, CancellationToken cancellationToken);

    /// <summary>Goes up one level. False at the top: the host leaves the plugin panel.</summary>
    Task<bool> GoUpAsync(CancellationToken cancellationToken);

    /// <summary>Lines for the info panel (Ctrl+L) and the panel's status line, e.g. profile, region, counts.</summary>
    IReadOnlyList<InfoLine> Info { get; }

    /// <summary>
    /// Whether the listing starts with ".." (SDK 1.2). Flat lists (queues, jobs) can do without it; the panel is still
    /// left with Ctrl+PgUp, the drive menu or folder history. Asked after each listing, so it may differ per location.
    /// </summary>
    bool ShowsParent => true;

    /// <summary>
    /// How many columns the names flow in (SDK 1.3). Above 1 a location shows names only, like a file panel's brief
    /// view, for lists where the layout's columns say nothing (buckets). Asked after each listing.
    /// </summary>
    int NameColumns => 1;
}

/// <summary>
/// For a panel some entries of which are real folders, such as the shares of a computer (SDK 1.14). Enter on one leaves
/// the plugin: the panel shows the folder as any other, with everything the host can do there.
/// </summary>
public interface IFolderEntries
{
    /// <summary>
    /// The full path of the folder an entry stands for, or null: <see cref="IPanelProvider.EnterAsync"/> is asked then.
    /// Make the folder reachable first (sign in, say); throw <see cref="PluginException"/> when it is not.
    /// </summary>
    Task<string?> FolderOfAsync(PanelEntry entry, CancellationToken cancellationToken);
}

/// <summary>
/// Optional Alternative Full view for a panel. The host selects it with Ctrl+0, independently of the numbered
/// <see cref="IPanelProvider.Layouts"/>.
/// </summary>
public interface IAlternativePanelLayout
{
    PanelLayout AlternativeLayout { get; }
}

/// <summary>An entry of a plugin panel.</summary>
public sealed record PanelEntry(string Name, bool IsFolder = false, long? Size = null, DateTime? Modified = null)
{
    /// <summary>
    /// Values of custom columns, by column key. A folder may also provide <see cref="PanelColumn.SizeKey"/> to show
    /// an aggregate size in the built-in Size column instead of the usual "Folder" text.
    /// </summary>
    public IReadOnlyDictionary<string, CellValue>? Cells { get; init; }

    /// <summary>Sorted before everything else, lowest first, whatever the sort key (e.g. running jobs = 0).</summary>
    public int Group { get; init; }

    /// <summary>The row colour, mapped to the host theme.</summary>
    public RowTone Tone { get; init; }

    /// <summary>
    /// An icon the host draws instead of the file or folder icon, one of <see cref="PanelIcons"/> (SDK 1.1). An
    /// unknown name falls back to the usual icon.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>
    /// An absolute local file path whose Windows shell icon the host draws. When the path or icon is unavailable,
    /// <see cref="Icon"/> and then the usual file icon are used as fallbacks.
    /// </summary>
    public string? IconPath { get; init; }

    /// <summary>The plugin's own data for this entry; the host never looks at it.</summary>
    public object? Tag { get; init; }
}

/// <summary>
/// A cell's text and the value it sorts by (a number, a <see cref="DateTime"/>, a <see cref="TimeSpan"/> or text). A null
/// <see cref="SortValue"/> marks the value as missing (e.g. text "?"): such cells sort last in either direction. A plain
/// string converts to a cell that sorts by its text.
/// </summary>
public readonly record struct CellValue(string Text, IComparable? SortValue = null)
{
    public static implicit operator CellValue(string text) => new(text, text);
}

public enum RowTone
{
    Normal,
    Accent,
    Good,
    Warning,
    Bad,
    Dim,
}

/// <summary>A layout: the columns after the name, in order.</summary>
public sealed record PanelLayout(string Title, IReadOnlyList<PanelColumn> Columns);

/// <summary>
/// A column. <see cref="Key"/> is "size" or "modified" for the built-in ones, else the key into
/// <see cref="PanelEntry.Cells"/>. <see cref="Width"/> is in pixels at the default font size.
/// </summary>
public sealed record PanelColumn(string Key, string Title, double Width = 96, bool AlignRight = false)
{
    public const string SizeKey = "size";
    public const string ModifiedKey = "modified";

    public static PanelColumn Size { get; } = new(SizeKey, "Size", 96, AlignRight: true);

    public static PanelColumn Modified { get; } = new(ModifiedKey, "Modified", 128, AlignRight: true);
}

/// <summary>A sort key over a custom column's <see cref="CellValue.SortValue"/>.</summary>
public sealed record PanelSortKey(string Key, string Title);

/// <summary>A label and value of the info panel.</summary>
public sealed record InfoLine(string Label, string Value);

/// <summary>Names of the icons the host draws for <see cref="PanelEntry.Icon"/> (SDK 1.1).</summary>
public static class PanelIcons
{
    /// <summary>A storage bucket (S3 and the like).</summary>
    public const string Bucket = "bucket";

    /// <summary>A graphics processor.</summary>
    public const string Gpu = "gpu";

    /// <summary>A running program.</summary>
    public const string Process = "process";

    /// <summary>A person's account (SDK 1.8).</summary>
    public const string User = "user";

    /// <summary>An organization or team (SDK 1.8).</summary>
    public const string Organization = "organization";

    /// <summary>A source code repository (SDK 1.8).</summary>
    public const string Repository = "repository";

    /// <summary>A repository only some can see (SDK 1.8).</summary>
    public const string PrivateRepository = "repository-private";

    /// <summary>A repository kept read-only, no longer worked on (SDK 1.8).</summary>
    public const string ArchivedRepository = "repository-archived";

    /// <summary>A branch of a repository (SDK 1.8).</summary>
    public const string Branch = "branch";

    /// <summary>The main branch of a repository (SDK 1.8).</summary>
    public const string DefaultBranch = "branch-default";

    /// <summary>A computer on the network (SDK 1.14).</summary>
    public const string Computer = "computer";

    /// <summary>A shared folder (SDK 1.14).</summary>
    public const string SharedFolder = "folder-shared";
}
