// Page that tests a TV and offers the values found for it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

sealed partial class MainWindow
{
    // The test runs on a copy, so that the settings of the TV stay as they were until the user accepts the result.
    TuneReport tune; TvProfile tuneOwner, tuneCopy; SessionResult tuneFailure;
    string tuneKey = ""; int tuneRowsShown; TextBlock tuneStage, tunePercent; ProgressBar tuneBar; StackPanel tuneRows;

    bool Tuning { get { return session != null && session.Report != null; } }

    void StartTune(TvProfile tv)
    {
        if (preparing) return;
        tuneOwner = tv; tuneCopy = tv.Copy(); tune = new TuneReport(); tuneFailure = null;
        Connect(tuneCopy); Open("tune");
    }

    void TuneFinished(LiveSession s, SessionResult r)
    {
        if (r.Message != null) tuneFailure = r; else if (s.Report.Result != null) Settings.Store(s.Report.Result); else tune = null;
        tuneKey = ""; if (!View.IsVisible && next == null) Reveal();
    }

    void RefreshTune()
    {
        var s = session; string key = preparing + "|" + (s == null ? "" : (s.Report != null) + s.Phase.ToString() + s.Viewer + s.PageUrl) + "|" + (tune != null && tune.Result != null) + (tuneFailure != null);
        if (key != tuneKey) { tuneKey = key; Rebuild(); tuneKey = key; }
        if (tune == null || tuneStage == null) return;
        tuneStage.Text = tune.Stage; tuneBar.Value = tune.Percent; tunePercent.Text = tune.Percent + "%";
        var rows = tune.Rows; for (; tuneRowsShown < rows.Length; tuneRowsShown++) tuneRows.Children.Add(TuneLine(rows[tuneRowsShown]));
    }

