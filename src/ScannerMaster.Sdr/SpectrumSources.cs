using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace ScannerMaster.Sdr;

/// <summary>Stopping the SDR makers' command-line programs.</summary>
internal static class ToolProcess
{
    /// <summary>
    /// Kills the program and waits (up to 3 s) until it has gone, so it has let go of the SDR before the next
    /// program opens it; otherwise that one fails with "resource busy".
    /// </summary>
    public static async Task StopAsync(Process process, TimeSpan grace = default)
    {
        try
        {
            if (grace > TimeSpan.Zero)
            {
                // It closed its output: give it a moment to exit by itself, so its exit code is its own.
                using var exit = new CancellationTokenSource(grace);
                try { await process.WaitForExitAsync(exit.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or NotSupportedException)
        {
            // Already gone, or won't die: nothing more to do.
        }
    }
}

/// <summary>What to sweep.</summary>
/// <param name="LnaDb">HackRF LNA (IF) gain 0-40 dB in 8 dB steps; RTL-SDR/SoapySDR: overall gain.</param>
/// <param name="VgaDb">HackRF VGA (baseband) gain 0-62 dB in 2 dB steps.</param>
/// <param name="Amp">HackRF RF amplifier (+11 dB). Off by default: strong local signals overload it.</param>
/// <param name="Ppm">An RTL-SDR's frequency correction in parts per million (its crystal is often off by tens).</param>
public sealed record SweepSettings(long StartHz, long StopHz, double BinHz, int LnaDb = 16, int VgaDb = 20, bool Amp = false, int Ppm = 0)
{
    public long SpanHz => StopHz - StartHz;
}

/// <summary>A source of sweep rows. Receive only: nothing here can transmit.</summary>
public interface ISpectrumSource
{
    /// <summary>Shown in the UI, e.g. "HackRF (hackrf_sweep)".</summary>
    string Name { get; }

    /// <summary>Rows until cancelled or the source ends. Throws with a user-readable message if it can't start.</summary>
    IAsyncEnumerable<SpectrumRow> ReadAsync(SweepSettings settings, CancellationToken ct);
}

/// <summary>Where SDR software (sweep programs, device DLLs) is usually installed on Windows.</summary>
public static class SdrSoftware
{
    /// <summary>
    /// The user's folder (if set, with its Library\bin and bin, so the top of a radioconda-style install will do),
    /// then PATH, then the usual install folders; only ones that exist.
    /// </summary>
    public static IEnumerable<string> Folders(string? userFolder)
    {
        var places = new List<string>();
        if (!string.IsNullOrWhiteSpace(userFolder))
        {
            var top = userFolder.Trim().Trim('"');
            places.AddRange([top, Path.Combine(top, "Library", "bin"), Path.Combine(top, "bin")]);
        }
        places.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        places.AddRange([
            Path.Combine(pf, "HackRF", "bin"), Path.Combine(pf, "PothosSDR", "bin"), Path.Combine(pf, "rtl-sdr"),
            Path.Combine(pf, "bladeRF", "x64"), Path.Combine(home, "radioconda", "Library", "bin"), Path.Combine(home, "radioconda", "Scripts"),
        ]);
        foreach (var raw in places)
        {
            string dir;
            try
            {
                dir = Path.GetFullPath(raw.Trim().Trim('"'));
                if (!Directory.Exists(dir)) continue;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
            {
                continue;
            }
            yield return dir;
        }
    }
}

/// <summary>The command-line sweep programs the app can run.</summary>
public enum SweepTool { HackrfSweep, RtlPower, SoapyPower }

/// <summary>
/// Runs hackrf_sweep, rtl_power or soapy_power and reads its CSV from standard output. The program is
/// found in the folder the user set, then on PATH, then in the usual install folders. It is stopped
/// (with any child processes) when the read is cancelled.
/// </summary>
public sealed class SweepToolSource : ISpectrumSource
{
    private readonly SweepTool _tool;
    private readonly string? _folder;

    public SweepToolSource(SweepTool tool, string? folder = null)
    {
        _tool = tool;
        _folder = folder;
    }

    public string Name => _tool switch
    {
        SweepTool.HackrfSweep => "HackRF (hackrf_sweep)",
        SweepTool.RtlPower => "RTL-SDR (rtl_power)",
        _ => "SoapySDR (soapy_power)",
    };

    public static string ExeName(SweepTool tool) => tool switch
    {
        SweepTool.HackrfSweep => "hackrf_sweep.exe",
        SweepTool.RtlPower => "rtl_power.exe",
        _ => "soapy_power.exe",
    };

    /// <summary>Where the program is, or null.</summary>
    public string? FindExe()
    {
        var exe = ExeName(_tool);
        foreach (var dir in SdrSoftware.Folders(_folder))
        {
            var path = Path.Combine(dir, exe);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    /// <summary>The program's arguments for a sweep.</summary>
    public static string Arguments(SweepTool tool, SweepSettings s)
    {
        var c = CultureInfo.InvariantCulture;
        switch (tool)
        {
            case SweepTool.HackrfSweep:
                // -f takes whole MHz; the bin width is limited to 2445 Hz - 5 MHz.
                var lo = (long)Math.Floor(s.StartHz / 1e6);
                var hi = (long)Math.Ceiling(s.StopHz / 1e6);
                if (hi <= lo) hi = lo + 1;
                var bin = Math.Clamp(s.BinHz, 2445, 5_000_000);
                return string.Create(c, $"-f {lo}:{hi} -w {bin:0} -l {Math.Clamp(s.LnaDb / 8 * 8, 0, 40)} -g {Math.Clamp(s.VgaDb / 2 * 2, 0, 62)} -a {(s.Amp ? 1 : 0)}");
            case SweepTool.RtlPower:
                // Output "-" is standard output; 1 s integration.
                return string.Create(c, $"-f {s.StartHz}:{s.StopHz}:{s.BinHz:0} -i 1 -g {Math.Clamp(s.LnaDb, 0, 50)}{(s.Ppm != 0 ? $" -p {s.Ppm}" : "")} -");
            default:
                // Continuous, rtl_power-style CSV on standard output, 1 s integration.
                return string.Create(c, $"-f {s.StartHz}:{s.StopHz} -B {s.BinHz:0} -t 1 -c -F rtl_power -g {Math.Clamp(s.LnaDb, 0, 70)}");
        }
    }

    public IAsyncEnumerable<SpectrumRow> ReadAsync(SweepSettings settings, CancellationToken ct)
    {
        var exe = FindExe() ?? throw new FileNotFoundException(
            $"{ExeName(_tool)} was not found. Install the {(_tool switch { SweepTool.HackrfSweep => "HackRF tools", SweepTool.RtlPower => "rtl-sdr tools", _ => "soapy_power (with SoapySDR)" })}, " +
            "or set the folder that holds it.");
        return RunAsync(exe, Arguments(_tool, settings), ct);
    }

    /// <summary>Runs any program and reads sweep rows from its output (also used by tests).</summary>
    public static async IAsyncEnumerable<SpectrumRow> RunAsync(string exe, string arguments, [EnumeratorCancellation] CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(psi) ?? throw new IOException($"{Path.GetFileName(exe)} didn't start.");
        var errors = new System.Text.StringBuilder();
        process.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } d) lock (errors) { if (errors.Length < 4000) errors.AppendLine(d); } };
        process.BeginErrorReadLine();
        using var stop = ct.Register(() => { try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ } });
        var rows = 0;
        var ended = false;
        try
        {
            while (true)
            {
                string? line;
                try { line = await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { yield break; }
                if (line is null)
                {
                    ended = true;
                    break;
                }
                if (SweepCsv.TryParse(line, out var row))
                {
                    rows++;
                    yield return row;
                }
            }
        }
        finally
        {
            await ToolProcess.StopAsync(process, ended ? TimeSpan.FromSeconds(2) : default).ConfigureAwait(false);
        }
        if (ct.IsCancellationRequested) yield break;
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        if (rows == 0 || process.ExitCode != 0)
        {
            string text;
            lock (errors) text = errors.ToString().Trim();
            var last = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            if (rows == 0)
                throw new IOException($"{Path.GetFileName(exe)} stopped without data (exit code {process.ExitCode}){(last is null ? "" : $": {last}")}. Is the SDR plugged in and its driver installed?");
            // It failed part-way (the SDR unplugged, a crash): say so, rather than letting it look like a normal end.
            throw new IOException($"{Path.GetFileName(exe)} stopped part-way (exit code {process.ExitCode}){(last is null ? "" : $": {last}")}. Is the SDR still plugged in?");
        }
    }
}

/// <summary>Replays a saved hackrf_sweep / rtl_power / soapy_power CSV file, optionally at its recorded pace.</summary>
public sealed class CsvFileSource(string path, bool realTime = true) : ISpectrumSource
{
    public string Name => $"File {Path.GetFileName(path)}";

    public async IAsyncEnumerable<SpectrumRow> ReadAsync(SweepSettings settings, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(path);
        DateTime? previous = null;
        string? line;
        while ((line = await reader.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
        {
            if (!SweepCsv.TryParse(line, out var row)) continue;
            if (realTime && previous is { } p && row.Time > p)
            {
                var gap = row.Time - p;
                if (gap > TimeSpan.FromSeconds(2)) gap = TimeSpan.FromSeconds(2);   // don't sit through long pauses
                await Task.Delay(gap, ct).ConfigureAwait(false);
            }
            previous = row.Time;
            yield return row;
        }
    }
}
