using System.Text;
using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// The Wizard's ice wall on the others' screens. An effect copy has only the looks (no collider, no game script), so
    /// the monsters of whoever runs the map went through a friend's wall and weren't slowed. The copy of a wall keeps the
    /// wall's own colliders (as solid as the caster's, on the same layers), and slows the monsters this machine runs the
    /// same way the wall does on the caster's screen. It still comes and goes with the caster's one (followed live).
    /// </summary>
    internal static class IceWallSync
    {
        internal static bool IsWall(GameObject prefab) => prefab != null && prefab.GetComponentInChildren<WizardIcewall>(true) != null;

        private static bool _loggedOurs, _loggedCopy;

        /// <summary>Before the copy is stripped: where its slowing part is, and what it slows with.</summary>
        internal static (Transform at, ParticleSystem fx) Before(GameObject copy)
        {
            var w = copy.GetComponentInChildren<WizardIcewall>(true);
            return w != null ? (w.transform, w.SlowFX) : (null, null);
        }

        /// <summary>After it: solid like the caster's; slows our monsters.</summary>
        internal static void After(GameObject copy, (Transform at, ParticleSystem fx) w)
        {
            foreach (var rb in copy.GetComponentsInChildren<Rigidbody2D>(true))
                if (rb.bodyType == RigidbodyType2D.Dynamic) rb.bodyType = RigidbodyType2D.Kinematic; // where theirs is, not pushed off
            if (w.at != null) w.at.gameObject.AddComponent<IceWallCopy>().SlowFX = w.fx;
            if (!_loggedCopy) { _loggedCopy = true; Plugin.Log.LogInfo($"A friend's ice wall here: solid like theirs, slows the monsters this machine runs ({Describe(copy)})."); }
        }

        internal static string Describe(GameObject go)
        {
            var sb = new StringBuilder();
            foreach (var c in go.GetComponentsInChildren<Collider2D>(true))
                sb.Append(sb.Length > 0 ? ", " : "").Append(c.GetType().Name).Append(c.isTrigger ? " trigger" : " solid")
                  .Append(" on ").Append(LayerMask.LayerToName(c.gameObject.layer)).Append(c.enabled ? "" : " (off)");
            return sb.Length > 0 ? sb.ToString() : "no colliders";
        }

        [HarmonyPatch]
        private static class Patches
        {
            /// <summary>Once: what our own wall is made of (to compare with the copies on the others' logs).</summary>
            [HarmonyPostfix, HarmonyPatch(typeof(WizardIcewall), "OnEnable")]
            private static void AfterUp(WizardIcewall __instance)
            {
                if (_loggedOurs || __instance == null) return;
                _loggedOurs = true;
                try { Plugin.Log.LogInfo($"Our ice wall: {Describe(__instance.gameObject)}."); } catch { }
            }
        }
    }

    /// <summary>A friend's ice wall here: slows the monsters this machine runs (a monster copy is run elsewhere).</summary>
    internal class IceWallCopy : MonoBehaviour
    {
        public ParticleSystem SlowFX;

        private void OnTriggerStay2D(Collider2D collision)
        {
            if (collision == null || collision.tag != "Enemy") return;
            if (collision.GetComponentInParent<MonsterPuppet>() != null) return;
            SlowPackage p = default;
            p.FX = SlowFX;
            p.Duration = 0.3f;
            p.Value = 0.3f;
            collision.SendMessageUpwards("ApplySlow", p, SendMessageOptions.DontRequireReceiver);
        }
    }
}