    UIElement TuneLine(TuneRow r)
    {
        var g = new Grid { Margin = new Thickness(0, 10, 0, 0) }; g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) }); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        var name = Text(r.Text); var result = Text(r.Result, "Note"); name.Margin = new Thickness(0, 0, 12, 0); Grid.SetColumn(name, 1); Grid.SetColumn(result, 2);
        g.Children.Add(Icon(r.Good ? "" : "", r.Good ? "Good" : "Bad", 15)); g.Children.Add(name); g.Children.Add(result); return g;
    }

    void TunePage()
    {
        tuneStage = tunePercent = null; tuneBar = null; tuneRows = null; tuneRowsShown = 0;
        bool running = Tuning || (preparing && tune != null && tune.Result == null && tuneFailure == null); Head("Підбір налаштувань", !running);
        if (running) { TuneRunning(session); return; }
        if (tune != null && tuneOwner == edited && tuneFailure != null)
            body.Children.Add(Banner("Bad", "", Text(tuneFailure.Message, "H2"), tuneFailure.Help == "power" ? Text("Імовірно, програвач телевізора завис. Вийміть вилку з розетки на хвилину, потім увімкніть телевізор і спробуйте знову.", "Note") : null, Buttons(Button("Закрити", () => { tune = null; tuneFailure = null; Rebuild(); }))));
        if (tune != null && tuneOwner == edited && tune.Result != null) TuneDone(tune.Result);
        else TuneIntro();
        TuneHistory();
    }

    static string Describe(TvProfile tv)
    {
        int h, f, k; Quality.Resolve(tv, out h, out f, out k); return h + "p, " + f + " кадрів/с, " + Math.Round(k / 1000.0) + " Мбіт/с, затримка " + Seconds(tv.TargetDelayMs);
    }

    void TuneIntro()
    {
        var tv = edited;
        if (tv == Settings.Current.NewTv) { body.Children.Add(Card(Text("Виберіть телевізор", "H2"), Text("Підбір робиться окремо для кожного телевізора. Виберіть його у списку вгорі або знайдіть у мережі.", "Note", 0, new Thickness(0, 6, 0, 0)), Buttons(Button("Знайти телевізор", () => Open("home"), "Primary")))); return; }
        body.Children.Add(Card(Text("Знайти найкращі значення для «" + tv.Label + "»", "H2"),
            Text("Програма перевірить мережу, знайде найвищу якість, яку телевізор показує без зупинок, а потім скорочуватиме затримку, доки він устигає. Це триває 2–5 хвилин.", "Note", 0, new Thickness(0, 6, 0, 0)),
            Text("На цей час екран і звук комп'ютера будуть на телевізорі. Зупинки й ривки під час перевірки нормальні: так програма шукає межу.", "Note", 0, new Thickness(0, 8, 0, 0)),
            TvLinkRow(tv), Row("Зараз", Describe(tv), new Border()), Buttons(Button("Почати підбір", () => StartTune(tv), "Primary"))));
    }

    // The PC cannot see how the TV reaches the router, so the user says it. Values tested for the new answer are taken at once.
    UIElement TvLinkRow(TvProfile tv)
    {
        return Row("Як телевізор підключено до роутера", "Для кабелю й Wi-Fi підходять різні значення, тому результати зберігаються окремо", Combo(new[] { Option("кабель", "Кабелем"), Option("Wi-Fi", "Через Wi-Fi"), Option("", "Не знаю") }, tv.TvLink, v =>
        {
            tv.TvLink = v; string link = NetworkCheck.LinkTo(tv.Address);
            var r = Settings.Current.Results.FirstOrDefault(x => x.TvId == tv.Id && x.Link == link && x.TvLink == v); if (r != null) r.ApplyTo(tv);
            TvChanged(r != null); Rebuild();
        }, 200));
    }

    void TuneRunning(LiveSession s)
    {
        if (s != null) { var ask = ViewerBanner(s); if (ask != null) body.Children.Add(ask); }
        if (s != null && s.Phase == Phase.WaitingViewer && s.PageUrl.Length > 0 && s.Viewer.Length == 0)
        {
            var url = Text(s.PageUrl.Replace("http://", ""), null, 32, new Thickness(0, 8, 0, 0)); url.FontWeight = FontWeights.SemiBold; url.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            body.Children.Add(Card(Text("Відкрийте цю адресу в браузері телевізора", "H2"), url, Text("Після цього підбір почнеться сам.", "Note", 0, new Thickness(0, 8, 0, 0))));
        }
        tuneStage = Text("Готуюся", "H2"); tunePercent = Text("", "Note"); DockPanel.SetDock(tunePercent, Dock.Right); var head = new DockPanel(); head.Children.Add(tunePercent); head.Children.Add(tuneStage);
        tuneBar = new ProgressBar { Maximum = 100, Margin = new Thickness(0, 14, 0, 6) }; tuneRows = new StackPanel();
        Button trouble = null; trouble = Button("Бачу збій на телевізорі", () => { if (tune != null) tune.Complaint = true; });
        body.Children.Add(Card(head, tuneBar, tuneRows, Buttons(s != null && s.Phase == Phase.Playing ? trouble : null, Button("Зупинити підбір", Disconnect))));
        body.Children.Add(Text("Дивіться на телевізор. Чорний екран, «сипання» або пропуск кадрів програма сама не завжди помічає: натисніть «Бачу збій на телевізорі», і вона перейде до легшого варіанта.", "Note", 13, new Thickness(4, 4, 0, 0)));
    }

    void TuneDone(TuneResult r)
    {
        var tv = tuneOwner; tuneRows = new StackPanel(); foreach (var row in tune.Rows) tuneRows.Children.Add(TuneLine(row));
        var best = Text(r.QualityText, null, 20, new Thickness(0, 10, 0, 0)); best.FontWeight = FontWeights.SemiBold; var delay = Text("Затримка " + Seconds(r.DelayMs), null, 20, new Thickness(0, 2, 0, 0)); delay.FontWeight = FontWeights.SemiBold;
        string note = !r.Steady ? "Зупинки траплялися навіть на найлегших значеннях. Підключіть телевізор і комп'ютер кабелем або перейдіть на Wi-Fi 5 ГГц і повторіть підбір."
            : r.DelayTested ? "З цими значеннями показ ішов без зупинок." : "Якість перевірено. Найкоротшу затримку виміряти не вдалося, тому її вибрано із запасом за станом мережі.";
        if (r.PcSlow) note += " Частина збоїв ішла від комп'ютера: він не встигав стискати відео (" + r.Encoder + "). Закрийте важкі програми або виберіть інше стискання в «Зображення» → «Стискання й захоплення екрана» й повторіть підбір.";
        Action accept = () => { r.ApplyTo(tv); Keep(tv); Settings.Save(); tune = null; };
        body.Children.Add(Card(Text(r.Steady ? "Знайдено для «" + tv.Label + "»" : "Стабільних значень не знайдено", "H2"), best, delay, Text(note, "Note", 0, new Thickness(0, 8, 0, 0)), Text("Досі було: " + Describe(tv) + ".", "Note", 13, new Thickness(0, 6, 0, 0)), Text("Підключення: " + r.LinkText + ". Стискання: " + r.Encoder + ".", "Note", 13, new Thickness(0, 2, 0, 0)),
            Buttons(Button("Зберегти й показати екран", () => { accept(); Connect(tv); }, "Primary"), Button("Лише зберегти", () => { accept(); Rebuild(); }), Button("Залишити як було", () => { tune = null; Rebuild(); }))));
        body.Children.Add(More("Що саме перевірено", tuneRows));
    }

    void TuneHistory()
    {
        var list = Settings.Current.Results.OrderByDescending(r => r.TvId == edited.Id).ToList(); if (list.Count == 0) return;
        var items = new List<UIElement> { Text("Результати за підключенням", "H2"), Text("Для кабелю й Wi-Fi підходять різні значення. Програма сама бере збережені значення, що відповідають підключенню комп'ютера. Якщо змінилося підключення телевізора, виберіть його у «Підборі», і програма візьме значення для нього.", "Note", 13, new Thickness(0, 4, 0, 0)) };
        foreach (var x in list)
        {
            var r = x; var tv = Settings.Find(r.TvId); bool used = tv != null && tv.TunedLink == r.Link && tv.TunedTvLink == r.TvLink && tv.Quality == "custom" && tv.Height == r.Height && tv.Fps == r.Fps && tv.Kbit == r.Kbit && tv.Delay == "custom" && tv.DelayMs == r.DelayMs;
            var use = Button(used ? "Використовується" : "Використати", () => { r.ApplyTo(tv); edited = tv; TvChanged(); Rebuild(); }); use.IsEnabled = !used && tv != null;
            items.Add(Row(r.TvName + ", " + r.Way + ", " + r.LinkText, r.QualityText + ", затримка " + Seconds(r.DelayMs) + (r.Steady ? "" : " (були зупинки)") + "\n" + r.When + (r.Encoder.Length > 0 ? ". Стискання: " + r.Encoder : "") + (r.PcSlow ? ", не встигав" : "") + ". Мережа: " + r.Network, use));
        }
        body.Children.Add(Card(items.ToArray()));
    }
}
