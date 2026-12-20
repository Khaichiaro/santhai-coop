using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Debug mode (tick it in the F8 window): a window of test buttons for the character you are playing -
    /// money, level, job level, stat / skill points, and picking a job. A character holds as many jobs as the game
    /// allows (one): picking another replaces the oldest one (its skills go, the new job's skills come).
    /// </summary>
    internal class DebugPanel : MonoBehaviour
    {
        /// <summary>Jobs one character can hold at once (the game's own rule: one job).</summary>
        private const int JobSlots = 1;

        private Rect _window = new Rect(20, 110, 520, 620);
        private const int WindowId = 0x5A17C1;
        private GUIStyle _label, _title, _button, _windowStyle;
        private Texture2D _bg;
        private Vector2 _scroll;
        private string _last = "";

        private static PlayerCharacter Player => Santhai.playerManager != null ? Santhai.playerManager.Player : null;

        private void EnsureStyles()
        {
            if (_label != null && (_label.font == CoopUI.GameFont || CoopUI.GameFont == null)) return;
            _label = new GUIStyle(GUI.skin.label) { font = CoopUI.GameFont, fontSize = 18, wordWrap = true };
            _title = new GUIStyle(_label) { fontSize = 20, fontStyle = FontStyle.Bold };
            _button = new GUIStyle(GUI.skin.button) { font = CoopUI.GameFont, fontSize = 17 };
            if (_bg == null)
            {
                _bg = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                _bg.SetPixel(0, 0, new Color(0.12f, 0.10f, 0.16f, 0.97f));
                _bg.Apply();
            }
            _windowStyle = new GUIStyle(GUI.skin.window) { font = CoopUI.GameFont, fontSize = 20, padding = new RectOffset(14, 14, 34, 12) };
            _windowStyle.normal.background = _windowStyle.onNormal.background = _bg;
            _windowStyle.normal.textColor = _windowStyle.onNormal.textColor = new Color(0.85f, 0.9f, 1f);
        }

        private void OnGUI()
        {
            if (!Plugin.DebugMode.Value || !Plugin.DebugUnlocked.Value || CoopFlow.InMenu) return;
            EnsureStyles();
            float scale = Screen.height / 1080f * DisplaySettings.UiScale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            GUI.depth = -1001;
            _window = GUILayout.Window(WindowId, _window, Draw, "Debug mode", _windowStyle);
        }

        private void Draw(int id)
        {
            var p = Player;
            if (p == null || p.Status == null || p.Inventory == null)
            {
                GUILayout.Label("เข้าเกมก่อน (ยังไม่มีตัวละคร)", _label);
                GUI.DragWindow();
                return;
            }
            var st = p.Status;
            _scroll = GUILayout.BeginScrollView(_scroll);

            GUILayout.Label($"เงิน {p.Inventory.Money:N0}", _title);
            Row(("+1,000", () => Money(1000)), ("+10,000", () => Money(10000)), ("+100,000", () => Money(100000)));

            GUILayout.Label($"เลเวล {st.Level}  (แต้มอัพสเตตัส {st.Point})", _title);
            Row(("เลเวล +1", () => Level(1)), ("เลเวล +5", () => Level(5)), ("เลเวล +10", () => Level(10)));
            Row(("แต้มสเตตัส +1", () => { st.Point += 1; Done("แต้มสเตตัส +1"); }), ("แต้มสเตตัส +10", () => { st.Point += 10; Done("แต้มสเตตัส +10"); }));

            GUILayout.Label($"อาชีพ: {JobNameOf(st.JobIndex, st.JobClassIndex)}  เลเวลอาชีพ {st.JobLevel}  (แต้มสกิล {st.JobPoint})", _title);
            Row(("เลเวลอาชีพ +1", () => JobLevel(1)), ("เลเวลอาชีพ +5", () => JobLevel(5)));
            Row(("แต้มสกิล +1", () => { st.JobPoint += 1; Done("แต้มสกิล +1"); }), ("แต้มสกิล +5", () => { st.JobPoint += 5; Done("แต้มสกิล +5"); }));

            GUILayout.Label($"เลือกอาชีพ (ถือได้ {JobSlots} อาชีพตามเกม - เลือกใหม่จะแทนอาชีพเก่า)", _title);
            var jobs = Santhai.gameData != null && Santhai.gameData.Skills != null ? Santhai.gameData.Skills.JobName : null;
            if (jobs != null)
            {
                for (int i = 0; i < jobs.Length; i += 2)
                {
                    GUILayout.BeginHorizontal();
                    for (int k = i; k < i + 2 && k < jobs.Length; k++)
                    {
                        var j = jobs[k];
                        if (j == null) continue;
                        // The game's own rule: the job in slot k is job number k + 1 (the entry's JobIndex field is off by one).
                        int idx = k + 1;
                        bool mine = idx == st.JobIndex;
                        string name = (mine ? "● " : "") + Name(j, 1);
                        GUI.enabled = !mine;
                        if (GUILayout.Button(name, _button, GUILayout.Height(34))) SwitchJob(idx);
                        GUI.enabled = true;
                    }
                    GUILayout.EndHorizontal();
                }
                GUI.enabled = st.JobIndex > 0 && st.JobClassIndex < 2;
                if (GUILayout.Button("เลื่อนขั้นอาชีพ (Class II)", _button, GUILayout.Height(34))) ClassTwo();
                GUI.enabled = true;
            }

            var tm = Santhai.timer;
            GUILayout.Label($"เวลา {(tm != null && tm.WorldDate != null ? tm.WorldDate.deltaHour.ToString("0.0") : "-")} ชม. / ตรวจบ้าน", _title);
            Row(("เวลา +3 ชม.", () => AddHours(3)), ("ตรวจแสงบ้าน (log)", () => Done(HouseYard.DumpLights())));
            Row(("ตรวจของบนจอ (log)", () => Done(MapRenderFix.DumpOnScreen())));

            GUILayout.Label($"สัตว์เลี้ยง / ผู้ติดตาม (เดินตาม {FollowCount()}/{(Santhai.npcManger != null ? Santhai.npcManger.CanFollowingCount : 0)})", _title);
            Row(("เสกสัตว์เลี้ยง", () => SpawnFollower(pet: true)), ("เสกผู้ติดตาม", () => SpawnFollower(pet: false)));
            var spawned = Spawned();
            Row(($"ลบตัวล่าสุดที่เสก", () => RemoveSpawned(true)), ($"ลบทุกตัวที่เสก ({spawned.Count})", () => RemoveSpawned(false)));

            GUILayout.Label($"ของบนพื้น (ทดสอบความลื่น): ตอนนี้ในแมพมี {GroundItemSync.LiveCount} ชิ้น, FPS {(1f / Mathf.Max(0.0001f, Time.smoothDeltaTime)):0}", _title);
            Row(("ทิ้งของ 100 ชิ้น", () => Done(DropTest(100))), ("ทิ้งของ 500 ชิ้น", () => Done(DropTest(500))),
                ("ลบของบนพื้นทั้งแมพ (ทุกคน)", () => Done(GroundItemSync.DebugClear())));

            GUILayout.Label("แต่งงาน (ทดสอบ): มีผลกับตัวละครเครื่องนี้เท่านั้น", _title);
            GUILayout.Label(Marriage.DebugState, _label);
            GUILayout.Label(SpouseShare.DebugState, _label);
            Row(("เสกชีโน่ (ข้ามเควสชีโน่)", SpawnShino));
            Row(("พร้อมแต่ง (ความสัมพันธ์ 6 + แหวน)", () => Done(Marriage.DebugReady())), ("ให้มีบ้าน (ข้ามการซื้อ)", () => Done(Marriage.DebugHouse())));
            Row(("ยกเลิกแต่งกับเชฟเจ", () => Done(Marriage.DebugUnwed("JAY"))), ("ยกเลิกแต่งกับชีโน่", () => Done(Marriage.DebugUnwed("CHIN"))));

            GUILayout.Label("บอส (ทดสอบ): นับว่าฆ่า / ล้างการฆ่า มีผลกับตัวละครเครื่องนี้เท่านั้น", _title);
            foreach (var b in BossGate.Bosses)
            {
                var bb = b;
                GUILayout.Label($"{b.Th} ({b.Scene}): {(BossGate.KilledHere(b) ? "ฆ่าแล้ว" : "ยังไม่ได้ฆ่า")}", _label);
                Row(("ไปหน้าประตู", () => Done(BossGate.DebugGo(bb, door: true))), ("เข้าแมพบอส", () => Done(BossGate.DebugGo(bb, door: false))),
                    ("นับว่าฆ่า", () => Done(BossGate.DebugCredit(bb))), ("ล้างการฆ่า", () => Done(BossGate.DebugReset(bb))));
            }
            GUILayout.Label($"เควสนักมวยไปสู้นักบินปาล์ม (BOX12): {BossGate.PalmQuestState}", _label);
            Row(("รับเควส", () => Done(BossGate.DebugPalmQuest(true))), ("ไปสู้นักบินปาล์ม", () => Done(BossGate.DebugPalmGo())),
                ("เอาเควสออก", () => Done(BossGate.DebugPalmQuest(false))));
            GUILayout.Label($"เควสสันดานจัง (SUNDAN9 จบแล้วกลายเป็นพระ): {(BossGate.SundanDoneHere ? "จบแล้ว" : "ยังไม่จบ")}", _label);
            Row(("นับว่าเควสจบ", () => Done(BossGate.DebugSundan(true))), ("ล้างเควส", () => Done(BossGate.DebugSundan(false))));

            GUILayout.EndScrollView();
            if (!string.IsNullOrEmpty(_last)) GUILayout.Label(_last, _label);
            GUI.DragWindow();
        }

        /// <summary>Drops this many single items around us, the game's own way (shared like any other drop).</summary>
        private static string DropTest(int count)
        {
            var pm = Santhai.playerManager;
            if (pm == null || pm.Player == null || Santhai.itemManager == null) return "ยังไม่อยู่ในแมพ";
            string[] keys = { "METAL", "FISH", "FISH3", "FISH5", "FISH6", "FISH7" };
            var at = pm.Player.transform.position;
            int made = 0;
            for (int i = 0; i < count; i++)
            {
                var pos = at + new Vector3(Random.Range(-4f, 4f), 1.5f + Random.Range(0f, 1f), 0f);
                if (Santhai.itemManager.DropItem(keys[i % keys.Length], 1, pos, true, true, 0f, "") != null) made++;
            }
            return $"ทิ้งของ {made} ชิ้นรอบตัว (ในแมพมี {GroundItemSync.LiveCount} ชิ้น)";
        }

        private void Row(params (string text, System.Action act)[] buttons)
        {
            GUILayout.BeginHorizontal();
            foreach (var (text, act) in buttons)
                if (GUILayout.Button(text, _button, GUILayout.Height(34)))
                {
                    try { act(); } catch (System.Exception e) { _last = "ผิดพลาด: " + e.Message; Plugin.Log.LogWarning($"Debug '{text}': {e}"); }
                }
            GUILayout.EndHorizontal();
        }

        private void Done(string what)
        {
            _last = what;
            Plugin.Log.LogInfo($"Debug: {what}");
            Santhai.PlayButtonSound(muliply: false, "Debug");
        }

        /// <summary>Moves the clock only (no sleeping, no growing): for looking at day/night things.</summary>
        // ---- pets / followers (spawned the game's own way: CharacterInventory.SpawnNPC, like a pet item)

        private static List<NPCCharacter> _pets, _followers;
        private int _petAt, _followerAt;
        /// <summary>What this window made, per character, kept across restarts (so it can always be taken away again).</summary>
        private static string SpawnKey => "SanthaiCoop_DebugSpawned_" + (Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : "");

        private static List<string> Spawned()
        {
            var list = new List<string>();
            foreach (var u in PlayerPrefs.GetString(SpawnKey, "").Split(';')) if (!string.IsNullOrEmpty(u)) list.Add(u);
            return list;
        }

        private static void SaveSpawned(List<string> list) { PlayerPrefs.SetString(SpawnKey, string.Join(";", list.ToArray())); PlayerPrefs.Save(); }

        private static int FollowCount()
        {
            var nm = Santhai.npcManger;
            int n = 0;
            if (nm != null && nm.FollowerList != null) foreach (var f in nm.FollowerList) if (f != null && f.SceneStay == "Following") n++;
            return n;
        }

        private static void BuildKinds()
        {
            if (_pets != null) return;
            _pets = new List<NPCCharacter>(); _followers = new List<NPCCharacter>();
            var seen = new HashSet<string>();
            foreach (var n in Resources.LoadAll<NPCCharacter>(""))
            {
                if (n == null || string.IsNullOrEmpty(n.NPCKey) || n.IsPlayer || !seen.Add(n.NPCKey)) continue;
                if (n.GetComponent<AIController>() == null || n.IsBoss || n.tag == "Enemy" || n.Team == 4) continue;
                if (n.IsPet) _pets.Add(n); else _followers.Add(n);
            }
            Plugin.Log.LogInfo($"Debug: {_pets.Count} pet kind(s), {_followers.Count} follower kind(s): pets {string.Join(" ", _pets.ConvertAll(x => x.NPCKey).ToArray())}");
        }

        private void SpawnFollower(bool pet)
        {
            BuildKinds();
            var list = pet ? _pets : _followers;
            if (list.Count == 0) { _last = pet ? "ไม่พบสัตว์เลี้ยงในเกม" : "ไม่พบผู้ติดตามในเกม"; return; }
            int i = pet ? _petAt++ % list.Count : _followerAt++ % list.Count;
            var kind = list[i];
            var nm = Santhai.npcManger;
            int before = nm != null && nm.FollowerList != null ? nm.FollowerList.Count : 0;
            Player.Inventory.SpawnNPC(kind.gameObject, 1);
            // remember what we made (to take it away again)
            if (nm != null && nm.FollowerList != null && nm.FollowerList.Count > before)
            {
                var made = Spawned();
                made.Add(nm.FollowerList[nm.FollowerList.Count - 1].UID);
                SaveSpawned(made);
            }
            bool full = FollowCount() > (nm != null ? nm.CanFollowingCount : 0) - 1 && !nm.IsFollowing(kind.NPCKey);
            Done($"{(pet ? "สัตว์เลี้ยง" : "ผู้ติดตาม")}: {kind.Name} ({kind.NPCKey}){(full ? " - เดินตามเต็มแล้ว ตัวนี้อยู่ประจำแมพนี้แทน" : "")}");
        }

        /// <summary>
        /// Shino (CHIN) as if her quests were done (she follows us): to test her wedding without CHIN1-CHIN8.
        /// One in the world: not while someone else has her.
        /// </summary>
        private void SpawnShino()
        {
            BuildKinds();
            var kind = _followers.Find(x => x.NPCKey == "CHIN");
            var nm = Santhai.npcManger;
            if (Player == null || nm == null || nm.FollowerList == null) { _last = "เข้าเกมก่อน"; return; }
            if (kind == null) { _last = "ไม่พบชีโน่ในเกม"; return; }
            foreach (var f in nm.FollowerList)
                if (f != null && f.NPCKey == "CHIN") { _last = $"มีชีโน่อยู่แล้ว ({(f.SceneStay == "Following" ? "เดินตามอยู่" : "อยู่ที่ " + f.SceneStay)})"; return; }
            ulong me = CoopSession.Instance != null ? CoopSession.Instance.Me.m_SteamID : 0;
            ulong holder = SpouseShare.HolderOf("CHIN");
            if (SpouseShare.On("CHIN") && holder != 0 && holder != me) { _last = "ชีโน่อยู่กับคนอื่นแล้ว (ตัวเดียวทั้งโลก): ไปเรียกจากตัวที่เขาทิ้งไว้ หรือแย่งแต่ง"; return; }
            int before = nm.FollowerList.Count;
            Player.Inventory.SpawnNPC(kind.gameObject, 1);
            if (nm.FollowerList.Count > before)
            {
                var made = Spawned();
                made.Add(nm.FollowerList[nm.FollowerList.Count - 1].UID);
                SaveSpawned(made);
            }
            Done("เสกชีโน่แล้ว (เหมือนทำเควสชีโน่ถึงขั้นเรียกตามได้): กด 'พร้อมแต่ง' กับ 'ให้มีบ้าน' แล้วคุยกับชีโน่เพื่อขอแต่งงาน");
        }

        /// <summary>Takes away what this window made: from the map we stand in and from the character's follower list
        /// (also ones that stayed in another map because the following slots were full).</summary>
        private void RemoveSpawned(bool lastOnly)
        {
            var nm = Santhai.npcManger;
            var list = Spawned();
            if (nm == null || list.Count == 0) { _last = "ไม่มีตัวที่เสกจากหน้าต่างนี้"; return; }
            var take = lastOnly ? new List<string> { list[list.Count - 1] } : new List<string>(list);
            int n = 0, wed = 0;
            var pm = Santhai.playerManager;
            foreach (var uid in take)
            {
                // a spouse (Shino brought here, then married): not a test spawn any more
                var f = nm.FollowerList != null ? nm.FollowerList.Find(x => x != null && x.UID == uid) : null;
                if (f != null && pm != null && ((f.NPCKey == "JAY" && pm.IsEvented("WEDDED")) || (f.NPCKey == "CHIN" && pm.IsEvented("WEDDEDCHIN"))))
                { list.Remove(uid); wed++; continue; }
                foreach (var c in FindObjectsOfType<NPCCharacter>()) if (c != null && c.UID == uid) Destroy(c.gameObject);
                nm.RemoveNPCByUID(uid); // out of the list for good (the game's "unfollow" would leave it in this map)
                list.Remove(uid);
                n++;
            }
            SaveSpawned(list);
            Done($"ลบตัวที่เสก {n} ตัว (ออกจากแมพและรายการผู้ติดตามแล้ว เหลือ {list.Count})" + (wed > 0 ? $" ไม่ลบคู่แต่งงาน {wed} ตัว" : ""));
        }

        private void AddHours(int h)
        {
            var s = CoopSession.Instance;
            if (s != null && s.InLobby && !s.IsHost) { _last = "เพื่อนเปลี่ยนเวลาไม่ได้ (ใช้เวลาของ host)"; return; }
            var tm = Santhai.timer;
            tm.GameTime += (long)(tm.SecPerDay / 24f * h);
            AccessTools.Method(typeof(GameTimer), "DateUpdate")?.Invoke(tm, null);
            Done($"เวลา +{h} ชม.");
        }

        private void Money(int n) { Player.Inventory.AddMoney(n); Done($"เงิน +{n:N0}"); }
        private void Level(int n) { Player.ApplyNextLevel(n); Done($"เลเวล +{n}"); }
        private void JobLevel(int n)
        {
            if (Player.Status.JobIndex <= 0) { _last = "ยังไม่มีอาชีพ - เลือกอาชีพก่อน"; return; }
            Player.ApplyJobNextLevel(n);
            Done($"เลเวลอาชีพ +{n}");
        }

        private static string Name(JobName j, int cls)
        {
            bool en = Santhai.Language == Santhai.GameLanguage.EN;
            string n = cls == 2 ? (en ? j.NameEngClass2 : j.NameClass2) : (en ? j.NameEng : j.Name);
            return string.IsNullOrEmpty(n) ? (en ? j.NameEng : j.Name) ?? "Job" : n;
        }

        private static string JobNameOf(int index, int cls)
        {
            if (index <= 0) return "ไม่มี";
            var jobs = Santhai.gameData?.Skills?.JobName;
            if (jobs != null && index - 1 < jobs.Length && jobs[index - 1] != null) return Name(jobs[index - 1], cls);
            return "อาชีพ " + index;
        }

        /// <summary>Takes the new job; the oldest held job makes room (its skills leave the bag).</summary>
        private void SwitchJob(int index)
        {
            var p = Player;
            var skills = Santhai.gameData.Skills;
            int old = p.Status.JobIndex;
            if (old == index) return;
            int removed = 0;
            if (old > 0)
            {
                // Only one job fits (the game's limit): the old one goes first (first in, first out).
                var oldKeys = new HashSet<string>();
                foreach (var sd in skills.SkillDatas)
                    if (sd != null && sd.JobIndex == old && sd.Skill != null) oldKeys.Add(sd.Skill.ItemKey);
                if (p.Inventory.Items != null)
                    removed = p.Inventory.Items.RemoveAll(c => c != null && c.Item != null && oldKeys.Contains(c.Item.ItemKey));
                p.Inventory.updateCount++;
            }
            p.Status.JobClassIndex = 1;
            skills.AddSkillByJobIndex(index, force: true, 1);
            Done($"อาชีพ: {JobNameOf(old, 1)} → {JobNameOf(index, 1)} (ลบสกิลเก่า {removed} อย่าง)");
        }

        private void ClassTwo()
        {
            var p = Player;
            p.Status.JobClassIndex = 2;
            Santhai.gameData.Skills.AddSkillByJobIndex(p.Status.JobIndex, force: false, 2);
            Santhai.playerQuest?.ApplyJob2(p.Status.JobIndex);
            Done($"เลื่อนขั้น: {JobNameOf(p.Status.JobIndex, 2)}");
        }
    }
}
