using System.Runtime.CompilerServices;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Habilis.Aws.Common;

namespace Habilis.Aws.Ssm;

/// <summary>A parameter policy as Parameter Store reports it: Expiration, ExpirationNotification or NoChangeNotification.</summary>
internal sealed record ParameterPolicy(string Type, string Status, string Text);

/// <summary>A parameter's metadata, as DescribeParameters lists it (no value).</summary>
internal sealed record ParameterInfo(
    string Name,
    string Type,
    string Tier = "Standard",
    long Version = 1,
    DateTime? Modified = null,
    string? ModifiedBy = null,
    string? Description = null,
    string? KeyId = null,
    string? AllowedPattern = null,
    string DataType = "text",
    IReadOnlyList<ParameterPolicy>? Policies = null)
{
    public IReadOnlyList<ParameterPolicy> PolicyList => Policies ?? [];
}

/// <summary>One version of a parameter, from its history.</summary>
internal sealed record ParameterVersion(
    long Version,
    string Value,
    string Type,
    string Tier,
    DateTime? Modified,
    string? ModifiedBy,
    string? Description,
    IReadOnlyList<string> Labels,
    string? KeyId = null,
    string? AllowedPattern = null,
    string DataType = "text",
    IReadOnlyList<ParameterPolicy>? Policies = null);

/// <summary>What creating or editing a parameter sends (PutParameter).</summary>
/// <param name="Policies">The policies as JSON; null leaves them as they are, "[]" removes them.</param>
/// <param name="Tags">Only when creating: PutParameter refuses tags with Overwrite.</param>
internal sealed record ParameterWrite(
    string Name,
    string Value,
    string Type,
    string Tier,
    string? Description = null,
    string? KeyId = null,
    string? AllowedPattern = null,
    string DataType = "text",
    string? Policies = null,
    IReadOnlyDictionary<string, string>? Tags = null);

/// <summary>The Parameter Store search filters (DescribeParameters ParameterFilters).</summary>
internal sealed record ParameterQuery(
    string? NameContains = null,
    string? Type = null,
    string? Tier = null,
    string? Label = null,
    string? DataType = null,
    string? KeyId = null)
{
    public bool IsEmpty => string.IsNullOrEmpty(NameContains) && string.IsNullOrEmpty(Type) && string.IsNullOrEmpty(Tier) && string.IsNullOrEmpty(Label) && string.IsNullOrEmpty(DataType) && string.IsNullOrEmpty(KeyId);
}

/// <summary>The Parameter Store calls the plugin makes; a fake stands in for it in the tests.</summary>
internal interface ISsmApi : IDisposable
{
    /// <summary>Parameters page by page: under <paramref name="path"/> at any depth ("/" or null: all), matching <paramref name="query"/>.</summary>
    IAsyncEnumerable<IReadOnlyList<ParameterInfo>> DescribeAsync(string? path, ParameterQuery? query, CancellationToken cancellationToken);

    /// <summary>The current values by name, SecureString values decrypted; names that do not exist are left out.</summary>
    Task<IReadOnlyDictionary<string, string>> GetValuesAsync(IReadOnlyList<string> names, CancellationToken cancellationToken);

    /// <summary>Creates a parameter, or with <paramref name="overwrite"/> writes a new version; returns the version number.</summary>
    Task<long> PutAsync(ParameterWrite parameter, bool overwrite, CancellationToken cancellationToken);

    /// <summary>Deletes by name, 10 per request; returns the names not deleted.</summary>
    Task<IReadOnlyList<string>> DeleteAsync(IReadOnlyList<string> names, CancellationToken cancellationToken);

    /// <summary>All versions, oldest first, values decrypted.</summary>
    Task<IReadOnlyList<ParameterVersion>> HistoryAsync(string name, CancellationToken cancellationToken);

    /// <summary>Attaches labels to a version (moving them from another version); returns the labels refused.</summary>
    Task<IReadOnlyList<string>> LabelAsync(string name, long version, IReadOnlyList<string> labels, CancellationToken cancellationToken);

