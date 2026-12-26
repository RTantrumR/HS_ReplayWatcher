"""Prove that a Power.log cut off anywhere still gives the games before the cut.

    python tools/check_log_cut.py <Power.log> [--cuts N]

The client's log ends wherever the client did: between two entries of a packet, or inside a line. The log is cut at N
places spread over it, each time once after a whole line inside a packet and once in the middle of that line, and
read: every game that ended before the cut must come out with the same packets as from the whole log. Exit code 1
when a cut log can't be read or loses one.
"""
from __future__ import annotations

import argparse
import re
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from hsserver import powerlog  # noqa: E402

COUNT_RE = re.compile(rb"GameState\.DebugPrintPowerList\(\) - Count=(\d+)")


def games(path: Path, enums: powerlog.Enums) -> list[tuple]:
    return [(g.seed, g.start_ms % 86400000, [(p.ms % 86400000, p.type, p.body) for p in g.packets])
            for g in powerlog.parse([path], enums)[0]]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("log", type=Path)
    ap.add_argument("--cuts", type=int, default=12)
    args = ap.parse_args()
    enums = powerlog.Enums()
    lines = args.log.read_bytes().splitlines(keepends=True)
    inside = [i + 2 for i, x in enumerate(lines[:-4]) if (m := COUNT_RE.search(x)) and int(m.group(1)) > 3]
    inside = inside[:: max(1, len(inside) // args.cuts)]
    whole = games(args.log, enums)
    starts = [i for i, x in enumerate(lines) if b"GameState.DebugPrintPower() - CREATE_GAME" in x]
    bad = 0
    with tempfile.TemporaryDirectory(prefix="hsrw-cut-") as work:
        cut = Path(work) / "Power.log"
        for i in inside:
            for what, tail in (("after a line", lines[i]), ("inside a line", lines[i][: len(lines[i]) * 2 // 3])):
                cut.write_bytes(b"".join(lines[:i]) + tail)
                ended = max(0, sum(s <= i for s in starts) - 1)  # the game being played at the cut isn't over
                try:
                    got = games(cut, enums)
                    ok = got[:ended] == whole[:ended] and len(got) >= ended
                    why = f"{len(got)} games, {ended} over before the cut"
                except powerlog.LogError as e:
                    ok, why = False, str(e)
                bad += not ok
                print(f"{'ok  ' if ok else 'FAIL'} line {i + 1}, {what}: {why}")
    print(f"{bad} wrong" if bad else "every cut log was read")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
