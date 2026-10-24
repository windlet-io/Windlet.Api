using System.Security.Cryptography;
using System.Text;

namespace Windlet.Services.Platform;

/// <summary>The platform's keys: an account's agent key and a node's, minted at the edge, only their hash ever leaving it.</summary>
public static class Keys
{
    /// <summary>A URL-safe 22-character key from 128 random bits: the shape every key of the platform has.</summary>
    public static string Mint() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sha256Hex(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
