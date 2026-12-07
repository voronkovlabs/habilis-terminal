using Habilis.Aws.Common;
using HabilisTerminal.Plugins;

namespace Habilis.Aws.Ssm;

/// <summary>
/// AWS Systems Manager Parameter Store in a Habilis Terminal panel (issue #448). Opens from F11, the drive menu or the
/// command line: <c>ssm:</c>, <c>ssm:profile</c>, <c>ssm:profile/region</c>, <c>ssm:profile/region/app/prod</c>, or a
/// parameter's ARN with <c>cd</c>.
/// </summary>
public sealed class SsmPlugin : Plugin
{
    private readonly List<WeakReference<SsmPanel>> _panels = [];

    internal Func<AwsSession, ISsmApi> Connect { get; set; } = session => new SsmApi(session);

    /// <summary>The clock policies are checked against; tests set it.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public override IEnumerable<PluginMenuItem> MenuItems => [new("Parameter Store", token => OpenAsync(null, null, ParameterPaths.Root, null))];

    public override IEnumerable<PluginMenuItem> DriveMenuItems => MenuItems;

    public override IEnumerable<string> Prefixes => ["ssm"];

    public override bool HasConfiguration => true;

    /// <summary>A parameter's ARN, "arn:aws:ssm:eu-west-1:123456789012:parameter/app/db".</summary>
    public override bool HandlesAddress(string address) => ParameterPaths.ParseArn(address) is not null;

    public override async Task<IPanelProvider?> OpenAddressAsync(string address, CancellationToken cancellationToken)
    {
        // "cd <ARN>": the parameter's folder in the default profile, the cursor on the parameter.
        if (ParameterPaths.ParseArn(address) is { } arn)
        {
            return await OpenAsync(null, arn.Region, ParameterPaths.FolderOf(arn.Name), null, ParameterPaths.LeafOf(arn.Name)).ConfigureAwait(false);
        }

        var parsed = SsmLocation.Parse(address);
        return await OpenAsync(parsed.Profile, parsed.Region, parsed.Path, parsed.Query).ConfigureAwait(false);
    }

    public override async Task ConfigureAsync(CancellationToken cancellationToken)
    {
        var current = SsmSettings.Load(Host.Settings);
        var form = SsmSettings.Form(current, AwsProfiles.List(current.CredentialsFile));
        if (!await Host.Dialogs.EditAsync(form).ConfigureAwait(false))
        {
            return;
        }

        var settings = SsmSettings.FromForm(form);
        settings.Save(Host.Settings);
        foreach (var panel in OpenPanels())
        {
            panel.Apply(settings);
            Host.Refresh(panel);
        }
    }

    private Task<IPanelProvider?> OpenAsync(string? profile, string? region, string path, ParameterQuery? query, string? cursor = null)
    {
        var settings = SsmSettings.Load(Host.Settings);
        var chosenProfile = profile ?? settings.Profile;
        var chosenRegion = region ?? (profile is not null ? AwsProfiles.RegionOf(chosenProfile, settings.CredentialsFile) : null) ?? settings.Region;
        if (!AwsRegions.IsValid(chosenRegion))
        {
            throw new PluginException($"\"{chosenRegion}\" is not a valid AWS region name, e.g. eu-west-1.");
        }

        var panel = new SsmPanel(Host, settings, settings.Session(chosenProfile, chosenRegion), Connect, path, query, UtcNow) { InitialCursor = cursor };
        lock (_panels)
        {
            _panels.RemoveAll(w => !w.TryGetTarget(out _));
            _panels.Add(new WeakReference<SsmPanel>(panel));
        }

        return Task.FromResult<IPanelProvider?>(panel);
    }

    private List<SsmPanel> OpenPanels()
    {
        lock (_panels)
        {
            return _panels.Select(w => w.TryGetTarget(out var panel) ? panel : null).OfType<SsmPanel>().ToList();
        }
    }
}
