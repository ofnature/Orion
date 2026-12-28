using System;

namespace Orion.Services.Farm;

/// <summary>The hunt another plugin's request runs through (<see cref="TrophyHunt"/>).</summary>
public interface IRequestedHunt
{
    bool IsRunning { get; }

    string StatusLine { get; }

    /// <summary>A mob is known to drop the item.</summary>
    bool IsDrop(uint itemId);

    /// <summary>Why this character cannot hunt the item now, or null when it can.</summary>
    string? WhyNot(uint itemId);

    /// <summary>Start on the highest combat class. Returns why not, or null when it started.</summary>
    string? StartRequested(uint itemId, int targetCount);

    void Stop(string reason);
}

/// <summary>
/// A hunt another plugin asked for (<c>Orion.Hunt.Start</c>): one item, up to a count in the bags.
/// It is still running until the last fight is over: Daedalus fights only while Orion is busy, and
/// the caller's next move (a class change, a craft) is refused in combat.
/// </summary>
public sealed class HuntRequest
{
    private readonly IRequestedHunt _hunt;
    private readonly Func<uint, int> _held;
    private readonly Func<bool> _inCombat;
    private readonly Func<bool> _isDead;
    private readonly Func<bool> _otherRunBusy;

    private uint _itemId;
    private int _target;

    public HuntRequest(IRequestedHunt hunt, Func<uint, int> held, Func<bool> inCombat, Func<bool> isDead, Func<bool> otherRunBusy)
    {
        _hunt = hunt;
        _held = held;
        _inCombat = inCombat;
        _isDead = isDead;
        _otherRunBusy = otherRunBusy;
    }

    public bool IsRunning { get; private set; }

    /// <summary>What it is doing; once over, why it stopped short, or empty when the count was reached.</summary>
    public string Status { get; private set; } = string.Empty;

    public bool IsDrop(uint itemId) => _hunt.IsDrop(itemId);

    public string? WhyNot(uint itemId) => _hunt.WhyNot(itemId);

    /// <param name="target">The count to have in the bags, what they hold already included.</param>
    public string? Start(uint itemId, int target)
    {
        if (IsRunning || _hunt.IsRunning || _otherRunBusy())
            return "another run is going";
        if (_held(itemId) >= target)
            return "the bags already hold that many";
        if (_hunt.StartRequested(itemId, target) is { } error)
            return error;
        _itemId = itemId;
        _target = target;
        IsRunning = true;
        Status = _hunt.StatusLine;
        return null;
    }

    /// <summary>Framework-thread tick, after the hunt's own.</summary>
    public void Tick()
    {
        if (!IsRunning)
            return;
        if (_hunt.IsRunning)
        {
            Status = _hunt.StatusLine;
            return;
        }
        if (_inCombat() && !_isDead())
        {
            Status = "finishing the last fight";
            return;
        }
        IsRunning = false;
        Status = _held(_itemId) >= _target ? string.Empty
            : _isDead() ? "the character died"
            : "the hunt stopped before the count was reached";
    }

    public void Stop(string reason)
    {
        if (!IsRunning)
            return;
        if (_hunt.IsRunning)
            _hunt.Stop(reason);
        IsRunning = false;
        Status = reason;
    }
}
