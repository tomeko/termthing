using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Iciclecreek.Terminal;
using Material.Icons;
using Material.Icons.Avalonia;
using Renci.SshNet.Common;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using TermThing.Configuration;
using TermThing.Editor;
using TermThing.Panes;
using TermThing.Sessions;
using TermThing.Sessions.Launchers;
using TermThing.Ssh;
using TermThing.Updater;
using TermThing.Diagnostics;

namespace TermThing.Views;

public partial class MainWindow : Window, ISessionPromptHost
{
    private readonly SessionLauncherRegistry _registry = new();
    private readonly IKnownHostsService _knownHosts = new KnownHostsService();
    private readonly EditorRegistry _editors = new();
    private AppConfig _config = new();

    // Maps TabItem → TabState so we can manage overlays, reconnect, and teardown cleanly.
    private readonly Dictionary<TabItem, TabState> _tabStates = new();

    // Session IDs currently connecting — prevents double-click from starting two sessions
    private readonly HashSet<Guid> _launching = new();

    // Set while a New-SSH connect flow is running so a stray Enter or double-click
    // can't open two SSH dialog chains in parallel.
    private bool _newSshInFlight;

    private sealed class TabState
    {
        public required TabItem Tab { get; init; }
        public required Panel Host { get; init; }
        public required TextBlock TitleBlock { get; init; }
        public required SessionDefinition Def { get; init; }
        public required Border HeaderBorder { get; init; }
        public ISessionInstance? Instance { get; set; }
        public SessionEndedOverlay? Overlay { get; set; }
        public FloatingSessionWindow? FloatingWindow { get; set; }
        /// <summary>
        /// Stable editor-session ID sourced from <see cref="SftpFileBrowserView.SessionEditorId"/>.
        /// Null for sessions without an SFTP browser.
        /// </summary>
        public Guid? SftpEditorSessionId { get; set; }
        /// <summary>tmux session the tab's shell was in when it disconnected; reattached on reconnect.</summary>
        public string? TmuxSession { get; set; }
        /// <summary>tmux session the tab shows through control mode (null while it shows its shell); reconnect reattaches it.</summary>
        public string? TmuxControlSession { get; set; }
        /// <summary>The TMUX badge on the tab header (SSH tabs only).</summary>
        public TmuxBadge? Badge { get; set; }
        /// <summary>The TMUX badge on the floating window's toolbar, while the tab floats.</summary>
        public TmuxBadge? FloatingBadge { get; set; }
        /// <summary>
        /// Whether the side pane (Sessions/SFTP) is collapsed while this tab is shown.
        /// Each tab's own: switching tabs applies the new tab's. Carried to and from its
        /// floating window.
        /// </summary>
        public bool SidePaneCollapsed { get; set; }
    }

    // Floating sessions in the order they were popped out (drives the header chips).
    private readonly List<TabState> _floatingOrder = new();

    // Tab drag-and-drop state
    private TabItem? _tabDragCandidate;
    private Point    _tabDragStartPos;
    private PointerPressedEventArgs? _tabDragPressArgs;
    private static readonly SolidColorBrush TabDropBrush = new(Color.Parse("#2196F3"));
    private static readonly DataFormat<string> TabDragFormat =
        DataFormat.CreateStringApplicationFormat("termthing-tab");
    private static TabItem? s_tabDragPayload;
    private enum TabDropSide { None, Left, Right }

    // Provides access to the named grid for column-width persistence
    private Grid? _mainBodyGrid;
    private MenuFlyout? _newSessionFlyout;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"TermThing {VersionHelper.DisplayVersion()}";

        PaneToolbar.Panes = SelectedPanes;
        PaneToolbar.DetachTmux = () =>
        {
            if (TerminalTabs.SelectedItem is TabItem tab && _tabStates.TryGetValue(tab, out var state)
                && state.Instance is SshSessionInstance ssh)
                ssh.DetachTmux();
        };
        PaneToolbar.ShowMessage = message => Toast.Show(this, message);
        // Splits, closes and zooms anywhere in the tabs (and tmux window switches).
        TerminalTabs.AddHandler(PaneLayoutView.PanesChangedEvent, (_, _) => UpdateSplitButtons());

        _registry.Register(new LocalSessionLauncher(SaveConfig));
        _registry.Register(new SshSessionLauncher(_knownHosts, () => _config, _editors, SaveConfig));
        _registry.Register(new SerialSessionLauncher());

        // Load both settings files
        SettingsService.Load();

        // Detect available local shells (probes filesystem once; Git Bash check included).
        LocalShells.Detect();

        _config = ConfigStore.LoadOrDefault();

        // Imports from the old read-only OpenSSH config importer become editable sessions.
        if (SshConfigSync.MigrateLegacyGroups(_config.RootGroup))
        {
            Log.Info("ssh-config", "Converted legacy read-only SSH config group(s) to editable sessions");
            ConfigStore.Save(_config);
        }

        // One-shot migration: copy legacy UiPreferences → TempSettings
        if (_config.UiPreferences is { } legacy)
        {
            if (legacy.LeftColumnWidth > 0)
                SettingsService.Temp.LeftColumnWidthPx = legacy.LeftColumnWidth;
            if (legacy.WindowWidth > 0)
                SettingsService.Temp.WindowWidth = legacy.WindowWidth;
            if (legacy.WindowHeight > 0)
                SettingsService.Temp.WindowHeight = legacy.WindowHeight;
            SettingsService.Temp.ActiveLeftTab = legacy.ActiveLeftTab;
            _config.UiPreferences = null; // clear so it's not re-migrated
            SettingsService.SaveTemp();
            ConfigStore.Save(_config);
        }

        SessionTree.SetRoot(_config.RootGroup);
        SessionTree.SessionLaunchRequested += OnSessionLaunchRequested;
        SessionTree.SessionEditRequested   += OnSessionEditRequestedAsync;
        SessionTree.SshSessionCreateRequested += OnSshSessionCreateRequestedAsync;
        SessionTree.TreeChanged += OnTreeChanged;

        // Restore layout from TempSettings once the window is loaded
        this.Loaded += OnWindowLoaded;

