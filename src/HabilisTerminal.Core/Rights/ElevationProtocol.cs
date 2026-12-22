using System.ComponentModel;
using HabilisTerminal.Core.FileSystem;
using HabilisTerminal.Core.Interop;

namespace HabilisTerminal.Core.Rights;

/// <summary>What the administrator helper can do (#465): the file-system calls of the operations, one each.</summary>
internal enum ElevatedOp : byte
{
    DeleteFile = 1,
    DeleteDirectory,
    CreateDirectory,
    Move,
    SetAttributes,
    SetTimes,
    CopyFile,
    CreateJunction,
    CreateHardLink,
    CreateSymbolicLink,
    CreateMountPoint,
    List,
    Recycle,
    SetCompression,
    SetEncryption,
    CopySecurity,
    ReplaceFile,
}

internal sealed record ElevatedRequest(ElevatedOp Op, string[] Strings, long[] Numbers);

internal sealed record ElevatedReply(string[] Strings, long[] Numbers)
{
    public static ElevatedReply Empty { get; } = new([], []);
}

/// <summary>
/// The messages between the app and its administrator helper, and the calls themselves. The same
/// <see cref="Execute"/> runs in the app when no administrator is needed and in the helper when one is, so both do the
/// same thing. Plain binary frames: no reflection, nothing to trim away.
/// </summary>
internal static class ElevationProtocol
{
    /// <summary>The helper's first words, after it has checked who it talks to.</summary>
    public const string Handshake = "habi-elevation-1";

    private const byte KindDone = 0;
    private const byte KindError = 1;
    private const byte KindProgress = 2;

    private const byte ErrorIo = 0;
    private const byte ErrorAccess = 1;
    private const byte ErrorFileNotFound = 2;
    private const byte ErrorDirectoryNotFound = 3;
    private const byte ErrorWin32 = 4;

    /// <summary>A time left as it is in <see cref="ElevatedOp.SetTimes"/>.</summary>
    public const long NoTime = long.MinValue;

    public static void WriteRequest(BinaryWriter writer, ElevatedRequest request)
    {
        writer.Write((byte)request.Op);
        WriteStrings(writer, request.Strings);
        WriteNumbers(writer, request.Numbers);
        writer.Flush();
    }

    /// <summary>The next request, or null when the app has gone.</summary>
    public static ElevatedRequest? ReadRequest(BinaryReader reader)
    {
        int op;
        try
        {
            op = reader.BaseStream.ReadByte();
        }
        catch (IOException)
        {
            return null;
        }

        return op < 0 ? null : new ElevatedRequest((ElevatedOp)op, ReadStrings(reader), ReadNumbers(reader));
    }

    /// <summary>
    /// The helper's side of one request: runs it, sends progress while it goes and then the result or the error.
    /// </summary>
    public static void Serve(ElevatedRequest request, BinaryReader reader, BinaryWriter writer)
    {
        var last = DateTime.MinValue;
        ElevatedReply reply;
        try
        {
            reply = Execute(request, (done, total) =>
            {
                var now = DateTime.UtcNow;
                if (now - last < TimeSpan.FromMilliseconds(100))
                {
                    return true;
                }

                last = now;
                try
                {
                    writer.Write(KindProgress);
                    writer.Write(done);
                    writer.Write(total);
                    writer.Flush();
                    return reader.ReadByte() != 0;
                }
                catch (IOException)
                {
                    // The app has gone: stop the copy (this runs inside a system callback, which must not throw).
                    return false;
                }
            });
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or EndOfStreamException))
        {
            WriteError(writer, ex);
            return;
        }

