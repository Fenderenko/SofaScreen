// Home page: list of TVs, connection progress, and the panel of a running stream.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

sealed partial class MainWindow
{
    // Devices seen on the network with the time they were last seen.
    readonly Dictionary<TvProfile, DateTime> found = new Dictionary<TvProfile, DateTime>();
    readonly ManualResetEvent searchStop = new ManualResetEvent(false);
    bool searching; int searches; DateTime nextSearch = DateTime.MinValue;

    // The page is rebuilt only when something that decides its layout has changed.
    string shownKey = "";
    // The last measured rate, shown at once when the panel is built again.
    string rateShown = "";
    TextBlock liveTime, liveDelay, liveRate, liveWarning, stageText, hintText, stepText; ProgressBar liveSound, stepBar; Button shorten, extend, restore, keep;
    long rateBytes; DateTime rateTime; DateTime volumeCheck;
    // Kept between rebuilds, so that a search does not erase what is being typed.
    FrameworkElement manual; TextBox manualBox; TextBlock manualResult; Button manualButton;

    // ------------------------------------------------ search

    void SearchWhenIdle() { if (session == null && !searching && DateTime.UtcNow > nextSearch) Search(); }

    void Search()
    {
        if (searching) return; searching = true; var started = DateTime.UtcNow;
        ThreadPool.QueueUserWorkItem(x =>
        {
            try { Discovery.Search(tv => View.Dispatcher.BeginInvoke(new Action(() => found[Settings.Merge(tv)] = DateTime.UtcNow)), 4500, searchStop); } catch (Exception e) { Log.Write("search: {0}", e.Message); }
            View.Dispatcher.BeginInvoke(new Action(() =>
            {
                searching = false; searches++; nextSearch = DateTime.UtcNow.AddSeconds(25);
                // One missed answer is normal on Wi-Fi, so a TV disappears only after about two searches without one.
                foreach (var old in found.Where(f => f.Value < started.AddSeconds(-35)).Select(f => f.Key).ToList()) found.Remove(old);
            }));
        });
    }

    // TVs known or seen, one group for each address; the ways to reach it are ordered by preference.
    List<List<TvProfile>> Groups()
    {
        var all = Settings.Current.Tvs.Where(t => t.Kind != "browser").Union(found.Keys).ToList();
        return all.GroupBy(t => t.Address).Select(g => g.OrderByDescending(t => t.Id == Settings.Current.LastTv).ThenByDescending(t => found.ContainsKey(t)).ThenByDescending(t => t.Kind == "dlna").ToList())
            .OrderByDescending(g => g.Any(t => t.Id == Settings.Current.LastTv)).ThenByDescending(g => g.Any(found.ContainsKey)).ThenBy(g => g[0].Label).ToList();
    }

    // ------------------------------------------------ rendering

    void Refresh()
    {
        if (page != "home") return;
        var s = session; string key;
        if (preparing) key = "preparing";
        else if (s != null) key = "s" + s.Phase + (next != null) + s.NeedsAnswer + s.Viewer + s.PageUrl + (s.Phase == Phase.Playing ? s.WayText + s.FormatText + Presets.Active(s.Tv) + s.Tv.PresetId + s.SoundOffsetMs + Settings.Current.SoundMode : "");
        else key = "idle" + searching + (searches > 0) + (last == null ? "" : last.Message) + (needsPermission != null) + string.Join(";", Groups().Select(g => string.Join(",", g.Select(t => t.Id + t.Name + found.ContainsKey(t)))));
        if (key == shownKey) return;
        shownKey = key; double at = scroll.VerticalOffset; Render(); shownKey = key; scroll.UpdateLayout(); scroll.ScrollToVerticalOffset(at); UpdateLive();
    }

