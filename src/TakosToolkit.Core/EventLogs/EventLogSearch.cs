using System.Diagnostics.Eventing.Reader;

namespace TakosToolkit.Core.EventLogs;

public sealed record LogEvent(DateTime Time, string Level, string LogName, string Source, int EventId, string Message);

/// <summary>A ready-made event log filter for a common troubleshooting question.</summary>
public sealed record EventPreset(string Id, string Title, string Description, IReadOnlyList<(string Log, string Filter)> Queries, bool RequiresAdmin = false);

public static class EventLogSearch
{
    private const string ErrorsAndWarnings = "(Level=1 or Level=2 or Level=3)";

    public static IReadOnlyList<EventPreset> Presets { get; } =
    [
        new("crashes", "Blue screens & unexpected shutdowns",
            "Kernel-Power 41 (lost power or hard reset), BugCheck 1001 (blue screen) and 6008 (unexpected shutdown).",
            [("System", "(EventID=41 or EventID=1001 or EventID=6008)")]),
        new("restarts", "Who restarted or shut down this PC",
            "Event 1074: a user or program asked for a restart or shutdown, with the reason given.",
            [("System", "(EventID=1074 or EventID=1076)")]),
        new("app-crashes", "App crashes & hangs",
            "Application Error 1000, Application Hang 1002 and .NET Runtime 1026.",
            [("Application", "(EventID=1000 or EventID=1002 or EventID=1026)")]),
        new("disk", "Disk & file system errors",
            "Errors and warnings from disk, NTFS, storage drivers and volume manager. Repeated entries can mean a failing drive.",
            [("System", $"Provider[@Name='disk' or @Name='Ntfs' or @Name='Microsoft-Windows-Ntfs' or @Name='volmgr' or @Name='stornvme' or @Name='storahci' or @Name='iaStorA' or @Name='iaStorAC'] and {ErrorsAndWarnings}")]),
        new("updates", "Windows Update failures",
            "Failed update installs reported by the Windows Update client.",
            [("System", "Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and (Level=1 or Level=2)")]),
        new("logon-failures", "Failed sign-ins",
            "Security event 4625: a sign-in attempt failed (wrong password, locked account, etc.). Needs admin.",
            [("Security", "(EventID=4625)")], RequiresAdmin: true),
        new("all-errors", "All errors (System & Application)",
            "Every critical and error event from the two main logs.",
            [("System", "(Level=1 or Level=2)"), ("Application", "(Level=1 or Level=2)")]),
    ];

    /// <summary>Runs a preset over the last <paramref name="range"/> (null = all time), newest first.</summary>
    public static Task<IReadOnlyList<LogEvent>> SearchAsync(EventPreset preset, TimeSpan? range, int maxPerLog = 500, CancellationToken ct = default) =>
        Task.Run<IReadOnlyList<LogEvent>>(() =>
        {
            var results = new List<LogEvent>();
            foreach (var (log, filter) in preset.Queries)
            {
                ct.ThrowIfCancellationRequested();
                results.AddRange(Query(log, filter, range, maxPerLog, ct));
            }
            results.Sort((a, b) => b.Time.CompareTo(a.Time));
            return results;
        }, ct);

    /// <summary>Counts matching events without formatting messages (fast; used by Health Check).</summary>
    public static int Count(EventPreset preset, TimeSpan range, int cap = 1000)
    {
        int count = 0;
        foreach (var (log, filter) in preset.Queries)
        {
            using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, BuildXPath(filter, range)));
            for (EventRecord? r; count < cap && (r = reader.ReadEvent()) is not null; count++)
                r.Dispose();
        }
        return count;
    }

    internal static string BuildXPath(string filter, TimeSpan? range)
    {
        string time = range is { } r ? $" and TimeCreated[timediff(@SystemTime) <= {(long)r.TotalMilliseconds}]" : "";
        return $"*[System[{filter}{time}]]";
    }

    private static IEnumerable<LogEvent> Query(string log, string filter, TimeSpan? range, int max, CancellationToken ct)
    {
        var query = new EventLogQuery(log, PathType.LogName, BuildXPath(filter, range)) { ReverseDirection = true };
        using var reader = new EventLogReader(query);
        var list = new List<LogEvent>();
        for (int i = 0; i < max; i++)
        {
            ct.ThrowIfCancellationRequested();
            using var record = reader.ReadEvent();
            if (record is null)
                break;

            string message;
            try { message = record.FormatDescription() ?? ""; }
            catch (EventLogException) { message = ""; }
            if (message.Length == 0)
                message = "(No description. The event's source may not be installed on this PC.)";

            list.Add(new LogEvent(
                record.TimeCreated ?? DateTime.MinValue,
                LevelName(record.Level),
                log,
                record.ProviderName ?? "",
                record.Id,
                message.Trim()));
        }
        return list;
    }

    private static string LevelName(byte? level) => level switch
    {
        1 => "Critical",
        2 => "Error",
        3 => "Warning",
        4 or 0 => "Information",
        5 => "Verbose",
        _ => "",
    };
}
