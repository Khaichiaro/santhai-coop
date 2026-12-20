using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// The one-of-a-kind bosses and objects (each exists once in the game; the game remembers per player that it was
    /// killed or broken): the elephant egg, Sundan, the virus, the giant alien, the pirate leader, the boxer's final
    /// fight, and the ones that live in ordinary maps (wildling chief, giant cave boar, the Stone of Karma, the elephant
    /// blossom). Quests stay each player's own, but such a target is fought together so everyone finishes together:
    ///  - every player in the world tells the others, per target, whether they beat it already, whether they are ready
    ///    for it, and whether they have been in its map since (they joined the fight);
    ///  - the door into a boss map opens for a player who still needs it only when everyone in the world who still needs
    ///    it is ready and standing in the same map (or joined already); then they all go in together. Someone who joined
    ///    may always go back in (died, went out);
    ///  - nobody can hurt it while someone in the world who still needs it hasn't joined;
    ///  - its damage is shared (objects with no AI exist on every machine: hits go to everyone), and when it breaks or
    ///    dies it does so on every screen in the map; everyone who joined gets the kill wherever they are, then the host
    ///    saves (everyone saves with the host).
    /// Players who beat it already never wait and never hold anyone up; alone in the world nothing changes.
    /// A job's own boss (the boxer's) only waits for players who have that quest. A target in an ordinary map has no door
    /// check, only the other rules.
    /// </summary>
    internal static class BossGate
    {
        internal enum Kind
        {
            /// <summary>Its own map: everyone who still needs it must be ready and come in together.</summary>
            Story,
            /// <summary>Its own map, but a job's quest: only players who have that quest are waited for.</summary>
            Job,
            /// <summary>Lives in a map players walk through: no door check (the boss still shows, the kill still counts for all).</summary>
            Open,
        }

        internal class Boss
        {
            public string Key, Scene, Th, En, NotReadyTh = "", NotReadyEn = "", HintTh = "", HintEn = "";
            public ushort Bit;
            public Kind Kind = Kind.Story;
            /// <summary>What the game marks when it dies (its maps show the after-death state by these).</summary>
            public string[] Events = new string[0];
            /// <summary>What the game marks when its fight starts (a quest taken there): someone starting it starts it for all there.</summary>
            public string[] OpenEvents = new string[0];
            /// <summary>The map with the door into its map (for the debug window; empty = none, or it lives in a map you walk through).</summary>
            public string Door = "";
        }

        internal static readonly Boss[] Bosses =
        {
            new Boss { Key = "BOSS", Scene = "boss", Door = "island", Bit = 1, Events = new[] { "BOSSKILLED" }, Th = "บอสช้าง", En = "the elephant boss",
                       NotReadyTh = "ยังไม่ได้รับเควสไปตีบอสช้าง", NotReadyEn = "doesn't have the quest for the elephant boss yet",
                       HintTh = " (รับได้จากลุงทิด คาวบอย หรือพ่อมด)", HintEn = " (from Uncle Tid, the cowboy or the wizard)" },
            new Boss { Key = "SUNDANB", Scene = "mine_pae", Door = "boarmine", Bit = 2, Events = new[] { "PaeKilled" }, Th = "สันดานจัง", En = "Sundan",
                       NotReadyTh = "ยังไม่ได้ทำลายไข่ช้าง", NotReadyEn = "hasn't destroyed the elephant egg yet" },
            new Boss { Key = "COVITBOSS", Scene = "mineboss", Door = "mine_golem", Bit = 4, OpenEvents = new[] { "COVITOPEN" }, Th = "บอสโควิท", En = "the virus boss",
                       NotReadyTh = "", NotReadyEn = "" },
            new Boss { Key = "ABBOSS", Scene = "ufo", Door = "desertvillage", Bit = 8, Events = new[] { "AlienDeaded" }, Th = "มนุษย์ต่างดาวยักษ์", En = "the giant alien",
                       NotReadyTh = "ยังไม่ได้รับเควสไปตีมนุษย์ต่างดาว", NotReadyEn = "doesn't have the quest for the alien yet",
                       HintTh = " (รับได้จากนักวิทยาศาสตร์)", HintEn = " (from the scientist)" },
            new Boss { Key = "PIRATEJ", Scene = "pirate", Door = "boarmine", Bit = 16, Events = new[] { "PirateJackKilled" }, Th = "หัวหน้าโจรสลัด", En = "the pirate leader" },
            // the berserk pilot (PALMBS, boxFinal) is not here: a 1-on-1 boxing match, each player fights him in their own copy
            new Boss { Key = "AEWWY", Scene = "deepwood2", Bit = 64, Th = "หัวหน้าคนป่า", En = "the wildling chief", Kind = Kind.Open },
            new Boss { Key = "BIGBOARCAVE", Scene = "boarmine", Bit = 128, Th = "หมูป่าถ้ำยักษ์", En = "the giant cave boar", Kind = Kind.Open },
            new Boss { Key = "BIGROCK", Scene = "harbor", Bit = 256, Th = "หินแห่งกรรม", En = "the Stone of Karma", Kind = Kind.Open },
            new Boss { Key = "BLOSSOMELP", Scene = "mine_golem", Bit = 512, Th = "หัวปลีช้าง", En = "the elephant blossom", Kind = Kind.Open },
        };

        private const ushort Unknown = 0xFFFF;
        private class Progress { public ushort Done, Ready, Joined, Open, Forms = Unknown; }

        /// <summary>Another player's extra flags (Sundan's form, boxing matches), if known.</summary>
        internal static bool PeerForms(ulong id, out ushort forms)
        {
            forms = 0;
            if (!_peers.TryGetValue(id, out var p) || p.Forms == Unknown) return false;
            forms = p.Forms;
            return true;
        }

        /// <summary>Look at our progress again on the next frame (and send it if it changed).</summary>
        internal static void LookNow() => _nextLook = 0f;
        private static readonly Dictionary<ulong, Progress> _peers = new Dictionary<ulong, Progress>();
        private static ushort _done, _ready, _joined, _open, _sentDone = Unknown, _sentReady = Unknown, _sentJoined = Unknown, _sentOpen = Unknown;
        private static bool _known;
        private static float _nextSend, _nextLook;
        private static string _lastLog = "";
        /// <summary>Set while we follow a group into a boss map (the door check is already done).</summary>
        private static bool _bypass;
        private static string _okScene;
        private static float _okUntil;
        private static string _filterLogged = "";
        private static readonly HashSet<int> _toldDeath = new HashSet<int>();
        /// <summary>Bosses that fell in the map we are in now (everyone there gets the kill, even before their saves say so).</summary>
        private static readonly HashSet<string> _fallen = new HashSet<string>();
        private static string _fallenScene;

        private static void MarkFallen(Boss b)
        {
            if (HomeMaps.Current != b.Scene) return;
            if (_fallenScene != b.Scene) { _fallen.Clear(); _fallenScene = b.Scene; }
            _fallen.Add(b.Key);
        }

        /// <summary>
        /// It fell here: our own one (kept switched off while someone else runs the map) goes too, or it could come back
        /// as a living second one if the map changes hands.
        /// </summary>
        private static void RemoveOurLiving(Boss b)
        {
            if (!MonsterSync.PuppetMode) return;
            var active = SceneManager.GetActiveScene();
            int n = 0;
            foreach (var c in Object.FindObjectsOfType<NPCCharacter>(true))
            {
                if (c == null || c.NPCKey != b.Key || !c.IsAlive || c.gameObject.scene != active) continue;
                if (c.GetComponent<MonsterPuppet>() != null || c.transform.root.name.StartsWith("SanthaiCoop")) continue;
                if (!MonsterSync.IsCreature(c)) continue; // the ones with no AI break the game's way (Break)
                Object.Destroy(c.gameObject);
                n++;
            }
            if (n > 0) Plugin.Log.LogInfo($"{b.Key} fell: our own one here ({n}) removed, so it can't come back.");
        }

        private static CoopSession S => CoopSession.Instance;
        private static bool TH => Santhai.Language == Santhai.GameLanguage.TH;
        private static string Name(ulong id) => S?.InGameName(id) ?? id.ToString();

        internal static Boss BossOfScene(string scene)
        {
            foreach (var b in Bosses) if (b.Scene == scene) return b;
            return null;
        }

        private static Boss BossOfKey(string key)
        {
            foreach (var b in Bosses) if (b.Key == key) return b;
            return null;
        }

        private static bool Killed(string key) => Santhai.playerQuest != null && Santhai.playerQuest.IsKilled(key);

        /// <summary>Our story has reached this boss (the game itself doesn't check: its doors are always open).</summary>
        private static bool ReadyHere(Boss b)
        {
            switch (b.Key)
            {
                case "SUNDANB": return Killed("BOSS");        // he comes for whoever broke the elephant egg
                // Being at the door is enough (the story already brought you there). A quest for it taken later still
                // finishes: see FixLateQuests.
                default: return true;
            }
        }

        private static bool WeNeed(Boss b) => _known && (_done & b.Bit) == 0;

        /// <summary>A peer in the world still needs this one (for a job's boss: has its quest).</summary>
        private static bool PeerNeeds(Progress p, Boss b) =>
            p != null && p.Done != Unknown && (p.Done & b.Bit) == 0 && (b.Kind != Kind.Job || (p.Ready & b.Bit) != 0);

        private static readonly HashSet<string> _fixedLogged = new HashSet<string>();

        /// <summary>
        /// A quest to kill one of these bosses, taken after it was beaten (it can't be fought again): the game only counts a
        /// kill for the quests you had when it died, so that quest could never finish. Count it for the quest now.
        /// </summary>
        private static void FixLateQuests()
        {
            var pq = Santhai.playerQuest;
            if (pq == null || pq.InCompleteQuest == null || Santhai.playerManager == null || Santhai.playerManager.Player == null) return;
            foreach (var q in pq.InCompleteQuest)
            {
                var qi = q?.QuestInstance;
                if (qi?.Objective == null || string.IsNullOrEmpty(qi.QuestKey)) continue;
                foreach (var o in qi.Objective)
                {
                    if (o == null || o.ObjectiveType != QuestObjectiveType.Kill || string.IsNullOrEmpty(o.Key)) continue;
                    bool boss = false;
                    foreach (var b in Bosses) if (b.Key == o.Key) { boss = true; break; }
                    if (!boss || !pq.IsKilled(o.Key)) continue;
                    int need = Mathf.Max(1, o.Num);
                    if (pq.CheckKillCount(qi.QuestKey, o.Key, need)) continue;
                    pq.AddKillCount(Santhai.playerManager.Player.transform.position, o.Key, qi.QuestKey, need, withoutLength: true);
                    if (_fixedLogged.Add(qi.QuestKey + "/" + o.Key))
                        Plugin.Log.LogInfo($"Quest {qi.QuestKey}: {o.Key} was beaten before it was taken; counted for it now.");
                }
            }
        }

        // ------------------------------------------------------------------ a fight started by a quest

        /// <summary>
        /// Some fights start when you take a quest in the boss's map (the virus boss: the soldiers' chief asks you to help).
        /// Each machine starts it by its own marks, so whoever takes it starts it for everyone there who still needs that
        /// boss; and we tell the others when ours is started.
        /// </summary>
        private static void ShareOpen(string here)
        {
            ushort o = 0;
            var pm = Santhai.playerManager;
            if (pm == null) return;
            foreach (var b in Bosses)
            {
                if (b.OpenEvents.Length == 0 || here != b.Scene || Killed(b.Key)) continue;
                bool ours = false;
                foreach (var ev in b.OpenEvents) if (pm.IsEvented(ev)) { ours = true; break; }
                if (ours) { o |= b.Bit; continue; }
                var ps = PlayerSync.Instance;
                foreach (var kv in _peers)
                {
                    if (kv.Value.Open == Unknown || (kv.Value.Open & b.Bit) == 0) continue;
                    if (ps == null || !ps.TryGetPlayer(kv.Key, out string sc, out _) || sc != here) continue;
                    foreach (var ev in b.OpenEvents) if (!pm.IsEvented(ev)) pm.SetEvented(ev);
                    o |= b.Bit;
                    Plugin.Log.LogInfo($"The fight against {b.Key} was started by {Name(kv.Key)}: started here too ({string.Join(" ", b.OpenEvents)}).");
                    break;
                }
            }
            _open = o;
        }

        // ------------------------------------------------------------------ Sundan's last form (his map)

        private const string SundanScene = "mine_pae", SundanQuest = "SUNDAN9", SundanFree = "SUNDAN", SundanMonk = "SUNDANM";
        private const ushort FormMonk = 1;
        private static ushort _forms, _sentForms = Unknown;
        private static int _sundanScope;
        private static bool? _lastMonk;

        /// <summary>
        /// Sundan becomes a monk once one's own quests with him are done (quests are each player's own). In his map
        /// everyone sees the same one: the monk only when everybody there is done with him, else the freed Sundan, so
        /// whoever still has his quests can talk to him. Null = the game's own way (not with others / not in his map).
        /// </summary>
        private static bool? SharedMonk()
        {
            var s = S;
            if (s == null || !s.InLobby || !CoopFlow.InSharedWorld || !_known || HomeMaps.Current != SundanScene) return null;
            if ((_forms & FormMonk) == 0) return false;
            var ps = PlayerSync.Instance;
            foreach (var id in s.Peers.Keys)
            {
                if (ps == null || !ps.TryGetPlayer(id, out string sc, out _) || sc != SundanScene) continue;
                if (!_peers.TryGetValue(id, out var p) || p.Forms == Unknown || (p.Forms & FormMonk) == 0) return false;
            }
            return true;
        }

        /// <summary>Someone came in or went out (or finished his quests): his form changes to match on every screen.</summary>
        private static void SundanTick()
        {
            bool? monk = SharedMonk();
            if (monk != _lastMonk)
            {
                if (monk != null) Plugin.Log.LogInfo($"Sundan in {SundanScene}: {(monk.Value ? "the monk (everyone here is done with his quests)" : "the freed Sundan" + ((_forms & FormMonk) != 0 ? " (someone here still has his quests)" : ""))}.");
                _lastMonk = monk;
            }
            if (monk == null || Santhai.IsLoadingScene) return;
            var lbm = Object.FindObjectOfType<LastBossManager>();
            var cur = lbm != null ? lbm.MainBoss : null;
            if (cur == null || !cur.IsAlive) return;
            if (monk.Value && cur.NPCKey == SundanFree)
            {
                lbm.ComputeForm(); // the game turns him into the monk in a moment (with its effect and sound)
            }
            else if (!monk.Value && cur.NPCKey == SundanMonk && lbm.NextFormBoss != null)
            {
                Vector3 pos = cur.transform.position;
                var go = Object.Instantiate(lbm.NextFormBoss, pos, Quaternion.identity);
                Object.Destroy(cur.gameObject);
                lbm.MainBoss = go.GetComponent<NPCCharacter>();
                if (lbm.FX != null) Object.Destroy(Object.Instantiate(lbm.FX, pos + lbm.FXOffset, Quaternion.identity), 3f);
                Plugin.Log.LogInfo("Sundan turned back from the monk: someone here still has his quests.");
            }
        }

        // ------------------------------------------------------------------ elephants by the map's controller

        private static int _eleDepth;
        private static bool _eleSaved, _eleSet;

        /// <summary>
        /// Our skills, aura, turrets and helpers leave the elephants alone once the egg is broken - by the game's own
        /// save. While someone else runs the map the elephants act by their game, so ours go by it too.
        /// </summary>
        private static void ElephantsIn()
        {
            if (_eleDepth++ > 0) return;
            _eleSet = false;
            if (!MonsterSync.PuppetMode || Santhai.BossKill == null) return;
            bool? k = ControllerKilled("BOSS");
            if (k == null || Santhai.BossKill.IsKilled == k.Value) return;
            _eleSaved = Santhai.BossKill.IsKilled;
            Santhai.BossKill.IsKilled = k.Value;
            _eleSet = true;
        }

        private static void ElephantsOut()
        {
            if (_eleDepth > 0) _eleDepth--;
            if (_eleDepth > 0) return;
            if (_eleSet && Santhai.BossKill != null) Santhai.BossKill.IsKilled = _eleSaved;
            _eleSet = false;
        }

        // ------------------------------------------------------------------ debug window

        internal static bool KilledHere(Boss b) => Killed(b.Key);

        internal static string DebugGo(Boss b, bool door)
        {
            string scene = door ? (b.Kind == Kind.Open ? b.Scene : b.Door) : b.Scene;
            if (string.IsNullOrEmpty(scene)) return Lang.T($"{b.Th}: ไม่มีประตูให้ไป (เข้าจากสนามมวย)", $"{b.En}: no door to go to (enter from the boxing ring)");
            if (Santhai.playerManager == null || Santhai.IsLoadingScene) return Lang.T("ตอนนี้ย้ายแมพไม่ได้", "Can't change maps right now");
            if (HomeMaps.Current == scene) return Lang.T($"อยู่ที่ {scene} แล้ว", $"Already in {scene}");
            Plugin.Log.LogInfo($"Debug: to {scene} ({(door ? "the door to " : "")}{b.Key}).");
            Santhai.playerManager.ChangeScene(scene, 0f, "");
            return Lang.T($"ไป {scene}", $"Going to {scene}");
        }

        internal static string DebugCredit(Boss b)
        {
            if (Santhai.playerQuest == null) return Lang.T("เข้าเกมก่อน", "Enter the game first");
            if (Killed(b.Key)) return Lang.T($"{b.Th}: ฆ่าไปแล้ว", $"{b.En}: already killed");
            Credit(b);
            return Lang.T($"{b.Th}: นับว่าฆ่าแล้ว", $"{b.En}: counted as killed");
        }

        /// <summary>Takes the kill off this character (and the marks it left), so the fight can be tried again.</summary>
        internal static string DebugReset(Boss b)
        {
            var pq = Santhai.playerQuest; var pm = Santhai.playerManager;
            if (pq == null || pm == null) return Lang.T("เข้าเกมก่อน", "Enter the game first");
            int n = pq.Killed.RemoveAll(k => k != null && k.TargetKey == b.Key);
            int ev = 0;
            foreach (var e in b.Events) if (pm.IsEvented(e)) { pm.RemoveEvented(e); ev++; }
            foreach (var e in b.OpenEvents) if (pm.IsEvented(e)) { pm.RemoveEvented(e); ev++; }
            if (ev > 0) pm.SaveEvent();
            try { pq.SaveQuest(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Quest save after reset: {e.Message}"); }
            _joined = (ushort)(_joined & ~b.Bit);
            _nextLook = 0f;
            Plugin.Log.LogInfo($"Debug: {b.Key} reset on this character ({n} kill entries, {ev} marks taken off).");
            return n == 0 && ev == 0 ? Lang.T($"{b.Th}: ยังไม่เคยฆ่าอยู่แล้ว", $"{b.En}: not killed yet anyway") : Lang.T($"{b.Th}: ล้างการฆ่าแล้ว (ออกจากแมพแล้วเข้าใหม่ บอสจะกลับมา)", $"{b.En}: kill cleared (leave the map and come back: the boss returns)");
        }

        // the berserk pilot: the boxer's last quest (BOX12, from the boxer in the village) sends you to him

        private const string PalmQuest = "BOX12", PalmScene = "boxFinal", BoxerKey = "BOX";

        internal static string PalmQuestState
        {
            get
            {
                var pq = Santhai.playerQuest;
                if (pq == null) return "";
                string q = pq.IsCompleted(PalmQuest) ? Lang.T("ส่งเควสแล้ว", "turned in") : pq.IsIncompletedQuestKey(PalmQuest) ? Lang.T("รับเควสอยู่", "in progress") : Lang.T("ยังไม่ได้รับเควส", "not taken");
                return Lang.T($"{q}, บทพูดก่อนชก: {TalkState(pq, PalmTalkStart)}, บทพูดตอนจบ: {TalkState(pq, PalmTalkEnd)}", $"{q}, talk before the fight: {TalkState(pq, PalmTalkStart)}, talk at the end: {TalkState(pq, PalmTalkEnd)}");
            }
        }

        /// <summary>The pilot's two talks (before the fight, and worn out after it): each plays once per character.</summary>
        internal const string PalmTalkStart = "PALMBS", PalmTalkEnd = "PALMBS2";

        internal static string TalkState(PlayerQuestsManager pq, string key) =>
            pq == null ? "?" : pq.IsCompleted(key) ? Lang.T("เคยแล้ว", "done") : pq.IsIncompletedQuestKey(key) ? Lang.T("พูดค้างอยู่", "in progress") : Lang.T("ยังไม่เคย", "not yet");

        /// <summary>Debug: the pilot's talks play again (as on a first visit).</summary>
        private static int ResetPalmTalks(PlayerQuestsManager pq)
        {
            int n = 0;
            foreach (var k in new[] { PalmTalkStart, PalmTalkEnd })
            {
                if (pq.IsCompleted(k)) { pq.RemoveCompletedQuest(k); n++; }
                n += pq.InCompleteQuest.RemoveAll(x => x?.QuestInstance != null && x.QuestInstance.QuestKey == k);
            }
            return n;
        }

        private static NPCQuestInstance BoxerQuest(string key)
        {
            var one = Resources.Load<NPCCharacter>("NPCS/anpc_boxer");
            var list = one != null ? new[] { one } : Resources.LoadAll<NPCCharacter>("");
            foreach (var n in list)
            {
                if (n == null || n.NPCKey != BoxerKey) continue;
                var ql = n.GetComponent<NPCQuestList>();
                if (ql == null || ql.QuestAll == null) continue;
                foreach (var q in ql.QuestAll) if (q != null && q.QuestKey == key) return q;
            }
            return null;
        }

        /// <summary>Debug: give / take back the boxer's last quest (the fight with the berserk pilot) on this character.</summary>
        internal static string DebugPalmQuest(bool give)
        {
            var pq = Santhai.playerQuest;
            if (pq == null) return Lang.T("เข้าเกมก่อน", "Enter the game first");
            if (give)
            {
                // a fresh start: what an earlier try counted for this quest goes (else it is done before the fight)
                int cleared = pq.Killed.RemoveAll(k => k != null && k.QuestKey == PalmQuest);
                int talks = ResetPalmTalks(pq);
                if (pq.IsIncompletedQuestKey(PalmQuest))
                {
                    if (cleared == 0 && talks == 0) return Lang.T("รับเควสนักบินปาล์มอยู่แล้ว", "You already have the Palm Pilot quest");
                    try { pq.SaveQuest(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Quest save after Palm debug: {e.Message}"); }
                    _nextLook = 0f;
                    Plugin.Log.LogInfo($"Debug: {PalmQuest} already in progress; its kill count ({cleared}) and the pilot's talks ({talks}) were reset.");
                    return Lang.T("รับเควสนักบินปาล์มอยู่แล้ว ล้างการนับเดิมและบทพูดให้แล้ว ต้องชกใหม่", "You already have the Palm Pilot quest: the old count and talks are cleared, fight again");
                }
                if (talks > 0) Plugin.Log.LogInfo($"Debug: the pilot's talks will play again ({talks} reset).");
                var q = BoxerQuest(PalmQuest);
                if (q == null) { Plugin.Log.LogWarning($"Debug: the boxer's quest {PalmQuest} wasn't found in the game's NPCs."); return Lang.T("หาเควสของนักมวยไม่เจอ", "Couldn't find the boxer's quest"); }
                pq.RemoveCompletedQuest(PalmQuest);
                pq.AddQuestToIncompleteList(q);
            }
            else
            {
                if (!pq.IsIncompletedQuestKey(PalmQuest)) return Lang.T("ไม่ได้รับเควสนักบินปาล์มอยู่", "You don't have the Palm Pilot quest");
                pq.InCompleteQuest.RemoveAll(x => x?.QuestInstance != null && x.QuestInstance.QuestKey == PalmQuest);
            }
            try { pq.SaveQuest(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Quest save after Palm debug: {e.Message}"); }
            _nextLook = 0f;
            Plugin.Log.LogInfo($"Debug: the boxer's quest {PalmQuest} {(give ? "given to" : "taken from")} this character.");
            return give ? Lang.T("รับเควสนักบินปาล์มแล้ว (อย่าเอาไปส่งนักมวย ถ้าไม่อยากเปลี่ยนอาชีพเป็นนักมวยขั้น 2)", "Got the Palm Pilot quest (don't turn it in to the boxer unless you want to become a class 2 boxer)") : Lang.T("เอาเควสนักบินปาล์มออกแล้ว", "Palm Pilot quest removed");
        }

        /// <summary>Debug: go to the berserk pilot the way the boxer sends you (through the same waiting rules).</summary>
        internal static string DebugPalmGo()
        {
            if (Santhai.playerManager == null || Santhai.sceneLoader == null || Santhai.IsLoadingScene) return Lang.T("ตอนนี้ย้ายแมพไม่ได้", "Can't change maps right now");
            if (HomeMaps.Current == PalmScene) return Lang.T("อยู่ที่สนามนักบินปาล์มแล้ว", "Already at the Palm Pilot's ring");
            var pq = Santhai.playerQuest;
            if (pq != null && !pq.IsIncompletedQuestKey(PalmQuest) && !pq.IsKilled("PALMBS")) return Lang.T("รับเควสนักบินปาล์มก่อน", "Take the Palm Pilot quest first");
            Santhai.sceneLoader.PreviousScene = Santhai.sceneLoader.SceneLoaded;
            Santhai.sceneLoader.SceneKey = BoxerKey;
            if (Santhai.gameData != null) Santhai.gameData.ClearSkilled();
            Plugin.Log.LogInfo($"Debug: to {PalmScene} the boxer's way (from {Santhai.sceneLoader.SceneLoaded}).");
            Santhai.playerManager.ChangeScene(PalmScene, 0f, BoxerKey);
            return Lang.T($"ไป {PalmScene}", $"Going to {PalmScene}");
        }

        internal static bool SundanDoneHere => Santhai.playerQuest != null && Santhai.playerQuest.IsCompleted(SundanQuest);

        /// <summary>Debug: mark Sundan's last quest done / not done on this character (he becomes the monk or not).</summary>
        internal static string DebugSundan(bool done)
        {
            var pq = Santhai.playerQuest;
            if (pq == null) return Lang.T("เข้าเกมก่อน", "Enter the game first");
            bool has = pq.Completed.Contains(SundanQuest);
            if (done == has) return done ? Lang.T("เควสสันดานจังจบอยู่แล้ว", "Sundan's quest is already done") : Lang.T("เควสสันดานจังยังไม่จบอยู่แล้ว", "Sundan's quest isn't done anyway");
            if (done) pq.Completed.Add(SundanQuest); else pq.Completed.RemoveAll(k => k == SundanQuest);
            try { pq.SaveQuest(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Quest save after Sundan debug: {e.Message}"); }
            _nextLook = 0f;
            Plugin.Log.LogInfo($"Debug: {SundanQuest} marked {(done ? "done" : "not done")} on this character.");
            return done ? Lang.T("นับว่าเควสสันดานจังจบแล้ว", "Sundan's quest counted as done") : Lang.T("ล้างเควสสันดานจังแล้ว", "Sundan's quest cleared");
        }

        /// <summary>The map's controller has beaten this one (null = not known, or we run the map ourselves).</summary>
        private static bool? ControllerKilled(string key)
        {
            var b = BossOfKey(key);
            ulong c = MonsterSync.MapController;
            if (b == null || !MonsterSync.PuppetMode || c == 0 || !_peers.TryGetValue(c, out var p) || p.Done == Unknown) return null;
            return (p.Done & b.Bit) != 0;
        }

        // ------------------------------------------------------------------ progress

        internal static void Tick()
        {
            var s = S;
            if (_fallenScene != null && HomeMaps.Current != _fallenScene) { _fallen.Clear(); _fallenScene = null; }
            if (s == null || !s.InLobby) { _peers.Clear(); _sentDone = _sentReady = _sentJoined = _sentOpen = _sentForms = Unknown; _lastMonk = null; _joined = 0; _open = 0; _known = false; return; }
            if (!CoopFlow.LocalInWorld || Santhai.playerQuest == null) { _known = false; return; }
            if (Time.unscaledTime >= _nextLook)
            {
                _nextLook = Time.unscaledTime + 1f;
                FixLateQuests();
                ushort d = 0, r = 0;
                string here = HomeMaps.Current;
                foreach (var b in Bosses)
                {
                    bool k = Killed(b.Key);
                    if (k) { d |= b.Bit; _joined = (ushort)(_joined & ~b.Bit); }
                    if (k || ReadyHere(b)) r |= b.Bit;
                    // been in its map while we still need it: we are in this fight now (until it is beaten)
                    if (!k && here == b.Scene && !Santhai.IsLoadingScene && (_joined & b.Bit) == 0)
                    {
                        _joined |= b.Bit;
                        Plugin.Log.LogInfo($"We joined the fight against {b.Key} (in {b.Scene}): its kill is ours too from now on, wherever we are.");
                    }
                }
                string line = $"{Describe(d, r, _joined)} (quests in progress: {QuestKeys()})";
                if (line != _lastLog) { _lastLog = line; Plugin.Log.LogInfo($"Story bosses here: {line}."); }
                _done = d; _ready = r; _known = true;
                _forms = (ushort)((Santhai.playerQuest.IsCompleted(SundanQuest) ? FormMonk : 0) | BoxingRings.OurNeeds() | BoxingRings.OurInRing());
                ShareOpen(here);
                SundanTick();
                BoxingRings.Tick(_forms);
            }
            BoxingRings.Frame();
            WatchTarget();
            TickSave();
            if (s.Peers.Count == 0) return;
            if (_done == _sentDone && _ready == _sentReady && _joined == _sentJoined && _open == _sentOpen && _forms == _sentForms && Time.unscaledTime < _nextSend) return;
            _sentDone = _done; _sentReady = _ready; _sentJoined = _joined; _sentOpen = _open; _sentForms = _forms;
            _nextSend = Time.unscaledTime + 5f;
            using var w = Protocol.BeginOwned(MsgType.BossProgress, s.Me.m_SteamID, out var ms);
            w.Write(_done);
            w.Write(_ready);
            w.Write(_joined);
            w.Write(_open);
            w.Write(_forms);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        // ------------------------------------------------------------------ shared damage (targets with no AI)

        private static NPCCharacter _target;
        private static Boss _targetBoss;
        private static int _targetScene = -1;
        private static float _lastHp = -1f, _nextFind, _nextHpSync;

        /// <summary>
        /// The target in our map that every machine has on its own (no AI: not one of the shared monsters): our hits on
        /// it go to the others, theirs come to us, so it has one health on every screen.
        /// </summary>
        private static void WatchTarget()
        {
            var b = BossOfScene(HomeMaps.Current);
            int scene = SceneManager.GetActiveScene().handle;
            if (b == null || Santhai.IsLoadingScene || !CoopFlow.InSharedWorld) { _target = null; _targetBoss = null; return; }
            if (scene != _targetScene || _targetBoss != b) { _targetScene = scene; _targetBoss = b; _target = null; _nextFind = 0f; }
            if ((_target == null || !_target.IsAlive) && Time.unscaledTime >= _nextFind)
            {
                _nextFind = Time.unscaledTime + 1f;
                _target = FindTarget(b, alive: true);
                _lastHp = _target != null ? _target.HealthPoint : -1f;
                if (_target != null) Plugin.Log.LogInfo($"{b.Key} here ({_target.name}, hp {_target.HealthPoint:0}/{_target.HealthPointMax:0}): its hits are shared with everyone in {b.Scene}.");
            }
            var t = _target;
            if (t == null || !t.IsAlive) return;
            float hp = t.HealthPoint;
            if (hp < _lastHp - 0.01f)
            {
                SendHit(b, _lastHp - hp, hp);
                _lastHp = hp;
            }
            else if (hp > _lastHp) _lastHp = hp;
            // now and then the health itself (someone who came back in has it full on their screen)
            if (hp < t.HealthPointMax - 0.01f && Time.unscaledTime >= _nextHpSync)
            {
                _nextHpSync = Time.unscaledTime + 2f;
                SendHit(b, 0f, hp);
            }
        }

        /// <summary>The map's one (ours, not a copy of the controller's): with <paramref name="alive"/>, only a living one.</summary>
        private static NPCCharacter FindTarget(Boss b, bool alive)
        {
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || n.NPCKey != b.Key || (alive && !n.IsAlive)) continue;
                if (n.GetComponent<MonsterPuppet>() != null || n.transform.root.name.StartsWith("SanthaiCoop")) continue;
                if (MonsterSync.IsCreature(n)) continue; // a shared monster: the map's controller runs it already
                return n;
            }
            return null;
        }

        private static void SendHit(Boss b, float lost, float hpAfter)
        {
            var s = S;
            if (s == null || s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.BossHit, s.Me.m_SteamID, out var ms);
            w.Write(b.Scene); w.Write(b.Key); w.Write(lost); w.Write(hpAfter);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        private static bool _applyingRemote;

        /// <summary>We are breaking ours because it broke on someone else's screen (its loot is theirs to drop).</summary>
        internal static bool BreakingForOthers => _applyingRemote;

        /// <summary>A one-of-a-kind target every machine has on its own (no AI: not one of the shared monsters).</summary>
        internal static bool IsLocalTarget(NPCCharacter n) =>
            n != null && !string.IsNullOrEmpty(n.NPCKey) && BossOfKey(n.NPCKey) != null && n.GetComponent<MonsterPuppet>() == null &&
            !n.transform.root.name.StartsWith("SanthaiCoop") && !MonsterSync.IsCreature(n);

        /// <summary>Its remains' id, the same on every machine (null = not one of these).</summary>
        internal static string RemainsId(NPCCharacter n) => IsLocalTarget(n) ? "boss|" + HomeMaps.Current + "|" + n.NPCKey : null;

        private static void ReadHit(ulong owner, byte[] data)
        {
            using var r = Protocol.OpenPayload(data);
            string scene = r.ReadString(), key = r.ReadString();
            float lost = r.ReadSingle(), hpAfter = r.ReadSingle();
            var b = BossOfKey(key);
            if (b == null || HomeMaps.Current != scene || Santhai.IsLoadingScene) return;
            var t = _target != null && _target.IsAlive && _target.NPCKey == key ? _target : FindTarget(b, alive: true);
            if (t == null) return;
            // their hit on top of ours; never more health than they see (it can't grow back on one screen only)
            float hp = Mathf.Min(t.HealthPoint - lost, hpAfter);
            if (hp >= t.HealthPoint - 0.01f) return;
            if (hp > 0f) { t.HealthPoint = hp; if (t == _target) _lastHp = hp; return; }
            Plugin.Log.LogInfo($"{key} broke on {Name(owner)}'s screen: it breaks here too.");
            Break(t);
        }

        /// <summary>Breaks / kills our one the game's own way (its after-death events, the kill for our quests).</summary>
        private static void Break(NPCCharacter t)
        {
            if (t == null || !t.IsAlive) return;
            _applyingRemote = true;
            try { t.HealthPoint = 0f; t.OnHPChange(); }
            finally { _applyingRemote = false; }
            if (t == _target) _lastHp = -1f;
        }

        // ------------------------------------------------------------------ nobody hits first

        private static float _nextBlockText;

        /// <summary>Why it can't be hurt yet (null = it can): someone in the world who still needs it hasn't joined.</summary>
        private static string Blocked(Boss b)
        {
            var s = S;
            var ps = PlayerSync.Instance;
            if (s == null || !s.InLobby || !CoopFlow.InSharedWorld || ps == null || !_known) return null;
            var wait = new List<string>();
            foreach (var id in s.Peers.Keys)
            {
                if (!ps.InWorld(id)) continue;
                if (!_peers.TryGetValue(id, out var p) || p.Done == Unknown) { wait.Add(Name(id)); continue; }
                if (PeerNeeds(p, b) && (p.Joined & b.Bit) == 0) wait.Add(Name(id));
            }
            if (wait.Count == 0) return null;
            return TH ? $"ยังไม่สามารถตีได้ขณะนี้ รอ {string.Join(", ", wait)} มาที่นี่ก่อน"
                      : $"Can't hit it right now. Wait for {string.Join(", ", wait)} to get here.";
        }

        private static bool AllowDamage(DamageManager target)
        {
            if (_applyingRemote || !(target is NPCCharacter n) || string.IsNullOrEmpty(n.NPCKey)) return true;
            var b = BossOfKey(n.NPCKey);
            if (b == null || HomeMaps.Current != b.Scene) return true;
            string why = Blocked(b);
            if (why == null) return true;
            if (Time.unscaledTime >= _nextBlockText)
            {
                _nextBlockText = Time.unscaledTime + 3f;
                Santhai.ShowText(why);
                Plugin.Log.LogInfo($"Hit on {b.Key} held back: {why}");
            }
            return false;
        }

        // ------------------------------------------------------------------ saving after a kill

        private static float _saveAt = -1f;

        /// <summary>Host: a boss fell (the kills are in everyone's game by now): save, everyone saves with us.</summary>
        private static void SaveSoon()
        {
            var s = S;
            if (s != null && s.IsHost) _saveAt = Time.unscaledTime + 4f;
        }

        private static void TickSave()
        {
            if (_saveAt < 0f || Time.unscaledTime < _saveAt) return;
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null) { _saveAt = -1f; return; }
            if (Santhai.IsLoadingScene || !Santhai.IsPlayable || !pm.IsSavedGame) return; // when the screen is free
            _saveAt = -1f;
            try { pm.SaveGame(); Plugin.Log.LogInfo("Saved after a boss fell (everyone saves with the host)."); }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Save after a boss fell failed: {e.Message}"); }
        }

        private static string QuestKeys()
        {
            var pq = Santhai.playerQuest;
            if (pq?.InCompleteQuest == null || pq.InCompleteQuest.Count == 0) return "none";
            var keys = new List<string>();
            foreach (var q in pq.InCompleteQuest)
            {
                string k = q?.QuestInstance?.QuestKey;
                if (!string.IsNullOrEmpty(k) && !keys.Contains(k)) keys.Add(k);
            }
            return keys.Count == 0 ? "none" : string.Join(" ", keys);
        }

        private static string Describe(ushort done, ushort ready, ushort joined)
        {
            var parts = new List<string>();
            foreach (var b in Bosses)
                parts.Add(b.Key + ((done & b.Bit) != 0 ? " beaten" : (joined & b.Bit) != 0 ? " in the fight" : (ready & b.Bit) != 0 ? " ready" : " not yet"));
            return string.Join(", ", parts);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                switch ((MsgType)data[0])
                {
                    case MsgType.BossProgress: ReadProgress(owner, data); break;
                    case MsgType.BossWarp: ReadWarp(owner, data); break;
                    case MsgType.BossDown: ReadDown(owner, data); break;
                    case MsgType.BossHit: ReadHit(owner, data); break;
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Story bosses: {e.Message}"); }
        }

        private static void ReadProgress(ulong owner, byte[] data)
        {
            using var r = Protocol.OpenPayload(data);
            ushort d = r.ReadUInt16(), rd = r.ReadUInt16(), j = r.ReadUInt16(), o = r.ReadUInt16(), f = r.ReadUInt16();
            if (!_peers.TryGetValue(owner, out var p)) _peers[owner] = p = new Progress { Done = Unknown, Ready = Unknown, Joined = Unknown };
            if (p.Done != d || p.Ready != rd || p.Joined != j) Plugin.Log.LogInfo($"Story bosses for {Name(owner)}: {Describe(d, rd, j)}.");
            if (o != 0 && p.Open != o)
                foreach (var b in Bosses) if ((o & b.Bit) != 0 && (p.Open & b.Bit) == 0) Plugin.Log.LogInfo($"{Name(owner)} started the fight against {b.Key} in {b.Scene}.");
            if (p.Forms != f)
            {
                if ((f & FormMonk) != 0 && (p.Forms == Unknown || (p.Forms & FormMonk) == 0)) Plugin.Log.LogInfo($"{Name(owner)} has finished Sundan's quests ({SundanQuest}).");
                if (HomeMaps.Current == SundanScene) _nextLook = 0f;
            }
            p.Done = d; p.Ready = rd; p.Joined = j; p.Open = o; p.Forms = f;
            if (o != 0) _nextLook = 0f; // start it here too right away
        }

        // ------------------------------------------------------------------ the door

        /// <summary>
        /// Why we can't go into this boss map yet (null = go). <paramref name="along"/> gets the players who still need the
        /// boss and go in with us.
        /// </summary>
        private static string Check(Boss b, List<ulong> along)
        {
            var s = S;
            var ps = PlayerSync.Instance;
            if (s == null || !s.InLobby || !CoopFlow.InSharedWorld || ps == null || !_known) return null;
            if (!WeNeed(b)) return null;                     // beaten already: we only walk through
            string here = HomeMaps.Current;
            bool anyone = false;
            foreach (var id in s.Peers.Keys) if (ps.InWorld(id)) { anyone = true; break; }
            if (!anyone) return null;                        // alone in the world: the game's own way
            if ((_joined & b.Bit) != 0) return null;         // we are in this fight already (died / went out): back in
            // our own quest first (when nobody has it yet, each is told about their own)
            if ((_ready & b.Bit) == 0)
                return TH ? "ยังไม่สามารถเข้าได้ขณะนี้" : "You can't go in right now.";
            foreach (var id in s.Peers.Keys)
            {
                if (!ps.InWorld(id)) continue;
                bool known = _peers.TryGetValue(id, out var p) && p.Done != Unknown;
                if (known && (p.Done & b.Bit) != 0) continue; // they beat it already
                if (!known)
                    return TH ? $"ยังไม่สามารถเข้าได้ขณะนี้ รอ {Name(id)} ก่อน" : $"You can't go in right now. Wait for {Name(id)}.";
                if (b.Kind == Kind.Job && (p.Ready & b.Bit) == 0) continue; // not their job's quest: nothing to wait for
                if ((p.Joined & b.Bit) != 0) continue;       // in there already (or was): we just go in to them
                if ((p.Ready & b.Bit) == 0)
                    return TH ? $"ยังไม่สามารถเข้าได้ขณะนี้ รอ {Name(id)} ก่อน" : $"You can't go in right now. Wait for {Name(id)}.";
                if (!ps.TryGetPlayer(id, out string sc, out _) || sc != here)
                    return TH ? $"ยังไม่สามารถเข้าได้ขณะนี้ รอ {Name(id)} มาที่นี่ก่อน" : $"You can't go in right now. Wait for {Name(id)} to get here.";
                along.Add(id);
            }
            return null;
        }

        /// <summary>Going into a scene: false keeps us out (the message says why).</summary>
        private static bool Allow(string scene, float time, string key, bool door)
        {
            var b = BossOfScene(scene);
            if (b == null || b.Kind == Kind.Open || _bypass) return true;
            if (!CoopFlow.LocalInWorld || Santhai.playerManager == null || Santhai.playerManager.Player == null) return true;
            if (SceneManager.GetActiveScene().name == scene) return true; // respawning inside it
            if (_okScene == scene && Time.unscaledTime < _okUntil) return true;
            var along = new List<ulong>();
            string why = Check(b, along);
            if (why != null)
            {
                Santhai.ShowText(why);
                Plugin.Log.LogInfo($"Door to {scene} ({b.Key}) stays shut: {why}");
                if (!door && Santhai.IsLoadingScene) { Santhai.EndPreload(); Santhai.IsLoadingScene = false; }
                return false;
            }
            _okScene = scene; _okUntil = Time.unscaledTime + 10f;
            if (along.Count == 0) return true;
            var s = S;
            using (var w = Protocol.BeginOwned(MsgType.BossWarp, s.Me.m_SteamID, out var ms))
            {
                w.Write(scene); w.Write(time); w.Write(key ?? "");
                w.Write((byte)along.Count);
                foreach (var id in along) w.Write(id);
                w.Flush();
                s.SendOwned(ms.ToArray(), reliable: true);
            }
            var names = new List<string>();
            foreach (var id in along) names.Add(Name(id));
            Santhai.ShowText(TH ? $"เข้าไปพร้อมกับ {string.Join(", ", names)}" : $"Going in with {string.Join(", ", names)}.");
            Plugin.Log.LogInfo($"Into {scene} for {b.Key}, everyone who still needs it goes too: {string.Join(", ", names)}.");
            return true;
        }

        private static void ReadWarp(ulong owner, byte[] data)
        {
            using var r = Protocol.OpenPayload(data);
            string scene = r.ReadString();
            float time = r.ReadSingle();
            string key = r.ReadString();
            int n = r.ReadByte();
            ulong me = S.Me.m_SteamID;
            bool us = false;
            for (int i = 0; i < n; i++) if (r.ReadUInt64() == me) us = true;
            var b = BossOfScene(scene);
            if (!us || b == null) return;
            if (!CoopFlow.LocalInWorld || Santhai.playerManager == null || Santhai.playerManager.Player == null)
            {
                Plugin.Log.LogInfo($"{Name(owner)} went into {scene} with us, but we aren't in the world now.");
                return;
            }
            if (SceneManager.GetActiveScene().name == scene) return;
            Plugin.Log.LogInfo($"{Name(owner)} takes us into {scene} for {b.Key}.");
            Santhai.ShowText(TH ? $"{Name(owner)} พาเข้าไปพร้อมกัน" : $"{Name(owner)} takes everyone in.");
            _bypass = true;
            try
            {
                if (Santhai.sceneLoader != null)
                {
                    Santhai.sceneLoader.PreviousScene = SceneManager.GetActiveScene().name;
                    Santhai.sceneLoader.SceneKey = key;
                }
#pragma warning disable CS0618
                Santhai.playerManager.Teleport(scene, time, key);
#pragma warning restore CS0618
                Santhai.ResetOptions();
            }
            finally { _bypass = false; }
        }

        // ------------------------------------------------------------------ who runs the boss map

        /// <summary>
        /// In a boss map someone still needs: only they may run its monsters (their game shows the boss). Null = no
        /// rule here (anyone may).
        /// </summary>
        internal static HashSet<ulong> ControlNeeders(string scene, ulong me, List<(ulong id, float arrivedAt)> others)
        {
            ushort ring = BoxingRings.BitOf(scene);
            if (ring != 0) return RingFighters(scene, ring, me, others);
            var b = BossOfScene(scene);
            if (b == null || !_known) return null;
            if (_fallenScene == scene && _fallen.Contains(b.Key)) return null; // it fell here: nobody needs it any more
            var set = new HashSet<ulong>();
            // a job's boss only matters to those with its quest
            if (WeNeed(b) && (b.Kind != Kind.Job || (_ready & b.Bit) != 0)) set.Add(me);
            foreach (var (id, _) in others)
                if (_peers.TryGetValue(id, out var p) && p.Done != Unknown && (p.Done & b.Bit) == 0 &&
                    (b.Kind != Kind.Job || (p.Ready & b.Bit) != 0)) set.Add(id);
            if (set.Count == 0 || set.Count == others.Count + 1) { _filterLogged = ""; return null; }
            var names = new List<string>();
            foreach (var id in set) names.Add(id == me ? "us" : Name(id));
            string sig = scene + ":" + string.Join(",", names);
            if (sig != _filterLogged)
            {
                _filterLogged = sig;
                Plugin.Log.LogInfo($"Boss map {scene}: its monsters are run by someone who still needs {b.Key} ({string.Join(", ", names)}), so the boss shows for everyone.");
            }
            return set;
        }

        /// <summary>A boxing ring: only those whose quest still needs its opponent may run it (in the order they came in).</summary>
        private static HashSet<ulong> RingFighters(string scene, ushort ring, ulong me, List<(ulong id, float arrivedAt)> others)
        {
            if (!_known) return null;
            var set = new HashSet<ulong>();
            if ((_forms & ring) != 0) set.Add(me);
            foreach (var (id, _) in others)
                if (_peers.TryGetValue(id, out var p) && p.Forms != Unknown && (p.Forms & ring) != 0) set.Add(id);
            if (set.Count == 0 || set.Count == others.Count + 1) { _filterLogged = ""; return null; }
            var names = new List<string>();
            foreach (var id in set) names.Add(id == me ? "us" : Name(id));
            string sig = scene + ":" + string.Join(",", names);
            if (sig != _filterLogged)
            {
                _filterLogged = sig;
                Plugin.Log.LogInfo($"Ring {scene}: the match goes to whoever came in first of those whose quest needs it ({string.Join(", ", names)}).");
            }
            return set;
        }

        // ------------------------------------------------------------------ the kill

        private static void OnBossDead(NPCCharacter npc)
        {
            var s = S;
            if (npc == null || s == null || !s.InLobby || !CoopFlow.InSharedWorld) return;
            var b = BossOfKey(npc.NPCKey);
            if (b == null || HomeMaps.Current != b.Scene) return;
            // our own one died (a shared monster's real one only lives on its controller's machine; a copy never tells)
            if (npc.GetComponent<MonsterPuppet>() != null || npc.transform.root.name.StartsWith("SanthaiCoop")) return;
            if (npc == _target) _lastHp = -1f;
            _nextLook = 0f;
            MarkFallen(b);
            SaveSoon();
            if (_applyingRemote || !_toldDeath.Add(npc.GetInstanceID())) return;
            using var w = Protocol.BeginOwned(MsgType.BossDown, s.Me.m_SteamID, out var ms);
            w.Write(b.Scene); w.Write(b.Key);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo($"{b.Key} died in {b.Scene}: it goes on every screen there, and everyone in the fight gets the kill.");
        }

        private static void ReadDown(ulong owner, byte[] data)
        {
            using var r = Protocol.OpenPayload(data);
            string scene = r.ReadString(), key = r.ReadString();
            var b = BossOfKey(key);
            if (b == null) return;
            SaveSoon();
            if (!CoopFlow.LocalInWorld || Santhai.playerQuest == null)
            {
                Plugin.Log.LogInfo($"{key} died in {scene} ({Name(owner)}'s game): we aren't in the world, no kill for us.");
                return;
            }
            bool here = HomeMaps.Current == scene && !Santhai.IsLoadingScene;
            if (here)
            {
                MarkFallen(b);
                // ours breaks / dies on our screen too (the game gives us the kill itself)
                var t = FindTarget(b, alive: true);
                if (t != null) { Plugin.Log.LogInfo($"{key} died on {Name(owner)}'s screen: it goes here too."); Break(t); }
                RemoveOurLiving(b);
            }
            if (Killed(key))
            {
                Plugin.Log.LogInfo($"{key} died in {scene}: our game has the kill.");
                _nextLook = 0f;
                return;
            }
            if (!here && (_joined & b.Bit) == 0)
            {
                Plugin.Log.LogInfo($"{key} died in {scene} ({Name(owner)}'s game): we never joined that fight, no kill for us.");
                return;
            }
            Credit(b);
        }

        /// <summary>The kill as our game records it for its own kills (KilledAction), plus the boss's after-death events.</summary>
        private static void Credit(Boss b)
        {
            var pq = Santhai.playerQuest;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            Vector3 pos = p != null ? p.transform.position : Vector3.zero;
            var quests = new List<string>();
            foreach (var q in pq.InCompleteQuest.ToArray())
            {
                string qk = q?.QuestInstance?.QuestKey;
                if (string.IsNullOrEmpty(qk)) continue;
                pq.AddKillCount(pos, b.Key, qk, 1, true);
                quests.Add(qk);
            }
            pq.AddKillCount(pos, b.Key, "", 1, true);
            int events = 0;
            foreach (var n in Resources.FindObjectsOfTypeAll<NPCCharacter>())
            {
                if (n == null || n.NPCKey != b.Key || !n.gameObject.scene.IsValid()) continue;
                foreach (var od in n.GetComponentsInChildren<OnDeadEvent>(true))
                {
                    if (od == null || string.IsNullOrEmpty(od.Event)) continue;
                    od.OnDead();
                    events++;
                }
                foreach (var ae in n.GetComponentsInChildren<AddEventAfterDead>(true))
                {
                    if (ae == null || string.IsNullOrEmpty(ae.Event)) continue;
                    ae.OnDead();
                    events++;
                }
            }
            // (out of its map its objects aren't loaded: the marks it leaves when it dies)
            if (Santhai.playerManager != null)
                foreach (var ev in b.Events)
                    if (!Santhai.playerManager.IsEvented(ev)) { Santhai.playerManager.SetEvented(ev); events++; }
            if (events > 0 && Santhai.playerManager != null) Santhai.playerManager.SaveEvent();
            try { pq.SaveQuest(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Quest save after {b.Key}: {e.Message}"); }
            _nextLook = 0f;
            Plugin.Log.LogInfo($"{b.Key} kill is ours too (quests in progress: {(quests.Count > 0 ? string.Join(" ", quests) : "none")}; after-death events set: {events}).");
        }

        [HarmonyPatch]
        private static class SundanAtLoad
        {
            private static MethodBase TargetMethod() => AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(LastBossManager), "loadNewForm"));
            private static void Prefix() => _sundanScope++;
            private static System.Exception Finalizer(System.Exception __exception) { if (_sundanScope > 0) _sundanScope--; return __exception; }
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(LastBossManager), "activeQuest")]
            private static void BeforeSundanForm() => _sundanScope++;

            [HarmonyFinalizer, HarmonyPatch(typeof(LastBossManager), "activeQuest")]
            private static System.Exception AfterSundanForm(System.Exception __exception) { if (_sundanScope > 0) _sundanScope--; return __exception; }

            /// <summary>Which form Sundan takes in his map: by everyone there, not by our own quests alone.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(PlayerQuestsManager), nameof(PlayerQuestsManager.IsCompleted))]
            private static void SundanDone(string questKey, ref bool __result)
            {
                if (_sundanScope <= 0 || questKey != SundanQuest) return;
                bool? m = SharedMonk();
                if (m.HasValue) __result = m.Value;
            }

            [HarmonyPrefix, HarmonyPatch(typeof(TurretSkill), "Update")] private static void TurretIn() => ElephantsIn();
            [HarmonyFinalizer, HarmonyPatch(typeof(TurretSkill), "Update")] private static System.Exception TurretOut(System.Exception __exception) { ElephantsOut(); return __exception; }
            [HarmonyPrefix, HarmonyPatch(typeof(SkillBuff), "Update")] private static void BuffIn() => ElephantsIn();
            [HarmonyFinalizer, HarmonyPatch(typeof(SkillBuff), "Update")] private static System.Exception BuffOut(System.Exception __exception) { ElephantsOut(); return __exception; }
            [HarmonyPrefix, HarmonyPatch(typeof(PlayerCharacter), "auraDamage")] private static void AuraIn() => ElephantsIn();
            [HarmonyFinalizer, HarmonyPatch(typeof(PlayerCharacter), "auraDamage")] private static System.Exception AuraOut(System.Exception __exception) { ElephantsOut(); return __exception; }
            [HarmonyPrefix, HarmonyPatch(typeof(AIController), nameof(AIController.FindEnemy))] private static void FindIn() => ElephantsIn();
            [HarmonyFinalizer, HarmonyPatch(typeof(AIController), nameof(AIController.FindEnemy))] private static System.Exception FindOut(System.Exception __exception) { ElephantsOut(); return __exception; }

            /// <summary>The elephants turn friendly (tag) when the egg is broken: on ours, as the map's controller's game says.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCBossKilledChanged), "Update")]
            private static bool BeforeElephantTag(NPCBossKilledChanged __instance)
            {
                try
                {
                    if (__instance == null || __instance.EventTag != "BOSSKILLED" || __instance.GetComponentInParent<MonsterPuppet>() == null) return true;
                    bool? k = ControllerKilled("BOSS");
                    if (k == null) return true;
                    if (k.Value) { if (!__instance.CompareTag(__instance.TagTo)) __instance.tag = __instance.TagTo; }
                    else if (__instance.CompareTag(__instance.TagTo)) __instance.tag = "Enemy";
                    return false;
                }
                catch { return true; }
            }

            /// <summary>
            /// The elephants (angry while the egg stands, calm once it is broken) are shared monsters: they act as the map's
            /// controller's game says, so they look that way too (eyes, the doll on the trunk), not by our own save.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(ElephantControlAfterBossKilled), "Update")]
            private static bool BeforeElephant(ElephantControlAfterBossKilled __instance)
            {
                try
                {
                    if (__instance == null || __instance.GetComponentInParent<MonsterPuppet>() == null) return true;
                    bool? k = ControllerKilled("BOSS");
                    if (k == null) return true;
                    bool calm = k.Value;
                    if (__instance.EyeNormal != null) __instance.EyeNormal.SetActive(calm);
                    if (__instance.EyeAngry != null) __instance.EyeAngry.SetActive(!calm);
                    if (__instance.Glove != null) __instance.Glove.SetActive(!calm);
                    if (calm && __instance.NPCBase != null)
                    {
                        __instance.NPCBase.MoveSpeed = __instance.ClamSpeed;
                        __instance.NPCBase.FootStepEffect = null;
                        __instance.NPCBase.TimeIdleSoundDelay = __instance.IdleSoundDelayAfter;
                        __instance.NPCBase.IdleSound = __instance.IdleSoundAfter;
                    }
                    return false;
                }
                catch { return true; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.Teleporting))]
            private static bool BeforeDoor(TeleportOnPress teleport)
            {
                try { return teleport == null || Allow(teleport.EnterScene, teleport.TimeTravel, teleport.EnterSceneKey, door: true); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Boss door: {e.Message}"); return true; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.ChangeScene))]
            private static bool BeforeChangeScene(string sceneName, float timetravel, string sceneKey)
            {
                try { return Allow(sceneName, timetravel, sceneKey, door: false); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Boss door: {e.Message}"); return true; }
            }

            /// <summary>Nobody hurts a one-of-a-kind target while someone who still needs it hasn't joined the fight.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.ApplyDamage))]
            private static bool BeforeDamage(DamageManager __instance)
            {
                try { return AllowDamage(__instance); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Boss hit check: {e.Message}"); return true; }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.OnDead))]
            private static void AfterNpcDead(NPCCharacter __instance)
            {
                try { OnBossDead(__instance); }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Boss kill: {e.Message}"); }
            }
        }
    }
}
