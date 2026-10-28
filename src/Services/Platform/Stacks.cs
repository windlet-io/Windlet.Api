using System.Text.Json;

namespace Windlet.Services.Platform;

/// <summary>The open model a stack has baked in: its name, the licence its weights are under and where they come from.</summary>
public sealed record StackModel(string Name, string Licence, string Source, string Quantisation);

/// <summary>How an agent drives a stack: what its arguments are, what it prints, and an example of each.</summary>
public sealed record StackUsage(string Args, string Output, string[] ExampleArgs);

/// <summary>
/// One stack (spec#154): a runner with an open model baked in, kept by the platform in its registry's stacks namespace and pinned
/// by digest, so what runs is what was reviewed. A renter orders it by its image like any other; only the catalogue's exact
/// reference is taken.
/// </summary>
public sealed record Stack(
    string Name,
    string Description,
    string Image,
    StackModel Model,
    string Size,
    StackUsage Usage,
    string? Measured = null);

/// <summary>The platform's stacks, read from <c>stacks.json</c> beside the host.</summary>
public sealed class StackCatalogue
{
    /// <summary>The registry namespace the stacks live in: no account's (an account's is its id), and pushed by administrators alone.</summary>
    public const string Namespace = "stacks";

    public List<Stack> Stacks { get; init; } = [];

    public static StackCatalogue Load(string path)
    {
        if (!File.Exists(path)) return new StackCatalogue();
        return JsonSerializer.Deserialize<StackCatalogue>(File.ReadAllText(path), Menu.Json) ?? new StackCatalogue();
    }

    /// <summary>The stack whose image is exactly <paramref name="reference"/>, the registry's host compared as Docker does.</summary>
    public Stack? Find(string reference) =>
        Stacks.FirstOrDefault(s => string.Equals(Normalised(s.Image), Normalised(reference), StringComparison.Ordinal));

    /// <summary>Whether a reference's repository is in the stacks namespace, <c>stacks/&lt;repository&gt;</c>.</summary>
    public static bool IsStackRepository(string reference) => InNamespace(ImageRegistry.Repository(reference));

    /// <summary>Whether a repository's name is in the stacks namespace.</summary>
    public static bool InNamespace(string repository) =>
        repository.Length > Namespace.Length + 1 && repository.StartsWith(Namespace + "/", StringComparison.Ordinal);

    private static string Normalised(string reference)
    {
        var slash = reference.IndexOf('/');
        return slash < 0 ? reference : reference[..slash].ToLowerInvariant() + reference[slash..];
    }
}
