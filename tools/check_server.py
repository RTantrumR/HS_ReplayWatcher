"""Check the replay server as the plugin uses it: started on free ports, asked over its control port.

Each case starts the real tools/replay_server.py on a temporary folder with a copy of the recording and asks "load"
every 0.1 s, as a Watch does.

    python tools/check_server.py <real recording> [--python <python.exe>] [--code <another checkout>] [--only <check>]

--python runs the server on another Python (the installer's embeddable one), --code runs another version of it.
"""
from __future__ import annotations

import argparse
import gzip
import msvcrt
import os
import select
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from hsserver import recording  # noqa: E402
from hsserver.packets import FrameReader, frame  # noqa: E402
from hsserver.recording import game_id  # noqa: E402

GET_GAME_STATE, GAME_SETUP, ENTITY_CHOICES, POWER_HISTORY = 1, 16, 17, 19
SPECTATOR_HANDSHAKE, PING, PONG, HANDSHAKE = 22, 115, 116, 168
POLL_S = 0.1  # ReplayLibrary.PollSeconds


def free_port(kind: int) -> int:
    with socket.socket(socket.AF_INET, kind) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


class Server:
    """The replay server on a folder, for a with block. Its log is in .log afterwards."""
    python = sys.executable
    code = Path(__file__).resolve().parents[1]

    def __init__(self, folder: Path):
        self.folder = folder
        self.port, self.control = free_port(socket.SOCK_STREAM), free_port(socket.SOCK_DGRAM)
        self.log = ""

    def __enter__(self) -> "Server":
        self.log_file = tempfile.TemporaryFile("w+", encoding="utf-8", errors="replace")
        self.process = subprocess.Popen(
            [self.python, "-B", str(self.code / "tools" / "replay_server.py"), "--recordings", str(self.folder),
             "--port", str(self.port), "--control-port", str(self.control), "--parent-pid", str(os.getpid())],
            cwd=self.code, stdout=subprocess.DEVNULL, stderr=self.log_file, creationflags=subprocess.CREATE_NO_WINDOW)
        self.udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.udp.settimeout(1.0)
        end = time.monotonic() + 10
        while not self.ask("library").startswith("library="):
            if time.monotonic() > end:
                self.__exit__()
                raise RuntimeError("the server didn't start: " + self.log[-500:])
            time.sleep(0.05)
        return self

    def __exit__(self, *_) -> None:
        self.udp.close()
        self.process.kill()
        self.process.wait()
        self.log_file.seek(0)
        self.log = self.log_file.read()
        self.log_file.close()

    def ask(self, command: str) -> str:
        """The answer to a control command ("" if none came)."""
        while select.select([self.udp], [], [], 0)[0]:  # an answer that came too late for its question
            try:
                self.udp.recv(65536)
            except OSError:
                pass  # "nothing listens there", from before the server was up
        try:
            self.udp.sendto(command.encode(), ("127.0.0.1", self.control))
            return self.udp.recv(65536).decode()
        except OSError:
            return ""

    def watch(self, gid: str, limit: float = 30.0) -> tuple[str, float]:
        """Ask for a game as a Watch does until it is ready or has failed: (the last answer, seconds)."""
        t = time.monotonic()
        while True:
            answer = self.ask("load " + gid)
            if answer.startswith(("library=ready", "library=error")) or time.monotonic() - t > limit:
                return answer, time.monotonic() - t
            time.sleep(POLL_S)


class Client:
    """A spectator that joins and, as the game does, asks for the game `loads` seconds after GameSetup (None: never)."""

    def __init__(self, server: Server, loads: float | None = 0.2):
        self.packets: list[tuple[float, int, bytes]] = []  # (seconds since the handshake, type, body)
        self.asked = self.closed = None
        self.sock = socket.create_connection(("127.0.0.1", server.port))
        self.joined = time.monotonic()
        self.sock.sendall(frame(SPECTATOR_HANDSHAKE, b""))
        threading.Thread(target=self._read, args=(loads,), daemon=True).start()

    def _read(self, loads: float | None) -> None:
        frames = FrameReader()
        try:
            while data := self.sock.recv(65536):
                now = time.monotonic() - self.joined
                for pk in frames.feed(data):
                    self.packets.append((now, pk.type, pk.body))
                    if pk.type == GAME_SETUP and loads is not None:
                        threading.Timer(loads, self._ask).start()
        except OSError:
            pass
        self.closed = time.monotonic() - self.joined

    def _ask(self) -> None:
        self.asked = time.monotonic() - self.joined
        self.sock.sendall(frame(GET_GAME_STATE, b""))

    def first(self, ptype: int, limit: float = 30.0) -> float | None:
        """When the first packet of this type came (waits for it)."""
        end = time.monotonic() + limit
        while time.monotonic() < end:
            if (t := next((t for t, p, _ in list(self.packets) if p == ptype), None)) is not None:
                return t
            time.sleep(0.01)
        return None


