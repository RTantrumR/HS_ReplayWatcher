"""Typed protobuf codec for the game's messages, driven by hsserver/schema.json (see tools/gen_schema.py).

decode(msg, data) -> dict keyed by the client's property names (repeated -> list, nested -> dict).
encode(msg, dict) -> bytes, fields in ascending field order, packed exactly where the client reads packed.
Fields the schema doesn't know are kept under "_unknown" as (field_no, wire, raw) and written back, so
decode/encode round-trips byte-exact (checked against real recordings by tools/check_proto_roundtrip.py).
"""
from __future__ import annotations

import json
import struct
from functools import lru_cache
from pathlib import Path

from .packets import encode_varint

SCHEMA_PATH = Path(__file__).with_name("schema.json")


@lru_cache(maxsize=1)
def schema() -> dict[str, dict[int, dict]]:
    raw = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
    return {msg: {int(no): f for no, f in fields.items()} for msg, fields in raw.items()}


# How a field's value is read (see _layout).
VARINT, BOOL, FIXED, STRING, BYTES, MESSAGE, PACKED = range(7)
_FIXED = {"float": struct.Struct("<f"), "fixed32": struct.Struct("<I"),
          "double": struct.Struct("<d"), "fixed64": struct.Struct("<Q")}
_KINDS = {"int64": VARINT, "uint64": VARINT, "bool": BOOL, "string": STRING, "bytes": BYTES,
          **dict.fromkeys(_FIXED, FIXED)}


@lru_cache(maxsize=None)
def _layout(msg: str) -> dict[int, tuple[int, str, bool, object]]:
    """The message's fields for decode: (kind, name, repeated, detail) by the key they arrive under (field number
    << 3 | wire type). detail: MESSAGE the message's name; FIXED the Struct; VARINT whether it is signed; PACKED
    its values' type. A length-delimited field is known only under wire type 2, a number under every other one."""
    out = {}
    for no, f in schema()[msg].items():
        typ = f["type"]
        if f["packed"]:
            kind, detail = PACKED, typ
        elif typ.startswith("msg:"):
            kind, detail = MESSAGE, typ[4:]
        else:
            kind = _KINDS[typ]
            detail = _FIXED[typ] if kind == FIXED else typ == "int64"
        wires = (2,) if kind in (PACKED, MESSAGE, STRING, BYTES) else (0, 1, 3, 4, 5, 6, 7)
        for wire in wires:
            out[no << 3 | wire] = (kind, f["name"], f["repeated"], detail)
    return out


def _read_varint(buf: bytes, pos: int) -> tuple[int, int]:
    result = shift = 0
    while True:
        b = buf[pos]
        pos += 1
        result |= (b & 0x7F) << shift
        if not b & 0x80:
            return result, pos
        shift += 7
        if shift == 70:  # 64 bits take ten bytes at most; a longer one's time grows with the square of its length
            raise ValueError("varint too long")


def _signed64(v: int) -> int:
    return v - (1 << 64) if v >= 1 << 63 else v


def _read_scalar(typ: str, buf: bytes, pos: int):
    """One value of a packed field."""
    if typ in _FIXED:
        return _FIXED[typ].unpack_from(buf, pos)[0], pos + _FIXED[typ].size
    v, pos = _read_varint(buf, pos)
    if typ == "int64":
        v = _signed64(v)
    elif typ == "bool":
        v = bool(v)
    return v, pos


def _skip(buf: bytes, pos: int, wire: int) -> int:
    if wire == 0:
        return _read_varint(buf, pos)[1]
    if wire == 1:
        return pos + 8
    if wire == 2:
        ln, pos = _read_varint(buf, pos)
        return pos + ln
    if wire == 5:
        return pos + 4
    raise ValueError(f"unsupported wire type {wire}")


