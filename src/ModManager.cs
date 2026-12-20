using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.UI;

namespace SanthaiCoop
{
    /// <summary>
    /// A Mods folder next to the game (Santhai\Mods), like SMAPI's: other BepInEx mods go there instead of
    /// BepInEx\plugins. They are loaded after co-op (each on its own: one that breaks only breaks itself), can be
    /// switched off from the Mods page on the main menu (from the next start: a loaded mod can't be unloaded), and
    /// every mod's settings (co-op's too) can be changed there. Mods downloaded from a host wait in Mods\.pending and
    /// are put in place at the next start (a loaded mod's files are locked while the game runs).
    /// A mod is a folder in Mods (every .dll in it, also in sub-folders) or a single .dll in Mods. A folder whose name
    /// starts with "." is left alone.
    /// </summary>
    internal static class ModLoader
    {
        internal enum State { Off, Loaded, Failed, Skipped }

        internal class Mod
        {
            public string Name, Path;
            public bool Single; // one .dll right in Mods
            public List<string> Dlls = new List<string>();
            public bool Enabled;
            public State State = State.Off;
            public string WhyTh = "", WhyEn = "";
            public string Why => Lang.T(WhyTh, WhyEn);
            public readonly List<PluginInfo> Plugins = new List<PluginInfo>();
            public bool NewSinceStart; // found by "look again": not loaded until the next start
            private string _hash;
            /// <summary>Of the mod's .dll files (names and bytes): the same mod on two machines has the same one.</summary>
            public string Hash => _hash ??= HashOf(Path, Single);
            public string Title => Plugins.Count > 0 ? string.Join(", ", Plugins.Select(p => $"{p.Metadata.Name} {p.Metadata.Version}").ToArray()) : Name;
        }

        internal static readonly List<Mod> Mods = new List<Mod>();
        internal static string Folder => Path.Combine(Paths.GameRootPath, "Mods");
        internal static string PendingFolder => Path.Combine(Folder, ".pending");
        internal static string DownloadFolder => Path.Combine(Folder, ".download");
        private static string OffFile => Path.Combine(Paths.ConfigPath, "SanthaiCoop.ModsOff.txt");
        private static readonly HashSet<string> _off = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _offAtStart = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> _dllByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal static readonly HashSet<string> FromModsFolder = new HashSet<string>(); // plugin GUIDs
        internal static readonly HashSet<string> Pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // downloaded, put in place at the next start

        /// <summary>True when something was switched on/off or downloaded since the game started (needs a restart).</summary>
        internal static bool ChangedSinceStart => !_off.SetEquals(_offAtStart) || Mods.Any(m => m.NewSinceStart && m.Enabled) || Pending.Count > 0;

        /// <summary>From co-op's Awake: one frame later, when BepInEx has loaded everything in BepInEx\plugins.</summary>
        internal static IEnumerator LoadLater()
        {
            yield return null;
            try { LoadAll(); } catch (Exception e) { Plugin.Log.LogWarning($"Mods folder: {e}"); }
        }

        internal static Mod Find(string name) => Mods.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        internal static bool IsOff(string name) => _off.Contains(name);

        private static void ReadOff()
        {
            _off.Clear();
            try { if (File.Exists(OffFile)) foreach (var l in File.ReadAllLines(OffFile)) if (!string.IsNullOrEmpty(l.Trim())) _off.Add(l.Trim()); }
            catch (Exception e) { Plugin.Log.LogWarning($"Mods folder: could not read the switched-off list: {e.Message}"); }
        }

        private static void WriteOff()
        {
            try { File.WriteAllLines(OffFile, _off.OrderBy(x => x).ToArray()); }
            catch (Exception e) { Plugin.Log.LogWarning($"Mods folder: could not save the switched-off list: {e.Message}"); }
        }

        /// <summary>What is in the Mods folder (doesn't load anything).</summary>
        private static List<Mod> Scan()
        {
            var list = new List<Mod>();
            string root = Folder;
            Directory.CreateDirectory(root);
            WriteReadme(root);
            foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string name = System.IO.Path.GetFileName(dir);
                if (name.StartsWith(".")) continue;
                var m = new Mod { Name = name, Path = dir };
                m.Dlls.AddRange(Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                if (m.Dlls.Count == 0) continue;
                list.Add(m);
            }
            foreach (var dll in Directory.GetFiles(root, "*.dll").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var m = new Mod { Name = System.IO.Path.GetFileNameWithoutExtension(dll), Path = dll, Single = true };
                m.Dlls.Add(dll);
                list.Add(m);
            }
            foreach (var m in list) m.Enabled = !_off.Contains(m.Name);
            return list;
        }

