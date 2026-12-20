using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Steamworks;
using UnityEngine;

namespace SanthaiCoop
{
    /// <summary>
    /// The host's Mods-folder mods for a guest who joins: the host sends the list (name, plugins, size, a hash of the
    /// .dll files); the guest compares it with its own Mods folder and, if something is missing, different or
    /// switched off, gets a window to pick what to take. Picked mods come from the host in pieces, are checked against
    /// the hash, and wait in Mods\.pending until the next start (<see cref="ModLoader"/> puts them in place before
    /// loading anything). Only mods the host has loaded from its Mods folder are ever sent; names and paths are checked
    /// so nothing is written outside the Mods folder.
    /// </summary>
    internal static class ModSync
    {
        internal enum RowStatus { Missing, Different, Off, Same, Queued, Loading, Done, Failed, HostLacks }

        internal class Row
        {
            public string Name, Title, Hash, Why;
            public bool Single, Picked, WasOff;
            public long Size, Received;
            public int Files, FilesDone;
            public RowStatus Status;
            public bool CanPick => Status == RowStatus.Missing || Status == RowStatus.Different || Status == RowStatus.Off || Status == RowStatus.Failed;
        }

        internal static readonly List<Row> Rows = new List<Row>();
        internal static string HostName = "host";
        internal static bool HasList { get; private set; }
        private static bool _show;
        internal static bool ShowWindow => _show && HasList;
        internal static bool Busy => Rows.Any(r => r.Status == RowStatus.Queued || r.Status == RowStatus.Loading);
        internal static bool CanStart => !Busy && Rows.Any(r => r.CanPick && r.Picked);
        private static float _lastChunk;
        private static bool _loopback; // self-test: host and guest on this machine, no network

        private const int Chunk = 60000;
        private const int ChunksPerFrame = 3;
        private const long MaxFile = 256L * 1024 * 1024;

        private static CoopSession S => CoopSession.Instance;

        internal static void Reopen() { if (HasList) _show = true; }
        internal static void Hide()
        {
            _show = false;
            if (_loopback && !Busy) { _loopback = false; HasList = false; Rows.Clear(); }
        }

        /// <summary>
        /// Test without a friend (Mods page, only with /ilovekhaichiaro=true): our own mods act as the host's and as
        /// missing here, and go through the same list / ask / pieces / check / .pending steps, without the network.
        /// </summary>
        internal static void SelfTest()
        {
            _loopback = true;
            OnList(ListBytes(out _));
            foreach (var r in Rows) if (r.Status == RowStatus.Same || r.Status == RowStatus.Different) { r.Status = RowStatus.Missing; r.Picked = true; }
            Rows.RemoveAll(r => r.Status == RowStatus.HostLacks);
            HostName = Lang.T("ตัวเอง (ทดสอบ)", "Yourself (test)");
            _show = true;
        }

        // ================================================================== checks

        internal static bool SafeName(string n) =>
            !string.IsNullOrEmpty(n) && n.Length <= 100 && !n.StartsWith(".") && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && n.Trim() == n;

