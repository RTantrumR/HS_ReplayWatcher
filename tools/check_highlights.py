"""Check the highlights: turns the player marked while playing (plugin HighlightNote.cs), from the recording to the page.

Marks are written into copies of the given recordings at known moments, in a temporary folder: in the shop, in a fight,
in the Timewarped Tavern if the game has one, taken back, marked again. Then the replay's points, the catalog's row, the
shared and imported copy, and the scan's --keep are compared with what was written.

    python tools/check_highlights.py <recording>...
"""
from __future__ import annotations

import argparse
import gzip
import json
import logging
import shutil
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from hsserver import catalog, recording  # noqa: E402
from hsserver.importer import PATTERNS, Refused, import_file  # noqa: E402
from hsserver.replay import HANDSHAKE, ReplayData  # noqa: E402
from hsserver.share import share  # noqa: E402


def lines_of(path: Path) -> list[dict]:
    data = path.read_bytes()
    return [json.loads(x) for x in (gzip.decompress(data) if path.name.endswith(".gz") else data).splitlines() if x.strip()]


def marked(lines: list[dict], marks: list[tuple[float, str]]) -> list[dict]:
    """The lines with a note for each (ms, text), in time order as the recorder writes them, and the sequence made whole."""
    lines, notes = list(lines), sorted(marks)
    for ms, text in notes:
        at = next((i for i, x in enumerate(lines) if x["ms"] > ms), len(lines))
        lines.insert(at, {"seq": 0, "ms": int(ms), "kind": "note", "text": text})
    return [{**x, "seq": i} for i, x in enumerate(lines)]


def write(path: Path, lines: list[dict], tail: str = "") -> Path:
    data = ("".join(json.dumps(x, separators=(",", ":")) + "\n" for x in lines) + tail).encode()
    path.write_bytes(gzip.compress(data) if path.name.endswith(".gz") else data)
    return path


def head(page: str) -> dict[str, str]:
    """A points page's fields, read as the plugin reads them."""
    fields = {}
    while (semi := page.find(";")) >= 0 and 0 <= (eq := page.find("=")) < semi:
        fields[page[:eq]] = page[eq + 1:semi]
        page = page[semi + 1:]
    return fields | {"lines": page}