        /// <summary>The files of a mod, relative to it (a single .dll: just its name).</summary>
        internal static List<string> FilesOf(string path, bool single)
        {
            if (single) return new List<string> { System.IO.Path.GetFileName(path) };
            var root = path.TrimEnd('\\', '/') + System.IO.Path.DirectorySeparatorChar;
            return Directory.GetFiles(path, "*", SearchOption.AllDirectories)
                            .Select(f => f.Substring(root.Length).Replace('\\', '/'))
                            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static string HashOf(string path, bool single)
        {
            try
            {
                using var md5 = MD5.Create();
                using var ms = new MemoryStream();
                string dir = single ? System.IO.Path.GetDirectoryName(path) : path;
                foreach (var rel in FilesOf(path, single))
                {
                    if (!rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue; // (a mod's own data/config files may differ)
                    var nameBytes = System.Text.Encoding.UTF8.GetBytes(rel.ToLowerInvariant());
                    ms.Write(nameBytes, 0, nameBytes.Length);
                    var bytes = File.ReadAllBytes(System.IO.Path.Combine(dir, rel));
                    ms.Write(bytes, 0, bytes.Length);
                }
                return BitConverter.ToString(md5.ComputeHash(ms.ToArray())).Replace("-", "").ToLowerInvariant();
            }
            catch { return ""; }
        }

        private static void WriteReadme(string root)
        {
            try
            {
                // (older names of this file; README.txt only if it is ours)
                string old = Path.Combine(root, "อ่านก่อน.txt");
                if (File.Exists(old)) File.Delete(old);
                string oldReadme = Path.Combine(root, "README.txt");
                if (File.Exists(oldReadme) && File.ReadAllText(oldReadme).StartsWith("Mods folder")) File.Delete(oldReadme);
                string f = Path.Combine(root, "HowToAddMods.txt");
                string text =
                    "Mods folder\r\n" +
                    "===========\r\n" +
                    "Put other BepInEx mods here instead of BepInEx\\plugins.\r\n" +
                    "\r\n" +
                    "- One mod = one folder with all of its files, or a single .dll.\r\n" +
                    "- They load after Santhai Co-op. If one of them breaks, the others still work.\r\n" +
                    "- Mods button in the game's settings (the gear on the front page, under Quality):\r\n" +
                    "  turn mods on/off and change their settings.\r\n" +
                    "  On/off needs a game restart.\r\n" +
                    "- Folders whose name starts with a dot (.) are skipped.\r\n" +
                    "- Online: mods that change the game (items, monsters, maps) should be the same on every PC.\r\n" +
                    "  When you join a host who has mods you don't, you can download them from the host.\r\n" +
                    "- Patchers (BepInEx\\patchers) don't work from here.\r\n";
                // (ours from an older version: brought up to date; a file someone else wrote there: left alone)
                if (File.Exists(f)) { string had = File.ReadAllText(f); if (had == text || !had.StartsWith("Mods folder")) return; }
                File.WriteAllText(f, text);
            }
            catch { }
        }

        /// <summary>Mods downloaded from a host last time: put in place now, before anything is loaded.</summary>
        private static void ApplyPending()
        {
            try { if (Directory.Exists(DownloadFolder)) Directory.Delete(DownloadFolder, true); } catch { }
            if (!Directory.Exists(PendingFolder)) return;
            foreach (var dir in Directory.GetDirectories(PendingFolder))
            {
                string name = "?";
                try
                {
                    var info = File.ReadAllLines(Path.Combine(dir, ".mod"));
                    name = info[0].Trim();
                    bool single = info.Length > 1 && info[1].Trim() == "single";
                    if (!ModSync.SafeName(name)) throw new Exception("bad name");
                    File.Delete(Path.Combine(dir, ".mod"));
                    string asDir = Path.Combine(Folder, name), asDll = Path.Combine(Folder, name + ".dll");
                    if (Directory.Exists(asDir)) Directory.Delete(asDir, true);
                    if (File.Exists(asDll)) File.Delete(asDll);
                    if (single) { File.Move(Path.Combine(dir, name + ".dll"), asDll); Directory.Delete(dir, true); }
                    else Directory.Move(dir, asDir);
                    _off.Remove(name);
                    Plugin.Log.LogInfo($"Mods folder: {name} downloaded from a host is in place now.");
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Mods folder: could not put {name} from a host in place: {e.Message}");
                    try { Directory.Delete(dir, true); } catch { }
                }
            }
            WriteOff();
        }

        private static void LoadAll()
        {
            ReadOff();
            ApplyPending();
            _offAtStart.Clear(); _offAtStart.UnionWith(_off);
            Mods.Clear();
            Mods.AddRange(Scan());
            if (Mods.Count == 0) { Plugin.Log.LogInfo($"Mods folder ({Folder}): empty."); return; }

            // every dll of every switched-on mod can be found by the others (one mod's helper library, another's API)
            foreach (var m in Mods) if (m.Enabled) foreach (var d in m.Dlls) _dllByName[System.IO.Path.GetFileNameWithoutExtension(d)] = d;
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;

            var candidates = new List<(Mod mod, Type type, BepInPlugin meta)>();
            foreach (var m in Mods)
            {
                if (!m.Enabled) { m.State = State.Off; continue; }
                try
                {
                    int found = 0;
                    foreach (var dll in m.Dlls)
                    {
                        Assembly asm;
                        try { asm = Assembly.LoadFrom(dll); }
                        catch (BadImageFormatException) { continue; } // a native dll the mod carries
                        foreach (var t in Types(asm))
                        {
                            if (t == null || t.IsAbstract || !typeof(BaseUnityPlugin).IsAssignableFrom(t)) continue;
                            var meta = t.GetCustomAttributes(typeof(BepInPlugin), false).FirstOrDefault() as BepInPlugin;
                            if (meta == null) continue;
                            candidates.Add((m, t, meta));
                            found++;
                        }
                    }
                    if (found == 0) { m.State = State.Skipped; m.WhyTh = "ไม่ใช่ม็อด BepInEx"; m.WhyEn = "Not a BepInEx mod"; }
                }
                catch (Exception e) { m.State = State.Failed; m.WhyTh = m.WhyEn = e.Message; Plugin.Log.LogWarning($"Mods folder: {m.Name}: {e}"); }
            }

            // load in order: one whose needed mods are there first (passes until nothing more can load)
            var host = MakeHost(); // (our own, like co-op's: BepInEx's manager object can be torn down by some games)
            var left = new List<(Mod mod, Type type, BepInPlugin meta)>(candidates);
            bool progress = true;
            while (left.Count > 0 && progress)
            {
                progress = false;
                for (int i = 0; i < left.Count; i++)
                {
                    var c = left[i];
                    var hard = Attrs<BepInDependency>(c.type).Where(d => (d.Flags & BepInDependency.DependencyFlags.HardDependency) != 0).ToList();
                    var all = Attrs<BepInDependency>(c.type).ToList();
                    bool waitsForCandidate = all.Any(d => left.Any(o => o.meta.GUID == d.DependencyGUID && o.type != c.type));
                    if (waitsForCandidate) continue; // the other one loads first
                    left.RemoveAt(i); i--;
                    progress = true;
                    TryLoad(c.mod, c.type, c.meta, hard, host);
                }
            }
            foreach (var c in left) // waiting for each other
                SetWhy(c.mod, State.Failed, $"{c.meta.Name}: ต้องใช้ม็อดที่รอกันเอง", $"{c.meta.Name}: needs mods that wait for each other");

            foreach (var m in Mods)
                if (m.Enabled && m.State == State.Off) m.State = m.Plugins.Count > 0 ? State.Loaded : State.Skipped;
            foreach (var m in Mods)
                Plugin.Log.LogInfo($"Mods folder: {m.Name}: {m.State}" + (string.IsNullOrEmpty(m.WhyEn) ? "" : $" ({m.WhyEn})") +
                                   (m.Plugins.Count > 0 ? " - " + m.Title : ""));
        }

        private static void SetWhy(Mod m, State s, string why) => SetWhy(m, s, why, why);

        private static void SetWhy(Mod m, State s, string th, string en)
        {
            if (m.State != State.Loaded) m.State = s;
            m.WhyTh = string.IsNullOrEmpty(m.WhyTh) ? th : m.WhyTh + "; " + th;
            m.WhyEn = string.IsNullOrEmpty(m.WhyEn) ? en : m.WhyEn + "; " + en;
        }

        private static void TryLoad(Mod m, Type t, BepInPlugin meta, List<BepInDependency> hard, GameObject host)
        {
            try
            {
                if (Chainloader.PluginInfos.ContainsKey(meta.GUID))
                {
                    SetWhy(m, State.Skipped, $"{meta.Name}: มีใน BepInEx\\plugins แล้ว", $"{meta.Name}: already in BepInEx\\plugins");
                    return;
                }
                var procs = Attrs<BepInProcess>(t).ToList();
                if (procs.Count > 0 && !procs.Any(p => string.Equals(System.IO.Path.GetFileNameWithoutExtension(p.ProcessName), Paths.ProcessName, StringComparison.OrdinalIgnoreCase)))
                {
                    SetWhy(m, State.Skipped, $"{meta.Name}: ของเกมอื่น", $"{meta.Name}: made for another game");
                    return;
                }
                foreach (var d in hard)
                {
                    if (!Chainloader.PluginInfos.TryGetValue(d.DependencyGUID, out var dep))
                    {
                        SetWhy(m, State.Failed, $"{meta.Name}: ขาด {d.DependencyGUID}", $"{meta.Name}: missing {d.DependencyGUID}");
                        return;
                    }
                    if (d.MinimumVersion != null && dep.Metadata.Version < d.MinimumVersion)
                    {
                        SetWhy(m, State.Failed, $"{meta.Name}: ต้องใช้ {dep.Metadata.Name} {d.MinimumVersion} ขึ้นไป", $"{meta.Name}: needs {dep.Metadata.Name} {d.MinimumVersion} or newer");
                        return;
                    }
                }
                foreach (var inc in Attrs<BepInIncompatibility>(t))
                    if (Chainloader.PluginInfos.ContainsKey(inc.IncompatibilityGUID))
                    {
                        SetWhy(m, State.Skipped, $"{meta.Name}: ใช้ร่วมกับ {inc.IncompatibilityGUID} ไม่ได้", $"{meta.Name}: doesn't work with {inc.IncompatibilityGUID}");
                        return;
                    }

                var info = MakeInfo(t, meta);
                if (info != null) Chainloader.PluginInfos[meta.GUID] = info;
                BaseUnityPlugin inst;
                try { inst = (BaseUnityPlugin)host.AddComponent(t); }
                catch { if (info != null) Chainloader.PluginInfos.Remove(meta.GUID); throw; }
                if (inst == null) { if (info != null) Chainloader.PluginInfos.Remove(meta.GUID); SetWhy(m, State.Failed, $"{meta.Name}: สร้างไม่ได้", $"{meta.Name}: couldn't be created"); return; }
                if (info != null) Set(info, "Instance", inst);
                else { info = inst.Info; if (info != null) Chainloader.PluginInfos[meta.GUID] = info; }
                FromModsFolder.Add(meta.GUID);
                if (info != null) m.Plugins.Add(info);
                m.State = State.Loaded;
            }
            catch (Exception e)
            {
                SetWhy(m, State.Failed, $"{meta.Name}: {(e is TargetInvocationException && e.InnerException != null ? e.InnerException.Message : e.Message)}");
                Plugin.Log.LogWarning($"Mods folder: {m.Name} ({meta.GUID}) failed to load: {e}");
            }
        }

        private static PluginInfo MakeInfo(Type t, BepInPlugin meta)
        {
            try
            {
                var info = (PluginInfo)Activator.CreateInstance(typeof(PluginInfo), true);
                Set(info, "Metadata", meta);
                Set(info, "Processes", Attrs<BepInProcess>(t).ToList());
                Set(info, "Dependencies", Attrs<BepInDependency>(t).ToList());
                Set(info, "Incompatibilities", Attrs<BepInIncompatibility>(t).ToList());
                Set(info, "Location", t.Assembly.Location);
                Set(info, "TypeName", t.FullName);
                return info;
            }
            catch (Exception e) { Plugin.Log.LogInfo($"Mods folder: plugin info for {meta.GUID}: {e.Message}"); return null; }
        }

        private static void Set(object o, string prop, object value)
        {
            var p = o.GetType().GetProperty(prop, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var set = p != null ? p.GetSetMethod(true) : null;
            if (set != null) set.Invoke(o, new[] { value });
        }

        private static IEnumerable<T> Attrs<T>(Type t) where T : Attribute => t.GetCustomAttributes(typeof(T), true).OfType<T>();

        private static IEnumerable<Type> Types(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(x => x != null); }
        }

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            try
            {
                string name = new AssemblyName(args.Name).Name;
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) if (a.GetName().Name == name) return a;
                return _dllByName.TryGetValue(name, out var path) ? Assembly.LoadFrom(path) : null;
            }
            catch { return null; }
        }

