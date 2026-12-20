using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace SanthaiCoop
{
    /// <summary>
    /// Makes the game itself lighter (with or without friends):
    /// - The game writes ~1000 different info lines to Unity's log, about 50 of them every frame (every sprinkler,
    ///   every plant update, every pop-up button...). Each one costs a stack trace and goes through every log listener,
    ///   even though nobody reads them: info lines are skipped now; warnings and errors still go through.
    /// - Some of the game's per-frame code looks through every object of a kind in the map every frame (each sprinkler
    ///   for water tanks, each button pop-up for its aim marker, the quest arrow for NPCs...): those share one look-up
    ///   now, renewed 4x a second (and at once when one of them is gone).
    /// - Items on the ground: each one cast a ray at the ground every frame and switched its glow on every frame; items
    ///   in a pile kept trembling and never stopped (the game only counts an item as still at a speed of exactly 0), so
    ///   a few hundred of them kept the physics busy. Same behaviour now, without the waste.
    /// </summary>
    internal static class GamePerf
    {
        private static StackTraceLogType _gameTrace = StackTraceLogType.ScriptOnly;
        private static LogType _gameFilter = LogType.Log;

        internal static void Init()
        {
            try { _gameTrace = Application.GetStackTraceLogType(LogType.Log); _gameFilter = Debug.unityLogger.filterLogType; } catch { }
            QuietLogs();
            Plugin.QuietGameLogs.SettingChanged += (s, e) => QuietLogs();
        }

        /// <summary>QuietGameLogs: on = info lines skipped (errors, warnings and exceptions still go through); off = the game's own.</summary>
        private static void QuietLogs()
        {
            try
            {
                bool on = Plugin.QuietGameLogs.Value;
                Debug.unityLogger.filterLogType = on ? LogType.Warning : _gameFilter;
                Application.SetStackTraceLogType(LogType.Log, on ? StackTraceLogType.None : _gameTrace);
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Quiet game logs: {e.Message}"); }
        }

        // ================================================================== shared look-ups

        private static class Scan<T> where T : Object
        {
            internal static T[] Items;
            internal static float At = -1f;
            internal static int Scene = -1;
        }

        /// <summary>
        /// Stands in for <c>Object.FindObjectsOfType&lt;T&gt;()</c> in some of the game's per-frame code: the same list
        /// for 0.25 s (renewed at once in a new map or when one of them is gone).
        /// </summary>
        public static T[] Shared<T>() where T : Object
        {
            if (!Plugin.SharedScans.Value) { Scan<T>.Items = null; return Object.FindObjectsOfType<T>(); } // (off: the game's own look-up)
            float now = Time.unscaledTime;
            int scene = SceneManager.GetActiveScene().handle;
            var c = Scan<T>.Items;
            if (c != null && Scan<T>.Scene == scene && now - Scan<T>.At < 0.25f)
            {
                bool gone = false;
                for (int i = 0; i < c.Length; i++) if (c[i] == null) { gone = true; break; }
                if (!gone) return c;
            }
            c = Object.FindObjectsOfType<T>();
            Scan<T>.Items = c; Scan<T>.At = now; Scan<T>.Scene = scene;
            return c;
        }

        [HarmonyPatch]
        private static class SharedScanPatches
        {
            private static IEnumerable<MethodBase> TargetMethods()
            {
                var list = new List<MethodBase>();
                void Add(Type t, string name)
                {
                    var m = AccessTools.DeclaredMethod(t, name);
                    if (m != null) list.Add(m); else Plugin.Log.LogWarning($"Shared look-ups: {t.Name}.{name} not found.");
                }
                Add(typeof(ObjectSprinker), "Update");        // every sprinkler, every frame: all buildings (for a water tank)
                Add(typeof(InteractiveGUI), "Update");        // every button pop-up, every frame: all aim markers
                Add(typeof(InteractiveGUIScaner), "Update");  // every frame: everything you can press
                Add(typeof(QuestNotification), "Update");     // every frame: all NPCs (for the tracked quest's arrow)
                Add(typeof(EnableOnDeadKey), "Update");       // every frame: all NPCs
                Add(typeof(NPCBuffOther), "Update");          // every buffing NPC, every frame: all NPCs
                Add(typeof(SkillTurret), "Update");           // every turret, every frame: all NPCs
                return list;
            }

            private static readonly MethodInfo SharedDef = AccessTools.Method(typeof(GamePerf), nameof(Shared));

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
            {
                int n = 0;
                foreach (var ci in code)
                {
                    if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi && mi.IsGenericMethod &&
                        mi.DeclaringType == typeof(Object) && mi.Name == nameof(Object.FindObjectsOfType) && mi.GetParameters().Length == 0)
                    {
                        ci.opcode = OpCodes.Call;
                        ci.operand = SharedDef.MakeGenericMethod(mi.GetGenericArguments());
                        n++;
                    }
                    yield return ci;
                }
                if (n == 0) Plugin.Log.LogWarning($"Shared look-ups: nothing to share in {original.DeclaringType?.Name}.{original.Name}.");
            }
        }

        // ================================================================== items on the ground

        private static readonly AccessTools.FieldRef<ItemDrop, bool> Picked = AccessTools.FieldRefAccess<ItemDrop, bool>("picked");
        private static readonly AccessTools.FieldRef<ItemDrop, float> CheckTime = AccessTools.FieldRefAccess<ItemDrop, float>("checkTime");
        private static readonly AccessTools.FieldRef<ItemDrop, float> RotPicked = AccessTools.FieldRefAccess<ItemDrop, float>("roationPicked");
        private static readonly AccessTools.FieldRef<ItemDrop, bool> HasPickedFX = AccessTools.FieldRefAccess<ItemDrop, bool>("hasPickedFX");
        private static readonly Action<ItemDrop> UnderGround =
            AccessTools.MethodDelegate<Action<ItemDrop>>(AccessTools.Method(typeof(ItemDrop), "underGroundChecker"));

        private static readonly Dictionary<string, Color> _gemColors = new Dictionary<string, Color>();
        private static bool _described, _failed;

        private static Color GemColor(string gem)
        {
            if (_gemColors.TryGetValue(gem, out var c)) return c;
            if (_gemColors.Count > 256) _gemColors.Clear();
            return _gemColors[gem] = Santhai.GetGemColorLevel(gem);
        }

        [HarmonyPatch]
        private static class ItemPatches
        {
            [HarmonyPrefix, HarmonyPatch(typeof(ItemDrop), "Update")]
            private static bool BeforeUpdate(ItemDrop __instance)
            {
                if (_failed || !Plugin.FastGroundItems.Value) return true; // (off: the game's own)
                try
                {
                    if (!_described) Describe(__instance);
                    ItemUpdate(__instance);
                    return false;
                }
                catch (Exception e)
                {
                    _failed = true; // the game's own from now on
                    Plugin.Log.LogWarning($"Ground items (faster update) failed, the game's own is used from now on: {e}");
                    return false;
                }
            }
        }

        /// <summary>The game's ItemDrop.Update, the same steps, without the per-frame waste.</summary>
        private static void ItemUpdate(ItemDrop d)
        {
            float dt = Time.deltaTime;
            if (d.ItemSprite != null && !string.IsNullOrEmpty(d.GemData))
            {
                var gc = GemColor(d.GemData);
                if (d.ItemSprite.color != gc) d.ItemSprite.color = gc;
            }

            var rb = d.RigidBody;
            bool still = false;
            if (rb != null)
            {
                float v2 = rb.velocity.sqrMagnitude;
                if (rb.bodyType != RigidbodyType2D.Kinematic)
                {
                    // (the game: only a speed of exactly 0 counts as lying still; an item in a pile trembles a little
                    // forever and never gets there, so it never stops being a moving body)
                    if (v2 < 0.0025f) d.stayTime += dt; else d.stayTime = 0f;
                }
                still = v2 <= 0f;
            }

            // Lying still on moving ground: the item goes along with it (the game looked every frame; the ground under
            // a still item doesn't change: about 4x a second now, spread over the frames).
            var cfg = Santhai.SceneConfig;
            if (still && cfg != null && cfg.IsParrentItemToGround && ((Time.frameCount + (d.GetInstanceID() >> 3)) & 15) == 0)
            {
                var tr = d.transform;
                var p = tr.position;
                var hit = Physics2D.Raycast(new Vector2(p.x, p.y), Vector2.down, 1f, 256);
                if (hit && hit.collider != null && tr.parent != hit.collider.transform) tr.SetParent(hit.collider.transform);
            }

            float ct = CheckTime(d);
            if (ct >= 1f) { UnderGround(d); ct = 0f; }
            CheckTime(d) = ct + dt;

            if (Picked(d))
            {
                if (d.Collidor != null) d.Collidor.enabled = false;
                var pm = Santhai.playerManager;
                if (pm != null && pm.Player != null)
                {
                    var tr = d.transform;
                    Vector3 target = pm.Player.transform.position + new Vector3(0f, 1f, 0f);
                    RotPicked(d) += 1f;
                    tr.Rotate(new Vector3(0f, 0f, RotPicked(d)));
                    tr.position = Vector3.MoveTowards(tr.position, target, 20f * dt);
                    if (d.ItemSprite != null) { var c = d.ItemSprite.color; d.ItemSprite.color = new Color(c.r, c.g, c.b, d.Alpha); }
                    if (d.GrowSprite != null) { var c = d.GrowSprite.color; d.GrowSprite.color = new Color(c.r, c.g, c.b, d.Alpha); }
                    d.Alpha = Mathf.Clamp(d.Alpha - dt, 0f, 1f);
                    if (Vector3.Distance(tr.position, target) <= 1.5f)
                    {
                        if (d.FXPicked != null && !HasPickedFX(d))
                        {
                            Object.Destroy(Object.Instantiate(d.FXPicked, tr.position, d.FXPicked.transform.rotation), 5f);
                            HasPickedFX(d) = true;
                        }
                        Object.Destroy(d.gameObject);
                    }
                }
            }

            var fx = d.FXPickable;
            if (fx != null && fx.activeSelf != d.IsPickAble) fx.SetActive(d.IsPickAble);
        }

        /// <summary>Once: what a ground item is made of (to see what thousands of them cost).</summary>
        private static void Describe(ItemDrop d)
        {
            _described = true;
            try
            {
                var counts = new SortedDictionary<string, int>();
                foreach (var c in d.GetComponentsInChildren<Component>(true))
                {
                    if (c == null) continue;
                    string n = c.GetType().Name;
                    counts[n] = counts.TryGetValue(n, out int k) ? k + 1 : 1;
                }
                var parts = new List<string>();
                foreach (var kv in counts) parts.Add(kv.Value > 1 ? $"{kv.Key} x{kv.Value}" : kv.Key);
                int layer = d.gameObject.layer;
                Plugin.Log.LogInfo($"Ground items: layer {LayerMask.LayerToName(layer)} ({layer}), they push each other: " +
                                   $"{(Physics2D.GetIgnoreLayerCollision(layer, layer) ? "no" : "yes")}; one is made of {string.Join(", ", parts)}.");
            }
            catch (Exception e) { Plugin.Log.LogInfo($"Ground items: {e.Message}"); }
        }
    }
}
