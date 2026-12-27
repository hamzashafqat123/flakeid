using System.Diagnostics;
using System.Runtime.InteropServices;

namespace FlakeId.Tests;

/// <summary>A FlakeId.Worker in a process of its own, with ways to freeze and kill it.</summary>
public sealed partial class WorkerProcess : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(3); // For slow machines. Normal runs take seconds.

    private readonly Process _process;
    private readonly List<string> _lines = [];
    private bool _frozen;

    public WorkerProcess(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "FlakeId.Worker.dll"));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        _process = new Process { StartInfo = start };
        _process.OutputDataReceived += Remember;
        _process.ErrorDataReceived += Remember;
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public string Output
    {
        get
        {
            lock (_lines)
            {
                return string.Join('\n', _lines);
            }
        }
    }

    /// <summary>Waits until the worker has printed a line that starts like this, more than <paramref name="skip"/> times.</summary>
    public async Task<string> WaitForLine(string start, int skip = 0)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            lock (_lines)
            {
                if (_lines.Where(l => l.StartsWith(start, StringComparison.Ordinal)).Skip(skip).FirstOrDefault() is { } line)
                {
                    return line;
                }
            }

            Assert.True(watch.Elapsed < Patience, $"No line '{start}' from the worker. It said:\n{Output}");
            Assert.True(!_process.HasExited || _process.WaitForExit(1000), "The worker's output did not end.");
            Assert.False(_process.HasExited && !Output.Contains(start), $"The worker ended without '{start}'. It said:\n{Output}");
            await Task.Delay(10);
        }
    }

    public async Task<int> WaitForExit()
    {
        using var limit = new CancellationTokenSource(Patience);
        await _process.WaitForExitAsync(limit.Token);
        return _process.ExitCode;
    }

    /// <summary>No chance to clean up: SIGKILL, or TerminateProcess on Windows.</summary>
    public void Kill()
    {
        _process.Kill();
        _process.WaitForExit();
    }

    public void Freeze() => SetFrozen(true);

    public void Thaw() => SetFrozen(false);

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            Kill();
        }

        _process.Dispose();
    }

    private void Remember(object sender, DataReceivedEventArgs line)
    {
        if (line.Data is not null)
        {
            lock (_lines)
            {
                _lines.Add(line.Data);
            }
        }
    }

    private void SetFrozen(bool frozen)
    {
        if (_frozen == frozen)
        {
            return;
        }

        _frozen = frozen;
        var result = OperatingSystem.IsWindows()
            ? frozen ? NtSuspendProcess(_process.Handle) : NtResumeProcess(_process.Handle)
            : kill(_process.Id, frozen ? 19 : 18); // SIGSTOP and SIGCONT on Linux
        Assert.Equal(0, result);
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtSuspendProcess(IntPtr process);

    [LibraryImport("ntdll.dll")]
    private static partial int NtResumeProcess(IntPtr process);

    [LibraryImport("libc")]
    private static partial int kill(int process, int signal);
}
