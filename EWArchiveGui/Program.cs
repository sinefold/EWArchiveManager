using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Windows.Forms.VisualStyles;

namespace EWArchiveManager
{
    static class Entry
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            Application.Run(new MainForm(baseDir));
        }
    }

    public static class MicCodes
    {
        public static readonly string[] All =
            { "Cl","Ma","Md","Sr","Vt","vCl","vMd","Stg","Hf","Rb","Off" };

        public static readonly Dictionary<string, string> Long = new(StringComparer.Ordinal)
        {
            ["Cl"] = "Close",   ["Ma"] = "Main",          ["Md"] = "Mid",
            ["Sr"] = "Surround",["Vt"] = "Vintage",       ["vCl"] = "Vintage Close",
            ["vMd"] = "Vintage Mid", ["Stg"] = "Stage",   ["Hf"] = "HiFi",
            ["Rb"] = "Ribbon",  ["Off"] = "Offstage",
        };

        public static string LongName(string code) => Long.TryGetValue(code, out var v) ? v : code;

        static readonly HashSet<string> Set = new(All);

        public static string? Of(string folderName)
        {
            var tokens = folderName.Split(new[] { ' ', '_' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var t in tokens)
                if (Set.Contains(t)) return t;
            return null;
        }
    }

    public sealed class FoldGroup
    {
        public string Lib = "";
        public string Instrument = "";
        public string Folder = "";
        public string Code = "";
        public string MainPath = "";
        public string ArchivePath = "";
        public bool DesiredMain;

        public string Key => $"{Lib}|{Instrument}|{Folder}";
    }

    public sealed class Lib
    {
        public string Name = "";
        public string SamplesRoot = "";
        public string[] Locations = Array.Empty<string>();
        public bool Duplicate;
        public List<FoldGroup> MicGroups = new();
        public (int Mics, long Bytes) Ssd;
        public (int Mics, long Bytes) Arc;
    }

    public sealed class Cfg
    {
        public string[] mainRoots { get; set; } = Array.Empty<string>();
        public string archiveRoot { get; set; } = "";
        public string[] excludedLibs { get; set; } = Array.Empty<string>();

        public static Cfg LoadOrCreate(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    return JsonSerializer.Deserialize<Cfg>(File.ReadAllText(path),
                        new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true,
                            ReadCommentHandling = JsonCommentHandling.Skip,
                            AllowTrailingCommas = true,
                        }) ?? throw new InvalidDataException("empty config");
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Config file unreadable ({path}):\n{ex.Message}\n\nA fresh default one will be written.",
                        "Config", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            var def = new Cfg
            {
                mainRoots = new[] { @"F:\Libraries\EW", @"G:\Libraries\EW" },
                archiveRoot = @"E:\EWArchive",
                excludedLibs = new[] { "EW Forbidden Planet", "EW Hollywood Orchestrator" },
            };
            File.WriteAllText(path, JsonSerializer.Serialize(def,
                new JsonSerializerOptions { WriteIndented = true }));
            return def;
        }
    }

    public sealed class PlanItem
    {
        public FoldGroup G = new();
        public string Dir = "";
        public string From = "";
        public string To = "";
        public int Files;
        public long Bytes;

        public string Label =>
            (Dir == "to-archive" ? "SSD -> Archive" : "Archive -> SSD")
            + $"   {(G.Instrument.Length > 0 ? G.Instrument : "(root)")}\\{G.Folder}";
    }

    public static class Engine
    {
        public static List<Lib> Scan(Cfg c, Action<string>? step)
        {
            // walk main roots and the archive mirror, merging by mic key
            var byLib = new SortedDictionary<string, SortedDictionary<string, FoldGroup>>(StringComparer.OrdinalIgnoreCase);

            FoldGroup AddGroup(FoldGroup kid, string side)
            {
                if (!byLib.TryGetValue(kid.Lib, out var g))
                { g = new(StringComparer.Ordinal); byLib[kid.Lib] = g; }
                if (!g.TryGetValue(kid.Key, out var fg))
                {
                    fg = new FoldGroup
                    {
                        Lib = kid.Lib,
                        Instrument = kid.Instrument,
                        Folder = kid.Folder,
                        Code = kid.Code,
                    };
                    g[kid.Key] = fg;
                }
                if (side == "main")
                {
                    fg.MainPath = kid.MainPath;
                    if (fg.ArchivePath.Length == 0) fg.ArchivePath = kid.ArchivePath;
                }
                else fg.ArchivePath = kid.ArchivePath;
                return fg;
            }

            foreach (var root in c.mainRoots)
            {
                if (!Directory.Exists(root)) { step?.Invoke($"main root missing: {root}"); continue; }
                foreach (var libDir in Directory.EnumerateDirectories(root))
                {
                    string name = Path.GetFileName(libDir);
                    if (c.excludedLibs.Contains(name)) continue;
                    string? samplesRoot = Directory.EnumerateDirectories(libDir)
                        .FirstOrDefault(d => Path.GetFileName(d).IndexOf("samples", StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? Directory.EnumerateDirectories(libDir).FirstOrDefault();
                    if (samplesRoot == null) continue;
                    step?.Invoke($"scanning {name}");
                    string mkMain = Path.Combine(c.archiveRoot, name, Path.GetFileName(samplesRoot));
                    foreach (var kid in BfsMics(samplesRoot, name, mkMain))
                        AddGroup(kid, "main");
                }
            }

            if (Directory.Exists(c.archiveRoot))
            {
                foreach (var arcLibDir in Directory.EnumerateDirectories(c.archiveRoot))
                {
                    string name = Path.GetFileName(arcLibDir);
                    if (c.excludedLibs.Contains(name)) continue;
                    step?.Invoke($"scanning archive: {name}");
                    // archive trees often hold a single leftover mic per instrument,
                    // so the >=3-distinct-codes rule would find nothing; use >=1
                    foreach (var mirrorRoot in Directory.EnumerateDirectories(arcLibDir))
                    {
                        string mkArc = Path.Combine(c.archiveRoot, name, Path.GetFileName(mirrorRoot));
                        foreach (var kid in BfsMics(mirrorRoot, name, mkArc, minDistinct: 1))
                            AddGroup(kid, "archive");
                    }
                }
            }
            else step?.Invoke($"archive root missing: {c.archiveRoot}");

            var libs = new List<Lib>();
            foreach (var kv in byLib)
            {
                var lib = new Lib { Name = kv.Key };
                string? sr = null;
                foreach (var root in c.mainRoots)
                {
                    var cand = Path.Combine(root, kv.Key);
                    if (Directory.Exists(cand))
                    {
                        lib.Locations = lib.Locations.Concat(new[] { root.Substring(0, 2) }).ToArray();
                        if (sr == null)
                        {
                            sr = Directory.EnumerateDirectories(cand)
                                .FirstOrDefault(d => Path.GetFileName(d).IndexOf("samples", StringComparison.OrdinalIgnoreCase) >= 0)
                                ?? Directory.EnumerateDirectories(cand).FirstOrDefault();
                        }
                    }
                }
                lib.SamplesRoot = sr ?? "";
                if (lib.Locations.Length > 1) lib.Duplicate = true;
                lib.MicGroups = kv.Value.Values.ToList();
                libs.Add(lib);
            }
            return libs;
        }

        static List<FoldGroup> BfsMics(string treeRoot, string libName, string mkRoot, int minDistinct = 1)
        {
            var outp = new List<FoldGroup>();
            var queue = new Queue<string>();
            queue.Enqueue(treeRoot);
            while (queue.Count > 0)
            {
                var dir = queue.Dequeue();
                var kids = new List<FoldGroup>();
                var childDirs = new List<string>();
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    string fname = Path.GetFileName(sub);
                    var code = MicCodes.Of(fname);
                    if (code != null)
                    {
                        kids.Add(new FoldGroup
                        {
                            Lib = libName,
                            Instrument = dir.Substring(treeRoot.Length).TrimStart('\\').Replace('/', '\\'),
                            Folder = fname,
                            Code = code,
                            MainPath = sub,
                            ArchivePath = Path.Combine(mkRoot, dir.Substring(treeRoot.Length).TrimStart('\\'), fname),
                        });
                    }
                    else childDirs.Add(sub);
                }
                if (kids.Select(k => k.Code).Distinct().Count() >= minDistinct)
                {
                    outp.AddRange(kids);
                    continue;
                }
                foreach (var s in childDirs) queue.Enqueue(s);
            }
            return outp;
        }

        public static (int files, long bytes) StatPath(string path)
        {
            int n = 0; long b = 0;
            if (!Directory.Exists(path)) return (0, 0);
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { b += new FileInfo(f).Length; n++; } catch { }
            }
            return (n, b);
        }

        public static (int files, long bytes) UnionOf(string from, string to)
        {
            var sm = ToDict(from);
            var dm = ToDict(to);
            int files = 0; long bytes = 0;
            foreach (var kv in sm) { files++; bytes += kv.Value; }
            foreach (var kv in dm) if (!sm.ContainsKey(kv.Key)) { files++; bytes += kv.Value; }
            return (files, bytes);
        }

        static Dictionary<string, long> ToDict(string path)
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(path)) return map;
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                try { map[f.Substring(path.Length).TrimStart('\\')] = new FileInfo(f).Length; }
                catch { }
            }
            return map;
        }

        public static char Status(FoldGroup g)
        {
            bool m = Directory.Exists(g.MainPath);
            bool a = Directory.Exists(g.ArchivePath);
            if (m && a) return 'S';
            if (m) return 'F';
            if (a) return 'A';
            return '?';
        }

        public static void ApplyDefaults(List<Lib> libs, Cfg c)
        {
            // no mic policy: seed each mic with its current on-disk state;
            // ticks always start from drive truth
            foreach (var lib in libs)
                foreach (var g in lib.MicGroups)
                {
                    var st = Status(g);
                    g.DesiredMain = st == 'F' || st == 'S';
                }
        }

        public static void SaveState(string path, List<Lib> libs, HashSet<string>? onlyKeys = null)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var lib in libs)
                foreach (var g in lib.MicGroups)
                {
                    if (onlyKeys != null && !onlyKeys.Contains(g.Key)) continue;
                    dict[g.Key] = g.DesiredMain ? "main" : "archive";
                }
            var obj = new { Version = 2, Generated = DateTime.Now.ToString("o"), Desired = dict };
            File.WriteAllText(path, JsonSerializer.Serialize(obj,
                new JsonSerializerOptions { WriteIndented = false }));
        }

        public static Dictionary<string, string>? LoadState(string path)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (root.TryGetProperty("Version", out var ver) && ver.GetInt32() != 2) return null;
                if (!root.TryGetProperty("Desired", out var d)) return null;
                var dict = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var p in d.EnumerateObject())
                    dict[p.Name] = p.Value.GetString() ?? "";
                return dict;
            }
            catch { return null; }
        }

        public static List<PlanItem> BuildPlan(List<Lib> libs, string? libFilter = null)
        {
            var items = new List<PlanItem>();
            foreach (var lib in libs)
            {
                if (lib.Duplicate) continue;
                if (libFilter != null && lib.Name != libFilter) continue;
                foreach (var g in lib.MicGroups)
                {
                    var st = Status(g);
                    if (st == '?') continue;
                    bool needMove = (g.DesiredMain && (st == 'A' || st == 'S')) ||
                                    (!g.DesiredMain && (st == 'F' || st == 'S'));
                    if (!needMove) continue;
                    string from, to;
                    if (g.DesiredMain)
                    {
                        from = g.ArchivePath;
                        to = g.MainPath.Length > 0 ? g.MainPath
                            : Path.Combine(SamplesRootFor(g.Lib), g.Instrument, g.Folder);
                    }
                    else
                    {
                        from = g.MainPath;
                        to = g.ArchivePath.Length > 0 ? g.ArchivePath
                            : Path.Combine(_archiveRoot, g.Lib, SamplesLeafFor(g.Lib), g.Instrument, g.Folder);
                    }
                    var (files, bytes) = UnionOf(from, to);
                    items.Add(new PlanItem
                    {
                        G = g,
                        Dir = g.DesiredMain ? "to-main" : "to-archive",
                        From = from, To = to,
                        Files = files, Bytes = bytes,
                    });
                }
            }
            return items;
        }

        public static bool ExecuteMove(PlanItem m, string logPath, Action<string>? ui)
        {
            string from = m.From, to = m.To;
            string? toDir = Path.GetDirectoryName(to);
            if (toDir != null && !Directory.Exists(toDir)) Directory.CreateDirectory(toDir);

            if (!RunRoboCopy(from, to, logPath, ui))
            {
                ui?.Invoke("robocopy FAILED - source untouched");
                return false;
            }

            var (files, bytes) = StatPath(to);
            bool ok = files == m.Files && Math.Abs(bytes - m.Bytes) <= (1 << 20);
            if (!ok)
            {
                ui?.Invoke($"VERIFY FAILED: got {files} f / {bytes / 1e9:F2} GB, expected {m.Files} f / {m.Bytes / 1e9:F2} GB - source untouched");
                return false;
            }

            try { Directory.Delete(from, true); }
            catch (Exception ex) { ui?.Invoke($"delete source FAILED: {ex.Message}"); return false; }

            string pruneRoot = DeterminePruneRoot(m);
            string? p = Path.GetDirectoryName(from);
            while (!string.IsNullOrEmpty(p) && p.Length > pruneRoot.Length)
            {
                try
                {
                    if (Directory.EnumerateFileSystemEntries(p).Any()) break;
                    Directory.Delete(p);
                    p = Path.GetDirectoryName(p);
                }
                catch { break; }
            }
            ui?.Invoke("ok");
            return true;
        }

        static string _archiveRoot = "";
        static Dictionary<string, string> _samplesRootIndex = new(StringComparer.OrdinalIgnoreCase);
        static string SamplesRootFor(string libName) =>
            _samplesRootIndex.TryGetValue(libName, out var s) ? s : "";
        static string SamplesLeafFor(string libName)
        {
            var p = SamplesRootFor(libName);
            return p.Length > 0 ? Path.GetFileName(p) : "";
        }
        public static void SetContext(string archiveRoot, IEnumerable<Lib> libs)
        {
            _archiveRoot = archiveRoot;
            _samplesRootIndex = libs.ToDictionary(l => l.Name, l => l.SamplesRoot, StringComparer.OrdinalIgnoreCase);
        }

        static string DeterminePruneRoot(PlanItem m)
        {
            if (_samplesRootIndex.TryGetValue(m.G.Lib, out var sr) &&
                m.From.StartsWith(sr, StringComparison.OrdinalIgnoreCase))
                return sr;
            string alt = Path.Combine(_archiveRoot, m.G.Lib);
            if (m.From.StartsWith(alt, StringComparison.OrdinalIgnoreCase)) return alt;
            return Path.GetDirectoryName(m.From) ?? m.From;
        }

        static bool RunRoboCopy(string from, string to, string logPath, Action<string>? ui)
        {
            var psi = new ProcessStartInfo
            {
                FileName = "robocopy",
                Arguments = $"\"{from}\" \"{to}\" /E /COPY:DAT /DCOPY:DAT /R:2 /W:5 /NFL /NDL /NP",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi)!;
            var sb = new StringBuilder();
            string? line;
            while ((line = p.StandardOutput.ReadLine()) != null) sb.AppendLine(line);
            while ((line = p.StandardError.ReadLine()) != null) sb.AppendLine("ERR: " + line);
            p.WaitForExit();
            try { File.AppendAllText(logPath, $"robocopy {from} -> {to}\r\n{sb}\r\n"); } catch { }
            ui?.Invoke($"robocopy exit {p.ExitCode}");
            return p.ExitCode < 8;
        }
    }

    sealed class PlanForm : Form
    {
        public PlanForm(List<PlanItem> items, string archiveRoot)
        {
            Text = $"Planned moves ({items.Count})";
            Width = 980; Height = 620;
            StartPosition = FormStartPosition.CenterParent;

            var lv = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
            lv.Columns.Add("Move", 420);
            lv.Columns.Add("Files", 90, HorizontalAlignment.Right);
            lv.Columns.Add("GB", 100, HorizontalAlignment.Right);
            foreach (var it in items)
            {
                var row = new ListViewItem(it.Label);
                row.SubItems.Add(it.Files.ToString("N0"));
                row.SubItems.Add((it.Bytes / 1e9).ToString("N2"));
                row.ForeColor = it.Dir == "to-archive" ? Color.DarkOrange : Color.Green;
                lv.Items.Add(row);
            }

            double toArch = items.Where(i => i.Dir == "to-archive").Sum(i => i.Bytes);
            double toMain = items.Where(i => i.Dir == "to-main").Sum(i => i.Bytes);
            string ctx = $@"Items: {items.Count}
To archive (frees F/G):   {toArch / 1e9:N2} GB
Restore to main (uses F/G): {toMain / 1e9:N2} GB";
            if (toArch > 0)
            {
                var drive = new DriveInfo(Path.GetPathRoot(archiveRoot)![0].ToString());
                long free = drive.AvailableFreeSpace;
                ctx += $"\nArchive drive ({drive.Name}) free: {free / 1e9:N2} GB   " +
                       (free > toArch * 1.02 ? "OK" : "NOT ENOUGH SPACE");
            }
            var tot = new TextBox { Dock = DockStyle.Bottom, Multiline = true, ReadOnly = true, Height = 80,
                                    BackColor = Color.White, Text = ctx, Font = new Font("Consolas", 10), ScrollBars = ScrollBars.None };

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 48, Padding = new Padding(8) };
            var btnGo = new Button { Text = "Execute all (GO)", DialogResult = DialogResult.Yes, AutoSize = true };
            var btnNo = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            btns.Controls.Add(btnNo);
            btns.Controls.Add(btnGo);

            Controls.Add(lv);
            Controls.Add(tot);
            Controls.Add(btns);
        }
    }

    sealed class ExecutorForm : Form
    {
        readonly ListBox _list = new();
        readonly List<PlanItem> _items;
        readonly string _logDir, _statePath;
        bool _running = true;

        public ExecutorForm(List<PlanItem> items, string logDir, string statePath)
        {
            _items = items; _logDir = logDir; _statePath = statePath;
            Text = "Executing moves";
            Width = 780; Height = 520;
            StartPosition = FormStartPosition.CenterParent;
            _list.Dock = DockStyle.Fill;
            _list.Font = new Font("Consolas", 10f);
            Controls.Add(_list);
            FormClosing += (_, e) => { if (_running && e.CloseReason == CloseReason.UserClosing) e.Cancel = true; };
            Shown += async (_, __) => await RunAsync();
        }

        async Task RunAsync()
        {
            if (!Directory.Exists(_logDir)) Directory.CreateDirectory(_logDir);
            string log = Path.Combine(_logDir, "execute_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");
            File.WriteAllText(log, "EW Archive Manager execution " + DateTime.Now.ToString("s") + "\r\n");
            Log("Items: " + _items.Count);
            int ok = 0, fail = 0;
            for (int i = 0; i < _items.Count; i++)
            {
                var m = _items[i];
                Log($"[{i + 1}/{_items.Count}] {m.Dir}: {(m.G.Instrument.Length > 0 ? m.G.Instrument : "(root)")} \\ {m.G.Folder}");
                bool good = await Task.Run(() => Engine.ExecuteMove(m, log,
                    s => BeginInvoke(() => Log("    " + s))));
                if (good) ok++; else fail++;
            }
            Log($"finished: {ok} ok, {fail} failed   log: {log}");
            _running = false;
            await Task.Delay(400);
            Close();
        }

        void Log(string s) => _list.Items.Add(s);
    }

    sealed class SettingsForm : Form
    {
        public Cfg Result = new();
        readonly TextBox _tbRoots = new();
        readonly TextBox _tbArchive = new();
        readonly TextBox _tbExcluded = new();

        public SettingsForm(Cfg cfg, List<Lib> libs)
        {
            Text = "Settings";
            Width = 1000; Height = 780;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = MaximizeBox = false;

            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(10) };
            var stack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1 };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            // paths
            stack.Controls.Add(MkLabel("Main library roots (one per line):"));
            _tbRoots.Dock = DockStyle.Fill; _tbRoots.Multiline = true; _tbRoots.Height = 58;
            _tbRoots.Text = string.Join(Environment.NewLine, cfg.mainRoots);
            stack.Controls.Add(_tbRoots);
            var archRow = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, Dock = DockStyle.Top };
            archRow.Controls.Add(MkLabel("Archive root:"), 0, 0);
            _tbArchive.Width = 600; _tbArchive.Text = cfg.archiveRoot;
            archRow.Controls.Add(_tbArchive, 1, 0);
            var browse = new Button { Text = "Browse..." };
            browse.Click += (_, __) =>
            {
                using var d = new FolderBrowserDialog { SelectedPath = _tbArchive.Text };
                if (d.ShowDialog(this) == DialogResult.OK) _tbArchive.Text = d.SelectedPath;
            };
            archRow.Controls.Add(browse, 2, 0);
            stack.Controls.Add(archRow);

            // excluded
            stack.Controls.Add(MkLabel("Excluded libraries (one per line):"));
            _tbExcluded.Multiline = true; _tbExcluded.Height = 58;
            _tbExcluded.Text = string.Join(Environment.NewLine, cfg.excludedLibs);
            stack.Controls.Add(_tbExcluded);

            scroll.Controls.Add(stack);

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 46, Padding = new Padding(8) };
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            ok.Click += (_, __) =>
            {
                if (!ValidateAndBuild()) { DialogResult = DialogResult.None; return; }
            };
            btns.Controls.Add(cancel); btns.Controls.Add(ok);
            Controls.Add(scroll);
            Controls.Add(btns);
        }

        static Label MkLabel(string s) => new()
        { Text = s, AutoSize = true, Margin = new Padding(3, 10, 3, 3), Font = new Font("Segoe UI", 9f, FontStyle.Bold) };

        bool ValidateAndBuild()
        {
            var roots = _tbRoots.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                     .Select(s => s.Trim().TrimEnd('\\')).Where(s => s.Length > 0).ToArray();
            var excluded = _tbExcluded.Text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                                           .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            if (roots.Length == 0) { MessageBox.Show("At least one main root is required."); return false; }
            string ar = _tbArchive.Text.Trim().TrimEnd('\\');
            if (ar.Length < 3) { MessageBox.Show("Archive root path looks invalid."); return false; }
            if (!Directory.Exists(ar))
            {
                var r = MessageBox.Show($"Archive root does not exist:\n{ar}\n\nCreate it?", "Settings",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return false;
                try { Directory.CreateDirectory(ar); } catch (Exception ex) { MessageBox.Show("Create failed: " + ex.Message); return false; }
            }
            foreach (var r in roots)
                if (!Directory.Exists(r)) { MessageBox.Show($"Main root not found: {r}"); return false; }

            Result = new Cfg { mainRoots = roots, archiveRoot = ar, excludedLibs = excluded };
            return true;
        }
    }

    public sealed class MainForm : Form
    {
        readonly string _baseDir, _cfgPath, _statePath, _logDir;
        Cfg _cfg;
        List<Lib> _libs = new();
        Lib? _selLib;
        string _selCode = "Cl";

        DataGridView _gridLibs = new();
        DataGridView _gridDetail = new();
        SplitContainer _split = new();
        Label _labelDetail = new();
        ToolStripStatusLabel _status = new();
        HashSet<string> _touched = new(StringComparer.Ordinal);
        bool _statsRunning;

        public MainForm(string baseDir)
        {
            _baseDir = baseDir;
            _cfgPath = Path.Combine(baseDir, "EWArchiveConfig.json");
            _statePath = Path.Combine(baseDir, "EWArchiveState.json");
            _logDir = Path.Combine(baseDir, "Logs");
            _cfg = Cfg.LoadOrCreate(_cfgPath);
            Directory.CreateDirectory(_logDir);

            Text = "EW Archive Manager";
            Width = 1240; Height = 780;
            MinimumSize = new Size(900, 560);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Color.FromArgb(243, 245, 248);

            var top = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(12, 10, 12, 8),
                BackColor = Color.FromArgb(38, 43, 55),
                Height = 56,
            };
            var bScan = MkTopButton("⟳  Scan libraries");
            var bSave = MkTopButton("💾  Save state");
            var bPlan = MkTopButton("▶  Plan & Execute...", accent: true);
            var bSet  = MkTopButton("⚙  Settings...");
            bScan.Click += async (_, __) => await ScanAsync(bScan);
            bSave.Click += (_, __) => SaveNow();
            bPlan.Click += (_, __) => PlanAndExecute();
            bSet.Click  += (_, __) => OpenSettings();
            top.Controls.Add(bScan); top.Controls.Add(bSave); top.Controls.Add(bPlan); top.Controls.Add(bSet);

            var title = new Label
            {
                AutoSize = false,
                Width = 420,
                Height = 36,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                ForeColor = Color.Gainsboro,
                Font = new Font("Segoe UI Semibold", 11.5f, FontStyle.Regular),
                Text = "EW Archive Manager",
            };
            top.Controls.Add(title);

            _split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            StyleGrid(_gridLibs);
            StyleGrid(_gridLibs);
            EnableDoubleBuffer(_gridLibs);
            _gridLibs.RowTemplate.Height = 30;
            _gridLibs.ColumnHeadersHeight = 34;
            _gridLibs.CellClick += GridLibs_CellClick;
            _split.Panel1.Controls.Add(_gridLibs);

            var bottom = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0) };
            _labelDetail.Dock = DockStyle.Top;
            _labelDetail.Height = 34;
            _labelDetail.Font = new Font("Segoe UI Semibold", 10.5f, FontStyle.Bold);
            _labelDetail.ForeColor = Color.FromArgb(38, 43, 55);
            _labelDetail.BackColor = Color.FromArgb(228, 232, 238);
            _labelDetail.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
            _labelDetail.Padding = new Padding(10, 0, 0, 0);
            StyleGrid(_gridDetail);
            EnableDoubleBuffer(_gridDetail);
            _gridDetail.RowTemplate.Height = 26;
            _gridDetail.ColumnHeadersHeight = 30;
            _gridDetail.CellClick += GridDetail_CellClick;
            bottom.Controls.Add(_gridDetail);
            bottom.Controls.Add(_labelDetail);
            _split.Panel2.Controls.Add(bottom);

            var strip = new StatusStrip();
            _status.Spring = true;
            _status.TextAlign = System.Drawing.ContentAlignment.MiddleLeft;
            strip.Items.Add(_status);

            Controls.Add(_split);
            Controls.Add(top);
            Controls.Add(strip);

            try { _split.SplitterDistance = 400; } catch { }

            BuildLegend();

            BuildColumns();
            Shown += async (_, __) => await ScanAsync(bScan);
            Shown += (_, __) => { try { _split.SplitterDistance = 400; } catch { } };
            _gridLibs.CellPainting += GridLibs_CellPainting;
            _gridDetail.CellPainting += GridDetail_CellPainting;
        }

        void GridDetail_CellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            if (_gridDetail.Columns[e.ColumnIndex].Name != "Desired") return;
            e.PaintBackground(e.CellBounds, true);
            if (e.State.HasFlag(DataGridViewElementStates.Selected))
                e.PaintBackground(e.CellBounds, false);
            e.Handled = true;
            var val = e.Value as bool? ?? false;
            var state = val ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal;
            int box = 14;
            int x = e.CellBounds.Left + (e.CellBounds.Width - box) / 2;
            int y = e.CellBounds.Top + (e.CellBounds.Height - box) / 2;
            CheckBoxRenderer.DrawCheckBox(e.Graphics, new Point(x, y), state);
        }

        void GridLibs_CellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            string colName = _gridLibs.Columns[e.ColumnIndex].Name;
            if (!colName.StartsWith("Code_")) return;
            var row = _gridLibs.Rows[e.RowIndex];
            if (row.Tag is not Lib lib) { e.Handled = true; e.PaintBackground(e.CellBounds, true); return; }
            string code = colName[5..];
            var gs = lib.MicGroups.Where(g => g.Code == code).ToList();
            e.PaintBackground(e.CellBounds, true);
            e.Handled = true;

            if (gs.Count == 0)
            {
                TextRenderer.DrawText(e.Graphics, "—", e.CellStyle.Font,
                    new Rectangle(e.CellBounds.Location, e.CellBounds.Size), Color.Silver,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            int wanted = gs.Count(g => g.DesiredMain);
            var vis = wanted == gs.Count ? CheckBoxState.CheckedNormal
                    : wanted == 0 ? CheckBoxState.UncheckedNormal
                    : CheckBoxState.MixedNormal;
            if (lib.Duplicate) vis = wanted == gs.Count ? CheckBoxState.CheckedDisabled
                                   : wanted == 0 ? CheckBoxState.UncheckedDisabled
                                   : CheckBoxState.MixedDisabled;

            int box = 13;
            int x = e.CellBounds.Left + (e.CellBounds.Width - box) / 2;
            int y = e.CellBounds.Top + (e.CellBounds.Height - box) / 2;
            CheckBoxRenderer.DrawCheckBox(e.Graphics, new Point(x, y), vis);
        }

        void BuildLegend()
        {
            var legend = new Label
            {
                Dock = DockStyle.Fill,
                Text = "Legend:   ☑ checked = all of that mic code stays on the main drive(s)      " +
                       "☐ unchecked = all of that mic code lives in the archive      " +
                       "■ filled square (enabled) = mixed — some instruments keep it, others archived      " +
                       "— (dash) = this library has no folders with that mic code at all      " +
                       "DUPLICATE rows (red) = move-locked      " +
                       "Status bar shows scanning progress; totals update a few seconds after scan",
                ForeColor = Color.DimGray,
                Font = new Font("Segoe UI", 8.25f),
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
            };
            var legendHost = new Panel { Dock = DockStyle.Bottom, Height = 40 };
            legendHost.Controls.Add(legend);
            Controls.Add(legendHost);
            legendHost.BringToFront();
        }

        Button MkTopButton(string text, bool accent = false)
        {
            return new Button
            {
                Text = text,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = accent ? Color.FromArgb(86, 130, 244) : Color.FromArgb(58, 65, 82),
                ForeColor = Color.Gainsboro,
                Padding = new Padding(10, 7, 10, 7),
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Margin = new Padding(0, 6, 10, 6),
                Cursor = Cursors.Hand,
                Height = 34,
            };
        }

        static void EnableDoubleBuffer(DataGridView g) =>
            typeof(DataGridView).InvokeMember("DoubleBuffered",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.SetProperty,
                null, g, new object[] { true });

        void StyleGrid(DataGridView g)
        {
            g.Dock = DockStyle.Fill;
            g.AllowUserToAddRows = false;
            g.RowHeadersVisible = false;
            g.BorderStyle = BorderStyle.None;
            g.BackgroundColor = Color.White;
            g.GridColor = Color.FromArgb(224, 228, 233);
            g.EnableHeadersVisualStyles = false;
            g.AllowUserToResizeRows = false;
            g.SelectionMode = DataGridViewSelectionMode.CellSelect;
            g.MultiSelect = false;
            g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;

            var hs = new DataGridViewCellStyle
            {
                BackColor = Color.FromArgb(233, 236, 241),
                ForeColor = Color.FromArgb(38, 43, 55),
                SelectionBackColor = Color.FromArgb(38, 43, 55),
                SelectionForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 9f),
                Alignment = DataGridViewContentAlignment.MiddleCenter,
            };
            g.ColumnHeadersDefaultCellStyle = hs;
            g.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            g.ColumnHeadersHeight = 32;

            var cs = new DataGridViewCellStyle
            {
                BackColor = Color.White,
                ForeColor = Color.FromArgb(60, 64, 70),
                SelectionBackColor = Color.FromArgb(214, 224, 246),
                SelectionForeColor = Color.FromArgb(24, 26, 30),
                Padding = new Padding(6, 0, 6, 0),
                Alignment = DataGridViewContentAlignment.MiddleLeft,
            };
            g.DefaultCellStyle = cs;
            g.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle(cs)
            {
                BackColor = Color.FromArgb(247, 249, 252),
            };
        }

        void BuildColumns()
        {
            _gridLibs.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            _gridLibs.Columns.Clear();
            var libCol = new DataGridViewTextBoxColumn
            { HeaderText = "Library", Name = "Library", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = 220 };
            _gridLibs.Columns.Add(libCol);
            foreach (var c in MicCodes.All)
            {
                var col = new DataGridViewCheckBoxColumn
                {
                    HeaderText = MicCodes.LongName(c), Name = "Code_" + c, ThreeState = true,
                    Width = 96, MinimumWidth = 86, SortMode = DataGridViewColumnSortMode.NotSortable,
                };
                col.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
                _gridLibs.Columns.Add(col);
            }
            _gridLibs.Columns.Add(new DataGridViewTextBoxColumn
            { HeaderText = "SSD", ReadOnly = true, Width = 104, MinimumWidth = 96, Name = "InfoSsd",
              SortMode = DataGridViewColumnSortMode.NotSortable });
            _gridLibs.Columns.Add(new DataGridViewTextBoxColumn
            { HeaderText = "Archive", ReadOnly = true, Width = 104, MinimumWidth = 96, Name = "InfoArc",
              SortMode = DataGridViewColumnSortMode.NotSortable });
            var bKeep = new DataGridViewTextBoxColumn
            { HeaderText = "all keep", Name = "AllKeep", Width = 74, ReadOnly = false };
            bKeep.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            bKeep.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            bKeep.DefaultCellStyle.ForeColor = Color.White;
            bKeep.DefaultCellStyle.BackColor = Color.FromArgb(86, 130, 244);
            bKeep.DefaultCellStyle.SelectionForeColor = Color.White;
            bKeep.DefaultCellStyle.SelectionBackColor = Color.FromArgb(86, 130, 244);
            _gridLibs.Columns.Add(bKeep);
            var bArch = new DataGridViewTextBoxColumn
            { HeaderText = "all arch", Name = "AllArch", Width = 74, ReadOnly = false };
            bArch.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            bArch.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            bArch.DefaultCellStyle.ForeColor = Color.White;
            bArch.DefaultCellStyle.BackColor = Color.FromArgb(58, 65, 82);
            bArch.DefaultCellStyle.SelectionForeColor = Color.White;
            bArch.DefaultCellStyle.SelectionBackColor = Color.FromArgb(58, 65, 82);
            _gridLibs.Columns.Add(bArch);

            _gridDetail.Columns.Clear();
            _gridDetail.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            var dKeep = new DataGridViewCheckBoxColumn
            { HeaderText = "Keep", Name = "Desired", Width = 70 };
            dKeep.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            dKeep.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleCenter;
            _gridDetail.Columns.Add(dKeep);
            _gridDetail.Columns.Add(new DataGridViewTextBoxColumn
            { HeaderText = "Instrument", Name = "Instrument", ReadOnly = true, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 44 });
            _gridDetail.Columns.Add(new DataGridViewTextBoxColumn
            { HeaderText = "Folder", ReadOnly = true, Width = 320, MinimumWidth = 160, Name = "Folder" });
            var dSt = new DataGridViewTextBoxColumn
            { HeaderText = "Location", ReadOnly = true, Width = 150, MinimumWidth = 110, Name = "St" };
            dSt.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
            _gridDetail.Columns.Add(dSt);
        }

        async Task ScanAsync(Button bScan)
        {
            bScan.Enabled = false;
            SetStatus("scanning...");
            var prog = new Progress<string>(SetStatus);
            try
            {
                _libs = await Task.Run(() => Engine.Scan(_cfg, m => ((IProgress<string>)prog).Report(m)));
                _touched.Clear();
                await Task.Run(() => Engine.ApplyDefaults(_libs, _cfg));
                _selLib = _libs.FirstOrDefault(l => !l.Duplicate) ?? _libs.FirstOrDefault();
                Populate();
                SetStatus($"scanned {_libs.Count} libraries, {_libs.Sum(l => l.MicGroups.Count)} mic positions");
                try
                {
                    var sb = new StringBuilder();
                    foreach (var l in _libs)
                    {
                        sb.AppendLine($"{l.Name}: mics={l.MicGroups.Count} locs=({string.Join(',', l.Locations)})");
                        var byCode = l.MicGroups.GroupBy(g => g.Code).OrderBy(x => x.Key)
                            .Select(x => $"{x.Key}:{x.Count()}m{x.Count(g => Directory.Exists(g.MainPath))}a{x.Count(g => Directory.Exists(g.ArchivePath))}");
                        sb.AppendLine("   codes: " + string.Join(", ", byCode));
                    }
                    File.WriteAllText(Path.Combine(_logDir, "last_scan_summary.txt"), sb.ToString());
                }
                catch { }
            }
            catch (Exception ex) { SetStatus("scan failed: " + ex.Message); MessageBox.Show(ex.ToString()); }
            finally { bScan.Enabled = true; }
            KickStats();
        }

        void SaveNow()
        {
            try { Engine.SaveState(_statePath, _libs, _touched); SetStatus("state saved: " + _statePath); }
            catch (Exception ex) { SetStatus("save failed: " + ex.Message); }
        }

        void OpenSettings()
        {
            using var sf = new SettingsForm(_cfg, _libs);
            if (sf.ShowDialog(this) != DialogResult.OK) return;
            bool pathsChanged = !sf.Result.mainRoots.SequenceEqual(_cfg.mainRoots, StringComparer.OrdinalIgnoreCase)
                                || !string.Equals(sf.Result.archiveRoot, _cfg.archiveRoot, StringComparison.OrdinalIgnoreCase);
            try
            {
                _cfg = sf.Result;
                File.WriteAllText(_cfgPath, JsonSerializer.Serialize(_cfg,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { MessageBox.Show("Saving config failed: " + ex.Message); return; }
            Engine.ApplyDefaults(_libs, _cfg);
            Populate();
            SetStatus(pathsChanged
                ? "settings saved - click 'Scan libraries' to apply new paths"
                : "settings saved");
        }

        void PlanAndExecute()
        {
            Engine.SetContext(_cfg.archiveRoot, _libs);
            var items = Engine.BuildPlan(_libs);
            if (items.Count == 0)
            {
                MessageBox.Show("No moves needed - libraries already in the desired state.", "Plan",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using var pf = new PlanForm(items, _cfg.archiveRoot);
            if (pf.ShowDialog(this) != DialogResult.Yes) return;

            using var ex = new ExecutorForm(items, _logDir, _statePath);
            ex.ShowDialog(this);
            SaveNow();
            Populate();
            SetStatus("execution finished");
            KickStats();
        }

        void RefreshAll()
        {
            Populate();
            SetStatus("refreshed");
        }

        void Populate()
        {
            _gridLibs.Rows.Clear();
            foreach (var lib in _libs)
            {
                int idx = _gridLibs.Rows.Add();
                var row = _gridLibs.Rows[idx];
                row.Tag = lib;
                row.Cells["Library"].Value = (lib.Duplicate ? "[DUPLICATE] " : "") + lib.Name;
                row.Cells["Library"].Style.ForeColor = lib.Duplicate ? Color.Firebrick : SystemColors.ControlText;
                foreach (var c in MicCodes.All)
                {
                    var cell = row.Cells["Code_" + c];
                    var gs = lib.MicGroups.Where(g => g.Code == c).ToList();
                    if (gs.Count == 0)
                    {
                        cell.ReadOnly = true;
                        cell.Value = null;
                        cell.Tag = "absent";
                        cell.ToolTipText = "no folders with this mic code in this library";
                        continue;
                    }
                    cell.Tag = null;
                    int wanted = gs.Count(g => g.DesiredMain);
                    cell.ReadOnly = false;
                    cell.Value = wanted == gs.Count ? CheckState.Checked :
                                 wanted == 0 ? CheckState.Unchecked : CheckState.Indeterminate;
                }
                int ssd = lib.MicGroups.Count(g => Directory.Exists(g.MainPath));
                int arc = lib.MicGroups.Count(g => Directory.Exists(g.ArchivePath));
                row.Cells["InfoSsd"].Value = ssd > 0 ? $"{ssd} mics  ·  {lib.Ssd.Bytes / 1e9:N1} GB" : "-";
                row.Cells["InfoArc"].Value = arc > 0 ? $"{arc} mics  ·  {lib.Arc.Bytes / 1e9:N1} GB" : "-";
                row.Cells["AllKeep"].Value = lib.Duplicate ? "K" : "All keep";
                row.Cells["AllArch"].Value = "All arch";
            }
            PopulateDetail();
        }

        void KickStats()
        {
            if (_statsRunning || _libs.Count == 0) return;
            _statsRunning = true;
            var snapshot = _libs;
            Task.Run(() =>
            {
                foreach (var lib in snapshot)
                {
                    int mics = 0; long bytes = 0; int amics = 0; long abytes = 0;
                    foreach (var g in lib.MicGroups)
                    {
                        if (Directory.Exists(g.MainPath))
                        {
                            var s = Engine.StatPath(g.MainPath);
                            mics++; bytes += s.bytes;
                        }
                        if (Directory.Exists(g.ArchivePath))
                        {
                            var s = Engine.StatPath(g.ArchivePath);
                            amics++; abytes += s.bytes;
                        }
                    }
                    lib.Ssd = (mics, bytes);
                    lib.Arc = (amics, abytes);
                }
            }).ContinueWith(_ =>
            {
                _statsRunning = false;
                BeginInvoke(() => Populate());
            });
        }

        void GridLibs_CellClick(object? sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var row = _gridLibs.Rows[e.RowIndex];
            string? name = row.Cells["Library"].Value as string;
            string clean = name?.Replace("[DUPLICATE] ", "") ?? "";
            var lib = _libs.FirstOrDefault(l => l.Name == clean);
            if (lib == null) return;
            string? colName = _gridLibs.Columns[e.ColumnIndex].Name;

            if (colName == "AllKeep" || colName == "AllArch")
            {
                if (lib.Duplicate) return;
                bool keep = colName == "AllKeep";
                foreach (var g in lib.MicGroups) { g.DesiredMain = keep; _touched.Add(g.Key); }
                SaveNow();
                Populate();
                return;
            }

            if (colName?.StartsWith("Code_") == true)
            {
                _selCode = colName[5..];
                var cell = row.Cells[e.ColumnIndex];
                if (cell.ReadOnly || lib.Duplicate) { PopulateDetail(); return; }
                var gs = lib.MicGroups.Where(g => g.Code == _selCode).ToList();
                var cur = cell.Value is CheckState cs ? cs : CheckState.Unchecked;
                var next = cur == CheckState.Checked ? CheckState.Unchecked : CheckState.Checked;
                foreach (var g in gs) { g.DesiredMain = next == CheckState.Checked; _touched.Add(g.Key); }
                cell.Value = next;
                SaveNow();
            }
            else
            {
                string? txt = row.Cells["Library"].Value as string;
                int k = txt?.IndexOf('(') ?? -1;
                PopulateDetail();
            }
            PopulateDetail();
        }

        void GridDetail_CellClick(object? sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex < 0 || _selLib == null) return;
            var row = _gridDetail.Rows[e.RowIndex];
            if (_gridDetail.Columns[e.ColumnIndex].Name == "Desired")
            {
                string? inst = row.Cells["Instrument"].Value as string;
                string? fld = row.Cells["Folder"].Value as string;
                var g = _selLib.MicGroups.FirstOrDefault(x => x.Code == _selCode && x.Instrument == inst && x.Folder == fld);
                if (g == null) return;
                g.DesiredMain = !g.DesiredMain;
                _touched.Add(g.Key);
                SaveNow();
                Populate();
            }
        }

        void PopulateDetail()
        {
            if (_selLib == null) return;
            _labelDetail.Text = $"Per-instrument: {_selLib.Name}   mic: {_selCode}   (click a checkbox to change)";
            _gridDetail.Rows.Clear();
            foreach (var g in _selLib.MicGroups.Where(x => x.Code == _selCode)
                         .OrderBy(x => x.Instrument).ThenBy(x => x.Folder))
            {
                var st = Engine.Status(g);
                string note = st switch
                {
                    'F' => "On SSD",
                    'A' => "Archived",
                    'S' => "SPLIT (both)",
                    _ => "MISSING",
                };
                int idx = _gridDetail.Rows.Add();
                var row = _gridDetail.Rows[idx];
                row.Cells["Desired"].Value = g.DesiredMain;
                row.Cells["Instrument"].Value = g.Instrument.Length > 0 ? g.Instrument : "(samples root)";
                row.Cells["Folder"].Value = g.Folder;
                row.Cells["St"].Value = note;
                if (row.Cells["St"].Value?.ToString() == "MISSING") row.Cells["St"].Style.ForeColor = Color.Firebrick;
            }
        }

        void SetStatus(string s) => _status.Text = s;
    }
}





