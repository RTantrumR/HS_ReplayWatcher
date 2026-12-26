"""Check the replay points' turn numbers, which the bar's "next turn" and "previous turn", its turn lines and its tooltips
go by: a fight's blocks belong to the turn that ends with it, and the turns never go down along the timeline.

    python tools/check_turns.py <recording>...
"""
from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from hsserver.recording import load  # noqa: E402
from hsserver.replay import ReplayData  # noqa: E402


def check(data: ReplayData) -> list[str]:
    problems = []
    fights = {k: start for k, (start, _) in enumerate(data.combats)} | {None: data.open_combat}
    wrong = {}  # fight -> its blocks numbered with another turn
    for combat, blocks in data.combat_block_points.items():
        turn = data.turn_at(fights[combat])
        if others := sorted({data.points[i].turn for i in blocks} - {turn}):
            wrong[turn] = others
    if wrong:
        problems.append("fights whose blocks have another turn: " + ", ".join(f"{t} (as {o})" for t, o in wrong.items()))
    down = sum(b.turn < a.turn for a, b in zip(data.points, data.points[1:]))
    if down:
        problems.append(f"the turn goes down {down}x along the timeline")
    # "Next turn" (ReplayTimeline.NextTurn): the first point with a higher turn
    for a, b in zip(data.points, data.points[1:]):
        if b.turn > a.turn and b.kind == "combat block":
            problems.append(f"next turn from turn {a.turn} lands in a fight, at {b.vt / 1000:.1f} s")
    return problems


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    failed = 0
    for arg in sys.argv[1:]:
        data = ReplayData(load(arg))
        problems = check(data)
        failed += bool(problems)
        print(f"{'FAIL' if problems else 'ok  '} {Path(arg).name}: {len(data.points)} points, "
              f"{len(data.combat_block_points)} fights" + "".join(f"\n     {p}" for p in problems[:4]), flush=True)
    print(f"{len(sys.argv) - 1 - failed}/{len(sys.argv) - 1} ok")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
