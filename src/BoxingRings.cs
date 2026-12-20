using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// The boxing rings: the boxer's camp ("box", his matches) and the berserk pilot's ring ("boxFinal"). Everyone may
    /// be in the map (to watch, or to sneak in a punch), but a match is one player's: of those whose quest still needs
    /// the opponent, whoever came in first fights (their game runs the opponent, the others see it and keep their own
    /// hidden). Nobody else steps into the ring or lands a punch before that player has walked in. Knocked out - by
    /// anyone - it counts for that player's quest only; then the next one in the order gets their own opponent. The
    /// pilot, worn out after his fight, can't be hurt; he waits out of sight until nobody here still has a match to
    /// fight, then everyone sees him and gets his last words. Who needs which ring, and who has walked into it, goes
    /// out with the story-boss progress (<see cref="BossGate"/>).
    /// </summary>
    internal static class BoxingRings
    {
        internal const ushort NeedBox = 2, NeedPalm = 4, InRing = 8;

        internal static bool IsRing(string scene) => scene == "box" || scene == "boxFinal";

        internal static string OpponentOf(string scene) => scene == "box" ? "BOX" : scene == "boxFinal" ? "PALMBS" : null;

        internal static ushort BitOf(string scene) => scene == "box" ? NeedBox : scene == "boxFinal" ? NeedPalm : (ushort)0;

        /// <summary>The berserk pilot worn out after his fight (what he turns into when knocked out).</summary>
        internal static bool IsCalmForm(NPCCharacter n) => n != null && n.name.StartsWith("anpc_palm_berserk_dead");

        private static bool Th => Santhai.Language != Santhai.GameLanguage.EN;
        private static ulong Me => CoopSession.Instance != null ? CoopSession.Instance.Me.m_SteamID : 0;
        private static string NameOf(ulong id) => CoopSession.Instance != null ? CoopSession.Instance.NameOf(new Steamworks.CSteamID(id)) : id.ToString();

        /// <summary>One of our quests in progress still wants this opponent knocked out.</summary>
        private static bool WeNeed(string key)
        {
            var pq = Santhai.playerQuest;
            if (pq == null || pq.InCompleteQuest == null) return false;
            foreach (var q in pq.InCompleteQuest)
            {
                var qi = q?.QuestInstance;
                if (qi?.Objective == null) continue;
                foreach (var o in qi.Objective)
                    if (o != null && o.ObjectiveType == QuestObjectiveType.Kill && o.Key == key && pq.GetKillCount(qi.QuestKey, key) < Mathf.Max(1, o.Num))
                        return true;
            }
            return false;
        }

        internal static ushort OurNeeds() => (ushort)((WeNeed("BOX") ? NeedBox : 0) | (WeNeed("PALMBS") ? NeedPalm : 0));

        // ------------------------------------------------------------------ walking into the ring

        private static readonly List<OnlyEnter> _doors = new List<OnlyEnter>();
        private static int _doorsScene = -1;

        private static List<OnlyEnter> Doors()
        {
            int h = SceneManager.GetActiveScene().handle;
            if (h != _doorsScene) { _doorsScene = h; _doors.Clear(); _doors.AddRange(Object.FindObjectsOfType<OnlyEnter>()); }
            return _doors;
        }

        /// <summary>We have walked into this map's ring (the game's one-way entrance let us in).</summary>
        internal static ushort OurInRing()
        {
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene || !IsRing(SceneManager.GetActiveScene().name)) return 0;
            foreach (var d in Doors()) if (d != null && d.Entered) return InRing;
            return 0;
        }

        /// <summary>
        /// May we step into the ring / hit its opponent now? Not while the match is someone else's and they haven't
        /// walked in yet (no jumping the queue). <paramref name="waitFor"/> = whose match it is.
        /// </summary>
        internal static bool MayJoin(string scene, out string waitFor)
        {
            waitFor = null;
            if (!CoopFlow.InSharedWorld || !IsRing(scene)) return true;
            ulong c = MonsterSync.MapController;
            if (c == 0 || c == Me) return true;
            if (!BossGate.PeerForms(c, out ushort f)) return true;     // not known yet: don't stand in the way
            if ((f & BitOf(scene)) == 0) return true;                // nobody's match: no queue
            if ((f & InRing) != 0) return true;                       // they're in: come and help
            waitFor = NameOf(c);
            return false;
        }

        private static float _toldWaitAt;

        private static void TellWait(string who, bool hit)
        {
            if (Time.unscaledTime - _toldWaitAt < 3f) return;
            _toldWaitAt = Time.unscaledTime;
            Santhai.ShowText(Th
                ? $"ยังเข้าสังเวียนไม่ได้ รอ {who} เข้าไปก่อน"
                : $"Not yet: wait for {who} to step into the ring first.");
            Plugin.Log.LogInfo($"Ring {SceneManager.GetActiveScene().name}: {(hit ? "our hit on the opponent" : "we tried to step in")} before {who} walked in: held back.");
        }

        // ------------------------------------------------------------------ whose match it is

        private static ulong _toldFighter;
        private static string _toldScene;
        private static int _checkedScene = -1;

        /// <summary>Once per visit: is the opponent one of the shared monsters (so everyone sees the same match)?</summary>
        private static void CheckOpponent(string scene)
        {
            int h = SceneManager.GetActiveScene().handle;
            if (h == _checkedScene) return;
            string key = OpponentOf(scene);
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || n.NPCKey != key || IsCalmForm(n) || n.GetComponent<MonsterPuppet>() != null) continue;
                _checkedScene = h;
                Plugin.Log.LogInfo($"Ring {scene}: opponent {key} tag={n.tag} team={n.Team} shared={MonsterSync.IsCreature(n)} hp={n.HealthPoint:0}/{n.HealthPointMax:0}; entrances {Doors().Count}.");
                if (scene == "boxFinal")
                {
                    var pq = Santhai.playerQuest;
                    Plugin.Log.LogInfo($"Ring boxFinal: the pilot's talks for us - before the fight ({BossGate.PalmTalkStart}): {Talk(pq, BossGate.PalmTalkStart)}, after it ({BossGate.PalmTalkEnd}): {Talk(pq, BossGate.PalmTalkEnd)} (each plays once per character).");
                }
                return;
            }
        }

        private static string Talk(PlayerQuestsManager pq, string key) =>
            pq == null ? "?" : pq.IsCompleted(key) ? "already heard" : pq.IsIncompletedQuestKey(key) ? "in progress" : "not heard yet";

        /// <summary>Our own opponent is back for our match: if we already walked into the ring, it comes for us.</summary>
        internal static void OpponentBack(NPCCharacter n)
        {
            var ai = n != null ? n.GetComponent<AIController>() : null;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (ai == null || p == null) return;
            if (OurInRing() == 0) { Plugin.Log.LogInfo("Ring: our opponent waits until we walk into the ring."); return; }
            ai.ChoosedEnemy = p;
            ai.IsStop = false;
            Plugin.Log.LogInfo("Ring: we are already in the ring: our opponent comes for us.");
        }

        /// <summary>Tells us whose match it is when that changes (we wait our turn, or it is ours now).</summary>
        internal static void Tick(ushort ourForms)
        {
            string scene = SceneManager.GetActiveScene().name;
            if (!IsRing(scene) || !CoopFlow.InSharedWorld || Santhai.IsLoadingScene) { _toldFighter = 0; _toldScene = null; return; }
            CheckOpponent(scene);
            ulong c = MonsterSync.MapController;
            if (CoopSession.Instance == null || c == 0) { _toldFighter = 0; return; }
            if (c == _toldFighter && scene == _toldScene) return;
            _toldFighter = c; _toldScene = scene;
            bool weNeed = (ourForms & BitOf(scene)) != 0;
            if (c == Me)
            {
                if (weNeed) Santhai.ShowText(Th ? "ถึงคิวคุณชกแล้ว" : "Your turn in the ring.");
                Plugin.Log.LogInfo($"Ring {scene}: the match is ours{(weNeed ? "" : " (we don't need it: whoever is next in the order gets theirs)")}.");
            }
            else
            {
                string who = NameOf(c);
                if (weNeed) Santhai.ShowText(Th ? $"{who} กำลังชกอยู่ รอคิวก่อน (เข้าไปช่วยชกได้หลัง {who} เข้าสังเวียนแล้ว)" : $"{who} is in the ring. Wait your turn (you may help once they're in).");
                Plugin.Log.LogInfo($"Ring {scene}: {who}'s match{(weNeed ? " (ours comes after)" : "")}.");
            }
        }

        // ------------------------------------------------------------------ the worn-out pilot

        private static readonly List<(NPCCharacter n, float seen)> _calm = new List<(NPCCharacter, float)>();
        private static float _nextCalm;
        private static int _calmScene = -1;
        private static bool _calmHidden;
        /// <summary>Who just won a match here, and when: their "still needs it" may not have reached us yet.</summary>
        private static ulong _koBy;
        private static float _koAt = -10f;

        /// <summary>Someone in this map still has their match against the pilot to fight.</summary>
        private static bool SomeoneNeedsPalm(out string who)
        {
            who = null;
            if ((OurNeeds() & NeedPalm) != 0) { who = "us"; return true; }
            var ps = PlayerSync.Instance;
            var s = CoopSession.Instance;
            if (ps == null || s == null) return false;
            foreach (var p in s.Peers)
            {
                ulong id = p.Key;
                if (id == _koBy && Time.unscaledTime - _koAt < 3f) continue;
                if (!ps.TryGetPlayer(id, out string sc, out _) || sc != "boxFinal") continue;
                if (BossGate.PeerForms(id, out ushort f) && (f & NeedPalm) != 0) { who = NameOf(id); return true; }
            }
            return false;
        }

        /// <summary>Every few frames in the pilot's ring: keep him out of sight while a match is still to come.</summary>
        internal static void Frame()
        {
            if (!CoopFlow.InSharedWorld || Santhai.IsLoadingScene) return;
            var sc = SceneManager.GetActiveScene();
            if (sc.name != "boxFinal") { if (_calm.Count > 0) _calm.Clear(); _calmScene = -1; return; }
            if (Time.unscaledTime < _nextCalm) return;
            _nextCalm = Time.unscaledTime + 0.25f;
            if (sc.handle != _calmScene) { _calmScene = sc.handle; _calm.Clear(); _calmHidden = false; }

            foreach (var n in Object.FindObjectsOfType<NPCCharacter>(true))
            {
                if (!IsCalmForm(n) || !n.gameObject.scene.IsValid()) continue;
                bool known = false;
                foreach (var c in _calm) if (c.n == n) { known = true; break; }
                if (!known) _calm.Add((n, Time.unscaledTime));
            }
            _calm.RemoveAll(c => c.n == null);
            if (_calm.Count == 0) return;

            bool hide = SomeoneNeedsPalm(out string who);
            if (hide != _calmHidden)
            {
                _calmHidden = hide;
                Plugin.Log.LogInfo(hide
                    ? $"Ring boxFinal: the worn-out pilot waits out of sight ({who} still has a match to fight)."
                    : $"Ring boxFinal: no matches left here: the worn-out pilot shows for everyone ({_calm.Count} found, the latest kept).");
            }
            int newest = 0;
            for (int i = 1; i < _calm.Count; i++) if (_calm[i].seen > _calm[newest].seen) newest = i;
            for (int i = _calm.Count - 1; i >= 0; i--)
            {
                var n = _calm[i].n;
                if (hide) { if (n.gameObject.activeSelf) n.gameObject.SetActive(false); continue; }
                if (i == newest) { if (!n.gameObject.activeSelf) n.gameObject.SetActive(true); continue; }
                Object.Destroy(n.gameObject);
                _calm.RemoveAt(i);
            }
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>
            /// The opponent goes down: it counts for the one whose match it is (even from a helper's punch, wherever they
            /// stand), not for those watching - their own match is still to come.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(KilledAction), nameof(KilledAction.OnDead))]
            private static bool BeforeKill(KilledAction __instance)
            {
                try
                {
                    string scene = SceneManager.GetActiveScene().name;
                    if (__instance == null || !IsRing(scene) || !CoopFlow.InSharedWorld) return true;
                    var npc = __instance.GetComponent<NPCCharacter>();
                    if (npc == null || npc.NPCKey != OpponentOf(scene)) return true;
                    var t = Traverse.Create(__instance).Field("addedKilled");
                    if (!__instance.IsEnable || t.GetValue<bool>()) return true;
                    if (IsCalmForm(npc)) { t.SetValue(true); return false; }
                    if (npc.GetComponent<MonsterPuppet>() != null || npc.transform.root.name.StartsWith("SanthaiCoop"))
                    {
                        t.SetValue(true);
                        _koBy = MonsterSync.MapController; _koAt = Time.unscaledTime;
                        Plugin.Log.LogInfo($"Ring {scene}: {npc.NPCKey} knocked out in {NameOf(_koBy)}'s match: not counted for our quests.");
                        return false;
                    }
                    var pq = Santhai.playerQuest;
                    if (pq == null) return true;
                    Vector3 pos = npc.transform.position;
                    for (int i = 0; i < pq.InCompleteQuest.Count; i++)
                        pq.AddKillCount(pos, npc.NPCKey, pq.InCompleteQuest[i].QuestInstance.QuestKey, 1, true);
                    pq.AddKillCount(pos, npc.NPCKey, "", 1, true);
                    t.SetValue(true);
                    _koBy = Me; _koAt = Time.unscaledTime;
                    BossGate.LookNow(); // the others hear straight away that our match is done
                    Plugin.Log.LogInfo($"Ring {scene}: {npc.NPCKey} knocked out in our match: counted for our quests.");
                    return false;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Ring kill: {e.Message}"); return true; }
            }

            /// <summary>
            /// The ring opponent of someone else's match says nothing to us (its taunt would use up ours): we hear it
            /// from our own opponent when our turn comes, as in a game of our own.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCQuestList), "Update")]
            private static bool BeforeAsk(NPCQuestList __instance)
            {
                if (!CoopFlow.InSharedWorld || __instance == null || __instance.GetComponent<MonsterPuppet>() == null) return true;
                var n = __instance.GetComponent<NPCCharacter>();
                string key = n != null ? n.NPCKey : null;
                return key == null || (key != "PALMBS" && key != "BOX") || !IsRing(SceneManager.GetActiveScene().name);
            }

            private static int _talkLogs;

            /// <summary>Log: the pilot / the boxer starts talking to us (their talk quests).</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(NPCQuestList), "UpdateQuest")]
            private static void AfterTalk(NPCQuestList __instance, NPCQuestInstance quest)
            {
                try
                {
                    if (!CoopFlow.InSharedWorld || __instance == null || quest == null || _talkLogs >= 30) return;
                    var n = __instance.GetComponent<NPCCharacter>();
                    if (n == null || (n.NPCKey != "PALMBS" && !IsRing(SceneManager.GetActiveScene().name))) return;
                    _talkLogs++;
                    Plugin.Log.LogInfo($"Ring: {n.name} talks to us ({quest.QuestKey}).");
                }
                catch { }
            }

            /// <summary>The ring's one-way entrance: no stepping in before the one whose match it is.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(OnlyEnter), "OnTriggerEnter2D")]
            private static bool BeforeEnter(OnlyEnter __instance, Collider2D __0)
            {
                try
                {
                    var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                    if (__instance == null || __0 == null || p == null || __0.transform.root != p.transform.root) return true;
                    string scene = SceneManager.GetActiveScene().name;
                    if (MayJoin(scene, out string who)) return true;
                    var box = __instance.GetComponent<Collider2D>();
                    float doorX = box != null ? box.bounds.center.x : __instance.transform.position.x;
                    float side = __instance.OutFace >= 0f ? 1f : -1f;
                    if ((p.transform.position.x - doorX) * side > 0f) return true; // already inside: the game keeps us in
                    __0.transform.position -= new Vector3(side * Mathf.Max(0.6f, Mathf.Abs(__instance.OutFace * __instance.PushSpeed)), 0f, 0f);
                    if (__instance.Collider != null && !__instance.Collider.gameObject.activeSelf) __instance.Collider.gameObject.SetActive(true);
                    TellWait(who, hit: false);
                    return false;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Ring entrance: {e.Message}"); return true; }
            }

            /// <summary>Leaving the entrance's trigger: nothing for someone else's stand-in, nor for us while held back.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(OnlyEnter), "OnTriggerExit2D")]
            private static bool BeforeExit(OnlyEnter __instance, Collider2D __0)
            {
                try
                {
                    if (__0 == null) return true;
                    if (PlayerProxies.IsProxy(__0.gameObject)) return false;
                    var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                    if (p == null || __0.transform.root != p.transform.root || __instance == null || __instance.Entered) return true;
                    return MayJoin(SceneManager.GetActiveScene().name, out _);
                }
                catch { return true; }
            }

            /// <summary>
            /// No hurting the worn-out pilot (his fight is over); no punch on the ring's opponent from us before the
            /// one whose match it is has walked in.
            /// </summary>
            [HarmonyPrefix, HarmonyPatch(typeof(DamageManager), nameof(DamageManager.ApplyDamage))]
            private static bool BeforeDamage(DamageManager __instance, DamagePackage dm)
            {
                try
                {
                    if (!CoopFlow.InSharedWorld || !(__instance is NPCCharacter n)) return true;
                    if (IsCalmForm(n)) return false;
                    string scene = SceneManager.GetActiveScene().name;
                    if (!IsRing(scene) || MonsterSync.RemoteHitFrom != 0 || n.NPCKey != OpponentOf(scene)) return true;
                    if (n.GetComponent<MonsterPuppet>() == null && !MonsterSync.IsCreature(n)) return true;
                    var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
                    if (p == null || dm == null || dm.Attacker == null || (dm.Attacker != p && dm.Attacker.Team != p.Team)) return true;
                    if (MayJoin(scene, out string who)) return true;
                    TellWait(who, hit: true);
                    return false;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Ring hit check: {e.Message}"); return true; }
            }
        }
    }
}
