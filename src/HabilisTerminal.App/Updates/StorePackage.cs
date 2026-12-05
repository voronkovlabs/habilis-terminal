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

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, IntPtr packageFullName);
}
