// Main window: shell, theme, tray icon, life cycle of a session, and small builders shared by the pages.
using System;
using System.Collections.Generic;
using System.ComponentModel;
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
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

sealed partial class MainWindow
{
    public const string Title = "SofaScreen";
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public readonly Window View;
    readonly StackPanel body, nav; readonly ScrollViewer scroll; readonly Border applyBar; readonly Ellipse statusDot; readonly TextBlock statusText;
    readonly Forms.NotifyIcon tray; readonly DispatcherTimer timer, saver;
    readonly string[,] pages = { { "home", "", "Телевізор" }, { "profiles", "\uE71D", "Профілі" }, { "picture", "", "Зображення" }, { "sound", "", "Звук" }, { "delay", "", "Затримка" }, { "tune", "\uE9D9", "Підбір" }, { "app", "", "Програма" }, { "help", "", "Допомога" } };
    string page = "home";
    bool exiting, trayHintShown;

    // Life cycle of a session.
    LiveSession session; TvProfile next; SessionResult last; Thread worker; FrameTicker ticker; Stopwatch playing;
    // Set when the window waits for a firewall permission before connecting to this TV.
    TvProfile needsPermission;
    bool preparing;

    public MainWindow()
    {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Window.xaml")) View = (Window)XamlReader.Load(s);
        body = (StackPanel)View.FindName("Body"); nav = (StackPanel)View.FindName("NavPanel"); scroll = (ScrollViewer)View.FindName("Scroll"); applyBar = (Border)View.FindName("ApplyBar");
        statusDot = (Ellipse)View.FindName("StatusDot"); statusText = (TextBlock)View.FindName("StatusText");
        ((Button)View.FindName("ApplyButton")).Click += (s, e) => { if (session != null) Connect(session.Tv); applyBar.Visibility = Visibility.Collapsed; };
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SofaScreen.ico")) View.Icon = System.Windows.Media.Imaging.BitmapFrame.Create(s, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("SofaScreen.ico"))
        {
            // The largest picture of the icon stays sharp when it is scaled down for the side panel.
            var frames = new System.Windows.Media.Imaging.IconBitmapDecoder(s, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames;
            ((Image)View.FindName("Logo")).Source = frames.OrderByDescending(f => f.PixelWidth).First();
        }
        for (int i = 0; i < pages.GetLength(0); i++)
        {
            string id = pages[i, 0]; var b = new RadioButton { Style = Res("Nav"), Tag = pages[i, 1], Content = pages[i, 2], GroupName = "nav", IsChecked = i == 0 };
            b.Checked += (s, e) => Open(id); nav.Children.Add(b);
        }
        ApplyTheme(); SystemEvents.UserPreferenceChanged += (s, e) => View.Dispatcher.BeginInvoke(new Action(ApplyTheme));
        View.SourceInitialized += (s, e) => ApplyTheme();

        tray = new Forms.NotifyIcon { Text = Title, Icon = System.Drawing.Icon.ExtractAssociatedIcon(Forms.Application.ExecutablePath), Visible = false };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Відкрити", null, (s, e) => Reveal()); menu.Items.Add("Зупинити показ", null, (s, e) => Disconnect()); menu.Items.Add("Вийти", null, (s, e) => Exit());
        menu.Opening += (s, e) => menu.Items[1].Enabled = session != null;
        tray.ContextMenuStrip = menu; tray.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) Reveal(); };

