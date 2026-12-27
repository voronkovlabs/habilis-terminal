# FTP and SFTP plugin

Files on FTP, FTPS and SFTP servers as folders (issue #499). SFTP is on [SSH.NET](https://github.com/sshnet/SSH.NET), FTP
and FTPS on [FluentFTP](https://github.com/robinrodricks/FluentFTP): .NET's own FTP client is obsolete and knows no SFTP.

Open **FTP and SFTP** from a drive menu (Alt+F1 / Alt+F2) or F11 for the list of connections, or type an address on the
command line:

| Address | What it is |
|---|---|
| `sftp://user@host/folder` | files over SSH, port 22 |
| `ftp://user@host/folder` | FTP, port 21: with TLS when the server has it; without it the password is sent only after a yes |
| `ftpes://user@host/folder` | FTP that must switch to TLS |
| `ftps://user@host/folder` | FTP inside TLS from the first byte, port 990 |

Without a user FTP signs in anonymously. A path is written as it is, without percent codes. A name from `~/.ssh/config`
works as a host.

- **In the list of connections:** Enter connects, **Shift+F4** or **F7** adds a connection, **F4** edits it, **F8** removes
  it with its saved password. A server opened by address is added.
- **On a server:** **F5** / **F6** copy and move both ways, with folders, **F7** makes a folder, **F8** deletes,
  **Shift+F6** renames or moves on the server, **Ctrl+A** changes permissions, F3 views a file.

A file arrives under a temporary name (`.habi-part`) and takes its own once it is whole, so a broken transfer leaves the
old file as it was. Times and permissions are kept. A link inside a folder is not followed, and deleting a link leaves
what it leads to.

## Signing in

| Way | SFTP | FTP, FTPS |
|---|---|---|
| Automatic | SSH agent, keys in `~/.ssh` and those `~/.ssh/config` names, then the server's questions or a password | password, or anonymous without a user |
| Password | password, or the server's questions (one-time codes) | password |
| Key file | OpenSSH, PEM or PuTTY `.ppk`, with a passphrase; a certificate `<key>-cert.pub` beside it is used | a client certificate, `.pfx` or `.pem` (FTPS) |
| SSH agent | the Windows OpenSSH agent | |

- **Server keys** are checked against `~/.ssh/known_hosts` (read only) and the plugin's own list. An unknown key is asked
  about once; a changed one brings a warning; a revoked one is refused. TLS certificates Windows does not trust are asked
  about once too.
- **Passwords** stay in memory while the app runs, and go to Windows Credential Manager only after a yes. They are never
  in the settings.

Not supported: SCP, WebDAV, proxies and jump hosts, Kerberos, `Match` and `Include` in the SSH configuration, editing a
remote file with F4.

## Test plan

`Habilis.Ftp.Tests` runs an FTP server of its own on this computer. `LiveServerTests` need real OpenSSH, vsftpd and
ProFTPD: `.github/workflows/ftp-servers.yml` sets them up on a throwaway machine. By hand, against a server of yours:

1. Shift+F4: add it; Enter: the key or certificate is asked about, then the password, then whether to keep it.
2. Copy a folder there and back, replace a file, cancel a big one.
3. Close the app, open it again, Enter: nothing is asked.
4. Turn the network off, press Ctrl+R: a plain message; turn it on, Ctrl+R: the list is back.
