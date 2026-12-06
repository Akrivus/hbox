using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

public static class HboxCommandLineBuild
{
    // Unity -batchmode -quit -executeMethod HboxCommandLineBuild.BuildWindowsRelease
    //       -hboxBuildPath <directory>
    public static void BuildWindowsRelease()
    {
        var args = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(args, "-hboxBuildPath");
        if (index < 0 || index + 1 >= args.Length)
            throw new BuildFailedException("Supply -hboxBuildPath with the Windows release output directory.");
        var output = Path.GetFullPath(args[index + 1]);
        Directory.CreateDirectory(output);
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = EditorBuildSettings.scenes.Where(scene => scene.enabled).Select(scene => scene.path).ToArray(),
            locationPathName = Path.Combine(output, "HBOX.exe"),
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.None
        });
        if (report.summary.result != BuildResult.Succeeded)
            throw new BuildFailedException("HBOX Windows release build failed: " + report.summary.result);
        Debug.Log("HBOX Windows release built: " + output);
    }
}
