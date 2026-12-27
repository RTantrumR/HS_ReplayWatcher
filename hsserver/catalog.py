"""Catalog of the replayable games in a recordings folder, for the in-game Replays page.

One entry per real Battlegrounds game: who was watched (hero), how it went (placement, rating change), when
and how long. Recordings of local replay sessions (the client watching this server) are skipped, as are
reconnect stubs and files without a game. Reading a game means decoding its PowerHistory (~2 s for a 35-min
match), so results are cached in ``<folder>/.catalog.json`` by file name, size and mtime. Rows in
``<folder>/.catalog.seed.txt`` (made-up games from tools/seed_catalog.py, for testing the page) are listed too.

    python -m hsserver.catalog [recordings/] [--keep N] [--starred <file>] [--fallback <folder>] [--saved <folder>] [--logs <folder>]
"""
from __future__ import annotations

import gzip
import json
import logging
import os
import sys
import time
import zlib
from collections import Counter
from dataclasses import asdict, dataclass, field, fields
from datetime import datetime
from functools import lru_cache
from pathlib import Path

from .gamestate import GameState
from .proto import decode
from .recording import Recording, compress, game_id, highlights, load, recordings

log = logging.getLogger("catalog")

CACHE_NAME = ".catalog.json"
ROWS_NAME = ".catalog.txt"  # the same games as rows (see row()), read by the plugin's Replays page
SEED_NAME = ".catalog.seed.txt"  # made-up rows (tools/seed_catalog.py), listed with the real games
CACHE_VERSION = 12  # 4: spectated games left out of recordings (recording.watching_another); 5: place only when over;
# 6: the 2x2 grid of hero powers and trinkets (see icon_grid); 7: the final board's keywords; 8: the final hand;
# 9: a hero power traded away by a quest (traded_hero_power); 10: its quest's goal; 11: the icons' text tags;
# 12: the highlighted turns
HANDSHAKE, POWER_HISTORY, ENTITY_CHOICES, BG_RATING_CHANGE = 168, 19, 17, 34
TAG_TURN, TAG_HERO_ENTITY, TAG_PLAYER_LEADERBOARD_PLACE = 20, 27, 1373
TAG_PREMIUM, TAG_HEALTH, TAG_ATK, TAG_DAMAGE, TAG_ZONE, TAG_CONTROLLER, TAG_PLAYER_ID = 12, 45, 47, 44, 49, 50, 30
TAG_CARDTYPE, TAG_ZONE_POSITION, ZONE_PLAY, ZONE_HAND, CARDTYPE_MINION = 202, 263, 1, 3, 4
CARDTYPE_HERO_POWER, CARDTYPE_BATTLEGROUND_TRINKET = 10, 44
# A quest that trades a hero power away (see traded_hero_power); 1396 has no name in the client: a reward's quest.
TAG_LAST_AFFECTED_BY, TAG_QUEST, TAG_REWARD_QUEST, TAG_BACON_IS_HEROPOWER_QUESTREWARD = 18, 462, 1396, 2706
TAG_QUEST_PROGRESS_TOTAL = 535  # the {0} in a quest's text
# The tags a card's text is built from (the client's CardTextBuilders read them off its EntityDef) that mean something
# without the game around them, kept for the row's icons: TAG_SCRIPT_DATA_NUM_1..6, USE_ALTERNATE_CARD_TEXT,
# CARD_NAME_DATA_1, SCORE_VALUE_1/2, QUEST_PROGRESS(_TOTAL), COST, TAVERN_SPELL_ATTACK/HEALTH_INCREASE,
# DYNAMIC_KEYWORD1/2, ENTITY_ and PLAYER_TAG_THRESHOLD_TAG_ID/VALUE, POWERED_UP, BACON_EVOLUTION_CARD_TEXT_ADDITIONAL_
# ATK/HEALTH. (CARDTEXT_ENTITY_* name other entities: no use in a row.)
TEXT_TAGS = (2, 3, 2889, 2919, 2920, 2921, 955, 2890, 451, 453, 534, 535, 48, 3989, 3990, 4161, 4162,
             2459, 2460, 1115, 1116, 386, 4711, 4712)
