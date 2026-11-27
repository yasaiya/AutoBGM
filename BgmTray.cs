// AutoBGM : 他アプリの音が鳴っている間だけ止まる常駐BGMプレーヤー
// .NET Framework 4.x 付属の csc.exe (C# 5) でビルドする
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using MediaPlayer = System.Windows.Media.MediaPlayer;

namespace AutoBgm
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool isNew;
            using (new Mutex(true, "AutoBGM_SingleInstance", out isNew))
            {
                if (!isNew) return;
                Application.EnableVisualStyles();
                Application.Run(new TrayApp());
            }
        }
    }

    // 「他アプリの音で止めるか」の判定
    class SoundGate
    {
        const double GapSeconds = 0.4;   // これより短い無音は音の継続とみなす
        public double StopDelay = 1.0;   // この秒数鳴り続けたら停止 (操作音・通知音を無視)
        public double ResumeDelay = 2.0; // この秒数無音なら再開
        public bool Blocked { get; private set; }
        DateTime start = DateTime.MinValue;
        DateTime last = DateTime.MinValue;

        public void Update(bool sounding, DateTime now)
        {
            if (sounding)
            {
                if ((now - last).TotalSeconds > GapSeconds) start = now;
                last = now;
                if ((now - start).TotalSeconds >= StopDelay) Blocked = true;
            }
            else if (Blocked && (now - last).TotalSeconds >= ResumeDelay)
            {
                Blocked = false;
            }
        }
    }

    class Playlist
    {
        public string Name;
        public readonly List<string> Sources = new List<string>(); // フォルダ/ファイル
    }

    // 指定した時間帯だけプレイリストを切り替えるルール
    class Rule
    {
        public string Name = "寝る時間";
        public TimeSpan Start = new TimeSpan(22, 0, 0);
        public TimeSpan End = new TimeSpan(7, 0, 0);
        public string Playlist; // null なら切り替えない
        public string Memo = "";

        // now を含む時間帯のうち、最も後に始まったルール (なければ null)
        public static Rule Active(IEnumerable<Rule> rules, DateTime now, out DateTime startedAt)
        {
            Rule result = null;
            startedAt = DateTime.MinValue;
            foreach (Rule rule in rules)
            {
                if (rule.Playlist == null || rule.Start == rule.End) continue;
                DateTime from = now.Date + rule.Start;
                if (from > now) from = from.AddDays(-1);
                TimeSpan length = rule.End - rule.Start;
                if (length < TimeSpan.Zero) length += TimeSpan.FromDays(1); // 日付をまたぐ
                if (now < from + length && from >= startedAt) { startedAt = from; result = rule; }
            }
            return result;
        }
    }

    // メニューの見出し。区切り線を土台にして、左端から描く (選択・クリックはできない)
    class MenuTitle : ToolStripSeparator
    {
        const TextFormatFlags Flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix;
        readonly Font bold = new Font(SystemFonts.MenuFont, FontStyle.Bold);

        public MenuTitle(string text) { Text = text; }

        public override Size GetPreferredSize(Size constrainingSize)
        {
            Size size = TextRenderer.MeasureText(Text, bold);
            return new Size(size.Width + 16, size.Height + 8);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var area = new Rectangle(Point.Empty, Size);
            e.Graphics.FillRectangle(SystemBrushes.Control, area);
            area.X += 8;
            area.Width -= 8;
            TextRenderer.DrawText(e.Graphics, Text, bold, area, SystemColors.ControlText, Flags);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) bold.Dispose();
            base.Dispose(disposing);
        }
    }

    class TrayApp : ApplicationContext
    {
        static readonly string[] Extensions = { ".mp3", ".wav", ".wma", ".m4a", ".aac", ".flac" };
        static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AutoBGM", "settings.txt");

        readonly NotifyIcon tray = new NotifyIcon();
        readonly Form owner = new Form { ShowInTaskbar = false }; // ダイアログの親 (表示しない)
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 150 };
        readonly MediaPlayer player = new MediaPlayer();
        readonly SoundGate gate = new SoundGate();
        readonly AudioMonitor monitor = new AudioMonitor();
        readonly Random random = new Random();

        readonly List<Playlist> playlists = new List<Playlist>();
        readonly List<Rule> rules = new List<Rule>();
        string baseName;       // 時間帯の外で使うプレイリスト
        string activeName;     // いま読み込んでいるプレイリスト
        Rule currentRule;      // 時間帯に入っているルール
        DateTime currentStart; // その時間帯が始まった日時
        readonly List<string> excluded = new List<string>(); // 無視するプロセス名
        List<string> tracks = new List<string>();
        int index;
        int failures;
        int volume = 30;
        bool userPaused;
        bool playing;
        string lastDetected;

        ToolStripMenuItem statusItem, ruleItem, pauseItem, excludeItem, clearItem;

        public TrayApp()
        {
            LoadSettings();
            player.MediaEnded += delegate { failures = 0; Next(); };
            player.MediaFailed += delegate
            {
                failures++;
                if (failures < tracks.Count) Next();
                else
                {
                    tracks.Clear();
                    player.Close();
                    playing = false;
                    Notify("再生できる曲がありません。");
                }
            };

            tray.Icon = CreateIcon();
            tray.ContextMenuStrip = BuildMenu();
            tray.DoubleClick += delegate { TogglePause(); };
            tray.Visible = true;

            ApplySchedule(DateTime.Now);
            timer.Tick += delegate { Tick(); };
            timer.Start();
            if (tracks.Count == 0) Notify("アイコンを右クリックし、一番上の項目からプレイリストを追加してください。");
        }

        ContextMenuStrip BuildMenu()
        {
            var menu = new ContextMenuStrip();
            statusItem = new ToolStripMenuItem("");
            pauseItem = new ToolStripMenuItem("一時停止", null, delegate { TogglePause(); });
            excludeItem = new ToolStripMenuItem("", null, delegate
            {
                if (lastDetected != null && !excluded.Contains(lastDetected)) excluded.Add(lastDetected);
                SaveSettings();
            });
            clearItem = new ToolStripMenuItem("除外アプリをすべて解除", null, delegate { excluded.Clear(); SaveSettings(); });

            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(pauseItem);
            menu.Items.Add("次の曲", null, delegate { Next(); });
            ruleItem = new ToolStripMenuItem("プレイリストの自動切替設定");
            menu.Items.Add(ruleItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(VolumeMenu());
            menu.Items.Add(Choices("停止するまでの時間", new double[] { 0.5, 1, 2, 3 }, "秒",
                () => gate.StopDelay, v => gate.StopDelay = v));
            menu.Items.Add(Choices("再開するまでの時間", new double[] { 1, 2, 5, 10, 30 }, "秒",
                () => gate.ResumeDelay, v => gate.ResumeDelay = v));
            menu.Items.Add(excludeItem);
            menu.Items.Add(clearItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("保存場所を開く", null, delegate { OpenPath(Application.StartupPath); });
            menu.Items.Add("README.txt を開く", null, delegate
            {
                OpenPath(Path.Combine(Application.StartupPath, "README.txt"));
            });
            menu.Items.Add("settings.txt を開く", null, delegate { OpenSettings(); });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("終了", null, delegate { ExitThread(); });

            BuildPlaylistMenu();
            BuildRuleMenu();
            menu.Opening += delegate
            {
                statusItem.Text = Escape(StatusText());
                BuildPlaylistMenu();
                BuildRuleMenu();
                pauseItem.Text = userPaused ? "再生を再開" : "一時停止";
                excludeItem.Enabled = lastDetected != null && !excluded.Contains(lastDetected);
                excludeItem.Text = lastDetected == null
                    ? "検出したアプリを除外" : Escape("「" + lastDetected + "」の音を無視する");
                clearItem.Enabled = excluded.Count > 0;
            };
            return menu;
        }

        // 一番上の「再生中: 曲名」のサブメニュー
        void BuildPlaylistMenu()
        {
            var items = statusItem.DropDownItems;
            var old = items.Cast<ToolStripItem>().ToArray();
            items.Clear();
            foreach (ToolStripItem item in old) item.Dispose();
            items.Add(new MenuTitle("プレイリスト管理"));
            foreach (Playlist list in playlists)
            {
                string name = list.Name;
                items.Add(new ToolStripMenuItem(Escape(name), null, delegate { Select(name); })
                    { Checked = name == activeName });
            }
            if (playlists.Count > 0) items.Add(new ToolStripSeparator());
            items.Add("追加 (フォルダ)...", null, delegate { ChooseFolder(); });
            items.Add("追加 (ファイル)...", null, delegate { ChooseFiles(); });
            if (activeName != null)
            {
                items.Add(new ToolStripSeparator());
                items.Add("既存のプレイリストを編集", null, delegate { OpenSettings(); });
                items.Add(Escape("「" + activeName + "」を削除..."), null, delegate { DeleteActive(); });
            }
        }

        void OpenSettings()
        {
            if (!File.Exists(SettingsPath)) SaveSettings();
            OpenPath(SettingsPath);
        }

        ToolStripMenuItem VolumeMenu()
        {
            var parent = new ToolStripMenuItem("");
            var slider = new TrackBar
            {
                Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 5, TickFrequency = 10,
                Width = 220, BackColor = SystemColors.Window, Value = volume
            };
            Action showValue = () => parent.Text = "音量: " + volume + "%";
            slider.ValueChanged += delegate
            {
                volume = slider.Value;
                player.Volume = volume / 100.0;
                showValue();
            };
            parent.DropDownItems.Add(new ToolStripControlHost(slider) { AutoSize = false, Size = slider.Size });
            parent.DropDown.Closed += delegate { SaveSettings(); };
            showValue();
            return parent;
        }

        void OpenPath(string path)
        {
            try { Process.Start(path); }
            catch (System.ComponentModel.Win32Exception) { Notify("開けませんでした: " + path); }
            catch (FileNotFoundException) { Notify("見つかりません: " + path); }
        }

        ToolStripMenuItem Choices(string title, double[] values, string unit, Func<double> get, Action<double> set)
        {
            var parent = new ToolStripMenuItem(title);
            foreach (double v in values)
            {
                double value = v;
                var item = new ToolStripMenuItem(value + unit);
                item.Click += delegate { set(value); SaveSettings(); };
                parent.DropDownItems.Add(item);
            }
            parent.DropDownOpening += delegate
            {
                for (int i = 0; i < values.Length; i++)
                    ((ToolStripMenuItem)parent.DropDownItems[i]).Checked = Math.Abs(values[i] - get()) < 0.001;
            };
            return parent;
        }

        static string Escape(string s) { return s.Replace("&", "&&"); }

        void Tick()
        {
            UpdateSchedule(DateTime.Now);
            string name = monitor.FindSoundingProcess(excluded);
            if (name != null) lastDetected = name;
            gate.Update(name != null, DateTime.UtcNow);
            Apply();

            string text = "AutoBGM - " + StatusText();
            tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        // 現在の状態に合わせて再生/一時停止する
        void Apply()
        {
            bool shouldPlay = tracks.Count > 0 && !userPaused && !gate.Blocked;
            if (shouldPlay == playing) return;
            if (shouldPlay) player.Play(); else player.Pause();
            playing = shouldPlay;
        }

        string StatusText()
        {
            if (tracks.Count == 0) return "曲なし";
            if (userPaused) return "一時停止中";
            if (gate.Blocked) return "待機中: " + lastDetected;
            return "再生中: " + Path.GetFileNameWithoutExtension(tracks[index]);
        }

        void TogglePause() { userPaused = !userPaused; Apply(); }

        void Next()
        {
            if (tracks.Count == 0) return;
            index++;
            if (index >= tracks.Count)
            {
                // 一巡したらシャッフルし直す (同じ曲が連続しないようにする)
                string previous = tracks[tracks.Count - 1];
                Shuffle();
                if (tracks.Count > 1 && tracks[0] == previous)
                {
                    tracks[0] = tracks[tracks.Count - 1];
                    tracks[tracks.Count - 1] = previous;
                }
                index = 0;
            }
            Open();
        }

        void Open()
        {
            player.Close();
            player.Open(new Uri(tracks[index], UriKind.Absolute));
            player.Volume = volume / 100.0; // Close() で 50% に戻るので、開くたびに設定する
            playing = false;
            Apply();
        }

        void Shuffle()
        {
            for (int i = tracks.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                string t = tracks[i]; tracks[i] = tracks[j]; tracks[j] = t;
            }
        }

        void Reload()
        {
            var found = new List<string>();
            Playlist current = Find(activeName);
            foreach (string source in current == null ? new List<string>() : current.Sources)
            {
                if (Directory.Exists(source)) AddFolder(source, found);
                else if (File.Exists(source) && IsAudio(source)) found.Add(source);
            }
            tracks = found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            index = 0;
            failures = 0;
            player.Close();
            playing = false;
            if (tracks.Count == 0) return;
            Shuffle();
            Open();
        }

        static bool IsAudio(string path)
        {
            return Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());
        }

        static void AddFolder(string folder, List<string> found)
        {
            try
            {
                found.AddRange(Directory.GetFiles(folder).Where(IsAudio));
                foreach (string sub in Directory.GetDirectories(folder))
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) AddFolder(sub, found);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }

        void ChooseFolder()
        {
            using (var dialog = new FolderBrowserDialog { Description = "曲のフォルダを選択 (サブフォルダも含む)" })
            {
                if (dialog.ShowDialog(owner) == DialogResult.OK)
                    AddPlaylist(dialog.SelectedPath, new[] { dialog.SelectedPath });
            }
        }

        void ChooseFiles()
        {
            string filter = string.Join(";", Extensions.Select(e => "*" + e).ToArray());
            using (var dialog = new OpenFileDialog { Multiselect = true, Filter = "音楽ファイル|" + filter })
            {
                if (dialog.ShowDialog(owner) == DialogResult.OK)
                    AddPlaylist(Path.GetDirectoryName(dialog.FileNames[0]), dialog.FileNames);
            }
        }

        Playlist Find(string name) { return playlists.FirstOrDefault(p => p.Name == name); }

        static string BaseName(string folder)
        {
            string name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar));
            return string.IsNullOrEmpty(name) ? folder : name;
        }

        void AddPlaylist(string folder, string[] paths)
        {
            string baseName = BaseName(folder), name = baseName;
            for (int n = 2; Find(name) != null; n++) name = baseName + " (" + n + ")";
            var list = new Playlist { Name = name };
            list.Sources.AddRange(paths);
            playlists.Add(list);
            Select(name);
            if (tracks.Count == 0) Notify("対応する音楽ファイルが見つかりません。");
        }

        // 手動の切り替え。時間帯の中での選択は、その時間帯が終わるまで有効
        void Select(string name)
        {
            if (currentRule == null || baseName == null) baseName = name;
            userPaused = false;
            SaveSettings();
            Activate(name);
            Apply();
        }

        void Activate(string name)
        {
            if (name == activeName) return;
            activeName = name;
            Reload();
        }

        void DeleteActive()
        {
            string name = activeName;
            if (MessageBox.Show(owner, "プレイリスト「" + name + "」を削除しますか?\n(曲のファイルは消えません)",
                "AutoBGM", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            RemovePlaylist(name);
        }

        void RemovePlaylist(string name)
        {
            playlists.RemoveAll(p => p.Name == name);
            foreach (Rule rule in rules)
                if (rule.Playlist == name) rule.Playlist = null;
            if (baseName == name) baseName = null;
            if (baseName == null && playlists.Count > 0)
            {
                Playlist other = playlists.FirstOrDefault(p => rules.All(r => r.Playlist != p.Name))
                    ?? playlists[0];
                baseName = other.Name;
            }
            SaveSettings();
            if (activeName == name) { activeName = null; Reload(); }
            ApplySchedule(DateTime.Now);
        }

        // いまの時刻に合うプレイリストを読み込む
        void ApplySchedule(DateTime now)
        {
            currentRule = Rule.Active(rules, now, out currentStart);
            Activate(currentRule != null ? currentRule.Playlist : baseName);
        }

        // 時間帯の開始/終了をまたいだときだけ切り替える
        void UpdateSchedule(DateTime now)
        {
            DateTime startedAt;
            Rule rule = Rule.Active(rules, now, out startedAt);
            if (rule != currentRule || startedAt != currentStart) ApplySchedule(now);
        }

        void BuildRuleMenu()
        {
            var items = ruleItem.DropDownItems;
            items.Clear();
            items.Add("ルールを追加", null, delegate { EditRule(null); });
            if (rules.Count > 0) items.Add(new ToolStripSeparator());
            foreach (Rule r in rules)
            {
                Rule rule = r;
                items.Add(Escape(rule.Name + "を編集"), null, delegate { EditRule(rule); });
            }
        }

        // rule が null なら新規追加
        void EditRule(Rule rule)
        {
            using (var dialog = new RuleDialog(playlists.Select(p => p.Name).ToArray(), rule))
            {
                DialogResult result = dialog.ShowDialog(owner);
                if (result == DialogResult.OK)
                {
                    if (rule == null) rules.Add(dialog.Result);
                    else if (rules.Contains(rule)) rules[rules.IndexOf(rule)] = dialog.Result;
                }
                else if (result == DialogResult.Abort) rules.Remove(rule); // 削除
                else return;
            }
            SaveSettings();
            ApplySchedule(DateTime.Now);
        }

        void Notify(string message) { tray.ShowBalloonTip(5000, "AutoBGM", message, ToolTipIcon.Info); }

        void LoadSettings()
        {
            string night = null; // 旧形式の読み込み用
            TimeSpan nightStart = new TimeSpan(23, 0, 0), nightEnd = new TimeSpan(7, 0, 0);
            try
            {
                if (!File.Exists(SettingsPath)) return;
                foreach (string line in File.ReadAllLines(SettingsPath, Encoding.UTF8))
                {
                    int p = line.IndexOf('=');
                    if (p < 0) continue;
                    string key = line.Substring(0, p), value = line.Substring(p + 1);
                    double number;
                    bool isNumber = double.TryParse(value, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out number);
                    TimeSpan time;
                    bool isTime = TimeSpan.TryParse(value, out time)
                        && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1);
                    if (key == "playlist") playlists.Add(new Playlist { Name = value });
                    else if (key == "source")
                    {
                        // playlist 行がない旧形式の設定は、フォルダ名のプレイリストにする
                        if (playlists.Count == 0)
                            playlists.Add(new Playlist { Name = BaseName(
                                Directory.Exists(value) ? value : Path.GetDirectoryName(value) ?? value) });
                        playlists[playlists.Count - 1].Sources.Add(value);
                    }
                    else if (key == "current") baseName = value;
                    else if (key == "rule") rules.Add(new Rule { Name = value });
                    // time は旧形式 (トリガー時刻) の開始時刻
                    else if ((key == "start" || key == "time") && isTime && rules.Count > 0)
                        rules[rules.Count - 1].Start = time;
                    else if (key == "end" && isTime && rules.Count > 0) rules[rules.Count - 1].End = time;
                    else if (key == "target" && rules.Count > 0) rules[rules.Count - 1].Playlist = value;
                    else if (key == "memo" && rules.Count > 0) rules[rules.Count - 1].Memo = Unescape(value);
                    // 以下は旧形式 (寝る時間の設定)
                    else if (key == "night") night = value;
                    else if (key == "nightstart" && isTime) nightStart = time;
                    else if (key == "nightend" && isTime) nightEnd = time;
                    else if (key == "exclude") excluded.Add(value);
                    else if (key == "volume" && isNumber) volume = (int)Math.Max(0, Math.Min(100, number));
                    else if (key == "stop" && isNumber) gate.StopDelay = number;
                    else if (key == "resume" && isNumber) gate.ResumeDelay = number;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                if (Find(baseName) == null) baseName = playlists.Count > 0 ? playlists[0].Name : null;
                if (rules.Count == 0 && night != null)
                    rules.Add(new Rule { Start = nightStart, End = nightEnd, Playlist = night });
                foreach (Rule rule in rules)
                    if (Find(rule.Playlist) == null) rule.Playlist = null;
            }
        }

        static string EscapeLines(string s) { return s.Replace("\\", "\\\\").Replace("\r", "").Replace("\n", "\\n"); }

        static string Unescape(string s)
        {
            var result = new StringBuilder();
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    i++;
                    if (s[i] == 'n') result.Append("\r\n"); else result.Append(s[i]);
                }
                else result.Append(s[i]);
            }
            return result.ToString();
        }

        void SaveSettings()
        {
            try
            {
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                var lines = new List<string>
                {
                    "volume=" + volume.ToString(inv),
                    "stop=" + gate.StopDelay.ToString(inv),
                    "resume=" + gate.ResumeDelay.ToString(inv)
                };
                lines.AddRange(excluded.Select(s => "exclude=" + s));
                if (baseName != null) lines.Add("current=" + baseName);
                foreach (Playlist list in playlists)
                {
                    lines.Add("playlist=" + list.Name);
                    lines.AddRange(list.Sources.Select(s => "source=" + s));
                }
                foreach (Rule rule in rules)
                {
                    lines.Add("rule=" + rule.Name);
                    lines.Add("start=" + rule.Start.ToString(@"hh\:mm"));
                    lines.Add("end=" + rule.End.ToString(@"hh\:mm"));
                    if (rule.Playlist != null) lines.Add("target=" + rule.Playlist);
                    if (rule.Memo.Length > 0) lines.Add("memo=" + EscapeLines(rule.Memo));
                }
                Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath));
                File.WriteAllLines(SettingsPath, lines.ToArray(), Encoding.UTF8);
            }
            catch (IOException) { Notify("設定を保存できませんでした。"); }
            catch (UnauthorizedAccessException) { Notify("設定を保存できませんでした。"); }
        }

        static Icon CreateIcon()
        {
            using (var bitmap = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bitmap))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.FillEllipse(Brushes.SeaGreen, 0, 0, 31, 31);
                    g.FillPolygon(Brushes.White, new[] { new Point(11, 7), new Point(25, 16), new Point(11, 25) });
                }
                return Icon.FromHandle(bitmap.GetHicon());
            }
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            player.Close();
            tray.Visible = false;
            tray.Dispose();
            owner.Dispose();
            base.ExitThreadCore();
        }
    }

    class RuleDialog : Form
    {
        const string None = "（切り替えない）";
        readonly TextBox name = CueBox("寝る時間");
        readonly TextBox start = CueBox("22:00");
        readonly TextBox end = CueBox("07:00");
        readonly ComboBox list = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        readonly TextBox memo = new TextBox
        {
            Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Width = 240, Height = 70
        };

        public Rule Result { get; private set; }

        public RuleDialog(string[] playlistNames, Rule rule)
        {
            Text = rule == null ? "ルールを追加" : "ルールを編集";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = MinimizeBox = ShowInTaskbar = false;
            TopMost = true;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            start.ImeMode = end.ImeMode = ImeMode.Disable;
            list.Items.Add(None);
            list.Items.AddRange(playlistNames);
            list.SelectedIndex = 0;
            if (rule != null)
            {
                name.Text = rule.Name;
                start.Text = rule.Start.ToString(@"hh\:mm");
                end.Text = rule.End.ToString(@"hh\:mm");
                if (rule.Playlist != null) list.SelectedIndex = Math.Max(0, list.Items.IndexOf(rule.Playlist));
                memo.Text = rule.Memo;
            }

            var buttons = new FlowLayoutPanel { AutoSize = true };
            var ok = new Button { Text = "保存" };
            ok.Click += delegate { Accept(); };
            var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(ok);
            buttons.Controls.Add(cancel);
            if (rule != null)
            {
                var delete = new Button { Text = "削除" };
                delete.Click += delegate
                {
                    if (MessageBox.Show(this, "このルールを削除しますか?", "AutoBGM",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                        DialogResult = DialogResult.Abort;
                };
                buttons.Controls.Add(delete);
            }
            AcceptButton = ok;
            CancelButton = cancel;

            var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(10) };
            AddRow(table, "ルール名", name);
            AddRow(table, "開始時刻", start);
            AddRow(table, "終了時刻", end);
            AddRow(table, "プレイリスト", list);
            AddRow(table, "メモ", memo);
            table.Controls.Add(buttons);
            table.SetColumnSpan(buttons, 2);
            Controls.Add(table);
        }

        // 空欄の項目はプレースホルダーの値にする
        void Accept()
        {
            var rule = new Rule { Memo = memo.Text };
            if (name.Text.Trim().Length > 0) rule.Name = name.Text.Trim();
            if (!ReadTime(start, ref rule.Start) || !ReadTime(end, ref rule.End)) return;
            if (rule.Start == rule.End)
            {
                MessageBox.Show(this, "開始時刻と終了時刻は別の時刻にしてください。", "AutoBGM");
                end.Focus();
                return;
            }
            if (list.SelectedIndex > 0) rule.Playlist = (string)list.SelectedItem;
            Result = rule;
            DialogResult = DialogResult.OK;
        }

        // 空欄なら value は変えない。形式が違えば false
        bool ReadTime(TextBox box, ref TimeSpan value)
        {
            string text = box.Text.Trim().Replace('：', ':');
            if (text.Length == 0) return true;
            DateTime parsed;
            if (DateTime.TryParseExact(text, "H:mm", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out parsed))
            {
                value = parsed.TimeOfDay;
                return true;
            }
            MessageBox.Show(this, "時刻は 22:00 の形式で入力してください。", "AutoBGM");
            box.Focus();
            return false;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, string lParam);

        // 入力欄にプレースホルダーを表示する
        static TextBox CueBox(string cue)
        {
            var box = new TextBox { Width = 240 };
            box.HandleCreated += delegate { SendMessage(box.Handle, 0x1501 /* EM_SETCUEBANNER */, new IntPtr(1), cue); };
            return box;
        }

        static void AddRow(TableLayoutPanel table, string label, Control control)
        {
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left });
            table.Controls.Add(control);
        }
    }

    // Windows Core Audio API で他プロセスの出力レベルを調べる
    class AudioMonitor
    {
        const float Threshold = 0.001f;
        readonly int ownPid = Process.GetCurrentProcess().Id;

        // 音を出しているアプリ名を返す (なければ null)
        public string FindSoundingProcess(List<string> excluded)
        {
            IMMDeviceEnumerator devices = null;
            IMMDeviceCollection collection = null;
            try
            {
                devices = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                Check(devices.EnumAudioEndpoints(0 /* 出力 */, 1 /* 有効 */, out collection));
                int count;
                Check(collection.GetCount(out count));
                for (int i = 0; i < count; i++)
                {
                    string name = ScanDevice(collection, i, excluded);
                    if (name != null) return name;
                }
            }
            catch (COMException) { }       // 機器の抜き差し中などは次回に再試行
            catch (InvalidCastException) { }
            finally { Release(collection); Release(devices); }
            return null;
        }

        string ScanDevice(IMMDeviceCollection collection, int i, List<string> excluded)
        {
            IMMDevice device = null;
            object manager = null;
            IAudioSessionEnumerator sessions = null;
            try
            {
                Check(collection.Item(i, out device));
                Guid iid = typeof(IAudioSessionManager2).GUID;
                Check(device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out manager));
                Check(((IAudioSessionManager2)manager).GetSessionEnumerator(out sessions));
                int count;
                Check(sessions.GetCount(out count));
                for (int j = 0; j < count; j++)
                {
                    object session = null;
                    try
                    {
                        Check(sessions.GetSession(j, out session));
                        string name = Inspect(session, excluded);
                        if (name != null) return name;
                    }
                    catch (COMException) { }
                    finally { Release(session); }
                }
            }
            finally { Release(sessions); Release(manager); Release(device); }
            return null;
        }

        string Inspect(object session, List<string> excluded)
        {
            var control = (IAudioSessionControl2)session;
            if (control.IsSystemSoundsSession() == 0) return null; // Windowsのシステム音は対象外

            int state;
            if (control.GetState(out state) != 0 || state != 1 /* Active */) return null;

            uint pid;
            if (control.GetProcessId(out pid) < 0 || pid == ownPid) return null;

            float peak;
            if (((IAudioMeterInformation)session).GetPeakValue(out peak) != 0 || peak < Threshold) return null;

            string name;
            try { using (var p = Process.GetProcessById((int)pid)) name = p.ProcessName; }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
            return excluded.Contains(name) ? null : name;
        }

        static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr, new IntPtr(-1)); }

        static void Release(object o) { if (o != null) Marshal.ReleaseComObject(o); }
    }

    // ---- COM 定義 (メソッドの並び順を変えないこと) ----
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr guid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid param);
        [PreserveSig] int SetGroupingParam(IntPtr param, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }
}
