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
        Head("Зображення", true); var tv = edited; var app = Settings.Current; var s = session; bool live = Live(tv);
        int h, f, k; Quality.Resolve(tv, out h, out f, out k); bool auto = tv.Quality == "auto";
        var profile = Text(Presets.Title(tv) + " · " + Presets.Values(tv), "Note", 13);
        // A changed value turns the profile into own values; the automatic choice is first written out as values.
        Action<Action> edit = change =>
        {
            bool wasAuto = tv.Quality != "custom", capped = tv.MaxKbit > 0;
            if (wasAuto) { int a, b, c; Presets.Uncapped(tv, out a, out b, out c); tv.Height = a; tv.Fps = b; tv.Kbit = c; tv.Quality = "custom"; }
            change(); tv.PresetId = ""; tv.TunedLink = ""; TvChanged(); profile.Text = Presets.Title(tv) + " · " + Presets.Values(tv);
            // The notes of automatic values and the cap row go once the values are the user's own; a slider being dragged is left alone until it is released.
            if (wasAuto || (capped && tv.MaxKbit == 0)) RebuildWhenReleased();
        };
        var quality = new List<UIElement> { Text("Якість", "H2"), auto ? (UIElement)Text("Зараз значення вибирає програма. Якщо змінити будь-яке з них, автоматичний вибір вимкнеться.", "Note", 13, new Thickness(0, 4, 0, 12)) : new Border { Height = 12 },
            Row("Профіль", profile, IconButton("", "Вибрати профіль", () => Open("profiles")), true),
            Row("Роздільність", auto ? "Автоматично: " + h + "p. Більше — чіткіше, але важче для мережі" : "Скільки рядків має зображення. 1080p найчіткіше", Combo(new[] { Option("1080", "1080p (Full HD)"), Option("720", "720p (HD)"), Option("576", "576p (як DVD)") }, h.ToString(), v => { edit(() => tv.Height = int.Parse(v)); Rebuild(); })),
            Row("Кадрів за секунду", (auto ? "Автоматично: " + f + ". " : "") + "60 кадрів/с — плавніший рух, але старі телевізори можуть не впоратися", Combo(new[] { "60", "50", "30", "25", "24" }.Select(x => Option(x, x)), f.ToString(), v => { edit(() => tv.Fps = int.Parse(v)); Rebuild(); })),
            SliderRow("Швидкість потоку", (auto ? "Автоматично: " + Math.Round(k / 1000.0) + " Мбіт/с. " : "") + "Більше: чіткіше зображення, але потрібна швидша мережа", 3, 60, 1, Math.Max(3, Math.Round(k / 1000.0)), v => v + " Мбіт/с", v => edit(() => { tv.Kbit = (int)v * 1000; tv.MaxKbit = 0; })) };
        if (tv.MaxKbit > 0) quality.Add(Row("Діє обмеження: до " + Math.Round(tv.MaxKbit / 1000.0) + " Мбіт/с", "Минулого разу мережа не встигала, і програма знизила якість", Button("Зняти обмеження", () => { tv.MaxKbit = 0; TvChanged(); Rebuild(); })));
        if (live) quality.Add(Status("Зараз на телевізорі: " + s.FormatText + (s.FormatText.Contains("MPEG-2") ? ". Формат MPEG-2 обмежує якість до 720p" : ""), true));
        body.Children.Add(Card(quality.ToArray()));

        var screens = System.Windows.Forms.Screen.AllScreens; var card = new List<UIElement> { Text("Що показувати", "H2"), new Border { Height = 12 } };
        if (screens.Length > 1) card.Add(Row("Екран", "Для всіх телевізорів", Combo(screens.Select((s, i) => Option(i.ToString(), "Екран " + (i + 1) + ", " + s.Bounds.Width + "×" + s.Bounds.Height + (s.Primary ? ", основний" : ""))), app.Screen.ToString(), v => { app.Screen = int.Parse(v); Changed(); }), true));
        card.Add(Row("Якщо форма екрана інша", "Монітор може бути ширшим або вужчим за телевізор", Combo(new[] { Option("fit", "Показати повністю, з полями"), Option("fill", "Заповнити, обрізавши краї"), Option("stretch", "Розтягнути") }, app.Fit, v => { app.Fit = v; Changed(); }), screens.Length < 2));
        card.Add(Row("Показувати курсор миші", "", Toggle(app.Cursor, v => { app.Cursor = v; Changed(); })));
        body.Children.Add(Card(card.ToArray()));

        bool dlna = tv.Kind == "dlna", cast = tv.Kind == "cast";
        var form = new List<UIElement> { Text("Формат для телевізора", "H2"), Text("Програма сама знаходить формат, який розуміє телевізор, і запам'ятовує його. Змінюйте, лише якщо зображення немає або воно з перешкодами.", "Note", 13, new Thickness(0, 4, 0, 0)) };
        if (dlna)
        {
            string run = live ? s.VariantId : "", used = run.Length > 0 ? run : tv.GoodVariant; var u = Variant.Get(used);
            string state = run.Length > 0 && u != null ? "Зараз працює: " + u.Title : u != null ? "Спрацював минулого разу: " + u.Title : "Ще не визначено: під час першого показу програма по черзі перевірить формати";
            form.Add(Row("Формат відео", About(tv.Variant == "auto" ? state : "Вибрано вручну", run.Length > 0, FormatInfo.Variant(tv.Variant != "auto" ? tv.Variant : used)),
                Combo(new[] { Option("auto", "Автоматично" + (u != null ? " — " + u.Title : "")) }.Concat(Variant.All.Select(v => Option(v.Id, v.Title))), tv.Variant, v => { tv.Variant = v; TvChanged(); Rebuild(); }, 340)));
            string runL = live ? s.LengthMode : "", usedL = runL.Length > 0 ? runL : tv.GoodLength;
            string stateL = runL.Length > 0 ? "Зараз: " + FormatInfo.LengthTitle(runL) : usedL.Length > 0 ? "Спрацювало минулого разу: " + FormatInfo.LengthTitle(usedL) : "Ще не визначено";
            form.Add(Row("Спосіб передавання (сумісність)", About(tv.Length == "auto" ? stateL : "Вибрано вручну", runL.Length > 0, FormatInfo.Length(tv.Length != "auto" ? tv.Length : usedL)),
                Combo(new[] { Option("auto", "Автоматично" + (usedL.Length > 0 ? " — " + FormatInfo.LengthTitle(usedL) : "")), Option("close", "Не вказувати"), Option("chunked", "Частинами (chunked)"), Option("fake", "Вказати умовну") }, tv.Length, v => { tv.Length = v; TvChanged(); Rebuild(); }, 340)));
            form.Add(Row("Рівномірний потік", "Повна швидкість навіть на нерухомій картинці: показ починається швидше, а повільну мережу видно одразу й програма може сама знизити якість. Вимкніть, щоб менше навантажувати мережу", Toggle(tv.SteadyRate, v => { tv.SteadyRate = v; TvChanged(); })));
            if (tv.GoodVariant.Length > 0 || tv.Confirmed) form.Add(Row("Підібрати формат заново", "Програма забуде, що спрацювало раніше, і знову перевірить формати", Button("Підібрати заново", () => { tv.GoodVariant = tv.GoodLength = ""; tv.Confirmed = false; tv.AudioCodec = "auto"; TvChanged(); Rebuild(); })));
        }
        else if (cast)
        {
            string run = live ? s.VariantId : "", used = run.Length > 0 ? run : tv.GoodVariant;
            string state = run.Length > 0 ? "Зараз працює: " + FormatInfo.CastTitle(run) : used.Length > 0 ? "Спрацював минулого разу: " + FormatInfo.CastTitle(used) : "Ще не визначено: програма почне з Matroska";
            form.Add(Row("Формат відео", About(tv.Variant == "auto" ? state : "Вибрано вручну", run.Length > 0, FormatInfo.Variant((tv.Variant != "auto" ? tv.Variant : used.Length > 0 ? used : "mkv") + "-cast")),
                Combo(new[] { Option("auto", "Автоматично" + (used.Length > 0 ? " — " + FormatInfo.CastTitle(used) : "")), Option("mkv", "Matroska"), Option("mp4", "MP4"), Option("hls", "HLS (найсумісніший, більша затримка)") }, tv.Variant, v => { tv.Variant = v; TvChanged(); Rebuild(); }, 340)));
        }
        else form.Add(About(live ? "Зараз: " + s.WayText : "", live, "Браузер телевізора сам вибирає між MP4 частинами й HLS. HLS працює майже всюди, але додає кілька секунд затримки."));
        body.Children.Add(Card(form.ToArray()));

        var enc = new List<UIElement> { Text("Стискання й захоплення екрана", "H2"), Text("Для всіх телевізорів. Змінюйте, якщо бачите чорний екран, ривки або програма каже, що комп'ютер не встигає.", "Note", 13, new Thickness(0, 4, 0, 0)) };
        string runE = live ? s.EncoderId : "", usedE = runE.Length > 0 ? runE : app.TestedEncoder;
        string stateE = runE.Length > 0 ? "Зараз стискає: " + Encoders.Title(runE) : usedE.Length > 0 ? "Перевірено на цьому комп'ютері: " + Encoders.Title(usedE) : "Під час першого показу програма перевірить, що вміє цей комп'ютер";
        enc.Add(Row("Чим стискати відео", About(app.Encoder == "auto" ? stateE : runE.Length > 0 ? stateE : "Вибрано вручну", runE.Length > 0, FormatInfo.Encoder(app.Encoder != "auto" ? app.Encoder : usedE)),
            Combo(new[] { Option("auto", "Автоматично" + (usedE.Length > 0 ? " — " + Encoders.Title(usedE) : "")) }.Concat(Encoders.All.Select(e => Option(e, Encoders.Title(e)))), app.Encoder, v => { app.Encoder = v; Changed(); Rebuild(); }, 340)));
        string runC = live ? s.CaptureId : "", usedC = runC.Length > 0 ? runC : Capture.Choose();
        string stateC = runC.Length > 0 ? "Зараз працює: " + Capture.Title(runC) : "Буде використано: " + Capture.Title(usedC);
        enc.Add(Row("Як захоплювати екран", About(app.Capture == "auto" || runC.Length > 0 ? stateC : "Вибрано вручну", runC.Length > 0, FormatInfo.Capture(app.Capture != "auto" ? app.Capture : usedC)),
            Combo(new[] { Option("auto", "Автоматично — " + Short(Capture.Title(usedC))) }.Concat(Capture.All.Select(c => Option(c, Capture.Title(c)))), app.Capture, v => { app.Capture = v; Changed(); Rebuild(); }, 340)));
        body.Children.Add(Card(enc.ToArray()));
    }

    // Title without the part in brackets, for the narrow field of a choice.
    static string Short(string title) { int i = title.IndexOf(" ("); return i > 0 ? title.Substring(0, i) : title; }

    // The settings pages show the state of a stream that runs on the TV they are about.
    bool Live(TvProfile tv) { var s = session; return s != null && s.Tv == tv && s.Phase == Phase.Playing && s.Report == null; }

    // ------------------------------------------------ sound

    void SoundPage()
    {
        Head("Звук", true); var tv = edited; var app = Settings.Current;
        int soundFirst = body.Children.Count;
        body.Children.Add(Card(Text("Де має бути звук", "H2"), Text("Для всіх телевізорів", "Note", 13, new Thickness(0, 2, 0, 4)), Choices(app.SoundMode, v => { app.SoundMode = v; Changed(); RebuildWhenReleased(); },
            "tv", "Тільки на телевізорі", "Колонки чи навушники комп'ютера стихнуть на час показу",
            "both", "На телевізорі й на комп'ютері", "Звук комп'ютера випереджатиме телевізор на час затримки",
            "none", "Без звуку", "Передавати лише зображення")));

        var devices = AudioDevices.Active(); string defaultId = ""; try { defaultId = AudioDevices.DefaultId(); } catch { }
        var current = devices.FirstOrDefault(d => d.Id == defaultId); bool missing = app.AudioDevice.Length > 0 && !devices.Any(d => d.Id == app.AudioDevice);
        body.Children.Add(Card(Text("Звідки брати звук", "H2"), new Border { Height = 12 },
            Row("Пристрій звуку комп'ютера", About(missing ? "Вибраний пристрій зараз не підключено, тому буде взято поточний пристрій Windows" : "", false, "Для всіх телевізорів. Програма передає звук, який Windows виводить на цей пристрої. Зазвичай це пристрій, на якому звук грає зараз"),
                Combo(new[] { Option("", "Поточний пристрій Windows" + (current != null ? " — " + current.Name : "")) }.Concat(devices.Select(d => Option(d.Id, d.Label))), app.AudioDevice, v => { app.AudioDevice = v; Changed(); Rebuild(); }, 340), true)));

        var s = session; bool playing = Live(tv);
        if (tv.Kind == "dlna")
        {
            string run = playing ? s.AudioCodec : "", byForm = Variant.Get(tv.GoodVariant) != null ? Variant.Get(tv.GoodVariant).Audio : "ac3", used = run.Length > 0 ? run : tv.AudioCodec != "auto" ? tv.AudioCodec : byForm;
            string state = app.SoundMode == "none" ? "Звук зараз не передається" : run.Length > 0 ? "Зараз передається: " + FormatInfo.AudioTitle(run) : "Буде: " + FormatInfo.AudioTitle(used); if (app.SoundMode == "none") run = "";
            body.Children.Add(Card(Text("Формат звуку", "H2"), new Border { Height = 12 },
                Row("Формат", About(tv.AudioCodec == "auto" || run.Length > 0 ? state : "Вибрано вручну", run.Length > 0, FormatInfo.Audio(tv.AudioCodec != "auto" ? tv.AudioCodec : used) + " Змініть, якщо картинка є, а звуку немає."),
                    Combo(new[] { Option("auto", "Автоматично — " + FormatInfo.AudioTitle(tv.AudioCodec == "auto" ? used : byForm)), Option("ac3", "Dolby Digital (AC-3)"), Option("aac", "AAC"), Option("mp2", "MPEG-1 Layer II (MP2)"), Option("mp3", "MP3") }, tv.AudioCodec, v => { tv.AudioCodec = v; TvChanged(); Rebuild(); }, 340), true)));
        }
        else body.Children.Add(Card(Text("Формат звуку", "H2"), About("AAC", playing, "Для Google Cast і браузера програма завжди передає звук у форматі AAC: його розуміють усі такі пристрої.")));

        var offset = tv.AudioOffsetMs; bool live = playing && app.SoundMode != "none";
        var check = Button("Перевірити", CheckSync); check.IsEnabled = live;
        body.Children.Add(Card(Text("Збіг звуку з картинкою", "H2"),
            Row("Перевірити на телевізорі", live ? "На екрані з'явиться квадрат, що спалахує разом із сигналом. Посуньте повзунок, щоб вони збіглися" : app.SoundMode == "none" ? "Звук зараз не передається" : "Почніть показ на цьому телевізорі, і кнопка стане доступною", check),
            SliderRow("Зсув звуку", "Звук відстає від картинки: посуньте ліворуч. Випереджає: праворуч", -600, 600, 25, offset, v => (v > 0 ? "+" : v < 0 ? "−" : "") + Math.Abs(v) + " мс", v => { tv.AudioOffsetMs = (int)v; TvChanged(); }),
            Buttons(Button("Повернути типове значення", () => { tv.AudioOffsetMs = -150; TvChanged(); Rebuild(); }))));

        // Without sound the other cards stay visible for reference but cannot be changed.
        if (app.SoundMode == "none")
        {
            for (int i = soundFirst + 1; i < body.Children.Count; i++) { var c = (UIElement)body.Children[i]; c.IsEnabled = false; c.Opacity = 0.55; }
            body.Children.Insert(soundFirst + 1, Text("Звук вимкнено вище, тому решта налаштувань звуку зараз не діє.", "Note", 13, new Thickness(4, 0, 0, 12)));
        }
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
        Head("Затримка", true); var tv = edited; var app = Settings.Current; var s = session; bool live = Live(tv);
        Func<double, string> seconds = v => v.ToString("0.0", CultureInfo.GetCultureInfo("uk-UA")) + " с";
        // Ready values, the same as the delay of the profiles for work, for most TVs and for films.
        var quick = new[] { new { Id = "low", Title = "1 с — робота" }, new { Id = "normal", Title = "2 с — звичайна" }, new { Id = "film", Title = "4 с — слабка мережа" } };
        var chips = Buttons(quick.Select(q => (UIElement)Button(q.Title, () => { tv.Delay = q.Id; tv.PresetId = ""; DelayChanged(); Rebuild(); }, tv.Delay == q.Id ? "Primary" : null)).ToArray());
        string state = live && s.DelayMs > 0 ? "Зараз на телевізорі: ≈ " + Seconds(s.DelayMs) : "";
        body.Children.Add(Card(Text("Наскільки телевізор відстає від комп'ютера", "H2"), Text("Телевізор тримає кілька секунд відео про запас. Більший запас рятує від зупинок, менший зручніший для роботи.", "Note", 0, new Thickness(0, 4, 0, 4)),
            SliderRow("Затримка", state, 0.4, 10, 0.1, tv.TargetDelayMs / 1000.0, seconds, v => { tv.Delay = "custom"; tv.DelayMs = (int)Math.Round(v * 1000); tv.PresetId = ""; DelayChanged(); }),
            chips,
            Row("Не знаєте, що вибрати?", "Програма перевірить сама, яку найменшу затримку витримує цей телевізор", IconButton("", "Підібрати", () => Open("tune")))));
        if (tv.Kind == "cast") body.Children.Add(Banner("Accent", "", Text("Google Cast сам вирішує, скільки відео тримати про запас, тому ці значення на нього майже не впливають.", "Note")));

        body.Children.Add(Card(Text("Якщо мережа збоїть", "H2"), Text("Для всіх телевізорів", "Note", 13, new Thickness(0, 2, 0, 10)),
            Row("Наздоганяти після зупинки", "Коли телевізор відстав, програма пропускає зайве, і затримка не росте", Toggle(app.AutoResync, v => { app.AutoResync = v; Changed(false); }), true),
            Row("Знижувати якість автоматично", "Коли мережа чи телевізор не встигають", Toggle(app.AutoBitrate, v => { app.AutoBitrate = v; Changed(false); }))));
        if (tv.Kind == "dlna") body.Children.Add(Card(Text("Початок показу", "H2"), new Border { Height = 4 },
            SliderRow("Запас на старті", "Скільки вже готового відео телевізор отримує одразу. Збільште, якщо показ довго не починається", 0, 3, 0.1, tv.StartBufferMs / 1000.0, seconds, v => { tv.StartBufferMs = (int)Math.Round(v * 1000); TvChanged(); })));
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
            Row("Перевіряти, чи є нова версія", "Раз на день перевіряє GitHub. Сама нічого не завантажує", Toggle(app.CheckUpdates, v => { app.CheckUpdates = v; Changed(false); }), true),
            updates));
        var looks = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 4, -8, 0) }; string lookGroup = Guid.NewGuid().ToString();
        foreach (var l in Looks) looks.Children.Add(LookChoice(l, lookGroup));
        body.Children.Add(Card(Text("Вигляд", "H2"), new Border { Height = 12 },
            Row("Тема", "Світла чи темна", Combo(new[] { Option("auto", "Як у Windows"), Option("light", "Світла"), Option("dark", "Темна") }, app.Theme, v => { app.Theme = v; ApplyTheme(); Changed(false); Rebuild(); }), true),
            Text("Оформлення", null, 0, new Thickness(0, 16, 0, 4)), looks));

        var state = Text("Перевіряю…", "Note", 13); var permit = Button("Дозволити", () => { }); permit.Visibility = Visibility.Collapsed;
        Action check = () => ThreadPool.QueueUserWorkItem(x => { bool ok = Firewall.Allows(null, app.HttpPort); View.Dispatcher.BeginInvoke(new Action(() => { state.Text = ok ? "Надано для всіх пристроїв домашньої мережі" : "Не надано для нових телевізорів. Програма спитає, коли знадобиться"; permit.Visibility = ok ? Visibility.Collapsed : Visibility.Visible; })); });
        permit.Click += (s, e) => Permit(ok => check()); check();
        var network = new List<UIElement> { Text("Мережа", "H2"), new Border { Height = 12 } };
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.Children.Add(Stack(Text("Дозвіл брандмауера Windows"), state)); Grid.SetColumn(permit, 1); g.Children.Add(permit); network.Add(g);
        if (app.AllowedViewers.Count > 0) network.Add(Row("Пристрої, яким дозволено перегляд через браузер", string.Join(", ", app.AllowedViewers), Button("Прибрати всі", () => { app.AllowedViewers.Clear(); Changed(false); Rebuild(); })));
        body.Children.Add(Card(network.ToArray()));

        var port = new TextBox { Text = app.HttpPort.ToString(), Width = 110, MaxLength = 5 };
        port.LostFocus += (s, e) => { int p; if (int.TryParse(port.Text, out p) && p >= 1024 && p <= 65000) { if (p != app.HttpPort) { app.HttpPort = p; Changed(); check(); } } else port.Text = app.HttpPort.ToString(); };
        body.Children.Add(Card(Text("Обслуговування", "H2"), new Border { Height = 12 },
            Row("Порт", "Число від 1024 до 65000. Після зміни знову знадобиться дозвіл брандмауера", port, true),
            Row("Журнал", "Технічні записи про останній показ", Line(8, Button("Відкрити журнал", () => Run(Log.FilePath)), Button("Відкрити теку", () => Run(Settings.DataDir)))),
            Row("Скинути все", "Забути телевізори й повернути початкові налаштування", Button("Скинути…", ResetAll))));
        body.Children.Add(SiteCard());
        body.Children.Add(Text("SofaScreen " + Program.Version, "Note", 13, new Thickness(4, 10, 0, 0)));
    }

    // The author and the page of the program on GitHub, as one card that opens the page.
    UIElement SiteCard()
    {
        var mark = new System.Windows.Shapes.Path { Data = System.Windows.Media.Geometry.Parse(GitHubMark), Stretch = System.Windows.Media.Stretch.Uniform, Width = 18, Height = 18 }; mark.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Text");
        var badge = new Border { Width = 40, Height = 40, CornerRadius = new CornerRadius(10), Child = mark }; badge.SetResourceReference(Border.BackgroundProperty, "Soft");
        var name = Text("Fenderenko"); name.FontWeight = FontWeights.SemiBold; name.FontSize = 15;
        var arrow = Icon("", "Muted", 14); arrow.VerticalAlignment = VerticalAlignment.Center;
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = Stack(name, Text("автор · SofaScreen на GitHub", "Note", 13)); words.Margin = new Thickness(14, 0, 12, 0); words.VerticalAlignment = VerticalAlignment.Center;
        g.Children.Add(badge); Grid.SetColumn(words, 1); g.Children.Add(words); Grid.SetColumn(arrow, 2); g.Children.Add(arrow);
        var b = new Button { Style = Res("LinkCard"), Content = g, ToolTip = Program.Site.Replace("https://", "") + ": опис, нові версії, повідомлення про проблеми" };
        b.Click += (s, e) => OpenSite(Program.Site); System.Windows.Automation.AutomationProperties.SetName(b, "Fenderenko: SofaScreen на GitHub");
        return b;
    }

    const string GitHubMark = "M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82.72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27.68 0 1.36.09 2 .27 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95.29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.013 8.013 0 0 0 16 8c0-4.42-3.58-8-8-8z";

    // One colour scheme to choose: three colour samples of the current theme side, its name and a note.
    UIElement LookChoice(string[] look, string group)
    {
        bool light = Settings.Current.Theme == "light" || (Settings.Current.Theme != "dark" && SystemIsLight());
        var c = look[light ? 3 : 4].Split(' '); Func<string, System.Windows.Media.Brush> brush = x => new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(x));
        // Background, card and accent, drawn as a small window.
        var sample = new Border { Height = 46, CornerRadius = new CornerRadius(8), Background = brush(c[0]), BorderBrush = brush(c[2]), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 10) };
        var inner = new Grid { Margin = new Thickness(8) }; inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) }); inner.ColumnDefinitions.Add(new ColumnDefinition());
        inner.Children.Add(new Border { Background = brush(c[9]), CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 6, 0) });
        var card = new Border { Background = brush(c[1]), CornerRadius = new CornerRadius(4), BorderBrush = brush(c[2]), BorderThickness = new Thickness(1) }; Grid.SetColumn(card, 1);
        card.Child = new Border { Background = brush(c[6]), CornerRadius = new CornerRadius(3), Width = 30, Height = 10, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(6, 0, 0, 0) };
        inner.Children.Add(card); sample.Child = inner;
        var title = Text(look[1]); title.FontWeight = FontWeights.SemiBold;
        var b = new RadioButton { Style = Res("Look"), GroupName = group, IsChecked = (Settings.Current.Look == look[0]) || (look == Looks[0] && !Looks.Any(l => l[0] == Settings.Current.Look)), Content = Stack(sample, title, Text(look[2], "Note", 12.5)), Margin = new Thickness(0, 0, 8, 0) };
        System.Windows.Automation.AutomationProperties.SetName(b, "Оформлення: " + look[1]);
        string id = look[0]; b.Checked += (s, e) => { Settings.Current.Look = id; ApplyTheme(); Changed(false); };
        return b;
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

    UIElement Term(string name, string text)
    {
        var g = new Grid { Margin = new Thickness(0, 10, 0, 0) }; g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        var n = Text(name); n.FontWeight = FontWeights.SemiBold; n.Margin = new Thickness(0, 0, 12, 0); var t = Text(text, "Note", 13); Grid.SetColumn(t, 1); g.Children.Add(n); g.Children.Add(t); return g;
    }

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
        body.Children.Add(Card(Text("Формати відео й звуку", "H2"), Text("Програма вибирає їх сама й показує вибір на сторінках «Зображення» і «Звук». Ось що означають назви.", "Note", 13, new Thickness(0, 4, 0, 6)),
            Term("H.264 (AVC)", "Основний стиск відео. Його розуміють майже всі телевізори від 2012 року й усі пристрої Google Cast."),
            Term("MPEG-2", "Старіший стиск відео, як на DVD. Потрібен лише дуже старим телевізорам і за ту саму якість потребує більшого потоку."),
            Term("MPEG-TS", "Обгортка потоку, як у цифровому телебаченні. Найнадійніша для показу наживо."),
            Term("Matroska (MKV)", "Обгортка, як у файлах .mkv. Деякі телевізори й Google Cast грають її краще."),
            Term("MP4", "Обгортка, як у файлах .mp4. Для Google Cast і браузерів передається частинами, щоб показ ішов наживо."),
            Term("HLS", "Показ короткими шматками по кілька секунд. Працює майже всюди, але затримка 6–10 секунд."),
            Term("MPEG-PS", "Обгортка DVD-дисків. Останній варіант для найстаріших програвачів."),
            Term("Dolby Digital (AC-3)", "Стандартний звук телевізорів. Типовий вибір для DLNA."),
            Term("AAC", "Сучасний звук. Для Google Cast і браузерів, а також для телевізорів, які не грають AC-3."),
            Term("MPEG Layer II, MP3", "Старіші формати звуку для старих телевізорів.")));
        body.Children.Add(Text("Часті проблеми", "H2", 0, new Thickness(0, 12, 0, 10)));
        for (int i = 0; i < BrandHelp.Problems.GetLength(0); i++) body.Children.Add(More(BrandHelp.Problems[i, 0], Text(BrandHelp.Problems[i, 1], "Note")));
    }
}