        saver = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) }; saver.Tick += (s, e) => { saver.Stop(); Settings.Save(); };
        timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) }; timer.Tick += (s, e) => Tick(); timer.Start();
        View.Closing += OnClosing;
        edited = Settings.Find(Settings.Current.LastTv) ?? Settings.Current.NewTv;
        Open("home");
    }

    Style Res(string key) { return (Style)View.Resources[key]; }

    // ------------------------------------------------ theme

    static bool SystemIsLight() { try { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize")) return Convert.ToInt32(k.GetValue("AppsUseLightTheme", 1)) != 0; } catch { return true; } }

    static readonly string[] ColorNames = { "Bg", "Surface", "Line", "Edge", "Text", "Muted", "Accent", "OnAccent", "Tint", "NavBg", "Soft", "Field", "Good", "Warn", "WarnBg", "Bad", "BadBg" };

    // Looks: id, name, note, then the light and the dark colours in the order of ColorNames.
    public static readonly string[][] Looks =
    {
        new[] { "graphite", "Графіт", "Спокійний сірий із синім акцентом",
            "#F4F6F8 #FFFFFF #DFE4EA #8893A0 #16202A #5A6775 #1F63C9 #FFFFFF #E6EFFC #EBEFF3 #E3E8EE #FFFFFF #1B7A4A #8A5200 #FFF3DC #B3261E #FDECEA",
            "#111418 #1A1F26 #2A313B #6E7A88 #EEF1F4 #9AA5B1 #5B9DF5 #0A1220 #1B2B40 #0C0F13 #252C36 #14181E #4CC38A #F2B453 #33291A #FF8A80 #3A2022" },
        new[] { "ocean", "Океан", "Глибокий синьо-зелений із бірюзовим акцентом",
            "#EFF6F8 #FFFFFF #D3E3EA #7C96A4 #0F2330 #4F6B7B #0D857C #FFFFFF #DDF2EF #E2EEF2 #D9E8EE #FFFFFF #1B7A4A #8A5200 #FFF3DC #B3261E #FDECEA",
            "#0A141D #10202D #1D3345 #5F7C93 #E6F1F7 #93AEC0 #2EC4B6 #04201D #10363B #071018 #1A3042 #0D1B26 #5BD39A #F4B860 #2F2A1C #FF8F87 #3A1F24" },
        new[] { "amber", "Бурштин", "Теплий темний із бурштиновим акцентом",
            "#FAF6F1 #FFFFFF #EADFD2 #9A8B79 #2A2017 #6E5F50 #B85A06 #FFFFFF #FBEBD8 #F3ECE3 #EFE5D9 #FFFFFF #2E7D4F #8A5200 #FFF3DC #B3261E #FDECEA",
            "#15120E #1F1A15 #342C24 #857766 #F4EEE7 #B2A596 #F0A04B #2A1704 #3A2A18 #100D0A #2C251E #1A1612 #7CCB8A #F2C14E #352A14 #FF8A7A #3D201C" },
    };

    void ApplyTheme()
    {
        bool light = Settings.Current.Theme == "light" || (Settings.Current.Theme != "dark" && SystemIsLight());
        var look = Looks.FirstOrDefault(l => l[0] == Settings.Current.Look) ?? Looks[0];
        string[] colors = look[light ? 3 : 4].Split(' ');
        for (int i = 0; i < ColorNames.Length; i++) { var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i])); b.Freeze(); View.Resources[ColorNames[i]] = b; }
        var h = new WindowInteropHelper(View).Handle; int dark = light ? 0 : 1; if (h != IntPtr.Zero) DwmSetWindowAttribute(h, 20, ref dark, 4);
        // The title bar of Windows 11 takes the colour of the side panel.
        if (h != IntPtr.Zero) { var c = (Color)ColorConverter.ConvertFromString(colors[9]); int bgr = c.R | (c.G << 8) | (c.B << 16); DwmSetWindowAttribute(h, 35, ref bgr, 4); }
    }

    // ------------------------------------------------ shell

    public void Open(string id)
    {
        page = id; shownKey = "";
        for (int i = 0; i < pages.GetLength(0); i++) if (pages[i, 0] == id) ((RadioButton)nav.Children[i]).IsChecked = true;
        scroll.ScrollToTop(); Render();
    }

    // Whether the open settings page was built while its TV was showing; the page is rebuilt when that changes.
    bool builtLive;

    void Render()
    {
        body.Children.Clear(); builtLive = Live(edited);
        switch (page)
        {
            case "picture": PicturePage(); break;
            case "sound": SoundPage(); break;
            case "delay": DelayPage(); break;
            case "tune": TunePage(); break;
            case "app": AppPage(); break;
            case "help": HelpPage(); break;
            case "profiles": ProfilesPage(); break;
            default: HomePage(); break;
        }
    }

    public void Reveal() { View.Show(); if (View.WindowState == WindowState.Minimized) View.WindowState = WindowState.Normal; View.Activate(); tray.Visible = session != null; }

    // Start with Windows: only the icon next to the clock is visible.
    public void StayInTray() { tray.Visible = true; new WindowInteropHelper(View).EnsureHandle(); }

    void OnClosing(object sender, CancelEventArgs e)
    {
        if (!exiting && session != null && Settings.Current.HideToTray)
        {
            e.Cancel = true; tray.Visible = true; View.Hide();
            if (!trayHintShown) { trayHintShown = true; tray.ShowBalloonTip(4000, Title, "Показ триває. Зупинити його можна тут, біля годинника.", Forms.ToolTipIcon.None); }
            return;
        }
        Shutdown();
    }

    public void Exit() { exiting = true; View.Close(); }

    // Ends the session and waits for it, so that the sound of this PC is restored before the process goes away.
    public void Shutdown()
    {
        exiting = true; next = null; searchStop.Set(); timer.Stop(); if (saver.IsEnabled) { saver.Stop(); Settings.Save(); }
        if (session != null) { session.Stop(); if (worker != null) worker.Join(8000); }
        if (ticker != null) { ticker.Dispose(); ticker = null; }
        tray.Visible = false; tray.Dispose();
    }

    // Saves soon after the last change. restart: the running stream was started with the old value.
    void Changed(bool restart = true)
    {
        saver.Stop(); saver.Start();
        if (restart && session != null) applyBar.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------ session

    public void ConnectLast()
    {
        var tv = Settings.Find(Settings.Current.LastTv); if (tv != null && session == null) Connect(tv); else if (tv == null) Reveal();
    }

    public void Connect(TvProfile tv)
    {
        last = null; needsPermission = null; applyBar.Visibility = Visibility.Collapsed;
        if (session != null) { next = tv; session.Stop(); Refresh(); return; }
        if (preparing) return;
        if (!FfmpegSetup.Present) { Open("home"); return; }
        preparing = true; Refresh();
        // The list of firewall rules is long, so it is read in the background.
        ThreadPool.QueueUserWorkItem(x =>
        {
            bool ok = Firewall.Allows(tv.Kind == "browser" ? null : tv.Address, Settings.Current.HttpPort);
            View.Dispatcher.BeginInvoke(new Action(() => { preparing = false; if (exiting) return; if (ok) Start(tv); else { needsPermission = tv; Reveal(); Open("home"); } }));
        });
    }

    void Permit(Action<bool> done)
    {
        int port = Settings.Current.HttpPort;
        ThreadPool.QueueUserWorkItem(x => { bool ok = Firewall.Request(port); View.Dispatcher.BeginInvoke(new Action(() => done(ok))); });
    }

    void Start(TvProfile tv)
    {
        bool test = tv == tuneCopy; var s = session = new LiveSession(tv) { Report = test ? tune : null }; edited = test ? tuneOwner : tv; playing = null;
        ticker = new FrameTicker { Needed = () => s.PictureIsStill }; ticker.Show();
        worker = new Thread(() =>
        {
            var r = s.Run();
            View.Dispatcher.BeginInvoke(new Action(() => Finished(s, r)));
        }) { IsBackground = true };
        worker.Start();
        tray.Visible = true; Open(test ? "tune" : "home");
    }

    void Finished(LiveSession s, SessionResult r)
    {
        if (exiting || session != s) return;
        if (s.Report != null) TuneFinished(s, r);
        session = null; worker = null; if (ticker != null) { ticker.Dispose(); ticker = null; }
        applyBar.Visibility = Visibility.Collapsed;
        if (next != null) { var tv = next; next = null; Connect(tv); return; }
        last = r.Message == null || s.Report != null ? null : r;
        if (View.IsVisible) tray.Visible = false;
        else if (last != null) tray.ShowBalloonTip(6000, Title, last.Message, Forms.ToolTipIcon.Warning);
        else if (Settings.Current.HideToTray) { Exit(); return; }
        Refresh();
    }

    public void Disconnect() { next = null; if (session != null) session.Stop(); Refresh(); }

    void Tick()
    {
        var s = session; string text = "Не підключено", brush = "Edge";
        if (s != null)
        {
            if (s.Report != null) { text = "Підбір: " + s.Report.Percent + "%"; brush = "Warn"; } else if (s.Phase == Phase.Playing) { text = s.Tv.Kind == "browser" ? "Показ у браузері" : s.Tv.Label; brush = "Good"; if (playing == null) playing = Stopwatch.StartNew(); } else { text = s.Phase == Phase.WaitingViewer ? "Чекаю на браузер" : "Підключення…"; brush = "Warn"; }
            string tip = Title + ": " + text; tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            if (s.Viewer.Length > 0 && !View.IsVisible) Reveal();
        }
        statusText.Text = text; statusDot.SetResourceReference(Shape.FillProperty, brush);
        ApplyDelay();
        Updates.Check(false, error => View.Dispatcher.BeginInvoke(new Action(() => { if (Updates.Available != null && page == "home") { shownKey = ""; Refresh(); } })));
        if (View.IsVisible && page == "tune") RefreshTune();
        if (View.IsVisible && (page == "picture" || page == "sound" || page == "delay") && Live(edited) != builtLive && Mouse.LeftButton == MouseButtonState.Released) Rebuild();
        if (View.IsVisible && page == "home") { SearchWhenIdle(); Refresh(); UpdateLive(); if (ffmpegText != null && FfmpegSetup.Busy) ffmpegText.Text = FfmpegState(); }
    }

    // ------------------------------------------------ builders

    static string Seconds(int ms) { return (ms / 1000.0).ToString("0.0", CultureInfo.GetCultureInfo("uk-UA")) + " с"; }

    TextBlock Text(string t, string style = null, double size = 0, Thickness margin = default(Thickness))
    {
        var b = new TextBlock { Text = t, TextWrapping = TextWrapping.Wrap }; if (style != null) b.Style = Res(style); if (size > 0) b.FontSize = size; if (margin != default(Thickness)) b.Margin = margin; return b;
    }

    TextBlock Icon(string glyph, string brush = "Text", double size = 18) { var b = new TextBlock { Text = glyph, Style = Res("Icon"), FontSize = size }; b.SetResourceReference(TextBlock.ForegroundProperty, brush); return b; }

    static StackPanel Stack(params UIElement[] items) { var p = new StackPanel(); foreach (var i in items) if (i != null) p.Children.Add(i); return p; }
    static StackPanel Line(double gap, params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var i in items) if (i != null) { if (p.Children.Count > 0) ((FrameworkElement)i).Margin = new Thickness(gap, 0, 0, 0); p.Children.Add(i); }
        return p;
    }

    // Wraps to further lines when the window is narrow.
    static WrapPanel Buttons(params UIElement[] items) { var p = new WrapPanel { Margin = new Thickness(0, 14, 0, -8) }; foreach (var i in items) if (i != null) { ((FrameworkElement)i).Margin = new Thickness(0, 0, 8, 8); p.Children.Add(i); } return p; }

    Button Button(string text, Action click, string style = null) { var b = new Button { Content = text }; if (style != null) b.Style = Res(style); b.Click += (s, e) => click(); return b; }

    Border Card(params UIElement[] items) { return new Border { Style = Res("Card"), Child = Stack(items) }; }

    Border Banner(string kind, string icon, params UIElement[] items)
    {
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        var i = Icon(icon, kind); i.VerticalAlignment = VerticalAlignment.Top; i.Margin = new Thickness(0, 2, 0, 0); g.Children.Add(i);
        var p = Stack(items); Grid.SetColumn(p, 1); g.Children.Add(p);
        var b = new Border { Style = Res("Card"), Child = g, BorderThickness = new Thickness(0) }; b.SetResourceReference(Border.BackgroundProperty, kind == "Accent" ? "Tint" : kind + "Bg"); return b;
    }

    // Title and note on the left, a control on the right.
    UIElement Row(string title, string note, FrameworkElement control, bool first = false) { return Row(title, string.IsNullOrEmpty(note) ? null : Text(note, "Note", 13), control, first); }

    UIElement Row(string title, UIElement note, FrameworkElement control, bool first = false)
    {
        var g = new Grid { Margin = new Thickness(0, first ? 0 : 16, 0, 0) }; g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = Stack(Text(title), note); left.VerticalAlignment = VerticalAlignment.Center; left.Margin = new Thickness(0, 0, 24, 0);
        g.Children.Add(left); Grid.SetColumn(control, 1); control.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(control);
        System.Windows.Automation.AutomationProperties.SetName(control, title);
        return g;
    }

    // A line about what is in use: a green dot when it runs now, a grey one when it was used before or is planned.
    UIElement Status(string text, bool live)
    {
        var dot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 8, 0) }; dot.SetResourceReference(Shape.FillProperty, live ? "Good" : "Edge");
        var t = Text(text, "Note", 13); var g = new Grid { Margin = new Thickness(0, 2, 0, 0) }; g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(dot); Grid.SetColumn(t, 1); g.Children.Add(t); return g;
    }

    // A note under a row with the state and a short description of what is chosen.
    UIElement About(string state, bool live, string description) { return Stack(state.Length > 0 ? Status(state, live) : null, description.Length > 0 ? Text(description, "Note", 13, new Thickness(0, 2, 0, 0)) : null); }

    Button IconButton(string glyph, string text, Action click, string style = null)
    {
        var b = Button("", click, style); var i = Icon(glyph, style == "Primary" ? "OnAccent" : "Text", 15); i.Margin = new Thickness(0, 0, 8, 0);
        b.Content = Line(0, i, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }); System.Windows.Automation.AutomationProperties.SetName(b, text); return b;
    }

    // Changes the text of a button made by IconButton, keeping its icon.
    static void Label(Button b, string text) { var p = b.Content as StackPanel; var t = p == null ? null : p.Children[p.Children.Count - 1] as TextBlock; if (t != null) t.Text = text; else b.Content = text; }

    // A large button with an icon, a title and a short note; tiles of one group share a row.
    Button Tile(string glyph, string title, string note, Action click)
    {
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        var i = Icon(glyph, "Accent", 20); i.VerticalAlignment = VerticalAlignment.Top; i.Margin = new Thickness(0, 1, 0, 0); g.Children.Add(i);
        var t = Stack(Text(title), Text(note, "Note", 12.5)); ((TextBlock)t.Children[0]).FontWeight = FontWeights.SemiBold; Grid.SetColumn(t, 1); g.Children.Add(t);
        var b = Button("", click); b.Content = g; b.HorizontalContentAlignment = HorizontalAlignment.Stretch; b.Padding = new Thickness(14, 12, 14, 12); b.Margin = new Thickness(0, 0, 8, 8);
        System.Windows.Automation.AutomationProperties.SetName(b, title); return b;
    }

    static System.Windows.Controls.Primitives.UniformGrid Tiles(int columns, params UIElement[] items)
    {
        var g = new System.Windows.Controls.Primitives.UniformGrid { Columns = columns, Margin = new Thickness(0, 4, -8, -8) }; foreach (var i in items) if (i != null) g.Children.Add(i); return g;
    }

    CheckBox Toggle(bool on, Action<bool> set) { var c = new CheckBox { IsChecked = on }; c.Click += (s, e) => set(c.IsChecked == true); return c; }

    ComboBox Combo(IEnumerable<KeyValuePair<string, string>> options, string current, Action<string> set, double width = 270)
    {
        var c = new ComboBox { Width = width }; foreach (var o in options) c.Items.Add(new ComboBoxItem { Content = new TextBlock { Text = o.Value, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 420 }, Tag = o.Key, IsSelected = o.Key == current });
        // The selected item is shown as plain text, because an element can have only one place in the window.
        foreach (ComboBoxItem i in c.Items) { string label = ((TextBlock)i.Content).Text; i.Content = label; }
        if (c.SelectedIndex < 0 && c.Items.Count > 0) c.SelectedIndex = 0;
        c.SelectionChanged += (s, e) => { var i = c.SelectedItem as ComboBoxItem; if (i != null) set((string)i.Tag); };
        return c;
    }

    static KeyValuePair<string, string> Option(string value, string label) { return new KeyValuePair<string, string>(value, label); }

    // Large radio buttons with an explanation under each title. Options hold value, title and note in turn.
    StackPanel Choices(string current, Action<string> set, params string[] options)
    {
        var p = new StackPanel(); string group = Guid.NewGuid().ToString();
        for (int i = 0; i < options.Length; i += 3)
        {
            string value = options[i]; var b = new RadioButton { Style = Res("Choice"), GroupName = group, IsChecked = value == current, Content = Stack(Text(options[i + 1]), options[i + 2].Length > 0 ? Text(options[i + 2], "Note", 13) : null) };
            System.Windows.Automation.AutomationProperties.SetName(b, options[i + 1]);
            b.Checked += (s, e) => set(value); p.Children.Add(b);
        }
        return p;
    }

    UIElement SliderRow(string title, string note, double min, double max, double step, double value, Func<double, string> show, Action<double> set)
    {
        var label = Text(show(value)); label.FontWeight = FontWeights.SemiBold; label.MinWidth = 90; label.TextAlignment = TextAlignment.Right;
        var s = new Slider { Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5, TickFrequency = step, IsSnapToTickEnabled = true, Value = value, Margin = new Thickness(0, 6, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(s, title);
        s.ValueChanged += (o, e) => { label.Text = show(s.Value); set(s.Value); };
        return Stack(Row(title, note, label), s);
    }

    Expander More(string title, params UIElement[] items) { return new Expander { Header = title, Content = Stack(items) }; }

    // Rebuilds the current page after a choice that shows or hides other controls, keeping the scroll position.
    void Rebuild() { double at = scroll.VerticalOffset; Render(); scroll.UpdateLayout(); scroll.ScrollToVerticalOffset(at); }

    // Rebuilding under a dragged slider would end the drag, so the page waits for the mouse button to come up.
    void RebuildWhenReleased()
    {
        string at = page;
        Action run = () => { if (page == at) Rebuild(); };
        if (Mouse.LeftButton == MouseButtonState.Released) { View.Dispatcher.BeginInvoke(run, DispatcherPriority.Background); return; }
        MouseButtonEventHandler up = null;
        up = (s, e) => { View.PreviewMouseLeftButtonUp -= up; View.Dispatcher.BeginInvoke(run, DispatcherPriority.Background); };
        View.PreviewMouseLeftButtonUp += up;
    }
}
