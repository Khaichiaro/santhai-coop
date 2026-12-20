using System.Collections;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// For working out how quests are built (not used in play): with a file named "dump-quests" in the plugin folder,
    /// every NPC's quests (from the game's Resources) are written to BepInEx/quests-dump.txt once the game is up, and
    /// the trigger file is removed.
    /// </summary>
    internal class QuestDump : MonoBehaviour
    {
        private bool _done;

        private void Update()
        {
            if (_done || Time.realtimeSinceStartup < 8f) return;
            _done = true;
            // (at the menu: the one-time look at the game's characters happens here, not in the middle of a map)
            try { Marriage.LogOptionRules(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Spouse options: {e.Message}"); }
            string dir = Path.GetDirectoryName(typeof(QuestDump).Assembly.Location);
            string trigger = Path.Combine(dir, "dump-quests");
            if (!File.Exists(trigger)) return;
            try
            {
                string outFile = Path.Combine(BepInEx.Paths.BepInExRootPath, "quests-dump.txt");
                int n = Dump(outFile);
                File.Delete(trigger);
                Plugin.Log.LogInfo($"Quest dump: {n} quests written to {outFile}.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Quest dump: {e}"); }
        }

        private static readonly string[] SkipFields = { "Owner", "Aimline", "AcceptSound", "CompleteSound", "CancelSound", "Dialog", "IncompleteDialog", "CompleteDialog" };

        private static int Dump(string file)
        {
            var sb = new StringBuilder();
            int count = 0;
            var npcs = Resources.LoadAll<NPCCharacter>("");
            sb.AppendLine($"NPC prefabs in Resources: {npcs.Length}");
            foreach (var npc in npcs)
            {
                if (npc == null) continue;
                var ql = npc.GetComponent<NPCQuestList>();
                int qn = ql != null && ql.QuestAll != null ? ql.QuestAll.Count : 0;
                sb.AppendLine();
                sb.AppendLine($"=== NPC {npc.NPCKey} '{npc.Name}' (prefab {npc.name}) quests: {qn}");
                if (qn == 0) continue;
                for (int i = 0; i < ql.QuestAll.Count; i++)
                {
                    var q = ql.QuestAll[i];
                    if (q == null) continue;
                    count++;
                    sb.AppendLine($"  -- #{i} {q.QuestKey} | {q.QuestName} | {q.QuestNameENG}");
                    foreach (var fi in typeof(NPCQuestInstance).GetFields(BindingFlags.Instance | BindingFlags.Public))
                    {
                        if (System.Array.IndexOf(SkipFields, fi.Name) >= 0 || fi.Name == "QuestKey" || fi.Name == "QuestName" || fi.Name == "QuestNameENG") continue;
                        string v = Fmt(fi.GetValue(q), 0);
                        if (v != null) sb.AppendLine($"     {fi.Name} = {v}");
                    }
                    Dialogs(sb, "begin", q.Dialog);
                    Dialogs(sb, "incomplete", q.IncompleteDialog);
                    Dialogs(sb, "complete", q.CompleteDialog);
                }
            }
            // story / quest triggers kept as prefabs
            foreach (var t in new[] { typeof(StoryLine), typeof(StoryTrigger), typeof(QuestTrigger), typeof(QuestAdderManager), typeof(AddSuccessQuest), typeof(ShowWhenQuest), typeof(SpawnByQuestNeed) })
            {
                var all = Resources.LoadAll("", t);
                if (all.Length == 0) continue;
                sb.AppendLine();
                sb.AppendLine($"=== {t.Name} in Resources: {all.Length}");
                foreach (var o in all)
                {
                    sb.AppendLine($"  -- {(o is Component c ? c.gameObject.name : o.name)}");
                    foreach (var fi in t.GetFields(BindingFlags.Instance | BindingFlags.Public))
                    {
                        string v = Fmt(fi.GetValue(o), 0);
                        if (v != null) sb.AppendLine($"     {fi.Name} = {v}");
                    }
                }
            }
            File.WriteAllText(file, sb.ToString(), Encoding.UTF8);
            return count;
        }

        private static void Dialogs(StringBuilder sb, string what, System.Collections.Generic.List<NPCDialog> list)
        {
            if (list == null || list.Count == 0) return;
            for (int i = 0; i < list.Count; i++)
            {
                var d = list[i];
                if (d == null) continue;
                string text = (d.TextTH ?? "").Replace("\n", " ").Replace("\r", "");
                if (text.Length > 140) text = text.Substring(0, 140) + "...";
                var acts = new StringBuilder();
                if (d.Option != null)
                    foreach (var o in d.Option)
                    {
                        if (o == null) continue;
                        acts.Append(" [").Append(o.TextOption).Append(':');
                        if (o.ActionMethod != null) foreach (var a in o.ActionMethod) if (a != null) acts.Append(' ').Append(a.Target).Append('.').Append(a.ActionMethod);
                        acts.Append(']');
                    }
                if (i == 0 || acts.Length > 0) sb.AppendLine($"     {what}[{i}/{list.Count}] {d.DialogID}: {text}{acts}");
            }
        }

        private static string Fmt(object v, int depth)
        {
            switch (v)
            {
                case null: return null;
                case string s: return s.Length == 0 ? null : s;
                case bool b: return b ? "true" : null;
                case int i: return i == 0 ? null : i.ToString();
                case float f: return f == 0f ? null : f.ToString("0.###");
                case long l: return l == 0 ? null : l.ToString();
                case System.Enum e: return e.ToString();
                case ItemData item: return $"{Field(item, "ItemKey")}/{item.Name}";
                case Object uo: return uo.name;
                case IEnumerable list:
                {
                    var parts = new StringBuilder();
                    int k = 0;
                    foreach (var x in list)
                    {
                        string p = Fmt(x, depth + 1);
                        if (p == null) continue;
                        if (k++ > 0) parts.Append(", ");
                        parts.Append(p);
                    }
                    return k == 0 ? null : "[" + parts + "]";
                }
            }
            if (depth > 2) return v.ToString();
            var t = v.GetType();
            var sb = new StringBuilder();
            foreach (var fi in t.GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                string p = Fmt(fi.GetValue(v), depth + 1);
                if (p == null) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(fi.Name).Append('=').Append(p);
            }
            return sb.Length == 0 ? null : "{" + sb + "}";
        }

        private static string Field(object o, string name)
        {
            var fi = o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public);
            return fi != null ? fi.GetValue(o) as string : null;
        }
    }
}
