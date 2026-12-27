using Habilis.Aws.Tests;
using HabilisTerminal.Plugins;

namespace Habilis.Network.Tests;

public sealed class NetworkTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Theory]
    [InlineData("net:", null, null)]
    [InlineData(@"net:\\nas", "nas", null)]
    [InlineData("net:nas", "nas", null)]
    [InlineData("NET://nas/media", "nas", "media")]
    [InlineData(@"\\nas\", "nas", null)]
    [InlineData(@"\\192.168.1.5\c$\x", "192.168.1.5", "c$")]
    public void Addresses_are_read(string text, string? server, string? share) =>
        Assert.Equal(new NetworkAddress(server, share), NetworkAddress.Parse(text));

    [Theory]
    [InlineData(@"\\?\C:\x")]
    [InlineData(@"\\.\pipe")]
    [InlineData("net:my nas")]
    public void Names_no_computer_can_have_are_refused(string text) => Assert.Null(NetworkAddress.Parse(text));

    [Fact]
    public void The_plugin_takes_a_computer_and_leaves_folders_to_the_host()
    {
        var plugin = new NetworkPlugin();
        Assert.True(plugin.HandlesAddress(@"\\nas"));
        Assert.True(plugin.HandlesAddress("//nas/"));
        Assert.False(plugin.HandlesAddress(@"\\nas\media"));
        Assert.False(plugin.HandlesAddress("nas"));
        Assert.Equal(@"net:\\nas\media", plugin.ParentAddress(@"\\nas\media"));
        Assert.Null(plugin.ParentAddress(@"\\nas"));
    }

    [Fact]
    public async Task Computers_come_from_the_network_the_drives_and_the_users_list()
    {
        var (plugin, host, network) = New();
        network.Found = ["NAS", "OFFICE"];
        network.Mapped.Add(new("Z:", @"\\nas\media"));
        plugin.Remember("nas");
        plugin.Remember("lab");
        var panel = await OpenAsync(plugin, "net:");
        await Listing.AllAsync(panel);
        await WaitAsync(() => host.Refreshed.Count == 1);

        var rows = await Listing.AllAsync(panel);
        Assert.Equal(["NAS=Network, Drive Z:, Added", "OFFICE=Network", "lab=Added"], rows.Select(r => $"{r.Name}={r.Cells![NetworkPanel.FoundKey].Text}"));
        Assert.Single(host.Refreshed); // the listing after the search does not start another
        Assert.Equal(1, network.Searches);
    }

    [Fact]
    public async Task The_list_does_not_wait_for_the_search()
    {
        var (plugin, host, network) = New();
        using var gate = new ManualResetEventSlim();
        network.BeforeDiscover = () => gate.Wait(TimeSpan.FromSeconds(20));
        network.Found = ["NAS"];
        plugin.Remember("lab");
        var panel = await OpenAsync(plugin, "net:");

        Assert.Equal(["lab"], (await Listing.AllAsync(panel)).Select(r => r.Name));
        gate.Set();
        await WaitAsync(() => host.Refreshed.Count == 1);
        Assert.Equal(["NAS", "lab"], (await Listing.AllAsync(panel)).Select(r => r.Name));
    }

    [Fact]
    public async Task Ctrl_R_searches_again_at_once_and_drops_what_is_gone()
    {
        var (plugin, host, network) = New();
        network.Found = ["NAS", "OFFICE"];
        var panel = await OpenAsync(plugin, "net:");
        await Listing.AllAsync(panel);
        await WaitAsync(() => host.Refreshed.Count == 1);
        await Listing.AllAsync(panel);
        Assert.Equal(1, network.Searches); // an ordinary listing right after a search does not repeat it

        using var gate = new ManualResetEventSlim();
        network.BeforeDiscover = () => gate.Wait(TimeSpan.FromSeconds(20));
        network.Found = ["LAPTOP", "NAS"];
        network.Early = "LAPTOP";
        plugin.KeyRepeat = TimeSpan.FromMinutes(1);
        host.Messages.Clear();
        await Run(panel, "Ctrl+R", null);
        await WaitAsync(() => host.Refreshed.Count == 2);
        Assert.Equal(["LAPTOP", "NAS", "OFFICE"], (await Listing.AllAsync(panel)).Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.Contains(host.Messages, m => m.Message.Contains("Looking", StringComparison.Ordinal));
        await Run(panel, "Ctrl+R", null); // the key held down is one request
        Assert.Equal(2, network.Searches);

        gate.Set();
        await WaitAsync(() => host.Refreshed.Count == 3);
        host.Messages.Clear();
        Assert.Equal(["LAPTOP", "NAS"], (await Listing.AllAsync(panel)).Select(r => r.Name));
        Assert.Empty(host.Messages);
        Assert.Equal(2, network.Searches);
    }

    [Theory]
    [InlineData("NAS/Workgroup:HOME", "NAS")]
    [InlineData("OFFICE/Domain:CORP", "OFFICE")]
    [InlineData(@"LAPTOP\NotJoined", "LAPTOP")]
    [InlineData("a printer", null)]
    [InlineData("", null)]
    public void A_computer_names_itself(string description, string? name) => Assert.Equal(name, DeviceSearch.NameOf(description));

    [Fact]
    public async Task A_failed_search_leaves_a_hint_only_when_there_is_nothing_to_show()
    {
        var (plugin, host, network) = New();
        network.BeforeDiscover = () => throw new InvalidOperationException("no shell");
        plugin.Remember("lab");
        var panel = await OpenAsync(plugin, "net:");
        await Listing.AllAsync(panel);
        await WaitAsync(() => host.Refreshed.Count == 1);
        Assert.Equal(["lab"], (await Listing.AllAsync(panel)).Select(r => r.Name));
        Assert.DoesNotContain(host.Messages, m => m.Message.Contains("F7", StringComparison.Ordinal));
        Assert.Contains(panel.Info, line => line.Value.Contains("no computers", StringComparison.Ordinal));

        plugin.Forget("lab");
        Assert.Empty(await Listing.AllAsync(panel));
        Assert.Contains(host.Messages, m => m.Message.Contains("F7", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Shares_open_as_folders_and_hidden_ones_show_on_request()
    {
        var (plugin, _, network) = New();
        network.Mapped.Add(new("Z:", @"\\NAS\Media"));
        var panel = await OpenAsync(plugin, @"\\nas");
        Assert.Equal(@"net:\\nas", panel.Location);
        var rows = await Listing.AllAsync(panel);
        Assert.Equal(["media", "photos"], rows.Select(r => r.Name));
        Assert.Equal("Z:", rows[0].Cells![NetworkPanel.DriveKey].Text);
        Assert.Equal(@"\\nas\media", await panel.FolderOfAsync(rows[0], None));
        Assert.Equal([@"\\nas\media"], network.Connections);

        await Run(panel, "Ctrl+H", null);
        Assert.Equal(["media", "photos", "C$"], (await Listing.AllAsync(panel)).Select(r => r.Name));

        Assert.True(await panel.GoUpAsync(None));
        Assert.Equal("net:", panel.Location);
        Assert.False(await panel.GoUpAsync(None));
        Assert.Equal(["nas"], plugin.Saved()); // a computer named once is listed from then on
    }

    [Fact]
    public async Task Up_from_a_share_puts_the_cursor_on_it_even_when_it_is_hidden()
    {
        var (plugin, _, _) = New();
        var panel = await OpenAsync(plugin, plugin.ParentAddress(@"\\nas\C$")!);
        Assert.Equal("C$", panel.InitialCursor);
        Assert.Contains(await Listing.AllAsync(panel), r => r.Name == "C$");
    }

    [Fact]
    public async Task A_computer_that_does_not_answer_is_said_plainly_and_not_remembered()
    {
        var (plugin, _, network) = New();
        network.SharesError = new NetworkException(53, "nas does not answer.");
        var error = await Assert.ThrowsAsync<PluginException>(() => OpenAsync(plugin, @"\\nas"));
        Assert.Equal("nas does not answer.", error.Message);
        Assert.Empty(plugin.Saved());
    }

    [Fact]
    public async Task A_computer_that_wants_a_user_asks_until_the_password_fits()
    {
        var (plugin, host, network) = New();
        network.Password = "right";
        host.InputAnswers.Enqueue("me");
        host.InputAnswers.Enqueue("wrong");
        host.InputAnswers.Enqueue(@"CORP\me");
        host.InputAnswers.Enqueue("right");
        host.ConfirmAnswers.Enqueue(true);
        var panel = await OpenAsync(plugin, @"\\nas");
        Assert.NotEmpty(await Listing.AllAsync(panel));
        Assert.Equal([@"\\nas\IPC$ as nas\me", @"\\nas\IPC$ as CORP\me"], network.Connections);
        Assert.Equal([@"nas CORP\me"], network.SavedPasswords);
        Assert.DoesNotContain("right", host.Load().ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Giving_up_the_sign_in_shows_why_it_was_asked()
    {
        var (plugin, _, network) = New();
        network.Password = "right";
        var error = await Assert.ThrowsAsync<PluginException>(() => OpenAsync(plugin, @"\\nas"));
        Assert.Contains("denied", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_share_gets_a_letter_and_loses_it()
    {
        var (plugin, host, network) = New();
        var panel = await OpenAsync(plugin, @"\\nas");
        host.EditForm = _ => true;
        await Run(panel, "F5", (await Listing.AllAsync(panel))[0]);
        Assert.Equal([new MappedDrive("Y:", @"\\nas\media")], network.Mapped);

        var row = (await Listing.AllAsync(panel))[0];
        Assert.Equal("Y:", row.Cells![NetworkPanel.DriveKey].Text);
        await Run(panel, "F8", row); // not confirmed
        Assert.Single(network.Mapped);
        host.ConfirmAnswers.Enqueue(true);
        await Run(panel, "F8", row);
        Assert.Empty(network.Mapped);
    }

    [Fact]
    public async Task Computers_are_added_and_removed_by_hand()
    {
        var (plugin, host, _) = New();
        var panel = await OpenAsync(plugin, "net:");
        host.InputAnswers.Enqueue(@"\\lab\x");
        await Run(panel, "F7", null);
        Assert.Equal(["lab"], plugin.Saved());
        host.ConfirmAnswers.Enqueue(true);
        await Run(panel, "F8", (await Listing.AllAsync(panel)).Single(r => r.Name == "lab"));
        Assert.Empty(plugin.Saved());
        host.InputAnswers.Enqueue("not a name");
        await Assert.ThrowsAsync<PluginException>(() => Run(panel, "F7", null));
    }

    [Fact]
    public async Task Cd_in_the_console_goes_on_from_the_panels_place()
    {
        var (plugin, _, _) = New();
        var root = await OpenAsync(plugin, "net:");
        Assert.Equal(@"net:\\nas", root.ResolveAddress("nas"));
        Assert.Null(root.ResolveAddress(".."));
        var panel = await OpenAsync(plugin, @"\\nas");
        Assert.Equal(@"\\nas\media\films", panel.ResolveAddress("media/films"));
        Assert.Equal("net:", panel.ResolveAddress(".."));
    }

    [Fact]
    public async Task Windows_lists_the_shares_of_this_computer()
    {
        // The administrative shares are always there; without the Server service there is nothing to ask.
        IReadOnlyList<Share> shares;
        try
        {
            shares = await Task.Run(() => new WindowsNetwork().Shares("localhost"));
        }
        catch (NetworkException ex)
        {
            Assert.Skip($"The Server service does not answer: {ex.Message}");
            return;
        }

        Assert.DoesNotContain(shares, s => s.Name == "IPC$");
        Assert.All(shares.Where(s => s.Name.EndsWith('$')), s => Assert.True(s.Hidden));
        _ = new WindowsNetwork().Drives();
        Assert.DoesNotContain("C:", new WindowsNetwork().FreeLetters());
    }

    /// <summary>A real share needs administrator rights and changes the computer, so only a CI machine makes one.</summary>
    [Fact]
    public async Task A_real_share_opens_and_takes_a_drive_letter()
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Assert.Skip("Makes a network share: on CI only.");
        }

        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "habi-tests", "network-" + Guid.NewGuid().ToString("N"))).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "shared");
        const string Name = "habi-test";
        Assert.Equal(0, await NetAsync("share", $"{Name}={folder}", "/GRANT:Everyone,READ", "/REMARK:A test"));
        try
        {
            var host = new FakeHost { EditForm = _ => true };
            var plugin = new NetworkPlugin();
            plugin.Initialize(host);
            var panel = await OpenAsync(plugin, @"\\localhost");
            var row = Assert.Single(await Listing.AllAsync(panel), r => r.Name == Name);
            Assert.Equal("A test", row.Cells![NetworkPanel.CommentKey].Text);
            Assert.True(File.Exists(Path.Combine((await panel.FolderOfAsync(row, None))!, "a.txt")));

            await Run(panel, "F5", row);
            row = (await Listing.AllAsync(panel)).Single(r => r.Name == Name);
            var letter = row.Cells![NetworkPanel.DriveKey].Text;
            Assert.Matches("^[D-Z]:$", letter);
            Assert.True(File.Exists(letter + @"\a.txt"));
            host.ConfirmAnswers.Enqueue(true);
            await Run(panel, "F8", row);
            Assert.False(Directory.Exists(letter + @"\"));

            var refused = Assert.Throws<NetworkException>(() => new WindowsNetwork().Connect($@"\\127.0.0.1\{Name}", user: "no-such-user", password: "wrong"));
            Assert.True(refused.NeedsSignIn, $"{refused.Code}: {refused.Message}");
            Assert.Equal(53, Assert.Throws<NetworkException>(() => new WindowsNetwork().Shares("no-such-pc-496")).Code);
        }
        finally
        {
            await NetAsync("share", Name, "/delete", "/y");
            Directory.Delete(folder, recursive: true);
        }
    }

    private static async Task<int> NetAsync(params string[] arguments)
    {
        using var process = System.Diagnostics.Process.Start("net", arguments);
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    [Fact]
    public async Task Windows_discovery_answers_without_failing()
    {
        // What it finds depends on the network; here only that the calls into the shell work.
        var found = await Task.Run(() => new WindowsNetwork().Discover(_ => { })).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.All(found, name => Assert.True(NetworkAddress.IsServerName(name)));
    }

    private static (NetworkPlugin Plugin, FakeHost Host, FakeNetwork Network) New()
    {
        var host = new FakeHost();
        var network = new FakeNetwork();
        var plugin = new NetworkPlugin { Network = network };
        plugin.Initialize(host);
        return (plugin, host, network);
    }

    private static async Task<NetworkPanel> OpenAsync(NetworkPlugin plugin, string address) =>
        Assert.IsType<NetworkPanel>(await plugin.OpenAddressAsync(address, None));

    private static Task Run(NetworkPanel panel, string key, PanelEntry? current) =>
        panel.Commands.Single(c => c.Key == key).Run(new PanelCommandContext(current, current is null ? [] : [current], new FakeProgress(), None));

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(done());
    }

    private sealed class FakeNetwork : INetwork
    {
        public IReadOnlyList<string> Found { get; set; } = [];

        public List<MappedDrive> Mapped { get; } = [];

        public List<string> Connections { get; } = [];

        public List<string> SavedPasswords { get; } = [];

        public NetworkException? SharesError { get; set; }

        public string? Password { get; set; }

        public Action? BeforeDiscover { get; set; }

        public int Searches { get; private set; }

        /// <summary>A computer that answers before the search ends.</summary>
        public string? Early { get; set; }

        public IReadOnlyList<string> Discover(Action<string> found)
        {
            Searches++;
            if (Early is not null)
            {
                found(Early);
            }

            BeforeDiscover?.Invoke();
            return Found;
        }

        public IReadOnlyList<Share> Shares(string server) =>
            SharesError is not null ? throw SharesError
            : Password is not null ? throw new NetworkException(5, $"{server}: access denied.")
            : [new("media", "Films", false), new("photos", "", false), new("C$", "Default share", true)];

        public IReadOnlyList<MappedDrive> Drives() => [.. Mapped];

        public IReadOnlyList<string> FreeLetters() => ["Y:", "X:"];

        public void Connect(string remote, string? letter = null, bool atSignIn = false, string? user = null, string? password = null)
        {
            Connections.Add(user is null ? remote : $"{remote} as {user}");
            if (Password is not null && password != Password)
            {
                throw new NetworkException(1326, "wrong user name or password.");
            }

            Password = null;
            if (letter is not null)
            {
                Mapped.Add(new(letter, remote));
            }
        }

        public void Disconnect(string letter) => Mapped.RemoveAll(d => d.Letter == letter);

        public void SavePassword(string server, string user, string password) => SavedPasswords.Add($"{server} {user}");
    }
}
