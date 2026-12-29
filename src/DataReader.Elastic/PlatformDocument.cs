namespace Windlet.DataReader.Elastic;

/// <summary>
/// What this reader reads of Windlet.Synchroniser's one flat document (its <c>PlatformDoc</c>): the fields of an Account, a Registration,
/// an Order, a Node, an AdminRegistration and an Administrator, camelCase in the index as the client maps them. A field another entity does not use stays null.
/// </summary>
internal sealed class PlatformDocument
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    public string? Partition { get; set; }
    public string? TenantId { get; set; }

    public string? Status { get; set; }
    public DateTime? Applies { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? Email { get; set; }
    /// <summary>An account's kind, and a workspace's owner.</summary>
    public string? Kind { get; set; }
    public string? OwnerId { get; set; }
    /// <summary>A workspace's directory (Windlet.Ui#41).</summary>
    public string? DirectoryProvider { get; set; }
    public string? DirectoryId { get; set; }
    public DateTime? DirectoryConnectedAt { get; set; }
    // A Member, a Membership and an Invitation (Windlet.Ui#93); Name is the workspace's name on all three.
    public string? WorkspaceId { get; set; }
    public string? MemberId { get; set; }
    public string? Role { get; set; }
    public string? InvitedBy { get; set; }
    public string? InvitedByEmail { get; set; }
    public DateTime? EmailedAt { get; set; }
    public string? EmailError { get; set; }

    public string? KeyHash { get; set; }
    public string? KeyLabel { get; set; }
    public DateTime? KeyCreatedAt { get; set; }
    public string? ApiKeysJson { get; set; }
    public DateTime? ClosedAt { get; set; }

    public string? UserCode { get; set; }
    public string? AgentLabel { get; set; }
    public string? Connection { get; set; }
    public string? CredentialLifetime { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }
    /// <summary>An admin registration's deciding administrator, and an Administrator's own id.</summary>
    public string? AdminId { get; set; }
    /// <summary>A PlatformSetting's value as text; its name is Name, who set it SenderId and SenderKind, when Applies.</summary>
    public string? SettingValue { get; set; }
    /// <summary>A ModelKey's key, encrypted, and its last four characters; its provider is Name, when Applies.</summary>
    public string? ModelKeyCiphertext { get; set; }
    public string? ModelKeyHint { get; set; }
    /// <summary>A Template's template as one JSON object, as the edge wrote it; its name is Name, when it was saved Applies.</summary>
    public string? TemplateJson { get; set; }
    /// <summary>Who sent the command a document's fact came from (Windlet.Ui#48), where the Synchroniser keeps it.</summary>
    public string? SenderId { get; set; }
    public string? SenderKind { get; set; }
    /// <summary>An order's agent key, its id and label (Windlet.Ui#184); null for a person's, or one taken before.</summary>
    public string? SenderKey { get; set; }
    public string? SenderKeyLabel { get; set; }

    // An order (the ordering account's partition) and a node (its operator's), as the Synchroniser folds Windlet.Market's facts.
    public string? Cloud { get; set; }
    public string? Size { get; set; }
    /// <summary>An order by an offer or a filter (Windlet.Ui#141): what it asked for, and the offers it accepts at their queued prices as JSON.</summary>
    public string? Asked { get; set; }
    public string? AcceptedJson { get; set; }
    public string? Offer { get; set; }
    public string? Model { get; set; }
    public string? Phase { get; set; }
    public string? Outcome { get; set; }
    public string? Reason { get; set; }
    // An account's billing identity (Windlet.Ui#96), flat on its document; its address lines one JSON string.
    public string? LegalName { get; set; }
    public string? RegistrationNumber { get; set; }
    public string? AddressLinesJson { get; set; }
    public string? Country { get; set; }
    public string? BillingEmail { get; set; }
    public string? BillingPostalCode { get; set; }
    public string? BillingState { get; set; }
    public DateTime? BillingSetAt { get; set; }
    // A Feedback, a SupportReply and a SupportThread (Windlet.Ui#120); Message and Page are the last message's on a thread.
    public string? Message { get; set; }
    public string? Page { get; set; }
    public string? ContextJson { get; set; }
    public string? TrailJson { get; set; }
    public string? SupportEmail { get; set; }
    public string? SupportLastAuthor { get; set; }
    public DateTime? SupportLastMessageAt { get; set; }
    public DateTime? SupportWaitingSince { get; set; }
    public int? SupportMessages { get; set; }
    public int? SupportUnanswered { get; set; }
    // An account's Cash and its CashFacts (Windlet.Ui#96), in whole millionths.
    public long? CashBalance { get; set; }
    public string? CashCustomerRef { get; set; }
    public string? CashFactType { get; set; }
    public string? CashRef { get; set; }
    public string? CashPaymentRef { get; set; }
    public string? CashBoughtBy { get; set; }
    public long? CashAmount { get; set; }
    public string? CashKey { get; set; }
    public int? Attempt { get; set; }
    public string? AttemptsJson { get; set; }
    public DateTime? RequeuedAt { get; set; }
    public int? DeadlineSeconds { get; set; }
    public double? PricePerSecond { get; set; }
    public string? Currency { get; set; }
    public DateTime? QueuedAt { get; set; }
    public DateTime? PlacedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public long? MeteredSeconds { get; set; }
    public long? BilledSeconds { get; set; }
    public long? BilledMillionths { get; set; }
    public string? MeteredCause { get; set; }
    public long? DrawnMillionths { get; set; }
    public DateTime? StoppingSince { get; set; }
    public string? Job { get; set; }
    public string? Image { get; set; }
    public string? NodeId { get; set; }
    public string? NodeName { get; set; }
    public string? NodeTenantId { get; set; }
    public string? Device { get; set; }
    public long? MemoryBytes { get; set; }
    public string? ComputeApi { get; set; }
    public string? ComputeVersion { get; set; }
    public long? HostMemoryBytes { get; set; }
    public long? DiskBytes { get; set; }
    public long? ImageBytes { get; set; }
    public string? OrderName { get; set; }
    public string? HeldToNode { get; set; }
    public string? Network { get; set; }
    public bool? Land { get; set; }
    public int? LandedCount { get; set; }
    public int? ExitCode { get; set; }
    public long? LandedBytes { get; set; }
    public string? LandedStore { get; set; }
    public string? SitesJson { get; set; }
    public int? Port { get; set; }
    public string? Endpoint { get; set; }
    public DateTime? ListeningAt { get; set; }
    public string? InputsJson { get; set; }
    public string? ResolvedInputsJson { get; set; }
    public int? FetchedObjects { get; set; }
    public long? FetchedBytes { get; set; }
    public int? FetchedSeconds { get; set; }
    public string? OutputState { get; set; }
    public long? OutputBytes { get; set; }
    public int? OutputFileCount { get; set; }
    public string? OutputArchive { get; set; }
    public string? OutputStore { get; set; }
    public string? OutputSha256 { get; set; }
    public string? OutputFilesJson { get; set; }
    public string? OutputNamesJson { get; set; }
    public string? ArgsJson { get; set; }
    public bool? OutputFilesTruncated { get; set; }
    public int? OutputSeconds { get; set; }
    public string? OutputReason { get; set; }
    public DateTime? OutputAt { get; set; }
    public long? ObjectBytes { get; set; }
    public string? ObjectUpload { get; set; }
    public string? ModelAnchor { get; set; }
    public string? ModelTagsJson { get; set; }
    public string? ModelName { get; set; }
    public bool? ModelNamed { get; set; }
    public DateTime? StoredAt { get; set; }
    public int? KeepDays { get; set; }
    public DateTime? KeepUntil { get; set; }
    public long? ResultsBytes { get; set; }
    public DateTime? ResultsSetAt { get; set; }

    public string? Name { get; set; }
    public string? State { get; set; }
    public DateTime? RegisteredAt { get; set; }
    public string? TokenHash { get; set; }
    public string? BroughtOnBy { get; set; }
    public DateTime? OnboardedAt { get; set; }
    public DateTime? RetiredAt { get; set; }
    public DateTime? IdleSince { get; set; }
    public DateTime? KeyRevokedAt { get; set; }
    public string? NodeSettingsJson { get; set; }

    // A Memory (Windlet.Ui#277): Status, the content in Message, CreatedAt when remembered, UpdatedAt when its status last moved.
    public DateTime? UpdatedAt { get; set; }
    public string? MemoryId { get; set; }
    public string? MemoryProject { get; set; }
    public string? MemoryIssue { get; set; }
    public string? MemoryKind { get; set; }
    /// <summary>The tags between bars, <c>|a|b|</c>.</summary>
    public string? MemoryTags { get; set; }
    public string? MemoryChangeJson { get; set; }
    public string? MemorySupersedes { get; set; }
    public string? MemorySupersededBy { get; set; }
    public string? MemoryReason { get; set; }
    public string? MemoryField { get; set; }
    public string? MemoryCommand { get; set; }
}

