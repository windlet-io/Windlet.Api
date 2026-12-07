namespace Windlet.Contracts;

/// <summary>
/// How large an image on the platform's own registry is, read from its manifest before a byte of it is pulled (Windlet.Ui#62): its layers'
/// sizes as the registry holds them, compressed, summed (the linux/amd64 image of an index). Unpacked on a node it takes more, and the
/// node holds that to its own bound as it pulls. Null when it cannot be told (no such image, a registry that does not answer in time, a
/// manifest that does not read): the order is then taken as before, and the node's bound still holds.
/// </summary>
public interface IImageSizes
{
    Task<long?> TryGetBytesAsync(string reference, CancellationToken cancellationToken = default);
}
