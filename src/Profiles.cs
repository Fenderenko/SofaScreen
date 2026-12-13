// Profiles: named sets of concrete quality and delay values, and short descriptions of the formats.
using System;
using System.Globalization;
using System.Linq;

// One profile. Kbit is the rate for DLNA; other ways get at most Presets.OtherKbit.
public sealed class Preset
{
    public string Id = "", Name = "", Note = "";
    public int Height = 1080, Fps = 30, Kbit = 20000, DelayMs = 2000;
}

static class Presets
{
    // Google Cast devices and browsers decode less than the player of a TV, so their rate is capped.
    public const int OtherKbit = 20000;
    public const string Auto = "auto", Tuned = "tuned", Custom = "custom";

    public static readonly Preset[] BuiltIn =
    {
        new Preset { Id = "work", Name = "Робота й презентації", Note = "Чіткий текст і мала затримка. Потрібна стабільна мережа", Height = 1080, Fps = 30, Kbit = 16000, DelayMs = 1000 },
        new Preset { Id = "games", Name = "Спорт і динамічне відео", Note = "Плавний рух і мала затримка. Найкраще з кабелем. Для ігор краще «Дублювання екрана Windows»", Height = 1080, Fps = 60, Kbit = 30000, DelayMs = 1000 },
        new Preset { Id = "films", Name = "Фільми й відео", Note = "Більший запас: показ не зупиняється, а затримка під час фільму не заважає", Height = 1080, Fps = 60, Kbit = 25000, DelayMs = 3000 },
        new Preset { Id = "best", Name = "Найкраща якість", Note = "Найменше стиснення. Для кабелю або швидкого Wi-Fi 5 ГГц", Height = 1080, Fps = 60, Kbit = 40000, DelayMs = 2000 },
        new Preset { Id = "weak", Name = "Слабка мережа або старий телевізор", Note = "Якщо з іншими профілями зображення зупиняється", Height = 720, Fps = 30, Kbit = 6000, DelayMs = 4000 },
    };

    public static Preset Find(string id) { return BuiltIn.FirstOrDefault(p => p.Id == id) ?? Settings.Current.Presets.FirstOrDefault(p => p.Id == id); }

    public static int KbitFor(TvProfile tv, int kbit) { return tv.Kind == "dlna" ? kbit : Math.Min(kbit, OtherKbit); }

    // Profile the present values of the TV come from: a profile id, Tuned, Auto or Custom.
    public static string Active(TvProfile tv)
    {
        if (tv.PresetId.Length > 0 && (tv.PresetId == Auto || Find(tv.PresetId) != null)) return tv.PresetId;
        if (tv.TunedLink.Length > 0) return Tuned;
        if (tv.Quality == "auto" && tv.Delay == "normal") return Auto;
        return Custom;
    }

    public static string Title(TvProfile tv)
    {
        string id = Active(tv); var p = Find(id);
        return p != null ? p.Name : id == Auto ? "Автоматично" : id == Tuned ? "Знайдено підбором" : "Власні значення";
    }

    public static void Apply(TvProfile tv, string id)
    {
        tv.MaxKbit = 0; tv.TunedLink = tv.TunedTvLink = "";
        if (id == Auto) { tv.Quality = "auto"; tv.Delay = "normal"; tv.PresetId = Auto; return; }
        var p = Find(id); if (p == null) return;
        tv.Quality = "custom"; tv.Height = p.Height; tv.Fps = p.Fps; tv.Kbit = KbitFor(tv, p.Kbit);
        tv.Delay = "custom"; tv.DelayMs = p.DelayMs; tv.PresetId = p.Id;
    }

    // Saves the present values of the TV as a new profile of the user.
    public static Preset Save(TvProfile tv, string name)
    {
        int h, f, k; Uncapped(tv, out h, out f, out k);
        var p = new Preset { Id = "user-" + Guid.NewGuid().ToString("N").Substring(0, 8), Name = name, Height = h, Fps = f, Kbit = k, DelayMs = tv.TargetDelayMs };
        Settings.Current.Presets.Add(p); tv.PresetId = p.Id;
        return p;
    }

    public static string Values(int height, int fps, int kbit, int delayMs)
    {
        return height + "p · " + fps + " кадрів/с · " + Math.Round(kbit / 1000.0) + " Мбіт/с · затримка " + (delayMs / 1000.0).ToString("0.0", CultureInfo.GetCultureInfo("uk-UA")) + " с";
    }

    public static string Values(TvProfile tv, Preset p) { return Values(p.Height, p.Fps, KbitFor(tv, p.Kbit), p.DelayMs); }

    public static string Values(TvProfile tv) { int h, f, k; Quality.Resolve(tv, out h, out f, out k); return Values(h, f, k, tv.TargetDelayMs); }

    // Values the TV is set to, without the cap the program learned from a slow network: that cap is kept apart in MaxKbit.
    public static void Uncapped(TvProfile tv, out int height, out int fps, out int kbit)
    {
        int cap = tv.MaxKbit; tv.MaxKbit = 0;
        try { Quality.Resolve(tv, out height, out fps, out kbit); } finally { tv.MaxKbit = cap; }
    }

