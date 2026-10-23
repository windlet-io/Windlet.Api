using Contracts;
using Contracts.Model.Composing;

namespace Services.Queries;

/// <summary>
/// The studio's LOOKS: the design systems an intro card can be set in (2026-09-11).
///
/// The enum on design-card lets an agent pick one; this query tells it (and the person it works for) what each one
/// IS — what it looks like, what it suits, and a preview frame to show. Without it, choosing a look is guesswork
/// from a one-line description.
///
/// The catalogue is static on purpose: Synion.Designer owns the looks themselves (one folder per look, rendered by
/// HyperFrames inside that component), and components never read each other. Adding a look means the folder, the
/// Designer's Cards.Looks, this catalogue, the design-card enum and a preview frame — the same short list the
/// Designer's instructions already carry.
///
/// SINCE 2026-09-12 a platform can also have looks OF ITS OWN (design-look): those are documents, written from a
/// brief and proved by the engine, and they are listed here BESIDE the four when a projectId is given. The four stay
/// the short path — proven, instant, free — and a look of one's own is the door for a platform none of them fits.
/// </summary>
public static class LookQueries
{
    public sealed record Look(string Name, string Headline, string Description, string SuitedTo, string Motion, string Own);

    public sealed record Adjustment(string Name, string Accepts, string Does);

    /// <summary>
    /// The adjustments design-card's Options accepts (2026-09-11). Stated ONCE rather than per look, because the
    /// vocabulary is the same everywhere and only the DEFAULTS differ — and a look's default is its own `own` line,
    /// not a value the catalogue has to keep in step with the composition (nothing here can drift out of date).
    /// </summary>
    public static readonly Adjustment[] Adjustments =
    [
        new("logoPosition", "top-left | top-right | bottom-left | bottom-right",
            "Which corner the product's logo takes. Whatever already lives in that corner steps aside. Broadside, Cartesian and Spotlight mean the corner of the frame; Capsule, whose logo sits inside the panel with the words, means above or below them and against the panel's left or right edge."),
        new("logoScale", "0.5 to 2.0",
            "Multiplies the look's own logo size. For a wordmark that reads too small, or a tall mark that crowds the frame."),
        new("textAlign", "left | center",
            "How the words are set."),
        new("textScale", "0.7 to 1.4",
            "Multiplies the look's own title and subtitle size. It moves the ceiling: a long title still shrinks to fit its lines, so nothing runs off the frame."),
        new("durationSeconds", "3 to 10",
            "How long the card holds. The frame never changes (1280x720 at 25 fps); only the length does, and the render reads the clip's own length, so the cut follows.")
    ];

