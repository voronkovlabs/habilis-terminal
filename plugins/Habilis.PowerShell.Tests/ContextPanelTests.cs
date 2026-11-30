using System.Diagnostics;
using Habilis.Aws.Tests;
using HabilisTerminal.Plugins;

namespace Habilis.PowerShell.Tests;

/// <summary>
/// Issue #428: the panel over a console. The fake console runs each script in a fresh pwsh after a session set-up, as
/// the integration script and a user's commands would have left it.
/// </summary>
public class ContextPanelTests
{
    private const string Session = """
        $global:__Habi = [pscustomobject]@{ Start = [pscustomobject]@{
            Variables   = [System.Collections.Generic.HashSet[string]]::new([string[]] (Get-Variable -Scope Global).Name, [System.StringComparer]::OrdinalIgnoreCase)
            Functions   = [System.Collections.Generic.HashSet[string]]::new([string[]] (Get-ChildItem function:).Name, [System.StringComparer]::OrdinalIgnoreCase)
            Aliases     = [System.Collections.Generic.HashSet[string]]::new([string[]] (Get-ChildItem alias:).Name, [System.StringComparer]::OrdinalIgnoreCase)
            Environment = [System.Environment]::GetEnvironmentVariables() } }
        $global:order = [pscustomobject]@{ Id = 7; Lines = @('tea', 'bread'); Meta = @{ 'it''s' = 'quoted' } }
        $global:count = 3
        function global:Get-Order { $order }
        Set-Alias -Name go -Value Get-Order -Scope Global
        $env:HABI_TEST_CHANGED = 'yes'
        """;

    [Fact]
    public async Task The_top_lists_the_five_folders_without_asking_the_console()
    {
        var console = new PwshConsole(Session);
        await using var panel = new ContextPanel(new FakeHost(), console, null);

        var names = (await Listing.AllAsync(panel)).Select(e => e.Name).ToList();

        Assert.Equal(["Variables", "Functions", "Aliases", "Modules", "Environment"], names);
        Assert.Equal(0, console.Calls);
        Assert.False(panel.ShowsParent);
    }

    [Fact]
    public async Task Variables_show_the_users_own_with_the_start_apart()
    {
        await using var panel = new ContextPanel(new FakeHost(), new PwshConsole(Session), ContextCategory.Variables);

        var entries = await Listing.AllAsync(panel);
        var order = Assert.Single(entries, e => e.Name == "order");
        var count = Assert.Single(entries, e => e.Name == "count");

        Assert.True(order.IsFolder);
        Assert.Equal("PSCustomObject", order.Cells![ContextPanel.TypeKey].Text);
        Assert.False(count.IsFolder);
        Assert.Equal("3", count.Cells![ContextPanel.ValueKey].Text);
        Assert.DoesNotContain(entries, e => e.Name is "PSHOME" or "__Habi");
        Assert.Contains(entries, e => e.Name == ContextLocation.StartFolder && e.IsFolder);

        Assert.True(await panel.EnterAsync(entries.First(e => e.Name == ContextLocation.StartFolder), TestContext.Current.CancellationToken));
        Assert.Contains(await Listing.AllAsync(panel), e => e.Name == "PSHOME");
        Assert.Equal("psctx:variables/(at start)", panel.Location);
    }

    [Fact]
    public async Task Enter_goes_into_objects_lists_and_dictionaries_and_back()
    {
        await using var panel = new ContextPanel(new FakeHost(), new PwshConsole(Session), ContextCategory.Variables);
        var ct = TestContext.Current.CancellationToken;

        Assert.True(await panel.EnterAsync((await Listing.AllAsync(panel, ct)).First(e => e.Name == "order"), ct));
        var properties = await Listing.AllAsync(panel, ct);
        Assert.Equal(["Id", "Lines", "Meta"], properties.Select(e => e.Name));

        Assert.True(await panel.EnterAsync(properties.First(e => e.Name == "Lines"), ct));
        var lines = await Listing.AllAsync(panel, ct);
        Assert.Equal(["[0]", "[1]"], lines.Select(e => e.Name));
        Assert.Equal("'bread'", lines[1].Cells![ContextPanel.ValueKey].Text);
        Assert.Equal("PowerShell · Variables · $order.Lines", panel.Title);
        Assert.Equal("psctx:variables/order/Lines", panel.Location);

        Assert.True(await panel.GoUpAsync(ct));
        Assert.True(await panel.EnterAsync((await Listing.AllAsync(panel, ct)).First(e => e.Name == "Meta"), ct));
        var meta = Assert.Single(await Listing.AllAsync(panel, ct));
        Assert.Equal("['it's']", meta.Name);
        Assert.Equal("'quoted'", meta.Cells![ContextPanel.ValueKey].Text);

        Assert.True(await panel.GoUpAsync(ct));
        Assert.True(await panel.GoUpAsync(ct));
        Assert.True(await panel.GoUpAsync(ct));
        Assert.Equal("psctx:", panel.Location);
        Assert.False(await panel.GoUpAsync(ct));
    }

    [Fact]
    public async Task F3_shows_a_whole_value_and_a_functions_text()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var variables = new ContextPanel(new FakeHost(), new PwshConsole(Session), ContextCategory.Variables);
        var order = (await Listing.AllAsync(variables, ct)).First(e => e.Name == "order");
        var view = await variables.ViewAsync(order, ct);

