using HsPuzzleBridge.Localization;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// The popup's last row, the highlight key (Recorder.HighlightKey), as the Deck Inspector rebinds its keys: a button with
    /// the key on it. Click it and press a key; Esc or another click cancels. A refused key says why in the row's label for
    /// a moment, and the row goes on waiting. A right click leaves no key.
    /// While it waits, a press is this row's alone: PanelInputBlock hides the keys from the game, ReplayControl's patch keeps
    /// the chat shut (it reads the keyboard itself), and the plugin's own keys go through KeyRules.Pressed.
    /// </summary>
    internal static partial class ReplaysOptions
    {
        private const float RefusalSeconds = 3f;
        private static readonly Color RefusedColor = new Color(1f, 0.5f, 0.4f); // a red that reads on the dark wood

        private static UberText _keyLabel;
        private static UIBButton _keyButton;
        private static bool _waiting;
        private static float _refusedUntil;
        private static KeyCode _lastPress; // the key that ended the waiting, until it is up again
        private static int _quietUntil = -1;

        /// <summary>The row is waiting for a key, or the key that ended it isn't up yet (the game opens its menu when Esc
        /// comes up). The frame after counts too: the game may look before or after this.</summary>
        public static bool TakesKeys => _waiting || Time.frameCount <= _quietUntil;

        /// <summary>Per frame.</summary>
        public static void Update()
        {
            WatchEsc();
            if (_lastPress != KeyCode.None)
            {
                if (Input.GetKey(_lastPress) || Input.GetKeyUp(_lastPress)) _quietUntil = Time.frameCount + 1;
                else _lastPress = KeyCode.None;
            }
            if (_refusedUntil > 0f && Time.unscaledTime >= _refusedUntil) ShowKeyLabel();
            if (!_waiting) return;
            // The popup can go without Hide (the game took its overlay down), and in an open text field the keys are text.
            if (!Shown || UniversalInputManager.Get()?.IsTextInputActive() == true) StopWaiting(KeyCode.None);
            else if (Input.GetKeyUp(KeyCode.Escape)) StopWaiting(KeyCode.Escape);
            else if (Input.anyKeyDown)
                foreach (var key in KeyRules.Keyboard)
                    if (key != KeyCode.Escape && Input.GetKeyDown(key))
                    {
                        KeyPressed(key);
                        return;
                    }
        }

        private static void KeyPressed(KeyCode key)
        {
            string refusal = KeyRules.Refusal(key);
            if (refusal != null)
            {
                _keyLabel.Text = refusal;
                _keyLabel.TextColor = RefusedColor;
                _refusedUntil = Time.unscaledTime + RefusalSeconds;
                return;
            }
            SetKey(key);
        }

        private static void SetKey(KeyCode key)
        {
            Plugin.HighlightKey.Value = key;
            Plugin.Log.LogInfo("Highlight key: " + key);
            StopWaiting(key);
        }

        private static void ClickKey()
        {
            if (_waiting)
            {
                StopWaiting(KeyCode.None);
                return;
            }
            PanelInputBlock.Install();
            _waiting = true;
            _keyButton.SetText(Strings.T("options.key.press"));
        }

        /// <summary>The waiting is over, by this key or by none; the button shows the key as it is now.</summary>
        private static void StopWaiting(KeyCode by)
        {
            if (_waiting)
            {
                _quietUntil = Time.frameCount + 1;
                _lastPress = by;
            }
            _waiting = false;
            ShowKey();
        }

        private static void ShowKey()
        {
            if (_keyButton != null) _keyButton.SetText(KeyRules.Name(Plugin.HighlightKey.Value));
            ShowKeyLabel();
        }

        private static void ShowKeyLabel()
        {
            _refusedUntil = 0f;
            if (_keyLabel == null) return;
            _keyLabel.Text = Strings.T("options.key.highlight");
            _keyLabel.TextColor = _labelColor;
        }

        /// <summary>One checkbox row below the second box: the label from the boxes' left edge, and a copy of the Change
        /// folder button under it.</summary>
        private static void KeyRow(Transform folderButton)
        {
            if (_keyLabel == null) return;
            if (_folderLabel == null || folderButton == null) // no folder row to go by
            {
                _keyLabel.gameObject.SetActive(false);
                _keyLabel = null;
                Plugin.Log.LogWarning("Replay settings: no place for the highlight key; it can be changed in the config file");
                return;
            }
            var remove = Bounds(_noAskRemove.transform);
            float step = remove.center.z - Bounds(_noAskDelete.transform).center.z;
            var copy = UnityEngine.Object.Instantiate(folderButton.gameObject, folderButton.parent, false);
            copy.name = "HighlightKeyButton";
            foreach (var r in copy.GetComponentsInChildren<Transform>(true))
                if (r.name.StartsWith("UberText_RenderObject")) UnityEngine.Object.Destroy(r.gameObject);
            copy.transform.position = folderButton.position + new Vector3(0f, 0f, -3f * step);
            var drawn = Bounds(copy.transform);
            PlaceRowText(_keyLabel, remove.min.x, drawn.min.x - KeepGap * (drawn.max.x - remove.min.x), remove.center.z - 2f * step,
                         UberText.AlignmentOptions.Left);

            _keyButton = copy.GetComponentInChildren<UIBButton>(true);
            Fit.Label(_keyButton.m_ButtonText);
            _keyButton.AddEventListener(UIEventType.RELEASE, e => ClickKey());
            _keyButton.AddEventListener(UIEventType.RIGHTCLICK, e => SetKey(KeyCode.None));
            _keyButton.AddEventListener(UIEventType.ROLLOVER, e =>
            {
                var button = Bounds(_keyButton.transform);
                ShowTip("options.key.tip.title", "options.key.tip.body", button.max.z + KeepGap * button.size.x, above: true);
            });
            _keyButton.AddEventListener(UIEventType.ROLLOUT, e => HideTip());
        }
    }
}
