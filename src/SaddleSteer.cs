using HarmonyLib;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// Riding a saddled animal (the buffalo): left / right walk it that way, and it stands still when nothing is pressed.
    /// The game sends the rider's left / right up to what they sit on ("Control") - only vehicles used it, so the buffalo
    /// just wandered with the rider on its back. We move it ourselves at a set pace: faster than the rider walks (and
    /// clearly faster than a player walks at the start of the game), never as fast as a vehicle - the game's own walking
    /// for it was much slower (its walk speed reads 0, it is moved by its animation). Only on the rider's machine; the
    /// others see it move live (it follows the rider). Ends when the rider gets off.
    /// </summary>
    internal class SaddleSteer : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<AnimalDiger, bool> CarryingRef = AccessTools.FieldRefAccess<AnimalDiger, bool>("isCarring");
        private static readonly AccessTools.FieldRef<CharacterSystem, float> StepRef = AccessTools.FieldRefAccess<CharacterSystem, float>("moveSpeedMult");

        private AnimalDiger _saddle;
        private NPCCharacter _npc;
        private AIController _ai;
        private bool _aiWas;
        private float _speedWas, _stepWas, _since;
        private float _axis, _axisAt = -1f;
        private int _lastDir;
        private bool _started;
        private float _pace, _x, _movedFrom, _movedAt = -1f;
        private bool _moving, _measured;

        internal static void Attach(AnimalDiger d)
        {
            if (d == null || d.Saddle == null || !CarryingRef(d)) return;
            var npc = d.Character != null ? d.Character : d.GetComponent<NPCCharacter>();
            if (npc == null) return;
            var s = npc.GetComponent<SaddleSteer>() ?? npc.gameObject.AddComponent<SaddleSteer>();
            s.Begin(d, npc);
        }

        private void Begin(AnimalDiger d, NPCCharacter npc)
        {
            _saddle = d; _since = Time.unscaledTime; _axis = 0f; _axisAt = -1f; _lastDir = 0;
            if (_started) return;
            _npc = npc;
            _ai = npc.GetComponent<AIController>();
            _aiWas = _ai != null && _ai.enabled;
            _speedWas = npc.MoveSpeed;
            _stepWas = StepRef(npc);
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            float walk = p != null && p.MoveSpeed > 0f ? p.MoveSpeed : 2f;                  // a player at x1 (the start of the game)
            float now = walk * Mathf.Max(1f, p != null ? p.RealMoveSpeed : 1f);              // how fast the rider walks now
            _pace = Mathf.Min(Mathf.Max(walk * 1.75f, now * 1.25f), walk * 3f);
            // the game's own walking adds nothing while we move it (its pace would fight ours)
            npc.MoveSpeed = 0f;
            StepRef(npc) = 0f;
            _started = true; _moving = false; _measured = false;
            Plugin.Log.LogInfo($"On the saddle of {npc.NPCKey}: left / right walk it at {_pace:0.##} m/s (the rider walks {now:0.##}; a player at the start {walk:0.##}; its own walk setting {_speedWas:0.##}).");
        }

        /// <summary>The rider's left / right (the game sends it up from the saddle every frame).</summary>
        public void Control(Vector2 axis)
        {
            _axis = axis.x;
            _axisAt = Time.unscaledTime;
        }

        private void Update()
        {
            var p = Santhai.playerManager != null ? Santhai.playerManager.Player : null;
            bool on = _npc != null && _saddle != null && p != null && _npc.IsAlive && CarryingRef(_saddle)
                      && (Time.unscaledTime - _since < 0.5f || p.transform.IsChildOf(transform));
            if (!on) { Destroy(this); return; }
            if (_ai != null && _ai.enabled) _ai.enabled = false; // (it would wander off with us)
            if (Time.unscaledTime - _axisAt > 0.25f) _axis = 0f;
            int dir = _axis > 0.05f ? 1 : _axis < -0.05f ? -1 : 0;
            if (dir != 0)
            {
                _npc.Move(new Vector2(dir, 0f)); // (its walking animation)
                if (dir != _lastDir) _npc.ApplyFaceDirection(dir);
            }
            else if (_lastDir != 0) _npc.StopMove();
            _lastDir = dir;
        }

        /// <summary>After the game moved it (animation, physics): where it should be at our pace.</summary>
        private void LateUpdate()
        {
            if (!_started || _npc == null) return;
            if (_lastDir == 0) { _moving = false; return; }
            var pos = transform.position;
            if (!_moving) { _moving = true; _x = pos.x; _movedFrom = pos.x; _movedAt = Time.unscaledTime; }
            _x += _lastDir * _pace * Time.deltaTime;
            pos.x = _x;
            transform.position = pos;
            if (!_measured && Time.unscaledTime - _movedAt >= 2f)
            {
                _measured = true;
                Plugin.Log.LogInfo($"On the saddle of {_npc.NPCKey}: went {Mathf.Abs(pos.x - _movedFrom) / (Time.unscaledTime - _movedAt):0.##} m/s.");
            }
        }

        private void OnDestroy()
        {
            if (!_started || _npc == null) return;
            _started = false;
            try
            {
                _npc.StopMove();
                _npc.MoveSpeed = _speedWas;
                StepRef(_npc) = _stepWas;
                if (_ai != null) _ai.enabled = _aiWas || _ai.enabled;
                Plugin.Log.LogInfo($"Off the saddle of {_npc.NPCKey}: it walks on its own again.");
            }
            catch (System.Exception e) { Plugin.Log.LogWarning($"Saddle steering: {e.Message}"); }
        }
    }
}
