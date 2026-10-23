namespace Contracts.Model.Accounting;

/// <summary>
/// The account read model, one document per tenant (id = tenantId) in the accounts index.
/// Written by the Accounting component's projection; this API family only reads it.
/// </summary>
public class UserProfile
{
    /// <summary>Set once the account was closed: its key is dead, its work archived and its files due for removal. The admin list leaves it out.</summary>
    public DateTime? ClosedAt { get; set; }
    public string? ClosedReason { get; set; }

    /// <summary>The platform index holds every entity; the Api reads only documents of this kind under this id.</summary>
    public string DocType { get; set; } = "UserProfile";
    public string Id { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public DateTime Applies { get; set; }
    public string LicenseName { get; set; } = string.Empty;
    public string License => LicenseName;
    public DateTime BillingStart { get; set; }
    public DateTime LicenseExpiration { get; set; }
    public string? Email { get; set; }
    /// <summary>FLAT read model: the features are stored as a JSON array string; the typed view parses it.</summary>
    public string? FeaturesJson { get; set; }
    private List<string>? _features;
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Features { get => _features ??= Composing.Flat.Parse<List<string>>(FeaturesJson) ?? []; set => _features = value; }

    public DateTime? ApiKeyGeneratedAt { get; set; }

    /// <summary>Who the current key was issued to (an agent's label), empty for a key minted on the account page.</summary>
    public string ApiKeyLabel { get; set; } = string.Empty;

    /// <summary>SHA-256 hex of the current API key. NEVER exposed in a response.</summary>
    public string? Hash { get; set; }

    public bool HasApiKey => !string.IsNullOrWhiteSpace(Hash);

    // ── A shared workspace's account (2026-10-14, Synion.Docs#94): an account of its own, several people working in it ──
    /// <summary>"workspace" for a shared workspace's account; null for a person's.</summary>
    public string? Kind { get; set; }
    /// <summary>A workspace's name.</summary>
    public string? Name { get; set; }
    /// <summary>A workspace's owner: the person (their account's id) who created it, or was handed it.</summary>
    public string? OwnerId { get; set; }
    public bool IsWorkspace => string.Equals(Kind, "workspace", StringComparison.Ordinal);

    /// <summary>
    /// Whether a key (by its SHA-256 hex) opens this account: only while it is the account's CURRENT key and the account is
    /// open. The one rule every key check reads (the tenant routes, the tenants root, the hosted door): a closed account's
    /// key never opens it, whatever the projection holds.
    /// </summary>
    public bool OpensWith(string apiKeyHash) =>
        ClosedAt is null && Hash is { Length: > 0 } current && string.Equals(current, apiKeyHash, StringComparison.Ordinal);

    // ── YouTube (2026-09-10): the channel the account publishes to ──
    public string? YouTubeChannelId { get; set; }
    public string? YouTubeChannelTitle { get; set; }
    public DateTime? YouTubeConnectedAt { get; set; }
    /// <summary>The refresh token, encrypted by Synion.Accounting. Copied into publish-to-youtube at the edge; NEVER exposed in a response.</summary>
    public string? YouTubeTokenCiphertext { get; set; }
    public string? YouTubePrivacy { get; set; }
    public string? YouTubeCategoryId { get; set; }
    public bool HasYouTube => !string.IsNullOrWhiteSpace(YouTubeChannelId) && !string.IsNullOrWhiteSpace(YouTubeTokenCiphertext);

    // ── Model providers (2026-09-13): the account's own key per provider ──
    /// <summary>FLAT: a JSON object provider → {Ciphertext, Hint, SetAt}, written by the projector. The ciphertext is copied onto the model
    /// commands at the edge (draft-script, narrate-script, design-look); NEVER exposed in a response — only the hint is.</summary>
    private string? _modelProviderKeysJson;
    public string? ModelProviderKeysJson { get => _modelProviderKeysJson; set { _modelProviderKeysJson = value; _modelProviderKeys = null; } }
    private Dictionary<string, ModelProviderKeyDto>? _modelProviderKeys;
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, ModelProviderKeyDto> ModelProviderKeys { get => _modelProviderKeys ??= Composing.Flat.Parse<Dictionary<string, ModelProviderKeyDto>>(ModelProviderKeysJson) ?? []; set => _modelProviderKeys = value; }

    // ── Feature settings (2026-10-04): the account's own value for a feature's setting, beside its keys ──
    /// <summary>
    /// FLAT: a JSON object feature → { setting → value as text }, written by the projector from FeatureSettingSetV1 /
    /// FeatureSettingClearedV1. A setting absent here is at its default; Services.FeatureSettings is the catalogue that says
    /// which settings exist, their defaults and their bounds.
    /// </summary>
    private string? _featureSettingsJson;
    public string? FeatureSettingsJson { get => _featureSettingsJson; set { _featureSettingsJson = value; _featureSettings = null; } }
    private Dictionary<string, Dictionary<string, string>>? _featureSettings;
    /// <summary>The account's values by feature and setting, read without regard to case; a value stored as a number reads as its text.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, Dictionary<string, string>> FeatureSettings { get => _featureSettings ??= ParseFeatureSettings(FeatureSettingsJson); set => _featureSettings = value; }

    private static Dictionary<string, Dictionary<string, string>> ParseFeatureSettings(string? json)
    {
        var raw = Composing.Flat.Parse<Dictionary<string, Dictionary<string, System.Text.Json.JsonElement>>>(json);
        var settings = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (feature, values) in raw ?? [])
            settings[feature] = (values ?? []).ToDictionary(
                v => v.Key,
                v => v.Value.ValueKind == System.Text.Json.JsonValueKind.String ? v.Value.GetString() ?? string.Empty : v.Value.GetRawText(),
                StringComparer.OrdinalIgnoreCase);
        return settings;
    }

