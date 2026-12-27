using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Habilis.Network;

/// <summary>The Windows side: shares through netapi32, connections through mpr, discovered computers through the shell.</summary>
internal sealed unsafe class WindowsNetwork : INetwork
{
    private const int Connected = 1;
    private const int Remembered = 3;
    private const int Disk = 1;
    private const int UpdateProfile = 1;
    private const int Temporary = 4;
    private const int MoreData = 234;

    private readonly Lock _gate = new();
    private readonly HashSet<string> _answering = new(StringComparer.OrdinalIgnoreCase);
    private Task<IReadOnlyList<string>>? _shell;
    private volatile IReadOnlyList<string> _reported = [];

    public IReadOnlyList<Share> Shares(string server)
    {
        var shares = new List<Share>();
        var resume = 0;
        int result;
        do
        {
            result = NetShareEnum(@"\\" + server, 1, out var buffer, -1, out var read, out _, ref resume);
            try
            {
                if (result is not (0 or MoreData))
                {
                    throw Error(result, server);
                }

                for (var i = 0; i < read; i++)
                {
                    var item = ((ShareInfo*)buffer)[i];
                    if ((item.Type & 0xFF) != 0)
                    {
                        continue; // a printer, a device or IPC$
                    }

                    var name = new string(item.Name);
                    shares.Add(new Share(name, item.Remark is null ? string.Empty : new string(item.Remark), (item.Type & 0x80000000) != 0 || name.EndsWith('$')));
                }
            }
            finally
            {
                if (buffer != 0)
                {
                    _ = NetApiBufferFree(buffer);
                }
            }
        }
        while (result == MoreData);

        return shares;
    }

    public IReadOnlyList<MappedDrive> Drives() =>
        [.. Enumerate(Connected).Concat(Enumerate(Remembered)).DistinctBy(d => d.Letter, StringComparer.OrdinalIgnoreCase)];

    public IReadOnlyList<string> FreeLetters()
    {
        var used = DriveInfo.GetDrives().Select(d => d.Name[..2]).Concat(Drives().Select(d => d.Letter)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. Enumerable.Range('D', 'Z' - 'D' + 1).Reverse().Select(c => $"{(char)c}:").Where(l => !used.Contains(l))];
    }

    public void Connect(string remote, string? letter = null, bool atSignIn = false, string? user = null, string? password = null)
    {
        fixed (char* remoteName = remote)
        fixed (char* localName = letter)
        {
            var resource = new NetResource { Type = Disk, LocalName = localName, RemoteName = remoteName };
            if (remote.EndsWith(@"\IPC$", StringComparison.OrdinalIgnoreCase))
            {
                resource.Type = 0; // any
            }

            var result = WNetAddConnection2(&resource, password, user, atSignIn ? UpdateProfile : Temporary);
            if (result != 0)
            {
                throw Error(result, remote);
            }
        }
    }

    public void Disconnect(string letter)
    {
        var result = WNetCancelConnection2(letter, UpdateProfile, false);
        if (result != 0)
        {
            throw Error(result, letter);
        }
    }

    public void SavePassword(string server, string user, string password)
    {
        fixed (char* target = server)
        fixed (char* name = user)
        fixed (char* secret = password)
        {
            var credential = new Credential
            {
                Type = 2, // a domain password: what Windows itself uses to connect to that computer
                TargetName = target,
                BlobSize = password.Length * sizeof(char),
                Blob = secret,
                Persist = 2, // on this computer
                UserName = name,
            };
            if (!CredWrite(&credential, 0))
            {
                throw Error(Marshal.GetLastPInvokeError(), server);
            }
        }
    }

