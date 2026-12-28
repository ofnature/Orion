using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Orion.Services.Game;
using Orion.Services.HuntLog;
using Orion.Services.Travel;

namespace Orion.Services.Farm;

/// <summary>
/// Trophy Hunt's start: switches to the class chosen to fight on, then either farms the spots the
/// player marked or, with none marked, picks a zone one of the mobs has been seen in
/// (<see cref="TrophyRoute"/>), goes there (<see cref="SpotTravel"/>), marks a patrol around the
/// recorded spots (<see cref="SearchPoints"/>), and starts farm mode. From then on the run is farm
/// mode's own; this is only busy while it switches and travels.
/// </summary>
public sealed class TrophyRunner : IDisposable
{
    private enum Phase { Idle, Switching, Shopping, Travelling }

    /// <summary>A gearset change shows in the class within a moment; past this it did not take.</summary>
    private static readonly TimeSpan SwitchTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How far above the fighting class a mob may be on a hunt nobody is watching.</summary>
    internal const int RequestedAbove = 2;

    private readonly FarmModeService _farm;
    private readonly HuntPositions _positions;
    private readonly SpotTravel _travel;
    private readonly ITravelWorld _world;
    private readonly IFightClassWorld _classes;
    private readonly Func<FightAs> _fightAs;
    private readonly Func<float, float, Vector3?> _floorAt;
    private readonly Func<float> _searchRadius;
    private readonly Func<int> _playerLevel;
    private readonly Func<bool> _otherRunBusy;
    private readonly Func<string?> _missingPlugin;
    private readonly Action<string> _say;
    private readonly GreensTrip? _greens;

    private Phase _phase;
    private TrophyLeg? _leg;

    // The patrol this marked on its last trip and the area it goes with, to tell its own spots
    // from ones the player marked.
    private Vector3[] _patrol = [];
    private uint _patrolTerritory;
    private FarmArea? _area;
    private GearsetInfo _switchingTo;
    /// <summary>The start in hand was asked for by another plugin.</summary>
    private bool _requested;
    private DateTime _switchStarted;

    public bool IsRunning => _phase != Phase.Idle;

    public string StatusLine => _phase switch
    {
        Phase.Switching => $"Switching to {_switchingTo.ClassName}",
        Phase.Shopping => _greens!.StatusLine,
        Phase.Travelling => _travel.StatusLine,
        _ => "Idle",
    };

    /// <param name="floorAt">The floor of the current zone's mesh at a world X and Z, or null.</param>
    /// <param name="searchRadius">How far around each recorded spot the patrol reaches, in yalms.</param>
    /// <param name="greens">The stop for Gysahl Greens on the way to the mobs.</param>
    /// <param name="otherRunBusy">Something else of Orion's is driving the character (the hunt log run).</param>
    public TrophyRunner(
        FarmModeService farm,
        HuntPositions positions,
        SpotTravel travel,
        ITravelWorld world,
        IFightClassWorld classes,
        Func<FightAs> fightAs,
        Func<float, float, Vector3?> floorAt,
        Func<float> searchRadius,
        Func<int> playerLevel,
        Func<bool> otherRunBusy,
        Func<string?> missingPlugin,
        Action<string> say,
        GreensTrip? greens = null)
    {
        _farm = farm;
        _positions = positions;
        _travel = travel;
        _world = world;
        _classes = classes;
        _fightAs = fightAs;
        _floorAt = floorAt;
        _searchRadius = searchRadius;
        _playerLevel = playerLevel;
        _otherRunBusy = otherRunBusy;
        _missingPlugin = missingPlugin;
        _say = say;
        _greens = greens;
    }

    /// <summary>The gearset START would fight on, or null when it keeps the class being played.</summary>
    public GearsetInfo? FightClass()
        => _fightAs() is var choice && choice == FightAs.Current
            ? null
            : FightClassPicker.Pick(_classes.Gearsets(), choice, _classes.CurrentClassJob);

