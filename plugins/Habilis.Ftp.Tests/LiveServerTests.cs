using System.Security.Cryptography;
using Habilis.Aws.Tests;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp.Tests;

/// <summary>Real OpenSSH, vsftpd and ProFTPD, which tools/ci/ftp-test-servers.sh sets up on GitHub. Skipped anywhere else.</summary>
[Collection("live")] // one after another: a server here allows two connections a user
public sealed class LiveServerTests : IDisposable
{
    private const string Shared = "/srv/habi";

    private static readonly CancellationToken None = CancellationToken.None;

    private readonly Bench _bench = new();
    private readonly string _keys = Environment.GetEnvironmentVariable("HABI_FTP_KEYS") ?? string.Empty;

    public LiveServerTests() => Assert.SkipWhen(_keys.Length == 0, "Needs the test servers.");

    public void Dispose() => _bench.Dispose();

    [Theory]
    [InlineData("sftp://habi@127.0.0.1:2201", "/srv/habi")]
    [InlineData("ftp://habi@localhost:2211", "/srv/habi")] // vsftpd, TLS with session reuse
    [InlineData("ftp://habi@127.0.0.1:2221", "/srv/habi")] // ProFTPD, plain, two connections at most
    [InlineData("ftps://habi@localhost:2222", "/srv/habi")] // ProFTPD, implicit TLS
    public async Task Everything_a_panel_does(string server, string folder)
    {
        _bench.Host.InputAnswers.Enqueue("right");
        _bench.Host.ConfirmAnswers.Enqueue(true); // the key, the certificate, or no encryption
        _bench.Host.ConfirmAnswers.Enqueue(false); // save the password
        var panel = await _bench.OpenAsync(server + folder);
        await panel.MakeFolderAsync("work", None);
        Assert.True(await panel.EnterAsync(await Bench.RowAsync(panel, "work"), None));

        var big = RandomNumberGenerator.GetBytes(5_000_000);
        _bench.LocalFile("up/имя с пробелом.txt", "привет");
        _bench.LocalFile("up/.hidden", "h");
        _bench.LocalFile("up/100%25 [a] #1.txt", "odd");
        await File.WriteAllBytesAsync(Path.Combine(_bench.Local, "up", "big.bin"), big, None);
        for (var i = 0; i < 20; i++)
        {
            _bench.LocalFile($"up/many/{i}.txt", $"text {i}");
        }

        var time = new DateTime(2025, 2, 3, 4, 5, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(_bench.Local, "up", "big.bin"), time);
        var outcome = await _bench.PutAsync(panel, Path.Combine(_bench.Local, "up"));
        Assert.True(outcome == new OperationOutcome(24, 0, 0), $"{outcome} {string.Join('\n', _bench.Host.Messages.Select(m => m.Message))}");
        Assert.True(await panel.EnterAsync(await Bench.RowAsync(panel, "up"), None));
        Assert.Equal([".hidden", "100%25 [a] #1.txt", "big.bin", "many", "имя с пробелом.txt"], await Bench.NamesAsync(panel));
        var row = await Bench.RowAsync(panel, "big.bin");
        Assert.Equal(big.Length, row.Size);
        Assert.Equal(time.Date, row.Modified!.Value.Date);

        // Again, over what is there: the permissions stay.
        _bench.Host.InputAnswers.Enqueue("640");
        await _bench.RunAsync(panel, "Permissions", row);
        await File.WriteAllBytesAsync(Path.Combine(_bench.Local, "big.bin"), big[..1000], None);
        Assert.Equal(new OperationOutcome(1, 0, 0), await _bench.PutAsync(panel, Path.Combine(_bench.Local, "big.bin")));
        row = await Bench.RowAsync(panel, "big.bin");
        Assert.Equal((1000L, "rw-r-----"), (row.Size!.Value, row.Cells![FtpPanel.ModeKey].Text));
        Assert.Equal(new OperationOutcome(1, 0, 0), await _bench.PutAsync(panel, Path.Combine(_bench.Local, "up", "big.bin")));

        _bench.Host.InputAnswers.Enqueue("many/renamed.txt");
        await _bench.RunAsync(panel, "Rename or move on the server", await Bench.RowAsync(panel, "100%25 [a] #1.txt"));

        var got = Path.Combine(_bench.Local, "got");
        Assert.Equal(new OperationOutcome(24, 0, 0), await _bench.GetAsync(panel, got, false, ".hidden", "big.bin", "many", "имя с пробелом.txt"));
        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(got, "big.bin"), None));
        Assert.Equal("odd", await File.ReadAllTextAsync(Path.Combine(got, "many", "renamed.txt"), None));
        Assert.Equal("привет", await File.ReadAllTextAsync(Path.Combine(got, "имя с пробелом.txt"), None));

        Assert.True(await panel.GoUpAsync(None));
        var deleted = await panel.DeleteAsync([await Bench.RowAsync(panel, "up")], _bench.Progress, None);
        Assert.Equal((0, 26), (deleted.Failed, deleted.Succeeded));
        Assert.True(await panel.GoUpAsync(None));
        await panel.DeleteAsync([await Bench.RowAsync(panel, "work")], _bench.Progress, None);
        Assert.DoesNotContain("work", await Bench.NamesAsync(panel));

        // Closed folders say so, and the panel stays.
        var locked = await Assert.ThrowsAsync<PluginException>(() => _bench.OpenAsync(server + "/nowhere/at all"));
        Assert.Contains("no such", locked.Message, StringComparison.Ordinal);
        await panel.DisposeAsync();
    }

    [Theory]
    [InlineData("sftp://habi@127.0.0.1:2201")]
    [InlineData("ftp://habi@localhost:2211")]
    [InlineData("ftps://habi@localhost:2222")]
    public async Task Links_open_and_deleting_one_leaves_what_it_leads_to(string server)
    {
        OnTheServer();
        var name = "links-" + Guid.NewGuid().ToString("N")[..6];
        var root = Directory.CreateDirectory(Path.Combine(Shared, name));
        File.SetUnixFileMode(root.FullName, (UnixFileMode)0x1FF); // 777: the server's user works in it
        Directory.CreateDirectory(Path.Combine(root.FullName, "real"));
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "real", "a.txt"), "a", None);
        File.SetUnixFileMode(Path.Combine(root.FullName, "real", "a.txt"), (UnixFileMode)0x1B6);
        Directory.CreateSymbolicLink(Path.Combine(root.FullName, "folder"), "real");
        File.CreateSymbolicLink(Path.Combine(root.FullName, "file"), "real/a.txt");
        File.CreateSymbolicLink(Path.Combine(root.FullName, "broken"), "nowhere");
        try
        {
            _bench.Host.InputAnswers.Enqueue("right");
            _bench.Host.ConfirmAnswers.Enqueue(true);
            var panel = await _bench.OpenAsync($"{server}{Shared}/{name}");
            var folder = await Bench.RowAsync(panel, "folder");
            Assert.True(folder.IsFolder);
            Assert.False((await Bench.RowAsync(panel, "file")).IsFolder);
            var showsBroken = (await Bench.NamesAsync(panel)).Contains("broken"); // ProFTPD hides a broken link
            Assert.Equal(!server.EndsWith("2222", StringComparison.Ordinal), showsBroken);
            Assert.True(await panel.EnterAsync(folder, None));
            Assert.Equal(["a.txt"], await Bench.NamesAsync(panel));
            await panel.GoUpAsync(None);

            // Writing onto a link writes the file it leads to.
            Assert.Equal(1, (await _bench.PutAsync(panel, _bench.LocalFile("file", "written"))).Succeeded);
            Assert.Equal("written", await File.ReadAllTextAsync(Path.Combine(root.FullName, "real", "a.txt"), None));
            Assert.NotNull(new FileInfo(Path.Combine(root.FullName, "file")).LinkTarget);

            _bench.Host.InputAnswers.Enqueue("moved");
            await _bench.RunAsync(panel, "Rename or move on the server", folder);
            Assert.Equal("real", new FileInfo(Path.Combine(root.FullName, "moved")).LinkTarget);
            folder = await Bench.RowAsync(panel, "moved");
            var outcome = await panel.DeleteAsync(showsBroken ? [folder, await Bench.RowAsync(panel, "broken")] : [folder], _bench.Progress, None);
            Assert.True(outcome.Failed == 0, outcome.Message);
            Assert.Equal(["file", "real"], await Bench.NamesAsync(panel));
            Assert.True(File.Exists(Path.Combine(root.FullName, "real", "a.txt")));
            await panel.DisposeAsync();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("plain", null)]
    [InlineData("locked", "secret")]
    [InlineData("pem", null)]
    [InlineData("signed", null)] // with a certificate beside it, signed-cert.pub
    public async Task A_key_file_signs_in(string key, string? passphrase)
    {
        if (passphrase is not null)
        {
            _bench.Host.InputAnswers.Enqueue("wrong");
            _bench.Host.InputAnswers.Enqueue(passphrase);
            _bench.Host.ConfirmAnswers.Enqueue(false);
        }

        await SignsInAsync(Site(2201, SignIn.KeyFile, key), questions: passphrase is null ? 0 : 2);
    }

    [Fact]
    public async Task The_agent_signs_in()
    {
        OnTheServer();
        _bench.Plugin.Agent = SshAgent.Default;
        await SignsInAsync(Site(2201, SignIn.Agent), questions: 0);
    }

    [Fact]
    public async Task Automatic_takes_a_key_from_the_ssh_folder_and_the_name_from_its_config()
    {
        File.Copy(Path.Combine(_keys, "plain"), Path.Combine(_bench.Ssh, "id_ed25519"));
        await File.WriteAllTextAsync(Path.Combine(_bench.Ssh, "config"), "Host box\n HostName 127.0.0.1\n Port 2201\n User habi\n", None);
        await SignsInAsync(new Site { Host = "box" }, questions: 0);
    }

    [Fact]
    public async Task Automatic_goes_on_to_the_password_when_no_key_fits()
    {
        File.Copy(Path.Combine(_keys, "stranger"), Path.Combine(_bench.Ssh, "id_ed25519"));
        _bench.Host.InputAnswers.Enqueue("wrong");
        _bench.Host.InputAnswers.Enqueue("right");
        await SignsInAsync(Site(2201, SignIn.Automatic), questions: 2);
    }

    [Fact]
    public async Task A_server_that_asks_its_own_questions()
    {
        _bench.Host.InputAnswers.Enqueue("right");
        await SignsInAsync(Site(2202, SignIn.Password), questions: 1);
    }

    [Fact]
    public async Task A_key_and_then_a_second_factor()
    {
        _bench.Host.InputAnswers.Enqueue("right");
        await SignsInAsync(Site(2203, SignIn.KeyFile, "plain"), questions: 1);
    }

    [Fact]
    public async Task A_key_the_server_does_not_know_and_a_cancel_are_said_plainly()
    {
        _bench.Host.ConfirmAnswers.Enqueue(true);
        var refused = await Assert.ThrowsAsync<PluginException>(() => SignsInAsync(Site(2201, SignIn.KeyFile, "stranger"), questions: 0));
        Assert.Contains("did not accept the key", refused.Message, StringComparison.Ordinal);
        var cancelled = await Assert.ThrowsAsync<PluginException>(() => SignsInAsync(Site(2203, SignIn.KeyFile, "plain"), questions: 0));
        Assert.Contains("Not signed in", cancelled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_servers_key_is_checked_every_time()
    {
        OnTheServer();
        var site = Site(2201, SignIn.KeyFile, "plain");
        await SignsInAsync(site, questions: 0);
        Assert.Contains("SHA256:", _bench.Host.Confirmations[0].Message, StringComparison.Ordinal);
        await SignsInAsync(site, questions: 0, trust: false); // known now

        // The key known_hosts has is of another type than the server would offer first: no question.
        var rsa = (await File.ReadAllTextAsync("/etc/ssh/ssh_host_rsa_key.pub", None)).Split(' ');
        await File.WriteAllTextAsync(Path.Combine(_bench.Ssh, "known_hosts"), $"[127.0.0.1]:2203 {rsa[0]} {rsa[1]}\n", None);
        _bench.Host.InputAnswers.Enqueue("right");
        await SignsInAsync(Site(2203, SignIn.KeyFile, "plain"), questions: 1, trust: false);

        // Another key than before: a stern question, and no without an answer.
        _bench.Plugin.Store.TrustHostKey("[127.0.0.1]:2201", "ssh-ed25519", "AAAA");
        var changed = await Assert.ThrowsAsync<PluginException>(() => SignsInAsync(site, questions: 0, trust: false));
        Assert.Contains("Not signed in", changed.Message, StringComparison.Ordinal);
        Assert.Contains("changed", _bench.Host.Confirmations[^1].Title, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ftp://habi@127.0.0.1:2211")]
    [InlineData("ftps://habi@127.0.0.1:2222")]
    public async Task A_strict_server_by_its_ip_address(string server)
    {
        _bench.Host.InputAnswers.Enqueue("right");
        _bench.Host.ConfirmAnswers.Enqueue(true);
        var panel = await _bench.OpenAsync(server + Shared);
        await Listing.AllAsync(panel);
        Assert.Equal(1, (await _bench.PutAsync(panel, _bench.LocalFile("by-ip.txt", "x"))).Succeeded);
        await panel.DeleteAsync([await Bench.RowAsync(panel, "by-ip.txt")], _bench.Progress, None);
        await panel.DisposeAsync();
    }

    [Fact]
    public async Task Anonymous_ftp()
    {
        var panel = await _bench.OpenAsync("ftp://127.0.0.1:2212");
        Assert.Contains("habi", await Bench.NamesAsync(panel));
        Assert.Empty(_bench.Host.Inputs);
        await panel.DisposeAsync();
    }

    /// <summary>For tests that look at the server's own files or agent.</summary>
    private static void OnTheServer() => Assert.SkipUnless(OperatingSystem.IsLinux(), "Runs beside the server only.");

    private Site Site(int port, SignIn signIn, string? key = null) =>
        new() { Host = "127.0.0.1", Port = port, User = "habi", SignIn = signIn, KeyFile = key is null ? null : Path.Combine(_keys, key) };

    private async Task SignsInAsync(Site site, int questions, bool trust = true)
    {
        var asked = _bench.Host.Inputs.Count;
        if (trust)
        {
            _bench.Host.ConfirmAnswers.Enqueue(true);
        }

        var panel = new FtpPanel(_bench.Host, _bench.Plugin);
        await panel.ConnectAsync(site, Shared, None);
        await Listing.AllAsync(panel);
        await panel.DisposeAsync();
        _bench.Host.ConfirmAnswers.Clear();
        Assert.Equal(questions, _bench.Host.Inputs.Count - asked);
    }
}
