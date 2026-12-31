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
            using var mutex = new System.Threading.Mutex(true, "EWArchiveManager_SingleInstance", out bool first);
            if (!first)
            {
                MessageBox.Show("EW Archive Manager is already running.", "EW Archive Manager",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetHighDpiMode(HighDpiMode.SystemAware);
            Application.Run(new MainForm(SettingsBaseDir()));
        }

        // prefer a portable config next to the exe; fall back to AppData when
        // that location is not writable (e.g. installed under Program Files)
        static string SettingsBaseDir()
        {
            string exe = AppDomain.CurrentDomain.BaseDirectory;
            string test = Path.Combine(exe, ".ewam_write_test");
            try
            {
                File.WriteAllText(test, "x");
                File.Delete(test);
                return exe;
            }
            catch
            {
                string app = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "EWArchiveManager");
                Directory.CreateDirectory(app);
                return app;
            }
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

        public static Cfg LoadOrCreate(string path, out bool existed)
        {
            existed = false;
            if (File.Exists(path))
            {
                existed = true;
                try
                {
                    var cfg = JsonSerializer.Deserialize<Cfg>(File.ReadAllText(path),
                        new JsonSerializerOptions
                        {
                            PropertyNameCaseInsensitive = true,
                            ReadCommentHandling = JsonCommentHandling.Skip,
                            AllowTrailingCommas = true,
                        }) ?? throw new InvalidDataException("empty config");
                    cfg.mainRoots = (cfg.mainRoots ?? Array.Empty<string>())
                        .Select(s => s.Trim().TrimEnd('\\')).Where(s => s.Length > 0).ToArray();
                    cfg.archiveRoot = (cfg.archiveRoot ?? "").Trim().TrimEnd('\\');
                    cfg.excludedLibs = cfg.excludedLibs ?? Array.Empty<string>();
                    return cfg;
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Config file unreadable ({path}):\n{ex.Message}\n\nA fresh config will be written and setup will run.",
                        "Config", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            var def = new Cfg();
            File.WriteAllText(path, JsonSerializer.Serialize(def,
                new JsonSerializerOptions { WriteIndented = true }));
            return def;
        }

        public static string? ValidationError(string[] roots, string archiveRoot)
        {
            if (roots.Length == 0)
                return "At least one main library root is required.";
            if (archiveRoot.Length < 3)
                return "Archive root path looks invalid.";
            string arc = Path.TrimEndingDirectorySeparator(archiveRoot.ToUpperInvariant());
            foreach (var r in roots)
            {
                string nr = Path.TrimEndingDirectorySeparator(r.ToUpperInvariant());
                if (nr == arc)
                    return $"Archive root must not be the same as a main root:\n{r}";
                if (arc.StartsWith(nr + "\\"))
                    return $"Archive root must not be inside a main root:\n{r}\n\nArchived mic folders would be scanned as if they were libraries still installed.";
                if (nr.StartsWith(arc + "\\"))
                    return $"A main root must not be inside the archive root:\n{r}";
            }
            return null;
        }

        public static string? SameDriveWarning(string[] roots, string archiveRoot)
        {
            string arcDrive = DriveOf(archiveRoot);
            if (arcDrive.Length == 0) return null;
            foreach (var r in roots)
                if (DriveOf(r) == arcDrive)
                    return $"The archive root is on drive {arcDrive}, the same drive as one of the main library roots.\n\nThis still works, but archiving there won't free space on the library drive - pick a different drive if you can.";
            return null;
        }

        static string DriveOf(string path)
        {
            try { return Path.GetPathRoot(path)?.TrimEnd('\\') ?? ""; }
            catch { return ""; }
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
                    step?.Invoke($"samples dir for {name}: {samplesRoot}");
                    string mkMain = Path.Combine(c.archiveRoot, name, Path.GetFileName(samplesRoot));
                    foreach (var kid in BfsMics(samplesRoot, name, mkMain, step: step))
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
                        foreach (var kid in BfsMics(mirrorRoot, name, mkArc, minDistinct: 1, step: step))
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

        static List<FoldGroup> BfsMics(string treeRoot, string libName, string mkRoot, int minDistinct = 1, Action<string>? step = null)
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
                string codes = string.Join(",", kids.Select(k => k.Code).Distinct());
                if (kids.Select(k => k.Code).Distinct().Count() >= 3)
                {
                    // confident mic level: take all kids, don't descend
                    step?.Invoke($"mic level (stop): {dir} [{codes}]");
                    outp.AddRange(kids);
                    continue;
                }
                if (kids.Count > 0)
                    step?.Invoke($"stray mic level (descending further): {dir} [{codes}]");
                // low-confidence level (stray or partial-archive leftovers):
                // keep what we found, but also descend into non-mic children,
                // otherwise one misplaced mic-named folder stops the whole walk
                outp.AddRange(kids);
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
        readonly ListBox _listRoots = new();
        readonly ListBox _listExcluded = new();
        readonly TextBox _tbArchive = new();

        public SettingsForm(Cfg cfg, List<Lib> libs)
        {
            Text = "Settings";
            Width = 880; Height = 640;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;

            var head = new Label
            {
                Text = "Settings",
                Font = new Font("Segoe UI Semibold", 13f),
                AutoSize = true,
                Location = new Point(20, 14),
            };
            var intro = new Label
            {
                Text = "Main roots: folders that directly contain your EastWest libraries, each with its\n" +
                       "'Samples' subfolder inside.   Archive root: where mic folders get mirrored.",
                AutoSize = true,
                Location = new Point(20, 46),
                ForeColor = Color.DimGray,
            };

            var grpRoots = new GroupBox
            {
                Text = "Main library roots",
                Location = new Point(16, 84),
                Size = new Size(832, 210),
            };
            _listRoots.SetBounds(14, 26, 700, 120);
            foreach (var r in cfg.mainRoots) _listRoots.Items.Add(r);
            var btnAdd = new Button { Text = "Add folder...", Location = new Point(724, 26), AutoSize = true };
            btnAdd.Click += (_, __) =>
            {
                using var d = new FolderBrowserDialog { ShowNewFolderButton = false };
                if (d.ShowDialog(this) == DialogResult.OK && !_listRoots.Items.Contains(d.SelectedPath.TrimEnd('\\')))
                    _listRoots.Items.Add(d.SelectedPath.TrimEnd('\\'));
            };
            var btnRemove = new Button { Text = "Remove", Location = new Point(724, 58), AutoSize = true };
            btnRemove.Click += (_, __) =>
            {
                if (_listRoots.SelectedItem != null) _listRoots.Items.Remove(_listRoots.SelectedItem);
            };
            var btnDetect = new Button { Text = "Auto-detect", Location = new Point(724, 90), AutoSize = true };
            btnDetect.Click += (_, __) =>
            {
                _listRoots.Items.Clear();
                foreach (var r in SetupForm.DetectLibRoots()) _listRoots.Items.Add(r);
            };
            grpRoots.Controls.Add(_listRoots);
            grpRoots.Controls.Add(btnAdd);
            grpRoots.Controls.Add(btnRemove);
            grpRoots.Controls.Add(btnDetect);
            btnAdd.BringToFront(); btnRemove.BringToFront(); btnDetect.BringToFront();

            var grpArc = new GroupBox
            {
                Text = "Archive root",
                Location = new Point(16, 304),
                Size = new Size(832, 84),
            };
            _tbArchive.SetBounds(14, 30, 700, 24);
            _tbArchive.Text = cfg.archiveRoot;
            var btnBrowse = new Button { Text = "Browse...", Location = new Point(724, 28), AutoSize = true };
            btnBrowse.Click += (_, __) =>
            {
                using var d = new FolderBrowserDialog { SelectedPath = _tbArchive.Text };
                if (d.ShowDialog(this) == DialogResult.OK) _tbArchive.Text = d.SelectedPath;
            };
            grpArc.Controls.Add(_tbArchive);
            grpArc.Controls.Add(btnBrowse);
            btnBrowse.BringToFront();

            var grpExcluded = new GroupBox
            {
                Text = "Excluded libraries (name only - never touched, still scanned on the SSD)",
                Location = new Point(16, 398),
                Size = new Size(832, 150),
            };
            _listExcluded.SetBounds(14, 26, 700, 100);
            foreach (var x in cfg.excludedLibs) _listExcluded.Items.Add(x);
            var btnExAdd = new Button { Text = "Add...", Location = new Point(724, 26), AutoSize = true };
            btnExAdd.Click += (_, __) =>
            {
                using var d = new FolderBrowserDialog { ShowNewFolderButton = false };
                if (d.ShowDialog(this) == DialogResult.OK)
                    _listExcluded.Items.Add(Path.GetFileName(d.SelectedPath.TrimEnd('\\')));
            };
            var btnExRemove = new Button { Text = "Remove", Location = new Point(724, 58), AutoSize = true };
            btnExRemove.Click += (_, __) =>
            {
                if (_listExcluded.SelectedItem != null) _listExcluded.Items.Remove(_listExcluded.SelectedItem);
            };
            grpExcluded.Controls.Add(_listExcluded);
            grpExcluded.Controls.Add(btnExAdd);
            grpExcluded.Controls.Add(btnExRemove);
            btnExAdd.BringToFront(); btnExRemove.BringToFront();

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 50, Padding = new Padding(8) };
            var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            ok.Click += (_, __) => { if (!ValidateAndBuild()) DialogResult = DialogResult.None; };
            btns.Controls.Add(cancel); btns.Controls.Add(ok);
            ok.Select();

            Controls.Add(grpRoots);
            Controls.Add(grpArc);
            Controls.Add(grpExcluded);
            Controls.Add(head);
            Controls.Add(intro);
            Controls.Add(btns);
        }

        bool ValidateAndBuild()
        {
            var roots = _listRoots.Items.Cast<string>()
                .Select(s => s.Trim().TrimEnd('\\')).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var excluded = _listExcluded.Items.Cast<string>()
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            string ar = _tbArchive.Text.Trim().TrimEnd('\\');
            if (roots.Length == 0) { MessageBox.Show("At least one main root is required."); return false; }
            if (ar.Length < 3) { MessageBox.Show("Archive root path looks invalid."); return false; }
            var err = Cfg.ValidationError(roots, ar);
            if (err != null) { MessageBox.Show(err, "Settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
            var warn = Cfg.SameDriveWarning(roots, ar);
            if (warn != null && MessageBox.Show(warn + "\n\nContinue anyway?", "Settings",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
            if (!Directory.Exists(ar))
            {
                var r = MessageBox.Show($"Archive root does not exist:\n{ar}\n\nCreate it?", "Settings",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return false;
                try { Directory.CreateDirectory(ar); } catch (Exception ex) { MessageBox.Show("Create failed: " + ex.Message); return false; }
            }
            var missing = roots.Where(x => !Directory.Exists(x)).ToArray();
            if (missing.Length > 0 &&
                MessageBox.Show($"Main root(s) not found:\n{string.Join("\n", missing)}\n\nSave anyway?",
                    "Settings", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return false;

            Result = new Cfg { mainRoots = roots, archiveRoot = ar, excludedLibs = excluded };
            return true;
        }
    }

    sealed class SetupForm : Form
    {
        public Cfg Result = new();
        readonly ListBox _listRoots = new();
        readonly TextBox _tbArchive = new();

        public SetupForm()
        {
            Text = "Welcome to EW Archive Manager  v" + Application.ProductVersion;
            Width = 880; Height = 660;
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = MaximizeBox = false;

            var head = new Label
            {
                Text = "Welcome to EW Archive Manager  v" + Application.ProductVersion,
                Font = new Font("Segoe UI Semibold", 14f),
                AutoSize = true,
                Location = new Point(20, 16),
            };
            var intro = new Label
            {
                Text = "This tool moves unused EastWest mic positions to an archive drive to free space.\n\n" +
                       "Step 1: point it at the folders that directly contain your EastWest libraries\n" +
                       "(e.g. F:\\Libraries\\EW, where each library folder holds its 'Samples' folder).\n" +
                       "Step 2: choose the archive root where mic folders get mirrored.",
                AutoSize = true,
                Location = new Point(20, 48),
                ForeColor = Color.DimGray,
            };

            var grpRoots = new GroupBox
            {
                Text = "Main library roots",
                Location = new Point(16, 168),
                Size = new Size(832, 246),
            };
            _listRoots.SetBounds(14, 26, 700, 150);
            _listRoots.HorizontalScrollbar = true;
            var btnAdd = new Button { Text = "Add folder...", Location = new Point(724, 26), AutoSize = true };
            btnAdd.Click += (_, __) =>
            {
                using var d = new FolderBrowserDialog { ShowNewFolderButton = false };
                if (d.ShowDialog(this) == DialogResult.OK && !_listRoots.Items.Contains(d.SelectedPath))
                    _listRoots.Items.Add(d.SelectedPath.TrimEnd('\\'));
            };
            var btnRemove = new Button { Text = "Remove", Location = new Point(724, 58), AutoSize = true };
            btnRemove.Click += (_, __) =>
            {
                if (_listRoots.SelectedItem != null) _listRoots.Items.Remove(_listRoots.SelectedItem);
            };
            var btnDetect = new Button { Text = "Auto-detect", Location = new Point(724, 90), AutoSize = true };
            var lblDetect = new Label
            { Text = "", AutoSize = true, Location = new Point(14, 208), ForeColor = Color.DimGray };
            btnDetect.Click += (_, __) =>
            {
                lblDetect.Text = "searching drives...";
                Application.DoEvents();
                _listRoots.Items.Clear();
                var found = DetectLibRoots();
                foreach (var r in found) _listRoots.Items.Add(r);
                lblDetect.Text = found.Count > 0
                    ? $"found {found.Count} candidate root(s) - review and edit the list:"
                    : "no candidates found - add folders manually";
            };
            var roots = new List<Control> { _listRoots, btnAdd, btnRemove, btnDetect };
            foreach (var c in roots) grpRoots.Controls.Add(c);
            grpRoots.Controls.Add(lblDetect);
            btnAdd.BringToFront(); btnRemove.BringToFront(); btnDetect.BringToFront();

            var grpArc = new GroupBox
            {
                Text = "Archive root",
                Location = new Point(16, 424),
                Size = new Size(832, 90),
            };
            _tbArchive.SetBounds(14, 30, 700, 24);
            _tbArchive.Text = SuggestArchiveRoot();
            var btnBrowse = new Button { Text = "Browse...", Location = new Point(724, 28), AutoSize = true };
            btnBrowse.Click += (_, __) =>
            {
                using var d = new FolderBrowserDialog { SelectedPath = _tbArchive.Text };
                if (d.ShowDialog(this) == DialogResult.OK) _tbArchive.Text = d.SelectedPath;
            };
            grpArc.Controls.Add(_tbArchive);
            grpArc.Controls.Add(btnBrowse);
            btnBrowse.BringToFront();

            var btns = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 50, Padding = new Padding(8) };
            var ok = new Button { Text = "Start", DialogResult = DialogResult.OK, AutoSize = true };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
            ok.Click += (_, __) => { if (!TryBuild()) DialogResult = DialogResult.None; };
            btns.Controls.Add(cancel); btns.Controls.Add(ok);
            ok.Select();

            Controls.Add(grpRoots);
            Controls.Add(grpArc);
            Controls.Add(head);
            Controls.Add(intro);
            Controls.Add(btns);
        }

        bool TryBuild()
        {
            var roots = _listRoots.Items.Cast<string>()
                .Select(s => s.Trim().TrimEnd('\\')).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string ar = _tbArchive.Text.Trim().TrimEnd('\\');
            var err = Cfg.ValidationError(roots, ar);
            if (err != null) { MessageBox.Show(this, err, "Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
            if (!Directory.Exists(ar))
            {
                var r = MessageBox.Show(this, $"Archive root does not exist:\n{ar}\n\nCreate it?", "Setup",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return false;
                try { Directory.CreateDirectory(ar); }
                catch (Exception ex) { MessageBox.Show(this, "Create failed: " + ex.Message, "Setup"); return false; }
            }
            var warn = Cfg.SameDriveWarning(roots, ar);
            if (warn != null && MessageBox.Show(this, warn + "\n\nContinue anyway?", "Setup",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
            Result = new Cfg { mainRoots = roots, archiveRoot = ar, excludedLibs = Array.Empty<string>() };
            return true;
        }

        static string SuggestArchiveRoot()
        {
            try
            {
                var best = DriveInfo.GetDrives()
                    .Where(d => d.DriveType == DriveType.Fixed && d.IsReady && d.TotalFreeSpace > (long)1 << 31)
                    .OrderByDescending(d => d.TotalFreeSpace)
                    .FirstOrDefault();
                return best != null ? Path.Combine(best.RootDirectory.FullName, "EWArchive") : "";
            }
            catch { return ""; }
        }

        public static List<string> DetectLibRoots()
        {
            var roots = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                int visited = 0;
                var queue = new Queue<(string Path, int Depth)>();
                queue.Enqueue((drive.RootDirectory.FullName, 0));
                while (queue.Count > 0 && visited < 8000)
                {
                    var (dir, depth) = queue.Dequeue();
                    if (depth > 3) continue;
                    List<string> children;
                    try
                    {
                        visited++;
                        children = Directory.EnumerateDirectories(dir).ToList();
                    }
                    catch { continue; }
                    int libLike = children.Count(IsLibDir);
                    bool isEwContainer = string.Equals(Path.GetFileName(dir), "EW", StringComparison.OrdinalIgnoreCase);
                    if (depth >= 1 && (libLike >= 2 || (isEwContainer && libLike >= 1)))
                    {
                        roots.Add(Path.TrimEndingDirectorySeparator(dir));
                        continue;
                    }
                    foreach (var c in children) queue.Enqueue((c, depth + 1));
                }
            }
            return roots.ToList();
        }

        // a "library dir" looks like <lib>\...Samples...
        static bool IsLibDir(string dir)
        {
            try { return Directory.EnumerateDirectories(dir, "*samples*").Any(); }
            catch { return false; }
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
        bool _needsSetup;

        public MainForm(string baseDir)
        {
            _baseDir = baseDir;
            _cfgPath = Path.Combine(baseDir, "EWArchiveConfig.json");
            _statePath = Path.Combine(baseDir, "EWArchiveState.json");
            _logDir = Path.Combine(baseDir, "Logs");
            _cfg = Cfg.LoadOrCreate(_cfgPath, out bool cfgExisted);
            _needsSetup = !cfgExisted || _cfg.mainRoots.Length == 0 || _cfg.archiveRoot.Length == 0;
            Directory.CreateDirectory(_logDir);

            Text = "EW Archive Manager  v" + Application.ProductVersion;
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
            var bPlan = MkTopButton("▶  Plan & Execute...", accent: true);
            var bSet  = MkTopButton("⚙  Settings...");
            bScan.Click += async (_, __) => await ScanAsync(bScan);
            bPlan.Click += (_, __) => PlanAndExecute();
            bSet.Click  += (_, __) => OpenSettings();
            top.Controls.Add(bScan); top.Controls.Add(bPlan); top.Controls.Add(bSet);

            var title = new Label
            {
                AutoSize = false,
                Width = 420,
                Height = 36,
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                ForeColor = Color.Gainsboro,
                Font = new Font("Segoe UI Semibold", 11.5f, FontStyle.Regular),
                Text = "EW Archive Manager  v" + Application.ProductVersion,
            };
            top.Controls.Add(title);

            _split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
            StyleGrid(_gridLibs);
            StyleGrid(_gridLibs);
            EnableDoubleBuffer(_gridLibs);
            _gridLibs.RowTemplate.Height = 30;
            _gridLibs.ColumnHeadersHeight = 34;
            _gridLibs.CellMouseClick += GridLibs_CellClick;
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
            _gridDetail.CellMouseClick += GridDetail_CellClick;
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
            Shown += async (_, __) => await StartupAsync(bScan);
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

        async Task StartupAsync(Button bScan)
        {
            if (_needsSetup)
            {
                using var setup = new SetupForm();
                if (setup.ShowDialog(this) == DialogResult.OK)
                {
                    _cfg = setup.Result;
                    try { File.WriteAllText(_cfgPath, JsonSerializer.Serialize(_cfg, new JsonSerializerOptions { WriteIndented = true })); }
                    catch (Exception ex) { MessageBox.Show("Saving config failed: " + ex.Message); }
                }
                _needsSetup = false;
            }
            await ScanAsync(bScan);
        }

        async Task ScanAsync(Button bScan)
        {
            bScan.Enabled = false;
            SetStatus("scanning...");
            var prog = new Progress<string>(SetStatus);
            var walk = new List<string>();
            try
            {
                _libs = await Task.Run(() => Engine.Scan(_cfg, m =>
                {
                    lock (walk) walk.Add(m);
                    ((IProgress<string>)prog).Report(m);
                }));
                _touched.Clear();
                await Task.Run(() => Engine.ApplyDefaults(_libs, _cfg));
                _selLib = _libs.FirstOrDefault(l => !l.Duplicate) ?? _libs.FirstOrDefault();
                Populate();
                if (_libs.Count == 0)
                {
                    SetStatus("no EastWest libraries found - check Settings");
                    MessageBox.Show(this,
                        "No EastWest libraries were found.\n\nMain roots checked:\n" +
                        (string.Join("\n", _cfg.mainRoots) is { Length: > 0 } roots ? roots : "(none configured)") +
                        "\n\nEach root should directly contain your library folders, each holding a\n'Samples' subfolder (e.g. F:\\Libraries\\EW\\EW Fab Four Live\\Fab Four Samples).\n\nCheck the paths in Settings if this doesn't look right.",
                        "No libraries found", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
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
                try
                {
                    lock (walk)
                    {
                        walk.Insert(0, "archive root: " + _cfg.archiveRoot);
                        foreach (var r in _cfg.mainRoots) walk.Insert(0, $"main root: {r} (exists={Directory.Exists(r)})");
                        File.WriteAllText(Path.Combine(_logDir, "last_scan_walk.txt"), string.Join("\r\n", walk));
                    }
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

        void GridLibs_CellClick(object? sender, DataGridViewCellMouseEventArgs e)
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
                if (!OnCheckBox(_gridLibs, e)) { PopulateDetail(); return; }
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

        // click counts only on the drawn checkbox square, so users can select a
        // cell without flipping every folder of that mic code
        static bool OnCheckBox(DataGridView grid, DataGridViewCellMouseEventArgs e)
        {
            var bounds = grid.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, false);
            int box = 24;
            int x = (bounds.Width - box) / 2;
            int y = (bounds.Height - box) / 2;
            return e.X >= x && e.X < x + box && e.Y >= y && e.Y < y + box;
        }

        void GridDetail_CellClick(object? sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.RowIndex < 0 || _selLib == null) return;
            var row = _gridDetail.Rows[e.RowIndex];
            if (_gridDetail.Columns[e.ColumnIndex].Name == "Desired")
            {
                string? inst = row.Cells["Instrument"].Value as string;
                string? fld = row.Cells["Folder"].Value as string;
                var g = _selLib.MicGroups.FirstOrDefault(x => x.Code == _selCode && x.Instrument == inst && x.Folder == fld);
                if (g == null) return;
                if (!OnCheckBox(_gridDetail, e)) return;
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