    /// <summary>Removes labels from a version; returns the labels that were not there.</summary>
    Task<IReadOnlyList<string>> UnlabelAsync(string name, long version, IReadOnlyList<string> labels, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<string, string>> GetTagsAsync(string name, CancellationToken cancellationToken);

    Task SetTagsAsync(string name, IReadOnlyDictionary<string, string> add, IReadOnlyList<string> remove, CancellationToken cancellationToken);

    /// <summary>An account setting such as /ssm/parameter-store/default-parameter-tier.</summary>
    Task<string> GetSettingAsync(string id, CancellationToken cancellationToken);

    Task SetSettingAsync(string id, string value, CancellationToken cancellationToken);
}

/// <summary>The real Parameter Store client for one profile and region.</summary>
internal sealed class SsmApi(AwsSession session) : ISsmApi
{
    private const int NamesPerRequest = 10;
    private readonly AmazonSimpleSystemsManagementClient _client = new(session.Credentials, session.Configure(new AmazonSimpleSystemsManagementConfig()));

    public async IAsyncEnumerable<IReadOnlyList<ParameterInfo>> DescribeAsync(string? path, ParameterQuery? query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var filters = Filters(path, query);
        string? next = null;
        do
        {
            var request = new DescribeParametersRequest { MaxResults = 50, NextToken = next };
            if (filters.Count > 0)
            {
                request.ParameterFilters = filters;
            }

            var response = await _client.DescribeParametersAsync(request, cancellationToken).ConfigureAwait(false);
            yield return (response.Parameters ?? []).Select(ToInfo).ToList();
            next = response.NextToken;
        }
        while (!string.IsNullOrEmpty(next));
    }

    /// <summary>The DescribeParameters filters for a folder and a search.</summary>
    internal static List<ParameterStringFilter> Filters(string? path, ParameterQuery? query)
    {
        var filters = new List<ParameterStringFilter>();
        if (path is { Length: > 1 })
        {
            filters.Add(new ParameterStringFilter { Key = "Path", Option = "Recursive", Values = [path.TrimEnd('/')] });
        }

        if (query is null)
        {
            return filters;
        }

        void Add(string key, string? value, string option = "Equals")
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                filters.Add(new ParameterStringFilter { Key = key, Option = option, Values = [value.Trim()] });
            }
        }

