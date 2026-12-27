"""The example game a new player's Replays page starts with: their own latest finished Battlegrounds game, read from
Hearthstone's Power.log (the plugin's Welcome.cs runs this once, in the background, after a fresh install).

    python -I -m hsserver.example --logs <Hearthstone>/Logs --into <folder>

The folder is this module's own: whatever is in it goes, and a game found is stored there as an import would store it
(hsserver.importer), beside the rows file the page reads (hsserver.catalog). No game found: the folder is empty, exit
code 1.

A session's log can hold hours of games, and reading one through the converter takes seconds per 10 MB. So the newest
logs are looked through from their ends for where games begin, and only the newest game that qualifies is copied out
and converted: one the player played (a client that watches prints no answers), in Battlegrounds but not Duos (untested),
to its end. The logs are only read; Hearthstone may be writing the newest one meanwhile.
"""
from __future__ import annotations

import argparse
import ctypes
import datetime as dt
import logging
import os
import re
import shutil
import sys
import tempfile
import threading
from collections.abc import Iterator
from dataclasses import dataclass
from pathlib import Path

from . import catalog, importer
from .powerlog import SESSION_DIR_RE

log = logging.getLogger("example")

MAX_LOGS = 8  # the client keeps the last few sessions' folders
MAX_READ = 512 << 20  # looked through for the games' beginnings, all logs together
MAX_GAME = 96 << 20  # a game copied out; real ones: up to 40 MB
MAX_TRIES = 3  # games converted: one that turns out unreadable is followed by an older one
MAX_SECONDS = 90  # for everything
CHUNK = 8 << 20
HEAD = 2 << 20  # of a game's beginning, for its seed and its type (after a reconnect a whole board comes between them)

BEGIN = b"GameState.DebugPrintPower() - CREATE_GAME"
PACKET = b"GameState.DebugPrintPowerList() - Count="
SEED_RE = re.compile(rb"tag=GAME_SEED value=(\d+)")
TYPE_RE = re.compile(rb"GameState\.DebugPrintGame\(\) - GameType=(\w+)")
TIME_RE = re.compile(rb"^[DWIE] (\d\d):(\d\d):(\d\d)\.")
PLAYED = (b"GameState.SendOption() - ", b"GameState.SendChoices() - ")
OVER_RE = re.compile(rb"GameState\.DebugPrintPower\(\) - .*tag=PLAYSTATE value=(?:WON|LOST|TIED|CONCEDED)")


@dataclass
class Span:
    """A game in a log: from its first packet's first line to where the next game begins."""
    start: int
    end: int
    seed: bytes
    type: bytes


def newest_logs(folder: Path) -> list[Path]:
    """The client's Power.logs, the newest first: one folder per session, or loose files (an older client's)."""
    found = []
    for path in [*folder.glob("Hearthstone_*/Power.log"), *folder.glob("Power*.log")]:
        try:
            found.append((path.stat().st_mtime, path))
        except OSError:  # gone meanwhile
            continue
    return [path for _, path in sorted(found, reverse=True)][:MAX_LOGS]


class Budget:
    def __init__(self, left: int):
        self.left = left


def beginnings(fh, size: int, budget: Budget) -> Iterator[int]:
    """Where the games begin (their CREATE_GAME's place in the file), the last one first."""
    end = size
    while end > 0 and budget.left > 0:
        start = max(0, end - CHUNK)
        fh.seek(start)
        data = fh.read(end - start + len(BEGIN) - 1)  # what a chunk's edge cuts in two is found from its left side
        budget.left -= end - start
        at = len(data)
        while (at := data.rfind(BEGIN, 0, at)) >= 0:
            yield start + at
        end = start


def games(fh, size: int, budget: Budget) -> Iterator[Span]:
    """The log's games, the last one first. A reconnect begins the game anew in the log (the same seed): one game."""
    newer: Span | None = None
    end = size
    for at in beginnings(fh, size, budget):
        before = max(0, at - 4096)
        fh.seek(before)
        head = fh.read(at - before + HEAD)
        packet = head.rfind(PACKET, 0, at - before)
        line = head.rfind(b"\n", 0, packet if packet >= 0 else at - before) + 1
        body = head[at - before:]
        seed, kind = SEED_RE.search(body), TYPE_RE.search(body)
        span = Span(before + line, end, seed[1] if seed else b"", kind[1] if kind else b"")
        end = span.start
        if newer and newer.seed and newer.seed == span.seed:
            newer.start = span.start
            newer.type = newer.type or span.type
            continue
        if newer:
            yield newer
        newer = span
    if newer:
        yield newer


