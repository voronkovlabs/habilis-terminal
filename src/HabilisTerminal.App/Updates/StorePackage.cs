using System.Runtime.InteropServices;

namespace HabilisTerminal.App.Updates;

/// <summary>
/// Whether this copy runs from an MSIX package, the Microsoft Store build (issue #442). Such a copy is updated by the
/// Store: it never updates itself from GitHub Releases.
/// </summary>
public static class StorePackage
{
    /// <summary>Where Windows lists the Store's downloads and updates.</summary>
    public const string UpdatesUri = "ms-windows-store://downloadsandupdates";

    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    private static readonly Lazy<bool> Packaged = new(Detect);

    /// <summary>True in the MSIX package; false for the installer, portable and development builds, and off Windows.</summary>
    public static bool IsPackaged => Packaged.Value;

    /// <summary>The package's folders for <see cref="Core.Platform.PackageFolders"/> (#491); null when not packaged.</summary>
    public static Core.Platform.PackageFolders? Folders()
    {
        if (!IsPackaged)
        {
            return null;
        }

        var length = 256;
        var name = new char[length];
        if (GetCurrentPackageFamilyName(ref length, name) != 0)
        {
            return null;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new Core.Platform.PackageFolders(
            Path.Combine(local, "Packages", new string(name, 0, length - 1), "LocalCache"),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            local);
    }

    private static bool Detect()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var length = 0;
            var result = GetCurrentPackageFullName(ref length, IntPtr.Zero);
            return result != AppModelErrorNoPackage && (result == ErrorInsufficientBuffer || result == 0);
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFamilyName(ref int packageFamilyNameLength, [Out] char[] packageFamilyName);

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, IntPtr packageFullName);
}
