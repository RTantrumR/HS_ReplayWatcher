"""Checks hsserver.example, which makes a new player's example game from Hearthstone's Power.logs.

    python tools/check_example.py <Power.log> [...]

Each log must hold a Battlegrounds game played to its end by the client that wrote it. The game is taken out of the first
one that has it and put into made-up Logs folders (temporary; the logs given are only read): alone, behind and before
games that don't qualify, cut off, being written, in a log of 200 MB, over midnight, after a reconnect.
"""
from __future__ import annotations

import re
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from hsserver import example  # noqa: E402
from hsserver.catalog import ROWS_NAME, parse_row  # noqa: E402

failed = 0


def check(what: str, ok: bool, detail: object = "") -> None:
    global failed
    failed += not ok
    print(f"  {'ok  ' if ok else 'FAIL'} {what}" + (f": {detail}" if detail != "" else ""))


def played_game(paths: list[Path]) -> bytes:
    """The lines of the smallest game that qualifies."""
    best = b""
    for path in paths:
        with path.open("rb") as fh:
            for span in example.games(fh, path.stat().st_size, example.Budget(1 << 40)):
                fh.seek(span.start)
                data = fh.read(span.end - span.start)
                if (example.qualifies(span) and any(p in data for p in example.PLAYED) and example.OVER_RE.search(data)
                        and data.count(example.BEGIN) == 1 and (not best or len(data) < len(best))):
                    best = data
    return best


def run(top: Path, name: str, logs: dict[str, bytes], writing: bytes = b"") -> tuple[int, object, float]:
    """hsserver.example on a Logs folder of these sessions, the last one the newest. Returns its exit code, the game."""
    print(name)
    folder = top / re.sub(r"\W+", "_", name)
    for i, (session, data) in enumerate(logs.items()):
        d = folder / "Logs" / session
        d.mkdir(parents=True)
        (d / "Power.log").write_bytes(data)
        example.os.utime(d / "Power.log", (time.time() - 1000 + i, time.time() - 1000 + i))
    (folder / "Logs").mkdir(parents=True, exist_ok=True)
    before = {p: (p.stat().st_size, p.stat().st_mtime_ns) for p in (folder / "Logs").rglob("Power.log")}
    into = folder / "Example"
    into.mkdir()
    (into / "20200101_000000_log1.jsonl.gz").write_bytes(b"left from before")
    newest = open(max(before, key=lambda p: before[p][1]), "ab") if writing else None
    start = time.perf_counter()
    proc = subprocess.Popen([sys.executable, "-m", "hsserver.example", "--logs", str(folder / "Logs"), "--into", str(into)],
                            cwd=ROOT, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    while newest and proc.poll() is None:
        newest.write(writing)
        newest.flush()
        time.sleep(0.02)
    out = proc.communicate()[0].decode("utf-8", "replace")
    took = time.perf_counter() - start
    if newest:
        newest.close()
    else:
        check("the logs are as they were", before == {p: (p.stat().st_size, p.stat().st_mtime_ns) for p in before})
    rows = into / ROWS_NAME
    game = parse_row(rows.read_text(encoding="utf-8")) if rows.is_file() else None
    left = sorted(p.name for p in into.iterdir())
    check("nothing else in its folder", left == ([".catalog.json", ROWS_NAME, f"{game.id}.jsonl.gz"] if game else []), left)
    check("no traceback", "Traceback" not in out, out[-600:] if "Traceback" in out else "")
    return proc.returncode, game, took


def shift(data: bytes, hours: int) -> bytes:
    """The same lines, written so many hours later."""
    return re.sub(rb"(?m)^([DWIE]) (\d\d):", lambda m: b"%s %02d:" % (m[1], (int(m[2]) + hours) % 24), data)


def main() -> int:
    game = played_game([Path(p) for p in sys.argv[1:]])
    if not game:
        sys.exit("no game that qualifies in these logs")
    print(f"the game: {len(game) >> 20} MB")
    seed = example.SEED_RE.search(game)[1]
    hour = int(game[2:4])
    began = f"Hearthstone_2026_12_20_{hour:02d}_00_00"
    older, newer = f"Hearthstone_2026_12_19_{hour:02d}_00_00", f"Hearthstone_2026_12_21_{hour:02d}_00_00"
    other = lambda kind: re.sub(rb"GameType=\w+", b"GameType=" + kind, game).replace(seed, b"77")  # noqa: E731
    watched = b"\n".join(line for line in game.split(b"\n") if not any(p in line for p in example.PLAYED)).replace(seed, b"78")
    cut = game[:game.index(b"\n", len(game) * 6 // 10) + 1].replace(seed, b"79")
    menu = b"D 12:00:00.0000000 GameState.DebugPrintPowerList() - Count=0\n"
    top = Path(tempfile.mkdtemp(prefix="hsrw-check-example-"))
    try:
        code, g, took = run(top, "the game alone", {began: game})
        first = g
        check("found", code == 0 and g is not None and g.place > 0 and len(g.board) > 0, g and f"{g.hero}, place {g.place}, {g.turns} turns")
        check("its date", g is not None and g.start.startswith(f"2026-12-20 {hour:02d}"), g and g.start)
        same = lambda g: g is not None and first is not None and (g.hero, g.place, g.board) == (first.hero, first.place, first.board)  # noqa: E731

        for name, logs in (("no logs", {}), ("logs without a game", {began: menu * 1000}), ("an empty log", {began: b""}),
                           ("only other modes", {began: other(b"GT_RANKED") + other(b"GT_VS_AI")}), ("only Duos", {began: other(b"GT_BATTLEGROUNDS_DUO")}),
                           ("only a watched game", {began: watched}), ("only an unfinished game", {began: cut})):
            code, g, took = run(top, name, logs)
            check("no example, said by the exit code", code == 1 and g is None, code)

        code, g, took = run(top, "newer games that don't qualify", {older: game, began: other(b"GT_RANKED"), newer: watched + cut})
        check("the older one is taken", code == 0 and same(g))
        code, g, took = run(top, "the log cut in the middle of a line", {began: game + cut + b"D 12:00:00.00"})
        check("the finished game before the cut", code == 0 and same(g))
        code, g, took = run(top, "a log being written", {began: game + menu}, writing=menu)
        check("found", code == 0 and same(g))
        code, g, took = run(top, "a log of 200 MB", {began: menu * ((200 << 20) // len(menu)) + game})
        check("found", code == 0 and same(g), f"{took:.1f} s")
        code, g, took = run(top, "midnight between the session's start and the game", {"Hearthstone_2026_12_20_23_30_00": shift(game, 24 - hour)})
        check("the next day's date", g is not None and g.start.startswith("2026-12-21 00"), g and g.start)
        lines = game.split(b"\n")
        middle = next(i for i in range(len(lines) // 2, len(lines)) if example.PACKET in lines[i])
        began_lines = lines[:next(i for i in range(5, len(lines)) if example.PACKET in lines[i])]
        print("a reconnect in the middle")
        log = top / "reconnect.log"
        log.write_bytes(cut + b"\n".join(lines[:middle] + began_lines + lines[middle:]))
        with log.open("rb") as fh:
            spans = [(s.start, s.end) for s in example.games(fh, log.stat().st_size, example.Budget(1 << 40))]
        check("one game, from its first beginning", spans == [(len(cut), log.stat().st_size), (0, len(cut))], spans)
    finally:
        shutil.rmtree(top, ignore_errors=True)
    print(f"{failed} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
