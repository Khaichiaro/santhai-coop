using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Marriage (Chef J or Shino, or both: the game's one-spouse rule is lifted). Each player marries their own:
    ///  - proposing to another player's one (their follower or spouse shown here) is refused;
    ///  - a wedding is told on every screen, and those in the same map hear the wedding song;
    ///  - the spouse's daily gift goes into the chest of its own player's house only (not a friend's house we stand in).
    /// The spouse then lives in its player's own house and shows to others as "เจ ของ (name)", like any follower.
    /// </summary>
    internal static class Marriage
    {
        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        /// <summary>Whose this NPC is when it is another player's (0: ours, or the map's own).</summary>
        internal static ulong OthersOwner(NPCCharacter n)
        {
            if (n == null || !CoopFlow.InSharedWorld) return 0;
            ulong o = 0;
            var c = n.GetComponent<StayCopy>(); if (c != null) o = c.Owner;
            var t = n.GetComponent<OwnerTag>(); if (o == 0 && t != null) o = t.Owner;
            var l = n.GetComponent<LiveTarget>(); if (o == 0 && l != null) o = l.Owner;
            return o != 0 && o != Me ? o : 0;
        }

        private static string NameOf(string key)
        {
            var d = Santhai.npcManger != null ? Santhai.npcManger.GetNPCData(key) : null;
            if (d == null) return key == "JAY" ? Lang.T("เชฟเจ", "Chef J") : key == "CHIN" ? Lang.T("ชีโน่", "Shino") : key;
            return Santhai.Language == Santhai.GameLanguage.TH || string.IsNullOrEmpty(d.NameENG) ? d.Name : d.NameENG;
        }

        private static void Tell(string text)
        {
            Santhai.ShowText(text, 5f);
            Santhai.AddActionText(text, Santhai.gameData != null ? Santhai.gameData.LoveIcon : null, "coopwedding", 6f, permanence: false);
            CoopChat.Instance?.System(text);
        }

        /// <summary>We just married (key: JAY / CHIN): everyone hears it.</summary>
        private static void SendWedding(string key)
        {
            var s = S;
            if (s == null || !s.InLobby || s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.Wedding, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current); w.Write(key);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo($"We married {key} in {HomeMaps.Current}: told everyone.");
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                string map = r.ReadString(), key = r.ReadString();
                if (!CoopFlow.InSharedSession) return;
                string who = S != null ? S.InGameName(owner) : "?";
                Tell(Lang.T($"{who} แต่งงานกับ{NameOf(key)}แล้ว", $"{who} married {NameOf(key)}"));
                bool here = map == HomeMaps.Current;
                if (here && Santhai.gameData != null && Santhai.gameData.WeddingSong != null) Santhai.Play2DSound(Santhai.gameData.WeddingSong, true);
                Plugin.Log.LogInfo($"{who} married {key} in {map}{(here ? " (here: the wedding song plays)" : "")}.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Wedding message: {e.Message}"); }
        }

        // ------------------------------------------------------------------ debug window (this character only)

        private static readonly string[] Spouses = { "JAY", "CHIN" };
        private static string WedEvent(string key) => key == "JAY" ? "WEDDED" : "WEDDEDCHIN";

        internal static string DebugState
        {
            get
            {
                var pm = Santhai.playerManager; var rm = Santhai.relationshipManager;
                if (pm == null || pm.Player == null || rm == null) return "-";
                var sb = new System.Text.StringBuilder();
                foreach (var k in Spouses)
                {
                    int lv = rm.GetRelationLevel(k);
                    sb.Append(NameOf(k)).Append(": ").Append(pm.IsEvented(WedEvent(k)) ? Lang.T("แต่งแล้ว", "married") : lv < 0 ? Lang.T("ยังไม่รู้จัก", "not met") : Lang.T("ความสัมพันธ์ ", "bond ") + lv).Append(" | ");
                }
                var ring = Ring();
                int rings = ring != null && pm.Player.Inventory != null ? pm.Player.Inventory.GetItemNumber(ring) : 0;
                sb.Append(Lang.T("แหวน ", "rings ")).Append(rings).Append(Lang.T(" | บ้าน ", " | house ")).Append(pm.IsEvented("MYHOUSE") || pm.IsEvented("UPGRADED") ? Lang.T("มีแล้ว", "yes") : Lang.T("ยังไม่มี", "no"));
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------------ daily gifts

        /// <summary>
        /// Each spouse leaves a gift in our house's chest (HC1) every day. The game's own one (NPCAddItem) is only on
        /// Chef J, needs him standing in the house at that moment, and Shino has none: married to both, or with them
        /// waiting in the yard, the chest stayed empty. Now: one gift per spouse per game day since the last one (up to
        /// a week's), put in when we are in our own house. The items are the game's (Chef J's list; Shino's own if her
        /// character has one).
        /// </summary>
        private const int MaxGiftDays = 7;
        private static float _nextGift;

        // ------------------------------------------------------------------ married again after being left

        /// <summary>Set when another player married our spouse away from us; cleared once it has said its talk at the re-wedding.</summary>
        private static string LeftKey(string key) => "SanthaiCoop_SpouseLeftUs_" + (Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : "") + "_" + key;

        internal static bool WasLeft(string key) => Santhai.playerManager != null && PlayerPrefs.GetInt(LeftKey(key), 0) == 1;

        /// <summary>Another player married it away from us: at our next wedding with it, it teases us a little.</summary>
        internal static void NoteLeft(string key)
        {
            try { PlayerPrefs.SetInt(LeftKey(key), 1); PlayerPrefs.Save(); Plugin.Log.LogInfo($"{key} left us for someone else: if we marry it again, it says so."); }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Spouse left: {e.Message}"); }
        }

        /// <summary>The talk after a wedding with one that left us before: (begin, done), Thai then English.</summary>
        private static readonly System.Collections.Generic.Dictionary<string, string[]> BackAgain = new System.Collections.Generic.Dictionary<string, string[]>
        {
            ["JAY"] = new[]
            {
                "อ้าว กลับมาขอแต่งกับข้าอีกแล้วเหรอ ทั้งที่ข้าเคยหนีไปแต่งกับคนอื่นแท้ๆ เจ้านี่ใจกว้างจริงๆ นะ",
                "ครั้งนี้ข้าไม่ไปไหนแล้ว จะเตรียมอาหารไว้ในตู้ให้เจ้ากินทุกวันเหมือนเดิมนะ แหะๆ",
                "Oh? Asking me again, even after I ran off and married someone else? You really are big-hearted.",
                "I'm not going anywhere this time. I'll keep food in the cupboard for you every day, like before. Hehe.",
            },
            ["CHIN"] = new[]
            {
                "กลับมาขอแต่งอีกรอบเลยเหรอ ทั้งที่เคยโดนนอกใจไปแล้วครั้งนึงแท้ๆ ยังรักกันขนาดนี้เลยเหรอ",
                "รอบนี้จะไม่ไปไหนอีกแล้ว ขอให้เรามีแต่ความสุขกันนะ",
                "Proposing again, even after I cheated on you once? You must really love me.",
                "I'm not going anywhere this time. Let's be happy together.",
            },
        };

        private static void SetLine(System.Collections.Generic.List<NPCDialog> list, string th, string en)
        {
            if (list == null || list.Count == 0 || list[0] == null) return;
            list[0].TextTH = th; list[0].TextENG = en;
        }

        // ------------------------------------------------------------------ Jeh Leng knows

        /// <summary>Set ("KEY|their name") when we married someone else's spouse away from them; Jeh Leng teases us once.</summary>
        private static string StoleKey() => "SanthaiCoop_TookSpouse_" + (Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : "");

        private static string _stole, _stoleFor;

        /// <summary>Whom we took (JAY / CHIN) that Jeh Leng still has to tease us about, or "" (kept in memory: asked every frame).</summary>
        private static string Stole()
        {
            var pm = Santhai.playerManager;
            if (pm == null) return "";
            if (_stoleFor != pm.PlayerUID) { _stoleFor = pm.PlayerUID; _stole = PlayerPrefs.GetString(StoleKey(), ""); }
            var v = _stole ?? "";
            int bar = v.IndexOf('|');
            return bar >= 0 ? v.Substring(0, bar) : v;
        }

        /// <summary>Whom we took it from (their in-game name then), or "" (not known: taken before 0.25.23).</summary>
        private static string StoleFrom()
        {
            Stole();
            var v = _stole ?? "";
            int bar = v.IndexOf('|');
            return bar >= 0 ? v.Substring(bar + 1) : "";
        }

        private static void SetStole(string key)
        {
            if (string.IsNullOrEmpty(key)) PlayerPrefs.DeleteKey(StoleKey()); else PlayerPrefs.SetString(StoleKey(), key);
            PlayerPrefs.Save();
            _stoleFor = Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : null; _stole = key ?? "";
        }

        internal static void NoteStole(string key, string from)
        {
            try
            {
                SetStole(string.IsNullOrEmpty(from) ? key : key + "|" + from.Replace("|", " "));
                Plugin.Log.LogInfo($"We married {key} away from {from ?? "someone else"}: Jeh Leng has something to say about it.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Took a spouse: {e.Message}"); }
        }

        /// <summary>
        /// Jeh Leng's line (Thai, English, answer Thai, answer English), by whom we took (Chef J a wife, Shino a husband)
        /// and from whom. In her own way of talking: the shop auntie who knows everyone's news (ข้า / เจ้า, โห! อ้าว! ใช่มะ).
        /// </summary>
        private static string[] LengLines(string key, string from)
        {
            bool known = !string.IsNullOrEmpty(from);
            string fromTh = known ? "บ้าน" + from : "บ้านคนอื่น";
            string fromEn = known ? from : "someone else";
            return key == "CHIN"
                ? new[]
                {
                    $"อ้าว! ลือกันทั้งตลาดเลยนะว่า <NAME> ไปแย่งชีโน่มาจาก{fromTh} หน้าตาก็ดูซื่อๆ แท้ๆ ร้ายไม่เบาเลยนะเจ้า บ้านไหนมีผัวหล่อๆ คงต้องเก็บไว้ดีๆ แล้วล่ะทีนี้",
                    $"Oh! The whole market's talking: <NAME> took Shino away from {fromEn}. Such an innocent face, too. Wicked one, aren't you? Anyone with a handsome husband had better keep him close now.",
                    "แหะๆ", "Hehe",
                }
                : new[]
                {
                    $"โห! ลือกันทั้งตลาดเลยนะว่า <NAME> ไปแย่งเชฟเจมาจาก{fromTh} ร้ายไม่เบาเลยนะเจ้า แต่ก็นะ ข้าว่าเจ้าคงไม่ได้ชอบผัวเขาหรอก อยากได้เมียเขาต่างหากล่ะสิ ใช่มะ",
                    $"Oh my! The whole market's talking: <NAME> took Chef J away from {fromEn}. Wicked one, aren't you? Well, I bet it wasn't the husband you were after. You wanted the wife, right?",
                    "แหะๆ", "Hehe",
                };
        }

        /// <summary>Jeh Leng has the tease to say: we took someone's spouse and have no quest of hers going (one not taken yet waits).</summary>
        private static bool LengTeases() => Stole() != "" && (Santhai.playerQuest == null || !Santhai.playerQuest.IsIncompleted("LEG"));

        private static NPCQuestList _lengShown;
        /// <summary>When we were first free and near enough for Jeh Leng to come and say it (0: not yet).</summary>
        private static float _lengReadyAt;

        private static string GiftKey(string key) => "SanthaiCoop_SpouseGiftDay_" + (Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : "") + "_" + key;

        private static bool _winesLogged;

        private static ItemData[] GiftsOf(string key)
        {
            var nm = Santhai.npcManger;
            if (nm == null) return null;
            if (key == "CHIN" && Santhai.itemManager != null && Santhai.itemManager.Items != null)
            {
                // Shino (the bar) gives wine
                var wines = new System.Collections.Generic.List<ItemData>();
                foreach (var it in Santhai.itemManager.Items)
                    if (it != null && ((it.Name != null && it.Name.Contains("ไวน์")) || (it.NameENG != null && it.NameENG.IndexOf("wine", System.StringComparison.OrdinalIgnoreCase) >= 0))) wines.Add(it);
                if (!_winesLogged) { _winesLogged = true; Plugin.Log.LogInfo($"Shino's gifts: {wines.Count} wine(s): {string.Join(", ", wines.ConvertAll(w => w.ItemKey + " " + w.NameENG))}."); }
                if (wines.Count > 0) return wines.ToArray();
            }
            foreach (var k in new[] { key, "JAY" })
            {
                var p = nm.FindNPCObjectResourceByKey(k);
                var giver = p != null ? p.GetComponentInChildren<NPCAddItem>(true) : null;
                if (giver != null && giver.ItemGives != null && giver.ItemGives.Length > 0) return giver.ItemGives;
            }
            return null;
        }

        internal static void Tick()
        {
            if (Time.unscaledTime < _nextGift) return;
            _nextGift = Time.unscaledTime + 1f;
            try
            {
                if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
                var pm = Santhai.playerManager; var tm = Santhai.timer;
                if (pm == null || pm.Player == null || tm == null || string.IsNullOrEmpty(pm.PlayerUID)) return;
                var pqs = Santhai.playerQuest;
                if (pqs != null && pqs.Completed != null)
                    foreach (var k in Spouses)
                        if (WasLeft(k) && pm.IsEvented(WedEvent(k)) && pqs.Completed.Contains(WedQuest(k)))
                        {
                            PlayerPrefs.DeleteKey(LeftKey(k)); PlayerPrefs.Save();
                            Plugin.Log.LogInfo($"{k} said its talk at our wedding again: back to the usual one next time.");
                        }
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
                if ((scene != "myhouse" && scene != "myhousebuild") || HomeMaps.InOthersHouse) return;
                CharacterInventory chest = null;
                foreach (var c in Object.FindObjectsOfType<CharacterInventory>()) if (c != null && c.KeySuffix == "HC1") { chest = c; break; }
                if (chest == null) return;
                int today = Mathf.FloorToInt(tm.TotalDays);
                foreach (var k in Spouses)
                {
                    if (!pm.IsEvented(WedEvent(k))) continue;
                    string pk = GiftKey(k);
                    int last = PlayerPrefs.GetInt(pk, today - 1);
                    if (last > today) last = today; // (an older save loaded)
                    int days = Mathf.Min(today - last, MaxGiftDays);
                    if (days <= 0) continue;
                    var gifts = GiftsOf(k);
                    if (gifts == null) { Plugin.Log.LogInfo($"Spouse gift ({k}): no gift list in the game's characters."); PlayerPrefs.SetInt(pk, today); continue; }
                    var names = new System.Collections.Generic.List<string>();
                    for (int i = 0; i < days; i++)
                    {
                        var it = gifts[Random.Range(0, gifts.Length)];
                        if (it == null) continue;
                        chest.AddItemByItemData(it, 1, "");
                        names.Add(it.name);
                    }
                    PlayerPrefs.SetInt(pk, today);
                    PlayerPrefs.Save();
                    Plugin.Log.LogInfo($"Spouse gift: {k} left {names.Count} in our house chest ({days} day(s) since the last): {string.Join(", ", names.ToArray())}.");
                    try { Santhai.AddActionText(Lang.T($"{NameOf(k)}วางของขวัญไว้ในหีบในบ้าน", $"{NameOf(k)} left a gift in the chest at home"), Santhai.gameData != null ? Santhai.gameData.LoveIcon : null, "spousegift" + k, 4f, permanence: false); } catch { }
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Spouse gifts: {e.Message}"); }
        }

        /// <summary>What the game's data says about Chef J's and Shino's options and gifts (to the log, once).</summary>
        internal static void LogOptionRules()
        {
            foreach (var k in Spouses)
            {
                var p = PrefabCache.Get(k);
                if (p == null) { Plugin.Log.LogInfo($"Spouse {k}: no character of it in the game's data."); continue; }
                var sb = new System.Text.StringBuilder();
                var ol = p.GetComponentInChildren<InteractiveOptionsList>(true);
                if (ol != null && ol.Options != null)
                    foreach (var o in ol.Options)
                    {
                        if (o == null) continue;
                        bool ruled = !string.IsNullOrEmpty(o.Evented) || !string.IsNullOrEmpty(o.NoEvented) || !string.IsNullOrEmpty(o.Quested) || !string.IsNullOrEmpty(o.NoQuest) || !string.IsNullOrEmpty(o.Tag);
                        if (!ruled) continue;
                        sb.Append($"\n   {o.Method}: tag '{o.Tag}' evented '{o.Evented}' no-evented '{o.NoEvented}' quested '{o.Quested}' no-quest '{o.NoQuest}' relationship {o.RelationLevelto} done-quests {o.CompletedQuestCount}");
                    }
                var rw = p.GetComponentsInChildren<ReadyWedding>(true);
                var gift = p.GetComponentInChildren<NPCAddItem>(true);
                Plugin.Log.LogInfo($"Spouse {k} ({p.name}): wedding-ready for {string.Join(",", System.Array.ConvertAll(rw, r => r.NPCKey))}; daily gift {(gift != null ? gift.ItemGives.Length + " kinds" : "none")}; options with rules:{(sb.Length > 0 ? sb.ToString() : " none")}");
            }
        }

        private static ItemData Ring()
        {
            foreach (var rw in Object.FindObjectsOfType<ReadyWedding>(true)) if (rw != null && rw.ItemRing != null) return rw.ItemRing;
            return Santhai.itemManager != null ? Santhai.itemManager.GetItemDataByItemKey("RING") : null;
        }

        /// <summary>Ready to marry either: relationship 6 with Chef J and Chin (the most before a wedding), two rings.</summary>
        internal static string DebugReady()
        {
            var pm = Santhai.playerManager; var rm = Santhai.relationshipManager;
            if (pm == null || pm.Player == null || rm == null) return Lang.T("เข้าเกมก่อน", "Enter the game first");
            foreach (var k in Spouses) if (!pm.IsEvented(WedEvent(k))) rm.SetRelationShip(k, 6);
            var ring = Ring();
            if (ring == null) return Lang.T("ตั้งความสัมพันธ์ 6 แล้ว แต่หาแหวนในเกมไม่เจอ (ไปที่ที่มีเชฟเจหรือชีโน่ก่อนแล้วกดใหม่)", "Bond set to 6, but no ring was found in the game (go where Chef J or Shino is, then press again)");
            int have = pm.Player.Inventory.GetItemNumber(ring);
            if (have < 2) pm.Player.Inventory.AddItemByItemData(ring, 2 - have, "");
            string house = pm.IsEvented("MYHOUSE") || pm.IsEvented("UPGRADED") ? "" : Lang.T(" (ยังไม่มีบ้าน: เกมจะยังไม่ให้แต่ง)", " (no house yet: the game won't allow the wedding)");
            return Lang.T("ความสัมพันธ์เชฟเจ/ชีโน่ 6 + แหวน 2 วง แล้ว: คุยกับเชฟเจหรือชีโน่เพื่อขอแต่งงาน", "Chef J/Shino bond 6 + 2 rings: talk to Chef J or Shino to propose") + house;
        }

        /// <summary>The house the game wants before a wedding (as buying it does): to test without buying one.</summary>
        internal static string DebugHouse()
        {
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null) return Lang.T("เข้าเกมก่อน", "Enter the game first");
            if (pm.IsEvented("MYHOUSE") || pm.IsEvented("UPGRADED")) return Lang.T("มีบ้านอยู่แล้ว", "You already have a house");
            pm.SetEvented("MYHOUSE");
            return Lang.T("นับว่ามีบ้านแล้ว (เหมือนซื้อบ้าน): ขอแต่งงานได้ถ้ามีแหวนและความสัมพันธ์ถึง", "Counted as having a house (like buying one): you can propose with a ring and enough bond");
        }

        /// <summary>Undo the wedding with one of them on this character (to test again); the other one stays married.</summary>
        /// <summary>The spouse's "we got married" talk quest.</summary>
        private static string WedQuest(string key) => key == "JAY" ? "JAY11" : "CHIN9";

        /// <summary>No longer married to it: its "we got married" talk (JAY11 / CHIN9) comes again at the next wedding.</summary>
        private static void ReopenTalk(string key)
        {
            string q = WedQuest(key);
            var pq = Santhai.playerQuest;
            if (pq == null) return;
            bool done = pq.Completed != null && pq.Completed.Remove(q);
            int going = pq.InCompleteQuest != null ? pq.InCompleteQuest.RemoveAll(x => x != null && x.QuestInstance != null && x.QuestInstance.QuestKey == q) : 0;
            if (done || going > 0) Plugin.Log.LogInfo($"Quest {q} open again: not married to {key} any more, the talk comes at the next wedding.");
        }

        internal static string DebugUnwed(string key)
        {
            var pm = Santhai.playerManager; var rm = Santhai.relationshipManager;
            if (pm == null || rm == null) return Lang.T("เข้าเกมก่อน", "Enter the game first");
            if (!pm.IsEvented(WedEvent(key))) return Lang.T($"ยังไม่ได้แต่งกับ{NameOf(key)}", $"Not married to {NameOf(key)}");
            pm.RemoveEvented(WedEvent(key));
            rm.SetRelationShip(key, 6);
            rm.SetMaximumRelationship();
            SpouseShare.OnUnwed(key);
            return Lang.T($"ยกเลิกแต่งงานกับ{NameOf(key)}แล้ว (ความสัมพันธ์กลับเป็น 6 และแต่งใหม่จะมีบทพูดหลังแต่งอีกครั้ง) ถ้าไม่แต่งใหม่ คืนนี้{NameOf(key)}จะกลับไปที่เดิมของตัวเองตามเกม", $"Wedding with {NameOf(key)} undone (bond back to 6; marrying again plays the after-wedding talk again). If you don't marry again, tonight {NameOf(key)} goes back to their own place, as in the game");
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Proposing to another player's Chef J / Chin: only your own one.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.WeddingAskJay))]
            private static bool AskJay(NPCCharacter __instance) => !Refuse(__instance);

            [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.WeddingAskChin))]
            private static bool AskChin(NPCCharacter __instance) => !Refuse(__instance);

            private static bool Refuse(NPCCharacter n)
            {
                try
                {
                    ulong o = OthersOwner(n);
                    if (o == 0) return false;
                    if (!SpouseShare.Copies) { Plugin.Log.LogInfo($"Proposing to {n.NPCKey} (with {S?.InGameName(o)}): one in the world, a wedding takes it."); return false; }
                    string who = S != null ? S.InGameName(o) : "?";
                    if (Santhai.HUD != null) { Santhai.HUD.BackToFocusPlayer(); Santhai.HUD.CloseAll(); }
                    Santhai.AddActionText(Lang.T($"{n.Name} ของ {who} - แต่งงานได้กับ{n.Name}ของตัวเองเท่านั้น", $"{Lang.Npc(n)} is {who}'s. You can only marry your own {Lang.Npc(n)}"),
                                          Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                    Plugin.Log.LogInfo($"Proposing to {who}'s {n.NPCKey}: refused (only our own one).");
                    return true;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Wedding ask: {e.Message}"); return false; }
            }

            /// <summary>A wedding undone (another player married it, or the debug button): the talk comes again next time.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.RemoveEvented))]
            private static void Unmarried(PlayerManager __instance, string evented)
            {
                try
                {
                    if ((evented != "WEDDED" && evented != "WEDDEDCHIN") || !__instance.IsEvented(evented)) return;
                    ReopenTalk(evented == "WEDDED" ? "JAY" : "CHIN");
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Unwed: {e.Message}"); }
            }

            /// <summary>The wedding itself (the game marks us married): tell everyone.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.SetEvented))]
            private static void Married(PlayerManager __instance, string evented)
            {
                try
                {
                    if (evented != "WEDDED" && evented != "WEDDEDCHIN") return;
                    if (!CoopFlow.InSharedSession || __instance.IsEvented(evented)) return;
                    if (SpouseShare.TakenFromSomeone(evented == "WEDDED" ? "JAY" : "CHIN")) NoteStole(evented == "WEDDED" ? "JAY" : "CHIN", SpouseShare.TakenFromName(evented == "WEDDED" ? "JAY" : "CHIN"));
                    SendWedding(evented == "WEDDED" ? "JAY" : "CHIN");
                    SpouseShare.OnWed(evented == "WEDDED" ? "JAY" : "CHIN");
                    // the game sends the newlyweds to "myhouse" next: our own house, wherever the wedding was
                    // (married in someone else's house it would keep us in theirs)
                    if (Santhai.Wedding) { HomeMaps.SetNextOwner(0); Plugin.Log.LogInfo("Wedding: the trip home goes to our own house."); }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Wedding: {e.Message}"); }
            }

            /// <summary>
            /// Both can be married (a harem): the game's wedding sends the other one away (out of our followers list),
            /// the one way it keeps to one spouse. The other one stays now.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.RemoveFollowing))]
            private static bool KeepOther(string npcKey)
            {
                try
                {
                    if (!Santhai.Wedding || (npcKey != "JAY" && npcKey != "CHIN")) return true;
                    if (!System.Environment.StackTrace.Contains("startWedding")) return true;
                    Plugin.Log.LogInfo($"Wedding: {npcKey} stays with us too (both can be married).");
                    return false;
                }
                catch { return true; }
            }

            /// <summary>
            /// Married to one, the game marks the other one's "married" quest (JAY11 / CHIN9, the talk after the
            /// wedding) as done. With both possible it stays open: before that wedding (one closed that way before is
            /// opened again), and after it too, so the second spouse still says it at home (the game closed it on the
            /// way, married to both, before they could).
            /// </summary>
            private static readonly System.Collections.Generic.HashSet<string> _talkKept = new System.Collections.Generic.HashSet<string>();

            [HarmonyPrefix, HarmonyPatch(typeof(NPCQuestList), "setCompleted")]
            private static bool KeepQuestOpen(string key)
            {
                try
                {
                    string ev = key == "JAY11" ? "WEDDED" : key == "CHIN9" ? "WEDDEDCHIN" : null;
                    var pm = Santhai.playerManager;
                    if (ev == null || pm == null) return true;
                    var pq = Santhai.playerQuest;
                    if (!pm.IsEvented(ev))
                    {
                        if (pq != null && pq.Completed != null && pq.Completed.Remove(key))
                            Plugin.Log.LogInfo($"Quest {key} open again: the game had closed it when we married the other one.");
                    }
                    else if (pq != null && pq.Completed != null && !pq.Completed.Contains(key) && _talkKept.Add(key))
                        Plugin.Log.LogInfo($"Quest {key} left open: married to both, the spouse still says the talk after the wedding.");
                    return false;
                }
                catch { return true; }
            }

            /// <summary>
            /// In the game's data Chef J's and Shino's options (follow me, give, teleport, propose) are hidden once married
            /// to the other one (NoEvented WEDDED / WEDDEDCHIN). With both possible that rule is left out while the
            /// options are worked out (put back right after); their other rules (ring, house, relationship...) still decide.
            /// </summary>
            private static readonly System.Collections.Generic.HashSet<string> _optionsLogged = new System.Collections.Generic.HashSet<string>();

            [HarmonyPrefix, HarmonyPatch(typeof(InteractiveOptionsList), nameof(InteractiveOptionsList.GetObjectOption), new System.Type[0])]
            private static void BeforeOptions(InteractiveOptionsList __instance, out System.Collections.Generic.List<(InteractiveOption o, string ne, string nq)> __state)
            {
                __state = null;
                try
                {
                    var n = __instance != null ? __instance.GetComponent<NPCCharacter>() : null;
                    if (n == null || (n.NPCKey != "JAY" && n.NPCKey != "CHIN") || __instance.Options == null) return;
                    string key = n.NPCKey, otherKey = key == "JAY" ? "CHIN" : "JAY";
                    string otherEv = WedEvent(otherKey), otherQuest = otherKey == "JAY" ? "JAY11" : "CHIN9";
                    foreach (var o in __instance.Options)
                    {
                        if (o == null) continue;
                        bool ne = o.NoEvented == otherEv || o.NoEvented == otherQuest;
                        bool nq = o.NoQuest == otherQuest || o.NoQuest == otherEv;
                        if (!ne && !nq) continue;
                        (__state ??= new System.Collections.Generic.List<(InteractiveOption, string, string)>()).Add((o, o.NoEvented, o.NoQuest));
                        if (ne) o.NoEvented = null;
                        if (nq) o.NoQuest = null;
                        if (_optionsLogged.Add(key + "|" + o.Method)) Plugin.Log.LogInfo($"Option '{o.Method}' on {key}: shown even when married to {otherKey} (both can be married).");
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Proposal option: {e.Message}"); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(InteractiveOptionsList), nameof(InteractiveOptionsList.GetObjectOption), new System.Type[0])]
            private static void AfterOptions(System.Collections.Generic.List<(InteractiveOption o, string ne, string nq)> __state)
            {
                if (__state == null) return;
                foreach (var (o, ne, nq) in __state) { o.NoEvented = ne; o.NoQuest = nq; }
            }

            /// <summary>
            /// The game shows its wedding line 2 s after the wedding, wherever the trip home is by then. Online the trip
            /// takes longer (save, map control), so the line came under the loading cover. Online it waits for arrival.
            /// </summary>
            /// <summary>
            /// Chef J's "we got married" talk (JAY11) is marked to come before his other quests; Shino's (CHIN9) is not,
            /// so with any other Shino quest still open (taken and not done, or skipped by the debug button) she talks
            /// about that one and never says it. Hers comes first now too, like his.
            /// </summary>
            private static bool _shinoLogged;

            [HarmonyPostfix, HarmonyPatch(typeof(NPCQuestList), "Start")]
            private static void ShinoTalksFirst(NPCQuestList __instance)
            {
                try
                {
                    var n = __instance != null ? __instance.GetComponent<NPCCharacter>() : null;
                    if (n == null || (n.NPCKey != "CHIN" && n.NPCKey != "JAY") || __instance.QuestAll == null) return;
                    string talk = WedQuest(n.NPCKey);
                    foreach (var q in __instance.QuestAll)
                    {
                        if (q == null || q.QuestKey != talk) continue;
                        if (n.NPCKey == "CHIN" && !q.IsHighPriolity)
                        {
                            q.IsHighPriolity = true;
                            if (!_shinoLogged) { _shinoLogged = true; Plugin.Log.LogInfo("Shino's talk after the wedding (CHIN9) comes before her other quests, like Chef J's."); }
                        }
                        // married again after it left us for someone else: it teases us a little
                        if (WasLeft(n.NPCKey) && BackAgain.TryGetValue(n.NPCKey, out var lines))
                        {
                            SetLine(q.Dialog, lines[0], lines[2]);
                            SetLine(q.CompleteDialog, lines[1], lines[3]);
                            Plugin.Log.LogInfo($"{n.NPCKey}'s talk after the wedding: the 'married again after leaving us' one.");
                        }
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Spouse talk: {e.Message}"); }
            }

            /// <summary>Jeh Leng's "!" bubble (the quest one, her mark points at it) while she has the tease to say.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCQuestList), nameof(NPCQuestList.NPCOpenQuest))]
            private static bool LengQuestBubble(NPCQuestList __instance) => __instance == null || LengSays(__instance.gameObject);

            /// <summary>Talking to Jeh Leng (the "..." bubble) while she has the tease to say.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCDialogList), nameof(NPCDialogList.OpenThisNPC))]
            private static bool LengTalk(NPCDialogList __instance) => __instance == null || LengSays(__instance.gameObject);

            /// <summary>Jeh Leng says it (false: the game's own talk is skipped), or not her / nothing to say (true).</summary>
            private static bool LengSays(GameObject npcGo)
            {
                try
                {
                    if (!CoopFlow.InSharedWorld || npcGo == null) return true;
                    var n = npcGo.GetComponent<NPCCharacter>();
                    string took = Stole();
                    if (n == null || n.NPCKey != "LEG" || took == "") return true;
                    var ql = npcGo.GetComponent<NPCQuestList>();
                    if (!LengTeases()) { Plugin.Log.LogInfo($"Jeh Leng: a quest of hers is going, the tease about {took} waits."); return true; }
                    var hud = Santhai.HUD;
                    if (hud == null || hud.Dialog == null) return true;
                    var l = LengLines(took, StoleFrom());
                    var answer = new NPCOption("") { TextOption = l[2], TextOptionENG = l[3], OptionID = "", CanSkip = true };
                    answer.ActionMethod.Add(new ActionMessager("NPCCloseAll"));
                    var d = new NPCDialog { TextTH = l[0], TextENG = l[1], DialogID = "COOP_LENG_0" };
                    d.Option.Add(answer);
                    Santhai.CurrentTalkingTo = npcGo;
                    if (Santhai.playerQuest != null) Santhai.playerQuest.CurrentNPC = n;
                    hud.Dialog.NPCObject = npcGo;
                    hud.OpenOnlyDialog(new System.Collections.Generic.List<NPCDialog> { d }, "COOP_LENG");
                    SetStole(null);
                    if (ql != null && ql.MyNotiObj != null) ql.MyNotiObj.SetActive(false);
                    Plugin.Log.LogInfo($"Jeh Leng teased us about taking {took}.");
                    return false;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Jeh Leng: {e.Message}"); return true; }
            }

            /// <summary>
            /// What an NPC asks or offers next. (1) Jeh Leng with the tease to say: nothing of the game's own until she
            /// has said it (a quest of hers already going still comes first). (2) The talk after a wedding (JAY11 /
            /// CHIN9) when the world has someone else married to it: our save is behind (we lost it while away), and the
            /// spouse would come and say it to us before the save catches up.
            /// </summary>
            [HarmonyPostfix, HarmonyPatch(typeof(NPCQuestList), nameof(NPCQuestList.GetFirstQuest))]
            private static void NextTalk(NPCQuestList __instance, ref NPCQuestInstance __result)
            {
                try
                {
                    if (__result != null && (__result.QuestKey == "JAY11" || __result.QuestKey == "CHIN9"))
                    {
                        if (SpouseShare.MarriedToOther(__result.QuestKey == "JAY11" ? "JAY" : "CHIN")) __result = null;
                        return;
                    }
                    if (Stole() == "" || !CoopFlow.InSharedWorld) return;
                    var n = __instance.GetComponent<NPCCharacter>();
                    if (n != null && n.NPCKey == "LEG" && LengTeases()) __result = null;
                }
                catch { }
            }

            /// <summary>
            /// Jeh Leng with the tease to say, in place of the game's own Update for her: her "!" stays up (the game
            /// turned it off every frame when she has no quest to show, and the mark waits 1 s to draw each time it is
            /// turned on: never seen), she looks at us, and soon after we come in she says it herself, the way people
            /// with something to ask come to us (the game calls NPCOpenQuest then: she says it there).
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCQuestList), "Update")]
            private static bool LengUpdate(NPCQuestList __instance)
            {
                try
                {
                    if (Stole() == "" || __instance.MyNotiObj == null) return true;
                    var n = __instance.GetComponent<NPCCharacter>();
                    if (n == null || n.NPCKey != "LEG" || !CoopFlow.InSharedWorld || !LengTeases()) return true;
                    var mark = __instance.MyNotiObj;
                    mark.transform.localPosition = __instance.NotificationOffset;
                    if (!mark.activeSelf) mark.SetActive(true);
                    if (_lengShown != __instance)
                    {
                        _lengShown = __instance; _lengReadyAt = 0f;
                        Plugin.Log.LogInfo($"Jeh Leng shows her '!': she has something to say about us taking {Stole()}.");
                    }
                    var pm = Santhai.playerManager; var hud = Santhai.HUD;
                    if (!Santhai.IsPlayerLoaded || Santhai.TimeScale < 1f || pm == null || pm.Player == null || hud == null) { _lengReadyAt = 0f; return false; }
                    var me = pm.Player;
                    float dist = Vector3.Distance(me.transform.position, __instance.transform.position);
                    bool free = me.IsAlive && PlayerSync.Calm && !Santhai.IsLoadingScene && !hud.IsShowOption && !hud.IsDialogOpenned() &&
                                !Santhai.IsClickOption && !Santhai.IsPlayerAction;
                    if (dist > 15f || !free) { _lengReadyAt = 0f; return false; }
                    __instance.TargetFocus = me.gameObject;
                    var ai = __instance.GetComponent<AIController>();
                    if (ai != null) ai.OnFocused(me.gameObject);
                    if (_lengReadyAt <= 0f) { _lengReadyAt = Time.unscaledTime; return false; }
                    if (Time.unscaledTime - _lengReadyAt < 0.8f) return false;
                    _lengReadyAt = 0f;
                    Santhai.AddContectedNPC("LEG");
                    Plugin.Log.LogInfo($"Jeh Leng comes to say it ({dist:0.0} away).");
                    LengSays(__instance.gameObject);
                    return false;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Jeh Leng: {e.Message}"); return true; }
            }

            private static string _justWed;

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.SetEvented))]
            private static void NoteNewlywed(string evented)
            {
                if (Santhai.Wedding && (evented == "WEDDED" || evented == "WEDDEDCHIN")) _justWed = evented == "WEDDED" ? "JAY" : "CHIN";
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.Wedding))]
            private static bool WeddingLine(PlayerManager __instance)
            {
                if (_justWed != null) { __instance.StartCoroutine(FaceNewlywed(_justWed)); _justWed = null; }
                if (!CoopFlow.InSharedWorld) return true;
                __instance.StartCoroutine(ShowWeddingLine(__instance));
                return false;
            }

            /// <summary>
            /// After the wedding the game brings the spouse home on top of us (followers come in where we stand).
            /// Once home, the newlywed stands a step in front of us, facing us (the other spouse, if on us too, a bit further).
            /// </summary>
            private static System.Collections.IEnumerator FaceNewlywed(string key)
            {
                float t0 = Time.unscaledTime;
                while (Santhai.IsPlayerLoaded && Time.unscaledTime - t0 < 15f) yield return null; // the trip starts
                while ((!Santhai.IsPlayerLoaded || Santhai.IsLoadingScene) && Time.unscaledTime - t0 < 90f) yield return null; // arrived
                float until = Time.unscaledTime + 6f;
                bool done = false, otherDone = false;
                while (Time.unscaledTime < until && !(done && otherDone))
                {
                    var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                    if (p != null)
                    {
                        if (!done) done = PutInFront(p, key, 1.6f);
                        if (!otherDone) otherDone = PutInFront(p, key == "JAY" ? "CHIN" : "JAY", 2.8f);
                    }
                    yield return new WaitForSeconds(0.1f);
                }
                if (!done)
                {
                    var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                    string where = "not in this map";
                    if (p != null)
                        foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                            if (n != null && n.NPCKey == key) { where = $"{Vector2.Distance(n.transform.position, p.transform.position):0.0} from us"; break; }
                    Plugin.Log.LogInfo($"Wedding: {key} not moved in front of us ({where}).");
                }
            }

            /// <summary>The character of that kind standing on us (just brought in there, or walking in): a step in front, facing us.</summary>
            private static bool PutInFront(PlayerCharacter p, string key, float step)
            {
                Vector3 pp = p.transform.position;
                foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
                {
                    if (n == null || n.NPCKey != key || Mathf.Abs(n.transform.position.x - pp.x) > 1.2f || Mathf.Abs(n.transform.position.y - pp.y) > 2f) continue;
                    int dir = p.transform.localScale.x < 0f ? 1 : -1; // (Flip(1) = facing right = scale turned negative)
                    foreach (int d in new[] { dir, -dir })
                    {
                        float x = pp.x + d * step;
                        Vector2 g = Santhai.GetGroundTouch(new Vector2(x, pp.y + 2f));
                        if (g == Vector2.zero || Mathf.Abs(g.y - pp.y) > 3f) continue;
                        n.transform.position = new Vector3(g.x, g.y + 0.2f, n.transform.position.z);
                        var cs = n.GetComponent<CharacterSystem>();
                        if (cs != null) { cs.ApplyFaceDirection(-d); cs.Flip(-d); }
                        if (d != dir) p.Flip(d);
                        Plugin.Log.LogInfo($"Wedding: {key} stands {step:0.0} in front of us ({(d > 0 ? "right" : "left")}), facing us.");
                        return true;
                    }
                    return false;
                }
                return false;
            }

            private static System.Collections.IEnumerator ShowWeddingLine(PlayerManager pm)
            {
                float t0 = Time.unscaledTime;
                while (Santhai.IsPlayerLoaded && Time.unscaledTime - t0 < 15f) yield return null; // the trip starts
                while ((!Santhai.IsPlayerLoaded || Santhai.IsLoadingScene || !Santhai.IsPlayable) && Time.unscaledTime - t0 < 90f) yield return null; // arrived
                yield return new WaitForSecondsRealtime(2f);
                var t = pm != null ? pm.WeddingText : null;
                if (t == null || t.Length < 2) yield break;
                Santhai.ShowText(Santhai.Language == Santhai.GameLanguage.EN ? t[0] : t[1]);
                Plugin.Log.LogInfo($"Wedding line shown {Time.unscaledTime - t0:0.0} s after the wedding.");
            }

            private static readonly AccessTools.FieldRef<NPCAddItem, bool> CanGive = AccessTools.FieldRefAccess<NPCAddItem, bool>("canGive");

            /// <summary>
            /// The daily gift: the game lets it come only when married to Chef J (even Shino's). Each spouse's own
            /// wedding now; another player's spouse shown here gives us nothing.
            /// </summary>
            [HarmonyPostfix, HarmonyPatch(typeof(NPCAddItem), "Start")]
            private static void GiftFrom(NPCAddItem __instance)
            {
                try
                {
                    var pm = Santhai.playerManager;
                    if (pm == null || __instance == null) return;
                    var n = __instance.GetComponentInParent<NPCCharacter>();
                    string key = n != null ? n.NPCKey : null;
                    bool can = key == "CHIN" ? pm.IsEvented("WEDDEDCHIN")
                             : key == "JAY" ? pm.IsEvented("WEDDED")
                             : pm.IsEvented("WEDDED") || pm.IsEvented("WEDDEDCHIN");
                    if (n != null && OthersOwner(n) != 0) can = false;
                    bool was = CanGive(__instance);
                    CanGive(__instance) = can;
                    if (can != was || key == null)
                        Plugin.Log.LogInfo($"Spouse gift from {__instance.name} ({key ?? "not on a person"}) in {UnityEngine.SceneManagement.SceneManager.GetActiveScene().name}: {(can ? "gives" : "gives nothing")} (the game said {(was ? "gives" : "nothing")}).");
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Spouse gift: {e.Message}"); }
            }

            /// <summary>The game's own daily gift (Chef J only, when he stands in the house): the mod gives them now (Tick).</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCAddItem), nameof(NPCAddItem.GiveItem))]
            private static bool Gift() => !CoopFlow.InSharedWorld;
        }
    }
}
