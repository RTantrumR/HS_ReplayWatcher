using HsPuzzleBridge.Localization;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// "I just made a very cool turn": in the player's own Battlegrounds match, or watching a replay, holding
    /// Recorder.HighlightKey marks the turn as a highlight in the recording, and holding it again in the same turn takes that
    /// back. A tap does nothing, nor does the key while the player is typing, in a spectated game or another mode.
    ///
    /// Written as {"kind":"note","text":"highlight TURN"} or "unhighlight TURN": the last one of a turn counts
    /// (hsserver.recording.highlights). The turn has to come from here: the server sends a whole fight and the next turn at
    /// once, while the player is still watching the fight. In a replay the server writes the note
    /// (<see cref="ReplayTimeline.ToggleHighlight"/>), as it has the recording.
    /// The replay shows the turns on its bar, the Replays page counts them and saves the game (ReplaysUi.SaveHighlighted).
    ///
    /// This runs in real matches: a frame costs one look at the key, and only a press goes further.
    /// </summary>
    internal static class HighlightNote
    {
        private static readonly Regex Line = new Regex("\"kind\":\"note\",\"text\":\"(un)?highlight ([0-9]+)\"}$");

        /// <summary>The replay is being moved: the turn on the screen isn't the one it goes to, which the server knows.</summary>
        public const int Moving = -1;

        private static int _turn; // the turn at the press (or Moving), while the key is held (0: nothing to wait for)
        private static float _pressedAt;

        public static void Update()
        {
            if (_turn == 0 && !KeyRules.Pressed(Plugin.HighlightKey.Value)) return;
            try { Hold(); }
            catch (Exception e)
            {
                _turn = 0;
                Plugin.Log.LogWarning("Highlight: " + e);
            }
        }

        private static void Hold()
        {
            if (_turn == 0)
            {
                _turn = CurrentTurn();
                _pressedAt = Time.unscaledTime;
            }
            if (_turn == 0) return;
            if (!Input.GetKey(Plugin.HighlightKey.Value) || CurrentTurn() == 0 || UniversalInputManager.Get()?.IsTextInputActive() == true)
            {
                _turn = 0;
                return;
            }
            if (Time.unscaledTime - _pressedAt < Plugin.HighlightHoldSeconds.Value) return;
            int turn = _turn;
            _turn = 0; // once a press
            if (LocalServer.Active)
            {
                ReplayTimeline.ToggleHighlight(turn); // its answer calls Tell
                return;
            }
            bool? on = PacketRecorder.ToggleHighlight(turn);
            Plugin.Log.LogInfo($"Highlight: turn {turn} " + (on == null ? "can't be noted, no recording" : on.Value ? "marked" : "taken back"));
            if (on == null) UIStatus.Get()?.AddError(Strings.T("highlight.notRecorded"));
            else Tell(turn, on.Value);
        }

        public static void Tell(int turn, bool on) => UIStatus.Get()?.AddInfo(Strings.F(on ? "highlight.on" : "highlight.off", turn));

        /// <summary>The turn of the player's own Battlegrounds match or of the replay, as the client shows it (executed tags),
        /// or 0 outside one. TURN counts the shops (odd) and the fights (even). At a fight's end it goes up a moment before the
        /// fight's flag falls: until then the turn is the fight's. The hero pick, before the first turn, counts as turn 1.
        /// </summary>
        private static int CurrentTurn()
        {
            var game = GameMgr.Get();
            bool replay = LocalServer.Active;
            if (game == null || SceneMgr.Get()?.GetMode() != SceneMgr.Mode.GAMEPLAY ||
                (!replay && (!game.IsBattlegrounds() || game.IsSpectator()))) return 0;
            if (replay && ReplaySpeed.MoveLanding) return Moving;
            var entity = GameState.Get()?.GetGameEntity();
            if (entity == null) return 0;
            int turn = entity.GetTag(GAME_TAG.TURN);
            return Mathf.Clamp(BgPhase.InCombat(entity) ? turn / 2 : (turn + 1) / 2, 1, 99);
        }

        public static string Text(int turn, bool on) => (on ? "highlight " : "unhighlight ") + turn;

        /// <summary>A line of a recording: if it is one of these notes, turns is brought up to date.</summary>
        public static void Read(string line, HashSet<int> turns)
        {
            if (line.Length > 120) return; // the packets, nearly all of a file
            var m = Line.Match(line);
            if (!m.Success || !int.TryParse(m.Groups[2].Value, out int turn)) return;
            if (m.Groups[1].Success) turns.Remove(turn);
            else turns.Add(turn);
        }
    }
}
