"""Check that the catalog scan lists every game it can read, whatever else lies in the recordings folder.

Works on copies of the given recordings in a temporary folder: damaged files put beside them must cost only
themselves and stay as they were on disk. With --old, the rows are also compared with those another checkout's
scan makes of the same recordings. Two or three short games are enough.

    python tools/check_catalog_scan.py <recording or folder> [...] [--old <another checkout>]
"""
from __future__ import annotations

import argparse
import asyncio
import gzip
import json
import logging
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from hsserver import catalog, recording  # noqa: E402
from hsserver.library import Library  # noqa: E402

BAD = "20990101_000000_game9"  # the damaged file's id: the newest, so nothing hides behind the good games


class Messages(logging.Handler):
    """What the scan logged (the plugin passes it on to its own log)."""

    def __init__(self):
        super().__init__()
        self.lines: list[str] = []

    def emit(self, record):
        self.lines.append(record.getMessage())


def scan(folder: Path, **kw) -> tuple[list[str], list[str], str]:
    """The ids in the rows file after a scan of folder, what the scan logged, and the exception that ended it."""
    seen, error = Messages(), ""
    logging.getLogger().addHandler(seen)
    try:
        catalog.scan(folder, **kw)
    except Exception as e:  # noqa: BLE001
        error = f"the scan was aborted by {type(e).__name__}: {e}"
    finally:
        logging.getLogger().removeHandler(seen)
    return listed(folder), seen.lines, error


def rows(folder: Path) -> list[str]:
    path = folder / catalog.ROWS_NAME
    return path.read_text(encoding="utf-8").splitlines() if path.is_file() else []


def listed(folder: Path) -> list[str]:
    return [line.split("|")[0] for line in rows(folder)]


def plain(path: Path) -> bytes:
    """A recording's lines."""
    return gzip.decompress(path.read_bytes()) if path.name.endswith(".gz") else path.read_bytes()


