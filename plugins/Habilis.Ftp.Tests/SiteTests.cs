using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Habilis.Aws.Tests;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp.Tests;

public sealed class SiteTests : IDisposable
{
    private readonly Bench _bench = new();

    public void Dispose() => _bench.Dispose();

    [Theory]
    [InlineData("sftp://me@host:2222/a b/", "sftp://me@host:2222/a b")]
    [InlineData("SFTP:me@host", "sftp://me@host")]
    [InlineData("ftp://host/x/../y//z", "ftp://host/y/z")]
    [InlineData("ftps://host:990/", "ftps://host/")]
    [InlineData("sftp://a%40b.com@host/100%25", "sftp://a%40b.com@host/100%25")]
    [InlineData("sftp://[::1]:22/", "sftp://[::1]/")]
    [InlineData("sftp:", "ftp:")]
    public void Addresses_are_read_and_written(string text, string expected)
    {
        var address = ServerAddress.Parse(text, out var password)!;
        Assert.Null(password);
        Assert.Equal(expected, address.Text);
        Assert.Equal(address.Text, ServerAddress.Parse(address.Text, out _)!.Text);
    }

    [Theory]
    [InlineData("http://host/")]
    [InlineData("sftp://host:99999/")]
    [InlineData("sftp://-oProxyCommand=x/")]
    [InlineData("sftp://me@/")]
    public void Other_things_are_not(string text) => Assert.Null(ServerAddress.Parse(text, out _));

    [Fact]
    public void A_password_in_an_address_is_taken_out_of_it()
    {
        var address = ServerAddress.Parse("ftp://me:se%2Fcret@host/", out var password)!;
        Assert.Equal("se/cret", password);
        Assert.Equal("ftp://me@host/", address.Text);
    }

    [Fact]
    public async Task Connections_are_added_edited_and_deleted_with_their_password()
    {
        var panel = await _bench.OpenAsync("ftp:");
        Assert.Empty(await Listing.AllAsync(panel));
        Assert.Contains("Shift+F4", _bench.Host.Messages[^1].Message, StringComparison.Ordinal);
        _bench.Host.EditForm = form =>
        {
            Assert.NotNull(form.Validate!(form)); // no server yet
            form.Field<TextField>("host").Value = "nas";
            form.Field<TextField>("user").Value = "me";
            return form.Validate(form) is null;
        };
        await _bench.RunAsync(panel, "New connection", null);
        await _bench.RunAsync(panel, "New connection", null);
        Assert.Equal(["me@nas", "me@nas (2)"], await Bench.NamesAsync(panel));

        _bench.Host.EditForm = form =>
        {
            form.Field<TextField>("name").Value = "Home";
            form.Field<NumberField>("port").Value = 2222;
            return true;
        };
        var row = await Bench.RowAsync(panel, "me@nas (2)");
        await _bench.RunAsync(panel, "Edit the connection", row);
        row = await Bench.RowAsync(panel, "Home");
        Assert.Equal("sftp://me@nas:2222", row.Cells![FtpPanel.AddressKey].Text);
        Assert.Equal("sftp://me@nas:2222", panel.ResolveAddress("home"));

        _bench.Secrets.Saved["sftp://me@nas:2222"] = "x";
        await panel.DeleteAsync([row], _bench.Progress, CancellationToken.None);
        Assert.Empty(_bench.Secrets.Saved);
        Assert.Equal(["me@nas"], await Bench.NamesAsync(panel));
    }

    [Fact]
    public void A_connection_is_kept_whole_and_a_broken_one_is_left_out()
    {
        var site = new Site
        {
            Name = "One", Protocol = Protocol.FtpTls, Host = "h", Port = 2121, User = "u", SignIn = SignIn.KeyFile, KeyFile = "k.pfx",
            Folder = "/x", Active = true, Encoding = "windows-1251", Parallel = 5,
        };
        _bench.Plugin.Store.Save(site);
        _bench.Plugin.Store.Save(new Site { Host = "plain" });
        var root = _bench.Host.Load();
        root["sites"]!.AsArray().Insert(0, new System.Text.Json.Nodes.JsonObject { ["protocol"] = "Gopher", ["host"] = 5 });
        _bench.Host.Save(root);
        Assert.Equal([site, new Site { Name = "plain", Host = "plain" }], _bench.Plugin.Store.Sites());
    }