    /// <summary>
    /// The computers that answer now, and those only the shell knows (older ones, over NetBIOS). The shell takes up to
    /// half a minute, so it is not waited for: what it adds comes through <paramref name="found"/>, also after the end.
    /// </summary>
    public IReadOnlyList<string> Discover(Action<string> found)
    {
        Task<IReadOnlyList<string>> shell;
        lock (_gate)
        {
            shell = _shell is { IsCompleted: false } ? _shell : _shell = ReadShell();
        }

        if (DeviceSearch.Computers(found) is not { } answered)
        {
            return shell.Result;
        }

        lock (_gate)
        {
            _answering.UnionWith(answered);
        }

        _ = shell.ContinueWith(
            read =>
            {
                foreach (var name in OnlyInShell(read.Result).Except(_reported, StringComparer.OrdinalIgnoreCase))
                {
                    found(name);
                }

                _reported = OnlyInShell(read.Result);
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
        return [.. answered.Union(_reported, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The shell answers from memory, so a computer that has answered itself is on the list only while it does.</summary>
    private IReadOnlyList<string> OnlyInShell(IReadOnlyList<string> names)
    {
        lock (_gate)
        {
            return [.. names.Where(n => !_answering.Contains(n))];
        }
    }

    private static Task<IReadOnlyList<string>> ReadShell()
    {
        var done = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The shell's folders want a single-threaded apartment.
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(ShellNetwork.Computers());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.WriteLine($"Network folder: {ex.Message}");
                done.SetResult([]);
            }
        })
        { IsBackground = true, Name = "Network discovery" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static NetworkException Error(int code, string place) => new(code, code switch
    {
        5 => $"“{place}”: access denied.",
        53 or 51 or 1231 or 1232 or 2250 => $"“{place}” does not answer. It may be off, or not share folders.",
        55 or 67 => $"“{place}”: no such shared folder.",
        85 => $"“{place}”: this drive letter is taken.",
        86 or 1326 or 2202 => $"“{place}”: wrong user name or password.",
        1202 => "This drive letter is remembered for another folder. Choose another letter.",
        1219 => $"“{place}”: Windows is already connected to this computer as another user, and allows one at a time. Disconnect its drives and close its folders first.",
        1272 => $"“{place}”: Windows does not allow access without a password (guest access) here. Press F4 to sign in with a user of that computer.",
        2401 or 2404 => $"“{place}” is in use: close its files and folders first.",
        _ => $"“{place}”: {new Win32Exception(code).Message}",
    });

    private static List<MappedDrive> Enumerate(int scope)
    {
        var drives = new List<MappedDrive>();
        if (WNetOpenEnum(scope, Disk, 0, null, out var handle) != 0)
        {
            return drives;
        }

        const int Size = 16 * 1024;
        var buffer = NativeMemory.Alloc(Size);
        try
        {
            while (true)
            {
                var count = -1;
                var size = Size;
                var result = WNetEnumResource(handle, ref count, buffer, ref size);
                if (result != 0)
                {
                    return drives; // the end, or a provider that failed: what there is
                }

                for (var i = 0; i < count; i++)
                {
                    var item = ((NetResource*)buffer)[i];
                    if (item.LocalName is not null && item.RemoteName is not null && new string(item.LocalName) is { Length: 2 } letter)
                    {
                        drives.Add(new MappedDrive(letter.ToUpperInvariant(), new string(item.RemoteName)));
                    }
                }
            }
        }
        finally
        {
            NativeMemory.Free(buffer);
            _ = WNetCloseEnum(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShareInfo
    {
        public char* Name;
        public uint Type;
        public char* Remark;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NetResource
    {
        public int Scope;
        public int Type;
        public int DisplayType;
        public int Usage;
        public char* LocalName;
        public char* RemoteName;
        public char* Comment;
        public char* Provider;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public char* TargetName;
        public char* Comment;
        public long LastWritten;
        public int BlobSize;
        public char* Blob;
        public int Persist;
        public int AttributeCount;
        public void* Attributes;
        public char* TargetAlias;
        public char* UserName;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(string server, int level, out nint buffer, int maximum, out int read, out int total, ref int resume);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(nint buffer);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetAddConnection2W")]
    private static extern int WNetAddConnection2(NetResource* resource, string? password, string? user, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetCancelConnection2W")]
    private static extern int WNetCancelConnection2(string name, int flags, [MarshalAs(UnmanagedType.Bool)] bool force);

    [DllImport("mpr.dll", EntryPoint = "WNetOpenEnumW")]
    private static extern int WNetOpenEnum(int scope, int type, int usage, NetResource* resource, out nint handle);

    [DllImport("mpr.dll", EntryPoint = "WNetEnumResourceW")]
    private static extern int WNetEnumResource(nint handle, ref int count, void* buffer, ref int size);

    [DllImport("mpr.dll")]
    private static extern int WNetCloseEnum(nint handle);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(Credential* credential, int flags);
}
