using UnityEngine;
using UnityEngine.UI;

namespace SanthaiCoop
{
    /// <summary>
    /// A black screen after a map load while other players are in the world: it stays until the game's own after-load
    /// guard (3 s) is over and the shared state (villagers, monsters, ground items, placed things...) has been put on
    /// the map, then fades. Our own villagers / monsters showing for a moment and then swapped for the ones of the
    /// player who controls the map happen behind it.
    /// </summary>
    internal static class LoadCover
    {
        private const float AfterGuard = 0.5f;  // the shared state's first round after the guard
        private const float MaxCover = 7f;      // never longer than this after the map stands
        private const float Fade = 0.35f;

        private static GameObject _root;
        private static CanvasGroup _group;
        private static Text _text;
        private static float _since = -1f, _guardOver = -1f;
        private static bool _fading;

        /// <summary>The new map stands (the game starts its 3-second guard).</summary>
        internal static void OnMapStands()
        {
            try
            {
                if (Plugin.LoadCoverOn != null && !Plugin.LoadCoverOn.Value) return;
                if (!ShouldCover()) return;
                if (_root == null) Build();
                if (_text != null && _text.font == null && CoopUI.GameFont != null) _text.font = CoopUI.GameFont;
                _since = Time.unscaledTime; _guardOver = -1f; _fading = false;
                _group.alpha = 1f;
                _root.SetActive(true);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Load cover: {e.Message}"); }
        }

        /// <summary>Every frame.</summary>
        internal static void Tick()
        {
            if (_root == null || !_root.activeSelf) return;
            float now = Time.unscaledTime;
            // another map load (the game's own loading screen takes over) or back in the menu: off at once
            if (CoopFlow.InMenu || CoopFlow.Loading) { Hide(); return; }
            if (_fading)
            {
                _group.alpha -= Time.unscaledDeltaTime / Fade;
                if (_group.alpha <= 0f) Hide();
                return;
            }
            if (!Santhai.IsLoadingScene && _guardOver < 0f) _guardOver = now;
            bool ready = _guardOver >= 0f && now - _guardOver >= AfterGuard;
            if (ready || now - _since >= MaxCover)
            {
                if (!ready) Plugin.Log.LogInfo($"Load cover: lifted after {MaxCover:0} s (the game's after-load guard still on).");
                _fading = true;
            }
        }

        private static void Hide()
        {
            _fading = false;
            if (_root != null) _root.SetActive(false);
        }

        /// <summary>In the shared world with someone else playing in it (alone nothing gets swapped).</summary>
        private static bool ShouldCover()
        {
            var s = CoopSession.Instance;
            if (!CoopFlow.InSharedSession || s == null || PlayerSync.Instance == null) return false;
            foreach (var m in s.Members)
                if (m != s.Me && PlayerSync.Instance.InWorld(m.m_SteamID)) return true;
            return false;
        }

        private static void Build()
        {
            _root = new GameObject("SanthaiCoop LoadCover");
            Object.DontDestroyOnLoad(_root);
            var canvas = _root.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 32000;
            var scaler = _root.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            _root.AddComponent<GraphicRaycaster>(); // (no clicks reach the game's buttons under it)
            _group = _root.AddComponent<CanvasGroup>();
            _group.interactable = false;
            _group.blocksRaycasts = true;

            var black = new GameObject("Black", typeof(RectTransform));
            black.transform.SetParent(_root.transform, false);
            var img = black.AddComponent<Image>();
            img.color = Color.black;
            var rt = img.rectTransform;
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = Vector2.zero; rt.offsetMax = Vector2.zero;

            var tgo = new GameObject("Text", typeof(RectTransform));
            tgo.transform.SetParent(_root.transform, false);
            _text = tgo.AddComponent<Text>();
            _text.font = CoopUI.GameFont;
            _text.text = Lang.T("กำลังรับข้อมูลแมพจากเพื่อน...", "Getting the map from your friend...");
            _text.fontSize = 30;
            _text.alignment = TextAnchor.LowerRight;
            _text.color = new Color(1f, 1f, 1f, 0.55f);
            _text.raycastTarget = false;
            var trt = _text.rectTransform;
            trt.anchorMin = new Vector2(0.5f, 0f); trt.anchorMax = new Vector2(1f, 0f); trt.pivot = new Vector2(1f, 0f);
            trt.anchoredPosition = new Vector2(-40f, 30f); trt.sizeDelta = new Vector2(0f, 60f);
            _root.SetActive(false);
        }
    }
}