        private static GameObject MakeHost()
        {
            var go = new GameObject("SanthaiCoop Mods");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            return go;
        }

        // ------------------------------------------------------------------ from the Mods page

        internal static void SetEnabled(Mod m, bool on)
        {
            m.Enabled = on;
            if (on) _off.Remove(m.Name); else _off.Add(m.Name);
            WriteOff();
            Plugin.Log.LogInfo($"Mods folder: {m.Name} switched {(on ? "on" : "off")} (from the next start).");
        }

        /// <summary>Looks at the folder again: mods put there since the start show up (loaded from the next start).</summary>
        internal static void LookAgain()
        {
            try
            {
                ReadOff();
                foreach (var m in Scan())
                    if (Find(m.Name) == null)
                    {
                        m.NewSinceStart = true;
                        m.State = State.Off;
                        m.WhyTh = "ใหม่: โหลดตอนเปิดเกมครั้งหน้า"; m.WhyEn = "New: loads next time the game starts";
                        Mods.Add(m);
                    }
                Mods.RemoveAll(m => m.NewSinceStart && !File.Exists(m.Path) && !Directory.Exists(m.Path));
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Mods folder: {e.Message}"); }
        }

        internal static void OpenFolder()
        {
            try { Directory.CreateDirectory(Folder); System.Diagnostics.Process.Start("explorer.exe", "\"" + Folder + "\""); }
            catch (Exception e) { Plugin.Log.LogWarning($"Mods folder: could not open it: {e.Message}"); }
        }
    }

