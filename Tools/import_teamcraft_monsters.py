"""Builds Orion/Assets/hunt-positions.json from FFXIV Teamcraft's monsters.json (MIT).

Teamcraft's file holds positions players' clients reported for every mob: map coordinates, the
map and zone, the level, and whether the mob belonged to a FATE. This keeps the mobs Orion hunts:
the hunt log's (Tools/hunt-log-mobs.txt, read from the game's MonsterNote sheets) and every mob
that drops an item (Orion/Assets/teamcraft-drop-sources.json and extra-drop-sources.json). It
drops FATE spawns, and maps where no report has a level when another map's do (stray reports from
the middle of a map the mob does not live on), and groups each mob's points on a map into a few
spots, the busiest first.

    python -I Tools/import_teamcraft_monsters.py <path to a downloaded monsters.json>

Source: https://github.com/ffxiv-teamcraft/ffxiv-teamcraft
        libs/data/src/lib/json/monsters.json (staging branch)
"""
import datetime
import json
import os
import sys

# Points closer than this (in map units; 50 yalms on an ordinary zone map) are one spot.
CLUSTER_RADIUS = 1.0
MAX_SPOTS_PER_MAP = 6

here = os.path.dirname(os.path.abspath(__file__))


def clusters(points):
    """Greedy: the most-reported point seeds a spot and takes every point within the radius.

    points: (x, y, level). Returns (x, y, reports, highest level seen) per spot.
    """
    counts = {}
    levels = {}
    for x, y, level in points:
        counts[(x, y)] = counts.get((x, y), 0) + 1
        levels[(x, y)] = max(levels.get((x, y), 0), level)
    left = sorted(counts.items(), key=lambda kv: (-kv[1], kv[0]))
    spots = []
    while left:
        (sx, sy), _ = left[0]
        inside = [(p, n) for p, n in left if (p[0] - sx) ** 2 + (p[1] - sy) ** 2 <= CLUSTER_RADIUS ** 2]
        left = [(p, n) for p, n in left if (p[0] - sx) ** 2 + (p[1] - sy) ** 2 > CLUSTER_RADIUS ** 2]
        total = sum(n for _, n in inside)
        cx = sum(p[0] * n for p, n in inside) / total
        cy = sum(p[1] * n for p, n in inside) / total
        spots.append((round(cx, 2), round(cy, 2), total, max(levels[p] for p, _ in inside)))
    spots.sort(key=lambda s: -s[2])
    kept = spots[:MAX_SPOTS_PER_MAP]
    # The hunt log run goes where a mob's level is lowest, and that can be a quiet corner the
    # cut would drop: keep the lowest-level spot whatever its reports.
    known = [s for s in spots if s[3] > 0]
    if known:
        lowest = min(known, key=lambda s: s[3])
        if all(s[3] == 0 or s[3] > lowest[3] for s in kept):
            kept.append(lowest)
    return kept


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)

    with open(os.path.join(here, "hunt-log-mobs.txt"), encoding="utf-8") as f:
        hunt_log = [line.strip() for line in f if line.strip()]
    droppers = set()
    for name in ("teamcraft-drop-sources.json", "extra-drop-sources.json"):
        with open(os.path.join(here, "..", "Orion", "Assets", name), encoding="utf-8") as f:
            droppers |= {str(mob) for mobs in json.load(f).values() for mob in mobs}
    droppers = sorted(droppers, key=int)
    wanted = sorted(set(hunt_log) | set(droppers), key=int)
    with open(sys.argv[1], encoding="utf-8") as f:
        monsters = json.load(f)

    mobs = {}
    missing = []
    fate_only = []
    for name_id in wanted:
        entry = monsters.get(name_id)
        positions = entry.get("positions", []) if entry else []
        if not positions:
            missing.append(name_id)
            continue
        by_map = {}
        for p in positions:
            if p.get("fate"):
                continue
            by_map.setdefault(p["map"], []).append((p["x"], p["y"], int(p.get("level") or 0)))
        if not by_map:
            fate_only.append(name_id)
            continue
        if any(level for points in by_map.values() for _, _, level in points):
            by_map = {m: points for m, points in by_map.items() if any(level for _, _, level in points)}
        spots = []
        for map_id in sorted(by_map):
            for x, y, n, level in clusters(by_map[map_id]):
                spots.append([map_id, x, y, n, level])
        mobs[name_id] = spots

    out = {
        "source": "FFXIV Teamcraft monsters.json (MIT) - https://github.com/ffxiv-teamcraft/ffxiv-teamcraft",
        "imported": datetime.date.today().isoformat(),
        "format": "mobs[BNpcName id] = [[Map id, map x, map y, reports, level], ...]",
        "mobs": mobs,
    }
    target = os.path.join(here, "..", "Orion", "Assets", "hunt-positions.json")
    os.makedirs(os.path.dirname(target), exist_ok=True)
    with open(target, "w", encoding="utf-8", newline="\n") as f:
        json.dump(out, f, separators=(",", ":"))
        f.write("\n")

    def covered(ids):
        return sum(1 for i in ids if i in mobs)

    print(f"hunt-log mobs: {len(hunt_log)}, with positions: {covered(hunt_log)}")
    print(f"dropper mobs: {len(droppers)}, with positions: {covered(droppers)}")
    print(f"all: {len(wanted)}; with positions: {len(mobs)}; FATE-only: {len(fate_only)}; not in Teamcraft: {len(missing)}")
    print(f"spots written: {sum(len(v) for v in mobs.values())}; file: {os.path.getsize(target)} bytes")


if __name__ == "__main__":
    main()
