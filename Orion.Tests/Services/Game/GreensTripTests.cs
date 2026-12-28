using System.Numerics;
using Orion.Services.Farm;
using Orion.Services.Game;
using Orion.Services.HuntLog;
using Orion.Services.Travel;
using Xunit;

namespace Orion.Tests.Services.Game;

public class GreensTripTests
{
    private const uint Gridania = 132, Shroud = 148, Skin = 5296;

    private sealed class Shop : IGilShop
    {
        public int Greens { get; set; }
        public int Gil { get; set; } = 50_000;
        public bool Opens { get; set; } = true;
        public bool Delivers { get; set; } = true;
        public bool Opened { get; private set; }
        public (uint Vendor, uint Shop) Asked { get; private set; }
        public List<int> Orders { get; } = [];
        public bool IsOpen(uint shopId) => Opened && shopId == Asked.Shop;
        public void Open(uint vendorId, uint shopId) { Asked = (vendorId, shopId); Opened = Opens; }
        public void Buy(uint shopId, uint itemId, int count)
        {
            Assert.Equal(ChocoboKeeper.GysahlGreens, itemId);
            Orders.Add(count);
            if (Delivers) { Greens += count; Gil -= 36 * count; }
        }
        public bool IsBuying(uint shopId) => false;
        public void Close() => Opened = false;
    }

    private readonly Shop _shop = new();
    private readonly List<string> _said = [];
    private readonly FakeTravelWorld _world = new() { TerritoryId = Shroud, ArriveOnMove = true, CanMountHere = false };
    private bool _wanted = true;

    public GreensTripTests()
    {
        _world.Attuned[2] = (Gridania, new Vector3(30, 0, 30));
        _world.Attuned[3] = (Shroud, Vector3.Zero);
    }

    private GreensTrip Trip() => new(new Traveller(_world), _world, _shop, _ => _shop.Greens, () => _wanted, () => (20, 99), _said.Add);

    private void Finish(GreensTrip trip)
    {
        for (var i = 0; i < 400 && trip.Tick(); i++) _world.Advance(0.5);
        Assert.False(trip.Tick());
    }

    [Fact]
    public void It_goes_to_the_vendor_in_the_city_attuned_to_and_fills_up_once()
    {
        _shop.Greens = 20;
        var trip = Trip();
        Assert.True(trip.Begin(Shroud));
        Finish(trip);
        Assert.Equal((1001276u, 262151u), _shop.Asked);
        Assert.Equal(Gridania, _world.TerritoryId);
        Assert.Equal([79], _shop.Orders);
        Assert.Equal(99, _shop.Greens);
        Assert.False(_shop.Opened);
        Assert.False(trip.Begin(Shroud));
    }

    [Fact]
    public void It_does_not_go_when_there_is_no_call_to_or_no_way_there_or_on()
    {
        var trip = Trip();
        _shop.Greens = 21;
        Assert.False(trip.Begin(Shroud));
        _shop.Greens = 0; _wanted = false;
        Assert.False(trip.Begin(Shroud));
        _wanted = true; _shop.Gil = 35;
        Assert.False(trip.Begin(Shroud));
        _shop.Gil = 1000;
        Assert.False(trip.Begin(999));            // standing where nothing leads back to
        _world.Attuned.Remove(2);
        Assert.False(trip.Begin(Shroud));
    }

    [Fact]
    public void Little_gil_buys_what_it_can()
    {
        _shop.Gil = 200;
        var trip = Trip();
        trip.Begin(Shroud);
        Finish(trip);
        Assert.Equal([5], _shop.Orders);
        _shop.Gil = 200;
        Assert.False(trip.Begin(Shroud));         // still low, but not straight back for a handful more
    }

    [Theory]
    [InlineData(false, true, 0, "the shop did not open")]
    [InlineData(true, false, 1, "the purchase did not go through")]
    public void A_trip_that_comes_to_nothing_is_said_closed_and_left_for_half_an_hour(bool opens, bool delivers, int orders, string why)
    {
        (_shop.Opens, _shop.Delivers) = (opens, delivers);
        var trip = Trip();
        trip.Begin(Shroud);
        Finish(trip);
        Assert.Contains(why, _said[^1]);
        Assert.Equal(orders, _shop.Orders.Count);     // never paid for twice
        Assert.False(_shop.Opened);
        Assert.False(trip.Begin(Shroud));
        _world.Advance(31 * 60);
        Assert.True(trip.Begin(Shroud));
    }

    private sealed class Classes : IFightClassWorld
    {
        public uint CurrentClassJob => 30;
        public IReadOnlyList<GearsetInfo> Gearsets() => [new(2, 30, "ninja", 2, 80)];
        public bool EquipGearset(int id) => true;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_hunt_shops_first_then_goes_to_the_zone_it_chose_before_shopping(bool shopWorks)
    {
        _shop.Opens = shopWorks;
        // Two zones have the goat; the one stood in is picked, though the other is better reported.
        _world.Attuned[4] = (155, Vector3.Zero);
        var farm = new FarmModeService(null!, null!, null!, null!, null!, _ => 0, null!, null!, null!, null!, null!);
        var positions = new HuntPositions("no such file", null!, _ => { });
        positions.Add(9, new HuntSpots(155, [Vector2.Zero], 40, 50));
        positions.Add(9, new HuntSpots(Shroud, [Vector2.Zero], 40, 1));
        farm.Profile.ItemId = Skin;
        farm.Profile.TargetCount = 3;
        farm.Profile.AddMob(9, "Billygoat");
        var runner = new TrophyRunner(farm, positions, new SpotTravel(new Traveller(_world), _world, (_, _) => null), _world, new Classes(),
            () => FightAs.Current, (_, _) => null, () => 100f, () => 80, () => false, () => null, _said.Add, Trip());

        Assert.Null(runner.Start());
        Assert.Contains("Gysahl Greens", runner.StatusLine);
        Assert.True(runner.IsRunning);
        for (var i = 0; i < 400 && !_said.Any(s => s.Contains("heading to")); i++) { runner.Tick(); _world.Advance(0.5); }
        Assert.Equal(Gridania, _world.TerritoryId);
        Assert.Equal(shopWorks ? 99 : 0, _shop.Greens);
        for (var i = 0; i < 20 && _world.TerritoryId == Gridania; i++) { runner.Tick(); _world.Advance(0.5); }
        Assert.Equal(Shroud, _world.TerritoryId);
    }

    [Fact]
    public void Stopping_on_the_way_stops_the_trip()
    {
        _world.ArriveOnMove = false;
        var trip = Trip();
        trip.Begin(Shroud);
        for (var i = 0; i < 20; i++) { trip.Tick(); _world.Advance(0.5); }
        trip.Cancel();
        Assert.False(trip.Tick());
        Assert.False(_world.IsMoving);
        Assert.Empty(_shop.Orders);
    }
}