def check_game(path: Path, tmp: Path) -> list[str]:
    """Marks at known moments come back from the server, the catalog and an imported copy as they were written."""
    problems = []

    def expect(what: str, got, want):
        if got != want:
            problems.append(f"{what}: {got}, not {want}")

    lines = [x for x in lines_of(path) if "highlight" not in str(x.get("text"))]  # without any of its own
    path = write(tmp / "20990101_000000_game0.jsonl.gz", lines)
    plain = ReplayData(recording.load(path))
    before = head(plain.points_page(0))
    expect("highlights in a game without any", before.get("highlights"), None)
    t0 = next(p.ms for p in plain.rec.packets if p.dir == "C2S" and p.type == HANDSHAKE)
    # The middle of each fight as the player saw it: there the server's packets are already on the next turn.
    fights = [((s + r.point) / 2, plain.turn_at(s)) for (s, _), r in zip(plain.combats, plain.combat_resume)]
    tavern = [(plain.combats[k][1] + 2000, plain.turn_at(plain.combats[k][1] + 2000)) for k in plain.timewarp_close]
    shop = [(p.vt, p.turn) for p in plain.points if p.kind == "action"]
    (fight, fight_turn), (first, first_turn), (last, last_turn) = fights[len(fights) // 2], shop[0], shop[-1]
    want = {turn: ms for ms, turn in tavern} | {fight_turn: fight, first_turn: first, last_turn: last}
    gone_turn = next(turn for _, turn in shop if turn not in want)
    gone = next(ms for ms, turn in shop if turn == gone_turn)
    marks = [(t0 + ms, f"highlight {turn}") for turn, ms in want.items()]
    marks += [(t0 + gone, f"highlight {gone_turn}"), (t0 + gone + 900, f"unhighlight {gone_turn}")]
    marks += [(t0 + last - 2, f"highlight {last_turn}"), (t0 + last - 1, f"unhighlight {last_turn}")]  # marked again at last
    marks += [(t0 + last, "highlight 98"), (t0 + last, "unhighlight 97")]  # turns the game never had
    copy = write(tmp / "20990101_000000_game1.jsonl.gz", marked(lines, marks))

    after = head(ReplayData(recording.load(copy)).points_page(0))
    expect("the points page", after.pop("highlights", None), ",".join(f"{t}:{int(t0 + ms) - t0}" for t, ms in sorted(want.items())))
    expect("the rest of the page", after, before)
    count = len(want) + 1
    game, was = catalog.read_game(copy), catalog.read_game(path)
    expect("the row's count", (game.highlights, was.highlights), (count, 0))
    expect("the row read back", catalog.parse_row(catalog.row(game)), game)
    expect("a row without the field", catalog.parse_row(catalog.row(game).rpartition("|")[0]).highlights, 0)

    sent, into = tmp / "sent.jsonl.gz", tmp / "Imported"
    into.mkdir(exist_ok=True)
    share(copy, sent)
    result = import_file(sent, into, [])[0]
    expect("the import", result["result"], "imported")
    got = recording.highlights(recording.load(into / f"{result['id']}.jsonl.gz"))
    expect("the imported copy", got, recording.highlights(recording.load(copy)))

    # A crash in the middle of a mark, then a reconnect: the whole marks before it and the ones after it count.
    connect = {**lines[0], "kind": "reconnect", "ms": lines[-1]["ms"] + 1}
    notes = [{"seq": 0, "ms": connect["ms"] + n, "kind": "note", "text": t} for n, t in enumerate(("highlight 5", "unhighlight 3"))]
    torn = write(tmp / "20990101_000000_game2.jsonl", [*lines[:-9], {**notes[0], "text": "highlight 3"}, {**notes[0], "text": "highlight 4"}],
                 '{"seq":9,"ms":9,"kind":"note","text":"highlight 7')
    with torn.open("a", encoding="utf-8", newline="") as fh:
        fh.write("\n" + "".join(json.dumps(x) + "\n" for x in [connect, *notes]))
    expect("a crash and a reconnect", list(recording.highlights(recording.load(torn))), [4, 5])
    return problems


def check_notes(sample: Path, tmp: Path) -> list[str]:
    """The importer takes exactly the two notes."""
    problems = []
    for text in ("highlight 1", "highlight 45", "unhighlight 9", "unhighlight 99"):
        if not PATTERNS["text"].fullmatch(text):
            problems.append(f"{text!r} is refused")
    lines = lines_of(sample)[:3]
    for text in ("highlight", "highlight ", "highlight 0", "highlight 05", "highlight 100", "highlight -1", "highlight 1 ", " highlight 1",
                 "highlight 1\n", "highlight  1", "highlight 1 2", "highlight \u0663", "highlight 1;x=2", "Highlight 1", "unhighlight",
                 "un highlight 1", "rehighlight 1", "highlight 1|2", "highlight 1e1", 5, None, ["highlight 1"]):
        path = write(tmp / "20990101_000000_game3.jsonl.gz", [*lines, {"seq": 9, "ms": 9, "kind": "note", "text": text}])
        try:
            problems.append(f"{text!r} is taken: {import_file(path, tmp, [])}")
        except Refused as e:
            if e.code not in ("fieldForm", "fieldType"):
                problems.append(f"{text!r} is refused for another reason: {e}")
    return problems


def check_keep(sample: Path, tmp: Path) -> list[str]:
    """--keep deletes a highlighted game only once it is saved, or was: then as any other."""
    problems = []
    lines = lines_of(sample)
    ids = [f"2026120{day}_120000_game{day}" for day in range(1, 7)]
    listed = tmp / "saved.txt"
    for what, saved, starred, want in (
            ("nothing saved", [], None, ids[:2] + ids[4:]), ("no folder, an empty list", None, "", ids[:2] + ids[4:]),
            ("the first in Saved", ids[:1], None, ids[1:2] + ids[4:]), ("the first unstarred since", [], ids[0] + "\n", ids[1:2] + ids[4:]),
            ("both unstarred since", None, f"{ids[1]}\r\n{ids[0]}\r\n", ids[4:]), ("the list damaged", None, b"\xff\xfe\x00\xd8", ids[:2] + ids[4:]),
            ("the list missing", None, tmp / "none.txt", ids[:2] + ids[4:])):
        root = tmp / what
        recent, folder = root / "Recent", root / "Saved"
        recent.mkdir(parents=True)
        for i, gid in enumerate(ids):  # the two oldest and the newest have a highlight
            write(recent / f"{gid}.jsonl", marked(lines, [(lines[-1]["ms"], "highlight 2")] if i in (0, 1, 5) else []))
        argv = ["catalog", str(recent), "--keep", "2"]
        if saved is not None:
            folder.mkdir()
            for gid in saved:
                shutil.copy2(recent / f"{gid}.jsonl", folder)
            argv += ["--saved", str(folder)]
        if isinstance(starred, Path):
            argv += ["--starred", str(starred)]
        elif starred is not None:
            listed.write_bytes(starred if isinstance(starred, bytes) else starred.encode())
            argv += ["--starred", str(listed)]
        # Last written a week apart, so that both of a game's dates say the same.
        for i, gid in enumerate(ids):
            for path in (recent / f"{gid}.jsonl", folder / f"{gid}.jsonl"):
                if path.exists():
                    when = catalog._played(gid)
                    catalog.os.utime(path, (when, when))
        was, sys.argv = sys.argv, argv
        try:
            code = catalog.main()
        finally:
            sys.argv = was
        left = [recording.game_id(p) for p in recording.recordings(recent)]
        rows = sorted(line.split("|")[0] for line in (recent / catalog.ROWS_NAME).read_text(encoding="utf-8").splitlines())
        if code or left != sorted(want) or rows != left:
            problems.append(f"{what}: exit code {code}, left {left}, listed {rows}, not {sorted(want)}")
    return problems


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("recordings", nargs="+", type=Path)
    args = ap.parse_args()
    logging.disable(logging.ERROR)
    failed = 0
    sys.stdout.reconfigure(errors="backslashreplace")
    checks = [(f"marks in {p.name}", check_game, p) for p in args.recordings]
    checks += [("notes the importer takes", check_notes, args.recordings[0]), ("--keep", check_keep, args.recordings[0])]
    for name, check, path in checks:
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            problems = check(path, Path(tmp))
        print(f"{'FAIL' if problems else 'ok  '} {name}" + "".join(f"\n     {p}" for p in problems))
        failed += bool(problems)
    print("all as expected" if not failed else f"{failed} wrong")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