        writer.Write(KindDone);
        WriteStrings(writer, reply.Strings);
        WriteNumbers(writer, reply.Numbers);
        writer.Flush();
    }

    /// <summary>
    /// The app's side: reads progress (answering each, false cancels) until the result. The helper's error comes back as
    /// an exception object, not thrown, so a broken pipe and a refused call stay apart.
    /// </summary>
    public static (ElevatedReply? Reply, Exception? Error) ReadReply(BinaryReader reader, BinaryWriter writer, Func<long, long, bool>? progress)
    {
        while (true)
        {
            switch (reader.ReadByte())
            {
                case KindProgress:
                    var done = reader.ReadInt64();
                    var total = reader.ReadInt64();
                    var go = progress?.Invoke(done, total) ?? true;
                    writer.Write((byte)(go ? 1 : 0));
                    writer.Flush();
                    break;
                case KindDone:
                    return (new ElevatedReply(ReadStrings(reader), ReadNumbers(reader)), null);
                case KindError:
                    var kind = reader.ReadByte();
                    var code = reader.ReadInt32();
                    var message = reader.ReadString();
                    return (null, kind switch
                    {
                        ErrorAccess => new UnauthorizedAccessException(message),
                        ErrorFileNotFound => new FileNotFoundException(message),
                        ErrorDirectoryNotFound => new DirectoryNotFoundException(message),
                        ErrorWin32 => new Win32Exception(code, message),
                        _ => new IOException(message, code),
                    });
                default:
                    throw new IOException("The administrator helper sent something it should not.");
            }
        }
    }

    private static void WriteError(BinaryWriter writer, Exception ex)
    {
        // A folder that cannot be read says why in its inner exception; the message stays the outer one.
        var cause = ex is DirectoryReadException { InnerException: { } inner } ? inner : ex;
        var (kind, code) = cause switch
        {
            Win32Exception win32 => (ErrorWin32, win32.NativeErrorCode),
            UnauthorizedAccessException or System.Security.SecurityException => (ErrorAccess, cause.HResult),
            FileNotFoundException => (ErrorFileNotFound, cause.HResult),
            DirectoryNotFoundException => (ErrorDirectoryNotFound, cause.HResult),
            _ => (ErrorIo, cause.HResult),
        };
        writer.Write(KindError);
        writer.Write(kind);
        writer.Write(code);
        writer.Write(ex.Message);
        writer.Flush();
    }

    /// <summary>Runs one call here, in this process.</summary>
    public static ElevatedReply Execute(ElevatedRequest request, Func<long, long, bool>? progress)
    {
        var s = request.Strings;
        var n = request.Numbers;
        switch (request.Op)
        {
            case ElevatedOp.DeleteFile:
                File.Delete(s[0]);
                break;
            case ElevatedOp.DeleteDirectory:
                Directory.Delete(s[0]);
                break;
            case ElevatedOp.CreateDirectory:
                Directory.CreateDirectory(s[0]);
                Platform.PackageFolders.Settle(s[0]);
                break;
            case ElevatedOp.Move:
                NativeFile.Move(s[0], s[1]);
                Platform.PackageFolders.Settle(s[1]);
                break;
            case ElevatedOp.SetAttributes:
                File.SetAttributes(s[0], (FileAttributes)n[0]);
                break;
            case ElevatedOp.SetTimes:
                SetTimes(s[0], n[0] != 0, n[1], n[2], n[3]);
                break;
            case ElevatedOp.CopyFile:
                NativeFile.CopyFile(s[0], s[1], copyLinkItself: n[0] != 0, failIfExists: n[1] != 0, progress ?? ((_, _) => true), n[2]);
                Platform.PackageFolders.Settle(s[1]);
                break;
            case ElevatedOp.CreateJunction:
                NativeFile.CreateJunction(s[0], s[1]);
                Platform.PackageFolders.Settle(s[0]);
                break;
            case ElevatedOp.CreateHardLink:
                NativeFile.CreateHardLink(s[0], s[1]);
                Platform.PackageFolders.Settle(s[0]);
                break;
            case ElevatedOp.CreateSymbolicLink:
                if (n[0] != 0)
                {
                    Directory.CreateSymbolicLink(s[0], s[1]);
                }
                else
                {
                    File.CreateSymbolicLink(s[0], s[1]);
                }

                Platform.PackageFolders.Settle(s[0]);

                break;
            case ElevatedOp.CreateMountPoint:
                NativeFile.CreateMountPoint(s[0], s[1]);
                break;
            case ElevatedOp.List:
                return EncodeListing(DirectoryReader.ReadAll(s[0]));
            case ElevatedOp.Recycle:
                RecycleBin.Recycle(s[0]);
                break;
            case ElevatedOp.SetCompression:
                NativeFile.SetCompression(s[0], n[0] != 0);
                break;
            case ElevatedOp.SetEncryption:
                Platform.Platforms.Current.FileSystem.SetEncryption(s[0], n[0] != 0);
                break;
            case ElevatedOp.CopySecurity:
                Platform.Platforms.Current.FileSystem.CopySecurity(s[0], s[1]);
                break;
            case ElevatedOp.ReplaceFile:
                ReplaceFile(s[0], s[1]);
                Platform.PackageFolders.Settle(s[1]);
                break;
            default:
                throw new NotSupportedException($"Unknown call {request.Op}.");
        }

        return ElevatedReply.Empty;
    }

    private static void SetTimes(string path, bool isDirectory, long created, long written, long accessed)
    {
        if (created != NoTime)
        {
            (isDirectory ? (Action<string, DateTime>)Directory.SetCreationTimeUtc : File.SetCreationTimeUtc)(path, new DateTime(created, DateTimeKind.Utc));
        }

        if (written != NoTime)
        {
            (isDirectory ? (Action<string, DateTime>)Directory.SetLastWriteTimeUtc : File.SetLastWriteTimeUtc)(path, new DateTime(written, DateTimeKind.Utc));
        }

        if (accessed != NoTime)
        {
            (isDirectory ? (Action<string, DateTime>)Directory.SetLastAccessTimeUtc : File.SetLastAccessTimeUtc)(path, new DateTime(accessed, DateTimeKind.Utc));
        }
    }

    /// <summary>
    /// The editor's save with administrator rights: the text the app wrote to <paramref name="source"/> goes next to the
    /// target first, then takes its place, keeping its attributes and ACL as the plain save does.
    /// </summary>
    private static void ReplaceFile(string source, string target)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.habi-tmp");
        File.Copy(source, temporary);
        try
        {
            if (File.Exists(target))
            {
                File.Replace(temporary, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temporary, target);
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static ElevatedReply EncodeListing(FileEntry[] entries)
    {
        var names = new string[entries.Length];
        var numbers = new long[entries.Length * 6];
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            names[i] = e.Name;
            numbers[i * 6] = (long)e.Attributes;
            numbers[(i * 6) + 1] = e.Length;
            numbers[(i * 6) + 2] = e.CreationTimeUtc.Ticks;
            numbers[(i * 6) + 3] = e.LastWriteTimeUtc.Ticks;
            numbers[(i * 6) + 4] = e.LastAccessTimeUtc.Ticks;
            numbers[(i * 6) + 5] = (long)e.Link;
        }

        return new ElevatedReply(names, numbers);
    }

    public static FileEntry[] DecodeListing(ElevatedReply reply)
    {
        var entries = new FileEntry[reply.Strings.Length];
        var n = reply.Numbers;
        for (var i = 0; i < entries.Length; i++)
        {
            entries[i] = new FileEntry(
                reply.Strings[i],
                (FileAttributes)n[i * 6],
                n[(i * 6) + 1],
                new DateTime(n[(i * 6) + 2], DateTimeKind.Utc),
                new DateTime(n[(i * 6) + 3], DateTimeKind.Utc),
                new DateTime(n[(i * 6) + 4], DateTimeKind.Utc))
            {
                Link = (LinkKind)n[(i * 6) + 5],
            };
        }

        return entries;
    }

    private static void WriteStrings(BinaryWriter writer, string[] values)
    {
        writer.Write(values.Length);
        foreach (var value in values)
        {
            writer.Write(value);
        }
    }

    private static void WriteNumbers(BinaryWriter writer, long[] values)
    {
        writer.Write(values.Length);
        foreach (var value in values)
        {
            writer.Write(value);
        }
    }

    private static string[] ReadStrings(BinaryReader reader)
    {
        var values = new string[ReadCount(reader)];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = reader.ReadString();
        }

        return values;
    }

    private static long[] ReadNumbers(BinaryReader reader)
    {
        var values = new long[ReadCount(reader)];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = reader.ReadInt64();
        }

        return values;
    }

    private static int ReadCount(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        return count is >= 0 and <= 50_000_000 ? count : throw new IOException("A message from the other side is damaged.");
    }
}
