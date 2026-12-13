// Settings pages and help.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

sealed partial class MainWindow
{
    // TV whose settings the pages show. Settings.Current.NewTv stands for TVs that have not been used yet.
    TvProfile edited; string helpBrand = "";

    // A changed choice belongs to the TV, so a TV that was only found becomes a stored one.
    void TvChanged(bool restart = true) { Keep(edited); Changed(restart && session != null && session.Tv == edited); }

    UIElement TvSelector()
    {
        var all = Settings.Current.Tvs.Union(found.Keys).ToList(); if (session != null && !all.Contains(session.Tv)) all.Add(session.Tv);
        var options = all.Select(t => Option(t.Id, t.Label + (t.Kind == "cast" ? " (Google Cast)" : ""))).Concat(new[] { Option("", "Усі нові телевізори") });
        var c = Combo(options, edited == Settings.Current.NewTv ? "" : edited.Id, id => { edited = all.FirstOrDefault(t => t.Id == id) ?? Settings.Current.NewTv; Rebuild(); }, 320);
        System.Windows.Automation.AutomationProperties.SetName(c, "Налаштування для");
        var label = Text("Налаштування для", "Note"); label.VerticalAlignment = VerticalAlignment.Center; var p = Line(12, label, c); p.Margin = new Thickness(0, -4, 0, 18); return p;
    }

    void Head(string title, bool perTv) { body.Children.Add(Text(title, "H1")); if (perTv) body.Children.Add(TvSelector()); }

    // ------------------------------------------------ picture

