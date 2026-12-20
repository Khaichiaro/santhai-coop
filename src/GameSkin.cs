using System.Collections.Generic;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// The game's own UI pictures (its GUImain sheet), copied into small readable textures for our IMGUI windows, so
    /// the Mods page uses the same boxes, tick box and slider as the game's settings dialog. The game colours its boxes
    /// by tinting one grey picture; we do the same. If a picture can't be found, the caller falls back to plain colours.
    /// </summary>
    internal static class GameSkin
    {
        internal const string Button = "GUImain_3";        // bevelled box: buttons (khaki), pop-up frames (brown)
        internal const string Plate = "GUImain_4";         // smaller bevelled box
        internal const string Small = "GUImain_17";        // small box: scroll bar handle, toggle box
        internal const string Track = "GUImain_2";         // paper slider track (settings dialog)
        internal const string Knob = "GUImain_1024_6";     // round slider knob (settings dialog)
        internal const string CheckBox = "GUImain_1024_13"; // settings dialog check box
        internal const string Tick = "GUImain_37";         // its green tick

        private static readonly Dictionary<string, Sprite> _sprites = new Dictionary<string, Sprite>();
        private static readonly Dictionary<string, (Texture2D tex, RectOffset border)> _made = new Dictionary<string, (Texture2D, RectOffset)>();
        private static int _scannedFrame = -1;

        internal static Sprite Find(string name)
        {
            if (_sprites.TryGetValue(name, out var s) && s != null) return s;
            if (_scannedFrame == Time.frameCount) return null; // (one look per frame at most)
            _scannedFrame = Time.frameCount;
            _sprites.Clear();
            // the pictures the game's own UI uses (more than one sheet has a "GUImain_37"; the one on screen is the one we want)
            foreach (var img in Resources.FindObjectsOfTypeAll<UnityEngine.UI.Image>())
                if (img != null && img.gameObject.scene.IsValid() && img.sprite != null && img.sprite.name.StartsWith("GUImain") && !_sprites.ContainsKey(img.sprite.name))
                    _sprites[img.sprite.name] = img.sprite;
            return _sprites.TryGetValue(name, out s) ? s : null;
        }

        /// <summary>The picture, tinted and scaled, with its 9-slice border (scaled too).</summary>
        internal static bool Box(string name, Color tint, float scale, out Texture2D tex, out RectOffset border)
        {
            tex = null; border = null;
            string key = $"{name}|{tint}|{scale}";
            if (_made.TryGetValue(key, out var m) && m.tex != null) { tex = m.tex; border = m.border; return true; }
            var s = Find(name);
            if (s == null) return false;
            try
            {
                tex = Grab(s, scale);
                Tint(tex, tint);
                var b = s.border; // (left, bottom, right, top)
                border = new RectOffset(R(b.x * scale), R(b.z * scale), R(b.w * scale), R(b.y * scale));
                _made[key] = (tex, border);
                return true;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"Game UI picture {name}: {e.Message}");
                tex = null; border = null;
                return false;
            }
        }

        internal static Texture2D Pic(string name, Color tint, float scale) => Box(name, tint, scale, out var t, out _) ? t : null;

        /// <summary>The settings dialog's check box: empty and ticked, each also a little lighter for the mouse.</summary>
        internal static bool Check(out Texture2D box, out Texture2D boxHover, out Texture2D ticked, out Texture2D tickedHover)
        {
            box = boxHover = ticked = tickedHover = null;
            var bs = Find(CheckBox); var ts = Find(Tick);
            if (bs == null || ts == null) return false;
            try
            {
                box = Grab(bs, 1f);
                float fit = Mathf.Min(box.width * 0.82f / ts.textureRect.width, box.height * 0.82f / ts.textureRect.height);
                var tick = Grab(ts, fit);
                ticked = Clone(box);
                var bp = ticked.GetPixels32(); var tp = tick.GetPixels32();
                int ox = (box.width - tick.width) / 2, oy = (box.height - tick.height) / 2 + 1;
                for (int y = 0; y < tick.height; y++)
                for (int x = 0; x < tick.width; x++)
                {
                    int bx = x + ox, by = y + oy;
                    if (bx < 0 || by < 0 || bx >= box.width || by >= box.height) continue;
                    var t = tp[y * tick.width + x]; var c = bp[by * box.width + bx];
                    float a = t.a / 255f;
                    bp[by * box.width + bx] = new Color32((byte)(t.r * a + c.r * (1 - a)), (byte)(t.g * a + c.g * (1 - a)), (byte)(t.b * a + c.b * (1 - a)), (byte)Mathf.Max(t.a, c.a));
                }
                ticked.SetPixels32(bp); ticked.Apply();
                Object.Destroy(tick);
                boxHover = Clone(box); Tint(boxHover, new Color(1.15f, 1.15f, 1.15f));
                tickedHover = Clone(ticked); Tint(tickedHover, new Color(1.1f, 1.1f, 1.1f));
                return true;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"Game UI check box: {e.Message}");
                return false;
            }
        }

        /// <summary>Copies a sprite out of its (unreadable) sheet through the GPU.</summary>
        private static Texture2D Grab(Sprite s, float scale)
        {
            var src = s.texture; var r = s.textureRect;
            int w = Mathf.Max(1, Mathf.RoundToInt(r.width * scale)), h = Mathf.Max(1, Mathf.RoundToInt(r.height * scale));
            var rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32);
            rt.filterMode = FilterMode.Bilinear;
            Graphics.Blit(src, rt, new Vector2(r.width / src.width, r.height / src.height), new Vector2(r.x / src.width, r.y / src.height));
            var prev = RenderTexture.active;
            RenderTexture.active = rt;
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            t.ReadPixels(new Rect(0, 0, w, h), 0, 0);
            t.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            return t;
        }

        private static Texture2D Clone(Texture2D src)
        {
            var t = new Texture2D(src.width, src.height, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            t.SetPixels32(src.GetPixels32());
            t.Apply();
            return t;
        }

        private static void Tint(Texture2D t, Color c)
        {
            if (c == Color.white) return;
            var p = t.GetPixels32();
            for (int i = 0; i < p.Length; i++)
                p[i] = new Color32((byte)Mathf.Min(255f, p[i].r * c.r), (byte)Mathf.Min(255f, p[i].g * c.g), (byte)Mathf.Min(255f, p[i].b * c.b), (byte)Mathf.Min(255f, p[i].a * c.a));
            t.SetPixels32(p);
            t.Apply();
        }

        private static int R(float v) => Mathf.Max(0, Mathf.RoundToInt(v));
    }
}
