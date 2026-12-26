using HsPuzzleBridge.Localization;
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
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
    /// - The steps: on the page the same popup points at the row, its Watch button and its star, and tells of the highlight
    ///   key, with Next and Skip under it (copies of the lobby's stats button, as the page's own buttons are). Esc skips. The
    ///   page works as always meanwhile: whatever the player does with it instead ends the steps.
    /// What the player ends is over for good; what a match ends comes back at the next visit.
    /// </summary>
    internal static partial class ReplaysUi
    {
        // The popup's own units (its prefab, PopupHelp): the parchment's width, its lower edge, the arrows' tips.
        private const float HintParchment = 2.31f, HintBottom = -0.59f, HintTipUp = 1.11f, HintTipRight = 1.63f;
        private const float HintWidth = 440f; // on a screen 1080 high
        private const float HintButtonWidth = 0.78f, HintButtonStep = 0.84f, HintButtonDrop = 0.12f; // in the popup's units
        private const float LobbyQuiet = 1.5f; // the lobby has settled this long before the pointer comes
        private const float LobbyOwnHint = 9f; // the game's own hint, at the very first visit, is up from 3 to 8 s
        private const float RowStill = 0.4f; // the page has slid in and the row stands this long before the first step

        private static BaconDisplay _welcomeLobby; // the visit
        private static bool _pointerOver; // for this visit
        private static float _lobbySince, _lobbyWait;
        private static Notification _hint;
        private static int _step = -1; // -1: no step is up
        private static int _nextStep; // where the steps begin, or go on after the list was made anew
        private static bool _stepSeen;
        private static RowParts _stepRow;
        private static Vector3 _stepRowAt;
        private static float _stepRowSince;
        private static string _caption;

        /// <summary>From OpenPage, before the rows are read.</summary>
        private static void WelcomePageOpens()
        {
            try
            {
                if (_step < 0) HideHint(false); // the pointer
                _nextStep = 0;
                _stepSeen = false;
                _stepRow = null;
                Welcome.PageOpens();
            }
            catch (Exception e) { WelcomeFailed(e); }
        }

        /// <summary>Per frame from Plugin.Update.</summary>
        internal static void UpdateWelcome()
        {
            try
            {
                WatchWelcomeEsc();
                Welcome.Update(PageShown);
                if (PageShown) UpdateCaption();
                if (Welcome.Guide == WelcomeGuide.Done && _hint == null) return;
                UpdatePointer();
                UpdateSteps();
            }
            catch (Exception e) { WelcomeFailed(e); }
        }

        private static void WelcomeFailed(Exception e)
        {
            Welcome.GiveUp(e);
            _step = -1;
            _welcomeEsc = WelcomeEsc.None;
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
            bool showing = _hint != null && _step < 0;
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

        // ------------------------------------------------------------------ the steps

        private static readonly Func<bool>[] Steps = { StepRow, StepWatch, StepStar, StepHighlight };

        private static void UpdateSteps()
        {
            if (_step < 0 && Welcome.Guide != WelcomeGuide.PageOnly) return;
            bool gone = _page == null || BaconDisplay.Get() == null || GameMgr.Get().IsFindingGame();
            if (gone)
            {
                if (_step >= 0) HideHint(true);
                _step = -1;
                _nextStep = 0;
                _stepRow = null;
                return;
            }
            bool onList = _pageShown && ReplayLibrary.Current == ReplayLibrary.Recent && !ReplaysOptions.Shown && !FolderPicker.Open;
            if (!onList)
            {
                if (_step >= 0 || (_stepSeen && !_pageShown)) EndSteps();
                _stepRow = null;
                return;
            }
            if (_step >= 0)
            {
                if (_stepRow.Row != null && _hint != null)
                {
                    if (!_stepRow.Row.gameObject.activeSelf) EndSteps(); // scrolled away
                    return;
                }
                HideHint(false); // the list was made anew, or the game cleared its popups: on from here once the row stands
                _nextStep = _step;
                _step = -1;
                _stepRow = null;
            }
            var row = Parts.FirstOrDefault(p => p.Index == 0);
            if (row?.Row == null || row.Hidden || !row.Row.gameObject.activeSelf || row.Bg == null) { _stepRow = null; return; }
            if (row != _stepRow || row.Row.position != _stepRowAt)
            {
                _stepRow = row;
                _stepRowAt = row.Row.position;
                _stepRowSince = Time.unscaledTime;
                return;
            }
            if (Time.unscaledTime - _stepRowSince >= RowStill && !LobbyBusy()) ShowStep(_nextStep);
        }

        private static void ShowStep(int step)
        {
            HideHint(false);
            _step = step;
            _stepSeen = true;
            if (step < Steps.Length && Steps[step]()) return;
            // Nothing shows it: the key is off, or the game lets no hint up right now.
            if (step + 1 < Steps.Length) ShowStep(step + 1);
            else EndSteps();
        }

        private static void EndSteps()
        {
            _step = -1;
            HideHint(false);
            Welcome.Set(WelcomeGuide.Done);
        }

        private static bool StepRow() =>
            PointUp(_stepRow.Bg.GetComponent<Renderer>().bounds,
                    Strings.T(Welcome.IsMadeUp(ReplayLibrary.Recent, _stepRow.Id) ? "welcome.step.row" : "welcome.step.ownRow"));

        private static bool StepWatch() => _stepRow.Watch != null && PointUp(RendererBounds(_stepRow.Watch.gameObject), Strings.T("welcome.step.watch"));

        private static bool StepStar() =>
            _stepRow.HeartIcon != null && PointUp(_stepRow.HeartIcon.bounds, Strings.F("welcome.step.star", Plugin.KeepGames.Value));

        private static bool StepHighlight()
        {
            var key = Plugin.HighlightKey.Value;
            if (key == KeyCode.None) return false;
            string text = Strings.F("welcome.step.highlight", KeyRules.Name(key));
            return PointUp(_stepRow.Bg.GetComponent<Renderer>().bounds, text, Notification.PopUpArrowDirection.None);
        }

        /// <summary>The hint under what it points at, with the step's buttons.</summary>
        private static bool PointUp(Bounds at, string text, Notification.PopUpArrowDirection arrow = Notification.PopUpArrowDirection.Up)
        {
            var point = new Vector3(at.center.x, at.center.y, at.min.z);
            bool last = _step == Steps.Length - 1 || (_step == Steps.Length - 2 && Plugin.HighlightKey.Value == KeyCode.None);
            int next = _step + 1;
            return last ? ShowHint(text, point, arrow, ("welcome.done", EndSteps))
                        : ShowHint(text, point, arrow, ("welcome.next", () => ShowStep(next)), ("welcome.skip", EndSteps));
        }

        // ------------------------------------------------------------------ Esc

        // Esc skips the steps as it closes the settings popup: the game asks its dialogs, open menus and chat first and opens its
        // own menu when none has a use for it (BnetBar.ToggleGameMenu), and the steps end there instead. Whose press it is is
        // decided when the key goes down: what had a use for it may be gone when it comes up and the game asks.
        private enum WelcomeEsc { None, Skips, NotOurs }

        private static WelcomeEsc _welcomeEsc;

        /// <summary>Something over the steps, or the settings popup, which closes on Esc itself.</summary>
        private static bool WelcomeEscTaken =>
            ReplaysOptions.Shown || FolderPicker.Open || ReplayControl.Typing || PopupDisplayManager.Get()?.IsShowing == true ||
            ChatMgr.Get()?.IsChatLogUIShowing() == true;

        /// <summary>Per frame, and when the game asks, which may be before this frame's Update.</summary>
        private static void WatchWelcomeEsc()
        {
            if (_welcomeEsc == WelcomeEsc.None && _step < 0) return;
            if (Input.GetKeyDown(KeyCode.Escape)) _welcomeEsc = _step < 0 ? WelcomeEsc.None : WelcomeEscTaken ? WelcomeEsc.NotOurs : WelcomeEsc.Skips;
            else if (!Input.GetKey(KeyCode.Escape) && !Input.GetKeyUp(KeyCode.Escape)) _welcomeEsc = WelcomeEsc.None;
            else if (_welcomeEsc == WelcomeEsc.None) _welcomeEsc = WelcomeEsc.NotOurs; // it went down before the step was up
        }

        [HarmonyPatch(typeof(BnetBar), nameof(BnetBar.ToggleGameMenu))]
        private static class EscSkipsWelcome
        {
            private static bool Prefix()
            {
                try
                {
                    WatchWelcomeEsc();
                    if (_welcomeEsc == WelcomeEsc.None) return true; // the menu's button, or an Esc that has nothing to do with the steps
                    if (_welcomeEsc == WelcomeEsc.Skips && _step >= 0 && !WelcomeEscTaken) EndSteps();
                    return false;
                }
                catch (Exception e)
                {
                    WelcomeFailed(e);
                    return true;
                }
            }
        }

        // ------------------------------------------------------------------ the hint popup

        /// <summary>The game's hint popup with an arrow's tip at a point of the lobby (world), or without an arrow where it would
        /// be with one, and buttons under it. False: the game lets none up now.</summary>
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
            if (_step >= 0) EndSteps();
            Welcome.RemoveExample();
            ReplayLibrary.LoadRows();
        }
    }
}
