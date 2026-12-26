"""Import replays other players shared, and Power.log files, into the Imported folder, checked before anything
else reads them.

    python -I -m hsserver.importer --into <Imported> [--known <folder>]... <file>...

The replay server sends a recording's packets straight to the Hearthstone client, so a received file is never
trusted or copied as it is:
- it is opened read-only, sized first (the file, then, while unpacking, the unpacked text: no gzip bombs), then
  read line by line under length and count caps;
- every line must be a JSON object of a known kind (connect, reconnect, packet, note) with only that kind's fields,
  each of its type and, for strings, its pattern; the first line must be the connect;
- every packet's type must be one the client speaks, its body valid base64 of the stated length, and the body must
  decode against schema.json with no field the schema doesn't know and re-encode to the same bytes; strings in it
  have no control characters;
- the stored copy is written anew from what was decoded (the connection's passwords, address and handle and the
  handshake's machine details blanked, as hsserver.share does), then catalogued with the catalog's own reader: it
  must be a Battlegrounds game with a watched player, and every card id its row shows must be a plain card id.
A Power.log (the client's text log) is size-capped and converted (hsserver.powerlog); its games then go through
the same checks, and a game in it that can't be read is refused by itself. Prints one JSON line per result:
{"file", "result": imported|exists|refused, "code", "detail", "reason"} (reason: the English text of the code, with
the detail in it) and for a game read, "id", "hero" (card id), "place", "start" ("YYYY-MM-DD HH:MM").
"""
from __future__ import annotations

import _thread
import argparse
import base64
import binascii
import contextlib
import datetime as dt
import gzip
import itertools
import json
import math
import os
import re
import shutil
import sys
import tempfile
import threading
from pathlib import Path

from .packets import PACKET_NAMES
from .proto import decode, encode, schema
from .share import scrub_line

MAX_FILE = 32 << 20  # a shared recording (gzipped); real ones are ~1 MB
MAX_LOG = 1 << 30  # a Power.log (text, a whole session)
MAX_SECONDS = 600  # for one file, whatever is in it; real ones: a Power.log of 650 MB takes about 60
MAX_UNPACKED = 128 << 20  # real ones: up to ~11 MB
MAX_LINE = 8 << 20  # real ones: up to ~0.75 MB
MAX_LINES = 200_000  # real ones: up to ~5,500
MAX_BODY = 4 << 20  # real ones: up to ~0.56 MB
MAX_STRING = 4096
MAX_OBJECTS = 3_000_000  # messages and list items in a game's packets, held in memory to watch it; real ones: up to 840,000

POWER_HISTORY = 19  # packets.py
TAG_GAME_SEED = 2042

NUM, INT, STR, BOOL, OPT_STR = "num", "int", "str", "bool", "str?"
CONNECTION = {
    "seq": INT, "ms": NUM, "kind": STR, "address": STR, "port": INT, "gameHandle": INT, "clientHandle": INT,
    "auroraPassword": STR, "version": STR, "mission": INT, "brawlLibraryItemId": INT, "spectatorPassword": OPT_STR,
    "spectatorMode": BOOL, "reconnecting": BOOL, "nextGameType": STR, "nextFormatType": STR, "nextMissionId": INT,
    "nextSpectator": BOOL, "nextReconnect": BOOL, "clientVersion": STR, "source": STR, "logFile": STR,
    "buildNumber": INT,
}
FIELDS = {
    "connect": CONNECTION,
    "reconnect": CONNECTION,
    "packet": {"seq": INT, "ms": NUM, "kind": STR, "dir": STR, "type": INT, "len": INT, "body": STR},
    "note": {"seq": INT, "ms": NUM, "kind": STR, "text": STR},
}
REQUIRED = {
    "connect": ("seq", "ms", "nextGameType"),
    "reconnect": ("seq", "ms"),
    "packet": ("seq", "ms", "dir", "type", "len", "body"),
    "note": ("seq", "ms", "text"),
}
PASSWORD = re.compile(r"[\x20-\x7e]{0,256}")
PATTERNS = {
    "kind": re.compile(r"connect|reconnect|packet|note"),
    "address": re.compile(r"[0-9A-Za-z.:\-]{0,64}"),
    "auroraPassword": PASSWORD,
    "spectatorPassword": PASSWORD,
    "version": re.compile(r"[0-9A-Za-z._\-]{0,32}"),
    "clientVersion": re.compile(r"[0-9A-Za-z._\-]{0,32}"),
    "nextGameType": re.compile(r"[A-Z0-9_]{1,48}"),
    "nextFormatType": re.compile(r"[A-Z0-9_]{1,48}"),
    "source": re.compile(r"[a-z]{1,16}"),
    "logFile": re.compile(r"[\w .()\-]{1,96}"),
    "dir": re.compile(r"S2C|C2S"),
    "text": re.compile(r"block -?\d{1,10} -?\d{1,10} -?\d{1,10}|combat_done|(?:un)?highlight [1-9][0-9]?"),
}
CONTROL = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f]")
CARD_ID = re.compile(r"[A-Za-z0-9_]{1,64}")
NAME = re.compile(r"(\d{8}_\d{6}_(?:game|log)[0-9A-Za-z_]{1,40})(?: \(\d+\))?\.jsonl(?:\.gz)?")


