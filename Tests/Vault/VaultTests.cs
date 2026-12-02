using System;
using System.Diagnostics;
using System.IO;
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
        await CheckMirrorUpdate();
        return 0;
    }

    private static async Task CheckMirrorUpdate()
    {
        // Real Git fixture, isolated from both workspace repositories; retained under ignored Temp.
        var fixture = Path.GetFullPath(Path.Combine("Temp", "VaultTests", "repos", Guid.NewGuid().ToString("N")));
        var remote = Path.Combine(fixture, "origin");
        var clone = Path.Combine(fixture, "prod");
        Directory.CreateDirectory(remote);
        await Git(remote, "init -b main");
        await Identity(remote);
        File.WriteAllText(Path.Combine(remote, ".gitignore"), "**/Inputs/\n**/Outputs/\n**/Memories/\n");
        File.WriteAllText(Path.Combine(remote, "prompt.md"), "base\n");
        await Git(remote, "add .");
        await Git(remote, "commit -m initial");
        await Git(fixture, "clone \"" + remote + "\" \"" + clone + "\"");
        await Identity(clone);
        File.WriteAllText(Path.Combine(clone, "prompt.md"), "local edit\n");
        await Git(clone, "add prompt.md");
        await Git(clone, "commit -m local");
        File.WriteAllText(Path.Combine(remote, "prompt.md"), "upstream edit\n");
        await Git(remote, "add prompt.md");
        await Git(remote, "commit -m upstream");
        await Git(clone, "fetch origin");
        await Expect<InvalidOperationException>(Git(clone, "merge --no-edit origin/main"), _ => true);
        Check(File.Exists(Path.Combine(clone, ".git", "MERGE_HEAD")), "Fixture has an unresolved merge");

        var diagnostics = new[] { "Inputs", "Outputs", "Memories" };
        foreach (var folder in diagnostics)
        {
            var location = Path.Combine(clone, "polbots", folder);
            Directory.CreateDirectory(location);
            File.WriteAllText(Path.Combine(location, "diagnostic.txt"), "preserve " + folder);
        }
        await VaultGitPull.RunAsync(clone, CancellationToken.None);
        Check(!File.Exists(Path.Combine(clone, ".git", "MERGE_HEAD")) &&
            File.ReadAllText(Path.Combine(clone, "prompt.md")) == "upstream edit\n" &&
            (await Git(clone, "rev-parse HEAD")).Trim() == (await Git(remote, "rev-parse HEAD")).Trim(),
            "Fetch/reset recovers an unresolved merge and matches remote main");
        foreach (var folder in diagnostics)
            Check(File.ReadAllText(Path.Combine(clone, "polbots", folder, "diagnostic.txt")) == "preserve " + folder,
                "Ignored " + folder + " data survives hard reset");

        File.WriteAllText(Path.Combine(clone, "prompt.md"), "keep on fetch failure\n");
        await Git(clone, "remote set-url origin \"" + Path.Combine(fixture, "missing") + "\"");
        await Expect<InvalidOperationException>(VaultGitPull.RunAsync(clone, CancellationToken.None), _ => true);
        Check(File.ReadAllText(Path.Combine(clone, "prompt.md")) == "keep on fetch failure\n",
            "Failed fetch skips reset and preserves the working tree");
    }

    private static async Task Identity(string directory)
    {
        await Git(directory, "config user.name VaultTests");
        await Git(directory, "config user.email vault-tests@example.invalid");
        await Git(directory, "config commit.gpgsign false");
    }

    private static Task<string> Git(string directory, string arguments) => VaultGitPull.RunProcessAsync(
        new ProcessStartInfo
        {
            FileName = "git", Arguments = arguments, WorkingDirectory = directory,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        }, TimeSpan.FromSeconds(15), CancellationToken.None);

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
