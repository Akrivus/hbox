using System;
using System.Text.RegularExpressions;

public enum ChatMessageIntent { Reaction, Scene, Ignore }

// Conservative, local routing: only explicit production requests become full-scene pitches.
// No extra model call or latency is required to decide which pipeline owns a message.
public static class ChatIntentRouter
{
    public const string TopicCommand = "!topic";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    public static bool IsTopicCommand(string text) => Regex.IsMatch((text ?? "").Trim(),
        @"^(?:[!/](?:topic|scene|idea|episode|pitch)(?:\s|:|$)|topic\s*:)", Options);
    public static ChatMessageIntent Classify(string text)
    {
        var value = (text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(value)) return ChatMessageIntent.Ignore;
        if (Regex.IsMatch(value, @"^[!/]react(?:\s|:|$)", Options)) return ChatMessageIntent.Reaction;
        if (Regex.IsMatch(value, @"^(?:[!/](?:scene|idea|episode|pitch|topic)(?:\s|:|$)|(?:scene|idea|episode|topic)\s*:)", Options))
            return string.IsNullOrWhiteSpace(Content(value)) ? ChatMessageIntent.Ignore : ChatMessageIntent.Scene;
        if (Regex.IsMatch(value, @"^https?://\S+$", Options)) return ChatMessageIntent.Ignore;
        value = Regex.Replace(value, @"^(?:hey|hi|hello)[,!:]?\s+(?=(?:please|make|create|write|do|can|could|would)\b)", "", Options);
        if (Regex.IsMatch(value, @"^do\s+(?:you|we|they)\b", Options)) return ChatMessageIntent.Reaction;
        if (Regex.IsMatch(value, @"^(?:a\s+)?(?:scene|episode|skit|sketch)\s+(?:where|about|with)\b", Options)) return ChatMessageIntent.Scene;
        var request = @"(?:please\s+)?(?:make|create|generate|write|produce|do|show|play|give\s+us|give\s+me)";
        if (Regex.IsMatch(value, @"^(?:(?:hey\s+)?(?:can|could|would|will)\s+(?:you(?:\s+guys)?|we)\s+(?:please\s+)?)?" + request +
            @"\b.{0,100}\b(?:scene|episode|skit|sketch|story|scenario)\b", Options)) return ChatMessageIntent.Scene;
        if (Regex.IsMatch(value, @"^(?:please\s+)?(?:(?:can|could|would)\s+(?:you|we)\s+)?(?:have|let|make)\s+(?!(?:you|me|us|it)\b).{1,100}\b(?:argue|debate|fight|discuss|invade|visit|host|meet|negotiate|declare|compete)\b", Options))
            return ChatMessageIntent.Scene;
        if (Regex.IsMatch(value, @"^(?:i\s+(?:want|would\s+like)|i'd\s+(?:like|love)|can\s+we\s+(?:get|have))\b.{0,80}\b(?:scene|episode|skit|sketch|scenario)\b", Options))
            return ChatMessageIntent.Scene;
        if (Regex.IsMatch(value, @"^(?:i\s+(?:want|would\s+like)|i'd\s+(?:like|love)|can\s+we\s+see)\b.{0,100}\b(?:argue|debate|fight|discuss|invade|negotiate)\b", Options))
            return ChatMessageIntent.Scene;
        return ChatMessageIntent.Reaction;
    }
    public static string Content(string text) => Regex.Replace((text ?? "").Trim(), @"^(?:[!/](?:react|scene|idea|episode|pitch|topic)(?:\s+|:\s*|$)|(?:scene|idea|episode|topic)\s*:\s*)", "", Options).Trim();
    public static string Label(string text) => Classify(text).ToString().ToLowerInvariant();
}
