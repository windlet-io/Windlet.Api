namespace Contracts.Model;

/// <summary>
/// <c>Enforce</c>: disallowed commands are rejected (403 <c>OPERATION_NOT_ALLOWED</c>) and hidden
/// from the catalogue. <c>LogOnly</c>: would-be denials are logged (Information) but the request
/// proceeds and the catalogue is unfiltered — use only while rolling out a list change.
/// <c>Enforce</c> is deliberately the enum's default value (0): a missing <c>Mode</c> key must fail closed.
/// </summary>
public enum BestToolPolicyMode
{
    Enforce = 0,
    LogOnly = 1
}

/// <summary>
/// Command allow-list for the BEST surface, applied uniformly to every caller. Deny-by-default: an
/// empty or missing <see cref="Commands"/> list means no command is callable when <see cref="Mode"/>
/// is Enforce. Queries are read-only and are NEVER subject to this list.
/// </summary>
public class BestToolPolicy
{
    public BestToolPolicyMode Mode { get; set; } = BestToolPolicyMode.Enforce;

    /// <summary>Command schema names (kebab-case, no version suffix) allowed for any caller.</summary>
    public List<string> Commands { get; set; } = [];

    /// <summary>
    /// Never on BEST, whatever the list says (Synion.Docs#23): the person approves or denies a registration on the site, and the agent
    /// takes its key from the token endpoint. Sent here, any of them would let an agent approve itself.
    /// </summary>
    public static readonly IReadOnlySet<string> NeverOnBest =
        new HashSet<string>(["approve-registration", "deny-registration", "claim-registration",
                             // The admin agent's own request and claim are the service's acts (the admin device and token endpoints), never a caller's.
                             "request-admin-registration", "claim-admin-registration"], StringComparer.OrdinalIgnoreCase);

    public bool IsAllowed(string commandSchemaName) =>
        !NeverOnBest.Contains(commandSchemaName) && Commands.Contains(commandSchemaName, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the host exposes the command: on the list when enforced, anything but <see cref="NeverOnBest"/> when it only logs.</summary>
    public bool Exposes(string commandSchemaName) =>
        Mode == BestToolPolicyMode.Enforce ? IsAllowed(commandSchemaName) : !NeverOnBest.Contains(commandSchemaName);
}