    /// <summary>
    /// The Mods page (the Mods button in the front page's settings window): switch the Mods folder's mods on/off, change settings. Also the
    /// "host's mods" window a guest gets on joining when the host has mods it doesn't (<see cref="ModSync"/>).
    /// Drawn in the game's own colours (brown frame, dark panel, khaki buttons).
    /// </summary>
    internal class ModsWindow : MonoBehaviour
    {
        internal static ModsWindow Instance;
        internal static bool IsOpen => Instance != null && Instance._open;

        private bool _open;
        private Rect _window, _hostWindow;
        private const int WindowId = 0x5A17C3, HostWindowId = 0x5A17C4;
        private Vector2 _listScroll, _setScroll, _hostScroll;
        private string _selected = Plugin.Guid; // GUID, or "mod:" + folder name for one that isn't loaded
        private readonly Dictionary<ConfigEntryBase, string> _edit = new Dictionary<ConfigEntryBase, string>();
        private GUIStyle _winTitle, _row, _buttonC, _label, _dim, _title, _button, _sel, _windowStyle, _panel, _field, _on, _off, _slider, _thumb, _check, _bar, _barThumb;
        private Font _stylesFont;
        private bool _gameLook; // built from the game's own pictures (else plain colours)
        private GameObject _blocker;

        // the game's colours
        private static readonly Color Frame = Hex(0x5A4939), FrameEdge = Hex(0x2B2119), PanelFill = Hex(0x261D18), PanelEdge = Hex(0x3E3127),
            Khaki = Hex(0xA39570), KhakiEdge = Hex(0x817754), KhakiHi = Hex(0xB9AC86), KhakiHover = Hex(0xB3A57F), KhakiDown = Hex(0x8E8160),
            Picked = Hex(0xE4D3A2), Ink = Hex(0x1E170D), Cream = Hex(0xEADFC4), CreamDim = Hex(0xB4A487), CreamTitle = Hex(0xF6EBCF),
            OnInk = Hex(0x285C1C), OffInk = Hex(0x7E2417),
            // tints the game puts on its own boxes: buttons (Back / Done), Apply, close, the pop-up frame
            GameButton = new Color(0.773f, 0.698f, 0.533f), GameGo = new Color(0.451f, 0.910f, 0.490f),
            GameStop = new Color(1f, 0.45f, 0.42f), GameFrame = new Color(0.365f, 0.290f, 0.235f);

        /// <summary>Co-op settings that have their own place in the game (the new-world dialog), so not on this page.</summary>
        private static readonly HashSet<string> SetElsewhere = new HashSet<string>
            { "SharedMoneyForNewWorlds", "HousesNearForNewWorlds", "SpouseCopiesForNewWorlds", "WaterHoursForNewWorlds", "MaxPlayers" };

        private void Awake() => Instance = this;

        private void Start() => StartCoroutine(ModLoader.LoadLater());

        internal static void Toggle()
        {
            if (Instance == null) return;
            Instance._open = !Instance._open;
            if (Instance._open) { ModLoader.LookAgain(); Instance._edit.Clear(); if (!Instance._gameLook) Instance._label = null; }
        }

        private void Update()
        {
            ModSync.Tick();
            if (_open && (!CoopFlow.InMenu || Input.GetKeyDown(KeyCode.Escape))) _open = false;
            Block(_open || ModSync.ShowWindow);
        }

        /// <summary>A see-through layer over the game's menu while a window is open (its buttons can't be clicked through it).</summary>
        private void Block(bool on)
        {
            if (on && _blocker == null)
            {
                _blocker = new GameObject("SanthaiCoop ModsBlocker");
                DontDestroyOnLoad(_blocker);
                var canvas = _blocker.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 31000;
                _blocker.AddComponent<GraphicRaycaster>();
                var img = new GameObject("Dim", typeof(RectTransform)).AddComponent<Image>();
                img.transform.SetParent(_blocker.transform, false);
                img.color = new Color(0f, 0f, 0f, 0.55f);
                var rt = img.rectTransform;
                rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = rt.offsetMax = Vector2.zero;
            }
            if (_blocker != null && _blocker.activeSelf != on) _blocker.SetActive(on);
        }

        private static Color Hex(int rgb) => new Color(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, 1f);

        /// <summary>A small texture: a fill, a border, and optionally a lighter top line (scaled as 9-slice).</summary>
        private static Texture2D Tex(Color fill, Color edge, Color? top = null, int size = 8, int border = 2)
        {
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                bool edgePx = x < border || y < border || x >= size - border || y >= size - border;
                Color c = edgePx ? edge : fill;
                if (top.HasValue && !edgePx && y == size - border - 1) c = top.Value; // (texture y grows upwards)
                t.SetPixel(x, y, c);
            }
            t.Apply();
            return t;
        }

