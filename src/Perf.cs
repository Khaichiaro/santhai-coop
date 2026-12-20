using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// How long each part of the mod takes per frame. When the game stutters (slow frames) or the mod takes a lot,
    /// a line goes to the log every 15 s: the parts that took the most, so the cause of a stutter can be found.
    /// </summary>
    internal static class Perf
    {
        private class Acc { public double Total, Max; public int Calls; }

        private static readonly Dictionary<string, Acc> _acc = new Dictionary<string, Acc>();
        private static int _frames, _slowFrames, _lastFrame = -1;
        private static double _frameMs, _worstFrame;
        private static float _next;

        internal static long T() => Stopwatch.GetTimestamp();

        internal static void Add(string name, long start)
        {
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            if (!_acc.TryGetValue(name, out var a)) _acc[name] = a = new Acc();
            a.Total += ms; a.Calls++;
            if (ms > a.Max) a.Max = ms;
        }

        /// <summary>Once a frame (from the mod's main tick).</summary>
        internal static void Frame()
        {
            if (Time.frameCount == _lastFrame) return;
            _lastFrame = Time.frameCount;
            double dt = Time.unscaledDeltaTime * 1000.0;
            _frames++; _frameMs += dt;
            if (dt > 50.0) _slowFrames++;
            if (dt > _worstFrame) _worstFrame = dt;
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 15f;
            if (_frames > 0 && CoopSession.Instance != null && CoopSession.Instance.InLobby)
            {
                double mod = 0; foreach (var a in _acc.Values) mod += a.Total;
                double modPerFrame = mod / _frames;
                if (_slowFrames >= 3 || modPerFrame > 2.0)
                {
                    var list = new List<KeyValuePair<string, Acc>>(_acc);
                    list.Sort((x, y) => y.Value.Total.CompareTo(x.Value.Total));
                    var sb = new StringBuilder();
                    sb.Append($"Frame check ({HomeMaps.Current}): {_frames} frames, avg {_frameMs / _frames:0.0} ms, {_slowFrames} slow (>50 ms), worst {_worstFrame:0} ms; " +
                              $"the mod takes {modPerFrame:0.00} ms a frame. Most:");
                    for (int i = 0; i < list.Count && i < 6; i++)
                        sb.Append($" {list[i].Key} {list[i].Value.Total / _frames:0.00} (max {list[i].Value.Max:0.0})");
                    int items = 0; try { items = GroundItemSync.LiveCount; } catch { }
                    if (items > 0) sb.Append($". Items on the ground here: {items}");
                    Plugin.Log.LogInfo(sb.ToString());
                }
            }
            _acc.Clear(); _frames = 0; _slowFrames = 0; _frameMs = 0; _worstFrame = 0;
        }
    }
}
