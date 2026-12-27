using HsPuzzleBridge.Localization;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Blizzard.GameService.SDK.Client.Integration;
using PegasusShared;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// The Replays page's data and flow: the recorded games (the catalog), and Watch.
    ///
    /// The rows come from recordings/.catalog.txt, written by the catalog scan (hsserver.catalog): opening the page
    /// shows what that file holds at once and runs a scan in the background, which adds new recordings, then
    /// re-reads it. No server runs for that. Watch starts the replay server (<see cref="ReplayServerProcess"/>),
    /// asks it to load the game ("load id", repeated until it answers "ready"; the server needs a moment to start),
    /// then starts a Battlegrounds find-game with a one-shot watch request, which the find-game intercept turns
    /// into the local spectator join (<see cref="LocalServer"/>). The lobby's own Play stays real matchmaking.
    /// </summary>
    internal static class ReplayLibrary
    {
        public sealed class Entry
        {
            public string Id, Start, Hero;
            public int Place, Turns, Minutes;
            public int? Rating, Change;
            public int Highlights; // how many turns the player highlighted (HighlightNote)
            public readonly List<Minion> Board = new List<Minion>(), Hand = new List<Minion>();
            public readonly List<string> HeroPowers = new List<string>(), Trinkets = new List<string>();
            /// <summary>The quest that traded the hero power away and its reward (the rows file's 13th field).</summary>
            public readonly List<string> HpQuest = new List<string>();
            /// <summary>The icons' text tags at the game's end, by slot: h0, h1 (the top cells), t0, t1 (the bottom
            /// ones), q, r (that quest and reward); the rows file's 14th field (hsserver.catalog.TEXT_TAGS).</summary>
            public readonly Dictionary<string, List<KeyValuePair<int, int>>> IconTags =
                new Dictionary<string, List<KeyValuePair<int, int>>>();

            public List<KeyValuePair<int, int>> TagsOf(string slot) =>
                IconTags.TryGetValue(slot, out var tags) ? tags : null;
        }

        /// <summary>A card on the final board or in the final hand (a spell: 0 attack and health).</summary>
        public sealed class Minion
        {
            public string Card;
            public int Attack, Health;
            public bool Golden;
            public string Keywords = ""; // one letter each: T aunt, D ivine shield, W indfury, R eborn, S tealth, P oisonous, V enomous
        }

        private const float PollSeconds = 0.1f, LoadWaitSeconds = 30f;
        private const string RowsFile = ".catalog.txt";
        private const int BgSoloMission = 3459; // BaconDisplay.PlayButtonRelease's solo FindGame

        /// <summary>One list the page can show (the recent games, the saved ones, the imported ones: other players'
        /// and those converted from Power.log), each with its own rows file.</summary>
        public sealed class View
        {
            public readonly string Name;
            public readonly string TitleKey; // the page's title while this view is shown (a catalog key)
            public string Title => Strings.T(TitleKey);
            public readonly List<Entry> Entries = new List<Entry>();
            public int Version; // bumped whenever Entries change (the page rebuilds that view's rows)
            public bool Loaded;
            public string RowsText;
            public View(string name, string titleKey) { Name = name; TitleKey = titleKey; }
        }

        public static readonly View Recent = new View("recent", "page.title.recent"),
                                    Saved = new View("saved", "page.title.saved"),
                                    Imported = new View("imported", "page.title.imported");
        /// <summary>The page's views, in the switch's order (after the views: static fields start in order).</summary>
        public static readonly View[] Views = { Recent, Saved, Imported };
        /// <summary>The view on the page.</summary>
        public static View Current { get; private set; } = Recent;
        /// <summary>The view the switch goes to: the next one round the list.</summary>
        public static View Next => Views[(Array.IndexOf(Views, Current) + 1) % Views.Length];
        /// <summary>The view before the shown one, round the list.</summary>
        public static View Prev => Views[(Array.IndexOf(Views, Current) + Views.Length - 1) % Views.Length];
        public static List<Entry> Entries => Current.Entries;
        public static string WatchingId => _watchId;
        /// <summary>The game of the replay last joined (kept through the replay; the bug report names it).</summary>
        public static string PlayingId { get; private set; }
        public static string LastError { get; private set; }
        /// <summary>Ids of the games in the saved folder (its file names), and of the recent real games that count for
        /// Library.KeepGames (the recordings folder's rows, seeds left out; the scan trims no other folder): the
        /// hearts and the unsave rules read them.</summary>
        public static readonly HashSet<string> SavedIds = new HashSet<string>(), RecentIds = new HashSet<string>();

        private static bool _open;
        private static string _watchId;
        private static float _watchStartedAt, _nextPoll;

        /// <summary>The page opened: the rows known so far, and a scan for new recordings.</summary>
        public static void Open()
        {
            _open = true;
            LastError = null;
            PacketRecorder.EndSession();
            // The converter makes it too; here it exists for the scan and the server from the first open.
            try { Directory.CreateDirectory(ImportedDir); }
            catch (Exception e) { Plugin.Log.LogWarning("Replays: can't create the imported folder: " + e.Message); }
            SplitSavedDir();
            LoadRows();
            ReplayServerProcess.ScanCatalog();
            ReplaysUi.TellMovedOffDesktop();
        }

        /// <summary>Put a view on the page (every view's rows are kept built; the files are re-read in case
        /// something changed them meanwhile).</summary>
        public static void Show(View view)
        {
            if (view == Current) return;
            Current = view;
            LoadRows();
        }

        /// <summary>The folder the player chose, holding Recent, Saved and Imported.</summary>
        public static string SavedRoot => Plugin.SavedDir.Value;
        public static bool HasSavedDir => !string.IsNullOrEmpty(SavedRoot) && Directory.Exists(SavedRoot);
        /// <summary>The recent games (the recorder's folder, <see cref="Plugin.Recordings"/>, unless the config names one).</summary>
        public static string RecentDir => Path.Combine(SavedRoot, "Recent");
        /// <summary>The saved (starred) games.</summary>
        public static string SavedDir => Path.Combine(SavedRoot, "Saved");
        /// <summary>The imported games: the chosen folder's Imported, or, until one is chosen, the converter's folder.</summary>
        public static string ImportedDir => HasSavedDir ? Path.Combine(SavedRoot, "Imported") : Plugin.Logs;

        /// <summary>Our recordings' names (the recorder's yyyyMMdd_HHmmss_game..., the converter's ..._log...).</summary>
        private static readonly Regex RecordingName = new Regex(@"^\d{8}_\d{6}_.+\.jsonl(\.gz)?$");

        /// <summary>The chosen folder holds three: Recent, Saved and Imported. Games from before the split move in: those
        /// at its top into Saved, the converter's (Plugin.Logs) into Imported, the recorder's from before the folder
        /// was chosen (or while it was missing) into Recent; each folder's catalog files go with its games while the
        /// new folder has none (File.Move keeps the write times, so the scan's cache still knows them).
        /// Run at every page open, as the converter keeps writing to its own folder.</summary>
        public static void SplitSavedDir()
        {
            if (!HasSavedDir) return;
            FinishMoves();
            MoveGames(SavedRoot, SavedDir);
            MoveGames(Plugin.Logs, ImportedDir);
            if (Plugin.RecordingsDir.Value.Length == 0) MoveGames(Plugin.DefaultRecordings, RecentDir);
        }

        /// <summary>Another folder is chosen, and the games move there. The one before is noted in the config first and stays
        /// noted until all its games have moved: a move cut short (the game closed, a file in use, a drive unplugged) goes
        /// on at the page's next open. Returns how many files couldn't move.</summary>
        public static int ChangeFolder(string to)
        {
            if (!string.IsNullOrEmpty(SavedRoot)) Plugin.MovingFrom.Value += "|" + SavedRoot;
            Plugin.SavedDir.Value = to;
            return FinishMoves();
        }

        private static int FinishMoves()
        {
            int stuck = 0;
            var left = new List<string>();
            foreach (string from in Plugin.MovingFrom.Value.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (SamePath(from, SavedRoot)) continue;
                int files = MoveLibrary(from);
                if (files > 0 || !Directory.Exists(from)) left.Add(from);
                stuck += files;
            }
            string value = string.Join("|", left.ToArray());
            if (Plugin.MovingFrom.Value != value) Plugin.MovingFrom.Value = value;
            return stuck;
        }

        /// <summary>A folder chosen before: its games move into the chosen one (a game this has already stays behind, as
        /// does the rest of the folder). Returns how many files couldn't move.</summary>
        private static int MoveLibrary(string from)
        {
            int stuck = MoveGames(from, SavedDir) + MoveGames(Path.Combine(from, "Saved"), SavedDir) +
                        MoveGames(Path.Combine(from, "Imported"), ImportedDir);
            if (Plugin.RecordingsDir.Value.Length == 0) stuck += MoveGames(Path.Combine(from, "Recent"), RecentDir);
            return stuck;
        }

        /// <summary>Where a chosen folder on the Desktop was moved to at this start (null: nothing moved), and the
        /// Desktop's path if some of its files couldn't follow; the page says so at its next open.</summary>
        public static string MovedOffDesktop, StuckOnDesktop;

        /// <summary>At start: the folder window could hand back the Desktop itself (its tree starts there), which put
        /// Recent, Saved and Imported loose on it. Such a setup moves under %LOCALAPPDATA% (the three folders go from
        /// the Desktop once empty; anything else in them stays, with its folder).</summary>
        public static void LeaveDesktop()
        {
            string desktop = SavedRoot;
            if (string.IsNullOrEmpty(desktop) || !IsDesktop(desktop)) return;
            string to = Path.Combine(Plugin.DataDir, "Replays");
            try { Directory.CreateDirectory(to); }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Replays: can't move off the Desktop, no folder {to}: {e.Message}");
                return;
            }
            int stuck = ChangeFolder(to);
            foreach (string name in new[] { "Recent", "Saved", "Imported" })
            {
                string left = Path.Combine(desktop, name);
                try { if (Directory.Exists(left)) Directory.Delete(left); } // only an empty one goes
                catch (IOException) { Plugin.Log.LogInfo($"Replays: {left} holds other files, left in place"); }
                catch (Exception e) { Plugin.Log.LogWarning($"Replays: can't remove {left}: {e.Message}"); }
            }
            MovedOffDesktop = to;
            StuckOnDesktop = stuck > 0 ? desktop : null;
            Plugin.Log.LogInfo($"Replays: the folder was the Desktop ({desktop}); the games moved to {to}");
        }

        private static bool IsDesktop(string path) =>
            SamePath(path, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)) ||
            SamePath(path, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

        /// <summary>A place everything else of the player's lies in too (the Desktop, Documents, Downloads, the user's
        /// folder, a drive's top): the replays' three folders get a folder of their own there.</summary>
        public static bool IsSharedPlace(string path)
        {
            string full = Path.GetFullPath(path), profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return full == Path.GetPathRoot(full) || IsDesktop(full) || SamePath(full, profile) ||
                   SamePath(full, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)) ||
                   (profile.Length > 0 && SamePath(full, Path.Combine(profile, "Downloads")));
        }

        private static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            char[] ends = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            try
            {
                return string.Equals(Path.GetFullPath(a).TrimEnd(ends), Path.GetFullPath(b).TrimEnd(ends),
                                     StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; } // a path Windows can't read is no known folder
        }

        /// <summary>Move a file whole: to another drive it is copied (<see cref="CopyFile"/>), and the original goes
        /// last.</summary>
        private static void MoveFile(string path, string to)
        {
            if (string.Equals(Path.GetPathRoot(path), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase))
            {
                File.Move(path, to);
                return;
            }
            CopyFile(path, to);
            File.Delete(path);
        }

        /// <summary>Copy a file whole: under another name first, so that a copy cut off half way never passes for the game.</summary>
        public static void CopyFile(string path, string to)
        {
            string copy = to + ".moving";
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) // fails while it is being recorded
                File.Copy(path, copy, true);
            using (var file = new FileStream(copy, FileMode.Open, FileAccess.Write)) file.Flush(true);
            File.Move(copy, to);
        }

        private static int MoveGames(string from, string to)
        {
            int stuck = 0;
            try
            {
                Directory.CreateDirectory(to);
                if (!Directory.Exists(from)) return 0;
                bool catalog = !File.Exists(Path.Combine(to, RowsFile));
                int moved = 0;
                foreach (string path in Directory.GetFiles(from))
                {
                    string name = Path.GetFileName(path);
                    if (!RecordingName.IsMatch(name) && !(catalog && name.StartsWith(".catalog.")) &&
                        name != ReplaysUi.FromImportedFile) continue;
                    string dst = Path.Combine(to, name);
                    if (File.Exists(dst)) continue;
                    // A file in use or without access stays for the next open; the others still move.
                    try { MoveFile(path, dst); moved++; }
                    catch (Exception e)
                    {
                        if (++stuck <= 3) Plugin.Log.LogWarning($"Replays: can't move {name} yet: {e.Message}");
                    }
                }
                if (stuck > 0) Plugin.Log.LogWarning($"Replays: {stuck} files stay in {from} for now, they can't move to {to}");
                if (moved > 0) Plugin.Log.LogInfo($"Replays: moved {moved} files from {from} to {to}");
            }
            catch (Exception e)
            {
                stuck++;
                Plugin.Log.LogWarning($"Replays: can't move the games from {from} to {to}: {e.Message}");
            }
            return stuck;
        }

        /// <summary>A game's recording in folder (compressed or not), or null.</summary>
        public static string RecordingIn(string folder, string id)
        {
            if (string.IsNullOrEmpty(folder)) return null;
            foreach (string suffix in new[] { ".jsonl.gz", ".jsonl" })
            {
                string path = Path.Combine(folder, id + suffix);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        /// <summary>A listed game's recording, or null. A recent one can be in the default folder too.</summary>
        public static string RecordingOf(View view, string id)
        {
            if (view != Recent) return RecordingIn(FolderOf(view), id);
            foreach (string folder in PacketRecorder.Folders())
            {
                string path = RecordingIn(folder, id);
                if (path != null) return path;
            }
            return null;
        }

        /// <summary>Re-read which games are saved and which are recent (after a save, an unsave, a scan).</summary>
        public static void RefreshIds()
        {
            SavedIds.Clear();
            if (HasSavedDir)
            {
                try
                {
                    foreach (string path in Directory.GetFiles(SavedDir, "*.jsonl*"))
                    {
                        string name = Path.GetFileName(path);
                        if (name.EndsWith(".jsonl.gz")) SavedIds.Add(name.Substring(0, name.Length - 9));
                        else if (name.EndsWith(".jsonl")) SavedIds.Add(name.Substring(0, name.Length - 6));
                    }
                }
                catch (Exception e) { Plugin.Log.LogWarning("Replays: can't list the saved folder: " + e.Message); }
            }
            RecentIds.Clear();
            try
            {
                string rows = Path.Combine(Plugin.Recordings, RowsFile);
                if (File.Exists(rows))
                    foreach (string line in File.ReadAllLines(rows))
                    {
                        int bar = line.IndexOf('|');
                        if (bar > 0 && !line.Contains("_seed")) RecentIds.Add(line.Substring(0, bar));
                    }
            }
            catch (Exception e) { Plugin.Log.LogWarning("Replays: can't read the recent rows: " + e.Message); }
        }

        public static void Close() => _open = false;

        /// <summary>The client is free for a replay: in Battlegrounds' menus, with no game and no search for one. Asked at
        /// the Watch and again when the replay is loaded, seconds later: by then the player may be in the queue or in a
        /// match of their own, which joining the replay would cost them. The connection is asked for as the client's own
        /// join does (Network.GotoGameServer).</summary>
        public static bool CanJoin()
        {
            var mode = SceneMgr.Get().GetMode();
            return BattleNet.IsConnected() && !GameMgr.Get().IsFindingGame()
                   && (mode == SceneMgr.Mode.BACON || mode == SceneMgr.Mode.BACON_COLLECTION)
                   && global::Network.Get().GetGameServerConnectionState() == Blizzard.T5.Network.ConnectionStatus.Disconnected;
        }

        public static void Watch(string id)
        {
            if (_watchId != null) return;
            if (!CanJoin())
            {
                Fail("library.cantStart");
                return;
            }
            ReplayServerProcess.EnsureRunning();
            _watchId = id;
            _watchStartedAt = Time.unscaledTime;
            _nextPoll = 0f;
            LastError = null;
        }

        private static Action _afterScan;

        /// <summary>Do it when no scan is running (at once, if none is).</summary>
        public static void AfterScan(Action action)
        {
            if (ReplayServerProcess.Scanning) _afterScan += action;
            else action();
        }

        /// <summary>Per frame from Plugin.Update.</summary>
        public static void Update()
        {
            float now = Time.unscaledTime;
            if (ReplayServerProcess.TakeScanDone() && _open)
            {
                LoadRows();
                AfterScan(ReplaysUi.SaveHighlighted);
            }
            if (_afterScan != null && !ReplayServerProcess.Scanning)
            {
                var action = _afterScan;
                _afterScan = null;
                action();
            }
            if (_watchId != null && now >= _nextPoll)
            {
                string gone = ReplayServerProcess.WhyGone();
                if (gone != null)
                {
                    _watchId = null;
                    Fail("library.failed", gone);
                    ReplayServerProcess.Stop("it had ended");
                }
                else if (now - _watchStartedAt > LoadWaitSeconds)
                {
                    _watchId = null;
                    Fail("library.tooLong");
                    ReplayServerProcess.Stop("the replay took too long to load");
                }
                else
                {
                    // Repeated until the answer is "ready": the first ones go out while the server is starting
                    // (no answer), and a load already under way or done is a no-op on the server.
                    _nextPoll = now + PollSeconds;
                    ReplayControl.SendSilent("load " + _watchId);
                }
            }
        }

        /// <summary>A view's folder (null: none yet).</summary>
        public static string FolderOf(View view) =>
            view == Saved ? (HasSavedDir ? SavedDir : null) : view == Imported ? ImportedDir : Plugin.Recordings;

        /// <summary>The rows file of a view's folder (null: none).</summary>
        public static string RowsPath(View view)
        {
            string folder = FolderOf(view);
            return folder != null ? Path.Combine(folder, RowsFile) : null;
        }

        /// <summary>A game saved or unsaved: its row goes into (or out of) the saved folder's rows file at once, so
        /// the Saved view is right the moment the star is clicked; the catalog scan (which decodes nothing for a
        /// copy it already knows) writes the same rows later.</summary>
        public static void SetSavedRow(string id, bool saved)
        {
            if (!saved) { SetRow(Saved, id, null); return; }
            string row = RowOf(Recent, id) ?? RowOf(Imported, id);
            if (row == null) { Plugin.Log.LogWarning("Replays: no row to copy for " + id); return; }
            SetRow(Saved, id, row);
        }

        /// <summary>A game's row in a view's rows file, or null.</summary>
        private static string RowOf(View view, string id)
        {
            foreach (string line in (view.RowsText ?? "").Split('\n'))
                if (line.StartsWith(id + "|")) return line.TrimEnd('\r');
            return null;
        }

        /// <summary>A game's row put into (row) or taken out of (null) a view's rows file, then the rows re-read.</summary>
        public static void SetRow(View view, string id, string row)
        {
            string path = RowsPath(view);
            if (path == null) return;
            try
            {
                var lines = new List<string>();
                if (File.Exists(path))
                    foreach (string line in File.ReadAllText(path).Split('\n'))
                        if (line.Trim().Length > 0 && !line.StartsWith(id + "|")) lines.Add(line.TrimEnd('\r'));
                if (row != null) lines.Add(row);
                lines.Sort((a, b) => string.CompareOrdinal(b, a)); // newest first, as the catalog writes them
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, string.Join("\n", lines.ToArray()));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Replays: can't update the {view.Name} rows: {e.Message}"); }
            LoadRows();
        }

        /// <summary>The games already saved for their highlights (ids), or null if that can't be read now. Each is saved only
        /// once, so one the player has unstarred stays so. The scan reads the list too: a highlighted game not on it is never
        /// deleted as old. It lies outside the player's folder, which can be changed or unplugged.</summary>
        public static HashSet<string> HighlightsSaved()
        {
            try
            {
                return new HashSet<string>(File.Exists(Plugin.HighlightsSaved) ? File.ReadAllLines(Plugin.HighlightsSaved) : new string[0]);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Replays: can't read which highlighted games were saved: " + e.Message);
                return null;
            }
        }

        /// <summary>saved false: a new highlight, made in the replay, counts anew, whatever became of the game before.</summary>
        public static void SetHighlightsSaved(string id, bool saved = true)
        {
            try
            {
                var ids = HighlightsSaved();
                if (ids == null || ids.Contains(id) == saved) return;
                Directory.CreateDirectory(Plugin.DataDir);
                if (saved)
                {
                    File.AppendAllText(Plugin.HighlightsSaved, "\n" + id + "\n"); // a line cut off by a crash spoils only itself
                    return;
                }
                ids.Remove(id);
                string tmp = Plugin.HighlightsSaved + ".tmp";
                File.WriteAllLines(tmp, ids);
                File.Replace(tmp, Plugin.HighlightsSaved, null);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Replays: can't note that {id} was saved: {e.Message}"); }
        }

        /// <summary>Every view's rows file: one game per line, newest first,
        /// id|start|hero|place|turns|minutes|rating|change|board|hero powers|trinkets|hand|hero power quest|icon tags|highlights (board, hand: card:attack:health:golden[:keywords];
        /// lists comma-separated; see hsserver.catalog.row). Public: the saved view's file is also written by the page.</summary>
        public static void LoadRows()
        {
            RefreshIds();
            foreach (var view in Views) LoadRows(view);
        }

        /// <summary>The recent rows with those of the default folder, which takes the games while the recordings folder can't
        /// be written to, put in by date. Only games still there: that folder's rows can be older than its last move.</summary>
        private static string WithFallbackRows(string text)
        {
            var folders = PacketRecorder.Folders();
            string path = folders.Length > 1 ? Path.Combine(folders[1], RowsFile) : null;
            if (path == null || !File.Exists(path)) return text;
            var rows = new List<string>(text.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
            var ids = new HashSet<string>();
            foreach (string row in rows) ids.Add(row.Split('|')[0]);
            int own = rows.Count;
            foreach (string row in File.ReadAllText(path).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string id = row.Split('|')[0];
                if (RecordingOf(Recent, id) == null || !ids.Add(id)) continue;
                int at = rows.FindIndex(r => string.CompareOrdinal(r, row) < 0);
                rows.Insert(at < 0 ? rows.Count : at, row);
            }
            return rows.Count == own ? text : string.Join("\n", rows.ToArray());
        }

        private static void LoadRows(View view)
        {
            string path = RowsPath(view);
            string text;
            try
            {
                text = path != null && File.Exists(path) ? File.ReadAllText(path) : "";
                if (view == Recent) text = Welcome.WithExample(WithFallbackRows(text));
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Replays: can't read {path}: {e.Message}");
                return;
            }
            // Unchanged rows (every open, and its scan, re-read the file) keep the page's built rows.
            if (view.Loaded && text == view.RowsText) return;
            view.RowsText = text;
            var entries = view.Entries;
            entries.Clear();
            foreach (string line in text.Split('\n'))
            {
                string[] f = line.TrimEnd('\r').Split('|');
                if (f.Length < 8) continue;
                var entry = new Entry
                {
                    Id = f[0], Start = f[1], Hero = f[2],
                    Place = ParseInt(f[3]) ?? 0, Turns = ParseInt(f[4]) ?? 0, Minutes = ParseInt(f[5]) ?? 0,
                    Rating = ParseInt(f[6]), Change = ParseInt(f[7]),
                };
                if (f.Length > 8) ParseCards(f[8], entry.Board);
                if (f.Length > 9) entry.HeroPowers.AddRange(f[9].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
                if (f.Length > 10) entry.Trinkets.AddRange(f[10].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
                if (f.Length > 11) ParseCards(f[11], entry.Hand);
                if (f.Length > 12) entry.HpQuest.AddRange(f[12].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries));
                if (f.Length > 13) ParseTags(f[13], entry.IconTags);
                if (f.Length > 14) entry.Highlights = ParseInt(f[14]) ?? 0;
                entries.Add(entry);
            }
            view.Loaded = true;
            view.Version++;
        }

        /// <summary>slot:tag=value;tag=value, comma-separated (see hsserver.catalog.row).</summary>
        private static void ParseTags(string field, Dictionary<string, List<KeyValuePair<int, int>>> into)
        {
            foreach (string item in field.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = item.IndexOf(':');
                if (colon <= 0) continue;
                var pairs = new List<KeyValuePair<int, int>>();
                foreach (string pair in item.Substring(colon + 1).Split(';'))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    int? tag = ParseInt(pair.Substring(0, eq)), value = ParseInt(pair.Substring(eq + 1));
                    if (tag.HasValue && value.HasValue) pairs.Add(new KeyValuePair<int, int>(tag.Value, value.Value));
                }
                if (pairs.Count > 0) into[item.Substring(0, colon)] = pairs;
            }
        }

        private static void ParseCards(string field, List<Minion> cards)
        {
            foreach (string m in field.Split(','))
            {
                string[] p = m.Split(':');
                if (p.Length < 4) continue;
                cards.Add(new Minion
                {
                    Card = p[0], Attack = ParseInt(p[1]) ?? 0, Health = ParseInt(p[2]) ?? 0, Golden = p[3] == "1",
                    Keywords = p.Length > 4 ? p[4] : "",
                });
            }
        }

        /// <summary>"library=&lt;idle|loading|ready|error&gt;;id=&lt;id&gt;;[error=&lt;text&gt;;]".</summary>
        public static void OnLibraryStatus(string reply)
        {
            if (_watchId == null) return;
            var head = Fields(reply, out _);
            head.TryGetValue("library", out string state);
            head.TryGetValue("id", out string id);
            if (id != _watchId) return;
            if (state == "error")
            {
                _watchId = null;
                head.TryGetValue("error", out string error);
                head.TryGetValue("code", out string code);
                head.TryGetValue("detail", out string detail);
                string key = "library.error." + code;
                if (!string.IsNullOrEmpty(code) && Strings.Has(key)) Fail(key, detail);
                else Fail("library.failed", error);
                ReplayServerProcess.Stop("the replay failed to load");
            }
            else if (state == "ready")
            {
                _watchId = null;
                if (!CanJoin())
                {
                    Plugin.Log.LogInfo($"Replays: {id} is ready, but the player has gone on to something else: not joining");
                    Fail("library.dropped");
                    ReplayServerProcess.Stop("the watch was dropped");
                    return;
                }
                Plugin.Log.LogInfo($"Replays: {id} is ready, joining");
                PlayingId = id;
                LocalServer.RequestWatch();
                GameMgr.Get().FindGame(GameType.GT_BATTLEGROUNDS, FormatType.FT_WILD, BgSoloMission);
            }
        }

        /// <summary>A failure shown in the game's status line (key: a catalog key; the log keeps the English).</summary>
        private static void Fail(string key, params object[] args)
        {
            LastError = Strings.En(key, args);
            Plugin.Log.LogWarning(LastError);
            try { UIStatus.Get()?.AddError(Strings.F(key, args)); } catch (Exception e) { Plugin.Log.LogWarning("UIStatus: " + e.Message); }
        }

        private static Dictionary<string, string> Fields(string reply, out string rest)
        {
            var d = new Dictionary<string, string>();
            rest = reply;
            while (true)
            {
                int semi = rest.IndexOf(';'), eq = rest.IndexOf('=');
                if (semi < 0 || eq < 0 || eq > semi) break;
                d[rest.Substring(0, eq)] = rest.Substring(eq + 1, semi - eq - 1);
                rest = rest.Substring(semi + 1);
            }
            return d;
        }

        private static int? ParseInt(string s) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : (int?)null;
    }
}
