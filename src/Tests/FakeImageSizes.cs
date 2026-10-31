using Windlet.Contracts;

namespace Windlet.Tests;

/// <summary>The registry's manifests, as the sizes of the images a test put there; any other image is not told.</summary>
public sealed class FakeImageSizes : IImageSizes
{
    public Dictionary<string, long> Sizes { get; } = new(StringComparer.Ordinal);
    public List<string> Asked { get; } = [];

    public Task<long?> TryGetBytesAsync(string reference, CancellationToken cancellationToken = default)
    {
        lock (Asked) Asked.Add(reference);
        return Task.FromResult(Sizes.TryGetValue(reference, out var bytes) ? bytes : (long?)null);
    }
}
