using System.Collections.Generic;
using System.Threading.Tasks;
using OpenAI;
using OpenAI.Chat;

public static class DiscordRecapGenerator
{
    public static Task<string> GenerateAsync(string instructions, string reports) =>
        LLM.ChatAsync(null, new List<Message>
        {
            new Message(Role.System, instructions),
            new Message(Role.User, reports)
        }, LlmProfile.Utility);
}
