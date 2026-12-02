using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

internal static class VaultTests
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 0)
        {
            if (args[0] == "flood")
            {
                for (var i = 0; i < 20000; i++)
                {
                    Console.Out.WriteLine(new string('o', 128));
                    Console.Error.WriteLine(new string('e', 128));
                }
                return 0;
            }
            if (args[0] == "fail") { Console.Error.WriteLine("fixture failure"); return 7; }
            Console.Out.WriteLine(Environment.ProcessId);
            await Task.Delay(TimeSpan.FromSeconds(30));
            return 0;
        }

        using (var oldProcess = Process.Start(Start("flood")))
        {
            try
            {
                Check(!oldProcess.WaitForExit(500), "Old wait-before-reading pattern blocks when a redirected pipe fills");
            }
            finally
            {
                if (!oldProcess.HasExited) oldProcess.Kill();
                oldProcess.WaitForExit(2000);
            }
        }

        var flood = await Run("flood", TimeSpan.FromSeconds(15), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Check(flood.Length > 0 && flood.Length <= 4096, "Both pipes drain without deadlock; retained output is bounded");

        await Expect<InvalidOperationException>(Run("fail", TimeSpan.FromSeconds(5), CancellationToken.None),
            error => error.Message.Contains("7") && error.Message.Contains("fixture failure"));
        Console.WriteLine("PASS: Nonzero exit includes stderr and exit code");

        var timer = Stopwatch.StartNew();
        var hanging = Run("hang", TimeSpan.FromMilliseconds(400), CancellationToken.None);
        Check(timer.ElapsedMilliseconds < 200, "Starting a stuck process returns without blocking the caller");
        await Expect<TimeoutException>(hanging, _ => true);
        Check(timer.Elapsed < TimeSpan.FromSeconds(5), "Hung process is bounded by the deadline");

        using (var cancellation = new CancellationTokenSource())
        {
            var pending = Run("hang", TimeSpan.FromSeconds(20), cancellation.Token);
            await Task.Delay(300);
            cancellation.Cancel();
            await Expect<OperationCanceledException>(pending, _ => true);
        }
        Console.WriteLine("PASS: Application shutdown cancels an active process");

        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            await Expect<OperationCanceledException>(Run("hang", TimeSpan.FromSeconds(5), cancellation.Token), _ => true);
        }
        Console.WriteLine("PASS: Cancellation before startup prevents the process from starting");
        return 0;
    }

    private static Task<string> Run(string mode, TimeSpan timeout, CancellationToken token) =>
        VaultGitPull.RunProcessAsync(Start(mode), timeout, token);

    private static ProcessStartInfo Start(string mode) => new ProcessStartInfo
        {
            FileName = Environment.ProcessPath,
            Arguments = mode,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

    private static async Task Expect<T>(Task task, Func<T, bool> predicate) where T : Exception
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (T error) when (predicate(error)) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS: " + message);
    }
}
