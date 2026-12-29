using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// One platform setting the edge knows: what it governs, its unit, its default until an administrator sets it, and its bounds. A setting
/// that holds a list of exact host names rather than a number has its default in <paramref name="DefaultSites"/>, one that holds a single
/// name in <paramref name="DefaultText"/>, and neither has numeric bounds.
/// </summary>
public sealed partial record PlatformSettingDefinition(string Name, string Label, string Unit, long Default, long Minimum, long Maximum, string Description, string? DefaultSites = null, string? DefaultText = null)
{
    public bool IsSites => DefaultSites is not null;
    public bool IsText => DefaultText is not null;

    /// <summary>The group this setting is read in: its name's first part says it, and the registry's quota goes with storage's.</summary>
    public string Category => Name[..Name.IndexOf('.')] switch
    {
        "registry" or "storage" => "Storage",
        "funding" => "Funding",
        "console" => "Console",
        "jobs" => "Jobs",
        "market" => "Market",
        _ => "General"
    };

    /// <summary>The name this setting holds: the one an administrator set, when it is one this setting takes, else the default.</summary>
    public string TextOf(PlatformSetting? set) => set?.Value is { } held && TextName().IsMatch(held) ? held : DefaultText!;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._:-]{0,63}\z")]
    private static partial Regex TextName();

    /// <summary>The value as text, the way Accounting records it, or the refusal naming Value and the bounds.</summary>
    public (string? Value, string? Refusal) Canonical(JsonNode? value)
    {
        if (IsSites) return PlatformSettings.CanonicalSites(value);
        if (IsText)
            return value is JsonValue named && named.TryGetValue<string>(out var name) && TextName().IsMatch(name.Trim())
                ? (name.Trim(), null)
                : (null, $"Value must be one name of at most 64 lowercase letters, digits, dots, colons or hyphens for {Name}, such as {DefaultText}.");
        var text = value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.ToJsonString(),
            JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
            _ => null
        };
        var bounds = $"between {Minimum} and {Maximum} {Unit} for {Name} ({PlatformSettings.Show(this, Minimum)} to {PlatformSettings.Show(this, Maximum)})";
        if (text is null || !WholeNumber().IsMatch(text))
            return (null, $"Value must be a whole number of {Unit}, as digits or a JSON integer, {bounds}.");
        if (!long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) || number < Minimum || number > Maximum)
            return (null, $"Value must be {bounds}.");
        return (number.ToString(CultureInfo.InvariantCulture), null);
    }

    [GeneratedRegex(@"^-?[0-9]+\z")]
    private static partial Regex WholeNumber();

    /// <summary>The value this setting holds: the one an administrator set, when it is one this catalogue takes, else the default.</summary>
    public long ValueOf(PlatformSetting? set) =>
        set is not null && long.TryParse(set.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= Minimum && v <= Maximum ? v : Default;
}

/// <summary>
/// The platform's settings (Windlet.Ui#47): what the platform allows every account, set by an administrator on the
/// admin lane (<c>set-platform-setting</c>) and read there (<c>get-platform-settings</c>), in place of configuration. Each is a
/// fact on Windlet.Accounting's platform stream; this catalogue is what each one means, its bounds and the value it holds
/// until set. A new setting is one entry here and its name in set-platform-setting's Name enum (a test holds the two equal).
/// </summary>
public static partial class PlatformSettings
{
    private const long GiB = 1024L * 1024 * 1024;

    public const string RegistryQuotaBytes = "registry.quota_bytes";
    public const string StorageQuotaBytes = "storage.quota_bytes";
    public const string StorageUrlSeconds = "storage.url_seconds";
    public const string StorageOutputSeconds = "storage.output_seconds";
    public const string StorageInputSeconds = "storage.input_seconds";
    public const string StorageMaxOpenUploads = "storage.max_open_uploads";
    public const string StorageKeepDays = "storage.keep_days";
    public const string FundingMinTopUp = "funding.min_top_up";
    public const string FundingMaxTopUp = "funding.max_top_up";
    public const string JobsAllowedSites = "jobs.allowed_sites";
    public const string JobsRelayGibPerOrder = "jobs.relay_gib_per_order";
    public const string JobsLandedPerOrder = "jobs.landed_per_order";
    public const string JobsOrderTokenSeconds = "jobs.order_token_seconds";
    public const string JobsTrainingDays = "jobs.training_days";
    public const string JobsMaxTemplates = "jobs.max_templates";
    public const string MarketIdleNodeSeconds = "market.idle_node_seconds";
    public const string MarketQueueWaitSeconds = "market.queue_wait_seconds";
    public const string MarketMenuStepBytes = "market.menu_step_bytes";
    public const string MarketOwnDiskBytes = "market.own_disk_bytes";
    public const string MarketOwnJobMemoryBytes = "market.own_job_memory_bytes";
    public const string ConsoleModel = "console.model";
    public const string ConsoleTurnsPerDay = "console.turns_per_day";
    /// <summary>What set-account-setting takes as Value to end an account's own value, so the account holds the platform's again.</summary>
    public const string NoOverride = "default";

