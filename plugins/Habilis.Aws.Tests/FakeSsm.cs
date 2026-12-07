using System.Runtime.CompilerServices;
using Amazon.SimpleSystemsManagement.Model;
using Habilis.Aws.Ssm;

namespace Habilis.Aws.Tests;

/// <summary>
/// Parameter Store in memory: parameters with all their versions, labels and tags, DescribeParameters filters as AWS
/// applies them, so the panel can be checked without a network (issue #448).
/// </summary>
internal sealed class FakeSsm : ISsmApi
{
    private readonly object _gate = new();

    public Dictionary<string, List<ParameterVersion>> Parameters { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, Dictionary<string, string>> TagsByName { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> Settings { get; } = new(StringComparer.Ordinal)
    {
        [SsmPanel.DefaultTierSetting] = "Standard",
        [SsmPanel.HighThroughputSetting] = "false",
    };

    public int PageSize { get; init; } = 50;

    public Exception? DescribeError { get; set; }

    public List<(string? Path, ParameterQuery? Query)> Describes { get; } = [];

    public List<(ParameterWrite Parameter, bool Overwrite)> Puts { get; } = [];

    public List<IReadOnlyList<string>> Deletes { get; } = [];

    public List<(string Id, string Value)> SettingChanges { get; } = [];

    /// <summary>Adds a parameter's first version as AWS would after PutParameter.</summary>
    public FakeSsm Add(string name, string value, string type = "String", string tier = "Standard", string? description = null, string? keyId = null)
    {
        Parameters[name] = [new ParameterVersion(1, value, type, tier, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), "arn:aws:iam::123456789012:user/alice", description, [], type == "SecureString" ? keyId ?? "alias/aws/ssm" : null)];
        return this;
    }

    public async IAsyncEnumerable<IReadOnlyList<ParameterInfo>> DescribeAsync(string? path, ParameterQuery? query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        List<ParameterInfo> matching;
        lock (_gate)
        {
            Describes.Add((path, query));
            if (DescribeError is not null)
            {
                throw DescribeError;
            }

            matching = Parameters
                .Where(p => path is null or "/" || p.Key.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal))
                .Where(p => Matches(p.Key, p.Value, query))
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => Info(p.Key, p.Value[^1]))
                .ToList();
        }

