using System.Collections.Generic;
using System.Linq;
using HsPuzzleBridge.Localization;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Which keys the settings popup lets a player pick, and what they are called on screen: as in the Deck Inspector, with
    /// the plugin's own keys refused too. The config file takes any KeyCode.
    /// </summary>
    internal static class KeyRules
    {
        /// <summary>Everything on a keyboard: from the mouse wheel up, KeyCode is the mouse and joysticks.</summary>
        public static readonly KeyCode[] Keyboard = System.Enum.GetValues(typeof(KeyCode)).Cast<KeyCode>()
            .Where(k => k != KeyCode.None && k < KeyCode.WheelUp).Distinct().ToArray();

        // What a normal client reads: most of the keys in its code sit behind IsDevMode or IsInternal.
        private static readonly HashSet<KeyCode> UsedByGame = new HashSet<KeyCode>
        {
            KeyCode.Escape, // menus and popups
            KeyCode.Return, KeyCode.KeypadEnter, KeyCode.Tab, // text boxes and chat
            KeyCode.Space, // pack opening
            KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, // Arena draft picks
            KeyCode.Print, KeyCode.SysReq, KeyCode.F13, // screenshots
        };

        // The replay's keys (ReplayControl.Update).
        private static readonly HashSet<KeyCode> UsedByReplay = new HashSet<KeyCode>
        {
            KeyCode.KeypadPlus, KeyCode.Equals, KeyCode.Plus, KeyCode.KeypadMinus, KeyCode.Minus,
            KeyCode.Return, KeyCode.KeypadEnter, KeyCode.Backspace, KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.Space,
        };

        private static readonly HashSet<KeyCode> KeptFree = new HashSet<KeyCode>
        {
            KeyCode.LeftAlt, KeyCode.RightAlt, KeyCode.AltGr,
            KeyCode.LeftControl, KeyCode.RightControl,
            KeyCode.LeftShift, KeyCode.RightShift,
            KeyCode.LeftMeta, KeyCode.RightMeta, KeyCode.LeftWindows, KeyCode.RightWindows, KeyCode.Menu,
            KeyCode.CapsLock, KeyCode.Numlock, KeyCode.ScrollLock,
            KeyCode.Backspace, KeyCode.Delete,
        };

        private static readonly Dictionary<KeyCode, string> Names = new Dictionary<KeyCode, string>
        {
            { KeyCode.Escape, "Esc" }, { KeyCode.Return, "Enter" }, { KeyCode.KeypadEnter, "Num Enter" },
            { KeyCode.LeftAlt, "Alt" }, { KeyCode.RightAlt, "Alt" }, { KeyCode.AltGr, "Alt" },
            { KeyCode.LeftControl, "Ctrl" }, { KeyCode.RightControl, "Ctrl" },
            { KeyCode.LeftShift, "Shift" }, { KeyCode.RightShift, "Shift" },
            { KeyCode.LeftMeta, "Win" }, { KeyCode.RightMeta, "Win" },
            { KeyCode.LeftWindows, "Win" }, { KeyCode.RightWindows, "Win" },
            { KeyCode.CapsLock, "Caps Lock" }, { KeyCode.Numlock, "Num Lock" }, { KeyCode.ScrollLock, "Scroll Lock" },
            { KeyCode.Print, "Print Screen" }, { KeyCode.SysReq, "SysRq" },
            { KeyCode.BackQuote, "`" }, { KeyCode.Minus, "-" }, { KeyCode.Equals, "=" }, { KeyCode.Plus, "+" },
            { KeyCode.LeftBracket, "[" }, { KeyCode.RightBracket, "]" }, { KeyCode.Backslash, "\\" },
            { KeyCode.Semicolon, ";" }, { KeyCode.Quote, "'" }, { KeyCode.Comma, "," },
            { KeyCode.Period, "." }, { KeyCode.Slash, "/" },
            { KeyCode.UpArrow, "Up" }, { KeyCode.DownArrow, "Down" }, { KeyCode.LeftArrow, "Left" }, { KeyCode.RightArrow, "Right" },
            { KeyCode.PageUp, "Page Up" }, { KeyCode.PageDown, "Page Down" },
            { KeyCode.KeypadPlus, "Num +" }, { KeyCode.KeypadMinus, "Num -" }, { KeyCode.KeypadMultiply, "Num *" },
            { KeyCode.KeypadDivide, "Num /" }, { KeyCode.KeypadPeriod, "Num ." }, { KeyCode.KeypadEquals, "Num =" },
        };

        /// <summary>One of the plugin's keys was pressed, and not for the settings popup, which is waiting for a new one.
        /// No key (None) is never pressed.</summary>
        public static bool Pressed(KeyCode key) => key != KeyCode.None && Input.GetKeyDown(key) && !ReplaysOptions.TakesKeys;

        /// <summary>Why a key can't be picked, as a line for the screen; null if it can.</summary>
        public static string Refusal(KeyCode key)
        {
            if (UsedByReplay.Contains(key) || key == Plugin.PanelToggleKey.Value || key == Plugin.EditorKey.Value ||
                key == Plugin.UiDumpKey.Value) return Strings.F("options.key.taken", Name(key));
            if (UsedByGame.Contains(key)) return Strings.F("options.key.usedByGame", Name(key));
            if (KeptFree.Contains(key)) return Strings.F("options.key.refused", Name(key));
            return null;
        }

        public static string Name(KeyCode key)
        {
            if (key == KeyCode.None) return Strings.T("options.key.none");
            if (Names.TryGetValue(key, out var name)) return name;
            string text = key.ToString();
            if (text.StartsWith("Alpha")) return text.Substring(5);
            if (text.StartsWith("Keypad")) return "Num " + text.Substring(6);
            return text;
        }
    }
}
