using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// The people won over by quests (Chef J, Chin, Grean, the white bear) are each player's own:
    ///  - our follower list holds one of each; another player's one never gets in (talking to it, going through it);
    ///  - Chef J's palm garden is a map everyone has their own copy of ("woodpalm@owner", see <see cref="HomeMaps"/>):
    ///    through another player's Chef J we go into their garden (one garden for everyone in it: palms cut and grass
    ///    pulled are gone for all), through our own one into ours. Only our own Chef J comes along - from wherever we
    ///    left it, called or not;
    ///  - the log says what turned one of ours to another place (the last game call), for a stay that doesn't hold.
    /// </summary>
    internal static class QuestPeople
    {
        internal static readonly string[] Keys = { "JAY", "CHIN", "GREAN", "BEAR" };
        internal static bool IsQuestPerson(string key) => key != null && System.Array.IndexOf(Keys, key) >= 0;

        private const string Garden = "woodpalm";
        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        private static float _next;
        private static readonly Dictionary<string, string> _was = new Dictionary<string, string>();
        private static string _lastCall = "";
        private static float _lastCallAt;
        private static NPCCharacter _warpVia;
        private static float _warpAt;

        private static void Called(string what)
        {
            _lastCall = what + " <- " + Callers();
            _lastCallAt = Time.unscaledTime;
        }

        private static string Callers()
        {
            try
            {
                var st = new System.Diagnostics.StackTrace(3, false);
                var parts = new List<string>();
                for (int i = 0; i < st.FrameCount && parts.Count < 4; i++)
                {
                    var m = st.GetFrame(i).GetMethod();
                    if (m == null || m.DeclaringType == typeof(QuestPeople)) continue;
                    parts.Add((m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name);
                }
                return string.Join(" <- ", parts.ToArray());
            }
            catch { return "?"; }
        }

        /// <summary>Twice a second: one of each in our list; changes of where ours stay go to the log.</summary>
        internal static void Tick()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null || !CoopFlow.InSharedSession) { _was.Clear(); return; }
            var seen = new HashSet<string>();
            for (int i = 0; i < nm.FollowerList.Count; i++)
            {
                var f = nm.FollowerList[i];
                if (f == null || !IsQuestPerson(f.NPCKey)) continue;
                if (!seen.Add(f.NPCKey))
                {
                    // the later one came from another player's (a copy the game took for ours): ours is the first
                    Plugin.Log.LogInfo($"Our follower list had {f.NPCKey} twice: the second ('{f.SceneStay}', id '{f.UID}') came from another player's one - removed.");
                    nm.FollowerList.RemoveAt(i); i--;
                    Santhai.RefreshNPCList = true;
                    continue;
                }
                string now = f.SceneStay ?? "";
                if (_was.TryGetValue(f.NPCKey, out var before) && before != now)
                {
                    Plugin.Log.LogInfo($"Our {f.NPCKey}: '{before}' -> '{now}' (in {HomeMaps.Current})" +
                                       (Time.unscaledTime - _lastCallAt < 3f ? $"; last game call: {_lastCall}" : "; no game call seen"));
                    if (before == "Following") { VillagerSync.IndexSoon(); StaySync.SendNow(); } // left standing: the others see it now
                }
                _was[f.NPCKey] = now;
            }
        }

        private static NPCFollower Ours(string key)
        {
            var nm = Santhai.npcManger;
            if (nm == null || nm.FollowerList == null) return null;
            foreach (var f in nm.FollowerList) if (f != null && f.NPCKey == key) return f;
            return null;
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Into the palm garden through a Chef J: whose garden, and our own Chef J comes along.</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Teleport))]
            private static void BeforeTeleport(NPCCharacter __instance)
            {
                try
                {
                    if (__instance == null || __instance.SceneTeleport != Garden || !CoopFlow.InSharedSession) return;
                    _warpVia = __instance; _warpAt = Time.unscaledTime;
                    if (!SpouseShare.Copies) return; // one Chef J in the world: one garden; calling it (below) takes it along
                    ulong owner = Marriage.OthersOwner(__instance);
                    HomeMaps.SetNextOwner(owner == 0 ? Me : owner);
                    if (owner == 0) { Plugin.Log.LogInfo("Into our own palm garden through our Chef J."); return; }
                    string who = S != null ? S.InGameName(owner) : "?";
                    var ours = Ours("JAY");
                    var nm = Santhai.npcManger;
                    if (ours == null) Plugin.Log.LogInfo($"Into {who}'s palm garden through their Chef J (we have no Chef J of our own).");
                    else if (ours.SceneStay == "Following") Plugin.Log.LogInfo($"Into {who}'s palm garden through their Chef J: ours follows us there.");
                    else if (nm.GetFollowCount() >= nm.CanFollowingCount)
                        Plugin.Log.LogInfo($"Into {who}'s palm garden through their Chef J: ours stays in {ours.SceneStay} (no room to follow).");
                    else
                    {
                        Plugin.Log.LogInfo($"Into {who}'s palm garden through their Chef J: ours comes along from {ours.SceneStay}.");
                        nm.SetStay("JAY", "Following", "");
                        StaySync.SendNow();
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Palm garden: {e.Message}"); }
            }

            /// <summary>Another player's person never follows us (the palm garden warp makes the one we talked to follow).</summary>
            [HarmonyPrefix, HarmonyPatch(typeof(NPCMinion), nameof(NPCMinion.SetFollow), new[] { typeof(GameObject) })]
            private static bool BeforeFollow(NPCMinion __instance)
            {
                try
                {
                    var n = __instance != null ? __instance.GetComponent<NPCCharacter>() : null;
                    if (n == null || !IsQuestPerson(n.NPCKey)) return true;
                    Called($"SetFollow({n.NPCKey})");
                    ulong o = Marriage.OthersOwner(n);
                    if (o == 0) return true;
                    bool warping = n == _warpVia && Time.unscaledTime - _warpAt < 5f;
                    if (SpouseShare.On(n.NPCKey))
                    {
                        SpouseShare.FollowCopy(n, o, warping);
                        return false;
                    }
                    string who = S != null ? S.InGameName(o) : "?";
                    if (!warping)
                        Santhai.AddActionText(Lang.T($"{n.Name} ของ {who} - เรียกได้แค่เจ้าของ", $"{Lang.Npc(n)} is {who}'s. Only the owner can call it"), Santhai.gameData != null ? Santhai.gameData.WarningIcon : null, "notyours", 4f, permanence: false);
                    Plugin.Log.LogInfo($"{who}'s {n.NPCKey} {(warping ? "takes us to the garden but" : "")} doesn't follow us (theirs).");
                    return false;
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Follow: {e.Message}"); return true; }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.SetStay))]
            private static void AfterSetStay(string npcKey, string sceneStay)
            {
                if (IsQuestPerson(npcKey)) Called($"SetStay({npcKey}, {sceneStay})");
            }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.AddNPC))]
            private static void AfterAdd(NPCCharacter newNpc, string sceneStay)
            {
                if (newNpc != null && IsQuestPerson(newNpc.NPCKey)) Called($"AddNPC({newNpc.NPCKey}, {sceneStay})");
            }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.RemoveFollowNPCByUID))]
            private static void AfterLetGo(string uid) { try { StaySync.LetGoHere(uid); } catch (System.Exception e) { Plugin.Log.LogWarning($"Let go: {e.Message}"); } }

            [HarmonyPostfix, HarmonyPatch(typeof(NPCManager), nameof(NPCManager.RemoveFollowNPCByUID))]
            private static void AfterRelease(string uid) => Called($"Release({uid})");
        }
    }
}