    /// <summary>What a job that asks for a network reaches until an administrator sets otherwise (Windlet.Ui#104): the exact hosts measured for pip, Hugging Face and Ollama, no storage provider's wildcard.</summary>
    public const string DefaultSites = "pypi.org,files.pythonhosted.org,huggingface.co,us.aws.cdn.hf.co,cas-server.xethub.hf.co,registry.ollama.ai,ollama.com,dd20bb891979d25aebc8bec07b2b3bbc.r2.cloudflarestorage.com";
    public const int MostSites = 64;
    private const int MostSitesLength = 4096;

    private const string Millionths = "millionths";
    /// <summary>The most one charge can hold at the payment provider, 999999.99, in millionths: past it the page could not open.</summary>
    private const long MostOneCharge = 999_999_990_000;

    /// <summary>Told with a setting one account can hold its own value of, so whoever moves the platform's knows it moves not every account.</summary>
    public const string OwnValueHeld = "One account can hold its own value of it, given with set-account-setting and read with get-account-settings: that account keeps it whatever the platform's becomes (Windlet.Ui#47).";

    public static readonly IReadOnlyList<PlatformSettingDefinition> All =
    [
        new(RegistryQuotaBytes, "Registry quota per account", "bytes", 50 * GiB, GiB, 10 * 1024 * GiB,
            "What each account may keep in the platform's image registry, its images' layers counted once each; get-registry states it to the account. Not enforced yet: what an account keeps is not measured, so no push is refused for it."),
        new(StorageQuotaBytes, "Storage quota per account", "bytes", 50 * GiB, GiB, 10 * 1024 * GiB,
            "What each account may keep in the platform's object storage: the objects it uploaded and the outputs of its orders, counted from their facts. An output is always stored, so a run's result is never lost; over the quota the account is refused new uploads and new orders by name until it deletes enough. get-storage states it to the account."),
        new(StorageUrlSeconds, "Storage URL lifetime", "seconds", 900, 60, 86400,
            "How long every presigned URL the platform gives works: an upload's, a download's and a node's."),
        new(StorageOutputSeconds, "Output upload window", "seconds", 7200, 60, 604800,
            "How long a node has after its run ends to upload the order's output; market-pm fails an output still pending past it."),
        new(StorageInputSeconds, "Input fetch window", "seconds", 3600, 60, 86400,
            "How long a node has, once an order is placed on it, to fetch its inputs and start it; market-pm fails a placed order not started past it."),
        new(StorageMaxOpenUploads, "Open uploads per account", "uploads", 100, 1, 10000,
            "How many uploads an account may have open (requested, not completed or aborted) at once; each reserves its declared bytes of the account's quota until it is completed, aborted or swept after 24 hours. It also bounds, per order, the files a node has begun and not completed landing in an account's own store (storage.own_store, Windlet.Ui#288), which reserve no quota and are swept the same way."),
        new(StorageKeepDays, "How long storage is kept", "days", 0, 0, 3650,
            "How long what an account stores is kept, from when each item was stored: the objects it uploaded, the files its orders landed and its orders' outputs (Windlet.Ui#248). Past it the platform deletes the item, which stops counting toward the quota; an output so deleted reads forgotten, with a reason saying it expired. 0 keeps everything until it is deleted. An item's own value (run-job's or request-upload's KeepDays, or set-expiry) wins over this, and an account's own value too. A new value holds at once for what is stored already, so a smaller one lets older items go in the next sweep. get-storage, get-job-output and get-orders say when each item expires."),
        new(FundingMinTopUp, "Smallest top-up", Millionths, 5_000_000, 500_000, MostOneCharge,
            "The least start-top-up opens a payment page for, before tax, in millionths of the menu's currency (5000000 is 5.00), a whole cent and never above the largest top-up; less is refused naming the bounds."),
        new(FundingMaxTopUp, "Largest top-up", Millionths, 1_000_000_000, 500_000, MostOneCharge,
            "The most start-top-up opens a payment page for, before tax, in millionths of the menu's currency (1000000000 is 1000.00), a whole cent and never below the smallest top-up; more is refused naming the bounds."),
        new(ConsoleModel, "Console model", "name", 0, 0, 0,
            "The model the Console runs on, for every person, on the platform's key and on a person's own. A name the provider does not know stops every turn with an error until it is set again.",
            DefaultText: "gpt-5.6-luna"),
        new(ConsoleTurnsPerDay, "Console turns per person per day", "turns", 100, 1, 100000,
            "How many turns of the Console one person starts in a day, whichever key pays for them."),
        new(JobsLandedPerOrder, "Files a job may land", "files", 1000, 1, 100_000,
            "How many files of /land one order may store: each is a fact on the order's stream, so a stream stays small. Past it a file stays on the order's disk and the job's logs say why."),
        new(JobsAllowedSites, "Sites a job may reach", "hosts", 0, 0, 0,
            "The sites an order with Network sites may download from over https, as exact host names separated by commas, read when the order is taken: an order already taken keeps its list. No wildcard, address, scheme, port or path, so this can never say the open internet; each host must not resolve to a private address, which the node refuses whatever this says.", DefaultSites),
        new(JobsRelayGibPerOrder, "Traffic an order's port may carry", "GiB", 100, 1, 1024 * 1024,
            "How much one order's port may carry through the gateway, both directions counted, read when the gateway routes a request: past it, its requests are refused in words, and one open is cut. The gateway counts afresh when it restarts, so this is a guard and not a meter. Not priced yet: the gateway's logs say what orders carry, so a price can be set from real figures.", null),
        new(JobsOrderTokenSeconds, "How long an order token lasts", "seconds", 300, 60, 3600,
            "How long a token issue-order-token answers reaches its order's port, read when it is issued: a token already issued keeps its own expiry. Nothing ends a token before then but its order ending, so this is how long a server that should no longer reach the port still can; an hour at most."),
        new(JobsMaxTemplates, "Templates an account keeps", "templates", 50, 1, 200,
            "The most training templates of its own an account, a person's or a workspace's, keeps (save-template, windlet-io/Windlet.Ui#24): at the limit a new name is refused, naming this setting, while saving over a name it holds and remove-template still go through. Lowering it removes nothing an account already holds. Applies to the next save."),
        new(JobsTrainingDays, "How long training lines are kept", "days", 365, 7, 3650,
            "How long a job's training lines (windlet-training/1) are kept from when they are written, long after its logs: get-job-training and the order page's Training tab read them and say until when (kept_until). kept_until reads a new value at once; the store takes it, for what it already keeps too, from the next training line or end of run any job sends. From then a smaller value lets older lines go, for good, and a larger one keeps longer what is still there: it brings nothing back."),
        new(MarketIdleNodeSeconds, "Idle node notice", "seconds", 1800, 0, 604800,
            "How long a node may be open and up with no order placed on it before the market says it is idle (Windlet.Ui#204): get-nodes and get-node then give its idle_since, and its account's stream tells NodeChanged (event NodeIdled), once for the stretch, until an order is placed on it (NodeIdleEnded) or it is closed, retired or lost, each told as its own change. A rented machine left on is charged by its provider all that time. 0: no node is ever said idle. A node already said idle stays so until its stretch ends."),
        new(MarketQueueWaitSeconds, "Queue wait", "seconds", 86400, 60, 604800,
            "How long an order waits for a card before it ends unplaced, failed no-node-in-time at no charge (Windlet.Ui#278): counted from when it was queued, or queued again after a node gave it back. Apart from run-job's DeadlineSeconds, which bounds the run only, from when it starts, so work queued behind a long run on the same card waits for it. get-order's gives_up_at says when a queued order stops waiting; stop-job ends a wait sooner."),
        new(MarketMenuStepBytes, "Menu step", "bytes", 5 * GiB, 0, 100 * GiB,
            "The step a node's free disk moves by before its readings read the menu again for its account's stream (Menu): a figure that hovers within a step reads nothing again. 0: every move reads it. get-menu tells the exact figures whatever this says. Applies to the streams from the next readings."),
        new(MarketOwnDiskBytes, "Own card disk", "bytes", 50 * GiB, GiB, 10240 * GiB,
            "The disk an order by one of the account's own cards (run-job's Model, Windlet.Ui#171) takes when it names no DiskBytes, and the disk get-menu's own_models states and counts its free cards by (Windlet.Ui#181). A freshly onboarded machine should hold it free. An order names less, or more up to get-menu's max_disk_bytes, with DiskBytes. Keep it at most max_disk_bytes: above it, an order that names no DiskBytes is refused, naming this setting. Applies to get-menu and to orders taken from the next read; an order taken keeps its disk."),
        new(MarketOwnJobMemoryBytes, "Own card job memory", "bytes", 4 * GiB, GiB, 1024 * GiB,
            "The host memory a job of an order by one of the account's own cards (run-job's Model) holds of its node's job memory when the order names no JobMemoryBytes (Windlet.Ui#185): the order records it, its node gives the job that much, and placement and get-menu's own_models count it against what the node's jobs share, so a node whose job memory is taken waits instead of failing the job. The default is what a node gives a job whose order names none. onboard-node's needs count it for the account's own cards. Applies to get-menu and to orders taken from the next read; an order taken keeps its memory."),
    ];

