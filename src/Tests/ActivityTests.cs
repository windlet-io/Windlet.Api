using System.Text.Json;
using Contracts.Model.Accounting;
using Services.Queries;

namespace Tests;

/// <summary>
/// The account's speech this month by provider (2026-10-07, Synion.Docs#11): the voice design promised "1 240 characters sent to
/// ElevenLabs this month, 3 900 reused", and the activity had only all-time totals with no provider.
/// </summary>
[TestFixture]
public class ActivityTests
{
    [Test]
    public void The_activity_says_this_months_speech_by_provider_converted_and_copied_the_biggest_first()
    {
        var since = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var activity = new ActivityDto
        {
            CharactersVoiced = 9_000, CharactersBilled = 4_000, VoiceMonthStart = since,
            VoiceThisMonth = [new VoiceSpend { Provider = "openai", CharactersBilled = 300, CharactersReused = 0 }, new VoiceSpend { Provider = "elevenlabs", CharactersBilled = 1_240, CharactersReused = 3_900 }]
        };
        var month = JsonSerializer.SerializeToElement(TenantProfileQueries.ActivityToWire(activity)).GetProperty("narrations").GetProperty("thisMonth");
        Assert.That(month.GetProperty("since").GetDateTime(), Is.EqualTo(since));
        var rows = month.GetProperty("byProvider").EnumerateArray()
            .Select(r => (r.GetProperty("provider").GetString(), r.GetProperty("providerName").GetString(), r.GetProperty("charactersBilled").GetInt64(), r.GetProperty("charactersReused").GetInt64())).ToArray();
        Assert.That(rows, Is.EqualTo(new[] { ("elevenlabs", "ElevenLabs", 1_240L, 3_900L), ("openai", "OpenAI", 300L, 0L) }), "named as the account page names them, the most spoken first");

        var none = JsonSerializer.SerializeToElement(TenantProfileQueries.ActivityToWire(new ActivityDto())).GetProperty("narrations").GetProperty("thisMonth");
        Assert.That(none.GetProperty("byProvider").GetArrayLength(), Is.Zero, "nothing spoken this month: an empty list, never a missing field");
    }
}