        /// <summary>A ticked box: khaki with a dark square inside.</summary>
        private static Texture2D CheckTex()
        {
            var t = new Texture2D(12, 12, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < 12; y++)
            for (int x = 0; x < 12; x++)
            {
                int d = Mathf.Min(Mathf.Min(x, y), Mathf.Min(11 - x, 11 - y));
                t.SetPixel(x, y, d < 2 ? Khaki : d < 4 ? Hex(0x16110D) : KhakiHi);
            }
            t.Apply();
            return t;
        }

        private GUIStyle ButtonStyle(Color face, Color hover, Color down, Color ink, int size = 18, TextAnchor align = TextAnchor.MiddleLeft)
        {
            var s = new GUIStyle(GUI.skin.button) { font = CoopUI.GameFont, fontSize = size, alignment = align, padding = new RectOffset(12, 10, 4, 4), border = new RectOffset(3, 3, 3, 3) };
            if (GameSkin.Box(GameSkin.Button, face, 0.6f, out var n, out var b))
            {
                // the game's own button box, in the game's button colour
                s.border = b;
                s.normal.background = s.focused.background = n;
                s.hover.background = GameSkin.Pic(GameSkin.Button, hover, 0.6f) ?? n;
                s.active.background = GameSkin.Pic(GameSkin.Button, down, 0.6f) ?? n;
            }
            else
            {
                s.normal.background = Tex(face, KhakiEdge, Color.Lerp(face, Color.white, 0.18f));
                s.hover.background = Tex(hover, KhakiEdge, Color.Lerp(hover, Color.white, 0.18f));
                s.active.background = Tex(down, KhakiEdge);
                s.focused.background = s.normal.background;
            }
            s.normal.textColor = s.hover.textColor = s.active.textColor = s.focused.textColor = ink;
            return s;
        }

        private static Color Shade(Color c, float k) => new Color(Mathf.Clamp01(c.r * k), Mathf.Clamp01(c.g * k), Mathf.Clamp01(c.b * k), c.a);

        /// <summary>A style whose background is one of the game's pictures (9-sliced like the game does), or plain colours.</summary>
        private static void Back(GUIStyle s, string sprite, Color tint, float scale, Color fill, Color edge, int size = 8, int border = 2)
        {
            if (GameSkin.Box(sprite, tint, scale, out var t, out var b)) { s.normal.background = t; s.border = b; }
            else { s.normal.background = Tex(fill, edge, null, size, border); s.border = new RectOffset(border, border, border, border); }
        }

        private void EnsureStyles()
        {
            if (_label != null && _stylesFont == CoopUI.GameFont) return;
            _stylesFont = CoopUI.GameFont;
            _label = new GUIStyle(GUI.skin.label) { font = CoopUI.GameFont, fontSize = 19, wordWrap = true };
            _label.normal.textColor = Cream;
            _row = new GUIStyle(_label) { alignment = TextAnchor.MiddleLeft, wordWrap = false };
            _dim = new GUIStyle(_label) { fontSize = 16 };
            _dim.normal.textColor = CreamDim;
            _title = new GUIStyle(_label) { fontSize = 22, fontStyle = FontStyle.Bold };
            _title.normal.textColor = CreamTitle;
            _gameLook = GameSkin.Find(GameSkin.Button) != null;
            // buttons: the game's button box in its colours (khaki; green = go ahead, like its Apply; red = close)
            _button = ButtonStyle(GameButton, Shade(GameButton, 1.08f), Shade(GameButton, 0.85f), Ink);
            _buttonC = ButtonStyle(GameButton, Shade(GameButton, 1.08f), Shade(GameButton, 0.85f), Ink, 18, TextAnchor.MiddleCenter);
            _sel = ButtonStyle(Picked, Picked, Shade(Picked, 0.85f), Ink);
            _sel.fontStyle = FontStyle.Bold;
            _on = ButtonStyle(GameGo, Shade(GameGo, 1.08f), Shade(GameGo, 0.85f), Ink, 18, TextAnchor.MiddleCenter);
            _off = ButtonStyle(GameStop, Shade(GameStop, 1.08f), Shade(GameStop, 0.85f), Ink, 18, TextAnchor.MiddleCenter);
            // tick box: the game's box, with its green tick when on
            _check = new GUIStyle { margin = new RectOffset(4, 10, 3, 3), fixedWidth = 30, fixedHeight = 30 };
            if (GameSkin.Check(out var box, out var boxHover, out var ticked, out var tickedHover))
            {
                _check.normal.background = box; _check.hover.background = _check.active.background = boxHover;
                _check.onNormal.background = ticked; _check.onHover.background = _check.onActive.background = tickedHover;
            }
            else
            {
                _check.border = new RectOffset(4, 4, 4, 4);
                _check.normal.background = Tex(Hex(0x16110D), Khaki, null, 12, 2);
                _check.hover.background = _check.active.background = Tex(Hex(0x2A211A), KhakiHover, null, 12, 2);
                _check.onNormal.background = _check.onHover.background = _check.onActive.background = CheckTex();
            }
            _field = new GUIStyle(GUI.skin.textField) { font = CoopUI.GameFont, fontSize = 18, padding = new RectOffset(10, 10, 5, 5) };
            Back(_field, GameSkin.Plate, Hex(0x16110D), 0.5f, Hex(0x16110D), KhakiEdge, 8, 3);
            _field.hover.background = _field.normal.background;
            _field.focused.background = GameSkin.Pic(GameSkin.Plate, Hex(0x2A211A), 0.5f) ?? Tex(Hex(0x16110D), Khaki, null, 8, 3);
            _field.normal.textColor = _field.hover.textColor = _field.focused.textColor = Cream;
            // slider: the game's paper track and round knob (its settings dialog)
            _slider = new GUIStyle(GUI.skin.horizontalSlider) { fixedHeight = 14, margin = new RectOffset(4, 4, 10, 4) };
            Back(_slider, GameSkin.Track, Color.white, 0.5f, Frame, KhakiEdge);
            _thumb = new GUIStyle(GUI.skin.horizontalSliderThumb) { fixedWidth = 26, fixedHeight = 26, border = new RectOffset(0, 0, 0, 0) };
            if (GameSkin.Box(GameSkin.Knob, Color.white, 1f, out var knob, out _))
            {
                _thumb.normal.background = knob;
                _thumb.hover.background = GameSkin.Pic(GameSkin.Knob, new Color(1.15f, 1.15f, 1.15f), 1f) ?? knob;
                _thumb.active.background = GameSkin.Pic(GameSkin.Knob, new Color(0.85f, 0.85f, 0.85f), 1f) ?? knob;
            }
            else
            {
                _thumb.fixedWidth = 14; _thumb.fixedHeight = 22; _thumb.border = new RectOffset(2, 2, 2, 2);
                _thumb.normal.background = Tex(Khaki, Frame); _thumb.hover.background = Tex(KhakiHover, Frame); _thumb.active.background = Tex(KhakiDown, Frame);
            }
            _panel = new GUIStyle(GUI.skin.box) { padding = new RectOffset(10, 10, 10, 10) };
            Back(_panel, GameSkin.Plate, PanelFill, 0.8f, PanelFill, PanelEdge);
            _bar = new GUIStyle(GUI.skin.verticalScrollbar) { fixedWidth = 12 };
            Back(_bar, GameSkin.Plate, new Color(0f, 0f, 0f, 0.36f), 0.3f, Hex(0x1C1510), PanelEdge);
            _barThumb = new GUIStyle(GUI.skin.verticalScrollbarThumb) { fixedWidth = 12 };
            Back(_barThumb, GameSkin.Small, GameButton, 0.4f, KhakiEdge, Frame);
            // window: the game's pop-up box, in its brown
            _windowStyle = new GUIStyle(GUI.skin.window) { font = CoopUI.GameFont, fontSize = 26, fontStyle = FontStyle.Bold, padding = new RectOffset(16, 16, 46, 14) };
            Back(_windowStyle, GameSkin.Button, GameFrame, 1f, Frame, FrameEdge, 12, 3);
            _windowStyle.onNormal.background = _windowStyle.normal.background;
            _windowStyle.normal.textColor = _windowStyle.onNormal.textColor = CreamTitle;
            // the title: drawn by us, in the middle of the strip above the panels (the window style puts it too low)
            _winTitle = new GUIStyle(_label) { fontSize = 26, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter, wordWrap = false,
                                              padding = new RectOffset(0, 0, 0, 0), margin = new RectOffset(0, 0, 0, 0) };
            _winTitle.normal.textColor = CreamTitle;
        }

