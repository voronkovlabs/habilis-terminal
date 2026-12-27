using System.Runtime.InteropServices;

namespace Habilis.Network;

/// <summary>
/// Asks the network which Windows computers are on it now (WS-Discovery), through Windows' Function Discovery, so no
/// port is opened here. Unlike the shell's Network folder, which answers from memory after its first search in a
/// process, every query asks again (issue #502). COM through tables, as in <see cref="ShellNetwork"/>.
/// </summary>
internal static unsafe class DeviceSearch
{
    private const string Category = @"Provider\Microsoft.Networking.WSD";
    private const int Pending = unchecked((int)0x8000000A);

    /// <summary>The computers that answered within the search (about 10 s), each told to <paramref name="found"/> at once; null when it cannot run.</summary>
    public static IReadOnlyList<string>? Computers(Action<string> found)
    {
        var classId = new Guid("C72BE2EC-8E90-452C-B29A-AB8FF1C071FC");
        var interfaceId = new Guid("4DF99B70-E148-4432-B004-4C9EEB535A5E"); // IFunctionDiscovery
        if (CoCreateInstance(&classId, 0, 1, &interfaceId, out var discovery) != 0)
        {
            return null;
        }

        var sink = new Sink(found);
        void* query = null;
        try
        {
            ulong context = 0;
            int result;
            fixed (char* category = Category)
            {
                // CreateInstanceCollectionQuery is the 6th method.
                result = ((delegate* unmanaged<void*, char*, char*, int, nint, ulong*, void**, int>)(*(void***)discovery)[5])(discovery, category, null, 1, sink.Pointer, &context, &query);
            }

            if (result != 0)
            {
                query = null;
                return null;
            }

            void* collection = null;
            result = ((delegate* unmanaged<void*, void**, int>)(*(void***)query)[5])(query, &collection); // Execute
            if (collection is not null)
            {
                Release(collection);
            }

            if (result is not (0 or Pending))
            {
                return null;
            }

            sink.Finished.Task.Wait(TimeSpan.FromSeconds(20));
        }
        finally
        {
            if (query is not null)
            {
                Release(query);
            }

            Release(discovery);
            sink.Close();
        }

        return sink.Names();
    }

    /// <summary>"NAME/Workgroup:HOME", "NAME/Domain:CORP" or "NAME\NotJoined", as a Windows computer describes itself.</summary>
    internal static string? NameOf(string description)
    {
        var end = description.AsSpan().IndexOfAny('/', '\\');
        var name = (end < 0 ? description : description[..end]).Trim();
        return NetworkAddress.IsServerName(name) ? name : null;
    }

    private static string? Describe(void* instance)
    {
        void* store;
        if (((delegate* unmanaged<void*, int, void**, int>)(*(void***)instance)[6])(instance, 0, &store) != 0) // OpenPropertyStore
        {
            return null;
        }

        try
        {
            var key = new PropertyKey { Format = new Guid("63C6D5B8-F73A-4ACA-967E-0CC787E0B559"), Id = 0x5003 }; // PKEY_PUBSVCS_METADATA
            var value = default(PropertyValue);
            if (((delegate* unmanaged<void*, PropertyKey*, PropertyValue*, int>)(*(void***)store)[5])(store, &key, &value) != 0) // GetValue
            {
                return null;
            }

            var text = value.Type == 31 && value.Data != 0 ? new string((char*)value.Data) : null; // VT_LPWSTR
            _ = PropVariantClear(&value);
            return text;
        }
        finally
        {
            Release(store);
        }
    }

    private static void Release(void* unknown) => ((delegate* unmanaged<void*, uint>)(*(void***)unknown)[2])(unknown);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(Guid* classId, nint outer, int context, Guid* interfaceId, out void* instance);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(PropertyValue* value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public int Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyValue
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Data;
        public nint More;
    }

    /// <summary>IFunctionDiscoveryNotification, called on Windows' own threads. It keeps itself (and so the plugin) in memory while Windows holds it.</summary>
    private sealed class Sink
    {
        private const int SearchComplete = 1000;
        private static readonly Guid Unknown = new("00000000-0000-0000-C000-000000000046");
        private static readonly Guid Notification = new("5F6C1BA8-5330-422E-A368-572B244D3F87");

        private readonly Action<string> _found;
        private readonly List<string> _names = [];
        private readonly Delegate[] _methods;
        private readonly GCHandle _self;
        private readonly TaskCompletionSource _unused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _references = 1;

        public Sink(Action<string> found)
        {
            _found = found;
            _methods = [new QueryInterfaceMethod(QueryInterface), new CountMethod(AddRef), new CountMethod(ReleaseRef), new UpdateMethod(OnUpdate), new ErrorMethod(OnError), new EventMethod(OnEvent)];
            var memory = (nint*)NativeMemory.Alloc((nuint)((_methods.Length + 1) * sizeof(nint)));
            memory[0] = (nint)(memory + 1);
            for (var i = 0; i < _methods.Length; i++)
            {
                memory[i + 1] = Marshal.GetFunctionPointerForDelegate(_methods[i]);
            }

            Pointer = (nint)memory;
            _self = GCHandle.Alloc(this);
        }

        private delegate int QueryInterfaceMethod(nint self, Guid* interfaceId, nint* result);

        private delegate uint CountMethod(nint self);

        private delegate int UpdateMethod(nint self, int action, ulong context, void* instance);

        private delegate int ErrorMethod(nint self, int error, ulong context, nint provider);

        private delegate int EventMethod(nint self, uint id, ulong context, nint provider);

        public nint Pointer { get; }

        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Names()
        {
            lock (_names)
            {
                return [.. _names];
            }
        }

        /// <summary>Frees it once Windows has let go; if it does not, the memory stays, as a late call would crash.</summary>
        public void Close()
        {
            _ = ReleaseRef(Pointer);
            if (_unused.Task.Wait(TimeSpan.FromSeconds(5)))
            {
                NativeMemory.Free((void*)Pointer);
                _self.Free();
            }
        }

        private int QueryInterface(nint self, Guid* interfaceId, nint* result)
        {
            if (*interfaceId == Unknown || *interfaceId == Notification)
            {
                _ = AddRef(self);
                *result = self;
                return 0;
            }

            *result = 0;
            return unchecked((int)0x80004002); // E_NOINTERFACE
        }

        private uint AddRef(nint self) => (uint)Interlocked.Increment(ref _references);

        private uint ReleaseRef(nint self)
        {
            var left = Interlocked.Decrement(ref _references);
            if (left == 0)
            {
                _unused.TrySetResult();
            }

            return (uint)left;
        }

        private int OnUpdate(nint self, int action, ulong context, void* instance)
        {
            try
            {
                // Added or changed. Printers and cameras answer too, without a computer's description.
                if (action is 0 or 2 && instance is not null && Describe(instance) is { } text && NameOf(text) is { } name)
                {
                    lock (_names)
                    {
                        if (_names.Contains(name, StringComparer.OrdinalIgnoreCase))
                        {
                            return 0;
                        }

                        _names.Add(name);
                    }

                    _found(name);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Trace.WriteLine($"Network discovery: {ex.Message}"); // it must not reach Windows
            }

            return 0;
        }

        private int OnError(nint self, int error, ulong context, nint provider)
        {
            Finished.TrySetResult();
            return 0;
        }

        private int OnEvent(nint self, uint id, ulong context, nint provider)
        {
            if (id == SearchComplete)
            {
                Finished.TrySetResult();
            }

            return 0;
        }
    }
}
