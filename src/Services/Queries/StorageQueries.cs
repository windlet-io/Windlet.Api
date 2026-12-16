using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;
using Windlet.Services.Storage;

namespace Windlet.Services.Queries;

public static class StorageQueries
{
    private static QueryResult Unreadable(string what) => QueryResult.Unavailable("UNAVAILABLE", $"The {what} could not be read; try again in a moment.");

    public const int FileNamesMax = 16;

    /// <summary>The most objects, and as many outputs, list-expiring-storage weighs in one read, in no order: past it, what it lists first is the first of those it read (Windlet.Ui#250).</summary>
    public const int ListedMost = 10_000;

    /// <summary>The names files_named asks for, or why they are none get-storage can match: a name is a file's own, never a path.</summary>
    internal static (HashSet<string>? Names, string? Refusal) FileNames(string? asked)
    {
        if (asked is null) return (null, null);
        var names = asked.Split(',');
        const string fix = "files_named: file names such as checkpoint.pt, comma-separated with no space around them, at most 16, each 1 to 256 UTF-16 code units with no / and not . or ..";
        if (names.Length > FileNamesMax || names.Any(n => n.Length is 0 or > 256 || n.Contains('/') || Spaced(n[0]) || Spaced(n[^1]) || n is "." or "..")) return (null, fix);
        return (names.ToHashSet(StringComparer.Ordinal), null);
    }

    private static bool Spaced(char c) => char.IsWhiteSpace(c) || c == '\uFEFF';

    /// <summary>The account's last orders get-storage reads for the orders that read each output (Windlet.Ui#272).</summary>
    public const int ReadersRead = 2000;

    /// <summary>Each order whose output another read, with those orders, newest first: an input orders/&lt;id&gt;/ names that output (Windlet.Ui#272).</summary>
    internal static Dictionary<string, List<string>> ReadersOf(IEnumerable<Order> orders)
    {
        var readers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var order in orders)
            foreach (var read in order.Inputs.Select(i => i.Split('/')).Where(p => p.Length >= 3 && p[0] == "orders" && p[1].Length > 0).Select(p => p[1]).Distinct(StringComparer.Ordinal))
                (readers.TryGetValue(read, out var list) ? list : readers[read] = []).Add(order.Id);
        return readers;
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>The results.md an order's job left at the root of its output, or in folder of it (Windlet.Ui#276), read by its byte range, or why it is not read (Windlet.Ui#271).</summary>
    internal static async Task<(string? Text, string? Unread)> RunResultsAsync(Order order, IObjectStore objects, string folder = "")
    {
        if (order.Output != OutputStates.Stored || order.OutputFiles.FirstOrDefault(f => f.Path == folder + ObjectKeys.ResultsName) is not { } file) return (null, null);
        if (file.Bytes == 0) return (null, null);
        if (order.OutputStore is not null) return (null, "its output is in the account's own store, which the platform cannot read (Windlet.Ui#288)");
        if (file.Bytes > ObjectKeys.ResultsMaxBytes) return (null, $"its results.md is {file.Bytes} bytes, over 256 KiB ({ObjectKeys.ResultsMaxBytes} bytes)");
        if (file.Offset is not { } offset)
            return (null, order.OutputArchive == ObjectKeys.PlainArchiveName
                ? "its output's listing does not say where results.md begins"
                : $"its output is one {order.OutputArchive ?? ObjectKeys.ArchiveName}, stored before a file could be read alone");
        if (await objects.GetRangeAsync(ObjectKeys.OutputKey(order), offset, offset + file.Bytes - 1) is not { } bytes) return (null, null);
        try { return (StrictUtf8.GetString(bytes), null); }
        catch (System.Text.DecoderFallbackException) { return (null, "its results.md is not valid UTF-8"); }
    }

    /// <summary>The results.md an uploaded model holds (Windlet.Ui#276), read whole, or why it is not read.</summary>
    internal static async Task<(string? Text, string? Unread)> UploadResultsAsync(string tenant, StoredObject? file, IObjectStore objects)
    {
        if (file is null || file.Bytes == 0) return (null, null);
        if (file.Bytes > ObjectKeys.ResultsMaxBytes) return (null, $"its results.md is {file.Bytes} bytes, over 256 KiB ({ObjectKeys.ResultsMaxBytes} bytes)");
        if (await objects.GetRangeAsync(ObjectKeys.Stored(tenant, file.Key), 0, file.Bytes - 1) is not { } bytes) return (null, null);
        try { return (StrictUtf8.GetString(bytes), null); }
        catch (System.Text.DecoderFallbackException) { return (null, "its results.md is not valid UTF-8"); }
    }

    /// <summary>The most models get-models answers in one read.</summary>
    public const int ModelsMost = 200;

    private static QueryResult NoOrder(string order) => QueryResult.Missing("ORDER_NOT_FOUND", $"No order {order} on this account. get-orders lists them.");