    [Fact]
    public void The_ssh_config_gives_what_is_not_said()
    {
        File.WriteAllText(Path.Combine(_bench.Ssh, "config"), """
            # mine
            Host web
              HostName web.example.com
              User=deploy
              IdentityFile "~/.ssh/web key"
            Host *.lan !bad.lan
              Port 2200
            Match all
              User nobody
            Host *
              User everyone
            """);
        var web = SshHost.Read(_bench.Ssh, "web");
        Assert.Equal(("web.example.com", 0, "deploy"), (web.HostName, web.Port, web.User));
        Assert.Equal(["~/.ssh/web key"], web.IdentityFiles);
        Assert.Equal((2200, "everyone"), (SshHost.Read(_bench.Ssh, "a.lan").Port, SshHost.Read(_bench.Ssh, "a.lan").User));
        Assert.Equal(0, SshHost.Read(_bench.Ssh, "bad.lan").Port);
        Assert.Null(SshHost.Read(Path.Combine(_bench.Ssh, "none"), "web").User);
    }

    [Fact]
    public void Known_hosts_are_found_plain_hashed_and_revoked()
    {
        var salt = RandomNumberGenerator.GetBytes(20);
        var hash = HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes("[secret]:2222"));
        File.WriteAllText(Path.Combine(_bench.Ssh, "known_hosts"), $"""
            nas,192.168.1.5 ssh-ed25519 AAAA1 comment
            [nas]:2222 ssh-ed25519 AAAA2
            |1|{Convert.ToBase64String(salt)}|{Convert.ToBase64String(hash)} ssh-rsa AAAA3
            @revoked nas ssh-rsa AAAA4
            @cert-authority nas ssh-rsa AAAA5
            """);
        Assert.Equal([new("ssh-ed25519", "AAAA1", false), new("ssh-rsa", "AAAA4", true)], SshFiles.KnownKeys(_bench.Ssh, "nas"));
        Assert.Equal([new("ssh-ed25519", "AAAA2", false)], SshFiles.KnownKeys(_bench.Ssh, SshFiles.ServerName("nas", 2222)));
        Assert.Equal([new("ssh-rsa", "AAAA3", false)], SshFiles.KnownKeys(_bench.Ssh, "[secret]:2222"));
    }

    [Fact]
    public void The_agent_gives_its_keys_and_signs()
    {
        var blob = Strings("ssh-rsa", "key");
        byte[] Reply(byte[] request) => request[0] == 11
            ? [12, 0, 0, 0, 1, .. Strings(blob, "comment"u8.ToArray())]
            : [14, .. Strings((byte[])[.. "signed "u8, .. request[^4..]])];
        var agent = new SshAgent(() => new FakeAgentStream(Reply));
        var key = Assert.Single(agent.Keys());
        Assert.Equal(["rsa-sha2-512", "rsa-sha2-256"], key.HostKeyAlgorithms.Select(a => a.Name));
        Assert.Equal([.. "signed "u8, 0, 0, 0, 4], key.HostKeyAlgorithms.First().Sign([1, 2]));
        Assert.Empty(new SshAgent(() => null).Keys());
        Assert.Empty(new SshAgent(() => throw new IOException()).Keys());
        Assert.Empty(new SshAgent(() => new FakeAgentStream(_ => [12, 0, 0, 0, 9])).Keys());
    }

    [Theory]
    [InlineData("755", "rwxr-xr-x")]
    [InlineData("4640", "rwSr-----")]
    [InlineData("1777", "rwxrwxrwt")]
    public void Permissions_are_shown_as_ls_does(string octal, string text) => Assert.Equal(text, FtpPanel.ModeText(Convert.ToInt32(octal, 8)));

    [Fact]
    public void Windows_keeps_a_password()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows Credential Manager.");
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var store = new CredentialManagerStore();
        var name = "test-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Null(store.Read(name));
            store.Write(name, "me", "пароль 1");
            Assert.Equal("пароль 1", store.Read(name));
        }
        finally
        {
            store.Delete(name);
        }

        Assert.Null(store.Read(name));
    }

    private static byte[] Strings(params object[] values)
    {
        var all = new List<byte>();
        foreach (var value in values)
        {
            var bytes = value as byte[] ?? Encoding.ASCII.GetBytes((string)value);
            var length = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
            all.AddRange([.. length, .. bytes]);
        }

        return [.. all];
    }

    /// <summary>Answers a request once it is whole.</summary>
    private sealed class FakeAgentStream(Func<byte[], byte[]> reply) : MemoryStream
    {
        private MemoryStream? _answer;

        public override int Read(Span<byte> buffer) => Answer().Read(buffer);

        public override int Read(byte[] buffer, int offset, int count) => Answer().Read(buffer, offset, count);

        private MemoryStream Answer() => _answer ??= new MemoryStream(Strings(reply(ToArray()[4..])));
    }
}