REASONS = {  # code: the English reason ({0} = its detail); the plugin's catalogs say it per language (import.reason.<code>)
    "fieldType": "a line's {0} field is not of its type",
    "fieldForm": "a line's {0} field isn't of the expected form",
    "unknownProtocolField": "a packet has fields the game's protocol doesn't have ({0})",
    "oddText": "a packet has an odd text in {0}",
    "notObject": "a line is not a JSON object",
    "unknownKind": "a line of an unknown kind",
    "connectNotFirst": "the connection line isn't first",
    "secondConnect": "a second connection line",
    "unknownField": "a line has an unknown field {0}",
    "missingField": "a line has no {0}",
    "unknownPacketType": "a packet of an unknown type {0}",
    "packetTooLarge": "a packet is too large",
    "badBase64": "a packet's body is not valid base64",
    "lengthMismatch": "a packet's length doesn't match its body",
    "noLayout": "a packet of a type with no known layout ({0})",
    "noDecode": "a {0} packet doesn't decode",
    "inexactDecode": "a {0} packet doesn't decode exactly",
    "tooLargeUnpacked": "too large once unpacked",
    "lineTooLong": "a line is too long",
    "tooManyLines": "too many lines",
    "notUtf8": "not text (UTF-8)",
    "badGzip": "a damaged or incomplete gzip file",
    "notJson": "a line is not valid JSON",
    "noGame": "no game in it",
    "unreadableGame": "the game can't be read",
    "unreadableGameAt": "the game of {0} can't be read",
    "notBattlegrounds": "not a Battlegrounds game with a player to watch",
    "badCardId": "a card id of an unexpected form",
    "unreadableLog": "the Power.log can't be read",
    "noBgInLog": "no Battlegrounds game in the Power.log",
    "notFile": "not a file",
    "tooLargeReplay": "too large for a replay",
    "tooLargeLog": "too large for a Power.log",
    "notReplay": "not a replay or a Power.log",
    "unreadable": "couldn't be read ({0})",
    "tooSlow": "it took too long to read",
    "alreadyIn": "already in {0}",
}


class Refused(Exception):
    """A file that isn't a replay (or a Power.log) the importer will store: a code from REASONS, its detail (a field, a
    packet name) and, as the message, the English reason."""

    def __init__(self, code: str, detail=None):
        self.code = code
        self.detail = "" if detail is None else str(detail)
        super().__init__(REASONS[code].format(self.detail))

    def row(self) -> dict:
        return {"result": "refused", "code": self.code, "detail": self.detail, "reason": str(self)}


def _check_value(kind: str, key: str, typ: str, v) -> None:
    if typ == BOOL:
        ok = isinstance(v, bool)
    elif typ == INT:
        ok = isinstance(v, int) and not isinstance(v, bool) and abs(v) < 1 << 63
    elif typ == NUM:
        ok = (isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(v) and 0 <= v < 1e13)
    elif typ == OPT_STR:
        ok = v is None or isinstance(v, str)
    else:
        ok = isinstance(v, str)
    if not ok:
        raise Refused("fieldType", f"{kind}.{key}")
    pattern = PATTERNS.get(key)
    if isinstance(v, str) and pattern is not None and not pattern.fullmatch(v):
        raise Refused("fieldForm", f"{kind}.{key}")