        Assert.Equal("$order", view?.Title);
        Assert.Contains("Lines", view?.Text, StringComparison.Ordinal);
        Assert.Contains("bread", view?.Text, StringComparison.Ordinal);

        await using var functions = new ContextPanel(new FakeHost(), new PwshConsole(Session), ContextCategory.Functions);
        var listed = await Listing.AllAsync(functions, ct);
        var function = Assert.Single(listed, e => e.Name == "Get-Order");
        Assert.DoesNotContain(listed, e => e.Name.Contains("-Habi", StringComparison.Ordinal));
        Assert.Contains("$order", (await functions.ViewAsync(function, ct))?.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Aliases_and_the_environment_show_what_the_session_changed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var aliases = new ContextPanel(new FakeHost(), new PwshConsole(Session), ContextCategory.Aliases);
        var go = Assert.Single(await Listing.AllAsync(aliases, ct), e => e.Name == "go");
        Assert.Equal("Get-Order", go.Cells![ContextPanel.ValueKey].Text);

        await using var environment = new ContextPanel(new FakeHost(), new PwshConsole(Session), ContextCategory.Environment);
        var entries = await Listing.AllAsync(environment, ct);
        Assert.Equal(RowTone.Accent, Assert.Single(entries, e => e.Name == "HABI_TEST_CHANGED").Tone);
        Assert.Equal(RowTone.Normal, entries.First(e => e.Name.Equals("PATH", StringComparison.OrdinalIgnoreCase)).Tone);
    }

    [Fact]
    public async Task F8_removes_from_the_session_and_not_from_inside_a_value()
    {
        var ct = TestContext.Current.CancellationToken;
        var console = new PwshConsole(Session);
        await using var panel = new ContextPanel(new FakeHost(), console, ContextCategory.Variables);
        var count = (await Listing.AllAsync(panel, ct)).First(e => e.Name == "count");

        var outcome = await panel.DeleteAsync([count], new FakeProgress(), ct);

        Assert.Equal(1, outcome.Succeeded);
        Assert.Contains("Remove-HabiItem", console.LastScript, StringComparison.Ordinal);

        Assert.True(await panel.EnterAsync((await Listing.AllAsync(panel, ct)).First(e => e.Name == "order"), ct));
        await Assert.ThrowsAsync<PluginException>(() => panel.DeleteAsync([new PanelEntry("Id")], new FakeProgress(), ct));
    }

    [Fact]
    public async Task A_finished_command_lists_the_panel_again()
    {
        var host = new FakeHost();
        var console = new PwshConsole(Session);
        var panel = new ContextPanel(host, console, ContextCategory.Variables);

        console.RaiseChanged();
        await panel.DisposeAsync();
        console.RaiseChanged();

        Assert.Equal([panel], host.Refreshed);
    }

    [Fact]
    public void The_address_ends_with_the_row_going_up_returns_to()
    {
        // As the host reads it after going up (PluginLocations.NamesAfterUp): after the last separator, unescaped.
        static string LastName(string location) => Uri.UnescapeDataString(location[(location.LastIndexOfAny(['/', '\\', ':']) + 1)..]);
        var location = new ContextLocation { Category = ContextCategory.Variables, Variable = "map" };
        location.Path.Add(("['a/b:c']", new System.Text.Json.Nodes.JsonObject()));

        Assert.Equal("['a/b:c']", LastName(location.Address));
        location.Path.Clear();
        Assert.Equal("map", LastName(location.Address));
        location.Variable = null;
        location.Start = true;
        Assert.Equal(ContextLocation.StartFolder, LastName(location.Address));
        location.Start = false;
        Assert.Equal("variables", LastName(location.Address));
    }

    [Fact]
    public void Addresses_open_their_folder()
    {
        Assert.Equal(ContextCategory.Environment, ContextLocation.CategoryOf("psctx:environment"));
        Assert.Equal(ContextCategory.Variables, ContextLocation.CategoryOf("psctx:Variables/(at start)/order/Lines"));
        Assert.Null(ContextLocation.CategoryOf("psctx:"));
        Assert.Null(ContextLocation.CategoryOf("psctx:nothing"));
    }

    /// <summary>A console that runs each script in a new pwsh after <paramref name="session"/>.</summary>
    private sealed class PwshConsole(string session) : IPluginConsole
    {
        public int Calls { get; private set; }

        public string LastScript { get; private set; } = string.Empty;

        public bool IsAvailable => true;

        public bool IsIdle => true;

        public event EventHandler? Changed;

        public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

        public async Task<string> EvaluateAsync(string script, CancellationToken cancellationToken)
        {
            Calls++;
            LastScript = script;
            var folder = Path.Combine(Path.GetTempPath(), "habi-tests", "psctx-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var file = Path.Combine(folder, "run.ps1");
                await File.WriteAllTextAsync(file, session + "\n& {\n" + script + "\n}\n", new System.Text.UTF8Encoding(true), cancellationToken);
                var start = new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-File", file])
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    WorkingDirectory = folder,
                };
                using var process = Process.Start(start)!;
                var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
                var error = await process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0 || error.Length > 0)
                {
                    throw new PluginException(error.Trim());
                }

                return output.Trim();
            }
            finally
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }
}
