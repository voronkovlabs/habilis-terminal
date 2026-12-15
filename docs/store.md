# Microsoft Store

How Habilis Terminal gets into the Microsoft Store (issue #442), and the texts for the listing.

## How the package is built

- `packaging/msix/AppxManifest.xml` is the manifest template; `tools/msix/New-Msix.ps1` turns a `dotnet publish` folder
  (with `plugins`) into an `.msix`: Store assets drawn from `Assets/habi.ico`, `resources.pri`, makeappx. It is unsigned:
  the Store signs what it publishes.
- `.github/workflows/msix.yml` runs on every release tag and by hand (Actions > msix > Run workflow). It packs x64 and
  arm64 and a `HabilisTerminal-<version>.msixbundle` (artifact `msix-<version>`), then a second job signs a copy with a
  throwaway certificate, installs it on the runner, starts it, checks the `habi.exe` alias and runs the Windows App
  Certification Kit (its findings are in the log and in the `msix-check-<version>` artifact).
- In the package the app never updates itself: Check for updates says the Store updates it (`Updates/StorePackage.cs`).
- The package identity comes from Partner Center. Set the repository variables `MSIX_IDENTITY_NAME`, `MSIX_PUBLISHER`
  and `MSIX_PUBLISHER_DISPLAY_NAME` (Settings > Secrets and variables > Actions > Variables) to the values on the app's
  Product identity page; without them the package has placeholders and only works for tests.

## The owner's steps

1. Open a developer account at https://partner.microsoft.com (Windows and Xbox > individual), and confirm your identity.
2. Apps and games > New product > MSIX or PWA app > reserve the name **Habilis Terminal**.
3. The app > Product management > Product identity: give Claude **Package/Identity/Name**, **Package/Identity/Publisher**
   and **Package/Properties/PublisherDisplayName** (or set them as the repository variables above).
4. After the next release (or a run by hand), take `HabilisTerminal-<version>.msixbundle` from the `msix-<version>`
   artifact of the msix workflow.
5. Start a submission:
   - **Pricing and availability:** free; all markets or your choice.
   - **Properties:** category Developer tools; privacy policy URL below.
   - **Age ratings:** the questionnaire (answers below).
   - **Packages:** upload the `.msixbundle`.
   - **Store listings (English):** the texts and screenshots below.
   - **Submission options > Notes for certification:** the restricted-capability notes below.
6. Submit. Certification usually takes a few days; questions from the reviewers come by e-mail.

## Listing texts

**Privacy policy URL:** https://github.com/voronkovlabs/habilis-terminal/blob/main/docs/privacy.md

**Short description** (up to 100 characters on some surfaces):
A two-panel file manager with a real PowerShell 7 console: Far Manager's keys, VS Code's looks.

**Description:**

Habilis Terminal is a two-panel file manager for Windows with a real PowerShell 7 console underneath. It works with Far
Manager's keys and looks like VS Code.

Panels
- Fast, custom-drawn file lists: 100,000 files show their first screen in about 25 ms.
- Far's view modes and sorting, quick search, an info panel and a quick view.
- Folder sizes counted in the background; selection by mask or by type (pictures, music, documents, code…).

Files
- Copy, move, delete and attributes run in the background with progress, pause and conflict questions.
- Find file by name, type and text, also inside archives, with results shaped like Visual Studio's.
- A fast viewer for files of any size (text and hex), and an editor with syntax colours that saves byte for byte.

Console
- PowerShell 7 through ConPTY, drawn by the app's own terminal emulator.
- The console and the panels stay in sync: cd moves the panel, and moving in a panel moves the shell.
- Several consoles in tabs, each with its own panels.

Plugins
- Archives (zip, 7z, rar, tar…), Amazon S3, SQS and SageMaker, GitHub, PowerShell context, Task Manager, GPU monitor.
- Plugins load and unload while the app runs; an SDK lets you write your own.

Looks
- VS Code Dark and Light Modern follow the Windows mode; any VS Code colour theme works.

Requires PowerShell 7 (free, from Microsoft): winget install Microsoft.PowerShell.

Open source under the MIT license: https://github.com/voronkovlabs/habilis-terminal

**What's new in this version:** the release notes of the GitHub release.

**Keywords** (at most seven, and no other product's name: certification refused "Far Manager", #455): file manager,
two panel, orthodox file manager, PowerShell, terminal, console, commander.

**Screenshots:** `docs/screenshots/main.png`, `find.png`, `editor.png`, `light.png` (1200×800 or larger, no personal
data in them).

**Website** (Properties): https://github.com/voronkovlabs/habilis-terminal

**Support contact info** (Properties): https://github.com/voronkovlabs/habilis-terminal/issues

It goes in the app's own details: Properties > Support info > "Use different details for this app" > Support contact
info. The second refusal (2026-12-15, #455) asked for it there, not only at the account level.

## Notes for certification

> Habilis Terminal is a file manager with an embedded PowerShell 7 console (a terminal emulator over ConPTY), like
> Windows Terminal.
>
> runFullTrust: it is a desktop (Win32) application that starts PowerShell and the programs the user runs in it, and
> manages files anywhere on the user's disks.
>
> unvirtualizedResources: used only to turn off write virtualization (desktop6:FileSystemWriteVirtualization and
> desktop6:RegistryWriteVirtualization set to disabled).
>
> First, Habilis Terminal is a file manager, in the spirit of Far Manager and Total Commander. The user copies (F5),
> moves (F6), creates (F7), edits (F4) and deletes files and folders anywhere on their disks, including in %APPDATA%
> and %LOCALAPPDATA%, where other applications keep their settings. With file-system write virtualization on, new files
> and folders the user makes there through our panels would go to the package's private store instead: the application
> they belong to would never see them, Explorer would not show them, and they would be deleted when our app is
> uninstalled. A file manager must act on the real files, as Explorer does.
>
> Second, Habilis Terminal hosts a real PowerShell 7 console over
> ConPTY, and in it the user runs their own command-line tools, which are not part of our package: PowerShell itself,
> git, winget, dotnet, npm, pip, the AWS and Azure CLIs. These tools keep their history, settings, credentials and
> caches in the user's real %APPDATA%, %LOCALAPPDATA% and HKCU, and must see the same data whether they run in our
> console, in Windows Terminal or in any other console. With write virtualization on, whatever they write while
> started from our app would go to the package's private store instead: the PowerShell history (PSReadLine), tool
> settings and caches, HKCU values set by scripts. The user would see different data here than in every other
> terminal, and it would be deleted when the app is uninstalled. Windows Terminal declares the same capability to
> keep registry writes unvirtualized.
>
> Apart from the files the user copies, edits or deletes, the app keeps its own data only in its own folder
> (%LOCALAPPDATA%\VoronkovLabs\HabilisTerminal) and in %TEMP%, and only reads the registry (the Windows theme). It
> does not install services, drivers or startup entries and does not change system settings.
>
> Developer website and source code (MIT license): https://github.com/voronkovlabs/habilis-terminal
> Support: https://github.com/voronkovlabs/habilis-terminal/issues
>
> The app needs PowerShell 7 (winget install Microsoft.PowerShell). Without it the window opens and says how to install
> it.

## Age rating questionnaire

A developer tool with no user-generated content shared with others, no violence, no purchases. Answer "no" to the
content questions. To "Does the app share the user's location / allow users to interact or exchange content?" also
"no": feedback goes to a public issue tracker only when the user sends it. The expected rating is 3+ / Everyone.

## Capability justification fields

Submission options asks "Why do you need the ... capability" for each restricted capability, at most 500 characters
each. The full text goes into Notes for certification (above); the fields hold short versions.

**unvirtualizedResources** (499 characters, for the second resubmission after the refusal of 2026-12-15, #455; adds
the file-manager reason):

> Used only to turn off file-system and registry write virtualization. Habilis Terminal is a file manager: with
> virtualization, files the user copies, creates or edits in %APPDATA% or %LOCALAPPDATA% (F5, F7, F4) would go to the
> package store, unseen by the apps they belong to and lost on uninstall. Its console runs the user's own tools (git,
> npm, PowerShell), whose settings must match other terminals. Windows Terminal does the same. Support:
> https://github.com/voronkovlabs/habilis-terminal/issues

The earlier text (492 characters, entered on 2026-12-08, refused):

> Used only to turn off file-system and registry write virtualization. The console hosts the user's own command-line
> tools (PowerShell, git, winget, npm, AWS CLI). Their history, settings and caches in %APPDATA%, %LOCALAPPDATA% and
> HKCU must be the same as in any other terminal, not moved to the package store and lost on uninstall. Windows
> Terminal declares this capability too. The app itself writes only to its own folder and %TEMP%. Source:
> https://github.com/voronkovlabs/habilis-terminal
