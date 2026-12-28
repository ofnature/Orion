using System.Numerics;
using Orion.Services.Farm;
using Orion.Services.Game;
using Orion.Services.HuntLog;
using Orion.Services.Travel;
using Orion.Tests;
using Xunit;

namespace Orion.Tests.Services.Farm;

public class HuntRequestTests
{
    private const uint Skin = 5296;

    private sealed class Hunt : IRequestedHunt
    {
        public bool IsRunning { get; set; }
        public string StatusLine => "killing goats";
        public string? Refusal { get; set; }
        public string? Stopped { get; private set; }
        public (uint Item, int Count) Asked { get; private set; }
        public bool IsDrop(uint itemId) => itemId == Skin;
        public string? WhyNot(uint itemId) => Refusal;
        public string? StartRequested(uint itemId, int targetCount)
        {
            if (Refusal is null) { Asked = (itemId, targetCount); IsRunning = true; }
            return Refusal;
        }
        public void Stop(string reason) { Stopped = reason; IsRunning = false; }
    }

    private readonly Hunt _hunt = new();
    private int _held;
    private bool _inCombat, _dead, _other;

    private HuntRequest Request() => new(_hunt, _ => _held, () => _inCombat, () => _dead, () => _other);

    [Fact]
    public void It_runs_until_the_count_is_held_and_the_last_fight_is_over()
    {
        var request = Request();
        Assert.Null(request.Start(Skin, 3));
        Assert.Equal((Skin, 3), _hunt.Asked);

        _held = 3; _hunt.IsRunning = false; _inCombat = true;
        request.Tick();
        Assert.True(request.IsRunning);      // Daedalus fights only while Orion is busy

        _inCombat = false;
        request.Tick();
        Assert.False(request.IsRunning);
        Assert.Empty(request.Status);
    }

    [Theory]
    [InlineData(false, "the hunt stopped before the count was reached")]
    [InlineData(true, "the character died")]
    public void One_that_stops_short_says_so(bool dead, string why)
    {
        var request = Request();
        request.Start(Skin, 3);
        _held = 1; _hunt.IsRunning = false; _dead = dead; _inCombat = dead;
        request.Tick();
        Assert.False(request.IsRunning);
        Assert.Equal(why, request.Status);
    }

    [Fact]
    public void It_does_not_start_over_another_run_nor_stop_one_it_did_not_start()
    {
        var request = Request();
        _other = true;
        Assert.Equal("another run is going", request.Start(Skin, 3));
        _other = false; _hunt.IsRunning = true;       // the player's own hunt
        Assert.Equal("another run is going", request.Start(Skin, 3));
        request.Stop("asked");
        Assert.Null(_hunt.Stopped);
        Assert.False(request.IsRunning);
    }

    private sealed class Classes : IFightClassWorld
    {
        public uint CurrentClassJob { get; set; } = 12;     // Leatherworker
        public List<GearsetInfo> Sets { get; } = [new(0, 12, "leatherworker", 0, 40), new(1, 19, "paladin", 1, 50), new(2, 30, "ninja", 2, 80), new(3, 36, "blue mage", 3, 90, Limited: true)];
        public int Equipped { get; private set; } = -1;
        public IReadOnlyList<GearsetInfo> Gearsets() => Sets;
        public bool EquipGearset(int id) { Equipped = id; return true; }
    }

    private static (TrophyRunner Runner, Classes Classes, FarmModeService Farm) Trophy(int mobLevel)
    {
        var world = new FakeTravelWorld { TerritoryId = 1 };
        world.Attuned[7] = (155, Vector3.Zero);
        var farm = new FarmModeService(null!, null!, null!, null!, null!, _ => 0, null!, null!, null!, null!, null!);
        var positions = new HuntPositions("no such file", null!, _ => { });
        positions.Add(9, new HuntSpots(155, [Vector2.Zero], mobLevel, 5));
        var classes = new Classes();
        farm.Profile.ItemId = Skin;
        farm.Profile.TargetCount = 3;
        farm.Profile.AddMob(9, "Billygoat");
        var runner = new TrophyRunner(farm, positions, new SpotTravel(new Traveller(world), world, (_, _) => null), world, classes,
            () => FightAs.Tank, (_, _) => null, () => 100f, () => 40, () => false, () => null, _ => { });
        return (runner, classes, farm);
    }

    [Fact]
    public void A_request_is_fought_on_the_highest_combat_class_whatever_the_window_is_set_to()
    {
        var (runner, classes, _) = Trophy(mobLevel: 46);
        Assert.Null(runner.StartRequested());
        Assert.Equal(2, classes.Equipped);         // the ninja: not the tank, not the limited job
        Assert.True(runner.IsRunning);
    }

    [Fact]
    public void Mobs_well_above_that_class_are_refused_and_named()
    {
        var (runner, classes, farm) = Trophy(mobLevel: 83);
        Assert.Contains("Billygoat is level 83, too high for ninja 80", runner.WhyNotRequested(farm.Profile.Mobs));
        Assert.NotNull(runner.StartRequested());
        Assert.Equal(-1, classes.Equipped);

        classes.Sets.RemoveAll(s => s.Role != 0);
        Assert.Equal("no gearset is saved for a combat class", runner.WhyNotRequested(farm.Profile.Mobs));
    }

    [Fact]
    public void A_zone_too_high_gives_way_to_one_that_is_not_even_when_standing_in_it()
    {
        TrophyCandidate[] mobs = [new(new FarmMob(1, "a"), [new HuntSpots(10, [Vector2.Zero], 48, 9), new HuntSpots(20, [Vector2.Zero], 30, 1)])];
        Assert.Equal(20u, TrophyRoute.Pick(mobs, 10, 30, _ => true, ceiling: 32)!.Zone.TerritoryId);
        Assert.Equal(10u, TrophyRoute.Pick(mobs, 10, 30, _ => true)!.Zone.TerritoryId);
        Assert.Null(TrophyRoute.Pick(mobs, 10, 20, _ => true, ceiling: 22));
    }
}
