# Network plugin

The computers on the Windows network and the folders they share, as Far Manager's Network plugin shows them (issue
#496). It is about Windows shares only: no FTP, SFTP or WebDAV.

Open **Network** from a drive menu (Alt+F1 / Alt+F2) or F11, type `net:` on the command line, or `cd \\server` to go to a
computer at once.

- **Enter** on a computer lists its shared folders. Enter on one opens `\\server\share` as an ordinary folder: copying,
  viewing, searching and the console all work there. ".." at the top of the share returns to the computer's list.
- **F4** connects as another user. A computer that refuses the current user asks for one by itself.
- **F5** maps the shared folder to a drive letter, for now or for every sign-in.
- **F7** adds a computer by name or IP address. A computer opened by name is added too.
- **F8** on a shared folder with a drive letter disconnects the drive; on a computer you added, removes it from the list.
- **Ctrl+H** shows or hides hidden shares, such as `C$`.
- **Ctrl+R** asks the network for computers again (about 10 seconds); new ones appear as they answer, and those that no
  longer answer leave the list. **Ctrl+Shift+C** copies `\\server\share`.

## Where the computers come from

- **Network:** what Windows itself discovers, as in Explorer's Network folder. Windows does not look on a network marked
  public, nor with network discovery turned off, and then finds nothing. The search runs beside the list. Older
  computers that only Windows' Network folder knows may come up to half a minute later.
- **Drive Z:** computers your network drives are on.
- **Added:** computers you added or opened by name. They are kept in the plugin's settings.

## Passwords

A password goes to Windows only. After a sign-in the plugin asks whether to keep it in Windows Credential Manager, where
Explorer keeps such passwords too (remove it in Control Panel > Credential Manager). The plugin itself stores none.

Windows connects to one computer as one user at a time: to change the user, disconnect its drives and leave its folders
first.

## Test plan

1. On a private network with another computer: `net:` lists it within some seconds, with "Network" beside it.
2. Enter on it, then on a share: an ordinary folder opens, and the console follows. ".." returns with the cursor on the share.
3. A computer that needs a password: a wrong one asks again, a right one opens it.
4. F5 gives a share a letter; the drive menu shows it. F8 disconnects it.
5. Switch a computer on or off, wait a little, Ctrl+R in the list: it appears, or is gone when the search ends.
6. F7 with the name of a computer that is off, then Enter: a plain message, and Cancel on the waiting card works.
