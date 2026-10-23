namespace Tests;

/// <summary>
/// A subtitle track is saved under its own asset's kind (2026-10-07, Synion.Docs#29): a render's as "render-1a2b3c4d.srt" beside the
/// video, a transcript's words as "transcript-9f8e7d6c.srt", so a person who downloads both can tell them apart.
/// </summary>
[TestFixture]
public class CaptionsNameTests
{
    [Test]
    public void A_subtitle_track_is_saved_under_its_own_assets_kind()
    {
        Assert.That(Services.AssetFileName.Captions("asset://render/1a2b3c4d-0000-4000-8000-000000000001"), Is.EqualTo("render-1a2b3c4d.srt"));
        Assert.That(Services.AssetFileName.Captions("asset://transcript/9f8e7d6c-0000-4000-8000-000000000001"), Is.EqualTo("transcript-9f8e7d6c.srt"));
    }
}
