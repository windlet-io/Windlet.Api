using Contracts;

namespace Services.Queries;

/// <summary>
/// How a storyboard can be styled (2026-10-04): what an agent answers when the person asks. A storyboard is drawn in the
/// studio's default unless the person names a style, so the agent never asks for one first; this is where it finds the
/// words when they ask. Static: the presets' names for people live in <see cref="Storyboards"/> (the one place the edge's
/// refusals and the recipes read them too), and what each one draws is Synion.Generator's.
/// </summary>
public static class StoryboardQueries
{
    public static void RegisterWith(QueryEndpoint endpoint)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "list-storyboard-styles",
            Version: "1.0",
            Description: "How a storyboard can be DRAWN: read it when the person asks, or when you show a board and say another style can be asked for. The realistic preset is for a NEW imagined story only: drawn in pencil, then made into photographs on its own. A board the person ALREADY HAS made into photographs (a film's keyframes) is derive-keyframes, never a style or a new design; a board of a website is its real pages already. A storyboard is drawn in the default unless the person names a style, so never ask for one before drawing. The answer carries the default, the studio's presets (the value design-storyboard's Style.Preset takes, with the name and description a person chooses it by), how a style is taken from the person's own sample images or from a sentence of their directions, and `say`: one sentence to tell the person as it is.",
            ParametersSchema: """
                {
                  "description": "The styles a storyboard can be drawn in.",
                  "parameters": { "type": "object", "properties": {} },
                  "response": {
                    "type": "object",
                    "properties": {
                      "default": { "type": "string", "description": "The preset a storyboard is drawn in when design-storyboard carries no Style." },
                      "presets": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "preset":      { "type": "string", "description": "The value to send as design-storyboard's Style.Preset." },
                            "name":        { "type": "string", "description": "What a person calls it: say this, not the preset value." },
                            "description": { "type": "string", "description": "What it looks like, in a few words." }
                          }
                        }
                      },
                      "samples":    { "type": "string", "description": "How a style is taken from the person's own sample images (Style.SampleAssetIds)." },
                      "directions": { "type": "string", "description": "How a style is described in the person's own words (Style.Directions)." },
                      "say":        { "type": "string", "description": "One sentence to tell the person when they ask how a storyboard can be styled." }
                    }
                  }
                }
                """,
            Execute: (_, _) => Task.FromResult(QueryResult.Ok(new
            {
                @default = Storyboards.DefaultPreset,
                presets = Storyboards.Presets.Select(p => new { preset = p.Id, name = p.Name, description = p.Description }).ToArray(),
                samples = Storyboards.SamplesWords,
                directions = Storyboards.DirectionsWords,
                say = Storyboards.Say
            }))));
    }
}
