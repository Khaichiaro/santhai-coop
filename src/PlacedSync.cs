using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Phase 3: things placed in the world (furniture, buildings, chests, crops/seeds, traps) are the host's.
    /// The game keeps them all in ObjectPlacedManager.Objects and saves them as one text ("OBJ_&lt;character&gt;":
    /// itemKey|key|x,y,z|rx,ry,rz|data|form|created|scene|lastShowed|time|permanence&amp;...), reloaded on every map load.
    /// - The host sends that list (its own, in the same format) to friends when they connect and after each of its
    ///   map loads; a friend's game loads it instead of its own save while in the host's world.
    /// - Placing, removing (pick up / harvest) and data changes (chest contents, growth...) go out live to everyone;
    ///   whoever is in that map sees it at once, the others just update their list.
    /// </summary>
    internal static class PlacedSync
    {
        private static bool _applying;
        private static string _hostList;                  // guest: latest world list from the host (game format)
        private static readonly Dictionary<string, string> _lastData = new Dictionary<string, string>();
        private static float _nextDiff;

        private static CoopSession S => CoopSession.Instance;
        private static ObjectPlacedManager Mgr => Santhai.objectManager;
        private static bool Active => CoopFlow.InSharedWorld && S != null && S.Peers.Count > 0 && Mgr != null;

        /// <summary>Guest playing (or entering) the host's world with its multiplayer character.</summary>
        private static bool GuestInHostWorld
        {
            get
            {
                var s = S;
                if (s == null || !s.InLobby || s.IsHost || CoopFlow.Instance == null) return false;
                var st = CoopFlow.Instance.Stage;
                return st == CoopFlow.ClientStage.InHostWorld || st == CoopFlow.ClientStage.ChooseCharacter;
            }
        }

        private static string Scene => HomeMaps.MapIdOf(Santhai.sceneLoader != null ? Santhai.sceneLoader.SceneLoaded : SceneManager.GetActiveScene().name);

        // ================================================================== format (same as the game's save)

        private static string Line(string itemKey, string key, Vector3 p, Vector3 r, string data, int form, long created, string scene, long shown, long time, float perm) =>
            itemKey + "|" + key + "|" + p.x + "," + p.y + "," + p.z + "|" + r.x + "," + r.y + "," + r.z + "|" + (data ?? "") + "|" +
            form + "|" + created + "|" + scene + "|" + shown + "|" + time + "|" + perm;

        private static string LineOf(ObjectPlacedSaved o)
        {
            string data = o.Data; int form = o.Form; long shown = o.LastTimeShowed;
            var live = o.ObjectPlaced != null ? o.ObjectPlaced.GetComponent<ObjectPlaced>() : null;
            if (live != null) { data = live.Data; form = live.Form; shown = live.LastTimeShowed; }
            return Line(o.ItemKey, o.Key, o.Position, o.EulerRotation, data, form, o.CreateTime, o.Scene, shown, o.Time, o.Permanence);
        }

        /// <summary>The whole world's list, current data of what is spawned included (no random decay, unlike a save).</summary>
        private static string Serialize()
        {
            var sb = new StringBuilder();
            foreach (var o in Mgr.Objects)
            {
                var live = o.ObjectPlaced != null ? o.ObjectPlaced.GetComponent<ObjectPlaced>() : null;
                if (live != null) live.SendMessage("PrepareData", SendMessageOptions.DontRequireReceiver);
                sb.Append(LineOf(o)).Append('&');
            }
            return sb.ToString();
        }

        private static ObjectPlacedSaved Parse(string line)
        {
            var f = line.Split('|');
            if (f.Length < 8) return null;
            var o = new ObjectPlacedSaved { ItemKey = f[0], Key = f[1], Data = f[4], Scene = f[7] };
            o.Position = ParseV3(f[2]);
            o.EulerRotation = ParseV3(f[3]);
            int.TryParse(f[5], out o.Form);
            long.TryParse(f[6], out o.CreateTime);
            if (f.Length > 8) long.TryParse(f[8], out o.LastTimeShowed);
            if (f.Length > 9) long.TryParse(f[9], out o.Time);
            o.Permanence = 1f;
            if (f.Length > 10) float.TryParse(f[10], out o.Permanence);
            return o;
        }

        private static Vector3 ParseV3(string s)
        {
            var a = s.Split(',');
            var v = Vector3.zero;
            if (a.Length > 0) float.TryParse(a[0], out v.x);
            if (a.Length > 1) float.TryParse(a[1], out v.y);
            if (a.Length > 2) float.TryParse(a[2], out v.z);
            return v;
        }

        private static ObjectPlaced FindLive(string key)
        {
            foreach (var op in Object.FindObjectsOfType<ObjectPlaced>()) if (op.Key == key) return op;
            return null;
        }

        private static ObjectPlaced Spawn(ObjectPlacedSaved o)
        {
            var op = Santhai.itemManager != null
                ? Santhai.itemManager.SpawnObjectPlaced(o.ItemKey, o.Key, o.Position, o.EulerRotation, o.Data, o.Form, o.CreateTime)
                : null;
            if (op == null) return null;
            op.LastTimeShowed = o.LastTimeShowed;
            op.LoadData(o.Data);
            op.SetTimeSee();
            o.ObjectPlaced = op.gameObject;
            _lastData[o.Key] = o.Data;
            return op;
        }

        // ================================================================== full list

        /// <summary>Host -> one friend (or everyone): the whole world list.</summary>
        internal static void SendFull(Steamworks.CSteamID? to = null)
        {
            var s = S;
            if (s == null || !s.IsHost || !CoopFlow.LocalInWorld || Mgr == null || MpWorlds.CurrentWorld == null) return;
            byte[] text = Encoding.UTF8.GetBytes(Serialize());
            using var ms = new MemoryStream(text.Length + 16);
            using var w = new BinaryWriter(ms);
            w.Write((byte)MsgType.PlacedFull);
            w.Write(text.Length);
            w.Write(text);
            w.Flush();
            var data = ms.ToArray();
            if (to.HasValue) SteamTransport.Send(to.Value, data, data.Length, reliable: true);
            else s.Broadcast(data, reliable: true);
        }

        internal static void OnFull(byte[] data)
        {
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
                int n = r.ReadInt32();
                _hostList = Encoding.UTF8.GetString(r.ReadBytes(n));
                // Already standing in the world: make what's here match.
                if (GuestInHostWorld && CoopFlow.LocalInWorld && !Santhai.IsLoadingScene) Reconcile(_hostList);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (full list): {e.Message}"); }
        }

        /// <summary>Guest: replace our list with the host's and fix up what is spawned in this map.</summary>
        private static void Reconcile(string list)
        {
            var mgr = Mgr;
            if (mgr == null) return;
            var managedBefore = new HashSet<string>();
            foreach (var o in mgr.Objects) managedBefore.Add(o.Key);

            var wanted = new Dictionary<string, ObjectPlacedSaved>();
            foreach (var line in list.Split('&'))
            {
                if (string.IsNullOrEmpty(line)) continue;
                var o = Parse(line);
                if (o != null && !string.IsNullOrEmpty(o.Key)) wanted[o.Key] = o;
            }

            _applying = true;
            try
            {
                string scene = Scene;
                var live = new Dictionary<string, ObjectPlaced>();
                foreach (var op in Object.FindObjectsOfType<ObjectPlaced>())
                    if (!string.IsNullOrEmpty(op.Key)) live[op.Key] = op;

                // ours that the host doesn't have: gone
                foreach (var kv in live)
                    if (managedBefore.Contains(kv.Key) && !wanted.ContainsKey(kv.Key)) Object.Destroy(kv.Value.gameObject);

                mgr.Objects.Clear();
                foreach (var o in wanted.Values)
                {
                    mgr.AddMoreObject(o);
                    if (o.Scene != scene) continue;
                    if (live.TryGetValue(o.Key, out var op))
                    {
                        o.ObjectPlaced = op.gameObject;
                        if (op.Data != o.Data) { op.LoadData(o.Data); _lastData[o.Key] = o.Data; }
                    }
                    else Spawn(o);
                }
            }
            finally { _applying = false; }
        }

        // ================================================================== live changes

        private static void SendOwned(MsgType type, System.Action<BinaryWriter> body)
        {
            using var w = Protocol.BeginOwned(type, S.Me.m_SteamID, out var ms);
            body(w);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            if (!CoopFlow.InSharedWorld || Mgr == null) return;
            try
            {
                using var r = Protocol.OpenPayload(data);
                switch ((MsgType)data[0])
                {
                    case MsgType.PlacedAdd: ApplyAdd(Parse(r.ReadString())); break;
                    case MsgType.PlacedRemove: ApplyRemove(r.ReadString()); break;
                    case MsgType.PlacedData:
                    {
                        string key = r.ReadString(), value = r.ReadString();
                        long senderTime = r.ReadInt64();
                        ApplyData(key, NormalizeTime(value, senderTime));
                        break;
                    }
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"World objects: {e.Message}"); }
        }

        private static void ApplyAdd(ObjectPlacedSaved o)
        {
            if (o == null || string.IsNullOrEmpty(o.Key)) return;
            foreach (var x in Mgr.Objects) if (x.Key == o.Key) return;
            _applying = true;
            try
            {
                Mgr.AddMoreObject(o);
                if (o.Scene == Scene && FindLive(o.Key) == null) Spawn(o);
            }
            finally { _applying = false; }
        }

        private static void ApplyRemove(string key)
        {
            _applying = true;
            try
            {
                var op = FindLive(key);
                if (op != null) Object.Destroy(op.gameObject);
                Mgr.RemoveByKey(key);
                _lastData.Remove(key);
            }
            finally { _applying = false; }
        }

        private static void ApplyData(string key, string value)
        {
            Mgr.UpdateData(key, value);
            _lastData[key] = value;
            var op = FindLive(key);
            if (op == null) return;
            _lastSig[key] = Significant(op, value);
            _applying = true;
            try
            {
                // Dug mounds and crops: take over what a player did (dig level / water, HP, fruit) without reloading
                // their timers - those run on every machine by the shared game clock.
                var hole = op.GetComponentInChildren<PlantHole>();
                var plant = hole == null ? op.GetComponentInChildren<Plant>() : null;
                var f = value.Split(',');
                if (hole != null && f.Length > 0 && float.TryParse(f[0], out float dig))
                {
                    if (dig > hole.DigLevel) hole.LifeTime = 0f; // dug again: fresh again
                    hole.DigLevel = dig;
                }
                else if (plant != null && f.Length > 4)
                {
                    if (float.TryParse(f[1], out float water)) { plant.Water = water; plant.Wetting(); }
                    if (float.TryParse(f[3], out float hp)) plant.HealthPoint = hp;
                    if (int.TryParse(f[4], out int fruit)) plant.FruitCount = fruit;
                }
                else if (op.Data != value) op.LoadData(value);
            }
            finally { _applying = false; }
        }

        private static long GameTime => Santhai.timer != null ? Santhai.timer.GameTime : 0;

        /// <summary>
        /// Many objects save "...,&lt;game time&gt;" and on load add the time passed since then. Clocks of two machines
        /// differ a little: write our own clock in, so nothing ages (or grows) just from being sent over.
        /// </summary>
        private static string NormalizeTime(string value, long senderTime)
        {
            if (string.IsNullOrEmpty(value) || senderTime == 0) return value;
            var f = value.Split(',');
            bool changed = false;
            for (int i = 0; i < f.Length; i++)
                if (long.TryParse(f[i], out long t) && t == senderTime) { f[i] = GameTime.ToString(); changed = true; }
            return changed ? string.Join(",", f) : value;
        }

        private static readonly Dictionary<string, string> _lastSig = new Dictionary<string, string>();

        /// <summary>The part of an object's data a player changes (the rest - timers, growth - just runs by itself).</summary>
        private static string Significant(ObjectPlaced op, string data)
        {
            if (data == null) return "";
            var f = data.Split(',');
            if (op.GetComponentInChildren<PlantHole>() != null) return f.Length > 0 ? f[0] : data;
            if (op.GetComponentInChildren<Plant>() != null) return f.Length > 4 ? f[1] + "," + f[3] + "," + f[4] : data;
            return data;
        }

        /// <summary>Every 2 s: objects here whose data changed on our side (chest contents, growth...) go out.</summary>
        internal static void Tick()
        {
            if (!Active || Santhai.IsLoadingScene || Time.unscaledTime < _nextDiff) return;
            _nextDiff = Time.unscaledTime + 2f;
            var managed = new HashSet<string>();
            foreach (var o in Mgr.Objects) managed.Add(o.Key);
            foreach (var op in Object.FindObjectsOfType<ObjectPlaced>())
            {
                if (string.IsNullOrEmpty(op.Key) || !managed.Contains(op.Key)) continue;
                op.SendMessage("PrepareData", SendMessageOptions.DontRequireReceiver);
                string now = op.Data ?? "";
                if (_lastData.TryGetValue(op.Key, out var was) && was == now) continue;
                _lastData[op.Key] = now;
                Mgr.UpdateData(op.Key, now);
                string sig = Significant(op, now);
                bool seen = _lastSig.TryGetValue(op.Key, out var sigWas);
                _lastSig[op.Key] = sig;
                if (!seen || was == null || sigWas == sig) continue; // first sight, or only its timers moved
                string key = op.Key;
                long t = GameTime;
                SendOwned(MsgType.PlacedData, w => { w.Write(key); w.Write(now); w.Write(t); });
            }
        }

        // ================================================================== hooks

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Someone here placed something (furniture, seed, chest...): everyone gets it.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.CreateObject))]
            private static void AfterCreate(ObjectPlaced objectplace, string data, bool __result)
            {
                if (!__result || _applying || !Active || objectplace == null) return;
                try
                {
                    var t = objectplace.transform;
                    string line = Line(objectplace.ItemKey, objectplace.Key, t.position, t.eulerAngles, data, objectplace.Form,
                        Santhai.timer != null ? Santhai.timer.GameTime : 0, Scene, objectplace.LastTimeShowed, 0, objectplace.PermaRate);
                    _lastData[objectplace.Key] = data ?? "";
                    SendOwned(MsgType.PlacedAdd, w => w.Write(line));
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (place): {e.Message}"); }
            }

            /// <summary>Picked up / harvested / broken here (not just unloaded with the map): everyone loses it.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ObjectPlaced), nameof(ObjectPlaced.OnDestroy))]
            private static void BeforeDestroy(ObjectPlaced __instance)
            {
                if (_applying || !Active || __instance == null || string.IsNullOrEmpty(__instance.Key)) return;
                if (Santhai.IsLoadingScene || _quitting || !__instance.gameObject.scene.isLoaded) return;
                if (__instance.gameObject.scene != SceneManager.GetActiveScene()) return;
                try
                {
                    string key = __instance.Key;
                    bool managed = false;
                    foreach (var o in Mgr.Objects) if (o.Key == key) { managed = true; break; }
                    if (!managed) return;
                    _lastData.Remove(key);
                    _lastSig.Remove(key);
                    SendOwned(MsgType.PlacedRemove, w => w.Write(key));
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (remove): {e.Message}"); }
            }

            private static readonly AccessTools.FieldRef<ObjectPlacedManager, string> SourceLoaded =
                AccessTools.FieldRefAccess<ObjectPlacedManager, string>("sourceLoaded");

            /// <summary>Guest in the host's world: load the host's list, not our own save.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.OnLoadPlaced))]
            private static void BeforeLoad(ObjectPlacedManager __instance)
            {
                // Keep live changes since the last full list: our current list is the newest picture.
                if (GuestInHostWorld && _hostList != null && __instance.Objects.Count > 0 && CoopFlow.LocalInWorld)
                    _hostList = Serialize();
            }

            [HarmonyPostfix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.OnLoadPlaced))]
            private static void AfterLoad(ObjectPlacedManager __instance)
            {
                if (GuestInHostWorld && _hostList != null)
                {
                    SourceLoaded(__instance) = _hostList;
                    _lastData.Clear();
                }
            }

            /// <summary>Host finished placing a map's objects: friends get the fresh list.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(ObjectPlacedManager), "placingObject")]
            private static void AfterPlacing()
            {
                try { if (S != null && S.IsHost && S.InLobby) SendFull(); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (send list): {e.Message}"); }
            }
        }

        private static bool _quitting;
        internal static void OnQuit() => _quitting = true;
    }
}
