using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using Steamworks;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Everyone's house, built into the maps as they load (before the game puts the player in):
    ///  - Houses side by side: in the shared yard ("home"), a copy of the game's house per player slot, with its owner's
    ///    Steam name above it. The game's house is the host's; a copy's door leads into its owner's own house, and
    ///    coming out of a house you stand at that house's door.
    ///  - Houses far apart: everyone has their own yard. In it, next to our house, a warp point per other player (name
    ///    above it) takes us into their yard (arriving from the road side, like walking in). On the lonely road
    ///    ("outland"), next to the way into the yard, a warp point per other player leads into their yard too.
    /// Every warp point gets a copy of the game's warp circle. A slot nobody has taken yet shows "ว่าง" and does nothing.
    /// The yards and houses themselves are kept apart by <see cref="HomeMaps"/>.
    /// </summary>
    internal static class HouseYard
    {
        private const string Yard = "home";
        private const string Road = "outland";
        /// <summary>My Field (the Magnate's warp skill): everyone's own, with warps to the others' fields by its well.</summary>
        private const string Field = "skillfield";
        private const string LobbyKeyFields = "fields";
        private const string LobbyKeyMembers = "house_members";
        /// <summary>The host's HouseGap: everyone puts the houses where the host does, whatever their own setting.</summary>
        private const string LobbyKeyGap = "house_gap";
        /// <summary>Room left free at a yard's edge doors (the ways out of the map).</summary>
        private const float EdgeMargin = 8f;
        private const float WarpSpacing = 4f;

        private static CoopSession S => CoopSession.Instance;
        private static ulong Me => S != null ? S.Me.m_SteamID : 0;
        private static ulong Host => S != null ? S.HostId.m_SteamID : 0;

        private class Slot { public ulong Owner; public string Name; }
        private class DoorInfo { public ulong Owner; public string Key; public Vector3 Spawn; }

        private static int _builtFor = -1;
        private static readonly List<GameObject> _made = new List<GameObject>();
        /// <summary>The game's own door this map is built around (yard: into the house; road: into the yard).</summary>
        private static TeleportOnPress _gameDoor;
        private static ulong _gameDoorOwner;

        /// <summary>In the yard: whose the game's own house is (0 elsewhere).</summary>
        internal static ulong YardHouseOwner =>
            SceneManager.GetActiveScene().handle == _builtFor && SceneManager.GetActiveScene().name == Yard ? _gameDoorOwner : 0;

        /// <summary>Each house copy (and its lights): whose it is, and original piece -> copy piece.</summary>
        private static readonly List<KeyValuePair<ulong, Dictionary<GameObject, GameObject>>> _ownerGroups = new List<KeyValuePair<ulong, Dictionary<GameObject, GameObject>>>();
        private static Dictionary<GameObject, GameObject> _groupMap;
        private static UpgradedHouse[] _upgradeds = new UpgradedHouse[0];
        /// <summary>The game's upgrade sign on its house (not ours to use when the house isn't ours).</summary>
        private static InteractiveTrigger _gameUpgradeSign;
        /// <summary>Every house / warp door here: whose it is and its real key.</summary>
        private static readonly Dictionary<TeleportOnPress, DoorInfo> _doors = new Dictionary<TeleportOnPress, DoorInfo>();
        private static string _published, _publishedGap;
        private static ulong _publishedLobby;
        private static Transform _houseRoot;

        /// <summary>Whose door we come out of in the next map (0 = the game's own door).</summary>
        private static ulong _arriveAt;
        /// <summary>A yard-to-yard warp: arrive at the yard's road side.</summary>
        private static bool _arriveEdge;
        /// <summary>Where we should be standing once the player is in the map (null = nothing to check).</summary>
        private static Vector3? _standAt;

        // ------------------------------------------------------------------ who has a house

        /// <summary>The world's players in a fixed order (host first), as many slots as the world allows.</summary>
        private static List<Slot> Slots(out int total)
        {
            var list = new List<Slot>();
            total = S != null ? Mathf.Max(1, S.LobbyLimit) : 1;
            if (S == null) return list;
            if (S.IsHost)
            {
                list.Add(new Slot { Owner = Me, Name = S.NameOf(S.Me) });
                var w = MpWorlds.CurrentWorld;
                if (w != null)
                {
                    total = w.MaxPlayers;
                    foreach (var m in w.Members)
                        if (ulong.TryParse(m.SteamId, out ulong id) && id != Me && list.FindIndex(x => x.Owner == id) < 0)
                            list.Add(new Slot { Owner = id, Name = Named(id, m.Name) });
                }
            }
            else
            {
                string data = SteamMatchmaking.GetLobbyData(S.Lobby, LobbyKeyMembers);
                foreach (var part in (data ?? "").Split(';'))
                {
                    int bar = part.IndexOf('|');
                    if (bar <= 0 || !ulong.TryParse(part.Substring(0, bar), out ulong id)) continue;
                    if (list.FindIndex(x => x.Owner == id) < 0) list.Add(new Slot { Owner = id, Name = Named(id, part.Substring(bar + 1)) });
                }
                if (list.Count == 0) list.Add(new Slot { Owner = Host, Name = S.NameOf(S.HostId) });
            }
            // Online now but not saved in the world list yet (just joined).
            foreach (var m in S.Members)
                if (list.FindIndex(x => x.Owner == m.m_SteamID) < 0) list.Add(new Slot { Owner = m.m_SteamID, Name = S.NameOf(m) });
            if (list.FindIndex(x => x.Owner == Me) < 0) list.Add(new Slot { Owner = Me, Name = S.NameOf(S.Me) });
            if (list.Count > total) list.RemoveRange(total, list.Count - total);
            return list;
        }

        private static string Named(ulong id, string fallback)
        {
            string n = S.NameOf(new CSteamID(id));
            return string.IsNullOrEmpty(n) || n == "[unknown]" ? fallback : n;
        }

        private static string NameOf(List<Slot> slots, ulong id)
        {
            foreach (var sl in slots) if (sl.Owner == id) return sl.Name;
            return S.NameOf(new CSteamID(id));
        }

        // ------------------------------------------------------------------ tick

        /// <summary>The maps are built as soon as they are loaded, before the game puts the player in them.</summary>
        internal static void Init() => SceneManager.sceneLoaded += (scene, mode) => { if (mode == LoadSceneMode.Single) TryBuild(scene); };

        internal static void Tick()
        {
            var s = S;
            if (s == null || !s.InLobby) { _builtFor = -1; return; }
            if (s.IsHost) Publish();
            FieldsTick(s);
            TryBuild(SceneManager.GetActiveScene());
            MirrorTick();
            // The game put us somewhere else than the door we came out of: move there (once, right after arriving).
            if (_standAt.HasValue && !Santhai.IsLoadingScene && Santhai.playerManager != null && Santhai.playerManager.Player != null)
            {
                var at = _standAt.Value;
                _standAt = null;
                var p = Santhai.playerManager.Player;
                if (Vector2.Distance(p.transform.position, at) > 2.5f) MovePlayer(p, at);
            }
        }

        private static void TryBuild(Scene scene)
        {
            if (!CoopFlow.InSharedSession || S == null || !S.InLobby || !scene.isLoaded) return;
            if (scene.handle == _builtFor) return;
            if (scene.name != Yard && scene.name != Field && !(scene.name == Road && !HomeMaps.HouseNear)) { if (scene == SceneManager.GetActiveScene()) _builtFor = -1; return; }
            _builtFor = scene.handle;
            _made.Clear(); _doors.Clear(); _gameDoor = null; _standAt = null;
            _mirrorObjs.Clear(); _mirrorSprites.Clear(); _mirrorLights.Clear();
            _ownerGroups.Clear(); _groupMap = null; _upgradeds = new UpgradedHouse[0]; _gameUpgradeSign = null;
            try
            {
                if (scene.name == Yard) BuildYard(); else if (scene.name == Field) BuildField(); else BuildRoad();
                ChooseArrivalDoor();
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Houses ({scene.name}): {e}"); }
            _arriveAt = 0; _arriveEdge = false;
        }

        private static void Publish()
        {
            if (!S.Lobby.IsValid()) return;
            if (S.Lobby.m_SteamID != _publishedLobby) { _publishedLobby = S.Lobby.m_SteamID; _published = _publishedGap = null; } // (a new lobby has none of it yet)
            var sb = new StringBuilder();
            foreach (var sl in Slots(out _)) sb.Append(sl.Owner).Append('|').Append((sl.Name ?? "").Replace(";", " ").Replace("|", " ")).Append(';');
            string v = sb.ToString();
            if (v != _published) { _published = v; SteamMatchmaking.SetLobbyData(S.Lobby, LobbyKeyMembers, v); }
            string g = Mathf.Max(0f, Plugin.HouseGap.Value).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            if (g != _publishedGap) { _publishedGap = g; SteamMatchmaking.SetLobbyData(S.Lobby, LobbyKeyGap, g); }
        }

        /// <summary>Space between houses: the host's setting (sent with the lobby), so the houses are in the same place on every screen.</summary>
        private static float Gap
        {
            get
            {
                if (S != null && !S.IsHost && S.Lobby.IsValid() &&
                    float.TryParse(SteamMatchmaking.GetLobbyData(S.Lobby, LobbyKeyGap), System.Globalization.NumberStyles.Float,
                                   System.Globalization.CultureInfo.InvariantCulture, out float g))
                    return Mathf.Max(0f, g);
                return Mathf.Max(0f, Plugin.HouseGap.Value);
            }
        }

        // ------------------------------------------------------------------ the yard

        private static void BuildYard()
        {
            DumpDoors();
            foreach (var t in Object.FindObjectsOfType<TeleportOnPress>())
                if (t.EnterWay != EnterTypeWay.Exit && (t.EnterScene == "myhouse" || t.EnterScene == "myhousebuild")) { _gameDoor = t; break; }
            if (_gameDoor == null) { Plugin.Log.LogWarning("Yard: no door into the house found; no houses for the other players."); return; }

            var house = HouseRoot(_gameDoor.transform, out Bounds hb);
            _houseRoot = house != null ? house.transform : null;
            bool near = HomeMaps.HouseNear;
            ulong yardOwner = near ? Host : HomeMaps.Owner;
            _gameDoorOwner = yardOwner;
            Register(_gameDoor, yardOwner);
            var slots = Slots(out int total);
            Sign(hb, NameOf(slots, yardOwner), null);
            var decor = WarpDecor(_gameDoor, house != null ? house.transform : null);

            var others = new List<Slot>();
            foreach (var sl in slots) if (sl.Owner != yardOwner) others.Add(sl);
            int copies = Mathf.Max(0, total - 1);
            Plugin.Log.LogInfo($"Yard ({(near ? "houses side by side" : "a yard each")}): the game's house is {NameOf(slots, yardOwner)}'s; " +
                               $"{copies} more: {string.Join(", ", others.ConvertAll(x => x.Name).ToArray())}" +
                               $" (house '{(house != null ? house.name : "-")}' {hb.size.x:0.0}x{hb.size.y:0.0} at {hb.center.x:0.0},{hb.center.y:0.0}).");
            if (copies == 0) return;
            if (near) { if (house != null) BuildHouses(house, hb, decor, others, copies); }
            else BuildWarps(hb, decor, others, copies, DoorKind.Portal);
        }

        /// <summary>Houses side by side: a copy of the house per player, right and left of the game's one.</summary>
        private static void BuildHouses(GameObject house, Bounds hb, List<GameObject> decor, List<Slot> others, int copies)
        {
            var lights = HouseLights(house.transform, hb);
            _upgradeds = Object.FindObjectsOfType<UpgradedHouse>(true);
            var upgrader = house.GetComponentInChildren<HouseUpgrader>(true);
            _gameUpgradeSign = upgrader != null ? upgrader.GetComponentInChildren<InteractiveTrigger>(true) ?? upgrader.GetComponent<InteractiveTrigger>() : null;
            MapEnds(out float min, out float max);
            float cx = hb.center.x, half = hb.size.x / 2f;
            float leftRoom = min < cx ? cx - min - EdgeMargin - half : 1000f;
            float rightRoom = max > cx ? max - cx - EdgeMargin - half : 1000f;
            float want = hb.size.x + Gap;
            int nRight = (copies + 1) / 2, nLeft = copies / 2;
            float step = 0f;
            for (int r = 0; r <= copies; r++)
            {
                int l = copies - r;
                float st = want;
                if (r > 0) st = Mathf.Min(st, rightRoom / r);
                if (l > 0) st = Mathf.Min(st, leftRoom / l);
                if (st > step + 0.01f) { step = st; nRight = r; nLeft = l; }
            }
            step = Mathf.Max(step, hb.size.x + 0.5f);
            if (step < want) Plugin.Log.LogInfo($"Yard: not enough room for {want - hb.size.x:0} between houses; {step - hb.size.x:0.0} instead (yard {min:0}..{max:0}).");
            for (int i = 0; i < copies; i++)
            {
                var sl = i < others.Count ? others[i] : null;
                int placedR = 0, placedL = 0; bool right = true;
                for (int j = 0; j <= i; j++)
                {
                    bool wantRight = (j % 2 == 0 && placedR < nRight) || placedL >= nLeft;
                    if (wantRight) placedR++; else placedL++;
                    right = wantRight;
                }
                var offset = new Vector3((right ? 1f : -1f) * step * (right ? placedR : placedL), 0f, 0f);
                offset.y = GroundShift(_gameDoor.transform.position.x + offset.x);
                Plugin.Log.LogInfo($"Yard: {(sl != null ? sl.Name : "empty")}'s house at x {hb.center.x + offset.x:0.0}, ground {offset.y:+0.00;-0.00}.");
                _groupMap = new Dictionary<GameObject, GameObject>();
                _ownerGroups.Add(new KeyValuePair<ulong, Dictionary<GameObject, GameObject>>(sl != null ? sl.Owner : 0, _groupMap));
                var copy = Picture(house, house.transform.position + offset);
                copy.name = house.name + " (SanthaiCoop " + (sl != null ? sl.Owner.ToString() : "empty") + ")";
                _made.Add(copy);
                var raise = OverGround(copy);
                foreach (var l in lights)
                {
                    if (l == null) continue;
                    var lc = Picture(l, l.transform.position + offset);
                    lc.name = l.name + " (SanthaiCoop)";
                    _made.Add(lc);
                    // The lit windows are drawn on the house: when the copy is drawn higher (over the ground), so are they.
                    if (raise.HasValue)
                        foreach (var r in lc.GetComponentsInChildren<Renderer>(true))
                        {
                            r.sortingLayerID = raise.Value.layer;
                            r.sortingOrder = r.sortingOrder + raise.Value.by;
                        }
                }
                _groupMap = null;
                // Our own house copy: a working upgrade sign (shows when our quests say so, like the game's).
                if (sl != null && sl.Owner == Me && upgrader != null && _groupMap == null)
                {
                    var sign = Object.Instantiate(upgrader.gameObject, upgrader.transform.parent, true);
                    sign.transform.position = upgrader.transform.position + offset;
                    sign.name = upgrader.name + " (SanthaiCoop)";
                    sign.AddComponent<HouseOwnerTag>().Owner = Me;
                    sign.SetActive(upgrader.gameObject.activeSelf);
                    _mirrorObjs.Add(new KeyValuePair<GameObject, GameObject>(upgrader.gameObject, sign));
                    _made.Add(sign);
                }
                AddDoor(sl, offset, decor, DoorKind.House);
                var b = hb; b.center += offset;
                Sign(b, sl != null ? sl.Name : Lang.T("ว่าง", "Empty"), copy.transform);
            }
        }

        // ------------------------------------------------------------------ My Field (skillfield)

        private static string WorldUid => S != null && S.IsHost ? MpWorlds.CurrentWorld?.Uid ?? "" : MpWorlds.LobbyWorldUid ?? "";
        private static string FieldPref(ulong id) => "SanthaiCoop_Field_" + WorldUid + "_" + id;
        private static string FieldsPref => "SanthaiCoop_Fields_" + WorldUid;
        private static string _myFieldSaid, _fieldsPublished;
        private static readonly HashSet<ulong> _fieldOwners = new HashSet<ulong>();
        private static float _nextFieldCheck;

        /// <summary>
        /// Who has a field (has used My Field in this world): each player says so in their lobby entry, the host keeps
        /// the list for the world (also for players not online now) and gives it to everyone.
        /// </summary>
        private static void FieldsTick(CoopSession s)
        {
            if (Time.unscaledTime < _nextFieldCheck || !s.Lobby.IsValid() || string.IsNullOrEmpty(WorldUid)) return;
            _nextFieldCheck = Time.unscaledTime + 1f;
            // In our own field: we have one.
            if (SceneManager.GetActiveScene().name == Field && HomeMaps.Owner == Me && !Santhai.IsLoadingScene && PlayerPrefs.GetInt(FieldPref(Me), 0) == 0)
            {
                PlayerPrefs.SetInt(FieldPref(Me), 1);
                PlayerPrefs.Save();
                Plugin.Log.LogInfo("My Field: we have a field now; the others get a warp to it.");
            }
            string mine = PlayerPrefs.GetInt(FieldPref(Me), 0) == 1 ? "1" : "";
            if (mine != _myFieldSaid) { _myFieldSaid = mine; SteamMatchmaking.SetLobbyMemberData(s.Lobby, "coop_field", mine); }
            if (!s.IsHost) return;
            _fieldOwners.Clear();
            foreach (var part in PlayerPrefs.GetString(FieldsPref, "").Split(';'))
                if (ulong.TryParse(part, out ulong id)) _fieldOwners.Add(id);
            bool grew = false;
            if (mine == "1") grew |= _fieldOwners.Add(Me);
            foreach (var m in s.Members)
                if (SteamMatchmaking.GetLobbyMemberData(s.Lobby, m, "coop_field") == "1") grew |= _fieldOwners.Add(m.m_SteamID);
            string v = string.Join(";", new List<ulong>(_fieldOwners).ConvertAll(x => x.ToString()).ToArray());
            if (grew) { PlayerPrefs.SetString(FieldsPref, v); PlayerPrefs.Save(); }
            if (v != _fieldsPublished) { _fieldsPublished = v; SteamMatchmaking.SetLobbyData(s.Lobby, LobbyKeyFields, v); }
        }

        private static HashSet<ulong> FieldOwners()
        {
            var set = new HashSet<ulong>();
            if (S == null) return set;
            if (S.IsHost) set.UnionWith(_fieldOwners);
            else foreach (var part in (SteamMatchmaking.GetLobbyData(S.Lobby, LobbyKeyFields) ?? "").Split(';'))
                    if (ulong.TryParse(part, out ulong id)) set.Add(id);
            if (PlayerPrefs.GetInt(FieldPref(Me), 0) == 1) set.Add(Me);
            return set;
        }

        private static void BuildField()
        {
            DumpDoors();
            foreach (var t in Object.FindObjectsOfType<TeleportOnPress>())
                if (t.EnterScene != Field && !string.IsNullOrEmpty(t.EnterScene)) { _gameDoor = t; break; }
            if (_gameDoor == null) { Plugin.Log.LogWarning("My Field: no way out found here; no warps to the others' fields."); return; }
            ulong fieldOwner = HomeMaps.Owner;
            _gameDoorOwner = Me; // the way out: back to our own places
            Register(_gameDoor, Me);
            var slots = Slots(out _);
            var owners = FieldOwners();
            owners.Add(fieldOwner);
            var others = new List<Slot>();
            foreach (var id in owners) if (id != fieldOwner) others.Add(new Slot { Owner = id, Name = NameOf(slots, id) });

            // Next to the field's well (else next to the way out).
            Bounds anchor = new Bounds(_gameDoor.transform.position + new Vector3(0f, 1.2f, 0f), new Vector3(1.5f, 2.4f, 0f));
            string what = "the way out";
            foreach (var sr in Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (sr == null || !sr.enabled || sr.sprite == null) continue;
                string n = (sr.name + "/" + (sr.transform.parent != null ? sr.transform.parent.name : "") + "/" + sr.sprite.name).ToLowerInvariant();
                if (!n.Contains("well") && !n.Contains("บ่อ")) continue;
                anchor = sr.bounds; what = $"the well ('{sr.name}')";
                break;
            }
            var decor = WarpDecor(_gameDoor, null);
            Plugin.Log.LogInfo($"My Field ({S.NameOf(new CSteamID(fieldOwner))}'s): way out at {_gameDoor.transform.position.x:0.0} -> {_gameDoor.EnterScene}; " +
                               $"{others.Count} warp(s) to the others' fields next to {what} at {anchor.center.x:0.0}: {string.Join(", ", others.ConvertAll(x => x.Name).ToArray())}");
            Sign(anchor, NameOf(slots, fieldOwner), null);
            if (others.Count > 0) BuildWarps(anchor, decor, others, others.Count, DoorKind.Field);
        }

        // ------------------------------------------------------------------ the road (houses far apart)

        private static void BuildRoad()
        {
            foreach (var t in Object.FindObjectsOfType<TeleportOnPress>())
                if (t.EnterWay != EnterTypeWay.Exit && t.EnterScene == Yard) { _gameDoor = t; break; }
            if (_gameDoor == null) { Plugin.Log.LogInfo("Road: no way into the yard here."); return; }
            _gameDoorOwner = Me;
            Register(_gameDoor, Me);
            var slots = Slots(out int total);
            var others = new List<Slot>();
            foreach (var sl in slots) if (sl.Owner != Me) others.Add(sl);
            int copies = Mathf.Max(0, total - 1);
            var spot = new Bounds(_gameDoor.transform.position + new Vector3(0f, 1.2f, 0f), new Vector3(1.5f, 2.4f, 0f));
            Sign(spot, NameOf(slots, Me), null);
            var decor = WarpDecor(_gameDoor, null);
            Plugin.Log.LogInfo($"Road: way into our yard at {_gameDoor.transform.position.x:0.0}; {copies} warp(s) to the others' yards.");
            if (copies > 0) BuildWarps(spot, decor, others, copies, DoorKind.Road);
        }

        /// <summary>Warp points (a copy of the game's door with its warp circle) in a row next to <paramref name="next"/>.</summary>
        private static void BuildWarps(Bounds next, List<GameObject> decor, List<Slot> others, int copies, DoorKind kind)
        {
            MapEnds(out float min, out float max);
            float doorX = _gameDoor.transform.position.x;
            // Towards the middle of the map first.
            float mid = (min < float.MaxValue && max > float.MinValue) ? (min + max) / 2f : doorX - 1f;
            float dir = mid >= doorX ? 1f : -1f;
            float first = dir > 0 ? next.max.x + 3f : next.min.x - 3f;
            float firstOther = dir > 0 ? next.min.x - 3f : next.max.x + 3f;
            int a = 0, b = 0;
            for (int i = 0; i < copies; i++)
            {
                var sl = i < others.Count ? others[i] : null;
                float x = first + dir * WarpSpacing * a;
                bool roomHere = dir > 0 ? x < max - EdgeMargin || max == float.MinValue : x > min + EdgeMargin || min == float.MaxValue;
                if (!roomHere) { x = firstOther - dir * WarpSpacing * b; b++; } else a++;
                var door = AddDoor(sl, new Vector3(x - doorX, GroundShift(x), 0f), decor, kind);
                if (door == null) continue;
                var at = new Bounds(door.transform.position + new Vector3(0f, 1.2f, 0f), new Vector3(1.5f, 2.4f, 0f));
                Sign(at, sl != null ? sl.Name : Lang.T("ว่าง", "Empty"), door.transform);
            }
        }

        /// <summary>
        /// How much higher (or lower) the ground is at <paramref name="x"/> than under the game's door: copies sit on the
        /// ground where they are, not sunk into a rise of the yard.
        /// </summary>
        private static float GroundShift(float x)
        {
            var at = _gameDoor.spawner != null ? _gameDoor.spawner.transform.position : _gameDoor.transform.position;
            float? here = GroundY(at.x, at.y), there = GroundY(x, at.y);
            return here.HasValue && there.HasValue ? there.Value - here.Value : 0f;
        }

        private static float? GroundY(float x, float nearY)
        {
            float? best = null;
            foreach (var hit in Physics2D.RaycastAll(new Vector2(x, nearY + 6f), Vector2.down, 14f, 1 << 8))
            {
                if (hit.collider == null || hit.collider.isTrigger) continue;
                var t = hit.collider.transform;
                if ((_houseRoot != null && t.IsChildOf(_houseRoot)) || t.root.name.StartsWith("SanthaiCoop")) continue; // the house itself, not ground
                if (!best.HasValue || Mathf.Abs(hit.point.y - nearY) < Mathf.Abs(best.Value - nearY)) best = hit.point.y;
            }
            return best;
        }

        /// <summary>The map's other ways out, left and right (houses and warps stay clear of them).</summary>
        private static void MapEnds(out float min, out float max)
        {
            min = float.MaxValue; max = float.MinValue;
            foreach (var t in Object.FindObjectsOfType<TeleportOnPress>())
            {
                if (t == _gameDoor || t.GetComponent<HouseDoor>() != null || string.IsNullOrEmpty(t.EnterScene)) continue;
                min = Mathf.Min(min, t.transform.position.x); max = Mathf.Max(max, t.transform.position.x);
            }
        }

        // ------------------------------------------------------------------ copies

        internal enum DoorKind { House, Portal, Road, Field }

        private static string PairKey(ulong a, ulong b) =>
            b == 0 ? "coopwarp_none" : "coopwarp_" + System.Math.Min(a, b) + "_" + System.Math.Max(a, b);

        private static void Register(TeleportOnPress door, ulong owner) =>
            _doors[door] = new DoorInfo
            {
                Owner = owner, Key = door.EnterSceneKey,
                Spawn = door.spawner != null ? door.spawner.transform.position : door.transform.position,
            };

        /// <summary>A working copy of the game's door (with its own spawn point and warp circle), owned by <paramref name="sl"/>.</summary>
        private static TeleportOnPress AddDoor(Slot sl, Vector3 offset, List<GameObject> decor, DoorKind kind)
        {
            var door = Door(_gameDoor, _gameDoor.transform.position + offset, offset);
            if (door == null) return null;
            var tag = door.gameObject.AddComponent<HouseDoor>();
            tag.Owner = sl != null ? sl.Owner : 0;
            tag.Kind = kind;
            if (kind == DoorKind.Portal)
            {
                // Yard to yard, in pairs: our warp to X and X's warp to us share one key, so going through one you come
                // out of the other (the game puts you at the door that leads back where you came from).
                door.EnterScene = Yard;
                door.EnterSceneKey = PairKey(_gameDoorOwner, tag.Owner);
            }
            else if (kind == DoorKind.Field)
            {
                // Field to field, in pairs too: out of their warp back to this field.
                door.EnterScene = Field;
                door.EnterSceneKey = "coopfield_" + System.Math.Min(HomeMaps.Owner, tag.Owner) + "_" + System.Math.Max(HomeMaps.Owner, tag.Owner);
            }
            Register(door, tag.Owner);
            _made.Add(door.gameObject);
            foreach (var d in decor)
            {
                if (d == null) continue;
                var c = Picture(d, d.transform.position + offset);
                c.name = d.name + " (SanthaiCoop)";
                _made.Add(c);
            }
            return door;
        }

        /// <summary>
        /// The house the door belongs to: the smallest object above the door whose pictures are house-sized
        /// (wide enough, but not the whole map).
        /// </summary>
        private static GameObject HouseRoot(Transform door, out Bounds bounds)
        {
            bounds = new Bounds(door.position, new Vector3(4f, 4f, 0f));
            for (var t = door.parent; t != null; t = t.parent)
            {
                if (!Measure(t, out var b)) continue;
                if (b.size.x > 25f) break;            // the whole map: too far up
                if (b.size.x >= 3.5f && b.size.y >= 2.5f) { bounds = b; return t.gameObject; }
            }
            return null;
        }

        private static bool Measure(Transform t, out Bounds b)
        {
            b = new Bounds();
            bool any = false;
            foreach (var sr in t.GetComponentsInChildren<SpriteRenderer>(true))
            {
                if (sr.sprite == null || !sr.gameObject.activeInHierarchy || !sr.enabled) continue;
                if (!any) { b = sr.bounds; any = true; } else b.Encapsulate(sr.bounds);
            }
            return any;
        }

        /// <summary>
        /// The game's warp circle at a door: small, flat things drawn on the ground right where you appear, that are not
        /// part of the house (they sit in the map next to the door).
        /// </summary>
        private static List<GameObject> WarpDecor(TeleportOnPress door, Transform house)
        {
            var list = new List<GameObject>();
            Vector3 p = door.spawner != null ? door.spawner.transform.position : door.transform.position;
            var player = Santhai.playerManager != null && Santhai.playerManager.Player != null ? Santhai.playerManager.Player.transform.root : null;
            var sb = new StringBuilder($"Warp circle near the door at {p.x:0.0},{p.y:0.0}:");
            foreach (var r in Object.FindObjectsOfType<Renderer>())
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                var t = r.transform;
                if ((house != null && t.IsChildOf(house)) || t.IsChildOf(door.transform) || (player != null && t.IsChildOf(player))) continue;
                if (t.root.name.StartsWith("Coop_") || t.root.name.StartsWith("SanthaiCoop") || t.GetComponentInParent<CharacterSystem>() != null) continue;
                var bnd = r.bounds;
                if (bnd.size.x > 4f || bnd.size.y > 1.6f) continue;
                if (Mathf.Abs(bnd.center.x - p.x) > 1.6f || Mathf.Abs(bnd.center.y - p.y) > 1.2f) continue;
                if (r is SpriteRenderer sr && sr.sprite == null) continue;
                // The whole little group it belongs to (the circle can be a few effects together).
                var g = t;
                while (g.parent != null && (Small(g.parent, house, door.transform) || Effect(g.parent, house, door.transform))) g = g.parent;
                if (!list.Contains(g.gameObject)) list.Add(g.gameObject);
            }
            var near = new Bounds(new Vector3(p.x, p.y, 0f), new Vector3(3.2f, 2.4f, 1000f));
            foreach (var mb in Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (mb == null || !IsLighting(mb.GetType())) continue;
                var t = mb.transform;
                if ((house != null && t.IsChildOf(house)) || t.IsChildOf(door.transform) || (player != null && t.IsChildOf(player))) continue;
                if (t.root.name.StartsWith("Coop_") || t.root.name.StartsWith("SanthaiCoop") || t.GetComponentInParent<CharacterSystem>() != null) continue;
                if (!near.Contains(new Vector3(t.position.x, t.position.y, 0f))) continue;
                var g = t;
                while (g.parent != null && !(house != null && house.IsChildOf(g.parent)) && !door.transform.IsChildOf(g.parent) && Within(g.parent, near)) g = g.parent;
                if (!list.Contains(g.gameObject)) list.Add(g.gameObject);
            }
            list.RemoveAll(a => list.Exists(b => b != a && a.transform.IsChildOf(b.transform)));
            foreach (var g in list) Describe(sb, g.transform, "   ");
            if (list.Count == 0) sb.Append(" (none found)");
            Plugin.Log.LogInfo(sb.ToString());
            return list;
        }

        /// <summary>A parent that is itself an effect (the warp ring particle around its sparkles), not the map or the house.</summary>
        private static bool Effect(Transform t, Transform house, Transform door)
        {
            if (t == null || (house != null && (t == house || house.IsChildOf(t))) || door.IsChildOf(t)) return false;
            return t.GetComponent<ParticleSystem>() != null;
        }

        /// <summary>A parent that is still just a small effect next to the door (not the map or the house).</summary>
        private static bool Small(Transform t, Transform house, Transform door)
        {
            if (t == null || (house != null && (t == house || house.IsChildOf(t))) || door.IsChildOf(t)) return false;
            bool any = false; var b = new Bounds();
            foreach (var r in t.GetComponentsInChildren<Renderer>(true))
            {
                if (!any) { b = r.bounds; any = true; } else b.Encapsulate(r.bounds);
            }
            return any && b.size.x <= 4f && b.size.y <= 2f;
        }

        /// <summary>The game's lights in and around the house (lit windows at night): copied with it.</summary>
        private static List<GameObject> HouseLights(Transform house, Bounds hb)
        {
            var list = new List<GameObject>();
            var area = hb; area.Expand(new Vector3(1f, 1f, 100f));
            foreach (var mb in Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (mb == null || !IsLighting(mb.GetType())) continue;
                var t = mb.transform;
                if (t.IsChildOf(house) || t.root.name.StartsWith("SanthaiCoop") || t.root.name.StartsWith("Coop_") || t.GetComponentInParent<CharacterSystem>() != null) continue;
                var pos = t.position;
                if (!area.Contains(new Vector3(pos.x, pos.y, area.center.z))) continue;
                // The whole group the light belongs to (the lit window picture, both house levels...), as long as it
                // stays around the house.
                var g = t;
                while (g.parent != null && g.parent != house && !house.IsChildOf(g.parent) && Within(g.parent, area)) g = g.parent;
                if (!list.Contains(g.gameObject)) list.Add(g.gameObject);
            }
            list.RemoveAll(a => list.Exists(b => b != a && a.transform.IsChildOf(b.transform)));
            var sb = new StringBuilder("House lights:");
            foreach (var g in list) Describe(sb, g.transform, "   ");
            if (list.Count == 0) sb.Append(" (none outside the house object)");
            Plugin.Log.LogInfo(sb.ToString());
            return list;
        }

        /// <summary>Everything under <paramref name="t"/> stands inside <paramref name="area"/>.</summary>
        private static bool Within(Transform t, Bounds area)
        {
            foreach (var c in t.GetComponentsInChildren<Transform>(true))
                if (!area.Contains(new Vector3(c.position.x, c.position.y, area.center.z))) return false;
            return true;
        }

        private static void Describe(StringBuilder sb, Transform t, string depth)
        {
            var names = new List<string>();
            foreach (var c in t.GetComponents<Component>()) if (!(c is Transform)) names.Add(c.GetType().Name);
            sb.Append($"\n{depth}'{PlayerSync.PathOf(t, t.root)}'{(t.gameObject.activeSelf ? "" : " (off)")} at {t.position.x:0.0},{t.position.y:0.0}: {string.Join(" ", names.ToArray())}");
            if (depth.Length < 9) foreach (Transform c in t) Describe(sb, c, depth + "  ");
        }

        /// <summary>
        /// A copy as a picture only. Made switched off (so none of its scripts ever start or end), every game script and
        /// collider removed, then switched on: it can't save, count, block or be used.
        /// </summary>
        private static GameObject Picture(GameObject src, Vector3 at)
        {
            var staging = new GameObject("SanthaiCoop.Staging");
            staging.SetActive(false);
            try
            {
                var copy = Object.Instantiate(src, staging.transform, false);
                Strip(copy);
                copy.transform.SetParent(src.transform.parent, false);
                copy.transform.SetPositionAndRotation(at, src.transform.rotation);
                copy.transform.localScale = src.transform.localScale;
                copy.SetActive(true);
                // Effects (the warp circle) are started by the map on load: start the copy's ourselves.
                foreach (var ps in copy.GetComponentsInChildren<ParticleSystem>(true)) { ps.Clear(true); ps.Play(true); }
                AddMirror(src.transform, copy.transform);
                return copy;
            }
            finally { Object.Destroy(staging); }
        }

        /// <summary>A working door: a copy of the game's door object, with a copy of its spawn point of its own.</summary>
        private static TeleportOnPress Door(TeleportOnPress gameDoor, Vector3 at, Vector3 offset)
        {
            var staging = new GameObject("SanthaiCoop.Staging");
            staging.SetActive(false);
            try
            {
                var go = Object.Instantiate(gameDoor.gameObject, staging.transform, false);
                var door = go.GetComponent<TeleportOnPress>();
                if (door == null) { Object.Destroy(go); return null; }
                // The spawn point is a child of the door (copied along with it); otherwise copy it separately.
                if (gameDoor.spawner != null && gameDoor.spawner.transform.IsChildOf(gameDoor.transform))
                    door.spawner = go.transform.Find(PlayerSync.PathOf(gameDoor.spawner.transform, gameDoor.transform))?.GetComponent<PlayerSpawner>();
                else door.spawner = null;
                if (door.spawner == null && gameDoor.spawner != null)
                {
                    var spGo = Object.Instantiate(gameDoor.spawner.gameObject, staging.transform, false);
                    spGo.transform.SetParent(gameDoor.spawner.transform.parent, false);
                    spGo.transform.SetPositionAndRotation(gameDoor.spawner.transform.position + offset, gameDoor.spawner.transform.rotation);
                    spGo.name = gameDoor.spawner.name + " (SanthaiCoop)";
                    spGo.SetActive(true);
                    door.spawner = spGo.GetComponent<PlayerSpawner>();
                    _made.Add(spGo);
                }
                if (door.spawner == null) door.spawner = gameDoor.spawner;
                go.transform.SetParent(gameDoor.transform.parent, false);
                go.transform.SetPositionAndRotation(at, gameDoor.transform.rotation);
                go.transform.localScale = gameDoor.transform.localScale;
                go.name = gameDoor.name + " (SanthaiCoop)";
                go.SetActive(true);
                return door;
            }
            finally { Object.Destroy(staging); }
        }

        // ---- copies follow the original's look (night lights, house level, anything the game switches)

        private static readonly List<KeyValuePair<GameObject, GameObject>> _mirrorObjs = new List<KeyValuePair<GameObject, GameObject>>();
        private static readonly List<KeyValuePair<SpriteRenderer, SpriteRenderer>> _mirrorSprites = new List<KeyValuePair<SpriteRenderer, SpriteRenderer>>();
        private static readonly List<KeyValuePair<Behaviour, Behaviour>> _mirrorLights = new List<KeyValuePair<Behaviour, Behaviour>>();
        private static float _nextMirror;

        private static void AddMirror(Transform s, Transform d)
        {
            if (s == null || d == null) return;
            _mirrorObjs.Add(new KeyValuePair<GameObject, GameObject>(s.gameObject, d.gameObject));
            if (_groupMap != null) _groupMap[s.gameObject] = d.gameObject;
            var ss = s.GetComponent<SpriteRenderer>(); var ds = d.GetComponent<SpriteRenderer>();
            if (ss != null && ds != null) _mirrorSprites.Add(new KeyValuePair<SpriteRenderer, SpriteRenderer>(ss, ds));
            var sl = new List<Behaviour>(); var dl = new List<Behaviour>();
            foreach (var b in s.GetComponents<Behaviour>()) if (b is MonoBehaviour && IsLighting(b.GetType())) sl.Add(b);
            foreach (var b in d.GetComponents<Behaviour>()) if (b is MonoBehaviour && IsLighting(b.GetType())) dl.Add(b);
            for (int i = 0; i < sl.Count && i < dl.Count; i++)
                if (sl[i].GetType() == dl[i].GetType()) _mirrorLights.Add(new KeyValuePair<Behaviour, Behaviour>(sl[i], dl[i]));
            for (int i = 0; i < s.childCount && i < d.childCount; i++) AddMirror(s.GetChild(i), d.GetChild(i));
        }

        private static void MirrorTick()
        {
            if (_mirrorObjs.Count == 0 || Time.unscaledTime < _nextMirror) return;
            _nextMirror = Time.unscaledTime + 0.25f;
            for (int i = 0; i < _mirrorObjs.Count; i++) // on/off only: copies keep their own place
            {
                var kv = _mirrorObjs[i];
                if (kv.Key == null || kv.Value == null) continue;
                if (kv.Value.activeSelf != kv.Key.activeSelf) kv.Value.SetActive(kv.Key.activeSelf);
            }
            foreach (var kv in _mirrorSprites)
            {
                if (kv.Key == null || kv.Value == null) continue;
                if (kv.Value.enabled != kv.Key.enabled) kv.Value.enabled = kv.Key.enabled;
                if (kv.Value.sprite != kv.Key.sprite) kv.Value.sprite = kv.Key.sprite;
                if (kv.Value.color != kv.Key.color) kv.Value.color = kv.Key.color;
            }
            foreach (var kv in _mirrorLights)
                if (kv.Key != null && kv.Value != null && kv.Value.enabled != kv.Key.enabled) kv.Value.enabled = kv.Key.enabled;
            // Each copy shows its owner's house level (the game's switches look at whoever is playing).
            foreach (var g in _ownerGroups)
            {
                bool up = g.Key != 0 && HouseLevels.Upgraded(g.Key);
                foreach (var u in _upgradeds)
                {
                    if (u == null) continue;
                    if (u.EnableObjects != null) foreach (var o in u.EnableObjects) if (o != null && g.Value.TryGetValue(o, out var c) && c != null && c.activeSelf != up) c.SetActive(up);
                    if (u.DisableObjects != null) foreach (var o in u.DisableObjects) if (o != null && g.Value.TryGetValue(o, out var c) && c != null && c.activeSelf == up) c.SetActive(!up);
                }
            }
            // The game's upgrade sign on a house that isn't ours: not for us.
            if (_gameUpgradeSign != null) { bool mine = _gameDoorOwner == Me; if (_gameUpgradeSign.enabled != mine) _gameUpgradeSign.enabled = mine; }
        }

        /// <summary>
        /// Where a copy stands, a wide strip of ground in front may be drawn over the house's lower part (the yard is
        /// laid out for the game's one house). Draw the copy over such strips.
        /// </summary>
        private static (int layer, int by)? OverGround(GameObject copy)
        {
            var sg = copy.GetComponent<UnityEngine.Rendering.SortingGroup>();
            if (sg == null || !Measure(copy.transform, out var b)) return null;
            int startOrder = sg.sortingOrder;
            int myLayer = SortingLayer.GetLayerValueFromID(sg.sortingLayerID), layerId = sg.sortingLayerID, order = sg.sortingOrder;
            float bandTop = b.min.y + b.size.y * 0.35f;
            var names = new List<string>();
            foreach (var r in Object.FindObjectsOfType<SpriteRenderer>())
            {
                if (r == null || !r.enabled || r.sprite == null || r.transform.IsChildOf(copy.transform)) continue;
                var t = r.transform;
                if ((_houseRoot != null && t.IsChildOf(_houseRoot)) || t.root.name.StartsWith("SanthaiCoop") || t.root.name.StartsWith("Coop_") || t.GetComponentInParent<CharacterSystem>() != null) continue;
                var rb = r.bounds;
                if (rb.size.x < 3f || rb.max.y > b.center.y || rb.max.y < b.min.y || rb.min.y > bandTop) continue; // a wide, low strip
                if (rb.max.x < b.min.x || rb.min.x > b.max.x) continue;
                var rg = r.GetComponentInParent<UnityEngine.Rendering.SortingGroup>();
                int rLayerId = rg != null ? rg.sortingLayerID : r.sortingLayerID;
                int rOrder = rg != null ? rg.sortingOrder : r.sortingOrder;
                int rLayer = SortingLayer.GetLayerValueFromID(rLayerId);
                if (rLayer < myLayer || (rLayer == myLayer && rOrder < order)) continue; // already behind the house
                if (rLayer > myLayer) { myLayer = rLayer; layerId = rLayerId; order = rOrder + 1; }
                else order = Mathf.Max(order, rOrder + 1);
                names.Add(r.name);
            }
            if (names.Count == 0) return null;
            sg.sortingLayerID = layerId;
            sg.sortingOrder = order;
            Plugin.Log.LogInfo($"Yard: house copy drawn over the ground strip(s) {string.Join(", ", names.ToArray())} ({SortingLayer.IDToName(layerId)}/{order}).");
            return (layerId, order - startOrder);
        }

        /// <summary>Debug: everything drawn around the house and the door (what lights the windows at night).</summary>
        internal static string DumpLights()
        {
            TeleportOnPress door = _gameDoor;
            if (door == null)
                foreach (var t in Object.FindObjectsOfType<TeleportOnPress>())
                    if (t.EnterWay != EnterTypeWay.Exit && (t.EnterScene == "myhouse" || t.EnterScene == "myhousebuild")) { door = t; break; }
            if (door == null) return Lang.T("ไม่เจอประตูบ้านใน map นี้", "No house door in this map");
            var house = HouseRoot(door.transform, out Bounds hb);
            var area = hb; area.Expand(new Vector3(4f, 3f, 1000f));
            var tm = Santhai.timer;
            var sb = new StringBuilder($"Lights dump in {SceneManager.GetActiveScene().name} ({HomeMaps.Current}), time {(tm != null && tm.WorldDate != null ? tm.WorldDate.deltaHour.ToString("0.0") : "-")}h, house '{(house != null ? PlayerSync.PathOf(house.transform, null) : "-")}':");
            var inArea = new HashSet<GameObject>();
            foreach (var t in Object.FindObjectsOfType<Transform>(true))
            {
                if (t == null || t.root.name.StartsWith("Coop_") || t.GetComponentInParent<CharacterSystem>() != null) continue;
                if (!area.Contains(new Vector3(t.position.x, t.position.y, area.center.z))) continue;
                var comps = t.GetComponents<Component>();
                if (comps.Length <= 1 && t.childCount > 0) continue;
                inArea.Add(t.gameObject);
                var names = new List<string>();
                foreach (var c in comps)
                {
                    if (c == null || c is Transform) continue;
                    string n = c.GetType().Name;
                    if (c is Behaviour bh && !bh.enabled) n += "(disabled)";
                    if (c is SpriteRenderer sr)
                        n += $"[{(sr.sprite != null ? sr.sprite.name : "-")} c{ColorUtility.ToHtmlStringRGBA(sr.color)} {SortingLayer.IDToName(sr.sortingLayerID)}/{sr.sortingOrder} mat {(sr.sharedMaterial != null ? sr.sharedMaterial.name + ":" + sr.sharedMaterial.shader.name : "-")}{(sr.enabled ? "" : " off")}]";
                    else if (c is Renderer r)
                        n += $"[{SortingLayer.IDToName(r.sortingLayerID)}/{r.sortingOrder} mat {(r.sharedMaterial != null ? r.sharedMaterial.name : "-")}{(r.enabled ? "" : " off")}]";
                    names.Add(n);
                }
                sb.Append($"\n  '{PlayerSync.PathOf(t, null)}' L{t.gameObject.layer}{(t.gameObject.activeInHierarchy ? "" : t.gameObject.activeSelf ? " (parent off)" : " (off)")} at {t.position.x:0.0},{t.position.y:0.0}: {string.Join(" ", names.ToArray())}");
            }
            // Who switches them: game scripts holding references to anything there.
            sb.Append("\n Scripts pointing at them:");
            foreach (var mb in Object.FindObjectsOfType<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                var ty = mb.GetType();
                if (ty.Namespace != null && (ty.Namespace.StartsWith("UnityEngine") || ty.Namespace.StartsWith("SanthaiCoop") || ty.Namespace.StartsWith("TMPro"))) continue;
                foreach (var f in AccessTools.GetDeclaredFields(ty))
                {
                    if (f.IsStatic) continue;
                    object v; try { v = f.GetValue(mb); } catch { continue; }
                    var hits = new List<string>();
                    void Check(object o)
                    {
                        GameObject g = null;
                        if (o is GameObject go && go != null) g = go;
                        else if (o is Component cc && cc != null) g = cc.gameObject;
                        if (g != null && inArea.Contains(g)) hits.Add(g.name);
                    }
                    try
                    {
                        if (v is System.Collections.IEnumerable en && !(v is string)) { foreach (var o in en) Check(o); }
                        else Check(v);
                    }
                    catch { continue; }
                    if (hits.Count > 0)
                        sb.Append($"\n  {ty.Name} on '{PlayerSync.PathOf(mb.transform, null)}'{(mb.isActiveAndEnabled ? "" : " (off)")} .{f.Name} -> {string.Join(", ", hits.ToArray())}");
                }
            }
            Plugin.Log.LogInfo(sb.ToString());
            return Lang.T($"บันทึกลง log แล้ว ({inArea.Count} ชิ้น)", $"Written to the log ({inArea.Count} items)");
        }

        /// <summary>The game's 2D lighting (Smart Lighting 2D: Light2D, LightSprite2D, DayLightCollider2D...).</summary>
        private static bool IsLighting(System.Type t)
        {
            for (var x = t; x != null && x != typeof(MonoBehaviour); x = x.BaseType)
                if (x.Name.Contains("Light")) return true;
            return false;
        }

        private static void Strip(GameObject go)
        {
            // Several passes: a component can't go while another one on the object needs it.
            for (int pass = 0; pass < 4; pass++)
            {
                bool any = false;
                foreach (var c in go.GetComponentsInChildren<Component>(true))
                {
                    if (c == null || c is Transform || c is SpriteRenderer || c is SpriteMask || c is MeshRenderer || c is MeshFilter ||
                        c is Animator || c.GetType().Name.StartsWith("ParticleSystem") || c is UnityEngine.Rendering.SortingGroup) continue;
                    if (c is Behaviour b && b.GetType().Namespace != null && b.GetType().Namespace.StartsWith("UnityEngine") && !(c is Collider2D)) continue; // lights etc.
                    if (c is MonoBehaviour && IsLighting(c.GetType())) continue; // the game's 2D lighting: lit windows, night glow
                    try { Object.DestroyImmediate(c); any = true; } catch { }
                }
                if (!any) break;
            }
        }

        /// <summary>The owner's name above a house / warp point, in the game's font.</summary>
        private static void Sign(Bounds over, string text, Transform parent)
        {
            if (string.IsNullOrEmpty(text) || CoopUI.GameFont == null) return;
            int order = 0, layer = 0;
            foreach (var sr in Object.FindObjectsOfType<SpriteRenderer>())
                if (over.Intersects(sr.bounds) && sr.sortingOrder >= order) { order = sr.sortingOrder; layer = sr.sortingLayerID; }
            var root = new GameObject("SanthaiCoop.HouseSign");
            if (parent != null) root.transform.SetParent(parent, true);
            root.transform.position = new Vector3(over.center.x, over.max.y + 0.5f, over.center.z);
            for (int k = 0; k < 2; k++)
            {
                var go = new GameObject(k == 0 ? "Shadow" : "Text");
                go.transform.SetParent(root.transform, false);
                go.transform.localPosition = k == 0 ? new Vector3(0.04f, -0.04f, 0f) : Vector3.zero;
                var tm = go.AddComponent<TextMesh>();
                tm.font = CoopUI.GameFont;
                tm.text = text;
                tm.fontSize = 64;
                tm.characterSize = 0.06f;
                tm.anchor = TextAnchor.LowerCenter;
                tm.alignment = TextAlignment.Center;
                tm.color = k == 0 ? new Color(0f, 0f, 0f, 0.8f) : new Color(1f, 0.93f, 0.6f);
                var mr = go.GetComponent<MeshRenderer>();
                mr.material = CoopUI.GameFont.material;
                mr.sortingLayerID = layer;
                mr.sortingOrder = order + 1 + k;
            }
            _made.Add(root);
        }

        private static void DumpDoors()
        {
            var sb = new StringBuilder("Yard doors:");
            foreach (var t in Object.FindObjectsOfType<TeleportOnPress>())
                sb.Append($"\n   '{t.name}' at {t.transform.position.x:0.0},{t.transform.position.y:0.0} -> {t.EnterScene} [{t.EnterSceneKey}] ({t.EnterWay})");
            Plugin.Log.LogInfo(sb.ToString());
        }

        // ------------------------------------------------------------------ arriving

        /// <summary>
        /// The game puts us at the first door that leads back where we came from, and all copies lead to the same place
        /// with the same key: only the door we come out of keeps the real key (the others get it back when used).
        /// Also remembers where we should stand, in case the game placed us before the copies existed.
        /// </summary>
        private static void ChooseArrivalDoor()
        {
            if (_gameDoor == null) return;
            // Only doors sharing the game door's key compete (houses, road warps); yard-to-yard warps have keys of their own.
            string shared = _doors.TryGetValue(_gameDoor, out var gi) ? gi.Key : _gameDoor.EnterSceneKey;
            TeleportOnPress arrival = null;
            if (_arriveAt != 0)
                foreach (var kv in _doors) if (kv.Key != null && kv.Value.Owner == _arriveAt && kv.Key != _gameDoor && kv.Value.Key == shared) { arrival = kv.Key; break; }
            var keeps = arrival != null ? arrival : _gameDoor;
            foreach (var kv in _doors)
                if (kv.Key != null && kv.Value.Key == shared) kv.Key.EnterSceneKey = kv.Key == keeps ? kv.Value.Key : kv.Value.Key + "#coop";
            if (arrival != null)
            {
                _standAt = _doors[arrival].Spawn;
                Plugin.Log.LogInfo($"Coming out at {S.NameOf(new CSteamID(_arriveAt))}'s door.");
            }
            else if (_arriveEdge)
            {
                // From another yard: in from the road side, like walking in.
                foreach (var t in Object.FindObjectsOfType<TeleportOnPress>())
                    if (t.EnterScene == Road && t.EnterWay != EnterTypeWay.Exit && t.spawner != null) { _standAt = t.spawner.transform.position; break; }
                Plugin.Log.LogInfo("Arriving from the road side.");
            }
        }

        private static void MovePlayer(PlayerCharacter p, Vector3 at)
        {
            var t = p.transform.parent != null ? p.transform.parent : p.transform;
            var to = new Vector3(at.x, at.y, t.position.z);
            t.position = to;
            var rb = p.GetComponent<Rigidbody2D>();
            if (rb != null) { rb.position = to; rb.velocity = Vector2.zero; }
            Plugin.Log.LogInfo($"Moved to the right door ({at.x:0.0},{at.y:0.0}).");
        }

        // ------------------------------------------------------------------ using the doors

        /// <summary>False = this door does nothing (an empty slot).</summary>
        private static bool BeforeDoor(TeleportOnPress door)
        {
            if (door == null || !CoopFlow.InSharedSession) return true;
            if (_doors.TryGetValue(door, out var info)) door.EnterSceneKey = info.Key; // its real key back
            var tag = door.GetComponent<HouseDoor>();
            if (tag == null)
            {
                if (door == _gameDoor) HomeMaps.SetNextOwner(_gameDoorOwner); // the game's own door: whoever it belongs to
                return true;
            }
            if (tag.Owner == 0) { CoopChat.Instance?.System(Lang.T("ยังไม่มีเจ้าของ", "No owner yet")); return false; }
            HomeMaps.SetNextOwner(tag.Owner);
            switch (tag.Kind)
            {
                case DoorKind.Portal:
                    // Yard to yard: out of their warp back to us, in their yard.
                    Plugin.Log.LogInfo($"Warp to {S.NameOf(new CSteamID(tag.Owner))}'s yard ({door.EnterSceneKey}).");
                    break;
                case DoorKind.Road:
                    Plugin.Log.LogInfo($"Road warp to {S.NameOf(new CSteamID(tag.Owner))}'s yard.");
                    break;
                case DoorKind.Field:
                    Plugin.Log.LogInfo($"Warp to {S.NameOf(new CSteamID(tag.Owner))}'s field ({door.EnterSceneKey}).");
                    break;
            }
            return true;
        }

        /// <summary>
        /// A map change starts (before <see cref="HomeMaps"/> moves on): which door do we come out of next?
        ///  - out of a house into a yard of houses side by side: that house's door;
        ///  - from a yard onto the road (far apart): the warp of the yard we left.
        /// </summary>
        private static void BeforeSceneChange(string enter)
        {
            string from = SceneManager.GetActiveScene().name;
            bool near = HomeMaps.HouseNear;
            if (near && enter == Yard && HomeMaps.IsHouseScene(from)) _arriveAt = HomeMaps.Owner;
            else if (!near && enter == Road && from == Yard) _arriveAt = HomeMaps.Owner == Me ? 0 : HomeMaps.Owner;
            if (_arriveAt != 0) Plugin.Log.LogInfo($"Next: out of {S.NameOf(new CSteamID(_arriveAt))}'s door.");
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.Teleporting))]
            private static bool BeforeTeleporting(TeleportOnPress teleport)
            {
                try { return BeforeDoor(teleport); } catch (System.Exception e) { Plugin.Log.LogWarning($"House door: {e.Message}"); return true; }
            }

            [HarmonyPrefix, HarmonyPriority(Priority.First), HarmonyPatch(typeof(SceneLoader), nameof(SceneLoader.ChangeScene))]
            private static void BeforeChangeScene(string enterScene)
            {
                try { BeforeSceneChange(enterScene); } catch (System.Exception e) { Plugin.Log.LogWarning($"House arrival: {e.Message}"); }
            }
        }
    }

    /// <summary>A copied house door / warp point: whose it is (0 = nobody yet) and what it does.</summary>
    internal class HouseDoor : MonoBehaviour
    {
        public ulong Owner;
        public HouseYard.DoorKind Kind;
    }
}
