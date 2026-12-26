using HsPuzzleBridge.Localization;
using System;
using System.Collections.Generic;
using Blizzard.T5.Services;
using Hearthstone.InGameMessage.UI;
using Hearthstone.UI;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// The welcome guide as a new player sees it (when, and the example game: <see cref="Welcome"/>).
    /// - The pointer: at a visit to the Battlegrounds lobby the game's own hint popup (the parchment with a red arrow that the
    ///   lobby shows for its Duos switch) points at the Replays button. It lies over the lobby and takes no clicks but those on
    ///   its OK. A click on anything else, a search for a game, a dialog (a party invite) or leaving ends it for that visit.
    /// </summary>
    internal static partial class ReplaysUi
    {
        // The popup's own units (its prefab, PopupHelp): the parchment's width, its lower edge, the arrows' tips.
        private const float HintParchment = 2.31f, HintBottom = -0.59f, HintTipUp = 1.11f, HintTipRight = 1.63f;
        private const float HintWidth = 440f; // on a screen 1080 high
        private const float HintButtonWidth = 0.78f, HintButtonStep = 0.84f, HintButtonDrop = 0.12f; // in the popup's units
        private const float LobbyQuiet = 1.5f; // the lobby has settled this long before the pointer comes
        private const float LobbyOwnHint = 9f; // the game's own hint, at the very first visit, is up from 3 to 8 s

        private static BaconDisplay _welcomeLobby; // the visit
        private static bool _pointerOver; // for this visit
        private static float _lobbySince, _lobbyWait;
        private static Notification _hint;
        private static string _caption;

        /// <summary>From OpenPage, before the rows are read.</summary>
        private static void WelcomePageOpens()
        {
            try
            {
                HideHint(false);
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
                if (Welcome.Guide == WelcomeGuide.Done && _hint == null) return;
                UpdatePointer();
            }
            catch (Exception e) { WelcomeFailed(e); }
        }

        private static void WelcomeFailed(Exception e)
        {
            Welcome.GiveUp(e);
            try { HideHint(true); }
            catch (Exception again) { Plugin.Log.LogDebug("Welcome guide: " + again.Message); }
            _hint = null;
        }

        /// <summary>The strip's line changes without the rows changing when the example is given up on.</summary>
        private static void UpdateCaption()
        {
            string caption = Welcome.Caption(ReplayLibrary.Recent);
            if (caption == _caption) return;
            _caption = caption;
            _shownVersion = -1;
        }

        // ------------------------------------------------------------------ the pointer

        private static void UpdatePointer()
        {
            float now = Time.unscaledTime;
            var lobby = BaconDisplay.Get();
            if (lobby != _welcomeLobby)
            {
                _welcomeLobby = lobby;
                _pointerOver = false;
                _lobbySince = now;
                _lobbyWait = lobby != null && !Options.Get().GetBool(Option.BG_DUOS_LOBBY_TUTORIAL_PLAYED_TOGGLE) ? LobbyOwnHint : LobbyQuiet;
            }
            bool wanted = Welcome.Guide == WelcomeGuide.Show && lobby != null && !_pointerOver;
            bool showing = _hint != null;
            if (!wanted && !showing) return;
            var scene = SceneMgr.Get();
            bool gone = lobby == null || _replaysButton == null || _pageShown || scene.GetMode() != SceneMgr.Mode.BACON ||
                        scene.IsTransitioning() || GameMgr.Get().IsFindingGame();
            if (showing)
            {
                if (wanted && !gone && !LobbyBusy() && !ClickedElsewhere()) return;
                _pointerOver = true;
                HideHint(gone);
                return;
            }
            if (gone || LobbyBusy() || !_replaysButton.IsReady) { _lobbySince = now; return; }
            Welcome.PrepareInLobby();
            if (now - _lobbySince < _lobbyWait) return;
            var button = RendererBounds(_replaysButton.gameObject);
            var at = new Vector3(button.min.x, button.center.y, button.center.z);
            if (!ShowHint(Strings.T("welcome.pointer"), at, Notification.PopUpArrowDirection.Right, ("welcome.ok", ClosePointer))) _lobbySince = now;
        }

        private static void ClosePointer()
        {
            HideHint(false);
            Welcome.Set(WelcomeGuide.PageOnly);
        }

        /// <summary>Something else has the player's attention: a dialog, a reward, a news popup, the shop.</summary>
        private static bool LobbyBusy() =>
            PopupDisplayManager.Get()?.IsShowing == true || Shop.Get()?.IsOpen() == true ||
            (ServiceManager.TryGet<MessagePopupDisplay>(out var news) && news.IsDisplayingMessage);

        private static bool ClickedElsewhere()
        {
            if (!Input.GetMouseButtonDown(0)) return false;
            var element = PegUI.Get()?.GetMousedOverElement();
            return element != null && !element.transform.IsChildOf(_hint.transform) && !element.transform.IsChildOf(_replaysButton.transform);
        }

        // ------------------------------------------------------------------ the hint popup

        /// <summary>The game's hint popup with an arrow's tip at a point of the lobby (world), and buttons under it. False: the game lets none up now.</summary>
        private static bool ShowHint(string text, Vector3 at, Notification.PopUpArrowDirection arrow, params (string Key, Action Do)[] buttons)
        {
            HideHint(false);
            var overlay = OverlayUI.Get();
            var centre = overlay.m_heightScale.m_Center;
            var camera = overlay.m_UICamera;
            var screen = camera.ScreenToWorldPoint(new Vector3(0f, Screen.height, 1f)) - camera.ScreenToWorldPoint(new Vector3(0f, 0f, 1f));
            float scale = HintWidth / HintParchment * centre.InverseTransformVector(screen).magnitude / 1080f;
            var tip = arrow == Notification.PopUpArrowDirection.Right ? new Vector3(HintTipRight, 0f, 0f) : new Vector3(0f, 0f, HintTipUp);
            var hint = NotificationManager.Get()?.CreatePopupText(UserAttentionBlocker.NONE, overlay.GetRelativePosition(at) - tip * scale,
                                                                  Vector3.one * scale, text, convertLegacyPosition: false);
            if (hint == null) return false;
            _hint = hint;
            hint.ShowPopUpArrow(arrow);
            for (int i = 0; i < buttons.Length; i++)
                AddHintButton(hint, buttons[i].Key, buttons[i].Do, (i - (buttons.Length - 1) / 2f) * HintButtonStep);
            return true;
        }

        private static void HideHint(bool atOnce)
        {
            var hint = _hint;
            _hint = null;
            if (hint == null) return;
            if (atOnce) NotificationManager.Get()?.DestroyNotificationNowWithNoAnim(hint);
            else NotificationManager.Get()?.DestroyNotification(hint, 0f);
        }

        /// <summary>A copy of the lobby's stats button at the popup's lower edge, x from its middle.</summary>
        private static void AddHintButton(Notification hint, string key, Action onRelease, float x)
        {
            string asset = _statsButton != null ? AssetOf(_statsButton) : null;
            if (asset == null) return;
            var button = WidgetInstance.Create(asset);
            button.name = "WelcomeButton";
            button.transform.SetParent(hint.transform, false);
            button.transform.localPosition = new Vector3(x, 0.1f, HintBottom - HintButtonDrop);
            button.transform.rotation = _statsButton.transform.rotation;
            button.gameObject.layer = (int)GameLayer.UI;
            button.SetLayerOverride(GameLayer.UI);
            button.Hide(); // its size is known once it is there
            button.RegisterReadyListener(_ =>
            {
                try
                {
                    if (hint != _hint) return;
                    StripReleasedActions(button.gameObject);
                    var b = button.GetComponentInChildren<UIBButton>(true);
                    b.SetText(Strings.T(key));
                    Fit.Label(b.m_ButtonText);
                    b.AddEventListener(UIEventType.RELEASE, e =>
                    {
                        if (hint != _hint) return; // it is on its way out
                        try { onRelease(); }
                        catch (Exception ex) { WelcomeFailed(ex); }
                    });
                    LayerUtils.SetLayer(button.gameObject, GameLayer.UI);
                    float unit = Mathf.Abs(button.transform.lossyScale.x);
                    var frame = Find(button.transform, "Bacon_ButtonFrame")?.GetComponent<Renderer>();
                    float width = (frame != null ? frame.bounds : RendererBounds(button.gameObject)).size.x;
                    if (unit > 0f && width > 0f) button.transform.localScale *= HintButtonWidth * Mathf.Abs(hint.transform.lossyScale.x) / width;
                    button.Show();
                }
                catch (Exception e) { WelcomeFailed(e); }
            });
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
