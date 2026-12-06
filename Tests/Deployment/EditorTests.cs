using System;
using UnityEditor;
using UnityEditor.Build.Reporting;

static class EditorTests
{
    public static void Run()
    {
        var hook = new HboxReleaseDeployment();
        var report = new BuildReport();
        report.summary.outputPath = "C:/build/HBOX.exe";
        report.summary.platform = BuildTarget.StandaloneWindows64;
        report.summary.result = BuildResult.Succeeded;
        hook.OnPostprocessBuild(report);
        Check(EditorApplication.delayCall == null, "Opt-in is required");
        EditorPrefs.enabled = true;
        UnityEngine.Application.isBatchMode = true;
        hook.OnPostprocessBuild(report);
        Check(EditorApplication.delayCall == null, "Batch builds leave deployment to the calling command");
        UnityEngine.Application.isBatchMode = false;
        report.summary.options = BuildOptions.Development;
        hook.OnPostprocessBuild(report);
        Check(EditorApplication.delayCall == null, "Development builds do not deploy");
        report.summary.options = 0;
        report.summary.platform = BuildTarget.Other;
        hook.OnPostprocessBuild(report);
        Check(EditorApplication.delayCall == null, "Non-Windows builds do not deploy");
        report.summary.platform = BuildTarget.StandaloneWindows64;
        report.summary.result = BuildResult.Unknown;
        hook.OnPostprocessBuild(report);
        Check(EditorApplication.delayCall != null, "Release waits for the finished report");
        var pending = EditorApplication.delayCall;
        EditorApplication.delayCall = null;
        BuildPipeline.isBuildingPlayer = true;
        pending();
        Check(EditorApplication.delayCall != null, "Deployment defers while Unity is building");
        pending = EditorApplication.delayCall;
        EditorApplication.delayCall = null;
        BuildPipeline.isBuildingPlayer = false;
        report.summary.result = BuildResult.Failed;
        pending();
        Check(EditorApplication.delayCall == null, "Failed final report cancels deployment");
        Console.WriteLine("PASS: editor hook compiles; opt-in, batch/development/platform filters, final build status");
    }
    static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}

namespace UnityEditor
{
    public enum BuildTarget { StandaloneWindows64, Other }
    [Flags] public enum BuildOptions { None = 0, Development = 1 }
    public sealed class MenuItem : Attribute { public MenuItem(string name, bool validate = false) { } }
    public static class EditorPrefs { public static bool enabled; public static bool GetBool(string key) => enabled; public static void SetBool(string key, bool value) => enabled = value; }
    public static class Menu { public static void SetChecked(string path, bool value) { } }
    public static class EditorApplication { public static Action delayCall; public static Action update; }
    public static class BuildPipeline { public static bool isBuildingPlayer; }
}
namespace UnityEditor.Build
{
    public interface IPostprocessBuildWithReport { int callbackOrder { get; } void OnPostprocessBuild(BuildReport report); }
}
namespace UnityEditor.Build.Reporting
{
    public enum BuildResult { Unknown, Succeeded, Failed }
    public sealed class BuildReport { public BuildSummary summary = new(); }
    public sealed class BuildSummary { public BuildTarget platform; public BuildOptions options; public string outputPath; public BuildResult result; }
}
