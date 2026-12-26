"""Prove that a problem in a Power.log costs at most the game it is in.

    python tools/check_log_damage.py <Power.log>

The log needs two or more Battlegrounds games, a longer one after the first. Copies of it are damaged the ways real
logs are (a game of another mode whose opponent's name the log gives away late, a start in the middle of a game or right
at one, a line lost), as a newer client would (an entry, a meta entry or an option of a kind not known here) or as a
hostile sender would (a game made up to fill the memory), and imported as a player would: every other game must come out
with the same content as from the whole log, and a game lost must be answered as one that can't be read. A log with
nothing readable in it must say so, and not that it has no Battlegrounds game. --strict must still fail on each. A game
that goes on in a second log must come out as one. Exit code 1 on any wrong result.
"""
from __future__ import annotations

import argparse
import base64
import contextlib
import datetime as dt
import gzip
import io
import json
import os
import re
import shutil
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from hsserver import powerlog  # noqa: E402
from hsserver.importer import Refused, import_file  # noqa: E402
from hsserver.proto import decode  # noqa: E402

CREATE = b"GameState.DebugPrintPower() - CREATE_GAME"
COUNT = b"GameState.DebugPrintPowerList() - Count="
SEED_RE = re.compile(rb"tag=(?:GAME_SEED|2042) value=(\d+)")
LOST = ("refused", "unreadableGameAt")


def other_mode(first: bytes) -> list[bytes]:
    """The start of a ranked game, at the time of the log's first line. The client learns the opponent's name after it
    printed the header."""
    at = first[: first.index(b" ", 2) + 1]
    power = at + b"GameState.DebugPrintPower() - "
    head = at + b"GameState.DebugPrintGame() - "
    account = b"GameAccountId=[hi=144115198130930503 lo=%d]\n"
    return [at + b"GameState.DebugPrintPowerList() - Count=1\n", power + b"CREATE_GAME\n",
            power + b"    GameEntity EntityID=1\n", power + b"        tag=CARDTYPE value=GAME\n",
            power + b"    Player EntityID=2 PlayerID=1 " + account % 5, power + b"        tag=PLAYER_ID value=1\n",
            power + b"    Player EntityID=3 PlayerID=2 " + account % 6, power + b"        tag=PLAYER_ID value=2\n",
            head + b"BuildNumber=1\n", head + b"GameType=GT_RANKED\n", head + b"FormatType=FT_STANDARD\n",
            head + b"ScenarioID=2\n", head + b"PlayerID=1, PlayerName=Player#1\n",
            head + b"PlayerID=2, PlayerName=UNKNOWN HUMAN PLAYER\n",
            at + b"GameState.DebugPrintPowerList() - Count=1\n",
            power + b"TAG_CHANGE Entity=Opponent#2 tag=TIMEOUT value=75 \n"]


def entries(content: bytes) -> list[dict]:
    """Every PowerHistory entry of a recording, in order."""
    packets = (json.loads(x) for x in content.splitlines())
    return [e for p in packets if p.get("type") == powerlog.POWER_HISTORY
            for e in decode("PegasusGame.PowerHistory", base64.b64decode(p["body"]))["List"]]


def one_left_out(whole: list[dict], got: list[dict]) -> bool:
    """got is whole without one entry."""
    at = next((i for i, (a, b) in enumerate(zip(whole, got)) if a != b), len(got))
    return len(got) == len(whole) - 1 and whole[at + 1:] == got[at:]


def joined(lines: list[bytes], span: tuple[int, int], cut: int, folder: Path) -> list[str]:
    """What is wrong with a game that goes on in a second log, where the client starts with the whole game again (it
    was restarted and reconnected): both logs' packets must come out as one game's."""
    first = span[0] - 1  # its Count= line
    header = next(i for i in range(span[0], span[1]) if b"PlayerName=" in lines[i] and b"PlayerName=" not in lines[i + 1])
    at = lines[cut][:lines[cut].index(b" ", 2)]
    again = [at + x[x.index(b" ", 2):] for x in lines[first:header + 1] if b" GameState." in x]
    folder.mkdir()
    logs = [folder / "Power_old.log", folder / "Power.log"]
    for log, content in zip(logs, (lines[first:cut], again + lines[cut:span[1] - 1])):
        log.write_bytes(b"".join(content))
    day = dt.date(2026, 1, 1)
    parts = [powerlog.parse([log], date=day)[0][0] for log in logs]
    games = powerlog.parse(logs[::-1], date=day)[0]
    if len(games) != 1 or len(games[0].reconnects) != 1:
        return [f"{len(games)} games, reconnects {[len(g.reconnects) for g in games]}"]
    power = [[p.body["List"] for p in g.packets if p.type == powerlog.POWER_HISTORY] for g in (*parts, games[0])]
    for packets in power:
        for e in (e for packet in packets for e in packet if "CreateGame" in e):
            del e["CreateGame"]["PlayerInfos"]  # of the heroes seen in the whole game
    return [] if power[0] + power[1] == power[2] else ["its packets aren't the two logs'"]