def decode(msg: str, buf: bytes) -> dict:
    # Runs ~400,000 times per game, mostly on messages of a few one- or two-byte varints: those are read here,
    # without a call.
    layout = _layout(msg)
    out: dict = {}
    pos, size = 0, len(buf)
    while pos < size:
        key = buf[pos]
        if key < 0x80:
            pos += 1
        else:
            key, pos = _read_varint(buf, pos)
        field = layout.get(key)
        if field is None:
            start = pos
            pos = _skip(buf, pos, key & 7)
            out.setdefault("_unknown", []).append((key >> 3, key & 7, buf[start:pos]))
            continue
        kind, name, repeated, detail = field
        if kind == FIXED:
            v = detail.unpack_from(buf, pos)[0]
            pos += detail.size
        else:
            # The number itself, or the length of what follows.
            v = buf[pos]
            if v < 0x80:
                pos += 1
            elif buf[pos + 1] < 0x80:
                v += (buf[pos + 1] - 1) << 7
                pos += 2
            else:
                v, pos = _read_varint(buf, pos)
            if kind == VARINT:
                if detail and v >= 1 << 63:
                    v -= 1 << 64
            elif kind == BOOL:
                v = bool(v)
            else:
                start, pos = pos, pos + v
                if kind == MESSAGE:
                    v = decode(detail, buf[start:pos])
                elif kind == STRING:
                    v = buf[start:pos].decode("utf-8")
                elif kind == BYTES:
                    v = buf[start:pos]
                else:
                    vals = out.setdefault(name, [])
                    end, pos = pos, start
                    while pos < end:
                        v, pos = _read_scalar(detail, buf, pos)
                        vals.append(v)
                    continue
        if repeated:
            out.setdefault(name, []).append(v)
        else:
            out[name] = v
    return out


@lru_cache(maxsize=None)
def _encode_layout(msg: str) -> list[tuple[int, bytes, int, str, bool, object]]:
    """The message's fields for encode, in ascending field order: (number, key bytes, kind, name, repeated, detail);
    kind and detail as in _layout."""
    out = []
    for key, (kind, name, repeated, detail) in sorted(_layout(msg).items()):
        wire = 2 if kind in (PACKED, MESSAGE, STRING, BYTES) else 0
        if kind == FIXED:
            wire = 5 if detail.size == 4 else 1
        if key & 7 == wire:
            out.append((key >> 3, encode_varint(key), kind, name, repeated, detail))
    return out


# The one-byte varints ready made, and the latest longer ones kept: a game repeats its tags and entity ids.
_SHORT = [bytes([n]) for n in range(0x80)]
_long_varint = lru_cache(maxsize=4096)(encode_varint)


def _varint(n: int) -> bytes:
    return _SHORT[n] if 0 <= n < 0x80 else _long_varint(n)


def _encode_packed(typ: str, v) -> bytes:
    """One value of a packed field."""
    if typ in _FIXED:
        return _FIXED[typ].pack(v)
    return _varint(int(bool(v) if typ == "bool" else v))


def encode(msg: str, obj: dict) -> bytes:
    parts: list[tuple[int, bytes]] = []  # (field number, the field as on the wire)
    for no, key, kind, name, repeated, detail in _encode_layout(msg):
        value = obj.get(name)
        if value is None:
            continue
        if kind == PACKED:
            if value:
                body = b"".join([_encode_packed(detail, v) for v in value])
                parts.append((no, key + _varint(len(body)) + body))
            continue
        for v in value if repeated else (value,):
            if kind == VARINT:
                parts.append((no, key + _varint(int(v))))
            elif kind == BOOL:
                parts.append((no, key + (b"\x01" if v else b"\x00")))
            elif kind == FIXED:
                parts.append((no, key + detail.pack(v)))
            else:
                if kind == MESSAGE:
                    body = encode(detail, v)
                else:
                    body = v.encode("utf-8") if isinstance(v, str) else bytes(v)
                parts.append((no, key + _varint(len(body)) + body))
    unknown = obj.get("_unknown")
    if unknown:
        # raw is everything after the key as it appeared on the wire (incl. a length prefix for wire type 2)
        parts += [(no, encode_varint(no << 3 | wire) + raw) for no, wire, raw in unknown]
        parts.sort(key=lambda p: p[0])
    return b"".join([p[1] for p in parts])
