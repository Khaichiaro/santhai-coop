using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Facing + walk animation for NPCs copied from another machine (monster copies, following villagers).
    /// The game turns a character by its FaceDir (Fliping/Flip set the scale every frame) and drives walking with the
    /// animator's "Speed" value from its own movement, which is zero when its AI is off. So the controller sends its
    /// FaceDir and Speed, and the copy is turned and animated through the same game values every frame.
    /// </summary>
    internal static class NpcPose
    {
        private static readonly int SpeedHash = Animator.StringToHash("Speed");
        private static readonly Dictionary<int, bool> _hasSpeed = new Dictionary<int, bool>();

        internal static void Write(System.IO.BinaryWriter w, CharacterSystem c)
        {
            // The way it looks on screen (sign of its x scale), not FaceDir: what FaceDir means depends on a remembered
            // base size whose sign differs between the controller's monster and our copy.
            float sx = c.transform.localScale.x;
            w.Write((sbyte)(sx < 0f ? -1 : sx > 0f ? 1 : 0));
            var anim = c.animator;
            w.Write(anim != null && anim.isActiveAndEnabled && HasSpeed(anim) ? anim.GetFloat(SpeedHash) : 0f);
        }

        internal static void Read(System.IO.BinaryReader r, out int face, out float speed)
        {
            face = r.ReadSByte();
            speed = r.ReadSingle();
        }

        /// <summary>Remember the pose for this character and apply it (again right after the game's own updates).</summary>
        internal static void Apply(CharacterSystem c, int face, float speed)
        {
            if (c == null) return;
            var o = c.GetComponent<NpcPoseOverride>() ?? c.gameObject.AddComponent<NpcPoseOverride>();
            o.Face = face; o.Speed = speed;
            ApplyNow(c, face, speed);
        }

        /// <summary>The character goes back to its own AI: stop overriding.</summary>
        internal static void Release(CharacterSystem c)
        {
            var o = c != null ? c.GetComponent<NpcPoseOverride>() : null;
            if (o != null) Object.Destroy(o);
            if (c == null) return;
            // Its own AI turns it from now on (Fliping from the remembered size): that size must point the way this
            // kind's art does, or it walks backwards. Keep the way it looks right now.
            FixBaseSign(c);
            float sx = c.transform.localScale.x;
            if (sx != 0f) c.FaceDir = -(sx < 0f ? -1 : 1) * BaseSign(c);
        }

        private static readonly Dictionary<string, int> _naturalSign = new Dictionary<string, int>();

        private static int BaseSign(CharacterSystem c) => (BaseScale(c).x < 0f ? -1 : 1) * (c.ScaleFacetor < 0f ? -1 : 1);

        /// <summary>
        /// The sign of the remembered size a character of this kind really starts with. A copy made from a monster that
        /// was facing the other way remembers the flipped size, so its AI would turn it backwards.
        /// </summary>
        private static int NaturalSign(CharacterSystem c)
        {
            string key = c is NPCCharacter n && !string.IsNullOrEmpty(n.NPCKey) ? n.NPCKey : c.name.Replace("(Clone)", "").Trim();
            if (_naturalSign.TryGetValue(key, out int sign)) return sign;
            sign = 0;
            foreach (var o in Resources.FindObjectsOfTypeAll<NPCCharacter>())
            {
                if (o == null || o == c || o.NPCKey != key || !o.gameObject.scene.IsValid()) continue;
                if (o.GetComponent<NpcPoseOverride>() != null || o.GetComponent<MonsterPuppet>() != null) continue;
                var b = BaseScale(o);
                if (Mathf.Abs(b.x) < 0.05f) continue;
                sign = b.x < 0f ? -1 : 1;
                break;
            }
            if (sign == 0)
            {
                var prefab = GameTemplates.Find(key);
                float px = prefab != null ? prefab.transform.localScale.x : 1f;
                sign = px < 0f ? -1 : 1;
            }
            _naturalSign[key] = sign;
            Plugin.Log.LogInfo($"'{key}' characters face by a base size sign of {sign}.");
            return sign;
        }

        private static void FixBaseSign(CharacterSystem c)
        {
            var b = BaseScale(c);
            int want = NaturalSign(c);
            if ((b.x < 0f ? -1 : 1) != want) BaseScale(c) = new Vector3(-b.x, b.y, b.z);
        }

        private static readonly AccessTools.FieldRef<CharacterSystem, Vector3> BaseScale =
            AccessTools.FieldRefAccess<CharacterSystem, Vector3>("theScaleTmp");

        /// <summary>
        /// The game turns a character by rebuilding its scale from the size it remembered when it started up
        /// (theScaleTmp). Spawns start at size 0 and grow in, so a copy that started up meanwhile remembers 0 and every
        /// turn shrinks it back to nothing: give it a real size to remember.
        /// </summary>
        internal static void SetBaseSize(CharacterSystem c, float sx, float sy)
        {
            if (c == null) return;
            float f = Mathf.Abs(c.ScaleFacetor) > 0.01f ? Mathf.Abs(c.ScaleFacetor) : 1f;
            if (Mathf.Abs(c.ScaleFacetor) <= 0.01f) c.ScaleFacetor = 1f;
            var b = BaseScale(c);
            BaseScale(c) = new Vector3((b.x < 0 ? -1f : 1f) * Mathf.Abs(sx) / f, Mathf.Abs(sy) / f, Mathf.Abs(b.z) > 0.01f ? b.z : 1f);
            var s = c.transform.localScale;
            c.transform.localScale = new Vector3((s.x < 0 ? -1f : 1f) * Mathf.Abs(sx), Mathf.Abs(sy), Mathf.Abs(s.z) > 0.01f ? s.z : 1f);
        }

        /// <summary>A copy whose remembered size is (near) 0: size 1.</summary>
        internal static void EnsureBaseSize(CharacterSystem c)
        {
            if (c == null) return;
            var b = BaseScale(c);
            if (Mathf.Abs(b.x) < 0.05f || Mathf.Abs(b.y) < 0.05f || Mathf.Abs(c.ScaleFacetor) < 0.01f) SetBaseSize(c, 1f, 1f);
        }

        internal static void ApplyNow(CharacterSystem c, int face, float speed)
        {
            EnsureBaseSize(c);
            FixBaseSign(c);
            if (face != 0)
            {
                var s = c.transform.localScale;
                if ((s.x < 0f ? -1 : 1) != face) c.transform.localScale = new Vector3(-s.x, s.y, s.z);
                // Keep the game's own FaceDir consistent, so its Fliping(FaceDir) gives the same look.
                c.FaceDir = -face * BaseSign(c);
            }
            var anim = c.animator;
            if (anim != null && anim.isActiveAndEnabled && HasSpeed(anim)) anim.SetFloat(SpeedHash, speed);
        }

        [HarmonyPatch]
        private static class Patches
        {
            // The game's own updates set Speed from its (stopped) movement and may turn it back: re-apply after them.
            [HarmonyPostfix, HarmonyPatch(typeof(CharacterSystem), nameof(CharacterSystem.Update))]
            private static void AfterUpdate(CharacterSystem __instance) => Reapply(__instance);

            [HarmonyPostfix, HarmonyPatch(typeof(NPCCharacter), nameof(NPCCharacter.Update))]
            private static void AfterNpcUpdate(NPCCharacter __instance) => Reapply(__instance);

            [HarmonyPostfix, HarmonyPatch(typeof(CharacterSystem), "FixedUpdate")]
            private static void AfterFixedUpdate(CharacterSystem __instance) => Reapply(__instance);

            private static void Reapply(CharacterSystem c)
            {
                var o = c.GetComponent<NpcPoseOverride>();
                if (o != null) ApplyNow(c, o.Face, o.Speed);
            }
        }

        private static bool HasSpeed(Animator a)
        {
            int id = a.GetInstanceID();
            if (_hasSpeed.TryGetValue(id, out bool has)) return has;
            has = false;
            foreach (var p in a.parameters) if (p.nameHash == SpeedHash && p.type == AnimatorControllerParameterType.Float) { has = true; break; }
            if (_hasSpeed.Count > 500) _hasSpeed.Clear();
            _hasSpeed[id] = has;
            return has;
        }
    }

    /// <summary>Marks a character whose facing / walk animation comes from another machine.</summary>
    internal class NpcPoseOverride : MonoBehaviour
    {
        public int Face;
        public float Speed;
    }
}
