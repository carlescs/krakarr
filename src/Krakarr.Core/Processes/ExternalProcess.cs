using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Krakarr.Core.Processes;

/// <summary>Exit code of an external tool and the last lines it printed.</summary>
public sealed record ProcessResult(int ExitCode, string Output)
{
    public bool Success => ExitCode == 0;

    /// <summary>The last non-empty line of output, for error messages.</summary>
    public string LastLine => Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"exit code {ExitCode}";
}

/// <summary>
/// Runs a command-line tool without a shell, keeping only the tail of its output and killing it on timeout.
/// <c>onLine</c> sees every line as it's printed (carriage returns end a line too, so progress bars arrive one update
/// at a time); it runs on the reader thread and must be quick. <c>onStarted</c> gets the running process (e.g. to pause
/// it with <see cref="Suspend"/>); it must not keep it past the call's end.
/// </summary>
public static partial class ExternalProcess
{
    private const int MaxOutputLines = 20;

    public static async Task<ProcessResult> RunAsync(
        string fileName, IEnumerable<string> arguments, TimeSpan timeout, CancellationToken ct,
        IReadOnlyDictionary<string, string>? environment = null, Action<string>? onLine = null, Action<Process>? onStarted = null)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        if (environment is not null)
            foreach (var (key, value) in environment) info.Environment[key] = value;

        // Tools like ffsubsync print progress bars all the time: keep a bounded tail only.
        var tail = new OutputTail();
        void Collect(object _, DataReceivedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            onLine?.Invoke(e.Data);
            tail.Add(e.Data);
        }

        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += Collect;
        process.ErrorDataReceived += Collect;
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Could not start {fileName}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"Could not start {Path.GetFileName(fileName)}: {ex.Message}", ex);
        }

        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        onStarted?.Invoke(process);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // A suspended process ignores SIGKILL until resumed on some systems; resume it so the kill lands.
            Resume(process);
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* The process has already exited. */ }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(fileName)} took longer than {timeout.TotalSeconds:0} s and was stopped");
        }

        return new ProcessResult(process.ExitCode, tail.ToString());
    }

    /// <summary>
    /// Runs a tool and returns its standard output, at most <paramref name="maxBytes"/> of it (the rest is read and
    /// dropped, so the tool never blocks on a full pipe), plus the tail of its standard error. Killed on timeout.
    /// </summary>
    public static async Task<(int ExitCode, string Output, string Error)> CaptureAsync(
        string fileName, IEnumerable<string> arguments, int maxBytes, TimeSpan timeout, CancellationToken ct)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        var errors = new OutputTail();
        using var process = new Process { StartInfo = info };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data)) errors.Add(e.Data);
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Could not start {fileName}");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"Could not start {Path.GetFileName(fileName)}: {ex.Message}", ex);
        }

        process.StandardInput.Close();
        process.BeginErrorReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var output = new System.Text.StringBuilder();
        var buffer = new char[8192];
        try
        {
            int read;
            while ((read = await process.StandardOutput.ReadAsync(buffer.AsMemory(), cts.Token)) > 0)
            {
                var room = maxBytes - output.Length;
                if (room > 0) output.Append(buffer, 0, Math.Min(room, read));
            }

            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* The process has already exited. */ }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(fileName)} took longer than {timeout.TotalSeconds:0} s and was stopped");
        }

        return (process.ExitCode, output.ToString(), errors.ToString());
    }

    /// <summary>
    /// The last <see cref="MaxOutputLines"/> lines a tool printed, each cut to 500 characters. Standard output and error
    /// arrive on separate threads, so every access takes the lock.
    /// </summary>
    private sealed class OutputTail
    {
        private readonly Lock _sync = new();
        private readonly Queue<string> _lines = new(MaxOutputLines);

        public void Add(string line)
        {
            lock (_sync)
            {
                if (_lines.Count == MaxOutputLines) _lines.Dequeue();
                _lines.Enqueue(line.Length > 500 ? line[..500] : line);
            }
        }

        public override string ToString()
        {
            lock (_sync) return string.Join('\n', _lines);
        }
    }

    /// <summary>The configured file when it exists, else the first of <paramref name="names"/> found on PATH; null when none.</summary>
    public static string? Locate(string? configured, params string[] names)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string[] suffixes = OperatingSystem.IsWindows() ? [".exe", ".cmd", ".bat", ""] : [""];
        var candidates = names.SelectMany(name => paths.SelectMany(dir => suffixes.Select(suffix => (dir, file: name + suffix))));
        return candidates.Select(c => Existing(c.dir, c.file)).FirstOrDefault(path => path is not null);
    }

    /// <summary><paramref name="file"/> in <paramref name="directory"/> when it exists; null when not, or not a valid path here.</summary>
    private static string? Existing(string directory, string file)
    {
        try
        {
            var candidate = Path.Combine(directory, file);
            return File.Exists(candidate) ? candidate : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // Linux numbers (x86, ARM and most others); macOS differs, where pausing is simply not offered.
    private const int SigStop = 19;
    private const int SigCont = 18;

    /// <summary>Whether <see cref="Suspend"/> and <see cref="Resume"/> can work here.</summary>
    public static bool CanSuspend => OperatingSystem.IsLinux();

    /// <summary>Pauses a running process (SIGSTOP). False when it isn't possible here or the process is gone.</summary>
    public static bool Suspend(Process process) => Signal(process, SigStop);

    /// <summary>Resumes a process paused with <see cref="Suspend"/> (SIGCONT).</summary>
    public static bool Resume(Process process) => Signal(process, SigCont);

    private static bool Signal(Process process, int signal)
    {
        if (!CanSuspend) return false;
        try
        {
            return !process.HasExited && kill(process.Id, signal) == 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int kill(int pid, int sig);
}
