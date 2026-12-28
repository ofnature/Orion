using System.Numerics;
using Orion.Services.HuntLog;
using Orion.Services.Travel;

namespace Orion.Tests;

public class SpotTravelTests
{
    private const uint Coerthas = 155;

    /// <summary>
    /// The game records no position for most aetherytes, and a recorded spot has no height: in a
    /// high zone the way in must not be a flight to the spot at height 0, far under the ground
    /// (Fleece, Coerthas, 2026-12-24).
    /// </summary>
    [Fact]
    public void Into_a_high_zone_the_first_move_is_to_the_spot_on_its_floor()
    {
        var world = new FakeTravelWorld { TerritoryId = 129, ArriveOnMove = true, AetherytesUnplaced = true };
        world.Attuned[23] = (Coerthas, new Vector3(220, 312, -235));
        var travel = new SpotTravel(new Traveller(world), world,
            (x, z) => world.TerritoryId == Coerthas ? new Vector3(x, 274, z) : null);

        travel.Begin(new HuntSpots(Coerthas, [new Vector2(266, -89)]), "a sheep");
        for (var i = 0; i < 120 && travel.Tick() == TravelStatus.Running; i++)
            world.Advance(0.5);

        Assert.Equal(TravelStatus.Done, travel.Status);
        Assert.Contains("Teleport 23", world.Calls);
        Assert.Equal(1, world.MoveCount);
        Assert.Equal(new Vector3(266, 274, -89), world.LastMoveTarget);
    }

    [Fact]
    public void The_ground_is_asked_for_only_once_the_zone_has_loaded()
    {
        var world = new FakeTravelWorld { TerritoryId = 129, ArriveOnMove = true, AetherytesUnplaced = true };
        world.Attuned[23] = (Coerthas, new Vector3(220, 312, -235));
        var asked = 0;
        var travel = new SpotTravel(new Traveller(world), world, (x, z) => { asked++; return new Vector3(x, 274, z); });

        travel.Begin(new HuntSpots(Coerthas, [new Vector2(266, -89)]), "a sheep");
        for (var i = 0; i < 20 && world.TerritoryId != Coerthas; i++)
        {
            travel.Tick();
            world.Advance(0.5);
        }
        world.IsReady = false;
        world.NavReady = false;
        world.IsTravelBusy = true;
        for (var i = 0; i < 6; i++)
        {
            travel.Tick();
            world.Advance(0.5);
        }
        Assert.Equal(0, asked);

        world.IsReady = world.NavReady = true;
        world.IsTravelBusy = false;
        for (var i = 0; i < 120 && travel.Tick() == TravelStatus.Running; i++)
            world.Advance(0.5);
        Assert.Equal(TravelStatus.Done, travel.Status);
        Assert.Equal(new Vector3(266, 274, -89), world.LastMoveTarget);
    }
}