        // When the OS returns focus to the window (e.g. alt-tab back), push focus
        // to the active terminal so the user can type immediately without clicking.
        this.Activated += OnWindowActivated;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (TerminalTabs?.SelectedItem is not TabItem selected) return;
        if (!_tabStates.TryGetValue(selected, out var state)) return;
        if (state.Overlay is not null) return; // disconnect overlay owns focus
        if ((state.Instance?.Terminal as Control ?? state.Instance?.TabContent) is { } term)
            FocusTerminal(term);
    }

    // -----------------------------------------------------------------------
    // Window loaded — restore layout from TempSettings
    // -----------------------------------------------------------------------

    private void OnWindowLoaded(object? sender, RoutedEventArgs e)
    {
        _mainBodyGrid = this.FindControl<Grid>("MainBodyGrid");
        // MenuFlyout is not a Control; retrieve it from the SplitButton instead
        var splitBtn = this.FindControl<SplitButton>("NewSessionButton");
        _newSessionFlyout = splitBtn?.Flyout as MenuFlyout;

        // Wire the flyout Opening event for recent-sessions rebuilding
        if (_newSessionFlyout != null)
            _newSessionFlyout.Opening += OnNewSessionFlyoutOpening;

        var temp = SettingsService.Temp;

        // Restore left-column width
        if (_mainBodyGrid != null && temp.LeftColumnWidthPx > 0)
            _mainBodyGrid.ColumnDefinitions[0].Width = new GridLength(temp.LeftColumnWidthPx, GridUnitType.Pixel);

        // Side pane collapse (per tab): the strip that stands in for it, the SFTP
        // header's hide button, and Ctrl/Cmd+Shift+B. Tunnel, so the shortcut is seen
        // before a focused terminal turns it into input.
        _leftStrip = new SidePaneStrip([(MaterialIconKind.ViewList, "Sessions"), (MaterialIconKind.FolderNetworkOutline, "SFTP")]);
        _leftStrip.ExpandRequested += tab => SetSidePaneCollapsed(false, tab);
        LeftStripHost.Content = _leftStrip;
        AddHandler(SidePaneStrip.HideRequestedEvent, (_, e) =>
        {
            e.Handled = true;
            SetSidePaneCollapsed(true);
        });
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (!SidePaneStrip.IsToggleGesture(e)) return;
            e.Handled = true;
            SetSidePaneCollapsed(!_sidePaneShownCollapsed);
        }, RoutingStrategies.Tunnel);

        // Restore window size, then maximized state
        if (temp.WindowWidth > 0)  Width  = temp.WindowWidth;
        if (temp.WindowHeight > 0) Height = temp.WindowHeight;
        if (temp.WindowMaximized)  WindowState = WindowState.Maximized;

        // Always open on Sessions tab (index 0) regardless of last-used tab
        if (LeftTabs != null)
            LeftTabs.SelectedIndex = 0;

        // Schedule the background update check ~10 s after the window opens
        ScheduleAutoUpdateCheck();

        // First launch after an upgrade: show the notes for what changed.
        ScheduleWhatsNew();

        // OpenSSH config: on first launch offer to import. Later syncs are manual
        // (Settings or the overflow menu). Posted so the window paints first.
        if (!SettingsService.App.FirstRunCompleted)
        {
            Dispatcher.UIThread.Post(async () =>
            {
                try { await OfferFirstRunSshImportAsync(); }
                catch (Exception ex) { Log.Error("ssh-config", "First-run import failed", ex); }
            });
        }
    }

    // -----------------------------------------------------------------------
    // OpenSSH config import (one-way: config → editable sessions)
    // -----------------------------------------------------------------------

    /// <summary>
    /// First-launch onboarding: offer to import the default OpenSSH config files.
    /// Marks first-run done before asking so the prompt can never repeat, whatever
    /// happens to the dialog.
    /// </summary>
    private async Task OfferFirstRunSshImportAsync()
    {
        SettingsService.App.FirstRunCompleted = true;
        SettingsService.SaveApp();

        var sources = DiscoverSshConfigSources();
        if (sources.Count == 0) return;

        bool yes = await ShowYesNoAsync("Import OpenSSH config?", DescribeSources(sources) +
            "\n\nImport these hosts as sessions? You can re-sync later from Settings " +
            "or the ⋯ menu; existing sessions are updated, not duplicated.");
        Log.Info("ssh-config", $"First-run import prompt answered: {(yes ? "yes" : "no")}");
        if (yes) await SyncSshConfigSourcesAsync(sources);
    }

    /// <summary>"Sync from SSH config…": re-imports the default OpenSSH config files.</summary>
    private async Task SyncDefaultSshConfigInteractiveAsync()
    {
        var sources = DiscoverSshConfigSources();
        if (sources.Count == 0)
        {
            await ShowErrorAsync("Sync from SSH config",
                "No OpenSSH config files with Host entries were found in the default locations.");
            return;
        }

        bool yes = await ShowYesNoAsync("Sync from SSH config?", DescribeSources(sources) +
            "\n\nNew hosts are added and changed connection details are updated. " +
            "Names, folders and other session settings are kept; nothing is deleted.");
        if (yes) await SyncSshConfigSourcesAsync(sources);
    }

    /// <summary>"Import SSH config file…": syncs one user-picked file.</summary>
    private async Task ImportSshConfigFileInteractiveAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title         = "Import OpenSSH config",
            AllowMultiple = false,
        });
        var picked = files?.FirstOrDefault();
        if (picked is null) return;
        var path = picked.TryGetLocalPath() ?? picked.Path.LocalPath;
        if (string.IsNullOrWhiteSpace(path)) return;

        try
        {
            var hosts = SshConfigImporter.Parse(path);
            await SyncSshConfigSourcesAsync([(path, hosts)]);
        }
        catch (Exception ex)
        {
            Log.Error("ssh-config", $"Import of {path} failed", ex);
            await ShowErrorAsync("SSH config import", $"{path}: {ex.Message}");
        }
    }

    /// <summary>Default OpenSSH config files that define at least one literal host.</summary>
    private static List<(string Path, List<ParsedSshHost> Hosts)> DiscoverSshConfigSources()
    {
        var sources = new List<(string, List<ParsedSshHost>)>();
        foreach (var path in SshConfigImporter.Discover())
        {
            try
            {
                var hosts = SshConfigImporter.Parse(path);
                if (hosts.Count > 0) sources.Add((path, hosts));
            }
            catch (Exception ex)
            {
                Log.Warn("ssh-config", $"Could not parse {path}", ex);
            }
        }
        return sources;
    }

    private static string DescribeSources(IReadOnlyList<(string Path, List<ParsedSshHost> Hosts)> sources)
        => "Found OpenSSH config:\n\n" +
           string.Join("\n", sources.Select(s => $"  • {s.Path} ({s.Hosts.Count} host{(s.Hosts.Count == 1 ? "" : "s")})"));

    private async Task SyncSshConfigSourcesAsync(IReadOnlyList<(string Path, List<ParsedSshHost> Hosts)> sources)
    {
        int added = 0, updated = 0, unchanged = 0;
        foreach (var (path, hosts) in sources)
        {
            var r = SshConfigSync.Apply(_config.RootGroup, path, hosts);
            Log.Info("ssh-config", $"Synced {path}: {r.Added} added, {r.Updated} updated, {r.Unchanged} unchanged");
            added += r.Added; updated += r.Updated; unchanged += r.Unchanged;
        }

        if (added > 0 || updated > 0)
        {
            SessionTree.SetRoot(_config.RootGroup);
            SaveConfig();
        }

        await ShowErrorAsync("SSH config import",
            $"Added {added} session(s), updated {updated}, {unchanged} already up to date.");
    }

    /// <summary>Modal Yes/No confirmation dialog. Returns true when Yes is clicked.</summary>
    private async Task<bool> ShowYesNoAsync(string title, string message)
    {
        var yesBtn = new Button { Content = "Yes", IsDefault = true, MinWidth = 80 };
        var noBtn  = new Button { Content = "No",  IsCancel = true,  MinWidth = 80 };
        var win = new Window
        {
            Title = title,
            Width = 480,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            SizeToContent = SizeToContent.Height,
            Content = new StackPanel
            {
                Margin  = new Thickness(16),
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { yesBtn, noBtn },
                    },
                },
            },
        };
        yesBtn.Click += (_, _) => win.Close(true);
        noBtn.Click  += (_, _) => win.Close(false);
        var r = await win.ShowDialog<bool?>(this);
        return r == true;
    }

    // -----------------------------------------------------------------------
    // ISessionPromptHost
    // -----------------------------------------------------------------------

    public async Task<bool> PromptForSshSecretsAsync(SessionDefinition definition)
    {
        var settings = (SshSettings)definition.Settings!;
        var dialog = new SshConnectDialog(editMode: false, prefill: settings, appConfig: _config);
        var result = await dialog.ShowDialog<bool?>(this);
        if (result != true) return false;

        // Mutate the transient fields — not persisted.
        // settings is already the same object referenced by definition.Settings, so
        // no reassignment is needed (and using `with { }` would reset mutable fields).
        settings.TransientSecretsConfirmed = true;
        return true;
    }

    public async Task<string?> PromptForPasswordAsync(string username, string host)
    {
        var passBox = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = "Password",
            MinWidth = 260,
        };

        var okBtn     = new Button { Content = "OK",     HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0,0,8,0), IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, IsCancel = true };

        var win = new Window
        {
            Title = $"SSH Password — {host}",
            Width = 380,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            Content = new StackPanel
            {
                Margin  = new Avalonia.Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Enter password for {username}@{host}:",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                    passBox,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { okBtn, cancelBtn },
                    },
                },
            },
        };

        okBtn.Click     += (_, _) => win.Close(passBox.Text ?? string.Empty);
        cancelBtn.Click += (_, _) => win.Close(null);

        passBox.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; win.Close(passBox.Text ?? string.Empty); }
        };

        win.Opened += (_, _) => passBox.Focus();

        return await win.ShowDialog<string?>(this);
    }

    public async Task<string?> PromptForPassphraseAsync(string keyFilePath, string? hostname = null)
    {
        var fileName = System.IO.Path.GetFileName(keyFilePath);

        var passBox = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = "Passphrase",
            MinWidth = 260,
        };

        var okBtn     = new Button { Content = "OK",     HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Margin = new Avalonia.Thickness(0,0,8,0), IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, IsCancel = true };

        var win = new Window
        {
            Title = string.IsNullOrWhiteSpace(hostname) ? "Key Passphrase" : $"Key Passphrase — {hostname}",
            Width = 380,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            Content = new StackPanel
            {
                Margin  = new Avalonia.Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Enter passphrase for key:",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    },
                    new TextBlock
                    {
                        Text = fileName,
                        FontFamily = new Avalonia.Media.FontFamily("Cascadia Code,Consolas,monospace"),
                        FontSize   = 12,
                        TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
                        Foreground = Avalonia.Media.Brushes.Gray,
                    },
                    passBox,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { okBtn, cancelBtn },
                    },
                },
            },
        };

        okBtn.Click     += (_, _) => win.Close(passBox.Text ?? string.Empty);
        cancelBtn.Click += (_, _) => win.Close(null);

        passBox.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; win.Close(passBox.Text ?? string.Empty); }
        };

        win.Opened += (_, _) => passBox.Focus();

        return await win.ShowDialog<string?>(this);
    }

    public async Task<HostKeyAction> PromptHostKeyAsync(
        string host, int port, KnownHostStatus status, HostKeyEventArgs args)
    {
        var dialog = new HostKeyPromptDialog(host, port, status, args);
        var action = await dialog.ShowDialog<HostKeyAction?>(this);
        return action ?? HostKeyAction.Cancel;
    }

    // -----------------------------------------------------------------------
    // Top toolbar
    // -----------------------------------------------------------------------

    private void OnOverflowClicked(object? sender, RoutedEventArgs e) { /* flyout handles it */ }
    private void OnSaveClicked(object? sender, RoutedEventArgs e) => SaveConfig();

    private async void OnSettingsClicked(object? sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow();
        win.SyncSshConfigRequested       += async (_, _) => await SyncDefaultSshConfigInteractiveAsync();
        win.ImportSshConfigFileRequested += async (_, _) => await ImportSshConfigFileInteractiveAsync();
        await win.ShowDialog(this);
    }

    private async void OnSyncSshConfigClicked(object? sender, RoutedEventArgs e)
        => await SyncDefaultSshConfigInteractiveAsync();

    private async void OnMainWindowKeyDown(object? sender, KeyEventArgs e)
    {
        bool ctrlOrMeta = e.KeyModifiers.HasFlag(KeyModifiers.Control)
                       || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (ctrlOrMeta && e.Key == Key.N)
        {
            e.Handled = true;
            await OnNewSessionPrimaryAsync();
        }
    }

    /// <summary>
    /// Primary New Session click — opens the last-used session kind dialog.
    /// </summary>
    private async void OnNewSessionPrimaryClicked(object? sender, RoutedEventArgs e) =>
        await OnNewSessionPrimaryAsync();

    private async Task OnNewSessionPrimaryAsync()
    {
        switch (SettingsService.Temp.LastNewSessionKind)
        {
            case SessionKind.Ssh:    await DoNewSshAsync();    break;
            case SessionKind.Serial: await DoNewSerialAsync(); break;
            default:                 await DoNewLocalAsync();  break;
        }
    }

    /// <summary>
    /// Rebuilds the "recent sessions" items appended below the separator in the
    /// New-Session split-button flyout each time it opens.
    /// </summary>
    private void OnNewSessionFlyoutOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout flyout) return;

        // Keep only the static first 3 items (Local / SSH / Serial) + a separator we add
        while (flyout.Items.Count > 3) flyout.Items.RemoveAt(flyout.Items.Count - 1);

        var recentIds = SettingsService.Temp.RecentSessionIds;
        var cap = Math.Min(SettingsService.App.RecentSessionsCount, recentIds.Count);
        if (cap == 0) return;

        flyout.Items.Add(new Separator());

        int shown = 0;
        foreach (var id in recentIds)
        {
            if (shown >= cap) break;
            var def = FindSessionById(id, _config.RootGroup);
            if (def == null) continue; // deleted session — skip

            var item = new MenuItem { Header = def.Name };
            var captured = def;
            item.Click += async (_, _) => await LaunchAndAddTabAsync(captured);
            flyout.Items.Add(item);
            shown++;
        }
    }

    private void OnSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        if (_mainBodyGrid == null) return;
        SettingsService.Temp.LeftColumnWidthPx = _mainBodyGrid.ColumnDefinitions[0].ActualWidth;
        SettingsService.SaveTemp();
    }

    private async void OnNewLocalClicked(object? sender, RoutedEventArgs e)
    {
        SettingsService.Temp.LastNewSessionKind = SessionKind.Local;
        await DoNewLocalAsync();
    }

    private async void OnNewSshClicked(object? sender, RoutedEventArgs e)
    {
        SettingsService.Temp.LastNewSessionKind = SessionKind.Ssh;
        await DoNewSshAsync();
    }

    private async void OnNewSerialClicked(object? sender, RoutedEventArgs e)
    {
        SettingsService.Temp.LastNewSessionKind = SessionKind.Serial;
        await DoNewSerialAsync();
    }

    private async Task DoNewLocalAsync()
    {
        LocalShells.ShellOption shell;

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Windows: let the user pick from available shells.
            var dialog = new LocalShellPickerDialog();
            var result = await dialog.ShowDialog<bool?>(this);
            if (result != true || dialog.SelectedShell is null) return;
            shell = dialog.SelectedShell;
        }
        else
        {
            // Linux / macOS: skip the dialog and auto-launch the detected default shell.
            shell = LocalShells.Default;
        }

        var def = new SessionDefinition
        {
            Name = shell.Label,
            Kind = SessionKind.Local,
            Settings = new LocalSettings
            {
                Process = shell.Process,
                Args    = shell.Args,
            },
        };

        await LaunchAndAddTabAsync(def);
    }

    private async Task DoNewSshAsync()
    {
        if (_newSshInFlight) return;
        _newSshInFlight = true;
        try
        {
            var dialog = new SshConnectDialog(editMode: false, appConfig: _config);
            var result = await dialog.ShowDialog<bool?>(this);
            if (result != true || string.IsNullOrWhiteSpace(dialog.Host)) return;

            var settings = new SshSettings
            {
                Host = dialog.Host!,
                Port = dialog.Port,
                Username = dialog.Username ?? string.Empty,
                KeyFilePath = dialog.KeyFile,
                EnableSftp = dialog.EnableSftp,
                DeferInitialization = dialog.DeferInitialization,
                ProxyCommand = dialog.ProxyCommand,
                TmuxAutoAttach = dialog.TmuxAutoAttach,
                TransientSecretsConfirmed = true,
                JumpHosts = [.. dialog.JumpHosts],
            };

            var sessionName = string.IsNullOrWhiteSpace(dialog.SessionName)
                ? $"{dialog.Username ?? dialog.Host}@{dialog.Host}"
                : dialog.SessionName;
            var def = new SessionDefinition
            {
                Name = sessionName,
                Kind = SessionKind.Ssh,
                Settings = settings,
            };

            if (dialog.SaveAsSession)
            {
                bool alreadyExists = _config.RootGroup.Sessions.Any(s =>
                    s.Settings is SshSettings ss &&
                    ss.Host == settings.Host &&
                    ss.Port == settings.Port &&
                    ss.Username == settings.Username);

                if (!alreadyExists)
                {
                    _config.RootGroup.Sessions.Add(def);
                    SessionTree.SetRoot(_config.RootGroup);
                    SaveConfig();
                }
            }

            if (!dialog.SaveOnly)
                await LaunchAndAddTabAsync(def);
        }
        finally
        {
            _newSshInFlight = false;
        }
    }

    private async Task DoNewSerialAsync()
    {
        var dialog = new SerialConnectDialog();
        await dialog.ShowDialog<bool?>(this);
        // Serial is not yet implemented; the dialog explains this.
    }

    private async void OnImportClicked(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import sessions",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("TermThing JSON") { Patterns = ["*.json"] }],
        });

        var picked = files?.FirstOrDefault();
        if (picked == null) return;

        try
        {
            var path = picked.TryGetLocalPath() ?? picked.Path.LocalPath;
            var imported = SessionImportExport.Import(path);
            SshConfigSync.MigrateLegacyGroups(imported);
            var badPaths = SessionImportExport.SanitizeKeyPaths(imported);
            _config.RootGroup.Subgroups.Add(imported);
            SessionTree.SetRoot(_config.RootGroup);
            SaveConfig();

            if (badPaths.Count > 0)
            {
                var lines = string.Join("\n",
                    badPaths.Select(p => $"  • {p.OwnerName}: {p.BadPath}"));
                await ShowErrorAsync("Key paths cleared after import",
                    $"The following private-key paths do not exist on this machine and have been cleared. " +
                    $"Re-open each session's settings to choose a new key file.\n\n{lines}");
            }
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Import failed", ex.Message);
        }
    }

    private async void OnExportClicked(object? sender, RoutedEventArgs e)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top == null) return;

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export sessions",
            SuggestedFileName = "termthing-sessions.json",
            DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("TermThing JSON") { Patterns = ["*.json"] }],
        });

        if (file == null) return;

        try
        {
            var path = file.TryGetLocalPath() ?? file.Path.LocalPath;
            SessionImportExport.Export(_config.RootGroup, path);
        }
        catch (Exception ex)
        {
            await ShowErrorAsync("Export failed", ex.Message);
        }
    }

    private async void OnManageKnownHostsClicked(object? sender, RoutedEventArgs e)
    {
        var dialog = new KnownHostsManagerDialog(_knownHosts);
        await dialog.ShowDialog(this);
    }

    // -----------------------------------------------------------------------
    // Session tree requests
    // -----------------------------------------------------------------------

    private async void OnSessionLaunchRequested(object? sender, SessionDefinition def)
    {
        // Drop the event if this session is already connecting (double-click protection)
        if (!_launching.Add(def.Id)) return;
        try
        {
            await LaunchAndAddTabAsync(def);
            SaveConfig();
        }
        finally
        {
            _launching.Remove(def.Id);
        }
    }

    private async void OnSessionEditRequestedAsync(object? sender, SessionDefinition def)
    {
        if (def.Kind != SessionKind.Ssh || def.Settings is not SshSettings sshSettings) return;

        var dialog = new SshConnectDialog(
            editMode    : true,
            prefill     : sshSettings,
            sessionName : def.Name,
            appConfig   : _config);

        var result = await dialog.ShowDialog<bool?>(this);
        if (result != true) return;

        var updated = sshSettings with
        {
            Host         = dialog.Host        ?? sshSettings.Host,
            Port         = dialog.Port,
            Username     = dialog.Username    ?? sshSettings.Username,
            KeyFilePath  = dialog.KeyFile,
            EnableSftp   = dialog.EnableSftp,
            DeferInitialization = dialog.DeferInitialization,
            ProxyCommand = dialog.ProxyCommand,
            TmuxAutoAttach = dialog.TmuxAutoAttach,
            JumpHosts    = [.. dialog.JumpHosts],
        };

        if (!string.IsNullOrWhiteSpace(dialog.SessionName))
            def.Name = dialog.SessionName;

        def.Settings = updated;
        SessionTree.SetRoot(_config.RootGroup);
        SaveConfig();
    }

    private async void OnSshSessionCreateRequestedAsync(object? sender, SessionGroup targetGroup)
    {
        // Reuse the standard New-SSH dialog so the user gets the same fields
        // (host/user/key/jump-hosts) as the toolbar entry point. The session is
        // saved into the group they right-clicked. If the user clicked Connect
        // (not Save), it is also launched immediately.
        if (_newSshInFlight) return;
        _newSshInFlight = true;
        try
        {
            var dialog = new SshConnectDialog(editMode: false, appConfig: _config);
            var ok = await dialog.ShowDialog<bool?>(this);
            if (ok != true || string.IsNullOrWhiteSpace(dialog.Host)) return;

            var settings = new SshSettings
            {
                Host         = dialog.Host!,
                Port         = dialog.Port,
                Username     = dialog.Username ?? string.Empty,
                KeyFilePath  = dialog.KeyFile,
                EnableSftp   = dialog.EnableSftp,
                DeferInitialization = dialog.DeferInitialization,
                ProxyCommand = dialog.ProxyCommand,
                TmuxAutoAttach = dialog.TmuxAutoAttach,
                JumpHosts    = [.. dialog.JumpHosts],
            };

            var sessionName = string.IsNullOrWhiteSpace(dialog.SessionName)
                ? $"{dialog.Username ?? dialog.Host}@{dialog.Host}"
                : dialog.SessionName;
            var def = new SessionDefinition
            {
                Name     = sessionName,
                Kind     = SessionKind.Ssh,
                Settings = settings,
            };

            SessionTree.AddSessionToGroup(targetGroup, def);
            SaveConfig();

            if (!dialog.SaveOnly)
            {
                settings.TransientSecretsConfirmed = true;
                await LaunchAndAddTabAsync(def);
            }
        }
        finally
        {
            _newSshInFlight = false;
        }
    }

    private void OnTreeChanged(object? sender, EventArgs e)
    {
        // Prune deleted sessions from the recent-sessions list
        var allIds = CollectAllSessionIds(_config.RootGroup);
        SettingsService.Temp.RecentSessionIds.RemoveAll(id => !allIds.Contains(id));
        SettingsService.SaveTemp();
        SaveConfig();
    }

    // -----------------------------------------------------------------------
    // Tab management
    // -----------------------------------------------------------------------

    /// <param name="tmuxControlSession">For SSH: show this tmux session through control mode instead of a shell.</param>
    private async Task LaunchAndAddTabAsync(SessionDefinition def, string? tmuxControlSession = null)
    {
        // Show a placeholder tab immediately so the user sees instant feedback.
        var connectingTab = AddConnectingTab(def.Name);
        try
        {
            // An explicitly picked tmux session fails the launch if it can't be shown; the
            // session's own auto-attach falls back to a shell instead.
            var instance = await LaunchSessionAsync(def, tmuxControlSession, fallbackToShell: tmuxControlSession is null);
            TerminalTabs.Items.Remove(connectingTab);
            AddTab(instance, def, instance.Title);

            // Track in recent sessions if this is a saved session
            if (FindSessionById(def.Id, _config.RootGroup) != null)
            {
                var recent = SettingsService.Temp.RecentSessionIds;
                recent.Remove(def.Id);
                recent.Insert(0, def.Id);
                // Cap the list
                var max = Math.Max(1, SettingsService.App.RecentSessionsCount);
                while (recent.Count > max) recent.RemoveAt(recent.Count - 1);
                SettingsService.SaveTemp();
            }
        }
        catch (OperationCanceledException)
        {
            TerminalTabs.Items.Remove(connectingTab);
            // User cancelled — no error shown
        }
        catch (SshAuthenticationException ex)
        {
            TerminalTabs.Items.Remove(connectingTab);
            // Clear the cached secrets so the next launch re-prompts instead of reusing a
            // wrong one until the app restarts.
            if (def.Settings is SshSettings authSs)
            {
                authSs.TransientPassword      = string.Empty;
                authSs.TransientKeyPassphrase = string.Empty;
            }
            await ShowErrorAsync("Authentication failed", ex.Message);
        }
        catch (NotImplementedException ex)
        {
            TerminalTabs.Items.Remove(connectingTab);
            await ShowErrorAsync("Not implemented", ex.Message);
        }
        catch (Exception ex)
        {
            TerminalTabs.Items.Remove(connectingTab);
            await ShowErrorAsync("Failed to launch session", ex.Message);
        }
    }

    private Task<ISessionInstance> LaunchSessionAsync(SessionDefinition def, string? tmuxControlSession, bool fallbackToShell) =>
        _registry.Get(def.Kind) is SshSessionLauncher ssh
            ? ssh.LaunchAsync(def, this, tmuxControlSession, fallbackToShell)
            : _registry.Get(def.Kind).LaunchAsync(def, this);

    /// <summary>
    /// Inserts a transient "Connecting…" tab and selects it so the user gets
    /// immediate visual feedback before the async connect work starts.
    /// </summary>
    private TabItem AddConnectingTab(string sessionName)
    {
        var bar = new ProgressBar
        {
            IsIndeterminate = true,
            Width            = 220,
            Height           = 6,
        };
        var label = new TextBlock
        {
            Text                = $"Connecting to {sessionName}…",
            FontSize            = 13,
            Foreground          = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var content = new StackPanel
        {
            VerticalAlignment   = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing             = 14,
            Children            = { bar, label },
        };
        var tab = new TabItem
        {
            Header  = $"⏳ {sessionName}",
            Content = content,
        };
        TerminalTabs.Items.Add(tab);
        TerminalTabs.SelectedItem = tab;
        return tab;
    }

    private static string TabLabel(SessionDefinition def, string terminalTitle)
        => string.IsNullOrWhiteSpace(def.Name) ? terminalTitle : def.Name;

    private static string TabToolTip(SessionDefinition def, string terminalTitle)
        => string.IsNullOrWhiteSpace(terminalTitle) || terminalTitle == def.Name
            ? TabLabel(def, terminalTitle)
            : $"{TabLabel(def, terminalTitle)}\n{terminalTitle}";

    private void AddTab(ISessionInstance instance, SessionDefinition def, string initialTitle)
    {
        var tabIcon = new MaterialIcon
        {
            Kind              = ResolveIconKind(def),
            Width             = 16,
            Height            = 16,
            Foreground        = ResolveIconBrush(def),
            VerticalAlignment = VerticalAlignment.Center,
            Margin            = new Thickness(0, 0, 5, 0),
        };

        var titleBlock = new TextBlock
        {
            Text = TabLabel(def, initialTitle),
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        ToolTip.SetTip(titleBlock, TabToolTip(def, initialTitle));

        // SSH tabs: the TMUX badge shows whether the tab is in tmux, and opens the tmux menu.
        var badge = def.Settings is SshSettings ? new TmuxBadge { Margin = new Thickness(0, 0, 6, 0) } : null;

        var popOutButton = new Button
        {
            Content = "⤢",
            Padding = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 0, 4, 0),
        };
        ToolTip.SetTip(popOutButton, "Float in separate window");

        var closeButton = new Button
        {
            Content = "×",
            Padding = new Thickness(2, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };

        var headerContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { tabIcon, titleBlock },
        };
        if (badge is not null) headerContent.Children.Add(badge);
        headerContent.Children.Add(popOutButton);
        headerContent.Children.Add(closeButton);

        // Wrap in a Border so we can paint left/right drop indicators via BorderThickness
        var headerBorder = new Border
        {
            Child = headerContent,
        };
        DragDrop.SetAllowDrop(headerBorder, true);

        // Wrap the terminal in a Panel so we can layer the disconnect overlay on top.
        var host = new Panel();
        host.Children.Add(instance.TabContent);

        var tab = new TabItem
        {
            Header  = headerBorder,
            Content = host,
        };

        var state = new TabState
        {
            Tab        = tab,
            Host       = host,
            TitleBlock = titleBlock,
            HeaderBorder = headerBorder,
            Def        = def,
            Instance   = instance,
            TmuxControlSession = (instance as SshSessionInstance)?.TmuxControlSession,
            Badge      = badge,
            // Capture the stable editor-session ID so we can close
            // any open editor windows when this tab is closed.
            SftpEditorSessionId = (instance.SftpPanel as SftpFileBrowserView)?.SessionEditorId,
        };
        _tabStates[tab] = state;

        WireSessionInstance(state, instance);
        StartTmux(state, instance);
        UpdateTmuxBadge(state);
        popOutButton.Click += (_, _) => PopOutTab(tab);
        closeButton.Click  += async (_, _) => await CloseTabAsync(tab);

        // --- Tab menu: right-click the header, or click the icon. tmux has its own, on the badge ---
        var ctxMenu = new ContextMenu();
        ctxMenu.Opening += (_, _) => PopulateTabMenu(ctxMenu, state);
        headerBorder.ContextMenu = ctxMenu;
        tabIcon.Tapped   += (_, e) => { e.Handled = true; OpenTabMenu(state, tabIcon, PlacementMode.BottomEdgeAlignedLeft); };
        if (badge is not null)
            badge.Clicked += (_, _) =>
            {
                TerminalTabs.SelectedItem = tab;
                OpenTmuxMenu(state, badge);
            };

        // --- Tab drag-and-drop ---
        headerBorder.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(headerBorder).Properties.IsLeftButtonPressed)
            {
                _tabDragCandidate = tab;
                _tabDragStartPos  = e.GetPosition(headerBorder);
                _tabDragPressArgs = e;
            }
        };

        headerBorder.PointerMoved += async (_, e) =>
        {
            if (_tabDragCandidate != tab || _tabDragPressArgs is null) return;
            if (!e.GetCurrentPoint(headerBorder).Properties.IsLeftButtonPressed)
            {
                _tabDragCandidate = null;
                _tabDragPressArgs = null;
                return;
            }
            var pos = e.GetPosition(headerBorder);
            if (Math.Abs(pos.X - _tabDragStartPos.X) < 5 &&
                Math.Abs(pos.Y - _tabDragStartPos.Y) < 5) return;

            var pressArgs     = _tabDragPressArgs;
            _tabDragCandidate = null;
            _tabDragPressArgs = null;
            s_tabDragPayload  = tab;
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.Create(TabDragFormat, tab.Name ?? string.Empty));
            await DragDrop.DoDragDropAsync(pressArgs, transfer, DragDropEffects.Move);
            s_tabDragPayload = null;
            ClearAllTabDropVisuals();
        };

        headerBorder.AddHandler(DragDrop.DragOverEvent, (object? _, DragEventArgs e) =>
        {
            if (!e.DataTransfer.Formats.Contains(TabDragFormat) ||
                s_tabDragPayload is not TabItem dragged || dragged == tab)
            {
                e.DragEffects = DragDropEffects.None;
                return;
            }
            e.DragEffects = DragDropEffects.Move;
            e.Handled     = true;
            var isLeft = e.GetPosition(headerBorder).X < headerBorder.Bounds.Width / 2;
            SetTabDropVisual(headerBorder, isLeft ? TabDropSide.Left : TabDropSide.Right);
        });

        headerBorder.AddHandler(DragDrop.DragLeaveEvent, (object? _, DragEventArgs _2) =>
            SetTabDropVisual(headerBorder, TabDropSide.None));

        headerBorder.AddHandler(DragDrop.DropEvent, (object? _, DragEventArgs e) =>
        {
            SetTabDropVisual(headerBorder, TabDropSide.None);
            if (!e.DataTransfer.Formats.Contains(TabDragFormat) ||
                s_tabDragPayload is not TabItem dragged || dragged == tab) return;

            var isLeft  = e.GetPosition(headerBorder).X < headerBorder.Bounds.Width / 2;
            var items   = TerminalTabs.Items;
            var fromIdx = items.IndexOf(dragged);
            if (fromIdx < 0) return;

            // Suppress the PTY-kill that normally fires when a TerminalControl
            // is detached from the visual tree — the tab is only moving positions.
            _tabStates.TryGetValue(dragged, out var draggedState);
            var terminals = draggedState?.Instance?.Terminals ?? [];
            foreach (var t in terminals) t.BeginReparent();

            items.Remove(dragged);
            var toIdx = items.IndexOf(tab);
            if (toIdx < 0) toIdx = items.Count;
            else if (!isLeft) toIdx++;
            toIdx = Math.Clamp(toIdx, 0, items.Count);
            items.Insert(toIdx, dragged);
            TerminalTabs.SelectedItem = dragged;

            // Re-enable the cleanup hook once the control is settled in its new slot.
            if (terminals.Count > 0)
                Dispatcher.UIThread.Post(() => { foreach (var t in terminals) t.EndReparent(); }, DispatcherPriority.Loaded);
        });

        TerminalTabs.Items.Add(tab);
        TerminalTabs.SelectedItem = tab;

        FocusTerminal((Control?)instance.Terminal ?? instance.TabContent);
    }

    private void WireSessionInstance(TabState state, ISessionInstance instance)
    {
        // The tab shows the session's name; the active pane's OSC title (what the remote
        // shell sets, typically user@host: dir) is in the tooltip. A session without a
        // name falls back to showing the OSC title itself.
        instance.TitleChanged += (_, _) =>
        {
            state.TitleBlock.Text = TabLabel(state.Def, instance.Title);
            ToolTip.SetTip(state.TitleBlock, TabToolTip(state.Def, instance.Title));
        };

        instance.SessionEnded += (_, _) =>
        {
            // Remember the tmux session before the instance goes, so Reconnect can reattach it.
            var ssh = instance as SshSessionInstance;
            state.TmuxSession = ssh?.TmuxSession;
            if (ssh?.TmuxControlSession is { } control) state.TmuxControlSession = control;
            var endMessage = ssh?.EndMessage;
            state.Instance = null;
            instance.Dispose();
            // Session died naturally (SSH disconnect) — editors can no longer upload.
            if (state.SftpEditorSessionId.HasValue)
                _editors.NotifySessionEnded(state.SftpEditorSessionId.Value);
            Dispatcher.UIThread.Post(() => ShowDisconnectOverlay(state, endMessage));
        };

        if (instance is SshSessionInstance sshInstance)
        {
            sshInstance.TmuxStateChanged += (_, _) =>
            {
                if (!ReferenceEquals(state.Instance, sshInstance)) return;
                // Follows renames and session switches, for Reconnect.
                if (sshInstance.TmuxControlSession is { } shown) state.TmuxControlSession = shown;
                UpdateTmuxBadge(state);
            };
            // The tab went into tmux or back to its shell: other panes, other split target.
            sshInstance.ModeChanged += (_, _) =>
            {
                if (!ReferenceEquals(state.Instance, sshInstance)) return;
                state.TmuxControlSession = sshInstance.TmuxControlSession;
                UpdateTmuxBadge(state);
                UpdateSplitButtons();
                state.FloatingWindow?.RefreshPaneToolbar();
                if (state.FloatingWindow is not null || ReferenceEquals(TerminalTabs.SelectedItem, state.Tab))
                    FocusTerminal((Control?)sshInstance.Terminal ?? sshInstance.TabContent);
            };
            sshInstance.Notice += message => Toast.Show(OwnerOf(state), message, TimeSpan.FromSeconds(6));
        }

        // SFTP opened/closed after connect (post-connect toggle) — refresh the left
        // pane if this session's tab is the one currently selected, or the floating
        // window's SFTP column if the tab is floating.
        instance.SftpPanelChanged += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            // Keep the editor-session id in sync so tab-close cleanup still works.
            state.SftpEditorSessionId = (instance.SftpPanel as SftpFileBrowserView)?.SessionEditorId
                                        ?? state.SftpEditorSessionId;
            if (state.FloatingWindow is { } win)
                win.SetSftpPanel(instance.SftpPanel);
            else if (TerminalTabs?.SelectedItem == state.Tab)
                AttachSftpPanel(state, switchToSftpTab: instance.IsSftpActive);
        });
    }

    private void ShowDisconnectOverlay(TabState state, string? reason = null)
    {
        if (!_tabStates.ContainsKey(state.Tab)) return;

        var overlay = new SessionEndedOverlay(reason, TmuxReattachHint(state));
        state.Overlay = overlay;
        UpdateSplitButtons();
        UpdateTmuxBadge(state);
        state.Host.Children.Add(overlay);
        ClearSftpPanelIfNeeded(state.Tab);
        state.FloatingWindow?.SetSftpPanel(null);   // the dead session's browser

        overlay.CloseRequested     += async (_, _) => await CloseTabAsync(state.Tab);
        overlay.ReconnectRequested += async (_, _) => await ReconnectTabAsync(state);
    }

    /// <summary>
    /// Legacy tmux in a freshly connected SSH tab: types the attach of the session the
    /// shell was in when it dropped, else of the configured auto-attach. Not when the
    /// launcher already opened tmux through control mode (tmux 3.2+). One attach only —
    /// a second one would be typed into tmux itself. Never when legacy tmux is turned off
    /// in Settings.
    /// </summary>
    private void StartTmux(TabState state, ISessionInstance instance)
    {
        if (instance is not SshSessionInstance ssh || ssh.IsTmuxMode || ssh.TmuxAutoAttachHandled) return;
        var session = state.TmuxSession;
        var autoAttach = (state.Def.Settings as SshSettings)?.TmuxAutoAttach;
        if (string.IsNullOrEmpty(session)) session = autoAttach;
        if (string.IsNullOrEmpty(session)) return;

        if (SettingsService.App.TmuxLegacyMode == TmuxLegacyMode.Never)
        {
            // Only an auto-attach the user configured is worth explaining; a reattach of a
            // tmux they typed themselves just doesn't happen.
            if (session == autoAttach)
                Toast.Show(OwnerOf(state),
                    ssh.TmuxVersion is { } version
                        ? $"tmux: {version} is too old for control mode (3.2+), and legacy tmux is off in Settings. Not attaching '{session}'."
                        : $"tmux: not attaching '{session}': tmux wasn't found on this host.",
                    TimeSpan.FromSeconds(6));
            return;
        }
        ssh.AttachTmuxWhenReady(session);
    }

    /// <summary>Opens the tab menu at <paramref name="anchor"/> (a header icon/button, or the floating window's toolbar).</summary>
    private void OpenTabMenu(TabState state, Control anchor, PlacementMode placement)
    {
        var menu = new ContextMenu { Placement = placement };
        PopulateTabMenu(menu, state);
        menu.Open(anchor);
    }

    /// <summary>
    /// Fills a tab's right-click menu: things for the whole tab only (SFTP browser, float
    /// or dock, close). Rebuilt on every open: the session instance changes on reconnect,
    /// and a floating tab gets Dock Back instead of the tab-strip items.
    /// </summary>
    private void PopulateTabMenu(ContextMenu menu, TabState state)
    {
        menu.Items.Clear();
        var tab = state.Tab;
        bool floating = state.FloatingWindow is not null;

        // SFTP browser toggle — the only way to open it for a floating tab, whose
        // window has no "Open SFTP browser" placeholder of its own.
        if (state.Overlay is null && state.Instance is { CanUseSftp: true } inst)
        {
            var sftp = new MenuItem { Header = inst.IsSftpActive ? "Close SFTP Browser" : "Open SFTP Browser" };
            sftp.Click += async (_, _) =>
            {
                bool open = !inst.IsSftpActive;
                if (!await inst.SetSftpEnabledAsync(open))
                    Toast.Show(this, open ? "Couldn't open the SFTP browser." : "Couldn't close the SFTP browser.");
                else if (open)
                    RevealSftp(state);   // asked for it explicitly: don't leave it collapsed
            };
            menu.Items.Add(sftp);
            menu.Items.Add(new Separator());
        }

        if (floating)
        {
            var dock = new MenuItem { Header = "Dock Back" };
            dock.Click += (_, _) => state.FloatingWindow?.RequestDockBack();
            menu.Items.Add(dock);
        }
        else
        {
            var popOut = new MenuItem { Header = "Float in Separate Window" };
            popOut.Click += (_, _) => PopOutTab(tab);
            menu.Items.Add(popOut);
        }
        menu.Items.Add(new Separator());

        var close = new MenuItem { Header = "Close" };
        close.Click += async (_, _) => await CloseTabAsync(tab);
        menu.Items.Add(close);

        if (!floating)
        {
            var idx = TerminalTabs.Items.IndexOf(tab);
            var others = new MenuItem { Header = "Close Others", IsEnabled = TerminalTabs.Items.Count > 1 };
            var right  = new MenuItem { Header = "Close to the Right", IsEnabled = idx >= 0 && idx < TerminalTabs.Items.Count - 1 };
            others.Click += async (_, _) => await CloseOtherTabsAsync(tab);
            right.Click  += async (_, _) => await CloseTabsToRightAsync(tab);
            menu.Items.Add(others);
            menu.Items.Add(right);
        }
    }

    private static string? TmuxReattachHint(TabState state) =>
        state.TmuxControlSession is { } control ? $"Reconnect will reattach tmux session '{control}' (control mode)."
        : state.TmuxSession is { } name ? $"Reconnect will reattach tmux session '{name}'."
        : null;

    /// <summary>The floating window's copy of a tab's TMUX badge.</summary>
    private TmuxBadge NewFloatingBadge(TabState state)
    {
        var badge = new TmuxBadge();
        badge.Clicked += (_, _) => OpenTmuxMenu(state, badge);
        var ssh = state.Instance as SshSessionInstance;
        badge.SetState(ssh?.TmuxBadgeState ?? TmuxBadgeState.Disconnected, ssh?.TmuxControlSession ?? ssh?.TmuxSession);
        return badge;
    }

    /// <summary>The window a tab is shown in: its floating window, or this one.</summary>
    private Window OwnerOf(TabState state) => (Window?)state.FloatingWindow ?? this;

    /// <summary>Shows the tab's tmux state on its TMUX badge (and its floating window's).</summary>
    private static void UpdateTmuxBadge(TabState state)
    {
        var ssh = state.Instance as SshSessionInstance;
        var badgeState = ssh?.TmuxBadgeState ?? TmuxBadgeState.Disconnected;
        var session = ssh?.TmuxControlSession ?? ssh?.TmuxSession;
        state.Badge?.SetState(badgeState, session);
        state.FloatingBadge?.SetState(badgeState, session);
    }

    /// <summary>
    /// Opens the tab's tmux menu at its badge. The last known host state is shown straight
    /// away and the host is queried in the background; the items are only rebuilt if the
    /// answer differs, since replacing them while the menu is open makes it flash.
    /// </summary>
    private void OpenTmuxMenu(TabState state, Control anchor)
    {
        var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
        if (state.Instance is not SshSessionInstance ssh)
        {
            menu.Items.Add(Disabled("Disconnected"));
            menu.Open(anchor);
            return;
        }
        if (ssh.LastTmuxMenuState is { } cached) BuildTmuxMenu(menu, state, ssh, cached);
        else menu.Items.Add(Disabled("Loading…"));
        menu.Open(anchor);
        _ = RefreshTmuxMenuAsync(menu, state, ssh);
    }

    private async Task RefreshTmuxMenuAsync(ContextMenu menu, TabState state, SshSessionInstance ssh)
    {
        var fresh = await ssh.GetTmuxMenuStateAsync();
        if (menu.IsOpen) BuildTmuxMenu(menu, state, ssh, fresh);
    }

    /// <summary>
    /// Builds the tmux menu for what the tab shows: a tmux session (control mode) or its
    /// shell. No-op when the menu already shows <paramref name="menu"/>.
    /// </summary>
    private void BuildTmuxMenu(ContextMenu root, TabState state, SshSessionInstance ssh, SshSessionInstance.TmuxMenuState menu)
    {
        var signature = $"{ssh.TmuxControlSession}|{menu.Signature}";
        if (Equals(root.Tag, signature)) return;
        root.Tag = signature;
        root.Items.Clear();

        if (menu.Version is null)
        {
            root.Items.Add(Disabled("tmux not found on this host"));
            return;
        }

        if (ssh.TmuxControlSession is { } shown)
            BuildTmuxModeItems(root, state, ssh, menu, shown);
        else if (TmuxClient.SupportsControlMode(menu.Version))
            BuildShellModeItems(root, state, ssh, menu);
        else
        {
            root.Items.Add(Disabled("Control mode needs tmux 3.2 or later"));
            if (SettingsService.App.TmuxLegacyMode == TmuxLegacyMode.Never)
                root.Items.Add(Disabled("Legacy tmux actions are off (Settings → General)"));
            else
            {
                root.Items.Add(new Separator());
                BuildLegacyItems(root.Items, state, ssh, menu);
            }
        }

        root.Items.Add(new Separator());
        root.Items.Add(Disabled(menu.Version));
    }

    private static MenuItem Disabled(string header) => new() { Header = header, IsEnabled = false };

    private static string SessionDetail(TmuxSessionInfo session)
    {
        var windows = session.Windows == 1 ? "1 window" : $"{session.Windows} windows";
        return session.AttachedClients > 0 ? $"{windows}, attached elsewhere" : windows;
    }

    /// <summary>A shell tab: sessions to show in this tab or a new one (control mode), and the legacy actions.</summary>
    private void BuildShellModeItems(ContextMenu root, TabState state, SshSessionInstance ssh, SshSessionInstance.TmuxMenuState menu)
    {
        // The shell is in tmux already (started by hand, or a legacy attach): offer to
        // show that session natively instead of leaving it running inside the shell.
        if (menu.Own is { } own)
        {
            var native = new MenuItem { Header = $"Show '{own.SessionName}' Natively" };
            ToolTip.SetTip(native,
                "This tab's shell is running tmux itself. Show the session through control mode " +
                "(native tabs and panes) and detach the shell's tmux client.");
            native.Click += async (_, _) => await RunTmuxActionAsync(state, ssh, ssh.ShowOwnTmuxNativelyAsync);
            root.Items.Add(native);
            root.Items.Add(new Separator());
        }

        foreach (var session in menu.Sessions)
        {
            var name = session.Name;
            bool isOwn = menu.Own?.SessionName == name;
            var item = new MenuItem
            {
                Header = isOwn
                    ? $"● {name}  (this shell)"
                    : $"{name}  ({SessionDetail(session)})",
            };
            // Picking the shell's own session takes it over rather than adding a second
            // client next to the one still running in the hidden shell.
            item.Click += async (_, _) => await RunTmuxActionAsync(state, ssh,
                isOwn ? ssh.ShowOwnTmuxNativelyAsync : () => ssh.EnterTmuxAsync(name));
            root.Items.Add(item);
        }
        if (menu.Sessions.Count == 0) root.Items.Add(Disabled("No sessions"));

        var newItem = new MenuItem { Header = "New Session…" };
        newItem.Click += async (_, _) =>
        {
            if (await AskNewSessionNameAsync(state, menu) is { } name)
                await RunTmuxActionAsync(state, ssh, () => ssh.EnterTmuxAsync(name));
        };
        root.Items.Add(newItem);
        root.Items.Add(new Separator());

        var newTab = new MenuItem { Header = "Open in New Tab" };
        foreach (var session in menu.Sessions)
        {
            var name = session.Name;
            var item = new MenuItem { Header = name };
            item.Click += async (_, _) => await LaunchAndAddTabAsync(state.Def, name);
            newTab.Items.Add(item);
        }
        if (menu.Sessions.Count > 0) newTab.Items.Add(new Separator());
        var newTabSession = new MenuItem { Header = "New Session…" };
        newTabSession.Click += async (_, _) =>
        {
            if (await AskNewSessionNameAsync(state, menu) is { } name)
                await LaunchAndAddTabAsync(state.Def, name);
        };
        newTab.Items.Add(newTabSession);
        root.Items.Add(newTab);

        if (SettingsService.App.TmuxLegacyMode == TmuxLegacyMode.Always)
        {
            var legacy = new MenuItem { Header = "Legacy (typed into the shell)" };
            BuildLegacyItems(legacy.Items, state, ssh, menu);
            root.Items.Add(legacy);
        }
    }

    /// <summary>A tab in tmux mode: the session it shows, and what to do with it.</summary>
    private void BuildTmuxModeItems(ContextMenu root, TabState state, SshSessionInstance ssh,
        SshSessionInstance.TmuxMenuState menu, string shown)
    {
        root.Items.Add(Disabled($"Session '{shown}'"));

        var others = menu.Sessions.Where(s => s.Name != shown).ToList();
        var switchItem = new MenuItem { Header = "Switch to Session", IsEnabled = others.Count > 0 };
        foreach (var session in others)
        {
            var name = session.Name;
            var item = new MenuItem { Header = $"{name}  ({SessionDetail(session)})" };
            item.Click += (_, _) => { ssh.SwitchTmuxSession(name); FocusSession(ssh); };
            switchItem.Items.Add(item);
        }
        root.Items.Add(switchItem);

        var newWindow = new MenuItem { Header = "New Window" };
        newWindow.Click += (_, _) => { ssh.NewTmuxWindow(); FocusSession(ssh); };
        root.Items.Add(newWindow);

        var rename = new MenuItem { Header = "Rename Session…" };
        rename.Click += async (_, _) =>
        {
            var dialog = new RenameDialog(shown) { Title = "Rename tmux Session" };
            var name = await dialog.ShowDialog<string?>(OwnerOf(state));
            if (!string.IsNullOrWhiteSpace(name)) ssh.RenameTmuxSession(name.Trim());
            FocusSession(ssh);
        };
        root.Items.Add(rename);
        root.Items.Add(new Separator());

        var detach = new MenuItem { Header = "Detach (back to the shell)" };
        detach.Click += (_, _) => ssh.DetachTmux();
        root.Items.Add(detach);

        var kill = new MenuItem { Header = "Kill Session…" };
        kill.Click += async (_, _) =>
        {
            bool yes = await MessageDialog.ShowConfirmAsync(OwnerOf(state), "Kill tmux Session",
                $"Kill tmux session '{shown}'? Its windows, and the programs running in them, end for every client.");
            if (yes) ssh.KillTmuxSession();
            else FocusSession(ssh);
        };
        root.Items.Add(kill);
    }

    /// <summary>The legacy actions: tmux attached by typing into the tab's shell.</summary>
    private void BuildLegacyItems(ItemCollection items, TabState state, SshSessionInstance ssh, SshSessionInstance.TmuxMenuState menu)
    {
        foreach (var session in menu.Sessions)
        {
            bool current = menu.Own?.SessionName == session.Name;
            var item = new MenuItem
            {
                Header    = $"{(current ? "● " : "")}{session.Name}  ({(current ? "this shell" : SessionDetail(session))})",
                IsEnabled = !current,
            };
            var name = session.Name;
            item.Click += async (_, _) => await RunTmuxActionAsync(state, ssh, () => ssh.AttachTmuxAsync(name));
            items.Add(item);
        }
        if (menu.Sessions.Count == 0) items.Add(Disabled("No sessions"));

        var newItem = new MenuItem { Header = "New Session…" };
        newItem.Click += async (_, _) =>
        {
            var dialog = new RenameDialog("") { Title = "New tmux Session (legacy)" };
            var name = await dialog.ShowDialog<string?>(OwnerOf(state));
            if (name is null) return;
            await RunTmuxActionAsync(state, ssh, () => ssh.NewTmuxSessionAsync(name));
        };
        items.Add(newItem);

        if (menu.Own is not null)
        {
            var detachItem = new MenuItem { Header = $"Detach from '{menu.Own.SessionName}'" };
            detachItem.Click += async (_, _) => await RunTmuxActionAsync(state, ssh, ssh.DetachTmuxAsync);
            items.Add(detachItem);
        }
    }

    /// <summary>Asks for a new session's name; blank means the first free number, as tmux names them.</summary>
    private async Task<string?> AskNewSessionNameAsync(TabState state, SshSessionInstance.TmuxMenuState menu)
    {
        var dialog = new RenameDialog("") { Title = "New tmux Session" };
        var name = await dialog.ShowDialog<string?>(OwnerOf(state));
        if (name is null) return null;
        if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
        var taken = menu.Sessions.Select(s => s.Name).ToHashSet();
        int n = 0;
        while (taken.Contains(n.ToString(System.Globalization.CultureInfo.InvariantCulture))) n++;
        return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task RunTmuxActionAsync(TabState state, SshSessionInstance ssh, Func<Task<string?>> action)
    {
        string? error;
        try { error = await action(); }
        catch (Exception ex) { error = ex.Message; }
        if (error is not null) Toast.Show(OwnerOf(state), "tmux: " + error, TimeSpan.FromSeconds(6));
        FocusSession(ssh);
    }

    private void FocusSession(SshSessionInstance ssh) => FocusTerminal((Control?)ssh.Terminal ?? ssh.TabContent);

    private async Task ReconnectTabAsync(TabState state)
    {
        if (!_tabStates.ContainsKey(state.Tab)) return;

        // Remove overlay and show a "Reconnecting…" indicator.
        state.Overlay = null;
        state.Host.Children.Clear();

        var bar   = new ProgressBar { IsIndeterminate = true, Width = 220, Height = 6 };
        var label = new TextBlock
        {
            Text                = $"Reconnecting to {state.Def.Name}…",
            FontSize            = 13,
            Foreground          = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        state.Host.Children.Add(new StackPanel
        {
            VerticalAlignment   = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Spacing             = 14,
            Children            = { bar, label },
        });

        ISessionInstance? newInstance = null;
        string? errorMessage = null;
        try
        {
            newInstance = await LaunchSessionAsync(state.Def, state.TmuxControlSession, fallbackToShell: true);
        }
        catch (OperationCanceledException)
        {
            // User cancelled credentials — put the overlay back without an error message.
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
        }

        // Abort if the tab was closed while we were connecting.
        if (!_tabStates.ContainsKey(state.Tab))
        {
            newInstance?.Dispose();
            return;
        }

        state.Host.Children.Clear();

        if (newInstance is null)
        {
            // Reconnect failed or was cancelled — show overlay again (with optional reason).
            var overlay = new SessionEndedOverlay(errorMessage, TmuxReattachHint(state));
            state.Overlay = overlay;
            state.Host.Children.Add(overlay);
            overlay.CloseRequested     += async (_, _) => await CloseTabAsync(state.Tab);
            overlay.ReconnectRequested += async (_, _) => await ReconnectTabAsync(state);
            return;
        }

        // Success — swap in the new terminal.
        state.Instance = newInstance;
        UpdateSplitButtons();
        state.Host.Children.Add(newInstance.TabContent);
        WireSessionInstance(state, newInstance);
        StartTmux(state, newInstance);
        state.TmuxControlSession = (newInstance as SshSessionInstance)?.TmuxControlSession;
        UpdateTmuxBadge(state);
        state.FloatingWindow?.RefreshPaneToolbar();
        FocusTerminal((Control?)newInstance.Terminal ?? newInstance.TabContent);

        // Re-attach the new instance's SFTP panel. ShowDisconnectOverlay replaced
        // the panel host with the "No SFTP session active" placeholder on disconnect;
        // the reconnected view is alive and navigating home, so it just needs to be
        // shown again. Only re-attach when this is the selected tab, and don't force
        // the left pane over to the SFTP tab (respect where the user currently is).
        if (state.FloatingWindow is { } win)
            win.SetSftpPanel(newInstance.SftpPanel);
        else if (ReferenceEquals(TerminalTabs?.SelectedItem, state.Tab))
            AttachSftpPanel(state, switchToSftpTab: false);
    }

    // -------------------------------------------------------------------------
    // Tab drag-and-drop helpers
    // -------------------------------------------------------------------------

    private static void SetTabDropVisual(Border headerBorder, TabDropSide side)
    {
        switch (side)
        {
            case TabDropSide.Left:
                headerBorder.BorderBrush     = TabDropBrush;
                headerBorder.BorderThickness = new Thickness(2, 0, 0, 0);
                break;
            case TabDropSide.Right:
                headerBorder.BorderBrush     = TabDropBrush;
                headerBorder.BorderThickness = new Thickness(0, 0, 2, 0);
                break;
            default:
                headerBorder.BorderThickness = new Thickness(0);
                break;
        }
    }

    private void ClearAllTabDropVisuals()
    {
        foreach (var s in _tabStates.Values)
            SetTabDropVisual(s.HeaderBorder, TabDropSide.None);
    }

    private async Task CloseOtherTabsAsync(TabItem keepTab)
    {
        var others = TerminalTabs.Items.Cast<TabItem>()
            .Where(t => t != keepTab && _tabStates.ContainsKey(t))
            .ToList();
        if (others.Count == 0) return;
        if (others.Count >= 2 && !await ConfirmCloseTabsAsync(others.Count)) return;
        foreach (var t in others)
            await CloseTabAsync(t, skipConfirm: true);
    }

    private async Task CloseTabsToRightAsync(TabItem tab)
    {
        var right = TerminalTabs.Items.Cast<TabItem>()
            .SkipWhile(t => t != tab).Skip(1)
            .Where(t => _tabStates.ContainsKey(t))
            .ToList();
        if (right.Count == 0) return;
        if (right.Count >= 2 && !await ConfirmCloseTabsAsync(right.Count)) return;
        foreach (var t in right)
            await CloseTabAsync(t, skipConfirm: true);
    }

    private async Task<bool> ConfirmCloseTabsAsync(int count)
    {
        var tcs       = new TaskCompletionSource<bool>();
        var closeBtn  = new Button { Content = $"Close {count} tabs", IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true };

        var dialog = new Window
        {
            Title = "Close Tabs",
            Width = 320,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Content = new StackPanel
            {
                Margin  = new Thickness(20, 16),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Close {count} tabs?",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = Brushes.White,
                    },
                    new StackPanel
                    {
                        Orientation         = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { closeBtn, cancelBtn },
                    },
                },
            },
        };

        closeBtn.Click  += (_, _) => { tcs.TrySetResult(true);  dialog.Close(); };
        cancelBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        dialog.Closed   += (_, _) => tcs.TrySetResult(false);
        dialog.Opened   += (_, _) => closeBtn.Focus(NavigationMethod.Tab);

        await dialog.ShowDialog(this);
        return await tcs.Task;
    }

    /// <summary>
    /// Asks the user to confirm closing a single still-active session tab.
    /// Also persists the "Don't ask again" preference when ticked.
    /// </summary>
    private async Task<bool> ConfirmCloseActiveSessionAsync(TabState state)
    {
        var tcs       = new TaskCompletionSource<bool>();
        var closeBtn  = new Button { Content = "Close", IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", IsCancel = true };
        var dontAsk   = new CheckBox { Content = "Don't ask again", Foreground = Brushes.White };

        var dialog = new Window
        {
            Title = "Close session?",
            Width = 320,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            Content = new StackPanel
            {
                Margin  = new Thickness(20, 16),
                Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Close \"{state.Def.Name}\"?",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = Brushes.White,
                    },
                    dontAsk,
                    new StackPanel
                    {
                        Orientation         = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { closeBtn, cancelBtn },
                    },
                },
            },
        };

        closeBtn.Click  += (_, _) => { tcs.TrySetResult(true);  dialog.Close(); };
        cancelBtn.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        dialog.Closed   += (_, _) => tcs.TrySetResult(false);
        dialog.Opened   += (_, _) => closeBtn.Focus(NavigationMethod.Tab);

        await dialog.ShowDialog(this);
        var confirmed = await tcs.Task;

        if (confirmed && dontAsk.IsChecked == true)
        {
            SettingsService.App.ConfirmExitWithOpenSessions = false;
            SettingsService.SaveApp();
        }

        return confirmed;
    }

    private async Task CloseTabAsync(TabItem tab, bool skipConfirm = false)
    {
        if (!_tabStates.TryGetValue(tab, out var state)) return;

        // Ask before killing an active session, unless the caller already showed
        // a confirmation (floating-window dialog, group-close, overlay close button).
        if (!skipConfirm
            && state.Instance != null
            && SettingsService.App.ConfirmExitWithOpenSessions
            && !await ConfirmCloseActiveSessionAsync(state))
            return;

        _tabStates.Remove(tab);

        // Close any open editor windows before killing the SFTP client, giving
        // the user a chance to upload dirty buffers while the connection is alive.
        if (state.SftpEditorSessionId.HasValue)
            await _editors.CloseSessionEditorsAsync(state.SftpEditorSessionId.Value);

        state.Instance?.Kill();
        state.Instance?.Dispose();

        // If the session is floating, force-close the floating window without docking back.
        if (state.FloatingWindow != null)
        {
            state.FloatingWindow.ForceClose();
            state.FloatingWindow = null;
            _floatingOrder.Remove(state);
            RefreshFloatingStrip();
        }

        TerminalTabs.Items.Remove(tab);
        ClearSftpPanelIfNeeded(tab);
    }

    private static MaterialIconKind ResolveIconKind(SessionDefinition def)
    {
        if (def.IconKind is not null && Enum.TryParse<MaterialIconKind>(def.IconKind, out var custom))
            return custom;
        return def.Kind switch
        {
            SessionKind.Local  => MaterialIconKind.Monitor,
            SessionKind.Ssh    => MaterialIconKind.Server,
            SessionKind.Serial => MaterialIconKind.Usb,
            _                  => MaterialIconKind.HelpCircleOutline,
        };
    }

    private static IBrush ResolveIconBrush(SessionDefinition def)
    {
        if (def.IconColor is not null)
        {
            try { return new SolidColorBrush(Color.Parse(def.IconColor)); }
            catch { }
        }
        return new SolidColorBrush(Color.Parse("#BDBDBD"));
    }

    /// <summary>
    /// Removes the tab from the main strip and opens it as an independent floating window.
    /// </summary>
    private void PopOutTab(TabItem tab)
    {
        if (!_tabStates.TryGetValue(tab, out var state)) return;
        if (state.FloatingWindow != null) return; // already floating

        // Tell the terminal controls (one per pane) not to kill their PTYs on detach.
        var terminals = state.Instance?.Terminals ?? [];
        foreach (var t in terminals) t.BeginReparent();

        // Detach content from the TabItem so the host Panel can be re-parented.
        tab.Content = null;
        TerminalTabs.Items.Remove(tab);

        // If this session's SFTP panel was visible in the main window, replace it with
        // the placeholder so the left pane doesn't hold a stale reference.
        if (state.Instance?.SftpPanel != null &&
            SftpPanelHost?.Content == state.Instance.SftpPanel)
        {
            SftpPanelHost.Content = new TextBlock
            {
                Text = "No SFTP session active",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brushes.Gray,
                FontSize = 11,
            };
            if (LeftTabs?.SelectedIndex == 1)
                LeftTabs.SelectedIndex = 0;
        }

        var win = new FloatingSessionWindow(
            state.Host,
            state.Instance?.SftpPanel,
            state.TitleBlock,
            ResolveIconKind(state.Def),
            ResolveIconBrush(state.Def),
            () => DockBackSession(state),
            async () => await CloseTabAsync(state.Tab, skipConfirm: true),
            (anchor, placement) => OpenTabMenu(state, anchor, placement),
            () => state.Instance?.Panes,
            () => (state.Instance as SshSessionInstance)?.DetachTmux(),
            state.FloatingBadge = state.Badge is null ? null : NewFloatingBadge(state),
            useSessionIcon: state.Def.IconKind is not null || state.Def.IconColor is not null)
        {
            Width = Bounds.Width,
            Height = Bounds.Height,
        };

        win.SidePaneCollapsed = state.SidePaneCollapsed;
        win.SidePaneCollapsedChanged += (_, collapsed) => state.SidePaneCollapsed = collapsed;
        state.FloatingWindow = win;
        win.Show();
        _floatingOrder.Add(state);
        RefreshFloatingStrip();

        // EndReparent after the controls have been re-attached to the new visual tree.
        Dispatcher.UIThread.Post(() => { foreach (var t in terminals) t.EndReparent(); }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// Moves a floating session back into the main tab strip.
    /// Called from <see cref="FloatingSessionWindow"/> via a delegate.
    /// </summary>
    private void DockBackSession(TabState state)
    {
        var win = state.FloatingWindow;
        if (win == null) return;

        // Tell the terminal controls not to kill their PTYs on detach from the floating window.
        var terminals = state.Instance?.Terminals ?? [];
        foreach (var t in terminals) t.BeginReparent();

        // Detach hosted controls from the floating window before re-parenting.
        win.DetachContents();

        // Restore the Tab's content and add it back to the main strip.
        state.Tab.Content = state.Host;
        state.FloatingWindow = null;
        state.FloatingBadge = null;
        _floatingOrder.Remove(state);
        RefreshFloatingStrip();

        TerminalTabs.Items.Add(state.Tab);
        TerminalTabs.SelectedItem = state.Tab;

        // Close the floating window. _isDocking is already true so Closing won't
        // trigger a second dock-back.
        win.Close();

        // EndReparent after re-attachment.
        Dispatcher.UIThread.Post(() => { foreach (var t in terminals) t.EndReparent(); }, DispatcherPriority.Loaded);

        // OnTabSelectionChanged fires and restores the SFTP panel if applicable.
        // Also focus the terminal.
        if (state.Instance?.Terminal is { } tc)
            FocusTerminal(tc);
    }

    // -------------------------------------------------------------------------
    // Floating-session chips in the header
    // -------------------------------------------------------------------------

    private void RefreshFloatingStrip()
    {
        FloatingChips.Children.Clear();
        int count = _floatingOrder.Count;
        FloatingStrip.IsVisible = count > 0;
        if (count == 0) return;

        FloatingStripLabel.Text = $"Floating ({count}):";
        FloatingStripLabel.ContextMenu = count > 1 ? new ContextMenu { Items = { NewReattachAllItem() } } : null;
        foreach (var state in _floatingOrder)
            FloatingChips.Children.Add(NewFloatingChip(state));
    }

    private Border NewFloatingChip(TabState state)
    {
        var title = new TextBlock
        {
            FontSize          = 12,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming      = TextTrimming.CharacterEllipsis,
        };
        // Follow the session's live title (e.g. the remote shell setting it).
        title[!TextBlock.TextProperty] = state.TitleBlock[!TextBlock.TextProperty];

        var icon = new MaterialIcon
        {
            Kind              = ResolveIconKind(state.Def),
            Foreground        = ResolveIconBrush(state.Def),
            Width             = 14,
            Height            = 14,
            Margin            = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(title, 1);

        var chip = new Border
        {
            Classes = { "floatingChip" },
            Child   = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { icon, title } },
        };
        chip[!ToolTip.TipProperty] = state.TitleBlock[!TextBlock.TextProperty];

        chip.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left) ShowFloatingWindow(state);
        };

        var show = new MenuItem { Header = "Show window" };
        show.Click += (_, _) => ShowFloatingWindow(state);
        var reattach = new MenuItem { Header = "Re-attach" };
        reattach.Click += (_, _) => state.FloatingWindow?.RequestDockBack();
        var close = new MenuItem { Header = "Close session" };
        close.Click += async (_, _) => await CloseTabAsync(state.Tab);

        var menu = new ContextMenu { Items = { show, reattach } };
        if (_floatingOrder.Count > 1) menu.Items.Add(NewReattachAllItem());
        menu.Items.Add(new Separator());
        menu.Items.Add(close);
        chip.ContextMenu = menu;
        return chip;
    }

    private MenuItem NewReattachAllItem()
    {
        var item = new MenuItem { Header = $"Re-attach all ({_floatingOrder.Count})" };
        item.Click += (_, _) =>
        {
            foreach (var s in _floatingOrder.ToArray())
                s.FloatingWindow?.RequestDockBack();
        };
        return item;
    }

    private static void ShowFloatingWindow(TabState state)
    {
        if (state.FloatingWindow is not { } win) return;
        if (win.WindowState == WindowState.Minimized)
            win.WindowState = WindowState.Normal;
        win.Activate();
    }

    // -----------------------------------------------------------------------
    // Side pane collapse (per tab)
    // -----------------------------------------------------------------------

    private SidePaneStrip _leftStrip = null!;
    private bool _sidePaneShownCollapsed;

    private TabState? CurrentTabState()
        => TerminalTabs?.SelectedItem is TabItem t && _tabStates.TryGetValue(t, out var s) ? s : null;

    /// <summary>
    /// Collapses or expands the side pane for the selected tab, and remembers it on that
    /// tab. With no tab open there is nothing to make room for, so it stays shown.
    /// <paramref name="showTab"/> picks the pane's tab (Sessions 0, SFTP 1) on expand.
    /// </summary>
    private void SetSidePaneCollapsed(bool collapsed, int? showTab = null)
    {
        var state = CurrentTabState();
        if (state is null && collapsed) return;
        if (state is not null) state.SidePaneCollapsed = collapsed;
        ApplySidePane(collapsed);
        if (!collapsed && showTab is { } index && LeftTabs is not null) LeftTabs.SelectedIndex = index;
        if (collapsed && state?.Overlay is null && (state?.Instance?.Terminal as Control ?? state?.Instance?.TabContent) is { } term)
            FocusTerminal(term);   // focus was in the pane that just went away
    }

    /// <summary>Lays the side pane out collapsed (strip only) or at its saved width.</summary>
    private void ApplySidePane(bool collapsed)
    {
        if (_mainBodyGrid is null || collapsed == _sidePaneShownCollapsed) return;
        _sidePaneShownCollapsed = collapsed;

        var columns = _mainBodyGrid.ColumnDefinitions;
        if (collapsed)
        {
            // Keep the width it had, to come back to (also what a splitter drag saves).
            if (columns[0].ActualWidth > 0)
                SettingsService.Temp.LeftColumnWidthPx = columns[0].ActualWidth;
            columns[0].MinWidth = 0;
            columns[0].Width = new GridLength(0);
            columns[1].Width = new GridLength(0);
        }
        else
        {
            var width = SettingsService.Temp.LeftColumnWidthPx;
            columns[0].MinWidth = 180;
            columns[0].Width = new GridLength(width > 0 ? width : 260, GridUnitType.Pixel);
            columns[1].Width = new GridLength(4, GridUnitType.Pixel);
        }
        LeftPane.IsVisible = LeftSplitter.IsVisible = !collapsed;
        LeftStripHost.IsVisible = collapsed;
    }

    /// <summary>Shows <paramref name="state"/>'s SFTP browser: expands its pane, wherever the tab is.</summary>
    private void RevealSftp(TabState state)
    {
        if (state.FloatingWindow is { } win)
            win.SidePaneCollapsed = false;
        else if (ReferenceEquals(CurrentTabState(), state))
            SetSidePaneCollapsed(false, showTab: 1);
        else
            state.SidePaneCollapsed = false;
    }

    private static void FocusTerminal(Control terminal)
    {
        void OnLoaded(object? s, RoutedEventArgs _)
        {
            terminal.Loaded -= OnLoaded;
            terminal.Focus();
        }
        terminal.Loaded += OnLoaded;
        if (terminal.IsLoaded)
            terminal.Focus();
    }

    // -------------------------------------------------------------------------
    // Toolbar pane controls — act on the selected tab's panes
    // -------------------------------------------------------------------------

    /// <summary>The selected tab's pane container, or null when it can't split (or is disconnected).</summary>
    private PaneLayoutView? SelectedPanes() =>
        TerminalTabs?.SelectedItem is TabItem tab && _tabStates.TryGetValue(tab, out var state) && state.Overlay is null
            ? state.Instance?.Panes
            : null;

    private void UpdateSplitButtons() => PaneToolbar?.Refresh();

    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateSplitButtons();
        if (TerminalTabs is null) return;
        // The side pane follows the selected tab's own setting (shown when there's no tab).
        ApplySidePane(CurrentTabState()?.SidePaneCollapsed ?? false);
        SessionTree.CanHidePane = CurrentTabState() is not null;
        if (TerminalTabs.SelectedItem is not TabItem selected) return;

        _tabStates.TryGetValue(selected, out var selState);

        // Focus the active terminal (skip when a disconnect overlay is showing).
        // Use FocusTerminal so a terminal that isn't loaded yet — e.g. one just
        // revealed by closing the tab above it — gets focused via its Loaded hook
        // instead of being silently skipped.
        if (selState?.Overlay is null && (selState?.Instance?.Terminal as Control ?? selState?.Instance?.TabContent) is { } term)
            FocusTerminal(term);

        // Update SFTP panel
        AttachSftpPanel(selState, switchToSftpTab: true);
    }

    /// <summary>
    /// Points the SFTP panel host at <paramref name="state"/>'s SFTP view (or the
    /// placeholder when there is none / a disconnect overlay is showing). When
    /// <paramref name="switchToSftpTab"/> is true the left pane also switches to the
    /// SFTP tab — desired on explicit tab selection, but not on reconnect where we
    /// don't want to yank the user off the Sessions tab.
    /// </summary>
    private void AttachSftpPanel(TabState? state, bool switchToSftpTab)
    {
        if (SftpPanelHost is null) return;
        if (state?.Overlay is null && state?.Instance?.SftpPanel is { } panel)
        {
            SftpPanelHost.Content = panel;
            if (switchToSftpTab)
                LeftTabs.SelectedIndex = 1; // Switch to SFTP tab
        }
        else
        {
            SftpPanelHost.Content = BuildSftpPlaceholder(state);
        }
    }

    private static TextBlock CreateSftpPlaceholder() => new()
    {
        Text = "No SFTP session active",
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = Brushes.Gray,
        FontSize = 11,
    };

    /// <summary>
    /// Placeholder shown in the SFTP tab when no browser is open. For a connected
    /// SSH session that supports SFTP (i.e. SFTP was deferred or previously closed),
    /// offers an "Open SFTP browser" button that opens it on demand.
    /// </summary>
    private Control BuildSftpPlaceholder(TabState? state)
    {
        var inst = state?.Instance;
        if (state?.Overlay is null && inst is { CanUseSftp: true, IsSftpActive: false })
        {
            var btn = new Button
            {
                Content = "🔌  Open SFTP browser",
                HorizontalAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(12, 6),
            };
            btn.Click += async (_, _) =>
            {
                btn.IsEnabled = false;
                btn.Content = "Connecting…";
                var ok = await inst.SetSftpEnabledAsync(true);
                if (!ok)
                {
                    btn.IsEnabled = true;
                    btn.Content = "🔌  Open SFTP browser";
                    // Panel is re-attached via SftpPanelChanged on success; on failure
                    // leave the button so the user can retry.
                }
            };
            return new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = "SFTP is not open for this session.",
                        Foreground = Brushes.Gray,
                        FontSize = 11,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    },
                    btn,
                },
            };
        }
        return CreateSftpPlaceholder();
    }

    // -----------------------------------------------------------------------
    // Config
    // -----------------------------------------------------------------------

    private void ClearSftpPanelIfNeeded(TabItem closedTab)
    {
        // If the SFTP panel is showing content for the closed tab, replace it with the placeholder.
        if (SftpPanelHost is null) return;
        // After removal the tab is no longer selected; check if no remaining active instance has a panel.
        bool anyHasPanel = _tabStates.Values.Any(s => s.Instance?.SftpPanel != null);
        if (!anyHasPanel)
        {
            SftpPanelHost.Content = CreateSftpPlaceholder();
            // Switch left panel back to Sessions if SFTP tab was active
            if (LeftTabs?.SelectedIndex == 1)
                LeftTabs.SelectedIndex = 0;
        }
    }

    private void SaveConfig() => ConfigStore.Save(_config);

    // -----------------------------------------------------------------------
    // Window lifecycle
    // -----------------------------------------------------------------------

    // Set once the user has confirmed (or no confirmation was needed) so the
    // second Closing event we get after Close() runs straight through.
    private bool _exitConfirmed;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_exitConfirmed
            && SettingsService.App.ConfirmExitWithOpenSessions
            && (_tabStates.Count > 0 || _editors.GetDirtyEditorTitles().Count > 0))
        {
            // Defer close until the user answers the dialog.
            e.Cancel = true;
            _ = ConfirmAndCloseAsync();
            return;
        }

        foreach (var state in _tabStates.Values)
        {
            try { state.Instance?.Kill(); } catch { }
        }
        _tabStates.Clear();

        // Persist window size/state and left-tab selection
        var isMaximized = WindowState == WindowState.Maximized;
        SettingsService.Temp.WindowMaximized = isMaximized;
        // Only save Width/Height when not maximized — keep the restored size
        if (!isMaximized)
        {
            SettingsService.Temp.WindowWidth  = Width;
            SettingsService.Temp.WindowHeight = Height;
        }
        if (LeftTabs != null)
            SettingsService.Temp.ActiveLeftTab = LeftTabs.SelectedIndex;
        if (_mainBodyGrid != null)
            SettingsService.Temp.LeftColumnWidthPx = _mainBodyGrid.ColumnDefinitions[0].ActualWidth;
        SettingsService.SaveTemp();

        SaveConfig();
        base.OnClosing(e);
        Log.Info("app", "Exiting");
        Environment.Exit(0);
    }

    private async Task ConfirmAndCloseAsync()
    {
        var dirtyTitles = _editors.GetDirtyEditorTitles();
        var dialog      = new ExitConfirmDialog(_tabStates.Count, dirtyTitles);
        var result      = await dialog.ShowDialog<bool?>(this);

        if (result != true) return; // user cancelled — keep window open

        if (dialog.DontAskAgain)
        {
            SettingsService.App.ConfirmExitWithOpenSessions = false;
            SettingsService.SaveApp();
        }

        _exitConfirmed = true;
        Close();
    }

    // -----------------------------------------------------------------------
    // Utilities
    // -----------------------------------------------------------------------

    private Task ShowErrorAsync(string title, string message)
    {
        var okBtn = new Button { Content = "OK", HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
        var win = new Window
        {
            Title = title,
            Width = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            SizeToContent = SizeToContent.Height,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                    okBtn,
                }
            },
        };
        okBtn.Click += (_, _) => win.Close();
        win.Opened += (_, _) => okBtn.Focus(NavigationMethod.Tab);
        return win.ShowDialog(this);
    }

    Task ISessionPromptHost.ShowErrorAsync(string title, string message) =>
        ShowErrorAsync(title, message);

    /// <summary>Finds a saved <see cref="SessionDefinition"/> by id, or null if not found.</summary>
    private static SessionDefinition? FindSessionById(Guid id, SessionGroup group)
    {
        foreach (var s in group.Sessions)
            if (s.Id == id) return s;
        foreach (var g in group.Subgroups)
        {
            var found = FindSessionById(id, g);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>Collects all session IDs in the tree (for recent-sessions pruning).</summary>
    private static HashSet<Guid> CollectAllSessionIds(SessionGroup group)
    {
        var set = new HashSet<Guid>();
        void Walk(SessionGroup g)
        {
            foreach (var s in g.Sessions) set.Add(s.Id);
            foreach (var sub in g.Subgroups) Walk(sub);
        }
        Walk(group);
        return set;
    }

    private static List<string> ParseCommandLine(string commandLine)
    {
        var args = new List<string>();
        var current = string.Empty;
        var inQuotes = false;

        foreach (var c in commandLine)
        {
            if (c == '"') { inQuotes = !inQuotes; }
            else if (c == ' ' && !inQuotes)
            {
                if (!string.IsNullOrEmpty(current)) { args.Add(current); current = string.Empty; }
            }
            else { current += c; }
        }

        if (!string.IsNullOrEmpty(current)) args.Add(current);
        return args;
    }

    // -----------------------------------------------------------------------
    // Auto-updater
    // -----------------------------------------------------------------------

    private void ScheduleAutoUpdateCheck()
    {
        // Only auto-check when the feature is enabled
        if (!SettingsService.App.AutoCheckForUpdates) return;

        // Skip dev builds (VersionHelper returns null for 0.0.0-dev)
        if (VersionHelper.CurrentVersion() is null) return;

        var last = SettingsService.Temp.LastUpdateCheck;
        if (last.HasValue && (DateTimeOffset.UtcNow - last.Value) < TimeSpan.FromHours(24)) return;

        // Run ~10 s after the window opens so startup feels instant
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            var info = await UpdateService.CheckAsync();

            // Record that we checked (even if no update was found)
            SettingsService.Temp.LastUpdateCheck = DateTimeOffset.UtcNow;
            SettingsService.SaveTemp();

            if (info is null) return;

            // Skip if the user previously dismissed this exact tag
            if (SettingsService.Temp.SkippedUpdateTag == info.TagName) return;

            Dispatcher.UIThread.Post(() => ShowUpdateDialog(info, manual: false));
        });
    }

    private async void OnCheckForUpdatesClicked(object? sender, RoutedEventArgs e)
    {
        // Manual trigger always runs — ignore SkippedUpdateTag and the 24 h interval
        if (VersionHelper.CurrentVersion() is null)
        {
            var box = new Window
            {
                Title = "Check for updates",
                Width = 360,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.Height,
                Content = new TextBlock
                {
                    Text = "Updates are not available in development builds.",
                    Margin = new Thickness(20),
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            await box.ShowDialog(this);
            return;
        }

        var info = await Task.Run(() => UpdateService.CheckAsync());

        SettingsService.Temp.LastUpdateCheck = DateTimeOffset.UtcNow;
        SettingsService.SaveTemp();

        if (info is null)
        {
            var box = new Window
            {
                Title = "Check for updates",
                Width = 360,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.Height,
                Content = new TextBlock
                {
                    Text = "TermThing is up to date.",
                    Margin = new Thickness(20),
                    TextWrapping = TextWrapping.Wrap,
                },
            };
            await box.ShowDialog(this);
            return;
        }

        ShowUpdateDialog(info, manual: true);
    }

    /// <summary>
    /// On the first launch after an upgrade, shows the release notes for every version
    /// since the last one run. Fresh installs, dev builds and downgrades only record
    /// the version. If GitHub can't be reached, nothing is recorded so the notes are
    /// tried again next launch.
    /// </summary>
    private void ScheduleWhatsNew()
    {
        var current = VersionHelper.CurrentVersion();
        if (current is null) return;

        var temp = SettingsService.Temp;
        var last = Version.TryParse(temp.LastRunVersion, out var v) ? v : null;

        // A config without LastRunVersion predates this setting — that's an upgrade
        // from 0.1.x, unless there was no config at all (fresh install).
        if (SettingsService.IsFreshInstall || (last is not null && last >= current))
        {
            if (last != current)
            {
                temp.LastRunVersion = VersionHelper.Format(current);
                SettingsService.SaveTemp();
            }
            return;
        }

        _ = Task.Run(async () =>
        {
            // Let the window paint and restored sessions start first.
            await Task.Delay(TimeSpan.FromSeconds(2));
            var notes = await UpdateService.GetNotesAsync(last, current);
            if (notes is null) return;

            Dispatcher.UIThread.Post(async () =>
            {
                SettingsService.Temp.LastRunVersion = VersionHelper.Format(current);
                SettingsService.SaveTemp();
                if (notes.Count > 0)
                    await new WhatsNewDialog(notes).ShowDialog(this);
            });
        });
    }

    private async void OnAboutClicked(object? sender, RoutedEventArgs e) =>
        await new AboutDialog().ShowDialog(this);

    private void ShowUpdateDialog(UpdateInfo info, bool manual)
    {
        var dlg = new UpdateAvailableDialog(info, manual, () =>
        {
            // Called by the dialog after the swap script has been launched
            Close();
        });
        dlg.Show(this);
    }
}
