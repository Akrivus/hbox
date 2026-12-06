using System;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

// Opt in per checkout; ordinary development builds do not deploy production.
public sealed class HboxReleaseDeployment : IPostprocessBuildWithReport
{
    private const string MenuPath = "HBOX/Deployment/Deploy release builds after build";
    private static string PreferenceKey => "HBOX.DeployAfterBuild." + Application.dataPath;
    private static Process deployment;
    public int callbackOrder => int.MaxValue;

    [MenuItem(MenuPath)]
    private static void Toggle() => EditorPrefs.SetBool(PreferenceKey, !EditorPrefs.GetBool(PreferenceKey));

    [MenuItem(MenuPath, true)]
    private static bool ValidateToggle()
    {
        Menu.SetChecked(MenuPath, EditorPrefs.GetBool(PreferenceKey));
        return true;
    }

    public void OnPostprocessBuild(BuildReport report)
    {
        if (Application.isBatchMode || !EditorPrefs.GetBool(PreferenceKey) || report.summary.platform != BuildTarget.StandaloneWindows64 ||
            (report.summary.options & BuildOptions.Development) != 0) return;
        var output = Path.GetFullPath(report.summary.outputPath);
        if (!string.Equals(Path.GetFileName(output), "HBOX.exe", StringComparison.OrdinalIgnoreCase))
        {
            Debug.LogWarning("HBOX deployment skipped: the Windows release executable must be named HBOX.exe.");
            return;
        }
        // Unity invokes postprocessors before finalizing the build report. Delay
        // until the pipeline has returned and check the final success state.
        EditorApplication.delayCall += () => DeployWhenBuildFinished(report, Path.GetDirectoryName(output));
    }

    private static void DeployWhenBuildFinished(BuildReport report, string buildPath)
    {
        if (BuildPipeline.isBuildingPlayer)
        {
            EditorApplication.delayCall += () => DeployWhenBuildFinished(report, buildPath);
            return;
        }
        if (report == null || report.summary.result != BuildResult.Succeeded) return;
        if (deployment != null && !deployment.HasExited)
        {
            Debug.LogError("HBOX build succeeded, but a deployment is already running. Wait for its result before deploying this build.");
            return;
        }
        var root = Path.GetDirectoryName(Application.dataPath);
        var script = Path.Combine(root, "Tools", "Deployment", "Deploy-Hbox.ps1");
        var log = Path.Combine(root, "Logs", "hbox-deployment.log");
        Directory.CreateDirectory(Path.GetDirectoryName(log));
        var start = new ProcessStartInfo("powershell.exe")
        {
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\" -BuildPath \"" + buildPath + "\"",
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var process = new Process { StartInfo = start };
        // Avoid inheriting PowerShell 7 module paths if Unity was launched there.
        start.EnvironmentVariables.Remove("PSModulePath");
        var logLock = new object();
        File.WriteAllText(log, "Deployment started " + DateTime.Now.ToString("O") + Environment.NewLine);
        DataReceivedEventHandler append = (_, args) =>
        {
            if (args.Data == null) return;
            lock (logLock)
            {
                try { File.AppendAllText(log, args.Data + Environment.NewLine); }
                catch (IOException) { }
            }
        };
        process.OutputDataReceived += append;
        process.ErrorDataReceived += append;
        try
        {
            process.Start();
            deployment = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            Debug.Log("HBOX release built. Remote deployment started; log: " + log);
            EditorApplication.update += Poll;
        }
        catch (Exception e)
        {
            process.Dispose();
            deployment = null;
            Debug.LogError("HBOX build succeeded, but deployment could not start: " + e.Message);
        }

        void Poll()
        {
            if (!process.HasExited) return;
            EditorApplication.update -= Poll;
            process.WaitForExit(); // Flush asynchronous output after exit.
            var code = process.ExitCode;
            process.Dispose();
            deployment = null;
            if (code == 0) Debug.Log("HBOX deployed and healthy. Log: " + log);
            else Debug.LogError("HBOX build succeeded, but deployment failed (exit " + code + "). See " + log);
        }
    }
}