    /// <summary>The account's default voice (2026-09-22, set-default-voice): a profile's key, or a Synion voice name; both null = the studio's voice speaks when nothing finer says.</summary>
    public string? DefaultVoiceProfile { get; set; }
    public string? DefaultVoice { get; set; }
    /// <summary>The account's default project (2026-10-15, Sudio.Docs#66): the guided start uses it without asking; null = ask.</summary>
    public string? DefaultProjectId { get; set; }

    // ── Voice profiles (2026-09-22): the organisation's voices, configuration served whole ──
    private string? _voiceProfilesJson;
    public string? VoiceProfilesJson { get => _voiceProfilesJson; set { _voiceProfilesJson = value; _voiceProfiles = null; } }
    private Dictionary<string, VoiceProfileDto>? _voiceProfiles;
    [System.Text.Json.Serialization.JsonIgnore]
    public Dictionary<string, VoiceProfileDto> VoiceProfiles { get => _voiceProfiles ??= Composing.Flat.Parse<Dictionary<string, VoiceProfileDto>>(VoiceProfilesJson) ?? []; set => _voiceProfiles = value; }
}

/// <summary>One voice profile as the account keeps it: provider-agnostic (the provider's own voice, model and knobs by name), draft until a person approves it.</summary>
public class VoiceProfileDto
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public string VoiceId { get; set; } = string.Empty;
    public string? ModelId { get; set; }
    public string? OutputFormat { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new();
    public List<string> Languages { get; set; } = [];
    public string? Purpose { get; set; }
    public string Status { get; set; } = "draft";
    public DateTime SetAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public bool IsApproved => string.Equals(Status, "approved", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One provider's key on the account: the ciphertext (never served), the key's last four characters (served), when it was set.</summary>
public class ModelProviderKeyDto
{
    public string Ciphertext { get; set; } = string.Empty;
    public string Hint { get; set; } = string.Empty;
    public DateTime SetAt { get; set; }
    /// <summary>The last KEY-level code the provider answered this key with (2026-09-22); null = never refused.</summary>
    public string? LastFailure { get; set; }
    public DateTime? LastFailureAt { get; set; }
    public DateTime? LastOkAt { get; set; }
}

/// <summary>
/// The account command payloads (PascalCase to match the schemas). Sent by the Api host on the
/// user's behalf; the Accounting component projects the results into the accounts read model.
/// </summary>
public class GenerateApiKey
{
    public required string Hash { get; set; }
    public required string TenantId { get; set; }
}
