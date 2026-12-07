using TermThing.Diagnostics;

namespace TermThing.Configuration;

/// <summary>
/// Moves the configuration between the portable folder (next to the executable) and the
/// OS's per-user folder, and points the running app at the new place — no restart needed,
/// as every save resolves its path through <see cref="AppPaths"/> when it runs.
/// <para>
/// Nothing is deleted. A configuration already at the destination is renamed to a
/// <c>.backup-*</c> folder first; a portable folder that was moved away is renamed to
/// <c>config.moved-*</c> (it has to go, or it would win again at the next start).
/// </para>
/// </summary>
public static class ConfigLocationMover
{
    public sealed record Result(bool Succeeded, string Message);

    public static string DirectoryFor(ConfigMode mode) => mode switch
    {
        ConfigMode.Portable => AppPaths.PortableConfigDirectory,
        ConfigMode.User => AppPaths.UserConfigDirectory,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), "A custom folder is only chosen at launch."),
    };

    /// <summary>True when <paramref name="mode"/>'s folder already holds a TermThing configuration.</summary>
    public static bool HasConfiguration(ConfigMode mode)
    {
        var dir = DirectoryFor(mode);
        return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.json").Any();
    }

    public static Result MoveTo(ConfigMode target)
    {
        var source = AppPaths.Mode;
        if (source == ConfigMode.Custom)
            return new(false, $"The configuration folder was chosen at launch ({AppPaths.ConfigDirArgument} or {AppPaths.ConfigDirEnvironmentVariable}), so it can't be moved from here.");
        if (target == source || target == ConfigMode.Custom)
            return new(false, "The configuration is already there.");

        var sourceDir = AppPaths.ConfigDirectory;
        var targetDir = DirectoryFor(target);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string? targetBackup = null;
        bool copied = false;

        try
        {
            if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
            {
                targetBackup = $"{targetDir}.backup-{stamp}";
                Directory.Move(targetDir, targetBackup);
            }

            CopyDirectory(sourceDir, targetDir);
            copied = true;

            string? movedPortable = null;
            if (source == ConfigMode.Portable)
            {
                movedPortable = $"{sourceDir}.moved-{stamp}";
                Directory.Move(sourceDir, movedPortable);
            }

            AppPaths.SwitchTo(target);
            Log.ReopenAfterMove();
            Log.Info("config", $"Configuration moved from {sourceDir} to {targetDir}");

            var message = $"The configuration is now in:\n{targetDir}";
            if (movedPortable is not null)
                message += $"\n\nThe old portable folder was kept as:\n{movedPortable}\nDelete it once you're happy.";
            else
                message += $"\n\nThe copy in {sourceDir} was left as it was. TermThing no longer uses it while the portable folder exists; delete it once you're happy.";
            if (targetBackup is not null)
                message += $"\n\nWhat was already in the destination was kept as:\n{targetBackup}";
            return new(true, message);
        }
        catch (Exception ex)
        {
            Log.Warn("config", $"Moving the configuration to {targetDir} failed", ex);
            // Undo, so the app keeps using the source and the destination is as it was.
            try
            {
                if (copied && Directory.Exists(targetDir)) Directory.Delete(targetDir, recursive: true);
                if (targetBackup is not null && !Directory.Exists(targetDir)) Directory.Move(targetBackup, targetDir);
            }
            catch (Exception undo)
            {
                Log.Warn("config", "Undoing the failed move failed too", undo);
            }
            return new(false, $"Couldn't move the configuration to {targetDir}:\n{ex.Message}\n\nNothing was changed; TermThing still uses {sourceDir}.");
        }
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.EnumerateDirectories(from))
            CopyDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }
}
