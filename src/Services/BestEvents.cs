using System.Text.Json.Nodes;

namespace Windlet.Services;

/// <summary>The BEST events Windlet serves on an account's stream: the facts of its orders, as a node tells them, and of its nodes.</summary>
public static class BestEvents
{
    /// <summary>The platform's own facts come from the service the manifest names; a node's facts keep the node's source.</summary>
    public const string Source = "io.windlet.platform";

    /// <summary>A change to the account itself, told on its own stream alone (Windlet.Ui#136): never on the admin feed.</summary>
    public const string AccountChanged = "AccountChanged";

    /// <summary>A change to one of the account's nodes but its state, told on the account's stream alone (Windlet.Ui#136): the admin feed has NodeRegistered and NodeStatusChanged.</summary>
    public const string NodeChanged = "NodeChanged";

    /// <summary>A change to a workspace's people, told on the workspace's stream and those of whom it concerns (Windlet.Ui#136): never on the admin feed.</summary>
    public const string WorkspaceChanged = "WorkspaceChanged";

    /// <summary>An order's fold that tells no fact of its own (its inputs resolved, its output's list grown), told on the ordering account's stream alone (Windlet.Ui#136).</summary>
    public const string OrderChanged = "OrderChanged";

    /// <summary>An agent's registration decided or claimed, told on the deciding account's stream alone (Windlet.Ui#136): never its id nor its code.</summary>
    public const string RegistrationChanged = "RegistrationChanged";

    /// <summary>An object of the account's storage stored or deleted, told on its stream alone (Windlet.Ui#136): never the object's key.</summary>
    public const string StorageChanged = "StorageChanged";

    /// <summary>A workspace's memory recorded, forgotten or refused (Windlet.Ui#277), told on the workspace's stream alone: ids, its status, a refusal's field and reason, never its content.</summary>
    public const string MemoryChanged = "MemoryChanged";

    /// <summary>What a stream may carry; a <c>?type=</c> filter names some of these.</summary>
    public static readonly string[] Types =
    [
        "JobQueued", "JobPlaced", "ImagePulling", "ImagePulled", "JobStarted", "JobListening", "JobFinished", "JobFailed", "JobStopped", "JobStopping",
        "RunMetered", "NodeStateChanged", NodeChanged, AccountChanged, WorkspaceChanged, OrderChanged, RegistrationChanged, StorageChanged, MemoryChanged, "CashGranted", "CashBought", "CashTakenBack", "CashRestored", "CashDrawn", "FeedbackSubmitted", "SupportReplyPosted", LiveTelemetry.MenuType, LiveTelemetry.FetchingType, LiveTelemetry.PullProgressType, LiveTelemetry.StartingType, LiveTelemetry.WaitingType, LiveTelemetry.OrderReadingsType, LiveTelemetry.ReadingsType, LiveTelemetry.WorkspacesType, LiveTelemetry.OrderLogsType, LiveTelemetry.KeyUsedType
    ];

    /// <summary>What the admin feed may carry: the account stream's facts, with the platform's node registrations, the lifecycle of the nodes and its settings.</summary>
    public static readonly string[] AdminTypes = [.. Types.Where(t => t is not (AccountChanged or NodeChanged or WorkspaceChanged or OrderChanged or RegistrationChanged or StorageChanged or MemoryChanged or LiveTelemetry.OrderReadingsType or LiveTelemetry.WaitingType or LiveTelemetry.OrderLogsType or LiveTelemetry.KeyUsedType or LiveTelemetry.WorkspacesType)), "NodeRegistered", "NodeStatusChanged", "PlatformSettingSet", "AccountPriceSet", "AccountSettingSet", "AdminKeyIssued", "AdminKeyRevoked", "AdminRegistrationChanged", LiveTelemetry.PlatformLogsType, "SupportReplyEmailed", "SupportReplyEmailRejected", "SupportThreadClosed"];