# A minion's keywords as the stock Full Stats page shows them (BaconDisplay: taunt, divine shield, windfury, reborn,
# stealth, poisonous, or else venomous), one letter each in the row.
KEYWORDS = (("T", 190), ("D", 194), ("W", 189), ("R", 1085), ("S", 191), ("P", 363), ("V", 2853))
# The player's PLAYSTATE once their game is over (TAG_PLAYSTATE in the 36.6 client): WON, LOST, TIED, CONCEDED.
# PLAYER_LEADERBOARD_PLACE is the live leaderboard place from the first turn on, so it is final only then.
TAG_PLAYSTATE, PLAYSTATES_OVER = 17, {4, 5, 6, 8}
LOCAL_AURORA_PASSWORD = "local"  # what the plugin's local join sends (LocalServer.cs)
HEARTHSTONE_CAME_OUT = 1394496000  # 2014-03-11
RECORDER_CAME_OUT = 1790812800  # 2026-10-01: nothing was recorded before
SETTLED_AFTER_S = 2 * 3600  # a recording untouched this long won't be reconnected to (PacketRecorder.ResumeWithinHours)


class NotListed(Exception):
    """A recording that reads well but has no game for the page; says why."""


@dataclass
class Game:
    id: str  # the recording's file stem
    start: str  # "YYYY-MM-DD HH:MM" local time, from the file name
    hero: str  # card id of the watched player's hero
    place: int  # final placement (0 = unknown, e.g. the game was left before the end)
    turns: int  # shop turns played
    minutes: int
    rating: int | None  # rating after the game (BattlegroundsRatingChange), if it was sent
    change: int | None
    # final board: [card id, attack, health, golden 0/1, keyword letters (see KEYWORDS)] by position
    board: list[list] = field(default_factory=list)
    # The row's 2x2 grid of icons (see icon_grid): the top cells (hero powers, or trinkets standing in for one)
    # and the bottom cells (the first two trinkets picked).
    hero_powers: list[str] = field(default_factory=list)
    trinkets: list[str] = field(default_factory=list)
    hand: list[list] = field(default_factory=list)  # the hand the game ended with, as the board (spells: 0 attack/health)
    # The quest that traded the hero power away, its reward and the quest's goal (see traded_hero_power).
    hp_quest: list[str] = field(default_factory=list)
    # The icons' TEXT_TAGS at the end, by slot (h0, h1, t0, t1, q, r; see row): [tag, value] pairs, so their hover
    # cards show the game's end (counters, alternate texts, costs).
    icon_tags: dict[str, list[list[int]]] = field(default_factory=dict)
    highlights: int = 0  # how many turns the player highlighted


def is_local_session(rec: Recording) -> bool:
    c = rec.connect or {}
    return c.get("auroraPassword") == LOCAL_AURORA_PASSWORD or c.get("address") == "127.0.0.1"


def is_battlegrounds(rec: Recording) -> bool:
    return str((rec.connect or {}).get("nextGameType", "")).startswith("GT_BATTLEGROUNDS")


def _start_time(path: Path) -> str:
    try:
        return datetime.strptime(path.stem[:15], "%Y%m%d_%H%M%S").strftime("%Y-%m-%d %H:%M")
    except ValueError:
        return datetime.fromtimestamp(path.stat().st_mtime).strftime("%Y-%m-%d %H:%M")


def _played(gid: str, path: Path | None = None) -> float:
    """When game gid was played (seconds since 1970), to put the games in order: its name's time, unless that can't be
    right (before the game came out, or still to come), which its file's write time then stands in for. Windows set to a
    Buddhist or an Islamic calendar names the files by it (the years 2569 and 1448), as a PC with a wrong clock does by
    that. The write time alone says little: a restored backup can carry 1980 or today."""
    try:
        named = datetime.strptime(gid[:15], "%Y%m%d_%H%M%S").timestamp()
    except (ValueError, OSError, OverflowError):
        named = 0.0
    if HEARTHSTONE_CAME_OUT <= named <= time.time() + 86400 or not path:
        return named
    try:
        return path.stat().st_mtime
    except OSError:
        return named


