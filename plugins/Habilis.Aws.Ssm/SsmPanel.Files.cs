using System.Globalization;
using System.Text;
using HabilisTerminal.Plugins;

namespace Habilis.Aws.Ssm;

/// <summary>
/// F5 between the panel and local folders (issue #448): a parameter becomes a file holding its value, a folder a folder
/// of files; files become parameters in the panel's folder, named after them.
/// </summary>
internal sealed partial class SsmPanel
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public bool CanMove => false;

    /// <summary>F5 from the panel: each value into a file, exactly as stored (SecureString decrypted).</summary>
    public async Task<OperationOutcome> GetFilesAsync(TransferRequest request, IOperationProgress progress, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(request.LocalFolder);
        var files = new List<(string Name, string RelativePath, string? Value)>();
        foreach (var entry in request.Entries)
        {
            switch (entry.Tag)
            {
                case ParameterInfo parameter:
                    files.Add((parameter.Name, ParameterPaths.LeafOf(parameter.Name), null));
                    break;
                case VersionTag version:
                    files.Add((version.Name, $"{ParameterPaths.LeafOf(version.Name)}.v{version.Version.Version.ToString(CultureInfo.InvariantCulture)}", version.Version.Value));
                    break;
                case FolderTag folder:
                    var parent = ParameterPaths.FolderOf(folder.Path);
                    var under = _cache is { } cache && ParameterPaths.IsUnderOrSelf(folder.Path, cache.Path) ? cache.Parameters : await ReadAllAsync(folder.Path, cancellationToken).ConfigureAwait(false);
                    foreach (var parameter in under.Where(p => ParameterPaths.IsUnder(p.Name, folder.Path)))
                    {
                        var relative = parent == ParameterPaths.Root ? parameter.Name.TrimStart('/') : parameter.Name[(parent.Length + 1)..];
                        files.Add((parameter.Name, relative, null));
                    }

                    break;
            }
        }

        progress.SetTotals(files.Count, null);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in files.Where(f => f.Value is null).Select(f => f.Name).Distinct(StringComparer.Ordinal).Chunk(10))
        {
            foreach (var value in await GuardAsync(() => Api.GetValuesAsync(chunk, cancellationToken), "Reading the values").ConfigureAwait(false))
            {
                values[value.Key] = value.Value;
            }
        }

        int done = 0, skipped = 0, failed = 0;
        OverwriteChoice? always = null;
        foreach (var (name, relative, known) in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Begin(name);
            var target = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || relative.Split('/').Any(s => s is "." or ".."))
            {
                failed++;
                progress.CompleteItem();
                continue;
            }

            var value = known ?? (values.TryGetValue(name, out var read) ? read : null);
            if (value is null)
            {
                failed++;
                progress.CompleteItem();
                continue;
            }

            if (File.Exists(target))
            {
                var choice = always ?? await request.AskOverwrite(target).ConfigureAwait(false);
                if (choice is OverwriteChoice.OverwriteAll or OverwriteChoice.SkipAll)
                {
                    always = choice;
                }

                if (choice == OverwriteChoice.Cancel)
                {
                    return new OperationOutcome(done, skipped + 1, failed);
                }

                if (choice is OverwriteChoice.Skip or OverwriteChoice.SkipAll)
                {
                    skipped++;
                    progress.CompleteItem();
                    continue;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, value, Utf8, cancellationToken).ConfigureAwait(false);
            progress.AddBytes(Utf8.GetByteCount(value));
            progress.CompleteItem();
            done++;
        }

        return new OperationOutcome(done, skipped, failed, failed > 0 ? $"{failed} could not be saved: gone from Parameter Store, or a name that is not a safe file name." : null);
    }

    /// <summary>
    /// F5 into the panel: each file becomes a parameter named after it in this folder (folders become folders), of the
    /// type chosen once. Standard tier, so a file must be text of at most 4 KB.
    /// </summary>
    public async Task<OperationOutcome> PutFilesAsync(IReadOnlyList<string> localPaths, Func<string, Task<OverwriteChoice>> askOverwrite, IOperationProgress progress, CancellationToken cancellationToken)
    {
        if (_history is not null || _query is not null)
        {
            throw new PluginException("Copy files into a folder view, not into versions or search results.");
        }

        var folder = _path;
        var type = await _host.Dialogs.ChooseAsync("Type of the new parameters", Types, "String").ConfigureAwait(false);
        if (type is null)
        {
            return new OperationOutcome(0, localPaths.Count, 0);
        }

        var items = new List<(string File, string Name)>();
        foreach (var local in localPaths)
        {
            if (Directory.Exists(local))
            {
                var top = ParameterPaths.Join(folder, ParameterPaths.LeafFromFileName(Path.GetFileName(local.TrimEnd(Path.DirectorySeparatorChar))));
                foreach (var file in Directory.EnumerateFiles(local, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(local, file).Split(Path.DirectorySeparatorChar).Select(ParameterPaths.LeafFromFileName);
                    items.Add((file, top + "/" + string.Join('/', relative)));
                }
            }
            else
            {
                items.Add((local, ParameterPaths.Join(folder, ParameterPaths.LeafFromFileName(Path.GetFileName(local)))));
            }
        }

        progress.SetTotals(items.Count, items.Sum(i => new FileInfo(i.File).Length));
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in items.Select(i => i.Name).Chunk(10))
        {
            existing.UnionWith((await GuardAsync(() => Api.GetValuesAsync(chunk, cancellationToken), "Checking the names").ConfigureAwait(false)).Keys);
        }

        int done = 0, skipped = 0;
        var problems = new List<string>();
        OverwriteChoice? always = null;
        foreach (var (file, name) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Begin(name);
            var problem = ParameterPaths.Invalid(name) ?? await FileProblemAsync(file, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
            {
                problems.Add($"{Path.GetFileName(file)}: {problem}");
                progress.CompleteItem();
                continue;
            }

            var overwrite = existing.Contains(name);
            if (overwrite)
            {
                var choice = always ?? await askOverwrite(name).ConfigureAwait(false);
                if (choice is OverwriteChoice.OverwriteAll or OverwriteChoice.SkipAll)
                {
                    always = choice;
                }

                if (choice == OverwriteChoice.Cancel)
                {
                    return Outcome(done, skipped + 1, problems);
                }

                if (choice is OverwriteChoice.Skip or OverwriteChoice.SkipAll)
                {
                    skipped++;
                    progress.CompleteItem();
                    continue;
                }
            }

            var value = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            try
            {
                await GuardAsync(() => Api.PutAsync(new ParameterWrite(name, value, type, "Standard", KeyId: type == "SecureString" ? DefaultKey : null), overwrite, cancellationToken), $"Writing {name}").ConfigureAwait(false);
                done++;
            }
            catch (PluginException ex)
            {
                problems.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }

            progress.AddBytes(new FileInfo(file).Length);
            progress.CompleteItem();
        }

        _cache = null;
        _virtualFolders.RemoveWhere(f => items.Any(i => ParameterPaths.IsUnder(i.Name, f)));
        return Outcome(done, skipped, problems);
    }

    private static OperationOutcome Outcome(int done, int skipped, List<string> problems) =>
        new(done, skipped, problems.Count, problems.Count > 0 ? string.Join("\n", problems.Take(10)) + (problems.Count > 10 ? $"\n… and {problems.Count - 10} more" : string.Empty) : null);

    /// <summary>Why a file cannot be a Standard parameter's value, or null.</summary>
    private static async Task<string?> FileProblemAsync(string file, CancellationToken cancellationToken)
    {
        var info = new FileInfo(file);
        if (info.Length == 0)
        {
            return "empty; Parameter Store does not keep empty values";
        }

        if (info.Length > StandardValueLimit + 3)
        {
            return "larger than 4 KB; create it with Shift+F4 in the Advanced tier";
        }

        var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
        if (bytes.Contains((byte)0))
        {
            return "not a text file";
        }

        return Encoding.UTF8.GetByteCount(Encoding.UTF8.GetString(bytes).TrimStart('﻿')) > StandardValueLimit
            ? "larger than 4 KB; create it with Shift+F4 in the Advanced tier"
            : null;
    }
}