def _check_decoded(obj, path: str = "") -> int:
    """No field the schema doesn't know, and strings without control characters, anywhere in a decoded body. Returns
    the number of messages and list items in it."""
    count = 0
    if isinstance(obj, dict):
        if "_unknown" in obj:
            raise Refused("unknownProtocolField", path or "top")
        count = 1
        for k, v in obj.items():
            count += _check_decoded(v, f"{path}.{k}" if path else k)
    elif isinstance(obj, list):
        for v in obj:
            count += _check_decoded(v, path) or 1
    elif isinstance(obj, str):
        if len(obj) > MAX_STRING or CONTROL.search(obj):
            raise Refused("oddText", path)
    return count


def check_line(obj, first: bool) -> tuple[dict, int]:
    """One recording line checked; returns the line to store (only its known fields, the body re-encoded) and the
    number of messages and list items in its packet."""
    objects = 0
    if not isinstance(obj, dict):
        raise Refused("notObject")
    kind = obj.get("kind")
    fields = FIELDS.get(kind) if isinstance(kind, str) else None
    if fields is None:
        raise Refused("unknownKind")
    if first != (kind == "connect"):
        raise Refused("connectNotFirst" if first else "secondConnect")
    for key in obj:
        if key not in fields:
            raise Refused("unknownField", f"{key!r}"[:80])
    for key in REQUIRED[kind]:
        if key not in obj:
            raise Refused("missingField", f"{kind}.{key}")
    for key, v in obj.items():
        _check_value(kind, key, fields[key], v)
    out = {k: obj[k] for k in fields if k in obj}
    if kind == "packet":
        ptype = obj["type"]
        if ptype not in PACKET_NAMES:
            raise Refused("unknownPacketType", ptype)
        if len(obj["body"]) > (MAX_BODY * 4) // 3 + 4:
            raise Refused("packetTooLarge")
        try:
            body = base64.b64decode(obj["body"], validate=True)
        except (binascii.Error, ValueError):
            raise Refused("badBase64") from None
        if len(body) != obj["len"]:
            raise Refused("lengthMismatch")
        if body:
            msg = "PegasusGame." + PACKET_NAMES[ptype]
            if msg not in schema():
                raise Refused("noLayout", PACKET_NAMES[ptype])
            try:
                decoded = decode(msg, body)
                again = encode(msg, decoded)
            except Refused:
                raise
            except Exception:  # noqa: BLE001 - any failure to decode a hostile body is a refusal
                raise Refused("noDecode", PACKET_NAMES[ptype]) from None
            if again != body:
                raise Refused("inexactDecode", PACKET_NAMES[ptype])
            objects = _check_decoded(decoded)
            out["body"] = base64.b64encode(again).decode("ascii")
        out = scrub_line(out)
    elif kind in ("connect", "reconnect"):
        out = scrub_line(out)
    return out, objects


def _read_text(path: Path, gz: bool):
    """The file's lines, read-only, under the unpacked size, line length and line count caps."""
    total = 0
    count = 0
    with path.open("rb") as raw:
        stream = gzip.GzipFile(fileobj=raw, mode="rb") if gz else raw
        try:
            while True:
                line = stream.readline(MAX_LINE + 1)
                if not line:
                    return
                total += len(line)
                if total > MAX_UNPACKED:
                    raise Refused("tooLargeUnpacked")
                if len(line) > MAX_LINE:
                    raise Refused("lineTooLong")
                count += 1
                if count > MAX_LINES:
                    raise Refused("tooManyLines")
                try:
                    yield line.decode("utf-8")
                except UnicodeDecodeError:
                    raise Refused("notUtf8") from None
        except (OSError, EOFError, gzip.BadGzipFile):
            raise Refused("badGzip") from None


