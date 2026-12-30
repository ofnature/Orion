using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Plugin.Services;
using Dalamud.Game.ClientState.Objects;
using Orion.Config;
using Orion.Services.Game;
using Orion.Services.HuntLog;
using Orion.Services.Ipc;
using Orion.Services.Nav;

namespace Orion.Services.Farm;

/// <summary>
/// Farm mode: kill the profile's mobs around user-placed spots until X of an item is in the bag,
/// or until a hunt log target is filled. Copied out of Daedalus (v0.1.127), where it held the
/// external-combat override itself; here <see cref="IsRunning"/> feeds <c>Orion.IsBusy</c> and
/// Daedalus holds the override while that is true. Orion acquires targets (aggroed-on-us first,
/// then profile mobs leashed to the active spot), Daedalus's automation engage opens on them, and
/// Orion roams between spots via the navmesh when nothing is up. Single zone only — leaving the
/// zone stops the run (no teleporting by design). Design notes: Daedalus's docs/farm-mode.md.
/// </summary>
public sealed class FarmModeService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private const float AggroCleanupRangeYalms = 40f;
    private const float StallWarnMinutes = 5;

    private readonly OrionConfig _configuration;
    private readonly IObjectTable _objectTable;
    private readonly ITargetManager _targetManager;
    private readonly EnemyScanner _enemies;
    private readonly IVNavService _vNav;
    private readonly Func<uint, uint> _itemCount;
    private readonly HuntLogProgress _huntLog;
    private readonly DaedalusIpc _daedalus;
    private readonly IClientState _clientState;
    private readonly IFarmMountHelper _mount;
    private readonly IPluginLog _log;

    private readonly Stopwatch _pollClock = Stopwatch.StartNew();
    private int _spotIndex;
    private readonly PatrolLap _lap = new();
    private bool _atSpot;
    private DateTime _arrivedAtSpotUtc;
    private DateTime _lastProgressUtc;
    private ulong _lastEngagedTargetId;

    /// <summary>The engaged target turned on us or took damage: a fight, not just a target.</summary>
    private bool _foughtEngaged;
    private ulong _approachTargetId;

    /// <summary>The mob being travelled to and not targeted yet: too far off for a target to hold.</summary>
    private ulong _headingForId;
    private DateTime? _atTagRangeSinceUtc;

    // The walk to the active spot: whether a path was asked for, how far off the spot was then,
    // and whether the spot turned out to be somewhere the character cannot stand
    // (FarmRoamPolicy.SpotIsOutOfReach). Started over with each new spot and after each mob.
    private bool _legPathAsked;
    private float _legDistanceAtPath;
    private DateTime _legPathAtUtc;
    private bool _legSettled;
    private bool _rideQueuedPath;

    /// <summary>The ground this run keeps to while it roams; null on marked spots.</summary>
    private FarmArea? _area;

    // ---- v4 mounted travel state ----
    private const double MountCastTimeoutSeconds = 3.0;
    private const double MountGiveUpSeconds = 30.0;
    private const double DismountRetrySeconds = 2.0;
    private DateTime _lastDismountPressUtc = DateTime.MinValue;

    // A mob that could not be landed at, twice: nothing near it is taken again for a while.
    private const double PassOverSeconds = 60.0;
    private const float PassOverYalms = 10f;
    private readonly LandingWatch _landing = new();
    private Vector3 _passOverPlace;
    private DateTime _passOverUntilUtc = DateTime.MinValue;
    private DateTime? _mountCastRequestedUtc;
    private bool _mountCastRetried;
    private DateTime _suppressMountUntilUtc = DateTime.MinValue;
    private bool _flyFailedThisLeg;
    private bool _warnedSpecificMountFallback;

    /// <summary>User-facing progress/state notifications (Plugin routes these to chat).</summary>
    public event Action<string>? Notify;

    /// <summary>A run ended. True when it reached its goal, false when it was stopped short.</summary>
    public event Action<bool>? Ended;

    public FarmProfile Profile { get; } = new();
    public bool IsRunning { get; private set; }

    /// <summary>Live bag count for any item — the setup UI shows this before a run starts
    /// (<see cref="CurrentItemCount"/> only refreshes while running).</summary>
    public uint PeekItemCount(uint itemId) => itemId == 0 ? 0 : _itemCount(itemId);

    /// <summary>Kills the profile's hunt log target still wants (0 without one).</summary>
    public int HuntKillsLeft => Profile.Hunt is { } hunt ? _huntLog.KillsLeft(hunt) : 0;
    public string StatusLine { get; private set; } = "Idle";
    public int Kills { get; private set; }
    public uint CurrentItemCount { get; private set; }
    public int ActiveSpotIndex => _spotIndex;

    public FarmModeService(
        OrionConfig configuration,
        IObjectTable objectTable,
        ITargetManager targetManager,
        EnemyScanner enemies,
        IVNavService vNav,
        Func<uint, uint> itemCount,
        HuntLogProgress huntLog,
        DaedalusIpc daedalus,
        IClientState clientState,
        IFarmMountHelper mountHelper,
        IPluginLog log)
    {
        _configuration = configuration;
        _objectTable = objectTable;
        _targetManager = targetManager;
        _enemies = enemies;
        _vNav = vNav;
        _itemCount = itemCount;
        _huntLog = huntLog;
        _daedalus = daedalus;
        _clientState = clientState;
        _mount = mountHelper;
        _log = log;
    }

    /// <param name="area">
    /// The ground to keep to, for a run that roams: mobs are taken anywhere inside it, scanned for
    /// from wherever the character stands. Null keeps to the leash around the profile's spots.
    /// </param>
    public string? Start(FarmArea? area = null)
    {
        if (IsRunning)
            return "already running";
        if (!Profile.IsValid)
            return "profile incomplete — needs an item and a target count (or a hunt log target), at least one mob, and at least one spot";
        if (_clientState.TerritoryType != Profile.TerritoryId)
            return "wrong zone — the spots were placed in a different zone";
        if (!_vNav.IsAvailable)
            return "neither Ariadne nor vnavmesh is loaded — farm mode needs one to move between spots";
        if (Profile.Hunt is { } filled && _huntLog.KillsLeft(filled) == 0)
            return "that hunt log target is already filled";

        IsRunning = true;
        _area = area;
        _spotIndex = 0;
        _lap.Reset();
        _atSpot = false;
        ResetLeg();
        Kills = 0;
        _lastEngagedTargetId = 0;
        _headingForId = 0;
        _foughtEngaged = false;
        _lastProgressUtc = DateTime.UtcNow;
        _mountCastRequestedUtc = null;
        _mountCastRetried = false;
        _suppressMountUntilUtc = DateTime.MinValue;
        _passOverUntilUtc = DateTime.MinValue;
        _landing.Reset();
        _flyFailedThisLeg = false;
        _warnedSpecificMountFallback = false;
        CurrentItemCount = PeekItemCount(Profile.ItemId);
        Notify?.Invoke($"Farm started: {GoalText()}, {Profile.Mobs.Count} mob kind(s), {Profile.Spots.Count} spot(s).");
        _log.Info("[Farm] started: {0}, {1} mobs, {2} spots, territory {3}",
            GoalText(), Profile.Mobs.Count, Profile.Spots.Count, Profile.TerritoryId);
        return null;
    }

    public void Stop(string reason) => Stop(reason, completed: false);

    private void Stop(string reason, bool completed)
    {
        if (!IsRunning)
            return;

        IsRunning = false;
        StatusLine = "Idle";
        try
        {
            if (_vNav.IsPathRunning || _vNav.IsPathfindInProgress)
                _vNav.Stop();
        }
        catch
        {
            // vnav unload race — nothing to clean up.
        }
        Notify?.Invoke($"Farm stopped — {reason}. {GoalText()}, {Kills} kills this run.");
        _log.Info("[Farm] stopped: {0}", reason);
        Ended?.Invoke(completed);
    }

    /// <summary>The goal and how far along it is, for the chat lines.</summary>
    private string GoalText() => Profile.Hunt is { } hunt
        ? $"hunt log {hunt.MobName}, {_huntLog.KillsLeft(hunt)} of {hunt.Needed} left"
        : $"{Profile.ItemName} ×{Profile.TargetCount} (have {CurrentItemCount})";

    /// <summary>Framework-thread poll; internally throttled.</summary>
    public void Update()
    {
        if (!IsRunning)
            return;
        if (_pollClock.Elapsed < PollInterval)
            return;
        _pollClock.Restart();

        var player = _objectTable.LocalPlayer;
        if (player == null)
            return;

        if (player.CurrentHp == 0)
        {
            Stop("player died");
            return;
        }

        if (_clientState.TerritoryType != Profile.TerritoryId)
        {
            Stop("left the farm zone");
            return;
        }

        var newCount = PeekItemCount(Profile.ItemId);
        if (newCount != CurrentItemCount)
        {
            _log.Debug("[Farm] bag count {0} -> {1} (target {2})", CurrentItemCount, newCount, Profile.TargetCount);
            _lastProgressUtc = DateTime.UtcNow;
        }
        CurrentItemCount = newCount;
        if (Profile.Hunt is { } hunt)
        {
            if (_huntLog.KillsLeft(hunt) == 0)
            {
                Stop("hunt log target filled", completed: true);
                return;
            }
        }
        else if (FarmRoamPolicy.IsComplete(CurrentItemCount, Profile.TargetCount))
        {
            Stop("target count reached", completed: true);
            return;
        }

        // Raw hard-target check, deliberately without the attackability probe: it fails while the
        // target is still out of range, and the farm then never approached (Daedalus field bug).
        // The farm set this target itself; a live, targetable BattleNpc is enough to walk to.
        if (_targetManager.Target is Dalamud.Game.ClientState.Objects.Types.IBattleNpc { IsDead: false, IsTargetable: true } target)
        {
            if (target.GameObjectId != _lastEngagedTargetId)
                _foughtEngaged = false;
            _lastEngagedTargetId = target.GameObjectId;
            if (target.TargetObjectId == player.GameObjectId || target.CurrentHp < target.MaxHp)
                _foughtEngaged = true;
            _lastProgressUtc = DateTime.UtcNow;
            ApproachTarget(player, target);
            return;
        }

        // The target we took is no longer a live target. That is a kill only when the mob is dead:
        // a target that never took, was dropped by something else, or wandered off is not one.
        // (Counting every lost target ran the counter up with no mob in reach, 2026-11-19.)
        if (_lastEngagedTargetId != 0)
        {
            var mob = _objectTable.SearchById(_lastEngagedTargetId) as Dalamud.Game.ClientState.Objects.Types.IBattleNpc;
            if (FarmRoamPolicy.CountsAsKill(mob != null, mob is { IsDead: true } or { CurrentHp: 0 }, _foughtEngaged))
            {
                Kills++;
                _lastProgressUtc = DateTime.UtcNow;
            }
            _lastEngagedTargetId = 0;
            _foughtEngaged = false;

            // Roaming: the fight ended somewhere new. If nothing else is in sight from here, the
            // patrol carries on from the nearest point not searched yet, not back where it left off.
            if (_area != null && Profile.Spots.Count > 1)
            {
                _spotIndex = _lap.NearestLeft(player.Position, Profile.Spots);
                _atSpot = false;
            }
        }

        var spot = Profile.Spots[Math.Min(_spotIndex, Profile.Spots.Count - 1)];

        // Acquire: finish anything on us first, then the nearest profile mob, scanned for around
        // the character every poll, so after each kill the search starts from where it ended.
        // Roaming (an area set): out to the scan radius, any mob inside the area, and none outside
        // it however near, so mob after mob cannot lead the toon away (FarmRoamPolicy.InArea).
        // On marked spots: inside the leash of any spot or right beside the character
        // (FarmRoamPolicy.InReach).
        var playerPosition = player.Position;
        var area = _area;
        var candidate = _enemies.FindNearestAggroedEnemy(AggroCleanupRangeYalms, player)
            ?? _enemies.FindNearestEnemyByNameIds(
                Profile.MobNameIds,
                area != null ? FarmRoamPolicy.ScanYalms : Math.Max(FarmRoamPolicy.ScanYalms, Profile.LeashRadiusYalms),
                player,
                area != null
                    ? mob => !PassedOver(mob) && FarmRoamPolicy.InArea(mob, area.Centres, area.RadiusYalms)
                    : mob => !PassedOver(mob) && FarmRoamPolicy.InReach(mob, playerPosition, Profile.Spots, Profile.LeashRadiusYalms),
                Profile.Hunt != null ? Profile.HuntMaxLevel : 0);
        if (candidate != null)
        {
            ResetLeg(); // the fight will leave the character somewhere else
            var onTheWay = _headingForId == candidate.GameObjectId;
            var edge = Vector3.Distance(playerPosition, candidate.Position) - candidate.HitboxRadius - player.HitboxRadius;
            if (edge > FarmRoamPolicy.TakeTargetYalms)
            {
                // Go there first, and target it from near.
                if (!onTheWay)
                {
                    _headingForId = candidate.GameObjectId;
                    _flyFailedThisLeg = false; // new travel leg
                    if (_vNav.IsPathRunning)
                        _vNav.Stop();
                    _log.Info("[Farm] {0} is {1:F0}y off: going there", candidate.Name, edge);
                }
                ApproachTarget(player, candidate);
                return;
            }
            _headingForId = 0;
            _daedalus.RecordTargetWrite(candidate.GameObjectId);
            _targetManager.Target = candidate;
            // Remember the mob at ACQUISITION: high-level toons one-shot farm mobs inside a single
            // poll, so the "fighting" branch may never see the target alive — without this the
            // kill counter reads 0 on every fast-kill run. Whether it counts is decided when the
            // target is gone, by whether the mob is dead.
            _lastEngagedTargetId = candidate.GameObjectId;
            _foughtEngaged = false;
            if (!onTheWay)
            {
                _flyFailedThisLeg = false; // new travel leg
                if (_vNav.IsPathRunning)
                    _vNav.Stop();
            }
            StatusLine = $"Targeting {candidate.Name}";
            return;
        }

        if (_headingForId != 0)
        {
            // It is gone, killed by someone else or walked off: not on to where it was.
            _headingForId = 0;
            if (_vNav.IsPathRunning)
                _vNav.Stop();
        }

        Roam(player.Position, spot);

        if ((DateTime.UtcNow - _lastProgressUtc).TotalMinutes >= StallWarnMinutes)
        {
            Notify?.Invoke("Farm: no kills in a while — check the spot placement and mob list.");
            _lastProgressUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Farm-only pull tactic (deliberately not shared with any other movement system):
    /// walk to ranged tag distance, stand still while the rotation tags the mob, let it run to
    /// us and die on the way in (melee finishes when it arrives). If the tag window passes with
    /// no engagement (kits without a ranged attack, e.g. MNK), walk to melee reach instead.
    /// Uses only SimpleMove.PathfindAndMoveTo — the one vnavmesh endpoint proven on this install.
    /// </summary>
    private void ApproachTarget(
        Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter player,
        Dalamud.Game.ClientState.Objects.Types.IBattleNpc target)
    {
        // New target: reset the tag-window tracking.
        if (target.GameObjectId != _approachTargetId)
        {
            _approachTargetId = target.GameObjectId;
            _atTagRangeSinceUtc = null;
        }

        var toPlayer = player.Position - target.Position;
        var distance = toPlayer.Length();
        var edgeDistance = distance - target.HitboxRadius - player.HitboxRadius;

        // Mounted travel owns the long legs: mount up when the mob is far, ride/fly in, land and
        // dismount at DismountRange, then the normal tag/approach logic takes over on foot.
        if (HandleMountedTravel(target.Position, edgeDistance, destinationIsMob: true, target.Name?.TextValue ?? "target"))
            return;

        if (_atTagRangeSinceUtc == null && edgeDistance <= FarmRoamPolicy.TagRangeYalms)
            _atTagRangeSinceUtc = DateTime.UtcNow;

        // "Tagged" = the mob has turned on us (it targets the player) — from here it closes the
        // distance itself while the rotation shoots it.
        var engagedOnUs = target.TargetObjectId == player.GameObjectId;
        var secondsAtTagRange = _atTagRangeSinceUtc.HasValue
            ? (DateTime.UtcNow - _atTagRangeSinceUtc.Value).TotalSeconds
            : 0;

        switch (FarmRoamPolicy.DecideApproach(engagedOnUs, edgeDistance, secondsAtTagRange))
        {
            case FarmApproachAction.MoveToTagRange:
                MoveTowardTarget(target.Position, toPlayer, distance, target.HitboxRadius, player.HitboxRadius, FarmRoamPolicy.TagRangeYalms * 0.85f);
                StatusLine = $"Approaching {target.Name} (to tag range)";
                break;

            case FarmApproachAction.MoveToMelee:
                MoveTowardTarget(target.Position, toPlayer, distance, target.HitboxRadius, player.HitboxRadius, FarmRoamPolicy.MeleeStopYalms * 0.6f);
                StatusLine = $"Walking to {target.Name} (no ranged tag)";
                break;

            default:
                if (_vNav.IsPathRunning)
                    _vNav.Stop();
                StatusLine = engagedOnUs ? $"Fighting {target.Name}" : $"Tagging {target.Name}";
                break;
        }
    }

    private void MoveTowardTarget(Vector3 targetPosition, Vector3 toPlayer, float distance, float targetHitbox, float playerHitbox, float stopEdgeYalms)
    {
        // Re-path only when nav is idle (vNav stutter-step guard).
        if (_vNav.IsPathRunning || _vNav.IsPathfindInProgress)
            return;

        var stopPoint = distance > 0.5f
            ? targetPosition + toPlayer / distance * (targetHitbox + playerHitbox + stopEdgeYalms)
            : targetPosition;
        var result = _vNav.PathfindAndMoveTo(_vNav.SnapToFloor(stopPoint));
        if (result != VNavMoveResult.Queued)
            _log.Debug("[Farm] approach path not queued: {0}", result);
    }

    /// <summary>
    /// v4 mounted travel (docs/farm-mode.md §v4): one policy decision per tick, executed against
    /// vNav + the mount helper. Returns true when travel consumed the tick (casting the mount,
    /// riding, landing, dismounting); false hands the tick back to the normal ground logic.
    /// </summary>
    private bool HandleMountedTravel(Vector3 destination, float distanceYalms, bool destinationIsMob, string label)
    {
        var cfg = _configuration.Farm;
        var mounted = _mount.IsMounted;
        var castPending = _mountCastRequestedUtc.HasValue && !mounted;
        var suppressed = DateTime.UtcNow < _suppressMountUntilUtc;

        if (mounted && _mountCastRequestedUtc.HasValue)
        {
            // Cast landed — clear the wait state.
            _mountCastRequestedUtc = null;
            _mountCastRetried = false;
        }

        if (!mounted)
            _landing.Reset();
        _landing.Riding(DateTime.UtcNow, distanceYalms);

        var action = FarmMountPolicy.Decide(
            mounted,
            _mount.IsInFlight,
            _mount.IsInCombat,
            castPending,
            suppressed,
            distanceYalms,
            cfg.MountDistanceThresholdYalms,
            cfg.DismountRangeYalms,
            destinationIsMob,
            landingBlocked: _landing.RidingDown);

        switch (action)
        {
            case FarmTravelAction.CastMount:
                // Mount cast is ~1s and breaks on movement: halt nav this tick, cast on the next.
                if (_vNav.IsPathRunning || _vNav.IsPathfindInProgress)
                {
                    _vNav.Stop();
                    StatusLine = "Stopping to mount";
                    return true;
                }
                CastMount();
                StatusLine = "Calling mount";
                return true;

            case FarmTravelAction.AwaitMount:
                var waited = (DateTime.UtcNow - _mountCastRequestedUtc!.Value).TotalSeconds;
                if (waited >= MountCastTimeoutSeconds)
                {
                    if (!_mountCastRetried)
                    {
                        _mountCastRetried = true;
                        CastMount();
                    }
                    else
                    {
                        // Never loop-cast: give up on mounting for a while and walk this leg.
                        _mountCastRequestedUtc = null;
                        _mountCastRetried = false;
                        _suppressMountUntilUtc = DateTime.UtcNow.AddSeconds(MountGiveUpSeconds);
                        _log.Info("[Farm] mount cast never landed — walking for the next {0}s", MountGiveUpSeconds);
                        return false;
                    }
                }
                StatusLine = "Mounting...";
                return true;

            case FarmTravelAction.Ride:
                RideToward(destination, label);
                return true;

            case FarmTravelAction.LandThenDismount:
                // Airborne at the mob. Dismount pressed in the air is a descent: the mount flies
                // down, lands, and the next press gets off (what Demeter's travel does). A ground
                // path asked of the navmesh does NOT land a flying mount: the character hovered
                // over the mob, still mounted, and nothing attacked (2026-11-19).
                if (_vNav.IsPathRunning || _vNav.IsPathfindInProgress)
                    _vNav.Stop();
                PressDismount();
                WatchLanding(destination, label);
                StatusLine = $"Landing near {label}";
                return true;

            case FarmTravelAction.Dismount:
                if (_vNav.IsPathRunning || _vNav.IsPathfindInProgress)
                    _vNav.Stop();
                PressDismount();
                WatchLanding(destination, label);
                StatusLine = "Dismounting";
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Dismount, asked again every couple of seconds until it takes rather than every poll: in the
    /// air the first press only starts the descent, and a press landing in the gap while the
    /// mounted flag clears is eaten.
    /// </summary>
    private void PressDismount()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastDismountPressUtc).TotalSeconds < DismountRetrySeconds)
            return;
        _lastDismountPressUtc = now;
        _mount.TryDismount();
    }

    /// <summary>
    /// A descent stopped by a treetop goes nowhere however often Dismount is pressed. Ride down to the
    /// destination instead; blocked there as well, leave the mob and go on to the next spot.
    /// </summary>
    private void WatchLanding(Vector3 destination, string label)
    {
        if (_objectTable.LocalPlayer is not { } player || !_landing.Asked(DateTime.UtcNow, player.Position.Y))
            return;

        if (!_landing.GiveUp)
        {
            _log.Info("[Farm] cannot land near {0} from here ({1:F0}): riding down to it", label, player.Position);
            return;
        }

        _log.Info("[Farm] cannot land at {0} either: leaving it and going to the next spot", label);
        _landing.Reset();
        _passOverPlace = destination;
        _passOverUntilUtc = DateTime.UtcNow.AddSeconds(PassOverSeconds);
        _targetManager.Target = null;
        _lastEngagedTargetId = 0;
        _foughtEngaged = false;
        _spotIndex = _lap.Next(_spotIndex, Profile.Spots.Count);
        _atSpot = false;
        ResetLeg();
    }

    private bool PassedOver(Vector3 mob)
        => DateTime.UtcNow < _passOverUntilUtc && FarmRoamPolicy.Flat(mob, _passOverPlace) <= PassOverYalms;

    private void CastMount()
    {
        var cfg = _configuration.Farm;
        var useSpecific = FarmMountPolicy.UseSpecificMount(
            cfg.MountMode, cfg.SpecificMountId, _mount.IsMountUnlocked(cfg.SpecificMountId));

        if (cfg.MountMode == FarmMountMode.Specific && cfg.SpecificMountId != 0
            && !useSpecific && !_warnedSpecificMountFallback)
        {
            _warnedSpecificMountFallback = true;
            Notify?.Invoke("Farm: selected mount is not unlocked on this character — using Mount Roulette.");
        }

        if (_mount.TryMount(useSpecific, cfg.SpecificMountId, out var detail))
        {
            _mountCastRequestedUtc = DateTime.UtcNow;
            _log.Debug("[Farm] mount cast issued ({0})", detail);
        }
        else
        {
            // Cast refused (status gate / combat re-check) — don't spin on it this leg.
            _suppressMountUntilUtc = DateTime.UtcNow.AddSeconds(MountGiveUpSeconds);
            _log.Debug("[Farm] mount cast refused: {0}", detail);
        }
    }

    private void RideToward(Vector3 destination, string label)
    {
        if (_vNav.IsPathRunning || _vNav.IsPathfindInProgress)
        {
            StatusLine = $"Riding to {label}";
            return;
        }

        var fly = cfgFlyAllowed();
        var result = _vNav.PathfindAndMoveTo(fly ? destination : _vNav.SnapToFloor(destination), fly);
        if (result != VNavMoveResult.Queued && fly)
        {
            // Fly pathing failed (mesh/attunement edge) — fall back to ground for this leg.
            _flyFailedThisLeg = true;
            result = _vNav.PathfindAndMoveTo(_vNav.SnapToFloor(destination), fly: false);
        }

        if (result != VNavMoveResult.Queued)
            _log.Debug("[Farm] mounted path not queued: {0}", result);
        _rideQueuedPath = true;

        StatusLine = fly && !_flyFailedThisLeg ? $"Flying to {label}" : $"Riding to {label}";

        bool cfgFlyAllowed() =>
            _configuration.Farm.FlyWhenPossible && !_flyFailedThisLeg && _mount.CanFlyInCurrentZone();
    }

    private void ResetLeg()
    {
        _legPathAsked = false;
        _legSettled = false;
    }

    /// <summary>
    /// A path to the active spot was asked for. Only the first ask, and one made from nearer than
    /// the last, starts the clock again: an ask that got nowhere must not hide the one before it.
    /// </summary>
    private void NoteSpotPath(float distance)
    {
        if (_legPathAsked && distance > _legDistanceAtPath - FarmRoamPolicy.ProgressYalms)
            return;
        _legPathAsked = true;
        _legDistanceAtPath = distance;
        _legPathAtUtc = DateTime.UtcNow;
    }

    private void Roam(Vector3 playerPosition, Vector3 spot)
    {
        var now = DateTime.UtcNow;
        var distance = FarmRoamPolicy.Flat(playerPosition, spot);
        var navBusy = _vNav.IsPathRunning || _vNav.IsPathfindInProgress;

        if (!_legSettled && distance > FarmRoamPolicy.ArriveToleranceYalms
            && FarmRoamPolicy.SpotIsOutOfReach(
                navBusy, _legPathAsked, (now - _legPathAtUtc).TotalSeconds, _legDistanceAtPath, distance))
        {
            _legSettled = true;
            _log.Info("[Farm] spot {0} cannot be reached: staying {1:F0}y short of it", _spotIndex + 1, distance);
        }

        var wasAtSpot = _atSpot;
        _atSpot = distance <= FarmRoamPolicy.ArriveToleranceYalms || _legSettled;
        if (_atSpot && !wasAtSpot)
            _arrivedAtSpotUtc = now;

        var idleSeconds = _atSpot ? (now - _arrivedAtSpotUtc).TotalSeconds : 0;

        // Nothing left to travel once the character is as near the spot as it gets.
        var toGo = _atSpot ? 0f : distance;

        // Long spot legs travel mounted (fly where legal); short hops walk as before.
        _rideQueuedPath = false;
        if (HandleMountedTravel(spot, toGo, destinationIsMob: false, $"spot {_spotIndex + 1}/{Profile.Spots.Count}"))
        {
            if (_rideQueuedPath)
                NoteSpotPath(distance);
            return;
        }

        // Roaming moves on from an empty point quickly; a camp on marked spots waits for respawns.
        double wait = _configuration.Farm.RespawnWaitSeconds;
        if (_area != null)
            wait = Math.Min(wait, FarmRoamPolicy.PatrolPauseSeconds);

        switch (FarmRoamPolicy.Decide(navBusy, toGo, idleSeconds, wait, Profile.Spots.Count))
        {
            case FarmRoamAction.MoveToSpot:
                _vNav.PathfindAndMoveTo(_vNav.SnapToFloor(spot));
                NoteSpotPath(distance);
                StatusLine = $"Moving to spot {_spotIndex + 1}/{Profile.Spots.Count}";
                break;

            case FarmRoamAction.AdvanceSpot:
                _spotIndex = _lap.Next(_spotIndex, Profile.Spots.Count);
                _atSpot = false;
                ResetLeg();
                _flyFailedThisLeg = false; // new travel leg
                StatusLine = $"Roaming to spot {_spotIndex + 1}/{Profile.Spots.Count}";
                break;

            default:
                StatusLine = _atSpot
                    ? $"Waiting for respawns at spot {_spotIndex + 1}/{Profile.Spots.Count}"
                    : StatusLine;
                break;
        }
    }

    public void Dispose()
    {
        Stop("plugin unloading");
    }
}
