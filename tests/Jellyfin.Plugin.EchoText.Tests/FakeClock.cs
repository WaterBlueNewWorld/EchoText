// EchoText — audio tracks beside the video for Jellyfin

namespace Jellyfin.Plugin.EchoText.Tests;

/// <summary>A clock the tests move by hand.</summary>
public sealed class FakeClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
