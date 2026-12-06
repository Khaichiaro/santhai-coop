using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Phase 3: chests (storage boxes in houses etc.) are the host's and are shared live.
    /// The game keeps each chest as a CharacterInventory with SelfSave and a KeySuffix, saved as
    /// "GlobalInventory_&lt;suffix&gt;" (global chests) or "&lt;character&gt;_AllInventory_&lt;suffix&gt;".
    /// - The host keeps the latest contents of every chest of its multiplayer world (worlds\&lt;world&gt;\chests.txt).
    /// - Entering a map, a friend asks the host for the chests there and shows the host's contents.
    /// - Any change on anyone's side (put in / take out) goes to everyone at once as a change (+/- so many of an item),
    ///   not as the whole chest, so two people using the same chest at once never overwrite each other. Received
    ///   changes edit the chest's existing item stacks in place (the game's move/quantity dialogs keep pointing at them),
    ///   and an open chest window refreshes.
    /// - A friend's game never saves these chests into its own save (it would overwrite its own global chests).
    /// </summary>
    internal static class ChestSync
    {
        private const char Sep = (char)31; // never inside item text

        private class Seen { public int Count; public string Text; public float Checked; }

        private static readonly Dictionary<string, string> _store = new Dictionary<string, string>(); // host: id -> contents
        private static readonly Dictionary<CharacterInventory, Seen> _seen = new Dictionary<CharacterInventory, Seen>();
        private static int _sceneHandle = -1;
        private static bool _ready;
        private static float _waitReplyUntil;
        private static float _next;
        private static string _world = "";
        private static bool _dirty;
        private static float _nextAutoSave;

        private static CoopSession S => CoopSession.Instance;
        private static bool IsHost => S != null && S.IsHost;
        private static bool Guest => S != null && S.InLobby && !S.IsHost && CoopFlow.InSharedWorld;
        /// <summary>Host playing one of its multiplayer worlds (alone or not), or a friend in the host's world.</summary>
        private static bool Active => CoopFlow.LocalInWorld && (Guest || (S != null && !(S.InLobby && !S.IsHost) && MpWorlds.CurrentWorld != null));

        private static bool IsChest(CharacterInventory inv) =>
            inv != null && inv.SelfSave && !string.IsNullOrEmpty(inv.KeySuffix) && inv.GetComponent<CharacterSystem>() == null &&
            inv.gameObject.scene == SceneManager.GetActiveScene() && inv.transform.root.gameObject.activeSelf;

        private static string IdOf(CharacterInventory inv)
        {
            string id = inv.IsGlobal ? "G|" + inv.KeySuffix : HomeMaps.Current + "|" + inv.KeySuffix;
            _suffixOf[id] = (inv.KeySuffix, inv.IsGlobal);
            return id;
        }

        private static List<CharacterInventory> Chests()
        {
            var list = new List<CharacterInventory>();
            foreach (var inv in Object.FindObjectsOfType<CharacterInventory>()) if (IsChest(inv)) list.Add(inv);
            return list;
        }

        // ================================================================== tick

        internal static void Tick()
        {
            TrackWorld();
            if (!Active || Santhai.IsLoadingScene) { _sceneHandle = -1; return; }
            var scene = SceneManager.GetActiveScene();
            if (scene.handle != _sceneHandle) { _sceneHandle = scene.handle; _seen.Clear(); _ready = false; }
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.2f;
            if (!_ready)
            {
                if (!Santhai.IsInventoryLoaded || Time.timeSinceLevelLoad < 1.5f) return;
                _ready = true;
                OnMapReady();
                return;
            }
            if (Time.unscaledTime < _waitReplyUntil) return; // a friend waits for the host's contents first

            foreach (var inv in Chests())
            {
                if (!_seen.TryGetValue(inv, out var seen)) { _seen[inv] = Snapshot(inv); continue; }
                // Most changes bump updateCount; look at the text anyway once a second.
                if (inv.updateCount == seen.Count && Time.unscaledTime - seen.Checked < 1f) continue;
                seen.Count = inv.updateCount; seen.Checked = Time.unscaledTime;
                Flush(inv, seen);
            }
        }

        /// <summary>Our own change to this chest since we last looked: send it as +/- per item.</summary>
        private static void Flush(CharacterInventory inv, Seen seen)
        {
            string text = inv.GetDataText();
            seen.Count = inv.updateCount; seen.Checked = Time.unscaledTime;
            if (text == seen.Text) return;
            var delta = Diff(seen.Text, text);
            seen.Text = text;
            if (delta.Count == 0) return;
            string id = IdOf(inv);
            if (IsHost) Remember(id, text);
            SendDelta(id, delta);
        }

        // ================================================================== item text (the game's chest format)

        /// <summary>One item line: key,num,data,cd,cdMax,ammo,addition,upgrade,uid,gem. Same item = same key + uid.</summary>
        private static List<string[]> Entries(string text)
        {
            var list = new List<string[]>();
            if (string.IsNullOrEmpty(text)) return list;
            foreach (var part in text.Split('|'))
            {
                var f = part.Split(',');
                if (f.Length > 3) list.Add(f);
            }
            return list;
        }

        private static string Ident(string[] f) => f[0] + "," + (f.Length > 8 ? f[8] : "");
        private static int NumOf(string[] f) { int.TryParse(f[1], out int n); return n; }

        /// <summary>old -> new as (sample line, +/- count) per item.</summary>
        private static List<KeyValuePair<string, int>> Diff(string oldText, string newText)
        {
            var count = new Dictionary<string, int>();
            var sample = new Dictionary<string, string>();
            foreach (var f in Entries(oldText)) { string k = Ident(f); count.TryGetValue(k, out int c); count[k] = c - NumOf(f); sample[k] = string.Join(",", f); }
            foreach (var f in Entries(newText)) { string k = Ident(f); count.TryGetValue(k, out int c); count[k] = c + NumOf(f); sample[k] = string.Join(",", f); }
            var delta = new List<KeyValuePair<string, int>>();
            foreach (var kv in count) if (kv.Value != 0) delta.Add(new KeyValuePair<string, int>(sample[kv.Key], kv.Value));
            return delta;
        }

        /// <summary>Apply +/- changes to a chest's text.</summary>
        private static string ApplyDelta(string text, List<KeyValuePair<string, int>> delta)
        {
            var entries = Entries(text);
            foreach (var d in delta)
            {
                var sf = d.Key.Split(',');
                if (sf.Length <= 3) continue;
                string k = Ident(sf);
                int left = d.Value;
                if (left < 0)
                {
                    // take out: same item first, then any stack of that kind
                    for (int pass = 0; pass < 2 && left < 0; pass++)
                        for (int i = entries.Count - 1; i >= 0 && left < 0; i--)
                        {
                            var e = entries[i];
                            if (pass == 0 ? Ident(e) != k : e[0] != sf[0]) continue;
                            int n = NumOf(e), take = System.Math.Min(n, -left);
                            left += take;
                            if (n - take <= 0) entries.RemoveAt(i); else e[1] = (n - take).ToString();
                        }
                }
                else
                {
                    var same = entries.Find(e => Ident(e) == k);
                    if (same != null && sf.Length > 8 && !string.IsNullOrEmpty(sf[8])) same[1] = (NumOf(same) + left).ToString();
                    else { var copy = (string[])sf.Clone(); copy[1] = left.ToString(); entries.Add(copy); }
                }
            }
            var sb = new System.Text.StringBuilder();
            foreach (var e in entries) sb.Append(string.Join(",", e)).Append('|');
            return sb.ToString();
        }

        private static Seen Snapshot(CharacterInventory inv) =>
            new Seen { Count = inv.updateCount, Text = inv.GetDataText(), Checked = Time.unscaledTime };

        private static void OnMapReady()
        {
            var chests = Chests();
            if (chests.Count == 0) return;
            if (IsHost)
            {
                // Friends may have changed chests here while we were away: show what they left.
                foreach (var inv in chests)
                {
                    string id = IdOf(inv);
                    if (_store.TryGetValue(id, out var data)) Fill(inv, data, true);
                    else if (HomeMaps.InOthersHouse && !inv.IsGlobal) { Fill(inv, "", false); Remember(id, inv.GetDataText()); } // a fresh chest, not a copy of ours
                    else Remember(id, inv.GetDataText());
                    _seen[inv] = Snapshot(inv);
                }
                return;
            }
            foreach (var inv in chests) _seen[inv] = Snapshot(inv);
            // Friend: ask the host what is in them.
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            w.Write((byte)MsgType.ChestAsk);
            w.Write((ushort)chests.Count);
            foreach (var inv in chests) { w.Write(IdOf(inv)); w.Write(inv.KeySuffix); w.Write(inv.IsGlobal); }
            w.Flush();
            S.SendToHost(ms.ToArray(), reliable: true);
            _waitReplyUntil = Time.unscaledTime + 5f;
        }

        // ================================================================== messages

        private const byte Full = 0, Change = 1;

        /// <summary>Host -> a friend: a chest's whole contents (answer to its question).</summary>
        private static void Send(string id, string text, Steamworks.CSteamID to, bool has = true)
        {
            var s = S;
            if (s == null || !s.InLobby) return;
            using var w = Protocol.BeginOwned(MsgType.ChestData, s.Me.m_SteamID, out var ms);
            w.Write(Full);
            w.Write(id);
            w.Write(has);
            w.Write(text ?? "");
            w.Flush();
            var data = ms.ToArray();
            SteamTransport.Send(to, data, data.Length, reliable: true);
        }

        private static void SendDelta(string id, List<KeyValuePair<string, int>> delta)
        {
            var s = S;
            if (s == null || !s.InLobby || s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.ChestData, s.Me.m_SteamID, out var ms);
            w.Write(Change);
            w.Write(id);
            w.Write((ushort)delta.Count);
            foreach (var d in delta) { w.Write(d.Key); w.Write(d.Value); }
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        /// <summary>Someone changed a chest (or the host answered our question).</summary>
        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                byte mode = r.ReadByte();
                string id = r.ReadString();
                bool here = CoopFlow.LocalInWorld && !Santhai.IsLoadingScene;
                if (mode == Full)
                {
                    bool has = r.ReadBoolean();
                    string text = r.ReadString();
                    _waitReplyUntil = 0f;
                    if (!here) return;
                    foreach (var inv in Chests()) if (IdOf(inv) == id) Fill(inv, text, has);
                    return;
                }
                int n = r.ReadUInt16();
                var delta = new List<KeyValuePair<string, int>>(n);
                for (int i = 0; i < n; i++) delta.Add(new KeyValuePair<string, int>(r.ReadString(), r.ReadInt32()));
                bool applied = false;
                if (here)
                    foreach (var inv in Chests())
                    {
                        if (IdOf(inv) != id) continue;
                        // Our own unsent change goes out first; then theirs is added on top (changes add up).
                        if (_seen.TryGetValue(inv, out var seen)) Flush(inv, seen);
                        Fill(inv, ApplyDelta(inv.GetDataText(), delta), true);
                        if (IsHost && !applied) Remember(id, _seen[inv].Text);
                        applied = true;
                    }
                if (IsHost && !applied)
                {
                    // Nobody's chest here: change the kept copy (or the one in our save).
                    string baseText = _store.TryGetValue(id, out var st) ? st : SavedText(id);
                    Remember(id, ApplyDelta(baseText ?? "", delta));
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Chest sync: {e.Message}"); }
        }

        /// <summary>Host: a friend entered a map and asks for the chests there.</summary>
        internal static void OnAsk(Steamworks.CSteamID from, byte[] data)
        {
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1));
                int n = r.ReadUInt16();
                var live = new Dictionary<string, CharacterInventory>();
                if (CoopFlow.LocalInWorld && !Santhai.IsLoadingScene)
                    foreach (var inv in Chests()) live[IdOf(inv)] = inv;
                string me = Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : "";
                for (int i = 0; i < n; i++)
                {
                    string id = r.ReadString(), suffix = r.ReadString();
                    bool global = r.ReadBoolean();
                    string text = null;
                    if (live.TryGetValue(id, out var inv)) text = inv.GetDataText();
                    else if (_store.TryGetValue(id, out var stored)) text = stored;
                    else
                    {
                        _suffixOf[id] = (suffix, global);
                        text = SavedText(id);
                    }
                    Send(id, text, from, has: text != null);
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Chest sync (ask): {e.Message}"); }
        }

        private static readonly Dictionary<string, (string suffix, bool global)> _suffixOf = new Dictionary<string, (string, bool)>();

        /// <summary>Host: a chest's contents in our own save (never opened in this world session yet).</summary>
        private static string SavedText(string id)
        {
            if (!_suffixOf.TryGetValue(id, out var sg) || id.IndexOf('@') >= 0) return null; // someone's own house: never from our save
            string me = Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : "";
            string key = sg.global ? "GlobalInventory_" + sg.suffix : me + "_AllInventory_" + sg.suffix;
            return SaveTool.HasKey(key) ? SaveTool.GetString(key) : null;
        }

        /// <summary>
        /// Show these contents in our copy of the chest (open window included). Item stacks that stay keep their
        /// objects (only their counts change): a move/quantity dialog open on one still points at the right stack.
        /// </summary>
        private static void Fill(CharacterInventory inv, string text, bool has)
        {
            if (inv.Items == null) inv.Items = new List<ItemCollector>();
            var old = new List<ItemCollector>(inv.Items);
            inv.Items.Clear();
            if (has) inv.ApplyDataText(text);
            else inv.ApplyStarterItem();
            var used = new HashSet<ItemCollector>();
            for (int i = 0; i < inv.Items.Count; i++)
            {
                var n = inv.Items[i];
                if (n == null || n.Item == null) continue;
                foreach (var o in old)
                {
                    if (o == null || o.Item == null || used.Contains(o) || o.Item.ItemKey != n.Item.ItemKey || o.ItemUID != n.ItemUID) continue;
                    o.Num = n.Num; o.Data = n.Data; o.Ammo = n.Ammo; o.DataUpgrade = n.DataUpgrade; o.DataGem = n.DataGem;
                    inv.Items[i] = o;
                    used.Add(o);
                    break;
                }
            }
            inv.updateCount++;
            _seen[inv] = Snapshot(inv);
        }

        /// <summary>The stack a dialog points at was taken by someone else meanwhile: refuse (no copying items).</summary>
        internal static bool CanMove(CharacterInventory inv, ItemCollector c, ref int num)
        {
            if (inv == null || c == null || !_seen.ContainsKey(inv)) return true;
            int i = inv.Items != null ? inv.Items.IndexOf(c) : -1;
            if (i < 0 || c.Item == null || c.Num <= 0) { inv.updateCount++; return false; }
            if (num > c.Num) num = c.Num;
            return true;
        }

        // ================================================================== host: keep them with the world

        private static void Remember(string id, string text)
        {
            if (_store.TryGetValue(id, out var was) && was == text) return;
            _store[id] = text;
            _dirty = true;
        }

        private static string StoreFile(string world) => Path.Combine(MpWorlds.WorldDir(world), "chests.txt");

        private static void TrackWorld()
        {
            string world = S != null && S.InLobby && !S.IsHost ? "" : MpWorlds.CurrentWorldUid ?? "";
            if (world == _world)
            {
                if (_dirty && !string.IsNullOrEmpty(_world) && Time.unscaledTime >= _nextAutoSave) { _nextAutoSave = Time.unscaledTime + 60f; Save(); }
                return;
            }
            if (!string.IsNullOrEmpty(_world)) Save();
            _store.Clear(); _dirty = false;
            _world = world;
            if (string.IsNullOrEmpty(world)) return;
            string file = StoreFile(world);
            if (!File.Exists(file)) return;
            try
            {
                foreach (var line in File.ReadAllLines(file))
                {
                    int i = line.IndexOf(Sep);
                    if (i > 0) _store[line.Substring(0, i)] = line.Substring(i + 1);
                }
                Plugin.Log.LogInfo($"Loaded {_store.Count} chest(s) for this multiplayer world.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not load chests: {e.Message}"); }
        }

        /// <summary>Host: write every chest's contents next to the world's other data (on save, every minute, on quit).</summary>
        internal static void Save()
        {
            if (string.IsNullOrEmpty(_world) || MpWorlds.WorldOf(_world) == null) return;
            try
            {
                // What's open here right now is the newest picture.
                if (CoopFlow.LocalInWorld && !Santhai.IsLoadingScene && _ready)
                    foreach (var inv in Chests()) Remember(IdOf(inv), inv.GetDataText());
                Directory.CreateDirectory(MpWorlds.WorldDir(_world));
                var lines = new List<string>();
                foreach (var kv in _store)
                    lines.Add(kv.Key + Sep + (kv.Value ?? "").Replace("\r", "").Replace("\n", ""));
                string file = StoreFile(_world);
                File.WriteAllLines(file + ".tmp", lines);
                if (File.Exists(file)) File.Delete(file);
                File.Move(file + ".tmp", file);
                _dirty = false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Could not save chests: {e.Message}"); }
        }

        // ================================================================== hooks

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Moving a stack out of / into a shared chest: refuse if someone else took that stack meanwhile.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(CharacterInventory), nameof(CharacterInventory.MoveItem), typeof(ItemCollector))]
            private static bool BeforeMoveAll(CharacterInventory __instance, ItemCollector collector, ref bool __result)
            {
                int n = collector != null ? collector.Num : 0;
                if (CanMove(__instance, collector, ref n)) return true;
                __result = false;
                return false;
            }

            [HarmonyPrefix, HarmonyPatch(typeof(CharacterInventory), nameof(CharacterInventory.MoveItem), typeof(ItemCollector), typeof(int))]
            private static bool BeforeMove(CharacterInventory __instance, ItemCollector collector, ref int num, ref bool __result)
            {
                if (CanMove(__instance, collector, ref num)) return true;
                __result = false;
                return false;
            }

            /// <summary>A friend's game must not save the host's chests into its own save (its own global chests).</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(GameSave), "saveAllInventory")]
            private static bool BeforeSaveAll()
            {
                var s = S;
                bool guestInHostWorld = s != null && s.InLobby && !s.IsHost && CoopFlow.Instance != null &&
                                        CoopFlow.Instance.Stage == CoopFlow.ClientStage.InHostWorld;
                return !guestInHostWorld && !HomeMaps.InOthersHouse;
            }
        }
    }
}
