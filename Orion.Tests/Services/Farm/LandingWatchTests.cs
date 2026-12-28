using System;
using Orion.Services.Farm;
using Xunit;

namespace Orion.Tests.Services.Farm;

/// <summary>North Shroud, 2026-12-26: mounted in a treetop over a Diremite, pressing Dismount for minutes.</summary>
public sealed class LandingWatchTests
{
    private readonly LandingWatch _watch = new();
    private DateTime _now = new(2026, 12, 26, 22, 0, 0, DateTimeKind.Utc);

    /// <summary>Half-second polls, as the farm makes them.</summary>
    private bool AskFor(double seconds, Func<double, float> height)
    {
        var blocked = false;
        for (var t = 0.0; t < seconds && !blocked; t += 0.5, _now = _now.AddSeconds(0.5))
            blocked = _watch.Asked(_now, height(t));
        return blocked;
    }

    [Fact]
    public void ADescentThatIsComingDown_IsLeftAlone()
        => Assert.False(AskFor(20, t => 40f - (float)t * 2f));

    [Fact]
    public void HangingInATreetop_IsBlocked_AndRidesDownInstead()
    {
        Assert.True(AskFor(5, _ => 13.1f));
        Assert.True(_watch.RidingDown);
        Assert.False(_watch.GiveUp);

        // The policy then rides, in combat or beside the mob alike, where it said to get off before.
        foreach (var inCombat in new[] { false, true })
            Assert.Equal(FarmTravelAction.Ride, FarmMountPolicy.Decide(
                mounted: true, inFlight: true, inCombat, mountCastPending: false, mountSuppressed: false,
                distanceYalms: 12f, mountThresholdYalms: 40f, dismountRangeYalms: 15f, destinationIsMob: true,
                landingBlocked: _watch.RidingDown));
    }

    [Fact]
    public void TheRideDownEnds_BesideTheMob_OrOutOfTime()
    {
        AskFor(5, _ => 13.1f);
        _watch.Riding(_now, 12f);
        Assert.True(_watch.RidingDown);
        _watch.Riding(_now, 2.5f);
        Assert.False(_watch.RidingDown);

        AskFor(5, _ => 13.1f);
        _watch.Riding(_now.AddSeconds(LandingWatch.RideDownSeconds), 12f);
        Assert.False(_watch.RidingDown);
    }

    [Fact]
    public void BlockedAgain_GivesTheMobUp_AndANewOneStartsClean()
    {
        AskFor(5, _ => 13.1f);
        _watch.Riding(_now, 2f);
        Assert.True(AskFor(5, _ => 9f));
        Assert.True(_watch.GiveUp);

        _watch.Reset();
        Assert.False(_watch.GiveUp);
        Assert.False(_watch.RidingDown);
    }

    /// <summary>A mob that walks out of range and back is not one long blocked descent.</summary>
    [Fact]
    public void AsksFarApart_AreNotOneDescent()
    {
        Assert.False(AskFor(3, _ => 13.1f));
        _now = _now.AddSeconds(10);
        Assert.False(AskFor(3, _ => 13.1f));
    }
}
