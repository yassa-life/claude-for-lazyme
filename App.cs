using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Agent Tracker")]
[assembly: AssemblyVersion("1.2.0.0")]

public class Row
{
    public Session Source;
    public State State { get; set; }
    public string Title { get; set; }
    public string Where { get; set; }
    public string Detail { get; set; }
    public string Status { get; set; }
    public string Tokens { get; set; }
    public string Kinds { get; set; }
    public string Models { get; set; }
    public string Agent { get; set; }
    public string Hint { get; set; }
    public Visibility KindsShown { get { return Kinds == null ? Visibility.Collapsed : Visibility.Visible; } }
    public Visibility DetailShown { get { return Detail == null ? Visibility.Collapsed : Visibility.Visible; } }
    // Also what a screen reader says for the row.
    public override string ToString() { return string.Join(", ", new[] { Title, Status, Where, Detail, Tokens, Kinds, Models }.Where(x => !string.IsNullOrEmpty(x))); }
}

public class Bar
{
    public string Name { get; set; }
    public string Value { get; set; }
    public string Exact { get; set; }
    public double Share { get; set; }
    public override string ToString() { return Exact; }
}

static class Program
{
    static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentTracker");
    static readonly string SettingsFile = Path.Combine(Data, "settings.txt");
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static Application app;
    static Window dash, widget, preview;
    static Forms.NotifyIcon tray;
    static View view;
    static readonly Alerts alerts = new Alerts();
    static Row alerted;
    static State? filter;
    static int range;
    static readonly string[] picks = new string[3]; // chosen app, project and model, null for all
    static bool light = true, quitting, filling;
    static readonly ObservableCollection<Row> rows = new ObservableCollection<Row>();
    static Forms.ToolStripMenuItem showWidget, onTop, autoStart;

