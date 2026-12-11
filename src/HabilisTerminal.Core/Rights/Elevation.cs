using System.ComponentModel;
using HabilisTerminal.Core.FileSystem;

namespace HabilisTerminal.Core.Rights;

/// <summary>Administrator rights were not given (the UAC prompt was declined) or the helper did not start.</summary>
public sealed class ElevationRefusedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Administrator rights on demand, as Far does (#465). When Windows refuses an action, the app asks, and on Continue
/// the action runs again inside <see cref="Enter"/>: the calls of <see cref="Elevated"/> then go to one helper with
/// administrator rights. Windows asks its UAC question when the helper starts; the helper then stays until the app ends.
/// </summary>
public static class Elevation
{
    /// <summary>The argument that starts the helper: <c>habi.exe --elevation &lt;pipe&gt; &lt;app process id&gt;</c>.</summary>
    public const string HelperArgument = "--elevation";

    private const int ErrorAccessDenied = 5;
    private const int ErrorPrivilegeNotHeld = 1314;

    private static readonly Lock Gate = new();
    private static ElevationClient? _client;

    [ThreadStatic]
    private static int t_depth;

    private static readonly AsyncLocal<Func<ElevatedRequest, Func<long, long, bool>?, ElevatedReply>?> TestHelper = new();

    /// <summary>
    /// Tests: what the helper would do, for this test's flow only. Rights then count as available and given.
    /// </summary>
    internal static Func<ElevatedRequest, Func<long, long, bool>?, ElevatedReply>? TestChannel
    {
        get => TestHelper.Value;
        set => TestHelper.Value = value;
    }

    /// <summary>Offer administrator rights for changes (setting "Elevation: Changes").</summary>
    public static bool ChangesEnabled { get; set; } = true;

    /// <summary>Offer administrator rights for reading a folder (setting "Elevation: Reading").</summary>
    public static bool ReadingEnabled { get; set; } = true;

    /// <summary>The program that runs as the helper; set by the app on Windows. Null: rights are never offered.</summary>
    public static string? HelperPath { get; set; }

    /// <summary>Whether rights can be offered at all: Windows, a helper to start, and this process not already elevated.</summary>
    public static bool Available => TestChannel is not null || (OperatingSystem.IsWindows() && HelperPath is not null && !Environment.IsPrivilegedProcess);

    public static bool CanOfferChanges => Available && ChangesEnabled && !InScope;

    public static bool CanOfferReading => Available && ReadingEnabled && !InScope;

    /// <summary>Whether this thread's calls go to the helper now.</summary>
    public static bool InScope => t_depth > 0;

    /// <summary>Whether the helper runs now (a later action needs no UAC prompt).</summary>
    public static bool Running
    {
        get
        {
            lock (Gate)
            {
                return TestChannel is not null || _client?.IsAlive == true;
            }
        }
    }

    /// <summary>The calls of <see cref="Elevated"/> on this thread go to the helper until the scope is disposed.</summary>
    public static Scope Enter()
    {
        t_depth++;
        return default;
    }

    public readonly struct Scope : IDisposable
    {
        public void Dispose() => t_depth--;
    }

    /// <summary>
    /// Whether <paramref name="ex"/>, or an exception it wraps, is a refusal that administrator rights may overcome:
    /// access denied, or a privilege not held (symbolic links).
    /// </summary>
    public static bool IsDenied(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is UnauthorizedAccessException or DirectoryReadException { Error: DirectoryReadError.AccessDenied })
            {
                return true;
            }

            var code = e is Win32Exception win32 ? win32.NativeErrorCode : e.HResult & 0xFFFF;
            if (e is IOException or Win32Exception && code is ErrorAccessDenied or ErrorPrivilegeNotHeld)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Starts the helper unless it runs: Windows shows its UAC prompt. Blocks until answered.</summary>
    /// <exception cref="ElevationRefusedException">Rights were not given or the helper did not start.</exception>
    public static void EnsureStarted()
    {
        if (TestChannel is not null)
        {
            return;
        }

        if (!Available || !OperatingSystem.IsWindows())
        {
            throw new ElevationRefusedException("Administrator rights cannot be asked for here.");
        }

        lock (Gate)
        {
            if (_client?.IsAlive == true)
            {
                return;
            }

            _client?.Dispose();
            _client = null;
            _client = ElevationClient.Start(HelperPath!);
        }
    }

    /// <summary>Ends the helper (the app is closing).</summary>
    public static void Stop()
    {
        lock (Gate)
        {
            _client?.Dispose();
            _client = null;
        }
    }

    /// <summary>Runs the helper's side; returns the exit code.</summary>
    public static int RunHelper(IReadOnlyList<string> args) => OperatingSystem.IsWindows() ? ElevationServer.Run(args) : 2;

    /// <summary>Runs one call: here, or in the helper inside a scope.</summary>
    internal static ElevatedReply Call(ElevatedRequest request, Func<long, long, bool>? progress = null)
    {
        if (!InScope)
        {
            return ElevationProtocol.Execute(request, progress);
        }

        if (TestChannel is { } test)
        {
            return test(request, progress);
        }

        EnsureStarted();
        ElevationClient client;
        lock (Gate)
        {
            client = _client ?? throw new ElevationRefusedException("The administrator helper has stopped.");
        }

        return client.Call(request, progress);
    }
}

/// <summary>
/// The file-system calls of the operations (#465). Outside <see cref="Elevation.Enter"/> they run here, as plain calls;
/// inside it the administrator helper makes them.
/// </summary>
public static class Elevated
{
    public static void DeleteFile(string path) => Call(ElevatedOp.DeleteFile, [path]);

    public static void DeleteDirectory(string path) => Call(ElevatedOp.DeleteDirectory, [path]);

    public static void CreateDirectory(string path) => Call(ElevatedOp.CreateDirectory, [path]);

    public static void Move(string source, string target) => Call(ElevatedOp.Move, [source, target]);

    public static void SetAttributes(string path, FileAttributes attributes) => Call(ElevatedOp.SetAttributes, [path], (long)attributes);

    /// <summary>Sets the times given; null leaves one as it is.</summary>
    public static void SetTimes(string path, bool isDirectory, DateTime? creationUtc, DateTime? lastWriteUtc, DateTime? lastAccessUtc) =>
        Call(ElevatedOp.SetTimes, [path], isDirectory ? 1 : 0, Ticks(creationUtc), Ticks(lastWriteUtc), Ticks(lastAccessUtc));

    /// <summary>As <c>NativeFile.CopyFile</c>: progress gets bytes copied and total; false cancels.</summary>
    public static void CopyFile(string source, string target, bool copyLinkItself, bool failIfExists, Func<long, long, bool> progress, long length = -1) =>
        Elevation.Call(new ElevatedRequest(ElevatedOp.CopyFile, [source, target], [copyLinkItself ? 1 : 0, failIfExists ? 1 : 0, length]), progress);

    public static void CreateJunction(string junction, string target) => Call(ElevatedOp.CreateJunction, [junction, target]);

    public static void CreateHardLink(string link, string existing) => Call(ElevatedOp.CreateHardLink, [link, existing]);

    public static void CreateSymbolicLink(string link, string target, bool isDirectory) => Call(ElevatedOp.CreateSymbolicLink, [link, target], isDirectory ? 1 : 0);

    public static void CreateMountPoint(string folder, string volumeRoot) => Call(ElevatedOp.CreateMountPoint, [folder, volumeRoot]);

    /// <summary>The whole listing of a folder.</summary>
    public static FileEntry[] List(string path) => ElevationProtocol.DecodeListing(Elevation.Call(new ElevatedRequest(ElevatedOp.List, [path], [])));

    /// <summary>The full paths in a folder, as <see cref="Directory.GetFileSystemEntries(string)"/>.</summary>
    public static string[] Entries(string path) => [.. List(path).Select(e => Path.Combine(path, e.Name))];

    public static void Recycle(string path) => Call(ElevatedOp.Recycle, [path]);

    public static void SetCompression(string path, bool compressed) => Call(ElevatedOp.SetCompression, [path], compressed ? 1 : 0);

    public static void SetEncryption(string path, bool encrypted) => Call(ElevatedOp.SetEncryption, [path], encrypted ? 1 : 0);

    public static void CopySecurity(string source, string target) => Call(ElevatedOp.CopySecurity, [source, target]);

    /// <summary>Puts the content of <paramref name="source"/> in place of <paramref name="target"/>, as the editor's save.</summary>
    public static void ReplaceFile(string source, string target) => Call(ElevatedOp.ReplaceFile, [source, target]);

    private static void Call(ElevatedOp op, string[] strings, params long[] numbers) =>
        Elevation.Call(new ElevatedRequest(op, strings, numbers));

    private static long Ticks(DateTime? time) => time is { } t ? t.ToUniversalTime().Ticks : ElevationProtocol.NoTime;
}
