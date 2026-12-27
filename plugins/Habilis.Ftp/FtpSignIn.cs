using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentFTP;
using FluentFTP.Exceptions;
using HabilisTerminal.Plugins;

namespace Habilis.Ftp;

/// <summary>Connects to an FTP server: turns encryption on, checks the certificate, signs in. What worked is used for the further connections.</summary>
internal sealed class FtpSignIn(Site site, SignInServices services)
{
    private const string Anonymous = "anonymous";

    private X509Certificate2? _own;
    private bool _plain;

    // See NamedAsync.
    private (string Name, string Fingerprint)? _named;
    private bool _namedFailed;

    /// <summary>The site, with the user name once it was asked for.</summary>
    public Site Site { get; private set; } = site;

    private string SecretName => Site.Address.Server;

    private string ServerName => $"{Site.Host}:{Site.Address.ActualPort}";

    private bool IsAnonymous => Site.SignIn == SignIn.Anonymous || Site.User is null or Anonymous;

    public async Task<FtpRemote> OpenAsync(CancellationToken cancellationToken)
    {
        var client = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var home = RemotePath.Normalize(await client.GetWorkingDirectory(cancellationToken).ConfigureAwait(false) ?? "/");
            return new FtpRemote(client, home, Site.Parallel, ConnectAsync);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private async Task<AsyncFtpClient> ConnectAsync(CancellationToken cancellationToken)
    {
        _own ??= await OwnCertificateAsync().ConfigureAwait(false);
        _plain = _plain || (Site.Protocol == Protocol.Ftp && services.Store.IsPlainAllowed(ServerName));
        string? typed = null;
        string? reason = null;
        while (true)
        {
            var password = IsAnonymous ? "anonymous@" : services.Secrets.Get(SecretName);
            if (password is null)
            {
                password = typed = await services.Dialogs.InputSecretAsync($"Connect to {Site.Host}", (reason is null ? string.Empty : reason + "\n") + $"Password of {Site.User}:").ConfigureAwait(false)
                    ?? throw NotSignedIn();
                services.Secrets.Remember(SecretName, typed);
            }

            X509Certificate2? refused = null;
            var problems = SslPolicyErrors.None;
            X509Certificate2? accepted = null;
            var named = _named;
            var client = Create(password, _plain && Site.Protocol == Protocol.Ftp, named);
            client.ValidateCertificate += (_, e) =>
            {
                // Under a borrowed name nothing else is checked, so it has to be the certificate that passed before.
                e.Accept = named is { } known
                    ? Fingerprint(e.Certificate) == known.Fingerprint
                    : e.PolicyErrors == SslPolicyErrors.None || services.Store.IsTrustedCertificate(ServerName, Fingerprint(e.Certificate));
                if (e.Accept)
                {
                    accepted ??= X509CertificateLoader.LoadCertificate(e.Certificate.GetRawCertData());
                }
                else
                {
                    refused = X509CertificateLoader.LoadCertificate(e.Certificate.GetRawCertData());
                    problems = e.PolicyErrors;
                }
            };
            try
            {
                await client.Connect(cancellationToken).ConfigureAwait(false);
                if (typed is not null && !IsAnonymous)
                {
                    await Passwords.OfferToSaveAsync(services, SecretName, Site.User!, typed, $"{Site.User} on {Site.Host}").ConfigureAwait(false);
                }

                return named is null && accepted is not null && !_namedFailed && IPAddress.TryParse(Site.Host, out _)
                    ? await NamedAsync(client, accepted, password, cancellationToken).ConfigureAwait(false)
                    : client;
            }
            catch (Exception ex)
            {
                client.Dispose();
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                if (refused is not null && named is not null)
                {
                    _named = null; // another certificate than a moment ago: from the start, with all the checks
                }
                else if (refused is not null)
                {
                    await TrustAsync(refused, problems).ConfigureAwait(false);
                }
                else if (ex is FtpSecurityNotAvailableException && Site.Protocol == Protocol.Ftp)
                {
                    await AllowPlainAsync().ConfigureAwait(false);
                }
                else if (ex is FtpSecurityNotAvailableException)
                {
                    throw new PluginException($"“{Site.Host}” has no encryption (TLS). Choose the protocol FTP to connect without it.", ex);
                }
                else if (ex is FtpAuthenticationException)
                {
                    reason = "The server did not accept the user or the password.";
                    if (IsAnonymous)
                    {
                        await AskUserAsync().ConfigureAwait(false);
                        reason = null;
                    }

                    // A saved password that no longer fits must not come back in the next round.
                    services.Secrets.Drop(SecretName);
                    password = typed = await services.Dialogs.InputSecretAsync($"Connect to {Site.Host}", (reason is null ? string.Empty : reason + "\n") + $"Password of {Site.User}:").ConfigureAwait(false)
                        ?? throw NotSignedIn();
                    services.Secrets.Remember(SecretName, typed);
                }
                else
                {
                    throw RemoteErrors.Describe(ex, $"Connecting to “{Site.Host}”");
                }
            }
        }
    }

    private PluginException NotSignedIn() => new($"Not signed in to “{Site.Host}”.");

    /// <summary>
    /// Strict servers take a data connection only if it resumes the TLS session of the control connection, and Windows
    /// resumes sessions only with a server that has a name. A server opened by its IP address gets one from the
    /// certificate it has just shown, and the connection is made again. If that fails, the first connection stays.
    /// </summary>
    private async Task<AsyncFtpClient> NamedAsync(AsyncFtpClient first, X509Certificate2 certificate, string password, CancellationToken cancellationToken)
    {
        var name = certificate.GetNameInfo(X509NameType.DnsName, forIssuer: false)?.Replace("*.", "ftp.", StringComparison.Ordinal);
        if (string.IsNullOrEmpty(name) || Uri.CheckHostName(name) != UriHostNameType.Dns)
        {
            name = "ftp-server.invalid";
        }

        var named = (Name: name, Fingerprint: Fingerprint(certificate));
        var second = Create(password, plain: false, named);
        second.ValidateCertificate += (_, e) => e.Accept = Fingerprint(e.Certificate) == named.Fingerprint;
        try
        {
            await second.Connect(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            second.Dispose();
            _namedFailed = true;
            return first;
        }
        catch
        {
            second.Dispose();
            throw;
        }

        first.Dispose();
        _named = named;
        return second;
    }

    private AsyncFtpClient Create(string password, bool plain, (string Name, string Fingerprint)? named)
    {
        var client = new AsyncFtpClient(Site.Host, new NetworkCredential(IsAnonymous ? Anonymous : Site.User, password), Site.Address.ActualPort)
        {
            Encoding = Encodings.Get(Site.Encoding),
        };
        var config = client.Config;
        config.EncryptionMode = Site.Protocol == Protocol.FtpImplicitTls ? FtpEncryptionMode.Implicit : plain ? FtpEncryptionMode.None : FtpEncryptionMode.Explicit;
        config.DataConnectionEncryption = true;
        config.DataConnectionType = Site.Active ? FtpDataConnectionType.AutoActive : FtpDataConnectionType.AutoPassive;
        config.ConnectTimeout = config.ReadTimeout = config.DataConnectionConnectTimeout = config.DataConnectionReadTimeout = 20_000;
        config.RetryAttempts = 1;
        config.TimeConversion = FtpDate.ServerTime;

        // A name is sent as it is or not at all. The other checks would quietly change it: "100%25" into "100%".
        config.SanitizeMode = FtpSanitize.Throw;
        config.SanitizeUrlEncoding = false;
        config.SanitizeTraversal = false;
        config.SanitizeUnicodeSpoofing = false;
        if (named is { } server)
        {
            client.ConfigureAuthentication += (_, e) => e.Options.TargetHost = server.Name;
        }

        if (_own is not null)
        {
            config.ClientCertificates.Add(_own);
        }

        return client;
    }

    private async Task AskUserAsync()
    {
        var user = (await services.Dialogs.InputAsync($"Connect to {Site.Host}", "The server does not let everyone in.\nUser:").ConfigureAwait(false))?.Trim();
        Site = Site with { User = string.IsNullOrEmpty(user) ? throw NotSignedIn() : user, SignIn = SignIn.Password };
    }

    private async Task AllowPlainAsync()
    {
        if (!IsAnonymous)
        {
            if (!await services.Dialogs.ConfirmAsync(
                "The server has no encryption",
                $"{Site.Host} offers only plain FTP: the password of {Site.User} and all files would travel so that anyone on the way can read them. Connect all the same?",
                confirmText: "Connect without encryption",
                destructive: true).ConfigureAwait(false))
            {
                throw NotSignedIn();
            }

            services.Store.AllowPlain(ServerName);
        }

        _plain = true;
    }

    private async Task TrustAsync(X509Certificate2 certificate, SslPolicyErrors problems)
    {
        var why = problems.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? $"It is made out to another name than {Site.Host}." : "Nobody Windows trusts vouches for it; many servers make their own.";
        if (!await services.Dialogs.ConfirmAsync(
            "Is this the right server?",
            $"The certificate of {ServerName} cannot be checked. {why}\n\nSubject: {certificate.Subject}\nIssuer: {certificate.Issuer}\nValid: {certificate.NotBefore:d} to {certificate.NotAfter:d}\nSHA256: {Fingerprint(certificate)}\n\nCompare it with what the server's owner gave you, if you can. It is remembered, and you are asked again if it changes.",
            confirmText: "Trust",
            destructive: true).ConfigureAwait(false))
        {
            throw NotSignedIn();
        }

        services.Store.TrustCertificate(ServerName, Fingerprint(certificate));
    }

    private static string Fingerprint(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>The user's certificate for servers that want one.</summary>
    private async Task<X509Certificate2?> OwnCertificateAsync()
    {
        if (Site.KeyFile is null || Site.SignIn is not (SignIn.KeyFile or SignIn.Automatic))
        {
            return null;
        }

        var file = KeyFiles.Expand(Site.KeyFile);
        var secret = "key " + file;
        var passphrase = services.Secrets.Get(secret);
        string? typed = null;
        while (true)
        {
            try
            {
                var certificate = Load(file, passphrase);
                if (typed is not null)
                {
                    services.Secrets.Remember(secret, typed);
                    await Passwords.OfferToSaveAsync(services, secret, Path.GetFileName(file), typed, $"the certificate {file}").ConfigureAwait(false);
                }

                return certificate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new PluginException($"The certificate “{file}” cannot be read: {ex.Message}", ex);
            }
            catch (CryptographicException) when (typed is null || typed.Length > 0)
            {
                services.Secrets.Drop(secret);
                passphrase = typed = await services.Dialogs.InputSecretAsync($"Connect to {Site.Host}", (typed is null ? string.Empty : "That password does not open it.\n") + $"Password of the certificate {file}:").ConfigureAwait(false)
                    ?? throw NotSignedIn();
            }
            catch (CryptographicException ex)
            {
                throw new PluginException($"The certificate “{file}” cannot be used: {ex.Message}", ex);
            }
        }
    }

    private static X509Certificate2 Load(string file, string? passphrase)
    {
        if (!Path.GetExtension(file).Equals(".pem", StringComparison.OrdinalIgnoreCase))
        {
            return X509CertificateLoader.LoadPkcs12FromFile(file, passphrase);
        }

        // Windows cannot sign in with a key that is only in memory: it takes a round through PKCS#12.
        using var certificate = passphrase is null ? X509Certificate2.CreateFromPemFile(file) : X509Certificate2.CreateFromEncryptedPemFile(file, passphrase);
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
    }
}
