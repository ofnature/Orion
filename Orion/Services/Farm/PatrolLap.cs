using System.Collections.Generic;
using System.Numerics;

namespace Orion.Services.Farm;

/// <summary>
/// Which spots of the patrol have been looked at this lap. After a kill a roaming run carries on from the spot
/// nearest the character; by position in the list alone that led back to the same place after every kill at it,
/// and the same ten spots of 26 were walked three times over while the rest were never seen (2026-12-29).
/// </summary>
public sealed class PatrolLap
{
    private readonly HashSet<int> _done = [];

    public void Reset() => _done.Clear();

    /// <summary>Done with <paramref name="current"/>: the next spot in order not looked at yet. After the last one a new lap begins.</summary>
    public int Next(int current, int spotCount)
    {
        if (spotCount <= 1)
            return 0;
        _done.Add(current);
        if (_done.Count >= spotCount)
        {
            _done.Clear();
            _done.Add(current);
        }
        for (var i = 1; i < spotCount; i++)
        {
            var next = (current + i) % spotCount;
            if (!_done.Contains(next))
                return next;
        }
        return (current + 1) % spotCount;
    }

    /// <summary>The spot nearest the character not looked at yet this lap, heights ignored; 0 when there is none.</summary>
    public int NearestLeft(Vector3 player, IReadOnlyList<Vector3> spots)
    {
        var nearest = 0;
        var best = float.MaxValue;
        for (var i = 0; i < spots.Count; i++)
        {
            var distance = FarmRoamPolicy.Flat(player, spots[i]);
            if (distance < best && !_done.Contains(i))
            {
                best = distance;
                nearest = i;
            }
        }
        return nearest;
    }
}
