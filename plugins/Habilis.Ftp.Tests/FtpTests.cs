using System.Security.Cryptography.X509Certificates;
using Habilis.Aws.Tests;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp.Tests;

/// <summary>The whole way from the panel to an FTP server and back, against <see cref="FtpServer"/>.</summary>
public sealed class FtpTests : IDisposable
{
    private static readonly CancellationToken None = CancellationToken.None;

    private readonly Bench _bench = new();

    public void Dispose() => _bench.Dispose();

    private static string Address(FtpServer server, string scheme = "ftp", string user = "me@") => $"{scheme}://{user}127.0.0.1:{server.Port}";

    private FtpServer Encrypted() => new(_bench.Remote) { Certificate = FtpServer.NewCertificate("test") };

    private void SignInAndTrust()
    {
        _bench.Host.InputAnswers.Enqueue("right"); // the password
        _bench.Host.ConfirmAnswers.Enqueue(true); // the certificate
        _bench.Host.ConfirmAnswers.Enqueue(false); // do not save the password
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Files_go_both_ways_over_tls(bool mlsd)
    {
        await using var server = Encrypted();
        server.Mlsd = mlsd;
        _bench.RemoteFile("docs/имя файла.txt", "привет");
        _bench.RemoteFile("docs/deep/b.txt", "b");
        SignInAndTrust();
        var panel = await _bench.OpenAsync(Address(server));
        Assert.Equal(Address(server) + "/", panel.Location);
        Assert.Contains(panel.Info, i => i.Value.StartsWith("TLS", StringComparison.Ordinal));
        Assert.Empty(server.SeenInPlain);

        Assert.True(await panel.EnterAsync(await Bench.RowAsync(panel, "docs"), None));
        Assert.Equal(["deep", "имя файла.txt"], await Bench.NamesAsync(panel));
        Assert.Equal(12, (await Bench.RowAsync(panel, "имя файла.txt")).Size);
        var got = Path.Combine(_bench.Local, "got");
        Assert.Equal(new OperationOutcome(2, 0, 0), await _bench.GetAsync(panel, got, false, "deep", "имя файла.txt"));
        Assert.Equal("привет", await File.ReadAllTextAsync(Path.Combine(got, "имя файла.txt"), None));
        Assert.Equal("b", await File.ReadAllTextAsync(Path.Combine(got, "deep", "b.txt"), None));

        _bench.LocalFile("up/sub/new 100%25.txt", "new");
        Directory.CreateDirectory(Path.Combine(_bench.Local, "up", "empty"));
        var time = new DateTime(2024, 3, 5, 10, 20, 30, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(_bench.Local, "up", "sub", "new 100%25.txt"), time);
        Assert.Equal(new OperationOutcome(1, 0, 0), await _bench.PutAsync(panel, Path.Combine(_bench.Local, "up")));
        var uploaded = Path.Combine(_bench.Remote, "docs", "up", "sub", "new 100%25.txt");
        Assert.Equal("new", await File.ReadAllTextAsync(uploaded, None));
        Assert.Equal(time, File.GetLastWriteTimeUtc(uploaded));
        Assert.True(Directory.Exists(Path.Combine(_bench.Remote, "docs", "up", "empty")));
        Assert.Empty(Directory.GetFiles(_bench.Remote, "*" + FtpPanel.PartialSuffix, SearchOption.AllDirectories));
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task A_password_goes_in_plain_text_only_after_a_yes()
    {
        await using var server = new FtpServer(_bench.Remote);
        _bench.Host.InputAnswers.Enqueue("right");
        var refused = await Assert.ThrowsAsync<PluginException>(() => _bench.OpenAsync(Address(server)));
        Assert.Contains("Not signed in", refused.Message, StringComparison.Ordinal);
        Assert.Empty(server.SeenInPlain);
        Assert.Contains("no encryption", _bench.Host.Confirmations[0].Title, StringComparison.Ordinal);

        _bench.Host.ConfirmAnswers.Enqueue(true);
        var panel = await _bench.OpenAsync(Address(server));
        Assert.Contains(panel.Info, i => i.Value.Contains("plain text", StringComparison.Ordinal));
        await panel.DisposeAsync();

        // Asked once per server.
        var asked = _bench.Host.Confirmations.Count;
        await (await _bench.OpenAsync(Address(server))).DisposeAsync();
        Assert.Equal(asked, _bench.Host.Confirmations.Count);
        await Assert.ThrowsAsync<PluginException>(() => _bench.OpenAsync(Address(server, "ftpes")));
    }

    [Fact]
    public async Task An_unknown_certificate_is_asked_about_once_and_again_when_it_changes()
    {
        await using var server = Encrypted();
        _bench.Host.InputAnswers.Enqueue("right");
        _bench.Host.ConfirmAnswers.Enqueue(false);
        await Assert.ThrowsAsync<PluginException>(() => _bench.OpenAsync(Address(server)));
        Assert.DoesNotContain("PASS", server.CommandsSeen());

        _bench.Host.ConfirmAnswers.Enqueue(true);
        await (await _bench.OpenAsync(Address(server))).DisposeAsync();
        var asked = _bench.Host.Confirmations.Count;
        await (await _bench.OpenAsync(Address(server))).DisposeAsync();
        Assert.Equal(asked, _bench.Host.Confirmations.Count);

        server.Certificate = FtpServer.NewCertificate("another");
        await Assert.ThrowsAsync<PluginException>(() => _bench.OpenAsync(Address(server)));
        Assert.Contains("CN=another", _bench.Host.Confirmations[^1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Implicit_tls_and_a_client_certificate()
    {
        await using var server = Encrypted();
        server.Implicit = true;
        server.WantsClientCertificate = true;
        using var mine = FtpServer.NewCertificate("my-key");
        var file = Path.Combine(_bench.Local, "mine.pfx");
        await File.WriteAllBytesAsync(file, mine.Export(X509ContentType.Pkcs12, "secret"), None);
        var site = _bench.Plugin.Store.Save(new Site { Protocol = Protocol.FtpImplicitTls, Host = "127.0.0.1", Port = server.Port, User = "me", SignIn = SignIn.KeyFile, KeyFile = file });
        _bench.Host.InputAnswers.Enqueue("wrong"); // of the certificate
        _bench.Host.InputAnswers.Enqueue("secret");
        _bench.Host.ConfirmAnswers.Enqueue(false);
        _bench.Host.InputAnswers.Enqueue("right");
        _bench.Host.ConfirmAnswers.Enqueue(true);
        var panel = await _bench.OpenAsync(site.Address.Server);
        await Listing.AllAsync(panel);
        Assert.Contains("CN=my-key", server.ClientCertificates);
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task A_wrong_password_is_asked_for_again_and_a_good_one_can_be_kept()
    {
        await using var server = Encrypted();
        var name = $"ftp://me@127.0.0.1:{server.Port}";
        _bench.Secrets.Saved[name] = "old";
        _bench.Host.ConfirmAnswers.Enqueue(true); // the certificate
        _bench.Host.InputAnswers.Enqueue("wrong");
        _bench.Host.InputAnswers.Enqueue("right");
        _bench.Host.ConfirmAnswers.Enqueue(true); // save
        await (await _bench.OpenAsync(Address(server))).DisposeAsync();
        Assert.Equal("right", _bench.Secrets.Saved[name]);
        Assert.Contains("did not accept", _bench.Host.Inputs[^1], StringComparison.Ordinal);
        Assert.DoesNotContain("right", _bench.Host.Load().ToJsonString(), StringComparison.Ordinal);

        // Nothing is asked the next time, in a new run of the app.
        _bench.Plugin.UseSecretStore(_bench.Secrets);
        var asked = _bench.Host.Inputs.Count;
        await (await _bench.OpenAsync(Address(server))).DisposeAsync();
        Assert.Equal(asked, _bench.Host.Inputs.Count);
    }

    [Fact]
    public async Task Anonymous_asks_nothing_and_a_server_that_refuses_it_asks_for_a_user()
    {
        await using var server = new FtpServer(_bench.Remote) { AllowsAnonymous = true };
        await (await _bench.OpenAsync(Address(server, user: string.Empty))).DisposeAsync();
        Assert.Empty(_bench.Host.Inputs);
        Assert.Empty(_bench.Host.Confirmations);

        server.AllowsAnonymous = false;
        server.Certificate = FtpServer.NewCertificate("test");
        _bench.Host.ConfirmAnswers.Enqueue(true);
        _bench.Host.InputAnswers.Enqueue("me");
        _bench.Host.InputAnswers.Enqueue("right");
        var panel = await _bench.OpenAsync($"ftpes://127.0.0.1:{server.Port}");
        Assert.Equal($"ftpes://me@127.0.0.1:{server.Port}/", panel.Location);
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task Replacing_a_file_works_where_a_rename_does_not_replace()
    {
        await using var server = Encrypted();
        server.RefusesRenameOver = true;
        var there = _bench.RemoteFile("a.txt", "old");
        SignInAndTrust();
        var panel = await _bench.OpenAsync(Address(server));
        Assert.Equal(new OperationOutcome(1, 0, 0), await _bench.PutAsync(panel, _bench.LocalFile("a.txt", "new")));
        Assert.Equal("new", await File.ReadAllTextAsync(there, None));
        var skipped = await panel.PutFilesAsync([_bench.LocalFile("a.txt", "newer")], _ => Task.FromResult(OverwriteChoice.Skip), _bench.Progress, None);
        Assert.Equal(1, skipped.Skipped);
        Assert.Equal("new", await File.ReadAllTextAsync(there, None));
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task A_failed_upload_leaves_the_old_file_and_no_leftovers()
    {
        await using var server = Encrypted();
        server.DiskFullAfter = 10;
        var there = _bench.RemoteFile("a.txt", "old");
        SignInAndTrust();
        var panel = await _bench.OpenAsync(Address(server));
        var outcome = await _bench.PutAsync(panel, _bench.LocalFile("a.txt", new string('x', 5000)));
        Assert.Equal(1, outcome.Failed);
        Assert.True(outcome.Message!.Contains("552", StringComparison.Ordinal), outcome.Message);
        Assert.Equal("old", await File.ReadAllTextAsync(there, None));
        Assert.Equal(["a.txt"], await Bench.NamesAsync(panel));
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task Cancel_leaves_nothing_half_done_on_either_side()
    {
        await using var server = Encrypted();
        _bench.RemoteFile("big.bin", new string('x', 100_000));
        SignInAndTrust();
        var panel = await _bench.OpenAsync(Address(server));
        var row = await Bench.RowAsync(panel, "big.bin");
        foreach (var upload in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            var hold = new TaskCompletionSource();
            server.DuringTransfer = async () =>
            {
                server.DuringTransfer = () => Task.CompletedTask;
                await stop.CancelAsync();
                await hold.Task;
            };
            var work = upload
                ? panel.PutFilesAsync([_bench.LocalFile("up.bin", new string('y', 5_000_000))], _ => Task.FromResult(OverwriteChoice.Overwrite), _bench.Progress, stop.Token)
                : panel.GetFilesAsync(new TransferRequest([row], _bench.Local, false, _ => Task.FromResult(OverwriteChoice.Overwrite)), _bench.Progress, stop.Token);
            var release = Task.Delay(300, None).ContinueWith(_ => hold.TrySetResult(), TaskScheduler.Default);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
            await release;
        }

        Assert.Equal(["up.bin"], Directory.GetFiles(_bench.Local).Select(Path.GetFileName));
        Assert.Equal(["big.bin"], await Bench.NamesAsync(panel));
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task Many_files_share_as_few_connections_as_the_server_allows()
    {
        await using var server = Encrypted();
        server.MaxConnections = 2;
        for (var i = 0; i < 12; i++)
        {
            _bench.RemoteFile($"many/{i}.txt", $"text {i}");
        }

        SignInAndTrust();
        var panel = await _bench.OpenAsync(Address(server));
        var to = Path.Combine(_bench.Local, "to");
        Assert.Equal(new OperationOutcome(12, 0, 0), await _bench.GetAsync(panel, to, move: true, "many"));
        Assert.Equal("text 7", await File.ReadAllTextAsync(Path.Combine(to, "many", "7.txt"), None));
        Assert.Empty(await Bench.NamesAsync(panel)); // moved
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task Rename_delete_and_make_folder()
    {
        await using var server = Encrypted();
        _bench.RemoteFile("a.txt", "a");
        _bench.RemoteFile("b.txt", "b");
        _bench.RemoteFile("tree/one/two/c.txt", "c");
        SignInAndTrust();
        var panel = await _bench.OpenAsync(Address(server));
        await panel.MakeFolderAsync("made", None);
        await Assert.ThrowsAsync<PluginException>(() => panel.MakeFolderAsync("a/b", None));

        _bench.Host.InputAnswers.Enqueue("made");
        await _bench.RunAsync(panel, "Rename or move on the server", await Bench.RowAsync(panel, "a.txt"));
        Assert.True(File.Exists(Path.Combine(_bench.Remote, "made", "a.txt")));

        _bench.Host.InputAnswers.Enqueue("/made/a.txt");
        var row = await Bench.RowAsync(panel, "b.txt");
        await Assert.ThrowsAsync<PluginException>(() => _bench.RunAsync(panel, "Rename or move on the server", row));
        Assert.Equal("a", await File.ReadAllTextAsync(Path.Combine(_bench.Remote, "made", "a.txt"), None));

        var outcome = await panel.DeleteAsync([await Bench.RowAsync(panel, "tree"), row], _bench.Progress, None);
        Assert.Equal(new OperationOutcome(5, 0, 0), outcome);
        Assert.Equal(["made"], await Bench.NamesAsync(panel));
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task Names_in_an_old_code_page()
    {
        await using var server = Encrypted();
        server.Encoding = Encodings.Get("windows-1251");
        server.Mlsd = false;
        _bench.RemoteFile("Отчёт.txt", "x");
        var site = _bench.Plugin.Store.Save(new Site { Protocol = Protocol.FtpTls, Host = "127.0.0.1", Port = server.Port, User = "me", Encoding = "windows-1251" });
        SignInAndTrust();
        var panel = await _bench.OpenAsync(site.Address.Server);
        Assert.Equal(["Отчёт.txt"], await Bench.NamesAsync(panel));
        Assert.Equal(1, (await _bench.GetAsync(panel, Path.Combine(_bench.Local, "to"), false, "Отчёт.txt")).Succeeded);
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task Places_on_a_server()
    {
        await using var server = Encrypted();
        _bench.RemoteFile("a b/c.txt", "c");
        SignInAndTrust();
        var panel = await _bench.OpenAsync(Address(server) + "/a b/c.txt");
        Assert.Equal(Address(server) + "/a b/", panel.Location);
        Assert.Equal("c.txt", panel.InitialCursor);
        Assert.Equal(Address(server) + "/a b/x", panel.ResolveAddress("x"));
        Assert.Equal(Address(server) + "/", panel.ResolveAddress(".."));
        Assert.Equal(Address(server) + "/etc", panel.ResolveAddress("/etc/"));
        Assert.Equal(Address(server) + "/", panel.ResolveAddress("~"));

        var missing = await Assert.ThrowsAsync<PluginException>(() => _bench.OpenAsync(Address(server) + "/nowhere"));
        Assert.Contains("no such", missing.Message, StringComparison.Ordinal);

        // Up from a folder that is gone meanwhile, and up again to the list.
        Assert.True(await panel.GoUpAsync(None));
        var row = await Bench.RowAsync(panel, "a b");
        Directory.Delete(Path.Combine(_bench.Remote, "a b"), recursive: true);
        Assert.True(await panel.EnterAsync(row, None));
        await Assert.ThrowsAsync<PluginException>(() => Listing.AllAsync(panel));
        Assert.Equal(Address(server) + "/", panel.Location);
        Assert.True(await panel.GoUpAsync(None));
        Assert.Equal("ftp:", panel.Location);
        Assert.Equal(["me@127.0.0.1"], await Bench.NamesAsync(panel)); // a server opened by address is in the list
        Assert.False(await panel.GoUpAsync(None));
    }

    [Fact]
    public async Task Two_panels_share_a_connection()
    {
        await using var server = Encrypted();
        SignInAndTrust();
        var first = await _bench.OpenAsync(Address(server));
        var signIns = server.CommandsSeen().Count(c => c.StartsWith("USER", StringComparison.Ordinal));
        var second = await _bench.OpenAsync(Address(server));
        Assert.Equal(signIns, server.CommandsSeen().Count(c => c.StartsWith("USER", StringComparison.Ordinal)));
        await first.DisposeAsync();
        await Listing.AllAsync(second);
        await second.DisposeAsync();
    }
}
