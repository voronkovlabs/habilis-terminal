using System.Runtime.InteropServices;

namespace Habilis.Network;

/// <summary>
/// The computers in Explorer's Network folder. The old browser service behind <c>net view</c> is gone from Windows, and
/// this is where its discovery (WS-Discovery, SSDP) shows. Called through the interfaces' tables: COM interop types do
/// not work in a plugin's unloadable context.
/// </summary>
internal static unsafe class ShellNetwork
{
    private const int ParsingName = unchecked((int)0x80028000); // SIGDN_DESKTOPABSOLUTEPARSING

    public static IReadOnlyList<string> Computers()
    {
        var names = new List<string>();
        var folderId = new Guid("D20BEEC4-5CA8-4905-AE3B-BF251EA09B53"); // FOLDERID_NetworkFolder
        var itemId = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"); // IShellItem
        var enumItemsHandler = new Guid("94F60519-2850-4924-AA5A-D15E84868039"); // BHID_EnumItems
        var enumId = new Guid("70629033-E363-4A28-A567-0DB78006E6D7"); // IEnumShellItems
        if (SHGetKnownFolderItem(&folderId, 0, 0, &itemId, out var folder) != 0)
        {
            return names;
        }

        try
        {
            void* items;
            // IShellItem: BindToHandler is the 4th method, GetDisplayName the 6th.
            if (((delegate* unmanaged<void*, void*, Guid*, Guid*, void**, int>)(*(void***)folder)[3])(folder, null, &enumItemsHandler, &enumId, &items) != 0)
            {
                return names;
            }

            try
            {
                while (true)
                {
                    void* item;
                    uint fetched;
                    if (((delegate* unmanaged<void*, uint, void**, uint*, int>)(*(void***)items)[3])(items, 1, &item, &fetched) != 0 || fetched == 0)
                    {
                        return names;
                    }

                    try
                    {
                        char* text;
                        if (((delegate* unmanaged<void*, int, char**, int>)(*(void***)item)[5])(item, ParsingName, &text) == 0)
                        {
                            // Computers are "\\NAME"; routers, players and printers have other names.
                            if (NameOf(new string(text)) is { } name)
                            {
                                names.Add(name);
                            }

                            Marshal.FreeCoTaskMem((nint)text);
                        }
                    }
                    finally
                    {
                        Release(item);
                    }
                }
            }
            finally
            {
                Release(items);
            }
        }
        finally
        {
            Release(folder);
        }
    }

    internal static string? NameOf(string parsingName) =>
        parsingName.StartsWith(@"\\", StringComparison.Ordinal) && NetworkAddress.IsServerName(parsingName[2..]) ? parsingName[2..] : null;

    private static void Release(void* unknown) => ((delegate* unmanaged<void*, uint>)(*(void***)unknown)[2])(unknown);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderItem(Guid* folder, int flags, nint token, Guid* interfaceId, out void* item);
}