    public static void RegisterWith(QueryEndpoint endpoint, AppSettings settings, IMarketStore market, IStorageStore storage, IObjectStore objects, IDataReader reader, StackCatalogue catalogue)
    {
        if (!settings.Storage.Enabled) return;

        Task<StorageExpiry.Defaults?> KeepOf(string tenant) => StorageExpiry.ReadAsync(reader.TryGetPlatformSettingsAsync, () => reader.TryGetTenantSettingsAsync(tenant));

        async Task<(bool Read, long Quota, long UrlSeconds)> PlatformAsync()
        {
            var (read, set) = await reader.TryGetPlatformSettingsAsync();
            return read ? (true, PlatformSettings.Value(set, PlatformSettings.StorageQuotaBytes), PlatformSettings.Value(set, PlatformSettings.StorageUrlSeconds)) : (false, 0, 0);
        }

        endpoint.Register(new QueryRegistration(
            Schema: "get-storage",
            Version: "1.0",
            Description: "The account's own storage, listed from its facts: the objects it uploaded (key, bytes, stored_at, and expires_at with expiry: when the platform deletes it and whose value decides, own, account or platform, Windlet.Ui#248; expires_at null keeps it until it is deleted, and set-expiry changes it), in key order, with used_bytes (its objects, the outputs of its orders and the results set on them with set-order-results), open_uploads_bytes (on the first page: what its open uploads hold, apart from used_bytes, and counted against the quota by request-upload: get-open-uploads lists them), quota_bytes and over_quota. Upload with request-upload, name objects as an order's Inputs. Parameters: prefix (only keys that begin with it), after (the key of the last object read, for the keys after it; next is the one to send), limit (at most 1000, default 100). On the first page, outputs: the orders whose output is stored, the newest order first, each with its order, bytes, stored_at, expires_at and expiry, at most limit of them (get-orders' output_state says which others are stored); get-job-output reads one and forget-job-output deletes it. files_named: file names, comma-separated (at most 16, each 1 to 256 UTF-16 code units with no / and no space at its ends, and not . or ..), such as the loads of get-templates' servers or a template's resume_file: each output then lists, in files, its files whose name (the last part of the path) is one of them, with files_truncated when its node's list was cut, so one read finds which outputs hold a model to load or a run to continue, however many there are. Each such file has its folder's name, the name of the model the folder is (Windlet.Ui#252, Windlet.Ui#276; get-models lists them): named own, the one a person gave it with name-model, or made, from its order: the input file it read, then each argument of its template set otherwise than the template's own, by its title (its template's title when none is, Order and its short id for an order of no template), with the folder after a · for one not at its output's root. Each output says what ran: image, args and inputs, as get-orders gives them (Windlet.Ui#272, inputs Windlet.Ui#275). With files_named, each output also lists read_by: the orders that read it as an input (orders/<order>/ in their Inputs; its scores and the runs that continued from it), newest first, of the account's last " + ReadersRead + " orders, so a model is found with its training order and the runs that measured or continued it: a team's own image that writes a PEFT adapter is found by files_named=adapter_config.json, and get-training-runs with orders set to the model's order and its readers puts their losses side by side.",
            ParametersSchema: """
                {
                  "description": "The account's objects, a page at a time.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "prefix": { "type": "string", "maxLength": 256 },
                      "after": { "type": "string", "maxLength": 256 },
                      "limit": { "type": "integer", "minimum": 1, "maximum": 1000 },
                      "files_named": { "type": "string", "maxLength": 4111, "description": "File names, comma-separated, at most 16, each 1 to 256 UTF-16 code units: each output lists its files of those names" }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["objects", "used_bytes", "open_uploads_bytes", "quota_bytes", "over_quota", "next"],
                    "properties": {
                      "objects": { "type": "array", "items": { "type": "object", "properties": { "key": { "type": "string" }, "bytes": { "type": "integer" }, "stored_at": { "type": "string", "format": "date-time" }, "expires_at": { "type": ["string", "null"], "format": "date-time", "description": "When the platform deletes it; null keeps it until it is deleted" }, "expiry": { "type": "string", "enum": ["own", "account", "platform"], "description": "Whose value decides: its own (set-expiry, request-upload's KeepDays), the account's or the platform's storage.keep_days" } } } },
                      "used_bytes": { "type": "integer", "description": "What its objects, the outputs of its orders and the results set on them hold" },
                      "open_uploads_bytes": { "type": ["integer", "null"], "description": "What its open uploads hold, apart from used_bytes: request-upload counts them against the quota too (get-open-uploads lists them). Told on the first page, null on a page asked with after, and null when they could not be read just now, which leaves the objects listed" },
                      "quota_bytes": { "type": "integer" },
                      "over_quota": { "type": "boolean" },
                      "next": { "type": ["string", "null"], "description": "Send as after for the keys that follow; null at the end" },
                      "outputs": { "type": ["array", "null"], "description": "On the first page: the orders whose output is stored, the newest order first, each its order and bytes (get-job-output reads one, forget-job-output deletes it), at most limit of them; null on a page asked with after", "items": { "type": "object", "properties": { "order": { "type": "string" }, "bytes": { "type": "integer" }, "stored_at": { "type": ["string", "null"], "format": "date-time" }, "expires_at": { "type": ["string", "null"], "format": "date-time", "description": "When the platform deletes it; null keeps it until it is deleted" }, "expiry": { "type": "string", "enum": ["own", "account", "platform"] }, "files": { "type": ["array", "null"], "description": "With files_named: its files of those names (path, bytes, name, named); null without it", "items": { "type": "object", "properties": { "path": { "type": "string" }, "bytes": { "type": "integer" }, "name": { "type": "string", "description": "The name of the file's folder: its own, given with name-model, or made from its order" }, "named": { "type": "string", "enum": ["own", "made"] } } } }, "files_truncated": { "type": ["boolean", "null"], "description": "With files_named: whether its node's list of files was cut, so a file of those names may be missing from files; null without it" }, "image": { "type": ["string", "null"], "description": "The image the order ran" }, "args": { "type": "array", "items": { "type": "string" }, "description": "The args it was sent; empty when the image's own CMD ran" }, "inputs": { "type": "array", "items": { "type": "string" }, "description": "The keys and prefixes of the account's storage it read, an earlier order's output as orders/<order>/" }, "read_by": { "type": ["array", "null"], "items": { "type": "string" }, "description": "With files_named: the orders that read this output as an input, newest first; null without it" } } } }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 100);
                var (named, namesRefused) = FileNames(QueryParameters.Get(p, "files_named"));
                if (namesRefused is not null) return QueryResult.Error("INVALID_PARAMETER", namesRefused);
                var (platformRead, quota, _) = await PlatformAsync();
                var keep = await KeepOf(tenant);
                var (listed, objectsFound) = await storage.TryListObjectsAsync(tenant, QueryParameters.Get(p, "prefix"), QueryParameters.Get(p, "after"), limit + 1);
                var (objectsRead, objectBytes) = await storage.TryGetObjectBytesAsync(tenant);
                var (outputsRead, outputBytes) = await storage.TryGetOrderBytesAsync(tenant);
                if (!platformRead || keep is null || !listed || !objectsRead || !outputsRead) return Unreadable("storage");
                long? openBytes = null;
                if (string.IsNullOrEmpty(QueryParameters.Get(p, "after")))
                {
                    try { openBytes = (await UploadRecord.OfAccountAsync(objects, tenant)).Where(r => r.Record.CompletedAt is null).Sum(r => r.Record.Bytes); }
                    catch (ObjectStoreException) { }
                }
                IReadOnlyList<StoredOutput>? outputs = null;
                if (string.IsNullOrEmpty(QueryParameters.Get(p, "after")))
                {
                    var (outputsListed, stored) = await storage.TryListOutputsAsync(tenant, limit);
                    if (!outputsListed) return Unreadable("storage");
                    outputs = stored;
                }
                Dictionary<string, List<string>>? readers = null;
                Dictionary<string, ModelFact> facts = new(StringComparer.Ordinal);
                if (named is not null && outputs is { Count: > 0 })
                {
                    var (ordersRead, orders) = await market.TryGetOrdersAsync(tenant, null, liveOnly: false, ReadersRead);
                    var (factsRead, factList) = await storage.TryListModelFactsAsync(tenant, outputs.SelectMany(o => (o.Files ?? []).Where(f => named.Contains(f.Path[(f.Path.LastIndexOf('/') + 1)..])).Select(f => Models.OfOutput(o.Order, Models.FolderOf(f.Path)))).ToHashSet(StringComparer.Ordinal));
                    if (!ordersRead || !factsRead) return Unreadable("orders");
                    readers = ReadersOf(orders);
                    facts = Models.ByModel(factList);
                }
                var markers = Models.MarkersOf(catalogue);
                var page = objectsFound.Take(limit).ToList();
                var used = objectBytes + outputBytes;
                return QueryResult.Ok(new
                {
                    objects = page.Select(o => new { key = o.Key, bytes = o.Bytes, stored_at = o.StoredAt, expires_at = StorageExpiry.Of(o, keep!).At, expiry = StorageExpiry.Of(o, keep!).By }).ToArray(),
                    used_bytes = used,
                    open_uploads_bytes = openBytes,
                    quota_bytes = quota,
                    over_quota = used >= quota,
                    next = objectsFound.Count > limit ? page[^1].Key : null,
                    outputs = outputs?.Select(o => new
                    {
                        order = o.Order,
                        bytes = o.Bytes,
                        stored_at = o.StoredAt,
                        expires_at = StorageExpiry.Of(o, keep!).At,
                        expiry = StorageExpiry.Of(o, keep!).By,
                        files = named is null ? null : (o.Files ?? []).Where(f => named.Contains(f.Path[(f.Path.LastIndexOf('/') + 1)..])).Select(f => (File: f, Name: Models.NameOf(o, Models.FolderOf(f.Path), Models.FactOf(facts, Models.OfOutput(o.Order, Models.FolderOf(f.Path)), o.Order), markers, catalogue))).Select(x => new { path = x.File.Path, bytes = x.File.Bytes, name = x.Name.Name, named = x.Name.Named }).ToArray(),
                        files_truncated = named is null ? (bool?)null : o.FilesTruncated,
                        image = o.Image,
                        inputs = o.Inputs ?? [],
                        args = o.Args ?? [],
                        read_by = named is null ? null : readers?.GetValueOrDefault(o.Order)?.ToArray() ?? []
                    }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-expiring-storage",
            Version: "1.0",
            Description: "For expiry-pm, on the platform's credential: across every account, what is stored and expires (Windlet.Ui#248), the first to expire first, at most limit: each its account, key (an object) or order (an output) and expires_at, by its own value, else the account's or the platform's storage.keep_days. What is kept until it is deleted is not listed. expire-storage deletes one once it is due. Parameter: limit (1 to 500, default 200).",
            ParametersSchema: """
                {
                  "description": "What expires, the first first.",
                  "parameters": { "type": "object", "properties": { "limit": { "type": "integer", "minimum": 1, "maximum": 500 } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["items"],
                    "properties": {
                      "items": { "type": "array", "items": { "type": "object", "required": ["account", "expires_at"], "properties": { "account": { "type": "string" }, "key": { "type": ["string", "null"] }, "order": { "type": ["string", "null"] }, "expires_at": { "type": "string", "format": "date-time" } } } }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 200);
                var (platformRead, platform) = await reader.TryGetPlatformSettingsAsync();
                var (valuesRead, values) = await storage.TryGetAccountValuesAsync(PlatformSettings.StorageKeepDays);
                if (!platformRead || !valuesRead) return Unreadable("settings");
                var definition = PlatformSettings.Find(PlatformSettings.StorageKeepDays)!;
                var platformDays = PlatformSettings.Value(platform, PlatformSettings.StorageKeepDays);
                var own = values.ToDictionary(v => v.Key, v => PlatformSettings.OwnValue(definition, [new PlatformSetting { Name = definition.Name, Value = v.Value }]), StringComparer.Ordinal);
                var (read, items) = await storage.TryListKeptAsync(platformDays > 0, own.Where(o => o.Value > 0).Select(o => o.Key).ToList(), own.Where(o => o.Value == 0).Select(o => o.Key).ToList(), ListedMost);
                if (!read) return Unreadable("storage");
                StorageExpiry.Defaults DefaultsOf(string account) => own.GetValueOrDefault(account) is { } days ? new(days, StorageExpiry.Account) : new(platformDays, StorageExpiry.Platform);
                var due = items.Select(i => (Item: i, At: StorageExpiry.Of(i.StoredAt, i.KeepDays, i.KeepUntil, DefaultsOf(i.Account)).At))
                    .Where(i => i.At is not null).OrderBy(i => i.At).Take(limit)
                    .Select(i => new { account = i.Item.Account, key = i.Item.Key, order = i.Item.Order, expires_at = i.At }).ToArray();
                return QueryResult.Ok(new { items = due });
            },
            Scope: QueryLanes.Platform));

        endpoint.Register(new QueryRegistration(
            Schema: "get-object-url",
            Version: "1.0",
            Description: "A short-lived URL to download one of the account's objects: GET it with curl, no credential. key is the object's key as get-storage lists it. The URL works for expires_at - now (the platform's storage.url_seconds); ask again for a later download. OBJECT_NOT_FOUND when the account holds no such object.",
            ParametersSchema: """
                {
                  "description": "The download of one object.",
                  "parameters": { "type": "object", "required": ["key"], "properties": { "key": { "type": "string", "maxLength": 256 } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["key", "bytes", "url", "expires_at"],
                    "properties": { "key": { "type": "string" }, "bytes": { "type": "integer" }, "url": { "type": "string" }, "expires_at": { "type": "string", "format": "date-time" } }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var key = QueryParameters.Get(p, "key");
                if (key is null) return QueryResult.Error("INVALID_PARAMETER", "key is required: an object's key as get-storage lists it.");
                if (ObjectKeys.OutputFileOf(key) is var (order, path)) return QueryResult.Error("INVALID_PARAMETER", $"key: orders/ is the platform's, where an order's output is kept as one archive. Read this file with get-job-output with order = {order} and path = {path}: its url is the archive and file.range the file's bytes in it, so curl -r <range> <url> downloads the file alone; with no file or no range, download url whole and take the path from it, and a state other than stored says why there is no url.");
                if (ObjectKeys.Refusal(key, "key", modelResults: true) is { } refused) return QueryResult.Error("INVALID_PARAMETER", refused);
                var (platformRead, _, urlSeconds) = await PlatformAsync();
                var (read, held) = await storage.TryGetObjectAsync(tenant, key);
                if (!platformRead || !read) return Unreadable("object");
                if (held is null) return QueryResult.Missing("OBJECT_NOT_FOUND", $"The account holds no object {key}. get-storage lists them." + (ObjectKeys.ModelResultsOf(key) is var (resultsOrder, folder) ? $" A results.md the run wrote is a file of its output: get-job-output with order = {resultsOrder.ToLowerInvariant()} and path = {folder}{ObjectKeys.ResultsName}." : ""));
                var expires = TimeSpan.FromSeconds(urlSeconds);
                return QueryResult.Credential(new { key, bytes = held.Bytes, url = objects.PresignGet(ObjectKeys.Stored(tenant, key), expires), expires_at = DateTime.UtcNow + expires });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-open-uploads",
            Version: "1.0",
            Description: $"The account's open uploads: those request-upload opened that complete-upload or abort-upload has not ended, so a client that lost an upload's id finds it here. Each has upload (its id, for get-upload-parts, complete-upload and abort-upload), key, bytes, opened_at and swept_at, when the platform aborts it ({settings.Storage.AbortAfterHours} hours after it opened). open_bytes is what they hold together, counted against the quota beside get-storage's used_bytes. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The account's open uploads. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["uploads", "open_bytes"],
                    "properties": {
                      "uploads": { "type": "array", "items": { "type": "object", "properties": { "upload": { "type": "string" }, "key": { "type": "string" }, "bytes": { "type": "integer" }, "opened_at": { "type": "string", "format": "date-time" }, "swept_at": { "type": "string", "format": "date-time" } } } },
                      "open_bytes": { "type": "integer" }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) =>
            {
                List<(string Id, UploadRecord Record)> records;
                try { records = await UploadRecord.OfAccountAsync(objects, tenant); }
                catch (ObjectStoreException) { return Unreadable("uploads"); }
                var open = records.Where(r => r.Record.CompletedAt is null).OrderBy(r => r.Record.CreatedAt).ToList();
                return QueryResult.Ok(new
                {
                    uploads = open.Select(r => new
                    {
                        upload = r.Id, key = r.Record.Key, bytes = r.Record.Bytes, opened_at = r.Record.CreatedAt,
                        swept_at = r.Record.CreatedAt.AddHours(Math.Max(1, settings.Storage.AbortAfterHours))
                    }).ToArray(),
                    open_bytes = open.Sum(r => r.Record.Bytes)
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-upload-parts",
            Version: "1.0",
            Description: $"Fresh part URLs for an open multipart upload whose URLs expired or were not all sent: PUT each part to its URL and keep the ETag header each answers, for complete-upload. Ask for a batch and PUT from it, never once a part: an account is limited to {settings.RateLimit.GlobalPermitLimit} requests in {settings.RateLimit.GlobalWindowSeconds} s across every query and command, and past that a 429 says how long to wait. The URLs last as long as expires_at says, so a batch the PUTs reach within it is the size to ask for. Parameters: upload (request-upload's), from (the first part's number, default 1), limit (at most 1000, default 100). expires_at is when the URLs stop working; next is the number to send as from for the parts after, null at the last. UPLOAD_NOT_FOUND for an upload that is not the account's, is single, or is closed.",
            ParametersSchema: """
                {
                  "description": "Part URLs of an open multipart upload.",
                  "parameters": {
                    "type": "object",
                    "required": ["upload"],
                    "properties": {
                      "upload": { "type": "string", "pattern": "^[0-9a-f]{32}$" },
                      "from": { "type": "integer", "minimum": 1, "maximum": 10000 },
                      "limit": { "type": "integer", "minimum": 1, "maximum": 1000 }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["upload", "parts", "expires_at", "next"],
                    "properties": {
                      "upload": { "type": "string" },
                      "parts": { "type": "array", "items": { "type": "object", "properties": { "number": { "type": "integer" }, "url": { "type": "string" } } } },
                      "expires_at": { "type": "string", "format": "date-time" },
                      "next": { "type": ["integer", "null"] }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var upload = QueryParameters.Get(p, "upload")!;
                var from = QueryParameters.GetInt(p, "from", 1);
                var limit = QueryParameters.GetInt(p, "limit", 100);
                var (platformRead, _, urlSeconds) = await PlatformAsync();
                if (!platformRead) return Unreadable("settings");
                UploadRecord? record;
                try { record = await UploadRecord.ReadAsync(objects, UploadRecord.KeyOf(tenant, upload)); }
                catch (ObjectStoreException) { return Unreadable("upload"); }
                if (record is null || record.Account != tenant || record.Kind != UploadRecord.ObjectKind || record.MultipartId is null || record.CompletedAt is not null)
                    return QueryResult.Missing("UPLOAD_NOT_FOUND", "No open multipart upload of this account with this id. request-upload opens one.");
                var total = (int)((record.Bytes + record.PartBytes - 1) / record.PartBytes);
                var expires = TimeSpan.FromSeconds(urlSeconds);
                var key = UploadRecord.StageKey(upload);
                var numbers = Enumerable.Range(from, Math.Max(0, Math.Min(limit, total - from + 1))).ToList();
                return QueryResult.Credential(new
                {
                    upload,
                    parts = numbers.Select(n => new { number = n, url = objects.PresignPart(key, record.MultipartId, n, expires, n < total ? record.PartBytes : record.Bytes - (total - 1) * record.PartBytes) }).ToArray(),
                    expires_at = DateTime.UtcNow + expires,
                    next = from + numbers.Count <= total ? (int?)(from + numbers.Count) : null
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-job-output",
            Version: "1.0",
            Description: "What an order's job left in its /output: state (none: it never started, or it failed where nothing could be packed: its node lost, stopping or restarted, or the container engine gone; pending: stored once its node has uploaded it; stored; failed, with reason; forgotten: deleted by forget-job-output, or by the platform once it expired, which reason says), the archive's bytes, while stored expires_at and expiry (when the platform deletes it, null kept until deleted, and whose value decides: own, account or platform, Windlet.Ui#248; set-expiry changes it), its files (path, bytes; files_truncated when the list was cut) and, once stored, archive, its name (output.tar, plain, or output.tar.gz from a node of an earlier release), a short-lived download url of the whole archive (GET it with curl, no credential: `curl -o <archive> '<url>'`) and url_expires_at. With path, one of the files it lists, it also answers file: that file's path, bytes and range, the bytes of the archive that are the file itself, read alone with the same url (`curl -r <range> -o <its name> '<url>'`, or a GET with the header Range: bytes=<range>); an empty file has no range and nothing to read. Read a run's small files this way (its losses, its scores, which checkpoint is best) and take one model file elsewhere without the whole archive. An output.tar.gz is read whole only: path on it, and a path it does not list, answer FILE_NOT_FOUND saying why; on an output not stored (pending, failed or forgotten) path answers its state alone, with no file. The listing is the node's own word. An output the node wrote to the account's own store (its storage.own_store, Windlet.Ui#288) answers store (url, the store, and key, where the archive is in it) and sha256, the archive's hash as the node reported it, and no url: the platform holds no key to that store, so it is read there with the team's own key, and with path, file's range is the bytes to read of that object; it has no expiry, the platform deletes nothing there, and get-storage does not list it; once forgotten (forget-job-output) it still names store and sha256, since the archive stays there. Parameters: order (its id), path (optional). ORDER_NOT_FOUND for an order that is not the account's.",
            ParametersSchema: """
                {
                  "description": "An order's output.",
                  "parameters": { "type": "object", "required": ["order"], "properties": { "order": { "type": "string", "maxLength": 64 }, "path": { "type": "string", "maxLength": 256, "description": "One of the files the output lists, to read alone." } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["order", "state", "bytes", "files", "files_truncated", "reason"],
                    "properties": {
                      "order": { "type": "string" },
                      "state": { "type": "string", "enum": ["none", "pending", "stored", "failed", "forgotten"] },
                      "bytes": { "type": ["integer", "null"] },
                      "files": { "type": "array", "items": { "type": "object", "properties": { "path": { "type": "string" }, "bytes": { "type": "integer" } } } },
                      "files_truncated": { "type": "boolean" },
                      "reason": { "type": ["string", "null"] },
                      "expires_at": { "type": ["string", "null"], "format": "date-time", "description": "While stored: when the platform deletes it; null keeps it until it is deleted" },
                      "expiry": { "type": ["string", "null"], "enum": ["own", "account", "platform", null], "description": "While stored: whose value decides, its own (run-job's KeepDays, set-expiry), the account's or the platform's storage.keep_days" },
                      "archive": { "type": "string", "enum": ["output.tar", "output.tar.gz"] },
                      "url": { "type": "string" },
                      "url_expires_at": { "type": "string", "format": "date-time" },
                      "store": { "type": "object", "description": "For an output in the account's own store (Windlet.Ui#288): url, the store, and key, where the archive is in it.", "properties": { "url": { "type": "string" }, "key": { "type": "string" } } },
                      "sha256": { "type": "string", "description": "With store: the archive's SHA-256 as the node reported it." },
                      "file": { "type": "object", "description": "With path: the file, and range, the bytes of the archive at url that are the file (first-last, inclusive), null for an empty file.", "properties": { "path": { "type": "string" }, "bytes": { "type": "integer" }, "range": { "type": ["string", "null"] } } },
                      "landed": { "type": "object", "description": "For an order that asked with Land: how many files of /land are stored so far, their bytes, and the prefix get-storage lists them under; for files its node wrote to the account's own store (Windlet.Ui#288), store instead of prefix: its url, and the prefix they are under in it, which the platform cannot read. They stand whatever the order's end.", "properties": { "count": { "type": "integer" }, "bytes": { "type": "integer" }, "prefix": { "type": "string" }, "store": { "type": "object", "properties": { "url": { "type": "string" }, "prefix": { "type": "string" } } } } }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var id = QueryParameters.Get(p, "order")!;
                var (read, order) = await market.TryGetOrderAsync(id);
                if (!read) return Unreadable("order");
                if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal)) return NoOrder(id);
                var stored = order.Output == OutputStates.Stored;
                var (platformRead, _, urlSeconds) = await PlatformAsync();
                if (stored && !platformRead) return Unreadable("settings");
                var expires = TimeSpan.FromSeconds(urlSeconds);
                var answer = new Dictionary<string, object?>
                {
                    ["order"] = order.Id,
                    ["state"] = order.Output,
                    ["bytes"] = order.Output is OutputStates.Stored or OutputStates.Forgotten ? order.OutputBytes : null,
                    ["files"] = stored ? order.OutputFiles.Select(f => new { path = f.Path, bytes = f.Bytes }).ToArray() : [],
                    ["files_truncated"] = stored && (order.OutputFilesTruncated || order.OutputFiles.Count < order.OutputFileCount),
                    ["reason"] = order.OutputState is OutputStates.Failed or OutputStates.Forgotten ? order.OutputReason : null
                };
                if (stored && order.OutputStore is not null)
                {
                    answer["expires_at"] = null;
                    answer["expiry"] = null;
                }
                else if (stored)
                {
                    if (await KeepOf(tenant) is not { } keep) return Unreadable("settings");
                    var (expiresAt, expiry) = StorageExpiry.OfOutput(order, keep);
                    answer["expires_at"] = expiresAt;
                    answer["expiry"] = expiry;
                }
                if (order.Land)
                    answer["landed"] = Views.LandedStoreOf(order) is { } landedIn
                        ? new { count = order.LandedCount, bytes = order.LandedBytes, store = landedIn }
                        : new { count = order.LandedCount, bytes = order.LandedBytes, prefix = $"{ObjectKeys.LandedPrefix}{order.Id}/" };
                var teamStore = order.OutputStore is { } kept && OwnStore.Parse(kept).Store is { } keptIn
                    ? new { url = keptIn.Url, key = keptIn.OutputKey(order.Id, order.OutputArchive ?? ObjectKeys.PlainArchiveName) }
                    : null;
                if (teamStore is not null)
                {
                    answer["store"] = teamStore;
                    answer["sha256"] = order.OutputSha256;
                }
                if (!stored) return QueryResult.Ok(answer);
                if (QueryParameters.Get(p, "path") is { } path)
                {
                    if (order.OutputFiles.FirstOrDefault(f => f.Path == path) is not { } file)
                        return QueryResult.Missing("FILE_NOT_FOUND", $"path: this output lists no file '{path}'. files names those it lists{(order.OutputFilesTruncated || order.OutputFiles.Count < order.OutputFileCount ? "; the list is cut, so a file past it is read in the whole archive" : "")}.");
                    if (file.Offset is not { } offset)
                        return QueryResult.Missing("FILE_NOT_FOUND", order.OutputArchive == ObjectKeys.PlainArchiveName
                            ? $"path: this output's listing does not say where '{path}' begins: download it whole with url and unpack '{path}' from it."
                            : $"path: this output is one {order.OutputArchive ?? ObjectKeys.ArchiveName}, stored before a file could be read alone: download it whole with url and unpack '{path}' from it.");
                    answer["file"] = new { path = file.Path, bytes = file.Bytes, range = file.Bytes > 0 ? $"{offset}-{offset + file.Bytes - 1}" : null };
                }
                answer["archive"] = order.OutputArchive ?? ObjectKeys.ArchiveName;
                if (teamStore is not null) return QueryResult.Ok(answer);
                answer["url"] = objects.PresignGet(ObjectKeys.OutputKey(order), expires);
                answer["url_expires_at"] = DateTime.UtcNow + expires;
                return QueryResult.Credential(answer);
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-order-results",
            Version: "1.0",
            Description: "An order's results, a Markdown write-up of what its run found (Windlet.Ui#271): markdown, and source, where it came from: set (by set-order-results, read first, with set_at) or run (the results.md its job left at the root of /output, read from its output.tar). Both null when the order has none, which is no error: results are optional. unread says why a results.md its run left is not read: over 256 KiB, an output.tar.gz stored before a file could be read alone, or not valid UTF-8; null otherwise. UNAVAILABLE when the store cannot be read: try again. A page shows the Markdown with no raw HTML, links only https, http and mailto, and images only of the same order's output by a relative path. Parameters: order (its id). ORDER_NOT_FOUND for an order that is not the account's.",
            ParametersSchema: """
                {
                  "description": "An order's results.",
                  "parameters": { "type": "object", "required": ["order"], "properties": { "order": { "type": "string", "maxLength": 64 } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["order", "source", "markdown", "set_at", "unread"],
                    "properties": {
                      "order": { "type": "string" },
                      "source": { "type": ["string", "null"], "enum": ["set", "run", null], "description": "set: by set-order-results; run: the results.md the job left; null: none" },
                      "markdown": { "type": ["string", "null"], "description": "The results, at most 256 KiB of UTF-8; null for none" },
                      "set_at": { "type": ["string", "null"], "format": "date-time", "description": "When they were set, for source set; null otherwise" },
                      "unread": { "type": ["string", "null"], "description": "Why a results.md the run left is not read; null when it is, or there is none" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var id = QueryParameters.Get(p, "order")!;
                var (read, order) = await market.TryGetOrderAsync(id);
                if (!read) return Unreadable("order");
                if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal)) return NoOrder(id);
                var key = ObjectKeys.ResultsKey(tenant, order.Id);
                try
                {
                    if (order.ResultsSetAt is { } setAt && await objects.GetAsync(key) is { } markdown)
                        return QueryResult.Ok(new { order = order.Id, source = "set", markdown, set_at = (DateTime?)setAt, unread = (string?)null });
                    var (text, unread) = await RunResultsAsync(order, objects);
                    return QueryResult.Ok(new { order = order.Id, source = text is null ? null : "run", markdown = text, set_at = (DateTime?)null, unread });
                }
                catch (ObjectStoreException) { return Unreadable("results"); }
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-models",
            Version: "1.0",
            Description: "The account's models, the newest stored first (Windlet.Ui#276): each a folder of its storage that directly holds a model's own file, by its prefix ending in /. Trained here (kind order): a folder of an order's stored output, orders/<order>/<folder>/, or orders/<order>/ for its root, holding adapter_config.json, config.json or the file one of get-templates' servers loads. Uploaded (kind upload): a folder under models/ holding one of those or a results.md. Each row: model, kind, order (null for an upload), name and named (own, given with name-model, or made: from its order, as get-storage names its files, with its folder after a · for one not at its output's root, or an upload's folder name), tags (tag-model and untag-model), stored_at (when it was stored, not trained: its output's, or its first model file's, its results.md's only for a folder holding none), expires_at and expiry as get-storage gives them, has_results (a results.md in its folder, or, for a model trained here, its order's results: set with set-order-results or the results.md at its output's root; get-model-results reads them) and files_truncated (its node's list of the output's files was cut, so a model past it is not listed). Nothing of a model is parsed: what a benchmark found is in its results. A model leaves the list when its output or files are deleted or expire, and its tags and name with it; an uploaded folder whose first model file is uploaded again is another model, with no tags and no name, while new results in it keep them. A model tagged " + Models.HiddenTag + " (tag-model) is hidden: left out unless tag=" + Models.HiddenTag + " is asked, which lists only the hidden ones; untag-model shows it again. Parameters: tag (only models with this tag, hidden ones only for tag=" + Models.HiddenTag + "), after (next of the page before), limit (1 to " + ModelsMost + ", default 50). next is null on the last page. tags: every tag a model of the account holds, sorted, whatever page or tag was asked, to filter by. cut: the account holds more than " + Models.OutputsMost + " stored outputs or " + Models.UploadsReadMost + " objects under models/, the most read at once, so a model past them is not listed.",
            ParametersSchema: """
                {
                  "description": "The account's models, the newest first.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "tag": { "type": "string", "maxLength": 32, "description": "Only models with this tag" },
                      "after": { "type": "string", "maxLength": 1200, "description": "next of the page before" },
                      "limit": { "type": "integer", "minimum": 1, "maximum": 200 }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["models", "next", "tags", "cut"],
                    "properties": {
                      "models": { "type": "array", "items": { "type": "object", "required": ["model", "kind", "order", "name", "named", "tags", "stored_at", "expires_at", "expiry", "has_results", "files_truncated"], "properties": {
                        "model": { "type": "string", "description": "Its folder, a prefix of the account's storage ending in /" },
                        "kind": { "type": "string", "enum": ["order", "upload"] },
                        "order": { "type": ["string", "null"], "description": "The order whose output holds it; null for an upload" },
                        "name": { "type": "string" },
                        "named": { "type": "string", "enum": ["own", "made"] },
                        "tags": { "type": "array", "items": { "type": "string" } },
                        "stored_at": { "type": "string", "format": "date-time" },
                        "expires_at": { "type": ["string", "null"], "format": "date-time", "description": "When the platform deletes it; null keeps it until it is deleted" },
                        "expiry": { "type": "string", "enum": ["own", "account", "platform"] },
                        "has_results": { "type": "boolean", "description": "get-model-results has a results.md to read, its own or its order's, or results set on its order" },
                        "files_truncated": { "type": "boolean", "description": "Its output's list of files was cut by its node" } } } },
                      "next": { "type": ["string", "null"], "description": "Send as after for the models that follow; null at the end" },
                      "tags": { "type": "array", "items": { "type": "string" }, "description": "Every tag a model of the account holds, sorted, whatever page or tag was asked" },
                      "cut": { "type": "boolean", "description": "The account holds more stored outputs or objects under models/ than are read at once, so a model past them is not listed" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 50);
                var tag = QueryParameters.Get(p, "tag");
                if (tag is not null && !Models.IsTag(tag)) return QueryResult.Error("INVALID_PARAMETER", $"tag: {Models.TagRule}.");
                var after = QueryParameters.Get(p, "after");
                if (after is not null && !Models.IsCursor(after)) return QueryResult.Error("INVALID_PARAMETER", "after: the next of the page before, as get-models gave it.");
                if (await KeepOf(tenant) is not { } keep) return Unreadable("settings");
                var (read, models, cut) = await Models.ListAsync(tenant, storage, keep, catalogue);
                if (!read) return Unreadable("storage");
                var rows = models.Where(m => Models.Shows(m, tag) && (after is null || Models.After(m, after))).Take(limit + 1).ToList();
                var page = rows.Take(limit).ToList();
                return QueryResult.Ok(new
                {
                    models = page.Select(m => new
                    {
                        model = m.Model, kind = m.Kind, order = m.Order, name = m.Name, named = m.Named, tags = m.Tags, stored_at = m.StoredAt,
                        expires_at = m.ExpiresAt, expiry = m.Expiry, has_results = m.HasResults, files_truncated = m.FilesTruncated
                    }).ToArray(),
                    next = rows.Count > limit ? Models.CursorOf(page[^1]) : null,
                    tags = models.SelectMany(m => m.Tags).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                    cut
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-model-results",
            Version: "1.0",
            Description: "A model's results (Windlet.Ui#276), a Markdown write-up of what it was found to do: the results.md in its folder, as get-models lists it. A model trained here in a folder of its output reads first a results.md uploaded into that folder (request-upload with Key orders/<order>/<folder>/results.md), then the one its run left there. With no results.md of its own it in a folder of its output reads its order's results, as get-order-results gives them, so results set on an order show on each of its models. markdown, and source: run (the results.md an order's job left in that folder of its output, read first for a model not at its root), set (results set on its order with set-order-results, with set_at, read before the run's at the root), order (the results.md the run left at its output's root, for a model in a folder of it) or upload (the results.md uploaded into the folder, read first). Both null when it has none, which is no error. unread says why a results.md is not read: over 256 KiB, an output.tar.gz stored before a file could be read alone, or not valid UTF-8, its order's for one read from its output's root. A page shows it as get-order-results' Markdown, its images by a relative path only of the model's own folder for run and upload (of its order's output, for a model trained here), of its order's output for set and order. Parameters: model (its prefix, as get-models gives it). MODEL_NOT_FOUND for a prefix that is none of the account's models.",
            ParametersSchema: """
                {
                  "description": "A model's results.",
                  "parameters": { "type": "object", "required": ["model"], "properties": { "model": { "type": "string", "maxLength": 1100 } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["model", "source", "markdown", "set_at", "unread"],
                    "properties": {
                      "model": { "type": "string" },
                      "source": { "type": ["string", "null"], "enum": ["set", "run", "order", "upload", null] },
                      "markdown": { "type": ["string", "null"], "description": "The results, at most 256 KiB of UTF-8; null for none" },
                      "set_at": { "type": ["string", "null"], "format": "date-time", "description": "When they were set, for source set; null otherwise" },
                      "unread": { "type": ["string", "null"], "description": "Why a results.md is not read; null when it is, or there is none" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var prefix = QueryParameters.Get(p, "model");
                if (!Models.IsModel(prefix)) return QueryResult.Error("INVALID_PARAMETER", "model: a model's prefix as get-models lists it, ending in /, such as orders/<order>/peft-epoch-1/ or models/team/x/.");
                if (await KeepOf(tenant) is not { } keep) return Unreadable("settings");
                var (read, model, cut) = await Models.FindAsync(tenant, prefix!, storage, keep, catalogue);
                if (!read) return Unreadable("storage");
                if (model is null) return QueryResult.Missing("MODEL_NOT_FOUND", Models.NoModel(prefix!, cut) is var none ? char.ToUpperInvariant(none[0]) + none[1..] : null);
                try
                {
                    if (model.Kind == Models.Upload)
                    {
                        var (objectRead, file) = await storage.TryGetObjectAsync(tenant, model.Model + ObjectKeys.ResultsName);
                        if (!objectRead) return Unreadable("storage");
                        var (uploaded, why) = await UploadResultsAsync(tenant, file, objects);
                        return QueryResult.Ok(new { model = model.Model, source = uploaded is null ? null : "upload", markdown = uploaded, set_at = (DateTime?)null, unread = why });
                    }
                    var (orderRead, order) = await market.TryGetOrderAsync(model.Order!);
                    if (!orderRead) return Unreadable("order");
                    if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal)) return QueryResult.Missing("MODEL_NOT_FOUND", $"The account holds no model {prefix}. get-models lists them.");
                    if (model.Folder.Length > 0)
                    {
                        var (uploadRead, upload) = await storage.TryGetObjectAsync(tenant, model.Model + ObjectKeys.ResultsName);
                        if (!uploadRead) return Unreadable("storage");
                        if (await UploadResultsAsync(tenant, upload, objects) is var (uploaded, why) && (uploaded is not null || why is not null))
                            return QueryResult.Ok(new { model = model.Model, source = uploaded is null ? null : "upload", markdown = uploaded, set_at = (DateTime?)null, unread = why });
                    }
                    if (model.Folder.Length > 0 && await RunResultsAsync(order, objects, model.Folder) is var (own, ownUnread) && (own is not null || ownUnread is not null))
                        return QueryResult.Ok(new { model = model.Model, source = own is null ? null : "run", markdown = own, set_at = (DateTime?)null, unread = ownUnread });
                    if (order.ResultsSetAt is { } setAt && await objects.GetAsync(ObjectKeys.ResultsKey(tenant, order.Id)) is { } set)
                        return QueryResult.Ok(new { model = model.Model, source = "set", markdown = set, set_at = (DateTime?)setAt, unread = (string?)null });
                    var (text, unread) = await RunResultsAsync(order, objects);
                    if (model.Folder.Length > 0 && unread is not null) unread = "its order's " + unread["its ".Length..];
                    return QueryResult.Ok(new { model = model.Model, source = text is null ? null : model.Folder.Length == 0 ? "run" : "order", markdown = text, set_at = (DateTime?)null, unread });
                }
                catch (ObjectStoreException) { return Unreadable("results"); }
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-job-inputs",
            Version: "1.0",
            Description: "For a node: the inputs of an order placed on it and not started, each as a list entry with its key (the path under /input), its bytes (as the order recorded them; null for a file in the account's own store, whose size the platform does not know), a url to GET it (it works for storage.url_seconds, from this answer), or, for an input in the account's own store (Windlet.Ui#288), no url and store {url, key}, the store and the object the node reads with the store's key on the machine, and unpack, true for an earlier order's archive, which is unpacked into /input/orders/<order>/ as it downloads. Served no-store, never written to a log. Ask again for later fetches. ORDER_NOT_FOUND for an order not placed on this node or already started.",
            ParametersSchema: """
                {
                  "description": "The inputs of an order placed on this node.",
                  "parameters": { "type": "object", "required": ["order"], "properties": { "order": { "type": "string", "maxLength": 64 } }, "additionalProperties": false },
                  "response": { "type": "array", "items": { "type": "object", "properties": {
                    "key": { "type": "string" }, "bytes": { "type": ["integer", "null"] }, "url": { "type": "string" }, "store": { "type": "object", "properties": { "url": { "type": "string" }, "key": { "type": "string" } } }, "unpack": { "type": "boolean" } } } }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var node = p.GetValueOrDefault(QueryEndpoint.NodeParameter);
                var id = QueryParameters.Get(p, "order");
                if (node is null || id is null) return QueryResult.Missing("ORDER_NOT_FOUND", "No order of that id is placed on this node.");
                (bool Read, Order? Order) found = (false, null);
                await Settle.UntilAsync(async () => (found = await market.TryGetOrderAsync(id)) is (true, { IsLive: true } placed) && placed.Node == node && placed.NodeTenantId == tenant, RegistryQueries.Placed);
                var (read, order) = found;
                if (!read) return Unreadable("order");
                if (order is not { IsLive: true } || order.Node != node || order.NodeTenantId != tenant || order.StartedAt is not null)
                    return QueryResult.Missing("ORDER_NOT_FOUND", "No live order of that id is placed on this node and not started: read the order's events again.");
                var (platformRead, _, urlSeconds) = await PlatformAsync();
                if (!platformRead) return Unreadable("settings");
                var expires = TimeSpan.FromSeconds(urlSeconds);
                return QueryResult.Credential(order.ResolvedInputs.Select(i => i.Store is { } own && OwnStore.Parse(own).Store is { } store
                    ? (object)new
                    {
                        key = i.Key,
                        bytes = ObjectKeys.IsOrderKey(i.Key) ? (long?)i.Bytes : null,
                        store = new { url = store.Url, key = store.InputKey(i.Key) },
                        unpack = ObjectKeys.IsOrderKey(i.Key)
                    }
                    : new
                    {
                        key = i.Key,
                        bytes = (long?)i.Bytes,
                        url = objects.PresignGet(ObjectKeys.Stored(order.AccountId, i.Key), expires),
                        unpack = ObjectKeys.IsOrderKey(i.Key)
                    }).ToArray());
            },
            Scope: QueryLanes.Node));

        endpoint.Register(new QueryRegistration(
            Schema: "get-job-output-part",
            Version: "1.0",
            Description: "For a node: the presigned PUT of one part of an order's output upload (begin-job-output opened it). Ask part by part as the archive streams, when the next part is due, never ahead; keep the ETag header each PUT answers for complete-job-output. The URL works for storage.url_seconds and is never refreshed mid-part. Parameters: order, part (1 to 10000). ORDER_NOT_FOUND for an order not placed on this node or with no open upload.",
            ParametersSchema: """
                {
                  "description": "One part of an order's output upload.",
                  "parameters": {
                    "type": "object",
                    "required": ["order", "part"],
                    "properties": { "order": { "type": "string", "maxLength": 64 }, "part": { "type": "integer", "minimum": 1, "maximum": 10000 } },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["part", "url", "expires_at"],
                    "properties": { "part": { "type": "integer" }, "url": { "type": "string" }, "expires_at": { "type": "string", "format": "date-time" } }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var node = p.GetValueOrDefault(QueryEndpoint.NodeParameter);
                var id = QueryParameters.Get(p, "order");
                var part = QueryParameters.GetInt(p, "part", 0);
                if (node is null || id is null) return QueryResult.Missing("ORDER_NOT_FOUND", "No order of that id is placed on this node.");
                var (read, order) = await market.TryGetOrderAsync(id);
                if (!read) return Unreadable("order");
                if (order is null || order.Node != node || order.NodeTenantId != tenant || order.Output != OutputStates.Pending)
                    return QueryResult.Missing("ORDER_NOT_FOUND", "No order of that id is placed on this node with its output pending.");
                var (platformRead, _, urlSeconds) = await PlatformAsync();
                if (!platformRead) return Unreadable("settings");
                UploadRecord? record;
                try { record = await UploadRecord.ReadAsync(objects, UploadRecord.KeyOfOutput(order.AccountId, order.Id)); }
                catch (ObjectStoreException) { return Unreadable("upload"); }
                if (record is not { MultipartId: { } multipart, CompletedAt: null } || record.Kind != UploadRecord.OutputKind)
                    return QueryResult.Missing("ORDER_NOT_FOUND", "No output upload is open for this order: begin-job-output opens one.");
                var expires = TimeSpan.FromSeconds(urlSeconds);
                return QueryResult.Credential(new { part, url = objects.PresignPart(ObjectKeys.Stored(record.Account, record.Key), multipart, part, expires), expires_at = DateTime.UtcNow + expires });
            },
            Scope: QueryLanes.Node));
    }
}
