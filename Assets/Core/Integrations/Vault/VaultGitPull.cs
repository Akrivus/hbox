using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// No Unity calls: process startup, waiting, and output handling all run off the main thread.
public static class VaultGitPull
{
    public static async Task<string> RunAsync(string directory, CancellationToken cancellationToken)
    {
        // Prod is a mirror of main: never merge or reset after a failed fetch.
        // Explicitly update origin/main even if the clone has a custom fetch mapping.
        var fetch = await RunProcessAsync(StartInfo(directory,
            "fetch --no-tags origin +refs/heads/main:refs/remotes/origin/main"),
            TimeSpan.FromSeconds(120), cancellationToken);
        var reset = await RunProcessAsync(StartInfo(directory,
            "reset --hard refs/remotes/origin/main"), TimeSpan.FromSeconds(120), cancellationToken);
        return fetch + reset;
    }

    private static ProcessStartInfo StartInfo(string directory, string arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
        start.EnvironmentVariables["GCM_INTERACTIVE"] = "Never";
        return start;
    }

    internal static Task<string> RunProcessAsync(ProcessStartInfo start, TimeSpan timeout, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var output = new StringBuilder();
            var outputClosed = new TaskCompletionSource<bool>();
            var errorClosed = new TaskCompletionSource<bool>();
            Action<string, TaskCompletionSource<bool>> receive = (line, closed) =>
            {
                if (line == null) { closed.TrySetResult(true); return; }
                lock (output)
                {
                    const int maxOutputChars = 4096;
                    var remaining = maxOutputChars - output.Length;
                    if (remaining > 0) output.Append((line + "\n").Substring(0, Math.Min(remaining, line.Length + 1)));
                }
            };
            using (var process = new Process { StartInfo = start })
            {
                process.OutputDataReceived += (_, args) => receive(args.Data, outputClosed);
                process.ErrorDataReceived += (_, args) => receive(args.Data, errorClosed);
                if (!process.Start()) throw new InvalidOperationException("Could not start Git.");
                var elapsed = Stopwatch.StartNew();
                try
                {
                    // Drain both pipes concurrently; waiting first can deadlock on a full pipe.
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (elapsed.Elapsed >= timeout)
                            throw new TimeoutException($"Process exceeded {timeout.TotalSeconds:0.##} seconds.");
                        // Include pipe completion in the same deadline (children may inherit pipes).
                        if (process.WaitForExit(50) && outputClosed.Task.IsCompleted && errorClosed.Task.IsCompleted)
                            break;
                        cancellationToken.WaitHandle.WaitOne(10);
                    }
                    string text;
                    lock (output) text = output.ToString();
                    if (process.ExitCode != 0)
                        throw new InvalidOperationException($"Git exited with code {process.ExitCode}: {text.Trim()}");
                    return text;
                }
                finally
                {
                    // Never wait indefinitely during timeout or application shutdown.
                    if (!process.HasExited) process.Kill();
                }
            }
        }, cancellationToken);
    }
}