/// <summary>
/// What this reader reads of Windlet.Telemetry's index: a node's latest readings under the node's id, camelCase as the client maps
/// them, and the telemetry's own pulse under <see cref="PulseId"/> (<see cref="PulseAt"/> and <see cref="CaughtUp"/> set on it alone).
/// </summary>
internal sealed class TelemetryDocument
{
    public const string PulseId = "pulse";

    public string? NodeId { get; set; }
    public string? TenantId { get; set; }
    public string? Node { get; set; }
    public string? Driver { get; set; }
    public string? DevicesJson { get; set; }
    public string? SettingsJson { get; set; }
    public DateTime? ReceivedAt { get; set; }
    public long? HostMemoryBytes { get; set; }
    public string? Build { get; set; }
    public long? DownloadBytesPerSecond { get; set; }
    public DateTime? DownloadMeasuredAt { get; set; }
    public long? LinkMbps { get; set; }
    public long? FreeDiskBytes { get; set; }
    public long? ImageBoundBytes { get; set; }
    public long? ImageRoomBytes { get; set; }
    public bool? Draining { get; set; }
    public bool? JobNetwork { get; set; }
    public bool? JobPort { get; set; }
    public bool? JobLand { get; set; }
    public int? Contract { get; set; }
    public string? FailedBuild { get; set; }