    public const string Described =
        "JobQueued (an order was taken: what it asked, own for an order by one of the account's own cards, its image and receipt; again, with attempt 2 or 3 and the reason, when its node failed it before it started and the market places it on another node), JobPlaced (it went to a node: the node, the device, what to run, and the offer and model it runs as, own and its card's model), ImagePulling (its node began to pull its image, or found it held already: told once, and PullProgress tells how far a pull is) and ImagePulled (the node has it, pulled or held already), " +
        "JobStarted (the job runs: its receipt), JobListening (an order with a Port first answers on it: job, order, port, endpoint, the address to call), JobFinished (exit_code), JobFailed (reason), JobStopped (stopped by its client, or past its deadline), " +
        "JobStopping (the platform asks a node to stop a job), RunMetered (an order's end, metered: order, seconds it ran, billed_seconds, cost and currency, cause: job, client or node; node means its node ended it after its start, so nothing was billed), NodeStateChanged (a node of the account came up or was lost: node, state), NodeChanged (one of its nodes changed but its state: node, its name, and event, the change's name without its version: NodeRegistered, NodeKeyReplaced, NodeKeyRevoked, NodeOnboardingStarted, NodeOnboarded, NodeOpened, NodeClosed, NodeRetired, NodeSettingSet, NodeIdled (the node has been open and up with nothing placed on it for longer than the platform allows: get-node gives its idle_since) or NodeIdleEnded (an order was placed on it) (read get-node-settings again), never its key; or, on a node of another account's order, that order's moving on it: JobPlaced, NodeFactReported, JobStopping, JobFailed, JobStopped or JobRequeued, never the order; get-node with that node reads it again, get-nodes the list), OrderChanged (an order changed with no fact of its own: order, and event, InputsResolved, OutputListed, OutputKeepSet or NodeFactReported; get-order with that order reads it again), RegistrationChanged (an agent's registration was decided or its key taken: status, approved, denied or claimed, agent, the label it gave itself, and event; never its id nor its code; get-account lists the key it took by that label), StorageChanged (an object was stored or deleted, or an object's or an output's own expiry set: event, ObjectStored, ObjectDeleted, ObjectKeepSet or OutputKeepSet, never its key; get-storage reads it again), AccountChanged (the account itself changed: event, the change's name without its version, never its data; read again what it moved: get-account for IndividualOnboarded, BillingIdentitySet, ApiKeyGenerated, ApiKeyRevoked, WorkspaceOnboarded or WorkspaceHandedOver; AccountClosed or TenantForgotten end the account, its keys and its stream with it, so there is nothing to read; get-settings and get-registry for TenantSettingSet (the account's own settings, its own registry quota, and its storage.keep_days, which moves what get-storage says expires), get-model-keys for ModelProviderKeySet or ModelProviderKeyCleared), WorkspaceChanged (a workspace's people moved: workspace, its id, and event, the change's name without its version: WorkspaceOnboarded, MemberInvited, MemberJoined, InvitationDeclined, InvitationCancelled, InvitationEmailed, InvitationEmailRejected, MemberRemoved, MemberLeft, WorkspaceHandedOver or WorkspaceClosed, never an email; told on the workspace's stream, where list-workspace-members reads it again on the workspace's route, and on the own account's stream of each person it concerns and of the account an invitation is for, where list-workspaces and list-invitations read it again on that account's route), CashGranted (an administrator gave the account cash: grant_id, amount and balance in whole millionths of get-cash's currency, reason), CashBought (a payment was confirmed, correlated by start-top-up's payment_ref: payment_ref, amount before tax, currency, balance, kind, bought_by, customer_ref, invoice_ref), CashTakenBack (a refund or a dispute took cash back, correlated by its ref: ref, payment_ref, amount, balance, which can be below zero, reason), CashRestored (a dispute was won or a refund failed: ref, amount, balance, reason), CashDrawn (an order that ended drew what it was billed, correlated by its RunMetered: ref, the order, kind, amount, currency, balance, which can be below zero), MemoryChanged (on a workspace's stream, Windlet.Ui#277: a memory recorded with remember, forgotten, or refused: event, MemoryRemembered, MemoryForgotten or MemoryRefused, memory_id, issue, status, and a refusal's field and reason; never its content, which recall-memories reads), FeedbackSubmitted (a message from the account landed on its support thread: message_id, author) and SupportReplyPosted (Windlet answered on it: message_id, author; get-support-thread reads the words, never told here), and on the stream " + LiveTelemetry.MenuDescribed + ", " + LiveTelemetry.FetchingDescribed + ", " + LiveTelemetry.PullProgressDescribed + ", " + LiveTelemetry.StartingDescribed + ", " + LiveTelemetry.WaitingDescribed + ", " + LiveTelemetry.OrderReadingsDescribed + ", " + LiveTelemetry.NodeReadingsDescribed + ", " + LiveTelemetry.OrderLogsDescribed + ", " + LiveTelemetry.KeyUsedDescribed + ", " + LiveTelemetry.WorkspacesDescribed;

