using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Host-authoritative clock and rain.
    /// Host: sends its GameTime, rain state and the "allow commands" setting about once a second.
    /// Friend (while in the host's world): uses the host's clock and rain instead of its own, and never rolls
    /// its own rain. The friend's character save keeps the friend's OWN time (snapshot taken when entering the
    /// host's world), so going back to their solo world does not jump to the host's date.
    /// </summary>
    internal class WorldSync : MonoBehaviour
    {
        public static WorldSync Instance { get; private set; }

        private const float SendInterval = 1f;
        private const long MaxDriftSeconds = 2;

        private float _nextSend;

        // latest from host
        public bool HasHostState { get; private set; }
        public long HostGameTime { get; private set; }
        private float _hostRate;
        public bool HostRaining { get; private set; }
        public float HostRainLeft { get; private set; }
        public bool CommandsAllowed { get; private set; }
        private float _hostStateAt;

        // friend: own-time snapshot for the character currently in the host's world
        private string _protectUid;
        private string _ownTimeSec;
        private int _ownLastDay;
        internal static bool AllowRainFromSync;

        private void Awake() => Instance = this;

        /// <summary>True while we are a friend standing in the host's world.</summary>
        public static bool ClientInHostWorld
        {
            get
            {
                var s = CoopSession.Instance;
                var f = CoopFlow.Instance;
                return s != null && s.InLobby && !s.IsHost && f != null && f.Stage == CoopFlow.ClientStage.InHostWorld && CoopFlow.LocalInWorld;
            }
        }

        private void Update()
        {
            long t0 = Perf.T();
            try { UpdateTimed(); } finally { Perf.Add("WorldSync", t0); }
        }

        private void UpdateTimed()
        {
            Watchdog.Step = "WorldSync";
            var s = CoopSession.Instance;
            if (s == null || !s.InLobby)
            {
                HasHostState = false;
                CommandsAllowed = false;
                return;
            }

            if (s.IsHost)
            {
                CommandsAllowed = Plugin.AllowCommands.Value;
                if (Time.unscaledTime >= _nextSend)
                {
                    _nextSend = Time.unscaledTime + SendInterval;
                    SendState(s);
                }
            }
            else if (HasHostState && CoopFlow.ClientInHostSession)
            {
                // Also while a map loads: the map must start at the host's time, not our own.
                ApplyHostClock();
                ApplyHostRain(); // also while a map loads: our own world's rain never starts here
            }

            // Left the host's world for the main menu: stop protecting once we are out of it.
            if (_protectUid != null && CoopFlow.InMenu && !Santhai.IsLoadingScene) ClearProtection();
        }

        // ------------------------------------------------------------------ host

        private void SendState(CoopSession s)
        {
            var timer = Santhai.timer;
            var world = Santhai.world;
            long time = timer != null ? timer.GameTime : 0;
            bool raining = world != null && world.IsRaining;
            float left = 0f;
            if (raining)
            {
                var tr = Traverse.Create(world);
                left = Mathf.Max(1f, tr.Field<float>("RainDurationDay").Value - tr.Field<float>("timeRainCounter").Value);
            }
            byte[] msg = Protocol.WorldState(time, raining, left, Plugin.AllowCommands.Value);
            s.Broadcast(msg, reliable: false);
        }

        // ------------------------------------------------------------------ friend

        public void OnWorldState(byte[] data)
        {
            Protocol.ReadWorldState(data, out long time, out bool raining, out float left, out bool allow);
            // How fast the host's game clock runs (game seconds per real second): game time is much faster than real.
            if (HasHostState && time > HostGameTime)
            {
                float dt = Time.unscaledTime - _hostStateAt;
                if (dt > 0.2f)
                {
                    float rate = (time - HostGameTime) / dt;
                    if (rate > 0f && rate < 10000f) _hostRate = _hostRate <= 0f ? rate : Mathf.Lerp(_hostRate, rate, 0.3f);
                }
            }
            else if (time < HostGameTime) _hostRate = 0f; // clock jumped back (new day / load): measure again
            HostGameTime = time;
            HostRaining = raining;
            HostRainLeft = left;
            CommandsAllowed = allow;
            HasHostState = true;
            _hostStateAt = Time.unscaledTime;
        }

        /// <summary>The host's clock now (it kept ticking since the message was sent).</summary>
        private long HostNow => HostGameTime + (long)((Time.unscaledTime - _hostStateAt) * (_hostRate > 0f ? _hostRate : 1f));

        private void ApplyHostClock()
        {
            var timer = Santhai.timer;
            if (timer == null) return;
            long target = HostNow;
            if (System.Math.Abs(timer.GameTime - target) > MaxDriftSeconds) SetClock(timer, target);
        }

        /// <summary>Sets the clock and the date it shows at once (sky, lights, villagers' hours), not at the next tick.</summary>
        private static void SetClock(GameTimer timer, long time)
        {
            timer.GameTime = time;
            if (Santhai.npcManger != null)
                try { _dateUpdate?.Invoke(timer, null); return; } catch (System.Exception e) { Plugin.Log.LogWarning($"Clock date: {e.InnerException?.Message ?? e.Message}"); }
            // Too early for the game's own update: at least the time of day.
            var d = timer.WorldDate;
            if (d == null || timer.SecPerDay <= 0f) return;
            float days = time / timer.SecPerDay;
            d.Time = 1f - (Mathf.Ceil(days) - days);
            d.deltaHour = 24f * d.Time;
            d.deltaMinute = (1f - (Mathf.Ceil(d.deltaHour) - d.deltaHour)) * 60f;
        }

        private static readonly System.Reflection.MethodInfo _dateUpdate = AccessTools.Method(typeof(GameTimer), "DateUpdate");

        /// <summary>
        /// The game reloads the character's saved time on every map load. In the host's world that is our own time
        /// (the save keeps it): use the host's instead, before the map, its sky and its villagers start.
        /// </summary>
        internal void AfterLoadTime(GameTimer timer)
        {
            if (!HasHostState || !CoopFlow.ClientInHostSession) return;
            SetClock(timer, HostNow);
        }

        private void ApplyHostRain()
        {
            var world = Santhai.world;
            if (world == null) return;
            var tr = Traverse.Create(world);
            // never roll our own rain while in the host's world
            tr.Field<bool>("raindayCalled").Value = false;
            world.CallRain = false;

            if (HostRaining && !world.IsRaining)
            {
                AllowRainFromSync = true;
                try { world.StartRain(Mathf.Max(1f, HostRainLeft), randomTime: false); }
                finally { AllowRainFromSync = false; }
            }
            else if (!HostRaining && world.IsRaining)
            {
                world.StopRain();
            }
        }

        /// <summary>Called right before a friend's character loads into the host's world.</summary>
        internal void ProtectOwnTime(string uid)
        {
            _protectUid = uid;
            _ownTimeSec = SaveTool.GetString("GAMETIME_SEC_" + uid);
            _ownLastDay = SaveTool.GetInt("LAST_DAY_" + uid, 1);
            Plugin.Log.LogInfo($"Keeping this character's own time ({_ownTimeSec}s) in its save while in the host's world.");
        }

        private void ClearProtection()
        {
            Plugin.Log.LogInfo("Back in the main menu: character time protection off.");
            _protectUid = null;
            _ownTimeSec = null;
        }

        /// <summary>Replaces GameTimer.SaveTime while protecting: writes the character's own time back instead.</summary>
        internal bool TryWriteOwnTime()
        {
            var pm = Santhai.playerManager;
            if (_protectUid == null || pm == null || pm.PlayerUID != _protectUid) return false;
            if (!string.IsNullOrEmpty(_ownTimeSec)) SaveTool.SetString("GAMETIME_SEC_" + _protectUid, _ownTimeSec);
            else SaveTool.DeleteKey("GAMETIME_SEC_" + _protectUid);
            SaveTool.SetInt("LAST_DAY_" + _protectUid, _ownLastDay);
            return true;
        }
    }

    [HarmonyPatch(typeof(GameTimer), nameof(GameTimer.SaveTime))]
    internal static class KeepFriendOwnTimePatch
    {
        private static bool Prefix()
        {
            try { return !(WorldSync.Instance != null && WorldSync.Instance.TryWriteOwnTime()); }
            catch (System.Exception e) { Plugin.Log.LogError($"SaveTime guard failed: {e}"); return true; }
        }
    }

    [HarmonyPatch(typeof(GameTimer), nameof(GameTimer.LoadTime))]
    internal static class HostTimeOnLoadPatch
    {
        private static void Postfix(GameTimer __instance)
        {
            try { WorldSync.Instance?.AfterLoadTime(__instance); }
            catch (System.Exception e) { Plugin.Log.LogError($"Host time on load failed: {e}"); }
        }
    }

    [HarmonyPatch(typeof(GameWorld), nameof(GameWorld.PredictRain))]
    internal static class NoOwnRainForecastPatch
    {
        private static bool Prefix() => !CoopFlow.ClientInHostSession;
    }

    /// <summary>A friend's rain only ever comes from the host (also while a map loads, when their game rolled its own).</summary>
    [HarmonyPatch(typeof(GameWorld), nameof(GameWorld.StartRain))]
    internal static class RainOnlyFromHostPatch
    {
        private static bool Prefix(float maxduration)
        {
            if (!CoopFlow.ClientInHostSession || WorldSync.AllowRainFromSync) return true;
            if (FarmSkills.CastingRain) FarmSkills.AskHostForRain(maxduration); // our Storm Ritual: the host's world rains
            return false;
        }
    }
}