    /// <summary>Where a start would go for the mobs listed now, or null when none can be placed and reached.</summary>
    public TrophyLeg? Plan() => Plan(_farm.Profile.Mobs, FightClass()?.Level ?? _playerLevel(), ceiling: null);

    private TrophyLeg? Plan(IReadOnlyList<FarmMob> mobs, int level, int? ceiling)
    {
        var candidates = new List<TrophyCandidate>();
        foreach (var mob in mobs)
        {
            var zones = _positions.For(mob.NameId);
            if (zones.Count > 0)
                candidates.Add(new TrophyCandidate(mob, zones));
        }

        // The zone is chosen for the class that will do the fighting, not the one standing here.
        return TrophyRoute.Pick(
            candidates, _world.TerritoryId, level, territory => _world.RouteTo(territory, Vector3.Zero) is not null, ceiling);
    }

    private GearsetInfo? HighestClass() => FightClassPicker.Highest(_classes.Gearsets(), _classes.CurrentClassJob);

    private TrophyLeg? PlanRequested(IReadOnlyList<FarmMob> mobs, int level) => Plan(mobs, level, level + RequestedAbove);

    /// <summary>
    /// Why a hunt for these mobs could not be run for another plugin, or null when it could: it is
    /// fought on the highest combat class, and never against mobs well above it.
    /// </summary>
    public string? WhyNotRequested(IReadOnlyList<FarmMob> mobs)
    {
        if (_missingPlugin() is { } missing)
            return $"{missing} is not loaded";
        if (HighestClass() is not { } set)
            return "no gearset is saved for a combat class";
        if (PlanRequested(mobs, set.Level) is not null)
            return null;
        return Plan(mobs, set.Level, ceiling: null) is { } above
            ? $"{above.Mob.Name} is level {above.Zone.Level}, too high for {set.ClassName} {set.Level}"
            : "none of the mobs that drop it has a recorded position in a zone this character can reach";
    }

    /// <summary>Starts a hunt another plugin asked for, on the highest combat class. Returns why not, or null when it started.</summary>
    public string? StartRequested()
    {
        if (IsRunning || _farm.IsRunning || _otherRunBusy())
            return "another run is going";
        if (WhyNotRequested(_farm.Profile.Mobs) is { } why)
            return why;
        _requested = true;
        return OnClass(HighestClass()!.Value);
    }

    /// <summary>Starts the run. Returns why not, or null when it started.</summary>
    public string? Start()
    {
        var profile = _farm.Profile;
        if (IsRunning)
            return "already on the way";
        _requested = false;
        if (_farm.IsRunning || _otherRunBusy())
            return "another run is going — stop it first";
        if (profile.Hunt != null || profile.ItemId == 0 || profile.TargetCount <= 0 || profile.Mobs.Count == 0)
            return "needs an item, a target count and at least one mob";

        var marked = profile.Spots.Count > 0;
        if (!marked)
        {
            if (_missingPlugin() is { } missing)
                return $"{missing} is not loaded — travelling to the mobs needs Lifestream and Ariadne (or mark a spot yourself)";
            if (Plan() is null)
                return "none of the listed mobs has a recorded position in a zone this character can reach — mark a spot yourself";
        }

        var choice = _fightAs();
        if (choice != FightAs.Current)
        {
            if (FightClass() is not { } set)
                return $"no gearset is saved for a {FightClassPicker.RoleName(choice)} class — save one, or set \"Fight as\" to the current class";

            return OnClass(set);
        }

        return Go();
    }

    /// <summary>Onto the class first, where it is not the one being played; then off.</summary>
    private string? OnClass(GearsetInfo set)
    {
        if (set.ClassJobId == _classes.CurrentClassJob)
            return Go();
        if (!_classes.EquipGearset(set.Id))
            return $"the game refused the switch to {set.ClassName} — try again out of combat";
        _switchingTo = set;
        _switchStarted = _world.UtcNow;
        _phase = Phase.Switching;
        _say($"Trophy Hunt: switching to {set.ClassName} (level {set.Level}).");
        return null;
    }