    /// <summary>
    /// The platform settings an administrator may give one account its own value of (Windlet.Ui#47 decision 8), with
    /// set-account-setting: the registry quota first. The account holds the platform's value until then, and reads its own where the
    /// setting applies (get-registry), never setting it.
    /// </summary>
    public static IReadOnlyList<PlatformSettingDefinition> AccountOwn => [Find(RegistryQuotaBytes)!, Find(StorageKeepDays)!];

    public static PlatformSettingDefinition? FindAccountOwn(string? name) => AccountOwn.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    /// <summary>An account's own value of a setting: what an administrator gave it, when that is one the setting takes; null while it holds the platform's.</summary>
    public static long? OwnValue(PlatformSettingDefinition definition, IReadOnlyList<PlatformSetting> own) =>
        own.FirstOrDefault(s => s.Name == definition.Name) is { } held && long.TryParse(held.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v >= definition.Minimum && v <= definition.Maximum ? v : null;

    /// <summary>What a setting holds for one account: its own value, or else the platform's.</summary>
    public static long ValueFor(PlatformSettingDefinition definition, IReadOnlyList<PlatformSetting> platform, IReadOnlyList<PlatformSetting> own) =>
        OwnValue(definition, own) ?? definition.ValueOf(platform.FirstOrDefault(s => s.Name == definition.Name));

    /// <summary>The sites a job may reach as the platform's settings hold them.</summary>
    public static IReadOnlyList<string> Sites(IReadOnlyList<PlatformSetting> set) =>
        (set.FirstOrDefault(s => s.Name == JobsAllowedSites)?.Value ?? DefaultSites).Split(',');

    /// <summary>A list of sites as Accounting records it, lowercase and each once, or the refusal naming Value and what a site is.</summary>
    public static (string? Value, string? Refusal) CanonicalSites(JsonNode? value)
    {
        const string shape = "Value must be the sites a job may reach, as exact host names separated by commas, such as pypi.org,huggingface.co";
        if (value is not JsonValue text || !text.TryGetValue<string>(out var list)) return (null, $"{shape}.");
        var sites = list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(s => s.ToLowerInvariant()).Distinct().ToList();
        if (sites.Count == 0) return (null, $"{shape}: at least one.");
        if (sites.Count > MostSites) return (null, $"{shape}: at most {MostSites}, and this names {sites.Count}.");
        if (sites.FirstOrDefault(s => !SiteShape().IsMatch(s) || ImageRegistry.IsLocal(s)) is { } refused)
            return (null, $"{shape}: {refused} is not one. No wildcard, address, scheme, port or path, and the open internet is not a value of this setting.");
        var canonical = string.Join(',', sites);
        return canonical.Length > MostSitesLength ? (null, $"{shape}: at most {MostSitesLength} characters in all.") : (canonical, null);
    }

    [GeneratedRegex(@"^(?=.{1,253}\z)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex SiteShape();

    public static string Text(IReadOnlyList<PlatformSetting> set, string name) =>
        Find(name)!.TextOf(set.FirstOrDefault(s => s.Name == name));

    public static long Value(IReadOnlyList<PlatformSetting> set, string name) =>
        Find(name)!.ValueOf(set.FirstOrDefault(s => s.Name == name));

    public static PlatformSettingDefinition? Find(string? name) => All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));

    public static string Show(PlatformSettingDefinition definition, long value) =>
        definition.Unit == "bytes" && value % GiB == 0 ? $"{value / GiB} GiB"
        : $"{value} {definition.Unit}";
}
