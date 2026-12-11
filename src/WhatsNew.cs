using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

// What changed in each version, shown once in a window after an update. The text is WHATSNEW.md of the repository,
// embedded in the launcher by build.py: a line "## 1.0.9" starts that version's section. The launcher remembers the
// last version whose notes it showed in seen-version.txt of its profile folder. After an update the first start shows
// every section newer than that, the newest first; a first install shows nothing. A PC that ran a version from
// before this window existed has no such file: an older version's folder under "updates" (written by every start
// that checks for updates) together with the saved game folder (written when the player first joined or hosted) tells
// it apart from a first install, and it is shown the current version's section only. The updates folder alone would
// not do: an older launcher started for the first time writes it and updates at once, before its lobby ever opened.
static class WhatsNew {
    public sealed class Entry { public Version Version; public string Text; }
    public static List<Entry> Parse(string notes) {
        var all = new List<Entry>();
        Entry open = null; var body = new StringBuilder();
        Action close = () => { if (open != null) { open.Text = body.ToString().Trim().Replace("\n", Environment.NewLine); all.Add(open); } body.Length = 0; };
        foreach (string raw in (notes ?? "").Replace("\r", "").Split('\n')) {
            var head = Regex.Match(raw, @"^## (\d+\.\d+\.\d+)\s*$");
            if (head.Success) { close(); open = new Entry { Version = new Version(head.Groups[1].Value) }; }
            else if (open != null) body.Append(raw).Append('\n');
        }
        close();
        return all.OrderByDescending(e => e.Version).ToList();
    }
    // seen: the version whose notes were shown last, null when none is recorded. ranBefore: an older version ran here.
    public static List<Entry> Pending(List<Entry> all, Version current, Version seen, bool ranBefore) {
        if (seen == null) return ranBefore ? all.Where(e => e.Version == current).ToList() : new List<Entry>();
        return all.Where(e => e.Version > seen && e.Version <= current).ToList();
    }
    public static string SeenPath(string profile) { return Path.Combine(profile, "seen-version.txt"); }
    public static Version Seen(string profile) {
        try { Version v; return Version.TryParse(File.ReadAllText(SeenPath(profile)).Trim(), out v) ? v : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
    public static bool RanBefore(string profile, Version current) {
        string updates = Path.Combine(profile, "updates");
        if (!Directory.Exists(updates) || !File.Exists(Path.Combine(profile, "game-dir"))) return false;
        Version v;
        return Directory.GetDirectories(updates).Any(d => Version.TryParse(Path.GetFileName(d), out v) && v < current);
    }
    public static void Mark(string profile, Version current) {
        Directory.CreateDirectory(profile);
        File.WriteAllText(SeenPath(profile), current.ToString(3));
    }
    public static string Notes() {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("WHATSNEW.md")) {
            if (s == null) return "";
            using (var r = new StreamReader(s, Encoding.UTF8)) return r.ReadToEnd();
        }
    }
    // What the window says: each version's number, then its section.
    public static string Compose(List<Entry> entries) {
        return string.Join(Environment.NewLine + Environment.NewLine, entries.Select(e => "v" + e.Version.ToString(3) + Environment.NewLine + e.Text));
    }
    // Called when the lobby is first shown. A problem here (an unreadable profile, a missing section) never keeps the
    // launcher from starting: the window is skipped, and the version is recorded only when that can be done.
    public static void ShowIfUpdated(IWin32Window owner, string profile) {
        try {
            var current = new Version(Release.Version);
            var seen = Seen(profile);
            if (seen != null && seen >= current) return;
            var pending = Pending(Parse(Notes()), current, seen, RanBefore(profile, current));
            if (pending.Count > 0) Show(owner, current, Compose(pending));
            Mark(profile, current);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
    }
    static void Show(IWin32Window owner, Version current, string text) {
        using (var f = Build(current, text)) f.ShowDialog(owner);
    }
    internal static Form Build(Version current, string text) {
        var f = new Form { Text = "YGO區網版 v" + current.ToString(3) + " 更新內容", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                                  StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(520, 400), AutoScaleMode = AutoScaleMode.Dpi, Font = new Font("Microsoft JhengHei UI", 10) };
        {
            var title = new Label { Text = "這次更新的內容", Font = new Font(f.Font, FontStyle.Bold) };
            var box = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = text, BackColor = SystemColors.Window, TabStop = false };
            var ok = new Button { Text = "知道了", DialogResult = DialogResult.OK };
            title.SetBounds(16, 14, 488, 26); box.SetBounds(16, 46, 488, 296); ok.SetBounds(404, 352, 100, 34);
            f.Controls.AddRange(new Control[] { title, box, ok }); f.AcceptButton = ok; f.CancelButton = ok;
            f.Shown += (s, e) => { box.Select(0, 0); ok.Focus(); };
            return f;
        }
    }
}
