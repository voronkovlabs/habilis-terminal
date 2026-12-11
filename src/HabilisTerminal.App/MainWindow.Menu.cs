using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Input;
using HabilisTerminal.App.Input;
using HabilisTerminal.App.Panels;
using HabilisTerminal.App.Theming;
using HabilisTerminal.App.Widgets;
using HabilisTerminal.Core.Panels;

namespace HabilisTerminal.App;

/// <summary>F9 top menu, F1 help, Alt+F11 history and F10 exit (SPEC §5).</summary>
public partial class MainWindow
{
    private const string LeftMenu = "Left";
    private const string RightMenu = "Right";

    /// <summary>The menu headers in the title bar, in the order of <see cref="ShowTopMenuAsync"/>'s groups.</summary>
    private static readonly string[] MenuTitles = [LeftMenu, "Files", "Commands", "Options", RightMenu];

    /// <summary>F9 opens on the menu of the active panel's side, like Far; a click on a title bar header opens that one.</summary>
    private async Task ShowTopMenuAsync(int? group = null)
    {
        var groups = MenuGroups();
        var result = await TopMenu.ShowAsync(_titleBar.MenuStrip, groups, group ?? (_active == _right ? groups.Count - 1 : 0));
        if (result?.Run is { } run)
        {
            run();
        }
        else if (!IsPageOpen)
        {
            FocusActivePanel();
        }
    }

    /// <summary>The menus as they are now (titles and checks follow the state): F9's and, on a Mac, the menu bar's.</summary>
    private List<MenuGroup> MenuGroups()
    {
        return new List<MenuGroup>
        {
            PanelMenu(LeftMenu, _left),
            new("Files",
            [
                MenuRow("files.view"),
                MenuRow("files.edit"),
                MenuRow("files.new"),
                MenuRow("files.copy"),
                MenuRow("files.rename"),
                MenuRow("files.move"),
                MenuRow("files.mkdir"),
                MenuRow("files.link"),
                MenuRow("files.delete"),
                MenuRow("files.deleteNow"),
                MenuCommand.Separator,
                MenuRow("files.attributes"),
                MenuCommand.Separator,
                MenuRow("select.group"),
                MenuRow("select.ungroup"),
                MenuRow("select.invert"),
            ]),
            new("Commands",
            [
                MenuRow("files.find"),
                MenuRow("go.folderHistory"),
                MenuRow("go.fileHistory"),
                MenuCommand.Separator,
                MenuRow("panels.swap"),
                MenuRow("panels.toggle"),
                MenuRow("tabs.new"),
                MenuRow("tabs.next"),
                MenuRow("panels.inactive"),
                MenuRow("panel.compare"),
                MenuRow("drive.eject"),
                MenuCommand.Separator,
                MenuRow("plugins.menu"),
                MenuRow("plugins.panelCommands"),
            ]),
            new("Options",
            [
                MenuRow("settings.open"),
                MenuRow("settings.file"),
                MenuCommand.Separator,
                MenuRow("settings.theme"),
                MenuRow("settings.iconTheme"),
                MenuRow("plugins.configure"),
                MenuCommand.Separator,
                MenuRow("window.zoomIn"),
                MenuRow("window.zoomOut"),
                MenuRow("window.zoomReset"),
                MenuCommand.Separator,
                MenuRow("window.help"),
                MenuRow("app.feedback"),
                MenuRow("app.performance"),
                MenuRow("app.panelErrors"),
                MenuRow("app.updates"),
                MenuRow("app.about"),
            ]),
            PanelMenu(RightMenu, _right),
        };
    }