        for (var i = 0; i < matching.Count; i += PageSize)
        {
            yield return matching.Skip(i).Take(PageSize).ToList();
        }
    }

    private static bool Matches(string name, List<ParameterVersion> versions, ParameterQuery? query)
    {
        if (query is null)
        {
            return true;
        }

        var current = versions[^1];
        return (query.NameContains is null || name.Contains(query.NameContains, StringComparison.Ordinal))
            && (query.Type is null || current.Type == query.Type)
            && (query.Tier is null || current.Tier == query.Tier)
            && (query.DataType is null || current.DataType == query.DataType)
            && (query.KeyId is null || current.KeyId == query.KeyId)
            && (query.Label is null || versions.Any(v => v.Labels.Contains(query.Label)));
    }

    private static ParameterInfo Info(string name, ParameterVersion v) =>
        new(name, v.Type, v.Tier, v.Version, v.Modified, v.ModifiedBy, v.Description, v.KeyId, v.AllowedPattern, v.DataType, v.Policies);

    public Task<IReadOnlyDictionary<string, string>> GetValuesAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        Assert.True(names.Count <= 10, "GetParameters takes at most 10 names.");
        lock (_gate)
        {
            IReadOnlyDictionary<string, string> values = names.Where(Parameters.ContainsKey).Distinct().ToDictionary(n => n, n => Parameters[n][^1].Value, StringComparer.Ordinal);
            return Task.FromResult(values);
        }
    }

    public Task<long> PutAsync(ParameterWrite parameter, bool overwrite, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Puts.Add((parameter, overwrite));
            if (Parameters.TryGetValue(parameter.Name, out var versions))
            {
                if (!overwrite)
                {
                    throw new ParameterAlreadyExistsException("The parameter already exists. To overwrite this value, set the overwrite option in the request to true.");
                }

                var last = versions[^1];
                if (last.Tier == "Advanced" && parameter.Tier == "Standard")
                {
                    throw new Amazon.SimpleSystemsManagement.AmazonSimpleSystemsManagementException("This parameter uses the advanced-parameter tier. You can't downgrade a parameter from the advanced-parameter tier to the standard-parameter tier.");
                }

                versions.Add(Version(parameter, last.Version + 1, last));
                return Task.FromResult(last.Version + 1);
            }

            Parameters[parameter.Name] = [Version(parameter, 1, null)];
            if (parameter.Tags is { Count: > 0 } tags)
            {
                TagsByName[parameter.Name] = new Dictionary<string, string>(tags, StringComparer.Ordinal);
            }

            return Task.FromResult(1L);
        }
    }

    private static ParameterVersion Version(ParameterWrite p, long number, ParameterVersion? previous)
    {
        var policies = p.Policies is null ? previous?.Policies : PoliciesOf(p.Policies);
        return new ParameterVersion(number, p.Value, p.Type, p.Tier, DateTime.UtcNow, "arn:aws:sts::123456789012:assumed-role/Admin/me", p.Description ?? previous?.Description, [], p.KeyId, p.AllowedPattern ?? previous?.AllowedPattern, p.DataType, policies);
    }

    private static List<ParameterPolicy> PoliciesOf(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.EnumerateArray().Select(e => new ParameterPolicy(e.GetProperty("Type").GetString()!, "Pending", e.GetRawText())).ToList();
    }

    public Task<IReadOnlyList<string>> DeleteAsync(IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        Assert.True(names.Count <= 10, "DeleteParameters takes at most 10 names.");
        lock (_gate)
        {
            Deletes.Add(names);
            IReadOnlyList<string> missing = names.Where(n => !Parameters.Remove(n)).ToList();
            return Task.FromResult(missing);
        }
    }

    public Task<IReadOnlyList<ParameterVersion>> HistoryAsync(string name, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Parameters.TryGetValue(name, out var versions)
                ? Task.FromResult<IReadOnlyList<ParameterVersion>>(versions.ToList())
                : Task.FromException<IReadOnlyList<ParameterVersion>>(new ParameterNotFoundException($"Parameter {name} not found."));
        }
    }

    public Task<IReadOnlyList<string>> LabelAsync(string name, long version, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var versions = Parameters[name];
            var invalid = labels.Where(l => char.IsDigit(l[0]) || l.StartsWith("aws", StringComparison.OrdinalIgnoreCase)).ToList();
            var valid = labels.Except(invalid).ToList();
            for (var i = 0; i < versions.Count; i++)
            {
                var v = versions[i];
                var kept = v.Labels.Except(valid).ToList();
                versions[i] = v with { Labels = v.Version == version ? [.. kept, .. valid] : kept };
            }

            return Task.FromResult<IReadOnlyList<string>>(invalid);
        }
    }

    public Task<IReadOnlyList<string>> UnlabelAsync(string name, long version, IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            var versions = Parameters[name];
            var index = versions.FindIndex(v => v.Version == version);
            var v = versions[index];
            versions[index] = v with { Labels = v.Labels.Except(labels).ToList() };
            return Task.FromResult<IReadOnlyList<string>>(labels.Except(v.Labels).ToList());
        }
    }

    public Task<IReadOnlyDictionary<string, string>> GetTagsAsync(string name, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(TagsByName.GetValueOrDefault(name) ?? [], StringComparer.Ordinal));
        }
    }

    public Task SetTagsAsync(string name, IReadOnlyDictionary<string, string> add, IReadOnlyList<string> remove, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!TagsByName.TryGetValue(name, out var tags))
            {
                TagsByName[name] = tags = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            foreach (var key in remove)
            {
                tags.Remove(key);
            }

            foreach (var tag in add)
            {
                tags[tag.Key] = tag.Value;
            }

            return Task.CompletedTask;
        }
    }

    public Task<string> GetSettingAsync(string id, CancellationToken cancellationToken) => Task.FromResult(Settings[id]);

    public Task SetSettingAsync(string id, string value, CancellationToken cancellationToken)
    {
        SettingChanges.Add((id, value));
        Settings[id] = value;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
    }
}