class Work:
    def __init__(self, folder: Path, mtime: tuple[int, int]) -> None:
        self.folder, self.mtime, self.n = folder, mtime, 0

    def write(self, lines: list[bytes]) -> Path:
        self.n += 1
        folder = self.folder / str(self.n)
        folder.mkdir()
        log = folder / "Power.log"
        log.write_bytes(b"".join(lines))
        os.utime(log, ns=self.mtime)  # a log without a dated folder is dated by its write time
        return log

    def imported(self, log: Path) -> tuple[dict[str, bytes], list[tuple[str, str]]]:
        """The games stored (id: content), and the answers that aren't "imported"."""
        into = log.parent / "Imported"
        into.mkdir()
        with contextlib.redirect_stderr(io.StringIO()):
            try:
                rows = import_file(log, into, [])
            except Refused as e:
                rows = [e.row()]
        games = {f.name: gzip.decompress(f.read_bytes()) for f in into.glob("*.jsonl.gz")}
        return games, [(r["result"], r.get("code", "")) for r in rows if r["result"] != "imported"]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("log", type=Path)
    args = ap.parse_args()
    lines = args.log.read_bytes().splitlines(keepends=True)
    st = args.log.stat()
    failed = 0
    with tempfile.TemporaryDirectory(prefix="hsrw-damage-") as tmp:
        work = Work(Path(tmp), (st.st_atime_ns, st.st_mtime_ns))
        whole, others = work.imported(work.write(lines))
        ids = sorted(whole)
        if len(ids) < 2:
            print("the log needs two or more Battlegrounds games")
            return 2
        seeds = [re.search(r"_log(\d+)\.", x).group(1).encode() for x in ids]

        starts = [i for i, x in enumerate(lines) if CREATE in x] + [len(lines)]

        def seed_in(i: int, z: int) -> bytes | None:
            return next((m.group(1) for x in lines[i:z] if (m := SEED_RE.search(x))), None)

        spans = {seed_in(i, z): (i, z) for i, z in zip(starts, starts[1:])}  # a game taken up again: its last part

        def at(game: int, what: bytes) -> int | None:
            """The first line holding what in the second half of that game."""
            i, z = spans[seeds[game]]
            return next((k for k in range((i + z) // 2, z) if what in lines[k]), None)

        def changed(i: int, line: bytes | None) -> list[bytes]:
            return lines[:i] + ([] if line is None else [line]) + lines[i + 1:]

        middle = at(0, COUNT)
        hit = max(range(1, len(ids)), key=lambda k: spans[seeds[k]][1] - spans[seeds[k]][0])  # the game damaged
        rest = [x for x in ids if x != ids[hit]]
        change = at(hit, b"GameState.DebugPrintPower() -     TAG_CHANGE")
        meta = at(hit, b"GameState.DebugPrintPower() -     META_DATA - Meta=DAMAGE")
        option = at(hit, b" type=POWER ")
        if None in (middle, change, meta, option):
            print("the log needs a longer game: with a fight in its second half")
            return 2
        first = next(i for i in range(change, 0, -1) if COUNT in lines[i])  # the line change's packet begins with
        ends = lines[change][:lines[change].index(b" - ")] + b" - BLOCK_END\n"
        dense = [lines[first][:lines[first].index(b"=") + 1] + b"300000\n"] + [ends] * 300_000
        start = spans[seeds[0]][0] - 1  # its Count= line
        later = [x for x in ids if spans[seeds[ids.index(x)]][0] > middle]

        # (what, the log, the games that must come out as from the whole log, ones that must lack one entry, the other answers)
        cases = [
            ("a ranked game before", other_mode(lines[0]) + lines, ids, [], others),
            ("only a ranked game", other_mode(lines[0]), [], [], [("refused", "noBgInLog")]),
            ("starts in the middle of a game", lines[middle:], later, [], others),
            ("starts at a game's first line", lines[starts[0]:], ids, [], others),
            ("an entry of an unknown kind", changed(change, lines[change].replace(b"TAG_CHANGE", b"NEW_THING")),
             rest, [ids[hit]], others),
            ("a meta entry of an unknown type", changed(meta, re.sub(rb"Meta=\w+", b"Meta=NEW_ONE", lines[meta])),
             rest, [ids[hit]], others),
            ("a game with more in it than any has", lines[:first] + dense + lines[first:], rest, [], others + [LOST]),
            ("a line lost", changed(change, None), rest, [], others + [LOST]),
            ("an option of an unknown type", changed(option, lines[option].replace(b"type=POWER", b"type=NEW_ONE")),
             rest, [], others + [LOST]),
            ("a game's start damaged", changed(spans[seeds[hit]][0] + 1, None), rest, [], others + [LOST]),
            ("only the middle of a game", lines[middle: spans[seeds[0]][1] - 1], [], [], [("refused", "unreadableLog")]),
            ("only a damaged game", lines[start: middle] + lines[middle + 1: spans[seeds[0]][1] - 1], [], [],
             [("refused", "unreadableLog")]),
        ]
        for what, log, same, differ, answers in cases:
            path = work.write(log)
            got, other = work.imported(path)
            problems = [f"{x} missing" for x in same + differ if x not in got]
            problems += [f"{x} differs" for x in same if x in got and got[x] != whole[x]]
            problems += [f"{x} doesn't lack just that entry" for x in differ
                         if x in got and not one_left_out(entries(whole[x]), entries(got[x]))]
            problems += [f"{x} not expected" for x in got if x not in same + differ]
            if sorted(other) != sorted(answers):
                problems.append(f"answered {other}, expected {answers}")
            try:
                powerlog.parse([path], strict=True)
                problems.append("--strict read it")
            except Exception:  # noqa: BLE001
                pass
            failed += bool(problems)
            print(f"{'FAIL' if problems else 'ok  '} {what}: {len(got)} of {len(ids)} games"
                  + "".join(f"\n       {p}" for p in problems[:4]), flush=True)
            shutil.rmtree(path.parent)
        problems = joined(lines, spans[seeds[hit]], first, Path(tmp) / "joined")
        failed += bool(problems)
        print(f"{'FAIL' if problems else 'ok  '} a game that goes on in a second log" + "".join(f"\n       {p}" for p in problems))
    print("all as expected" if not failed else f"{failed} wrong")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
