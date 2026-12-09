using System;
using System.IO;
using System.Text.RegularExpressions;

// Synchronous templates for data adapters and background jobs without a live scene context.
public static class VaultPromptTemplate
{
    public static string BasePath = "Vault";
    public static string Read(string show, string part, params object[] arguments)
    {
        if (!Regex.IsMatch(show ?? "", @"^[A-Za-z0-9_-]+$") || string.IsNullOrWhiteSpace(part) ||
            part.Contains("..") || Path.IsPathRooted(part)) throw new ArgumentException("Invalid vault prompt location.");
        var path = Path.Combine(BasePath, show, "Prompts", part + ".md");
        if (!File.Exists(path)) path = Path.Combine(BasePath, "WWW", "Prompts", part + ".md");
        if (!File.Exists(path)) throw new FileNotFoundException("Required vault prompt is missing: " + part, path);
        var template = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(template)) throw new InvalidDataException("Required vault prompt is blank: " + part);
        // Substitute once, so placeholder-looking source data is never expanded as template code.
        return Regex.Replace(template, @"\{(\d+)\}", match =>
            int.TryParse(match.Groups[1].Value, out var index) && index < arguments.Length
                ? arguments[index]?.ToString() ?? "" : match.Value).TrimEnd();
    }
}
