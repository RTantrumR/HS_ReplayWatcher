using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Thread-safe JSONL writer. Packets arrive on the socket thread (S2C) and the main thread (C2S),
    /// so every write goes through one lock. One file per game: a connection to a game that already has a
    /// recording (a reconnect after a crash, a disconnect or a relaunch) carries on in that file after a
    /// "reconnect" line, with the sequence and the clock continued (the clock across the time away).
    /// The file is closed as soon as the connection is gone (EndSession), so that the scan and a folder change can have it.
    /// Recordings stay plain JSONL; the catalog scan compresses them once their game is over.
    /// A folder that can't be written to (Windows guards Documents and the Desktop, a drive is full or gone) costs no game:
    /// the default one takes it. The Replays page lists it from there, and moves it over (ReplayLibrary.SplitSavedDir)
    /// once it can.
    /// Connections to the local replay server (watching a replay) aren't recorded unless RecordLocalSessions;
    /// spectating another player's game never is. Neither are the other modes' games unless RecordOtherModes, which puts them
    /// into folders of their own: nothing that lists, trims or moves the player's games looks there.
    /// </summary>
    internal static class PacketRecorder
    {
        private const double ResumeWithinHours = 3; // no game lasts longer

        private static readonly object Gate = new object();
        private static StreamWriter _writer;
        private static Stopwatch _clock;
        private static long _clockOffset;
        private static int _seq;
        private static string _game; // the last connection's game (see StartSession) and its handle
        private static uint _gameHandle;
        private static bool _skipping; // a local session, or no folder to write to: its packets aren't recorded
        private static int _lost; // lines this recording couldn't take (a full disk)
        private static bool _torn; // the last write failed
        private static readonly HashSet<int> Highlighted = new HashSet<int>(); // the turns marked in this recording (HighlightNote)

        /// <summary>A connection to the game that game names (its address, port and handle, as RecordConnect writes them
        /// into the file's first line); metaJson is the rest of that line. otherMode names a game type that isn't
        /// Battlegrounds (null: Battlegrounds, or not known).</summary>
        public static void StartSession(string game, string metaJson, uint gameHandle, bool local, bool spectating, string otherMode)
        {
            metaJson = game + metaJson;
            if (!Plugin.RecorderEnabled.Value) return;
            lock (Gate)
            {
                CloseLocked();
                _game = game;
                _gameHandle = gameHandle;
                // Spectating another player isn't recorded: watching a party member after being knocked out joins
                // with the player's own game handle, so it would carry on in (and spoil) the player's recording.
                _skipping = local ? !Plugin.RecordLocalSessions.Value : spectating;
                if (_skipping)
                {
                    Plugin.Log.LogInfo(local ? $"Game {gameHandle} is on this PC (a replay): not recorded"
                                             : $"Spectating game {gameHandle}: not recorded");
                    return;
                }
                string resumed = local ? null : FindRecording(game, gameHandle);
                if (resumed != null && Resume(resumed))
                {
                    WriteLocked("{\"kind\":\"reconnect\"," + metaJson + "}");
                    Plugin.Log.LogInfo($"Game {gameHandle} again: recording continues in {resumed}");
                    return;
                }
                if (otherMode != null && !local && !Plugin.RecordOtherModes.Value)
                {
                    _skipping = true;
                    Plugin.Log.LogInfo($"Game {gameHandle} isn't Battlegrounds ({otherMode}): not recorded");
                    return;
                }
                if (Create($"_game{gameHandle}.jsonl", "{\"kind\":\"connect\"," + metaJson + "}",
                           otherMode != null && !local ? OtherFolders() : Folders())) return;
                _skipping = true;
                Plugin.Log.LogError($"Game {gameHandle} isn't recorded: no folder can be written to");
            }
        }

        /// <summary>The folders a game may be recorded into: the chosen one, then the default one.</summary>
        internal static string[] Folders() => Distinct(Plugin.Recordings, Plugin.DefaultRecordings);

        /// <summary>The same for the other modes' games.</summary>
        private static string[] OtherFolders() => Distinct(Plugin.OtherModes, Plugin.DefaultOtherModes);

        private static string[] Distinct(string chosen, string fallback) =>
            string.Equals(chosen, fallback, StringComparison.OrdinalIgnoreCase) ? new[] { chosen } : new[] { chosen, fallback };

        /// <summary>Start a new recording, with its first line if there is one, in the first folder that takes it.</summary>
        private static bool Create(string nameEnd, string firstLine, string[] folders)
        {
            string name = $"{DateTime.Now:yyyyMMdd_HHmmss}{nameEnd}";
            foreach (string folder in folders)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    string path = Path.Combine(folder, name);
                    _writer = new StreamWriter(path, false, new UTF8Encoding(false)) { AutoFlush = true };
                    _clock = Stopwatch.StartNew();
                    _clockOffset = 0;
                    _seq = 0;
                    Highlighted.Clear();
                    if (firstLine == null || WriteLocked(firstLine))
                    {
                        Plugin.Log.LogInfo("Recording game packets to " + path);
                        return true;
                    }
                }
                catch (Exception e) { Plugin.Log.LogError($"Can't record into {folder}: {e.Message}"); }
                CloseLocked();
            }
            return false;
        }

        /// <summary>The newest uncompressed recording of this game written in the last few hours, or null. The handle alone
        /// doesn't name a game: each server counts its own, and two can reach the same number on the same day.</summary>
        private static string FindRecording(string game, uint gameHandle)
        {
            string newest = null;
            DateTime newestTime = DateTime.MinValue;
            // In every folder, whatever is set by now: a reconnect belongs to its game's file.
            foreach (string folder in Folders().Concat(OtherFolders()))
            {
                try
                {
                    if (!Directory.Exists(folder)) continue;
                    foreach (string path in Directory.GetFiles(folder, $"*_game{gameHandle}.jsonl"))
                    {
                        var t = File.GetLastWriteTimeUtc(path);
                        if (t <= newestTime || (DateTime.UtcNow - t).TotalHours >= ResumeWithinHours) continue;
                        using (var reader = new StreamReader(path))
                            if (reader.ReadLine()?.Contains(game) != true) continue;
                        newest = path;
                        newestTime = t;
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning("Looking for a recording to continue: " + e.Message); }
            }
            return newest;
        }

        /// <summary>Open path for appending after its last whole line, continuing its sequence and clock.</summary>
        private static bool Resume(string path)
        {
            try
            {
                string lastLine = null, wholeLine = null;
                long ms = 0; // the latest: a highlight made in the replay stands at the end with the moment it was made at
                Highlighted.Clear();
                bool endsWithNewline = true;
                using (var reader = new StreamReader(path, new UTF8Encoding(false)))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0) continue;
                        if (lastLine != null) ms = Math.Max(ms, JsonNumber(lastLine, "\"ms\":"));
                        wholeLine = lastLine;
                        lastLine = line;
                        HighlightNote.Read(line, Highlighted);
                    }
                }
                using (var fs = File.OpenRead(path))
                    if (fs.Length > 0) { fs.Seek(-1, SeekOrigin.End); endsWithNewline = fs.ReadByte() == '\n'; }
                // A crash can cut the last line short: the reader skips it, so carry on from the line before.
                if (endsWithNewline && lastLine != null)
                {
                    wholeLine = lastLine;
                    ms = Math.Max(ms, JsonNumber(lastLine, "\"ms\":"));
                }
                int seq = wholeLine != null ? (int)JsonNumber(wholeLine, "\"seq\":") + 1 : 0;
                long away = (long)(DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMilliseconds;
                _writer = new StreamWriter(path, true, new UTF8Encoding(false)) { AutoFlush = true };
                if (!endsWithNewline) _writer.WriteLine();
                _clock = Stopwatch.StartNew();
                _clockOffset = ms + Math.Max(0, away);
                _seq = seq;
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Couldn't continue {path}, starting a new recording: {e.Message}");
                CloseLocked();
                return false;
            }
        }

        private static long JsonNumber(string line, string key)
        {
            int i = line.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return 0;
            i += key.Length;
            int j = i;
            while (j < line.Length && char.IsDigit(line[j])) j++;
            return long.TryParse(line.Substring(i, j - i), out long v) ? v : 0;
        }

        public static void Packet(string dir, int type, byte[] body, int offset, int count)
        {
            if (!Plugin.RecorderEnabled.Value) return;
            lock (Gate)
            {
                if (_skipping) return;
                if (_writer == null && !Reopen()) // a packet after the connection's end belongs to the game that just closed
                {
                    // Packets with no GotoGameServer seen first (e.g. plugin loaded mid-game): still keep them.
                    if (!Create("_nosession.jsonl", null, Folders()))
                    {
                        _skipping = true; // until the next game
                        return;
                    }
                    Plugin.Log.LogWarning("Packet seen before any GotoGameServer");
                }
                string b64 = body == null ? "" : Convert.ToBase64String(body, offset, count);
                WriteLocked($"{{\"kind\":\"packet\",\"dir\":\"{dir}\",\"type\":{type},\"len\":{count},\"body\":\"{b64}\"}}");
            }
        }

        /// <summary>The recording of the game whose connection has ended, open again.</summary>
        private static bool Reopen()
        {
            string ended = _game != null ? FindRecording(_game, _gameHandle) : null;
            return ended != null && Resume(ended);
        }

        /// <summary>False if no recording took it.</summary>
        public static bool Note(string text)
        {
            if (!Plugin.RecorderEnabled.Value) return false;
            lock (Gate)
            {
                if (_writer == null || _skipping) return false;
                return WriteLocked("{\"kind\":\"note\",\"text\":" + Json.Str(text) + "}");
            }
        }

        /// <summary>Marks the turn as a highlight, or takes the mark back if this recording has it (marked before a crash or
        /// a reconnect too). True: marked, false: taken back, null: the game isn't being recorded. The client has closed the
        /// connection by the time it shows the game's end, and with it the recording: then it is opened for the note.</summary>
        public static bool? ToggleHighlight(int turn)
        {
            if (!Plugin.RecorderEnabled.Value) return null;
            lock (Gate)
            {
                bool ended = _writer == null;
                if (_skipping || (ended && !Reopen())) return null;
                bool on = !Highlighted.Contains(turn);
                bool written = Note(HighlightNote.Text(turn, on));
                if (written && on) Highlighted.Add(turn);
                else if (written) Highlighted.Remove(turn);
                if (ended) CloseLocked();
                return written ? on : (bool?)null;
            }
        }

        /// <summary>The connection to the game is gone. Nothing is lost if it isn't over: a reconnect continues the file, and
        /// so does any further packet.</summary>
        public static void EndSession() => Close();

        public static void Close()
        {
            lock (Gate) CloseLocked();
        }

        // Every line gets a sequence number and ms since the recording started, prepended into the object.
        private static bool WriteLocked(string jsonObject)
        {
            string line = $"{{\"seq\":{_seq++},\"ms\":{_clockOffset + _clock.ElapsedMilliseconds}," + jsonObject.Substring(1);
            try
            {
                if (_torn) _writer.WriteLine(); // the line that failed may be there in part: the reader skips it
                _writer.WriteLine(line);
                _torn = false;
                return true;
            }
            catch (Exception e)
            {
                if (_lost++ == 0) Plugin.Log.LogError("Can't write to the recording: " + e.Message);
                _torn = true;
                return false;
            }
        }

        private static void CloseLocked()
        {
            if (_writer != null)
            {
                try { _writer.Flush(); _writer.Dispose(); }
                catch (Exception e) { Plugin.Log.LogError("Closing recording failed: " + e.Message); }
                if (_lost > 0) Plugin.Log.LogError($"The recording is missing {_lost} packets that couldn't be written");
            }
            _writer = null;
            _lost = 0;
            _torn = false;
        }
    }

    internal static class Json
    {
        public static string Str(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append($"\\u{(int)c:x4}");
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
