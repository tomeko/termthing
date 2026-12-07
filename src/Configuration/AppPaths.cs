namespace TermThing.Configuration;

/// <summary>Where TermThing keeps its configuration. See <see cref="AppPaths"/>.</summary>
public enum ConfigMode
{
    /// <summary>A <c>config</c> folder next to the executable (the original, portable layout).</summary>
    Portable,

    /// <summary>The OS's per-user application folder.</summary>
    User,

    /// <summary>A folder given at launch with <c>--config-dir</c> or <c>TERMTHING_CONFIG_DIR</c>.</summary>
    Custom,
}

/// <summary>
/// Resolves where configuration and logs live. Decided once at startup, before anything
/// is read — the choice can't itself be a setting, because settings live there:
/// <list type="number">
/// <item><c>--config-dir &lt;path&gt;</c> on the command line, else the
///   <c>TERMTHING_CONFIG_DIR</c> environment variable → <see cref="ConfigMode.Custom"/>.</item>
/// <item>A <c>config</c> folder next to the executable → <see cref="ConfigMode.Portable"/>.
///   Every install from before this choice existed has one, so they carry on unchanged.</item>
/// <item>Otherwise → <see cref="ConfigMode.User"/>: the OS's per-user folder.</item>
/// </list>
/// <see cref="ConfigLocationMover"/> moves an install between Portable and User at runtime.
/// </summary>
public static class AppPaths
{
    public const string ConfigDirArgument = "--config-dir";
    public const string ConfigDirEnvironmentVariable = "TERMTHING_CONFIG_DIR";

    private static readonly object _gate = new();
    private static bool _initialized;
    private static ConfigMode _mode;
    private static string _configDir = string.Empty;
    private static string _logsDir = string.Empty;

    /// <summary>The folder given with <c>--config-dir</c>, kept so the updater can relaunch with it.</summary>
    public static string? ConfigDirFromArguments { get; private set; }

    /// <summary>
    /// Resolves the locations from the command line. Call first thing in <c>Main</c>;
    /// anything touching a path before then resolves without command-line arguments.
    /// </summary>
    public static void Initialize(string[] args)
    {
        lock (_gate)
        {
            ConfigDirFromArguments = ParseConfigDirArgument(args);
            Resolve();
        }
    }

    public static ConfigMode Mode { get { EnsureInitialized(); return _mode; } }

    /// <summary>The <c>config</c> folder next to the executable (whether or not it exists).</summary>
    public static string PortableConfigDirectory => Path.Combine(AppContext.BaseDirectory, "config");

    /// <summary>The OS's per-user config folder (whether or not it exists).</summary>
    public static string UserConfigDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TermThing");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS())
                return Path.Combine(home, "Library", "Application Support", "TermThing");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, "termthing");
        }
    }

    /// <summary>
    /// Logs for <see cref="ConfigMode.User"/>: machine-local, never roaming (Windows),
    /// and where each OS keeps such things.
    /// </summary>
    private static string UserLogsDirectory
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TermThing", "logs");
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (OperatingSystem.IsMacOS())
                return Path.Combine(home, "Library", "Logs", "TermThing");
            var xdg = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
            return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".local", "state") : xdg, "termthing", "logs");
        }
    }

    public static string ConfigDirectory
    {
        get
        {
            EnsureInitialized();
            Directory.CreateDirectory(_configDir);
            return _configDir;
        }
    }

    /// <summary>Daily application log files (see <c>Diagnostics.Log</c>).</summary>
    public static string LogsDirectory
    {
        get
        {
            EnsureInitialized();
            Directory.CreateDirectory(_logsDir);
            return _logsDir;
        }
    }

    public static string SessionsFile =>
        Path.Combine(ConfigDirectory, "termthing.json");

    public static string KnownHostsFile =>
        Path.Combine(ConfigDirectory, "known_hosts.json");

    /// <summary>User-curated app settings (file associations, recent count, etc.).</summary>
    public static string AppSettingsFile =>
        Path.Combine(ConfigDirectory, "appsettings.json");

    /// <summary>Auto-saved UI-state (column widths, recent sessions, last new-session kind).</summary>
    public static string TempSettingsFile =>
        Path.Combine(ConfigDirectory, "tempsettings.json");

    /// <summary>
    /// Points the running app at <paramref name="mode"/>'s folders, so everything saved from
    /// now on goes there. Used by <see cref="ConfigLocationMover"/> once the files are copied.
    /// </summary>
    internal static void SwitchTo(ConfigMode mode)
    {
        if (mode == ConfigMode.Custom) throw new ArgumentException("A custom folder is only chosen at launch.", nameof(mode));
        lock (_gate)
        {
            _initialized = true;
            _mode = mode;
            _configDir = mode == ConfigMode.Portable ? PortableConfigDirectory : UserConfigDirectory;
            _logsDir = mode == ConfigMode.Portable ? PortableLogsDirectory : UserLogsDirectory;
        }
    }

    private static string PortableLogsDirectory => Path.Combine(AppContext.BaseDirectory, "logs");

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (_gate)
        {
            if (!_initialized) Resolve();
        }
    }

    /// <summary>Caller holds <see cref="_gate"/>.</summary>
    private static void Resolve()
    {
        var custom = ConfigDirFromArguments ?? Environment.GetEnvironmentVariable(ConfigDirEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(custom))
        {
            _mode = ConfigMode.Custom;
            _configDir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom));
            _logsDir = Path.Combine(_configDir, "logs");
        }
        else if (Directory.Exists(PortableConfigDirectory))
        {
            _mode = ConfigMode.Portable;
            _configDir = PortableConfigDirectory;
            _logsDir = PortableLogsDirectory;
        }
        else
        {
            _mode = ConfigMode.User;
            _configDir = UserConfigDirectory;
            _logsDir = UserLogsDirectory;
        }
        _initialized = true;
    }

    /// <summary>Accepts <c>--config-dir &lt;path&gt;</c> and <c>--config-dir=&lt;path&gt;</c>.</summary>
    private static string? ParseConfigDirArgument(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == ConfigDirArgument && i + 1 < args.Length) return args[i + 1];
            if (a.StartsWith(ConfigDirArgument + "=", StringComparison.Ordinal)) return a[(ConfigDirArgument.Length + 1)..];
        }
        return null;
    }
}