    void PicturePage()
    {
        Head("Зображення", true); var tv = edited; var app = Settings.Current;
        var quality = Card(Text("Якість", "H2"), Choices(tv.Quality, v =>
        {
            // The custom values start from what the previous choice meant.
            if (v == "custom" && tv.Kbit == 0) { int h, f, k; Quality.Resolve(tv, out h, out f, out k); tv.Height = h; tv.Fps = f; tv.Kbit = k; }
            tv.Quality = v; tv.MaxKbit = 0; tv.TunedLink = ""; TvChanged(); Rebuild();
        },
            "auto", "Автоматично", "Програма підбирає сама під можливості телевізора",
            "smooth", "Плавно", "60 кадрів/с. Для ігор, спорту й відео",
            "best", "Найкраща якість", "60 кадрів/с і менше стиснення. Для кабелю або швидкого Wi-Fi 5 ГГц",
            "weak", "Слабкий телевізор або Wi-Fi", "720p, 30 кадрів/с. Якщо зображення зупиняється",
            "custom", "Власні значення", ""));
        if (tv.Quality == "custom")
        {
            var p = (StackPanel)quality.Child;
            p.Children.Add(Row("Роздільність", "", Combo(new[] { Option("1080", "1080p (Full HD)"), Option("720", "720p (HD)"), Option("576", "576p (як DVD)") }, (tv.Height == 0 ? 1080 : tv.Height).ToString(), v => { tv.Height = int.Parse(v); tv.TunedLink = ""; TvChanged(); })));
            p.Children.Add(Row("Кадрів за секунду", "60 плавніше, але старі телевізори можуть не впоратися", Combo(new[] { "60", "50", "30", "25", "24" }.Select(x => Option(x, x)), (tv.Fps == 0 ? 60 : tv.Fps).ToString(), v => { tv.Fps = int.Parse(v); tv.TunedLink = ""; TvChanged(); })));
            p.Children.Add(SliderRow("Потік", "Більше: чіткіше зображення, але потрібна швидша мережа", 3, 60, 1, Math.Max(3, tv.Kbit / 1000), v => v + " Мбіт/с", v => { tv.Kbit = (int)v * 1000; tv.MaxKbit = 0; tv.TunedLink = ""; TvChanged(); }));
        }
        if (tv.MaxKbit > 0) ((StackPanel)quality.Child).Children.Add(Row("Діє обмеження: до " + Math.Round(tv.MaxKbit / 1000.0) + " Мбіт/с", "Минулого разу мережа не встигала, і програма знизила якість", Button("Зняти обмеження", () => { tv.MaxKbit = 0; TvChanged(); Rebuild(); })));
        body.Children.Add(quality);

        var screens = System.Windows.Forms.Screen.AllScreens; var card = new List<UIElement> { Text("Що показувати", "H2"), new Border { Height = 12 } };
        if (screens.Length > 1) card.Add(Row("Екран", "Для всіх телевізорів", Combo(screens.Select((s, i) => Option(i.ToString(), "Екран " + (i + 1) + ", " + s.Bounds.Width + "×" + s.Bounds.Height + (s.Primary ? ", основний" : ""))), app.Screen.ToString(), v => { app.Screen = int.Parse(v); Changed(); }), true));
        card.Add(Row("Якщо форма екрана інша", "Монітор може бути ширшим або вужчим за телевізор", Combo(new[] { Option("fit", "Показати повністю, з полями"), Option("fill", "Заповнити, обрізавши краї"), Option("stretch", "Розтягнути") }, app.Fit, v => { app.Fit = v; Changed(); }), screens.Length < 2));
        card.Add(Row("Показувати курсор миші", "", Toggle(app.Cursor, v => { app.Cursor = v; Changed(); })));
        body.Children.Add(Card(card.ToArray()));

        bool dlna = tv.Kind == "dlna", cast = tv.Kind == "cast"; var extra = new List<UIElement> { Text("Змінюйте, лише якщо автоматичний вибір не спрацював.", "Note") };
        if (dlna) extra.Add(Row("Формат для телевізора", tv.GoodVariant.Length > 0 && Variant.Get(tv.GoodVariant) != null ? "Минулого разу спрацював: " + Variant.Get(tv.GoodVariant).Title : "Програма перебирає їх по черзі", Combo(new[] { Option("auto", "Автоматично") }.Concat(Variant.All.Select(v => Option(v.Id, v.Title))), tv.Variant, v => { tv.Variant = v; TvChanged(); }, 330)));
        if (cast) extra.Add(Row("Формат для телевізора", "", Combo(new[] { Option("auto", "Автоматично"), Option("mkv", "Matroska"), Option("mp4", "MP4"), Option("hls", "HLS (найсумісніший, більша затримка)") }, tv.Variant, v => { tv.Variant = v; TvChanged(); }, 330)));
        if (dlna)
        {
            extra.Add(Row("Довжина потоку у відповіді", "Деякі телевізори не починають без неї", Combo(new[] { Option("auto", "Автоматично"), Option("close", "Не вказувати"), Option("chunked", "Частинами (chunked)"), Option("fake", "Вказати умовну") }, tv.Length, v => { tv.Length = v; TvChanged(); }, 330)));
            extra.Add(Row("Рівномірний потік", "Телевізор швидше починає показ. Вимкніть, щоб зменшити навантаження на мережу", Toggle(tv.SteadyRate, v => { tv.SteadyRate = v; TvChanged(); })));
        }
        extra.Add(Row("Чим стискати відео", app.Encoder == "auto" && app.TestedEncoder.Length > 0 ? "Зараз: " + Encoders.Title(app.TestedEncoder) : "Програма перевірить, що вміє цей комп'ютер", Combo(new[] { Option("auto", "Автоматично") }.Concat(Encoders.All.Select(e => Option(e, Encoders.Title(e)))), app.Encoder, v => { app.Encoder = v; Changed(); }, 330)));
        extra.Add(Row("Як захоплювати екран", "Інший спосіб може прибрати чорний екран або ривки", Combo(new[] { Option("auto", "Автоматично") }.Concat(Capture.All.Select(c => Option(c, Capture.Title(c)))), app.Capture, v => { app.Capture = v; Changed(); }, 330)));
        if (dlna && (tv.GoodVariant.Length > 0 || tv.Confirmed)) extra.Add(Row("Підібрати формат заново", "Програма забуде, що спрацювало раніше", Button("Підібрати", () => { tv.GoodVariant = tv.GoodLength = ""; tv.Confirmed = false; tv.AudioCodec = "auto"; TvChanged(); Rebuild(); })));
        body.Children.Add(More("Додатково", extra.ToArray()));
    }

