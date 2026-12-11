using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace HabilisTerminal.Core.Rights;

/// <summary>
/// The app's end of the helper (#465): starts it with the <c>runas</c> verb (the UAC prompt) and talks to it over a
/// named pipe the app owns. The pipe must be answered by that very process, and the helper checks the app's process id
/// from its side, so no other program can take either place. One call at a time.
/// </summary>
internal sealed class ElevationClient : IDisposable
{
    private const int ErrorCancelled = 1223;

    private readonly NamedPipeServerStream _pipe;
    private readonly BinaryReader _reader;
    private readonly BinaryWriter _writer;
    private readonly Lock _gate = new();
    private bool _broken;

    private ElevationClient(NamedPipeServerStream pipe)
    {
        _pipe = pipe;
        _reader = new BinaryReader(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
        _writer = new BinaryWriter(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
    }

    public bool IsAlive => !_broken && _pipe.IsConnected;

    [SupportedOSPlatform("windows")]
    public static ElevationClient Start(string exe)
    {
        var name = "habi-elevation-" + Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance | PipeOptions.Asynchronous);
        Process? process = null;
        try
        {
            var info = new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add(Elevation.HelperArgument);
            info.ArgumentList.Add(name);
            info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            try
            {
                process = Process.Start(info) ?? throw new ElevationRefusedException("The administrator helper did not start.");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                throw new ElevationRefusedException("Administrator rights were not given.", ex);
            }
            catch (Win32Exception ex)
            {
                throw new ElevationRefusedException($"The administrator helper did not start: {ex.Message}", ex);
            }

            var connected = pipe.WaitForConnectionAsync();
            var exited = process.WaitForExitAsync();
            if (Task.WaitAny([connected, exited], TimeSpan.FromSeconds(30)) != 0)
            {
                throw new ElevationRefusedException("The administrator helper did not answer.");
            }

            connected.GetAwaiter().GetResult();
            return Attach(pipe, process.Id);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or AggregateException or Win32Exception)
        {
            pipe.Dispose();
            throw ex as ElevationRefusedException ?? new ElevationRefusedException($"The administrator helper did not start: {ex.Message}", ex);
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>The helper on a connected pipe: it must be process <paramref name="helperId"/> and greet as one.</summary>
    internal static ElevationClient Attach(NamedPipeServerStream pipe, int helperId)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientId) || clientId != helperId)
        {
            throw new ElevationRefusedException("Another program answered in place of the administrator helper.");
        }

        var client = new ElevationClient(pipe);
        if (client._reader.ReadString() != ElevationProtocol.Handshake)
        {
            throw new ElevationRefusedException("The administrator helper is of another version.");
        }

        return client;
    }

    /// <summary>One call; the helper's refusal is thrown as the exception it reported.</summary>
    public ElevatedReply Call(ElevatedRequest request, Func<long, long, bool>? progress)
    {
        (ElevatedReply? Reply, Exception? Error) answer;
        lock (_gate)
        {
            if (_broken)
            {
                throw new IOException("The administrator helper has stopped.");
            }

            try
            {
                ElevationProtocol.WriteRequest(_writer, request);
                answer = ElevationProtocol.ReadReply(_reader, _writer, progress);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _broken = true;
                throw new IOException($"The administrator helper has stopped: {ex.Message}", ex);
            }
        }

        return answer.Error is { } error ? throw error : answer.Reply!;
    }

    public void Dispose()
    {
        // The reader and writer own nothing (leaveOpen); closing the pipe is what makes the helper exit.
        _broken = true;
        _pipe.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
}

/// <summary>The helper's end: connects to the app's pipe, checks it is the app that started it, then serves calls.</summary>
[SupportedOSPlatform("windows")]
internal static class ElevationServer
{
    public static int Run(IReadOnlyList<string> args)
    {
        if (args.Count != 3 || args[0] != Elevation.HelperArgument || !uint.TryParse(args[2], CultureInfo.InvariantCulture, out var appId))
        {
            return 2;
        }

        using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut);
        try
        {
            pipe.Connect(10_000);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return 3;
        }

        // Only the app that asked: a pipe of the same name made by anyone else is left at once.
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverId) || serverId != appId)
        {
            return 4;
        }

        // Not disposed: they own nothing, and a writer would flush into the closed pipe.
        var reader = new BinaryReader(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
        var writer = new BinaryWriter(pipe, System.Text.Encoding.UTF8, leaveOpen: true);
        try
        {
            writer.Write(ElevationProtocol.Handshake);
            writer.Flush();
            while (ElevationProtocol.ReadRequest(reader) is { } request)
            {
                ElevationProtocol.Serve(request, reader, writer);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The app has gone.
        }

        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
}
