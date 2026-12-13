// Profiles page: ready sets of quality and delay, values found by tuning, and profiles saved by the user.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

sealed partial class MainWindow
{
    void ProfilesPage()
    {
        Head("Профілі", true); var tv = edited; string active = Presets.Active(tv), group = Guid.NewGuid().ToString();
        body.Children.Add(Text("Профіль — це готовий набір значень: роздільність, кадри за секунду, потік і затримка. Виберіть його під те, що показуєте. Окреме значення можна змінити на сторінках «Зображення» й «Затримка», тоді профіль стане власним.", "Note", 0, new Thickness(0, -6, 0, 14)));

        var ready = new List<UIElement> { Text("Готові профілі", "H2") };
        var auto = tv.Copy(); auto.Quality = "auto"; auto.Delay = "normal"; auto.MaxKbit = 0;
        ready.Add(PresetTile(group, "Автоматично", Presets.Values(auto), "Програма підбирає якість під можливості телевізора", active == Presets.Auto, () => Pick(tv, Presets.Auto), null));
        foreach (var p in Presets.BuiltIn) { var id = p.Id; ready.Add(PresetTile(group, p.Name, Presets.Values(tv, p), p.Note, active == id, () => Pick(tv, id), null)); }
        if (tv.MaxKbit > 0) ready.Add(Row("Діє обмеження: до " + Math.Round(tv.MaxKbit / 1000.0) + " Мбіт/с", "Минулого разу мережа не встигала, і програма знизила потік для будь-якого профілю", Button("Зняти обмеження", () => { tv.MaxKbit = 0; TvChanged(); Rebuild(); })));
        if (tv.Kind != "dlna") ready.Add(Text("Для Google Cast і браузера потік обмежено " + Presets.OtherKbit / 1000 + " Мбіт/с: їхні програвачі слабші за вбудований програвач телевізора.", "Note", 13, new Thickness(0, 10, 0, 0)));
        body.Children.Add(Card(ready.ToArray()));

        if (tv != Settings.Current.NewTv)
        {
            var results = Settings.Current.Results.Where(r => r.TvId == tv.Id).ToList();
            var tuned = new List<UIElement> { Text((results.Count > 0 ? "Знайдено підбором для «" : "Підбір для «") + tv.Label + "»", "H2") };
            string link = tv.Address.Length > 0 ? NetworkCheck.LinkTo(tv.Address) : "";
            foreach (var x in results)
            {
                var r = x; bool used = active == Presets.Tuned && tv.TunedLink == r.Link && tv.TunedTvLink == r.TvLink && tv.Height == r.Height && tv.Fps == r.Fps && tv.Kbit == r.Kbit && tv.DelayMs == r.DelayMs;
                // On start the program takes the result of the present connection, so a result of another connection is only stored.
                string other = link.Length > 0 && r.Link != link ? ". Діє, коли комп'ютер підключено через " + (r.Link == "кабель" ? "кабель" : "Wi-Fi") + "; зараз — " + link : "";
                tuned.Add(PresetTile(group, "Підключення: " + r.LinkText, Presets.Values(r.Height, r.Fps, r.Kbit, r.DelayMs), r.When + (r.Steady ? "" : ". Траплялися зупинки") + other, used, () => { r.ApplyTo(tv); TvChanged(); Rebuild(); }, null));
            }
            tuned.Add(Row(results.Count > 0 ? "Підібрати ще раз" : "Знайти найкращі значення саме для цього телевізора", "Програма перевірить мережу й телевізор. Це триває 2–5 хвилин", IconButton("", "Підібрати", () => Open("tune"))));
            body.Children.Add(Card(tuned.ToArray()));
        }

        var own = new List<UIElement> { Text("Ваші профілі", "H2") };
        foreach (var x in Settings.Current.Presets) { var p = x; own.Add(PresetTile(group, p.Name, Presets.Values(tv, p), "", active == p.Id, () => Pick(tv, p.Id), () => DeletePreset(p))); }
        bool lostTuned = active == Presets.Tuned && !Settings.Current.Results.Any(r => r.TvId == tv.Id && tv.TunedLink == r.Link && tv.TunedTvLink == r.TvLink && tv.Height == r.Height && tv.Fps == r.Fps && tv.Kbit == r.Kbit && tv.DelayMs == r.DelayMs);
        if (active == Presets.Custom || lostTuned) own.Add(PresetTile(group, "Власні значення (не збережені)", Presets.Values(tv), "Змінено вручну. Збережіть їх як профіль, щоб швидко повертатися до них", true, () => { }, null));
        if (own.Count == 1) own.Add(Text("Тут з'являться набори значень, які ви збережете.", "Note", 13, new Thickness(0, 6, 0, 0)));
        var name = new TextBox { Width = 260, MaxLength = 40 }; System.Windows.Automation.AutomationProperties.SetName(name, "Назва профілю");
        Action save = () =>
        {
            string n = name.Text.Trim(); if (n.Length == 0) n = "Мій профіль " + (Settings.Current.Presets.Count + 1);
            Presets.Save(tv, n); TvChanged(false); Rebuild();
        };
        name.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) save(); };
        name.ToolTip = "Назва, наприклад «Вітальня»";
        own.Add(Row("Зберегти поточні значення як профіль", "Назва, наприклад «Вітальня». Значення: " + Presets.Values(tv), Line(8, name, IconButton("", "Зберегти", save))));
        body.Children.Add(Card(own.ToArray()));
    }

    // One profile to choose: its name, its values for this TV and a note. Remove is given for profiles of the user.
    UIElement PresetTile(string group, string title, string values, string note, bool active, Action pick, Action remove)
    {
        var v = Text(values, null, 13.5, new Thickness(0, 2, 0, 0)); v.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        var head = Text(title); head.FontWeight = FontWeights.SemiBold;
        var b = new RadioButton { Style = Res("Choice"), GroupName = group, IsChecked = active, Content = Stack(head, v, note.Length > 0 ? Text(note, "Note", 13) : null) };
        System.Windows.Automation.AutomationProperties.SetName(b, title);
        b.Checked += (s, e) => pick();
        if (remove == null) return b;
        var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var x = IconButton("", "Видалити", remove, "Link"); x.VerticalAlignment = VerticalAlignment.Center; x.Margin = new Thickness(8, 8, 0, 0); System.Windows.Automation.AutomationProperties.SetName(x, "Видалити профіль " + title);
        g.Children.Add(b); Grid.SetColumn(x, 1); g.Children.Add(x); return g;
    }

    void Pick(TvProfile tv, string id) { Presets.Apply(tv, id); TvChanged(); Rebuild(); }

    // The values stay with the TVs that use the profile; only the name goes.
    void DeletePreset(Preset p)
    {
        Settings.Current.Presets.Remove(p);
        foreach (var tv in Settings.Current.Tvs.Concat(new[] { Settings.Current.NewTv })) if (tv.PresetId == p.Id) tv.PresetId = "";
        Changed(false); Rebuild();
    }

    // Profile switch on the panel of a running stream: the new values need a restart, which follows at once.
    FrameworkElement QuickProfile(LiveSession s)
    {
        var tv = s.Tv; string active = Presets.Active(tv);
        var options = new List<KeyValuePair<string, string>> { Option(Presets.Auto, "Автоматично") };
        options.AddRange(Presets.BuiltIn.Select(p => Option(p.Id, p.Name)));
        options.AddRange(Settings.Current.Presets.Select(p => Option(p.Id, p.Name)));
        if (active == Presets.Tuned) options.Insert(0, Option(Presets.Tuned, "Знайдено підбором"));
        if (active == Presets.Custom) options.Insert(0, Option(Presets.Custom, "Власні значення"));
        // Arrow keys change a closed list item by item, and each change would restart the stream;
        // so the choice counts only when the list closes, and a change on a closed list is undone.
        ComboBox combo = null; string pending = null; bool undoing = false;
        combo = Combo(options, active, id =>
        {
            if (undoing) return;
            if (combo.IsDropDownOpen) { pending = id; return; }
            undoing = true; combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == Presets.Active(tv)); undoing = false;
        }, 250);
        combo.DropDownClosed += (s2, e) =>
        {
            string id = pending; pending = null;
            if (id == null || id == Presets.Tuned || id == Presets.Custom || id == Presets.Active(tv)) return;
            if (Presets.Active(tv) == Presets.Custom && MessageBox.Show(View, "Зараз діють власні значення, які не збережено як профіль. Після зміни профілю вони зникнуть. Зберегти їх можна на сторінці «Профілі».", "Замінити власні значення?", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            { undoing = true; combo.SelectedItem = combo.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == Presets.Active(tv)); undoing = false; return; }
            Presets.Apply(tv, id); Keep(tv); Connect(tv);
        };
        return combo;
    }
}