    // ------------------------------------------------ sound

    void SoundPage()
    {
        Head("Звук", true); var tv = edited; var app = Settings.Current;
        body.Children.Add(Card(Text("Де має бути звук", "H2"), Choices(app.SoundMode, v => { app.SoundMode = v; Changed(); },
            "tv", "Тільки на телевізорі", "Колонки чи навушники комп'ютера стихнуть на час показу",
            "both", "На телевізорі й на комп'ютері", "Звук комп'ютера випереджатиме телевізор на час затримки",
            "none", "Без звуку", "Передавати лише зображення")));

        var offset = tv.AudioOffsetMs; bool live = session != null && session.Tv == edited && session.Phase == Phase.Playing && app.SoundMode != "none";
        var check = Button("Перевірити", CheckSync); check.IsEnabled = live;
        body.Children.Add(Card(Text("Збіг звуку з картинкою", "H2"),
            Row("Перевірити на телевізорі", live ? "На екрані з'явиться квадрат, що спалахує разом із сигналом. Посуньте повзунок, щоб вони збіглися" : app.SoundMode == "none" ? "Звук зараз не передається" : "Почніть показ на цьому телевізорі, і кнопка стане доступною", check),
            SliderRow("Зсув звуку", "Звук відстає від картинки: посуньте ліворуч. Випереджає: праворуч", -600, 600, 25, offset, v => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v) + " мс", v => { tv.AudioOffsetMs = (int)v; TvChanged(); }),
            Buttons(Button("Повернути типове значення", () => { tv.AudioOffsetMs = -150; TvChanged(); Rebuild(); }))));