    /// <summary>The looks the studio ships, in the order a chooser should see them.</summary>
    public static readonly Look[] Catalogue =
    [
        new("broadside",
            "One bare plane, massive type.",
            "The brand colour fills the frame and the headline is set across it in the heaviest weight there is, with a rule and a small mono kicker above. Nothing else. The loudest of the four.",
            "Announcements and strong opinions; products with a confident colour.",
            "The words arrive one at a time under a rule that draws itself.",
            "Logo top-right, words set left, five seconds."),
        new("capsule",
            "A soft panel in a room of colour.",
            "The brand colour becomes the room, lit from behind, and a rounded panel in the look's neutral holds the words in the middle of it. The kicker is a small pill; the logo sits at the top of the panel.",
            "Onboarding, first-run tours and anything that should feel like an invitation.",
            "The panel rises and settles; the words fade up inside it.",
            "Logo centred above the words inside the panel, everything centred, five seconds."),
        new("cartesian",
            "A ruled ground, filed to the left.",
            "A dark ground ruled like graph paper, the brand colour spent on one block and the axis rather than the whole plane, every word against the left margin, a coordinate at the foot.",
            "Developer tools, dashboards, data — anything technical.",
            "The axis and the block draw in, then the words step in from the left.",
            "Logo bottom-right (clear of the accent block), words set left, five seconds."),
        new("spotlight",
            "A stage under one light.",
            "A dark stage washed by a single light in the brand colour, the title centred and wide between hairlines, the logo down in the corner.",
            "Launches and openings; anything that wants a beat before the footage starts.",
            "The light falls, a bar draws, and the title rises into it.",
            "Logo bottom-right, brand name bottom-left, words centred, five seconds.")
    ];

    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, IAssetUrlMinter? urls = null, string siteUrl = "https://sudio.io")
    {
        var previews = $"{siteUrl.TrimEnd('/')}/looks";
        var minter = urls ?? new NoAssetUrlMinter();
        endpoint.Register(new QueryRegistration(
            Schema: "list-looks",
            Version: "1.0",
            Description: "The design systems an intro card can be set in (design-card's Look): the studio's four — each proven, instant and free — and, when you give a projectId, the looks this platform had WRITTEN FOR ITSELF (design-look). Every one comes with what it is, what it suits, the decisions it makes for itself, and a preview frame you can show the person you work for; the answer also lists the adjustments design-card's Options accepts. Read this before designing a card: pick the look that matches the product the tutorial shows, not the one you saw last — and write a new one only when none of the four fits.",
            ParametersSchema: """
                {
                  "description": "The looks an intro card can be set in.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "projectId": { "type": ["string", "null"], "maxLength": 64, "description": "Optional: also list the looks this platform had written for itself (design-look), including any still being written. Omit for the studio's four alone." }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "looks": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "look":        { "type": "string", "description": "The value to send as design-card's Look: a name for the studio's looks, the look ID for one of this platform's own." },
                            "source":      { "type": "string", "enum": ["studio", "yours"], "description": "studio = shipped with Sudio, always ready. yours = written for this platform from a brief (design-look)." },
                            "name":        { "type": ["string", "null"], "description": "What the look is called. For one of yours, the Name you gave design-look." },
                            "headline":    { "type": "string", "description": "The look in one line." },
                            "description": { "type": ["string", "null"] },
                            "suitedTo":    { "type": ["string", "null"], "description": "The kind of product and video it fits." },
                            "motion":      { "type": ["string", "null"], "description": "How it moves in its five seconds." },
                            "own":         { "type": ["string", "null"], "description": "The decisions this look makes for itself — what design-card's Options would be overriding." },
                            "previewUrl":  { "type": ["string", "null"], "description": "A PNG frame of this look. Show it; do not describe it. For one of yours it is the frame the engine rendered when it proved the look — signed and short-lived, so re-read this query for a fresh one." },
                            "status":      { "type": ["string", "null"], "description": "Yours only: pending | ready | failed. Only a READY look can be used by design-card." },
                            "brief":       { "type": ["string", "null"], "description": "Yours only: the words it was written from." },
                            "lastError":   { "type": ["string", "null"], "description": "Yours only: why it was refused, when it was." },
                            "handling":    { "type": ["object", "null"], "description": "Yours only, while it is written: design-look's handling (get-look has its steps)." }
                          }
                        }
                      },
                      "adjustments": {
                        "type": "array",
                        "description": "What design-card's Options accepts. The same vocabulary for every look; each look's defaults are its own 'own' line. Omit an adjustment and the look keeps its decision — which is the right answer almost always.",
                        "items": {
                          "type": "object",
                          "properties": {
                            "option":  { "type": "string", "description": "The field name under design-card's Options (PascalCase on the wire: logoPosition is Options.LogoPosition)." },
                            "accepts": { "type": "string" },
                            "does":    { "type": "string" }
                          }
                        }
                      },
                      "note": { "type": "string" }
                    }
                  }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var projectId = QueryParameters.Get(p, "projectId")?.Trim().ToLowerInvariant();
                var studio = Catalogue.Select(l => new
                {
                    look = l.Name,
                    source = "studio",
                    name = (string?)l.Name,
                    headline = l.Headline,
                    description = (string?)l.Description,
                    suitedTo = (string?)l.SuitedTo,
                    motion = (string?)l.Motion,
                    own = (string?)l.Own,
                    previewUrl = (string?)$"{previews}/{l.Name}.png",
                    status = (string?)"ready",
                    brief = (string?)null,
                    lastError = (string?)null
                }).Cast<object>().ToArray();

                var mine = Array.Empty<object>();
                if (projectId is not null)
                {
                    var (ok, looks) = await reader.TryGetLooksAsync(tenantId, projectId, 50);
                    if (!ok) return QueryResult.Error("DATA_ERROR", "The look store could not be read; try again.");
                    var now = DateTime.UtcNow;
                    mine = looks.Select(l => (object)new
                    {
                        look = l.Id,
                        source = "yours",
                        name = l.Name,
                        headline = l.Look?.Headline ?? "A look of this platform's own.",
                        description = (string?)null,
                        suitedTo = (string?)null,
                        motion = (string?)null,
                        own = l.Look?.Own,
                        previewUrl = PreviewUrl(l, minter, now),
                        status = (string?)l.Status,
                        brief = l.Look?.Brief,
                        lastError = l.LastError,
                        handling = ProjectQueries.HandlingToWire(l.Handling, listed: true)
                    }).ToArray();
                }

                return QueryResult.Ok(new
                {
                    looks = studio.Concat(mine).ToArray(),
                    adjustments = Adjustments.Select(a => new { option = a.Name, accepts = a.Accepts, does = a.Does }).ToArray(),
                    note = "Every look paints itself in the project's brand colour (set-brand, or design-card's Accent) and puts the product's logo on a neutral plate, so the same words come out matching whichever you choose. A card is rendered once and never edited: to try another look, design-card again with BasedOn the card you have and only Look changed — and the same for an adjustment, BasedOn plus Options.LogoPosition moves the logo and changes nothing else. The studio's four fit most platforms, are ready the moment you ask and cost nothing; design-look writes this platform one of its own when none of them does."
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-look",
            Version: "1.0",
            Description: "One look of this platform's own by id (design-look): its state, the brief it was written from, what it decides for itself, and the frame the engine rendered when it proved it. Poll it after design-look until status is ready — a look takes under a minute — and never faster than retryAfterSeconds; when it is failed, lastError says exactly what was wrong, and the fix is a new design-look with a brief that answers it. The studio's four are not read here: list-looks describes those.",
            ParametersSchema: """
                {
                  "description": "Read one look of this platform's own.",
                  "parameters": {
                    "type": "object",
                    "required": ["lookId"],
                    "properties": { "lookId": { "type": "string", "minLength": 1, "maxLength": 64, "description": "The CorrelationId you minted for design-look." } }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "look":              { "type": "string", "description": "The look id: what design-card's Look takes once this is ready." },
                      "projectId":         { "type": "string" },
                      "name":              { "type": ["string", "null"] },
                      "status":            { "type": "string", "description": "pending | ready | failed." },
                      "retryAfterSeconds": { "type": ["integer", "null"], "description": "While pending: wait at least this long before reading again." },
                      "headline":          { "type": ["string", "null"], "description": "The look in one line, in the writer's words." },
                      "own":               { "type": ["string", "null"], "description": "The decisions it makes for itself — what design-card's Options would override." },
                      "brief":             { "type": ["string", "null"], "description": "The words it was written from." },
                      "accent":            { "type": ["string", "null"] },
                      "basedOn":           { "type": ["string", "null"], "description": "The look it reshapes." },
                      "previewUrl":        { "type": ["string", "null"], "description": "The frame the engine rendered when it proved the look: signed, short-lived, re-read for a fresh one." },
                      "bytes":             { "type": "integer", "description": "The size of the composition itself." },
                      "lastError":         { "type": ["string", "null"] },
                      "handling":          { "type": ["object", "null"], "description": "While the look is written: design-look's handling, as on get-asset (steps, and how long the rest is likely to take from the looks before it)." },
                      "createdAt":         { "type": ["string", "null"], "format": "date-time" },
                      "readyAt":           { "type": ["string", "null"], "format": "date-time" }
                    }
                  }
                }
                """,
            Execute: async (tenantId, p) =>
            {
                var id = QueryParameters.Get(p, "lookId")?.Trim().ToLowerInvariant();
                if (id is null) return QueryResult.Error("INVALID_PARAMETER", "lookId is required.");
                if (Catalogue.Any(l => string.Equals(l.Name, id, StringComparison.OrdinalIgnoreCase)))
                    return QueryResult.Error("INVALID_PARAMETER", $"'{id}' is one of the studio's looks, which list-looks describes. get-look reads the looks this platform had written for itself (design-look).");
                var (ok, look) = await reader.TryGetLookAsync(tenantId, id);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The look store could not be read; try again.");
                if (look is null) return QueryResult.Missing("LOOK_NOT_FOUND", $"No look '{id}' for this tenant. If you just asked for it, allow a second and retry; list-looks with this project's id shows the platform's looks.");
                var pending = string.Equals(look.Status, "pending", StringComparison.OrdinalIgnoreCase);
                return QueryResult.Ok(new
                {
                    look = look.Id,
                    projectId = look.ProjectId,
                    name = look.Name,
                    status = look.Status,
                    retryAfterSeconds = pending ? RetryAfterSeconds : (int?)null,
                    headline = look.Look?.Headline,
                    own = look.Look?.Own,
                    brief = look.Look?.Brief,
                    accent = look.Accent ?? look.Look?.Accent,
                    basedOn = look.Look?.BasedOn,
                    previewUrl = PreviewUrl(look, minter, DateTime.UtcNow),
                    bytes = look.Bytes,
                    lastError = look.LastError,
                    createdAt = look.CreatedAt,
                    readyAt = look.ReadyAt,
                    // What the person waits for while the look is written (Synion.Docs#83, slice C): get-asset's handling, on the look.
                    handling = ProjectQueries.HandlingToWire(look.Handling, listed: false)
                });
            }));
    }

    /// <summary>A look is written in well under a minute; polling faster than this only costs the studio (the pace rule, 2026-09-09).</summary>
    public const int RetryAfterSeconds = 10;

    /// <summary>The frame the engine rendered when it proved the look — signed like any other download, and only once the look is ready.</summary>
    private static string? PreviewUrl(LookDto look, IAssetUrlMinter minter, DateTime nowUtc)
    {
        if (!string.Equals(look.Status, "ready", StringComparison.OrdinalIgnoreCase)) return null;
        var key = look.Look?.PreviewKey ?? (string.IsNullOrEmpty(look.StorageKey) ? null : look.StorageKey + ".png");
        return key is null ? null : minter.MintGet(key, nowUtc, $"look-{(look.Id.Length > 8 ? look.Id[..8] : look.Id)}.png")?.Url;
    }
}
