using System.Net;
using Amazon.SimpleSystemsManagement;
using Habilis.Aws.Ssm;
using HabilisTerminal.Plugins;

namespace Habilis.Aws.Tests;

/// <summary>The Parameter Store panel (issue #448) against an in-memory Parameter Store.</summary>
public sealed class SsmTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "habi-tests", "ssm-" + Guid.NewGuid().ToString("N"));

    public SsmTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly string[] PutNames = ["url", "fresh.txt", "empty", "big", "nested"];

    private static readonly string[] TreeNames = ["/a/b/c", "/a/b/d", "/a/e", "/x"];

    private static FakeSsm Sample() => new FakeSsm()
        .Add("/app/prod/db/password", "s3cret", "SecureString")
        .Add("/app/prod/db/host", "db.local")
        .Add("/app/prod/url", "https://example.com")
        .Add("/app/dev/url", "http://localhost")
        .Add("/top", "1");

    internal static async Task<SsmPanel> OpenAsync(FakeHost host, FakeSsm api, string address)
    {
        var plugin = new SsmPlugin { Connect = _ => api, UtcNow = () => Now };
        plugin.Initialize(host);
        return (SsmPanel)(await plugin.OpenAddressAsync(address, CancellationToken.None))!;
    }

    private static Task Run(SsmPanel panel, string name, PanelEntry? current = null) =>
        panel.Commands.Single(c => c.Title == name).Run(new PanelCommandContext(current, current is null ? [] : [current], new FakeProgress(), CancellationToken.None));

    [Fact]
    public async Task A_folder_shows_subfolders_with_counts_and_its_parameters_with_values()
    {
        var api = Sample();
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1/app/prod");

        var entries = await Listing.AllAsync(panel);

        var db = Assert.Single(entries, e => e.IsFolder);
        Assert.Equal("db", db.Name);
        Assert.Equal(new FolderTag("/app/prod/db", 2), db.Tag);
        var url = Assert.Single(entries, e => !e.IsFolder);
        Assert.Equal("url", url.Name);
        Assert.Equal("https://example.com", url.Cells![SsmPanel.ValueKey].Text);
        Assert.Equal("/app/prod/url", panel.EntryAddress(url));
        Assert.Equal("ssm:prod/eu-west-1/app/prod", panel.Location);
    }

    [Fact]
    public async Task Secure_values_are_shown_decrypted_and_marked()
    {
        var panel = await OpenAsync(new FakeHost(), Sample(), "ssm:prod/eu-west-1/app/prod/db");

        var password = Assert.Single(await Listing.AllAsync(panel), e => e.Name == "password");

        Assert.Equal("s3cret", password.Cells![SsmPanel.ValueKey].Text);
        Assert.Equal(RowTone.Accent, password.Tone);
    }

    [Fact]
    public async Task Enter_and_go_up_reuse_the_first_read_and_put_the_cursor_on_the_folder_left()
    {
        var api = Sample();
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1/app");
        var entries = await Listing.AllAsync(panel);

        Assert.True(await panel.EnterAsync(entries.Single(e => e.Name == "prod"), CancellationToken.None));
        var prod = await Listing.AllAsync(panel);
        Assert.Contains(prod, e => e.Name == "url");
        Assert.True(await panel.GoUpAsync(CancellationToken.None));
        Assert.Equal("prod", panel.InitialCursor);
        Assert.Equal("/app", panel.CurrentPath);
        await Listing.AllAsync(panel);

        Assert.Single(api.Describes);
        Assert.Equal("/app", api.Describes[0].Path);
    }

    [Fact]
    public async Task Going_above_the_first_read_reads_again_and_the_root_has_no_parent()
    {
        var api = Sample();
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1/app");
        await Listing.AllAsync(panel);

        Assert.True(await panel.GoUpAsync(CancellationToken.None));
        var root = await Listing.AllAsync(panel);

        Assert.Equal(["app"], root.Where(e => e.IsFolder).Select(e => e.Name));
        Assert.Equal(["top"], root.Where(e => !e.IsFolder).Select(e => e.Name));
        Assert.Equal(2, api.Describes.Count);
        Assert.False(await panel.GoUpAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_listing_comes_in_pages()
    {
        var api = new FakeSsm { PageSize = 3 };
        for (var i = 0; i < 25; i++)
        {
            api.Add($"/many/p{i:00}", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1/many");

        var entries = await Listing.AllAsync(panel);

        Assert.Equal(25, entries.Count);
        Assert.Equal("24", entries.Single(e => e.Name == "p24").Cells![SsmPanel.ValueKey].Text);
    }

    [Fact]
    public async Task Opening_a_parameter_by_name_shows_its_folder_with_the_cursor_on_it()
    {
        var panel = await OpenAsync(new FakeHost(), Sample(), "ssm:prod/eu-west-1/app/prod/url");

        var entries = await Listing.AllAsync(panel);

        Assert.Equal("/app/prod", panel.CurrentPath);
        Assert.Equal("url", panel.InitialCursor);
        Assert.Contains(entries, e => e.Name == "url");
    }

    [Fact]
    public async Task An_arn_opens_the_folder_in_its_region_with_the_cursor_on_the_parameter()
    {
        var plugin = new SsmPlugin { Connect = _ => Sample() };
        plugin.Initialize(new FakeHost());
        const string arn = "arn:aws:ssm:eu-central-1:123456789012:parameter/app/prod/url";

        Assert.True(plugin.HandlesAddress(arn));
        Assert.False(plugin.HandlesAddress("arn:aws:sqs:eu-central-1:123456789012:queue"));
        var panel = (SsmPanel)(await plugin.OpenAddressAsync(arn, CancellationToken.None))!;

        Assert.Equal("/app/prod", panel.CurrentPath);
        Assert.Equal("url", panel.InitialCursor);
        Assert.Contains("/eu-central-1/", panel.Location, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/app/dev/url", "ssm:prod/eu-west-1/app/dev/url")]
    [InlineData("db", "ssm:prod/eu-west-1/app/prod/db")]
    [InlineData(@"db\host", "ssm:prod/eu-west-1/app/prod/db/host")]
    [InlineData("./db/", "ssm:prod/eu-west-1/app/prod/db")]
    [InlineData("../dev", "ssm:prod/eu-west-1/app/dev")]
    [InlineData("../../..", "ssm:prod/eu-west-1")]
    [InlineData("/", "ssm:prod/eu-west-1")]
    [InlineData("arn:aws:ssm:eu-central-1:123456789012:parameter/app/prod/url", "ssm:prod/eu-central-1/app/prod/url")]
    [InlineData("arn:aws:ssm:eu-central-1:123456789012:parameter/plain", "ssm:prod/eu-central-1/plain")]
    [InlineData(@"C:\temp", null)]
    [InlineData("my db", null)]
    public async Task Cd_resolves_a_path_from_the_folder_in_the_panel_profile_and_region(string typed, string? expected)
    {
        var panel = await OpenAsync(new FakeHost(), Sample(), "ssm:prod/eu-west-1/app/prod");

        Assert.Equal(expected, panel.ResolveAddress(typed));
    }

    [Theory]
    [InlineData("ssm:prod/eu-west-1/app/prod/ulr", "/app/prod", "url")]
    [InlineData("ssm:prod/eu-west-1/app/prd/x/y", "/app", "prod")]
    [InlineData("ssm:prod/eu-west-1/nope/x", "/", "top")]
    [InlineData("ssm:prod/eu-west-1/APP/prod", "/", "app")]
    public async Task A_path_that_does_not_exist_shows_the_nearest_folder_with_the_cursor_on_the_closest_name(string address, string folder, string cursor)
    {
        var host = new FakeHost();
        var panel = await OpenAsync(host, Sample(), address);

        var entries = await Listing.AllAsync(panel);

        Assert.Equal(folder, panel.CurrentPath);
        Assert.Equal(cursor, panel.InitialCursor);
        Assert.Contains(entries, e => e.Name == cursor);
        Assert.Contains(host.Messages, m => m.Title == "status" && m.Message.StartsWith("Not found: /", StringComparison.Ordinal));
        Assert.Equal(SsmLocation.Format("prod", "eu-west-1", folder, null), panel.Location);
    }

    [Fact]
    public async Task An_empty_account_stays_at_the_top_without_a_cursor()
    {
        var host = new FakeHost();
        var panel = await OpenAsync(host, new FakeSsm(), "ssm:prod/eu-west-1/app/db");

        Assert.Empty(await Listing.AllAsync(panel));

        Assert.Equal("/", panel.CurrentPath);
        Assert.Null(panel.InitialCursor);
        Assert.Single(host.Messages);
    }

    [Theory]
    [InlineData("ulr", "url")]
    [InlineData("DB", "db")]
    [InlineData("pro", "prod")]
    [InlineData("zzzzzz", "db")]
    public void The_closest_name_needs_fewest_edits_and_then_the_longest_shared_start(string wanted, string expected) =>
        Assert.Equal(expected, ParameterPaths.Closest(wanted, ["url", "db", "prod", "dev"]));

    [Theory]
    [InlineData("/a/b/c", "/a", "b")]
    [InlineData("/a/b/c", "/", "a")]
    [InlineData("/a", "/", "a")]
    public void The_next_segment_is_the_one_under_the_folder(string name, string folder, string expected) =>
        Assert.Equal(expected, ParameterPaths.NextSegment(name, folder));

    [Fact]
    public async Task Inside_versions_cd_starts_from_the_parameter_folder()
    {
        var panel = await OpenAsync(new FakeHost(), Sample(), "ssm:prod/eu-west-1/app/prod");
        var entries = await Listing.AllAsync(panel);
        Assert.True(await panel.EnterAsync(entries.Single(e => e.Name == "url"), CancellationToken.None));

        Assert.Equal("ssm:prod/eu-west-1/app/prod/db", panel.ResolveAddress("db"));
    }

    [Fact]
    public async Task A_name_without_folders_opens_the_top_with_the_cursor_on_it()
    {
        var panel = await OpenAsync(new FakeHost(), Sample().Add("plain", "p"), "ssm:prod/eu-west-1/plain");

        var entries = await Listing.AllAsync(panel);

        Assert.Equal("/", panel.CurrentPath);
        Assert.Equal("plain", panel.InitialCursor);
        Assert.Contains(entries, e => e.Name == "plain");
    }

    [Fact]
    public async Task Go_to_starts_with_the_folder_and_asks_the_host_to_open_the_typed_path()
    {
        var host = new FakeHost();
        host.InputAnswers.Enqueue("db/host");
        host.InputAnswers.Enqueue("ssm:other/us-east-1/x");
        host.InputAnswers.Enqueue(null);
        var panel = await OpenAsync(host, Sample(), "ssm:prod/eu-west-1/app/prod");
        await Listing.AllAsync(panel);

        var typed = await GoTo(panel);
        var address = await GoTo(panel);
        var cancelled = await GoTo(panel);

        Assert.Equal("/app/prod/", host.InputStarts[0]);
        Assert.Equal("ssm:prod/eu-west-1/app/prod/db/host", typed);
        Assert.Equal("ssm:other/us-east-1/x", address);
        Assert.Null(cancelled);
    }

    [Fact]
    public async Task Go_to_refuses_text_that_is_no_path()
    {
        var host = new FakeHost();
        host.InputAnswers.Enqueue("my db");
        var panel = await OpenAsync(host, Sample(), "ssm:prod/eu-west-1");

        var error = await Assert.ThrowsAsync<PluginException>(() => GoTo(panel));

        Assert.Contains("not a parameter path", error.Message, StringComparison.Ordinal);
        Assert.Equal("/", host.InputStarts[0]);
    }

    private static async Task<string?> GoTo(SsmPanel panel)
    {
        var context = new PanelCommandContext(null, [], new FakeProgress(), CancellationToken.None);
        var command = panel.Commands.Single(c => c.Title == "Go to parameter");
        Assert.Equal("Ctrl+G", command.Key);
        await command.Run(context);
        return context.AddressToOpen;
    }

    [Fact]
    public void A_location_with_a_search_reads_back_the_same()
    {
        var query = new ParameterQuery("db pass", "SecureString", "Advanced", "prod", "text", "alias/my-key");

        var text = SsmLocation.Format("prod", "eu-west-1", "/app/prod", query);
        var parsed = SsmLocation.Parse(text);

        Assert.Equal(new SsmLocation("prod", "eu-west-1", "/app/prod", query), parsed);
        Assert.Equal("ssm:prod/eu-west-1", SsmLocation.Format("prod", "eu-west-1", "/", null));
        Assert.Equal(new SsmLocation(null, null, "/", null), SsmLocation.Parse("ssm:"));
    }

    [Fact]
    public async Task A_search_finds_by_full_name_under_the_folder_only_and_up_goes_back_to_the_folder()
    {
        var api = Sample();
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1/app/prod?name=url");

        var found = await Listing.AllAsync(panel);

        Assert.Equal(["/app/prod/url"], found.Select(e => e.Name));
        Assert.Null(api.Describes[0].Path);
        Assert.Equal("url", api.Describes[0].Query!.NameContains);
        Assert.Contains("?name=url", panel.Location, StringComparison.Ordinal);

        Assert.True(await panel.GoUpAsync(CancellationToken.None));
        Assert.Null(panel.Query);
        Assert.Equal("/app/prod", panel.CurrentPath);
    }

    [Fact]
    public async Task Find_turns_the_form_into_a_search_and_any_means_no_filter()
    {
        var host = new FakeHost
        {
            EditForm = form =>
            {
                form.Field<ChoiceField>("type").Value = "SecureString";
                return true;
            },
        };
        var panel = await OpenAsync(host, Sample(), "ssm:prod/eu-west-1/app");
        await Listing.AllAsync(panel);

        await Run(panel, "Find parameters");
        var found = await Listing.AllAsync(panel);

        Assert.Equal(new ParameterQuery(Type: "SecureString"), panel.Query);
        Assert.Equal(["/app/prod/db/password"], found.Select(e => e.Name));
    }

    [Fact]
    public async Task Create_puts_a_new_parameter_with_tags_and_puts_the_cursor_on_it()
    {
        var api = Sample();
        var host = new FakeHost
        {
            EditForm = form =>
            {
                Assert.Equal("/app/prod/", form.Field<TextField>("name").Value);
                form.Field<TextField>("name").Value = "/app/prod/token";
                form.Field<TextField>("value").Value = "abc";
                form.Field<ChoiceField>("type").Value = "SecureString";
                form.Field<ListField>("tags").Values = ["team=core", "env = prod"];
                return form.Validate!(form) is null;
            },
        };
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1/app/prod");
        await Listing.AllAsync(panel);

        await Run(panel, "Create parameter");

        var (put, overwrite) = Assert.Single(api.Puts);
        Assert.False(overwrite);
        Assert.Equal(new ParameterWrite("/app/prod/token", "abc", "SecureString", "Standard", null, SsmPanel.DefaultKey, null, "text", null, put.Tags), put);
        Assert.Equal(new Dictionary<string, string> { ["team"] = "core", ["env"] = "prod" }, put.Tags);
        Assert.Equal("token", panel.InitialCursor);
        Assert.Equal("abc", api.Parameters["/app/prod/token"][^1].Value);
    }

    [Fact]
    public async Task Creating_an_existing_name_says_so_and_changes_nothing()
    {
        var api = Sample();
        var host = new FakeHost
        {
            EditForm = form =>
            {
                form.Field<TextField>("name").Value = "/top";
                form.Field<TextField>("value").Value = "2";
                return true;
            },
        };
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1");

        var error = await Assert.ThrowsAsync<PluginException>(() => Run(panel, "Create parameter"));

        Assert.Contains("already exists", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("1", api.Parameters["/top"][^1].Value);
    }

    [Theory]
    [InlineData("name", "app/x", "/")]
    [InlineData("name", "/a//b", "/")]
    [InlineData("name", "/a/b/", "/")]
    [InlineData("name", "/aws/x", "aws")]
    [InlineData("name", "/a b", "letters")]
    [InlineData("value", "", "empty")]
    public void The_form_refuses_bad_names_and_empty_values(string field, string text, string expected)
    {
        var form = SsmPanel.ParameterForm(null, null, "/", Now);
        form.Field<TextField>("name").Value = "/ok";
        form.Field<TextField>("value").Value = "v";
        form.Field<TextField>(field).Value = text;

        var problem = SsmPanel.Problem(form, null, Now);

        Assert.NotNull(problem);
        Assert.Contains(expected, problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_form_checks_the_size_against_the_tier_and_policies_need_advanced()
    {
        var form = SsmPanel.ParameterForm(null, null, "/", Now);
        form.Field<TextField>("name").Value = "/big";
        form.Field<TextField>("value").Value = new string('x', 5000);

        Assert.Contains("4 KB", SsmPanel.Problem(form, null, Now), StringComparison.Ordinal);
        form.Field<ChoiceField>("tier").Value = "Advanced";
        Assert.Null(SsmPanel.Problem(form, null, Now));
        form.Field<TextField>("value").Value = new string('x', 9000);
        Assert.Contains("8 KB", SsmPanel.Problem(form, null, Now), StringComparison.Ordinal);

        form.Field<TextField>("value").Value = "v";
        form.Field<ChoiceField>("tier").Value = "Standard";
        form.Field<TextField>("expiration").Value = "2027-01-01 00:00";
        Assert.Contains("Advanced", SsmPanel.Problem(form, null, Now), StringComparison.Ordinal);
        form.Field<TextField>("expiration").Value = "2020-01-01 00:00";
        form.Field<ChoiceField>("tier").Value = "Advanced";
        Assert.Contains("future", SsmPanel.Problem(form, null, Now), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Edit_writes_a_new_version_keeping_the_key_and_clearing_the_description()
    {
        var api = new FakeSsm().Add("/app/secret", "old", "SecureString", description: "the old one", keyId: "alias/my-key");
        var host = new FakeHost
        {
            EditForm = form =>
            {
                Assert.Equal("old", form.Field<TextField>("value").Value);
                Assert.Equal("alias/my-key", form.Field<ChoiceField>("keyId").Value);
                Assert.Throws<InvalidOperationException>(() => form.Field<TextField>("name"));
                form.Field<TextField>("value").Value = "new";
                form.Field<TextField>("description").Value = string.Empty;
                return form.Validate!(form) is null;
            },
        };
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1/app");
        var secret = Assert.Single(await Listing.AllAsync(panel));

        await Run(panel, "Edit parameter", secret);

        var (put, overwrite) = Assert.Single(api.Puts);
        Assert.True(overwrite);
        Assert.Equal("new", put.Value);
        Assert.Equal("alias/my-key", put.KeyId);
        Assert.Equal(string.Empty, put.Description);
        Assert.Null(put.Policies);
        Assert.Null(put.Tags);
        Assert.Equal(2, api.Parameters["/app/secret"].Count);
    }

    [Fact]
    public void An_advanced_parameter_offers_only_advanced_and_removing_its_policies_sends_an_empty_list()
    {
        var policy = new ParameterPolicy(ParameterPolicies.Expiration, "Pending", """{"Type":"Expiration","Version":"1.0","Attributes":{"Timestamp":"2027-01-01T00:00:00.000Z"}}""");
        var existing = new ParameterInfo("/adv", "String", "Advanced", Policies: [policy]);

        var form = SsmPanel.ParameterForm(existing, "v", "/adv", Now);

        Assert.Equal(["Advanced"], form.Field<ChoiceField>("tier").Choices);
        Assert.Equal("2027-01-01 00:00", form.Field<TextField>("expiration").Value);
        form.Field<TextField>("expiration").Value = string.Empty;
        Assert.Equal("[]", SsmPanel.FromForm(form, existing, Now).Policies);
    }

    [Fact]
    public void Policies_go_to_json_and_back_to_the_form()
    {
        var json = ParameterPolicies.ToJson("2027-01-01 18:00", "15 days", "6h", Now);
        var policies = System.Text.Json.JsonDocument.Parse(json).RootElement.EnumerateArray()
            .Select(e => new ParameterPolicy(e.GetProperty("Type").GetString()!, "Pending", e.GetRawText()))
            .ToList();

        Assert.Equal(3, policies.Count);
        Assert.Equal(("2027-01-01 18:00", "15 days", "6 hours"), ParameterPolicies.ToForm(policies));
        Assert.Equal("[]", ParameterPolicies.ToJson(" ", "", "", Now));
        Assert.Throws<FormatException>(() => ParameterPolicies.ToJson(string.Empty, "15 days", string.Empty, Now));
        Assert.Throws<FormatException>(() => ParameterPolicies.ToJson("2027-01-01", string.Empty, "soon", Now));
    }

    [Fact]
    public async Task Deleting_a_folder_asks_once_more_with_the_parameters_and_deletes_them_ten_at_a_time()
    {
        var api = new FakeSsm();
        for (var i = 0; i < 12; i++)
        {
            api.Add($"/old/p{i:00}", "x");
        }

        api.Add("/keep", "y");
        var host = new FakeHost();
        host.ConfirmAnswers.Enqueue(true);
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1");
        var old = (await Listing.AllAsync(panel)).Single(e => e.Name == "old");

        var outcome = await panel.DeleteAsync([old], new FakeProgress(), CancellationToken.None);

        Assert.Equal(12, outcome.Succeeded);
        Assert.Equal(12, host.Confirmations.Single().Items!.Count);
        Assert.Equal([10, 2], api.Deletes.Select(d => d.Count));
        Assert.Equal(["/keep"], api.Parameters.Keys);
    }

    [Fact]
    public async Task Cancelling_the_folder_confirmation_deletes_nothing()
    {
        var api = Sample();
        var host = new FakeHost();
        host.ConfirmAnswers.Enqueue(false);
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1/app");
        var entries = await Listing.AllAsync(panel);

        var outcome = await panel.DeleteAsync(entries, new FakeProgress(), CancellationToken.None);

        Assert.Equal(0, outcome.Succeeded);
        Assert.Empty(api.Deletes);
        Assert.Equal(5, api.Parameters.Count);
    }

    [Fact]
    public async Task Versions_list_newest_first_with_labels_and_a_version_cannot_be_deleted()
    {
        var api = Sample();
        api.Parameters["/top"].Add(new ParameterVersion(2, "2", "String", "Standard", Now, "arn:aws:iam::1:user/bob", null, ["prod"]));
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1");
        var top = (await Listing.AllAsync(panel)).Single(e => e.Name == "top");

        Assert.True(await panel.EnterAsync(top, CancellationToken.None));
        var versions = await Listing.AllAsync(panel);

        Assert.Equal(["v1", "v2"], versions.Select(e => e.Name));
        Assert.Equal(SsmPanel.VersionKey, panel.DefaultSortKey);
        Assert.True(panel.DefaultSortDescending);
        Assert.Equal("prod", versions[1].Cells![SsmPanel.LabelsKey].Text);
        Assert.Equal("bob", versions[1].Cells![SsmPanel.ModifiedByKey].Text);
        Assert.Equal("/top:2", panel.EntryAddress(versions[1]));
        Assert.Equal("ssm:prod/eu-west-1/top", panel.Location);
        Assert.False(await panel.EnterAsync(versions[0], CancellationToken.None));
        await Assert.ThrowsAsync<PluginException>(() => panel.DeleteAsync([versions[0]], new FakeProgress(), CancellationToken.None));

        Assert.True(await panel.GoUpAsync(CancellationToken.None));
        Assert.Null(panel.HistoryOf);
        Assert.Equal("top", panel.InitialCursor);
    }

    [Fact]
    public async Task A_label_added_to_a_version_moves_from_the_other_and_refused_ones_are_reported()
    {
        var api = Sample();
        api.Parameters["/top"].Add(new ParameterVersion(2, "2", "String", "Standard", Now, null, null, ["prod"]));
        var host = new FakeHost
        {
            EditForm = form =>
            {
                form.Field<ListField>("labels").Values = ["prod", "1bad"];
                return true;
            },
        };
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1");
        await panel.EnterAsync((await Listing.AllAsync(panel)).Single(e => e.Name == "top"), CancellationToken.None);
        var v1 = (await Listing.AllAsync(panel)).Single(e => e.Name == "v1");

        await Run(panel, "Edit labels", v1);

        Assert.Equal(["prod"], api.Parameters["/top"][0].Labels);
        Assert.Empty(api.Parameters["/top"][1].Labels);
        Assert.Contains("1bad", host.Messages.Single().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_writes_an_old_value_as_the_newest_version()
    {
        var api = Sample();
        api.Parameters["/top"].Add(new ParameterVersion(2, "2", "String", "Standard", Now, null, null, []));
        var host = new FakeHost();
        host.ConfirmAnswers.Enqueue(true);
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1");
        await Listing.AllAsync(panel);
        var top = new PanelEntry("top") { Tag = new ParameterInfo("/top", "String", Version: 2) };
        await panel.EnterAsync(top, CancellationToken.None);
        var v1 = (await Listing.AllAsync(panel)).Single(e => e.Name == "v1");

        await Run(panel, "Restore this version (as a new version)", v1);

        Assert.Equal(["1", "2", "1"], api.Parameters["/top"].Select(v => v.Value));
        Assert.Equal(3, panel.HistoryOf!.Version);
        Assert.True(api.Puts.Single().Overwrite);
    }

    [Fact]
    public async Task Tags_are_set_and_removed_by_difference()
    {
        var api = Sample();
        api.TagsByName["/top"] = new(StringComparer.Ordinal) { ["keep"] = "1", ["change"] = "a", ["drop"] = "x" };
        var host = new FakeHost
        {
            EditForm = form =>
            {
                form.Field<ListField>("tags").Values = ["keep=1", "change=b", "new=n"];
                return form.Validate!(form) is null;
            },
        };
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1");
        var top = (await Listing.AllAsync(panel)).Single(e => e.Name == "top");

        await Run(panel, "Edit tags", top);

        Assert.Equal(new Dictionary<string, string> { ["keep"] = "1", ["change"] = "b", ["new"] = "n" }, api.TagsByName["/top"]);
        Assert.Contains("2 set, 1 removed", host.Messages.Single().Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task View_shows_metadata_tags_and_a_json_value_indented()
    {
        var api = new FakeSsm().Add("/cfg", """{"a":1,"b":[2]}""", description: "config");
        api.TagsByName["/cfg"] = new(StringComparer.Ordinal) { ["team"] = "core" };
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1");
        var cfg = Assert.Single(await Listing.AllAsync(panel));

        var (title, text) = (await panel.ViewAsync(cfg, CancellationToken.None))!.Value;

        Assert.Equal("/cfg", title);
        Assert.Contains("Description:   config", text, StringComparison.Ordinal);
        Assert.Contains("team=core", text, StringComparison.Ordinal);
        Assert.Contains("\"a\": 1", text, StringComparison.Ordinal);
        Assert.Contains("\"a\": 1", await panel.QuickViewAsync(cfg, CancellationToken.None), StringComparison.Ordinal);
    }

    [Fact]
    public async Task F5_from_the_panel_writes_values_and_folders_as_files()
    {
        var api = Sample();
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1/app/prod");
        var entries = await Listing.AllAsync(panel);

        var outcome = await panel.GetFilesAsync(new TransferRequest(entries, _folder, move: false, _ => Task.FromResult(OverwriteChoice.Skip)), new FakeProgress(), CancellationToken.None);

        Assert.Equal(3, outcome.Succeeded);
        Assert.Equal("https://example.com", File.ReadAllText(Path.Combine(_folder, "url")));
        Assert.Equal("s3cret", File.ReadAllText(Path.Combine(_folder, "db", "password")));
        Assert.Equal("db.local", File.ReadAllText(Path.Combine(_folder, "db", "host")));

        var again = await panel.GetFilesAsync(new TransferRequest(entries, _folder, move: false, _ => Task.FromResult(OverwriteChoice.SkipAll)), new FakeProgress(), CancellationToken.None);
        Assert.Equal(3, again.Skipped);
    }

    [Fact]
    public async Task F5_from_a_version_writes_that_version_value()
    {
        var api = Sample();
        api.Parameters["/top"].Add(new ParameterVersion(2, "2", "String", "Standard", Now, null, null, []));
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1");
        await panel.EnterAsync((await Listing.AllAsync(panel)).Single(e => e.Name == "top"), CancellationToken.None);
        var v1 = (await Listing.AllAsync(panel)).Single(e => e.Name == "v1");

        await panel.GetFilesAsync(new TransferRequest([v1], _folder, move: false, _ => Task.FromResult(OverwriteChoice.Skip)), new FakeProgress(), CancellationToken.None);

        Assert.Equal("1", File.ReadAllText(Path.Combine(_folder, "top.v1")));
    }

    [Fact]
    public async Task F5_into_the_panel_creates_parameters_asks_before_overwriting_and_refuses_bad_files()
    {
        var api = Sample();
        File.WriteAllText(Path.Combine(_folder, "url"), "https://new.example.com");
        File.WriteAllText(Path.Combine(_folder, "fresh.txt"), "hello");
        File.WriteAllText(Path.Combine(_folder, "empty"), string.Empty);
        File.WriteAllText(Path.Combine(_folder, "big"), new string('x', 5000));
        Directory.CreateDirectory(Path.Combine(_folder, "nested"));
        File.WriteAllText(Path.Combine(_folder, "nested", "inner"), "deep");
        var host = new FakeHost();
        host.ChooseAnswers.Enqueue("SecureString");
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1/app/prod");
        await Listing.AllAsync(panel);
        var asked = new List<string>();
        var files = PutNames.Select(f => Path.Combine(_folder, f)).ToList();

        var outcome = await panel.PutFilesAsync(files, name => { asked.Add(name); return Task.FromResult(OverwriteChoice.Overwrite); }, new FakeProgress(), CancellationToken.None);

        Assert.Equal(3, outcome.Succeeded);
        Assert.Equal(2, outcome.Failed);
        Assert.Equal(["/app/prod/url"], asked);
        Assert.Equal("https://new.example.com", api.Parameters["/app/prod/url"][^1].Value);
        Assert.Equal("hello", api.Parameters["/app/prod/fresh.txt"][^1].Value);
        Assert.Equal("deep", api.Parameters["/app/prod/nested/inner"][^1].Value);
        Assert.All(api.Puts, p => Assert.Equal(("SecureString", SsmPanel.DefaultKey), (p.Parameter.Type, p.Parameter.KeyId)));
        Assert.Contains("empty", outcome.Message, StringComparison.Ordinal);
        Assert.Contains("4 KB", outcome.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_folder_is_shown_until_a_parameter_goes_in()
    {
        var api = Sample();
        var host = new FakeHost();
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1/app");
        await Listing.AllAsync(panel);

        await panel.MakeFolderAsync("staging", CancellationToken.None);
        var entries = await Listing.AllAsync(panel);

        Assert.Equal("staging", panel.InitialCursor);
        Assert.Equal("(empty)", entries.Single(e => e.Name == "staging").Cells![SsmPanel.ValueKey].Text);
        Assert.Single(api.Describes);
        await Assert.ThrowsAsync<PluginException>(() => panel.MakeFolderAsync("a b", CancellationToken.None));

        Assert.True(await panel.EnterAsync(entries.Single(e => e.Name == "staging"), CancellationToken.None));
        Assert.Empty(await Listing.AllAsync(panel));
        Assert.Equal("/app/staging", panel.CurrentPath);
        Assert.DoesNotContain(host.Messages, m => m.Message.StartsWith("Not found", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Account_settings_change_only_what_changed()
    {
        var api = Sample();
        var host = new FakeHost
        {
            EditForm = form =>
            {
                Assert.Equal("Standard", form.Field<ChoiceField>("tier").Value);
                form.Field<ToggleField>("throughput").Value = true;
                return true;
            },
        };
        var panel = await OpenAsync(host, api, "ssm:prod/eu-west-1");

        await Run(panel, "Parameter Store account settings");

        Assert.Equal([(SsmPanel.HighThroughputSetting, "true")], api.SettingChanges);
    }

    [Fact]
    public async Task A_missing_permission_is_named()
    {
        var api = Sample();
        api.DescribeError = new AmazonSimpleSystemsManagementException("User: arn:aws:iam::1:user/x is not authorized to perform: ssm:DescribeParameters on resource: arn:aws:ssm:eu-west-1:1:*") { ErrorCode = "AccessDeniedException", StatusCode = HttpStatusCode.BadRequest };
        var panel = await OpenAsync(new FakeHost(), api, "ssm:prod/eu-west-1");

        var error = await Assert.ThrowsAsync<PluginException>(() => Listing.AllAsync(panel));

        Assert.Contains("ssm:DescribeParameters", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Names_split_into_folders_and_leaves()
    {
        var parameters = TreeNames.Select(n => new ParameterInfo(n, "String")).ToList();

        var root = ParameterPaths.Children(parameters, "/");
        var a = ParameterPaths.Children(parameters, "/a");

        Assert.Equal([("a", true, 3), ("x", false, 0)], root.Select(n => (n.Name, n.IsFolder, n.IsFolder ? n.Count : 0)).OrderBy(n => n.Name, StringComparer.Ordinal));
        Assert.Equal([("b", true), ("e", false)], a.Select(n => (n.Name, n.IsFolder)).OrderBy(n => n.Name, StringComparer.Ordinal));
        Assert.Equal("/a", ParameterPaths.FolderOf("/a/e"));
        Assert.Equal("/", ParameterPaths.FolderOf("/x"));
        Assert.Equal(("eu-west-1", "/app/db"), ParameterPaths.ParseArn("arn:aws:ssm:eu-west-1:123456789012:parameter/app/db"));
        Assert.Null(ParameterPaths.Invalid("/a/b.c-d_e"));
        Assert.NotNull(ParameterPaths.Invalid("/" + string.Join('/', Enumerable.Range(0, 16).Select(i => "l" + i))));
    }
}
