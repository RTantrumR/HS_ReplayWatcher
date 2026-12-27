"""The replay server's games: the catalog of a recordings folder and the replays loaded from it.

The plugin's Replays page lists the catalog ("catalog <start>") and asks for one game ("load <id>"); building
its ReplayData takes a few seconds, so it runs in a worker thread while the server keeps answering, and the
plugin polls "library" until the game is ready, then joins. The last few loaded games stay in memory, so going
back to one is instant. A client that connects gets the current game; sessions keep the game they started with.
"""
from __future__ import annotations

import asyncio
import gzip
import logging
import time
import zlib
from collections import OrderedDict
from pathlib import Path

from .catalog import Game, row, scan
from .recording import SUFFIXES, find, game_id, load, note_highlight
from .replay import ReplayData

log = logging.getLogger("library")

CATALOG_PER_PAGE = 10  # keeps a "catalog" reply datagram small (a row is ~250 bytes with its board)  # keeps a "catalog" reply datagram small
KEEP_LOADED = 3
RESCAN_AFTER_S = 5.0
# The plugin repeats "load <id>" until the game is ready: a game that failed is tried again only when it is asked for
# after a pause this long (the player's next Watch), so that the repeats get the reason.
ASK_AGAIN_S = 1.0
# A file that can't be opened (in use by the scan, a copy, an antivirus) is tried again this long before it has failed.
LOCKED_FOR_S, LOCKED_RETRY_S = 3.0, 0.2
NOTE_FOR_S = 8.0  # the same for one that can't be replaced, for a highlight: nobody is kept waiting by it