def _beyond(paths: dict[str, Path], keep: int) -> list[str]:
    """The games (id -> file) to delete so that the newest keep stay. Deleting can't be undone, and either of a game's
    dates can be wrong (see _played): a game goes only if its name and its file's write time both put it behind keep
    others. One date that can't be right leaves it to the other. A game with none that can be is neither deleted nor
    counted: a PC whose clock was ahead would otherwise lose every game played after it was set right."""
    dates = {}
    for gid, path in paths.items():
        try:
            named, written = _played(gid, path), path.stat().st_mtime
        except OSError:  # gone meanwhile
            continue
        real = [t for t in (named, written) if RECORDER_CAME_OUT <= t <= time.time() + 86400]
        if real:
            dates[gid] = real[0], real[-1]
    stay = {gid for i in (0, 1) for gid in sorted(dates, key=lambda gid: (dates[gid][i], gid), reverse=True)[:keep]}
    return [gid for gid in dates if gid not in stay]


def read_game(path: Path) -> Game | None:
    """The catalog entry for one recording, or None if it isn't a real BG game with a watched player."""
    try:
        return _read_game(path)
    except NotListed:
        return None


def _read_game(path: Path) -> Game:
    rec = load(path)
    if rec.connect is None:
        raise NotListed("no connection recorded")
    if is_local_session(rec):
        raise NotListed("a local game")
    if not is_battlegrounds(rec):
        raise NotListed(f"not Battlegrounds ({rec.connect.get('nextGameType')})")
    s2c = [p for p in rec.packets if p.dir == "S2C"]
    if not any(p.type == POWER_HISTORY for p in s2c):
        raise NotListed("left before the game began")
    gs = GameState()
    player_entities: dict[int, int] = {}
    friendly_id = None
    turn = 0
    rating = change = None
    was_hero_power: set[int] = set()  # entities created or changed as a hero power (a trinket may replace one)
    for p in s2c:
        if p.type == POWER_HISTORY:
            ph = decode("PegasusGame.PowerHistory", p.body)
            for e in ph.get("List", []):
                if "CreateGame" in e:
                    player_entities = {pl.get("Id", 0): pl.get("Entity", {}).get("Id", 0)
                                       for pl in e["CreateGame"].get("Players", [])}
                for kind in ("FullEntity", "ShowEntity", "ChangeEntity"):
                    ent = e.get(kind)
                    if ent and any(t.get("Name") == TAG_CARDTYPE and t.get("Value") == CARDTYPE_HERO_POWER
                                   for t in ent.get("Tags", [])):
                        was_hero_power.add(ent.get("Entity", 0))
                tc = e.get("TagChange")
                if tc and tc.get("Entity") == gs.game_entity_id and tc.get("Tag") == TAG_TURN:
                    turn = tc.get("Value", 0)
            gs.apply_power_history(ph)
        elif p.type == ENTITY_CHOICES and friendly_id is None:
            # Choices go only to the player who chooses; the first one is the watched player's hero pick.
            friendly_id = decode("PegasusGame.EntityChoices", p.body).get("PlayerId")
        elif p.type == BG_RATING_CHANGE:
            rc = decode("PegasusGame.BattlegroundsRatingChange", p.body)
            rating, change = rc.get("NewRating"), rc.get("RatingChange")
    player = gs.entities.get(player_entities.get(friendly_id, -1))
    if player is None:
        raise NotListed("no choice of the player's recorded")
    hero = gs.entities.get(player.tags.get(TAG_HERO_ENTITY, -1))
    # The board the game ended with, as the client's own Full Stats shows it (verified on the real recording).
    pid = player.tags.get(TAG_PLAYER_ID)
    minions = [e for e in gs.entities.values()
               if e.tags.get(TAG_CARDTYPE) == CARDTYPE_MINION and e.tags.get(TAG_CONTROLLER) == pid
               and e.tags.get(TAG_ZONE) == ZONE_PLAY]
    minions.sort(key=lambda e: e.tags.get(TAG_ZONE_POSITION, 0))
    board = [card_entry(e) for e in minions[:7]]
    hand = sorted((e for e in gs.entities.values()
                   if e.tags.get(TAG_CONTROLLER) == pid and e.tags.get(TAG_ZONE) == ZONE_HAND and e.card_id),
                  key=lambda e: e.tags.get(TAG_ZONE_POSITION, 0))
    # Hero powers and trinkets in play at the end; entity ids follow creation order (the hero's own power first).
    in_play = sorted((e for e in gs.entities.values()
                      if e.tags.get(TAG_CONTROLLER) == pid and e.tags.get(TAG_ZONE) == ZONE_PLAY),
                     key=lambda e: e.id)
    top, bottom = icon_grid(
        [e for e in in_play if e.tags.get(TAG_CARDTYPE) == CARDTYPE_HERO_POWER],
        [e for e in in_play if e.tags.get(TAG_CARDTYPE) == CARDTYPE_BATTLEGROUND_TRINKET], was_hero_power, path.name)
    hp_quest: list[str] = []
    slots = {f"h{i}": e for i, e in enumerate(top)} | {f"t{i}": e for i, e in enumerate(bottom)}
    if not top:
        hp, quest, reward = traded_hero_power(gs, pid, was_hero_power)
        if hp:
            top, slots["h0"] = [hp], hp
        if quest:
            total = quest.tags.get(TAG_QUEST_PROGRESS_TOTAL)
            hp_quest = [quest.card_id] + ([reward.card_id] + ([str(total)] if total else []) if reward else [])
            slots["q"] = quest
        if reward:
            slots["r"] = reward
    icon_tags = {slot: tags for slot, e in slots.items() if (tags := text_tags(e))}
    start_ms = next((p.ms for p in rec.packets if p.dir == "C2S" and p.type == HANDSHAKE), rec.packets[0].ms)
    return Game(
        id=game_id(path),
        start=_start_time(path),
        hero=hero.card_id if hero else "",
        place=(hero.tags.get(TAG_PLAYER_LEADERBOARD_PLACE, 0)
               if hero and player.tags.get(TAG_PLAYSTATE) in PLAYSTATES_OVER else 0),
        turns=(turn + 1) // 2,
        minutes=round((rec.packets[-1].ms - start_ms) / 60000),
        rating=rating,
        change=change,
        board=board,
        hero_powers=[e.card_id for e in top],
        trinkets=[e.card_id for e in bottom],
        hand=[card_entry(e) for e in hand[:10]],
        hp_quest=hp_quest,
        icon_tags=icon_tags,
        highlights=len(highlights(rec)),
    )