    [STAThread]
    static void Main(string[] args)
    {
        bool first;
        using (var wake = new EventWaitHandle(false, EventResetMode.AutoReset, "AgentTracker.Show", out first))
        {
            if (!first) { wake.Set(); return; } // already running: bring that one up
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add((ResourceDictionary)Xaml("Styles.xaml"));
            Theme(true);
            dash = (Window)Xaml("Dashboard.xaml");
            widget = (Window)Xaml("Widget.xaml");
            SetUpDashboard();
            SetUpTray();
            SetUpWidget();
            if (!args.Contains("--tray")) ShowDash();

            var scanner = new Scanner(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Path.Combine(Data, "history.bin"));
            var stop = new ManualResetEvent(false);
            var scan = new Thread(() => { do Scan(scanner); while (!stop.WaitOne(3000)); }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            scan.Start();
            new Thread(() => { while (true) { wake.WaitOne(); app.Dispatcher.BeginInvoke((Action)ShowDash); } }) { IsBackground = true }.Start();
            app.Run();

            tray.Dispose();
            stop.Set();
            // Never save halfway through a scan.
            if (scan.Join(5000)) try { scanner.Save(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static void Scan(Scanner s)
    {
        try { var v = s.Scan(); app.Dispatcher.BeginInvoke((Action)(() => { view = v; Alert(); Refresh(); })); }
        catch (Exception e) { app.Dispatcher.BeginInvoke((Action)(() => Problem("Could not update: " + e.Message))); }
    }

    static object Xaml(string name) { using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) return XamlReader.Load(s); }
    static T Find<T>(Window w, string name) where T : class { return (T)w.FindName(name); }

    // ---- look

    static void Theme(bool force)
    {
        object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
        bool now = !(v is int) || (int)v != 0;
        if (now == light && !force) return;
        light = now;
        var c = light
            ? new[] { "Page", "#f9f9f9", "Card", "#ffffff", "Ink", "#191919", "Muted", "#666666", "Line", "#e7e7e7", "Hover", "#eeeeee", "Accent", "#257de0", "Action", "#1b64be", "NeedsYou", "#f47230", "Faint", "#a8a8a8" }
            : new[] { "Page", "#0b0b0b", "Card", "#191919", "Ink", "#efefef", "Muted", "#9c9c9c", "Line", "#303030", "Hover", "#262626", "Accent", "#338ced", "Action", "#1b64be", "NeedsYou", "#e76624", "Faint", "#6a6a6a" };
        for (int i = 0; i < c.Length; i += 2) app.Resources[c[i]] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(c[i + 1]));
        if (dash != null) TitleBar();
    }
    static void TitleBar()
    {
        int dark = light ? 0 : 1;
        var h = new WindowInteropHelper(dash).Handle;
        if (h != IntPtr.Zero) DwmSetWindowAttribute(h, 20, ref dark, 4);
    }

    public static string Compact(long n)
    {
        var c = CultureInfo.InvariantCulture;
        return n >= 999950000 ? (n / 1e9).ToString("0.00", c) + "B" : n >= 999950 ? (n / 1e6).ToString("0.0", c) + "M" : n >= 1000 ? (n / 1e3).ToString("0.0", c) + "K" : n.ToString(c);
    }
    static string Ago(long ticks)
    {
        var t = TimeSpan.FromTicks(Math.Max(0, DateTime.UtcNow.Ticks - ticks));
        return t.TotalMinutes < 1 ? "just now" : t.TotalHours < 1 ? (int)t.TotalMinutes + " min ago" : t.TotalDays < 1 ? (int)t.TotalHours + " h ago"
            : t.TotalDays < 7 ? (int)t.TotalDays + " d ago" : new DateTime(ticks, DateTimeKind.Utc).ToLocalTime().ToString("d MMM yyyy");
    }
    static Row ToRow(Session s)
    {
        var t = s.Spent;
        string open = s.Link != null ? "Double-click to open in Claude" : s.Cwd != null ? "Double-click to open the folder" : null;
        return new Row
        {
            Source = s, State = s.State, Title = s.Title, Agent = s.Agent, Detail = s.Detail,
            Where = string.Join("  ·  ", new[] { s.Agent, s.Project, Ago(s.LastActive) }.Where(x => !string.IsNullOrEmpty(x))),
            Status = s.State == State.NeedsYou ? "Needs you" + (s.Waiting == null ? "" : ": " + (s.Waiting.Length > 40 ? s.Waiting.Substring(0, 40) + "…" : s.Waiting)) : s.State.ToString(),
            Tokens = t.Total > 0 ? Compact(t.Total) + " tokens" : "",
            Kinds = t.Total > 0 ? string.Join("  ·  ", Kinds(t).Select(k => k.Name + " " + k.Value)) : null,
            Models = t.Models.Count == 0 ? "" : t.Models[0].Name + (t.Models.Count > 1 ? " +" + (t.Models.Count - 1) : ""),
            Hint = string.Join("\n", Bars(t.Models).Select(b => b.Exact).Concat(new[] { open }).Where(x => x != null))
        };
    }
    static Bar ToBar(string name, long n, long max) { return new Bar { Name = name, Value = Compact(n), Exact = name + ": " + n.ToString("N0") + " tokens", Share = max == 0 ? 0 : (double)n / max }; }
    static List<Bar> Kinds(Totals t) { return new List<Bar> { ToBar("New input", t.In, 0), ToBar("Read from cache", t.CacheRead, 0), ToBar("Written to cache", t.CacheWrite, 0), ToBar("Output", t.Out, 0) }; }
    static List<Bar> Bars(List<Slice> s) { return s.Select(x => ToBar(x.Name, x.Total, s[0].Total)).ToList(); }

    // Changes only what differs, so the list keeps its scroll position and tooltips stay open.
    static void Fill(ItemsControl c, List<Bar> bars)
    {
        var old = c.ItemsSource as List<Bar>;
        if (old == null || !old.Select(x => x.Exact + x.Share).SequenceEqual(bars.Select(x => x.Exact + x.Share))) c.ItemsSource = bars;
    }
    static void Fill(ObservableCollection<Row> list, List<Row> now)
    {
        for (int i = 0; i < now.Count; i++)
            if (i >= list.Count) list.Add(now[i]);
            else if (list[i].Source.Id != now[i].Source.Id || list[i].Hint != now[i].Hint || list[i].ToString() != now[i].ToString()) list[i] = now[i];
            else list[i].Source = now[i].Source;
        while (list.Count > now.Count) list.RemoveAt(list.Count - 1);
    }

    static void Problem(string text)
    {
        var p = Find<TextBlock>(dash, "Problems");
        p.Text = text; p.Visibility = text == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    static void Refresh()
    {
        Theme(false);
        if (view == null) return;
        int needs = view.Count(State.NeedsYou), working = view.Count(State.Working);
        if (dash.IsVisible)
        {
            Options("ByApp", 0, "All apps", view.Sessions.Select(s => s.Agent));
            Options("ByProject", 1, "All projects", view.Sessions.Select(s => s.Project));
            Options("WithModel", 2, "All models", view.Periods[3].Models.Select(m => m.Name));
            var chats = view.Sessions.Where(s => Picked(0, s.Agent) && Picked(1, s.Project) && (picks[2] == null || s.Spent.Models.Any(m => m.Name == picks[2]))).ToList();
            foreach (RadioButton b in Find<Panel>(dash, "Filters").Children)
            {
                var f = (State?)b.Tag;
                b.Content = (f == null ? "All" : f == State.NeedsYou ? "Needs you" : f.ToString()) + "  " + chats.Count(s => f == null || s.State == f);
            }
            // Newest first, with the ones that need you on top.
            Fill(rows, chats.Where(s => filter == null || s.State == filter).OrderByDescending(s => s.State).Select(ToRow).ToList());
            var empty = Find<TextBlock>(dash, "Empty");
            bool all = picks.All(p => p == null);
            empty.Text = !all ? "No chats match these filters." : filter == State.NeedsYou ? "Nothing needs you right now." : filter == State.Working ? "No agent is working right now." : "No agent sessions found on this computer.";
            empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            var t = all ? view.Periods[range] : Scanner.Sum(view.Uses.Where(u => u.At >= Scanner.Since(range) && Picked(0, u.Agent) && Picked(1, u.Project) && Picked(2, u.Model)));
            Find<TextBlock>(dash, "TotalNote").Text = all ? "tokens" : "tokens matching your filters";
            var total = Find<TextBlock>(dash, "Total");
            total.Text = Compact(t.Total); total.ToolTip = t.Total.ToString("N0") + " tokens";
            Fill(Find<ItemsControl>(dash, "Kinds"), Kinds(t));
            Fill(Find<ItemsControl>(dash, "ByProvider"), Bars(t.Providers));
            Fill(Find<ItemsControl>(dash, "ByModel"), Bars(t.Models));
            Fill(Find<ItemsControl>(dash, "ByAgent"), Bars(t.Agents));
            Problem(view.Problems.Count == 0 ? "" : "Could not read everything. " + string.Join("  ", view.Problems.Take(3)));
            FillWidget(preview, needs, working);
        }
        if (widget.IsVisible) FillWidget(widget, needs, working);
        tray.Text = "Agent Tracker: " + needs + " need you, " + working + " working";
    }

    static void Alert()
    {
        var fresh = alerts.Next(view).Select(ToRow).ToList();
        if (fresh.Count == 0) return;
        alerted = fresh[0];
        // Windows allows 63 characters in the title and 255 in the text.
        string text = string.Join("\n", fresh.Take(3).Select(r => (r.Title.Length > 60 ? r.Title.Substring(0, 60) + "…" : r.Title) + (fresh.Count == 1 && r.Source.Waiting != null ? "\n" + r.Status : "")));
        tray.ShowBalloonTip(10000, fresh.Count == 1 ? alerted.Agent + " needs you" : fresh.Count + " agents need you", text, Forms.ToolTipIcon.Info);
    }

    static void FillWidget(Window w, int needs, int working)
    {
        Find<Border>(w, "Frame").SetResourceReference(Border.BorderBrushProperty, needs > 0 ? "NeedsYou" : "Line");
        Find<TextBlock>(w, "Needs").Text = needs.ToString();
        Find<TextBlock>(w, "Working").Text = working.ToString();
        Find<TextBlock>(w, "Finished").Text = view.Sessions.Count(s => s.State == State.Finished && s.LastActive >= Scanner.Since(0)).ToString();
        Find<ItemsControl>(w, "Active").ItemsSource = view.Sessions.Where(s => s.State != State.Finished).OrderByDescending(s => s.State).Take(5).Select(ToRow).ToList();
        Find<TextBlock>(w, "Today").Text = Compact(view.Periods[0].Total);
        Fill(Find<ItemsControl>(w, "Providers"), Bars(view.Periods[0].Providers.Take(4).ToList()));
    }

    // ---- dashboard

    static bool Picked(int i, string value) { return picks[i] == null || string.Equals(picks[i], value, StringComparison.OrdinalIgnoreCase); }

    static void Options(string name, int i, string all, IEnumerable<string> values)
    {
        var box = Find<ComboBox>(dash, name);
        var now = new[] { all }.Concat(values.Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase)).ToList();
        var old = box.ItemsSource as List<string>;
        if (box.IsDropDownOpen || old != null && old.SequenceEqual(now)) return;
        filling = true; // putting the choice back is not a new choice
        box.ItemsSource = now;
        box.SelectedIndex = picks[i] == null ? 0 : now.FindIndex(v => Picked(i, v));
        filling = false;
    }

    static void Tabs<T>(string panel, IEnumerable<KeyValuePair<string, T>> tabs, Action<T> pick)
    {
        var p = Find<Panel>(dash, panel);
        foreach (var t in tabs)
        {
            var b = new RadioButton { Content = t.Key, Tag = t.Value, GroupName = panel, IsChecked = p.Children.Count == 0 };
            b.SetResourceReference(FrameworkElement.StyleProperty, "Tab");
            var v = t.Value;
            b.Checked += (s, e) => { pick(v); Refresh(); };
            p.Children.Add(b);
        }
    }

    static void SetUpDashboard()
    {
        Tabs<string>("Pages", new[] { new KeyValuePair<string, string>("Chats", "ChatsPage"), new KeyValuePair<string, string>("Desktop widget", "WidgetPage") }, page =>
        {
            foreach (var p in new[] { "ChatsPage", "WidgetPage" }) Find<UIElement>(dash, p).Visibility = p == page ? Visibility.Visible : Visibility.Collapsed;
            ShowOptions();
        });
        var boxes = new[] { "ByApp", "ByProject", "WithModel" };
        for (int n = 0; n < boxes.Length; n++)
        {
            int i = n;
            var box = Find<ComboBox>(dash, boxes[i]);
            box.SelectionChanged += (s, e) => { if (filling) return; picks[i] = box.SelectedIndex <= 0 ? null : (string)box.SelectedItem; rows.Clear(); Refresh(); };
        }
        // The preview is a second copy of the widget's content, so both always look the same.
        preview = (Window)Xaml("Widget.xaml");
        var look = (UIElement)preview.Content;
        preview.Content = null;
        Find<Border>(dash, "Preview").Child = look;
        Find<Button>(dash, "AddWidget").Click += (s, e) => ToggleWidget();
        // Not Click: a screen reader changes the box without one.
        CheckBox up = Find<CheckBox>(dash, "WidgetOnTop"), auto = Find<CheckBox>(dash, "WidgetAutoStart");
        up.Checked += (s, e) => { if (!widget.Topmost) ToggleOnTop(); };
        up.Unchecked += (s, e) => { if (widget.Topmost) ToggleOnTop(); };
        auto.Checked += (s, e) => { if (!AutoStarts) ToggleAutoStart(); };
        auto.Unchecked += (s, e) => { if (AutoStarts) ToggleAutoStart(); };
        Tabs<State?>("Filters", new[] { new KeyValuePair<string, State?>("All", null), new KeyValuePair<string, State?>("Needs you", State.NeedsYou), new KeyValuePair<string, State?>("Working", State.Working), new KeyValuePair<string, State?>("Finished", State.Finished) }, f => { filter = f; rows.Clear(); });
        Tabs<int>("Ranges", new[] { "Today", "7 days", "30 days", "All time" }.Select((n, i) => new KeyValuePair<string, int>(n, i)), i => range = i);
        var list = Find<ListBox>(dash, "List");
        list.ItemsSource = rows;
        list.MouseDoubleClick += (s, e) => { if (ItemsControl.ContainerFromElement(list, (DependencyObject)e.OriginalSource) is ListBoxItem) Open(list.SelectedItem as Row); };
        list.KeyDown += (s, e) => { if (e.Key == Key.Enter) Open(list.SelectedItem as Row); };
        dash.SourceInitialized += (s, e) => TitleBar();
        dash.Closing += (s, e) => { if (!quitting) { e.Cancel = true; dash.Hide(); } }; // the tray icon and widget stay
    }

    static void ShowDash()
    {
        dash.Show();
        if (dash.WindowState == WindowState.Minimized) dash.WindowState = WindowState.Normal;
        dash.Activate();
        ShowOptions();
        Refresh();
    }

    static void Open(Row r)
    {
        if (r == null) return;
        try
        {
            if (r.Source.Link != null) Process.Start(r.Source.Link);
            else if (r.Source.Cwd != null && Directory.Exists(r.Source.Cwd)) Process.Start("explorer.exe", "\"" + r.Source.Cwd.TrimEnd('\\') + "\"");
            else if (r.Source.Cwd != null) MessageBox.Show(dash, "This folder no longer exists:\n" + r.Source.Cwd, "Agent Tracker");
        }
        catch (System.ComponentModel.Win32Exception e) { MessageBox.Show(dash, "Could not open it: " + e.Message, "Agent Tracker"); }
    }

    // ---- tray icon and its menu, also used by the widget

    static void SetUpTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Agent Tracker", null, (s, e) => ShowDash());
        menu.Items.Add(new Forms.ToolStripSeparator());
        showWidget = new Forms.ToolStripMenuItem("Show desktop widget", null, (s, e) => ToggleWidget());
        onTop = new Forms.ToolStripMenuItem("Keep widget above other windows", null, (s, e) => ToggleOnTop());
        autoStart = new Forms.ToolStripMenuItem("Start with Windows", null, (s, e) => ToggleAutoStart());
        menu.Items.AddRange(new Forms.ToolStripItem[] { showWidget, onTop, autoStart, new Forms.ToolStripSeparator() });
        menu.Items.Add("Exit", null, (s, e) => { SaveSettings(); quitting = true; app.Shutdown(); });
        menu.Opening += (s, e) =>
        {
            showWidget.Checked = widget.IsVisible; onTop.Checked = widget.Topmost; autoStart.Checked = AutoStarts;
        };
        tray = new Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location), Text = "Agent Tracker", ContextMenuStrip = menu, Visible = true };
        tray.BalloonTipClicked += (s, e) => { if (alerted.Source.Link != null) Open(alerted); else ShowDash(); };
        tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) ShowDash(); };
    }

    static string AutoStartCommand { get { return "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray"; } }
    static bool AutoStarts { get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue("AgentTracker") as string == AutoStartCommand; } }
    static void ToggleAutoStart()
    {
        bool on = AutoStarts;
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            if (on) k.DeleteValue("AgentTracker", false); else k.SetValue("AgentTracker", AutoStartCommand);
        ShowOptions();
    }
    static void ToggleWidget() { ShowWidget(!widget.IsVisible); SaveSettings(); ShowOptions(); }
    static void ToggleOnTop() { widget.Topmost = !widget.Topmost; Sink(); SaveSettings(); ShowOptions(); }

    // The same choices can be made on the widget page and in the tray menu.
    static void ShowOptions()
    {
        Find<Button>(dash, "AddWidget").Content = widget.IsVisible ? "Remove from desktop" : "Add to desktop";
        Find<CheckBox>(dash, "WidgetOnTop").IsChecked = widget.Topmost;
        Find<CheckBox>(dash, "WidgetAutoStart").IsChecked = AutoStarts;
    }

    // ---- widget

    static void SetUpWidget()
    {
        double left = SystemParameters.WorkArea.Right - widget.Width - 24, top = SystemParameters.WorkArea.Top + 24;
        bool shown = true;
        try
        {
            var v = File.ReadAllText(SettingsFile).Split(';');
            left = double.Parse(v[0], CultureInfo.InvariantCulture); top = double.Parse(v[1], CultureInfo.InvariantCulture);
            widget.Topmost = v[2] == "1"; shown = v[3] == "1";
        }
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException || e is FormatException || e is IndexOutOfRangeException)) throw; } // first run or damaged: defaults
        // A monitor may have been unplugged since.
        widget.Left = Math.Max(SystemParameters.VirtualScreenLeft, Math.Min(left, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - widget.Width));
        widget.Top = Math.Max(SystemParameters.VirtualScreenTop, Math.Min(top, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 120));
        widget.SourceInitialized += (s, e) =>
        {
            var h = new WindowInteropHelper(widget).Handle;
            SetWindowLongPtr(h, -20, (IntPtr)((long)GetWindowLongPtr(h, -20) | 0x80)); // tool window: not in Alt+Tab
            SetWindowLongPtr(h, -8, FindWindow("Progman", null)); // owned by the desktop, so "Show desktop" should leave it visible
            HwndSource.FromHwnd(h).AddHook(StayDown);
        };
        widget.MouseLeftButtonDown += (s, e) =>
        {
            var on = e.OriginalSource as FrameworkElement;
            var row = on == null ? null : on.DataContext as Row;
            if (e.ClickCount != 2) { widget.DragMove(); SaveSettings(); }
            else if (row != null && row.Source.Link != null) Open(row);
            else ShowDash();
        };
        widget.MouseRightButtonUp += (s, e) => tray.ContextMenuStrip.Show(Forms.Cursor.Position);
        widget.Closing += (s, e) => { if (!quitting) { e.Cancel = true; ToggleWidget(); } };
        ShowWidget(shown);
    }

    static void ShowWidget(bool show) { if (show) { widget.Show(); Sink(); Refresh(); } else widget.Hide(); }

    static void Sink()
    {
        var h = new WindowInteropHelper(widget).Handle;
        if (h != IntPtr.Zero && !widget.Topmost) SetWindowPos(h, (IntPtr)1, 0, 0, 0, 0, 0x13);
    }

    // Keeps the widget on the desktop, behind every other window, even after a click.
    static IntPtr StayDown(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x46 && !widget.Topmost)
        {
            var p = (WindowPos)Marshal.PtrToStructure(l, typeof(WindowPos));
            if ((p.Flags & 4) == 0) { p.After = (IntPtr)1; Marshal.StructureToPtr(p, l, false); }
        }
        return IntPtr.Zero;
    }

    static void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Data);
            File.WriteAllText(SettingsFile, string.Format(CultureInfo.InvariantCulture, "{0};{1};{2};{3}", widget.Left, widget.Top, widget.Topmost ? 1 : 0, widget.IsVisible ? 1 : 0));
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { } // only the widget position is lost
    }

    [StructLayout(LayoutKind.Sequential)] struct WindowPos { public IntPtr Hwnd, After; public int X, Y, Cx, Cy; public uint Flags; }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
