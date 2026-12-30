using System;
using System.Collections.Generic;
using System.Numerics;

namespace Orion.Services.Farm;

/// <summary>
/// The patrol Trophy Hunt walks when it marked the spots itself. A recorded spot is one point
/// where players reported the mob, and a third of the mobs that drop something have only one in
/// their zone: stood on alone, the search reached no further than the leash around it. Each
/// recorded spot gets rings of points around it, out to the search radius the player set, so the
/// patrol covers the ground the mobs spread over instead of waiting at the middle of it.
/// </summary>
public static class SearchPoints
{
    /// <summary>How far apart the rings sit. With the default 60-yalm leash the circles overlap.</summary>
    public const float RingYalms = 80f;

    /// <summary>The widest search the setting allows: four rings.</summary>
    public const float MaxRadiusYalms = 320f;

    /// <summary>The patrol's size, recorded spots included: more than this and it never comes back round.</summary>
    public const int MaxPatrolPoints = 40;

    /// <summary>An extra point this near one already on the patrol adds nothing.</summary>
    public const float MinApartYalms = 50f;

    /// <summary>How far the extra points stay from a place to avoid: a ring's step, past most mobs' aggro range.</summary>
    public const float AvoidYalms = 80f;

    /// <summary>An extra point this far above or below its spot, per ring out, is up a cliff or down a hole.</summary>
    public const float MaxClimbYalms = 30f;

    /// <summary>How many rings a search radius comes to: one per <see cref="RingYalms"/>, none below half of one.</summary>
    public static int Rings(float radiusYalms)
        => (int)MathF.Round(Math.Clamp(radiusYalms, 0f, MaxRadiusYalms) / RingYalms, MidpointRounding.AwayFromZero);

    /// <summary>
    /// How far from a recorded spot the run may go for a search radius: out to its last ring, and
    /// never less than one ring, so a search of nothing still takes the mobs around the spot.
    /// </summary>
    public static float AreaRadius(float radiusYalms) => Math.Max(Rings(radiusYalms), 1) * RingYalms;

    /// <summary>
    /// The recorded spots with rings of points round each, nearest ring first, put in the order of a
    /// short loop that starts at the first recorded spot (<see cref="Loop"/>). Left out: points with no floor, up a cliff, or on top of a point
    /// already kept or of another recorded spot. The recorded spots are always all kept; the extra
    /// points are shared between them under <see cref="MaxPatrolPoints"/>.
    /// </summary>
    /// <param name="floorAt">The floor of the zone's mesh at a world X and Z, or null where there is none.</param>
    /// <param name="radiusYalms">How far from each recorded spot to search.</param>
    /// <param name="avoid">
    /// World X and Z of places to keep the extra points away from (<see cref="AvoidYalms"/>): where
    /// a hunt log mob stands at a higher level than the run is after.
    /// </param>
    public static List<Vector3> Around(
        IReadOnlyList<Vector3> spots, Func<float, float, Vector3?> floorAt, float radiusYalms = RingYalms,
        IReadOnlyList<Vector2>? avoid = null)
    {
        var patrol = new List<Vector3>();
        if (spots.Count == 0)
            return patrol;

        var rings = Rings(radiusYalms);
        var extraPerSpot = Math.Max(0, MaxPatrolPoints - spots.Count) / spots.Count;
        foreach (var spot in spots)
        {
            patrol.Add(spot);
            var extra = 0;
            for (var ring = 1; ring <= rings && extra < extraPerSpot; ring++)
            {
                // Four points on the first ring (north, east, south, west), eight on the second, and
                // so on: about the same step between neighbours on every ring. Even rings are turned
                // half a step so their points fall between the ones inside them.
                var count = 4 * ring;
                var turn = ring % 2 == 0 ? MathF.PI / count : 0f;
                for (var i = 0; i < count && extra < extraPerSpot; i++)
                {
                    var angle = MathF.Tau * i / count + turn;
                    var x = spot.X + MathF.Sin(angle) * ring * RingYalms;
                    var z = spot.Z - MathF.Cos(angle) * ring * RingYalms;
                    if (floorAt(x, z) is not { } point)
                        continue;
                    if (MathF.Abs(point.Y - spot.Y) > MaxClimbYalms * ring)
                        continue;
                    if (IsNear(point, patrol) || IsNear(point, spots))
                        continue;
                    if (avoid != null && IsNearAny(point, avoid))
                        continue;
                    patrol.Add(point);
                    extra++;
                }
            }
        }
        return Loop(patrol);
    }

    /// <summary>
    /// The same points in the order of a short round trip, the first one still first: always on to the nearest one
    /// left, then stretches turned round as long as that shortens the loop. Ring by ring, each spot in turn, the
    /// patrol flew back and forth over ground it had just searched.
    /// </summary>
    public static List<Vector3> Loop(IReadOnlyList<Vector3> points)
    {
        var left = new List<Vector3>(points);
        var loop = new List<Vector3>(points.Count);
        while (left.Count > 0)
        {
            var next = 0;
            for (var i = 1; loop.Count > 0 && i < left.Count; i++)
            {
                if (FarmRoamPolicy.Flat(loop[^1], left[i]) < FarmRoamPolicy.Flat(loop[^1], left[next]))
                    next = i;
            }
            loop.Add(left[next]);
            left.RemoveAt(next);
        }

        for (var shorter = true; shorter;)
        {
            shorter = false;
            for (var i = 1; i < loop.Count - 1; i++)
            {
                for (var j = i + 1; j < loop.Count; j++)
                {
                    var after = loop[(j + 1) % loop.Count];
                    var now = FarmRoamPolicy.Flat(loop[i - 1], loop[i]) + FarmRoamPolicy.Flat(loop[j], after);
                    var turned = FarmRoamPolicy.Flat(loop[i - 1], loop[j]) + FarmRoamPolicy.Flat(loop[i], after);
                    if (turned >= now - 0.1f)
                        continue;
                    loop.Reverse(i, j - i + 1);
                    shorter = true;
                }
            }
        }
        return loop;
    }

    private static bool IsNearAny(Vector3 point, IReadOnlyList<Vector2> places)
    {
        foreach (var place in places)
        {
            var dx = point.X - place.X;
            var dz = point.Z - place.Y;
            if (dx * dx + dz * dz < AvoidYalms * AvoidYalms)
                return true;
        }
        return false;
    }

    private static bool IsNear(Vector3 point, IReadOnlyList<Vector3> others)
    {
        foreach (var other in others)
        {
            if (FarmRoamPolicy.Flat(point, other) < MinApartYalms)
                return true;
        }
        return false;
    }
}