def text_tags(e) -> list[list[int]]:
    """The entity's TEXT_TAGS as [tag, value] pairs, in TEXT_TAGS' order."""
    return [[t, e.tags[t]] for t in TEXT_TAGS if t in e.tags]


def traded_hero_power(gs: GameState, pid, was_hero_power: set[int]):
    """A game that ends with no hero power in play: (the player's last one, and if a quest traded it away, that quest
    and its reward), entities or None. Sire Denathrius's "Whodunit?" (2026-10-27): it offers two quests,
    each with a reward pointing back at it (tag 1396, unnamed in the client) and marked as the hero power's
    (BACON_IS_HEROPOWER_QUESTREWARD); completing the chosen one (the hero power's LAST_AFFECTED_BY) removes the hero
    power, and its reward takes the slot."""
    gone = [gs.entities[i] for i in sorted(was_hero_power) if i in gs.entities
            and gs.entities[i].tags.get(TAG_CONTROLLER) == pid and gs.entities[i].card_id
            and gs.entities[i].tags.get(TAG_CARDTYPE) == CARDTYPE_HERO_POWER]
    if not gone:
        return None, None, None
    hp = gone[-1]
    quest = gs.entities.get(hp.tags.get(TAG_LAST_AFFECTED_BY, -1))
    if quest is None or not quest.tags.get(TAG_QUEST) or not quest.card_id:
        return hp, None, None
    reward = next((e for e in gs.entities.values() if e.tags.get(TAG_REWARD_QUEST) == quest.id
                   and e.tags.get(TAG_BACON_IS_HEROPOWER_QUESTREWARD) and e.card_id), None)
    return hp, quest, reward


