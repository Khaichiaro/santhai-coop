using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using Steamworks;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Another player's pet (the dog) left in a map: anyone may play with it, and the bond it gets goes to its owner's
    /// save (the game would have put it in ours, under the kind's name, as if our own dog got it). Only its owner
    /// names it or lets it go. When its owner isn't in the game, the host keeps the bond with the world and hands it
    /// over when they're back. People who follow (Chef J, the bear...) are not pets: what we do with theirs is between
    /// us and that person, in our own save, as with any villager. Farm animals are everyone's (AnimalSync).
    /// </summary>
    [HarmonyPatch]
    internal static class PetCare
    {
        internal const byte ActPet = 5, ActPetHold = 6, ActPetLater = 7;

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        private static bool _petting;
        private static ulong _owner;
        private static string _uid, _key, _name;
        private static float _exp;

        private static ulong OwnerOf(NPCCharacter n, out string uid)
        {
            uid = null;
            if (n == null || !CoopFlow.InSharedWorld) return 0;
            var sc = n.GetComponent<StayCopy>(); if (sc != null) { uid = sc.Uid; return sc.Owner; }
            var t = n.GetComponent<OwnerTag>(); if (t != null) { uid = t.Uid; return t.Owner; }
            var lt = n.GetComponent<LiveTarget>(); if (lt != null) { uid = n.UID; return lt.Owner; }
            return 0;
        }

        /// <summary>A pet of someone else's (not a person who follows, not a farm animal).</summary>
        private static bool TheirPet(NPCCharacter n, out ulong owner, out string uid)
        {
            owner = OwnerOf(n, out uid);
            if (owner == 0 || owner == Me) return false;
            if (QuestPeople.IsQuestPerson(n.NPCKey) || AnimalSync.IsShared(n)) return false;
            if (string.IsNullOrEmpty(uid)) uid = string.IsNullOrEmpty(n.UID) ? "KEY:" + n.NPCKey : n.UID;
            return true;
        }

        private static string Who(ulong id) => S != null ? S.InGameName(id) : "?";
        private static string NameOf(NPCCharacter n, ulong owner, string uid) => Lang.Npc(n, StaySync.NameOf(owner, uid));

        private static void Say(string text, Sprite icon) =>
            Santhai.AddActionText(text, icon != null ? icon : (Santhai.gameData != null ? Santhai.gameData.WarningIcon : null), "petcare", 4f, permanence: false);

        // ------------------------------------------------------------------ playing with their pet

        [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Bubabuba))]
        private static void BeforePet(NPCCharacter __instance)
        {
            _petting = false;
            try
            {
                if (!TheirPet(__instance, out var o, out var uid)) return;
                _petting = true; _owner = o; _uid = uid; _key = __instance.NPCKey; _name = NameOf(__instance, o, uid); _exp = 0f;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pet care: {e.Message}"); }
        }

        /// <summary>The bond of their pet isn't ours to keep: it goes to its owner.</summary>
        [HarmonyPrefix, HarmonyPatch(typeof(RelationshipManager), nameof(RelationshipManager.AddRelationShip))]
        private static bool BeforeBond(float exp)
        {
            if (!_petting) return true;
            _exp += exp;
            return false;
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Bubabuba))]
        private static void AfterPet(NPCCharacter __instance)
        {
            if (!_petting) return;
            _petting = false;
            try
            {
                var s = S;
                string who = Who(_owner);
                // in the world right now (not only in the lobby: in the menu their save isn't loaded)
                bool here = s != null && s.InLobby && s.Members.Contains(new CSteamID(_owner)) && PlayerSync.Instance != null && PlayerSync.Instance.HeardRecently(_owner);
                if (!here)
                {
                    if (s == null || !s.InLobby || _exp <= 0f) return;
                    if (s.IsHost) Hold(_owner, _uid ?? "", _key ?? "", _exp, Who(Me));
                    else
                    {
                        // the host keeps it with the world
                        using var w = Protocol.BeginOwned(MsgType.AnimalAct, s.Me.m_SteamID, out var ms);
                        w.Write(s.HostId.m_SteamID); w.Write(_uid ?? ""); w.Write(ActPetHold);
                        w.Write(_exp); w.Write(_key ?? ""); w.Write(_owner);
                        w.Flush();
                        s.SendOwned(ms.ToArray(), reliable: true);
                    }
                    Say(Lang.T($"{who} ไม่ได้อยู่ในเกม - เก็บความสัมพันธ์ของ{_name}ไว้ให้ (+{_exp:0}) ได้ตอนเข้าเกม", $"{who} isn't in the game. {_name}'s bond (+{_exp:0}) is kept until they come back"), __instance != null ? __instance.Icon : null);
                    Plugin.Log.LogInfo($"Played with {who}'s {_key} '{_name}' ({_uid}): they aren't here, bond +{_exp} kept by the host for them.");
                    return;
                }
                using (var w = Protocol.BeginOwned(MsgType.AnimalAct, s.Me.m_SteamID, out var ms))
                {
                    w.Write(_owner); w.Write(_uid ?? ""); w.Write(ActPet);
                    w.Write(_exp); w.Write(_key ?? "");
                    w.Flush();
                    s.SendOwned(ms.ToArray(), reliable: true);
                }
                Say(Lang.T($"ความสัมพันธ์ของ{_name}กับ {who} +{_exp:0}", $"{_name}'s bond with {who} +{_exp:0}"), __instance != null ? __instance.Icon : null);
                Plugin.Log.LogInfo($"Played with {who}'s {_key} '{_name}' ({_uid}): bond +{_exp} sent to them (not ours).");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pet care: {e.Message}"); }
        }

        /// <summary>Someone played with our pet: its bond, in our save.</summary>
        internal static void ReceivePet(ulong from, string uid, System.IO.BinaryReader r)
        {
            float exp = r.ReadSingle(); string key = r.ReadString();
            Apply(uid, exp, key, Who(from), later: false);
        }

        /// <summary>Our game can take a bond now (in the world, our save loaded).</summary>
        private static bool Ready() =>
            CoopFlow.InSharedWorld && !Santhai.IsLoadingScene && Santhai.relationshipManager != null &&
            Santhai.playerManager != null && !string.IsNullOrEmpty(Santhai.playerManager.PlayerUID);

        private static void Apply(string uid, float exp, string key, string who, bool later)
        {
            var rm = Santhai.relationshipManager;
            if (rm == null) return;
            var kind = PrefabCache.Get(key);
            if (kind == null && Santhai.npcManger != null) kind = Santhai.npcManger.FindNPCObjectResourceByKey(key);
            if (kind == null) { Plugin.Log.LogInfo($"Pet bond for {key}: no such kind in the game's data."); return; }
            string name = null;
            var nm = Santhai.npcManger;
            if (nm != null && nm.FollowerList != null)
                foreach (var f in nm.FollowerList)
                    if (f != null && (f.UID == uid || (string.IsNullOrEmpty(f.UID) && uid == "KEY:" + f.NPCKey))) { name = f.Name; break; }
            name = Lang.Npc(kind, name);
            rm.AddRelationShip(kind, exp, show: true);
            if (later)
            {
                Say(Lang.T($"ระหว่างที่ไม่อยู่ {who} เล่นกับ{name}ให้ (ความสัมพันธ์ +{exp:0})", $"While you were away, {who} played with {name} (bond +{exp:0})"), kind.Icon);
                Plugin.Log.LogInfo($"While we were away {who} played with our {key} '{name}': bond +{exp} (in our save now).");
            }
            else
            {
                Say(Lang.T($"{who} เล่นกับ{name}ให้", $"{who} played with {name}"), kind.Icon);
                Plugin.Log.LogInfo($"{who} played with our {key} '{name}': bond +{exp} (in our save).");
            }
        }

        // ------------------------------------------------------------------ their pet while they're away

        /// <summary>Host: a bond for a pet whose owner was away, kept with the world until they're back.</summary>
        private class Held { public ulong Owner; public string Uid, Key, By; public float Exp; }
        private static readonly List<Held> _held = new List<Held>();
        private static string _heldFor;
        private static float _nextDeliver;
        /// <summary>Owner: kept bonds that came before our game could take them.</summary>
        private static readonly List<(string uid, float exp, string key, string by)> _later = new List<(string, float, string, string)>();

        private static string HeldFile(string world) => Path.Combine(MpWorlds.WorldDir(world), "pet-bonds.txt");
        private static string Clean(string t) => (t ?? "").Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

        /// <summary>Host: the kept bonds of the world we run (read once per world).</summary>
        private static bool EnsureHeld()
        {
            string world = MpWorlds.CurrentWorldUid;
            if (string.IsNullOrEmpty(world)) return false;
            if (_heldFor == world) return true;
            _heldFor = world;
            _held.Clear();
            try
            {
                string f = HeldFile(world);
                if (File.Exists(f))
                    foreach (var line in File.ReadAllLines(f))
                    {
                        var p = line.Split('\t');
                        if (p.Length < 4 || !ulong.TryParse(p[0], out var o) || !float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var e)) continue;
                        _held.Add(new Held { Owner = o, Uid = p[1], Key = p[2], Exp = e, By = p.Length > 4 ? p[4] : "" });
                    }
                if (_held.Count > 0) Plugin.Log.LogInfo($"Pet bonds kept for players who were away: {_held.Count} ({Summary()}).");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Kept pet bonds (load): {e.Message}"); }
            return true;
        }

        private static void SaveHeld()
        {
            if (string.IsNullOrEmpty(_heldFor)) return;
            try
            {
                string f = HeldFile(_heldFor);
                if (_held.Count == 0) { if (File.Exists(f)) File.Delete(f); return; }
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                var lines = new List<string>();
                foreach (var h in _held)
                    lines.Add($"{h.Owner}\t{Clean(h.Uid)}\t{Clean(h.Key)}\t{h.Exp.ToString(CultureInfo.InvariantCulture)}\t{Clean(h.By)}");
                File.WriteAllLines(f, lines);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Kept pet bonds (save): {e.Message}"); }
        }

        private static string Summary()
        {
            var sb = new System.Text.StringBuilder();
            foreach (var h in _held) sb.Append(sb.Length > 0 ? ", " : "").Append(Who(h.Owner)).Append("'s ").Append(h.Key).Append(" +").Append(h.Exp.ToString("0", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>Host: keep a bond for an owner who isn't here (added up per pet, with who played).</summary>
        private static void Hold(ulong owner, string uid, string key, float exp, string by)
        {
            if (!EnsureHeld()) return;
            var h = _held.Find(x => x.Owner == owner && x.Uid == uid);
            if (h == null) _held.Add(h = new Held { Owner = owner, Uid = uid, Key = key, By = "" });
            h.Exp += exp;
            if (!string.IsNullOrEmpty(key)) h.Key = key;
            by = Clean(by).Replace(",", " ");
            if (!string.IsNullOrEmpty(by) && System.Array.IndexOf(h.By.Split(new[] { ", " }, System.StringSplitOptions.RemoveEmptyEntries), by) < 0)
                h.By = string.IsNullOrEmpty(h.By) ? by : h.By + ", " + by;
            SaveHeld();
            Plugin.Log.LogInfo($"Kept for {Who(owner)} (away): {key} +{exp} from {by} (now +{h.Exp} kept for it).");
        }

        /// <summary>Host: a friend played with the pet of someone who isn't here.</summary>
        internal static void ReceiveHold(ulong from, string uid, System.IO.BinaryReader r)
        {
            float exp = r.ReadSingle(); string key = r.ReadString(); ulong owner = r.ReadUInt64();
            if (S == null || !S.IsHost || exp <= 0f) return;
            Hold(owner, uid, key, exp, Who(from));
        }

        /// <summary>Owner: what was kept for our pet while we were away.</summary>
        internal static void ReceiveLater(ulong from, string uid, System.IO.BinaryReader r)
        {
            float exp = r.ReadSingle(); string key = r.ReadString(); string by = r.ReadString();
            if (Ready()) Apply(uid, exp, key, by, later: true);
            else { _later.Add((uid, exp, key, by)); Plugin.Log.LogInfo($"Kept bond for our {key} (+{exp}) came early: given once our game is in the world."); }
        }

        /// <summary>Host: hand kept bonds to their owners once they're in the world. Owner: take ones that came early.</summary>
        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _heldFor = null; _held.Clear(); _later.Clear(); return; }
            if (_later.Count > 0 && Ready())
            {
                foreach (var l in _later) Apply(l.uid, l.exp, l.key, l.by, later: true);
                _later.Clear();
            }
            if (!s.IsHost || !CoopFlow.InSharedWorld || Time.unscaledTime < _nextDeliver) return;
            _nextDeliver = Time.unscaledTime + 2f;
            if (!EnsureHeld() || _held.Count == 0 || PlayerSync.Instance == null) return;
            List<Held> sent = null;
            foreach (var h in _held)
            {
                if (h.Owner == Me || !s.Members.Contains(new CSteamID(h.Owner)) || !PlayerSync.Instance.HeardRecently(h.Owner)) continue;
                using (var w = Protocol.BeginOwned(MsgType.AnimalAct, s.Me.m_SteamID, out var ms))
                {
                    w.Write(h.Owner); w.Write(h.Uid ?? ""); w.Write(ActPetLater);
                    w.Write(h.Exp); w.Write(h.Key ?? ""); w.Write(h.By ?? "");
                    w.Flush();
                    s.SendOwned(ms.ToArray(), reliable: true);
                }
                Plugin.Log.LogInfo($"{Who(h.Owner)} is back: gave them the bond kept for their {h.Key} (+{h.Exp}, from {h.By}).");
                (sent ??= new List<Held>()).Add(h);
            }
            if (sent == null) return;
            foreach (var h in sent) _held.Remove(h);
            SaveHeld();
        }

        // ------------------------------------------------------------------ renamed by its owner

        private static NPCFollower Ours(string uid)
        {
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null || string.IsNullOrEmpty(uid)) return null;
            foreach (var f in nm.FollowerList)
                if (f != null && (f.UID == uid || (string.IsNullOrEmpty(f.UID) && uid == "KEY:" + f.NPCKey))) return f;
            return null;
        }

        /// <summary>
        /// We renamed our pet: its record takes the name now and everyone hears it (not ~15 s later). When someone
        /// else runs the map, the dog we see is their copy of ours (ours is kept out of sight there): the name goes
        /// to ours as well, or it would put the old one back (and save it).
        /// </summary>
        [HarmonyPostfix, HarmonyPatch(typeof(RenamePanel), nameof(RenamePanel.Ok))]
        private static void AfterRename(RenamePanel __instance)
        {
            try
            {
                var n = __instance != null ? __instance.My : null;
                if (n == null || !CoopFlow.InSharedWorld || QuestPeople.IsQuestPerson(n.NPCKey)) return;
                var t = n.GetComponent<OwnerTag>();
                var sc = n.GetComponent<StayCopy>();
                if ((t != null && t.Owner != Me) || (sc != null && sc.Owner != Me)) return;
                var f = Ours(string.IsNullOrEmpty(n.UID) ? "KEY:" + n.NPCKey : n.UID) ?? (t != null ? Ours(t.Uid) : null) ?? (sc != null ? Ours(sc.Uid) : null);
                if (f == null) { Plugin.Log.LogInfo($"Renamed {n.NPCKey} to '{n.Name}': not one of our list."); return; }
                string uid = string.IsNullOrEmpty(f.UID) ? "KEY:" + f.NPCKey : f.UID;
                string name = n.Name, was = f.Name;
                f.Name = name;
                int more = 0;
                foreach (var x in Object.FindObjectsOfType<NPCCharacter>(true))
                {
                    if (x == null || x == n || x.NPCKey != f.NPCKey || x.Name == name) continue;
                    var xt = x.GetComponent<OwnerTag>(); var xs = x.GetComponent<StayCopy>();
                    if ((xt != null && xt.Owner != Me) || (xs != null && xs.Owner != Me)) continue;
                    bool ours = (!string.IsNullOrEmpty(f.UID) && x.UID == f.UID) || (xt != null && xt.Uid == uid) || (xs != null && xs.Uid == uid) || f.NpcCharacter == x;
                    if (!ours) continue;
                    x.Name = name; more++;
                }
                Plugin.Log.LogInfo($"Renamed our {f.NPCKey} '{was}' -> '{name}'{(more > 0 ? $" (and {more} more of it here: ours kept out of sight / a copy)" : "")}: everyone hears it now.");
                Santhai.RefreshNPCList = true;
                StaySync.SendNow();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pet rename: {e.Message}"); }
        }

        // ------------------------------------------------------------------ only the owner names it / lets it go

        [HarmonyPrefix, HarmonyPatch(typeof(SaveNPCName), nameof(SaveNPCName.SetName))]
        private static bool BeforeName(SaveNPCName __instance)
        {
            try
            {
                var n = __instance != null ? __instance.My : null;
                if (!TheirPet(n, out var o, out var uid)) return true;
                string who = Who(o);
                Say(Lang.T($"{NameOf(n, o, uid)} เป็นของ {who} - ตั้งชื่อได้แค่เจ้าของ", $"{NameOf(n, o, uid)} is {who}'s. Only the owner can name it"), null);
                Plugin.Log.LogInfo($"Naming {who}'s {n.NPCKey}: only its owner can.");
                return false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pet name: {e.Message}"); return true; }
        }

        [HarmonyPrefix, HarmonyPatch(typeof(ReleaseDog), nameof(ReleaseDog.LetGo))]
        private static bool BeforeLetGo(ReleaseDog __instance)
        {
            try
            {
                var n = __instance != null ? __instance.GetComponent<NPCCharacter>() : null;
                if (!TheirPet(n, out var o, out var uid)) return true;
                string who = Who(o);
                Say(Lang.T($"{NameOf(n, o, uid)} เป็นของ {who} - ปล่อยได้แค่เจ้าของ", $"{NameOf(n, o, uid)} is {who}'s. Only the owner can let it go"), null);
                Plugin.Log.LogInfo($"Letting go of {who}'s {n.NPCKey}: only its owner can.");
                return false;
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Pet let go: {e.Message}"); return true; }
        }
    }
}