def check_start(rec: Path, tmp: Path) -> list[str]:
    """The game's first state comes soon after the join, but never before the client has loaded, and in order."""
    from hsserver.replay import START_LEAD_MS, STATE_LEAD_MS
    shutil.copy2(rec, tmp)
    packets = recording.load(rec).packets
    joined = next(p for p in packets if p.dir == "C2S" and p.type == HANDSHAKE)
    sent = [p for p in packets if p.dir == "S2C" and p.type != PONG and p.seq > joined.seq]
    state = next(p for p in sent if p.type == POWER_HISTORY).ms - joined.ms
    problems, waits = [], []
    with Server(tmp) as s:
        s.watch(game_id(rec))
        for loads in (0.2, 1.0, 4.0):
            client = Client(s, loads)
            came, choice = client.first(POWER_HISTORY), client.first(ENTITY_CHOICES)
            vt = float(s.ask("status").split("vt=")[1].split(";")[0]) - (time.monotonic() - client.joined - choice) * 1000
            while client.asked is None:
                time.sleep(0.05)
            client.sock.close()
            waits.append(f"{came:.2f}")
            if came < client.asked:
                problems.append(f"loads for {loads} s: the state came {client.asked - came:.2f} s before the client asked")
            elif came < client.asked + STATE_LEAD_MS / 1000 - 0.05 or came < START_LEAD_MS / 1000 - 0.05:
                problems.append(f"loads for {loads} s: the state came {came - client.asked:.2f} s after the client asked")
            soon = max(START_LEAD_MS / 1000, client.asked + STATE_LEAD_MS / 1000)
            if came > soon + 0.2:
                problems.append(f"loads for {loads} s: the state came after {came:.2f} s ({soon:.2f} s is enough)")
            got = [(p, b) for _, p, b in client.packets]
            if got != [(p.type, p.body) for p in sent[:len(got)]]:
                problems.append(f"loads for {loads} s: other packets than recorded")
            recorded = next(p.ms for p in sent if p.type == ENTITY_CHOICES) - joined.ms
            if abs(vt - recorded) > 200:
                problems.append(f"loads for {loads} s: the clock reads {vt:.0f} ms at the first choice, recorded at {recorded}")
            time.sleep(0.2)
    print(f"     first state after {', '.join(waits)} s (recorded after {state / 1000:.2f} s)")
    return problems