def card_entry(e) -> list:
    """A board or hand card as the row keeps it: [card id, attack, health, golden 0/1, keyword letters]."""
    return [e.card_id, e.tags.get(TAG_ATK, 0), e.tags.get(TAG_HEALTH, 0) - e.tags.get(TAG_DAMAGE, 0),
            int(bool(e.tags.get(TAG_PREMIUM))), keywords(e.tags)]


def keywords(tags: dict) -> str:
    """The letters of a minion's keywords (KEYWORDS); venomous only without poisonous, as the stock page."""
    letters = "".join(k for k, tag in KEYWORDS if tags.get(tag))
    return letters.replace("V", "") if "P" in letters else letters


def icon_grid(hero_powers: list, trinkets: list, was_hero_power: set[int], name: str = "") -> tuple[list, list]:
    """The row's 2x2 icon grid as (top cells, bottom cells) of entities, from the hero powers and trinkets in play
    at the end (entities, in creation order). The top cells are the hero power ones: a trinket that replaced a hero
    power (Marin the Manager's, 2026-10-15: entity 121 changed from BG30_HERO_304p to a trinket) stays in its hero
    power's place, as the stock stats page shows its BACON_PAST_GAME_TRINKET_HEROPOWER in the hero power slot.
    The bottom cells are the first two trinkets picked; any later one (an anomaly's) takes a free top cell, where
    a second hero power would be. More than four icons can't all show: the last ones are left out."""
    standing_in = [t for t in trinkets if t.id in was_hero_power]
    picked = [t for t in trinkets if t.id not in was_hero_power]
    top = sorted(hero_powers + standing_in, key=lambda e: e.id) + picked[2:]
    if len(top) > 2:
        log.info("%s: %d icons, the grid shows 4; left out: %s", name, len(top) + len(picked[:2]),
                 ", ".join(e.card_id for e in top[2:]))
    return top[:2], picked[:2]


def row(g: Game) -> str:
    """id|start|hero|place|turns|minutes|rating|change|board|hero powers|trinkets|hand|hero power quest|icon tags|highlights:
    rating/change empty when unknown; board and hand comma-separated card:attack:health:golden[:keywords]; hero
    powers and trinkets comma-separated: the icon grid's top and bottom cells (see icon_grid; a top cell may hold a
    trinket); then the quest and reward that traded the hero power away and the quest's goal (see
    traded_hero_power), comma-separated, or empty; then the icons' text tags as slot:tag=value;tag=value, comma-
    separated (slots h0, h1 the top cells, t0, t1 the bottom ones, q and r that quest and reward); then how many turns
    the player highlighted."""
    tags = ",".join(f"{slot}:" + ";".join(f"{t}={v}" for t, v in pairs) for slot, pairs in g.icon_tags.items())
    return (f"{g.id}|{g.start}|{g.hero}|{g.place}|{g.turns}|{g.minutes}|"
            f"{'' if g.rating is None else g.rating}|{'' if g.change is None else g.change}|"
            + _cards(g.board) + f"|{','.join(g.hero_powers)}|{','.join(g.trinkets)}|" + _cards(g.hand)
            + f"|{','.join(g.hp_quest)}|{tags}|{g.highlights}")


def _parse_tags(field: str) -> dict[str, list[list[int]]]:
    out = {}
    for item in field.split(","):
        slot, _, pairs = item.partition(":")
        if slot and pairs:
            out[slot] = [[int(t), int(v)] for t, _, v in (p.partition("=") for p in pairs.split(";") if p)]
    return out


def _cards(cards: list[list]) -> str:
    return ",".join(":".join(map(str, m[:4])) + (f":{m[4]}" if len(m) > 4 and m[4] else "") for m in cards)


def _parse_cards(field: str) -> list[list]:
    return [[p[0], int(p[1]), int(p[2]), int(p[3]), p[4] if len(p) > 4 else ""]
            for p in (m.split(":") for m in field.split(",") if m)]


