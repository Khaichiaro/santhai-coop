using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Random buff boxes: the "?" crate (<see cref="Ruin"/>, rolled by every machine on map load at a random place)
    /// and <see cref="BuffPicking"/> pickups. Only the map's controller's boxes count: it sends where they are (once a
    /// second), everyone else removes their own rolls and shows copies there. Whoever touches a box gets the buff (the
    /// game's own pickup), and the box is gone for everybody.
    /// </summary>
    internal static class BuffBoxSync
    {
        private const byte KindRuin = 0, KindPick = 1;

        private static float _nextSend;
        private static readonly Dictionary<int, Component> _copies = new Dictionary<int, Component>(); // controller id -> ours
        private static readonly Dictionary<Component, int> _idOfCopy = new Dictionary<Component, int>();
        private static int _scene = -1;
        private static readonly HashSet<string> _noTemplateLogged = new HashSet<string>();
        private static string _lastLog = "";

        private static CoopSession S => CoopSession.Instance;
        private static bool Controller => MonsterSync.MapController != 0 && !MonsterSync.PuppetMode;

        private static List<(Component box, byte kind)> Boxes()
        {
            var list = new List<(Component, byte)>();
            foreach (var r in Object.FindObjectsOfType<Ruin>()) if (r != null) list.Add((r, KindRuin));
            foreach (var b in Object.FindObjectsOfType<BuffPicking>()) if (b != null) list.Add((b, KindPick));
            return list;
        }

        private static float _nextOwnCheck;

        internal static void Tick()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _scene) { _scene = scene.handle; _copies.Clear(); _idOfCopy.Clear(); _lastLog = ""; }
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            if (MonsterSync.PuppetMode)
            {
                if (Time.unscaledTime < _nextOwnCheck) return;
                _nextOwnCheck = Time.unscaledTime + 0.5f; // (looking for boxes every frame cost a lot)
                // Our own rolls would be a second, unshared set.
                foreach (var (b, _) in Boxes())
                    if (!_idOfCopy.ContainsKey(b)) { Plugin.Log.LogInfo($"Removed our own {b.GetType().Name} roll (the map's controller decides the boxes here)."); Object.Destroy(b.gameObject); }
                return;
            }
            if (!Controller || Time.unscaledTime < _nextSend) return;
            _nextSend = Time.unscaledTime + 1f;
            var boxes = Boxes();
            using var w = Protocol.BeginOwned(MsgType.BuffBoxes, S.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write((byte)Mathf.Min(boxes.Count, 255));
            for (int i = 0; i < boxes.Count && i < 255; i++)
            {
                var (b, kind) = boxes[i];
                var p = b.transform.position;
                w.Write(b.GetInstanceID()); w.Write(kind); w.Write(p.x); w.Write(p.y); w.Write(p.z);
            }
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: false);
            string log = $"Buff boxes in {HomeMaps.Current}: {boxes.Count} (sent to the others here)";
            if (log != _lastLog) { _lastLog = log; Plugin.Log.LogInfo(log); }
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string scene = r.ReadString();
                if (scene != HomeMaps.Current || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
                if ((MsgType)data[0] == MsgType.BuffBoxTaken)
                {
                    // Someone took one of ours (we control the map): it's gone, without a buff for us.
                    int taken = r.ReadInt32();
                    if (!Controller) return;
                    foreach (var (b, _) in Boxes())
                        if (b.GetInstanceID() == taken) { Object.Destroy(b.gameObject); Plugin.Log.LogInfo("A buff box here was picked up by another player."); }
                    return;
                }
                if (!MonsterSync.PuppetMode || owner != MonsterSync.MapController) return;
                int n = r.ReadByte();
                var seen = new HashSet<int>();
                for (int i = 0; i < n; i++)
                {
                    int id = r.ReadInt32();
                    byte kind = r.ReadByte();
                    var pos = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    seen.Add(id);
                    if (_copies.TryGetValue(id, out var have) && have != null) continue;
                    // BuffPicking removes itself for whoever already has a buff: don't keep re-making it then.
                    if (kind == KindPick && Santhai.gameData != null && Santhai.gameData.Buffer != null && Santhai.gameData.Buffer.Buffed.Count > 0) continue;
                    var copy = MakeCopy(kind, pos);
                    if (copy == null) continue;
                    _copies[id] = copy; _idOfCopy[copy] = id;
                }
                foreach (var kv in new List<KeyValuePair<int, Component>>(_copies))
                    if (!seen.Contains(kv.Key))
                    {
                        if (kv.Value != null) { _idOfCopy.Remove(kv.Value); Object.Destroy(kv.Value.gameObject); }
                        _copies.Remove(kv.Key);
                    }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Buff box sync: {e.Message}"); }
        }

        private static Component MakeCopy(byte kind, Vector3 pos)
        {
            GameObject template = null;
            if (kind == KindRuin)
            {
                var ruin = Santhai.sceneLoader != null ? Santhai.sceneLoader.RuinForPick : null;
                if (ruin != null) template = ruin.gameObject;
            }
            else
                foreach (var b in Resources.FindObjectsOfTypeAll<BuffPicking>())
                    if (b != null && !_idOfCopy.ContainsKey(b)) { template = b.gameObject; if (!b.gameObject.scene.IsValid()) break; }
            string what = kind == KindRuin ? "Ruin" : "BuffPicking";
            if (template == null)
            {
                if (_noTemplateLogged.Add(what)) Plugin.Log.LogInfo($"The map's controller has a {what} box, but there is no prefab for it here: not shown.");
                return null;
            }
            var go = Object.Instantiate(template, pos, Quaternion.identity);
            go.SetActive(true);
            SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
            if (kind == KindRuin)
            {
                go.SendMessageUpwards("OnStart", SendMessageOptions.DontRequireReceiver); // as the game does when it rolls one
                var parent = Santhai.SceneConfig != null ? Santhai.SceneConfig.SpawnRuinParrent : null;
                if (parent != null) go.transform.SetParent(parent, true);
                go.transform.position = pos;
            }
            Plugin.Log.LogInfo($"Showing a {what} box of the map's controller at {pos.x:0},{pos.y:0}.");
            return kind == KindRuin ? (Component)go.GetComponent<Ruin>() : go.GetComponent<BuffPicking>();
        }

        private static void OnTouched(Component box, Collider2D collision)
        {
            try
            {
                if (collision == null || collision.tag != "Player" || collision.GetComponent<PlayerProxy>() != null) return;
                if (!_idOfCopy.TryGetValue(box, out int id)) return;
                var s = S;
                if (s == null) return;
                using var w = Protocol.BeginOwned(MsgType.BuffBoxTaken, s.Me.m_SteamID, out var ms);
                w.Write(HomeMaps.Current);
                w.Write(id);
                w.Flush();
                s.SendOwned(ms.ToArray(), reliable: true);
                Plugin.Log.LogInfo("Picked up a buff box of the map's controller.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Buff box pickup: {e.Message}"); }
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>We picked up a copy: the controller's box goes away (we get the buff from the game as usual).</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(BuffPicking), "OnTriggerEnter2D")]
            private static void BeforePick(BuffPicking __instance, Collider2D collision) => OnTouched(__instance, collision);

            [HarmonyPrefix, HarmonyPatch(typeof(Ruin), "OnTriggerEnter2D")]
            private static void BeforeRuin(Ruin __instance, Collider2D collision) => OnTouched(__instance, collision);
        }
    }
}
