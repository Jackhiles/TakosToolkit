using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace TakosToolkit.Core.Shell;

/// <summary>Runs console programs and streams their output line by line.</summary>
public static class CommandRunner
{
    static CommandRunner() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Console tools write in the OEM code page (e.g. 437), not UTF-8.</summary>
    private static Encoding OemEncoding =>
        Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);

    public static async Task<int> RunAsync(string fileName, string arguments, Action<string> onOutput, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = OemEncoding,
            StandardErrorEncoding = OemEncoding,
        };

        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => Emit(e.Data);
        process.ErrorDataReceived += (_, e) => Emit(e.Data);

        if (!process.Start())
            throw new InvalidOperationException($"Couldn't start {fileName}.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return process.ExitCode;

        void Emit(string? line)
        {
            if (line is null)
                return;
            // Some tools (sfc, DISM) write UTF-16, which shows up as NULs between characters.
            line = line.Replace("\0", "").TrimEnd();
            if (line.Length > 0)
                onOutput(line);
        }
    }

    /// <summary>Runs a command line through cmd.exe so built-ins like "del" and "&amp;&amp;" work.</summary>
    public static Task<int> RunCmdAsync(string commandLine, Action<string> onOutput, CancellationToken ct = default) =>
        RunAsync(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c " + commandLine, onOutput, ct);
}
