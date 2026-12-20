using System.Collections.Generic;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace SanthaiCoop
{
    /// <summary>
    /// Freer display settings, added to the game's own settings dialog (GUISetting):
    /// - "ระยะกล้อง" (camera distance): the game clamps the camera to z -15..-5; we allow down to <see cref="CameraFarZ"/>
    ///   and widen the game's slider to match. The game saves it as usual (SIZE_Z).
    /// - "ขนาด UI ทั้งหมด" (whole UI size, 50-150%): a new slider row that scales every CanvasScaler, plus our own
    ///   IMGUI (F8, chat, name tags). Saved in the mod's config.
    /// </summary>
    internal class DisplaySettings : MonoBehaviour
    {
        // Game's own limit was -15. Past ~-32 a full-screen effect (the 2D lighting layer, sized for the normal
        // camera distance) no longer covers the view and shows as a dark rectangle, so stop at -30 (2x the view).
        public const float CameraFarZ = -30f;
        public const float CameraNearZ = -5f;   // unchanged (the game resets anything closer)
        public const float MinUiScale = 0.5f, MaxUiScale = 1.5f;

        /// <summary>Current whole-UI scale (1 = game default).</summary>
        public static float UiScale => Mathf.Clamp(Plugin.UiScale.Value, MinUiScale, MaxUiScale);

        private static float _pendingUiScale = -1f;
        private readonly Dictionary<int, (Vector2 res, float factor)> _original = new Dictionary<int, (Vector2, float)>();
        private float _applied = -1f, _nextScan;

        private void OnEnable() => SceneManager.sceneLoaded += OnSceneLoaded;
        private void OnDisable() => SceneManager.sceneLoaded -= OnSceneLoaded;
        private void OnSceneLoaded(Scene s, LoadSceneMode m) => _nextScan = 0f;

        /// <summary>Called by the slider; applied when the mouse button is released so the dialog doesn't move under the cursor.</summary>
        public static void SetUiScalePending(float value) => _pendingUiScale = Mathf.Clamp(value, MinUiScale, MaxUiScale);

        private void Update()
        {
            if (_pendingUiScale > 0f && !Input.GetMouseButton(0))
            {
                Plugin.UiScale.Value = Mathf.Round(_pendingUiScale * 100f) / 100f;
                _pendingUiScale = -1f;
            }

            // Re-apply when the value changes, and every second to catch canvases that appear later (popups, new scenes).
            if (Mathf.Approximately(_applied, UiScale) && Time.unscaledTime < _nextScan) return;
            _nextScan = Time.unscaledTime + 1f;
            _applied = UiScale;
            ApplyToCanvases(UiScale);
        }

        private static bool FrontScene(string name) => name == "menu" || name.StartsWith("loading");

        private void ApplyToCanvases(float scale)
        {
            foreach (var scaler in Resources.FindObjectsOfTypeAll<CanvasScaler>())
            {
                if (scaler == null || !scaler.gameObject.scene.IsValid()) continue; // skip prefabs/assets
                int id = scaler.GetInstanceID();
                if (!_original.TryGetValue(id, out var orig))
                {
                    orig = (scaler.referenceResolution, scaler.scaleFactor);
                    _original[id] = orig;
                }
                // the front page and the loading screens stay as the game made them: their layouts are made for the
                // game's own canvas size (e.g. the settings window's list is stretched across it with fixed edges: on a
                // bigger canvas it slid behind the buttons)
                float s = FrontScene(scaler.gameObject.scene.name) ? 1f : scale;
                switch (scaler.uiScaleMode)
                {
                    case CanvasScaler.ScaleMode.ScaleWithScreenSize:
                        var res = orig.res / s; // bigger reference = smaller UI
                        if (scaler.referenceResolution != res) scaler.referenceResolution = res;
                        break;
                    case CanvasScaler.ScaleMode.ConstantPixelSize:
                        float f = orig.factor * s;
                        if (!Mathf.Approximately(scaler.scaleFactor, f)) scaler.scaleFactor = f;
                        break;
                }
            }
            if (_original.Count > 2000) _original.Clear(); // destroyed canvases from many scene loads
        }

        // ------------------------------------------------------------------ settings dialog

        private const string RowName = "SliderUIScale";
        private const string FriendRowName = "SliderFriendVolume";

        /// <summary>Widen the camera slider and add the whole-UI row (once per dialog instance).</summary>
        internal static void PrepareDialog(GUISetting dlg)
        {
            if (dlg.ZoomCamera != null)
            {
                dlg.ZoomCamera.minValue = CameraFarZ;
                dlg.ZoomCamera.maxValue = CameraNearZ;
            }
            if (dlg.GUISize == null) return;

            Transform container = dlg.GUISize.transform.parent;
            if (container.Find(RowName) != null) return;

            var src = (RectTransform)dlg.GUISize.transform;
            float step = dlg.ZoomCamera != null
                ? ((RectTransform)dlg.ZoomCamera.transform).anchoredPosition.y - src.anchoredPosition.y
                : 78f;

            GameObject row = Instantiate(dlg.GUISize.gameObject, container, false);
            row.name = RowName;
            var rt = (RectTransform)row.transform;
            rt.anchoredPosition = src.anchoredPosition - new Vector2(0f, step);

            var slider = row.GetComponent<Slider>();
            slider.onValueChanged = new Slider.SliderEvent(); // drop the game's OnChangeGUISize
            slider.minValue = MinUiScale;
            slider.maxValue = MaxUiScale;
            slider.value = UiScale;
            slider.onValueChanged.AddListener(SetUiScalePending);
            var snap = row.GetComponent<SliderSnap>();
            if (snap != null) snap.SnapInterval = 0.05f;
            foreach (var t in row.GetComponentsInChildren<Text>(true)) t.name = "TextUIScale";

            // "เสียงเพื่อน": how loud the other players' sounds are here (their footsteps, hits, digging...).
            GameObject vrow = Instantiate(dlg.GUISize.gameObject, container, false);
            vrow.name = FriendRowName;
            ((RectTransform)vrow.transform).anchoredPosition = src.anchoredPosition - new Vector2(0f, step * 2f);
            var vs = vrow.GetComponent<Slider>();
            vs.onValueChanged = new Slider.SliderEvent();
            vs.minValue = 0f; vs.maxValue = 1f;
            vs.value = Mathf.Clamp01(Plugin.FriendVolume.Value);
            vs.onValueChanged.AddListener(v => Plugin.FriendVolume.Value = Mathf.Round(Mathf.Clamp01(v) * 100f) / 100f);
            var vsnap = vrow.GetComponent<SliderSnap>();
            if (vsnap != null) vsnap.SnapInterval = 0.05f;
            foreach (var t in vrow.GetComponentsInChildren<Text>(true)) t.name = "TextFriendVolume";

            // Make the dialog one row taller and move everything below the sliders down by that much.
            Transform settings = container.parent;
            float d = Mathf.Abs(settings.InverseTransformVector(container.TransformVector(new Vector3(0f, step, 0f))).y);
            d *= 2f; // two rows of ours
            if (settings.Find("BG") is RectTransform bg)
            {
                bg.sizeDelta += new Vector2(0f, d);
                bg.anchoredPosition -= new Vector2(0f, d / 2f);
            }
            foreach (var name in new[] { "Buttons", "SaveObj" })
                if (settings.Find(name) is RectTransform moved) moved.anchoredPosition -= new Vector2(0f, d);

            Plugin.Log.LogInfo("Added the whole-UI size slider to the settings dialog.");
        }

        internal static void UpdateLabels(GUISetting dlg)
        {
            bool th = Santhai.Language == Santhai.GameLanguage.TH;
            if (dlg.TextZoomCamera != null && dlg.ZoomCamera != null)
                dlg.TextZoomCamera.text = (th ? "ระยะกล้อง " : "Camera Distance ") + $"{-dlg.ZoomCamera.value:F0}";

            Transform container = dlg.GUISize != null ? dlg.GUISize.transform.parent : null;
            var row = container != null ? container.Find(RowName) : null;
            if (row == null) return;
            var slider = row.GetComponent<Slider>();
            var label = row.GetComponentInChildren<Text>(true);
            if (slider != null && label != null)
                label.text = (th ? "ขนาด UI ทั้งหมด " : "UI Size ") + $"{slider.value * 100f:F0} %";
            var vrow = container.Find(FriendRowName);
            var vs = vrow != null ? vrow.GetComponent<Slider>() : null;
            var vl = vrow != null ? vrow.GetComponentInChildren<Text>(true) : null;
            if (vs != null && vl != null) vl.text = (th ? "เสียงเพื่อน " : "Friends' Sounds ") + $"{vs.value * 100f:F0} %";
        }

        internal static void SyncRowValue(GUISetting dlg)
        {
            var row = dlg.GUISize != null ? dlg.GUISize.transform.parent.Find(RowName) : null;
            var slider = row != null ? row.GetComponent<Slider>() : null;
            if (slider != null) slider.SetValueWithoutNotify(UiScale);
            var vrow = dlg.GUISize != null ? dlg.GUISize.transform.parent.Find(FriendRowName) : null;
            var vs = vrow != null ? vrow.GetComponent<Slider>() : null;
            if (vs != null) vs.SetValueWithoutNotify(Mathf.Clamp01(Plugin.FriendVolume.Value));
        }
    }

    [HarmonyPatch(typeof(GUISetting))]
    internal static class SettingsDialogPatches
    {
        // Prefix: widen the camera slider BEFORE the game's loadSetting assigns the saved value (it would clamp it).
        [HarmonyPrefix, HarmonyPatch("OnEnable")]
        private static void BeforeEnable(GUISetting __instance)
        {
            try { DisplaySettings.PrepareDialog(__instance); }
            catch (System.Exception e) { Plugin.Log.LogError($"Display settings setup failed: {e}"); }
        }

        [HarmonyPostfix, HarmonyPatch("OnEnable")]
        private static void AfterEnable(GUISetting __instance)
        {
            try { DisplaySettings.SyncRowValue(__instance); } catch { }
        }

        // The game rewrites the slider labels every frame; ours go on top.
        [HarmonyPostfix, HarmonyPatch("Update")]
        private static void AfterUpdate(GUISetting __instance)
        {
            if (!__instance.gameObject.activeSelf) return;
            try { DisplaySettings.UpdateLabels(__instance); } catch { }
        }
    }

    /// <summary>
    /// SideScrollCamera.LateUpdate does PlayingOffset.z = Mathf.Clamp(Santhai.ZCamera, -15f, -5f).
    /// Replace the -15 limit so the camera can go further out.
    /// </summary>
    [HarmonyPatch(typeof(SideScrollCamera), "LateUpdate")]
    internal static class CameraDistancePatch
    {
        /// <summary>
        /// The camera moves by CameraOffset, which the game only copies from PlayingOffset at certain moments; keep the
        /// distance in sync while following the player so the setting applies right away (NPC close-ups untouched).
        /// </summary>
        private static void Prefix(SideScrollCamera __instance)
        {
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null || __instance.FocusObject == null) return;
            var player = pm.Player.gameObject;
            var parent = pm.Player.transform.parent != null ? pm.Player.transform.parent.gameObject : null;
            if (__instance.FocusObject != player && __instance.FocusObject != parent) return;
            if (__instance.PlayingOffset.z < 0f && !Mathf.Approximately(__instance.CameraOffset.z, __instance.PlayingOffset.z))
                __instance.CameraOffset.z = __instance.PlayingOffset.z;
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var clamp = AccessTools.Method(typeof(Mathf), nameof(Mathf.Clamp), new[] { typeof(float), typeof(float), typeof(float) });
            var list = new List<CodeInstruction>(instructions);
            bool patched = false;
            for (int i = 0; i + 2 < list.Count; i++)
            {
                if (list[i].opcode == OpCodes.Ldc_R4 && list[i].operand is float a && a == -15f &&
                    list[i + 1].opcode == OpCodes.Ldc_R4 && list[i + 1].operand is float b && b == -5f &&
                    list[i + 2].Calls(clamp))
                {
                    list[i].operand = DisplaySettings.CameraFarZ;
                    patched = true;
                    break;
                }
            }
            if (!patched) Plugin.Log.LogWarning("Camera clamp not found in SideScrollCamera.LateUpdate; camera distance stays limited to the game's range.");
            return list;
        }
    }
}
