// Sound sync check: a flash on the shown screen and a tone in the stream at the same moment, with a live offset slider.
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

sealed class SyncCheck
{
    readonly Window window;
    readonly Border flash;
    readonly DispatcherTimer beat, dark;
    readonly LiveSession session;
    readonly int start;
    // Called with the chosen offset, or null when the check was cancelled.
    public Action<int?> Done;
    bool finished;

    public SyncCheck(LiveSession session, int screen, ResourceDictionary look)
    {
        this.session = session; start = session.SoundOffsetMs ?? 0;
        window = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true, ShowInTaskbar = false, Background = Brushes.Black, Title = "Перевірка звуку" };
        window.Resources.MergedDictionaries.Add(look);
        // The window is placed on the shown screen before it is maximized there.
        var all = Forms.Screen.AllScreens; var b = all[Math.Min(Math.Max(screen, 0), all.Length - 1)].Bounds;
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = b.X; window.Top = b.Y; window.Width = 400; window.Height = 300;
        window.SourceInitialized += (s, e) =>
        {
            var m = PresentationSource.FromVisual(window).CompositionTarget.TransformFromDevice;
            var p = m.Transform(new Point(b.X, b.Y)); window.Left = p.X; window.Top = p.Y; window.WindowState = WindowState.Maximized;
        };

        flash = new Border { Width = 360, Height = 360, Background = Brushes.Black, BorderBrush = Brushes.DimGray, BorderThickness = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Center };
        var value = Label(Show(start), 30); value.FontWeight = FontWeights.SemiBold;
        var slider = new Slider { Minimum = -600, Maximum = 600, SmallChange = 25, LargeChange = 100, TickFrequency = 25, IsSnapToTickEnabled = true, Value = start, Width = 640, Margin = new Thickness(0, 10, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(slider, "Зсув звуку");
        slider.ValueChanged += (s, e) => { value.Text = Show((int)slider.Value); session.SoundOffsetMs = (int)slider.Value; };
        var ends = new DockPanel { Width = 640 };
        var left = Label("← звук раніше", 15); var right = Label("звук пізніше →", 15); DockPanel.SetDock(left, Dock.Left); right.HorizontalAlignment = HorizontalAlignment.Right; ends.Children.Add(left); ends.Children.Add(right);
        var ok = new Button { Content = "Готово", Style = (Style)look["Primary"], Margin = new Thickness(0, 0, 12, 0), FontSize = 18, MinWidth = 150, Padding = new Thickness(16, 8, 16, 8) }; ok.Click += (s, e) => Finish((int)slider.Value);
        var cancel = new Button { Content = "Скасувати", FontSize = 18, MinWidth = 150, Padding = new Thickness(16, 8, 16, 8) }; cancel.Click += (s, e) => Finish(null);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 24, 0, 0) }; buttons.Children.Add(ok); buttons.Children.Add(cancel);

        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        panel.Children.Add(Label("Дивіться на телевізор", 30));
        panel.Children.Add(Label("Раз на секунду квадрат спалахує, і телевізор подає короткий сигнал. Посуньте повзунок так, щоб сигнал звучав разом зі спалахом.", 17, 700));
        panel.Children.Add(new Border { Height = 24 }); panel.Children.Add(flash); panel.Children.Add(new Border { Height = 24 });
        panel.Children.Add(value); panel.Children.Add(slider); panel.Children.Add(ends); panel.Children.Add(buttons);
        window.Content = panel;
        window.KeyDown += (s, e) => { if (e.Key == Key.Escape) Finish(null); else if (e.Key == Key.Enter) Finish((int)slider.Value); };
        window.Closed += (s, e) => Finish(null);

        dark = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(100) };
        dark.Tick += (s, e) => { dark.Stop(); flash.Background = Brushes.Black; };
        beat = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromSeconds(1) };
        // The tone is placed when the next frame with the flash is drawn, not when the timer fires.
        beat.Tick += (s, e) => { flash.Background = Brushes.White; CompositionTarget.Rendering += Drawn; dark.Start(); };
    }

    void Drawn(object sender, EventArgs e) { CompositionTarget.Rendering -= Drawn; session.Tone(); }

    static TextBlock Label(string text, double size, double width = double.NaN)
    {
        return new TextBlock { Text = text, FontSize = size, Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = double.IsNaN(width) ? double.PositiveInfinity : width, Margin = new Thickness(0, 4, 0, 4) };
    }

    static string Show(int v) { return (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v) + " мс"; }

    public void Show() { window.Show(); window.Activate(); beat.Start(); }

    void Finish(int? chosen)
    {
        if (finished) return; finished = true; beat.Stop(); dark.Stop(); CompositionTarget.Rendering -= Drawn;
        // A cancelled check puts the running stream back where it was.
        if (chosen == null) session.SoundOffsetMs = start;
        if (window.IsVisible) window.Close();
        if (Done != null) Done(chosen);
    }
}
