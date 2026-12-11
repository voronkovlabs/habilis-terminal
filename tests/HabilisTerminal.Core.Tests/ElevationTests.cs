using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using HabilisTerminal.Core.Editing;
using HabilisTerminal.Core.FileSystem;
using HabilisTerminal.Core.Operations;
using HabilisTerminal.Core.Rights;

namespace HabilisTerminal.Core.Tests;

/// <summary>Administrator rights on demand, as Far asks for them (#465).</summary>
public sealed class ElevationTests : IDisposable
{
    private readonly TestSandbox _sandbox = new();
    private readonly List<string> _denied = [];

    public void Dispose()
    {
        Elevation.TestChannel = null;
        foreach (var path in _denied)
        {
            Run("icacls", $"\"{path}\" /remove:d *S-1-1-0");
        }

        _sandbox.Dispose();
    }

    private static void Run(string program, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.WaitForExit();
    }

    /// <summary>A file whose attributes Windows refuses to change for everyone.</summary>
    private string LockedFile()
    {
        var file = Path.Combine(_sandbox.Path, "locked.txt");
        File.WriteAllText(file, "x");
        Run("icacls", $"\"{file}\" /deny *S-1-1-0:(WA)");
        _denied.Add(file);
        return file;
    }

    [Fact]
    public void Refusals_that_rights_may_overcome_are_told_from_other_errors()
    {
        Assert.True(Elevation.IsDenied(new UnauthorizedAccessException()));
        Assert.True(Elevation.IsDenied(new Win32Exception(5)));
        Assert.True(Elevation.IsDenied(new Win32Exception(1314)));
        Assert.True(Elevation.IsDenied(new IOException("Mounting a disk needs an administrator.", new Win32Exception(5))));
        Assert.True(Elevation.IsDenied(new DirectoryReadException("x", DirectoryReadError.AccessDenied, new UnauthorizedAccessException())));
        Assert.False(Elevation.IsDenied(new Win32Exception(32)));
        Assert.False(Elevation.IsDenied(new FileNotFoundException()));
        Assert.False(Elevation.IsDenied(new IOException("A hard link must be on the same disk as the file.", new Win32Exception(17))));
    }

    [Fact]
    public void Without_a_helper_rights_are_not_offered_and_the_error_is_asked_as_before()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var file = LockedFile();
        var handler = new ScriptedHandler { OnError = _ => ErrorAction.Skip };

        var result = new AttributesOperation([file], new AttributeChange { Set = FileAttributes.Hidden }, handler, new OperationControl()).Run();

