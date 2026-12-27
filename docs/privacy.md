# Habilis Terminal privacy policy

Last updated: 2026-12-27.

Habilis Terminal is a file manager with a PowerShell console. It runs on your computer and has no account, no
advertising and no analytics. This page says what it sends anywhere, and when.

## What stays on your computer

Your files, folders, commands, console output, settings, history and plugin data stay on your computer. They are
stored in `%APPDATA%\HabilisTerminal` and `%LOCALAPPDATA%\VoronkovLabs\HabilisTerminal`, or next to `habi.exe` in the
portable version. Habilis Terminal does not upload them.

## What is sent, and only when

- **Update checks.** The installer version asks GitHub
  (`api.github.com`, `github.com/voronkovlabs/habilis-terminal`) whether a newer release exists, and downloads it.
  The Microsoft Store version does not: the Store updates it. GitHub sees your IP address and the app's version, as
  with any web request.
- **Crash reports.** When the app crashed, the next start shows the report and asks whether to send it. Nothing is sent
  unless you choose Send. A report holds the app and Windows versions, the error and where in the code it happened,
  and the last messages the panels showed. Before it leaves your computer, your user name, computer name and profile
  folder are replaced by placeholders, folder paths are cut to their last part, and cloud resource names are removed.
  The report becomes an issue in the public GitHub repository voronkovlabs/habilis-terminal.
- **Feedback.** Send feedback (the title bar icon, or F9 > Options) sends the text you write, with the app and Windows versions, as a public
  GitHub issue in the same repository. You see the text before sending.
- **Performance diagnostics.** Off by default (setting `diagnostics.performance`). When you turn it on, timings of slow
  moments are collected and sent the same way as crash reports, masked the same way.

If a report cannot be sent directly, the app opens the prefilled GitHub page in your browser instead, and you decide
there.

## Plugins and the console

- Commands you run in the console, and programs they start, do what they do on their own; Habilis Terminal does not
  watch or send their output.
- The standard plugins talk only to the services they show, with your own credentials: the AWS plugins to Amazon Web
  Services with your AWS profiles, the GitHub plugin to GitHub with the token you give it. The credentials stay where
  you keep them (your AWS configuration, Windows Credential Manager).
- The Network plugin asks Windows for the computers on your local network and connects to the ones you open. A password
  you type goes to Windows only; it is saved, in Windows Credential Manager, if you say so.
- The FTP and SFTP plugin connects only to the servers you open. Your connections are kept in the plugin's settings,
  without passwords; a password or a key's passphrase is saved, in Windows Credential Manager, if you say so. It reads
  your SSH configuration and keys (`.ssh` in your user folder) to sign in and never changes them.
- Plugins from other authors are their authors' responsibility.

## Claude Control

`habi mcp` lets an AI assistant you run (such as Claude Code) see and drive the window. It is off by default, works only
on your computer, and you choose in Settings whether each action is asked first. What the assistant does with what it
sees is governed by that assistant's own terms.

## Children

Habilis Terminal is a tool for developers and other computer users. It does not knowingly collect any data from
children.

## Contact

Questions: open an issue at https://github.com/voronkovlabs/habilis-terminal/issues.