        var devices = AudioDevices.Active(); var more = new List<UIElement>();
        more.Add(Row("Звідки брати звук", "Зазвичай це пристрій, на якому Windows грає зараз", Combo(new[] { Option("", "Поточний пристрій Windows") }.Concat(devices.Select(d => Option(d.Id, d.Label))), app.AudioDevice, v => { app.AudioDevice = v; Changed(); }, 330), true));
        if (tv.Kind == "dlna") more.Add(Row("Формат звуку", "Змініть, якщо картинка є, а звуку немає", Combo(new[] { Option("auto", "Автоматично"), Option("ac3", "Dolby Digital (AC-3)"), Option("aac", "AAC"), Option("mp2", "MPEG Layer II"), Option("mp3", "MP3") }, tv.AudioCodec, v => { tv.AudioCodec = v; TvChanged(); }, 330)));
        body.Children.Add(More("Додатково", more.ToArray()));
    }

    static string UpdateText()
    {
        var app = Settings.Current; string newer = Updates.Available; DateTime at;
        string when = DateTime.TryParse(app.UpdateCheckedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out at) ? "Перевірено " + at.ToLocalTime().ToString("d MMMM, HH:mm", CultureInfo.GetCultureInfo("uk-UA")) + ". " : "Ще не перевірялося. ";
        return when + (newer != null ? "Доступна версія " + newer + "." : app.UpdateCheckedAt.Length > 0 ? "У вас найновіша версія." : "");
    }

    SyncCheck sync;

    void CheckSync()
    {
        var s = session; if (s == null || sync != null) return; var tv = s.Tv;
        sync = new SyncCheck(s, Settings.Current.Screen, View.Resources);
        sync.Done = v =>
        {
            sync = null; if (v == null) return;
            // Sound moved earlier than the stream started with holds the picture back, so the stream is started again with the new offset.
            bool restart = s.SoundHeldBack; tv.AudioOffsetMs = v.Value; edited = tv; TvChanged(false); if (page == "sound") Rebuild();
            if (restart && session == s) Connect(s.Tv);
            Log.Write("sound offset set to {0} ms by the check{1}", v.Value, restart ? ", restarting" : "");
        };
        sync.Show();
    }

    // ------------------------------------------------ delay

    void DelayPage()
    {
        Head("Затримка", true); var tv = edited; var app = Settings.Current;
        var card = Card(Text("Наскільки телевізор відстає від комп'ютера", "H2"), Text("Телевізор тримає кілька секунд відео про запас. Більший запас рятує від зупинок, менший зручніший для роботи.", "Note", 0, new Thickness(0, 4, 0, 4)),
            Choices(tv.Delay, v => { tv.Delay = v; DelayChanged(); Rebuild(); },
            "low", "Мінімальна, близько 1 секунди", "Для роботи й презентацій. Потрібна стабільна мережа",
            "normal", "Звичайна, близько 2 секунд", "Підходить більшості телевізорів",
            "film", "Стабільна, близько 4 секунд", "Для фільмів і старих телевізорів, які часто підвантажують",
            "custom", "Власна", ""));
        if (tv.Delay == "custom") ((StackPanel)card.Child).Children.Add(SliderRow("Бажана затримка", "", 0.4, 10, 0.1, tv.DelayMs / 1000.0, v => v.ToString("0.0", CultureInfo.GetCultureInfo("uk-UA")) + " с", v => { tv.DelayMs = (int)Math.Round(v * 1000); DelayChanged(); }));
        ((StackPanel)card.Child).Children.Add(Row("Не знаєте, що вибрати?", "Програма перевірить сама, яку найменшу затримку витримує цей телевізор", Button("Підібрати", () => Open("tune"))));
        body.Children.Add(card);
        if (tv.Kind == "cast") body.Children.Add(Banner("Accent", "", Text("Google Cast сам вирішує, скільки відео тримати про запас, тому ці значення на нього майже не впливають.", "Note")));

        body.Children.Add(Card(Text("Якщо мережа збоїть", "H2"), new Border { Height = 12 },
            Row("Наздоганяти після зупинки", "Коли телевізор відстав, програма пропускає зайве, і затримка не росте", Toggle(app.AutoResync, v => { app.AutoResync = v; Changed(false); }), true),
            Row("Знижувати якість автоматично", "Коли мережа чи телевізор не встигають", Toggle(app.AutoBitrate, v => { app.AutoBitrate = v; Changed(false); }))));
        if (tv.Kind == "dlna") body.Children.Add(More("Додатково", SliderRow("Запас на старті", "Скільки вже готового відео телевізор отримує одразу. Збільште, якщо показ довго не починається", 0, 3, 0.1, tv.StartBufferMs / 1000.0, v => v.ToString("0.0", CultureInfo.GetCultureInfo("uk-UA")) + " с", v => { tv.StartBufferMs = (int)Math.Round(v * 1000); TvChanged(); })));
    }

    // A running stream follows a new delay without a restart. The short wait collects the steps of a moving slider.
    DateTime delayDue = DateTime.MaxValue, delayLimit;
    void DelayChanged()
    {
        edited.TunedLink = ""; bool live = session != null && session.Tv == edited && session.DelayAdjustable; TvChanged(!live);
        if (live) { delayDue = DateTime.UtcNow.AddMilliseconds(600); delayLimit = DateTime.UtcNow.AddSeconds(4); }
    }

    void ApplyDelay()
    {
        if (DateTime.UtcNow < delayDue) return; var s = session;
        if (s != null && s.Tv == edited && DateTime.UtcNow < delayLimit && !s.ChangeDelay(s.Tv.TargetDelayMs) && Math.Abs(s.DelayMs - s.Tv.TargetDelayMs) > 300) return;
        if (s != null) s.HomeDelayMs = s.DelayMs; delayDue = DateTime.MaxValue;
    }

    // ------------------------------------------------ program

    void AppPage()
    {
        Head("Програма", false); var app = Settings.Current;
        body.Children.Add(Card(Text("Запуск", "H2"), new Border { Height = 12 },
            Row("Запускати разом із Windows", "Програма чекатиме біля годинника", Toggle(Autostart.Enabled, v => Autostart.Enabled = v), true),
            Row("Одразу підключатися до останнього телевізора", "Після відкриття програми", Toggle(app.AutoConnect, v => { app.AutoConnect = v; Changed(false); }))));
        body.Children.Add(Card(Text("Під час показу", "H2"), new Border { Height = 12 },
            Row("Ховати біля годинника, коли закриваю вікно", "Показ триватиме далі. Якщо вимкнути, закриття вікна зупинить його", Toggle(app.HideToTray, v => { app.HideToTray = v; Changed(false); }), true),
            Row("Не давати екрану гаснути", "Вимкнений монітор неможливо передавати", Toggle(app.KeepAwake, v => { app.KeepAwake = v; Changed(); }))));
        var updateState = Text(UpdateText(), "Note", 13); Button checkNow = null;
        checkNow = Button("Перевірити зараз", () =>
        {
            checkNow.IsEnabled = false; updateState.Text = "Перевіряю…";
            Updates.Check(true, error => View.Dispatcher.BeginInvoke(new Action(() => { checkNow.IsEnabled = true; updateState.Text = error ?? UpdateText(); })));
        });
        var updates = new Grid(); updates.ColumnDefinitions.Add(new ColumnDefinition()); updates.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        updates.Children.Add(Stack(Text("Нові версії"), updateState)); Grid.SetColumn(checkNow, 1); updates.Children.Add(checkNow);
        body.Children.Add(Card(Text("Оновлення", "H2"), new Border { Height = 12 },
            Row("Перевіряти, чи є нова версія", "Раз на день програма питає GitHub про новий випуск. Сама нічого не завантажує й не встановлює", Toggle(app.CheckUpdates, v => { app.CheckUpdates = v; Changed(false); }), true),
            updates));
        body.Children.Add(Card(Text("Вигляд", "H2"), new Border { Height = 12 },
            Row("Тема", "", Combo(new[] { Option("auto", "Як у Windows"), Option("light", "Світла"), Option("dark", "Темна") }, app.Theme, v => { app.Theme = v; ApplyTheme(); Changed(false); }), true)));

        var state = Text("Перевіряю…", "Note", 13); var permit = Button("Дозволити", () => { }); permit.Visibility = Visibility.Collapsed;
        Action check = () => ThreadPool.QueueUserWorkItem(x => { bool ok = Firewall.Allows(null, app.HttpPort); View.Dispatcher.BeginInvoke(new Action(() => { state.Text = ok ? "Надано для всіх пристроїв домашньої мережі" : "Не надано для нових телевізорів. Програма спитає, коли знадобиться"; permit.Visibility = ok ? Visibility.Collapsed : Visibility.Visible; })); });
        permit.Click += (s, e) => Permit(ok => check()); check();
        var network = new List<UIElement> { Text("Мережа", "H2"), new Border { Height = 12 } };
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.Children.Add(Stack(Text("Дозвіл брандмауера Windows"), state)); Grid.SetColumn(permit, 1); g.Children.Add(permit); network.Add(g);
        if (app.AllowedViewers.Count > 0) network.Add(Row("Пристрої, яким дозволено перегляд через браузер", string.Join(", ", app.AllowedViewers), Button("Прибрати всі", () => { app.AllowedViewers.Clear(); Changed(false); Rebuild(); })));
        body.Children.Add(Card(network.ToArray()));

        var port = new TextBox { Text = app.HttpPort.ToString(), Width = 110, MaxLength = 5 };
        port.LostFocus += (s, e) => { int p; if (int.TryParse(port.Text, out p) && p >= 1024 && p <= 65000) { if (p != app.HttpPort) { app.HttpPort = p; Changed(); check(); } } else port.Text = app.HttpPort.ToString(); };
        body.Children.Add(More("Додатково",
            Row("Порт", "Число від 1024 до 65000. Після зміни знову знадобиться дозвіл брандмауера", port, true),
            Row("Журнал", "Технічні записи про останній показ", Line(8, Button("Відкрити журнал", () => Run(Log.FilePath)), Button("Відкрити теку", () => Run(Settings.DataDir)))),
            Row("Скинути все", "Забути телевізори й повернути початкові налаштування", Button("Скинути…", ResetAll))));
        var version = Text("Версія " + Program.Version, "Note", 13); version.VerticalAlignment = VerticalAlignment.Center;
        var site = Button("github.com/Fenderenko/SofaScreen", () => OpenSite(Program.Site), "Link"); site.ToolTip = "Сторінка програми: опис, нові версії, повідомлення про проблеми";
        var about = Line(8, version, site); about.Margin = new Thickness(4, 0, 0, 0); body.Children.Add(about);
    }

    // Only the program's own page is opened, in the default browser.
    static void OpenSite(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception e) { Log.Write("open site: {0}", e.Message); } }

    static void Run(string path) { try { if (File.Exists(path) || Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch (Exception e) { Log.Write("open: {0}", e.Message); } }

    void ResetAll()
    {
        if (MessageBox.Show(View, "Програма забуде всі телевізори та налаштування. Скасувати це не можна.", "Скинути все?", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        Disconnect(); Settings.Current = new AppSettings(); found.Clear(); searches = 0; nextSearch = DateTime.MinValue; edited = Settings.Current.NewTv; Settings.Save(); ApplyTheme(); Open("home");
    }

    // ------------------------------------------------ help

    static string HelpFor(string brand) { return BrandHelp.All.Any(b => b.Id == brand) ? brand : brand == "xiaomi" || brand == "tcl" ? "google" : "other"; }

    void HelpPage()
    {
        Head("Допомога", false);
        if (helpBrand.Length == 0) helpBrand = edited.Brand.Length > 0 ? HelpFor(edited.Brand) : "samsung";
        var b = BrandHelp.All.First(x => x.Id == helpBrand); var steps = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        for (int i = 0; i < b.Steps.Length; i++) { var g = new Grid { Margin = new Thickness(0, 6, 0, 0) }; g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) }); g.ColumnDefinitions.Add(new ColumnDefinition()); g.Children.Add(Text(i + 1 + ".")); var t = Text(b.Steps[i]); Grid.SetColumn(t, 1); g.Children.Add(t); steps.Children.Add(g); }
        body.Children.Add(Card(Text("Як підключити телевізор", "H2"), Row("Марка", "", Combo(BrandHelp.All.Select(x => Option(x.Id, x.Title)), helpBrand, v => { helpBrand = v; Rebuild(); }, 320)), steps,
            b.Note.Length > 0 ? Text(b.Note, null, 0, new Thickness(0, 12, 0, 0)) : null,
            Text("Після цього відкрийте вкладку «Телевізор»: він з'явиться у списку сам. Вводити нічого не потрібно.", null, 0, new Thickness(0, 12, 0, 0)),
            Text("Назви пунктів меню можуть трохи відрізнятися залежно від моделі та року.", "Note", 13, new Thickness(0, 12, 0, 0)),
            Buttons(Button("Перейти до пошуку", () => { nextSearch = DateTime.MinValue; Open("home"); }, "Primary"))));
        body.Children.Add(Card(Text("Де подивитися IP-адресу телевізора", "H2"), Text(b.Address, null, 0, new Thickness(0, 8, 0, 0)), Text("Адреса потрібна, лише якщо телевізор не з'явився у списку. Її вводять на вкладці «Телевізор», унизу.", "Note", 13, new Thickness(0, 8, 0, 0))));
        body.Children.Add(Text("Часті проблеми", "H2", 0, new Thickness(0, 12, 0, 10)));
        for (int i = 0; i < BrandHelp.Problems.GetLength(0); i++) body.Children.Add(More(BrandHelp.Problems[i, 0], Text(BrandHelp.Problems[i, 1], "Note")));
    }
}