    void HomePage()
    {
        liveTime = liveDelay = liveRate = liveWarning = stageText = hintText = stepText = null; liveSound = stepBar = null; shorten = extend = restore = keep = null;
        var s = session;
        if (Tuning) TuneNotice(s); else if (s == null && !preparing) ListView(); else if (s == null) ProgressView(null); else if (s.Phase == Phase.Playing) PlayingView(s); else if (s.Phase == Phase.WaitingViewer) BrowserView(s); else ProgressView(s);
    }

    void TuneNotice(LiveSession s)
    {
        body.Children.Add(Text("Показати екран на телевізорі", "H1"));
        body.Children.Add(Card(Text("Триває підбір налаштувань для «" + s.Tv.Label + "»", "H2"), Text("Екран зараз на телевізорі. Після підбору його можна буде показати зі знайденими значеннями.", "Note", 0, new Thickness(0, 6, 0, 0)), Buttons(Button("Подивитися хід", () => Open("tune"), "Primary"), Button("Зупинити підбір", Disconnect))));
    }

    void ListView()
    {
        body.Children.Add(Text("Показати екран на телевізорі", "H1"));
        if (!FfmpegSetup.Present) body.Children.Add(FfmpegBanner());
        string newer = Updates.Available; if (newer != null && newer != Settings.Current.SkippedVersion) body.Children.Add(UpdateBanner(newer));
        if (needsPermission != null) body.Children.Add(PermissionBanner()); else if (last != null) body.Children.Add(FailureBanner(last));

        var groups = Groups(); bool any = groups.Any(g => g.Any(found.ContainsKey));
        var again = searching ? (UIElement)Text("Шукаю в мережі…", "Note") : Button("Шукати ще раз", () => { Search(); Refresh(); }, "Link");
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 10), MinHeight = 30 }; DockPanel.SetDock(again, Dock.Right); head.Children.Add(again); ((FrameworkElement)again).VerticalAlignment = VerticalAlignment.Center; head.Children.Add(Text("Ваші телевізори", "H2"));
        ((FrameworkElement)head.Children[1]).VerticalAlignment = VerticalAlignment.Center; body.Children.Add(head);
        bool first = true; foreach (var g in groups) { body.Children.Add(TvCard(g, first)); first = false; }
        bool explained = needsPermission != null || (last != null && last.Help == "network");
        if (!any && searches > 0 && !searching && !explained) body.Children.Add(NotFoundCard(groups.Count > 0));
        else if (groups.Count == 0 && searching) body.Children.Add(Card(Text("Шукаю телевізори. Це займе кілька секунд.", "Note")));

        body.Children.Add(Text("Інші способи", "H2", 0, new Thickness(0, 16, 0, 10)));
        body.Children.Add(WayCard("", "Через браузер телевізора", "Для телевізора, якого немає в списку, а також для планшета чи телефона. Програма покаже адресу, яку треба відкрити.", "Показати адресу", () => Connect(BrowserProfile(null))));
        body.Children.Add(WayCard("", "Дублювання екрана Windows", "Вбудований спосіб (Miracast), без роутера. Затримка менша, але на слабкому Wi-Fi можливі ривки й тріск звуку.", "Відкрити панель Windows", OpenMiracast));
        body.Children.Add(ManualEntry());
    }

    static TvProfile BrowserProfile(TvProfile tv)
    {
        string id = tv == null ? "browser" : "browser:" + tv.Address;
        return Settings.Find(id) ?? Settings.Merge(new TvProfile { Id = id, Kind = "browser", Name = tv == null ? "Браузер" : tv.Label + " (браузер)", Address = tv == null ? "" : tv.Address, Brand = tv == null ? "" : tv.Brand });
    }

    static void OpenMiracast() { try { Process.Start("explorer.exe", "ms-settings-connectabledevices:devicediscovery"); } catch (Exception e) { Log.Write("miracast panel: {0}", e.Message); } }

    static string WayName(TvProfile t) { return t.Kind == "cast" ? "Google Cast" : "DLNA"; }

    UIElement TvCard(List<TvProfile> ways, bool first)
    {
        var tv = ways[0]; bool online = ways.Any(found.ContainsKey); if (online && !found.ContainsKey(tv)) tv = ways.First(found.ContainsKey);
        string brand = Brands.Title(tv.Brand), model = tv.Model.Length > 0 && tv.Label.IndexOf(tv.Model, StringComparison.OrdinalIgnoreCase) < 0 ? tv.Model : "";
        string about = string.Join(" ", new[] { tv.Label.IndexOf(brand, StringComparison.OrdinalIgnoreCase) < 0 ? brand : "", model }.Where(x => x.Length > 0));
        string state = online ? "Готовий до показу" : searching || searches == 0 ? "Перевіряю…" : "Не видно в мережі. Увімкніть телевізор";
        var dot = new Ellipse { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center }; dot.SetResourceReference(Shape.FillProperty, online ? "Good" : "Edge");
        var info = Stack(Text(tv.Label, "H2"), Line(8, dot, Text(state + (about.Length > 0 ? " · " + about : "") + " · " + tv.Address, "Note", 13))); ((FrameworkElement)info.Children[1]).Margin = new Thickness(0, 3, 0, 0); info.VerticalAlignment = VerticalAlignment.Center;

        var go = Button("Показати екран", () => Connect(tv), first && (online || searches == 0) ? "Primary" : null); go.VerticalAlignment = VerticalAlignment.Center;
        var more = new Button { Content = Icon("", "Text", 16), Padding = new Thickness(10, 8, 10, 8), Background = Brushes.Transparent, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Інші дії", VerticalAlignment = VerticalAlignment.Center }; System.Windows.Automation.AutomationProperties.SetName(more, "Інші дії: " + tv.Label);
        var menu = new ContextMenu { Style = Res("Menu") }; more.ContextMenu = menu;
        Action<string, Action> item = (t, a) => { var i = new MenuItem { Header = t, Style = Res("MenuRow") }; i.Click += (s, e) => a(); menu.Items.Add(i); };
        foreach (var w in ways.Where(x => x != tv)) { var way = w; item("Показати через " + WayName(way), () => Connect(way)); }
        item("Показати через браузер телевізора", () => Connect(BrowserProfile(tv)));
        item("Підібрати найкращі налаштування", () => { edited = tv; Open("tune"); });
        item("Налаштування для цього телевізора", () => { edited = tv; Open("picture"); });
        item("Як підготувати телевізор", () => { helpBrand = HelpFor(tv.Brand); Open("help"); });
        if (Settings.Current.Tvs.Contains(tv)) item("Забути телевізор", () => { foreach (var w in ways) { Settings.Forget(w); found.Remove(w); } if (ways.Contains(edited)) edited = Settings.Current.NewTv; Refresh(); });
        more.Click += (s, e) => { menu.PlacementTarget = more; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true; };

        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) }); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = Icon("", online ? "Accent" : "Muted", 26); g.Children.Add(icon); Grid.SetColumn(info, 1); info.Margin = new Thickness(0, 0, 16, 0); g.Children.Add(info); Grid.SetColumn(go, 2); g.Children.Add(go); Grid.SetColumn(more, 3); g.Children.Add(more);
        return new Border { Style = Res("Card"), Child = g };
    }

    UIElement WayCard(string glyph, string title, string note, string action, Action click)
    {
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) }); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(Icon(glyph, "Muted", 22)); var t = Stack(Text(title), Text(note, "Note", 13)); t.Margin = new Thickness(0, 0, 20, 0); Grid.SetColumn(t, 1); g.Children.Add(t);
        var b = Button(action, click); b.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(b, 2); g.Children.Add(b);
        return new Border { Style = Res("Card"), Child = g };
    }

    UIElement NotFoundCard(bool known)
    {
        string network = string.Join(", ", Net.LocalAddresses().Take(2).Select(a => a.ToString()));
        var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) }; int n = 1;
        foreach (string t in new[]
        {
            "Увімкніть телевізор. У режимі очікування більшість моделей не відповідає.",
            network.Length > 0 ? "Підключіть його до тієї самої мережі, що й цей комп'ютер. Адреса комп'ютера: " + network + ", адреса телевізора має починатися так само." : "Цей комп'ютер зараз не підключений до мережі. Підключіть кабель або Wi-Fi.",
            "Дозвольте показ у меню телевізора. Назва пункту залежить від марки.",
        }) { var g = new Grid { Margin = new Thickness(0, 6, 0, 0) }; g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) }); g.ColumnDefinitions.Add(new ColumnDefinition()); g.Children.Add(Text(n++ + ".")); var x = Text(t); Grid.SetColumn(x, 1); g.Children.Add(x); list.Children.Add(g); }
        return Card(Text(known ? "Телевізор зараз не відповідає" : "Телевізорів поки не знайдено", "H2"), list, Buttons(Button("Шукати ще раз", () => { Search(); Refresh(); }), Button("Інструкція для моєї марки", () => Open("help"))));
    }

    FrameworkElement ManualEntry()
    {
        if (manual == null)
        {
            manualBox = new TextBox { Width = 190, MaxLength = 15 }; System.Windows.Automation.AutomationProperties.SetName(manualBox, "IP-адреса телевізора"); manualResult = Text("", "Note"); manualResult.Margin = new Thickness(0, 10, 0, 0);
            manualButton = Button("Перевірити", CheckManual); manualBox.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) CheckManual(); };
            manual = More("Ввести адресу телевізора вручну", Text("Потрібно, лише якщо пошук не бачить телевізор. IP-адресу видно в меню телевізора, у розділі про мережу. Вона схожа на 192.168.1.45.", "Note"), new Border { Height = 12 }, Line(8, manualBox, manualButton), manualResult,
                new Border { Height = 4 }, Button("Де саме шукати адресу на моєму телевізорі", () => Open("help"), "Link"));
            ((StackPanel)((Expander)manual).Content).Children.OfType<Button>().Last().HorizontalAlignment = HorizontalAlignment.Left;
        }
        var parent = manual.Parent as Panel; if (parent != null) parent.Children.Remove(manual);
        return manual;
    }

    void CheckManual()
    {
        IPAddress ip; string text = manualBox.Text.Trim();
        if (text.Split('.').Length != 4 || !IPAddress.TryParse(text, out ip)) { manualResult.Text = "Адреса складається з чотирьох чисел через крапку, наприклад 192.168.1.45."; return; }
        manualButton.IsEnabled = false; manualResult.Text = "Запитую телевізор…";
        ThreadPool.QueueUserWorkItem(x =>
        {
            TvProfile tv = null; try { tv = Discovery.ByAddress(text); } catch (Exception e) { Log.Write("manual: {0}", e.Message); }
            bool alive = tv != null; if (!alive) try { alive = new System.Net.NetworkInformation.Ping().Send(text, 1000).Status == System.Net.NetworkInformation.IPStatus.Success; } catch { }
            View.Dispatcher.BeginInvoke(new Action(() =>
            {
                manualButton.IsEnabled = true;
                if (tv != null) { tv = Settings.Merge(tv); found[tv] = DateTime.UtcNow; Keep(tv); manualResult.Text = "Знайдено: " + tv.Label + ". Телевізор додано до списку вгорі."; scroll.ScrollToTop(); Refresh(); }
                else manualResult.Text = alive ? "Пристрій за цією адресою є, але показ по мережі в ньому вимкнений або не підтримується. Увімкніть його в меню телевізора або скористайтеся браузером телевізора." : "За цією адресою ніхто не відповідає. Перевірте адресу й чи ввімкнений телевізор.";
            }));
        });
    }

    // Stores a TV without making it the last used one.
    void Keep(TvProfile tv) { if (tv != Settings.Current.NewTv && !Settings.Current.Tvs.Contains(tv)) Settings.Current.Tvs.Add(tv); Changed(false); }

    TextBlock ffmpegText;

    // The program needs ffmpeg to capture and encode; it is downloaded once instead of being shipped.
    UIElement FfmpegBanner()
    {
        ffmpegText = Text(FfmpegState(), "Note");
        var get = Button("Завантажити", () => { FfmpegSetup.Start(() => View.Dispatcher.BeginInvoke(new Action(() => { shownKey = ""; Refresh(); }))); shownKey = ""; Refresh(); }, "Primary");
        get.IsEnabled = !FfmpegSetup.Busy;
        return Banner("Accent", "\uE896", Text("Потрібен ще один складник: ffmpeg", "H2"), ffmpegText, Buttons(get, Button("Про ffmpeg", () => OpenSite(FfmpegSetup.Site), "Link")));
    }

    static string FfmpegState()
    {
        int p = FfmpegSetup.Percent;
        if (p == 100) return "Перевіряю й розпаковую…";
        if (p >= 0) return "Завантажую: " + p + "%";
        return (FfmpegSetup.Error != null ? FfmpegSetup.Error + " " : "") + "Програма стискає відео за допомогою вільної програми ffmpeg. Вона не входить до складу програми й завантажується один раз із сайту gyan.dev, близько 100 МБ.";
    }

    UIElement UpdateBanner(string newer)
    {
        var app = Settings.Current;
        return Banner("Accent", "\uE895", Text("Є нова версія програми: " + newer, "H2"), Text("Зараз встановлено " + Updates.Current.ToString(2) + ". Що змінилося й файл для завантаження є на сторінці програми.", "Note"),
            Buttons(Button("Відкрити сторінку", () => OpenSite(app.LatestPage.Length > 0 ? app.LatestPage : Program.Site), "Primary"), Button("Пропустити цю версію", () => { app.SkippedVersion = newer; Changed(false); shownKey = ""; Refresh(); }, "Link")));
    }

    UIElement PermissionBanner()
    {
        var note = Text("Телевізор сам забирає зображення з комп'ютера, а брандмауер Windows зараз цього не дозволяє. Програма додасть одне правило: лише для себе й лише для пристроїв вашої домашньої мережі. Windows попросить підтвердження.", "Note");
        return Banner("Accent", "", Text("Потрібен дозвіл Windows", "H2"), note, Buttons(
            Button("Дозволити", () => { var tv = needsPermission; Permit(ok => { if (ok && tv != null) Connect(tv); else if (!ok) note.Text = "Дозвіл не надано. Без нього телевізор не зможе отримати зображення."; }); }, "Primary"),
            Button("Не зараз", () => { needsPermission = null; Refresh(); })));
    }

    UIElement FailureBanner(SessionResult r)
    {
        var tv = Settings.Find(Settings.Current.LastTv) ?? edited; var again = Button("Спробувати ще раз", () => Connect(edited), r.Help == "firewall" ? null : "Primary"); UIElement note = null, extra = null;
        if (r.Help == "power") note = Text("Імовірно, програвач телевізора завис. Вийміть вилку з розетки на хвилину: вимкнення пультом тут не допомагає. Потім увімкніть телевізор і спробуйте знову.", "Note");
        if (r.Help == "network") { note = Text("Увімкніть телевізор і перевірте, що він у тій самій мережі, що й комп'ютер.", "Note"); extra = Button("Інструкція для моєї марки", () => { helpBrand = HelpFor(edited.Brand); Open("help"); }); }
        if (r.Help == "firewall") extra = Button("Дозволити", () => Permit(ok => { if (ok) Connect(edited); }), "Primary");
        if (r.Help == "other") extra = Button("Через браузер телевізора", () => Connect(BrowserProfile(edited.Kind == "browser" ? null : edited)));
        return Banner("Bad", "", Text(r.Message, "H2"), note, Buttons(extra, again, Button("Закрити", () => { last = null; Refresh(); }, "Link")));
    }

    void ProgressView(LiveSession s)
    {
        body.Children.Add(Text(s == null ? "Підключення" : "Підключення до «" + s.Tv.Label + "»", "H1"));
        stageText = Text("Готуюся", "H2"); hintText = Text("", "Note"); hintText.Margin = new Thickness(0, 6, 0, 0); stepText = Text("", "Note", 13); stepText.Margin = new Thickness(0, 8, 0, 0);
        stepBar = new ProgressBar { Maximum = 1, Margin = new Thickness(0, 16, 0, 0), Visibility = Visibility.Collapsed }; stepText.Visibility = hintText.Visibility = Visibility.Collapsed;
        body.Children.Add(Card(stageText, hintText, stepBar, stepText, s == null ? null : Buttons(Button("Скасувати", Disconnect))));
        if (s != null && !s.Tv.Confirmed) body.Children.Add(Text("Перше підключення може тривати до хвилини: програма по черзі перевіряє, який формат розуміє телевізор. Наступного разу вона одразу візьме той, що спрацював.", "Note", 13, new Thickness(4, 4, 0, 0)));
    }

    UIElement ViewerBanner(LiveSession s)
    {
        if (s.Viewer.Length == 0) return null; string v = s.Viewer;
        return Banner("Accent", "", Text("Показати екран пристрою " + v + "?", "H2"), Text("Він щойно відкрив сторінку програми. Якщо це ваш телевізор, дозвольте перегляд. Програма запам'ятає відповідь.", "Note"), Buttons(Button("Дозволити перегляд", () => { s.AnswerViewer(true); Refresh(); }, "Primary"), Button("Відмовити", () => { s.AnswerViewer(false); Refresh(); })));
    }

    void BrowserView(LiveSession s)
    {
        body.Children.Add(Text("Показ через браузер телевізора", "H1")); var ask = ViewerBanner(s); if (ask != null) body.Children.Add(ask);
        if (s.PageUrl.Length == 0) { ProgressView(s); return; }
        var url = Text(s.PageUrl.Replace("http://", ""), null, 38, new Thickness(0, 10, 0, 6)); url.FontWeight = FontWeights.SemiBold; url.SetResourceReference(TextBlock.ForegroundProperty, "Accent"); hintText = Text("", "Note");
        body.Children.Add(Card(Text("Відкрийте на телевізорі браузер і введіть цю адресу", "H2"), url, hintText, Buttons(Button("Копіювати", () => { try { Clipboard.SetText(s.PageUrl); } catch { } }), Button("Скасувати", Disconnect))));
        body.Children.Add(Card(Text("Далі", "H2"), Text("1. Тут з'явиться запитання, чи дозволити перегляд. Натисніть «Дозволити перегляд».", null, 0, new Thickness(0, 8, 0, 0)), Text("2. Коли з'явиться зображення, натисніть OK на пульті. Це ввімкне звук і повний екран.", null, 0, new Thickness(0, 6, 0, 0))));
    }

    void PlayingView(LiveSession s)
    {
        var ask = ViewerBanner(s); if (ask != null) body.Children.Add(ask);
        if (s.NeedsAnswer)
            body.Children.Add(Banner("Accent", "", Text("Чи бачите картинку й чуєте звук?", "H2"), Text("Відповідь допоможе програмі запам'ятати правильний формат для цього телевізора.", "Note"), Buttons(
                Button("Так, усе добре", () => Reply(s, "ok"), "Primary"), Button("Немає картинки", () => Reply(s, "nopicture")), Button("Немає звуку", () => Reply(s, "nosound")), Button("Зупиняється", () => Reply(s, "stutter")))));

        liveTime = Text("", "Note"); var stop = IconButton("", "Зупинити показ", Disconnect, "Primary"); stop.VerticalAlignment = VerticalAlignment.Center; DockPanel.SetDock(stop, Dock.Right);
        var icon = Icon("", "Good", 30); icon.Margin = new Thickness(0, 0, 18, 0); var top = new DockPanel(); top.Children.Add(stop); top.Children.Add(icon); top.Children.Add(Stack(Text("Екран показується на «" + s.Tv.Label + "»", "H2", 19), liveTime));
        liveWarning = Text("", null, 0, new Thickness(0, 14, 0, 0)); liveWarning.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
        var card = Card(top, liveWarning); card.Padding = new Thickness(22, 22, 22, 22); body.Children.Add(card);

        // Each measure stands with the controls that change it.
        liveDelay = Text("", null, 20); liveDelay.FontWeight = FontWeights.SemiBold; liveRate = Text(rateShown, null, 20); liveRate.FontWeight = FontWeights.SemiBold; liveSound = new ProgressBar { Maximum = 1, Margin = new Thickness(0, 12, 0, 10) };
        Action<int> change = ms => { if (s.ChangeDelay(ms)) UpdateLive(); };
        shorten = IconButton("", "Менше", () => change(s.DelayMs - 400)); extend = IconButton("", "Більше", () => change(s.DelayMs + 400));
        restore = IconButton("", "Повернути", () => change(s.HomeDelayMs), "Link");
        keep = IconButton("", "Запам'ятати", () => { s.Tv.Delay = "custom"; s.Tv.DelayMs = (int)Math.Round(s.DelayMs / 100.0) * 100; s.Tv.TunedLink = ""; s.Tv.PresetId = ""; s.HomeDelayMs = s.DelayMs; Keep(s.Tv); UpdateLive(); }, "Link");
        System.Windows.Automation.AutomationProperties.SetName(shorten, "Зменшити затримку"); System.Windows.Automation.AutomationProperties.SetName(extend, "Збільшити затримку"); System.Windows.Automation.AutomationProperties.SetName(keep, "Запам'ятати затримку");
        shorten.ToolTip = "Зменшити на 0,4 с. Частина показу пропуститься"; extend.ToolTip = "Збільшити на 0,4 с. Останні 0,4 с показу повторяться"; keep.ToolTip = "Використовувати цю затримку й наступного разу";
        var delayCell = Stack(Text("Затримка", "Note", 13), liveDelay, Line(6, shorten, extend), Line(0, restore, keep)); ((FrameworkElement)delayCell.Children[2]).Margin = new Thickness(0, 10, 0, 4);
        var rateCell = Stack(Text("Швидкість передавання", "Note", 13), liveRate, Text(s.FormatText, "Note", 12.5, new Thickness(0, 6, 0, 0)), Text(s.WayText, "Note", 12.5));
        int? offset = s.SoundOffsetMs; bool sound = Settings.Current.SoundMode != "none";
        var sync = IconButton("", "Перевірити збіг", CheckSync, "Link"); sync.HorizontalAlignment = HorizontalAlignment.Left; sync.Margin = new Thickness(-8, 2, 0, 0); sync.IsEnabled = sound; sync.ToolTip = "Квадрат на екрані спалахує разом із сигналом: так видно, чи звук збігається з картинкою";
        if (!sound) { liveSound.Visibility = Visibility.Collapsed; sync.Visibility = Visibility.Collapsed; }
        var soundCell = Stack(Text("Звук", "Note", 13), liveSound, Text(!sound ? "Вимкнено на сторінці «Звук»" : offset.HasValue ? "Зсув звуку: " + (offset > 0 ? "+" : offset < 0 ? "−" : "") + Math.Abs(offset.Value) + " мс" : "", "Note", 12.5), sync);
        var g = new Grid(); for (int i = 0; i < 3; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
        var cells = new[] { delayCell, rateCell, soundCell };
        for (int i = 0; i < 3; i++) { cells[i].Margin = new Thickness(i == 0 ? 0 : 16, 0, 0, 0); Grid.SetColumn(cells[i], i); g.Children.Add(cells[i]); }
        body.Children.Add(Card(g));

        // The profile and the pages that change the stream.
        body.Children.Add(Card(Row("Профіль", Presets.Values(s.Tv) + ". Після зміни показ перезапуститься на кілька секунд", QuickProfile(s), true), new Border { Height = 14 },
                Tiles(4, Tile("", "Зображення", "Якість, формат і стискання", () => { edited = s.Tv; Open("picture"); }),
                Tile("", "Звук", "Пристрій, формат і збіг з картинкою", () => { edited = s.Tv; Open("sound"); }),
                Tile("", "Затримка", "Запас, збої й початок показу", () => { edited = s.Tv; Open("delay"); }),
                Tile("", "Підібрати значення", "Показ перерветься на 2–5 хвилин", () => { edited = s.Tv; Open("tune"); }))));
    }

    void Reply(LiveSession s, string a) { s.Answer(a); Refresh(); }

    // Values that change all the time are written into the existing elements.
    void UpdateLive()
    {
        var s = session; if (s == null) return;
        if (stageText != null) { stageText.Text = s.Stage; hintText.Text = s.Hint; hintText.Visibility = s.Hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed; bool trying = s.Step > 1; stepBar.Visibility = stepText.Visibility = trying ? Visibility.Visible : Visibility.Collapsed; if (trying) { stepBar.Value = (double)s.Step / s.Steps; stepText.Text = "Спосіб " + s.Step + " з " + s.Steps; } return; }
        if (hintText != null) { hintText.Text = s.Hint; hintText.Visibility = s.Hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed; }
        if (liveTime == null) return;
        if (playing != null) liveTime.Text = "Триває " + (playing.Elapsed.TotalHours >= 1 ? (int)playing.Elapsed.TotalHours + " год " : "") + playing.Elapsed.Minutes + " хв " + playing.Elapsed.Seconds + " с";
        liveDelay.Text = s.DelayMs > 0 ? "≈ " + Seconds(s.DelayMs) : "Невідома"; bool can = s.DelayAdjustable, moved = can && s.HomeDelayMs > 0 && Math.Abs(s.DelayMs - s.HomeDelayMs) >= 200;
        shorten.IsEnabled = s.DelayMs > (s.Tv.Kind == "browser" ? 500 : 900); extend.IsEnabled = s.DelayMs < 10000; Label(restore, "Повернути " + Seconds(s.HomeDelayMs));
        shorten.Visibility = extend.Visibility = can ? Visibility.Visible : Visibility.Collapsed; restore.Visibility = keep.Visibility = moved ? Visibility.Visible : Visibility.Collapsed;
        double seconds = (DateTime.UtcNow - rateTime).TotalSeconds;
        if (seconds >= 1) { long sent = s.Sent; if (sent >= rateBytes && seconds < 5) liveRate.Text = rateShown = Math.Round((sent - rateBytes) * 8 / seconds / 1e6) + " Мбіт/с"; rateBytes = sent; rateTime = DateTime.UtcNow; }
        double level = s.SoundLevel; liveSound.Value = level <= 0.001 ? 0 : Math.Min(1, 1 + 20 * Math.Log10(level) / 60);
        if ((DateTime.UtcNow - volumeCheck).TotalSeconds > 2)
        {
            volumeCheck = DateTime.UtcNow; string warning = "";
            // Loopback sends silence at volume zero, although it ignores the mute switch and any other volume.
            try { float v; var e = Settings.Current.SoundMode == "none" ? null : AudioDevices.Volume(null); if (e != null && e.GetMasterVolumeLevelScalar(out v) == 0 && v < 0.005f) warning = "Гучність Windows на нулі, тому на телевізорі теж тиша. Підніміть її хоча б трохи: на гучність телевізора це не впливає."; } catch { }
            liveWarning.Text = warning.Length > 0 ? warning : s.Hint; liveWarning.Visibility = liveWarning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
