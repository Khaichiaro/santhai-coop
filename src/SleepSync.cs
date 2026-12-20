using System.Collections.Generic;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// One clock for everyone in the host's world (while friends are online):
    ///  - Nobody's game jumps the clock on its own (sleeping, dying and waking up at home, long map travel): the game's
    ///    time jumps are switched off, except for the shared sleep below.
    ///  - Going to bed puts you "in bed, waiting". When every player in the world is in bed, the host sleeps (the game's
    ///    own sleep: hours pass, everyone saves) and everyone's game sleeps with it.
    ///  - A bed someone is sleeping in is taken: nobody else can lie down in it. Walking away = out of bed.
    /// </summary>
    internal static class SleepSync
    {
        private class InBed { public string Scene; public Vector2 Pos; }

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;

        /// <summary>True while friends share our clock (time jumps of one player would move everyone's).</summary>
        internal static bool Shared => CoopFlow.InSharedWorld && S != null && S.InLobby && S.Peers.Count > 0;

        private static readonly Dictionary<ulong, InBed> _inBed = new Dictionary<ulong, InBed>();
        private static GameObject _myBed;
        /// <summary>
        /// The bed's own script (most beds): it lays us on the bed (no collisions, held at its spot, behind the bed) and
        /// gets us up - with a hop, collisions back on - the moment it sees any left/right input, even a stray one.
        /// Up in the air above the bed we then fell to the floor and were made to lie there. Now: a stray get-up puts
        /// us straight back in; left/right pressed = we get up.
        /// </summary>
        private static Sleeper _sleeper;
        private static string _sortLayer; private static int _sortOrder; // how we were drawn before the bed
        private static float _lastMoveKey = -99f, _resortAt = -1f;
        private static int _putBack;
        private static bool _myBedOld; // SleepBed (true) or Sleep (false)
        private static Vector3 _myBedAt;
        private static string _myBedScene;
        private static ulong _myBedOwner;

        // ------------------------------------------------------------------ where we wake up after dying

        /// <summary>When we last died and came back (the game holds us by the bed for a few seconds after).</summary>
        internal static float RespawnedAt = -999f;

        private static string SpawnKey => "SanthaiCoop_SpawnOwner_" + (Santhai.playerManager != null ? Santhai.playerManager.PlayerUID : "");

        /// <summary>We slept in a house (ours or a friend's): dying brings us back to that house.</summary>
        private static void RememberSpawn(ulong owner)
        {
            if (Santhai.playerManager == null) return;
            PlayerPrefs.SetString(SpawnKey, owner == 0 || owner == Me ? "" : owner.ToString());
            Plugin.Log.LogInfo(owner == 0 || owner == Me ? "Spawn point: our own house." : $"Spawn point: {S?.NameOf(new CSteamID(owner))}'s house.");
        }

        /// <summary>Dying: back to the house we last slept in (the game goes to "the house"; which copy is ours to say).</summary>
        private static void BeforeRespawn()
        {
            if (!CoopFlow.InSharedSession || Santhai.playerManager == null) return;
            ulong owner = 0;
            ulong.TryParse(PlayerPrefs.GetString(SpawnKey, ""), out owner);
            bool there = owner != 0 && S != null && (owner == S.HostId.m_SteamID || S.Members.Exists(m => m.m_SteamID == owner));
            HomeMaps.SetNextOwner(there ? owner : Me);
            RespawnedAt = Time.unscaledTime;
            Plugin.Log.LogInfo($"Respawning at {(there ? S.NameOf(new CSteamID(owner)) + "'s" : "our own")} house.");
        }
        private static float _nextHint;
        private static float _inBedSince;
        private static bool _settled;
        private static Vector3 _lieAt;
        /// <summary>Set while the shared sleep runs: the game's own sleep (and its time jump) may go ahead.</summary>
        internal static bool Running;
        private static readonly HashSet<string> _blockedLogged = new HashSet<string>();

        // ------------------------------------------------------------------ time jumps

        internal static bool AllowTimeTravel(float amount)
        {
            if (!Shared || Running || amount == 0f) return true;
            string why = new System.Diagnostics.StackTrace().GetFrame(3)?.GetMethod()?.Name ?? "?";
            if (_blockedLogged.Add(why)) Plugin.Log.LogInfo($"Time jump of {amount:0}s ({why}) skipped: the clock is shared with the other players.");
            return false;
        }

        // ------------------------------------------------------------------ beds

        /// <summary>The game wants us to sleep in <paramref name="bed"/>: false = we wait for the others instead.</summary>
        internal static bool BeforeSleep(GameObject bed, bool sleepBed)
        {
            if (!Shared || Running) return true;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (p != null && p.Inventory != null && p.Inventory.EatPill) return true; // the space trip, not a real sleep
            if (bed == null) return true;
            string scene = HomeMaps.Current;
            foreach (var kv in _inBed)
                if (kv.Key != Me && kv.Value.Scene == scene && Vector2.Distance(kv.Value.Pos, bed.transform.position) < 1.5f)
                {
                    Say(Lang.T($"{S.NameOf(new CSteamID(kv.Key))} นอนเตียงนี้อยู่ - นอนไม่ได้", $"{S.NameOf(new CSteamID(kv.Key))} is sleeping in this bed"));
                    return false;
                }
            // Where we lie: our own spot (the bed object's centre can be far from where the game lays us).
            _myBed = bed; _myBedOld = sleepBed; _myBedScene = scene; _inBedSince = Time.unscaledTime; _settled = false;
            _myBedAt = p != null ? p.transform.position : bed.transform.position;
            _myBedOwner = HomeMaps.IsHouseScene(SceneManager.GetActiveScene().name) ? HomeMaps.Owner : 0;
            _sleeper = null; _putBack = 0; _resortAt = -1f; _lastMoveKey = -99f;
            if (p != null)
            {
                StopInput(p);
                try { _sleeper = FindSleeper(bed); } catch { }
                if (_sleeper != null)
                    try
                    {
                        if (!_sleeper.Sleeped) _sleeper.Select(); // into the bed, as the bed itself does it
                        var t = Traverse.Create(_sleeper);
                        _sortLayer = t.Field("sortIDTmp").GetValue<string>();
                        _sortOrder = t.Field("sortOrderTmp").GetValue<int>();
                    }
                    catch (System.Exception e) { Plugin.Log.LogWarning($"Bed: {e.Message}"); _sleeper = null; }
                Plugin.Log.LogInfo($"Going to bed: {bed.name} at {(Vector2)bed.transform.position}, we stood at {(Vector2)p.transform.position}; " +
                                   (_sleeper != null ? $"the bed's script {_sleeper.name} holds us at {(_sleeper.Pointer != null ? ((Vector2)_sleeper.Pointer.transform.position).ToString() : "-")}." : "no bed script here."));
            }
            // Lie down like the game does when sleeping (the others see it), but no fade and no night passing yet.
            try { if (p != null) p.Rest(2, needGround: false); } catch { }
            SetMine(true, scene, bed.transform.position);
            return false;
        }

        /// <summary>A bed another player lies in: no sleep button on it (until they get up).</summary>
        internal static bool BedTaken(InteractiveTrigger t)
        {
            if (t == null || _inBed.Count == 0 || !Shared) return false;
            string m = t.ActiveMethod ?? "";
            if (m.IndexOf("Sleep", System.StringComparison.OrdinalIgnoreCase) < 0) return false;
            string scene = HomeMaps.Current;
            // The bed the game hands to "sleep" is the trigger's Self (what we tell the others), not the trigger itself.
            var at = (Vector2)(t.Self != null ? t.Self.transform.position : t.transform.position);
            foreach (var kv in _inBed)
                if (kv.Key != Me && kv.Value.Scene == scene && Vector2.Distance(kv.Value.Pos, at) < 1.5f) return true;
            return false;
        }

        private static void SetMine(bool on, string scene, Vector2 pos)
        {
            if (on) _inBed[Me] = new InBed { Scene = scene, Pos = pos }; else _inBed.Remove(Me);
            using var w = Protocol.BeginOwned(MsgType.SleepState, Me, out var ms);
            w.Write(on); w.Write(scene ?? ""); w.Write(pos.x); w.Write(pos.y);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo(on ? "In bed: waiting for everyone to go to bed." : "Out of bed.");
            if (on) Say(Lang.T($"เข้านอนแล้ว รอทุกคนนอน ({Count()})", $"In bed. Waiting for everyone to sleep ({Count()})"));
            CheckAll();
        }

        private static string Count() => $"{_inBed.Count}/{Everyone().Count}";

        /// <summary>Everyone playing in the world right now (someone still in the menu or picking a character isn't waited for).</summary>
        private static List<ulong> Everyone()
        {
            var list = new List<ulong> { Me };
            if (S != null && PlayerSync.Instance != null)
                foreach (var m in S.Members)
                    if (PlayerSync.Instance.InWorld(m.m_SteamID)) list.Add(m.m_SteamID);
            return list;
        }

        private static void Say(string text)
        {
            CoopChat.Instance?.System(text);
            if (Santhai.HUD != null && Santhai.HUD.ActionText != null && Santhai.gameData != null)
                Santhai.HUD.ActionText.AddActionText(text, Santhai.gameData.TimeIcon, "coopsleep", 3f, permanent: false);
        }

        internal static void Receive(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                if ((MsgType)data[0] == MsgType.SleepNow) { if (owner == S.HostId.m_SteamID) RunSleep(); return; }
                bool on = r.ReadBoolean();
                string scene = r.ReadString();
                var pos = new Vector2(r.ReadSingle(), r.ReadSingle());
                if (on) _inBed[owner] = new InBed { Scene = scene, Pos = pos }; else _inBed.Remove(owner);
                string name = S.NameOf(new CSteamID(owner));
                Say(on ? Lang.T($"{name} เข้านอนแล้ว ({Count()})", $"{name} went to bed ({Count()})") : Lang.T($"{name} ลุกจากเตียง ({Count()})", $"{name} got out of bed ({Count()})"));
                CheckAll();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Sleep sync: {e.Message}"); }
        }

        /// <summary>Host: everyone in bed? Then the night passes for everyone.</summary>
        private static void CheckAll()
        {
            if (S == null || !S.IsHost) return;
            foreach (var id in Everyone()) if (!_inBed.ContainsKey(id)) return;
            Plugin.Log.LogInfo("Everyone is in bed: sleeping now (everyone).");
            using var w = Protocol.BeginOwned(MsgType.SleepNow, Me, out var ms);
            w.Flush();
            S.SendOwned(ms.ToArray(), reliable: true);
            RunSleep();
        }

        /// <summary>The game's own sleep, now that everyone is in bed.</summary>
        private static void RunSleep()
        {
            _inBed.Clear();
            var bed = _myBed;
            bool old = _myBedOld;
            bool wasInBed = _myBedScene != null && HomeMaps.Current == _myBedScene;
            _myBed = null;
            if (!wasInBed || Santhai.HUD == null) { Plugin.Log.LogInfo("The night passes (we were not in a bed here)."); return; }
            if (bed == null && Santhai.playerManager != null && Santhai.playerManager.Player != null) bed = Santhai.playerManager.Player.gameObject; // the game only logs its name
            RememberSpawn(_myBedOwner);
            Running = true;
            try
            {
                if (old) Santhai.HUD.SleepBed(bed); else Santhai.HUD.Sleep(bed);
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Shared sleep: {e.Message}"); }
            finally { Running = false; }
        }

        internal static void Tick()
        {
            if (S == null || !S.InLobby) { _inBed.Clear(); _myBed = null; return; }
            // Players who left are not waited for.
            List<ulong> gone = null;
            foreach (var id in _inBed.Keys) if (id != Me && !Everyone().Contains(id)) (gone ??= new List<ulong>()).Add(id);
            if (gone != null) { foreach (var id in gone) _inBed.Remove(id); CheckAll(); }
            if (PlayerSync.Instance != null) PlayerSync.Instance.SetResting(_inBed.Keys);
            if (!_inBed.ContainsKey(Me)) return;
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            if (p == null || Santhai.IsLoadingScene) return; // (a map load: judged once it stands)
            // In bed = lying down (the game puts us onto the bed, then gets us up when we move). Out of bed: we got up,
            // or left the map. (Not by distance: the game moves us onto the bed, several steps from where we pressed.)
            // The game first takes us onto the bed (we may walk there); after that, where we lie is fixed. Walking
            // away from that spot = up. Until then we stay lying (the game sometimes stands us up by itself).
            float now = Time.unscaledTime;
            var ic = p.GetComponent<PlayerInputController>();
            if (MoveKeyHeld(ic)) _lastMoveKey = now;
            if (_sleeper != null && HomeMaps.Current == _myBedScene)
            {
                if (_sleeper.Sleeped)
                {
                    // in the bed, held there by it: just keep lying (and drawn behind the bed after a put-back)
                    try
                    {
                        if (p.Status != null && p.Status.RestLevel != 2) p.Rest(2, needGround: false);
                        if (_resortAt > 0f && now >= _resortAt) { _resortAt = -1f; DrawBehindBed(p); }
                    }
                    catch { }
                    Hint();
                    return;
                }
                if (now - _lastMoveKey > 0.5f && _putBack < 20)
                {
                    // it got us up by itself (a stray input, no left/right pressed): straight back in
                    try
                    {
                        StopInput(p);
                        _sleeper.Select();
                        var t = Traverse.Create(_sleeper);
                        t.Field("sortIDTmp").SetValue(_sortLayer); // (what it puts back when we really get up)
                        t.Field("sortOrderTmp").SetValue(_sortOrder);
                        _resortAt = now + 1.2f; // its get-up puts our old look back a second later: behind the bed again then
                        p.Rest(2, needGround: false);
                        if (_putBack++ == 0) Plugin.Log.LogInfo("Bed: it got us up by itself (no left/right pressed) - back in bed.");
                    }
                    catch (System.Exception e) { Plugin.Log.LogWarning($"Bed: {e.Message}"); _sleeper = null; }
                    return;
                }
                // left / right pressed: we got up
                Plugin.Log.LogInfo("Out of bed: got up.");
                _sleeper = null; _settled = false;
                _myBed = null; SetMine(false, _myBedScene, _myBedAt); return;
            }
            float since = now - _inBedSince;
            if (since > 1.5f && !_settled) { _settled = true; _lieAt = p.transform.position; }
            // (Left / right only: lying down the game sometimes drops us off the bed onto the floor below.)
            bool walked = _settled && Mathf.Abs(p.transform.position.x - _lieAt.x) > 1.5f;
            bool left = HomeMaps.Current != _myBedScene || walked;
            // (Never while a key / button is held: that is the player getting up.)
            if (!left && _settled && !Input.anyKey && p.Status != null &&
                (p.Status.RestLevel != 2 || Mathf.Abs(p.transform.position.y - _lieAt.y) > 0.3f))
                try
                {
                    // back onto the bed, lying
                    p.transform.position = _lieAt;
                    var rb = p.GetComponent<Rigidbody2D>();
                    if (rb != null) { rb.velocity = Vector2.zero; rb.position = _lieAt; }
                    p.Rest(2, needGround: false);
                }
                catch { }
            if (left)
            {
                Plugin.Log.LogInfo($"Out of bed: {(HomeMaps.Current != _myBedScene ? "left the map" : "walked away")}.");
                _settled = false; _sleeper = null;
                _myBed = null; SetMine(false, _myBedScene, _myBedAt); return;
            }
            Hint();
        }

        private static void Hint()
        {
            if (Time.unscaledTime < _nextHint) return;
            _nextHint = Time.unscaledTime + 4f;
            if (Santhai.HUD != null && Santhai.HUD.ActionText != null && Santhai.gameData != null)
                Santhai.HUD.ActionText.AddActionText(Lang.T($"รอทุกคนเข้านอน ({Count()}) - เดินออกเพื่อลุก", $"Waiting for everyone to go to bed ({Count()}). Walk away to get up"), Santhai.gameData.TimeIcon, "coopsleep", 4f, permanent: false);
        }

        /// <summary>The bed's own script: on the bed object (or above / under it), else the one nearest the bed.</summary>
        private static Sleeper FindSleeper(GameObject bed)
        {
            var s = bed.GetComponentInParent<Sleeper>() ?? bed.GetComponentInChildren<Sleeper>();
            if (s != null) return s;
            Sleeper best = null;
            float bestD = 2.5f;
            foreach (var c in Object.FindObjectsOfType<Sleeper>())
            {
                if (c == null || !c.isActiveAndEnabled) continue;
                if (c.Sleeped) return c; // the one that just laid us down
                float d = Vector2.Distance(c.transform.position, bed.transform.position);
                if (c.Pointer != null) d = Mathf.Min(d, Vector2.Distance(c.Pointer.transform.position, bed.transform.position));
                if (d < bestD) { bestD = d; best = c; }
            }
            return best;
        }

        /// <summary>No left/right left over from walking to the bed (the bed would read it as getting up).</summary>
        private static void StopInput(PlayerCharacter p)
        {
            var ic = p.GetComponent<PlayerInputController>();
            if (ic == null) return;
            ic.axis = Vector2.zero;
            ic.targetAxis = 0f;
            ic.IsMustStop = false; // (its "stop" is a tiny push the bed reads as getting up)
        }

        private static bool MoveKeyHeld(PlayerInputController ic)
        {
            try
            {
                if (Input.GetKey(Santhai.InputPC.GetKey("left")) || Input.GetKey(Santhai.InputPC.GetKey("right"))) return true;
            }
            catch { }
            return ic != null && Mathf.Abs(ic.targetAxis) > 0.5f;
        }

        private static void DrawBehindBed(PlayerCharacter p)
        {
            var sg = p.GetComponent<UnityEngine.Rendering.SortingGroup>();
            if (sg == null) return;
            sg.sortingLayerName = "BackAllCharacter";
            sg.sortingOrder = 0;
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(GameTimer), nameof(GameTimer.TimeTravel))]
            private static bool BeforeTimeTravel(float time)
            {
                try { return AllowTimeTravel(time); } catch { return true; }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(InteractiveTrigger), nameof(InteractiveTrigger.IsAvairable))]
            private static void AfterAvailable(InteractiveTrigger __instance, ref bool __result)
            {
                try { if (__result && BedTaken(__instance)) __result = false; } catch { }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.Respawn))]
            private static void BeforePlayerRespawn()
            {
                try { BeforeRespawn(); } catch (System.Exception e) { Plugin.Log.LogWarning($"Respawn: {e.Message}"); }
            }

            /// <summary>Sleeping alone (no friends online) in a house still sets where we wake up after dying.</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.SleepBed))]
            private static void AfterSleepBed() { if (!Shared && CoopFlow.InSharedSession) RememberSpawnHere(); }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.Sleep))]
            private static void AfterSleep() { if (!Shared && CoopFlow.InSharedSession) RememberSpawnHere(); }

            private static void RememberSpawnHere()
            {
                try { RememberSpawn(HomeMaps.IsHouseScene(SceneManager.GetActiveScene().name) ? HomeMaps.Owner : 0); } catch { }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.SleepBed))]
            private static bool BeforeSleepBed(GameObject bed)
            {
                try { return BeforeSleep(bed, true); } catch (System.Exception e) { Plugin.Log.LogWarning($"Sleep: {e.Message}"); return true; }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerHUD), nameof(PlayerHUD.Sleep))]
            private static bool BeforeSleepP(GameObject bed)
            {
                try { return BeforeSleep(bed, false); } catch (System.Exception e) { Plugin.Log.LogWarning($"Sleep: {e.Message}"); return true; }
            }
        }
    }
}
