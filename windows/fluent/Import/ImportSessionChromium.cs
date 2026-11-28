using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SakerBrowser;

internal static class ImportSessionChromium
{
    internal const string Revision = "a4a389ea3bf009efff920c3c77e3fac751354f5f";
    const int MaxBytes = 32 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly UnicodeEncoding Utf16 = new(false, false, true);
    static InvalidDataException Bad() => new("Unsupported or invalid Chromium session snapshot.");

    // Caller schedules this bounded, synchronous capture/parser on a worker. Holding
    // FileShare.Read denies native writers and replacement until replay has completed.
    internal static ImportedSessionPreview Preview(string absoluteSessionFile, CancellationToken ct = default)
    {
        if (!Path.IsPathFullyQualified(absoluteSessionFile)) throw Bad();
        string path = Path.GetFullPath(absoluteSessionFile);
        var match = Regex.Match(Path.GetFileName(path), @"\ASession_([0-9]{1,20})\z", RegexOptions.CultureInvariant);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out long stamp) || stamp <= 0) throw Bad();
        GuardPath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        AuthenticatePath(stream.SafeFileHandle, path);
        string identity = Identity(stream.SafeFileHandle);
        var before = new FileInfo(path);
        long length = stream.Length;
        DateTime write = before.LastWriteTimeUtc;
        DateTime created = before.CreationTimeUtc;
        if (length < 8 || length > MaxBytes) throw Bad();
        byte[] bytes = new byte[checked((int)length)];
        try
        {
            int read = 0;
            while (read < bytes.Length) { ct.ThrowIfCancellationRequested(); int n = stream.Read(bytes, read, Math.Min(65536, bytes.Length - read)); if (n == 0) throw Bad(); read += n; }
            if (stream.ReadByte() != -1) throw Bad();
            string hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var source = new ImportedSessionSource(path, hash, length, new DateTimeOffset(write), DateTimeOffset.UtcNow,
                match.Groups[1].Value, Revision, 3, 0, identity);
            var result = Parse(bytes, source, ct);
            before.Refresh(); GuardPath(path);
            AuthenticatePath(stream.SafeFileHandle, path);
            if (Identity(stream.SafeFileHandle) != identity || stream.Length != length || before.Length != length || before.LastWriteTimeUtc != write || before.CreationTimeUtc != created) throw Bad();
            stream.Position = 0;
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), Convert.FromHexString(hash))) throw Bad();
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    static void GuardPath(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw Bad();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation
    {
        internal uint Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    static string Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw new IOException("Unable to authenticate session source identity.");
        return $"{info.Volume:x8}:{info.IndexHigh:x8}{info.IndexLow:x8}";
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    static void AuthenticatePath(SafeFileHandle handle, string expected)
    {
        var path = new StringBuilder(32768);
        uint count = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
        if (count == 0 || count >= path.Capacity) throw Bad();
        string actual = path.ToString();
        if (actual.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) actual = @"\\" + actual[8..];
        else if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual[4..];
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) throw Bad();
    }

    sealed class Tab(int id)
    {
        internal int Id = id, Window, Visual = -1, Selected = -1;
        internal bool Pinned;
        internal string? Group, Split, Guid, UA, App;
        internal DateTimeOffset? Active;
        internal SortedDictionary<int, ImportedSessionNavigation> Nav = new();
    }
    sealed class Window(int id)
    {
        internal int Id = id, Type = -1, Selected = -1;
        internal int? X, Y, W, H, Show;
        internal bool All;
        internal string? Workspace, Title, App;
    }
    static IReadOnlyList<T> Frozen<T>(IEnumerable<T> values) => Array.AsReadOnly(values.ToArray());
    static DateTimeOffset? Time(long micros)
    {
        if (micros == 0) return null;
        try { return DateTimeOffset.FromFileTime(checked(micros * 10)); } catch (ArgumentOutOfRangeException) { throw Bad(); } catch (OverflowException) { throw Bad(); }
    }
    static string? SafeUrl(string value)
    {
        if (value.Length > 32768 || value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out var u)
            || (u.Scheme != "http" && u.Scheme != "https") || u.UserInfo.Length != 0 || string.IsNullOrEmpty(u.Host)) return null;
        return u.AbsoluteUri.Length <= 32768 ? u.AbsoluteUri : null;
    }

    static ImportedSessionPreview Parse(byte[] data, ImportedSessionSource source, CancellationToken ct)
    {
        var d = data.AsSpan();
        if (BinaryPrimitives.ReadUInt32LittleEndian(d) != 0x53534e53 || BinaryPrimitives.ReadInt32LittleEndian(d[4..]) != 3) throw Bad();
        var tabs = new Dictionary<int, Tab>(); var windows = new Dictionary<int, Window>();
        var groups = new Dictionary<string, ImportedSessionGroup>(); var splits = new Dictionary<string, ImportedSessionSplit>();
        int active = 0, commands = 0, omitted = 0, metadata = 0; bool marker = false;
        Tab T(int id) { if (id <= 0) throw Bad(); if (!tabs.TryGetValue(id, out var t)) { if (tabs.Count >= 5000) throw Bad(); tabs.Add(id, t = new(id)); } return t; }
        Window W(int id) { if (id <= 0) throw Bad(); if (!windows.TryGetValue(id, out var w)) { if (windows.Count >= 64) throw Bad(); windows.Add(id, w = new(id)); } return w; }
        void Prune(Tab t, int index, int count)
        {
            if (index < 0 || count <= 0 || (long)index + count > int.MaxValue) throw Bad();
            int end = index + count;
            t.Selected = t.Selected >= index && t.Selected < end ? index - 1 : t.Selected >= end ? t.Selected - count : t.Selected;
            t.Nav = new(t.Nav.Values.Where(n => n.Index < index || n.Index >= end).Select(n => n.Index >= end ? n with { Index = n.Index - count } : n).ToDictionary(n => n.Index));
        }
        for (int offset = 8; offset < d.Length;)
        {
            ct.ThrowIfCancellationRequested();
            if (++commands > 100000 || d.Length - offset < 2) throw Bad();
            int n = BinaryPrimitives.ReadUInt16LittleEndian(d[offset..]); offset += 2;
            if (n < 1 || n > d.Length - offset) throw Bad();
            int id = d[offset]; var p = d.Slice(offset + 1, n - 1); offset += n;
            if (id == 255) { if (p.Length != 0 || marker) throw Bad(); marker = true; continue; }
            int I(int at) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset - n + 1 + at, 4));
            int payloadLength = p.Length;
            void Size(int size) { if (payloadLength != size) throw Bad(); }
            // Fixed structs below use the pinned Windows native ABI, not Pickle alignment.
            switch (id)
            {
                case 0: Size(8); W(I(0)); T(I(4)).Window = I(0); break;
                case 2: Size(8); T(I(0)).Visual = I(4); break;
                case 5: Size(8); { var t = T(I(0)); foreach (int k in t.Nav.Keys.Where(k => k >= I(4)).ToArray()) t.Nav.Remove(k); } break;
                case 7: Size(8); T(I(0)).Selected = I(4); break;
                case 8: Size(8); W(I(0)).Selected = I(4); break;
                case 9: Size(8); if (I(4) < 0 || I(4) > 4) throw Bad(); W(I(0)).Type = I(4); break;
                case 10: case 14:
                    Size(24); { var w = W(I(0)); w.X = I(4); w.Y = I(8); w.W = I(12); w.H = I(16); if (w.W < 0 || w.H < 0 || (id == 10 && p[20] > 1)) throw Bad(); w.Show = id == 10 ? (p[20] == 0 ? 1 : 3) : I(20); if (w.Show is not (1 or 2 or 3 or 5 or 6 or 7)) throw Bad(); } break;
                case 11: Size(8); Prune(T(I(0)), 0, I(4)); break;
                case 12: Size(8); if (p[4] > 1) throw Bad(); T(I(0)).Pinned = p[4] != 0; break;
                case 16: case 17: Size(16); if (id == 16) tabs.Remove(I(0)); else windows.Remove(I(0)); break;
                case 20: Size(4); active = I(0); break;
                case 21: Size(16); T(I(0)).Active = Time(BinaryPrimitives.ReadInt64LittleEndian(p[8..])); break;
                case 24: Size(12); Prune(T(I(0)), I(4), I(8)); break;
                case 25: case 36:
                    Size(32); if (p[24] > 1) throw Bad(); string? token = p[24] == 0 ? null : Token(p[8..24]); if (id == 25) T(I(0)).Group = token; else T(I(0)).Split = token; break;
                case 32: Size(8); if (p[4] > 1) throw Bad(); W(I(0)).All = p[4] != 0; break;
                default:
                    var r = new Pickle(p);
                    switch (id)
                    {
                        case 6:
                            var tab = T(r.Int()); int index = r.Int(); if (index < 0) throw Bad();
                            string url = r.Text(), title = r.Text16(); r.SkipString(); omitted++; int transition = r.Int();
                            bool post = false, ua = false; DateTimeOffset? time = null; int? status = null;
                            if (!r.End) post = (r.Int() & 1) != 0;
                            if (!r.End) { r.SkipString(); omitted++; }
                            if (!r.End) r.Int();
                            if (!r.End) { r.SkipString(); omitted++; }
                            if (!r.End) ua = r.Bool();
                            if (!r.End) time = Time(r.Long());
                            if (!r.End) { r.SkipString(true); omitted++; }
                            if (!r.End) status = r.Int();
                            if (!r.End) r.Int();
                            if (!r.End) { int count = r.Count(1024); for (int j = 0; j < count; j++) { r.SkipString(); r.SkipString(); omitted++; } }
                            for (int j = 0; j < 3 && !r.End; j++) r.Long();
                            if (!r.End && r.Int() != 0) throw Bad();
                            tab.Nav[index] = new(index, url, title, transition, post, ua, time, status);
                            if (tab.Nav.Count > 1000) throw Bad(); break;
                        case 13: T(r.Int()).App = r.Text(); break;
                        case 15: W(r.Int()).App = r.Text(); break;
                        case 18: T(r.Int()).UA = r.Text(); break;
                        case 19: T(r.Int()); r.SkipString(); omitted++; break;
                        case 23: W(r.Int()).Workspace = r.Text(); break;
                        case 27:
                            string g = r.Token(); string gt = r.Text16(); uint color = unchecked((uint)r.Int()); bool collapsed = !r.End && r.Bool();
                            string? saved = !r.End && r.Bool() ? r.Text() : null; if (saved != null && !Guid.TryParse(saved, out _)) throw Bad();
                            groups[g] = new(g, gt, color, collapsed, saved); break;
                        case 28: var t = T(r.Int()); t.Guid = r.Text(); if (!Guid.TryParse(t.Guid, out _)) throw Bad(); break;
                        case 29: T(r.Int()).UA = r.Text(); if (r.Bool()) { r.SkipString(); omitted++; } break;
                        case 30: T(r.Int()); int items = r.Count(1024); for (int j = 0; j < items; j++) { r.SkipString(); r.SkipString(); omitted++; } break;
                        case 31: W(r.Int()).Title = r.Text(); break;
                        case 33: T(r.Int()); r.SkipString(); r.SkipString(); omitted++; break;
                        case 34: W(r.Int()); r.SkipString(); r.SkipString(); omitted++; break;
                        case 35: r.SkipString(); omitted++; break;
                        case 37: string s = r.Token(); double ratio = r.Double(); string layout = r.Text(); if (!double.IsFinite(ratio) || ratio <= 0 || ratio >= 1 || layout is not ("Horizontal" or "Vertical")) throw Bad(); splits[s] = new(s, ratio, layout); break;
                        default: throw Bad();
                    }
                    if (!r.End) throw Bad();
                    metadata = checked(metadata + r.DecodedBytes);
                    break;
            }
            if (metadata > 8 * 1024 * 1024 || groups.Count > 500 || splits.Count > 500) throw Bad();
        }
        if (!marker) throw Bad();
        var exclusions = new List<ImportedSessionExclusion>(); var result = new List<ImportedSessionWindow>(); var excludedWindows = new List<ImportedSessionWindow>(); int total = 0;
        foreach (var w in windows.Values.OrderBy(w => w.Id))
        {
            var output = new List<ImportedSessionTab>();
            foreach (var t in tabs.Values.Where(t => t.Window == w.Id).OrderBy(t => t.Visual).ThenBy(t => t.Id))
            {
                if (w.Type != 0 || !string.IsNullOrEmpty(w.App) || !string.IsNullOrEmpty(t.App)) { exclusions.Add(new(t.Id, null, "non-normal-or-app-window/tab")); continue; }
                var nav = new List<ImportedSessionNavigation>();
                foreach (var n in t.Nav.Values) { string? url = SafeUrl(n.Url); if (url == null) exclusions.Add(new(t.Id, n.Index, "unsafe-internal-or-unsupported-url")); else nav.Add(n with { Url = url }); }
                // Never retarget an excluded current entry to an older eligible URL.
                var current = t.Nav.Values.FirstOrDefault(n => n.Index >= t.Selected) ?? t.Nav.Values.LastOrDefault();
                if (current == null || !nav.Any(n => n.Index == current.Index)) { exclusions.Add(new(t.Id, null, "no-eligible-current-navigation")); continue; }
                if (++total > 500) throw Bad();
                output.Add(new(t.Id, t.Visual, t.Pinned, t.Selected, current.Index, Frozen(nav), t.Group, t.Split, t.Guid, t.UA, t.Active));
            }
            var selected = output.FirstOrDefault(t => t.VisualIndex == w.Selected);
            var description = new ImportedSessionWindow(w.Id, w.Type, w.Selected, selected?.SourceId, w.Id == active, w.X, w.Y, w.W, w.H, w.Show, w.Workspace, w.Title, w.All, Frozen(output));
            if (output.Count == 0) excludedWindows.Add(description); else result.Add(description);
        }
        foreach (var t in tabs.Values.Where(t => !windows.ContainsKey(t.Window))) exclusions.Add(new(t.Id, null, "missing-or-closed-window"));
        return new(source with { CommandCount = commands }, Frozen(result), Frozen(groups.Values.OrderBy(g => g.Token)), Frozen(splits.Values.OrderBy(s => s.Token)), Frozen(exclusions), omitted,
            Frozen(new[] { "URL-only snapshot; page state, POST/form data, referrers, storage identifiers and opaque extra data are not retained.", "Selected cleartext snapshot is not proof of the source browser's authoritative current session. No navigation was performed." }), active, Frozen(excludedWindows));
    }

    static string Token(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);
    ref struct Pickle
    {
        ReadOnlySpan<byte> data; int position;
        internal int DecodedBytes { get; private set; }
        internal Pickle(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 4) throw Bad(); int payload = BinaryPrimitives.ReadInt32LittleEndian(bytes); int header = bytes.Length - payload;
            if (payload < 0 || header != 4 || (payload & 3) != 0) throw Bad(); data = bytes[4..]; position = 0; DecodedBytes = 0;
        }
        internal bool End => position == data.Length;
        ReadOnlySpan<byte> Take(int n) { if (n < 0 || n > data.Length - position) throw Bad(); var value = data.Slice(position, n); int aligned = checked((n + 3) & ~3); if (aligned > data.Length - position) throw Bad(); position += aligned; return value; }
        internal int Int() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal int Count(int max) { int n = Int(); if (n < 0 || n > max) throw Bad(); return n; }
        internal long Long() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));
        internal double Double() => BitConverter.Int64BitsToDouble(Long());
        internal bool Bool() { byte b = Take(1)[0]; if (b > 1) throw Bad(); return b != 0; }
        internal string Text() { var b = Take(Count(32768)); try { string s = Utf8.GetString(b); DecodedBytes += s.Length * 2; if (s.Any(c => c == '\0' || (char.IsControl(c) && c != '\t' && c != '\n' && c != '\r'))) throw Bad(); return s; } catch (DecoderFallbackException) { throw Bad(); } }
        internal string Text16() { var b = Take(checked(Count(16384) * 2)); try { string s = Utf16.GetString(b); DecodedBytes += s.Length * 2; if (s.Any(c => c == '\0' || (char.IsControl(c) && c != '\t' && c != '\n' && c != '\r'))) throw Bad(); return s; } catch (DecoderFallbackException) { throw Bad(); } }
        internal void SkipString(bool wide = false) { int n = Count(65535); Take(checked(n * (wide ? 2 : 1))); }
        internal string Token() => ImportSessionChromium.Token(Take(16));
    }
}
