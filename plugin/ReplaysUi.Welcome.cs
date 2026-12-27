using HsPuzzleBridge.Localization;
using System;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// The welcome guide as a new player sees it (when, and the example game: <see cref="Welcome"/>).
    /// </summary>
    internal static partial class ReplaysUi
    {
        private static string _caption;

        /// <summary>From OpenPage, before the rows are read.</summary>
        private static void WelcomePageOpens()
        {
            try
            {
                Welcome.PageOpens();
            }
            catch (Exception e) { WelcomeFailed(e); }
        }

        /// <summary>Per frame from Plugin.Update.</summary>
        internal static void UpdateWelcome()
        {
            try
            {
                Welcome.Update(PageShown);
                if (PageShown) UpdateCaption();
            }
            catch (Exception e) { WelcomeFailed(e); }
        }

        private static void WelcomeFailed(Exception e)
        {
            Welcome.GiveUp(e);
        }

        /// <summary>The strip's line changes without the rows changing when the example is given up on.</summary>
        private static void UpdateCaption()
        {
            string caption = Welcome.Caption(ReplayLibrary.Recent);
            if (caption == _caption) return;
            _caption = caption;
            _shownVersion = -1;
        }

        // ------------------------------------------------------------------ the example's row

        /// <summary>Per frame, in place of the row's own buttons: the example isn't shared. The player's own game has a bin where
        /// the others have the share arrow; the made-up one can't be watched.</summary>
        private static void UpdateExampleRow(RowParts p)
        {
            if (Welcome.IsMadeUp(p.Set.View, p.Id))
            {
                var watch = p.Watch != null ? p.Watch.GetComponentInChildren<UIBButton>(true) : null;
                if (watch != null && watch.IsEnabled()) watch.SetEnabled(false);
                return;
            }
            if (p.Trash == null) p.Trash = NewTrash(p, RemoveExample);
            PlaceRowGlyph(p, p.Trash, Layout.Current.ShareX, Layout.Current.ShareZ, Layout.Current.TrashScale);
        }

        private static void RemoveExample()
        {
            Welcome.RemoveExample();
            ReplayLibrary.LoadRows();
        }
    }
}
