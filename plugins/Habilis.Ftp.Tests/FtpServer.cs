using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Habilis.Ftp.Tests;

/// <summary>A small FTP server on this computer for the tests: passive mode, MLSD or LIST, TLS both ways, over a folder.</summary>
internal sealed class FtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _sessions = [];
    private int _active;

    public FtpServer(string root)
    {
        Root = root;
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Root { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Set: TLS is on offer (and used from the first byte when <see cref="Implicit"/>).</summary>
    public X509Certificate2? Certificate { get; set; }

    public bool Implicit { get; set; }

    public bool WantsClientCertificate { get; set; }

    public string User { get; set; } = "me";

    public string Password { get; set; } = "right";

    public bool AllowsAnonymous { get; set; }

    public bool Mlsd { get; set; } = true;

    public Encoding Encoding { get; set; } = new UTF8Encoding(false);

    /// <summary>As many servers do: a rename onto a file is refused.</summary>
    public bool RefusesRenameOver { get; set; }

    /// <summary>One more connection than this gets "421 Too many".</summary>
    public int MaxConnections { get; set; } = 100;

    /// <summary>STOR stops with an error after this many bytes.</summary>
    public long? DiskFullAfter { get; set; }

    /// <summary>Waited for in the middle of every transfer.</summary>
    public Func<Task> DuringTransfer { get; set; } = () => Task.CompletedTask;

    public List<string> Commands { get; } = [];

    /// <summary>Passwords that came without encryption.</summary>
    public List<string> SeenInPlain { get; } = [];

    public List<string> ClientCertificates { get; } = [];

    public static X509Certificate2 NewCertificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12, "x"), "x", X509KeyStorageFlags.Exportable);
    }

    public string[] CommandsSeen()
    {
        lock (Commands)
        {
            return [.. Commands];
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await Task.WhenAll(_sessions).WaitAsync(TimeSpan.FromSeconds(10));
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            lock (_sessions)
            {
                _sessions.Add(Task.Run(() => ServeAsync(client)));
            }
        }
    }

    private async Task ServeAsync(TcpClient tcp)
    {
        using var client = tcp;
        var count = Interlocked.Increment(ref _active);
        try
        {
            await new Session(this, client, count > MaxConnections).RunAsync(_stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException or System.Security.Authentication.AuthenticationException)
        {
            // The client left.
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private sealed class Session(FtpServer server, TcpClient client, bool tooMany)
    {
        private Stream _control = client.GetStream();
        private TcpListener? _data;
        private bool _encrypted;
        private bool _encryptData;
        private string _cwd = "/";
        private string? _user;
        private string? _renameFrom;

        public async Task RunAsync(CancellationToken token)
        {
            if (server.Implicit)
            {
                _control = await SecureAsync(_control, token);
                _encrypted = true;
            }

            await SayAsync(tooMany ? "421 Too many connections" : "220 Test server ready");
            if (tooMany)
            {
                return;
            }

            try
            {
                while (await ReadLineAsync(token) is { } line)
                {
                    var space = line.IndexOf(' ', StringComparison.Ordinal);
                    var command = (space < 0 ? line : line[..space]).ToUpperInvariant();
                    var argument = space < 0 ? string.Empty : line[(space + 1)..];
                    lock (server.Commands)
                    {
                        server.Commands.Add(command == "PASS" ? command : line);
                    }

                    if (command == "QUIT")
                    {
                        await SayAsync("221 Bye");
                        return;
                    }

                    await HandleAsync(command, argument, token);
                }
            }
            finally
            {
                _data?.Stop();
            }
        }

        private async Task HandleAsync(string command, string argument, CancellationToken token)
        {
            switch (command)
            {
                case "AUTH" when server.Certificate is not null:
                    await SayAsync("234 Go on");
                    _control = await SecureAsync(_control, token);
                    _encrypted = true;
                    return;
                case "USER":
                    _user = argument;
                    await SayAsync("331 Password");
                    return;
                case "PASS":
                    if (!_encrypted)
                    {
                        lock (server.SeenInPlain)
                        {
                            server.SeenInPlain.Add(argument);
                        }
                    }

                    var good = _user == "anonymous" ? server.AllowsAnonymous : _user == server.User && argument == server.Password;
                    _user = good ? _user : null;
                    await SayAsync(good ? "230 Welcome" : "530 Login incorrect");
                    return;
                case "FEAT":
                    await SayAsync($"211-Features\r\n UTF8\r\n{(server.Mlsd ? " MLST type*;size*;modify*;UNIX.mode*;\r\n" : string.Empty)} MFMT\r\n211 End");
                    return;
                case "SYST":
                    await SayAsync("215 UNIX Type: L8");
                    return;
                case "OPTS" or "TYPE" or "NOOP" or "PBSZ":
                    await SayAsync("200 OK");
                    return;
                case "PROT":
                    _encryptData = argument == "P";
                    await SayAsync("200 OK");
                    return;
            }

            if (_user is null)
            {
                await SayAsync("530 Sign in first");
                return;
            }

            var path = Absolute(argument);
            var local = Local(path);
            switch (command)
            {
                case "PWD":
                    await SayAsync($"257 \"{_cwd}\" is the folder");
                    return;
                case "CWD":
                    _cwd = Directory.Exists(local) ? path : _cwd;
                    await SayAsync(Directory.Exists(local) ? "250 OK" : "550 No such folder");
                    return;
                case "EPSV":
                case "PASV":
                    _data?.Stop();
                    _data = new TcpListener(IPAddress.Loopback, 0);
                    _data.Start();
                    var port = ((IPEndPoint)_data.LocalEndpoint).Port;
                    await SayAsync(command == "EPSV" ? $"229 Entering (|||{port}|)" : $"227 Entering (127,0,0,1,{port / 256},{port % 256})");
                    return;
                case "MLSD":
                case "LIST":
                    // "LIST -a /folder": the options go before the folder.
                    var folder = argument.StartsWith('-') ? Local(Absolute(argument.Contains(' ', StringComparison.Ordinal) ? argument[(argument.IndexOf(' ', StringComparison.Ordinal) + 1)..] : string.Empty)) : local;
                    await SendAsync(new MemoryStream(server.Encoding.GetBytes(Directory.Exists(folder) ? ListOf(folder, command == "MLSD") : string.Empty)), token);
                    return;
                case "SIZE":
                    await SayAsync(File.Exists(local) ? $"213 {new FileInfo(local).Length}" : "550 No such file");
                    return;
                case "RETR" when File.Exists(local):
                    await using (var file = File.OpenRead(local))
                    {
                        await SendAsync(file, token);
                    }

                    return;
                case "STOR":
                    await ReceiveAsync(local, token);
                    return;
                case "DELE" when File.Exists(local):
                    File.Delete(local);
                    await SayAsync("250 Deleted");
                    return;
                case "RMD" when Directory.Exists(local) && !Directory.EnumerateFileSystemEntries(local).Any():
                    Directory.Delete(local);
                    await SayAsync("250 Deleted");
                    return;
                case "MKD" when !Directory.Exists(local) && Directory.Exists(Path.GetDirectoryName(local)):
                    Directory.CreateDirectory(local);
                    await SayAsync($"257 \"{path}\" made");
                    return;
                case "RNFR" when File.Exists(local) || Directory.Exists(local):
                    _renameFrom = local;
                    await SayAsync("350 To what?");
                    return;
                case "RNTO" when _renameFrom is { } from:
                    if (File.Exists(local) && server.RefusesRenameOver)
                    {
                        await SayAsync("550 File exists");
                        return;
                    }

                    if (Directory.Exists(from))
                    {
                        Directory.Move(from, local);
                    }
                    else
                    {
                        File.Move(from, local, overwrite: true);
                    }

                    await SayAsync("250 Renamed");
                    return;
                case "MFMT":
                    var parts = argument.Split(' ', 2);
                    local = Local(Absolute(parts[1]));
                    File.SetLastWriteTimeUtc(local, DateTime.ParseExact(parts[0], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
                    await SayAsync($"213 Modify={parts[0]}; {parts[1]}");
                    return;
                default:
                    await SayAsync(command is "AUTH" or "RETR" or "DELE" or "RMD" or "MKD" or "RNFR" or "RNTO" ? "550 No" : "502 Not here");
                    return;
            }
        }

        private static string ListOf(string folder, bool facts)
        {
            var text = new StringBuilder();
            foreach (var info in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                var size = (info as FileInfo)?.Length ?? 0;
                var time = info.LastWriteTimeUtc;
                text.Append(facts
                    ? string.Create(CultureInfo.InvariantCulture, $"type={(info is DirectoryInfo ? "dir" : "file")};size={size};modify={time:yyyyMMddHHmmss};UNIX.mode=0{(info is DirectoryInfo ? 755 : 644)}; {info.Name}\r\n")
                    : string.Create(CultureInfo.InvariantCulture, $"{(info is DirectoryInfo ? "drwxr-xr-x" : "-rw-r--r--")} 1 me staff {size} {time:MMM dd} {time:HH:mm} {info.Name}\r\n"));
            }

            return text.ToString();
        }

        private async Task SendAsync(Stream source, CancellationToken token)
        {
            await SayAsync("150 Here it comes");
            await using (var data = await OpenDataAsync(token))
            {
                await server.DuringTransfer();
                await source.CopyToAsync(data, token);
            }

            await SayAsync("226 Done");
        }

        private async Task ReceiveAsync(string local, CancellationToken token)
        {
            await SayAsync("150 Send it");
            var full = false;
            await using (var data = await OpenDataAsync(token))
            await using (var file = File.Create(local))
            {
                await server.DuringTransfer();
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = await data.ReadAsync(buffer, token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    full |= server.DiskFullAfter is { } limit && file.Length > limit;
                }
            }

            await SayAsync(full ? "552 Disk full" : "226 Done");
        }

        private async Task<Stream> OpenDataAsync(CancellationToken token)
        {
            var data = await _data!.AcceptTcpClientAsync(token);
            _data.Stop();
            return _encryptData ? await SecureAsync(data.GetStream(), token) : data.GetStream();
        }

        private async Task<Stream> SecureAsync(Stream inner, CancellationToken token)
        {
            var stream = new SslStream(inner, false, (_, certificate, _, _) =>
            {
                if (certificate is not null)
                {
                    lock (server.ClientCertificates)
                    {
                        server.ClientCertificates.Add(certificate.Subject);
                    }
                }

                return true;
            });
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = server.Certificate, ClientCertificateRequired = server.WantsClientCertificate }, token);
            return stream;
        }

        private string Absolute(string path) => RemotePath.Normalize(path.StartsWith('/') ? path : _cwd + "/" + path);

        private string Local(string path) => Path.Combine(server.Root, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

        private async Task SayAsync(string text) => await _control.WriteAsync(server.Encoding.GetBytes(text + "\r\n"));

        private async Task<string?> ReadLineAsync(CancellationToken token)
        {
            var line = new List<byte>();
            var one = new byte[1];
            while (await _control.ReadAsync(one, token) == 1)
            {
                if (one[0] == '\n')
                {
                    return server.Encoding.GetString([.. line]).TrimEnd('\r');
                }

                line.Add(one[0]);
            }

            return null;
        }
    }
}