        private void OnGUI()
        {
            if (!_open && !ModSync.ShowWindow) return;
            EnsureStyles();
            float scale = Screen.height / 1080f * DisplaySettings.UiScale;
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            float vw = Screen.width / scale, vh = Screen.height / scale;
            GUI.depth = -1002;

            // the default skin's scrollbar, in our colours while we draw (put back after)
            var skin = GUI.skin;
            var oldBar = skin.verticalScrollbar; var oldThumb = skin.verticalScrollbarThumb;
            skin.verticalScrollbar = _bar; skin.verticalScrollbarThumb = _barThumb;
            try
            {
                if (_open)
                {
                    float w = Mathf.Min(1240f, vw - 40f), h = Mathf.Min(820f, vh - 40f);
                    _window = new Rect((vw - w) / 2f, (vh - h) / 2f, w, h);
                    GUI.Window(WindowId, _window, Draw, GUIContent.none, _windowStyle);
                }
                else if (ModSync.ShowWindow)
                {
                    float w = Mathf.Min(860f, vw - 40f), h = Mathf.Min(600f, vh - 40f);
                    _hostWindow = new Rect((vw - w) / 2f, (vh - h) / 2f, w, h);
                    GUI.Window(HostWindowId, _hostWindow, DrawHost, GUIContent.none, _windowStyle);
                }
            }
            finally { skin.verticalScrollbar = oldBar; skin.verticalScrollbarThumb = oldThumb; }
        }

        // ------------------------------------------------------------------ the Mods page

