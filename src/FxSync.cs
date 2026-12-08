using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SanthaiCoop
{
    /// <summary>
    /// Effects the other players should see too:
    ///  - Hits on shared monsters (any weapon: melee, gun, bow, skill): the map's controller tells everyone in the map
    ///    each hit its monsters take; whoever didn't make that hit shows the damage number, hit flash, blood and sound
    ///    on their copy (the hitter already saw it on their own screen).
    ///  - Level up: the glow around a player who just levelled up, on everyone's screen.
    ///  - Weapon swings (the trail of the blade) and shots (muzzle flash, shell, the flying bullet / arrow): the
    ///    shooter's real ones are sent (bullet position, speed, how far it goes), and everyone else sees a harmless
    ///    copy fly from that player's avatar. Damage still only comes from the shooter's own game.
    ///  - Magic bolts and skills: the same effect object the caster's game made (where, which way, buff on the body),
    ///    shown with every game script on it switched off: it only looks, it never hits, heals, buys or gives.
    /// </summary>
    internal static class FxSync
    {
        private const byte FxLevelUp = 0, FxSwing = 1, FxShot = 2, FxMagic = 3, FxSkill = 4;

        private static CoopSession S => CoopSession.Instance;

        // ------------------------------------------------------------------ monster hits

        internal static void SendMonsterHit(int netId, float damage, bool crit, ulong hitter, bool shown = true)
        {
            var s = S;
            if (s == null || s.Peers.Count == 0) return;
            using var w = Protocol.BeginOwned(MsgType.MonsterFx, s.Me.m_SteamID, out var ms);
            w.Write(HomeMaps.Current);
            w.Write(netId);
            w.Write(Mathf.Max(0, Mathf.RoundToInt(damage)));
            w.Write(crit);
            w.Write(hitter);
            w.Write(shown);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
        }

        /// <summary>Follower: the controller's monster took a hit (scene already read).</summary>
        internal static void ReadMonsterHit(BinaryReader r, System.Func<int, NPCCharacter> copyOf)
        {
            int netId = r.ReadInt32();
            int damage = r.ReadInt32();
            bool crit = r.ReadBoolean();
            ulong hitter = r.ReadUInt64();
            bool shown = r.BaseStream.Position < r.BaseStream.Length ? r.ReadBoolean() : true;
            if (S == null || hitter == S.Me.m_SteamID) return; // our own hit: the game already showed it here
            if (!shown) return; // the game showed nothing for it there (a helper's small hit): nor here
            var npc = copyOf(netId);
            if (npc != null) PlayHit(npc, damage, crit);
        }

        private static void PlayHit(NPCCharacter n, int damage, bool crit)
        {
            try
            {
                DamageManager d = n;
                var pos = n.transform.position;
                if (Santhai.emotion != null && damage > 0 && Santhai.HasFX)
                {
                    if (crit) Santhai.emotion.SpawnCriticalDamageText(damage.ToString(), pos + d.FXOffset, 1, d.BloodColorSet, d.BloodType, d.HasBlood);
                    else Santhai.emotion.SpawnDamageText(damage.ToString(), pos + d.FXOffset, n.gameObject, Color.white, d.BloodColorSet, d.BloodType, d.HasBlood);
                }
                if (d.HasFaceBlood && n.gameObject.activeInHierarchy)
                    Santhai.AddFaceBlood(n.transform, new BloodType(d.BloodColorSet, d.IsBlood, 10f), 3f);
                if (d.FXHit != null)
                {
                    var fx = Object.Instantiate(d.FXHit, pos + d.FXOffset, d.FXHit.transform.rotation);
                    Object.Destroy(fx, 1f);
                    fx.SendMessageUpwards("ApplyColor", d.BloodColorSet, SendMessageOptions.DontRequireReceiver);
                }
                if (d.HitedSound != null && d.HitedSound.Length != 0)
                {
                    var clip = d.HitedSound[Random.Range(0, d.HitedSound.Length)];
                    if (clip != null) Santhai.Play3DSound(clip, pos, Santhai.SFXVolume);
                }
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Hit effect: {e.Message}"); }
        }

        // ------------------------------------------------------------------ player effects

        private static void SendPlayerFx(byte kind)
        {
            var s = S;
            if (s == null || !s.InLobby || s.Peers.Count == 0 || !CoopFlow.InSharedWorld) return;
            using var w = Protocol.BeginOwned(MsgType.PlayerFx, s.Me.m_SteamID, out var ms);
            w.Write(kind);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            if (kind == FxLevelUp) Plugin.Log.LogInfo("Level up: shown to the other players too.");
        }

        private static bool CanSend =>
            S != null && S.InLobby && S.Peers.Count > 0 && CoopFlow.InSharedWorld && !Santhai.IsLoadingScene;

        private static PlayerCharacter LocalPlayer => Santhai.playerManager != null ? Santhai.playerManager.Player : null;

        // ---- swings

        private static readonly AccessTools.FieldRef<WeaponSpriteInfo, bool> SwingArmed =
            AccessTools.FieldRefAccess<WeaponSpriteInfo, bool>("startSwing");

        /// <summary>Our blade just swung: send the arc it drew (relative to us).</summary>
        private static void SendSwing(WeaponSpriteInfo wsi)
        {
            var p = LocalPlayer;
            if (!CanSend || p == null || wsi == null || wsi.LineCurve == null || wsi.LineCurve.Line == null) return;
            var line = wsi.LineCurve.Line;
            int n = Mathf.Min(line.positionCount, 32);
            if (n < 2) return;
            var s = S;
            using var w = Protocol.BeginOwned(MsgType.PlayerFx, s.Me.m_SteamID, out var ms);
            w.Write(FxSwing);
            w.Write((byte)n);
            var at = p.transform.position;
            for (int i = 0; i < n; i++)
            {
                var q = line.transform.TransformPoint(line.GetPosition(i)) - at;
                w.Write(q.x); w.Write(q.y);
            }
            w.Write(wsi.TrailFX != null ? wsi.TrailFX.time : 0.1f);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: false);
        }

        private static void ShowSwing(GameObject root, BinaryReader r)
        {
            int n = r.ReadByte();
            var pts = new Vector3[n];
            var at = root.transform.position;
            for (int i = 0; i < n; i++) pts[i] = at + new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
            float time = Mathf.Clamp(r.ReadSingle(), 0.05f, 0.5f);
            if (time < 0.08f) time = 0.1f;
            // The game's own blade trail (look, material, width), drawn along the same arc.
            var mine = LocalPlayer != null ? LocalPlayer.GetComponentInChildren<WeaponSpriteInfo>(true) : null;
            if (mine == null || mine.TrailFX == null) return;
            var go = Object.Instantiate(mine.TrailFX.gameObject, pts[0], Quaternion.identity);
            go.SetActive(true);
            var tr = go.GetComponent<TrailRenderer>();
            if (tr == null) { Object.Destroy(go); return; }
            tr.Clear();
            tr.emitting = false;
            tr.time = time;
            tr.AddPositions(pts);
            go.transform.position = pts[n - 1];
            Object.Destroy(go, time + 0.2f);
        }

        // ---- magic bolt

        private static bool _inMagic;

        private static void SendMagic(GameObject target, Vector3 offset)
        {
            var s = S;
            if (!CanSend || target == null) return;
            using var w = Protocol.BeginOwned(MsgType.PlayerFx, s.Me.m_SteamID, out var ms);
            w.Write(FxMagic);
            var t = target.transform.position;
            w.Write(t.x); w.Write(t.y); w.Write(offset.x); w.Write(offset.y);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: false);
        }

        private static void ShowMagic(GameObject root, BinaryReader r)
        {
            var t = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
            var off = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
            var me = LocalPlayer;
            if (me == null || me.MagicEffect == null) return;
            // The monster it went for, as it is on our screen.
            GameObject target = null;
            float best = 3f;
            foreach (var n in Object.FindObjectsOfType<NPCCharacter>())
            {
                if (n == null || !n.gameObject.activeInHierarchy) continue;
                float d = Vector2.Distance(n.transform.position, t);
                if (d < best) { best = d; target = n.gameObject; }
            }
            if (target == null) { target = new GameObject("SanthaiCoop.MagicTarget"); target.transform.position = t; Object.Destroy(target, 3f); }
            float face = Mathf.Sign(root.transform.localScale.x);
            var go = Object.Instantiate(me.MagicEffect.gameObject, root.transform.position + Vector3.up + new Vector3(-face * 2f, 0f, 0f), Quaternion.identity);
            var trail = go.GetComponent<MagicTrail>();
            if (trail != null) trail.ApplyTarget(target, off);
        }

        // ---- skills

        private static string _casting;
        private static readonly List<GameObject> _castObjs = new List<GameObject>();

        private static void SendSkill(string key, GameObject go)
        {
            var s = S;
            var p = LocalPlayer;
            if (!CanSend || p == null || go == null) return;
            bool onBody = go.transform.parent != null && go.transform.parent == p.transform;
            using var w = Protocol.BeginOwned(MsgType.PlayerFx, s.Me.m_SteamID, out var ms);
            w.Write(FxSkill);
            w.Write(key);
            w.Write(onBody);
            var rel = go.transform.position - p.transform.position;
            w.Write(rel.x); w.Write(rel.y);
            var sc = go.transform.localScale;
            w.Write(sc.x); w.Write(sc.y);
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: true);
            Plugin.Log.LogInfo($"Skill {key}: shown to the other players too.");
        }

        private static readonly HashSet<string> _noSkillLogged = new HashSet<string>();

        private static void ShowSkill(GameObject root, BinaryReader r)
        {
            string key = r.ReadString();
            bool onBody = r.ReadBoolean();
            var rel = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
            var sc = new Vector2(r.ReadSingle(), r.ReadSingle());
            var data = Santhai.gameData != null && Santhai.gameData.Skills != null ? Santhai.gameData.Skills.GetSkillData(key) : null;
            var prefab = data != null ? data.SkillObj : null;
            if (prefab == null) { if (_noSkillLogged.Add(key)) Plugin.Log.LogInfo($"A friend's skill '{key}': not known here, not shown."); return; }

            // Made switched off, so none of the skill's own scripts start (they would hit, heal, give items here).
            var staging = new GameObject("SanthaiCoop.SkillStaging");
            staging.SetActive(false);
            GameObject go;
            try
            {
                go = Object.Instantiate(prefab, staging.transform, false);
                go.name = prefab.name + " (friend)";
                var sb = go.GetComponent<SkillBase>();
                var start = sb != null ? sb.SoundStartUsing : null;
                float mult = sb != null ? sb.SoundUsingMult : 1f;
                foreach (var mb in go.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    string ns = mb.GetType().Namespace;
                    if (string.IsNullOrEmpty(ns)) mb.enabled = false; // the game's own scripts (no namespace); keep Unity's (lights, text)
                }
                foreach (var c in go.GetComponentsInChildren<Collider2D>(true)) c.enabled = false;
                foreach (var rb in go.GetComponentsInChildren<Rigidbody2D>(true)) rb.simulated = false;
                if (onBody)
                {
                    go.transform.SetParent(root.transform, false);
                    go.transform.localPosition = Vector3.zero;
                    go.transform.localRotation = Quaternion.identity;
                }
                else
                {
                    go.transform.SetParent(null, false);
                    SceneManager.MoveGameObjectToScene(go, SceneManager.GetActiveScene());
                    go.transform.position = root.transform.position + rel;
                }
                go.transform.localScale = new Vector3(sc.x, sc.y, go.transform.localScale.z);
                go.SetActive(true);
                if (start != null && start.Length != 0)
                {
                    var clip = start[Random.Range(0, start.Length)];
                    if (clip != null) Santhai.Play3DSound(clip, go.transform.position, Santhai.SFXVolume * mult);
                }
            }
            finally { Object.Destroy(staging); }
            float life = 3f;
            try { var v = data.GetSkillValues(); if (v != null && v.SkilledDuration > 0f) life = Mathf.Min(v.SkilledDuration, 60f); } catch { }
            Object.Destroy(go, life);
        }

        // ---- shots

        private class Shot { public GameObject Go; public string Item; public float Range; public int Frames; }
        private static readonly List<Shot> _shots = new List<Shot>();
        private static readonly HashSet<int> _before = new HashSet<int>();

        private static string ProjectileName(Projectile p) => p.ProjectileObject != null ? p.ProjectileObject.name + "(Clone)" : null;

        private static void BeforeThrow(CharacterSystem who, Projectile p)
        {
            _before.Clear();
            if (who != LocalPlayer || !CanSend) return;
            string name = ProjectileName(p);
            if (name == null) return;
            foreach (var rb in Object.FindObjectsOfType<Rigidbody2D>()) if (rb.name == name) _before.Add(rb.gameObject.GetInstanceID());
        }

        private static void AfterThrow(CharacterSystem who, Projectile p)
        {
            if (who != LocalPlayer || !CanSend) return;
            string name = ProjectileName(p);
            var eq = LocalPlayer.Inventory != null ? LocalPlayer.Inventory.GetPrimaryEquip() : null;
            string item = eq != null && eq.Collector != null && eq.Collector.Item != null ? eq.Collector.Item.ItemKey : "";
            float range = p.Target != null ? Vector2.Distance(LocalPlayer.transform.position, p.Target.transform.position) : 0f;
            bool any = false;
            if (name != null)
                foreach (var rb in Object.FindObjectsOfType<Rigidbody2D>())
                    if (rb.name == name && !_before.Contains(rb.gameObject.GetInstanceID()))
                    { LiveSync.TrackHelper(rb.gameObject, LiveSync.NameOf(rb.gameObject)); any = true; }
            // The muzzle flash; the arrow / bullet itself is live on their screens (its flight, where it sticks).
            SendShot(item, Vector3.zero, Vector2.zero, 0f, 0f, 0f, false);
            _before.Clear();
        }

        /// <summary>A frame after the shot the game's push has given the bullet its speed: send it.</summary>
        internal static void Tick()
        {
            for (int i = _shots.Count - 1; i >= 0; i--)
            {
                var sh = _shots[i];
                if (sh.Go == null) { _shots.RemoveAt(i); continue; }
                var rb = sh.Go.GetComponent<Rigidbody2D>();
                if (rb == null || (rb.velocity.sqrMagnitude < 0.01f && ++sh.Frames < 3)) continue;
                _shots.RemoveAt(i);
                var p = LocalPlayer;
                if (p == null) continue;
                var rel = sh.Go.transform.position - p.transform.position;
                SendShot(sh.Item, rel, rb.velocity, sh.Go.transform.eulerAngles.z, rb.gravityScale, sh.Range, true);
            }
        }

        private static void SendShot(string item, Vector3 rel, Vector2 vel, float rotZ, float gravity, float range, bool bullet)
        {
            var s = S;
            var p = LocalPlayer;
            if (s == null || p == null) return;
            using var w = Protocol.BeginOwned(MsgType.PlayerFx, s.Me.m_SteamID, out var ms);
            w.Write(FxShot);
            w.Write(item ?? "");
            w.Write(bullet);
            w.Write(rel.x); w.Write(rel.y);
            w.Write(vel.x); w.Write(vel.y);
            w.Write(rotZ); w.Write(gravity); w.Write(range);
            w.Write(Mathf.Sign(p.transform.localScale.x));
            w.Flush();
            s.SendOwned(ms.ToArray(), reliable: false);
        }

        private static readonly HashSet<string> _noShotLogged = new HashSet<string>();

        private static void ShowShot(GameObject root, BinaryReader r)
        {
            string item = r.ReadString();
            bool bullet = r.ReadBoolean();
            var rel = new Vector3(r.ReadSingle(), r.ReadSingle(), 0f);
            var vel = new Vector2(r.ReadSingle(), r.ReadSingle());
            float rotZ = r.ReadSingle(), gravity = r.ReadSingle(), range = r.ReadSingle(), face = r.ReadSingle();
            var data = Santhai.itemManager != null && item != "" ? Santhai.itemManager.GetItemDataByItemKey(item) : null;
            var mod = data != null ? data.Mod : null;
            if (mod == null) { if (_noShotLogged.Add(item)) Plugin.Log.LogInfo($"A friend's shot with '{item}': no such weapon here, not shown."); return; }
            var at = root.transform.position;
            if (mod.FX != null)
            {
                // Same spots the game uses for the flash and the shell.
                var fx = Object.Instantiate(mod.FX, at + new Vector3(2f * -face, 1f, 0f), Quaternion.identity);
                var sc = fx.transform.localScale;
                fx.transform.localScale = new Vector3(face, sc.y, sc.z);
                Object.Destroy(fx, 1f);
                if (mod.Shell != null && Santhai.HasFX)
                    Object.Destroy(Object.Instantiate(mod.Shell, at + new Vector3(face * -0.5f, 0.5f, 0f), Quaternion.identity), 3f);
            }
            if (!bullet) return;
            var prefab = mod.GetSpawnObject(0);
            if (prefab == null) return;
            var go = Object.Instantiate(prefab, at + rel, Quaternion.Euler(0f, 0f, rotZ));
            // Only a picture: it must not hit, stick, drop an arrow or push anything here.
            foreach (var c in go.GetComponentsInChildren<Collider2D>(true)) c.enabled = false;
            foreach (var d in go.GetComponentsInChildren<DamageObject>(true)) d.enabled = false;
            var rb = go.GetComponent<Rigidbody2D>();
            if (rb != null) { rb.gravityScale = gravity; rb.velocity = vel; }
            float speed = vel.magnitude;
            float life = range > 0f && speed > 0.1f ? Mathf.Clamp(range / speed + 0.05f, 0.05f, 3f) : 1.5f;
            Object.Destroy(go, life);
        }

        internal static void ReceivePlayerFx(ulong owner, byte[] data)
        {
            try
            {
                using var r = Protocol.OpenPayload(data);
                byte kind = r.ReadByte();
                var root = PlayerSync.Instance != null ? PlayerSync.Instance.AvatarRoot(owner) : null;
                if (root == null) return;
                if (kind == FxSwing) { ShowSwing(root, r); return; }
                if (kind == FxShot) { ShowShot(root, r); return; }
                if (kind == FxMagic) { ShowMagic(root, r); return; }
                if (kind == FxSkill) { ShowSkill(root, r); return; }
                if (kind != FxLevelUp) return;
                var pm = Santhai.playerManager;
                if (pm == null || pm.LevelUpFx == null) return;
                Object.Destroy(Object.Instantiate(pm.LevelUpFx, root.transform.position + Vector3.up, Quaternion.identity, root.transform), 3f);
                if (pm.LevelUpSound != null) Santhai.Play3DSound(pm.LevelUpSound, root.transform.position, Santhai.SFXVolume);
                Plugin.Log.LogInfo($"{S?.NameOf(new Steamworks.CSteamID(owner))} levelled up.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Player effect: {e.Message}"); }
        }

        [HarmonyPatch]
        private static class Patches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(WeaponSpriteInfo), nameof(WeaponSpriteInfo.DoSwing))]
            private static void BeforeSwing(WeaponSpriteInfo __instance, out bool __state)
            {
                __state = false;
                try
                {
                    var p = LocalPlayer;
                    __state = SwingArmed(__instance) && p != null && __instance.transform.root == p.transform.root;
                }
                catch { }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(WeaponSpriteInfo), nameof(WeaponSpriteInfo.DoSwing))]
            private static void AfterSwing(WeaponSpriteInfo __instance, bool __state)
            {
                if (!__state) return;
                try { SendSwing(__instance); } catch (System.Exception e) { Plugin.Log.LogWarning($"Swing effect: {e.Message}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.MagicAttack))]
            private static void BeforeMagic(PlayerCharacter __instance) => _inMagic = __instance == LocalPlayer;

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerCharacter), nameof(PlayerCharacter.MagicAttack))]
            private static void AfterMagic() => _inMagic = false;

            [HarmonyPostfix, HarmonyPatch(typeof(MagicTrail), nameof(MagicTrail.ApplyTarget))]
            private static void AfterMagicTarget(GameObject target, Vector3 offset)
            {
                if (!_inMagic) return;
                try { SendMagic(target, offset); } catch (System.Exception e) { Plugin.Log.LogWarning($"Magic effect: {e.Message}"); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(SkillManager), nameof(SkillManager.UseSkill))]
            private static void BeforeSkill(string key) { _casting = key; _castObjs.Clear(); }

            [HarmonyPostfix, HarmonyPatch(typeof(SkillBase), nameof(SkillBase.ApplyValues))]
            private static void AfterSkillValues(SkillBase __instance)
            {
                if (_casting != null && __instance != null) _castObjs.Add(__instance.gameObject);
            }

            [HarmonyPostfix, HarmonyPatch(typeof(SkillManager), nameof(SkillManager.UseSkill))]
            private static void AfterSkill(string key)
            {
                try
                {
                    var p = LocalPlayer;
                    foreach (var go in _castObjs)
                    {
                        if (go == null) continue;
                        bool onBody = p != null && go.transform.parent != null && go.transform.parent == p.transform;
                        // On the body (buffs): with the figure. Anywhere else: live (it moves, changes, rolls) on their screens.
                        LiveSync.TrackSkill(go, key, onBody); // on the body: with the figure; anywhere else: in the world
                    }
                }
                catch (System.Exception e) { Plugin.Log.LogWarning($"Skill effect: {e.Message}"); }
                finally { _casting = null; _castObjs.Clear(); }
            }

            [HarmonyPrefix, HarmonyPatch(typeof(CharacterSystem), nameof(CharacterSystem.ThrowObject))]
            private static void BeforeThrowP(CharacterSystem __instance, Projectile projectile)
            {
                try { BeforeThrow(__instance, projectile); } catch (System.Exception e) { Plugin.Log.LogWarning($"Shot effect: {e.Message}"); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(CharacterSystem), nameof(CharacterSystem.ThrowObject))]
            private static void AfterThrowP(CharacterSystem __instance, Projectile projectile)
            {
                try { AfterThrow(__instance, projectile); } catch (System.Exception e) { Plugin.Log.LogWarning($"Shot effect: {e.Message}"); }
            }

            [HarmonyPostfix, HarmonyPatch(typeof(PlayerManager), nameof(PlayerManager.PlayLevelUPSound))]
            private static void AfterLevelUp()
            {
                try { SendPlayerFx(FxLevelUp); } catch (System.Exception e) { Plugin.Log.LogWarning($"Level up effect: {e.Message}"); }
            }
        }
    }
}