def parse_row(line: str) -> Game | None:
    """The Game of a row() line, or None if it isn't one."""
    f = line.rstrip("\r\n").split("|")
    if len(f) < 11:
        return None
    try:
        return Game(id=f[0], start=f[1], hero=f[2], place=int(f[3]), turns=int(f[4]), minutes=int(f[5]),
                    rating=int(f[6]) if f[6] else None, change=int(f[7]) if f[7] else None, board=_parse_cards(f[8]),
                    hero_powers=[x for x in f[9].split(",") if x], trinkets=[x for x in f[10].split(",") if x],
                    hand=_parse_cards(f[11]) if len(f) > 11 else [],
                    hp_quest=[x for x in f[12].split(",") if x] if len(f) > 12 else [],
                    icon_tags=_parse_tags(f[13]) if len(f) > 13 else {},
                    highlights=int(f[14]) if len(f) > 14 else 0)
    except ValueError:
        return None


def _read_rows(path: Path) -> dict[str, Game]:
    """The games of a rows file by id (none when it is missing or damaged)."""
    try:
        text = path.read_text(encoding="utf-8")
    except (OSError, ValueError):
        return {}
    return {g.id: g for g in map(parse_row, text.splitlines()) if g}


def _seeds(folder: Path) -> list[Game]:
    return list(_read_rows(folder / SEED_NAME).values())


def _starred(listed: str | None, saved: str | None) -> set[str]:
    """The games (ids) whose highlights are taken care of: those on the plugin's list of the ones it has saved, whatever
    became of them since, and those in the saved folder. What can't be read counts as not saved."""
    ids: set[str] = set()
    try:
        if saved:
            ids.update(map(game_id, recordings(saved)))
        if listed:
            ids.update(Path(listed).read_text(encoding="utf-8").split())
    except (OSError, ValueError):
        pass
    return ids


def _read_cache(folder: Path) -> dict[str, dict]:
    """The folder's cache: file name -> {size, mtime, game, why, reader}, empty when missing or of another version.
    Without a game, why says the reason, and reader (after a failed read) which code failed (see _catalogue)."""
    try:
        cache = json.loads((folder / CACHE_NAME).read_text(encoding="utf-8"))
    except (OSError, ValueError, RecursionError):
        return {}
    files = cache.get("files") if isinstance(cache, dict) and cache.get("version") == CACHE_VERSION else None
    return {name: entry for name, entry in files.items() if isinstance(entry, dict)} if isinstance(files, dict) else {}


def _is_game(entry: object, gid: str) -> bool:
    """Whether a cached entry is game gid as asdict wrote it: anything else is read from the recording again."""
    def all_of(values: object, *types: type) -> bool:
        return isinstance(values, list) and len(values) == len(types) and all(map(isinstance, values, types))

    def cards(values: object) -> bool:
        return isinstance(values, list) and all(all_of(card, str, int, int, int, str) for card in values)

    def texts(values: object) -> bool:
        return isinstance(values, list) and all(isinstance(text, str) for text in values)

    if not isinstance(entry, dict) or entry.keys() != {f.name for f in fields(Game)} or entry["id"] != gid:
        return False
    g = Game(**entry)
    return (texts([g.start, g.hero]) and all_of([g.place, g.turns, g.minutes, g.highlights], int, int, int, int)
            and all(isinstance(rating, (int, type(None))) for rating in (g.rating, g.change))
            and cards(g.board) and cards(g.hand) and texts(g.hero_powers) and texts(g.trinkets) and texts(g.hp_quest)
            and isinstance(g.icon_tags, dict) and all(isinstance(tags, list) and all(all_of(pair, int, int) for pair in tags)
                                                      for tags in g.icon_tags.values()))


@lru_cache(maxsize=1)
def _reader() -> int:
    """A checksum of the code that reads recordings: a file it failed on is worth another try once it changes."""
    crc = 0
    for path in sorted(Path(__file__).parent.iterdir()):
        if path.suffix in (".py", ".json"):
            crc = zlib.crc32(path.read_bytes(), crc)
    return crc