    public const string AdminDescribed =
        "every order's facts across accounts (as an account's stream tells them, with the ordering account and the node's id, never the args), NodeStateChanged (a node came up or was lost: node_id, node, state), " +
        "NodeRegistered (a node was added: node_id, node, owner), NodeStatusChanged (a node's lifecycle moved: node_id, node, status: onboarding, onboarded, open, closed or retired) " +
        "AdminKeyIssued (an administrator's agent was given its key: admin; get-administrators and the profile read it), AdminKeyRevoked (an administrator's agent key ended: admin; get-administrators reads it), AdminRegistrationChanged (an administrator's agent registration was approved, denied or claimed: status, agent, event, correlated by the administrator; never its id or code), PlatformSettingSet (an administrator set a platform setting: name, value, set_by; get-platform-settings reads it) and AccountPriceSet (a price an administrator overrode for one account, or ended: account, name, value, set_by; no price applies to any order, so it records what was set), AccountSettingSet (an administrator gave one account its own value of a platform setting, or the platform's again with value default: account, name, value, set_by; get-account-settings reads it), and CashGranted (an administrator gave an account cash: account, grant_id, amount and balance in whole millionths of the menu's currency, reason, granted_by), CashBought (account, payment_ref, amount before tax, currency, balance, kind, bought_by), CashTakenBack (account, ref, payment_ref, amount, balance, reason) and CashRestored (account, ref, amount, balance, reason) and CashDrawn (account, ref, kind, amount, currency, balance), FeedbackSubmitted (someone wrote to support: account, message_id, author; list-open-support-threads reads who waits, never told here) and SupportReplyPosted (an answer: account, message_id, author), SupportReplyEmailed and SupportReplyEmailRejected (what came of an answer's email: account, message_id, email), SupportThreadClosed (the account of someone waiting closed, so list-open-support-threads no longer lists it: account); on the stream also " + LiveTelemetry.MenuDescribed + ", " + LiveTelemetry.FetchingDescribed + ", " + LiveTelemetry.PullProgressDescribed + ", " + LiveTelemetry.StartingDescribed + ", " + LiveTelemetry.ReadingsDescribed + " and " + LiveTelemetry.PlatformLogsDescribed;

    /// <summary>Whether an event passes the stream's filters: its type among those asked, its correlation id the one asked.</summary>
    public static bool Passes(JsonObject envelope, IReadOnlySet<string>? types, string? correlationId) =>
        (types is null || types.Contains(Text(envelope, "type") ?? "")) &&
        (correlationId is null || string.Equals(Text(envelope, "correlationid"), correlationId, StringComparison.OrdinalIgnoreCase));

    /// <summary>The CloudEvents extension that addresses an event to one node, by the node's id: a name is one account's, an id the platform's.</summary>
    public const string NodeAttribute = "windletnode";
    /// <summary>The CloudEvents extension that keeps an event to the addressed node's credential alone.</summary>
    public const string AudienceAttribute = "windletaudience";
    public const string NodeAudience = "node";

    /// <summary>
    /// Whether an event is addressed to the node with this id: a placement or a stop for it, the facts it told itself, or its own
    /// state (NodeStateChanged, correlated by the node's id). Never by name: two accounts may each have a node called lab-a.
    /// </summary>
    public static bool Concerns(JsonObject envelope, string nodeId) =>
        string.Equals(Text(envelope, NodeAttribute), nodeId, StringComparison.Ordinal)
        || (Text(envelope, "type") == "NodeStateChanged" && string.Equals(Text(envelope, "correlationid"), nodeId, StringComparison.Ordinal));

    /// <summary>Whether an event is kept to the addressed node's credential: a copy about another account's order, which the account's other credentials never read.</summary>
    public static bool NodeOnly(JsonObject envelope) => Text(envelope, AudienceAttribute) == NodeAudience;

    public static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
