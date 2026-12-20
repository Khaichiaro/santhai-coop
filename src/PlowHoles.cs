using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// The buffalo's plow makes the same mounds a hoe makes: the hoe's mound (the one everyone else's game makes from the
    /// saved "DIGER" mound, and the plower's own game too after the map loads again), on the hoe's 1 m grid, fully dug. So the plowed field looks, keeps and is planted in like a hoed one on every screen. The game's
    /// own plow made a mound of its own (a different object) only on the plower's screen, between the hoe's spots.
    /// </summary>
    [HarmonyPatch]
    internal static class PlowHoles
    {
        private static bool _described;
        private static int _made, _deepened, _already;

        /// <summary>What the plow did since the last call (for the "done plowing" line).</summary>
        internal static string TakeSummary()
        {
            string t = $"mounds: {_made} new, {_deepened} dug deeper, {_already} spots had one already";
            _made = _deepened = _already = 0;
            return t;
        }

        private static GameObject HoeMound(int form)
        {
            var item = Santhai.itemManager != null ? Santhai.itemManager.GetItemDataByItemKey("DIGER") : null;
            var go = item != null && item.Mod != null ? item.Mod.GetSpawnObject(form) : null;
            return go != null && go.GetComponent<PlantHole>() != null && go.GetComponent<ObjectPlaced>() != null ? go : null;
        }

        private static string Describe(GameObject go)
        {
            if (go == null) return "none";
            var h = go.GetComponent<PlantHole>(); var op = go.GetComponent<ObjectPlaced>();
            return $"{go.name} (tag {go.tag}; mound lasts {(h != null ? h.LifeTimeMax.ToString("0") : "?")} s empty{(h != null && h.PermanenceHole ? ", permanent" : "")}; " +
                   $"object {(op != null && op.CanUpdate && op.LifeTime > 0f ? "wears out after " + op.LifeTime.ToString("0") : "doesn't wear out")}, key {op?.ItemKey}, form {op?.Form})";
        }

        [HarmonyPrefix, HarmonyPatch(typeof(AnimalDiger), "spawnDirt")]
        private static bool Before(AnimalDiger __instance, Vector3 position, Quaternion rotation)
        {
            try
            {
                if (__instance == null || __instance.DirtHole == null) return true;
                var own = __instance.DirtHole.GetComponent<ObjectPlaced>();
                int form = own != null ? own.Form : 0;
                var hoe = HoeMound(form);
                if (!_described)
                {
                    _described = true;
                    Plugin.Log.LogInfo($"Plowing: the game's plow mound {Describe(__instance.DirtHole)}; the hoe's {Describe(hoe)}" + (hoe == null ? ": the game's own is used." : ": the hoe's is used."));
                }
                if (hoe == null) return true;

                // where a hoe would dig here: the 1 m grid (at the height the game's plow uses: the buffalo's feet)
                var at = new Vector3(Santhai.Snap(position.x, 1f), position.y, position.z);

                // the dust as the game makes it (after looking for a mound: only mounds count, not this dust)
                if (__instance.DirtSmoke != null)
                {
                    var smoke = Object.Instantiate(__instance.DirtSmoke, position, rotation);
                    if (smoke != null)
                    {
                        var sc = smoke.transform.localScale;
                        smoke.transform.localScale = new Vector3(sc.x * __instance.transform.localScale.x, sc.y, sc.z);
                        Object.Destroy(smoke, 3f);
                    }
                }
                // a mound there already (hoed or plowed): dug through, not a second one
                foreach (var ph in Object.FindObjectsOfType<PlantHole>())
                {
                    if (ph == null || Vector2.Distance(ph.transform.position, at) >= 0.7f) continue;
                    if (ph.DigLevel < ph.DigLevelMax)
                    {
                        ph.DigLevel = ph.DigLevelMax;
                        ph.LifeTime = 0f;
                        PlacedSync.SendData(ph.GetComponentInParent<ObjectPlaced>());
                        _deepened++;
                    }
                    else _already++;
                    return false;
                }

                if (__instance.DigVFX != null) Object.Destroy(Object.Instantiate(__instance.DigVFX, at, rotation), 3f);
                var go = Object.Instantiate(hoe, at, Quaternion.identity);
                var hole = go.GetComponent<PlantHole>();
                if (hole != null) hole.DigLevel = hole.DigLevelMax;
                go.SendMessageUpwards("OnCreated", SendMessageOptions.DontRequireReceiver);
                var op = go.GetComponent<ObjectPlaced>();
                if (op != null)
                {
                    op.ApplyItemKey("DIGER");
                    op.ApplyForm(form);
                    Santhai.objectManager.CreateObject(op, op.Data);
                }
                if (_made++ < 3) Plugin.Log.LogInfo($"Plowed a mound at {at.x:0.0},{at.y:0.00} (the buffalo at {position.x:0.0},{position.y:0.00}).");
                return false;
            }
            catch (System.Exception e)
            {
                Plugin.Log.LogWarning($"Plowing (mound): {e.Message}");
                return true;
            }
        }
    }
}
