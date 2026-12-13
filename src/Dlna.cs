// DLNA side: brands, stream variants, the order to try them in, and control of the TV's renderer.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security;
using System.Text.RegularExpressions;

static class Brands
{
    static readonly string[,] Words =
    {
        { "samsung", "samsung|sec_hhp|tizen" }, { "lg", @"\blg\b|lge|webos|netcast" }, { "sony", "sony|bravia|kdl-|xbr|^kd-" }, { "panasonic", "panasonic|viera" }, { "philips", "philips|tp ?vision|nettv" },
        { "toshiba", "toshiba|regza" }, { "sharp", "sharp|aquos" }, { "hisense", "hisense|vidaa" }, { "tcl", @"\btcl\b|thomson" }, { "xiaomi", "xiaomi|mi ?tv|mibox" }, { "google", "chromecast|google" }, { "kodi", "kodi|xbmc" }, { "vlc", "vlc" }
    };

    public static string Detect(string text)
    {
        for (int i = 0; i < Words.GetLength(0); i++) if (Regex.IsMatch(text, Words[i, 1], RegexOptions.IgnoreCase)) return Words[i, 0];
        return "";
    }

    public static string Title(string id)
    {
        switch (id)
        {
            case "lg": return "LG"; case "tcl": return "TCL"; case "vlc": return "VLC"; case "": return "";
            default: return char.ToUpper(id[0]) + id.Substring(1);
        }
    }
}

// One form in which the picture and sound can be offered to a TV.
sealed class Variant
{
    public string Id, Title, Container = "ts", Video = "h264", Audio = "ac3", Mime = "video/mpeg", Profile = "";
    public int MaxHeight = 1080, MaxFps = 60, MaxKbit = 60000;
    public bool Stamped;

    // Types accepted in the order of compatibility. The program starts with the one its brand usually takes.
    public static readonly Variant[] All =
    {
        new Variant { Id = "ts", Title = "H.264 у MPEG-TS" },
        new Variant { Id = "ts-profile", Title = "H.264 у MPEG-TS, суворий профіль DLNA", Profile = "AVC_TS_HD_{0}_AC3_ISO", MaxKbit = 20000, MaxFps = 30 },
        new Variant { Id = "ts-192", Title = "H.264 у MPEG-TS з мітками часу (192 байти)", Mime = "video/vnd.dlna.mpeg-tts", Profile = "AVC_TS_HD_{0}_AC3_T", MaxKbit = 20000, MaxFps = 30, Stamped = true },
        new Variant { Id = "ts-aac", Title = "H.264 у MPEG-TS зі звуком AAC", Audio = "aac" },
        new Variant { Id = "mkv", Title = "H.264 у Matroska", Container = "mkv", Mime = "video/x-matroska" },
        new Variant { Id = "ts-720", Title = "H.264 720p для слабких телевізорів", MaxHeight = 720, MaxFps = 30, MaxKbit = 8000 },
        new Variant { Id = "mpeg2-hd", Title = "MPEG-2 720p", Video = "mpeg2", Profile = "MPEG_TS_HD_NA_ISO", MaxHeight = 720, MaxFps = 30, MaxKbit = 17000 },
        new Variant { Id = "mpeg2-sd", Title = "MPEG-2 576p для дуже старих телевізорів", Video = "mpeg2", Profile = "MPEG_TS_SD_EU_ISO", MaxHeight = 576, MaxFps = 25, MaxKbit = 8000 },
        new Variant { Id = "ps-sd", Title = "MPEG-2 у форматі DVD", Container = "ps", Video = "mpeg2", Profile = "MPEG_PS_PAL", MaxHeight = 576, MaxFps = 25, MaxKbit = 7500 },
    };

    public static Variant Get(string id) { return All.FirstOrDefault(v => v.Id == id); }

    public string Features(int fps)
    {
        string pn = Profile.Length == 0 ? "" : "DLNA.ORG_PN=" + string.Format(Profile, fps == 24 || fps == 25 || fps == 50 ? (fps == 24 ? 24 : 50) : 60) + ";";
        return pn + "DLNA.ORG_OP=00;DLNA.ORG_CI=1;DLNA.ORG_FLAGS=01700000000000000000000000000000";
    }
}

