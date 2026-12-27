using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp;

/// <summary>Where passwords are kept when the user says so.</summary>
internal interface ISecretStore
{
    string? Read(string name);

    void Write(string name, string user, string secret);

    void Delete(string name);
}

/// <summary>
/// Passwords of this run in memory, and the ones to keep in the store. A secret is named by what it opens:
/// "sftp://me@host" or "key C:\...\id_ed25519".
/// </summary>
internal sealed class Secrets(ISecretStore? store)
{
    private readonly ConcurrentDictionary<string, string> _session = new(StringComparer.OrdinalIgnoreCase);

    public bool CanSave => store is not null;

    public string? Get(string name) => _session.TryGetValue(name, out var secret) ? secret : store?.Read(name);

    public void Remember(string name, string secret) => _session[name] = secret;

    public void Save(string name, string user, string secret) => store?.Write(name, user, secret);

    /// <summary>The server refused it: this run asks again. The saved one stays until a new one replaces it.</summary>
    public void Drop(string name) => _session.TryRemove(name, out _);

    public void Forget(string name)
    {
        Drop(name);
        store?.Delete(name);
    }
}

/// <summary>Generic credentials "HabilisTerminal:sftp://me@host" in Windows Credential Manager, visible and removable there.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class CredentialManagerStore : ISecretStore
{
    private const string Prefix = "HabilisTerminal:";
    private const uint GenericType = 1;
    private const uint PersistLocalMachine = 2;

    public string? Read(string name)
    {
        if (!CredRead(Prefix + name, GenericType, 0, out var pointer))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return credential.Blob == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(credential.Blob, (int)credential.BlobSize / 2);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    public void Write(string name, string user, string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(bytes.Length + 1);
        var target = Marshal.StringToHGlobalUni(Prefix + name);
        var userName = Marshal.StringToHGlobalUni(user);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Credential { Type = GenericType, TargetName = target, UserName = userName, Blob = blob, BlobSize = (uint)bytes.Length, Persist = PersistLocalMachine };
            if (!CredWrite(ref credential, 0))
            {
                throw new PluginException($"Windows did not keep the password (error {Marshal.GetLastPInvokeError()}).");
            }
        }
        finally
        {
            // The password does not stay in unmanaged memory.
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(userName);
        }
    }

    public void Delete(string name) => CredDelete(Prefix + name, GenericType, 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(ref Credential credential, uint flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, uint type, uint flags);

    [LibraryImport("advapi32.dll")]
    private static partial void CredFree(IntPtr buffer);
}