    // Quality names of version 2 become their values, so that nothing changes for the TV.
    public static void Upgrade(AppSettings s)
    {
        if (s.Presets == null) s.Presets = new System.Collections.Generic.List<Preset>();
        foreach (var tv in s.Tvs.Concat(new[] { s.NewTv }))
        {
            if (tv == null || tv.Quality == "auto" || tv.Quality == "custom") continue;
            int h, f, k; Uncapped(tv, out h, out f, out k); tv.Quality = "custom"; tv.Height = h; tv.Fps = f; tv.Kbit = k;
        }
    }
}

// Short descriptions shown next to the choices of format.
static class FormatInfo
{
    public static string Variant(string id)
    {
        switch (id)
        {
            case "ts": return "Основний формат: відео H.264 у контейнері MPEG-TS, як у цифровому телебаченні. Розуміють більшість телевізорів, випущених після 2012 року.";
            case "ts-profile": return "Те саме, але із суворою позначкою профілю DLNA. Для телевізорів, які без неї відмовляються грати. До 30 кадрів/с і 20 Мбіт/с.";
            case "ts-192": return "MPEG-TS із мітками часу в кожному пакеті (192 байти). Його вимагають деякі Sony й Panasonic. До 30 кадрів/с і 20 Мбіт/с.";
            case "ts-aac": return "Як основний, але зі звуком AAC. Допомагає, коли картинка є, а звуку немає.";
            case "mkv": return "Відео H.264 у контейнері Matroska (як файли .mkv). Для телевізорів, що краще грають такі файли.";
            case "ts-720": return "Полегшений H.264: 720p, 30 кадрів/с, до 8 Мбіт/с. Для слабких телевізорів і повільного Wi-Fi.";
            case "mpeg2-hd": return "Старіший спосіб стиснення MPEG-2, 720p. Для телевізорів, що не розуміють H.264. Потребує більшого потоку за ту саму якість.";
            case "mpeg2-sd": return "MPEG-2 576p, якість DVD. Для дуже старих телевізорів.";
            case "ps-sd": return "Формат DVD-диска (MPEG-PS). Останній варіант для найстаріших програвачів.";
            case "mkv-cast": return "Matroska: найменша затримка. Офіційно Google Cast її не підтримує, але більшість пристроїв її грає.";
            case "mp4-cast": return "MP4 частинами: для пристроїв, які не відтворюють Matroska. Затримка трохи більша.";
            case "hls-cast": return "HLS: розуміє будь-який пристрій Google Cast, але затримка 6–10 секунд.";
            default: return "";
        }
    }

    public static string Length(string id)
    {
        switch (id)
        {
            case "close": return "Без розміру: телевізор читає потік, доки йде показ. Підходить більшості.";
            case "chunked": return "Потік частинами з розміром кожної частини. Його чекають телевізори Samsung.";
            case "fake": return "Програма називає дуже великий умовний розмір. Для телевізорів, що інакше не починають показ, наприклад Philips.";
            default: return "";
        }
    }

    public static string Audio(string id)
    {
        switch (id)
        {
            case "ac3": return "Dolby Digital (AC-3): звук DVD і цифрового телебачення, його розуміють майже всі телевізори. Типовий вибір.";
            case "aac": return "AAC: сучасний поширений формат. Спробуйте, якщо з AC-3 немає звуку.";
            case "mp2": return "MPEG-1 Layer II (MP2): звук ефірного телебачення DVB і DVD. Для старих телевізорів.";
            case "mp3": return "MP3: найпоширеніший музичний формат. Запасний варіант.";
            default: return "";
        }
    }

    public static string Encoder(string id)
    {
        switch (id)
        {
            case "h264_nvenc": case "h264_qsv": case "h264_amf": return "Стискає відеокарта: швидко й майже не навантажує процесор.";
            case "h264_mf": return "Вбудований у Windows: працює з більшістю відеокарт, але повільніший.";
            case "libx264": return "Стискає процесор: працює на будь-якому комп'ютері, але помітно навантажує його.";
            case "mpeg2video": return "Стискання MPEG-2 процесором для старих телевізорів.";
            default: return "";
        }
    }

    public static string Capture(string id)
    {
        switch (id)
        {
            case "gfxcapture": return "Windows Graphics Capture: сучасний спосіб, захоплює весь екран разом з іграми й відео. На Windows 10 може з'являтися жовта рамка.";
            case "ddagrab": return "Desktop Duplication: швидкий, але в деяких програмах і на ноутбуках із двома відеокартами дає чорний екран.";
            case "gdigrab": return "GDI: найсумісніший, але повільний: навантажує процесор, рух менш плавний.";
            default: return "";
        }
    }

    public static string AudioTitle(string id)
    {
        switch (id) { case "ac3": return "Dolby Digital (AC-3)"; case "aac": return "AAC"; case "mp2": return "MPEG-1 Layer II (MP2)"; case "mp3": return "MP3"; default: return id; }
    }

    public static string LengthTitle(string id)
    {
        switch (id) { case "close": return "без розміру"; case "chunked": return "частинами (для Samsung)"; case "fake": return "з умовним розміром (для Philips)"; default: return id; }
    }

    public static string CastTitle(string id)
    {
        switch (id) { case "mkv": return "Matroska"; case "mp4": return "MP4"; case "hls": return "HLS"; default: return id; }
    }
}
