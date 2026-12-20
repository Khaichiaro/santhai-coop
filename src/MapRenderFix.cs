using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Some of the game's maps have parts whose shader can't run (Unity draws those bright pink: the ground of the ufo
    /// map does it even with no one else around). A little after each map loads, such parts get the game's own sprite
    /// material instead, keeping their picture and colour; the ones with no picture are hidden. Each is logged.
    /// </summary>
    internal class MapRenderFix : MonoBehaviour
    {
        private int _scene = -1;
        private float _at1 = -1f, _at2 = -1f;
        private readonly Dictionary<Material, Material> _fixed = new Dictionary<Material, Material>();
        private Material _missingFix;

        private static string Path(Transform t)
        {
            string p = t.name;
            for (var x = t.parent; x != null; x = x.parent) p = x.name + "/" + p;
            return p;
        }

        /// <summary>For the debug window: what is drawn on screen now (to find a part that shows wrong).</summary>
        internal static string DumpOnScreen()
        {
            var cam = Camera.main;
            var sb = new System.Text.StringBuilder($"On screen in {SceneManager.GetActiveScene().name}" + (cam != null ? $" (camera {cam.name} at {cam.transform.position.x:0},{cam.transform.position.y:0})" : "") + ":\n");
            int n = 0;
            foreach (var r in FindObjectsOfType<Renderer>())
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                if (cam != null && !r.isVisible) continue;
                var b = r.bounds;
                var names = new List<string>();
                foreach (var m in r.sharedMaterials)
                    names.Add(m == null ? "(none)" : $"{m.name}/{(m.shader != null ? m.shader.name : "no shader")}{(m.shader != null && !m.shader.isSupported ? " UNSUPPORTED" : "")}" +
                              (m.HasProperty("_Color") ? $" c={m.color.r:0.00},{m.color.g:0.00},{m.color.b:0.00}" : "") +
                              (m.HasProperty("_MainTex") && m.mainTexture != null ? $" tex={m.mainTexture.name}" : ""));
                string sprite = r is SpriteRenderer sr ? $" sprite={(sr.sprite != null ? sr.sprite.name : "none")} col={sr.color.r:0.00},{sr.color.g:0.00},{sr.color.b:0.00}" : "";
                sb.Append($"  {Path(r.transform)} [{r.GetType().Name}] layer={r.sortingLayerName}/{r.sortingOrder} at {b.center.x:0},{b.center.y:0} size {b.size.x:0}x{b.size.y:0}{sprite} | {string.Join(", ", names)}\n");
                n++;
            }
            // pictures on canvases too (they aren't renderers)
            foreach (var g in FindObjectsOfType<UnityEngine.UI.Graphic>())
            {
                if (g == null || !g.enabled || !g.gameObject.activeInHierarchy || g.canvas == null) continue;
                var m = g.materialForRendering;
                bool bad = m == null || m.shader == null || !m.shader.isSupported || m.shader.name == "Hidden/InternalErrorShader";
                if (!bad && g.canvas.renderMode == RenderMode.ScreenSpaceOverlay) continue; // the game's own menus: only odd ones
                sb.Append($"  UI {Path(g.transform)} [{g.GetType().Name}] canvas={g.canvas.name}/{g.canvas.renderMode} col={g.color.r:0.00},{g.color.g:0.00},{g.color.b:0.00},{g.color.a:0.00} | " +
                          $"{(m == null ? "(none)" : m.name + "/" + (m.shader != null ? m.shader.name : "no shader"))}{(bad ? " BROKEN" : "")}\n");
                n++;
            }
            sb.Append($"  ({n} parts)");
            Plugin.Log.LogInfo(sb.ToString());
            return Lang.T($"จดสิ่งที่อยู่บนจอ {n} ชิ้นลง log แล้ว", $"Wrote {n} things on screen to the log");
        }

        private void OnEnable() => SceneManager.sceneLoaded += OnLoaded;
        private void OnDisable() => SceneManager.sceneLoaded -= OnLoaded;

        /// <summary>Right when a map has loaded (before its first picture), so the pink never shows.</summary>
        private void OnLoaded(Scene sc, LoadSceneMode mode) => Sweep(sc.name);

        /// <summary>Text (TextMeshPro): its extra font parts get their material only when a letter needs them - not ours to touch.</summary>
        private static bool IsText(Renderer r)
        {
            // a text's extra glyph layer (its material comes when the text needs it)
            if (r.name.StartsWith("TMP SubMesh") || r.name.StartsWith("TMP UI SubObject")) return true;
            foreach (var c in r.GetComponents<Component>())
            {
                string n = c != null ? c.GetType().Name : null;
                if (n != null && (n.StartsWith("TMP") || n.StartsWith("TextMesh"))) return true;
            }
            return false;
        }

        private void Update()
        {
            var sc = SceneManager.GetActiveScene();
            if (sc.handle != _scene)
            {
                _scene = sc.handle;
                _at1 = Time.unscaledTime + 1.5f;
                _at2 = Time.unscaledTime + 6f;
            }
            if (Santhai.IsLoadingScene) return;
            if (_at1 > 0f && Time.unscaledTime >= _at1) { _at1 = -1f; Sweep(sc.name); }
            if (_at2 > 0f && Time.unscaledTime >= _at2) { _at2 = -1f; Sweep(sc.name); }
        }

        private static bool Broken(Material m)
        {
            if (m == null) return false;
            var sh = m.shader;
            return sh == null || sh.name == "Hidden/InternalErrorShader" || !sh.isSupported;
        }

        private Shader SpriteShader()
        {
            var d = Santhai.gameData != null ? Santhai.gameData.DefaultMaterialSprite : null;
            if (d != null && d.shader != null && d.shader.isSupported) return d.shader;
            return Shader.Find("Sprites/Default");
        }

        private void Sweep(string scene)
        {
            try
            {
                Shader good = null;
                int swapped = 0, hidden = 0;
                var notes = new List<string>();
                foreach (var r in FindObjectsOfType<Renderer>())
                {
                    if (r == null || !r.enabled || IsText(r)) continue;
                    var mats = r.sharedMaterials;
                    // sprites, sprite shapes and tilemaps bring their own picture; a plain mesh needs the material's
                    string kind = r.GetType().Name;
                    bool ownPicture = r is SpriteRenderer || kind == "SpriteShapeRenderer" || kind == "TilemapRenderer";
                    bool changed = false, blank = false;
                    for (int i = 0; i < mats.Length; i++)
                    {
                        var m = mats[i];
                        if (m == null)
                        {
                            // its material is missing altogether (Unity draws that pink too)
                            notes.Add($"{Path(r.transform)} [{kind}] material missing" + (ownPicture ? " -> the game's sprite material" : " -> hidden (no picture)"));
                            if (!ownPicture) { blank = true; continue; }
                            if (_missingFix == null) { if (good == null) good = SpriteShader(); if (good == null) continue; _missingFix = new Material(good) { name = "missing (co-op fix)" }; }
                            mats[i] = _missingFix; changed = true;
                            continue;
                        }
                        if (!Broken(m)) continue;
                        if (!_fixed.TryGetValue(m, out var rep))
                        {
                            Texture tex = m.HasProperty("_MainTex") ? m.mainTexture : null;
                            if (tex == null && !ownPicture) { rep = null; }
                            else
                            {
                                if (good == null) good = SpriteShader();
                                if (good == null) continue;
                                rep = new Material(good) { name = m.name + " (co-op fix)" };
                                if (tex != null) rep.mainTexture = tex;
                                if (m.HasProperty("_Color")) rep.color = m.color;
                                rep.renderQueue = m.renderQueue;
                            }
                            _fixed[m] = rep;
                            notes.Add($"{Path(r.transform)} [{kind}] material '{m.name}' shader '{(m.shader != null ? m.shader.name : "none")}'" +
                                      (rep != null ? " -> the game's sprite material" : " -> hidden (no picture)"));
                        }
                        if (rep == null) { blank = true; continue; }
                        mats[i] = rep; changed = true;
                    }
                    if (changed) { r.sharedMaterials = mats; swapped++; }
                    else if (blank) { r.enabled = false; hidden++; }
                }
                if (notes.Count > 0 || swapped > 0 || hidden > 0)
                    Plugin.Log.LogInfo($"Map {scene}: parts the game can't draw (pink): {swapped} given the game's sprite material, {hidden} hidden. {string.Join(" | ", notes)}");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pink map parts: {e.Message}"); }
        }
    }
}
