using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using BepInEx;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Runs the replay server (tools/replay_server.py, library mode) for the Replays page's Watch, and the
    /// catalog scan (python -m hsserver.catalog) that keeps the page's rows current.
    ///
    /// The server runs only for a replay: started by Watch, stopped when the replay is over (or the watch fails or
    /// is cancelled), when the player leaves Battlegrounds for another mode, and when HS quits, so looking at the
    /// page never leaves a server behind. It also gets HS's process id and exits by itself if HS dies. If something
    /// already listens on the game-server port (a server started by hand), that one is used and left alone.
    /// Output goes to BepInEx/replay_server.log.
    /// </summary>
    internal static class ReplayServerProcess
    {
        private static Process _process;
        private static StreamWriter _log;
        private static string _startError; // why the last start failed
        private static bool _sceneHooked;

        public static bool Running => _process != null && !_process.HasExited;

        private static Process _scan;
        private static volatile bool _scanDone;
        private static bool _scanAgain;
        private static readonly Queue<string> ScanTail = new Queue<string>(); // the scan's last messages, for a failure

        /// <summary>A path as one argument of a command line. A backslash before the closing quote would escape it (a folder
        /// set as "D:\Replays\"), and with it every argument after: those at the end are doubled.</summary>
        public static string Quote(string path) =>
            "\"" + path + new string('\\', path.Length - path.TrimEnd('\\').Length) + "\"";

        /// <summary>The recordings folder and, as an option, the default one, which takes the games while that can't be
        /// written to (<see cref="PacketRecorder.Folders"/>).</summary>
        private static string RecentFolders(string option)
        {
            var folders = PacketRecorder.Folders();
            return option + Quote(folders[0]) + (folders.Length > 1 ? $" --fallback {Quote(folders[1])}" : "");
        }

        /// <summary>Catalog the recordings folder in the background (new recordings take a couple of seconds each;
        /// known ones come from the cache): writes recordings/.catalog.txt, then exits. See TakeScanDone. A scan
        /// asked for while one runs follows it (that one may have listed the folders before the change).</summary>
        public static void ScanCatalog()
        {
            if (_scan != null && !_scan.HasExited) { _scanAgain = true; return; }
            _scanAgain = false;
            var info = new ProcessStartInfo
            {
                FileName = Plugin.Python,
                Arguments = $"-m hsserver.catalog {RecentFolders("")} --keep {Plugin.KeepGames.Value} --starred {Quote(Plugin.HighlightsSaved)}" +
                            (ReplayLibrary.HasSavedDir ? $" --saved {Quote(ReplayLibrary.SavedDir)}" : "") +
                            $" --logs {Quote(ReplayLibrary.ImportedDir)}",
                WorkingDirectory = Plugin.Server,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            try
            {
                _scan?.Dispose();
                _scan = new Process { StartInfo = info, EnableRaisingEvents = true };
                lock (ScanTail) ScanTail.Clear();
                _scan.OutputDataReceived += (_, __) => { };
                _scan.ErrorDataReceived += (_, e) => OnScanMessage(e.Data);
                _scan.Exited += (_, __) => _scanDone = true;
                _scan.Start();
                _scan.BeginOutputReadLine();
                _scan.BeginErrorReadLine();
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Catalog scan failed to start ({info.FileName}): {e.Message}");
                _scan = null;
            }
        }

        private static void OnScanMessage(string line)
        {
            if (line == null) return;
            lock (ScanTail)
            {
                ScanTail.Enqueue(line);
                if (ScanTail.Count > 15) ScanTail.Dequeue();
            }
            if (line.Contains("skipping") || line.Contains("could not")) Plugin.Log.LogWarning("Catalog scan: " + line);
            else if (line.Contains("catalog listed ")) Plugin.Log.LogInfo("Catalog scan: " + line); // how many games, what isn't listed
        }

        /// <summary>A scan that failed (or a Python that never got to run it) wrote no rows: say so, with its last words.</summary>
        private static void LogScanFailure()
        {
            try
            {
                if (_scan == null || !_scan.HasExited) return; // another one was started meanwhile: never wait for it here
                _scan.WaitForExit(); // it has exited: this waits for its last messages
                if (_scan.ExitCode == 0) return;
                lock (ScanTail)
                    Plugin.Log.LogError($"Catalog scan failed: {_scan.StartInfo.FileName} exited with code {_scan.ExitCode} (0x{_scan.ExitCode:X8})" +
                                        (ScanTail.Count > 0 ? ", its last messages:\n" + string.Join("\n", ScanTail) : ", without a message"));
            }
            catch (Exception e) { Plugin.Log.LogWarning("Catalog scan result: " + e.Message); }
        }

        /// <summary>A scan runs, or follows the one that just ended.</summary>
        public static bool Scanning => _scanAgain || (_scan != null && !_scan.HasExited);

        /// <summary>Give a running scan time to finish (it gzips and deletes in the folders it was started on).</summary>
        public static void WaitForScan(int ms)
        {
            try { if (_scan != null && !_scan.HasExited) _scan.WaitForExit(ms); }
            catch (Exception e) { Plugin.Log.LogWarning("Catalog scan wait: " + e.Message); }
        }

        /// <summary>True once after a catalog scan finished (the rows file is current).</summary>
        public static bool TakeScanDone()
        {
            if (!_scanDone) return false;
            _scanDone = false;
            LogScanFailure();
            if (_scanAgain) ScanCatalog();
            return true;
        }

        /// <summary>Start the server unless it (or another one on the same port) is already up.</summary>
        public static void EnsureRunning()
        {
            HookScenes();
            _startError = null;
            if (Running) return;
            if (PortInUse(Plugin.LocalServerPort.Value))
            {
                Plugin.Log.LogInfo($"Replay server: port {Plugin.LocalServerPort.Value} already in use, using that server");
                _process?.Dispose(); // one of ours that ended before
                _process = null;
                return;
            }
            string dir = Plugin.Server;
            var info = new ProcessStartInfo
            {
                FileName = Plugin.Python,
                Arguments = $"{Quote(Path.Combine(dir, "tools", "replay_server.py"))} " +
                            $"{RecentFolders("--recordings ")} " +
                            (ReplayLibrary.HasSavedDir ? $"--saved {Quote(ReplayLibrary.SavedDir)} " : "") +
                            $"--logs {Quote(ReplayLibrary.ImportedDir)} " + Welcome.ServerArgument +
                            $"--port {Plugin.LocalServerPort.Value} --control-port {Plugin.ControlPort.Value} " +
                            $"--parent-pid {Process.GetCurrentProcess().Id}",
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            try
            {
                CloseLog(); // a server that ended by itself left it open
                _log = new StreamWriter(LogPath, false) { AutoFlush = true };
                _process = new Process { StartInfo = info, EnableRaisingEvents = true };
                _process.OutputDataReceived += (_, e) => WriteLog(e.Data);
                _process.ErrorDataReceived += (_, e) => WriteLog(e.Data);
                _process.Exited += (_, __) => Plugin.Log.LogInfo("Replay server exited");
                _process.Start();
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
                Plugin.Log.LogInfo($"Replay server started (pid {_process.Id}): {info.FileName} {info.Arguments}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError($"Replay server failed to start ({info.FileName}): {e.Message}");
                // Windows' own text alone: Mono puts the whole command line before it, and a buffer of zeros behind it.
                string text = e is Win32Exception w ? new Win32Exception(w.NativeErrorCode).Message.Split('\r', '\0')[0] : e.Message;
                _startError = Path.GetFileName(info.FileName) + ": " + text;
                _process = null;
                CloseLog();
            }
        }

        private static string LogPath => Path.Combine(Paths.BepInExRootPath, "replay_server.log");

        /// <summary>Why the server we started isn't there (it couldn't start, or has ended), for the player; null while it
        /// runs, and for a server started by hand. The log gets the exit code and the server's last messages.</summary>
        public static string WhyGone()
        {
            if (_startError != null || _process == null || !_process.HasExited) return _startError;
            var ended = _process;
            // Its last messages may still be on the way. Not longer: a process it started itself could keep the pipes open.
            Task.Run(() => ended.WaitForExit()).Wait(500);
            CloseLog();
            string[] lines = new string[0];
            try { lines = File.ReadAllLines(LogPath); }
            catch (Exception e) { Plugin.Log.LogWarning("Replay server log: " + e.Message); }
            Plugin.Log.LogError($"Replay server ended by itself: {ended.StartInfo.FileName} exited with code {ended.ExitCode} (0x{ended.ExitCode:X8})" +
                                (lines.Length > 0 ? ", its last messages:\n" + string.Join("\n", lines.Skip(lines.Length - 15)) : ", without a message"));
            return $"{Path.GetFileName(ended.StartInfo.FileName)}: exit code {ended.ExitCode}";
        }

        public static void Stop(string why)
        {
            if (_process == null) return;
            try
            {
                if (!_process.HasExited)
                {
                    // A venv's python.exe is a launcher that runs the real interpreter as its child: end the tree.
                    using (var kill = Process.Start(new ProcessStartInfo("taskkill", $"/PID {_process.Id} /T /F")
                           { UseShellExecute = false, CreateNoWindow = true }))
                        kill?.WaitForExit(3000);
                    if (!_process.HasExited) _process.Kill();
                    Plugin.Log.LogInfo($"Replay server stopped ({why})");
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("Replay server stop: " + e.Message); }
            _process.Dispose();
            _process = null;
            CloseLog();
        }

        private static void CloseLog()
        {
            lock (typeof(ReplayServerProcess)) { _log?.Dispose(); _log = null; }
        }

        private static void WriteLog(string line)
        {
            if (line == null) return;
            lock (typeof(ReplayServerProcess)) { _log?.WriteLine(line); }
        }

        private static bool PortInUse(int port)
        {
            try
            {
                var probe = new TcpListener(IPAddress.Loopback, port);
                probe.Start();
                probe.Stop();
                return false;
            }
            catch (SocketException) { return true; }
        }

        /// <summary>Stop on leaving Battlegrounds: the lobby (BACON) going to anything but a game or the BG collection.</summary>
        private static void HookScenes()
        {
            if (_sceneHooked || SceneMgr.Get() == null) return;
            SceneMgr.Get().RegisterScenePreUnloadEvent(OnScenePreUnload);
            _sceneHooked = true;
        }

        private static void OnScenePreUnload(SceneMgr.Mode prevMode, PegasusScene prevScene, object userData)
        {
            var next = SceneMgr.Get().GetMode();
            if (prevMode == SceneMgr.Mode.BACON && next != SceneMgr.Mode.GAMEPLAY && next != SceneMgr.Mode.BACON &&
                next != SceneMgr.Mode.BACON_COLLECTION)
                Stop($"left Battlegrounds for {next}");
        }
    }
}
