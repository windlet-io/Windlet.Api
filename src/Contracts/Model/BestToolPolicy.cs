namespace Windlet.Contracts.Model;

public enum BestToolPolicyMode
{
    /// <summary>Deny by default: a command not listed is refused (403) and hidden from the catalogue.</summary>
    Enforce,
    /// <summary>Everything passes; what Enforce would refuse is logged. For rolling a list change out.</summary>
    LogOnly
}

/// <summary>
/// The host allow-list, the first of the two command gates (the second is the schema's own <c>x-scope</c> against the
/// credential). Bound from <c>BestToolPolicy</c> in the settings; the IaC copy must say the same.
/// </summary>
public class BestToolPolicy
{
    public BestToolPolicyMode Mode { get; set; } = BestToolPolicyMode.Enforce;
    public List<string> Commands { get; set; } = [];

    public bool IsAllowed(string schemaName) =>
        Mode == BestToolPolicyMode.LogOnly || Commands.Any(c => string.Equals(c, schemaName, StringComparison.OrdinalIgnoreCase));

    /// <summary>The list as a predicate for the catalogues and the recipes (null = everything, while the policy only logs).</summary>
    public Func<string, bool>? Exposes => Mode == BestToolPolicyMode.LogOnly ? null : IsAllowed;
}