def check_damaged(rec: Path, tmp: Path) -> list[str]:
    """A game that can't be read: the first failure is the answer, until the game is asked for anew."""
    data = rec.read_bytes()
    path = tmp / (game_id(rec) + ".jsonl.gz")
    whole = data if rec.name.endswith(".gz") else gzip.compress(data)
    path.write_bytes(whole[:len(whole) // 2])
    problems = []
    with Server(tmp) as s:
        answer, took = s.watch(game_id(rec), 5)
        if not answer.startswith("library=error"):
            return [f"no failure in {took:.1f} s, only {answer!r}"]
        if ";code=loadFailed;detail=;" in answer:
            problems.append("the failure has no reason: " + answer)
        for _ in range(5):
            time.sleep(POLL_S)
            again = s.ask("load " + game_id(rec))
            if again != answer:
                problems.append(f"asked again at once: {again!r}")
        path.write_bytes(whole)
        time.sleep(1.5)
        answer, _ = s.watch(game_id(rec))
        if not answer.startswith("library=ready"):
            problems.append(f"the repaired file asked for anew: {answer!r}")
    return problems


def check_locked(rec: Path, tmp: Path) -> list[str]:
    """A file in use for a moment still loads; one that stays in use fails with the reason."""
    path = tmp / rec.name
    shutil.copy2(rec, path)
    problems = []
    for held, wanted in ((1.0, "library=ready"), (20.0, "library=error")):
        with Server(tmp) as s, open(path, "r+b") as fh:
            msvcrt.locking(fh.fileno(), msvcrt.LK_NBLCK, 1 << 20)
            until = time.monotonic() + held
            while (answer := s.ask("load " + game_id(rec))).startswith("library=loading") and time.monotonic() < until:
                time.sleep(POLL_S)
            fh.seek(0)
            msvcrt.locking(fh.fileno(), msvcrt.LK_UNLCK, 1 << 20)
            if answer.startswith("library=loading"):
                answer, _ = s.watch(game_id(rec))
            if not answer.startswith(wanted):
                problems.append(f"in use for {held:.0f} s: {answer!r}")
    return problems


def check_scan(rec: Path, tmp: Path) -> list[str]:
    """A Watch doesn't scan the folder (the page does), and the server's catalog is still there when asked for."""
    shutil.copy2(rec, tmp)
    problems = []
    with Server(tmp) as s:
        s.watch(game_id(rec))
        time.sleep(2)
        extra = sorted(p.name for p in tmp.iterdir() if p.name != rec.name)
        if extra:
            problems.append(f"the server wrote {extra}")
        s.ask("catalog 0")
        time.sleep(3)
        if "total=1;" not in (answer := s.ask("catalog 0")):
            problems.append(f"catalog: {answer[:80]!r}")
    return problems


def check_sizes(rec: Path, tmp: Path) -> list[str]:
    """A packet with an impossible size ends its own connection, not the server."""
    shutil.copy2(rec, tmp)
    problems = []
    with Server(tmp) as s:
        s.watch(game_id(rec))
        for size, body in ((-50, bytes(4)), (1 << 30, bytes(1 << 16))):
            with socket.create_connection(("127.0.0.1", s.port)) as sock:
                sock.settimeout(1)
                try:
                    sock.sendall(struct.pack("<ii", PING, size) + body)
                    while sock.recv(1 << 16):
                        pass
                except ConnectionError:
                    pass
                except TimeoutError:
                    problems.append(f"{size} bytes: the connection stays open")
                if not s.ask("library").startswith("library="):
                    return [*problems, f"{size} bytes: the server doesn't answer any more"]
    return problems


def check_closed_ports(rec: Path, tmp: Path) -> list[str]:
    """Answers to senders that are gone don't silence the control port."""
    with Server(tmp) as s:
        for _ in range(10):
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as gone:
                gone.sendto(b"library", ("127.0.0.1", s.control))
        time.sleep(0.5)
        answers = [s.ask("library") for _ in range(3)]
        return [] if all(answers) else [f"answers after ten of them: {answers}"]


def check_strangers(rec: Path, tmp: Path) -> list[str]:
    """Other connections to the game port don't mix into the answers about the replay."""
    shutil.copy2(rec, tmp)
    problems = []
    with Server(tmp) as s:
        s.watch(game_id(rec))
        strangers = [socket.create_connection(("127.0.0.1", s.port)) for _ in range(3)]
        client = Client(s)
        client.first(ENTITY_CHOICES)
        strangers += [socket.create_connection(("127.0.0.1", s.port)) for _ in range(3)]
        strangers[-1].sendall(b"GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n")
        s.ask("pastpick")
        s.ask("time 300000 1")
        time.sleep(0.5)
        for _ in range(3):
            answer = s.ask("status")
            if answer.count("Replay x1") != 1 or float(answer.split("vt=")[1].split(";")[0]) < 200000:
                problems.append(f"with other connections open: {answer!r}")
        for sock in [*strangers, client.sock]:
            sock.close()
    return problems


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("recording", type=Path)
    ap.add_argument("--python", default=sys.executable)
    ap.add_argument("--code", type=Path, default=Server.code)
    ap.add_argument("--only", help="run this check alone")
    args = ap.parse_args()
    Server.python, Server.code = args.python, args.code.resolve()
    checks = [(name[6:], f) for name, f in globals().items() if name.startswith("check_") and args.only in (None, name[6:])]
    failed = 0
    for name, check in checks:
        t = time.perf_counter()
        with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
            try:
                problems = check(args.recording, Path(tmp))
            except Exception as e:  # noqa: BLE001
                problems = [f"the check stopped: {type(e).__name__}: {e}"]
        print(f"{'FAIL' if problems else 'ok  '} {name} ({time.perf_counter() - t:.1f} s): {check.__doc__.splitlines()[0]}"
              + "".join(f"\n     {p}" for p in problems), flush=True)
        failed += bool(problems)
    print(f"{len(checks) - failed}/{len(checks)} ok")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
