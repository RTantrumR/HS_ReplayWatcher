using HarmonyLib;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// Esc closes the popup as Done does. The game asks its dialogs, open menus and chat for a use of Esc first and opens its
    /// own menu when none has one (BnetBar.ToggleGameMenu): the popup closes there instead, so Esc goes to what lies over it.
    /// Some of that is gone, or never takes Esc, when the key comes up and the game asks: whose press it is is decided when
    /// the key goes down, and a press that began with the popup open never opens the menu.
    /// </summary>
    internal static partial class ReplaysOptions
    {
        private enum EscPress { None, Closes, NotOurs }

        private static EscPress _esc;

        /// <summary>A dialog (the folder window has one too), the chat, or the row that waits for a key.</summary>
        private static bool EscTaken =>
            _waiting || FolderPicker.Open || DialogManager.Get()?.ShowingDialog() == true || ReplayControl.Typing ||
            ChatMgr.Get()?.IsChatLogUIShowing() == true;

        /// <summary>Per frame, and when the game asks, which may be before this frame's Update.</summary>
        private static void WatchEsc()
        {
            if (_esc == EscPress.None && !Shown) return;
            if (Input.GetKeyDown(KeyCode.Escape)) _esc = !Shown ? EscPress.None : EscTaken ? EscPress.NotOurs : EscPress.Closes;
            else if (!Input.GetKey(KeyCode.Escape) && !Input.GetKeyUp(KeyCode.Escape)) _esc = EscPress.None;
            else if (_esc == EscPress.None) _esc = EscPress.NotOurs; // it went down before the popup was open
        }

        [HarmonyPatch(typeof(BnetBar), nameof(BnetBar.ToggleGameMenu))]
        private static class EscClosesPopup
        {
            private static bool Prefix()
            {
                WatchEsc();
                if (_esc == EscPress.None) return true; // the menu's button, or an Esc that has nothing to do with the popup
                if (_esc == EscPress.Closes && !EscTaken) Hide();
                return false;
            }
        }
    }
}