def rebuild(path: Path, gz: bool, out: Path) -> None:
    """Check every line of a recording and write the checked copy to out (gzipped)."""
    first = True
    lines = objects = 0
    with gzip.open(out, "wt", encoding="utf-8", compresslevel=6) as fh:
        for text in _read_text(path, gz):
            text = text.strip()
            if not text:
                continue
            try:
                obj = json.loads(text)
            except (json.JSONDecodeError, RecursionError):
                raise Refused("notJson") from None
            line, inside = check_line(obj, first)
            objects += inside
            if objects > MAX_OBJECTS:
                raise Refused("tooLargeUnpacked")
            fh.write(json.dumps(line, separators=(",", ":"), ensure_ascii=False) + "\n")
            first = False
            lines += 1
    if lines < 2:
        raise Refused("noGame")


def check_row(path: Path):
    """The checked copy as the catalog reads it (returned): a Battlegrounds game with a watched player, plain card
    ids."""
    from .catalog import read_game  # its packets are already checked
    try:
        g = read_game(path)
    except Exception:  # noqa: BLE001
        raise Refused("unreadableGame") from None
    if g is None:
        raise Refused("notBattlegrounds")
    cards = [g.hero, *g.hero_powers, *g.trinkets, *g.hp_quest] + [m[0] for m in g.board + g.hand]
    for card in cards:
        if card and not CARD_ID.fullmatch(str(card)):
            raise Refused("badCardId")
    return g


def game_id(path: Path, out: Path) -> str:
    """The id to store it under: the shared file's own name (a browser's " (1)" taken off), else the time it was
    received and the game's handle."""
    m = NAME.fullmatch(path.name)
    if m:
        return m.group(1)
    handle = 0
    with gzip.open(out, "rt", encoding="utf-8") as fh:
        handle = json.loads(fh.readline()).get("gameHandle", 0) or 0
    when = dt.datetime.fromtimestamp(path.stat().st_mtime)
    return f"{when:%Y%m%d_%H%M%S}_game{int(handle) & 0x7FFFFFFF}"


def whose_game(path: Path) -> tuple | None:
    """Which game a recording is of, and whose: the GAME_SEED and the players' account ids of its first CreateGame
    (each player of a lobby gets a game of their own from the server). None when it can't be read."""
    try:
        with gzip.open(path, "rb") if path.name.endswith(".gz") else path.open("rb") as fh:
            for line in fh:
                obj = json.loads(line)
                if obj.get("type") != POWER_HISTORY:
                    continue
                for e in decode("PegasusGame.PowerHistory", base64.b64decode(obj["body"])).get("List", []):
                    if "CreateGame" in e:
                        game = e["CreateGame"]
                        seed = next((t["Value"] for t in game["GameEntity"].get("Tags", []) if t["Name"] == TAG_GAME_SEED), 0)
                        return seed, [(p["GameAccountId"].get("Hi", 0), p["GameAccountId"].get("Lo", 0))
                                      for p in game.get("Players", [])]
    except Exception:  # noqa: BLE001 - a file of the player's own folders, damaged or being written
        pass
    return None


def place(gid: str, out: Path, folders: list[Path]) -> tuple[str, Path | None]:
    """The id for the game in out, and the folder it is already in, if any. The id is a name of the start second and
    the game handle, so two players' recordings of one match can share it: another game's gets _2, _3 and so on."""
    game = None
    for n in itertools.count(1):
        name = gid if n == 1 else f"{gid}_{n}"
        there = [f for folder in folders for f in (folder / f"{name}.jsonl.gz", folder / f"{name}.jsonl") if f.is_file()]
        if not there:
            return name, None
        game = game or whose_game(out)
        for f in there:
            if whose_game(f) == game:
                return name, f.parent


def import_recording(path: Path, into: Path, known: list[Path], gz: bool) -> dict:
    tmp = into / f".import-{os.getpid()}.tmp.gz"
    try:
        rebuild(path, gz, tmp)
        g = check_row(tmp)
        gid, where = place(game_id(path, tmp), tmp, [into, *known])
        # The game as the page names it (hero card id, place, start "YYYY-MM-DD HH:MM" from the id).
        game = {"id": gid, "hero": g.hero, "place": g.place, "start": f"{gid[:4]}-{gid[4:6]}-{gid[6:8]} {gid[9:11]}:{gid[11:13]}"}
        if where is not None:
            return {"result": "exists", **game, "code": "alreadyIn", "detail": where.name,
                    "reason": REASONS["alreadyIn"].format(where.name)}
        os.replace(tmp, into / f"{gid}.jsonl.gz")
        return {"result": "imported", **game}
    finally:
        tmp.unlink(missing_ok=True)


