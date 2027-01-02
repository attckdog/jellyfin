using System;
using Emby.Server.Implementations.Federation;
using Xunit;

namespace Jellyfin.Server.Implementations.Tests.Federation;

public static class RouteCandidateTests
{
    private static readonly RouteCandidate _hd = new() { FileId = Guid.NewGuid(), IsSameCut = true, Width = 1920, BitsPerSecond = 8_000_000, Latency = TimeSpan.FromMilliseconds(50) };

    [Fact]
    public static void Pick_NothingReachable_ReturnsNull()
        => Assert.Null(RouteCandidate.Pick([]));

    [Fact]
    public static void Pick_PrefersQuality()
        => AssertPicks(_hd with { Width = 3840, BitsPerSecond = 40_000_000, ActiveStreams = 2 }, _hd);

    [Fact]
    public static void Pick_BestQualityIsTooSlow_TakesOneThatPlays()
        => AssertPicks(_hd, _hd with { Width = 3840, BitsPerSecond = 40_000_000, BytesPerSecond = 2_000_000 });

    [Fact]
    public static void Pick_AllTooSlow_TakesTheSmallest()
        => AssertPicks(_hd with { Width = 1280, BytesPerSecond = 100_000 }, _hd with { BytesPerSecond = 100_000 });

    [Fact]
    public static void Pick_SameQuality_TakesTheLessBusyServer()
        => AssertPicks(_hd with { Latency = TimeSpan.FromMilliseconds(200) }, _hd with { ActiveStreams = 1 });

    [Fact]
    public static void Pick_OtherCut_OnlyIfNothingElse()
        => AssertPicks(_hd with { Width = 720 }, _hd with { IsSameCut = false });

    private static void AssertPicks(RouteCandidate expected, RouteCandidate other)
    {
        Assert.Equal(expected, RouteCandidate.Pick([expected, other]));
        Assert.Equal(expected, RouteCandidate.Pick([other, expected]));
    }
}
