using System.Diagnostics;
using System.ServiceProcess;
using TakosToolkit.Core.Shell;

namespace TakosToolkit.Core.Fixes;

/// <summary>A common repair that can be run with one click.</summary>
public sealed class QuickFix
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public required string Category { get; init; }
    public bool RequiresAdmin { get; init; }

    /// <summary>Shown in a confirmation prompt before running, for fixes that interrupt the user.</summary>
    public string? Warning { get; init; }

    /// <summary>Runs the fix, reporting progress lines. Returns true if every step succeeded.</summary>
    public required Func<Action<string>, CancellationToken, Task<bool>> RunAsync { get; init; }
}

public static class QuickFixCatalog
{
    public static IReadOnlyList<QuickFix> All { get; } = Build();

    public static QuickFix? Find(string id) => All.FirstOrDefault(f => f.Id == id);

    private static List<QuickFix> Build() =>
    [
        // ---- Network ----------------------------------------------------------------------
        new()
        {
            Id = "flush-dns", Category = "Network", Title = "Flush DNS cache",
            Description = "Clears cached name lookups. Try this when a site or server moved and the PC still goes to the old address.",
            RunAsync = (log, ct) => Commands(log, ct, ("ipconfig", "/flushdns")),
        },
        new()
        {
            Id = "renew-ip", Category = "Network", Title = "Release and renew IP address",
            Description = "Asks DHCP for a fresh address on every adapter.",
            Warning = "The network will drop for a few seconds. Don't run this over a remote session to this PC.",
            RunAsync = (log, ct) => Commands(log, ct, ("ipconfig", "/release"), ("ipconfig", "/renew")),
        },
        new()
        {
            Id = "reset-network", Category = "Network", Title = "Reset Winsock and TCP/IP stack",
            Description = "Repairs corrupted network settings (common after VPN or security software removal). Needs a restart afterwards.",
            RequiresAdmin = true,
            Warning = "Network settings are reset to defaults and a restart is needed afterwards.",
            RunAsync = (log, ct) => Commands(log, ct, ("netsh", "winsock reset"), ("netsh", "int ip reset"), ("ipconfig", "/flushdns")),
        },

        // ---- Printing ---------------------------------------------------------------------
        new()
        {
            Id = "clear-spooler", Category = "Printing", Title = "Clear stuck print jobs",
            Description = "Stops the Print Spooler, deletes every queued job, and starts it again.",
            RequiresAdmin = true,
            Warning = "All queued print jobs on this PC will be deleted.",
            RunAsync = async (log, ct) =>
            {
                if (!await StopService("Spooler", log, ct))
                    return false;
                string queue = Path.Combine(Environment.SystemDirectory, "spool", "PRINTERS");
                int deleted = DeleteContents(queue, log);
                log($"Deleted {deleted} queued file(s).");
                return await StartService("Spooler", log, ct);
            },
        },

        // ---- Windows ----------------------------------------------------------------------
        new()
        {
            Id = "gpupdate", Category = "Windows", Title = "Refresh Group Policy",
            Description = "Runs gpupdate /force to apply the latest computer and user policies.",
            RunAsync = (log, ct) => Commands(log, ct, ("gpupdate", "/force")),
        },
        new()
        {
            Id = "restart-explorer", Category = "Windows", Title = "Restart Explorer",
            Description = "Fixes a frozen taskbar, Start menu or desktop.",
            Warning = "The taskbar and open File Explorer windows will close and reopen.",
            RunAsync = async (log, ct) =>
            {
                foreach (var p in Process.GetProcessesByName("explorer"))
                {
                    try { p.Kill(); await p.WaitForExitAsync(ct); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
                log("Explorer stopped.");
                await Task.Delay(1000, ct);
                if (Process.GetProcessesByName("explorer").Length == 0)
                    Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
                log("Explorer started.");
                return true;
            },
        },
        new()
        {
            Id = "sync-time", Category = "Windows", Title = "Sync the clock",
            Description = "Forces a time sync. A wrong clock breaks sign-ins, certificates and Kerberos.",
            RequiresAdmin = true,
            RunAsync = async (log, ct) =>
            {
                await StartService("W32Time", log, ct);
                return await Commands(log, ct, ("w32tm", "/resync /force"));
            },
        },
        new()
        {
            Id = "icon-cache", Category = "Windows", Title = "Refresh icon cache",
            Description = "Fixes blank or wrong icons on the desktop and in Explorer.",
            RunAsync = (log, ct) => Commands(log, ct, ("ie4uinit.exe", "-show")),
        },
        new()
        {
            Id = "clear-temp", Category = "Windows", Title = "Clear temporary files",
            Description = "Deletes files in your Temp folder (and the Windows Temp folder when running as admin). Files in use are skipped.",
            RunAsync = (log, ct) =>
            {
                long before = 0;
                int deleted = DeleteContents(Path.GetTempPath(), log, countBytes: b => before += b);
                if (SystemInfo.SystemSnapshot.IsAdministrator())
                    deleted += DeleteContents(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"), log, countBytes: b => before += b);
                log($"Deleted {deleted:N0} item(s), freeing about {ByteSize.Format(before)}.");
                return Task.FromResult(true);
            },
        },

        // ---- Repair -----------------------------------------------------------------------
        new()
        {
            Id = "sfc", Category = "Repair", Title = "System File Checker (SFC)",
            Description = "Scans protected Windows files and repairs damaged ones. Takes 5–15 minutes.",
            RequiresAdmin = true,
            RunAsync = (log, ct) => Commands(log, ct, ("sfc", "/scannow")),
        },
        new()
        {
            Id = "dism", Category = "Repair", Title = "DISM restore health",
            Description = "Repairs the Windows component store that SFC repairs from. Run before SFC if SFC can't fix files. Takes 10–30 minutes.",
            RequiresAdmin = true,
            RunAsync = (log, ct) => Commands(log, ct, ("DISM", "/Online /Cleanup-Image /RestoreHealth")),
        },
        new()
        {
            Id = "reset-wu", Category = "Repair", Title = "Reset Windows Update",
            Description = "Stops update services, clears the update cache (SoftwareDistribution and catroot2), and restarts them. Fixes updates that fail or hang.",
            RequiresAdmin = true,
            Warning = "Any update currently downloading will start over.",
            RunAsync = async (log, ct) =>
            {
                string[] services = ["wuauserv", "bits", "cryptsvc", "msiserver"];
                foreach (var s in services)
                    await StopService(s, log, ct);

                string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                bool ok = RenameFolder(Path.Combine(windows, "SoftwareDistribution"), $"SoftwareDistribution.old-{stamp}", log)
                        & RenameFolder(Path.Combine(Environment.SystemDirectory, "catroot2"), $"catroot2.old-{stamp}", log);

                foreach (var s in services)
                    await StartService(s, log, ct);
                return ok;
            },
        },

        // ---- Apps -------------------------------------------------------------------------
        new()
        {
            Id = "teams-cache", Category = "Apps", Title = "Clear Microsoft Teams cache",
            Description = "Closes Teams and clears its cache (new and classic Teams). Fixes sign-in loops, missing messages and stale status.",
            Warning = "Teams will be closed.",
            RunAsync = async (log, ct) =>
            {
                await KillProcesses(log, ct, "ms-teams", "Teams");
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                int deleted = 0;
                deleted += DeleteContents(Path.Combine(local, @"Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams"), log);
                deleted += DeleteContents(Path.Combine(roaming, @"Microsoft\Teams"), log);
                log(deleted > 0 ? $"Cleared {deleted:N0} item(s). Start Teams again to rebuild the cache." : "No Teams cache found.");
                return true;
            },
        },
    ];

    // ---- Step helpers ----------------------------------------------------------------------

    private static async Task<bool> Commands(Action<string> log, CancellationToken ct, params (string File, string Args)[] commands)
    {
        bool ok = true;
        foreach (var (file, args) in commands)
        {
            log($"> {file} {args}");
            int code = await CommandRunner.RunAsync(file, args, log, ct);
            if (code != 0)
            {
                log($"(exit code {code})");
                ok = false;
            }
        }
        return ok;
    }

    private static async Task<bool> StopService(string name, Action<string> log, CancellationToken ct)
    {
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status != ServiceControllerStatus.Stopped)
            {
                log($"Stopping {sc.DisplayName}…");
                sc.Stop();
                await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30)), ct);
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            log($"Couldn't stop {name}: {ex.GetBaseException().Message}");
            return false;
        }
    }

    private static async Task<bool> StartService(string name, Action<string> log, CancellationToken ct)
    {
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status != ServiceControllerStatus.Running)
            {
                log($"Starting {sc.DisplayName}…");
                sc.Start();
                await Task.Run(() => sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30)), ct);
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            log($"Couldn't start {name}: {ex.GetBaseException().Message}");
            return false;
        }
    }

    private static async Task KillProcesses(Action<string> log, CancellationToken ct, params string[] names)
    {
        foreach (var name in names)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                    await p.WaitForExitAsync(ct);
                    log($"Closed {name}.");
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    /// <summary>Deletes everything inside a folder (not the folder itself), skipping files in use.</summary>
    internal static int DeleteContents(string folder, Action<string> log, Action<long>? countBytes = null)
    {
        if (!Directory.Exists(folder))
            return 0;

        int deleted = 0, skipped = 0;
        var dir = new DirectoryInfo(folder);
        foreach (var file in dir.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            try
            {
                long size = file.Length;
                file.Attributes = FileAttributes.Normal;
                file.Delete();
                countBytes?.Invoke(size);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        }
        foreach (var sub in dir.EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }))
        {
            try { sub.Delete(recursive: true); deleted++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (skipped > 0)
            log($"Skipped {skipped:N0} file(s) in use in {folder}.");
        return deleted;
    }

    private static bool RenameFolder(string path, string newName, Action<string> log)
    {
        if (!Directory.Exists(path))
            return true;
        try
        {
            Directory.Move(path, Path.Combine(Path.GetDirectoryName(path)!, newName));
            log($"Renamed {path} → {newName}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Couldn't rename {path}: {ex.Message}");
            return false;
        }
    }
}
