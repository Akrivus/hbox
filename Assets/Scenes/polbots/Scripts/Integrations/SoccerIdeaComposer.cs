using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

public sealed class SoccerIdeaComposer
{
    private readonly ChatGenerator generator;

    public SoccerIdeaComposer(ChatGenerator generator)
    {
        this.generator = generator;
    }

    public string BuildPregameIdea(Actor homeActor, Actor awayActor, string matchId)
    {
        return ReadTemplate(
            "Pregame",
            ("{0}", matchId),
            ("{1}", homeActor?.Name),
            ("{2}", awayActor?.Name));
    }

    public async Task<List<string>> BuildPostgameIdeas(Actor homeActor, Actor awayActor, string matchId, string score, string rawLog, string[] recentResidue)
    {
        var ideas = new List<string>();
        var residueBlock = string.Join("\n- ", recentResidue ?? new string[0]);

        var mainFallout = await BuildMainFalloutIdea(homeActor, awayActor, matchId, score, rawLog, residueBlock);
        ideas.Add(mainFallout);

        if ((recentResidue ?? new string[0]).Any(line => line.ToLower().Contains("ref") || line.ToLower().Contains("whistle") || line.ToLower().Contains("tackle")))
        {
            ideas.Add(ReadTemplate(
                "Integrity Hearing",
                ("{0}", matchId),
                ("{1}", homeActor?.Name),
                ("{2}", awayActor?.Name),
                ("{3}", score),
                ("{4}", residueBlock)));
        }

        if (!string.IsNullOrWhiteSpace(score))
        {
            ideas.Add(ReadTemplate(
                "Rivalry Fallout",
                ("{0}", matchId),
                ("{1}", homeActor?.Name),
                ("{2}", awayActor?.Name),
                ("{3}", score)));
        }

        return ideas;
    }

    private async Task<string> BuildMainFalloutIdea(Actor homeActor, Actor awayActor, string matchId, string score, string rawLog, string residueBlock)
    {
        try
        {
            var highlightPrompt = new PromptResolver(generator.ManagerContext, "Soccer Mode", "Highlight Prompt");
            await highlightPrompt.Resolve(rawLog.Trim());

            return ReadTemplate(
                "Postgame",
                ("{0}", matchId),
                ("{1}", homeActor?.Name),
                ("{2}", awayActor?.Name),
                ("{3}", score),
                ("{4}", highlightPrompt.Text),
                ("{5}", residueBlock));
        }
        catch
        {
            return ReadTemplate(
                "Postgame",
                ("{0}", matchId),
                ("{1}", homeActor?.Name),
                ("{2}", awayActor?.Name),
                ("{3}", score),
                ("{4}", $"Raw match log:\n{rawLog}"),
                ("{5}", residueBlock));
        }
    }

    private string ReadTemplate(string templateName, params (string token, string value)[] replacements)
    {
        return VaultPromptTemplate.Read(generator.ManagerContext.Key, "Soccer Mode/Idea Seeds/" + templateName,
            replacements.Select(replacement => (object)replacement.value).ToArray());
    }

}
