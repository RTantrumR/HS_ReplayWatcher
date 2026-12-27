using HsPuzzleBridge.Localization;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>How far the welcome guide has come: Show, the pointer in the lobby and then the steps on the page; PageOnly,
    /// the pointer is over (Replays clicked, or its OK) and the steps are still to come; Done.</summary>
    internal enum WelcomeGuide { Show, PageOnly, Done }

    /// <summary>
    /// The welcome guide's memory and its example game; ReplaysUi.Welcome.cs draws it (the pointer to the Replays button, the
    /// steps on the page).
    ///
    /// It is for a new player only: the plugin's first run looks whether the PC has a config or any file of ours, and that
    /// answer is the config entry's default (Welcome.Guide), so an update never brings it up and Show in the config does.
    ///
    /// A new player has no recorded game yet, so the page shows an example: their own latest Battlegrounds game out of
    /// Hearthstone's Power.log, made in the background by hsserver.example from the moment the lobby is there. It has a
    /// folder of its own and is only ever a row of the empty Recent list: no scan counts, trims or saves it, and it goes, file
    /// and all, when the first recorded game is listed (or by its bin). It can be watched. Without such a game (no log, no
    /// Python) a made-up row stands in while the guide runs, which is only that row's text.
    ///
    /// Nothing here may cost the player the page: an error ends the guide until the next start (<see cref="GiveUp"/>).
    /// </summary>
    internal static class Welcome
    {
        private const float WaitSeconds = 5f; // how long the page waits for the example before the made-up one stands in
        private const string RowsFile = ".catalog.txt";
        private const string MadeUpId = "example";
        // id|start|hero|place|turns|minutes|rating|change|board|hero powers|trinkets|hand (ReplayLibrary.LoadRows).
        private const string MadeUpRow = MadeUpId + "|{0}|TB_BaconShop_HERO_41|2|13|27|||" +
            "TB_BaconUps_085:52:49:1,BGS_008:38:41:0:R,BG25_354:14:22:0:T,BG_LOE_077:9:18:0,BGS_018:31:36:0,BGS_012:17:24:0,BG31_999:46:33:0" +
            "|TB_BaconShop_HP_046||";

        private static ConfigEntry<WelcomeGuide> _guide;
        private static bool _off; // something went wrong, or the config can't be written
        private static bool _tried, _opened, _firstRows, _madeUp, _nothingRecorded;
        private static float _waitUntil;
        private static string _shownId; // the example's row in Recent, null: none
        private static string _madeUpAt; // the date on the made-up row
        private static Process _process;
        private static volatile bool _exited;

        public static WelcomeGuide Guide => _off || _guide == null ? WelcomeGuide.Done : _guide.Value;
        public static string ExampleDir => Path.Combine(Plugin.DataDir, "Example");
        public static bool Preparing => _process != null;

        // ------------------------------------------------------------------ once

        /// <summary>Before any other entry is bound: that is what makes the config file.</summary>
        public static void Bind(ConfigFile config) =>
            _guide = config.Bind("Welcome", "Guide", IsNewPlayer(config.ConfigFilePath, Plugin.DataDir) ? WelcomeGuide.Show : WelcomeGuide.Done,
                "The short guide after installing. Show: a pointer to the Replays button in the Battlegrounds lobby, then the steps on " +
                "the Replays page. PageOnly: only the steps, at the page's next opening. Done: neither. Show brings it back at the next start.");

        /// <summary>The setup makes folders under %LOCALAPPDATA% but no files, and an uninstall leaves both the config and the
        /// player's games. In doubt, not new: a guide too few is no harm.</summary>
        public static bool IsNewPlayer(string config, string data)
        {
            try
            {
                return !File.Exists(config) &&
                       !(Directory.Exists(data) && Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Any());
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Welcome guide: can't tell a new install: " + e.Message);
                return false;
            }
        }

        public static void Set(WelcomeGuide to)
        {
            if (Guide == to || Guide == WelcomeGuide.Done) return;
            Plugin.Log.LogInfo("Welcome guide: " + to);
            try { _guide.Value = to; }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Welcome guide: the config can't be written: " + e.Message);
                _off = to == WelcomeGuide.Done;
            }
            if (to != WelcomeGuide.Done || !_madeUp) return;
            _madeUp = false;
            ReplayLibrary.LoadRows(); // the made-up row goes; the player's own game, if it was found by now, takes its place
        }

        public static void GiveUp(Exception e)
        {
            Plugin.Log.LogWarning("Welcome guide: off until the next start: " + e);
            _off = true;
            Stop();
            if (!_madeUp) return;
            _madeUp = false;
            ReplayLibrary.LoadRows();
        }

        // ------------------------------------------------------------------ the example

        /// <summary>The lobby is there for the first time: the example is made now, so that it is ready when the page opens.</summary>
        public static void PrepareInLobby()
        {
            if (_tried) return;
            if (HasRecordings()) _tried = true; // the player's own row will do
            else Prepare();
        }

        /// <summary>The page is about to open.</summary>
        public static void PageOpens()
        {
            if (Guide == WelcomeGuide.Done) return;
            Set(WelcomeGuide.PageOnly);
            PrepareInLobby();
            _madeUp = false; // looked for anew each time
            _opened = _firstRows = true;
            _waitUntil = Time.unscaledTime + WaitSeconds;
        }

        private static void Prepare()
        {
            _tried = true;
            if (OwnRow() != null) return;
            string logs = Path.Combine(Paths.GameRootPath, "Logs");
            if (!Directory.Exists(logs)) return;
            var info = new ProcessStartInfo
            {
                FileName = Plugin.Python,
                // -I as for an import: nothing in the logs' folder is ever taken for a Python module.
                Arguments = (Plugin.PythonExe.Value.Length == 0 ? "-I " : "") +
                            $"-m hsserver.example --logs {ReplayServerProcess.Quote(logs)} --into {ReplayServerProcess.Quote(ExampleDir)}",
                WorkingDirectory = Plugin.Server,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            _exited = false;
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, __) => { };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) Plugin.Log.LogDebug("Example: " + e.Data); };
            process.Exited += (_, __) => { if (process == _process) _exited = true; };
            try
            {
                _process = process;
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Welcome guide: no example game ({info.FileName}): {e.Message}");
                _process = null;
            }
        }

        private static void Stop()
        {
            if (_process == null) return;
            try { if (!_process.HasExited) _process.Kill(); }
            catch (Exception e) { Plugin.Log.LogDebug("Welcome guide: " + e.Message); }
            _process = null;
        }

        /// <summary>Per frame while there is something to wait for.</summary>
        public static void Update(bool pageShown)
        {
            if (_process != null && _exited)
            {
                _process.Dispose();
                _process = null;
                Plugin.Log.LogInfo("Welcome guide: " + (OwnRow() != null ? "the example game is ready" : "no game for an example in the logs"));
                if (pageShown) ReplayLibrary.LoadRows();
            }
            else if (_process != null && SceneMgr.Get()?.GetMode() == SceneMgr.Mode.GAMEPLAY)
            {
                Stop(); // the match comes first
                _tried = false;
            }
            if (_opened && pageShown && Time.unscaledTime >= _waitUntil)
            {
                _opened = false;
                if (_shownId == null) ReplayLibrary.LoadRows();
            }
        }

        /// <summary>From ReplayLibrary.LoadRows: the recent rows, or the example's while there are none.</summary>
        public static string WithExample(string rows)
        {
            try { return rows + Example(rows.Trim().Length > 0); }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Welcome guide: no example game: " + e.Message);
                _shownId = null;
                return rows;
            }
        }

        private static string Example(bool recorded)
        {
            _shownId = null;
            _nothingRecorded = !recorded && !HasRecordings();
            if (recorded)
            {
                _madeUp = false;
                RemoveExample();
                return null;
            }
            bool guide = Guide != WelcomeGuide.Done;
            // Games recorded before the page's first opening aren't listed until the scan has read them.
            bool first = _firstRows;
            _firstRows = false;
            if (guide && (first || ReplayServerProcess.Scanning) && !_nothingRecorded) return null;
            string row = _madeUp ? null : OwnRow();
            if (row == null && guide && (_madeUp || !Preparing || Time.unscaledTime >= _waitUntil))
            {
                // One time for as long as it stands in: another one would have the page make the list anew, under the guide's step.
                if (!_madeUp) _madeUpAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                _madeUp = true;
                row = string.Format(MadeUpRow, _madeUpAt);
            }
            if (row != null) _shownId = row.Substring(0, row.IndexOf('|'));
            return row;
        }

        /// <summary>The row of the player's own game, or null.</summary>
        private static string OwnRow()
        {
            string path = Path.Combine(ExampleDir, RowsFile);
            if (Preparing || !File.Exists(path)) return null;
            string row = File.ReadAllText(path).Split('\n')[0].TrimEnd('\r');
            int bar = row.IndexOf('|');
            return bar > 0 && ReplayLibrary.RecordingIn(ExampleDir, row.Substring(0, bar)) != null ? row : null;
        }

        private static bool HasRecordings() =>
            PacketRecorder.Folders().Any(f => Directory.Exists(f) && Directory.EnumerateFiles(f, "*.jsonl*").Any());

        public static bool IsExample(ReplayLibrary.View view, string id) => view == ReplayLibrary.Recent && id == _shownId;
        public static bool IsMadeUp(ReplayLibrary.View view, string id) => IsExample(view, id) && _madeUp;
        public static bool ShowsOwn => _shownId != null && !_madeUp;

        /// <summary>The star on the example: it says what stars are for. True: the click is dealt with.</summary>
        public static bool TakesStar(string id)
        {
            if (!IsExample(ReplayLibrary.Current, id)) return false;
            UIStatus.Get()?.AddInfo(Strings.T("welcome.example.star"));
            return true;
        }

        /// <summary>The replay server's argument for the example's folder, while there is one.</summary>
        public static string ServerArgument => Directory.Exists(ExampleDir) ? $"--example {ReplayServerProcess.Quote(ExampleDir)} " : "";

        public static void RemoveExample()
        {
            if (!Directory.Exists(ExampleDir)) return;
            Stop();
            try
            {
                Directory.Delete(ExampleDir, true);
                Plugin.Log.LogInfo("Welcome guide: the example game is gone");
            }
            catch (Exception e) { Plugin.Log.LogDebug("Welcome guide: the example stays for now: " + e.Message); }
        }

        /// <summary>The line above the recent list while it has no recorded game; null: the list's size, as always.</summary>
        public static string Caption(ReplayLibrary.View view)
        {
            if (view != ReplayLibrary.Recent) return null;
            if (_shownId != null) return Strings.T(_madeUp ? "welcome.example.madeUp" : "welcome.example.own");
            if (view.Entries.Count > 0) return null;
            if (Guide != WelcomeGuide.Done && Preparing) return Strings.T("welcome.example.looking");
            return _nothingRecorded && view.Loaded ? Strings.T("page.empty.recent") : null;
        }
    }
}