        Add("Name", query.NameContains, "Contains");
        Add("Type", query.Type);
        Add("Tier", query.Tier);
        Add("Label", query.Label);
        Add("DataType", query.DataType);
        Add("KeyId", query.KeyId);
        return filters;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetValuesAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in names.Chunk(NamesPerRequest))
        {
            var response = await _client.GetParametersAsync(new GetParametersRequest { Names = [.. chunk], WithDecryption = true }, cancellationToken).ConfigureAwait(false);
            foreach (var parameter in response.Parameters ?? [])
            {
                values[parameter.Name] = parameter.Value ?? string.Empty;
            }
        }

        return values;
    }

    public async Task<long> PutAsync(ParameterWrite parameter, bool overwrite, CancellationToken cancellationToken)
    {
        var request = new PutParameterRequest
        {
            Name = parameter.Name,
            Value = parameter.Value,
            Type = ParameterType.FindValue(parameter.Type),
            Tier = ParameterTier.FindValue(parameter.Tier),
            DataType = parameter.DataType,
            Overwrite = overwrite,
        };
        if (parameter.Description is not null)
        {
            request.Description = parameter.Description;
        }

        if (parameter.Type == "SecureString" && !string.IsNullOrWhiteSpace(parameter.KeyId))
        {
            request.KeyId = parameter.KeyId.Trim();
        }

        if (parameter.AllowedPattern is not null)
        {
            request.AllowedPattern = parameter.AllowedPattern;
        }

        if (parameter.Policies is not null)
        {
            request.Policies = parameter.Policies;
        }

        if (!overwrite && parameter.Tags is { Count: > 0 } tags)
        {
            request.Tags = tags.Select(t => new Tag { Key = t.Key, Value = t.Value }).ToList();
        }

        var response = await _client.PutParameterAsync(request, cancellationToken).ConfigureAwait(false);
        return response.Version ?? 0;
    }

    public async Task<IReadOnlyList<string>> DeleteAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var failed = new List<string>();
        foreach (var chunk in names.Chunk(NamesPerRequest))
        {
            var response = await _client.DeleteParametersAsync(new DeleteParametersRequest { Names = [.. chunk] }, cancellationToken).ConfigureAwait(false);
            failed.AddRange(response.InvalidParameters ?? []);
        }

        return failed;
    }

    public async Task<IReadOnlyList<ParameterVersion>> HistoryAsync(string name, CancellationToken cancellationToken)
    {
        var versions = new List<ParameterVersion>();
        string? next = null;
        do
        {
            var response = await _client.GetParameterHistoryAsync(new GetParameterHistoryRequest { Name = name, WithDecryption = true, MaxResults = 50, NextToken = next }, cancellationToken).ConfigureAwait(false);
            versions.AddRange((response.Parameters ?? []).Select(h => new ParameterVersion(
                h.Version ?? 0,
                h.Value ?? string.Empty,
                h.Type?.Value ?? "String",
                h.Tier?.Value ?? "Standard",
                h.LastModifiedDate,
                h.LastModifiedUser,
                h.Description,
                h.Labels ?? [],
                h.KeyId,
                h.AllowedPattern,
                h.DataType ?? "text",
                (h.Policies ?? []).Select(ToPolicy).ToList())));
            next = response.NextToken;
        }
        while (!string.IsNullOrEmpty(next));

        return versions.OrderBy(v => v.Version).ToList();
    }

    public async Task<IReadOnlyList<string>> LabelAsync(string name, long version, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var response = await _client.LabelParameterVersionAsync(new LabelParameterVersionRequest { Name = name, ParameterVersion = version, Labels = [.. labels] }, cancellationToken).ConfigureAwait(false);
        return response.InvalidLabels ?? [];
    }

    public async Task<IReadOnlyList<string>> UnlabelAsync(string name, long version, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var response = await _client.UnlabelParameterVersionAsync(new UnlabelParameterVersionRequest { Name = name, ParameterVersion = version, Labels = [.. labels] }, cancellationToken).ConfigureAwait(false);
        return response.InvalidLabels ?? [];
    }

    public async Task<IReadOnlyDictionary<string, string>> GetTagsAsync(string name, CancellationToken cancellationToken)
    {
        var response = await _client.ListTagsForResourceAsync(new ListTagsForResourceRequest { ResourceType = ResourceTypeForTagging.Parameter, ResourceId = name }, cancellationToken).ConfigureAwait(false);
        return (response.TagList ?? []).ToDictionary(t => t.Key, t => t.Value ?? string.Empty, StringComparer.Ordinal);
    }

    public async Task SetTagsAsync(string name, IReadOnlyDictionary<string, string> add, IReadOnlyList<string> remove, CancellationToken cancellationToken)
    {
        if (remove.Count > 0)
        {
            await _client.RemoveTagsFromResourceAsync(new RemoveTagsFromResourceRequest { ResourceType = ResourceTypeForTagging.Parameter, ResourceId = name, TagKeys = [.. remove] }, cancellationToken).ConfigureAwait(false);
        }

        if (add.Count > 0)
        {
            await _client.AddTagsToResourceAsync(new AddTagsToResourceRequest
            {
                ResourceType = ResourceTypeForTagging.Parameter,
                ResourceId = name,
                Tags = add.Select(t => new Tag { Key = t.Key, Value = t.Value }).ToList(),
            }, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string> GetSettingAsync(string id, CancellationToken cancellationToken)
    {
        var response = await _client.GetServiceSettingAsync(new GetServiceSettingRequest { SettingId = id }, cancellationToken).ConfigureAwait(false);
        return response.ServiceSetting?.SettingValue ?? string.Empty;
    }

    public Task SetSettingAsync(string id, string value, CancellationToken cancellationToken) =>
        _client.UpdateServiceSettingAsync(new UpdateServiceSettingRequest { SettingId = id, SettingValue = value }, cancellationToken);

    public void Dispose() => _client.Dispose();

    private static ParameterInfo ToInfo(ParameterMetadata m) => new(
        m.Name,
        m.Type?.Value ?? "String",
        m.Tier?.Value ?? "Standard",
        m.Version ?? 1,
        m.LastModifiedDate,
        m.LastModifiedUser,
        m.Description,
        m.KeyId,
        m.AllowedPattern,
        m.DataType ?? "text",
        (m.Policies ?? []).Select(ToPolicy).ToList());

    private static ParameterPolicy ToPolicy(ParameterInlinePolicy p) => new(p.PolicyType ?? string.Empty, p.PolicyStatus ?? string.Empty, p.PolicyText ?? string.Empty);
}