def damaged(good: Path) -> dict[str, tuple[str, bytes | None]]:
    """What can go wrong with a file -> its suffix and content (None: a folder)."""
    text = plain(good)
    packed = gzip.compress(text, 6)
    first = text.index(b"\n") + 1
    return {
        "a .gz of zeros": (".jsonl.gz", bytes(len(packed))),
        "a .gz cut short": (".jsonl.gz", packed[:len(packed) // 2]),
        "a .gz damaged inside": (".jsonl.gz", packed[:5000] + b"\x55" * 400 + packed[5400:]),
        "an empty .gz": (".jsonl.gz", b""),
        "a file of zeros": (".jsonl", bytes(4096)),
        "an empty file": (".jsonl", b""),
        "a line that is a number": (".jsonl", text[:first] + b"12\n"),
        "a packet that isn't one": (".jsonl", text[:first] + b'{"kind":"packet","seq":1,"ms":1,"dir":"S2C","type":19,"body":"/////w=="}\n'),
        "a folder": (".jsonl", None),
    }


class Folder:
    """A temporary recordings folder: the good games, already known to its catalog unless fresh."""

    def __init__(self, base: Path, root: Path, name: str, fresh: bool = False):
        self.path = root / name
        shutil.copytree(base, self.path, ignore=shutil.ignore_patterns(".catalog.txt", *([".catalog*"] if fresh else [])))
        self.good = sorted((recording.game_id(p) for p in recording.recordings(self.path)), reverse=True)

    def put(self, name: str, content: bytes | None) -> Path:
        path = self.path / name
        if content is None:
            path.mkdir()
        else:
            path.write_bytes(content)
        return path


def check_same_rows(base: Path, root: Path, old: Path | None) -> list[str]:
    """Good recordings give the rows they always gave."""
    f = Folder(base, root, "same", fresh=True)
    ids, _, error = scan(f.path)
    problems = [error] if error else []
    if ids != f.good:
        problems.append(f"listed {ids}, not {f.good}")
    if old:
        g = Folder(base, root, "same_old", fresh=True)
        subprocess.run([sys.executable, "-m", "hsserver.catalog", str(g.path)], cwd=old, check=True, capture_output=True)
        if rows(f.path) != rows(g.path):
            problems.append("the rows differ from the other checkout's")
    return problems


def check_damaged(base: Path, root: Path, old: Path | None) -> list[str]:
    """A damaged file costs only itself: the good games are listed, it stays as it was, the log names it."""
    problems = []
    good = recording.recordings(base)[0]
    for i, (what, (suffix, content)) in enumerate(damaged(good).items()):
        f = Folder(base, root, f"bad{i}")
        bad = f.put(BAD + suffix, content)
        ids, log, error = scan(f.path)
        if error or ids != f.good:
            problems.append(f"{what}: {len(ids)} of {len(f.good)} good games listed; {error}")
        if not bad.exists() or (content is not None and bad.read_bytes() != content):
            problems.append(f"{what}: the file was changed")
        if content and not any(bad.name in line for line in log):
            problems.append(f"{what}: the log doesn't name it")
    return problems


def check_first_scan(base: Path, root: Path, old: Path | None) -> list[str]:
    """Every kind of damaged file at once, in a folder never scanned before."""
    f = Folder(base, root, "first", fresh=True)
    good = recording.recordings(base)[0]
    for i, (suffix, content) in enumerate(damaged(good).values()):
        f.put(f"209901{i + 1:02d}_000000_game{i}{suffix}", content)
    ids, _, error = scan(f.path)
    return [f"{len(ids)} of {len(f.good)} good games listed; {error}"] if error or ids != f.good else []


def check_gone(base: Path, root: Path, old: Path | None) -> list[str]:
    """A recording deleted or moved while the scan runs."""
    f = Folder(base, root, "gone")
    real = catalog.recordings
    catalog.recordings = lambda folder: [*real(folder), Path(folder) / (BAD + ".jsonl.gz")]
    try:
        ids, _, error = scan(f.path)
    finally:
        catalog.recordings = real
    return [f"{len(ids)} of {len(f.good)} games listed; {error}"] if error or ids != f.good else []


def check_rows_file(base: Path, root: Path, old: Path | None) -> list[str]:
    """The rows file itself damaged, or open in another program while it is replaced."""
    problems = []
    f = Folder(base, root, "rowsbad")
    f.put(catalog.ROWS_NAME, b"\xff\xfe\x00\xd8 not text")
    _, _, error = scan(f.path)
    if error or [line.split(b"|")[0].decode() for line in (f.path / catalog.ROWS_NAME).read_bytes().splitlines()] != f.good:
        problems.append(f"a damaged rows file wasn't replaced; {error}")
    f = Folder(base, root, "rowsopen")
    held = open(f.put(catalog.ROWS_NAME, b"old"), "rb")
    threading.Timer(0.4, held.close).start()
    ids, _, error = scan(f.path)
    if error or ids != f.good:
        problems.append(f"a rows file open for 0.4 s wasn't replaced; {error}")
    held.close()
    return problems


def check_cut_off(base: Path, root: Path, old: Path | None) -> list[str]:
    """A scan cut off keeps the games it had read, the newest first, and what was listed before."""
    problems = []
    real, read = catalog.load, []

    class Cut(BaseException):
        pass

    def one_only(path):
        if read:
            raise Cut
        read.append(recording.game_id(path))
        return real(path)

    for name, fresh in (("a first scan", True), ("a scan with a new cache version", False)):
        f = Folder(base, root, f"cut{fresh}", fresh)
        if not fresh:
            shutil.copy2(base / catalog.ROWS_NAME, f.path)
            (f.path / catalog.CACHE_NAME).unlink()
        read.clear()
        catalog.load = one_only
        try:
            catalog.scan(f.path)
        except Cut:
            pass
        finally:
            catalog.load = real
        want = f.good[:1] if fresh else f.good
        if listed(f.path) != want:
            problems.append(f"{name}, cut off after {read}: listed {listed(f.path)}, not {want}")
        again: list[str] = []
        catalog.load = lambda path: again.append(recording.game_id(path)) or real(path)
        try:
            ids, _, error = scan(f.path)
        finally:
            catalog.load = real
        if error or ids != f.good or sorted(again) != sorted(set(f.good) - set(read)):
            problems.append(f"{name}: the next scan read {again} and listed {ids}; {error}")
    return problems


def check_retry(base: Path, root: Path, old: Path | None) -> list[str]:
    """A game that couldn't be read is listed once it can be: unlocked, repaired, or its bug fixed."""
    problems = []

    def expect(what: str, f: Folder, ids: list[str], named: bool = False):
        got, log, error = scan(f.path)
        if error or got != ids:
            problems.append(f"{what}: {len(got)} games listed, not {len(ids)}; {error}")
        if named and not any("skipping " + BAD in line or "skipping " + f.good[0] in line for line in log):
            problems.append(f"{what}: the log doesn't name it")

    f = Folder(base, root, "locked", fresh=True)
    if sys.platform == "win32":
        import ctypes
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.CreateFileW.restype = ctypes.c_void_p
        handle = kernel.CreateFileW(str(recording.find(f.path, f.good[0])), 0x80000000, 0, None, 3, 0, None)  # no sharing
        expect("a file locked by another program", f, f.good[1:], named=True)
        kernel.CloseHandle(ctypes.c_void_p(handle))
        expect("the file unlocked", f, f.good)

    f = Folder(base, root, "repaired")
    good = recording.recordings(base)[0]
    f.put(BAD + ".jsonl.gz", gzip.compress(plain(good))[:-100])
    expect("a damaged file", f, f.good, named=True)
    expect("a damaged file, second scan", f, f.good, named=True)
    f.put(BAD + ".jsonl.gz", good.read_bytes() if good.name.endswith(".gz") else gzip.compress(good.read_bytes()))
    expect("the file repaired", f, [BAD, *f.good])

    f = Folder(base, root, "fixed", fresh=True)
    real, reader = catalog.load, getattr(catalog, "_reader", None)

    def buggy(path):
        raise KeyError("a bug in the reader")

    catalog.load, catalog._reader = buggy, lambda: 1
    expect("a bug in the reader", f, [], named=True)
    catalog.load, catalog._reader = real, reader
    expect("the bug fixed", f, f.good)

    f = Folder(base, root, "unexplained")
    cache = f.path / catalog.CACHE_NAME
    text = json.loads(cache.read_text(encoding="utf-8"))
    for entry in text["files"].values():
        entry["game"] = None  # as a cache written before the reasons were kept
    cache.write_text(json.dumps(text), encoding="utf-8")
    expect("games an older version gave up on", f, f.good)
    return problems


def check_cache(base: Path, root: Path, old: Path | None) -> list[str]:
    """Whatever is wrong with the cache, the recordings themselves are read again and listed."""
    f = Folder(base, root, "cache")
    path = f.path / catalog.CACHE_NAME
    text, want = path.read_text(encoding="utf-8"), rows(base)
    name = recording.recordings(f.path)[0].name

    def entry(**change):
        return lambda c: c["files"].__setitem__(name, {**c["files"][name], **change})

    def game(**change):
        return lambda c: c["files"][name]["game"].update(change)

    problems = []
    for what, damage in {
        "files a list": lambda c: c.update(files=[]), "files null": lambda c: c.update(files=None),
        "an entry a list": lambda c: c["files"].__setitem__(name, []), "an entry null": lambda c: c["files"].__setitem__(name, None),
        "a game a list": entry(game=[1]), "a game empty": entry(game={}), "a game a text": entry(game="x"),
        "no game, the reason a list": entry(game=None, why=[]), "the reader a list": entry(game=None, why="x", reader=[]),
        "a board null": game(board=None), "a board a text": game(board="abc"), "a card too short": game(board=[["X", 1]]),
        "a card's attack a text": game(board=[["X", "1", 1, 0, ""]]), "icon tags a list": game(icon_tags=[]),
        "icon tags of nothing": game(icon_tags={"h0": [[1]]}), "a hero null": game(hero=None), "a place null": game(place=None),
        "another game's id": game(id="20200101_000000_game1"), "an unknown field": game(extra=1),
        "a field missing": lambda c: c["files"][name]["game"].pop("hand"),
    }.items():
        cache = json.loads(text)
        damage(cache)
        path.write_text(json.dumps(cache), encoding="utf-8")
        (f.path / catalog.ROWS_NAME).unlink(missing_ok=True)
        _, _, error = scan(f.path)
        if error or rows(f.path) != want:
            problems.append(f"{what}: {len(rows(f.path))} rows, not the {len(want)} as they were; {error}")
        elif path.read_text(encoding="utf-8") != text:
            problems.append(f"{what}: the cache wasn't repaired")
    return problems


def check_unwritten(base: Path, root: Path, old: Path | None) -> list[str]:
    """Games that no rows file could take end the scan with an exit code of 1; the fallback's rows may take them."""
    problems = []
    real, argv = catalog._write, sys.argv
    for what, refuses, options, want in (
            ("one folder", ["one"], [], 1), ("one folder without games", ["empty"], [], 0),
            ("the saved games' folder", ["saved"], ["--saved", "saved"], 1),
            ("a folder with a fallback", ["one"], ["--fallback", "new"], 0),
            ("a folder and its fallback", ["one", "new"], ["--fallback", "new"], 1),
            ("nothing", [], ["--saved", "saved"], 0)):
        where = root / ("unwritten " + what)
        for name in ("one", "saved", "empty"):
            Folder(base, where, name)
        for path in recording.recordings(where / "empty"):
            path.unlink()
        catalog._write = lambda path, text: None if path.parent.name in refuses else real(path, text)
        sys.argv = ["catalog", str(where / ("empty" if "empty" in refuses else "one"))]
        sys.argv += [str(where / x) if x in ("saved", "new") else x for x in options]
        try:
            code = catalog.main()
        finally:
            catalog._write, sys.argv = real, argv
        if code != want:
            problems.append(f"{what} takes no rows: exit code {code}, not {want}")
        if "--fallback" in options and want == 0 and len(listed(where / "new")) != len(recording.recordings(base)):
            problems.append(f"{what}: the fallback's rows are {listed(where / 'new')}")
    return problems


def check_reasons(base: Path, root: Path, old: Path | None) -> list[str]:
    """The log says how many recordings aren't listed and why; those reasons are remembered."""
    f = Folder(base, root, "reasons")
    text = plain(recording.recordings(base)[0])
    first = json.loads(text[:text.index(b"\n")])
    f.put("20990101_000000_game1.jsonl", json.dumps({**first, "nextGameType": "GT_RANKED"}).encode() + text[text.index(b"\n"):])
    f.put("20990102_000000_game2.jsonl", json.dumps(first).encode() + b"\n")
    f.put("20990103_000000_nosession.jsonl", text[text.index(b"\n") + 1:])
    problems = []
    for scanned in ("first", "second"):
        ids, log, error = scan(f.path)
        summary = next((line for line in log if line.startswith("listed ")), "no summary")
        if error or ids != f.good or not all(x in summary for x in (
                f"listed {len(f.good)} game(s)", "1 not Battlegrounds (GT_RANKED)", "1 left before the game began",
                "1 no connection recorded")):
            problems.append(f"{scanned} scan: {summary}; {error}")
    return problems


def check_compress(base: Path, root: Path, old: Path | None) -> list[str]:
    """Compressing a recording: the copy is flushed to the disk before the original is deleted."""
    f = Folder(base, root, "compress", fresh=True)
    text = plain(recording.recordings(base)[0])
    path = f.put(BAD + ".jsonl", text)
    steps: list[str] = []
    real = recording.os.fsync, recording.os.replace, Path.unlink
    recording.os.fsync = lambda fd: steps.append("flush") or real[0](fd)
    recording.os.replace = lambda a, b: steps.append("name") or real[1](a, b)
    Path.unlink = lambda self, **kw: steps.append("delete") or real[2](self, **kw)
    try:
        out = recording.compress(path)
    finally:
        recording.os.fsync, recording.os.replace, Path.unlink = real
    problems = [] if steps == ["flush", "name", "delete"] else [f"the steps were {steps}"]
    if path.exists() or plain(out) != text:
        problems.append("the copy isn't the recording")
    return problems


def check_keep(base: Path, root: Path, old: Path | None) -> list[str]:
    """Only the oldest games are deleted beyond the number kept, whatever year the files' names say."""
    problems = []
    good = recording.recordings(base)[0]
    for what, year in (("a Buddhist calendar", "2569"), ("an Islamic calendar", "1448")):
        f = Folder(base, root, f"keep{year}", fresh=True)
        for path in recording.recordings(f.path):
            path.unlink()
        # Four games on four days; that calendar named the first two files, or the last two.
        for names in ([year, year, "2026", "2026"], ["2026", "2026", year, year]):
            ids = []
            for day, start in enumerate(names):
                path = f.put(f"{start}12{day + 1:02d}_120000_game{day}.jsonl.gz", good.read_bytes())
                played = time.mktime((2026, 12, 1 + day, 12, 40, 0, 0, 0, -1))
                os.utime(path, (played, played))
                ids.append(recording.game_id(path))
            got, _, error = scan(f.path, keep=3)
            if error or got != ids[:0:-1]:
                problems.append(f"{what}, {names}: kept {got}; {error}")
            for path in recording.recordings(f.path):
                path.unlink()
    # Games in the order they were played: the day their file's name says and the day it was last written. A game goes
    # only if both put it behind the three newest.
    now = time.time()
    today = {name: int((now + days * 86400) // 86400) for name, days in (("d-5", -5), ("d-4", -4), ("d-3", -3), ("d-2", -2),
             ("d-1", -1), ("a week behind", -8), ("a year ahead", 366))} | {"1980": 3652, "2000": 10957}
    for what, dates, gone in (
            ("nothing wrong", [("d-5", "d-5"), ("d-4", "d-4"), ("d-3", "d-3"), ("d-2", "d-2")], [0]),
            ("the newest file's date reset to 1980", [("d-5", "d-5"), ("d-4", "d-4"), ("d-3", "d-3"), ("d-2", "1980")], [0]),
            ("every date reset to 1980", [("d-5", "1980"), ("d-4", "1980"), ("d-3", "1980"), ("d-2", "1980")], [0]),
            ("the old files copied today", [("d-5", "d-1"), ("d-4", "d-1"), ("d-3", "d-3"), ("d-2", "d-2")], []),
            ("the clock back in 2000 for the newest", [("d-5", "d-5"), ("d-4", "d-4"), ("d-3", "d-3"), ("2000", "2000")], []),
            ("the clock set right during the newest", [("d-5", "d-5"), ("d-4", "d-4"), ("d-3", "d-3"), ("a week behind", "d-2")], []),
            ("the clock a year ahead for three games", [("a year ahead", "a year ahead")] * 3 + [("d-3", "d-3"), ("d-2", "d-2")], [])):
        f = Folder(base, root, "dates" + str(abs(hash(what))), fresh=True)
        for path in recording.recordings(f.path):
            path.unlink()
        ids = []
        for i, (named, written) in enumerate(dates):
            day = time.strftime("%Y%m%d", time.gmtime(today[named] * 86400))
            path = f.put(f"{day}_12000{i}_game{i}.jsonl.gz", good.read_bytes())
            os.utime(path, (today[written] * 86400 + 43200 + i,) * 2)
            ids.append(recording.game_id(path))
        _, _, error = scan(f.path, keep=3)
        left = {recording.game_id(p) for p in recording.recordings(f.path)}
        if error or left != {gid for i, gid in enumerate(ids) if i not in gone}:
            problems.append(f"{what}: deleted games {[i for i, gid in enumerate(ids) if gid not in left]}, not {gone}; {error}")
        if sorted(listed(f.path)) != sorted(left):
            problems.append(f"{what}: listed {listed(f.path)}, not what is left")
    f = Folder(base, root, "times", fresh=True)
    path = f.put(BAD + ".jsonl", plain(good))
    os.utime(path, (1.6e9, 1.6e9))
    if recording.compress(path).stat().st_mtime != 1.6e9:
        problems.append("compressing a recording changed its write time")
    return problems


def check_fallback(base: Path, root: Path, old: Path | None) -> list[str]:
    """While the recordings folder refuses writes, its new games and those of the fallback folder are all listed."""
    good = recording.recordings(base)[0].read_bytes()
    f, g = Folder(base, root, "refuses"), Folder(base, root, "fallback", fresh=True)
    for path in recording.recordings(g.path):
        path.unlink()
    scan(f.path)
    f.put(BAD + ".jsonl.gz", good)  # recorded there just before
    ids = [f"2099020{day}_000000_game{day}" for day in (2, 1)]
    for gid in ids:
        g.put(gid + ".jsonl.gz", good)
    real, argv = catalog._write, sys.argv
    catalog._write = lambda path, text: None if path.parent == f.path else real(path, text)
    sys.argv = ["catalog", str(f.path), "--keep", "1", "--fallback", str(g.path)]
    unlink = Path.unlink
    Path.unlink = lambda self, **kw: None if self.parent == f.path else unlink(self, **kw)
    try:
        code = catalog.main()
    finally:
        catalog._write, sys.argv, Path.unlink = real, argv, unlink
    problems = [] if code == 0 else [f"exit code {code}"]
    if sorted(listed(g.path)) != sorted([*ids, BAD]):
        problems.append(f"the fallback's rows are {listed(g.path)}")
    if listed(f.path) != f.good:
        problems.append(f"the refusing folder's rows changed: {listed(f.path)}")
    if [recording.game_id(p) for p in recording.recordings(g.path)] != sorted(ids):
        problems.append("a recording in the fallback folder was deleted")
    server = Library(f.path, fallback=g.path)
    server._load = lambda gid, path: asyncio.sleep(0)

    async def ask(gid):
        return server.request(gid)

    for gid in (ids[0], BAD):
        if not asyncio.run(ask(gid)).startswith("library=loading"):
            problems.append(f"the server doesn't find {gid}: {server.status()}")
    return problems


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("recordings", nargs="+", type=Path)
    ap.add_argument("--old", type=Path, help="another checkout whose rows must be the same")
    args = ap.parse_args()
    logging.getLogger().setLevel(logging.INFO)
    failed = 0
    checks = [(name[6:], f) for name, f in globals().items() if name.startswith("check_")]
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
        base, root = Path(tmp) / "base", Path(tmp)
        base.mkdir()
        for arg in args.recordings:
            for path in recording.recordings(arg) if arg.is_dir() else [arg]:
                shutil.copy2(path, base)
        catalog.scan(base)  # known games: the checks don't read them again unless they need to
        for name, check in checks:
            t = time.perf_counter()
            try:
                problems = check(base, root, args.old)
            except Exception as e:  # noqa: BLE001
                problems = [f"the check stopped: {type(e).__name__}: {e}"]
            print(f"{'FAIL' if problems else 'ok  '} {name} ({time.perf_counter() - t:.1f} s): {check.__doc__.splitlines()[0]}"
                  + "".join(f"\n     {p}" for p in problems))
            failed += bool(problems)
    print(f"{len(checks) - failed}/{len(checks)} ok")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