        private static bool SafeRel(string rel)
        {
            if (string.IsNullOrEmpty(rel) || rel.Length > 240 || rel.Contains(":") || rel.StartsWith("/") || rel.Contains("\\")) return false;
            foreach (var part in rel.Split('/'))
                if (part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
            return true;
        }

        // ================================================================== host

        private class Send
        {
            public CSteamID To;
            public string Name, Rel, File;
            public bool Single;
            public int Index, Count;
            public byte[] Bytes;
            public int Offset;
        }
        private static readonly Queue<Send> _out = new Queue<Send>();

        private static IEnumerable<ModLoader.Mod> Shared() => ModLoader.Mods.Where(m => m.State == ModLoader.State.Loaded && SafeName(m.Name));

        internal static void SendList(CSteamID to)
        {
            try
            {
                var msg = ListBytes(out var mods);
                SteamTransport.Send(to, msg, msg.Length, reliable: true);
                if (mods.Count > 0) Plugin.Log.LogInfo($"Mods: told {S?.NameOf(to)} about our {mods.Count} mod(s): {string.Join(", ", mods.Select(m => m.Name).ToArray())}.");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Mods: could not send our list: {e.Message}"); }
        }

        private static byte[] ListBytes(out List<ModLoader.Mod> mods)
        {
                mods = Shared().ToList();
                using var ms = new MemoryStream();
                using var w = new BinaryWriter(ms, Encoding.UTF8);
                w.Write((byte)MsgType.ModList);
                w.Write(mods.Count);
                foreach (var m in mods)
                {
                    var files = ModLoader.FilesOf(m.Path, m.Single);
                    string dir = m.Single ? Path.GetDirectoryName(m.Path) : m.Path;
                    long size = files.Sum(f => new FileInfo(Path.Combine(dir, f)).Length);
                    w.Write(m.Name); w.Write(m.Single); w.Write(m.Title); w.Write(size); w.Write(m.Hash); w.Write(files.Count);
                }
                w.Flush();
                return ms.ToArray();
        }

        internal static void OnAsk(CSteamID from, byte[] data)
        {
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
                int n = r.ReadInt32();
                var names = new List<string>();
                for (int i = 0; i < n && i < 200; i++) names.Add(r.ReadString());
                foreach (var name in names)
                {
                    var m = Shared().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                    if (m == null) { Plugin.Log.LogInfo($"Mods: {S?.NameOf(from)} asked for {name}, which we don't share."); continue; }
                    var files = ModLoader.FilesOf(m.Path, m.Single);
                    string dir = m.Single ? Path.GetDirectoryName(m.Path) : m.Path;
                    for (int i = 0; i < files.Count; i++)
                        _out.Enqueue(new Send { To = from, Name = m.Name, Single = m.Single, Rel = files[i], File = Path.Combine(dir, files[i]), Index = i, Count = files.Count });
                    Plugin.Log.LogInfo($"Mods: sending {m.Name} ({files.Count} file(s)) to {S?.NameOf(from)}.");
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Mods: bad request from {S?.NameOf(from)}: {e.Message}"); }
        }

        private static void SendSome()
        {
            int budget = ChunksPerFrame;
            while (budget > 0 && _out.Count > 0)
            {
                var s = _out.Peek();
                if (!_loopback && (S == null || !S.Peers.ContainsKey(s.To.m_SteamID))) { _out.Dequeue(); continue; } // (gone)
                try
                {
                    if (s.Bytes == null)
                    {
                        s.Bytes = File.ReadAllBytes(s.File);
                        if (s.Bytes.LongLength > MaxFile) throw new Exception("file too big");
                    }
                    int len = Math.Min(Chunk, s.Bytes.Length - s.Offset);
                    using var ms = new MemoryStream(len + 256);
                    using var w = new BinaryWriter(ms, Encoding.UTF8);
                    w.Write((byte)MsgType.ModFile);
                    w.Write(s.Name); w.Write(s.Single); w.Write(s.Index); w.Write(s.Count); w.Write(s.Rel);
                    w.Write(s.Bytes.Length); w.Write(s.Offset); w.Write(len);
                    w.Write(s.Bytes, s.Offset, len);
                    w.Flush();
                    var msg = ms.ToArray();
                    if (_loopback) OnFile(msg); else SteamTransport.Send(s.To, msg, msg.Length, reliable: true);
                    s.Offset += len;
                    budget--;
                    if (s.Offset >= s.Bytes.Length) _out.Dequeue();
                }
                catch (Exception e)
                {
                    Plugin.Log.LogWarning($"Mods: could not send {s.Name}/{s.Rel}: {e.Message}");
                    _out.Dequeue();
                }
            }
        }

        // ================================================================== guest

        internal static void OnList(byte[] data)
        {
            try
            {
                var host = new List<Row>();
                using (var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8))
                {
                    int n = r.ReadInt32();
                    for (int i = 0; i < n && i < 200; i++)
                        host.Add(new Row { Name = r.ReadString(), Single = r.ReadBoolean(), Title = r.ReadString(), Size = r.ReadInt64(), Hash = r.ReadString(), Files = r.ReadInt32() });
                }
                Rows.Clear();
                foreach (var h in host)
                {
                    if (!SafeName(h.Name)) continue;
                    var mine = ModLoader.Find(h.Name);
                    if (ModLoader.Pending.Contains(h.Name)) h.Status = RowStatus.Done;
                    else if (mine == null) h.Status = RowStatus.Missing;
                    else if (!string.IsNullOrEmpty(h.Hash) && mine.Hash != h.Hash) h.Status = RowStatus.Different;
                    else if (!mine.Enabled) h.Status = RowStatus.Off;
                    else h.Status = RowStatus.Same;
                    h.Picked = h.CanPick;
                    Rows.Add(h);
                }
                foreach (var m in ModLoader.Mods)
                    if (m.Enabled && m.State == ModLoader.State.Loaded && !host.Any(h => string.Equals(h.Name, m.Name, StringComparison.OrdinalIgnoreCase)))
                        Rows.Add(new Row { Name = m.Name, Title = m.Title, Status = RowStatus.HostLacks });
                HostName = S != null ? S.NameOf(S.HostId) : "host";
                HasList = true;
                _show = Rows.Any(x => x.CanPick);
                Plugin.Log.LogInfo($"Mods: the host has {host.Count} mod(s)" +
                                   (Rows.Count > 0 ? ": " + string.Join(", ", Rows.Select(x => $"{x.Name} ({x.Status})").ToArray()) : "") + ".");
            }
            catch (Exception e) { Plugin.Log.LogWarning($"Mods: could not read the host's list: {e.Message}"); }
        }

        internal static void Start()
        {
            var ask = new List<string>();
            foreach (var r in Rows.Where(x => x.CanPick && x.Picked))
            {
                if (r.Status == RowStatus.Off)
                {
                    var mine = ModLoader.Find(r.Name);
                    if (mine != null) ModLoader.SetEnabled(mine, true);
                    r.Status = RowStatus.Done; r.WasOff = true;
                    continue;
                }
                r.Status = RowStatus.Queued; r.Received = 0; r.FilesDone = 0; r.Why = null;
                try { var d = Path.Combine(ModLoader.DownloadFolder, r.Name); if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
                ask.Add(r.Name);
            }
            if (ask.Count == 0) return;
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write((byte)MsgType.ModAsk);
            w.Write(ask.Count);
            foreach (var n in ask) w.Write(n);
            w.Flush();
            if (_loopback) OnAsk(CSteamID.Nil, ms.ToArray()); else S?.SendToHost(ms.ToArray(), reliable: true);
            _lastChunk = Time.unscaledTime;
            Plugin.Log.LogInfo($"Mods: asked the host for {string.Join(", ", ask.ToArray())}.");
        }

        internal static void OnFile(byte[] data)
        {
            Row row = null;
            try
            {
                using var r = new BinaryReader(new MemoryStream(data, 1, data.Length - 1), Encoding.UTF8);
                string name = r.ReadString();
                bool single = r.ReadBoolean();
                int index = r.ReadInt32(), count = r.ReadInt32();
                string rel = r.ReadString();
                int total = r.ReadInt32(), offset = r.ReadInt32(), len = r.ReadInt32();
                byte[] part = r.ReadBytes(len);

                row = Rows.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (row == null || (row.Status != RowStatus.Queued && row.Status != RowStatus.Loading)) return;
                if (!SafeName(name) || !SafeRel(rel) || (single && !string.Equals(rel, name + ".dll", StringComparison.OrdinalIgnoreCase)) ||
                    total < 0 || total > MaxFile || offset < 0 || len < 0 || part.Length != len || (long)offset + len > total || count != row.Files)
                    throw new Exception($"bad piece ({rel})");
                row.Status = RowStatus.Loading;
                _lastChunk = Time.unscaledTime;

                string root = Path.Combine(ModLoader.DownloadFolder, row.Name);
                string path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!Path.GetFullPath(path).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"bad path ({rel})");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using (var fs = new FileStream(path, offset == 0 ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.Write))
                {
                    if (offset == 0) fs.SetLength(total);
                    fs.Position = offset;
                    fs.Write(part, 0, len);
                }
                row.Received += len;
                if (offset + len >= total) row.FilesDone++;
                if (row.FilesDone >= row.Files) Finish(row, root, single);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning($"Mods: download failed: {e.Message}");
                if (row != null) { row.Status = RowStatus.Failed; row.Why = e.Message; }
            }
        }

        private static void Finish(Row row, string root, bool single)
        {
            string hash = new ModLoader.Mod { Name = row.Name, Path = single ? Path.Combine(root, row.Name + ".dll") : root, Single = single }.Hash;
            if (!string.IsNullOrEmpty(row.Hash) && hash != row.Hash)
            {
                row.Status = RowStatus.Failed; row.Why = Lang.T("ไฟล์ไม่ตรง", "Files don't match");
                Plugin.Log.LogWarning($"Mods: {row.Name} from the host doesn't match its list; not kept.");
                try { Directory.Delete(root, true); } catch { }
                return;
            }
            string pend = Path.Combine(ModLoader.PendingFolder, row.Name);
            if (Directory.Exists(pend)) Directory.Delete(pend, true);
            Directory.CreateDirectory(ModLoader.PendingFolder);
            Directory.Move(root, pend);
            File.WriteAllLines(Path.Combine(pend, ".mod"), new[] { row.Name, single ? "single" : "folder" });
            ModLoader.Pending.Add(row.Name);
            row.Status = RowStatus.Done;
            Plugin.Log.LogInfo($"Mods: {row.Name} downloaded from the host ({row.Received / 1024} KB); it is put in place at the next start.");
        }

        // ================================================================== both

        internal static void Tick()
        {
            if (_out.Count > 0) SendSome();
            var s = S;
            if (HasList && !_loopback && (s == null || !s.InLobby || s.IsHost))
            {
                foreach (var r in Rows) if (r.Status == RowStatus.Queued || r.Status == RowStatus.Loading) { r.Status = RowStatus.Failed; r.Why = Lang.T("หลุดจากห้อง", "Left the room"); }
                HasList = false; _show = false; Rows.Clear();
            }
            if (Busy && Time.unscaledTime - _lastChunk > 30f)
                foreach (var r in Rows) if (r.Status == RowStatus.Queued || r.Status == RowStatus.Loading) { r.Status = RowStatus.Failed; r.Why = Lang.T("host ไม่ตอบ", "No answer from the host"); }
        }

        internal static string StatusText(Row r)
        {
            switch (r.Status)
            {
                case RowStatus.Missing: return Lang.T("ยังไม่มี", "Missing");
                case RowStatus.Different: return Lang.T("ไม่ตรงกับ host", "Different from the host's");
                case RowStatus.Off: return Lang.T("ปิดอยู่", "Off");
                case RowStatus.Same: return Lang.T("มีแล้ว", "Have it");
                case RowStatus.Queued: return Lang.T("รอ...", "Waiting...");
                case RowStatus.Loading: return r.Size > 0 ? $"{Math.Max(0L, Math.Min(100L, r.Received * 100 / r.Size))}%" : "...";
                case RowStatus.Done: return r.WasOff ? Lang.T("เปิดแล้ว", "Turned on") : Lang.T("โหลดแล้ว", "Downloaded");
                case RowStatus.Failed: return string.IsNullOrEmpty(r.Why) ? Lang.T("ไม่สำเร็จ", "Failed") : Lang.T("ไม่สำเร็จ: ", "Failed: ") + r.Why;
                default: return Lang.T("host ไม่มี", "The host doesn't have it");
            }
        }

        internal static string FooterText =>
            Busy ? Lang.T("กำลังโหลด...", "Downloading...") :
            Rows.Any(r => r.Status == RowStatus.Done) || ModLoader.Pending.Count > 0 ? Lang.T("เปิดเกมใหม่เพื่อใช้", "Restart the game to use them") :
            Lang.T("โหลดเฉพาะจาก host ที่ไว้ใจ", "Only download from a host you trust");
    }
}
