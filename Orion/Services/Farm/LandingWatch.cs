using System;

namespace Orion.Services.Farm;

/// <summary>
/// Whether getting off the mount is getting anywhere. Dismount pressed in the air is a descent, and
/// a treetop under the mount stops it: a character hung in one in the North Shroud for minutes, Dismount
/// pressed every two seconds (2026-12-26). A descent that is blocked is flown down instead, to the
/// destination itself; blocked there too, the mob is left alone (<see cref="GiveUp"/>).
/// </summary>
public sealed class LandingWatch
{
    /// <summary>A descent that has not lost <see cref="DropYalms"/> in this long is blocked.</summary>
    public const double BlockedSeconds = 4.0;
    public const float DropYalms = 1f;

    /// <summary>How near the destination the ride down ends, and the most it is given.</summary>
    public const float RideDownToYalms = 3f;
    public const double RideDownSeconds = 15.0;

    private const double AskGapSeconds = 2.0;
    private const int MaxBlocks = 2;

    private DateTime? _since;
    private DateTime _lastAsk;
    private float _height;
    private DateTime _rideUntil;
    private int _blocks;

    /// <summary>Ride on rather than dismount: the place under the mount cannot be landed on.</summary>
    public bool RidingDown { get; private set; }

    /// <summary>Off the mount, or a new destination.</summary>
    public void Reset()
    {
        _since = null;
        _blocks = 0;
        RidingDown = false;
    }

    /// <summary>Getting off was asked for this tick. True when it has just turned out to be blocked.</summary>
    public bool Asked(DateTime now, float height)
    {
        if (_since == null || (now - _lastAsk).TotalSeconds > AskGapSeconds || height < _height - DropYalms)
        {
            _since = now;
            _height = height;
        }

        _lastAsk = now;
        if ((now - _since.Value).TotalSeconds < BlockedSeconds)
            return false;

        _since = null;
        _blocks++;
        RidingDown = true;
        _rideUntil = now.AddSeconds(RideDownSeconds);
        return true;
    }

    /// <summary>Blocked again after riding down to it: this one cannot be landed at.</summary>
    public bool GiveUp => _blocks >= MaxBlocks;

    /// <summary>Called each tick with what is left to ride; ends the ride down once there, or out of time.</summary>
    public void Riding(DateTime now, float distanceYalms)
    {
        if (RidingDown && (distanceYalms <= RideDownToYalms || now >= _rideUntil))
            RidingDown = false;
    }
}
