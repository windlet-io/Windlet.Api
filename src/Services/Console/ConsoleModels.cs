using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Services.Console;

/// <summary>What one turn runs on: the model's client, the person's turns a day, whether it is their own key, and a sentence for them when something fell back.</summary>
public sealed record ConsoleModel(IChatClient Client, int TurnsPerDay, bool OwnKey, string? Notice);

public interface IConsoleModels
{
    /// <summary>What this person's next turn runs on; null when there is no model for them at all, and the Console is off. A store that does not answer is <see cref="PlatformUnavailableException"/>.</summary>
    Task<ConsoleModel?> ForAsync(string person);

    /// <summary>Whether a model call failed because the provider refused the key it was given.</summary>
    bool IsKeyRefusal(Exception error);
}

/// <summary>
/// Chooses the model for a turn: the person's own key when they hold one, else the platform's. The own key is decrypted per turn and
/// lives only in that turn's client, never kept and never logged; the platform's clients are kept, one per model name. A model
/// name and the turns a day are platform settings, read per turn so an administrator's change holds from the next one. The client
/// itself is made by the host, the one place that knows the provider.
/// </summary>
public sealed class ConsoleModels(IAccountStore store, AppSettings settings, Func<string, string, IChatClient> make, Func<Exception, bool> isKeyRefusal, ILogger<ConsoleModels> logger) : IConsoleModels
{
    public const string OpenAi = "openai";
    /// <summary>The providers an account may bring a key for, as set-model-provider-key's Provider takes them.</summary>
    public static readonly IReadOnlyList<string> Providers = [OpenAi];

    /// <summary>The option a turn names its person by, which the host hands to the provider.</summary>
    public const string SafetyIdentifier = "safety_identifier";

    /// <summary>The name a provider knows a person by: one way, the same for each of their turns, and neither their id nor their email.</summary>
    public static string Pseudonym(string person) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"windlet-console:{person}")));

    private readonly ConcurrentDictionary<string, IChatClient> _platform = new(StringComparer.Ordinal);

    public async Task<ConsoleModel?> ForAsync(string person)
    {
        var (settingsRead, set) = await store.TryGetPlatformSettingsAsync();
        if (!settingsRead) throw new PlatformUnavailableException("The Console could not read the platform's settings.");
        var model = PlatformSettings.Text(set, PlatformSettings.ConsoleModel);
        var turns = (int)PlatformSettings.Value(set, PlatformSettings.ConsoleTurnsPerDay);

        string? notice = null;
        var (keysRead, keys) = await store.TryGetModelProviderKeysAsync(person);
        if (!keysRead) throw new PlatformUnavailableException("The Console could not read the person's own model keys.");
        if (keys.FirstOrDefault(k => k.Provider == OpenAi) is { } own)
        {
            if (ProviderKeyCipher.TryDecrypt(settings.Console.EncryptionKey, own.Ciphertext) is { } key)
                return new ConsoleModel(make(key, model), turns, true, null);
            logger.LogError("The Console could not read a person's own model key: the platform's stands in");
            notice = "Your own key could not be read, so this turn runs on the platform's. Set it again on the account page.";
        }

        var platformKey = settings.Console.OpenAiApiKey;
        if (string.IsNullOrWhiteSpace(platformKey)) return null;
        return new ConsoleModel(_platform.GetOrAdd(model, name => make(platformKey, name)), turns, false, notice);
    }

    public bool IsKeyRefusal(Exception error) => isKeyRefusal(error);
}
