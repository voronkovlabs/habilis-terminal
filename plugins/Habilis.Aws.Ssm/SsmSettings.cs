using System.Text.Json.Nodes;
using Habilis.Aws.Common;
using HabilisTerminal.Plugins;

namespace Habilis.Aws.Ssm;

/// <summary>The plugin's settings, kept by the host (never credentials, never values).</summary>
internal sealed record SsmSettings
{
    public string CredentialsFile { get; init; } = string.Empty;

    public string Profile { get; init; } = "default";

    public string Region { get; init; } = "us-east-1";

    public IReadOnlyList<string> Regions { get; init; } = ["us-east-1", "us-east-2", "us-west-2", "eu-west-1", "eu-central-1"];

    public int TimeoutSeconds { get; init; } = 30;

    public static SsmSettings Load(IPluginSettings store)
    {
        var json = store.Load();
        var defaults = new SsmSettings();
        return new SsmSettings
        {
            CredentialsFile = AwsText.Text(json, "credentialsFile", defaults.CredentialsFile),
            Profile = AwsText.Text(json, "profile", defaults.Profile),
            Region = AwsText.Text(json, "region", defaults.Region),
            Regions = AwsText.List(json, "regions", defaults.Regions),
            TimeoutSeconds = AwsText.Number(json, "timeoutSeconds", defaults.TimeoutSeconds),
        };
    }

    public void Save(IPluginSettings store) => store.Save(new JsonObject
    {
        ["credentialsFile"] = CredentialsFile,
        ["profile"] = Profile,
        ["region"] = Region,
        ["regions"] = AwsText.ToJson(Regions),
        ["timeoutSeconds"] = TimeoutSeconds,
    });

    public AwsSession Session(string? profile = null, string? region = null) =>
        new(profile ?? Profile, region ?? Region, CredentialsFile.Length > 0 ? CredentialsFile : null, TimeoutSeconds);

    /// <summary>The settings form (plugin configuration and the panel's Settings command).</summary>
    public static PluginForm Form(SsmSettings current, IReadOnlyList<string> profiles) => new("Parameter Store settings",
    [
        new ChoiceField("profile", "AWS profile", profiles.Count > 0 ? profiles : [current.Profile], current.Profile) { Editable = true },
        new ChoiceField("region", "Region", current.Regions.Concat(AwsRegions.Commercial).Distinct().ToList(), current.Region) { Editable = true },
        new ListField("regions", "Regions offered when switching", current.Regions),
        new NumberField("timeoutSeconds", "Request timeout, seconds", current.TimeoutSeconds, 5, 300),
        new TextField("credentialsFile", "AWS credentials file", current.CredentialsFile) { Description = "Blank: the standard %USERPROFILE%\\.aws\\credentials and config." },
    ])
    {
        Validate = form => AwsRegions.IsValid(form.Field<ChoiceField>("region").Value) ? null : "The region is not a valid AWS region name, e.g. eu-west-1.",
    };

    public static SsmSettings FromForm(PluginForm form) => new()
    {
        Profile = form.Field<ChoiceField>("profile").Value,
        Region = form.Field<ChoiceField>("region").Value,
        Regions = form.Field<ListField>("regions").Values is { Count: > 0 } regions ? regions : new SsmSettings().Regions,
        TimeoutSeconds = form.Field<NumberField>("timeoutSeconds").Value,
        CredentialsFile = form.Field<TextField>("credentialsFile").Value,
    };
}