class Library:
    def __init__(self, folder: Path, saved: Path | None = None, logs: Path | None = None, fallback: Path | None = None,
                 example: Path | None = None):
        self.folder = folder
        self.saved = saved  # the player's saved games (the Replays page's Saved list), also loadable by id
        self.logs = logs  # games converted from Power.log (the Replays page's Logs list), also loadable by id
        self.fallback = fallback  # where games are recorded while folder can't be written to, also loadable by id
        self.example = example  # the welcome guide's example game, also loadable by id
        self.games: list[Game] = []
        self.scanned_at = 0.0
        self.scanning = False
        self.current: ReplayData | None = None
        self.current_id: str | None = None
        self.state = "idle"  # idle | loading | ready | error
        self.error = ""  # the English reason; code + detail say the same for the plugin's catalogs (library.error.<code>)
        self.code = ""
        self.detail = ""
        self._requested: str | None = None
        self._asked_at = 0.0  # when request was last called
        self._loaded: OrderedDict[str, ReplayData] = OrderedDict()
        self._marking = asyncio.Lock()

    # ------------------------------------------------------------------ catalog

    async def rescan(self) -> None:
        if self.scanning:
            return
        self.scanning = True
        try:
            self.games = await asyncio.get_running_loop().run_in_executor(None, scan, self.folder)
            self.scanned_at = time.monotonic()
            log.info("catalog: %d game(s) in %s", len(self.games), self.folder)
        except Exception as e:  # a broken folder must not take the server down
            log.warning("catalog scan failed: %s", e)
        finally:
            self.scanning = False

    def catalog_page(self, start: int) -> str:
        """`catalog=<start>;total=<n>;scanning=<0|1>;` then one line per game:
        id|start|hero|place|turns|minutes|rating|change|board|hero powers|trinkets (rating/change empty when
        unknown; board is comma-separated card:attack:health:golden; hero powers and trinkets comma-separated)."""
        if start == 0 and not self.scanning and time.monotonic() - self.scanned_at > RESCAN_AFTER_S:
            asyncio.ensure_future(self.rescan())
        start = max(0, start)
        page = self.games[start:start + CATALOG_PER_PAGE]
        lines = [row(g) for g in page]
        head = f"catalog={start};total={len(self.games)};scanning={int(self.scanning)};"
        return head + "\n".join(lines)

    # ------------------------------------------------------------------ loading

    def status(self) -> str:
        """`library=<state>;id=<current or requested id>;` plus `error=<text>;code=<code>;detail=<text>;` on error."""
        gid = self._requested or self.current_id or ""
        reply = f"library={self.state};id={gid};"
        if self.state == "error":
            reply += f"error={self.error.replace(';', ',')};code={self.code};detail={self.detail.replace(';', ',')};"
        return reply

    def _fail(self, code: str, detail: str) -> None:
        self.state, self.code, self.detail = "error", code, detail
        self.error = {"noRecording": "no recording {0}", "loadFailed": "{0}"}[code].format(detail)

    @property
    def _folders(self) -> list[Path]:
        return [f for f in (self.folder, self.fallback, self.saved, self.logs, self.example) if f]

    def _find(self, game_id: str) -> Path | None:
        if Path(game_id).name == game_id:
            for folder in self._folders:
                path = find(folder, game_id)
                if path:
                    return path
        return None

    def request(self, game_id: str) -> str:
        """Start loading game_id (no-op if it's current, already loading, or has just failed: see ASK_AGAIN_S); returns
        the status."""
        repeated = time.monotonic() - self._asked_at < ASK_AGAIN_S
        self._asked_at = time.monotonic()
        if game_id == self.current_id and self.state == "ready":
            return self.status()
        if game_id == self._requested and self.state == "loading":
            return self.status()
        if game_id == self._requested and self.state == "error" and repeated:
            return self.status()
        path = self._find(game_id)
        if path is None:
            self._requested = game_id
            self._fail("noRecording", game_id)
            return self.status()
        cached = self._loaded.get(game_id)
        if cached is not None:
            self._loaded.move_to_end(game_id)
            self._set_current(game_id, cached)
            return self.status()
        self._requested, self.state = game_id, "loading"
        asyncio.ensure_future(self._load(game_id, path))
        return self.status()

    def preload(self, path: Path) -> None:
        """Build path's replay now (blocking): the single-file mode's game."""
        data = ReplayData(load(path))
        self._loaded[game_id(path)] = data
        self._set_current(game_id(path), data)

    async def _load(self, game_id: str, path: Path) -> None:
        t = time.perf_counter()
        while True:
            try:
                data = await asyncio.get_running_loop().run_in_executor(None, lambda: ReplayData(load(path)))
                break
            except Exception as e:
                if (isinstance(e, OSError) and not isinstance(e, gzip.BadGzipFile)
                        and time.perf_counter() - t < LOCKED_FOR_S and self._requested == game_id):
                    await asyncio.sleep(LOCKED_RETRY_S)
                    path = self._find(game_id) or path  # the scan may have compressed it meanwhile
                    continue
                log.warning("loading %s failed: %s: %s", game_id, type(e).__name__, e)
                if self._requested == game_id:
                    self._fail("loadFailed", str(e) or type(e).__name__)
                return
        log.info("loaded %s in %.1f s", game_id, time.perf_counter() - t)
        self._loaded[game_id] = data
        while len(self._loaded) > KEEP_LOADED:
            self._loaded.popitem(last=False)
        if self._requested == game_id:  # a later request wins
            self._set_current(game_id, data)

    # ------------------------------------------------------------------ highlights

    async def toggle_highlight(self, data: ReplayData, turn: int, ms: float) -> tuple[int, bool]:
        """The player highlights the turn they are watching, at ms of the replay, or takes that back: (the turn, whether it
        is highlighted now). A turn the timeline doesn't have counts as the one before it. The recording takes it before
        the replay does; raises if it can't (FileNotFoundError: there is none any more)."""
        async with self._marking:  # one after the other: the second press takes back what the first one set
            turn = max((t for t in data.turns if t <= turn), default=data.turns[0])
            on = turn not in data.highlights
            note = data.highlight_note(turn, on, ms)
            gid = game_id(data.rec.path)
            loop = asyncio.get_running_loop()
            await loop.run_in_executor(None, self._note_highlight, gid, turn, on, note["ms"], note["seq"])
            data.add_note(note)
            if self.example and find(self.example, gid):
                loop.run_in_executor(None, scan, self.example)  # its row's count: no scan of the page's reads that folder
            log.info("%s: turn %d %s", gid, turn, "highlighted" if on else "no longer highlighted")
            return turn, on

    def _note_highlight(self, gid: str, turn: int, on: bool, ms: int, seq: int) -> None:
        """Into every file of the game: a starred one is in two folders, and one being compressed there twice. In a
        worker thread."""
        end = time.monotonic() + NOTE_FOR_S
        while True:
            files = [p for f in self._folders for s in SUFFIXES if (p := f / f"{gid}{s}").is_file()]
            if not files:
                raise FileNotFoundError(f"no recording {gid}")
            noted = 0
            try:
                for path in files:
                    try:
                        note_highlight(path, turn, on, ms, seq)
                        noted += 1
                    except (gzip.BadGzipFile, EOFError, zlib.error) as e:  # a copy that can't be watched either
                        log.warning("no highlight in %s: %s", path, e)
                if not noted:
                    raise ValueError(f"every file of {gid} is damaged")
                return
            except OSError as e:  # in use, or compressed since it was looked for
                if time.monotonic() > end:
                    raise
                log.info("highlight in %s: %s, once more", gid, e)
            time.sleep(LOCKED_RETRY_S)

    def _set_current(self, game_id: str, data: ReplayData) -> None:
        self.current, self.current_id = data, game_id
        self._requested, self.state, self.error = None, "ready", ""
