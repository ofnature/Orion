using System;
using System.Linq;
using System.Numerics;
using Orion.Services.Travel;

namespace Orion.Services.Game;

/// <summary>
/// A stop at a city vendor for Gysahl Greens, on the way to the mobs. The runs ask before they set
/// off (<see cref="Begin"/>) and carry on when <see cref="Tick"/> says it is over. It never stops a
/// run: greens that cannot be bought are said, and the run goes without.
/// </summary>
public sealed class GreensTrip
{
    private enum Phase { Idle, Travelling, Opening, Buying }

    private sealed record Vendor(uint NpcId, uint ShopId, uint TerritoryId, Vector3 Position, string Name);

    /// <summary>One in each starting city, so every character has attuned to at least one. Nearest their crystals first.</summary>
    private static readonly Vendor[] Vendors =
    [
        new(1001787, 262158, 129, new Vector3(-62.1f, 18.0f, 9.4f), "Bango Zango in Limsa Lominsa"),
        new(1001276, 262151, 132, new Vector3(14.0f, 0.1f, 2.1f), "Maisenta in Gridania"),
        new(1004417, 262164, 130, new Vector3(-33.6f, 9.1f, -84.3f), "Roarich in Ul'dah"),
    ];

    /// <summary>The most the bags are filled to: a shop sells 99 at a time, so one order always does.</summary>
    public const int Most = 99;

    private const int Price = 36;

    /// <summary>A walk that gave out this near the vendor still tries the shop: some stand behind a counter.</summary>
    private const float TryFrom = 7f;

    private static readonly TimeSpan OpenGap = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OpenMax = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan BuyMax = TimeSpan.FromSeconds(15);

    /// <summary>After a trip that came to nothing: a hunting list asks before every item.</summary>
    private static readonly TimeSpan RestAfterFailure = TimeSpan.FromMinutes(30);

    private readonly ITravel _travel;
    private readonly ITravelWorld _world;
    private readonly IGilShop _shop;
    private readonly Func<uint, int> _held;
    private readonly Func<bool> _wanted;
    private readonly Func<(int At, int UpTo)> _amounts;
    private readonly Action<string> _say;

    private Phase _phase;
    private DateTime _phaseStart;
    private DateTime _lastAsk;
    private DateTime _restUntil;
    private Vendor _vendor = Vendors[0];
    private int _heldBefore;

    /// <param name="wanted">The setting is on and the character has a companion to feed.</param>
    /// <param name="amounts">Shop with this many or fewer in the bags, and fill them up to this many.</param>
    public GreensTrip(ITravel travel, ITravelWorld world, IGilShop shop, Func<uint, int> held, Func<bool> wanted,
        Func<(int At, int UpTo)> amounts, Action<string> say)
    {
        _travel = travel;
        _world = world;
        _shop = shop;
        _held = held;
        _wanted = wanted;
        _amounts = amounts;
        _say = say;
    }

    public string StatusLine => $"Buying Gysahl Greens from {_vendor.Name}";

    /// <summary>Greens are low, and there is a vendor to reach and a way on to where the run is going.</summary>
    public bool Needed(uint thenTo) => _wanted() && _world.UtcNow >= _restUntil && Held <= _amounts().At && Held < UpTo && _shop.Gil >= Price
                                       && _world.RouteTo(thenTo, Vector3.Zero) is not null && Reachable() is not null;

    /// <summary>Sets off if it is needed. False when it is not: go straight on.</summary>
    /// <param name="thenTo">The territory the run goes to afterwards.</param>
    public bool Begin(uint thenTo)
    {
        if (!Needed(thenTo))
            return false;
        _vendor = Reachable()!;
        _heldBefore = Held;
        _travel.Begin(_vendor.TerritoryId, _vendor.Position, fly: false, land: false, Traveller.DefaultStopDistance);
        _say($"{Held} Gysahl Greens left — buying some from {_vendor.Name} first.");
        Enter(Phase.Travelling);
        return true;
    }

    /// <summary>True while it is still at it.</summary>
    public bool Tick()
    {
        var now = _world.UtcNow;
        switch (_phase)
        {
            case Phase.Travelling:
                var status = _travel.Tick();
                if (status == TravelStatus.Running)
                    break;
                if (status == TravelStatus.Done || (_world.TerritoryId == _vendor.TerritoryId
                                                    && Vector3.Distance(_world.PlayerPosition, _vendor.Position) <= TryFrom))
                    Enter(Phase.Opening);
                else
                    GiveUp(_travel.FailReason);
                break;

            case Phase.Opening:
                if (_shop.IsOpen(_vendor.ShopId))
                    Enter(Phase.Buying);
                else if (now - _phaseStart > OpenMax)
                    GiveUp("the shop did not open");
                else if (now - _lastAsk >= OpenGap)
                {
                    _lastAsk = now;
                    _shop.Open(_vendor.NpcId, _vendor.ShopId);
                }
                break;

            case Phase.Buying:
                if (Held > _heldBefore)
                {
                    _shop.Close();
                    // All the gil there was bought too few: the next run would only be back for one or two more.
                    if (Held <= _amounts().At)
                        _restUntil = now + RestAfterFailure;
                    _say($"Gysahl Greens bought: {Held} in the bags.");
                    _phase = Phase.Idle;
                }
                else if (now - _phaseStart > BuyMax)
                    GiveUp("the purchase did not go through (are the bags full?)");
                else if (_lastAsk == default && !_shop.IsBuying(_vendor.ShopId))
                {
                    // Asked for once: a second order on top of a slow first would be paid for too.
                    _lastAsk = now;
                    _shop.Buy(_vendor.ShopId, ChocoboKeeper.GysahlGreens, Math.Min(UpTo - Held, _shop.Gil / Price));
                }
                break;
        }
        return _phase != Phase.Idle;
    }

    public void Cancel()
    {
        if (_phase == Phase.Travelling)
            _travel.Cancel();
        else if (_phase != Phase.Idle)
            _shop.Close();
        _phase = Phase.Idle;
    }

    private int UpTo => Math.Min(_amounts().UpTo, Most);

    private int Held => _held(ChocoboKeeper.GysahlGreens);

    private Vendor? Reachable()
        => Vendors.FirstOrDefault(v => v.TerritoryId == _world.TerritoryId)
           ?? Vendors.FirstOrDefault(v => _world.RouteTo(v.TerritoryId, v.Position) is not null);

    private void GiveUp(string why)
    {
        Cancel();
        _restUntil = _world.UtcNow + RestAfterFailure;
        _say($"No Gysahl Greens bought from {_vendor.Name}: {why}. Going on without.");
    }

    private void Enter(Phase phase)
    {
        _phase = phase;
        _phaseStart = _world.UtcNow;
        _lastAsk = default;
    }
}