def import_log(path: Path, into: Path, known: list[Path]) -> list[dict]:
    """A Power.log's Battlegrounds games, converted in a folder of their own, then checked like any recording."""
    from . import powerlog
    work = Path(tempfile.mkdtemp(prefix="hsrw-import-"))
    try:
        # The converter prints its progress; stdout carries only the results here.
        with contextlib.redirect_stdout(sys.stderr):
            try:
                games, parser = powerlog.read([path])
            except Exception:  # noqa: BLE001
                raise Refused("unreadableLog") from None
            for d in parser.dropped:
                print(f"{d.header.get('GameType', 'game')} at {d.where} can't be read")
            enums_build = powerlog.Enums().build

        def convert(g) -> Path | Refused | None:
            if not g.is_battlegrounds:
                return None
            if not g.local_player:
                return Refused("notBattlegrounds")  # no single player whose game it is
            try:
                with contextlib.redirect_stdout(sys.stderr):
                    return powerlog.write_game(g, work, enums_build)
            except Exception:  # noqa: BLE001 - this game can't be stored; the others can
                return Refused("unreadableGame")

        results = []
        for out in map(convert, games):  # each game out of memory again before its file is checked
            if out is None:
                continue
            try:
                if isinstance(out, Refused):
                    raise out
                r = import_recording(out, into, known, True)
            except Refused as e:
                r = e.row()
            results.append(r)
        lost = [Refused("unreadableGameAt", d.time).row() for d in parser.dropped if not d.is_other_mode]
        if not results:
            # "No Battlegrounds game" only when the log's games are known to be of other modes.
            raise Refused("unreadableLog" if lost or not (games or parser.dropped) else "noBgInLog")
        return results + lost
    finally:
        shutil.rmtree(work, ignore_errors=True)


def import_file(path: Path, into: Path, known: list[Path]) -> list[dict]:
    if path.is_symlink() or not path.is_file():
        raise Refused("notFile")
    size = path.stat().st_size
    with path.open("rb") as fh:
        head = fh.read(65536)
    if head[:2] == b"\x1f\x8b":
        if size > MAX_FILE:
            raise Refused("tooLargeReplay")
        return [import_recording(path, into, known, True)]
    if head.lstrip()[:1] == b"{":
        if size > MAX_FILE * 4:
            raise Refused("tooLargeReplay")
        return [import_recording(path, into, known, False)]
    if b"GameState." in head or b"PowerTaskList." in head:
        if size > MAX_LOG:
            raise Refused("tooLargeLog")
        return import_log(path, into, known)
    raise Refused("notReplay")


def import_in_time(path: Path, into: Path, known: list[Path]) -> list[dict]:
    """import_file, a refusal given as a result too, and given up on after MAX_SECONDS."""
    late = []

    def give_up() -> None:
        late.append(True)
        _thread.interrupt_main()  # a KeyboardInterrupt there: no "except Exception" on the way holds it

    timer = threading.Timer(MAX_SECONDS, give_up)
    timer.daemon = True
    timer.start()
    try:
        return import_file(path, into, known)
    except Refused as e:
        return [e.row()]
    except KeyboardInterrupt:
        if not late:
            raise
        return [Refused("tooSlow").row()]
    except Exception as e:  # noqa: BLE001 - one bad file never stops the others
        return [Refused("unreadable", type(e).__name__).row()]
    finally:
        timer.cancel()


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Import shared replays and Power.log files, checked, into a folder.")
    ap.add_argument("files", nargs="+", type=Path)
    ap.add_argument("--into", type=Path, required=True, help="the Imported folder")
    ap.add_argument("--known", type=Path, action="append", default=[], help="another folder a game may already be in")
    args = ap.parse_args(argv)
    args.into.mkdir(parents=True, exist_ok=True)
    out = sys.stdout
    for path in args.files:
        for r in import_in_time(path, args.into, args.known):
            out.write(json.dumps({"file": path.name, **r}, ensure_ascii=False) + "\n")
            out.flush()
    return 0


if __name__ == "__main__":
    sys.exit(main())
