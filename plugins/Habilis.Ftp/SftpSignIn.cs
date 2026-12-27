using System.Security.Cryptography;
using HabilisTerminal.Plugins;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace Habilis.Ftp;

/// <summary>
/// Connects over SSH: checks the server's key, then signs in with the agent's keys, key files, a password, or whatever
/// the server asks (codes of a second factor). It asks the user only for what is missing.
/// </summary>
internal sealed class SftpSignIn(Site site, SignInServices services)
{
    /// <summary>How long a server may be silent. Not counted while the user is asked something.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static readonly string[] DefaultKeys = ["id_ed25519", "id_ecdsa", "id_rsa"];

    private readonly Dictionary<string, PrivateKeyFile> _keys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _skippedKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The site, with the user name once it was asked for.</summary>
    public Site Site { get; private set; } = site;

    private string SecretName => Site.Address.Server;

    public async Task<SftpRemote> OpenAsync(CancellationToken cancellationToken) =>
        new(await ConnectAsync(cancellationToken).ConfigureAwait(false), ConnectAsync);

    private async Task<SftpClient> ConnectAsync(CancellationToken cancellationToken)
    {
        var config = SshHost.Read(services.SshFolder, Site.Host);
        var host = config.HostName ?? Site.Host;
        var port = Site.Port > 0 ? Site.Port : config.Port > 0 ? config.Port : 22;
        if (Site.User is null)
        {
            var user = config.User ?? (await services.Dialogs.InputAsync($"Connect to {Site.Host}", "User:", Environment.UserName).ConfigureAwait(false))?.Trim();
            Site = Site with { User = string.IsNullOrEmpty(user) ? throw NotSignedIn() : user };
        }

        var keys = await KeysAsync(config, cancellationToken).ConfigureAwait(false);
        var takesPassword = Site.SignIn is SignIn.Automatic or SignIn.Password;
        var password = takesPassword ? services.Secrets.Get(SecretName) : null;
        string? typed = null;
        if (takesPassword && password is null && keys.Count == 0)
        {
            password = typed = await AskPasswordAsync(null).ConfigureAwait(false);
        }

        while (true)
        {
            using var attempt = new Attempt(this, host, port, keys, password);
            try
            {
                var client = await attempt.RunAsync(cancellationToken).ConfigureAwait(false);
                if ((attempt.TypedPassword ?? typed) is { } good)
                {
                    services.Secrets.Remember(SecretName, good);
                    await Passwords.OfferToSaveAsync(services, SecretName, Site.User!, good, $"{Site.User} on {Site.Host}").ConfigureAwait(false);
                }

                return client;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt.GivenUp)
                {
                    throw NotSignedIn();
                }

                if (attempt.UnknownKey is { } key)
                {
                    await TrustAsync(host, port, key).ConfigureAwait(false);
                }
                else if (ex is SshAuthenticationException)
                {
                    if (!takesPassword)
                    {
                        throw new PluginException($"“{Site.Host}” did not accept {(Site.SignIn == SignIn.Agent ? keys.Count == 0 ? "the sign-in: the SSH agent has no keys, or does not run" : "any key of the SSH agent" : "the key")} for “{Site.User}”. {ex.Message}", ex);
                    }

                    services.Secrets.Drop(SecretName);
                    var refused = password is not null || attempt.TypedPassword is not null;
                    password = typed = await AskPasswordAsync(refused ? "The server did not accept the password." : null).ConfigureAwait(false);
                }
                else
                {
                    throw RemoteErrors.Describe(ex, $"Connecting to “{Site.Host}”");
                }
            }
        }
    }

    private PluginException NotSignedIn() => new($"Not signed in to “{Site.Host}”.");

    private async Task<string> AskPasswordAsync(string? reason) =>
        await services.Dialogs.InputSecretAsync($"Connect to {Site.Host}", (reason is null ? string.Empty : reason + "\n") + $"Password of {Site.User}:").ConfigureAwait(false) ?? throw NotSignedIn();

    /// <summary>The keys to offer: the agent's first, as it needs no passphrase.</summary>
    private async Task<IReadOnlyList<IPrivateKeySource>> KeysAsync(SshHost config, CancellationToken cancellationToken)
    {
        var keys = new List<IPrivateKeySource>();
        if (Site.SignIn is SignIn.Automatic or SignIn.Agent)
        {
            keys.AddRange(await Task.Run(services.Agent.Keys, cancellationToken).ConfigureAwait(false));
        }

        if (Site.KeyFile is { } chosen && Site.SignIn is SignIn.Automatic or SignIn.KeyFile)
        {
            keys.Add(await LoadKeyAsync(KeyFiles.Expand(Site.KeyFile!), required: true).ConfigureAwait(false)
                ?? throw new PluginException($"The key “{chosen}” was not opened."));
        }

        if (Site.SignIn == SignIn.Automatic && Site.KeyFile is null)
        {
            var files = config.IdentityFiles.Count > 0 ? config.IdentityFiles.Select(KeyFiles.Expand) : DefaultKeys.Select(k => Path.Combine(services.SshFolder, k));
            foreach (var file in files.Where(File.Exists))
            {
                if (await LoadKeyAsync(file, required: false).ConfigureAwait(false) is { } key)
                {
                    keys.Add(key);
                }
            }
        }

        return keys;
    }

    private async Task<IPrivateKeySource?> LoadKeyAsync(string file, bool required)
    {
        if (_keys.TryGetValue(file, out var loaded))
        {
            return loaded;
        }

        if (_skippedKeys.Contains(file))
        {
            return null;
        }

        var secret = "key " + file;
        var passphrase = services.Secrets.Get(secret);
        string? typed = null;
        string? reason = null;
        while (true)
        {
            try
            {
                var certificate = file + "-cert.pub";
                loaded = File.Exists(certificate) ? new PrivateKeyFile(file, passphrase, certificate) : new PrivateKeyFile(file, passphrase);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return required ? throw new PluginException($"The key “{file}” cannot be read: {ex.Message}", ex) : null;
            }
            catch (Exception ex) when (ex is SshPassPhraseNullOrEmptyException || passphrase is not null)
            {
                reason = passphrase is null ? null : "That passphrase does not open the key.";
            }
            catch (Exception ex) when (ex is SshException or CryptographicException or FormatException or NotSupportedException or InvalidOperationException)
            {
                return required ? throw new PluginException($"The key “{file}” cannot be used: {ex.Message}", ex) : null;
            }

            services.Secrets.Drop(secret);
            var prompt = (reason is null ? string.Empty : reason + "\n") + $"Passphrase of {file}:" + (required ? string.Empty : "\n(Esc: go on without this key)");
            passphrase = typed = await services.Dialogs.InputSecretAsync($"Connect to {Site.Host}", prompt).ConfigureAwait(false);
            if (string.IsNullOrEmpty(passphrase))
            {
                _skippedKeys.Add(file);
                return null;
            }
        }

        _keys[file] = loaded;
        if (typed is not null)
        {
            services.Secrets.Remember(secret, typed);
            await Passwords.OfferToSaveAsync(services, secret, Path.GetFileName(file), typed, $"the key {file}").ConfigureAwait(false);
        }

        return loaded;
    }

    /// <summary>Asks about a server's key that is not known, and more sternly about one that has changed.</summary>
    private async Task TrustAsync(string host, int port, ServerKey key)
    {
        var name = SshFiles.ServerName(host, port);
        if (key.Revoked)
        {
            throw new PluginException($"The key of “{name}” is marked as revoked in known_hosts. The connection was not made.");
        }

        var fingerprint = $"{key.Type}\nSHA256:{key.Fingerprint}";
        var yes = key.Changed
            ? await services.Dialogs.ConfirmAsync(
                "The server's key has changed",
                $"{name} shows another key than before. Either the server was set up anew, or someone stands between you and it and would see your password and files. Ask the server's owner before you go on.\n\nThe new key:\n{fingerprint}",
                confirmText: "Trust the new key",
                destructive: true).ConfigureAwait(false)
            : await services.Dialogs.ConfirmAsync(
                "Is this the right server?",
                $"This is the first connection to {name}. Its key:\n{fingerprint}\n\nCompare it with what the server's owner gave you, if you can. The key is remembered, and you are warned if it changes.",
                confirmText: "Trust").ConfigureAwait(false);
        if (!yes)
        {
            throw NotSignedIn();
        }

        services.Store.TrustHostKey(name, key.Type, key.Base64);
    }

    internal sealed record ServerKey(string Type, string Base64, string Fingerprint, bool Changed, bool Revoked);

    /// <summary>One try with what is known so far.</summary>
    private sealed class Attempt(SftpSignIn owner, string host, int port, IReadOnlyList<IPrivateKeySource> keys, string? password) : IDisposable
    {
        private readonly CancellationTokenSource _silence = new();
        private bool _passwordGiven;

        public ServerKey? UnknownKey { get; private set; }

        /// <summary>A password the user typed at the server's own prompt.</summary>
        public string? TypedPassword { get; private set; }

        public bool GivenUp { get; private set; }

        public void Dispose() => _silence.Dispose();

        public async Task<SftpClient> RunAsync(CancellationToken cancellationToken)
        {
            var user = owner.Site.User!;
            var methods = new List<AuthenticationMethod>();
            if (keys.Count > 0)
            {
                methods.Add(new PrivateKeyAuthenticationMethod(user, [.. keys]));
            }

            if (password is not null)
            {
                methods.Add(new PasswordAuthenticationMethod(user, password));
            }

            var questions = new KeyboardInteractiveAuthenticationMethod(user);
            questions.AuthenticationPrompt += OnPrompt;
            methods.Add(questions);

            // The library's own limit also runs while the user looks for a code, so it is long and ours does the work.
            var info = new ConnectionInfo(host, port, user, [.. methods]) { Timeout = TimeSpan.FromMinutes(5) };
            var known = KnownKeys();
            PreferKnown(info, known);
            var client = new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(60), KeepAliveInterval = TimeSpan.FromSeconds(30) };
            client.HostKeyReceived += (_, e) => e.CanTrust = Check(e, known);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _silence.Token);
            _silence.CancelAfter(Patience);
            var connected = false;
            try
            {
                // Parts of it wait without looking at the token, so the wait is ours.
                await Task.Run(() => client.ConnectAsync(stop.Token), stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);
                info.Timeout = TimeSpan.FromSeconds(30);
                connected = true;
                return client;
            }
            finally
            {
                if (!connected)
                {
                    _ = Task.Run(client.Dispose, CancellationToken.None);
                }
            }
        }

        private List<KnownKey> KnownKeys()
        {
            var name = SshFiles.ServerName(host, port);
            var own = owner.Services.Store.HostKeys(name).Select(k => k.Split(' ')).Where(p => p.Length == 2).Select(p => new KnownKey(p[0], p[1], false)).ToList();

            // The user's later yes stands over the older line in known_hosts.
            return [.. own, .. SshFiles.KnownKeys(owner.Services.SshFolder, name).Where(k => k.Revoked || !own.Exists(o => o.Type == k.Type))];
        }

        /// <summary>Asks the server for the type of key that is known, or a known server would look new. Plain keys only, no host certificates.</summary>
        private static void PreferKnown(ConnectionInfo info, List<KnownKey> known)
        {
            var algorithms = info.HostKeyAlgorithms;
            foreach (var name in algorithms.Keys.Where(k => k.Contains("-cert-", StringComparison.Ordinal)).ToList())
            {
                algorithms.Remove(name);
            }

            var first = algorithms.Where(a => known.Exists(k => !k.Revoked && k.Type == KeyType(a.Key))).ToList();
            foreach (var (name, _) in first)
            {
                algorithms.Remove(name);
            }

            for (var i = 0; i < first.Count; i++)
            {
                algorithms.Insert(i, first[i].Key, first[i].Value);
            }
        }

        /// <summary>One RSA key signs under three names.</summary>
        private static string KeyType(string algorithm) => algorithm.StartsWith("rsa-sha2-", StringComparison.Ordinal) ? "ssh-rsa" : algorithm;

        private bool Check(HostKeyEventArgs e, List<KnownKey> known)
        {
            var type = KeyType(e.HostKeyName);
            var key = Convert.ToBase64String(e.HostKey);
            var revoked = known.Exists(k => k.Revoked && k.Key == key);
            if (!revoked && known.Exists(k => k.Type == type && k.Key == key))
            {
                return true;
            }

            UnknownKey = new ServerKey(type, key, e.FingerPrintSHA256, known.Exists(k => !k.Revoked && k.Type == type), revoked);
            return false;
        }

        /// <summary>The server's own questions: a password, a code, or several at once.</summary>
        private void OnPrompt(object? sender, AuthenticationPromptEventArgs e)
        {
            _silence.CancelAfter(Timeout.InfiniteTimeSpan);
            foreach (var prompt in e.Prompts)
            {
                var isPassword = !prompt.IsEchoed && e.Prompts.Count == 1 && prompt.Request.Contains("password", StringComparison.OrdinalIgnoreCase)
                    && !prompt.Request.Contains("one-time", StringComparison.OrdinalIgnoreCase) && !prompt.Request.Contains("new password", StringComparison.OrdinalIgnoreCase);
                if (isPassword && password is not null && !_passwordGiven)
                {
                    _passwordGiven = true;
                    prompt.Response = password;
                    continue;
                }

                var text = string.IsNullOrWhiteSpace(e.Instruction) ? prompt.Request.Trim() : $"{e.Instruction.Trim()}\n{prompt.Request.Trim()}";
                var title = $"Connect to {owner.Site.Host}";
                var answer = (prompt.IsEchoed ? owner.Services.Dialogs.InputAsync(title, text) : owner.Services.Dialogs.InputSecretAsync(title, text)).GetAwaiter().GetResult();
                if (answer is null)
                {
                    GivenUp = true;
                    throw new SshAuthenticationException("Cancelled.");
                }

                prompt.Response = answer;
                if (isPassword)
                {
                    TypedPassword = answer;
                }
            }

            _silence.CancelAfter(Patience);
        }
    }

    private SignInServices Services => services;
}

internal static class Passwords
{
    public static async Task OfferToSaveAsync(SignInServices services, string name, string user, string secret, string whose)
    {
        if (services.Secrets.CanSave
            && await services.Dialogs.ConfirmAsync("Save the password?", $"Keep the password of {whose} in Windows Credential Manager, so that it is not asked for next time?", confirmText: "Save").ConfigureAwait(false))
        {
            services.Secrets.Save(name, user, secret);
        }
    }
}