    public DateTime? PulseAt { get; set; }
    public bool? CaughtUp { get; set; }
}

internal static class DocTypes
{
    public const string Account = "Account";
    public const string Registration = "Registration";
    public const string Order = "Order";
    public const string Node = "Node";
    public const string AdminRegistration = "AdminRegistration";
    public const string Administrator = "Administrator";
    public const string PlatformSetting = "PlatformSetting";
    /// <summary>One of an account's own settings (Windlet.Ui#47 decision 9): id = setting:&lt;name&gt;, in the account's partition.</summary>
    public const string TenantSetting = "TenantSetting";
    /// <summary>An account's own key for a model provider: id = model-key:&lt;provider&gt;, in the account's partition.</summary>
    public const string ModelKey = "ModelKey";
    /// <summary>One of an account's own training templates (windlet-io/Windlet.Ui#24): id = template:&lt;name&gt;, in the account's partition.</summary>
    public const string Template = "Template";
    public const string StorageObject = "StorageObject";
    /// <summary>What an account said of one of its models (Windlet.Ui#276): id = model:&lt;SHA-256 of its prefix&gt;, the prefix in Name, in its partition.</summary>
    public const string Model = "Model";
    /// <summary>A person in a workspace: id = member:&lt;person&gt;, in the workspace's partition.</summary>
    public const string Member = "Member";
    /// <summary>A workspace a person is in: id = membership:&lt;workspace&gt;, in the person's partition.</summary>
    public const string Membership = "Membership";
    /// <summary>An invitation into a workspace, in the platform's partition.</summary>
    public const string Invitation = "Invitation";
    /// <summary>Which workspace a directory opens, whose account an identity signs in to, and who was removed from a workspace (Windlet.Ui#41).</summary>
    public const string Directory = "Directory";
    public const string Identity = "Identity";
    public const string RemovedMember = "RemovedMember";
    /// <summary>An account's cash: id = cash, in its partition.</summary>
    public const string Cash = "Cash";
    /// <summary>One fact of an account's cash: id = cash:&lt;type&gt;:&lt;what it is for&gt;, in its partition.</summary>
    public const string CashFact = "CashFact";
    public const string Feedback = "Feedback";
    public const string SupportReply = "SupportReply";
    public const string SupportThread = "SupportThread";
    /// <summary>A memory of a workspace's issue, or a remember refused (Windlet.Ui#277): id = memory:&lt;SHA-256 of the issue&gt;:&lt;MemoryId&gt;, in the workspace's partition.</summary>
    public const string Memory = "Memory";
}
