using System.Numerics;
using Orion.Services.Farm;
using Xunit;

namespace Orion.Tests.Services.Farm;

public class PatrolLapTests
{
    private static readonly Vector3[] Square =
        [new Vector3(0f, 0f, 0f), new Vector3(80f, 0f, 0f), new Vector3(80f, 0f, 80f), new Vector3(0f, 0f, 80f)];

    [Fact]
    public void Next_GoesRoundInOrder_LapAfterLap()
    {
        var lap = new PatrolLap();
        var at = 0;
        var visited = new List<int>();
        for (var i = 0; i < 8; i++)
            visited.Add(at = lap.Next(at, 4));

        Assert.Equal([1, 2, 3, 0, 1, 2, 3, 0], visited);
    }

    [Fact]
    public void Next_OneSpotOrNone_StaysOnIt()
    {
        Assert.Equal(0, new PatrolLap().Next(0, 1));
        Assert.Equal(0, new PatrolLap().Next(5, 0));
    }

    [Fact]
    public void NearestLeft_IsTheClosestSpot_WhateverItsHeight()
    {
        Assert.Equal(1, new PatrolLap().NearestLeft(new Vector3(70f, 50f, 5f), Square));
        Assert.Equal(0, new PatrolLap().NearestLeft(new Vector3(70f, 0f, 5f), []));
    }

    [Fact]
    public void NearestLeft_PassesOverSpotsAlreadyLookedAtThisLap()
    {
        var lap = new PatrolLap();
        lap.Next(0, 4);

        Assert.Equal(1, lap.NearestLeft(new Vector3(5f, 0f, 0f), Square)); // killed beside the first spot, just searched
    }

    [Fact]
    public void KillsAtTheSamePlace_StillLeaveEverySpotSearchedEachLap()
    {
        // A mob beside the first spot after every other stop: the character ends up back there each time.
        var spots = Enumerable.Range(0, 26).Select(i => new Vector3(i * 60f, 0f, 0f)).ToArray();
        var lap = new PatrolLap();
        var at = 0;
        var searched = new HashSet<int>();
        for (var stop = 0; stop < spots.Length; stop++)
        {
            searched.Add(at);
            at = lap.Next(at, spots.Length);
            if (stop % 2 == 1)
                at = lap.NearestLeft(spots[0], spots);
        }

        Assert.Equal(spots.Length, searched.Count);
    }
}