def _catalogue(path: Path, known: dict | None) -> tuple[Path, dict]:
    """One recording's cache entry (see _read_cache): the known one while the file is as it was, else read from it; and
    its path, which changes when the recording is compressed here. A failed read is known too while the file and the
    code are the same; a file that couldn't be opened (in use, no access) raises and is tried again at the next scan."""
    st = path.stat()
    why = reader = None
    if (known and known.get("size") == st.st_size and known.get("mtime") == st.st_mtime
            and (_is_game(known.get("game"), game_id(path)) if known.get("game") is not None else isinstance(known.get("why"), str))
            and known.get("reader") in (None, _reader())):
        entry, why, reader = known.get("game"), known.get("why"), known.get("reader")
    else:
        t = time.perf_counter()
        entry = None
        try:
            entry = asdict(_read_game(path))
            log.info("catalogued %s in %.1f s", path.name, time.perf_counter() - t)
        except NotListed as e:
            why = str(e)
        except Exception as e:
            if isinstance(e, (OSError, MemoryError)) and not isinstance(e, gzip.BadGzipFile):
                raise
            why, reader = f"{type(e).__name__}: {e}", _reader()
    if reader is not None:
        log.warning("skipping %s: %s", path.name, why)
    if entry and path.suffix == ".jsonl" and (entry["place"] > 0 or time.time() - st.st_mtime > SETTLED_AFTER_S):
        try:
            path = compress(path)
            st = path.stat()
            log.info("compressed %s (%d KB)", path.name, st.st_size // 1024)
        except Exception as e:  # listed all the same
            log.warning("could not compress %s: %s: %s", path.name, type(e).__name__, e)
    return path, {"size": st.st_size, "mtime": st.st_mtime, "game": entry, **({"why": why} if why else {}),
                  **({"reader": reader} if reader is not None else {})}


def scan(folder: str | Path, keep: int | None = None, seed: dict[str, dict] | None = None,
         also: list[Game] | None = None, starred: set[str] | None = None) -> list[Game]:
    """Every replayable game in folder, newest first; reads only files the cache doesn't know as they are.
    A game's recording is compressed once the game is over for the player (a placement) or its file has been
    left alone long enough that no reconnect will carry it on. With keep, the recordings of all but the newest
    keep games are deleted (see _beyond; made-up seed rows aren't files and don't count), but none with a highlight
    that isn't among starred (ids; see _starred). seed is another folder's cache
    (the recordings' one, for the saved folder): a file copied from there, same name, size and write time, is
    known without decoding. also is games of another folder to list with these (one that takes no rows file).
    The newest are read first, and every game read is written down at once, beside what was
    listed before: a scan that is cut off (the PC turned off) keeps its work, and the games just played come first."""
    folder = Path(folder)
    files = _read_cache(folder)
    before = _read_rows(folder / ROWS_NAME)
    others = _seeds(folder) + (also or [])
    fresh: dict[str, dict] = {}
    games: list[Game] = []
    paths: dict[str, Path] = {}
    unlisted: Counter[str] = Counter()  # why -> how many
    waiting = recordings(folder)
    when = {game_id(p): _played(game_id(p), p) for p in waiting}

    def played(g: Game) -> tuple[float, str]:
        return when.get(g.id) or _played(g.id), g.id

    waiting.sort(key=lambda p: (when[game_id(p)], p.name))  # the newest last, read first
    while waiting:
        path = waiting.pop()
        was = files.get(path.name) or (seed or {}).get(path.name)
        try:
            path, known = _catalogue(path, was)
            game = Game(**known["game"]) if known["game"] else None
        except Exception as e:  # whatever is wrong with one recording, the others are listed
            log.warning("skipping %s: %s: %s", path.name, type(e).__name__, e)
            unlisted["unreadable"] += 1
            continue
        fresh[path.name] = known
        if game:
            games.append(game)
            paths[game.id] = path
        else:
            unlisted["unreadable" if "reader" in known else known["why"]] += 1
        if known != was:
            _write_cache(folder, fresh | {p.name: files[p.name] for p in waiting if p.name in files})
            unread = [before[i] for i in map(game_id, waiting) if i in before]
            _write_rows(folder, sorted(games + unread + others, key=played, reverse=True))
    if keep is not None and keep > 0:
        unsaved = {g.id for g in games if g.highlights} - (starred or set())
        for gid in _beyond(paths, keep):
            if gid in unsaved:
                log.info("keeping %s: it has highlights and isn't saved yet", paths[gid].name)
                continue
            try:
                paths[gid].unlink()
                fresh.pop(paths[gid].name, None)
                games = [g for g in games if g.id != gid]
                log.info("deleted %s (keeping the last %d games)", paths[gid].name, keep)
            except OSError as e:
                log.warning("could not delete %s: %s", paths[gid].name, e)
    _write_cache(folder, fresh)
    log.info("listed %d game(s) from %s%s", len(games), folder,
             "; not listed: " + ", ".join(f"{n} {why}" for why, n in unlisted.most_common()) if unlisted else "")
    games += others
    games.sort(key=played, reverse=True)
    _write_rows(folder, games)
    return games


def _write_cache(folder: Path, files: dict[str, dict]) -> None:
    _write(folder / CACHE_NAME, json.dumps({"version": CACHE_VERSION, "files": dict(sorted(files.items()))}, indent=1))


def _write_rows(folder: Path, games: list[Game]) -> None:
    _write(folder / ROWS_NAME, "\n".join(row(g) for g in games))


def _write(path: Path, text: str) -> None:
    """One of the folder's own files, replaced whole if it changed (the plugin reads the rows at any moment, and writes
    them itself when a game is saved)."""
    data = text.encode("utf-8")
    try:
        if not path.is_file() or path.read_bytes() != data:
            tmp = path.with_name(path.name + ".tmp")
            tmp.write_bytes(data)
            _replace(tmp, path)
    except OSError as e:
        log.warning("could not write %s: %s", path, e)


def _replace(tmp: Path, path: Path) -> None:
    """os.replace, tried for a second: Windows refuses it while another program (the plugin, an antivirus) has either
    file open."""
    for wait in (0.05, 0.1, 0.2, 0.3, 0.4):
        try:
            return os.replace(tmp, path)
        except PermissionError:
            time.sleep(wait)
    os.replace(tmp, path)


def main() -> int:
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(name)s %(message)s", datefmt="%H:%M:%S")
    import argparse
    ap = argparse.ArgumentParser(description="Catalog the replayable games of a recordings folder.")
    ap.add_argument("folder", nargs="?", default="recordings")
    ap.add_argument("--keep", type=int, help="delete the recordings of all but the newest KEEP games")
    ap.add_argument("--starred", help="the plugin's list of the highlighted games it has saved, one id a line: any other "
                                      "game with a highlight stays, unless --saved has it")
    ap.add_argument("--fallback", help="also catalog this folder, where games are recorded while the first one can't be "
                                       "written to (its own catalog files, nothing deleted)")
    ap.add_argument("--saved", help="also catalog this folder of saved games (its own catalog files; nothing deleted)")
    ap.add_argument("--logs", help="also catalog this folder of games converted from Power.log (python -m hsserver.powerlog; "
                                   "its own catalog files, nothing deleted)")
    args = ap.parse_args()
    failed = False
    starred = _starred(args.starred, args.saved)
    unwritten: list[Game] = []  # the games that a folder's rows file couldn't take: the first one's go with the fallback's
    seeds = {"": args.fallback, "saved: ": args.folder}  # where a folder's files come from: their games are known there
    for name, folder in (("", args.folder), ("fallback: ", args.fallback), ("saved: ", args.saved), ("logs: ", args.logs)):
        needed = name == "fallback: " and unwritten
        if name and not (folder and (needed or Path(folder).is_dir())):
            continue
        try:
            if needed:
                Path(folder).mkdir(parents=True, exist_ok=True)
            games = scan(folder, keep=None if name else args.keep, also=unwritten if name == "fallback: " else None,
                         seed=_read_cache(Path(seeds[name])) if seeds.get(name) else None, starred=starred)
            rows = _read_rows(Path(folder) / ROWS_NAME)
            unwritten = [g for g in games if g.id not in rows]
            if unwritten and (name or not args.fallback):
                log.error("%d game(s) can't be listed: could not write the rows in %s", len(unwritten), folder)
                failed = True
            for g in games:
                print(f"{name}{g!a}")
        except Exception:  # the other folders' games are listed all the same
            log.exception("Error: could not catalog %s", folder)
            failed = True
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
