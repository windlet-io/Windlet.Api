using Contracts;

namespace Services.Queries;

/// <summary>
/// The platform tenant's catalogue (<c>/api/best/tenants/{PlatformTenantId}/queries</c>, platform credential only): the
/// cross-tenant reads a Process manager needs to decide WHEN. Never on a tenant's catalogue; the wire may carry internal
/// facts (storage keys) because the caller is the platform, never an agent.
/// </summary>
public static class PlatformQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "list-expired-assets",
            Version: "1.0",
            Description: "The janitor's work list: every tenant's assets whose expiresAt is at or before asOf and that were not purged yet, oldest expiry first. Each entry carries what a purge-asset command needs. An asset with no file of its own (a storyboard: its pictures are image assets of their own, dated with it) is never listed, so it cannot hold a place at the head of the list.",
            ParametersSchema: """
                {
                  "description": "List expired, unpurged assets across tenants.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "asOf":  { "type": "string", "format": "date-time", "description": "The cut-off (UTC). Default: now." },
                      "limit": { "type": "integer", "minimum": 1, "maximum": 1000, "default": 500 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "asOf": { "type": "string", "format": "date-time" },
                      "assets": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":   { "type": "string" },
                            "projectId":  { "type": ["string", "null"], "description": "The project that owns the asset: the purge-asset CorrelationId." },
                            "assetId":    { "type": "string" },
                            "kind":       { "type": "string" },
                            "storageKey": { "type": "string" },
                            "bytes":      { "type": "integer" },
                            "expiresAt":  { "type": "string", "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var asOf = DateTime.UtcNow;
                if (QueryParameters.Get(p, "asOf") is { } text)
                {
                    if (!DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out asOf))
                        return QueryResult.Error("INVALID_PARAMETER", "asOf must be an ISO-8601 date-time.");
                }
                var limit = QueryParameters.GetInt(p, "limit", 500, 1, 1000);
                var (ok, assets) = await reader.TryGetExpiredAssetsAsync(asOf, limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                return QueryResult.Ok(new
                {
                    asOf,
                    assets = assets.Select(a => new { a.TenantId, a.ProjectId, AssetId = a.Id, a.Kind, a.StorageKey, a.Bytes, a.ExpiresAt }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-storyboards-in-design",
            Version: "1.0",
            Description: "The storyboard process manager's (storyboard-pm) work list (2026-10-04): every tenant's storyboards still being drawn whose panels it checks with the provider (supervised — the provider cannot tell Sudio itself), oldest first. The storyboard-pm aligns with this on start, then follows the Generator's events live; for each one it sends check-storyboard-design on THAT tenant's route every few seconds (the edge stamps that account's key), and abandon-storyboard-design past its deadline.",
            ParametersSchema: """
                {
                  "description": "List the storyboards in design across tenants.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "limit": { "type": "integer", "minimum": 1, "maximum": 1000, "default": 500 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "storyboards": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":     { "type": "string", "description": "The account whose storyboard it is: check-storyboard-design goes on its route, with this TenantId." },
                            "projectId":    { "type": ["string", "null"] },
                            "productionId": { "type": ["string", "null"] },
                            "storyboardId": { "type": "string", "description": "The storyboard id (design-storyboard's CorrelationId): check-storyboard-design's CorrelationId." },
                            "startedAt":    { "type": "string", "format": "date-time" },
                            "sender":       { "type": ["string", "null"], "description": "Who started it, as kind:id (Synion.Docs#98): sent as X-Synion-On-Behalf-Of on every step. Null when unknown." }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 500, 1, 1000);
                var (ok, boards) = await reader.TryGetStoryboardsInDesignAsync(limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                return QueryResult.Ok(new
                {
                    storyboards = boards.Select(b => new
                    {
                        b.TenantId,
                        b.ProjectId,
                        b.ProductionId,
                        StoryboardId = Storyboards.IdOf(b.Id) ?? b.CorrelationId,
                        StartedAt = b.CreatedAt,
                        Sender = Starter.Of(b.SenderKind, b.SenderId)
                    }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-productions-in-flow",
            Version: "1.0",
            Description: "The production process manager's (production-pm) list of productions in flow (2026-10-22, Sudio.Docs#140, #51): every tenant's productions with an origin asked for them within the last day, one row per lane (FlowLanes): video, a recording asked for the production (record-walkthrough ProductionId) carried on to its video; storyboard, a rehearsal asked for the production's board (rehearse-walkthrough ProductionId and Board) carried on to the board; film (Sudio.Docs#92), an imagined board whose film was asked for (design-storyboard Film, make-film) carried on to its keyframes, the film and its cut; keyframes, a board asked for in the realistic preset carried on to its keyframes. Each row says what happens next: the command to send, already written, or none and why (the script is being written, waiting for a voice, the board is drawn). production-pm reads this on start, every few minutes and after the events it listens to, and sends next on THAT tenant's route, once. A production that is archived, or in an archived project, is left out.",
            ParametersSchema: """
                {
                  "description": "List the productions Sudio carries on (a recording to its video, a rehearsal to its board, a board to its film or its keyframes), across tenants, one row per lane, with their next step.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "limit": { "type": "integer", "minimum": 1, "maximum": 1000, "default": 500 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "productions": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":     { "type": "string", "description": "next goes on this route." },
                            "productionId": { "type": "string", "description": "As the Composer keys it." },
                            "lane":         { "type": "string", "enum": ["video", "storyboard", "film", "keyframes"], "description": "Which flow: the video from a recording, the storyboard from a rehearsal, the film from an imagined board (Sudio.Docs#92), or that board's keyframes alone (the realistic preset)." },
                            "originId":     { "type": "string", "description": "The asset the lane goes on from: asset://capture/{id} (video), asset://rehearsal/{id} (storyboard) or asset://storyboard/{id} (film), the newest asked for the production." },
                            "captureId":    { "type": ["string", "null"], "description": "The video lane's recording (originId); null on another lane." },
                            "sender":       { "type": ["string", "null"], "description": "Who asked for the recording, as kind:id: sent as X-Synion-On-Behalf-Of. Null when unknown." },
                            "why":          { "type": "string", "description": "Where the flow stands, in a few words." },
                            "waitingFor":   { "type": ["string", "null"], "description": "voice: nothing goes on until the production or the account has one." },
                            "next":         { "type": ["object", "null"], "description": "The command to send now: dataschema (name/version), source, type, correlationId and data, as they go on the wire. Null when nothing is to be sent." }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 500, 1, 1000);
                var rows = new List<object>();
                foreach (var lane in FlowLanes.All)
                {
                    var (ok, origins) = await lane.OriginsAsync(reader, limit);
                    if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                    // Newest first: a production goes on from its newest origin only, in each lane.
                    foreach (var c in origins.Where(o => lane.ProductionOf(o) is not null).GroupBy(o => (o.TenantId, Production: lane.ProductionOf(o)!.ToLowerInvariant())).Select(g => g.First()))
                    {
                        var (okProduction, production) = await reader.TryGetProductionAsync(c.TenantId, lane.ProductionOf(c)!);
                        if (!okProduction) return QueryResult.Error("DATA_ERROR", "The production store could not be read; try again.");
                        if (production is null) continue;
                        var (okProject, project) = await reader.TryGetProjectAsync(c.TenantId, production.ProjectId);
                        if (!okProject) return QueryResult.Error("DATA_ERROR", "The project store could not be read; try again.");
                        if (project is null || !project.IsActive) continue;
                        var (okFlow, decision, _) = await lane.DecideAsync(reader, c.TenantId, production, c);
                        if (!okFlow) return QueryResult.Error("DATA_ERROR", "The store could not be read; try again.");
                        if (decision is null) continue;
                        rows.Add(new
                        {
                            c.TenantId,
                            ProductionId = production.Id,
                            decision.Lane,
                            OriginId = c.Id,
                            CaptureId = lane is ProductionFlows ? c.Id : null,
                            Sender = Starter.Of(c.SenderKind, c.SenderId),
                            decision.Why,
                            decision.WaitingFor,
                            Next = decision.Next is { } next
                                ? new { Dataschema = $"{next.Schema}/1.0", next.Source, next.Type, next.CorrelationId, Data = System.Text.Json.JsonSerializer.SerializeToNode(next.Data) }
                                : null
                        });
                    }
                }
                return QueryResult.Ok(new { productions = rows });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-films-in-shooting",
            Version: "1.0",
            Description: "The storyboard process manager's (storyboard-pm) film work list (2026-10-08, Synion.Docs#60): every tenant's films still being shot whose job it checks (supervised), oldest first. The storyboard-pm aligns with this on start, then follows the Generator's events live; for each one it sends check-film-shoot on THAT tenant's route every few seconds, and abandon-film-shoot past its deadline.",
            ParametersSchema: """
                {
                  "description": "List the films being shot across tenants.",
                  "parameters": { "type": "object", "properties": { "limit": { "type": "integer", "minimum": 1, "maximum": 1000, "default": 500 } } },
                  "response": {
                    "type": "object",
                    "properties": {
                      "films": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":     { "type": "string", "description": "The account whose film it is: check-film-shoot goes on its route, with this TenantId." },
                            "projectId":    { "type": ["string", "null"] },
                            "productionId": { "type": ["string", "null"] },
                            "filmId":       { "type": "string", "description": "The film id (shoot-film's CorrelationId): check-film-shoot's CorrelationId." },
                            "startedAt":    { "type": "string", "format": "date-time" },
                            "sender":       { "type": ["string", "null"], "description": "Who started it, as kind:id (Synion.Docs#98): sent as X-Synion-On-Behalf-Of on every step. Null when unknown." }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 500, 1, 1000);
                var (ok, films) = await reader.TryGetFilmsInShootingAsync(limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                return QueryResult.Ok(new
                {
                    films = films.Select(f => new { f.TenantId, f.ProjectId, f.ProductionId, FilmId = Films.IdOf(f.Id) ?? f.CorrelationId, StartedAt = f.CreatedAt, Sender = Starter.Of(f.SenderKind, f.SenderId) }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-unused-assets",
            Version: "1.0",
            Description: "The janitor's SECOND work list: assets nothing points at any more, older than the cut-off, that carry no expiry of their own — the takes no video is voiced with, the recordings none is cut from, the cards none opens on, and the frames of a recording in that state. Renders are never listed (superseding and archiving already date them). Oldest first. Each entry carries what a purge-asset command needs, plus the word for why it is unused.",
            ParametersSchema: """
                {
                  "description": "List unreferenced assets across tenants.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "olderThan": { "type": "string", "format": "date-time", "description": "Only assets created strictly before this (UTC). Default: now." },
                      "limit":     { "type": "integer", "minimum": 1, "maximum": 1000, "default": 500 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "olderThan": { "type": "string", "format": "date-time" },
                      "assets": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":   { "type": "string" },
                            "projectId":  { "type": ["string", "null"], "description": "The project that owns the asset: the purge-asset CorrelationId." },
                            "assetId":    { "type": "string" },
                            "kind":       { "type": "string" },
                            "storageKey": { "type": "string" },
                            "bytes":      { "type": "integer" },
                            "createdAt":  { "type": "string", "format": "date-time" },
                            "reason":     { "type": "string", "description": "take-unused | recording-unused | card-unused | frames-of-an-unused-recording | voice-preview" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var olderThan = DateTime.UtcNow;
                if (QueryParameters.Get(p, "olderThan") is { } text)
                {
                    if (!DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out olderThan))
                        return QueryResult.Error("INVALID_PARAMETER", "olderThan must be an ISO-8601 date-time.");
                }
                var limit = QueryParameters.GetInt(p, "limit", 500, 1, 1000);
                var (ok, assets) = await reader.TryGetUnusedAssetsAsync(olderThan, limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                return QueryResult.Ok(new
                {
                    olderThan,
                    assets = assets.Select(u => new { u.Asset.TenantId, u.Asset.ProjectId, AssetId = u.Asset.Id, u.Asset.Kind, u.Asset.StorageKey, u.Asset.Bytes, u.Asset.CreatedAt, u.Reason }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-renders-without-words",
            Version: "1.0",
            Description: "The janitor's THIRD work list (2026-09-17): finished renders nobody transcribed. The recipes tell an agent to transcribe every final render, but a recipe is instruction and not enforcement, so this is what makes the words a property of a finished video rather than a habit of well-behaved agents. READY renders only, oldest first, and never one carrying an expiry — an expiry means superseded or archived, and its words would be purged with it. Each entry carries what a transcribe-asset command needs, and TenantId is the tenant the command acts for: send it on THAT tenant's route, because the edge enriches it from that tenant's own documents. What is listed is billed by the audio minute, so what could never be worth asking for is left out: a render already transcribed (and transcribe-asset refuses a second one by name, so the same minutes cannot be paid twice), a render whose words Sudio itself wrote — a cut made from a script carries its own .srt beside the video, served as captionsUrl — and a render of a closed account, which nobody is left to read.",
            ParametersSchema: """
                {
                  "description": "List ready renders with no transcript, across tenants.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "olderThan": { "type": "string", "format": "date-time", "description": "Only renders created strictly before this (UTC), so a render an agent is about to transcribe itself is left alone. Default: now." },
                      "limit":     { "type": "integer", "minimum": 1, "maximum": 500, "default": 100 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "olderThan": { "type": "string", "format": "date-time" },
                      "renders": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":     { "type": "string" },
                            "projectId":    { "type": "string", "description": "The project that owns the render: the transcribe-asset ProjectId." },
                            "assetId":      { "type": "string", "description": "asset://render/{uuid} — transcribe-asset's AssetId." },
                            "productionId": { "type": ["string", "null"] },
                            "createdAt":    { "type": "string", "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var olderThan = DateTime.UtcNow;
                if (QueryParameters.Get(p, "olderThan") is { } text)
                {
                    if (!DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out olderThan))
                        return QueryResult.Error("INVALID_PARAMETER", "olderThan must be an ISO-8601 date-time.");
                }
                var limit = QueryParameters.GetInt(p, "limit", 100, 1, 500);
                var (ok, renders) = await reader.TryGetRendersWithoutWordsAsync(olderThan, limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                return QueryResult.Ok(new
                {
                    olderThan,
                    renders = renders.Select(r => new { r.TenantId, r.ProjectId, AssetId = r.Id, r.ProductionId, r.CreatedAt }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-renders-without-poster",
            Version: "1.0",
            Description: "The janitor's FOURTH work list (2026-10-01): ready renders with no poster — the still a video link's preview and the players show. The Renderer cuts one at the end of every local render; this list is what makes it a property of every finished video anyway: renders brought in with adopt-render, renders made before posters existed, the hosted provider's, and any still that failed. READY renders only, oldest first, never one carrying an expiry (superseded or archived) and never one of a closed account. Each entry carries everything a make-poster command needs (it is self-sufficient: send it on the platform route).",
            ParametersSchema: """
                {
                  "description": "List ready renders with no poster, across tenants.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "olderThan": { "type": "string", "format": "date-time", "description": "Only renders created strictly before this (UTC), so a render whose own still is being cut right now is left alone. Default: now." },
                      "limit":     { "type": "integer", "minimum": 1, "maximum": 500, "default": 100 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "olderThan": { "type": "string", "format": "date-time" },
                      "renders": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":        { "type": "string" },
                            "projectId":       { "type": "string" },
                            "productionId":    { "type": ["string", "null"] },
                            "assetId":         { "type": "string", "description": "asset://render/{uuid} — make-poster's RenderAssetId; its uuid is make-poster's CorrelationId." },
                            "storageKey":      { "type": "string", "description": "The render's key: make-poster's StorageKey." },
                            "durationSeconds": { "type": ["integer", "null"] },
                            "createdAt":       { "type": "string", "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var olderThan = DateTime.UtcNow;
                if (QueryParameters.Get(p, "olderThan") is { } text)
                {
                    if (!DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out olderThan))
                        return QueryResult.Error("INVALID_PARAMETER", "olderThan must be an ISO-8601 date-time.");
                }
                var limit = QueryParameters.GetInt(p, "limit", 100, 1, 500);
                var (ok, renders) = await reader.TryGetRendersWithoutPosterAsync(olderThan, limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The asset store could not be read; try again.");
                return QueryResult.Ok(new
                {
                    olderThan,
                    renders = renders.Select(r => new { r.TenantId, r.ProjectId, r.ProductionId, AssetId = r.Id, r.StorageKey, r.DurationSeconds, r.CreatedAt }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-accounts",
            Version: "1.0",
            Scope: QueryLanes.Admin,
            Description: "Every account on the platform, newest first: who they are, the licence they hold, whether a key was minted and whether a YouTube channel is connected. The admin surface's user list. Never carries the API key hash or the YouTube token.",
            ParametersSchema: """
                {
                  "description": "List the platform's accounts (cross-tenant).",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "limit": { "type": "integer", "minimum": 1, "maximum": 1000, "default": 200 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "accounts": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "tenantId":           { "type": "string" },
                            "email":              { "type": ["string", "null"] },
                            "license":            { "type": "string" },
                            "licenseExpiration":  { "type": ["string", "null"], "format": "date-time" },
                            "features":           { "type": "array", "items": { "type": "string" } },
                            "memberSince":        { "type": ["string", "null"], "format": "date-time", "description": "When the account was onboarded (billing start)." },
                            "updatedAt":          { "type": ["string", "null"], "format": "date-time", "description": "The last account event (key minted, channel connected)." },
                            "hasApiKey":          { "type": "boolean" },
                            "apiKeyLabel":        { "type": ["string", "null"], "description": "Who the current key was issued to (an agent's label); null for a key minted on the account page." },
                            "apiKeyGeneratedAt":  { "type": ["string", "null"], "format": "date-time" },
                            "youTubeConnected":   { "type": "boolean" },
                            "youTubeChannelTitle":{ "type": ["string", "null"] },
                            "youTubeConnectedAt": { "type": ["string", "null"], "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 200, 1, 1000);
                var (ok, accounts) = await reader.TryGetAccountsAsync(limit);
                // A CLOSED account is gone as far as the studio is concerned: its key is dead, its work is archived and
                // its files are on their way out. Keeping it on the list would make every test run look like a customer.
                accounts = accounts.Where(a => a.ClosedAt is null).ToArray();
                if (!ok) return QueryResult.Error("DATA_ERROR", "The account store could not be read; try again.");
                return QueryResult.Ok(new
                {
                    accounts = accounts.Select(a => new
                    {
                        tenantId = a.Id,
                        email = a.Email,
                        license = a.LicenseName,
                        licenseExpiration = a.LicenseExpiration == default ? (DateTime?)null : DateTime.SpecifyKind(a.LicenseExpiration, DateTimeKind.Utc),
                        features = a.Features ?? [],
                        memberSince = a.BillingStart == default ? (DateTime?)null : a.BillingStart,
                        updatedAt = a.Applies == default ? (DateTime?)null : a.Applies,
                        hasApiKey = a.HasApiKey,
                        apiKeyLabel = a.HasApiKey && !string.IsNullOrWhiteSpace(a.ApiKeyLabel) ? a.ApiKeyLabel : null,
                        apiKeyGeneratedAt = a.HasApiKey ? a.ApiKeyGeneratedAt : null,
                        youTubeConnected = a.HasYouTube,
                        youTubeChannelTitle = a.HasYouTube ? a.YouTubeChannelTitle : null,
                        youTubeConnectedAt = a.HasYouTube ? a.YouTubeConnectedAt : null
                        // NEVER: Hash, YouTubeTokenCiphertext, YouTubeChannelId is not needed here either.
                    }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "platform-activity",
            Version: "1.0",
            Scope: QueryLanes.Admin,
            Description: "What the whole studio has made so far: the same counts get-tenant-profile carries for one account, aggregated over every tenant at read time (never stored, so it cannot drift), plus how many accounts hold one.",
            ParametersSchema: """
                {
                  "description": "The platform's activity (cross-tenant). Takes no parameters.",
                  "parameters": { "type": "object", "properties": {} },
                  "response": {
                    "type": "object",
                    "properties": {
                      "accounts": { "type": "integer", "description": "How many accounts exist." },
                      "activity": {
                        "type": "object",
                        "description": "projects {active, archived}, productions {draft, rendered, archived}, captures {ready, failed, pending, footageSeconds}, scripts {ready, failed, pending}, narrations {scenesReady, charactersVoiced}, cards {ready}, renders {ready, failed, pending, videoSeconds}, sessions {pending, ready, expired, dropped}."
                      }
                    }
                  }
                }
                """,
            Execute: async (_, _) =>
            {
                var (ok, activity) = await reader.TryGetPlatformActivityAsync();
                if (!ok) return QueryResult.Error("DATA_ERROR", "The platform index could not be read; try again.");
                return QueryResult.Ok(new
                {
                    accounts = activity.Total("UserProfile"),
                    activity = TenantProfileQueries.ActivityToWire(activity)
                });
            }));
    }
}
