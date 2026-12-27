using System.Collections.Concurrent;
using Habilis.Aws.Tests;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp.Tests;

internal sealed class MemorySecrets : ISecretStore
{
    public ConcurrentDictionary<string, string> Saved { get; } = new();

    public string? Read(string name) => Saved.GetValueOrDefault(name);

    public void Write(string name, string user, string secret) => Saved[name] = secret;

    public void Delete(string name) => Saved.TryRemove(name, out _);
}

/// <summary>A plugin with its own settings, passwords, SSH folder and local folder; nothing of the user's.</summary>
internal sealed class Bench : IDisposable
{
    public Bench()
    {
        Folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "habi-tests", "ftp-" + Guid.NewGuid().ToString("N"))).FullName;
        Local = Directory.CreateDirectory(Path.Combine(Folder, "local")).FullName;
        Remote = Directory.CreateDirectory(Path.Combine(Folder, "remote")).FullName;
        Ssh = Directory.CreateDirectory(Path.Combine(Folder, "ssh")).FullName;
        Plugin = new FtpPlugin { SshFolder = Ssh, Agent = new SshAgent(() => null) };
        Plugin.Initialize(Host);
        Plugin.UseSecretStore(Secrets);
    }

    public string Folder { get; }

    public string Local { get; }

    public string Remote { get; }

    public string Ssh { get; }

    public FakeHost Host { get; } = new();

    public MemorySecrets Secrets { get; } = new();

    public FtpPlugin Plugin { get; }

    public FakeProgress Progress { get; } = new();

    public async Task<FtpPanel> OpenAsync(string address) => (FtpPanel)(await Plugin.OpenAddressAsync(address, CancellationToken.None))!;

    public string LocalFile(string name, string text)
    {
        var path = Path.Combine(Local, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public string RemoteFile(string name, string text)
    {
        var path = Path.Combine(Remote, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public Task<OperationOutcome> PutAsync(FtpPanel panel, params string[] paths) =>
        panel.PutFilesAsync(paths, _ => Task.FromResult(OverwriteChoice.Overwrite), Progress, CancellationToken.None);

    public async Task<OperationOutcome> GetAsync(FtpPanel panel, string to, bool move, params string[] names)
    {
        var rows = (await Listing.AllAsync(panel)).Where(r => names.Contains(r.Name)).ToList();
        Assert.Equal(names.Length, rows.Count);
        return await panel.GetFilesAsync(new TransferRequest(rows, Directory.CreateDirectory(to).FullName, move, _ => Task.FromResult(OverwriteChoice.Overwrite)), Progress, CancellationToken.None);
    }

    public static async Task<PanelEntry> RowAsync(FtpPanel panel, string name) => (await Listing.AllAsync(panel)).Single(r => r.Name == name);

    public static async Task<List<string>> NamesAsync(FtpPanel panel) => [.. (await Listing.AllAsync(panel)).Select(r => r.Name).Order(StringComparer.Ordinal)];

    public async Task RunAsync(FtpPanel panel, string title, PanelEntry? row) =>
        await panel.Commands.Single(c => c.Title == title).Run(new PanelCommandContext(row, row is null ? [] : [row], Progress, CancellationToken.None));

    public void Dispose()
    {
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (IOException)
        {
            // Left to the next cleaning of the temporary folder.
        }
    }
}