    private MenuGroup PanelMenu(string title, FilePanel panel)
    {
        var mode = panel.MenuViewMode;
        MenuCommand View(string id, PanelViewMode viewMode) => PanelRow(panel, id, mode == viewMode);

        return new MenuGroup(title,
        [
            View("view.brief", PanelViewMode.Brief),
            View("view.medium", PanelViewMode.Medium),
            View("view.full", PanelViewMode.Full),
            View("view.wide", PanelViewMode.Wide),
            View("view.detailed", PanelViewMode.Detailed),
            View("view.alternative", PanelViewMode.AlternativeFull),
            MenuCommand.Separator,
            MenuRow("panel.info", () => PanelKey(Other(panel), Key.L, KeyModifiers.Control), Other(panel).InfoSource == panel),
            MenuRow("panel.quickView", () => PanelKey(Other(panel), Key.Q, KeyModifiers.Control), Other(panel).QuickViewSource == panel),
            MenuCommand.Separator,
            PanelRow(panel, "sort.menu"),
            PanelRow(panel, "panel.hidden", panel.State.ShowHidden),
            PanelRow(panel, "panel.reread"),
            MenuRow(panel == _left ? "go.driveLeft" : "go.driveRight"),
        ]);
    }

    /// <summary>Runs a panel key as if it was pressed in <paramref name="panel"/>, so the menu and the keys never disagree.</summary>
    private void PanelKey(FilePanel panel, Key key, KeyModifiers modifiers)
    {
        if (!IsShown(panel))
        {
            panel = Other(panel);
        }

        Activate(panel);
        SyncShellDirectory();
        FocusActivePanel();
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!HandlePluginKey(panel, key, modifiers) && !HandleWindowKey(panel, key, modifiers))
            {
                panel.HandleKey(key, modifiers);
            }
        }, Avalonia.Threading.DispatcherPriority.Input);
    }

    private async Task PickThemeAsync()
    {
        var items = _themes.AvailableThemes().Select(name => new QuickPickItem { Label = name, Tag = name, IsCurrent = string.Equals(name, _settings.Theme, StringComparison.OrdinalIgnoreCase) }).ToList();
        var result = await QuickPick.ShowAsync(Workspace, items, new QuickPickOptions { Title = "Color theme", Placeholder = "Select a color theme" });
        FocusActivePanel();
        if (result?.Item?.Tag is string theme)
        {
            ChangeSetting("theme", theme);
        }
    }

    private async Task PickIconThemeAsync()
    {
        var items = Themes.FileIconTheme.BuiltInThemes.Select(name => new QuickPickItem { Label = name, Tag = name, IsCurrent = name == _settings.IconTheme }).ToList();
        var result = await QuickPick.ShowAsync(Workspace, items, new QuickPickOptions { Title = "File icon theme", Placeholder = "Select a file icon theme" });
        FocusActivePanel();
        if (result?.Item?.Tag is string theme)
        {
            ChangeSetting("iconTheme", theme);
        }
    }

    /// <summary>Writes one setting to settings.json and applies it at once (the file watcher would also pick it up).</summary>
    private void ChangeSetting(string key, object? value)
    {
        if (App.Settings is not { } store)
        {
            return;
        }

        try
        {
            ApplySettings(store.Set(key, value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            OperationDialogs.Message(this, "Settings", $"settings.json could not be changed: {ex.Message}");
        }
    }

    /// <summary>Alt+F11: files opened in the viewer or editor, most recent first; Enter opens them the same way again.</summary>
    private async Task ShowFileHistoryAsync()
    {
        var panel = _active;
        var items = _fileHistory.Select(entry => new QuickPickItem
        {
            Label = Path.GetFileName(entry.Path),
            Description = (entry.Edited ? "Edit · " : "View · ") + entry.Path,
            Icon = Codicon.Document,
            Tag = entry,
        }).ToList();

        var result = await QuickPick.ShowAsync(panel, items, new QuickPickOptions { Title = "View and edit history", Placeholder = "Filter files" });
        if (result?.Item?.Tag is not Core.Settings.FileHistoryEntry chosen)
        {
            FocusActivePanel();
            return;
        }

        if (!File.Exists(chosen.Path))
        {
            panel.Message = $"'{chosen.Path}' no longer exists.";
            FocusActivePanel();
            return;
        }

        if (chosen.Edited)
        {
            Edit(chosen.Path, panel);
        }
        else
        {
            OpenViewer(chosen.Path, panel);
        }
    }

    /// <summary>F10: exit, asking first when <c>confirmExit</c> is on (Far).</summary>
    private void ConfirmAndExit()
    {
        if (_settings.ConfirmExit)
        {
            var body = new Avalonia.Controls.TextBlock { Text = "Do you want to quit Habilis Terminal?" };
            body.Classes.Add("label");
            var quit = ThemedDialog.Show(this, "Exit", body, [new DialogButton<bool>("_Yes", true, IsDefault: true), new DialogButton<bool>("_No", false, IsCancel: true)], false);
            if (!quit)
            {
                FocusActivePanel();
                return;
            }
        }

        Close();
    }

    /// <summary>F9, Options: the panel error log in the viewer (issue #292).</summary>
    private void ShowPanelErrors()
    {
        if (Core.Reporting.PanelErrors.LogFile is not { } file || !File.Exists(file) || Core.Reporting.PanelErrors.Recent(1).Count == 0)
        {
            Toasts.Notify("panel-errors", "No panel errors", "Messages panels show in red are kept here.");
            return;
        }

        OpenViewer(file, _active);
    }

    /// <summary>F9, Options (issue #130). Measuring is off by default, so say how to turn it on.</summary>
    private async Task SendPerformanceReportAsync()
    {
        if (!Reporting.PerfDiagnostics.Running)
        {
            Toasts.Notify("performance-report", "Performance diagnostics are off", "Turn on diagnostics.performance in Settings, work for a while, then send the report.");
            return;
        }

        var result = await Reporting.PerfDiagnostics.SendNowAsync();
        var (title, text) = result switch
        {
            null => ("Nothing to send yet", "No measurements have been collected since the last report."),
            { Link: { } link } => ("Performance report sent", link.Url),
            { OpenedInBrowser: true } => ("Performance report", "This build cannot send by itself: the report opened in the browser. The data stays here until a report is sent."),
            _ => ("Performance report not sent", (result.Error ?? "Unknown error.") + " The data stays here for the next attempt."),
        };
        Toasts.Notify("performance-report", title, text);
    }

    /// <summary>The background check found and downloaded an update; one the user skipped stays quiet (issue #298).</summary>
    private void OnUpdateReady(string version)
    {
        if (!string.Equals(version, _skippedUpdate, StringComparison.OrdinalIgnoreCase))
        {
            OfferUpdate(version);
        }
    }

    /// <summary>The choice is the user's: now, after closing, or never for this version (issue #298).</summary>
    private void OfferUpdate(string version)
    {
        if (App.Updates.InstallOnExit)
        {
            Toasts.Notify("update", "Update after closing", $"Habilis Terminal {version} is installed when you close the window.",
                ("Restart to update", RestartToUpdate));
            return;
        }

        Toasts.Notify("update", "Update ready", $"Habilis Terminal {version} has been downloaded.",
            ("Restart to update", RestartToUpdate),
            ("Update after closing", () =>
            {
                App.Updates.InstallAfterClosing();
                Toasts.Notify("update", "Update after closing", $"Habilis Terminal {version} is installed when you close the window.");
            }),
            ("Skip this version", () =>
            {
                _skippedUpdate = version;
                SaveStateInBackground();
                Toasts.Notify("update", "Update skipped", $"Habilis Terminal {version} is not offered again. F9 > Options > Check for updates brings it back.");
            }));
    }

    /// <summary>F9 > Options > Check for updates (issue #71): the answer in a notice.</summary>
    private async Task CheckForUpdatesAsync()
    {
        // Asking by hand undoes "Skip this version": the skipped update can be installed after all (issue #298).
        if (_skippedUpdate is not null)
        {
            _skippedUpdate = null;
            SaveStateInBackground();
        }

        Toasts.Notify("update", "Checking for updates…", $"Habilis Terminal {Updates.UpdateService.RunningVersion}");
        var check = await App.Updates.CheckNowAsync();
        switch (check.Kind)
        {
            case Updates.UpdateCheckKind.Ready:
                OfferUpdate(check.Version);
                break;
            case Updates.UpdateCheckKind.Available:
                Toasts.Notify("update", "Update available",
                    $"Habilis Terminal {check.Version} is available. This copy is {(App.Paths.IsPortable ? "portable" : "a development build")}, so it does not update itself: download the new version from the releases page.",
                    ("Open releases page", () => App.OpenInBrowser(Updates.UpdateService.ReleasesUrl)));
                break;
            case Updates.UpdateCheckKind.Store:
                Toasts.Notify("update", "Updates come from Microsoft Store",
                    $"This copy of Habilis Terminal {check.Version} is from Microsoft Store, which installs its updates.",
                    ("Open Microsoft Store", () => App.OpenInBrowser(Updates.StorePackage.UpdatesUri)));
                break;
            case Updates.UpdateCheckKind.UpToDate:
                Toasts.Notify("update", "No updates", $"Habilis Terminal {check.Version} is the latest version.");
                break;
            default:
                Toasts.Notify("update", "Cannot check for updates", check.Problem ?? "The check failed.",
                    ("Open releases page", () => App.OpenInBrowser(Updates.UpdateService.ReleasesUrl)));
                break;
        }
    }

    private void RestartToUpdate()
    {
        if (PageHost.Content is Editing.EditorPage editor && !editor.ConfirmLeave())
        {
            return;
        }

        SaveState();
        App.Updates.RestartToUpdate();
    }

    private void ShowAbout()
    {
        var version = typeof(MainWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0] ?? "?";
        var mode = Updates.StorePackage.IsPackaged ? "Microsoft Store"
            : App.Updates.InstalledVersion is not null ? "installed, updates from GitHub Releases"
            : App.Paths.IsPortable ? "portable" : "development build";
        var body = new Avalonia.Controls.StackPanel { MaxWidth = 520 };
        void Line(string text, string style = "label")
        {
            var block = new Avalonia.Controls.TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            block.Classes.Add(style);
            body.Children.Add(block);
        }

        Line($"Version {version} ({mode})");
        Line("© 2026 Sergei Voronkov, Voronkov Labs");
        Line($".NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}", "description");
        Line($"Shell: {App.FindPwsh()}", "description");
        Line($"Settings: {App.Paths.SettingsFile}", "description");
        Line("MIT License. Includes VS Code themes and Seti icons (MIT), Material Icon Theme (MIT), Codicons (CC BY 4.0), " +
             "Avalonia and AvaloniaEdit (MIT), ConPTY (MIT), Velopack (MIT) and Markdig (BSD-2-Clause).", "description");

        var choice = ThemedDialog.Show(this, "Habilis Terminal", body,
        [
            new DialogButton<int>("_OK", 0, IsDefault: true, IsCancel: true),
            new DialogButton<int>("Third-party _notices", 1),
            new DialogButton<int>("_GitHub", 2),
            new DialogButton<int>("_LinkedIn", 3),
        ], 0);

        var notices = Path.Combine(AppContext.BaseDirectory, "ThirdPartyNotices.txt");
        switch (choice)
        {
            case 1 when File.Exists(notices):
                OpenViewer(notices, _active);
                break;
            case 2:
                App.OpenInBrowser(Updates.UpdateService.RepositoryUrl);
                FocusActivePanel();
                break;
            case 3:
                App.OpenInBrowser("https://www.linkedin.com/in/sergei-v-voronkov");
                FocusActivePanel();
                break;
            default:
                FocusActivePanel();
                break;
        }
    }

    /// <summary>The feedback dialog (title bar icon, F9 > Options), issue #23.</summary>
    private void ShowFeedback()
    {
        Reporting.ReportDialog.ShowFeedback(this);
        if (!IsPageOpen)
        {
            FocusActivePanel();
        }
    }

    private void ShowHelp()
    {
        var page = new Help.HelpPage();
        page.CloseRequested += () => ClosePage();
        ShowPage(page);
    }

    private void OpenSettingsPage()
    {
        if (App.Settings is not { } store)
        {
            return;
        }

        var page = new SettingsUi.SettingsPage(store, _themes.AvailableThemes());
        page.CloseRequested += () => ClosePage();
        page.ValueChanged += ChangeSetting;
        page.OpenJsonRequested += OpenSettingsFile;
        ShowPage(page);
    }
}