    /// <summary>On the right class: farm the marked spots, or set off for the mobs.</summary>
    private string? Go()
    {
        _phase = Phase.Idle;
        var profile = _farm.Profile;
        if (profile.Spots.Count > 0)
        {
            // Spots still as Orion marked them on the last trip: the same roaming run again.
            // Spots the player marked or changed: a camp on them, kept to the leash.
            var own = _area != null && profile.TerritoryId == _patrolTerritory && profile.Spots.SequenceEqual(_patrol);
            // Out of greens with only Orion's own spots marked: off by way of the shop, and marked again on arrival.
            if (!own || _greens?.Needed(_patrolTerritory) != true || _missingPlugin() is not null || Plan() is null)
                return _farm.Start(own ? _area : null);
            profile.Spots.Clear();
        }

        if ((_requested ? PlanRequested(profile.Mobs, HighestClass()?.Level ?? _playerLevel()) : Plan()) is not { } leg)
            return "none of the listed mobs has a recorded position in a zone this character can reach — mark a spot yourself";

        // Chosen before the shop: standing in a zone the mobs live in is what picks it.
        _leg = leg;
        if (_greens?.Begin(leg.Zone.TerritoryId) == true)
            _phase = Phase.Shopping;
        else
            Depart(leg);
        return null;
    }

    private void Depart(TrophyLeg leg)
    {
        _phase = Phase.Travelling;
        _travel.Begin(leg.Zone, leg.Mob.Name);
        _say($"Trophy Hunt: heading to {Zones.Describe(leg.Zone.TerritoryId)} for {leg.Mob.Name}.");
    }

    /// <summary>Framework-thread tick.</summary>
    public void Tick()
    {
        if (!IsRunning)
            return;
        if (_world.IsDead)
        {
            Stop("the character died");
            return;
        }

        if (_phase == Phase.Switching)
        {
            if (_classes.CurrentClassJob == _switchingTo.ClassJobId)
            {
                if (Go() is { } error)
                    _say($"Trophy Hunt: on {_switchingTo.ClassName}, but the run would not start — {error}.");
            }
            else if (_world.UtcNow - _switchStarted > SwitchTimeout)
            {
                Stop($"the class did not change to {_switchingTo.ClassName}");
            }
            return;
        }

        if (_phase == Phase.Shopping)
        {
            if (!_greens!.Tick())
                Depart(_leg!);
            return;
        }

        switch (_travel.Tick())
        {
            case TravelStatus.Done:
                // Arrived: a patrol around the recorded spots becomes the profile's, and farm mode
                // takes it from here.
                _phase = Phase.Idle;
                var profile = _farm.Profile;
                var radius = _searchRadius();
                _patrol = SearchPoints.Around(_travel.Spots, _floorAt, radius).ToArray();
                _patrolTerritory = _leg!.Zone.TerritoryId;
                _area = new FarmArea(_travel.Spots.ToArray(), SearchPoints.AreaRadius(radius));
                profile.Spots.Clear();
                profile.Spots.AddRange(_patrol);
                profile.TerritoryId = (ushort)_patrolTerritory;
                if (_farm.Start(_area) is { } error)
                    _say($"Trophy Hunt: arrived, but the farm would not start — {error}.");
                break;

            case TravelStatus.Failed:
                Stop(_travel.FailReason);
                break;
        }
    }

    public void Stop(string reason)
    {
        if (!IsRunning)
            return;

        _phase = Phase.Idle;
        _travel.Cancel();
        _greens?.Cancel();
        _say($"Trophy Hunt: stopped before the farm began — {reason}.");
    }

    public void Dispose() => Stop("plugin unloading");
}