        private void Draw(int id)
        {
            float w = _window.width, h = _window.height;
            GUI.Label(new Rect(0, 0, w, 46), "Mods", _winTitle);
            const float footer = 104f;
            float listW = 420f, bodyH = h - 46f - footer;

            // ---- left: the list
            GUI.Box(new Rect(16, 46, listW, bodyH), GUIContent.none, _panel);
            GUILayout.BeginArea(new Rect(26, 54, listW - 20, bodyH - 16));
            _listScroll = GUILayout.BeginScrollView(_listScroll);
            Item(Plugin.Guid, $"Santhai Co-op {Plugin.Version}");
            GUILayout.Space(10);
            GUILayout.Label($"Mods ({ModLoader.Mods.Count})", _dim);
            if (ModLoader.Mods.Count == 0) GUILayout.Label(Lang.T("ยังไม่มี", "None yet"), _dim);
            foreach (var m in ModLoader.Mods)
            {
                GUILayout.BeginHorizontal();
                string key = m.Plugins.Count > 0 ? m.Plugins[0].Metadata.GUID : "mod:" + m.Name;
                string st = ModLoader.Pending.Contains(m.Name) ? Lang.T(" · ใหม่", " · new") : m.State == ModLoader.State.Loaded ? "" :
                            m.State == ModLoader.State.Off ? (m.Enabled ? Lang.T(" · ใหม่", " · new") : Lang.T(" · ปิด", " · off")) : m.State == ModLoader.State.Failed ? Lang.T(" · ผิดพลาด", " · error") : Lang.T(" · ข้าม", " · skipped");
                bool on = GUILayout.Toggle(m.Enabled, GUIContent.none, _check);
                if (on != m.Enabled) ModLoader.SetEnabled(m, on);
                Item(key, m.Name + st, GUILayout.Width(listW - 100));
                GUILayout.EndHorizontal();
            }
            foreach (var p in ModLoader.Pending.Where(n => ModLoader.Find(n) == null))
                GUILayout.Label(Lang.T($"{p} · ใหม่", $"{p} · new"), _label);
            var others = Chainloader.PluginInfos.Values.Where(p => p != null && p.Metadata != null && p.Metadata.GUID != Plugin.Guid && !ModLoader.FromModsFolder.Contains(p.Metadata.GUID))
                                                   .OrderBy(p => p.Metadata.Name).ToList();
            if (others.Count > 0)
            {
                GUILayout.Space(10);
                GUILayout.Label($"BepInEx\\plugins ({others.Count})", _dim);
                foreach (var p in others) Item(p.Metadata.GUID, $"{p.Metadata.Name} {p.Metadata.Version}");
            }
            GUILayout.EndScrollView();
            GUILayout.EndArea();

            // ---- right: the chosen one
            float rx = 16 + listW + 12, rw = w - rx - 16;
            GUI.Box(new Rect(rx, 46, rw, bodyH), GUIContent.none, _panel);
            GUILayout.BeginArea(new Rect(rx + 12, 54, rw - 24, bodyH - 16));
            _setScroll = GUILayout.BeginScrollView(_setScroll);
            DrawSelected();
            GUILayout.EndScrollView();
            GUILayout.EndArea();

            // ---- bottom: the hovered setting's description, then the buttons
            string tip = GUI.tooltip;
            GUI.Label(new Rect(18, h - footer + 6, w - 36, 44), string.IsNullOrEmpty(tip) ? (ModLoader.ChangedSinceStart ? Lang.T("ต้องเปิดเกมใหม่", "Restart the game to apply") : "") : tip,
                      string.IsNullOrEmpty(tip) ? _label : _dim);
            GUILayout.BeginArea(new Rect(16, h - 56, w - 32, 44));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Lang.T("เปิดโฟลเดอร์", "Open folder"), _buttonC, GUILayout.Width(180), GUILayout.Height(42))) ModLoader.OpenFolder();
            if (GUILayout.Button(Lang.T("รีเฟรช", "Refresh"), _buttonC, GUILayout.Width(120), GUILayout.Height(42))) ModLoader.LookAgain();
            if (ModSync.HasList && GUILayout.Button(Lang.T("Mods ของ host", "Host's mods"), _buttonC, GUILayout.Width(190), GUILayout.Height(42))) { _open = false; ModSync.Reopen(); }
            if (Plugin.DebugUnlocked.Value && !ModSync.HasList && ModLoader.Mods.Count > 0 &&
                GUILayout.Button(Lang.T("ทดสอบโหลด", "Test download"), _buttonC, GUILayout.Width(170), GUILayout.Height(42))) { _open = false; ModSync.SelfTest(); }
            GUILayout.FlexibleSpace();
            if (ModLoader.ChangedSinceStart && GUILayout.Button(Lang.T("ปิดเกม", "Quit game"), _off, GUILayout.Width(130), GUILayout.Height(42))) Application.Quit();
            if (GUILayout.Button(Lang.T("กลับ", "Back"), _buttonC, GUILayout.Width(130), GUILayout.Height(42))) Toggle();
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }

        private void Item(string key, string text, params GUILayoutOption[] opts)
        {
            var o = new List<GUILayoutOption>(opts) { GUILayout.Height(34) };
            if (GUILayout.Button(text, key == _selected ? _sel : _button, o.ToArray())) { _selected = key; _edit.Clear(); _setScroll = Vector2.zero; }
        }

        private void DrawSelected()
        {
            if (_selected.StartsWith("mod:"))
            {
                var m = ModLoader.Mods.FirstOrDefault(x => "mod:" + x.Name == _selected);
                if (m == null) return;
                GUILayout.Label(m.Name, _title);
                GUILayout.Label(StateText(m), _label);
                if (!string.IsNullOrEmpty(m.Why)) GUILayout.Label(m.Why, _dim);
                return;
            }
            if (!Chainloader.PluginInfos.TryGetValue(_selected, out var info) || info == null || info.Metadata == null) return;
            GUILayout.Label($"{info.Metadata.Name} {info.Metadata.Version}", _title);
            var mod = ModLoader.Mods.FirstOrDefault(x => x.Plugins.Contains(info));
            if (mod != null && (mod.State != ModLoader.State.Loaded || !mod.Enabled || !string.IsNullOrEmpty(mod.Why)))
            {
                GUILayout.Label(StateText(mod), _label);
                if (!string.IsNullOrEmpty(mod.Why)) GUILayout.Label(mod.Why, _dim);
            }
            // (not "info.Instance != null": when the game tears down BepInEx's object a plugin's component reads as null to
            //  Unity, but its settings are still there; co-op itself lives on its own object)
            var inst = info.Instance;
            var cfg = !ReferenceEquals(inst, null) ? inst.Config : null;
            if (info.Metadata.GUID == Plugin.Guid && Plugin.Cfg != null) cfg = Plugin.Cfg;
            bool ours = info.Metadata.GUID == Plugin.Guid;
            var entries = cfg == null ? new List<KeyValuePair<ConfigDefinition, ConfigEntryBase>>()
                : cfg.Where(k => !(ours && (k.Key.Section == "Debug" || SetElsewhere.Contains(k.Key.Key)))) // (Debug: /ilovekhaichiaro, then F8)
                     .OrderBy(k => k.Key.Section).ThenBy(k => k.Key.Key).ToList();
            if (entries.Count == 0) { GUILayout.Space(6); GUILayout.Label(Lang.T("ไม่มีค่าให้ตั้ง", "No settings"), _dim); return; }
            string section = null;
            foreach (var kv in entries)
            {
                var e = kv.Value;
                if (kv.Key.Section != section)
                {
                    section = kv.Key.Section;
                    GUILayout.Space(10);
                    GUILayout.Label(section, _title);
                }
                try { DrawEntry(e); }
                catch (Exception ex) { GUILayout.Label($"{e.Definition.Key}: {ex.Message}", _dim); }
            }
        }

        private static string StateText(ModLoader.Mod m)
        {
            if (ModLoader.Pending.Contains(m.Name)) return Lang.T("ใหม่จาก host: ใช้ได้หลังเปิดเกมใหม่", "New from the host: works after a restart");
            switch (m.State)
            {
                case ModLoader.State.Loaded: return m.Enabled ? Lang.T("โหลดแล้ว", "Loaded") : Lang.T("จะปิดหลังเปิดเกมใหม่", "Turns off after a restart");
                case ModLoader.State.Off: return m.Enabled ? Lang.T("ใช้ได้หลังเปิดเกมใหม่", "Works after a restart") : Lang.T("ปิดอยู่", "Off");
                case ModLoader.State.Failed: return Lang.T("โหลดไม่ได้", "Failed to load");
                default: return Lang.T("ข้าม", "Skipped");
            }
        }

        private void DrawEntry(ConfigEntryBase e)
        {
            GUILayout.BeginHorizontal();
            string desc = e.Description != null ? e.Description.Description : "";
            GUILayout.Label(new GUIContent(e.Definition.Key, desc), _row, GUILayout.Width(280), GUILayout.Height(34));
            var type = e.SettingType;
            var acc = e.Description != null ? e.Description.AcceptableValues : null;
            if (type == typeof(bool))
            {
                bool v = (bool)e.BoxedValue;
                bool nv = GUILayout.Toggle(v, new GUIContent("", desc), _check);
                if (nv != v) e.BoxedValue = nv;
            }
            else if (type.IsEnum && !type.IsDefined(typeof(FlagsAttribute), false))
            {
                if (GUILayout.Button(new GUIContent(e.BoxedValue.ToString(), desc), _button, GUILayout.MinWidth(160), GUILayout.Height(32)))
                {
                    var vals = Enum.GetValues(type);
                    int i = Array.IndexOf(vals, e.BoxedValue);
                    e.BoxedValue = vals.GetValue((i + 1) % vals.Length);
                }
            }
            else if (acc != null && acc.GetType().IsGenericType && acc.GetType().GetGenericTypeDefinition() == typeof(AcceptableValueRange<>) &&
                     (type == typeof(int) || type == typeof(float)))
            {
                float min = Convert.ToSingle(acc.GetType().GetProperty("MinValue").GetValue(acc, null));
                float max = Convert.ToSingle(acc.GetType().GetProperty("MaxValue").GetValue(acc, null));
                float cur = Convert.ToSingle(e.BoxedValue);
                GUILayout.BeginVertical(GUILayout.Width(220));
                float nv = GUILayout.HorizontalSlider(cur, min, max, _slider, _thumb, GUILayout.Width(220));
                GUILayout.EndVertical();
                GUILayout.Label(type == typeof(int) ? Mathf.RoundToInt(nv).ToString() : nv.ToString("0.00"), _row, GUILayout.Width(70), GUILayout.Height(34));
                if (type == typeof(int)) { int iv = Mathf.RoundToInt(nv); if (iv != (int)e.BoxedValue) e.BoxedValue = iv; }
                else { nv = Mathf.Round(nv * 100f) / 100f; if (Math.Abs(nv - cur) > 0.0001f) e.BoxedValue = nv; }
            }
            else
            {
                string cur = e.GetSerializedValue();
                if (!_edit.TryGetValue(e, out var txt)) txt = cur;
                txt = GUILayout.TextField(txt ?? "", _field, GUILayout.MinWidth(200), GUILayout.Height(32));
                _edit[e] = txt;
                if (txt != cur && GUILayout.Button(Lang.T("ใช้", "Apply"), _on, GUILayout.Width(70), GUILayout.Height(32)))
                {
                    try { e.SetSerializedValue(txt); } catch { }
                    _edit.Remove(e);
                }
            }
            if (!Equals(e.BoxedValue, e.DefaultValue) && GUILayout.Button(Lang.T("ค่าเดิม", "Default"), _button, GUILayout.Width(90), GUILayout.Height(32)))
            {
                e.BoxedValue = e.DefaultValue;
                _edit.Remove(e);
            }
            GUILayout.EndHorizontal();
            GUILayout.Space(2);
        }

        // ------------------------------------------------------------------ the host's mods (a guest who just joined)

        private void DrawHost(int id)
        {
            float w = _hostWindow.width, h = _hostWindow.height;
            GUI.Label(new Rect(0, 0, w, 46), Lang.T("Mods ของ " + ModSync.HostName, ModSync.HostName + "'s mods"), _winTitle);
            const float footer = 110f;
            float bodyH = h - 46f - footer;
            GUI.Box(new Rect(16, 46, w - 32, bodyH), GUIContent.none, _panel);
            GUILayout.BeginArea(new Rect(26, 54, w - 52, bodyH - 16));
            _hostScroll = GUILayout.BeginScrollView(_hostScroll);
            foreach (var r in ModSync.Rows)
            {
                GUILayout.BeginHorizontal();
                if (r.CanPick && !ModSync.Busy)
                    r.Picked = GUILayout.Toggle(r.Picked, GUIContent.none, _check);
                else GUILayout.Space(38);
                GUILayout.Label(r.Title, _row, GUILayout.Height(34));
                GUILayout.FlexibleSpace();
                GUILayout.Label(ModSync.StatusText(r), _row, GUILayout.Height(34));
                GUILayout.EndHorizontal();
            }
            GUILayout.EndScrollView();
            GUILayout.EndArea();

            GUI.Label(new Rect(18, h - footer + 6, w - 36, 44), ModSync.FooterText, _dim);
            GUILayout.BeginArea(new Rect(16, h - 56, w - 32, 44));
            GUILayout.BeginHorizontal();
            if (ModSync.CanStart && GUILayout.Button(Lang.T("โหลด", "Download"), _on, GUILayout.Width(160), GUILayout.Height(42))) ModSync.Start();
            GUILayout.FlexibleSpace();
            if (ModLoader.Pending.Count > 0 && !ModSync.Busy && GUILayout.Button(Lang.T("ปิดเกม", "Quit game"), _off, GUILayout.Width(130), GUILayout.Height(42))) Application.Quit();
            if (GUILayout.Button(ModSync.Busy ? Lang.T("ซ่อน", "Hide") : Lang.T("ข้าม", "Skip"), _buttonC, GUILayout.Width(130), GUILayout.Height(42))) ModSync.Hide();
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }
    }
}
