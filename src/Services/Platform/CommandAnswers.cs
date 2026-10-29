using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Windlet.Services.Platform;

/// <summary>
/// What a command answers ONCE, beyond its acknowledgement: a key minted by generate-api-key or register-node. Keyed by the
/// envelope's id, taken by the door into the 201 and gone: a secret is shown once and never re-read.
/// </summary>
public sealed class CommandAnswers
{
    private readonly ConcurrentDictionary<string, JsonObject> _answers = new(StringComparer.Ordinal);

    public void Put(string envelopeId, JsonObject answer) => _answers[envelopeId] = answer;

    private readonly ConcurrentDictionary<string, JsonObject> _plain = new(StringComparer.Ordinal);

    public void PutPlain(string envelopeId, JsonObject answer) => _plain[envelopeId] = answer;

    public JsonObject? TakePlain(string envelopeId) => _plain.TryRemove(envelopeId, out var answer) ? answer : null;

    public JsonObject? Take(string envelopeId) => _answers.TryRemove(envelopeId, out var answer) ? answer : null;
}