def qualifies(span: Span) -> bool:
    return span.type.startswith(b"GT_BATTLEGROUNDS") and b"DUO" not in span.type and span.end - span.start <= MAX_GAME


def session_name(path: Path, first_line: bytes) -> str:
    """The folder name that dates the copy (powerlog.first_day): the day its first line was written, in the client's own
    form. The log has times of day only; its folder has the session's start, and no session is taken to last a day."""
    m = SESSION_DIR_RE.search(path.parent.name)
    t = TIME_RE.match(first_line)
    if not m or not t:
        return ""
    started = dt.datetime.strptime(m.group(0), "Hearthstone_%Y_%m_%d_%H_%M_%S")
    line = started.replace(hour=int(t[1]), minute=int(t[2]), second=int(t[3]))
    if line < started - dt.timedelta(minutes=10):
        line += dt.timedelta(days=1)
    return f"{line:Hearthstone_%Y_%m_%d_%H_%M_%S}"


def copy_out(path: Path, fh, span: Span, work: Path) -> Path | None:
    """The game's lines as a Power.log of their own; None if it wasn't played by this client, or not to its end."""
    fh.seek(span.start)
    data = fh.read(span.end - span.start)
    if not any(p in data for p in PLAYED) or not OVER_RE.search(data):
        return None
    folder = Path(tempfile.mkdtemp(dir=work)) / (session_name(path, data[:80]) or "log")
    folder.mkdir()
    out = folder / "Power.log"
    out.write_bytes(data)
    written = path.stat()
    os.utime(out, ns=(written.st_atime_ns, written.st_mtime_ns))  # dates it when its folder doesn't
    return out


def find(logs: Path, into: Path, work: Path) -> bool:
    budget, tries = Budget(MAX_READ), 0
    for path in newest_logs(logs):
        try:
            with path.open("rb") as fh:
                for span in games(fh, os.fstat(fh.fileno()).st_size, budget):
                    if not qualifies(span):
                        continue
                    game = copy_out(path, fh, span, work)
                    if game is None:
                        continue
                    tries += 1
                    if convert(game, into):
                        log.info("the example is the game at %d in %s", span.start, path.parent.name)
                        return True
                    if tries >= MAX_TRIES:
                        return False
        except OSError as e:
            log.warning("skipping %s: %s", path, e)
        if budget.left <= 0:
            break
    return False


def convert(game: Path, into: Path) -> bool:
    try:
        results = importer.import_file(game, into, [])
    except importer.Refused as e:
        log.info("a game can't be used: %s", e.row()["reason"])
        return False
    finally:
        game.unlink()
    if any(r["result"] == "imported" for r in results):
        if any(g.place > 0 and g.hero for g in catalog.scan(into)):
            return True
    clear(into, but=game.parents[2])
    return False


def clear(folder: Path, but: Path | None = None) -> None:
    for path in folder.iterdir():
        if path == but:
            continue
        if path.is_dir():
            shutil.rmtree(path, ignore_errors=True)
        else:
            path.unlink(missing_ok=True)


def step_back() -> None:
    """Everything else on the PC goes first (the game, above all)."""
    try:
        kernel = ctypes.windll.kernel32
        kernel.GetCurrentProcess.restype = ctypes.c_void_p
        kernel.SetPriorityClass(ctypes.c_void_p(kernel.GetCurrentProcess()), 0x4000)  # BELOW_NORMAL_PRIORITY_CLASS
    except (AttributeError, OSError) as e:
        log.info("no lower priority: %s", e)


def main(argv: list[str] | None = None) -> int:
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(name)s %(message)s", datefmt="%H:%M:%S")
    ap = argparse.ArgumentParser(description="Make the player's latest Battlegrounds game from their Power.logs the example.")
    ap.add_argument("--logs", type=Path, required=True, help="Hearthstone's Logs folder (only read)")
    ap.add_argument("--into", type=Path, required=True, help="the example's folder (emptied first)")
    args = ap.parse_args(argv)
    step_back()
    args.into.mkdir(parents=True, exist_ok=True)
    clear(args.into)
    work = args.into / ".work"  # the importer's temporary files too: one place to clear if this is cut off
    work.mkdir()
    tempfile.tempdir = str(work)

    def give_up() -> None:
        log.warning("no example within %d s", MAX_SECONDS)
        os._exit(1)

    timer = threading.Timer(MAX_SECONDS, give_up)
    timer.daemon = True
    timer.start()
    found = False
    try:
        found = find(args.logs, args.into, work)
    finally:
        timer.cancel()
        shutil.rmtree(work, ignore_errors=True)
        if not found:
            clear(args.into)
    return 0 if found else 1


if __name__ == "__main__":
    sys.exit(main())
