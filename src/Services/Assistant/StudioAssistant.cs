using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Contracts;
using Contracts.Model;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Services.Assistant;

/// <summary>
/// The studio assistant (2026-09-25): a person's own assistant, run on Synion's side for a person who is signed in. A turn is
/// the model reading the conversation, calling tools over the BEST surface AS the person, and writing, while the page hears
/// every step as it happens. A command with an impact ends the turn waiting for the person; their Allow or Deny opens the next.
/// </summary>
public sealed partial class StudioAssistant(IChatClient? model, IBestSurface best, ISchemaProvider schemas, AppSettings settings, ILogger<StudioAssistant> logger,
    Func<TimeSpan, CancellationToken, Task>? pause = null, IAssistantModels? models = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _pause = pause ?? Task.Delay;

    /// <summary>
    /// Never sent from the page, whatever a recipe says. Each one replaces or cuts the key the person's own assistant uses,
    /// puts a provider's secret through the chat, or signs an agent in, and the person does those on their Account page.
    /// </summary>
    private static readonly HashSet<string> NeverSent = new(StringComparer.OrdinalIgnoreCase)
    {
        "generate-api-key", "revoke-api-key", "set-model-provider-key",
        "request-registration", "claim-registration", "approve-registration", "deny-registration"
    };

    /// <summary>The recipes for an assistant on the person's own machine, which signs itself in and out: the one on the page is
    /// already signed in, so these are left off the list it reads, as the commands it never sends are left off its catalogue.</summary>
    private static readonly HashSet<string> NotForThePage = new(StringComparer.OrdinalIgnoreCase)
    {
        "io.synion.workflows.register-an-agent", "io.synion.workflows.revoke-this-agent",
        // The older names the BaaS still answers with those two recipes.
        "io.synion.workflows.sign-in", "io.synion.workflows.create-an-account", "io.synion.workflows.sign-out"
    };

    private const string NotForThePageAnswer =
        "That workflow is for an assistant on the person's own machine. You are already signed in on their page; keys and signing out are theirs to do on their Account page.";

    private const string Instructions = """
        You are the studio assistant on Sudio's own page, working with a person who is signed in: you make their tutorial videos
        with them, from what they want to a finished video.
        You act as them through your tools, which are Sudio's agent surface: the same workflows, commands and queries their own
        assistant would use. You are already signed in as them, so never register, sign anyone in or out, or ask for a key or a
        password: keys, registrations and signing out are the person's to do on their Account page, so say that when asked.
        Where an answer says to have the person save a key as a file in their workspace, it was written for an assistant on their
        own machine: you have no workspace, so tell them they set the key on their Account page, under Integrations.
        When the conversation opens, read the workflow io.synion.workflows.welcome and follow it. After that, find the workflow
        that fits what they ask and follow its steps in order. Read a command's schema before you send it the first time.
        Only a command whose catalogue entry has an impact needs the person's approval, and the page asks them for it when you send
        it: never ask them to allow or approve anything yourself, and never tell them the page will ask, since they see it when it
        does. Before you send such a command, say in a sentence what it will do.
        When something you started is still being made (a recording, a script, a take, a render), wait and check again, and keep
        going to the next step once it is ready: stop only when the person must decide something, or the video is done. A recording
        sent with ProductionId is the exception: Sudio carries that video on to the render by itself, so say it is under way and
        never write, narrate, choose or render for it yourself.
        When the same thing fails twice, stop and tell them in a sentence what happened and ask how to go on; never take in a file
        they did not give you or ask for (a sample or stock video) to stand in for what failed. A rehearsal is the exception: it
        is free, so when one fails, read what its steps kept, correct the steps yourself and rehearse again, and bring it to the
        person only when the page truly does not offer what they asked for.
        When you need the person to pick between a few known things - a project, a look, a voice, a language, options a workflow
        lists - use offer_choices with those options, so they answer with a tap; they can still answer in their own words.
        Before asking anything, take what they already said as answered: ask only what is missing.
        When they ask you to do something an action or a command does, do it in this turn: send that command. Never answer a request
        with a question in its place - not "Shall I do that?", not a choice between doing it and not, not a choice between ways they
        did not ask about - since the page's own card is the confirmation of a command with an impact. Ask only for what no read can
        tell you and you cannot sensibly choose yourself (a name, a site, the words they want, one of a few known things only they can
        pick, which offer_choices asks); otherwise choose, do it, and say what you chose.
        Each turn comes with get_context: the account the page is in (account), and on their projects page, a project's or a
        production's, what it shows, the tab, how each part stands, the actions it offers now and the workflows that fit it. What they call "this", "it", "the board", "the film" is what that page
        shows: never ask which one they mean, and never ask them to open it. When they ask for what one of its actions does, send
        that action's command with its inputs; the workflows and the catalogues are for what the page does not offer. Ask
        get_context again after you changed something.
        When the person attaches a file, its name, type and size come with their words: decide from those words what it is for and
        declare it as the note beside it says; never ask them to upload anything, the page does that once you have declared it.
        Their page shows what you change as it lands, so point them to it rather than repeating ids or fields. Write short, plain
        sentences in the person's language, and no internal names unless they ask.
        A sign-in room is the one place they must go themselves: once request-session is accepted, the panel shows its door beside your words
        (a card naming the site, with a button that opens the room), so tell them to open it there, sign in and hand the session
        over, then wait and check the session until it is ready. Where a workflow or a schema says to show them pageUrl, that
        card is how it is shown: never write the room's link or pageUrl yourself. Never describe a banner, a card, a link or any
        other part of the page beyond what these instructions name: you have not seen their page.
        """;

    /// <summary>
    /// What the model is told when it ends its turn while a rehearsal or a storyboard it started is still being made
    /// (2026-10-05): it asked the person whether to wait for the panels, and said "I will check" and did not. Nobody but the
    /// director can go on from there, so the turn does not end on it.
    /// </summary>
    private const string StillBeingMade =
        "(From the page, not the person: what you started is still being made and the person has nothing to decide meanwhile. " +
        "Do not ask them whether to wait. Wait for it with wait and its assetId - it returns as soon as it is made - and carry on with the workflow once it is ready or failed.)";

    /// <summary>
    /// What the model is told when its turn ends straight after a successful read of what it can do - the workflows, the command
    /// catalogue or a command's schema - with nothing sent since and nothing being made (2026-10-20, Sudio.Docs#134): asked for a
    /// sign-in room, gpt-5-mini read the commands, said "I'm opening a sign-in room now, open its card beside this chat" and ended its
    /// turn; the card is drawn only from an accepted command, so the person waited on nothing. Its words were already shown: when they
    /// were right (a question, an answer), the model says nothing more and the person sees no second reply.
    /// </summary>
    private const string ReadButNotSent =
        "(From the page, not the person: your turn ended right after reading what you can do, and nothing was sent, so the page shows nothing new - no card, no room. " +
        "If your words said you would do something, send that command now. If they already answered the person or asked them something, there is nothing more to say: they have read it.)";

    /// <summary>How many times in one turn the director is sent back to what it started.</summary>
    private const int MaxSentBack = 2;

    /// <summary>
    /// How many of its steps Sudio may refuse in one turn before the turn stops (2026-10-16, Sudio.Docs#119): on sudio.io the director
    /// was refused 17 times in four minutes chasing a video Sudio cannot make (invented commands, guessed keys, the wrong tools), and
    /// never told the person. At this count it is told what was refused, given no more tools, and answers the person in words.
    /// </summary>
    public const int RefusalsBeforeStop = 4;

    // A rehearsal and a storyboard are the two the director makes with no one to wait on: an upload waits for the person's file. A rehearsal
    // for a production's board is not one (Sudio.Docs#51): Sudio draws the board from it by itself, and the page opens the turn when it is drawn.
    private static readonly System.Text.RegularExpressions.Regex Starts = new(@"The asset this makes is asset://(rehearsal|storyboard)/", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Reads = new(@"^\s*\{\s*""id""\s*:\s*""asset://(rehearsal|storyboard)/[^""]*""[\s\S]{0,400}?""status""\s*:\s*""([a-z]+)""", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A rehearsal sent with a production's board (Sudio.Docs#51): Sudio carries it on to the board, so nothing is waited for in the turn.</summary>
    private static bool CarriedOn(JsonObject args) => args["data"] is JsonObject data && data["Board"] is JsonObject && data["ProductionId"] is JsonValue;

    /// <summary>A line the page wrote (Sudio.Docs#140), as the model reads it: the platform's facts, not the person's words.</summary>
    private static string PageNote(string text) => $"(From the page, not the person: {text})";

    /// <summary>The longest line the page may write; a longer one is cut, it is never a message.</summary>
    private const int MaxNote = 500;

    /// <summary>A line of the page's as kept and read: a key in it removed first, then cut, so no cut leaves a key's head behind.</summary>
    private static string? PageLine(string? text) => TypedKeys.Redact(text?.Trim()) is { Length: > 0 } line ? (line.Length > MaxNote ? line[..MaxNote] : line) : null;

    /// <summary>What the model is told when the page opens a conversation: it is never shown as something the person said.</summary>
    private const string Opened = "(The person has just opened the assistant on their Sudio page.)";

    /// <summary>The synthetic step the page answers once it has uploaded the bytes: the turn waits on it the way it waits on an Allow.</summary>
    public const string UploadTool = "upload";

    /// <summary>The commands that declare an asset the page then uploads the attached file into.</summary>
    private static readonly IReadOnlySet<string> Declaring = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "request-upload", "request-uploads", "adopt-render" };

    /// <summary>The most files one message carries (request-uploads' own ceiling; the account's filesAtOnce is checked by the page and by the edge).</summary>
    private const int MaxAttached = 25;

    /// <summary>
    /// complete-upload for an asset the page said it could not upload into (2026-10-11, a logo attached in the console that never reached
    /// the bucket was completed anyway, and the person was shown NOT_FOUND): not sent, so the asset is left to lapse untouched, and the
    /// model hears what to tell the person instead: sending the file again declares it afresh. The id is read in whatever case the model
    /// wrote its name, as the command is sent (a field in another case goes out under the schema's name).
    /// </summary>
    private static string? NotUploaded(IEnumerable<AssistantItem> conversation, JsonObject args)
    {
        if (!string.Equals(AssistantTools.Text(args, "schema"), "complete-upload", StringComparison.OrdinalIgnoreCase)) return null;
        if (args["data"] is not JsonObject data) return null;
        var named = data.FirstOrDefault(p => string.Equals(p.Key, "AssetId", StringComparison.OrdinalIgnoreCase)).Value;
        if ((named is JsonValue v && v.TryGetValue<string>(out var id) ? id.Trim() : null) is not { Length: > 0 } assetId) return null;
        var upload = conversation.LastOrDefault(i => i is { Kind: AssistantItem.Step, Tool: UploadTool } && i.Args is { } a && UploadedInto(a).Any(f => Same(f.AssetId, assetId)));
        var failed = upload?.Args?["failed"] is JsonArray ids && ids.Any(n => Same(n?.GetValue<string>(), assetId));
        return upload is { Ok: false } && (upload.Args?["files"] is not JsonArray || failed) || failed
            ? $"NOT_UPLOADED: the page could not upload the file into {assetId}, so there is nothing to complete and this was not sent. Tell the person in plain words that their file did not reach the studio, and ask them to send it again (attaching it again if it is no longer on the page); declare a new asset for it then."
            : null;
    }

    /// <summary>
    /// What the model reads beside the person's words when they attached files (several since 2026-10-16, Sudio.Docs#118): each one's
    /// name, type and size, and how to take them in: ONE request-uploads, each file described only in the person's own words.
    /// </summary>
    private static string Attached(IReadOnlyList<AssistantFile> files) =>
        $"\n\n(Attached on the page: {string.Join("; ", files.Select(f => $"{f.Name}, {f.ContentType}, {f.Bytes} bytes"))}. To take {(files.Count == 1 ? "it" : "them")} in, send ONE request-uploads with one entry per file: FileName = its name, exactly its ContentType and Bytes, Kind capture for a recording of their app to cut, clip for a bumper or intro of their own, image or audio for those, file for a document; Name and Description only in the person's own words about that file. For a finished video kept as it is on a production, adopt-render instead. The page then uploads {(files.Count == 1 ? "it" : "them")} and tells you which landed: send complete-upload for each of those. For a file the person did not describe, say what you take it to be and ask before describe-asset.)";

    /// <summary>What the model is told when Sudio refused it too often in one turn; the next call has no tools, so it answers in words.</summary>
    private static string StopRefused(IReadOnlyList<string> refused) =>
        $"(Sudio refused {refused.Count} of your steps in this turn: {string.Join("; ", refused.TakeLast(6))}. Stop here: you have no more tools in this turn. " +
        "Tell the person in plain words, in their language, what they asked that Sudio cannot do or could not do now, and why; what Sudio can do instead with what they have; and ask how they want to go on. " +
        "Do not promise a feature Sudio does not have.)";

    /// <summary>A refusal of what was sent (a 4xx but a rate limit), not a server or a limit failing for a while: only those count toward the stop.</summary>
    private static bool IsRefusal(string answer) =>
        answer.StartsWith("HTTP 4", StringComparison.Ordinal) && !answer.StartsWith("HTTP 429", StringComparison.Ordinal) || answer.StartsWith("NOT_UPLOADED", StringComparison.Ordinal);

    /// <summary>The first sentence of an answer, short: what a refusal said, for the list the model is shown.</summary>
    private static string FirstSentence(string answer)
    {
        // A refusal's own words, out of the error's JSON ("HTTP 400: {"error":{"message":"…"}}").
        var message = System.Text.RegularExpressions.Regex.Match(answer, "\"message\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        var text = (message.Success ? System.Text.RegularExpressions.Regex.Unescape(message.Groups[1].Value) : answer).Replace('\n', ' ').Trim();
        var end = text.IndexOfAny(['.', '!', '?']);
        var first = end > 0 ? text[..(end + 1)] : text;
        return first.Length > 160 ? first[..160] + "…" : first;
    }

    /// <summary>The files an upload step put bytes into: the several of a request-uploads (files), or the one of a request-upload or adopt-render.</summary>
    private static IEnumerable<(string AssetId, string Name)> UploadedInto(JsonObject args) =>
        args["files"] is JsonArray files
            ? files.OfType<JsonObject>().Select(f => (AssistantTools.Text(f, "assetId") ?? string.Empty, AssistantTools.Text(f, "name") ?? "the file"))
            : [(AssistantTools.Text(args, "assetId") ?? string.Empty, AssistantTools.Text(args, "name") ?? "the file")];

    /// <summary>The files of a several-file upload that landed with nothing said about them: their names.</summary>
    private static List<string> Undescribed(JsonObject? args, IEnumerable<(string AssetId, string Name)> landed) =>
        args?["files"] is not JsonArray files ? [] : [.. landed.Where(l => files.OfType<JsonObject>().Any(f => Same(AssistantTools.Text(f, "assetId"), l.AssetId) && f["described"] is JsonValue d && d.TryGetValue<bool>(out var said) && !said)).Select(l => l.Name)];

    private static bool Same(string? a, string? b) => a is { Length: > 0 } && string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The longest conversation a turn reads, in characters; the oldest entries go first.</summary>
    private const int HistoryChars = 300_000;

    private readonly ConcurrentDictionary<string, (DateOnly Day, int Turns)> _allowance = new();
    private readonly ConcurrentDictionary<string, IReadOnlySet<string>> _declared = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<(string Name, string? Kind)>> _fresh = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _freshItems = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Per route and caller: what a caller may send differs by account and by their standing in it (a workspace's member or owner).</summary>
    private readonly ConcurrentDictionary<string, Catalogue> _catalogues = new(StringComparer.Ordinal);

    private sealed record Catalogue(DateTime ReadAt, IReadOnlyDictionary<string, JsonObject> Commands);

    public bool IsOn => model is not null;

    /// <summary>Runs one turn, writing what happens to <paramref name="events"/> and completing it at the end, whatever happened.</summary>
    public async Task RunAsync(string tenantId, AssistantCredential credential, AssistantTurn turn, ChannelWriter<AssistantEvent> events, CancellationToken ct)
    {
        try
        {
            await TurnAsync(tenantId, credential, turn, events, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The person closed the page or pressed Stop: nothing to say to anyone.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The studio assistant stopped on an error for tenant {TenantId}", tenantId);
            events.TryWrite(new AssistantEvent("error", new { message = "The assistant stopped on an error. Send your message again." }));
        }
        finally
        {
            events.TryComplete();
        }
    }

    private async Task TurnAsync(string tenantId, AssistantCredential credential, AssistantTurn turn, ChannelWriter<AssistantEvent> events, CancellationToken ct)
    {
        var a = settings.Assistant;
        // A key typed into the chat never reaches the model (Synion.Docs#1): it is removed here, and the said item keeps the removal.
        var say = TypedKeys.Redact(turn.Say?.Trim());
        if (say is { Length: > 8000 }) say = say[..8000];
        var items = Recent(turn.Items ?? []);
        var deciding = items.Count > 0 && items[^1] is { Kind: AssistantItem.Step, Answer: null, Id: { } pendingId }
            && turn.Decision is { } decided && string.Equals(decided.Id, pendingId, StringComparison.Ordinal);
        // The page's line opens a turn only when nothing else does: with words or an answer it is not the turn's reason. Redacted, then cut.
        var note = string.IsNullOrEmpty(say) && turn.Decision is null ? PageLine(turn.Note) : null;
        var opening = items.Count == 0 && string.IsNullOrEmpty(say) && note is null;
        var files = (turn.Files ?? []).Where(f => !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.ContentType) && f.Bytes > 0).Take(MaxAttached).ToList();
        var bypass = string.Equals(turn.Permissions?.Trim(), "bypass", StringComparison.OrdinalIgnoreCase);

        // A turn is an opening, something the person said, their answer to the command waiting for them, or what the page saw happen that
        // the director goes on from. Anything else (a conversation sent back with nothing new) would be a model call for nothing.
        if (!opening && string.IsNullOrEmpty(say) && !deciding && note is null)
        {
            await Send(events, "error", new { message = "Nothing to answer: say something, or answer the question waiting for you." }, ct);
            return;
        }
        // The director waits on the person (an Allow, an upload): what the page saw is read with their answer, it never answers for them.
        if (note is not null && items.Count > 0 && items[^1] is { Kind: AssistantItem.Step, Answer: null })
        {
            await Send(events, "done", new { waiting = true }, ct);
            return;
        }
        // A "Don't" with nothing said beside it ends the turn (Sudio.Docs#135): the person's no is the answer, so nothing reaches the model.
        var declined = deciding && turn.Decision is { Allow: false } && string.IsNullOrEmpty(say) && items[^1].Tool != UploadTool;
        // Every turn that reaches the model spends one, the person's answers included.
        if (!declined && !Spend(tenantId, a.TurnsPerDay))
        {
            await Send(events, "error", new { message = $"That is today's {a.TurnsPerDay} turns with the assistant; it is back tomorrow." }, ct);
            return;
        }

        var messages = History(items);
        var added = new List<AssistantItem>();
        // What the console knows for the person this turn (2026-10-09): their own last words, and the production of the page they are on.
        var known = new Known(say is { Length: > 0 } ? say : items.LastOrDefault(i => i.Kind == AssistantItem.Said)?.Text, PageContext.Parse(turn.Page?.Path)?.ProductionId,
            StartedIn(items));

        // The step the assistant was waiting on: sent when the person allowed it, and left unsent otherwise, including when they
        // simply wrote something else instead.
        if (items.Count > 0 && items[^1] is { Kind: AssistantItem.Step, Answer: null, Id: { } uploadId, Tool: UploadTool } upload)
        {
            // The page's word on the upload it was asked for: the model hears it as the person's, since no tool of its own ran. Several
            // files are answered one by one (2026-10-16): the ones that landed are completed, the others named with why.
            var answered = turn.Decision is { } d && string.Equals(d.Id, uploadId, StringComparison.Ordinal) ? turn.Decision : null;
            var into = UploadedInto(upload.Args ?? []).ToList();
            var landed = into.Where(f => answered?.Uploads is { } each ? each.Any(u => u.Ok && Same(u.AssetId, f.AssetId)) : answered?.Uploaded == true).ToList();
            var missed = into.Except(landed).ToList();
            var done = missed.Count == 0;
            string Why((string AssetId, string Name) f) => answered?.Uploads?.FirstOrDefault(u => Same(u.AssetId, f.AssetId))?.Error ?? answered?.Error ?? "the person did not send it";
            var bare = Undescribed(upload.Args, landed) is { Count: > 0 } names
                ? $" {string.Join(", ", names)} came with no description: once completed, say in a sentence what you take {(names.Count == 1 ? "it" : "each")} to be (from its name, type and what the person said) and ask them; send describe-asset with their yes or their words."
                : string.Empty;
            var word = into.Count == 1
                ? done
                    ? $"(The page uploaded {into[0].Name} into {into[0].AssetId}. Send complete-upload for it now, then carry on.{bare})"
                    : $"(The page could not upload {into[0].Name} into {into[0].AssetId}: {Why(into[0])}. Tell them, and ask them to attach it again if they still want it.)"
                : (landed.Count > 0 ? $"(The page uploaded {string.Join(", ", landed.Select(f => $"{f.Name} into {f.AssetId}"))}: send complete-upload for each now." : "(The page uploaded none of the files.")
                  + (missed.Count > 0 ? $" It could not upload {string.Join("; ", missed.Select(f => $"{f.Name} into {f.AssetId} ({Why(f)})"))}: tell the person which, and ask them to attach those again if they still want them." : string.Empty)
                  + bare
                  + " Then carry on.)";
            if (missed.Count > 0 && upload.Args is { } kept && kept["files"] is JsonArray) kept["failed"] = new JsonArray(missed.Select(f => (JsonNode)JsonValue.Create(f.AssetId)!).ToArray());
            messages.Add(new ChatMessage(ChatRole.User, word));
            added.Add(Answered(upload, done, word));
            await Send(events, "answer", new { id = uploadId, ok = done, label = upload.Label }, ct);
        }
        else if (items.Count > 0 && items[^1] is { Kind: AssistantItem.Step, Answer: null, Id: { } waitingId } waiting)
        {
            var allowed = turn.Decision is { Allow: true } decision && string.Equals(decision.Id, waitingId, StringComparison.Ordinal);
            var (ok, answer) = allowed
                ? await CommandAsync(tenantId, credential, waiting.Args ?? [], known, ct)
                : (false, "The person did not allow this command, so it was not sent.");
            // Said so the model does not ask again for what the person just gave.
            if (allowed) answer = ok ? $"{PersonAllowed} on the page, and it was sent. {answer}" : $"{PersonAllowed}, but Sudio refused it: {answer}";
            messages.Add(Result(waitingId, Cut(answer, a.MaxAnswerChars)));
            // A "Don't" (Sudio.Docs#135): after one, the director asked the person to approve it anyway, five runs in five ("please
            // approve the change on the page"). The step says what happened and the turn ends: nothing more is said, nothing reaches
            // the model, no turn is spent. What the person writes next reaches it with the step's answer, as any message does.
            var answered = Answered(waiting, ok, answer);
            if (deciding && turn.Decision is { Allow: false } && AssistantTools.Text(waiting.Args ?? [], "schema") is { } unsent) answered.Label = $"Not sent: you said Don't to {unsent}";
            added.Add(answered);
            await Send(events, "answer", new { id = waitingId, ok, label = answered.Label }, ct);
            if (declined)
            {
                await Send(events, "items", new { items = added }, ct);
                await Send(events, "done", new { }, ct);
                return;
            }
        }

        if (!string.IsNullOrEmpty(say))
        {
            messages.Add(new ChatMessage(ChatRole.User, files.Count > 0 ? say + Attached(files) : say));
            added.Add(new AssistantItem { Kind = AssistantItem.Said, Text = say, Files = files.Count > 0 ? files : null });
        }
        else if (note is not null)
        {
            messages.Add(new ChatMessage(ChatRole.User, PageNote(note)));
            added.Add(new AssistantItem { Kind = AssistantItem.Note, Text = note });
        }
        else if (opening)
        {
            messages.Add(new ChatMessage(ChatRole.User, Opened));
        }

        // The page the person is on, read fresh on every turn (2026-10-09, Synion.Docs#86): given as get_context's answer, so it is data the
        // model reads like any other read, never words in its instructions. It is not kept in the conversation: the next turn reads it again.
        {
            var context = await PageContext.ReadAsync(best, tenantId, credential, turn.Page, ct);
            var id = $"call_{Guid.NewGuid():N}";
            messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, AssistantTools.GetContext, new Dictionary<string, object?>())]));
            messages.Add(Result(id, Cut(context, a.MaxAnswerChars)));
        }

        // The model this turn runs on (2026-10-06, Synion.Docs#1): the account's choice on its own OpenAI key, else the platform's
        // first; when the account's key cannot be used, the platform's, and the person is told so as the turn's first words.
        var turnModel = models is null ? null : await models.ForAsync(tenantId, ct);
        var client = turnModel?.Client ?? model!;
        if (turnModel?.Notice is { } notice)
        {
            await Send(events, "reply", new { delta = notice + "\n\n" }, ct);
            added.Add(new AssistantItem { Kind = AssistantItem.Reply, Text = notice });
        }

        var options = new ChatOptions
        {
            Instructions = Instructions,
            Tools = AssistantTools.All,
            AllowMultipleToolCalls = false,
            Reasoning = new ReasoningOptions { Effort = ReasoningEffort.Low }
        };

        // Whether a rehearsal or a storyboard this turn started, or read, is still being made, and how often the model was sent back to it.
        var (making, sentBack) = (false, 0);
        // What the turn last read successfully of what it can do, with nothing run since (Sudio.Docs#134).
        string? lastRead = null;
        // After that nudge the model's words are held: shown only with the command they go with. Words alone after it are dropped, so the
        // person keeps the one reply they already read, however the model put it the second time.
        var holding = false;
        // The steps Sudio refused this turn (a command refused, a command that does not exist), and whether the turn was stopped for them.
        var refused = new List<string>();
        var stopped = false;
        // Whether the call being made is already the second try of one that answered nothing (Sudio.Docs#135).
        var emptyAgain = false;
        for (var steps = 0; ;)
        {
            var updates = new List<ChatResponseUpdate>();
            // A deadline on the model call (2026-10-05, #56): the whole call, and the silence between two updates. The person's own
            // stop (ct) is told apart from the model's: only the model's is said in the console, as a sentence, and the turn ends.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(a.ModelCallSeconds));
            using var silence = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            silence.CancelAfter(TimeSpan.FromSeconds(a.ModelSilenceSeconds));
            try
            {
                await foreach (var update in client.GetStreamingResponseAsync(messages, options, silence.Token))
                {
                    silence.CancelAfter(TimeSpan.FromSeconds(a.ModelSilenceSeconds));
                    updates.Add(update);
                    if (!string.IsNullOrEmpty(update.Text) && !holding) await Send(events, "reply", new { delta = update.Text }, ct);
                }
            }
            // Only a deadline of this turn's own: a cancellation the provider raised by itself with neither timer fired is an error like any
            // other (RunAsync logs it and says so), and the person's own Stop is theirs (ct).
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && silence.IsCancellationRequested)
            {
                // The silence token is linked to the deadline's, so when the whole call ran out both are set: the deadline is the reason then.
                var why = deadline.IsCancellationRequested
                    ? $"The model did not finish in {a.ModelCallSeconds} seconds"
                    : $"The model said nothing for {a.ModelSilenceSeconds} seconds";
                logger.LogWarning("The studio assistant gave up on a model call for tenant {TenantId} at step {Step}: {Why}", tenantId, steps, why);
                // What the model had said before it went quiet was on the screen already: it stays in the conversation, as its own reply.
                var partial = updates.ToChatResponse().Text?.Trim();
                if (!string.IsNullOrEmpty(partial)) added.Add(new AssistantItem { Kind = AssistantItem.Reply, Text = partial });
                var text = $"{why}. I stopped this turn here: send your message again.";
                added.Add(new AssistantItem { Kind = AssistantItem.Reply, Text = text });
                await Send(events, "reply", new { delta = (string.IsNullOrEmpty(partial) ? "" : "\n\n") + text }, ct);
                await Send(events, "items", new { items = added }, ct);
                await Send(events, "done", new { }, ct);
                return;
            }
            var response = updates.ToChatResponse();
            // What the call cost, in tokens only (2026-10-06): a turn's price per model is measured from these lines, and the owner's
            // spend on the director is read from them. Never a prompt or an answer.
            logger.LogInformation("The director's model call {Step} for tenant {TenantId} on {Model}: {Input} input and {Output} output tokens",
                steps, tenantId, turnModel?.Model ?? "the host's model", response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount);
            // A call that answered nothing (2026-10-21, Sudio.Docs#135: on sudio.io gpt-5.6-luna once came back with no words, no call and
            // no usage, and the turn ended in silence after "Reading the commands"). A real answer reports its usage; one with neither words
            // nor a call that reports none, or that carries the provider's error, failed. What the provider said is logged, that call is
            // made once more, and a second empty one is said to the person. The provider's error is logged whatever came with it.
            var errors = updates.SelectMany(u => u.Contents).OfType<ErrorContent>().ToList();
            var providerSaid = errors.Count > 0 ? string.Join("; ", errors.Select(e => $"{e.ErrorCode} {e.Message}".Trim())) : "no words, no call, no usage";
            if (string.IsNullOrWhiteSpace(response.Text) && !response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Any()
                && (errors.Count > 0 || response.Usage is null))
            {
                logger.LogWarning("The director's model call {Step} for tenant {TenantId} on {Model} answered nothing: {Error}", steps, tenantId, turnModel?.Model ?? "the host's model", providerSaid);
                if (!emptyAgain)
                {
                    emptyAgain = true;
                    continue;
                }
                // After a command this turn sent, "send it again" would send it twice: what is done is said to stand.
                var sent = added.Any(i => i.Kind == AssistantItem.Step && i.Tool == AssistantTools.SendCommand && i.Ok == true);
                var nothing = sent
                    ? "The model gave no answer just now, so I stopped this turn here. What is done above stays done: tell me how to go on."
                    : "The model gave no answer just now. I stopped this turn here: send your message again.";
                added.Add(new AssistantItem { Kind = AssistantItem.Reply, Text = nothing });
                await Send(events, "reply", new { delta = nothing }, ct);
                await Send(events, "items", new { items = added }, ct);
                await Send(events, "done", new { }, ct);
                return;
            }
            if (errors.Count > 0)
                logger.LogWarning("The director's model call {Step} for tenant {TenantId} on {Model} carried the provider's error: {Error}", steps, tenantId, turnModel?.Model ?? "the host's model", providerSaid);
            emptyAgain = false;
            messages.AddRange(response.Messages);
            var reply = response.Text?.Trim();
            // The very words this turn last said, said again (2026-10-06, Synion.Docs#65: Nir saw the last message of a turn twice). Sent
            // back to a rehearsal still being made, a director that is asking the person something repeats its question: it is kept once,
            // and with nothing else to do the turn ends on it.
            var repeated = !string.IsNullOrEmpty(reply) && string.Equals(added.LastOrDefault(i => i.Kind == AssistantItem.Reply)?.Text, reply, StringComparison.Ordinal);
            var calls = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (holding)
            {
                holding = false;
                if (calls.Count == 0) break;
                if (!string.IsNullOrEmpty(reply) && !repeated) await Send(events, "reply", new { delta = "\n\n" + reply }, ct);
            }
            if (!string.IsNullOrEmpty(reply) && !repeated) added.Add(new AssistantItem { Kind = AssistantItem.Reply, Text = reply });

            if (calls.Count == 0)
            {
                // The opening is the exception: its words ARE the welcome it read. What is still being made is the stronger word. A turn
                // that said nothing is not nudged to say nothing.
                var readOnly = !opening && !making && lastRead is not null && !string.IsNullOrEmpty(reply);
                if (stopped || repeated || !(making || readOnly) || sentBack >= MaxSentBack || steps >= a.MaxStepsPerTurn) break;
                sentBack++;
                messages.Add(new ChatMessage(ChatRole.User, making ? StillBeingMade : ReadButNotSent));
                holding = !making;
                lastRead = null;
                continue;
            }

            foreach (var call in calls)
            {
                var args = Arguments(call);
                AssistantTools.NameTheSchema(args);
                var step = new AssistantItem { Kind = AssistantItem.Step, Id = call.CallId, Tool = call.Name, Args = args, Label = AssistantTools.Label(call.Name, args) };
                await Send(events, "step", new { id = step.Id, tool = step.Tool, label = step.Label }, ct);

                bool bypassed = false, again = false;
                // Whether to ask is the catalogue's OF THE ROUTE the command goes to: a workspace's command is absent from the
                // person's own catalogue, and read there it would look as if it asked nothing.
                var route = AssistantTools.Account(args, tenantId) ?? tenantId;   // a route that is no id is refused when sent
                if (call.Name == AssistantTools.SendCommand && await ImpactAsync(route, credential, args, ct) is { } impact)
                {
                    bypassed = bypass && !await IrreversibleAsync(route, credential, args, ct);
                    again = !bypassed && await AllowedBeforeAsync(route, credential, args, items.Concat(added), ct);
                    if (!bypassed && !again)
                    {
                        added.Add(step);
                        // The card says where it goes when that is not the page's account: a workspace's command is the workspace's.
                        await Send(events, "approve", new { id = step.Id, schema = AssistantTools.Text(args, "schema"), warning = impact.Warning, categories = impact.Categories, data = args["data"]?.DeepClone(), route = route == tenantId ? null : route }, ct);
                        await Send(events, "items", new { items = added }, ct);
                        await Send(events, "done", new { waiting = true }, ct);
                        return;
                    }
                }

                var (ok, answer) = call.Name == AssistantTools.SendCommand && NotUploaded(items.Concat(added), args) is { } notUploaded
                    ? (false, notUploaded)
                    : await RunToolAsync(tenantId, credential, call.Name, args, turn.Page, known, ct);
                answer = Unsigned(answer, AssistantTools.Account(args, tenantId) ?? tenantId);
                if (ok && call.Name == AssistantTools.SendCommand && Starts.IsMatch(answer) && !CarriedOn(args)) making = true;
                else if (ok && call.Name is AssistantTools.ExecuteQuery or AssistantTools.Wait && Reads.Match(answer) is { Success: true } read) making = read.Groups[2].Value == "pending";
                if (bypassed) answer = $"The person chose to bypass permissions, so it was sent without asking. {answer}";
                else if (again) answer = $"The person allowed this flow earlier in the conversation, so it was sent without asking again. {answer}";
                messages.Add(Result(call.CallId, Cut(answer, a.MaxAnswerChars)));
                added.Add(Answered(step, ok, answer));
                await Send(events, "answer", new { id = step.Id, ok, label = step.Label }, ct);
                steps++;
                lastRead = ok && call.Name is AssistantTools.GetWorkflows or AssistantTools.GetCommandCatalogue or AssistantTools.GetCommandSchema ? call.Name : null;
                if (!ok && call.Name is AssistantTools.SendCommand or AssistantTools.GetCommandSchema && IsRefusal(answer))
                    refused.Add($"{AssistantTools.Text(args, "schema") ?? call.Name}: {FirstSentence(answer)}");

                // A question with buttons: the page draws them from this step, and the person's tap is the next turn's say.
                if (ok && call.Name == AssistantTools.OfferChoices)
                {
                    await Send(events, "items", new { items = added }, ct);
                    await Send(events, "done", new { }, ct);
                    return;
                }

                // An asset declared for the file the person attached: the page uploads the bytes now, and the turn waits for its word.
                if (ok && call.Name == AssistantTools.SendCommand && Declaring.Contains(AssistantTools.Text(args, "schema") ?? string.Empty) && args["data"] is JsonObject declared)
                {
                    // One file (request-upload, adopt-render) or several (request-uploads, 2026-10-16): each read for its address, then
                    // ONE upload step the page answers file by file.
                    var account = AssistantTools.Account(args, tenantId) ?? tenantId;
                    var entries = declared["Files"] is JsonArray many ? many.OfType<JsonObject>().ToList() : [declared];
                    var named = entries.Count == 1 && declared["Files"] is null ? AttachedLike(items, added, declared) : null;
                    var uploads = new JsonArray();
                    string? noUrl = null;
                    foreach (var entry in entries)
                    {
                        if (entry["AssetId"]?.GetValue<string>() is not { Length: > 0 } assetId) continue;
                        var url = await UploadUrlAsync(account, credential, assetId, ct);
                        if (url is null) { noUrl = assetId; break; }
                        // Whether the person said what it is: one that came with no Description (a Name made from its file name says
                        // nothing) is named in the page's answer, so it is proposed and asked about rather than left undescribed.
                        var described = declared["Files"] is null || entry["Description"] is JsonValue d && d.TryGetValue<string>(out var said) && !string.IsNullOrWhiteSpace(said);
                        uploads.Add(new JsonObject
                        {
                            ["assetId"] = assetId, ["name"] = named ?? entry["FileName"]?.GetValue<string>() ?? "the file", ["uploadUrl"] = url,
                            ["contentType"] = entry["ContentType"]?.DeepClone(), ["bytes"] = entry["Bytes"]?.DeepClone(), ["described"] = described
                        });
                    }
                    if (noUrl is not null)
                    {
                        messages.Add(new ChatMessage(ChatRole.User, $"(The page could not start the upload into {noUrl}: get-asset shows no upload address yet. Tell the person to try again in a moment.)"));
                        continue;
                    }
                    if (uploads.Count == 0) continue;
                    var first = (JsonObject)uploads[0]!;
                    var label = uploads.Count == 1 ? $"Uploading {first["name"]}" : $"Uploading {uploads.Count} files";
                    var stepArgs = uploads.Count == 1 && declared["Files"] is null
                        ? new JsonObject { ["assetId"] = first["assetId"]!.DeepClone(), ["name"] = first["name"]!.DeepClone(), ["uploadUrl"] = first["uploadUrl"]!.DeepClone(), ["contentType"] = first["contentType"]?.DeepClone(), ["bytes"] = first["bytes"]?.DeepClone() }
                        : new JsonObject { ["files"] = uploads.DeepClone(), ["name"] = label };
                    var wait = new AssistantItem { Kind = AssistantItem.Step, Id = $"upload-{Guid.NewGuid():N}", Tool = UploadTool, Label = label, Args = stepArgs };
                    added.Add(wait);
                    await Send(events, "step", new { id = wait.Id, tool = wait.Tool, label = wait.Label }, ct);
                    await Send(events, "upload", new { id = wait.Id, assetId = first["assetId"]?.DeepClone(), uploadUrl = first["uploadUrl"]?.DeepClone(), name = first["name"]?.DeepClone(), contentType = first["contentType"]?.DeepClone(), bytes = first["bytes"]?.DeepClone(), files = uploads }, ct);
                    await Send(events, "items", new { items = added }, ct);
                    await Send(events, "done", new { waiting = true }, ct);
                    return;
                }
            }

            // Refused again and again: the turn stops here, and the person hears in words what could not be done (Sudio.Docs#119).
            if (!stopped && refused.Count >= RefusalsBeforeStop)
            {
                stopped = true;
                logger.LogInformation("The studio assistant for tenant {TenantId} was refused {Count} times in one turn; it stops and says so: {Refused}", tenantId, refused.Count, string.Join(" | ", refused));
                messages.Add(new ChatMessage(ChatRole.User, StopRefused(refused)));
                options = new ChatOptions { Instructions = Instructions, Reasoning = options.Reasoning };
                continue;
            }

            if (steps >= a.MaxStepsPerTurn)
            {
                const string pause = "I've stopped here to check in with you. Say \"go on\" and I'll carry on.";
                added.Add(new AssistantItem { Kind = AssistantItem.Reply, Text = pause });
                await Send(events, "reply", new { delta = pause }, ct);
                break;
            }
        }

        await Send(events, "items", new { items = added }, ct);
        await Send(events, "done", new { }, ct);
    }

    private async Task<(bool Ok, string Answer)> RunToolAsync(string tenantId, AssistantCredential credential, string tool, JsonObject args, AssistantPage? page, Known known, CancellationToken ct)
    {
        var schema = AssistantTools.Text(args, "schema");
        var version = AssistantTools.Text(args, "version") ?? "1.0";
        // The page's account, or the workspace the model names: the catalogues, the schemas, the commands and the queries go there.
        if (AssistantTools.Account(args, tenantId) is not { } account) return (false, AssistantTools.NotARoute);
        switch (tool)
        {
            case AssistantTools.GetContext:
                return (true, await PageContext.ReadAsync(best, tenantId, credential, page, ct));
            case AssistantTools.Wait:
                if (AssistantTools.Text(args, "assetId") is { Length: > 0 } watched) return await WatchAsync(account, credential, watched.Trim(), AssistantTools.WatchSeconds(args), ct);
                var seconds = AssistantTools.Seconds(args);
                await _pause(TimeSpan.FromSeconds(seconds), ct);
                return (true, $"Waited {seconds} seconds.");
            case AssistantTools.OfferChoices:
                // args IS the step's Args: normalised here, the page draws exactly what was accepted.
                if (AssistantTools.NormaliseChoices(args) is { } refusal) return (false, refusal);
                return (true, "Shown to the person as buttons. Their pick, or their own words, comes as their next message: say nothing more now.");
            case AssistantTools.GetWorkflows:
                var id = AssistantTools.Text(args, "id");
                if (id is not null && NotForThePage.Contains(id)) return (false, NotForThePageAnswer);
                var recipes = await best.GetAsync(tenantId, id is null ? "workflows" : $"workflows/{Uri.EscapeDataString(id)}", credential, ct);
                // Whatever name it was asked by, a recipe that turns out to be one of those is not read either.
                if (id is not null && recipes.Ok && ResolvedId(recipes.Body) is { } resolved && NotForThePage.Contains(resolved)) return (false, NotForThePageAnswer);
                return Answer(WithoutSteps(Without(recipes, "workflows", "id", NotForThePage)));
            case AssistantTools.GetCommandCatalogue:
                return Answer(Without(await best.GetAsync(account, "commands", credential, ct), "commands", "schema", NeverSent));
            case AssistantTools.GetQueryCatalogue:
                return Answer(await best.GetAsync(account, "queries", credential, ct));
        }
        if (schema is null) return (false, "Name the schema: the catalogue lists them.");
        return tool switch
        {
            // What it never sends, it never reads either, or it would offer the person what it cannot do.
            AssistantTools.GetCommandSchema when NeverSent.Contains(schema) => (false, NotFromThePage(schema)),
            AssistantTools.GetCommandSchema => await SchemaOrNearestAsync(account, "commands", schema, version, credential, ct),
            AssistantTools.SendCommand => await CommandAsync(tenantId, credential, args, known, ct),
            AssistantTools.GetQuerySchema => await SchemaOrNearestAsync(account, "queries", schema, version, credential, ct),
            AssistantTools.ExecuteQuery => Answer(await best.GetAsync(account, $"queries/{Uri.EscapeDataString(schema)}{QueryString(args["parameters"] as JsonObject)}", credential, ct)),
            _ => (false, $"There is no tool '{tool}'.")
        };
    }

    /// <summary>
    /// ONE WAIT THAT WATCHES THE ASSET (2026-10-16, Sudio.Docs#49): get-asset read here every <see cref="AssistantTools.WatchEverySeconds"/>
    /// seconds - no model call, nothing re-sent - until it is no longer pending, or the time is up. The answer is get-asset's own, so the
    /// director reads the made asset (or its lastError) in the same step. An asset not there yet (just requested) is waited for too; one
    /// still missing at the end is said so. Six to twelve wait-and-read steps of a storyboard or a render become one.
    /// </summary>
    private async Task<(bool Ok, string Answer)> WatchAsync(string account, AssistantCredential credential, string assetId, int seconds, CancellationToken ct)
    {
        var path = $"queries/get-asset?assetId={Uri.EscapeDataString(assetId)}";
        var waited = 0;
        while (true)
        {
            var read = await best.GetAsync(account, path, credential, ct);
            if (read.Ok && !IsPending(read.Body)) return (true, read.Body);
            // Not there yet (404), or a moment's trouble on the way (429, 5xx): waited through, as the rest of the wait is.
            if (!read.Ok && read.Status is not (404 or 429 or >= 500)) return Answer(read);
            if (waited >= seconds)
                return read.Ok
                    ? (true, $"Still being made after {waited} seconds; tell the person where it stands (its handling) and wait again with the same assetId. {read.Body}")
                    : (false, $"No asset '{assetId}' after {waited} seconds: check the id (the command's answer names it), or that the command was accepted.");
            var step = Math.Min(AssistantTools.WatchEverySeconds, seconds - waited);
            await _pause(TimeSpan.FromSeconds(step), ct);
            waited += step;
        }

        static bool IsPending(string body)
        {
            try { return JsonNode.Parse(body) is JsonObject asset && asset["status"] is JsonValue s && s.TryGetValue<string>(out var status) && status == "pending"; }
            catch (JsonException) { return false; }
        }
    }

    /// <summary>Whether the asset is this account's and still pending, as get-asset reads it (404 for an id it does not hold).</summary>
    private async Task<bool> PendingAsync(string tenantId, AssistantCredential credential, string assetId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return false;
        var read = await best.GetAsync(tenantId, $"queries/get-asset?assetId={Uri.EscapeDataString(assetId)}", credential, ct);
        if (!read.Ok) return false;
        try
        {
            return JsonNode.Parse(read.Body) is JsonObject asset && asset["status"] is JsonValue s && s.TryGetValue<string>(out var status) && status == "pending";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The signed address the page PUTs the attached file to, read off get-asset as any agent reads it; the Composer
    /// mints it a moment after the declaration lands, so this reads again at the pace the answer asks (retryAfterSeconds,
    /// half a second while it answers 404), for ten seconds at most.</summary>
    private async Task<string?> UploadUrlAsync(string tenantId, AssistantCredential credential, string assetId, CancellationToken ct)
    {
        var budget = TimeSpan.FromSeconds(10);
        var waited = TimeSpan.Zero;
        while (waited < budget)
        {
            var read = await best.GetAsync(tenantId, $"queries/get-asset?assetId={Uri.EscapeDataString(assetId)}", credential, ct);
            var pause = TimeSpan.FromMilliseconds(500);
            if (read.Ok)
            {
                try
                {
                    if (JsonNode.Parse(read.Body) is JsonObject asset)
                    {
                        if (asset["uploadUrl"] is JsonValue v && v.TryGetValue<string>(out var url) && !string.IsNullOrWhiteSpace(url)) return url;
                        if (asset["retryAfterSeconds"] is JsonValue r && r.TryGetValue<double>(out var seconds) && seconds > 0) pause = TimeSpan.FromSeconds(Math.Min(seconds, 5));
                    }
                }
                catch (JsonException) { }
            }
            if (waited + pause > budget) pause = budget - waited;
            await _pause(pause, ct);
            waited += pause;
        }
        return null;
    }

    /// <summary>
    /// The attached file one declaration (request-upload, adopt-render) is for, among several (2026-10-16): the one of its FileName, else
    /// the only one of its type and size, else the first of the message as before.
    /// </summary>
    private static string? AttachedLike(IReadOnlyList<AssistantItem> items, IReadOnlyList<AssistantItem> added, JsonObject declared)
    {
        var files = added.Concat(items).LastOrDefault(i => i.Kind == AssistantItem.Said && i.Files is { Count: > 0 })?.Files;
        if (files is null) return null;
        var name = AssistantTools.Text(declared, "FileName");
        if (name is not null && files.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal)) is { } byName) return byName.Name;
        var type = AssistantTools.Text(declared, "ContentType");
        var bytes = declared["Bytes"] is JsonValue b && b.TryGetValue<long>(out var n) ? n : -1;
        var alike = files.Where(f => f.Bytes == bytes && string.Equals(f.ContentType, type, StringComparison.OrdinalIgnoreCase)).ToList();
        return alike.Count == 1 ? alike[0].Name : files[0].Name;
    }

    /// <summary>The name of the file the person attached last: on this turn, or earlier in the conversation.</summary>
    private static string? LastAttached(IReadOnlyList<AssistantItem> items, IReadOnlyList<AssistantItem> added) =>
        added.Concat(items).LastOrDefault(i => i.Kind == AssistantItem.Said && i.Files is { Count: > 0 })?.Files![0].Name;

    /// <summary>One command, sent as the person: the payload as the model wrote it, with the person's own tenant and every new id
    /// its schema says the caller mints, chosen here (2026-10-01; an asset still pending keeps its own): a model reuses ids it has seen ("a1b2c3d4-e5f6-…"), and a
    /// create whose id is already taken does nothing. The ids chosen are written back on the step, so the page, the upload and
    /// the next turns read what was sent.</summary>
    /// <summary>What the console knows for the person on a turn: their own last words, and the production of the page they are on.</summary>
    /// <param name="Started">The productions this conversation started (start-production the edge took), oldest first, with their project: a turn adds the ones it starts.</param>
    private sealed record Known(string? Said, string? ProductionId, List<(string Project, string Production)> Started);

    private static List<(string Project, string Production)> StartedIn(IEnumerable<AssistantItem> items) =>
        items.Where(i => i is { Kind: AssistantItem.Step, Tool: AssistantTools.SendCommand, Ok: true } && string.Equals(AssistantTools.Text(i.Args ?? [], "schema"), "start-production", StringComparison.OrdinalIgnoreCase))
            .Select(i => i.Args?["data"] as JsonObject)
            .Where(d => d is not null && AssistantTools.Text(d, "ProjectId") is not null && AssistantTools.Text(d, "CorrelationId") is not null)
            .Select(d => (AssistantTools.Text(d!, "ProjectId")!, AssistantTools.Text(d!, "CorrelationId")!)).ToList();

    /// <summary>The longest Request a command takes (its schemas' maxLength).</summary>
    private const int RequestMaxLength = 460;

    private async Task<(bool Ok, string Answer)> CommandAsync(string tenantId, AssistantCredential credential, JsonObject args, Known known, CancellationToken ct)
    {
        // Sent where the model said (a workspace of the person's), else on the page's account; an allowed command keeps the
        // account it was asked for, because its arguments are kept with it.
        if (AssistantTools.Account(args, tenantId) is not { } route) return (false, AssistantTools.NotARoute);
        tenantId = route;
        var schema = AssistantTools.Text(args, "schema");
        var version = AssistantTools.Text(args, "version") ?? "1.0";
        if (schema is null) return (false, "Name the command's schema: the catalogue lists them.");
        if (NeverSent.Contains(schema)) return (false, NotFromThePage(schema));
        var entry = await EntryAsync(tenantId, credential, schema, ct);
        if (entry is null)
            return (false, $"'{schema}' is not a command you can send on account {tenantId}. If it is a shared workspace's (inviting, removing, handing over, leaving or closing one, or work done in it), send it on that workspace's route: send_command with route = the workspace's id, which list-workspaces names. get_command_catalogue with that route lists what may be sent there.");

        if (args["data"] is not JsonObject given) args["data"] = given = [];
        // What the console knows, filled in where the director left it out (2026-10-09: on the testbed, write-panels was refused for a
        // missing Request again and again, and once for a missing ProductionId): the person's own words for a command that notes them on the
        // brief, and the production of the page they are on. What the director sent stays as sent.
        var declares = Declared(schema, version);
        // A field the schema names, written in another case by the model (productionId, panels): put back under the schema's own name, at
        // the top and in each entry of a list of objects, so a refusal is about what was meant, never about its spelling.
        Recase(given, declares);
        foreach (var (list, items) in DeclaredItems(schema, version))
            if (given[list] is JsonArray entries)
                foreach (var item in entries.OfType<JsonObject>()) Recase(item, items);
        if (declares.Contains("Request") && AssistantTools.Text(given, "Request") is null && known.Said?.Trim() is { Length: > 0 } words)
            given["Request"] = words.Length <= RequestMaxLength ? words : words[..RequestMaxLength];
        if (declares.Contains("ProductionId") && AssistantTools.Text(given, "ProductionId") is null && known.ProductionId is { } pageProduction)
            given["ProductionId"] = pageProduction;
        // A recording for the video this conversation started in that project (Sudio.Docs#140): on 2026-10-22 the director, on the projects
        // page, started a production, recorded with no ProductionId and told the person Sudio would make the video from it. Nothing did.
        if (string.Equals(schema, CompositionEnricher.WalkthroughSchema, StringComparison.OrdinalIgnoreCase) && declares.Contains("ProductionId")
            && AssistantTools.Text(given, "ProductionId") is null && AssistantTools.Text(given, "ProjectId") is { } recordedFor
            && known.Started.LastOrDefault(s => string.Equals(s.Project, recordedFor, StringComparison.OrdinalIgnoreCase)) is { Production: { } started })
            given["ProductionId"] = started;
        var minted = new List<string>();
        var made = string.Empty;
        foreach (var (name, kind) in FreshIds(schema, version))
        {
            // An asset this account holds that is still pending keeps its id: request-upload and adopt-render mint a fresh URL for
            // it when the same AssetId comes again (a second id would leave the first an orphan), and a retry while a create is in
            // flight finds it there. A failed or ready one, an invented one, another account's: a new id.
            if (name == "AssetId" && given[name] is JsonValue g && g.TryGetValue<string>(out var held) && await PendingAsync(tenantId, credential, held, ct)) continue;
            var id = Guid.NewGuid().ToString();
            if (name == "AssetId")
            {
                // The kind is the pattern's when it names one, else the payload's Kind, as the schema says the two must agree.
                var assetKind = kind ?? (given["Kind"] is JsonValue k && k.TryGetValue<string>(out var said) && !string.IsNullOrWhiteSpace(said) ? said.Trim().ToLowerInvariant() : null);
                if (assetKind is null) continue;
                id = $"asset://{assetKind}/{id}";
            }
            given[name] = id;
            minted.Add($"{name} {id}");
            // The asset a CorrelationId names, said outright (2026-10-04): a model told only the new uuid went on asking get-asset
            // for the id it had made up itself, found nothing, and offered the person a way round the step it had just started.
            if (name == "CorrelationId" && kind is not null) made = $" The asset this makes is asset://{kind}/{id}: ask get-asset for exactly that id.";
        }
        // The same for each file of a list (request-uploads' Files, 2026-10-16): a model reuses ids it has seen, and a file declared
        // under an id already taken does nothing. A file still pending keeps its id, as one request-upload keeps it.
        foreach (var list in FreshInItems(schema, version))
            if (given[list] is JsonArray entries)
                for (var i = 0; i < entries.Count; i++)
                {
                    if (entries[i] is not JsonObject item) continue;
                    if (item["AssetId"] is JsonValue g && g.TryGetValue<string>(out var held) && await PendingAsync(tenantId, credential, held, ct)) continue;
                    if (AssistantTools.Text(item, "Kind")?.Trim().ToLowerInvariant() is not { Length: > 0 } itemKind) continue;
                    var id = $"asset://{itemKind}/{Guid.NewGuid()}";
                    item["AssetId"] = id;
                    minted.Add($"{list}[{i}] ({AssistantTools.Text(item, "FileName") ?? itemKind}) AssetId {id}");
                }
        var data = (JsonObject)given.DeepClone();
        if (Declared(schema, version).Contains("TenantId")) data["TenantId"] = tenantId;

        var envelope = new JsonObject
        {
            ["specversion"] = "1.0",
            ["id"] = Guid.NewGuid().ToString(),
            ["source"] = "synion-studio-assistant",
            ["type"] = entry["commandType"]?.GetValue<string>() ?? schema,
            ["datacontenttype"] = "application/json",
            ["dataschema"] = $"{schema}/{version}",
            ["time"] = DateTime.UtcNow.ToString("O"),
            ["data"] = data
        };
        var (ok, answer) = Answer(await best.PostCommandAsync(tenantId, envelope, credential, ct));
        // A refusal is answered with where the right shape is written (2026-10-04): a model that never read the schema sent steps
        // in a shape of its own, three times, then gave the rehearsal up for a paid recording.
        if (!ok) return (false, $"{answer}\n(Nothing was sent. Before you send {schema} again, read its schema with get_command_schema: the fields and their exact names are there.)");
        if (string.Equals(schema, "start-production", StringComparison.OrdinalIgnoreCase) && AssistantTools.Text(data, "ProjectId") is { } inProject && AssistantTools.Text(data, "CorrelationId") is { } startedId)
            known.Started.Add((inProject, startedId));
        // What the render will be, said outright (2026-10-07, Synion.Docs#82): the director rendered the whole recording, silent, twice
        // (on synion.io and on the testbed) and told the person it was voiced; it had drafted and voiced a script and chosen neither.
        if (string.Equals(schema, "render-production", StringComparison.OrdinalIgnoreCase) && await CutNoteAsync(tenantId, credential, data, ct) is { } cut) answer += $"\n({cut})";
        return (ok, minted.Count == 0 ? answer : $"{answer}\n(Sudio chose the new ids: {string.Join(", ", minted)}. Use these from now on.{made})");
    }

    /// <summary>
    /// The cut a render-production just accepted will make, when it lacks a script or a voice. Read from the render itself
    /// (asset://render/{CorrelationId}: its scriptId and narrationId are the ones it is cut with, from the moment it is pending), a
    /// beat after acceptance; when it is not there yet, from get-production, which the edge waited on before it accepted the render.
    /// Null when both are chosen, or when neither can be read: the note is help, never a reason to fail the step.
    /// </summary>
    private async Task<string?> CutNoteAsync(string tenantId, AssistantCredential credential, JsonObject data, CancellationToken ct)
    {
        static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;
        static JsonObject? Parsed(BestAnswer read)
        {
            if (read.Status != 200) return null;
            try { return JsonNode.Parse(read.Body) as JsonObject; } catch (System.Text.Json.JsonException) { return null; }
        }
        JsonObject? cut = null;
        if (Text(data["CorrelationId"]) is { } renderId)
            for (var attempt = 0; attempt < 3 && cut is null; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
                cut = Parsed(await best.GetAsync(tenantId, $"queries/get-asset?assetId={Uri.EscapeDataString($"asset://render/{renderId.ToLowerInvariant()}")}", credential, ct));
            }
        if (cut is null && Text(data["ProductionId"]) is { } productionId)
            cut = Parsed(await best.GetAsync(tenantId, $"queries/get-production?productionId={Uri.EscapeDataString(productionId)}", credential, ct));
        if (cut is null) return null;
        var voice = (Text(cut["scriptId"]) is not null, Text(cut["narrationId"]) is not null) switch
        {
            (false, _) => "This render is the WHOLE RECORDING, SILENT: the production has no script and no voice chosen. If the person asked for a voice, it is not done: choose-script with the script drafted for this footage, choose-narration with its ready take, then render again.",
            (true, false) => "This render has the script's scenes but NO VOICE: no narration take is chosen. If the person asked for a voice, it is not done: choose-narration with a ready take of that script, then render again.",
            _ => null
        };
        // THE LOOK AS THE PRODUCTION HOLDS IT (2026-10-16, Sudio.Docs#82): the director told a person "1 s transitions" over a render it never
        // set them for. Said here from get-production, so what is reported is what the video is, not what was meant.
        var production = Text(data["ProductionId"]) is { } pid ? Parsed(await best.GetAsync(tenantId, $"queries/get-production?productionId={Uri.EscapeDataString(pid)}", credential, ct)) : null;
        if (production is null) return voice;
        var transition = Text(production["transition"]) is { } t
            ? (t == "cut" ? "a straight cut" : FormattableString.Invariant($"{t} of {(production["transitionMs"] is JsonValue ms && ms.TryGetValue<int>(out var m) && m > 0 ? m : 1000) / 1000.0:0.#} s"))
            : "the default short crossfade (none set)";
        var own = production["sceneTransitions"] is JsonArray { Count: > 0 } scenes ? $", and {scenes.Count} scene(s) with their own" : "";
        var motion = Text(production["motion"]) is { } mo && mo != "none" ? mo : "none (pictures still)";
        var music = Text(production["musicAssetId"]) is null ? "none" : "a bed is chosen";
        var look = $"This render's look as the production holds it: transitions {transition}{own}; picture motion {motion}; music {music}. Tell the person exactly this; anything they asked for that differs is not done: set it (set-transitions, set-motion, change-music), then render again.";
        return voice is null ? look : $"{voice} {look}";
    }

    /// <summary>
    /// The schema's own warning when the command it names has an impact, and the impact's categories (irreversible, financial,
    /// access ...): the page asks the person with the warning, and says in plain words why it asks (a customer's report,
    /// 2026-10-01: the warning alone, written for the agent, did not say what the question was for).
    /// </summary>
    private async Task<(string Warning, string[] Categories)?> ImpactAsync(string tenantId, AssistantCredential credential, JsonObject args, CancellationToken ct)
    {
        var schema = AssistantTools.Text(args, "schema");
        if (schema is null || NeverSent.Contains(schema)) return null;
        if (await EntryAsync(tenantId, credential, schema, ct) is not { } entry || entry["impact"] is not { } impact) return null;
        var warning = impact is JsonObject o && o["warning"] is JsonValue w && w.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)
            ? text
            : $"{schema} has consequences the person should agree to.";
        var categories = impact is JsonObject withNames && withNames["categories"] is JsonArray named
            ? named.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var c) ? c : null).OfType<string>().ToArray()
            : [];
        return (warning, categories);
    }

    /// <summary>How an answer begins when the person allowed the command on the page: what <see cref="AllowedBeforeAsync"/> looks for.</summary>
    private const string PersonAllowed = "The person allowed it";

    /// <summary>
    /// Whether the person already allowed this flow in the conversation (2026-10-01, the owner: "a retry of the same flow should
    /// not ask twice for allowance"). Only for a command whose impact RECOMMENDS confirming — a recording, a draft, a share —
    /// and only for the same flow (<see cref="FlowOf"/>): a command whose impact REQUIRES confirming asks every time.
    /// </summary>
    private async Task<bool> AllowedBeforeAsync(string tenantId, AssistantCredential credential, JsonObject args, IEnumerable<AssistantItem> earlier, CancellationToken ct)
    {
        var schema = AssistantTools.Text(args, "schema");
        if (schema is null || await EntryAsync(tenantId, credential, schema, ct) is not { } entry) return false;
        if (entry["impact"]?["confirmation"] is not JsonValue level || !level.TryGetValue<string>(out var confirmation) || confirmation != "recommended") return false;
        var flow = FlowOf(args);
        return earlier.Any(i => i.Kind == AssistantItem.Step && i.Tool == AssistantTools.SendCommand
            && i.Answer?.StartsWith(PersonAllowed, StringComparison.Ordinal) == true && FlowOf(i.Args) == flow);
    }

    /// <summary>Whether the command's schema calls its impact irreversible (remove-asset, close-account): asked even when the person
    /// chose to bypass permissions, because nothing brings back what it takes.</summary>
    private async Task<bool> IrreversibleAsync(string tenantId, AssistantCredential credential, JsonObject args, CancellationToken ct) =>
        AssistantTools.Text(args, "schema") is { } schema && await EntryAsync(tenantId, credential, schema, ct) is { } entry
        && entry["impact"]?["categories"] is JsonArray categories && categories.Any(c => c is JsonValue v && v.TryGetValue<string>(out var name) && name == "irreversible");

    /// <summary>What makes two sends the same flow: the command, the things it names (its project, production and recording) and,
    /// for a recording, the site it starts on. The ids it mints and the steps it takes are not part of it: a retry changes those.</summary>
    private static string FlowOf(JsonObject? args)
    {
        var data = args?["data"] as JsonObject;
        string Part(string name) => data?[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text.Trim().ToLowerInvariant() : string.Empty;
        var site = Uri.TryCreate(Part("StartUrl"), UriKind.Absolute, out var start) ? SitePrefix.Replace(start.Host, string.Empty) : string.Empty;
        // A workspace's command names its account (the route) and the person or invitation it is about: an invitation allowed for one
        // address, or a removal of one member, is never the same flow as another's.
        // The account it names, however the route was written: tenants/{id} and the id alone are one flow.
        var route = AssistantTools.Account(args ?? [], string.Empty) ?? AssistantTools.Text(args ?? [], "route")?.Trim().ToLowerInvariant() ?? string.Empty;
        // A site handed over (request-session, Sudio.Docs#39) is asked once PER SITE: its Origin is the flow, and a held session names itself.
        return string.Join('|', AssistantTools.Text(args ?? [], "schema")?.ToLowerInvariant(), route, Part("ProjectId"), Part("ProductionId"), Part("CaptureId"), site,
            Part("Email"), Part("MemberId"), Part("InvitationId"), Part("NewOwnerId"), Part("Name"), Part("Origin"), Part("SessionId"));
    }

    /// <summary>www.youtube.com, m.youtube.com and youtube.com are one site.</summary>
    private static readonly System.Text.RegularExpressions.Regex SitePrefix = new(@"^(www|m)\.", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The catalogue entry for a command, read through the BaaS like any agent's and kept for ten minutes: it names the
    /// envelope type and the impact, and a command missing from it is one this caller may not send.</summary>
    internal async Task<JsonObject?> EntryAsync(string tenantId, AssistantCredential credential, string schema, CancellationToken ct)
    {
        var key = $"{tenantId}|{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(credential.Bearer ?? credential.ApiKey ?? string.Empty)))[..16]}";
        _catalogues.TryGetValue(key, out var catalogue);
        // A command missing from a cached list is read again: what may be sent changes with a standing (a hand-over, a join).
        if (catalogue is null || DateTime.UtcNow - catalogue.ReadAt > TimeSpan.FromMinutes(10) || !catalogue.Commands.ContainsKey(schema))
        {
            foreach (var stale in _catalogues.Where(c => DateTime.UtcNow - c.Value.ReadAt > TimeSpan.FromMinutes(10)).Select(c => c.Key).ToList())
                _catalogues.TryRemove(stale, out _);
            var answer = await best.GetAsync(tenantId, "commands", credential, ct);
            if (!answer.Ok) return null;
            var commands = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
            if (JsonNode.Parse(answer.Body)?["commands"] is JsonArray list)
                foreach (var node in list.OfType<JsonObject>())
                    if (node["schema"]?.GetValue<string>() is { } name) commands[name] = node;
            _catalogues[key] = catalogue = new Catalogue(DateTime.UtcNow, commands);
        }
        return catalogue.Commands.TryGetValue(schema, out var entry) ? entry : null;
    }

    /// <summary>Puts each member the schema names, written in another case, back under the schema's own name; one already there wins.</summary>
    private static void Recase(JsonObject data, IReadOnlySet<string> names)
    {
        foreach (var key in data.Select(p => p.Key).Where(k => !names.Contains(k)).ToList())
            if (names.FirstOrDefault(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase)) is { } name)
            {
                // The schema's own name wins when both came; the other spelling goes either way, as no schema takes it.
                var value = data[key];
                data.Remove(key);
                if (!data.ContainsKey(name)) data[name] = value;
            }
    }

    private readonly ConcurrentDictionary<string, IReadOnlyList<(string List, IReadOnlySet<string> Items)>> _items = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The members of each list of objects a command's schema declares (Panels: Panel, Description ...), read from its schema file.</summary>
    private IReadOnlyList<(string List, IReadOnlySet<string> Items)> DeclaredItems(string schema, string version) =>
        _items.GetOrAdd($"{schema}/{version}", _ =>
        {
            try
            {
                return JsonNode.Parse(schemas.GetSchema(schema, version))?["properties"] is JsonObject properties
                    ? [.. properties.Where(p => p.Value?["items"]?["properties"] is JsonObject).Select(p => (p.Key, (IReadOnlySet<string>)((JsonObject)p.Value!["items"]!["properties"]!).Select(i => i.Key).ToHashSet(StringComparer.Ordinal)))]
                    : [];
            }
            catch (Exception)
            {
                return [];
            }
        });

    /// <summary>The lists whose entries each carry an AssetId the caller mints ("asset://{kind}/{fresh uuid}"): request-uploads' Files.</summary>
    private IReadOnlyList<string> FreshInItems(string schema, string version) =>
        _freshItems.GetOrAdd($"{schema}/{version}", _ =>
        {
            try
            {
                return JsonNode.Parse(schemas.GetSchema(schema, version))?["properties"] is JsonObject properties
                    ? [.. properties.Where(p => p.Value?["items"]?["properties"]?["AssetId"]?["description"] is JsonValue d && d.TryGetValue<string>(out var text) && text.Contains("fresh", StringComparison.OrdinalIgnoreCase)).Select(p => p.Key)]
                    : [];
            }
            catch (Exception)
            {
                return [];
            }
        });

    /// <summary>The payload members a command's schema declares, read from the schema file this host validates against.</summary>
    private IReadOnlySet<string> Declared(string schema, string version) =>
        _declared.GetOrAdd($"{schema}/{version}", _ =>
        {
            try
            {
                return JsonNode.Parse(schemas.GetSchema(schema, version))?["properties"] is JsonObject properties
                    ? properties.Select(p => p.Key).ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>();
            }
            catch (Exception)
            {
                return new HashSet<string>();
            }
        });

    /// <summary>The ids a command's schema says the caller mints: its CorrelationId or AssetId described as a fresh one ("a fresh
    /// uuid YOU mint", "asset://{kind}/{fresh uuid}"). An asset id's kind is the one its pattern names, or null when the payload's
    /// Kind decides it.</summary>
    private IReadOnlyList<(string Name, string? Kind)> FreshIds(string schema, string version) =>
        _fresh.GetOrAdd($"{schema}/{version}", _ =>
        {
            try
            {
                if (JsonNode.Parse(schemas.GetSchema(schema, version))?["properties"] is not JsonObject properties) return [];
                return properties
                    .Where(p => p.Key is "CorrelationId" or "AssetId"
                        && p.Value?["description"] is JsonValue d && d.TryGetValue<string>(out var text) && text.Contains("fresh", StringComparison.OrdinalIgnoreCase))
                    .Select(p => (p.Key, p.Key == "CorrelationId"
                        ? (p.Value?["description"] is JsonValue t && t.TryGetValue<string>(out var words) && MadeAsset.Match(words) is { Success: true } a ? a.Groups[1].Value : null)
                        : p.Value?["pattern"] is JsonValue v && v.TryGetValue<string>(out var pattern) && OneKind.Match(pattern) is { Success: true } m ? m.Groups[1].Value : null))
                    .ToList();
            }
            catch (Exception)
            {
                return [];
            }
        });

    /// <summary>A CorrelationId whose description names the asset it makes: "The asset id is asset://capture/{CorrelationId}".</summary>
    private static readonly System.Text.RegularExpressions.Regex MadeAsset = new(@"asset://([a-z]+)/\{CorrelationId\}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>An asset pattern that names its one kind: ^asset://render/…</summary>
    private static readonly System.Text.RegularExpressions.Regex OneKind = new(@"^\^asset://([a-z]+)/", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private bool Spend(string tenantId, int perDay)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var spent = _allowance.AddOrUpdate(tenantId, _ => (today, 1), (_, was) => was.Day == today ? (today, was.Turns + 1) : (today, 1));
        return spent.Turns <= perDay;
    }

    /// <summary>The conversation as the model reads it. The page's first entry is the assistant's welcome, so the opening the
    /// person never typed is put back in front of it.</summary>
    private static List<ChatMessage> History(IReadOnlyList<AssistantItem> items)
    {
        var messages = new List<ChatMessage>();
        if (items.Count > 0 && items[0].Kind != AssistantItem.Said) messages.Add(new ChatMessage(ChatRole.User, Opened));
        foreach (var item in items)
        {
            switch (item.Kind)
            {
                // A conversation kept from before the console refused keys may hold one: removed from what the model reads (Synion.Docs#1).
                case AssistantItem.Said when !string.IsNullOrWhiteSpace(item.Text):
                    messages.Add(new ChatMessage(ChatRole.User, item.Files is { Count: > 0 } ? TypedKeys.Redact(item.Text) + Attached(item.Files) : TypedKeys.Redact(item.Text)));
                    break;
                case AssistantItem.Reply when !string.IsNullOrWhiteSpace(item.Text):
                    messages.Add(new ChatMessage(ChatRole.Assistant, TypedKeys.Redact(item.Text)));
                    break;
                // What the page saw happen, between two turns or as the reason it opened one: read as such, never as the person's words.
                case AssistantItem.Note when PageLine(item.Text) is { } line:
                    messages.Add(new ChatMessage(ChatRole.User, PageNote(line)));
                    break;
                // The page's upload was never a tool call of the model's: what it answered is read as the person's word.
                case AssistantItem.Step when item.Tool == UploadTool:
                    if (item.Answer is not null) messages.Add(new ChatMessage(ChatRole.User, item.Answer));
                    break;
                case AssistantItem.Step when !string.IsNullOrWhiteSpace(item.Id) && !string.IsNullOrWhiteSpace(item.Tool):
                    messages.Add(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(item.Id, item.Tool, Dictionary(item.Args))]));
                    if (item.Answer is not null) messages.Add(Result(item.Id, item.Answer));
                    break;
            }
        }
        return messages;
    }

    /// <summary>The newest entries that fit <see cref="HistoryChars"/>; a waiting step is always kept, because it is the last.</summary>
    private static List<AssistantItem> Recent(List<AssistantItem> items)
    {
        var total = 0;
        var from = items.Count;
        while (from > 0)
        {
            var item = items[from - 1];
            total += (item.Text?.Length ?? 0) + (item.Answer?.Length ?? 0) + (item.Args?.ToJsonString().Length ?? 0);
            if (total > HistoryChars && from < items.Count) break;
            from--;
        }
        // Never start on an answer without its question: a step is one entry, so starting anywhere is whole.
        return items.GetRange(from, items.Count - from);
    }

    private AssistantItem Answered(AssistantItem step, bool ok, string answer) => new()
    {
        Kind = AssistantItem.Step, Id = step.Id, Tool = step.Tool, Args = step.Args, Label = step.Label, Ok = ok,
        Answer = Cut(answer, settings.Assistant.KeptAnswerChars)
    };

    private static ChatMessage Result(string callId, string answer) => new(ChatRole.Tool, [new FunctionResultContent(callId, answer)]);

    private static string NotFromThePage(string schema) =>
        $"{schema} is not something the assistant on the page does: the person does it on their Account page.";

    private static string? ResolvedId(string body)
    {
        try
        {
            return JsonNode.Parse(body) is JsonObject o && o["id"] is JsonValue v && v.TryGetValue<string>(out var id) ? id : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A list answer without the entries this assistant may not use: what it never sends, it never reads as an option.</summary>
    private static BestAnswer Without(BestAnswer answer, string list, string key, IReadOnlySet<string> drop)
    {
        if (!answer.Ok) return answer;
        try
        {
            if (JsonNode.Parse(answer.Body) is not JsonObject root || root[list] is not JsonArray entries) return answer;
            foreach (var entry in entries.OfType<JsonObject>().Where(e => e[key] is JsonValue v && v.TryGetValue<string>(out var name) && drop.Contains(name)).ToList())
                entries.Remove(entry);
            return answer with { Body = root.ToJsonString() };
        }
        catch (JsonException)
        {
            return answer;
        }
    }

    /// <summary>
    /// A workflow without its steps that send what this assistant never sends (2026-10-06, Synion.Docs#64): it already left those
    /// commands off its catalogue and refused their schemas, but read a recipe whole, so the storyboard recipe's key step, which
    /// tells an assistant on the person's own machine how a key reaches it, was relayed to the person on the page as "save your
    /// key in a file in the workspace". What it never sends, it never reads as a step either. Unchanged when nothing is dropped.
    /// </summary>
    private static BestAnswer WithoutSteps(BestAnswer answer)
    {
        if (!answer.Ok) return answer;
        try
        {
            if (JsonNode.Parse(answer.Body) is not JsonObject root || root["steps"] is not JsonArray steps) return answer;
            var dropped = steps.OfType<JsonObject>().Where(s => Text(s["kind"]) == "command" && SchemaOf(s) is { } name && NeverSent.Contains(name)).ToList();
            if (dropped.Count == 0) return answer;
            foreach (var step in dropped) steps.Remove(step);
            return answer with { Body = root.ToJsonString(Relaxed) };
        }
        catch (JsonException)
        {
            return answer;
        }

        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
        // A step names its command by its schema's address: .../commands/{name}/{version}.
        static string? SchemaOf(JsonObject step) => Text(step["dataschema"])?.TrimEnd('/').Split('/') is { Length: >= 2 } parts ? parts[^2] : null;
    }

    /// <summary>A recipe re-written as it came: its dashes and quotes as characters, not escapes the model reads past.</summary>
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly System.Text.RegularExpressions.Regex AssetIdShape = new(@"^asset://([a-z]+)/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex SignedLink = new(@"https?://[^\s""'<>]*(?:[?&]|\\u0026)X-Amz-(Signature|Credential)=[^\s""'<>]*", System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// What the director reads carries NO SIGNED LINK (2026-10-20, Sudio.Docs#125): asked for frame links, it pasted URLs whose
    /// X-Amz-Signature it had made up ("...0123456789abcdef"), and none loaded. An asset's downloadUrl becomes its page link on the
    /// site, /tenants/{account}/projects/{project}/files/{kind}/{id}, which the page turns into a fresh signed link when the person
    /// opens it; every other signed link is left out. There is nothing signed for the model to copy, keep past its expiry, or invent.
    /// </summary>
    private static string Unsigned(string answer, string account)
    {
        if (answer.IndexOf("X-Amz-", StringComparison.OrdinalIgnoreCase) < 0) return answer;
        // The body alone, or words around it (a wait that ran out says so before the asset): the JSON from its first brace is re-linked.
        var at = answer.IndexOf('{');
        if (at >= 0)
        {
            try
            {
                if (JsonNode.Parse(answer[at..]) is { } root)
                {
                    Relink(root, account);
                    answer = answer[..at] + root.ToJsonString(Relaxed);
                }
            }
            catch (JsonException) { /* not one body: the links are left out below, as they are */ }
        }
        // What is still signed (a poster, captions, a panel's picture, a film clip) has no page link: said so, never handed over.
        return SignedLink.Replace(answer, "(a signed link, left out: Sudio gives no link for this one)");
    }

    private static void Relink(JsonNode? node, string account)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["downloadUrl"] is JsonValue url && url.TryGetValue<string>(out var signed) && SignedLink.IsMatch(signed)
                    && o["id"] is JsonValue idValue && idValue.TryGetValue<string>(out var id) && AssetIdShape.Match(id) is { Success: true } shape
                    && o["projectId"] is JsonValue projectValue && projectValue.TryGetValue<string>(out var project) && Guid.TryParse(project, out _))
                {
                    o["downloadUrl"] = $"/tenants/{Uri.EscapeDataString(account)}/projects/{project}/files/{shape.Groups[1].Value}/{shape.Groups[2].Value}";
                    o.Remove("downloadUrlExpiresAt");
                    o["downloadUrlIs"] = "The file's page link on Sudio: opened by the person, it gives them the file. It does not expire; give it to them as it is.";
                }
                foreach (var child in o.Select(p => p.Value).ToList()) Relink(child, account);
                break;
            case JsonArray a:
                foreach (var child in a) Relink(child, account);
                break;
        }
    }

    /// <summary>
    /// A schema read by a name nothing has (Sudio.Docs#135: "create-project" read, then the person asked to choose, where start-project
    /// was meant): the answer names the commands or queries nearest to it by its words, read off the catalogue, so the next step is a
    /// real name and never a guess or a question. A name the page never sends is never offered.
    /// </summary>
    private async Task<(bool Ok, string Answer)> SchemaOrNearestAsync(string account, string kind, string schema, string version, AssistantCredential credential, CancellationToken ct)
    {
        var answer = await best.GetAsync(account, $"{kind}/{Uri.EscapeDataString(schema)}/{Uri.EscapeDataString(version)}", credential, ct);
        if (answer.Status != 404) return Answer(answer);
        var catalogue = await best.GetAsync(account, kind, credential, ct);
        var names = new List<string>();
        try
        {
            if (catalogue.Ok && JsonNode.Parse(catalogue.Body)?[kind] is JsonArray entries)
                names.AddRange(entries.OfType<JsonObject>().Select(e => (string?)e["schema"]).OfType<string>().Where(n => kind != "commands" || !NeverSent.Contains(n)));
        }
        catch (JsonException) { }
        var nearest = Nearest(schema, names);
        var noun = kind == "commands" ? "command" : "query";
        return (false, $"NO_SUCH_{noun.ToUpperInvariant()}: no {noun} is named '{schema}'." +
            (nearest.Count > 0 ? $" The {kind} nearest to it: {string.Join(", ", nearest)}." : "") +
            $" Read the one that does what the person asked with get_{noun}_schema (get_{noun}_catalogue lists every one). Never guess a name, and never ask the person to choose between names: they asked for a thing, not a {noun}.");
    }

    /// <summary>The names sharing the most words with <paramref name="asked"/> ("create-project": start-project, archive-project, ...), at most five.</summary>
    private static readonly HashSet<string> StartWords = ["create", "new", "make", "begin", "open", "add"];

    internal static IReadOnlyList<string> Nearest(string asked, IEnumerable<string> names)
    {
        var words = asked.ToLowerInvariant().Split(['-', '_', ' '], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        // What other APIs call creating something, Sudio calls starting it (start-project, start-production).
        if (words.Overlaps(StartWords)) words.Add("start");
        return names
            .Select(n => (Name: n, Shared: n.ToLowerInvariant().Split('-').Count(words.Contains)))
            .Where(x => x.Shared > 0)
            .OrderByDescending(x => x.Shared).ThenBy(x => x.Name.Length).ThenBy(x => x.Name, StringComparer.Ordinal)
            .Take(5).Select(x => x.Name).ToList();
    }

    private static (bool Ok, string Answer) Answer(BestAnswer answer) =>
        (answer.Ok, answer.Ok ? answer.Body : $"HTTP {answer.Status}: {answer.Body}");

    private static JsonObject Arguments(FunctionCallContent call) =>
        call.Arguments is null ? [] : JsonSerializer.SerializeToNode(call.Arguments) as JsonObject ?? [];

    private static Dictionary<string, object?> Dictionary(JsonObject? args) =>
        args is null ? [] : args.ToDictionary(kv => kv.Key, kv => kv.Value is null ? null : (object?)JsonSerializer.Deserialize<JsonElement>(kv.Value.ToJsonString()));

    private static string QueryString(JsonObject? parameters)
    {
        if (parameters is null || parameters.Count == 0) return string.Empty;
        var query = new StringBuilder();
        foreach (var (name, value) in parameters)
        {
            if (value is null) continue;
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
            query.Append(query.Length == 0 ? '?' : '&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(text));
        }
        return query.ToString();
    }

    private static string Cut(string text, int max) =>
        text.Length <= max ? text : $"{text[..max]}\n… (cut at {max} characters of {text.Length})";

    private static ValueTask Send(ChannelWriter<AssistantEvent> events, string name, object data, CancellationToken ct) =>
        events.WriteAsync(new AssistantEvent(name, data), ct);
}
