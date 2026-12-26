using HsPuzzleBridge.Localization;
using System;
using System.Diagnostics;
using System.IO;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// The Replays page's settings popup, opened by the strip's Settings button: the game's Sound Options popup
    /// (OptionsMenu_Sound_phone, the one the PC client opens) with our settings in it.
    /// - Its parts are copies of the prefab's children (header, frame, contents, the double button), never the prefab
    ///   itself: its root's SoundOptionsMenu would tie the sliders and the checkbox to the game's sound options.
    ///   The frame's two dark insets are drawn in its texture, so the popup keeps the prefab's size.
    /// - Top inset, one row: its label, how many recent games keep their recordings (the master volume slider,
    ///   Library.KeepGames), the count and its storage. Lowering it below the games there asks first, then scans,
    ///   which deletes the oldest. Its texts are as bright as the checkboxes' labels.
    /// - Bottom inset: the replays folder's path and the prefab's Restore Defaults button, as Change folder (the games
    ///   move along), one row above "Don't ask when removing" (Library.NoAskRemove), and, only while that is on, "Don't
    ///   ask when deleting" (Library.NoAskDelete; its tooltip says what it covers). Unticking the first unticks the second.
    ///   Under them the highlight key (ReplaysOptions.Key.cs).
    /// - Buttons: Open folder (the saved and imported games' folder, in Explorer) and Done. A click outside or Esc closes it.
    /// </summary>
    internal static partial class ReplaysOptions
    {
        private const string SoundMenuPrefab = "OptionsMenu_Sound_phone.prefab:67dc77661d359d84ea46fbe496ee81d7";
        private const float MbPerGame = 1.0f; // a full game (~33 min) is ~1.0 MB gzipped (0.93 MB measured 2026-10-25)
        private const int MinKept = 5, MaxKept = 50;

        private static object _prefabHandle; // the asset handle, kept: a dropped one frees its asset
        private static GameObject _root;
        private static Vector3 _normalScale;
        private static ScrollbarControl _keep;
        private static UberText _keepLabel, _keepTitle, _folderLabel;
        private static CheckBox _noAskRemove, _noAskDelete;
        private static UberText _deleteLabel;
        private static Color _labelColor;
        private static TooltipZone _tipZone;
        private static TooltipPanel _tip;
        private static bool _failed;

        public static bool Shown => _root != null && _root.activeSelf;

        private static int ToKept(float unit) => MinKept + Mathf.RoundToInt(Mathf.Clamp01(unit) * (MaxKept - MinKept));
        private static float ToUnit(int kept) => (kept - MinKept) / (float)(MaxKept - MinKept);

        public static void Show()
        {
            if (_root == null && (_failed || !Build())) return;
            _keep.SetValue(ToUnit(Plugin.KeepGames.Value));
            ShowKept(Plugin.KeepGames.Value);
            _noAskRemove.SetChecked(Plugin.NoAskRemove.Value);
            _noAskDelete.SetChecked(Plugin.NoAskRemove.Value && Plugin.NoAskDelete.Value);
            ShowDeleteLocked();
            if (_folderLabel != null) _folderLabel.Text = Shorten(ReplayLibrary.HasSavedDir ? ReplayLibrary.SavedRoot : Plugin.Recordings);
            ShowKey();
            UniversalInputManager.Get().SetGameDialogActive(true);
            _root.SetActive(true);
            AnimationUtil.ShowWithPunch(_root, 0.01f * _normalScale, 1.1f * _normalScale, _normalScale, null, noFade: true);
        }

        /// <summary>The language changed (the tour): the popup is made again at its next Show, in the new words.</summary>
        internal static void Rebuild()
        {
            Hide();
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
        }

        /// <summary>For the tour: the second box's tooltip, as a hover shows it.</summary>
        internal static void TourTip()
        {
            if (Shown && _noAskDelete != null) ShowDeleteTip();
        }

        public static void Hide()
        {
            if (!Shown) return;
            StopWaiting(KeyCode.None);
            HideTip();
            UniversalInputManager.Get().SetGameDialogActive(false);
            _root.SetActive(false);
        }

        private static bool Build()
        {
            GameObject prefab = null;
            try
            {
                var handle = AssetLoader.Get().LoadAsset<GameObject>(SoundMenuPrefab);
                _prefabHandle = handle;
                prefab = handle?.Asset;
            }
            catch (Exception e) { Plugin.Log.LogWarning("Replay settings: " + e.Message); }
            if (prefab == null)
            {
                _failed = true;
                Plugin.Log.LogWarning("Replay settings: no Sound Options popup to build from");
                return false;
            }
            int layer = prefab.layer;
            _root = new GameObject("ReplaysOptions") { layer = layer };
            _root.transform.localPosition = prefab.transform.localPosition;
            _root.transform.localRotation = prefab.transform.localRotation;
            _root.transform.localScale = prefab.transform.localScale;
            OverlayUI.Get().AddGameObject(_root);
            _normalScale = _root.transform.localScale;
            foreach (Transform child in prefab.transform)
                UnityEngine.Object.Instantiate(child.gameObject, _root.transform, false).name = child.name;
            LayerUtils.SetLayer(_root, layer);

            var blocker = CameraUtils.CreateInputBlocker(CameraUtils.FindFirstByLayer(layer), "ReplaysOptionsInputBlocker",
                                                         _root.transform, _root.transform, 10f);
            blocker.layer = layer;
            blocker.AddComponent<PegUIElement>().AddEventListener(UIEventType.RELEASE, e => Hide());

            var t = _root.transform;
            var title = Find(Find(t, "Header"), "UberText")?.GetComponent<UberText>();
            if (title != null) { title.Text = Strings.T("options.title"); Fit.Label(title); }

            // Top inset: the keep slider (the master volume's) between its own label and a copy of it with the count
            // and the storage (laid out in one row by KeepRow).
            var restore = Find(t, "RestoreDefaultButton");
            var music = Find(t, "MusicVolume");
            var dialog = Find(t, "DialogVolume");
            foreach (var hidden in new[] { music, dialog, Find(t, "SoundEffectsVolume"), Find(t, "AmbientVolume") })
                hidden?.gameObject.SetActive(false);
            _keep = Find(t, "MasterVolume")?.GetComponent<ScrollbarControl>();
            var keepLabel = Find(t, "MasterVolumeLabel")?.GetComponent<UberText>();
            if (keepLabel != null)
            {
                keepLabel.Text = Strings.T("options.keepLabel");
                Fit.Label(keepLabel);
                _keepLabel = CopyText(keepLabel, "KeepValue");
                _folderLabel = CopyText(keepLabel, "FolderPath");
                _keyLabel = CopyText(keepLabel, "HighlightKeyLabel");
                _keepTitle = keepLabel;
            }
            if (_keep != null)
            {
                _keep.SetUpdateHandler(v => ShowKept(ToKept(v)));
                _keep.SetFinishHandler(OnKeptReleased);
            }

            // Bottom inset: the mono sound checkbox and a copy of it, both moved up from its spot at the inset's
            // bottom (in steps of the sliders' row spacing: the hidden sliders' own places are only set when the
            // game lays out its menu, so they can't be used as positions).
            var mono = Find(t, "MonoSoundCheckbox");
            _noAskDelete = mono != null ? mono.GetComponent<CheckBox>() : null;
            if (_noAskDelete != null)
            {
                var copy = UnityEngine.Object.Instantiate(mono.gameObject, mono.parent, false);
                copy.name = "NoAskRemoveCheckbox";
                mono.name = "NoAskDeleteCheckbox";
                foreach (var r in copy.GetComponentsInChildren<Transform>(true))
                    if (r.name.StartsWith("UberText_RenderObject")) UnityEngine.Object.Destroy(r.gameObject);
                if (music != null && dialog != null)
                {
                    var step = (music.position - dialog.position) * 0.6f;
                    copy.transform.position = mono.position + step * 2.2f;
                    mono.position += step;
                }
                _noAskRemove = copy.GetComponent<CheckBox>();
                _noAskRemove.SetButtonText(Strings.T("options.noAskRemove"));
                _noAskDelete.SetButtonText(Strings.T("options.noAskDelete"));
                // Labels three times as wide (the stock one wraps after ~25 letters); the box grows both ways
                // round its centre, so it moves right by what it gained on the left.
                foreach (var box in new[] { _noAskRemove, _noAskDelete })
                {
                    var label = box.m_uberText;
                    if (label == null) continue;
                    float w = label.Width;
                    label.Width = w * 3f;
                    Fit.Label(label);
                    label.transform.localPosition += new Vector3(w * label.transform.localScale.x, 0f, 0f);
                }
                _deleteLabel = _noAskDelete.m_uberText;
                _labelColor = _deleteLabel != null ? _deleteLabel.TextColor : Color.white;
                // The slider's texts are dimmer in the prefab: as bright as these.
                foreach (var text in new[] { _keepTitle, _keepLabel, _folderLabel, _keyLabel })
                    if (text != null) text.TextColor = _labelColor;
                _noAskRemove.AddEventListener(UIEventType.RELEASE, e =>
                {
                    Plugin.NoAskRemove.Value = _noAskRemove.IsChecked();
                    if (!Plugin.NoAskRemove.Value)
                    {
                        Plugin.NoAskDelete.Value = false;
                        _noAskDelete.SetChecked(false);
                    }
                    ShowDeleteLocked();
                });
                _noAskDelete.AddEventListener(UIEventType.RELEASE, e =>
                {
                    // Locked while the first is off: the click is undone.
                    if (!Plugin.NoAskRemove.Value) _noAskDelete.SetChecked(false);
                    Plugin.NoAskDelete.Value = _noAskDelete.IsChecked();
                });
                _noAskDelete.AddEventListener(UIEventType.ROLLOVER, e => ShowDeleteTip());
                _noAskDelete.AddEventListener(UIEventType.ROLLOUT, e => HideTip());
            }

            KeepRow(t);
            FolderRow(t, restore);
            KeyRow(restore);

            // The double button: Open folder and Done.
            Button(t, "Button_left", "ButtonText_left", Strings.T("options.openFolder"), OpenFolder);
            Button(t, "Button_right", "ButtonText_right", Strings.T("options.done"), Hide);
            Button(t, "RestoreDefaultButton", "ButtonText", Strings.T("options.changeFolder"), ChangeFolder);

            var bar = BnetBar.Get();
            var zone = bar != null && bar.m_menuButton != null ? bar.m_menuButton.GetComponent<TooltipZone>() : null;
            var tip = new GameObject("TooltipZone") { layer = layer };
            tip.transform.SetParent(t, false);
            _tipZone = tip.AddComponent<TooltipZone>();
            _tipZone.tooltipPrefab = zone != null ? zone.tooltipPrefab : null;

            _root.SetActive(false);
            bool whole = _keep != null && _keepLabel != null && _noAskRemove != null;
            if (!whole) Plugin.Log.LogWarning("Replay settings: the Sound Options popup has changed; some settings are missing");
            Plugin.Log.LogInfo("Replay settings popup built");
            return true;
        }

        /// <summary>A copy of a text beside it. The copy brings the original's rendered text object along; UberText makes
        /// its own (as NewText).</summary>
        private static UberText CopyText(UberText text, string name)
        {
            var value = UnityEngine.Object.Instantiate(text.gameObject, text.transform.parent, false);
            value.name = name;
            foreach (Transform child in value.transform)
                if (child.name.StartsWith("UberText_RenderObject")) UnityEngine.Object.Destroy(child.gameObject);
            var copy = value.GetComponent<UberText>();
            Fit.Label(copy);
            return copy;
        }

        private static void Button(Transform root, string name, string textName, string text, Action onRelease)
        {
            var b = Find(root, name)?.GetComponentInChildren<UIBButton>(true);
            if (b == null) { Plugin.Log.LogWarning($"Replay settings: no {name}"); return; }
            var label = Find(b.transform, textName)?.GetComponent<UberText>();
            if (label != null) label.Text = text;
            else b.SetText(text);
            Fit.Label(label ?? b.m_ButtonText);
            b.AddEventListener(UIEventType.RELEASE, e => onRelease());
        }

        /// <summary>The second checkbox's label faded while the first is off (still readable).</summary>
        private static void ShowDeleteLocked()
        {
            if (_deleteLabel == null) return;
            var c = _labelColor;
            _deleteLabel.TextColor = Plugin.NoAskRemove.Value ? c : new Color(c.r, c.g, c.b, c.a * 0.65f);
        }

        // The keep row across the top inset: the slider's left end at KeepSliderAt of the inset's width, the texts
        // KeepGap of it away from the slider (the label right-aligned before it, the value left-aligned after).
        private const float KeepSliderAt = 0.37f, KeepGap = 0.025f;

        /// <summary>Label, slider and value in one row. The inset's left edge is where the stock slider starts (it is
        /// drawn in the frame's texture, as far in on both sides), so the inset runs from there to as far from the
        /// frame's right edge; the slider's track is measured without its thumb.</summary>
        private static void KeepRow(Transform root)
        {
            if (_keep == null || _keepTitle == null || _keepLabel == null) return;
            var frame = Bounds(Find(root, "OptionFrame"));
            var thumb = _keep.m_Thumb != null ? _keep.m_Thumb.transform : null;
            var track = new Bounds();
            bool any = false;
            foreach (var r in _keep.GetComponentsInChildren<Renderer>(true))
            {
                if (thumb != null && r.transform.IsChildOf(thumb)) continue;
                if (!any) { track = r.bounds; any = true; }
                else track.Encapsulate(r.bounds);
            }
            if (!any || frame.size.x <= 0f)
            {
                Plugin.Log.LogWarning("Replay settings: can't measure the slider or the frame; the keep row stays as it was");
                return;
            }
            float left = track.min.x, right = 2f * frame.center.x - left, inset = right - left;
            float gap = KeepGap * inset, sliderLeft = left + KeepSliderAt * inset, z = track.center.z;
            _keep.transform.position += new Vector3(sliderLeft - track.min.x, 0f, 0f);
            float sliderRight = sliderLeft + track.size.x;
            PlaceRowText(_keepTitle, left, sliderLeft - gap, z, UberText.AlignmentOptions.Right);
            PlaceRowText(_keepLabel, sliderRight + gap, right, z, UberText.AlignmentOptions.Left);
        }

        /// <summary>The path and the Change folder button, one checkbox row above the first box: the path from the boxes'
        /// left edge, the button's right edge as far in on the other side.</summary>
        private static void FolderRow(Transform root, Transform button)
        {
            if (_folderLabel == null || button == null || _noAskRemove == null || _noAskDelete == null) return;
            var frame = Bounds(Find(root, "OptionFrame"));
            var box = Bounds(_noAskRemove.transform);
            if (frame.size.x <= 0f || box.size.x <= 0f)
            {
                Plugin.Log.LogWarning("Replay settings: can't measure the frame or the boxes; the folder row stays hidden");
                _folderLabel.gameObject.SetActive(false);
                button.gameObject.SetActive(false);
                _folderLabel = null;
                return;
            }
            float left = box.min.x, right = 2f * frame.center.x - left;
            float z = box.center.z + (box.center.z - Bounds(_noAskDelete.transform).center.z);
            var drawn = Bounds(button);
            button.position += new Vector3(right - drawn.max.x, 0f, z - drawn.center.z);
            PlaceRowText(_folderLabel, left, right - drawn.size.x - KeepGap * (right - left), z, UberText.AlignmentOptions.Left);
        }

        private const int PathChars = 44;

        /// <summary>A long path by its end, the part that tells folders apart.</summary>
        private static string Shorten(string path) =>
            Fit.FilePath(path.Length <= PathChars ? path : "…" + path.Substring(path.Length - PathChars + 1));

        /// <summary>A text's box from x0 to x1 (world), centred on z, the text aligned in it.</summary>
        private static void PlaceRowText(UberText text, float x0, float x1, float z, UberText.AlignmentOptions align)
        {
            var tr = text.transform;
            float scale = Mathf.Abs(tr.lossyScale.x);
            if (scale <= 0f || x1 <= x0) return;
            text.Width = (x1 - x0) / scale;
            text.Alignment = align;
            text.Anchor = UberText.AnchorOptions.Middle;
            tr.position = new Vector3((x0 + x1) / 2f, tr.position.y, z);
        }

        private static void ShowDeleteTip() =>
            ShowTip("options.tip.title", "options.tip.body",
                    (Bounds(_noAskRemove.transform).center.z + Bounds(_noAskDelete.transform).center.z) / 2f);

        /// <summary>A tooltip in the bottom inset's empty right half: level with z, or standing on it (above).</summary>
        private static void ShowTip(string title, string body, float z, bool above = false)
        {
            HideTip();
            if (_tipZone == null || _tipZone.tooltipPrefab == null)
            {
                Plugin.Log.LogWarning("Replay settings: no tooltip prefab");
                return;
            }
            _tip = _tipZone.ShowTooltip(Strings.T(title), Strings.T(body), 0.7f);
            if (_tip == null) return;
            // The zone leaves the panel where it was made: it goes beside the rows as drawn (a checkbox's parts sit well
            // off its origin), TipWidth of the frame wide, and nearer to the camera than the buttons, which it can cover.
            var tr = _tip.transform;
            LayerUtils.SetLayer(_tip.gameObject, _root.layer);
            tr.rotation = _root.transform.rotation;
            tr.localScale = Vector3.one;
            var frame = Bounds(Find(_root.transform, "OptionFrame"));
            var tip = Bounds(tr);
            if (frame.size.x > 0f && tip.size.x > 0f) tr.localScale = Vector3.one * (TipWidth * frame.size.x / tip.size.x);
            var box = _noAskDelete.transform.position;
            float x = frame.size.x > 0f ? frame.center.x + frame.size.x * 0.25f : box.x;
            tr.position = new Vector3(x, box.y + 2f, z);
            tip = Bounds(tr);
            var button = Bounds(Find(_root.transform, "RestoreDefaultButton"));
            float raise = Mathf.Clamp(button.max.y + 0.5f - tip.min.y, 0f, 2f * button.size.y);
            tr.position += new Vector3(x - tip.center.x, raise, z - (above ? tip.min.z : tip.center.z));
        }

        private const float TipWidth = 0.34f;

        /// <summary>The world bounds of the renderers under t (empty if none).</summary>
        private static Bounds Bounds(Transform t)
        {
            var b = new Bounds();
            bool any = false;
            if (t == null) return b;
            foreach (var r in t.GetComponentsInChildren<Renderer>())
            {
                if (!any) { b = r.bounds; any = true; }
                else b.Encapsulate(r.bounds);
            }
            return b;
        }

        private static void HideTip()
        {
            if (_tipZone != null) _tipZone.HideTooltip();
            _tip = null;
        }

        private static void ShowKept(int kept)
        {
            if (_keepLabel != null) _keepLabel.Text = Strings.N("options.kept", kept, Texts.Number(kept * MbPerGame, "0"));
        }

        private static void OnKeptReleased()
        {
            int kept = ToKept(_keep.GetValue());
            _keep.SetValue(ToUnit(kept));
            int was = Plugin.KeepGames.Value;
            if (kept == was) return;
            int drop = ReplaysUi.RealGames - kept;
            if (kept > was || drop <= 0)
            {
                Plugin.KeepGames.Value = kept;
                return;
            }
            ConfirmPopup.Ask(Strings.T("options.keepFewer.title"), Strings.N("options.keepFewer.body", drop), Strings.T("options.delete"),
                () =>
                {
                    Plugin.KeepGames.Value = kept;
                    ReplayServerProcess.ScanCatalog();
                },
                () =>
                {
                    _keep.SetValue(ToUnit(Plugin.KeepGames.Value));
                    ShowKept(Plugin.KeepGames.Value);
                });
        }

        private static void ChangeFolder()
        {
            Hide();
            ReplaysUi.ChangeSavedDir();
        }

        /// <summary>The saved and imported games' folder in Explorer (the imported one alone while none is chosen).</summary>
        private static void OpenFolder()
        {
            string dir = ReplayLibrary.HasSavedDir ? ReplayLibrary.SavedRoot : ReplayLibrary.ImportedDir;
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = false });
            }
            catch (Exception e) { Plugin.Log.LogWarning("Replay settings: can't open " + dir + ": " + e.Message); }
        }

        private static Transform Find(Transform root, string name)
        {
            if (root == null) return null;
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (t.name == name) return t;
            return null;
        }
    }
}
