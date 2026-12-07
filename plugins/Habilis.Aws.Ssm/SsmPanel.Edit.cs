using System.Globalization;
using System.Text;
using Habilis.Aws.Common;
using HabilisTerminal.Plugins;

namespace Habilis.Aws.Ssm;

/// <summary>What changes parameters: create, edit, delete, restore, tags, labels, search, settings (issue #448).</summary>
internal sealed partial class SsmPanel
{
    public const string DefaultKey = "alias/aws/ssm";
    public const int StandardValueLimit = 4096;
    public const int AdvancedValueLimit = 8192;
    public const string DefaultTierSetting = "/ssm/parameter-store/default-parameter-tier";
    public const string HighThroughputSetting = "/ssm/parameter-store/high-throughput-enabled";

    internal static readonly string[] Types = ["String", "StringList", "SecureString"];
    internal static readonly string[] Tiers = ["Standard", "Advanced", "Intelligent-Tiering"];
    internal static readonly string[] DataTypes = ["text", "aws:ec2:image", "aws:ssm:integration"];
    private const string Any = "(any)";

    /// <summary>Shift+F4: a new parameter, its name starting with the panel's folder.</summary>
    private async Task CreateAsync(PanelCommandContext context)
    {
        var form = ParameterForm(null, null, _path == ParameterPaths.Root ? "/" : _path + "/", _utcNow());
        if (!await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        var parameter = FromForm(form, null, _utcNow());
        var version = await GuardAsync(() => Api.PutAsync(parameter, overwrite: false, context.CancellationToken), $"Creating {parameter.Name}").ConfigureAwait(false);
        _virtualFolders.RemoveWhere(f => ParameterPaths.IsUnder(parameter.Name, f));
        if (ParameterPaths.FolderOf(parameter.Name) == _path)
        {
            InitialCursor = ParameterPaths.LeafOf(parameter.Name);
        }

        _host.ShowStatus($"Created {parameter.Name} (version {version.ToString(CultureInfo.InvariantCulture)})");
    }

    /// <summary>F4: a new version of the parameter under the cursor; the name cannot change.</summary>
    private async Task EditAsync(PanelCommandContext context)
    {
        if (context.Current?.Tag is not ParameterInfo existing)
        {
            return;
        }

        var value = await ValueOfAsync(existing.Name, context.CancellationToken).ConfigureAwait(false);
        var form = ParameterForm(existing, value, existing.Name, _utcNow());
        if (!await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        var parameter = FromForm(form, existing, _utcNow());
        var version = await GuardAsync(() => Api.PutAsync(parameter, overwrite: true, context.CancellationToken), $"Saving {existing.Name}").ConfigureAwait(false);
        _host.ShowStatus($"Saved {existing.Name} as version {version.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>The create and edit form, as the console's: value, type, tier, data type, KMS key, pattern, policies, tags.</summary>
    internal static PluginForm ParameterForm(ParameterInfo? existing, string? value, string name, DateTime nowUtc)
    {
        var (expiration, before, unchanged) = ParameterPolicies.ToForm(existing?.PolicyList ?? []);
        var tiers = existing?.Tier == "Advanced" ? new[] { "Advanced" } : Tiers;
        var fields = new List<FormField>();
        if (existing is null)
        {
            fields.Add(new TextField("name", "Name", name) { Description = "The full name: /folder/name for a parameter in folders. Letters, digits and . - _ /" });
        }

        fields.Add(new TextField("description", "Description", existing?.Description ?? string.Empty));
        fields.Add(new ChoiceField("tier", "Tier", tiers, existing?.Tier ?? "Standard") { Description = "Standard: values up to 4 KB, no policies, free. Advanced: up to 8 KB and policies, charged; it cannot go back to Standard. Intelligent-Tiering: Advanced only when needed." });
        fields.Add(new ChoiceField("type", "Type", Types, existing?.Type ?? "String") { Description = "StringList: values separated by commas. SecureString: encrypted with a KMS key." });
        fields.Add(new ChoiceField("dataType", "Data type", DataTypes, existing?.DataType ?? "text") { Description = "aws:ec2:image: the value must be an AMI ID, which AWS checks." });
        fields.Add(new ChoiceField("keyId", "KMS key (SecureString)", [DefaultKey], existing?.KeyId is { Length: > 0 } key ? key : DefaultKey) { Editable = true, Description = "alias/aws/ssm is the account's default key; or a key ID, ARN or alias/name." });
        fields.Add(new TextField("value", "Value", value ?? string.Empty) { Lines = 8 });
        fields.Add(new TextField("allowedPattern", "Allowed pattern", existing?.AllowedPattern ?? string.Empty) { Description = "Optional: a regular expression every value must match, e.g. ^\\d+$" });
        fields.Add(new TextField("expiration", "Expires at (UTC)", expiration) { Placeholder = "2026-12-31 18:00", Description = "Advanced tier: the parameter is deleted at this time. Blank: never." });
        fields.Add(new TextField("notifyBefore", "Notify before expiration", before) { Placeholder = "15 days", Description = "Advanced tier: an EventBridge event this long before it expires (days or hours)." });
        fields.Add(new TextField("notifyUnchanged", "Notify if unchanged for", unchanged) { Placeholder = "30 days", Description = "Advanced tier: an EventBridge event when the value has not changed for this long." });
        if (existing is null)
        {
            fields.Add(new ListField("tags", "Tags", []) { Description = "One per line: key=value" });
        }

        var title = existing is null ? "Create parameter" : $"Edit {existing.Name} (a new version)";
        return new PluginForm(title, fields) { Validate = form => Problem(form, existing, nowUtc) };
    }

    /// <summary>What the form gets wrong, in words, or null.</summary>
    internal static string? Problem(PluginForm form, ParameterInfo? existing, DateTime nowUtc)
    {
        if (existing is null && ParameterPaths.Invalid(form.Field<TextField>("name").Value.Trim()) is { } badName)
        {
            return badName;
        }

        var value = form.Field<TextField>("value").Value;
        if (value.Length == 0)
        {
            return "Type a value: Parameter Store does not keep empty values.";
        }

        var tier = form.Field<ChoiceField>("tier").Value;
        var size = Encoding.UTF8.GetByteCount(value);
        if (size > AdvancedValueLimit)
        {
            return $"The value is {size:N0} bytes; a parameter holds at most 8 KB (Advanced tier).";
        }

        if (size > StandardValueLimit && tier == "Standard")
        {
            return $"The value is {size:N0} bytes; the Standard tier holds at most 4 KB. Choose Advanced or Intelligent-Tiering.";
        }

        if (!Tiers.Contains(tier))
        {
            return "Choose a tier: Standard, Advanced or Intelligent-Tiering.";
        }

        if (!Types.Contains(form.Field<ChoiceField>("type").Value))
        {
            return "Choose a type: String, StringList or SecureString.";
        }

        try
        {
            var policies = ParameterPolicies.ToJson(form.Field<TextField>("expiration").Value, form.Field<TextField>("notifyBefore").Value, form.Field<TextField>("notifyUnchanged").Value, nowUtc);
            if (policies != "[]" && tier == "Standard")
            {
                return "Policies (expiration, notifications) need the Advanced or Intelligent-Tiering tier.";
            }
        }
        catch (FormatException ex)
        {
            return ex.Message;
        }

        if (existing is null && Tags(form.Field<ListField>("tags").Values) is { Problem: { } badTags })
        {
            return badTags;
        }

        return null;
    }

    /// <summary>What PutParameter gets from a checked form. For an edit, unchanged optional fields are left as they are.</summary>
    internal static ParameterWrite FromForm(PluginForm form, ParameterInfo? existing, DateTime nowUtc)
    {
        var type = form.Field<ChoiceField>("type").Value;
        var description = form.Field<TextField>("description").Value.Trim();
        var pattern = form.Field<TextField>("allowedPattern").Value;
        var policies = ParameterPolicies.ToJson(form.Field<TextField>("expiration").Value, form.Field<TextField>("notifyBefore").Value, form.Field<TextField>("notifyUnchanged").Value, nowUtc);
        var hadPolicies = existing?.PolicyList.Count > 0;
        return new ParameterWrite(
            existing?.Name ?? form.Field<TextField>("name").Value.Trim(),
            form.Field<TextField>("value").Value,
            type,
            form.Field<ChoiceField>("tier").Value,
            description.Length > 0 || !string.IsNullOrEmpty(existing?.Description) ? description : null,
            type == "SecureString" ? form.Field<ChoiceField>("keyId").Value.Trim() is { Length: > 0 } key ? key : DefaultKey : null,
            pattern.Length > 0 || !string.IsNullOrEmpty(existing?.AllowedPattern) ? pattern : null,
            form.Field<ChoiceField>("dataType").Value,
            policies != "[]" || hadPolicies ? policies : null,
            existing is null ? Tags(form.Field<ListField>("tags").Values).Tags : null);
    }

    /// <summary>"key=value" lines as tags; a problem in words for a line without a key, or more than 50 tags.</summary>
    internal static (Dictionary<string, string> Tags, string? Problem) Tags(IReadOnlyList<string> lines)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            var key = (equals >= 0 ? line[..equals] : line).Trim();
            if (key.Length == 0)
            {
                return (tags, $"A tag needs a key: \"{line.Trim()}\". Type key=value.");
            }

            tags[key] = equals >= 0 ? line[(equals + 1)..].Trim() : string.Empty;
        }

        return tags.Count > 50 ? (tags, "A parameter can have at most 50 tags.") : (tags, null);
    }

    /// <summary>F8: parameters, and folders with every parameter under them, after the host's confirmation.</summary>
    public async Task<OperationOutcome> DeleteAsync(IReadOnlyList<PanelEntry> entries, IOperationProgress progress, CancellationToken cancellationToken)
    {
        if (_history is not null)
        {
            throw new PluginException("Parameter Store cannot delete single versions. Go up (..) and delete the parameter to delete all its versions.");
        }

        var names = entries.Select(e => e.Tag).OfType<ParameterInfo>().Select(p => p.Name).ToList();
        var folders = entries.Select(e => e.Tag).OfType<FolderTag>().ToList();
        if (folders.Count > 0)
        {
            var under = (_cache is { } cache && folders.All(f => ParameterPaths.IsUnderOrSelf(f.Path, cache.Path)) ? cache.Parameters : await ReadAllAsync(_path, cancellationToken).ConfigureAwait(false))
                .Where(p => folders.Any(f => ParameterPaths.IsUnder(p.Name, f.Path)))
                .Select(p => p.Name)
                .ToList();
            if (under.Count > 0)
            {
                // The host's confirmation named the folders; this one says how many parameters go with them.
                var confirmed = await _host.Dialogs.ConfirmAsync(
                    "Delete parameters",
                    $"The {(folders.Count == 1 ? "folder" : "folders")} hold {ParameterPaths.Count(under.Count)} {(under.Count == 1 ? "parameter" : "parameters")} ({_session.Profile}, {_session.Region}). Delete them all, with all their versions? This cannot be undone.",
                    under.Take(50).Concat(under.Count > 50 ? [$"… and {ParameterPaths.Count(under.Count - 50)} more"] : []).ToList(),
                    "Delete",
                    destructive: true).ConfigureAwait(false);
                if (!confirmed)
                {
                    return new OperationOutcome(0, entries.Count, 0);
                }
            }

            names.AddRange(under);
            foreach (var folder in folders)
            {
                _virtualFolders.RemoveWhere(f => ParameterPaths.IsUnderOrSelf(f, folder.Path));
            }
        }

        names = names.Distinct(StringComparer.Ordinal).ToList();
        progress.SetTotals(names.Count, null);
        var failed = new List<string>();
        var done = 0;
        foreach (var chunk in names.Chunk(10))
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Begin(chunk[0]);
            var notDeleted = await GuardAsync(() => Api.DeleteAsync(chunk, cancellationToken), "Deleting parameters").ConfigureAwait(false);
            failed.AddRange(notDeleted);
            done += chunk.Length - notDeleted.Count;
            foreach (var _ in chunk)
            {
                progress.CompleteItem();
            }
        }

        _cache = null;
        return new OperationOutcome(done, 0, failed.Count, failed.Count > 0 ? $"Not deleted (no longer there): {string.Join(", ", failed.Take(10))}" : null);
    }

    /// <summary>F7: a folder exists only through the names in it, so it stays in this panel until a parameter goes in.</summary>
    public Task MakeFolderAsync(string name, CancellationToken cancellationToken)
    {
        if (_history is not null || _query is not null)
        {
            throw new PluginException("Make a folder from a folder view, not from versions or search results.");
        }

        var leaf = name.Trim().Trim('/');
        if (leaf.Length == 0 || leaf.Contains('/', StringComparison.Ordinal) || ParameterPaths.LeafFromFileName(leaf) != leaf)
        {
            throw new PluginException("A folder name may contain only letters, digits and . - _");
        }

        var path = ParameterPaths.Join(_path, leaf);
        if (ParameterPaths.Invalid(path + "/x") is { } problem)
        {
            throw new PluginException(problem);
        }

        _virtualFolders.Add(path);
        _reuseCache = true;
        InitialCursor = leaf;
        _host.ShowStatus($"Folder {path} is shown until you leave; create a parameter in it (Shift+F4) to keep it.");
        return Task.CompletedTask;
    }

    private Task ShowHistoryAsync(PanelCommandContext context)
    {
        if (context.Current?.Tag is ParameterInfo parameter)
        {
            _history = parameter;
        }

        return Task.CompletedTask;
    }

    /// <summary>Tags of the parameter under the cursor (or the one whose versions are shown): add, change, remove.</summary>
    private async Task EditTagsAsync(PanelCommandContext context)
    {
        var name = _history?.Name ?? (context.Current?.Tag as ParameterInfo)?.Name;
        if (name is null)
        {
            return;
        }

        var current = await GuardAsync(() => Api.GetTagsAsync(name, context.CancellationToken), $"Reading the tags of {name}").ConfigureAwait(false);
        var form = new PluginForm($"Tags of {name}", [new ListField("tags", "Tags", current.Select(t => $"{t.Key}={t.Value}").ToList()) { Description = "One per line: key=value. Remove a line to remove the tag." }])
        {
            Validate = f => Tags(f.Field<ListField>("tags").Values).Problem,
        };
        if (!await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        var wanted = Tags(form.Field<ListField>("tags").Values).Tags;
        var add = wanted.Where(t => !current.TryGetValue(t.Key, out var old) || old != t.Value).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
        var remove = current.Keys.Where(k => !wanted.ContainsKey(k)).ToList();
        if (add.Count == 0 && remove.Count == 0)
        {
            return;
        }

        await GuardAsync(() => Api.SetTagsAsync(name, add, remove, context.CancellationToken), $"Saving the tags of {name}").ConfigureAwait(false);
        _host.ShowStatus($"Tags of {name}: {add.Count} set, {remove.Count} removed");
    }

    /// <summary>F4 on a version: its labels. A label new to it moves from the version that had it.</summary>
    private async Task EditLabelsAsync(PanelCommandContext context)
    {
        if (context.Current?.Tag is not VersionTag tag)
        {
            return;
        }

        var current = tag.Version.Labels;
        var form = new PluginForm($"Labels of {tag.Name} v{tag.Version.Version.ToString(CultureInfo.InvariantCulture)}",
        [
            new ListField("labels", "Labels", current) { Description = "One per line, e.g. prod or release-42. A label is on one version at a time: adding it here moves it from another version." },
        ]);
        if (!await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        var wanted = form.Field<ListField>("labels").Values.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var add = wanted.Except(current, StringComparer.Ordinal).ToList();
        var remove = current.Except(wanted, StringComparer.Ordinal).ToList();
        var refused = new List<string>();
        if (remove.Count > 0)
        {
            refused.AddRange(await GuardAsync(() => Api.UnlabelAsync(tag.Name, tag.Version.Version, remove, context.CancellationToken), "Removing labels").ConfigureAwait(false));
        }

        if (add.Count > 0)
        {
            refused.AddRange(await GuardAsync(() => Api.LabelAsync(tag.Name, tag.Version.Version, add, context.CancellationToken), "Adding labels").ConfigureAwait(false));
        }

        if (refused.Count > 0)
        {
            await _host.Dialogs.ShowMessageAsync(
                "Labels",
                $"Not accepted: {string.Join(", ", refused)}. A label is up to 100 letters, digits, . - _; it cannot start with a digit, aws or ssm, and a version has at most 10 labels.",
                MessageKind.Warning).ConfigureAwait(false);
        }
    }

    /// <summary>A version's value written again as the newest version (Parameter Store keeps the old ones).</summary>
    private async Task RestoreAsync(PanelCommandContext context)
    {
        if (context.Current?.Tag is not VersionTag tag || _history is not { } parameter)
        {
            return;
        }

        var confirmed = await _host.Dialogs.ConfirmAsync(
            "Restore version",
            $"Write the value of version {tag.Version.Version.ToString(CultureInfo.InvariantCulture)} of {tag.Name} as a new version? The type, tier and KMS key stay as they are now.",
            null,
            "Restore").ConfigureAwait(false);
        if (!confirmed)
        {
            return;
        }

        var write = new ParameterWrite(parameter.Name, tag.Version.Value, parameter.Type, parameter.Tier, KeyId: parameter.Type == "SecureString" ? parameter.KeyId : null, DataType: parameter.DataType);
        var version = await GuardAsync(() => Api.PutAsync(write, overwrite: true, context.CancellationToken), $"Restoring {parameter.Name}").ConfigureAwait(false);
        _history = parameter with { Version = version };
        _host.ShowStatus($"Restored version {tag.Version.Version.ToString(CultureInfo.InvariantCulture)} of {parameter.Name} as version {version.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>Alt+F7: parameters under this folder by name, type, tier, label, data type, KMS key.</summary>
    private async Task FindAsync(PanelCommandContext context)
    {
        var query = _query ?? new ParameterQuery();
        var form = new PluginForm($"Find parameters under {_path}",
        [
            new TextField("name", "Name contains", query.NameContains ?? string.Empty),
            new ChoiceField("type", "Type", [Any, .. Types], query.Type ?? Any),
            new ChoiceField("tier", "Tier", [Any, "Standard", "Advanced"], query.Tier ?? Any),
            new TextField("label", "Label", query.Label ?? string.Empty) { Description = "Parameters with a version that has this label." },
            new ChoiceField("dataType", "Data type", [Any, .. DataTypes], query.DataType ?? Any),
            new TextField("keyId", "KMS key", query.KeyId ?? string.Empty) { Description = "SecureString parameters encrypted with this key ID or alias/name." },
        ]);
        if (!await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        static string? Value(string text) => string.IsNullOrWhiteSpace(text) || text == Any ? null : text.Trim();
        var found = new ParameterQuery(
            Value(form.Field<TextField>("name").Value),
            Value(form.Field<ChoiceField>("type").Value),
            Value(form.Field<ChoiceField>("tier").Value),
            Value(form.Field<TextField>("label").Value),
            Value(form.Field<ChoiceField>("dataType").Value),
            Value(form.Field<TextField>("keyId").Value));
        _query = found.IsEmpty ? null : found;
        _history = null;
    }

    /// <summary>
    /// Ctrl+G (issue #452): a parameter or folder by its path, as "cd" goes there. The field starts with this folder, so
    /// a name can be added to it; a full path, a relative one, an ARN or an "ssm:" address go there as typed.
    /// </summary>
    private async Task GoToAsync(PanelCommandContext context)
    {
        var start = Folder == ParameterPaths.Root ? ParameterPaths.Root : Folder + "/";
        var text = (await _host.Dialogs.InputAsync("Go to parameter", "Path of a parameter or folder (/app/prod/db-url), relative path or ARN:", start).ConfigureAwait(false))?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var address = text.StartsWith("ssm:", StringComparison.OrdinalIgnoreCase)
            ? text
            : ResolveAddress(text) ?? throw new PluginException($"\"{text}\" is not a parameter path. A path has letters, digits and . - _ separated by /, e.g. /app/prod/db-url.");
        context.OpenAddress(address);
    }

    /// <summary>Shift+F2: another profile and region for this panel; the folder stays.</summary>
    private async Task SwitchAsync(PanelCommandContext context)
    {
        var profiles = AwsProfiles.List(_settings.CredentialsFile);
        var profile = await _host.Dialogs.ChooseAsync("AWS profile", profiles.Count > 0 ? profiles : [_session.Profile], _session.Profile).ConfigureAwait(false);
        if (profile is null)
        {
            return;
        }

        var regions = _settings.Regions.Concat(AwsRegions.Commercial).Distinct().ToList();
        var region = await _host.Dialogs.ChooseAsync("Region", regions, _session.Region).ConfigureAwait(false);
        if (region is null)
        {
            return;
        }

        _history = null;
        Reconnect(_settings.Session(profile, region));
    }

    /// <summary>The account's Parameter Store settings, as the console's Settings tab: default tier and throughput.</summary>
    private async Task AccountSettingsAsync(PanelCommandContext context)
    {
        var tier = await GuardAsync(() => Api.GetSettingAsync(DefaultTierSetting, context.CancellationToken), "Reading the default tier").ConfigureAwait(false);
        var throughput = await GuardAsync(() => Api.GetSettingAsync(HighThroughputSetting, context.CancellationToken), "Reading the throughput setting").ConfigureAwait(false);
        var highThroughput = string.Equals(throughput, "true", StringComparison.OrdinalIgnoreCase);
        var form = new PluginForm($"Parameter Store settings of the account ({_session.Profile}, {_session.Region})",
        [
            new ChoiceField("tier", "Default tier", Tiers, Tiers.Contains(tier) ? tier : "Standard") { Description = "For new parameters created without a tier, by any tool in this account and region." },
            new ToggleField("throughput", "Higher throughput", highThroughput) { Description = "Up to 10,000 requests per second instead of 40; AWS charges for each request while it is on." },
        ]);
        if (!await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        var newTier = form.Field<ChoiceField>("tier").Value;
        var newThroughput = form.Field<ToggleField>("throughput").Value;
        if (newTier != tier)
        {
            await GuardAsync(() => Api.SetSettingAsync(DefaultTierSetting, newTier, context.CancellationToken), "Changing the default tier").ConfigureAwait(false);
        }

        if (newThroughput != highThroughput)
        {
            await GuardAsync(() => Api.SetSettingAsync(HighThroughputSetting, newThroughput ? "true" : "false", context.CancellationToken), "Changing the throughput").ConfigureAwait(false);
        }
    }

    private async Task ConfigureAsync(PanelCommandContext context)
    {
        var form = SsmSettings.Form(_settings, AwsProfiles.List(_settings.CredentialsFile));
        if (await _host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            var settings = SsmSettings.FromForm(form);
            settings.Save(_host.Settings);
            _settings = settings;
            Reconnect(settings.Session());
        }
    }
}
