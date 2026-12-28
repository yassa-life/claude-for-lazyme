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
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("Agent Tracker")]
[assembly: AssemblyVersion("1.3.0.0")]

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
    static Window dash, widget, preview, bar, card; // card: the details that open above the taskbar widget
    static IntPtr barOwner, barHook;
    static readonly WinEvent taskbarMoved = (k, e, h, id, child, thread, time) => { if (h == barOwner && id == 0) PlaceBar(); }; // kept here, or it would be garbage collected while Windows calls it
    static volatile bool barOn;
    static volatile int buttonsEnd = int.MaxValue, trayStart; // the free part of the taskbar, in pixels; none until measured
    static int look, strength = 60; // look: 0 solid, 1 clear, 2 blur, 3 acrylic
    static Color? tint; // null follows Windows
    const double FullWidth = 300;
    static Point spot; // where the full-size widget goes; the shrunken one sits in a corner of that
    static bool shrink, barShrink, dragging;
    static Forms.NotifyIcon tray;
    static View view;
    static readonly Alerts alerts = new Alerts();
    static Row alerted;
    static readonly Dictionary<Window, EventHandler> gliding = new Dictionary<Window, EventHandler>();
    static State? filter;
    static int range;
    static readonly string[] picks = new string[3]; // chosen app, project and model, null for all
    static bool light = true, quitting, filling;
    static readonly ObservableCollection<Row> rows = new ObservableCollection<Row>();
    static Forms.ToolStripMenuItem showWidget, shrinks, showBar, barShrinks, onTop, autoStart;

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
            SetUpBar();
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
        if (dash != null) { TitleBar(); Look(); }
    }

    // The widget and its preview get their own colors, so the text stays readable on the chosen one.
    static void Look()
    {
        Color back = tint ?? (light ? Colors.White : Color.FromRgb(0x19, 0x19, 0x19));
        Color ink = back.R * 0.299 + back.G * 0.587 + back.B * 0.114 > 140 ? Color.FromRgb(0x19, 0x19, 0x19) : Colors.White;
        // Windows sends clicks on fully transparent pixels to whatever is behind them, so never go down to 0.
        byte alpha = look == 0 ? (byte)255 : (byte)Math.Max(1, strength * 255 / 100);
        foreach (var w in new[] { widget, preview, card })
        {
            if (w == null) continue;
            var r = Find<Border>(w, "Frame").Resources;
            r.Clear();
            if (look == 0 && tint == null) continue;
            r["Card"] = new SolidColorBrush(Color.FromArgb(alpha, back.R, back.G, back.B));
            r["Ink"] = new SolidColorBrush(ink);
            r["Muted"] = new SolidColorBrush(Color.FromArgb(0xe8, ink.R, ink.G, ink.B));
            r["Line"] = new SolidColorBrush(Color.FromArgb(0x38, ink.R, ink.G, ink.B));
        }
        ((BlurEffect)Find<UIElement>(dash, "Glass").Effect).Radius = look == 3 ? 40 : look == 2 ? 14 : 0;
        Glass(widget);
        Glass(card);
    }

    // The undocumented call TranslucentTB uses too. Windows' documented glass turns solid when a window is not the active one.
    static void Glass(Window w)
    {
        if (w == null) return;
        var h = new WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero) return;
        int corners = look >= 2 ? 2 : 1; // the glass fills the whole window, so Windows has to round it
        DwmSetWindowAttribute(h, 33, ref corners, 4);
        var a = new Accent { State = look == 3 ? 4 : look == 2 ? 3 : 0, Color = 0x01000000 };
        int size = Marshal.SizeOf(a);
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(a, p, false);
            var d = new Composition { Attribute = 19, Data = p, Size = (IntPtr)size };
            SetWindowCompositionAttribute(h, ref d);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    // Glass cannot be judged on a plain background, so the preview sits on the user's wallpaper.
    static void Wallpaper()
    {
        try
        {
            var i = new BitmapImage();
            i.BeginInit();
            i.CacheOption = BitmapCacheOption.OnLoad; i.DecodePixelHeight = 480;
            i.UriSource = new Uri((string)Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Desktop", "WallPaper", ""));
            i.EndInit();
            dash.Resources["Wallpaper"] = new ImageBrush(i) { Stretch = Stretch.UniformToFill };
        }
        catch (Exception) { dash.Resources.Remove("Wallpaper"); } // no picture, or one that cannot be read: a plain preview will do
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
        if (widget.IsVisible) { FillWidget(widget, needs, working); Fit(true); }
        if (card.IsVisible) ShowCard();
        string sum = needs + " need you, " + working + " working";
        tray.Text = "Agent Tracker: " + sum;
        if (bar != null)
        {
            string today = Compact(view.Periods[0].Total);
            Find<TextBlock>(bar, "Needs").Text = needs.ToString();
            Find<TextBlock>(bar, "Working").Text = working.ToString();
            Find<TextBlock>(bar, "Today").Text = today;
            Find<Border>(bar, "Frame").ToolTip = sum + ", " + today + " tokens today";
        }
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
        Find<TextBlock>(w, "NeedsSmall").Text = Find<TextBlock>(w, "Needs").Text = needs.ToString();
        Find<TextBlock>(w, "WorkingSmall").Text = Find<TextBlock>(w, "Working").Text = working.ToString();
        Find<TextBlock>(w, "FinishedSmall").Text = Find<TextBlock>(w, "Finished").Text = view.Sessions.Count(s => s.State == State.Finished && s.LastActive >= Scanner.Since(0)).ToString();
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
        Tabs<string>("Pages", new[] { new KeyValuePair<string, string>("Chats", "ChatsPage"), new KeyValuePair<string, string>("Widgets", "WidgetPage") }, page =>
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
        var content = (UIElement)preview.Content;
        preview.Content = null;
        Find<Border>(dash, "Preview").Child = content;
        Find<Button>(dash, "AddWidget").Click += (s, e) => ToggleWidget();
        Tabs<int>("Looks", new[] { "Solid", "Clear", "Blur", "Acrylic" }.Select((n, i) => new KeyValuePair<string, int>(n, i)), i => { look = i; Restyle(); });
        Tabs<bool>("Tints", new[] { new KeyValuePair<string, bool>("Match Windows", false), new KeyValuePair<string, bool>("Custom", true) }, custom =>
        {
            if (custom == (tint != null)) return;
            tint = custom ? PickColor(((SolidColorBrush)app.Resources["Action"]).Color) : null;
            Restyle();
        });
        // Clicking Custom again changes the color.
        ((RadioButton)Find<Panel>(dash, "Tints").Children[1]).PreviewMouseLeftButtonDown += (s, e) => { if (tint == null) return; tint = PickColor(tint.Value); Restyle(); e.Handled = true; };
        var amount = Find<Slider>(dash, "WidgetOpacity");
        amount.ValueChanged += (s, e) => { if (strength == (int)amount.Value) return; strength = (int)amount.Value; Restyle(); };
        // Not Click: a screen reader changes the box without one.
        CheckBox up = Find<CheckBox>(dash, "WidgetOnTop"), auto = Find<CheckBox>(dash, "WidgetAutoStart"), small = Find<CheckBox>(dash, "WidgetInTaskbar"), less = Find<CheckBox>(dash, "WidgetShrinks"), barLess = Find<CheckBox>(dash, "TaskbarShrinks");
        barLess.Checked += (s, e) => { if (!barShrink) ToggleBarShrink(); };
        barLess.Unchecked += (s, e) => { if (barShrink) ToggleBarShrink(); };
        less.Checked += (s, e) => { if (!shrink) ToggleShrink(); };
        less.Unchecked += (s, e) => { if (shrink) ToggleShrink(); };
        small.Checked += (s, e) => { if (!barOn) ToggleBar(); };
        small.Unchecked += (s, e) => { if (barOn) ToggleBar(); };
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
        Wallpaper();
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
        shrinks = new Forms.ToolStripMenuItem("Shrink desktop widget until pointed at", null, (s, e) => ToggleShrink());
        showBar = new Forms.ToolStripMenuItem("Show taskbar widget", null, (s, e) => ToggleBar());
        barShrinks = new Forms.ToolStripMenuItem("Shrink taskbar widget until pointed at", null, (s, e) => ToggleBarShrink());
        onTop = new Forms.ToolStripMenuItem("Keep desktop widget above other windows", null, (s, e) => ToggleOnTop());
        autoStart = new Forms.ToolStripMenuItem("Start with Windows", null, (s, e) => ToggleAutoStart());
        menu.Items.AddRange(new Forms.ToolStripItem[] { showWidget, shrinks, onTop, showBar, barShrinks, autoStart, new Forms.ToolStripSeparator() });
        menu.Items.Add("Exit", null, (s, e) => { SaveSettings(); quitting = true; app.Shutdown(); });
        menu.Opening += (s, e) =>
        {
            showWidget.Checked = widget.IsVisible; shrinks.Checked = shrink; showBar.Checked = barOn; barShrinks.Checked = barShrink; onTop.Checked = widget.Topmost; autoStart.Checked = AutoStarts;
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
    static void ToggleShrink() { shrink = !shrink; Fit(true); SaveSettings(); ShowOptions(); }
    static void ToggleBarShrink() { barShrink = !barShrink; PlaceBar(); SaveSettings(); ShowOptions(); }
    static void ToggleBar() { barOn = !barOn; PlaceBar(); Refresh(); SaveSettings(); ShowOptions(); }
    static void Restyle() { Look(); SaveSettings(); ShowOptions(); }
    static Color? PickColor(Color now)
    {
        using (var d = new Forms.ColorDialog { FullOpen = true, Color = System.Drawing.Color.FromArgb(now.R, now.G, now.B) })
            return d.ShowDialog() == Forms.DialogResult.OK ? Color.FromRgb(d.Color.R, d.Color.G, d.Color.B) : tint;
    }
    static void ToggleOnTop() { widget.Topmost = !widget.Topmost; Sink(); SaveSettings(); ShowOptions(); }

    // The same choices can be made on the widget page and in the tray menu.
    static void ShowOptions()
    {
        Find<Button>(dash, "AddWidget").Content = widget.IsVisible ? "Remove from desktop" : "Add to desktop";
        Find<CheckBox>(dash, "WidgetOnTop").IsChecked = widget.Topmost;
        Find<CheckBox>(dash, "WidgetAutoStart").IsChecked = AutoStarts;
        Find<CheckBox>(dash, "WidgetInTaskbar").IsChecked = barOn;
        Find<CheckBox>(dash, "WidgetShrinks").IsChecked = shrink;
        Find<CheckBox>(dash, "TaskbarShrinks").IsChecked = barShrink;
        ((RadioButton)Find<Panel>(dash, "Looks").Children[look]).IsChecked = true;
        ((RadioButton)Find<Panel>(dash, "Tints").Children[tint == null ? 0 : 1]).IsChecked = true;
        Find<Slider>(dash, "WidgetOpacity").Value = strength;
        Find<TextBlock>(dash, "OpacityText").Text = strength + "%";
        Find<UIElement>(dash, "OpacityRow").Visibility = look == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- widget

    static void SetUpWidget()
    {
        double left = SystemParameters.WorkArea.Right - FullWidth - 24, top = SystemParameters.WorkArea.Top + 24;
        bool shown = true;
        try
        {
            var v = File.ReadAllText(SettingsFile).Split(';');
            left = double.Parse(v[0], CultureInfo.InvariantCulture); top = double.Parse(v[1], CultureInfo.InvariantCulture);
            widget.Topmost = v[2] == "1"; shown = v[3] == "1";
            barOn = v[4] == "1"; look = Math.Max(0, Math.Min(3, int.Parse(v[5]))); strength = Math.Max(0, Math.Min(100, int.Parse(v[6])));
            if (v[7] != "") tint = (Color)ColorConverter.ConvertFromString(v[7]);
            shrink = v[8] == "1"; barShrink = v[9] == "1";
        }
        catch (Exception e) { if (!(e is IOException || e is UnauthorizedAccessException || e is FormatException || e is OverflowException || e is IndexOutOfRangeException)) throw; } // first run or damaged: defaults
        // A monitor may have been unplugged since.
        spot.X = Math.Max(SystemParameters.VirtualScreenLeft, Math.Min(left, SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - FullWidth));
        spot.Y = Math.Max(SystemParameters.VirtualScreenTop, Math.Min(top, SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 120));
        widget.SourceInitialized += (s, e) =>
        {
            var h = new WindowInteropHelper(widget).Handle;
            SetWindowLongPtr(h, -20, (IntPtr)((long)GetWindowLongPtr(h, -20) | 0x80)); // tool window: not in Alt+Tab
            SetWindowLongPtr(h, -8, FindWindow("Progman", null)); // owned by the desktop, so "Show desktop" should leave it visible
            HwndSource.FromHwnd(h).AddHook(StayDown);
            Glass(widget);
        };
        widget.MouseLeftButtonDown += (s, e) =>
        {
            var on = e.OriginalSource as FrameworkElement;
            var row = on == null ? null : on.DataContext as Row;
            if (e.ClickCount != 2) 
            {
                Fit(false); // no animation may fight the drag
                var from = new Point(widget.Left, widget.Top);
                dragging = true;
                try { widget.DragMove(); } finally { dragging = false; }
                spot.Offset(widget.Left - from.X, widget.Top - from.Y);
                SaveSettings();
            }
            else if (row != null && row.Source.Link != null) Open(row);
            else ShowDash();
        };
        OnHover(widget, () => { if (shrink) Fit(true); });
        widget.MouseRightButtonUp += (s, e) => tray.ContextMenuStrip.Show(Forms.Cursor.Position);
        widget.Closing += (s, e) => { if (!quitting) { e.Cancel = true; ToggleWidget(); } };
        Look();
        ShowWidget(shown);
    }

    // ---- taskbar widget

    static void SetUpBar()
    {
        card = (Window)Xaml("Widget.xaml");
        card.Topmost = true;
        card.SourceInitialized += (s, e) => { StayInactive(card); Glass(card); };
        card.MouseLeftButtonUp += (s, e) => ShowDash();
        card.MouseRightButtonUp += (s, e) => tray.ContextMenuStrip.Show(Forms.Cursor.Position);
        Find<Border>(card, "Frame").ToolTip = null;
        OnHover(card, ShowCard);
        Look();
        // The taskbar does not say when its icons change, the screen changes or Explorer restarts.
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        t.Tick += (s, e) => PlaceBar();
        t.Start();
        // Asking the taskbar can take a while, so not on the window's own thread.
        new Thread(() => { while (true) { if (barOn) MeasureButtons(); Thread.Sleep(1000); } }) { IsBackground = true, Priority = ThreadPriority.BelowNormal }.Start();
    }

    // Not in Alt+Tab, never takes the focus.
    static void StayInactive(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        SetWindowLongPtr(h, -20, (IntPtr)((long)GetWindowLongPtr(h, -20) | 0x08000080));
    }

    // Opens above the taskbar widget while the pointer is on either of them.
    static void ShowCard()
    {
        Box b;
        if (view == null || !GetWindowRect(barOwner, out b)) { HideCard(); return; }
        bool open = barShrink && bar.IsVisible && (bar.IsMouseOver || card.IsMouseOver);
        if (!open && !card.IsVisible) return;
        new WindowInteropHelper(card).EnsureHandle();
        double scale = Scale(card);
        // It touches the taskbar, so the pointer can move from one to the other.
        var closed = new Rect(Math.Max(0, trayStart / scale - FullWidth), b.Top / scale - 1, FullWidth, 1);
        if (!open) { Glide(card, closed, true, HideCard); return; }
        ShowAt(card, closed);
        FillWidget(card, view.Count(State.NeedsYou), view.Count(State.Working));
        double high = Natural(card, Find<FrameworkElement>(card, "Full")).Height;
        Glide(card, new Rect(closed.X, b.Top / scale - high, FullWidth, high), true, null);
    }
    static void HideCard() { StopGlide(card); card.Hide(); }

    static void MeasureButtons()
    {
        try
        {
            Box tray;
            IntPtr task = FindWindow("Shell_TrayWnd", null);
            if (!GetWindowRect(FindWindowEx(task, IntPtr.Zero, "TrayNotifyWnd", null), out tray)) return;
            var ask = new CacheRequest { AutomationElementMode = AutomationElementMode.None };
            ask.Add(AutomationElement.BoundingRectangleProperty);
            ask.Add(AutomationElement.ClassNameProperty);
            var bars = AutomationElement.FromHandle(task); // before the request below, which returns values only
            var all = new List<AutomationElement>();
            using (ask.Activate())
                all.AddRange(bars.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Cast<AutomationElement>().Where(b => !b.Cached.BoundingRectangle.IsEmpty));
            // On Windows 11 the tray window's own position can be off, its icons' are not. Windows 10 does not name them.
            var icons = all.Where(b => b.Cached.ClassName.StartsWith("SystemTray.")).ToList();
            int start = icons.Count > 0 ? (int)icons.Min(b => b.Cached.BoundingRectangle.Left) : tray.Left;
            int end = (int)Math.Ceiling(all.Select(b => b.Cached.BoundingRectangle).Where(r => r.Left < start).Select(r => r.Right).DefaultIfEmpty(-1).Max());
            if (end < 0 || end == buttonsEnd && start == trayStart) return; // a hidden taskbar lists no buttons
            trayStart = start; buttonsEnd = end;
            app.Dispatcher.BeginInvoke((Action)PlaceBar);
        }
        catch (Exception) { buttonsEnd = int.MaxValue; } // Explorer is busy or restarting: stay hidden rather than cover an app
    }

    // Windows 11 has no way to put something inside the taskbar, so this is a small window kept on top of it, left of the tray icons.
    // It only uses the space the app buttons leave free: first without the tokens, then with one count, then not at all.
    // shortcut: only the main screen's taskbar; add the other screens when someone asks
    static void PlaceBar()
    {
        IntPtr task = FindWindow("Shell_TrayWnd", null);
        Box t = new Box();
        int state = 0;
        bool show = barOn && task != IntPtr.Zero && GetWindowRect(task, out t)
            && t.Right - t.Left > t.Bottom - t.Top
            && !(SHQueryUserNotificationState(out state) == 0 && state >= 2 && state <= 4); // a full-screen app, game or presentation
        if (!show) { if (bar != null) bar.Hide(); HideCard(); return; }
        if (bar == null || barOwner != task) // a restarted Explorer takes the old window down with it
        {
            if (bar != null) bar.Close();
            bar = (Window)Xaml("Taskbar.xaml");
            barOwner = task;
            new WindowInteropHelper(bar).Owner = task; // stays above the taskbar, also after a click on it
            bar.SourceInitialized += (s, e) => StayInactive((Window)s);
            OnHover(bar, ShowCard);
            // An auto-hiding taskbar slides, and the widget has to slide along.
            if (barHook != IntPtr.Zero) UnhookWinEvent(barHook);
            uint process, taskThread = GetWindowThreadProcessId(task, out process);
            barHook = SetWinEventHook(0x800B, 0x800B, IntPtr.Zero, taskbarMoved, process, taskThread, 0);
            bar.MouseLeftButtonUp += (s, e) => ShowDash();
            bar.MouseRightButtonUp += (s, e) => tray.ContextMenuStrip.Show(Forms.Cursor.Position);
            Refresh();
        }
        // The taskbar has its own light or dark setting.
        object v = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 1);
        bool dark = v is int && (int)v == 0;
        bar.Resources["Ink"] = dark ? Brushes.White : Brushes.Black;
        bar.Resources["Back"] = new SolidColorBrush(dark ? Color.FromArgb(0xe0, 0x20, 0x20, 0x20) : Color.FromArgb(0xe0, 0xf3, 0xf3, 0xf3)); // readable over an app button
        var h = new WindowInteropHelper(bar).EnsureHandle();
        var frame = Find<Border>(bar, "Frame");
        double scale = HwndSource.FromHwnd(h).CompositionTarget.TransformToDevice.M11, room = (double)trayStart - buttonsEnd - 8;
        bool waiting = Find<TextBlock>(bar, "Needs").Text != "0", fits = false;
        for (int size = barShrink ? 1 : 0; size < 3 && !fits; size++)
        {
            Find<UIElement>(bar, "Today").Visibility = size == 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<UIElement>(bar, "NeedsPart").Visibility = size < 2 || waiting ? Visibility.Visible : Visibility.Collapsed;
            Find<UIElement>(bar, "WorkingPart").Visibility = size < 2 || !waiting ? Visibility.Visible : Visibility.Collapsed;
            frame.Child.InvalidateMeasure(); frame.InvalidateMeasure(); // or WPF answers with the previous size
            frame.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            fits = frame.DesiredSize.Width * scale <= room;
        }
        if (!fits) { bar.Hide(); HideCard(); return; }
        ToolTipService.SetIsEnabled(frame, !barShrink); // the card says the same
        int wide = (int)Math.Ceiling(frame.DesiredSize.Width * scale), high = (int)Math.Ceiling(frame.DesiredSize.Height * scale);
        // Before showing it, so it never appears anywhere else first.
        SetWindowPos(h, IntPtr.Zero, trayStart - wide - 4, t.Top + (t.Bottom - t.Top - high) / 2, wide, high, 0x14);
        bar.Show();
    }

    // A short wait, so passing over it does nothing and resizing under the pointer does not flicker.
    static void OnHover(Window w, Action then)
    {
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        wait.Tick += (s, e) => { wait.Stop(); then(); };
        MouseEventHandler moved = (s, e) => { wait.Stop(); wait.Start(); };
        w.MouseEnter += moved;
        w.MouseLeave += moved;
    }

    static void ShowWidget(bool show)
    {
        if (!show) { StopGlide(widget); widget.Hide(); return; }
        ShowAt(widget, new Rect(spot.X, spot.Y, 1, 1));
        Fit(false);
        Sink();
        Refresh();
    }

    // Shown tiny and then grown, so the glass is never seen in some other size first.
    static void ShowAt(Window w, Rect at)
    {
        if (w.IsVisible) return;
        new WindowInteropHelper(w).EnsureHandle();
        Glide(w, at, false, null);
        w.Show();
    }

    // Full size, or only the three counts while nobody points at it.
    static void Fit(bool smooth)
    {
        if (dragging || !widget.IsVisible) return;
        bool small = shrink && !widget.IsMouseOver;
        FrameworkElement less = Find<FrameworkElement>(widget, "Small"), full = Find<FrameworkElement>(widget, "Full");
        less.Visibility = shrink ? Visibility.Visible : Visibility.Collapsed;
        full.IsHitTestVisible = !small;
        Fade(less, small ? 1 : 0, smooth);
        Fade(full, small ? 0 : 1, smooth);
        var size = Natural(widget, small ? less : full);
        var to = new Rect(spot, size);
        if (shrink)
        {
            double scale = Scale(widget), middle = spot.X + FullWidth / 2;
            var area = Forms.Screen.FromPoint(new System.Drawing.Point((int)(middle * scale), (int)(spot.Y * scale))).WorkingArea;
            // Shrinks towards the nearest side, and opens upwards when there is no room below.
            bool right = middle * scale > area.Left + area.Width / 2;
            less.HorizontalAlignment = full.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            if (small) { if (right) to.X = spot.X + FullWidth - size.Width; }
            else to.Y = Math.Min(spot.Y, Math.Max(area.Top / scale, area.Bottom / scale - size.Height));
        }
        Glide(widget, to, smooth, null);
    }

    static double Scale(Window w) { return HwndSource.FromHwnd(new WindowInteropHelper(w).Handle).CompositionTarget.TransformToDevice.M11; }

    // How big the window should be to show this part of it, whatever size it is now.
    static Size Natural(Window w, FrameworkElement part)
    {
        w.UpdateLayout();
        part.InvalidateMeasure();
        part.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = part.DesiredSize;
        part.InvalidateMeasure();
        ((UIElement)part.Parent).InvalidateMeasure();
        var f = Find<Border>(w, "Frame");
        return new Size(size.Width + f.Padding.Left + f.Padding.Right + 2, size.Height + f.Padding.Top + f.Padding.Bottom + 2);
    }

    static void Fade(UIElement part, double to, bool smooth)
    {
        part.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(smooth && SystemParameters.ClientAreaAnimation ? 180 : 0)));
    }

    static void StopGlide(Window w)
    {
        EventHandler old;
        if (gliding.TryGetValue(w, out old)) { CompositionTarget.Rendering -= old; gliding.Remove(w); }
    }

    // Moves and resizes in one step per frame. WPF's own animations change one side at a time, which shakes.
    static void Glide(Window w, Rect to, bool smooth, Action done)
    {
        StopGlide(w);
        var h = new WindowInteropHelper(w).Handle;
        double scale = Scale(w);
        int x = (int)Math.Round(to.X * scale), y = (int)Math.Round(to.Y * scale), right = (int)Math.Ceiling(to.Right * scale), bottom = (int)Math.Ceiling(to.Bottom * scale);
        Box b;
        GetWindowRect(h, out b);
        if (!smooth || !SystemParameters.ClientAreaAnimation || b.Left == x && b.Top == y && b.Right == right && b.Bottom == bottom)
        {
            SetWindowPos(h, IntPtr.Zero, x, y, right - x, bottom - y, 0x14);
            if (done != null) done();
            return;
        }
        var clock = Stopwatch.StartNew();
        EventHandler step = (s, e) =>
        {
            double p = Math.Min(1, clock.ElapsedMilliseconds / 220.0), k = 1 - Math.Pow(1 - p, 3); // fast at first, then settles
            Func<int, int, int> at = (from, end) => (int)Math.Round(from + (end - from) * k);
            int l = at(b.Left, x), t = at(b.Top, y);
            SetWindowPos(h, IntPtr.Zero, l, t, at(b.Right, right) - l, at(b.Bottom, bottom) - t, 0x14);
            if (p < 1) return;
            StopGlide(w);
            if (done != null) done();
        };
        gliding[w] = step;
        CompositionTarget.Rendering += step;
    }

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
            File.WriteAllText(SettingsFile, string.Format(CultureInfo.InvariantCulture, "{0};{1};{2};{3};{4};{5};{6};{7};{8};{9}", spot.X, spot.Y, widget.Topmost ? 1 : 0, widget.IsVisible ? 1 : 0, barOn ? 1 : 0, look, strength, tint, shrink ? 1 : 0, barShrink ? 1 : 0));
        }
        catch (IOException) { } catch (UnauthorizedAccessException) { } // only the widget settings are lost
    }

    [StructLayout(LayoutKind.Sequential)] struct WindowPos { public IntPtr Hwnd, After; public int X, Y, Cx, Cy; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] struct Box { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct Accent { public int State, Flags; public uint Color; public int Animation; }
    [StructLayout(LayoutKind.Sequential)] struct Composition { public int Attribute; public IntPtr Data, Size; }
    [DllImport("user32.dll")] static extern int SetWindowCompositionAttribute(IntPtr h, ref Composition d);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Box b);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    delegate void WinEvent(IntPtr hook, uint e, IntPtr h, int id, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WinEvent call, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint process);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern IntPtr SetWindowLongPtr(IntPtr h, int i, IntPtr v);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern IntPtr GetWindowLongPtr(IntPtr h, int i);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