sealed class Attempt
{
    public Variant Form; public string Length;
    public override string ToString() { return Form.Id + "/" + Length; }

    // Starting order by brand, from the renderer profiles of Universal Media Server, Jellyfin and minidlna; what worked before comes first.
    public static List<Attempt> Plan(TvProfile tv)
    {
        string first;
        switch (tv.Brand)
        {
            case "samsung": first = "ts/chunked ts/close ts-profile/chunked ts/fake ts-192/chunked"; break;
            case "philips": first = "ts/fake ts/close mkv/fake ts-192/fake mpeg2-hd/fake"; break;
            case "panasonic": first = "ts/close ts-192/close ts-profile/close mkv/close"; break;
            case "sharp": first = "mkv/close ts/close ps-sd/close"; break;
            case "toshiba": first = "ts/close ts-192/close mpeg2-hd/close mpeg2-sd/close"; break;
            default: first = "ts/close ts-profile/close ts-192/close ts/chunked"; break;
        }
        var ids = (first + " ts/close ts/chunked ts-profile/close ts-192/close ts-aac/close mkv/close ts-720/close mpeg2-hd/close mpeg2-sd/close ps-sd/close ts-720/fake").Split(' ').ToList();
        if (tv.GoodVariant.Length > 0) ids.Insert(0, tv.GoodVariant + "/" + (tv.GoodLength.Length > 0 ? tv.GoodLength : "close"));
        if (tv.Variant != "auto") ids = ids.Where(i => i.StartsWith(tv.Variant + "/")).Concat(new[] { tv.Variant + "/close", tv.Variant + "/chunked", tv.Variant + "/fake" }).ToList();
        else if (tv.VideoCodec != "auto") ids = ids.Where(i => Variant.Get(i.Split('/')[0]).Video == tv.VideoCodec).ToList();
        if (tv.Length != "auto") ids = ids.Select(i => i.Split('/')[0] + "/" + tv.Length).ToList();
        return ids.Distinct().Select(i => new Attempt { Form = Variant.Get(i.Split('/')[0]), Length = i.Split('/')[1] }).Where(a => a.Form != null).ToList();
    }

    // Applies the limits of the variant to what the user asked for.
    public StreamFormat Format(TvProfile tv)
    {
        int height, fps, kbit; Quality.Resolve(tv, out height, out fps, out kbit);
        height = Math.Min(height, Form.MaxHeight); if (Form.Video == "mpeg2" && Form.MaxHeight == 576) height = 576;
        fps = Math.Min(fps, Form.MaxFps); if (Form.MaxHeight == 576) fps = 25;
        return new StreamFormat
        {
            Container = Form.Container, Video = Form.Video, Audio = tv.AudioCodec != "auto" ? tv.AudioCodec : Form.Audio, Height = height, Fps = fps, Kbit = Math.Min(kbit, Form.MaxKbit),
            AudioOffsetMs = tv.AudioOffsetMs, Steady = tv.SteadyRate
        };
    }
}

static class Quality
{
    public static void Resolve(TvProfile tv, out int height, out int fps, out int kbit)
    {
        bool cast = tv.Kind != "dlna";
        // HEVC in the list of accepted types means a TV of about 2015 or later, which also decodes 1080p at 60 frames.
        bool modern = cast ? !Regex.IsMatch(tv.Model, "^Chromecast$", RegexOptions.IgnoreCase) : tv.Hevc;
        height = 1080; fps = modern ? 60 : 30; kbit = cast ? 12000 : 20000;
        switch (tv.Quality)
        {
            case "smooth": fps = 60; kbit = cast ? 14000 : 20000; break;
            case "best": fps = 60; kbit = cast ? 20000 : 40000; break;
            case "weak": height = 720; fps = 30; kbit = cast ? 5000 : 8000; break;
            case "custom": if (tv.Height > 0) height = tv.Height; if (tv.Fps > 0) fps = tv.Fps; if (tv.Kbit > 0) kbit = tv.Kbit; break;
        }
        if (tv.MaxKbit > 0) kbit = Math.Min(kbit, tv.MaxKbit);
    }
}

