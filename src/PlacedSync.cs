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
            LinkPlant(op);
            return op;
        }

        /// <summary>
        /// A crop sits in its mound: the mound moves it there (hole position + offset) once it knows it, which the game
        /// only checks when the mound appears. A crop arriving later from someone else: tell the mound now.
        /// </summary>
        private static void LinkPlant(ObjectPlaced op)
        {
            if (op == null || op.GetComponentInChildren<Plant>() == null) return;
            PlantHole best = null; float bestD = 1.2f;
            foreach (var h in Object.FindObjectsOfType<PlantHole>())
            {
                float d = Vector2.Distance(h.transform.position, op.transform.position);
                if (d < bestD && (h.Plant == null || h.Plant == op.gameObject)) { best = h; bestD = d; }
            }
            if (best != null) best.Plant = op.gameObject;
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
            CropOwners.Write(w);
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
                if (r.BaseStream.Position < r.BaseStream.Length) CropOwners.Read(r);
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
                int gone = 0;
                foreach (var kv in live)
                    if (managedBefore.Contains(kv.Key) && !wanted.ContainsKey(kv.Key)) { Object.Destroy(kv.Value.gameObject); gone++; }
                Plugin.Log.LogInfo($"World objects: host's list ({wanted.Count}) applied here; {gone} of ours the host doesn't have removed.");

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

        /// <summary>Changes that came while our map was loading: applied once it stands (never dropped).</summary>
        private static readonly List<(ulong owner, byte[] data)> _pending = new List<(ulong, byte[])>();

        internal static void Receive(ulong owner, byte[] data)
        {
            if (!CoopFlow.InSharedSession) return;
            if (!CoopFlow.InSharedWorld || Mgr == null || Santhai.IsLoadingScene)
            {
                if (_pending.Count < 2000) _pending.Add((owner, data));
                return;
            }
            Apply(owner, data);
        }

        private static void Apply(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                switch ((MsgType)data[0])
                {
                    case MsgType.PlacedAdd: ApplyAdd(Parse(r.ReadString()), owner); break;
                    case MsgType.PlacedRemove: ApplyRemove(r.ReadString()); break;
                    case MsgType.PlacedData:
                    {
                        string key = r.ReadString(), value = r.ReadString();
                        long senderTime = r.ReadInt64();
                        ApplyData(key, NormalizeTime(value, senderTime), owner);
                        break;
                    }
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"World objects ({(MsgType)data[0]}): {e.Message} {FirstLine(e.StackTrace)}"); }
        }

        private static string FirstLine(string st)
        {
            if (string.IsNullOrEmpty(st)) return "";
            int i = st.IndexOf('\n');
            return (i > 0 ? st.Substring(0, i) : st).Trim();
        }

        private static bool IsCropItem(string itemKey, int form)
        {
            try
            {
                var item = Santhai.itemManager != null ? Santhai.itemManager.GetItemDataByItemKey(itemKey) : null;
                var go = item != null && item.Mod != null ? item.Mod.GetSpawnObject(form) : null;
                return go != null && go.GetComponentInChildren<Plant>(true) != null;
            }
            catch { return false; }
        }

        private static void ApplyAdd(ObjectPlacedSaved o, ulong owner)
        {
            if (o == null || string.IsNullOrEmpty(o.Key)) return;
            if (IsCropItem(o.ItemKey, o.Form)) CropOwners.Set(o.Key, owner); // who planted it: it grows at their speed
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
                CropOwners.Remove(key);
                _lastData.Remove(key);
            }
            finally { _applying = false; }
        }

        private static void ApplyData(string key, string value, ulong from)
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
                var dirt = hole == null ? op.GetComponentInChildren<DirtHole>() : null;
                var plant = hole == null && dirt == null ? op.GetComponentInChildren<Plant>() : null;
                var f = value.Split(',');
                if (dirt != null && f.Length > 0 && float.TryParse(f[0], out float dirtDig))
                {
                    if (dirtDig > dirt.DigLevel) { dirt.LifeTime = 0f; if (dirt.FXDig != null) dirt.FXDig.Play(); }
                    dirt.DigLevel = dirtDig;
                }
                else if (hole != null && f.Length > 0 && float.TryParse(f[0], out float dig))
                {
                    if (dig > hole.DigLevel)
                    {
                        hole.LifeTime = 0f; // dug again: fresh again
                        if (hole.FXDig != null) hole.FXDig.Play(); // the dirt flying, like for the one digging
                    }
                    hole.DigLevel = dig;
                }
                else if (plant != null && f.Length > 4)
                {
                    // From whoever runs this map: the crop as it is (growth too). From someone else: what they did to it
                    // (watered, harvested) - its growth is the map runner's.
                    if (from != 0 && CropOwners.GrownBy(key, from))
                    {
                        if (float.TryParse(f[0], out float grow)) plant.GrowTime = grow;
                        if (long.TryParse(f[2], out long spawn)) plant.SpawnTime = spawn;
                    }
                    if (float.TryParse(f[1], out float water)) { plant.Water = water; plant.waterFactor = Mathf.Clamp01(plant.WaterMax > 0f ? water / plant.WaterMax : 0f); plant.Wetting(); }
                    if (float.TryParse(f[3], out float hp)) plant.HealthPoint = hp;
                    if (int.TryParse(f[4], out int fruit)) plant.FruitCount = fruit;
                    if (f.Length > 6 && long.TryParse(f[6], out long watered)) CropWater.SetWatered(plant, watered);
                    RefreshCropLook(plant);
                }
                else if (op.Data != value) op.LoadData(value);
            }
            finally { _applying = false; }
        }

        private static long GameTime => Santhai.timer != null ? Santhai.timer.GameTime : 0;

        private static readonly AccessTools.FieldRef<Plant, GameObject> PlantEmotion = AccessTools.FieldRefAccess<Plant, GameObject>("emotion");
        private static readonly AccessTools.FieldRef<Plant, float> PlantTick = AccessTools.FieldRefAccess<Plant, float>("timeUpdateTmp");

        /// <summary>
        /// The crop shows what it now has at once: the game takes the "needs water" drop away only when it grows the
        /// crop (not on a machine that only shows it), and redraws a crop only every 1-5 s.
        /// </summary>
        private static void RefreshCropLook(Plant p, bool redraw = true)
        {
            if (p == null) return;
            var emo = PlantEmotion(p);
            if (emo != null && p.waterFactor > 0f) { Object.Destroy(emo); PlantEmotion(p) = null; }
            if (redraw) PlantTick(p) = 999f; // its next update redraws it
        }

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
            if (op.GetComponentInChildren<PlantHole>() != null || op.GetComponentInChildren<DirtHole>() != null) return f.Length > 0 ? f[0] : data;
            var plant = op.GetComponentInChildren<Plant>();
            if (plant != null) return PlantLook(plant);
            return data;
        }

        /// <summary>What shows of a crop: its growth stage, water (in tenths), health and fruit.</summary>
        private static string PlantLook(Plant p)
        {
            int n = p.RendererGrow != null ? p.RendererGrow.Length : 0;
            int stage = n > 0 && p.GrowTimeMax > 0f ? Mathf.Min(n - 1, (int)(p.GrowTime / (p.GrowTimeMax / n))) : 0;
            return stage + "," + (int)(p.waterFactor * 10f) + "," + (int)p.HealthPoint + "," + p.FruitCount;
        }

        /// <summary>
        /// Crops grow on one machine only: whoever runs the map (or we, alone in it). The game grows a crop faster
        /// when that machine's own player stands near it and by that player's farming skill, so every machine grew
        /// them differently. The others hold theirs still and show what the map's runner sends.
        /// </summary>
        private static bool CropsAreOurs => !(Active && MonsterSync.PuppetMode);
        private static float _nextCropRefresh;

        /// <summary>Every 0.5 s: objects here whose data changed on our side (chest contents, growth...) go out.</summary>
        internal static void Tick()
        {
            if (!CoopFlow.InSharedSession) { _pending.Clear(); _listIsShared = false; _hostListLive = false; }
            else if (_pending.Count > 0 && CoopFlow.InSharedWorld && Mgr != null && !Santhai.IsLoadingScene)
            {
                var list = _pending.ToArray();
                _pending.Clear();
                foreach (var d in list) Apply(d.owner, d.data);
            }
            if (!Active || Santhai.IsLoadingScene || Time.unscaledTime < _nextDiff) return;
            _nextDiff = Time.unscaledTime + 0.5f;
            var managed = new HashSet<string>();
            foreach (var o in Mgr.Objects) managed.Add(o.Key);
            bool cropsOurs = CropsAreOurs;
            bool refresh = MonsterSync.MapController != 0 && Time.unscaledTime >= _nextCropRefresh;
            if (refresh) _nextCropRefresh = Time.unscaledTime + 5f;
            foreach (var op in Object.FindObjectsOfType<ObjectPlaced>())
            {
                if (string.IsNullOrEmpty(op.Key) || !managed.Contains(op.Key)) continue;
                bool crop = op.GetComponentInChildren<Plant>() != null;
                if (crop && !CropOwners.GrowsHere(op.Key, cropsOurs)) continue; // grown on another machine (theirs come in)
                op.SendMessage("PrepareData", SendMessageOptions.DontRequireReceiver);
                if (crop && refresh)
                {
                    // now and then the whole crop, for whoever just came into the map
                    string all = op.Data ?? "", k = op.Key; long tt = GameTime;
                    _lastData[k] = all; _lastSig[k] = Significant(op, all); Mgr.UpdateData(k, all);
                    SendOwned(MsgType.PlacedData, w => { w.Write(k); w.Write(all); w.Write(tt); });
                    continue;
                }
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

        /// <summary>Right away (digging, building): not at the next check, so the others see every step at once.</summary>
        /// <summary>A mound / crop changed here outside the game's own digging: everyone gets it now.</summary>
        internal static void SendData(ObjectPlaced op) => SendNow(op);

        private static void SendNow(ObjectPlaced op)
        {
            if (_applying || !Active || op == null || string.IsNullOrEmpty(op.Key)) return;
            bool managed = false;
            foreach (var o in Mgr.Objects) if (o.Key == op.Key) { managed = true; break; }
            if (!managed) return;
            op.SendMessage("PrepareData", SendMessageOptions.DontRequireReceiver);
            op.SendMessage("PrepareData", SendMessageOptions.DontRequireReceiver); // a mound only writes it the 2nd time
            string now = op.Data ?? "";
            if (_lastData.TryGetValue(op.Key, out var was) && was == now) return;
            _lastData[op.Key] = now;
            _lastSig[op.Key] = Significant(op, now);
            Mgr.UpdateData(op.Key, now);
            string key = op.Key;
            long t = GameTime;
            SendOwned(MsgType.PlacedData, w => { w.Write(key); w.Write(now); w.Write(t); });
        }

        // ================================================================== hooks

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Someone here placed something (furniture, seed, chest...): everyone gets it.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.CreateObject))]
            private static void AfterCreate(ObjectPlaced objectplace, string data, bool __result)
            {
                // we planted it (also alone in the world): it grows at our speed for everyone
                if (__result && !_applying && objectplace != null && CoopFlow.InSharedWorld && objectplace.GetComponentInChildren<Plant>() != null)
                    CropOwners.Set(objectplace.Key, CropOwners.Me);
                if (!__result || _applying || !Active || objectplace == null) return;
                try
                {
                    // A mound sends how deep it is dug as it is now: the buffalo's plow makes them fully dug at once (it
                    // sets the depth itself, no digging that would send it later) - the others got a barely dug one.
                    if (objectplace.GetComponentInChildren<PlantHole>() != null || objectplace.GetComponentInChildren<DirtHole>() != null)
                    {
                        objectplace.SendMessage("PrepareData", SendMessageOptions.DontRequireReceiver);
                        objectplace.SendMessage("PrepareData", SendMessageOptions.DontRequireReceiver); // (a mound only writes it the 2nd time)
                        if (!string.IsNullOrEmpty(objectplace.Data) && objectplace.Data != data) { data = objectplace.Data; Mgr.UpdateData(objectplace.Key, data); }
                    }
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
                    CropOwners.Remove(key);
                    var gone = __instance.GetComponentInChildren<PlantHole>();
                    if (gone != null || __instance.GetComponentInChildren<DirtHole>() != null)
                        Plugin.Log.LogInfo($"Mound {key} at {__instance.transform.position.x:0.0} gone here (removed for everyone)" +
                            (gone != null ? $": empty {gone.LifeTime:0}/{gone.LifeTimeMax:0} s{(gone.Plant != null ? ", has a crop" : "")}" : "") +
                            (__instance.CanUpdate && __instance.LifeTime > 0f ? $", worn {(1f - __instance.GetDurability) * 100f:0}%" : "") +
                            $", {(OthersHere() ? "others here" : "nobody else here")}.");
                    SendOwned(MsgType.PlacedRemove, w => w.Write(key));
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (remove): {e.Message}"); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(PlantHole), nameof(PlantHole.Dig))]
            private static void AfterDig(PlantHole __instance)
            {
                try { SendNow(__instance != null ? __instance.GetComponentInParent<ObjectPlaced>() : null); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (dig): {e.Message}"); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(DirtHole), nameof(DirtHole.Dig))]
            private static void AfterDirtDig(DirtHole __instance)
            {
                try { SendNow(__instance != null ? __instance.GetComponentInParent<ObjectPlaced>() : null); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (dig): {e.Message}"); }
            }

            /// <summary>We watered / harvested a crop: everyone at once (also where someone else runs the crops).</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(Plant), nameof(Plant.Watering))]
            private static void AfterWatering(Plant __instance) { try { RefreshCropLook(__instance); } catch { } CropAction(__instance); }

            [HarmonyPostfix, HarmonyPatch(typeof(Plant), nameof(Plant.Havesting))]
            private static void AfterHarvest(Plant __instance) => CropAction(__instance);

            private static void CropAction(Plant p)
            {
                try { if (p != null) SendNow(p.GetComponentInParent<ObjectPlaced>()); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (crop): {e.Message}"); }
            }

            /// <summary>Where someone else runs the crops, ours don't grow by themselves (theirs come in).</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(Plant), "LifetimeUpdate", typeof(long))]
            private static bool BeforeCropGrows(Plant __instance)
            {
                if (_applying) return true;
                var op = __instance != null ? __instance.GetComponentInParent<ObjectPlaced>() : null;
                if (op == null || CropOwners.GrowsHere(op.Key, CropsAreOurs)) return true;
                try { RefreshCropLook(__instance, redraw: false); } catch { } // not grown here: still show it as it is
                return false;
            }

            [HarmonyPostfix, HarmonyPatch(typeof(ConstructionObject), nameof(ConstructionObject.BuildProcess))]
            private static void AfterBuild(ConstructionObject __instance)
            {
                try { SendNow(__instance); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"World objects (build): {e.Message}"); }
            }

            /// <summary>
            /// The game checks once, right after a map loads, whether an empty mound has been there long enough to go.
            /// Only whoever walks into an empty map does that (like playing alone); walking into a map where someone
            /// already is, the mounds stay as they have them. (The one coming in didn't know yet who runs the map and
            /// removed mounds for everyone - they went one by one.)
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(PlantHole), nameof(PlantHole.CheckIsHadPlant))]
            private static bool BeforeHoleExpire(PlantHole __instance)
            {
                bool others = OthersHere();
                if (_expiryLogs++ < 20 && __instance != null && __instance.LifeTime >= __instance.LifeTimeMax)
                    Plugin.Log.LogInfo($"Empty mound at {__instance.transform.position.x:0.0}: " + (others ? "kept (others are here)" : "may go (nobody else here)"));
                return !others;
            }
            private static int _expiryLogs;

            private static readonly List<(ulong, float)> _others = new List<(ulong, float)>();

            private static bool OthersHere()
            {
                if (!CoopFlow.InSharedSession || PlayerSync.Instance == null) return false;
                _others.Clear();
                PlayerSync.Instance.OthersInScene(HomeMaps.Current, _others);
                return _others.Count > 0;
            }

            private static readonly AccessTools.FieldRef<ObjectPlacedManager, string> SourceLoaded =
                AccessTools.FieldRefAccess<ObjectPlacedManager, string>("sourceLoaded");

            /// <summary>Guest in the host's world: load the host's list, not our own save.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.OnLoadPlaced))]
            private static void BeforeLoad(ObjectPlacedManager __instance)
            {
                // Keep live changes since the last full list: our current list is the newest picture.
                // (Not only when standing in the world: this runs while the next map loads, and an old list here
                // left crops planted since the host's last full list out of the map.)
                if (GuestInHostWorld && _hostList != null && _listIsShared && __instance.Objects.Count > 0)
                    _hostList = Serialize();
                // Host: likewise our live list (friends' changes since we left a map are in it; the save written
                // when we left isn't - mounds a friend's game let go came back here only).
                _hostOwnList = null;
                if (S != null && S.IsHost && S.InLobby && CoopFlow.InSharedSession && _hostListLive && __instance.Objects.Count > 0)
                    _hostOwnList = Serialize();
            }

            [HarmonyPostfix, HarmonyPatch(typeof(ObjectPlacedManager), nameof(ObjectPlacedManager.OnLoadPlaced))]
            private static void AfterLoad(ObjectPlacedManager __instance)
            {
                string list = null;
                if (GuestInHostWorld && _hostList != null) { list = _hostList; _listIsShared = true; }
                else if (_hostOwnList != null) list = _hostOwnList;
                if (S != null && S.IsHost && CoopFlow.InSharedSession) _hostListLive = true;
                if (list == null) return;
                SourceLoaded(__instance) = list;
                _lastData.Clear();
                try
                {
                    string sc = Santhai.sceneLoader != null ? Santhai.sceneLoader.SceneLoaded : "";
                    int n = 0, mounds = 0;
                    foreach (var line in list.Split('&'))
                    {
                        var f = line.Split('|');
                        if (f.Length < 8 || f[7] != sc) continue;
                        n++;
                        if (f[0] == "DIGER" || f[0].Contains("HOE") || f[0].Contains("DIG")) mounds++;
                    }
                    Plugin.Log.LogInfo($"World objects for {sc} from the {(list == _hostList ? "host's" : "live")} list: {n} (mounds ~{mounds}).");
                }
                catch { }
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
        /// <summary>Guest: the game's object list is the host's world (not our own save's).</summary>
        private static bool _listIsShared;
        /// <summary>Host: the game's list has been loaded once in this world (from then on, it is the live one).</summary>
        private static bool _hostListLive;
        private static string _hostOwnList;
        internal static void OnQuit() => _quitting = true;
    }
}
