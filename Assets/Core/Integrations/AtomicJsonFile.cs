using System;
using System.IO;
using System.Threading;
using Newtonsoft.Json;

// Serialize once, then atomically publish the same bytes. Never delete the destination to work around a lock.
public static class AtomicJsonFile
{
    public static void Write(string path, object value) => Write(path, value, File.Replace, Thread.Sleep);

    internal static void Write(string path, object value, Action<string, string, string> replace, Action<int> delay)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonConvert.SerializeObject(value, Formatting.Indented));
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path)) replace(temporary, path, null);
                    else File.Move(temporary, path);
                    return;
                }
                catch (IOException error) when (attempt < 5 && IsTransientReplacement(error))
                {
                    // Six attempts, at most 620ms of delay. Quota reservation/model work is not repeated.
                    delay(20 << attempt);
                }
            }
        }
        finally
        {
            // Each writer only cleans up its own temporary file. Preserve the prior destination on failure.
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsTransientReplacement(IOException error)
    {
        var code = error.HResult & 0xffff;
        return code == 32 || code == 33 || code == 1175; // sharing violation, lock violation, unable to remove replaced file
    }
}
