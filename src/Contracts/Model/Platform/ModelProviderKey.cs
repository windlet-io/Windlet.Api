namespace Windlet.Contracts.Model.Platform;

/// <summary>
/// An account's own key for a model provider, as the read model holds it: encrypted by Windlet.Accounting, with its last four
/// characters. The ciphertext goes no further than the Console; every query serves the hint alone.
/// </summary>
public sealed class ModelProviderKey
{
    public required string Provider { get; init; }
    public required string Ciphertext { get; init; }
    public required string Hint { get; init; }
    public DateTime? SetAt { get; init; }
}