sealed class SoapException : IOException { public int Code; public SoapException(string text, int code) : base(text) { Code = code; } }

sealed class Renderer
{
    const string Transport = "urn:schemas-upnp-org:service:AVTransport:1";
    readonly string control;
    public Renderer(string controlUrl) { control = controlUrl; }

    static string Call(string url, string service, string action, string arguments, int timeoutMs)
    {
        string body = "<?xml version=\"1.0\" encoding=\"utf-8\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body><u:" +
            action + " xmlns:u=\"" + service + "\">" + arguments + "</u:" + action + "></s:Body></s:Envelope>";
        string reply = Net.Http(url, "POST", "Content-Type: text/xml; charset=\"utf-8\"\r\nSOAPACTION: \"" + service + "#" + action + "\"\r\n", body, timeoutMs, "Envelope>");
        if (Regex.IsMatch(reply, @"^HTTP/1\.\d 200")) return reply;
        int code; int.TryParse(Net.Between(reply, "<errorCode>(.*?)</"), out code); string text = Net.Between(reply, "<errorDescription>(.*?)</");
        throw new SoapException(action + ": " + (code != 0 ? code + " " + text : reply.Split('\r')[0]), code);
    }

    string Call(string action, string arguments, int timeoutMs = 8000) { return Call(control, Transport, action, "<InstanceID>0</InstanceID>" + arguments, timeoutMs); }

    // Types the device claims to accept; "" when it does not say.
    public static string Sink(TvProfile tv)
    {
        if (tv.ConnectionUrl.Length == 0) return "";
        try { return Net.Between(Call(tv.ConnectionUrl, "urn:schemas-upnp-org:service:ConnectionManager:1", "GetProtocolInfo", "", 4000), "<Sink[^>]*>(.*?)</Sink>"); } catch { return ""; }
    }

    public string State() { return Net.Between(Call("GetTransportInfo", "", 4000), "<CurrentTransportState>(.*?)<"); }

    // Playback position as the TV writes it, and in seconds when it is a plausible time.
    public string Position(out double seconds)
    {
        string text = Net.Between(Call("GetPositionInfo", "", 4000), "<RelTime>(.*?)<"); seconds = -1;
        var m = Regex.Match(text, @"^(\d+):(\d\d):(\d\d)(?:\.(\d+))?$");
        if (m.Success) seconds = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + int.Parse(m.Groups[3].Value) + (m.Groups[4].Success ? double.Parse("0." + m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) : 0);
        return text;
    }

    public void Stop() { Call("Stop", "", 4000); }

    public void Play(string url, string mime, string features)
    {
        string didl = "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
            "<item id=\"1\" parentID=\"0\" restricted=\"1\"><dc:title>" + SecurityElement.Escape(Environment.MachineName) + "</dc:title><upnp:class>object.item.videoItem</upnp:class><res protocolInfo=\"http-get:*:" + mime + ":" + features + "\">" + url + "</res></item></DIDL-Lite>";
        try { Stop(); } catch (IOException) { }
        Func<string, string> set = data => Call("SetAVTransportURI", "<CurrentURI>" + url + "</CurrentURI><CurrentURIMetaData>" + data + "</CurrentURIMetaData>");
        try { set(SecurityElement.Escape(didl)); }
        // Some renderers refuse quotes written as &quot; inside the metadata; others accept only an empty description.
        catch (SoapException e) when (e.Code != 714 && e.Code != 716)
        {
            Log.Write("tv: {0}; trying simpler metadata", e.Message);
            try { set(didl.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")); } catch (SoapException) { set(""); }
        }
        try { Call("Play", "<Speed>1</Speed>"); }
        // Error 701 means that the previous state has not been left yet. Samsung may report a failure and play anyway.
        catch (SoapException e)
        {
            Log.Write("tv: {0}; repeating", e.Message);
            System.Threading.Thread.Sleep(1500);
            string now = State(); if (now != "PLAYING" && now != "TRANSITIONING") Call("Play", "<Speed>1</Speed>");
        }
    }
}