        Assert.Empty(handler.Elevations);
        Assert.Single(handler.Errors);
        Assert.Equal(1, result.Failed);
    }

    [Fact]
    public void Continue_runs_the_refused_call_again_through_the_helper()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var file = LockedFile();
        var calls = new List<ElevatedRequest>();
        Elevation.TestChannel = (request, _) =>
        {
            calls.Add(request);
            return ElevatedReply.Empty;
        };
        var handler = new ScriptedHandler { OnElevation = _ => new ElevationAnswer(ElevationAction.Continue) };

        var result = new AttributesOperation([file], new AttributeChange { Set = FileAttributes.Hidden }, handler, new OperationControl()).Run();

        var question = Assert.Single(handler.Elevations);
        Assert.Equal(file, question.Path);
        Assert.Equal("set attributes", question.Operation);
        Assert.Empty(handler.Errors);
        Assert.Equal(1, result.Succeeded);
        var call = Assert.Single(calls, c => c.Op == ElevatedOp.SetAttributes);
        Assert.Equal(file, call.Strings[0]);
        Assert.True(((FileAttributes)call.Numbers[0]).HasFlag(FileAttributes.Hidden));
    }

    [Fact]
    public void Skip_for_all_current_objects_asks_once()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var first = LockedFile();
        var second = Path.Combine(_sandbox.Path, "second.txt");
        File.WriteAllText(second, "y");
        Run("icacls", $"\"{second}\" /deny *S-1-1-0:(WA)");
        _denied.Add(second);
        Elevation.TestChannel = (_, _) => throw new InvalidOperationException("Nothing goes to the helper after Skip.");
        var handler = new ScriptedHandler { OnElevation = _ => new ElevationAnswer(ElevationAction.Skip, ForAll: true) };

        var result = new AttributesOperation([first, second], new AttributeChange { Set = FileAttributes.Hidden }, handler, new OperationControl()).Run();

        Assert.Single(handler.Elevations);
        Assert.Empty(handler.Errors);
        Assert.Equal(0, result.Succeeded);
        Assert.Equal(2, result.Failed);
    }

    [Fact]
    public async Task The_helper_serves_calls_over_its_pipe_and_reports_refusals_by_kind()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "habi-elevation-test-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance | PipeOptions.Asynchronous);
        var helper = Task.Run(() => Elevation.RunHelper([Elevation.HelperArgument, name, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
        await pipe.WaitForConnectionAsync();
        using var client = ElevationClient.Attach(pipe, Environment.ProcessId);

        var folder = Path.Combine(_sandbox.Path, "made", "deep");
        client.Call(new ElevatedRequest(ElevatedOp.CreateDirectory, [folder], []), null);
        Assert.True(Directory.Exists(folder));

        var source = Path.Combine(_sandbox.Path, "big.bin");
        File.WriteAllBytes(source, new byte[8 * 1024 * 1024]);
        var target = Path.Combine(folder, "big.bin");
        client.Call(new ElevatedRequest(ElevatedOp.CopyFile, [source, target], [0, 0, -1]), (_, _) => true);
        Assert.Equal(8 * 1024 * 1024, new FileInfo(target).Length);

        var listing = ElevationProtocol.DecodeListing(client.Call(new ElevatedRequest(ElevatedOp.List, [folder], []), null));
        var entry = Assert.Single(listing);
        Assert.Equal("big.bin", entry.Name);
        Assert.Equal(8 * 1024 * 1024, entry.Length);

        Assert.Throws<DirectoryNotFoundException>(() => client.Call(new ElevatedRequest(ElevatedOp.DeleteDirectory, [Path.Combine(_sandbox.Path, "missing")], []), null));
        Assert.Throws<Win32Exception>(() => client.Call(new ElevatedRequest(ElevatedOp.Move, [Path.Combine(_sandbox.Path, "missing"), target + ".x"], []), null));

        // The helper is still there after a refusal, and ends when the app's end of the pipe closes.
        client.Call(new ElevatedRequest(ElevatedOp.DeleteFile, [target], []), null);
        Assert.False(File.Exists(target));
        client.Dispose();
        Assert.Equal(0, await helper.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task The_helper_serves_only_the_process_it_was_started_for()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = "habi-elevation-test-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.FirstPipeInstance | PipeOptions.Asynchronous);
        var helper = Task.Run(() => Elevation.RunHelper([Elevation.HelperArgument, name, "4"]));
        await pipe.WaitForConnectionAsync();

        Assert.Equal(4, await helper.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, Elevation.RunHelper([Elevation.HelperArgument, name]));
    }

    [Fact]
    public void The_editor_saves_through_the_helper_in_a_scope()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_sandbox.Path, "note.txt");
        File.WriteAllText(path, "old");
        var file = TextFile.Load(path);
        string? sent = null;
        Elevation.TestChannel = (request, progress) =>
        {
            Assert.Equal(ElevatedOp.ReplaceFile, request.Op);
            sent = File.ReadAllText(request.Strings[0]);
            return ElevationProtocol.Execute(request, progress);
        };

        using (Elevation.Enter())
        {
            file.Save("new");
        }

        Assert.Equal("new", sent);
        Assert.Equal("new", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(_sandbox.Path, "*.habi-tmp"));
    }
}
