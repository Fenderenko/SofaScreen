// Settings, log and small shared helpers.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

// Stream settings and learned facts of one TV. Zero, "" and "auto" mean "let the program decide".
public sealed class TvProfile
{
    public string Id = "", Name = "", Brand = "", Model = "", Address = "";
    // "dlna", "cast" or "browser".
    public string Kind = "dlna";
    public int Port;
    public string ControlUrl = "", ConnectionUrl = "";
    public bool Hevc;

    public string Quality = "auto";
    public int Height, Fps, Kbit;
    public bool SteadyRate = true;
    public string VideoCodec = "auto", AudioCodec = "auto", Variant = "auto", Length = "auto";
    public string Delay = "normal";
    public int DelayMs = 2000, StartBufferMs = 300, AudioOffsetMs = -150;
    // Profile the quality and delay were taken from; "" once a value has been changed by hand.
    public string PresetId = "";

    // Learned: the combination that worked, whether the user confirmed picture and sound, and a bitrate the network could not exceed.
    public string GoodVariant = "", GoodLength = "";
    public bool Confirmed;
    public int MaxKbit;
    public string PairingKey = "";
    // Link of this PC ("кабель" or "Wi-Fi") the present values were tested for; "" when they were set by hand.
    public string TunedLink = "", TunedTvLink = "";
    // How the TV is connected to the router, as the user said: "кабель", "Wi-Fi" or "" when not known.
    public string TvLink = "";

    public TvProfile Copy() { return (TvProfile)MemberwiseClone(); }

    public void CopyChoices(TvProfile from)
    {
        Quality = from.Quality; Height = from.Height; Fps = from.Fps; Kbit = from.Kbit; SteadyRate = from.SteadyRate; AudioCodec = from.AudioCodec;
        Delay = from.Delay; DelayMs = from.DelayMs; StartBufferMs = from.StartBufferMs; AudioOffsetMs = from.AudioOffsetMs; PresetId = from.PresetId;
        // The template is a DLNA profile; Google Cast and browsers take at most their own cap.
        if (Kind != "dlna" && Quality == "custom") Kbit = Math.Min(Kbit, Presets.OtherKbit);
    }

    public int TargetDelayMs { get { return Delay == "low" ? 1000 : Delay == "normal" ? 2000 : Delay == "film" ? 4000 : Math.Max(400, DelayMs); } }
    public string Label { get { return Name.Length > 0 ? Name : Address; } }
}

public sealed class AppSettings
{
    public List<TvProfile> Tvs = new List<TvProfile>();
    // Choices given to every TV that is seen for the first time.
    public TvProfile NewTv = new TvProfile();
    public string LastTv = "";
    public List<TuneResult> Results = new List<TuneResult>();
    // Profiles saved by the user, offered for every TV.
    public List<Preset> Presets = new List<Preset>();
    // "tv": sound only on the TV, "both": also on this PC, "none": no sound.
    public string SoundMode = "tv";
    // Empty: the default output device.
    public string AudioDevice = "";
    public int Screen;
    public bool Cursor = true, AutoConnect, HideToTray = true, KeepAwake = true, AutoResync = true, AutoBitrate = true;
    public string Capture = "auto", Encoder = "auto", Theme = "auto", Fit = "fit";
    // Colour scheme: "graphite", "ocean" or "amber".
    public string Look = "graphite";
    public int HttpPort = 8095;
    public List<string> AllowedViewers = new List<string>();
    // Result of the last encoder test and the hardware it was valid for.
    public string TestedEncoder = "", TestedOn = "";
    // Newest release found on GitHub, its page, when it was looked for (UTC, ISO 8601) and a version the user chose to skip.
    public bool CheckUpdates = true;
    public string LatestVersion = "", LatestPage = "", UpdateCheckedAt = "", SkippedVersion = "";
}

static class Settings
{
    static readonly object gate = new object();
    static readonly JavaScriptSerializer json = new JavaScriptSerializer();
    public static readonly string ProgramDir = AppDomain.CurrentDomain.BaseDirectory;
    public static readonly string DataDir = FindDataDir();
    static readonly string path = Path.Combine(DataDir, "settings.json");
    public static AppSettings Current = new AppSettings();

    // Portable when the program folder is writable, otherwise in the user's profile.
    static string FindDataDir()
    {
        try
        {
            string probe = Path.Combine(ProgramDir, "write-test.tmp");
            File.WriteAllText(probe, ""); File.Delete(probe);
            return ProgramDir;
        }
        catch
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TVCast");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static void Load()
    {
        try
        {
            if (File.Exists(path)) Current = json.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();
            else ImportIni();
            try { Presets.Upgrade(Current); } catch (Exception e) { Log.Write("settings upgrade: {0}", e.Message); }
        }
        catch (Exception e)
        {
            Log.Write("settings: {0}", e.Message);
            try { File.Copy(path, path + ".bad", true); } catch { }
            Current = new AppSettings();
        }
    }

    public static void Save()
    {
        lock (gate)
        {
            try
            {
                // The window may change a list while a session thread saves; the copy is taken again after a short wait.
                string text;
                try { text = json.Serialize(Current); } catch (InvalidOperationException) { System.Threading.Thread.Sleep(50); text = json.Serialize(Current); }
                // Written to a side file first, so that an interrupted write cannot damage the settings.
                File.WriteAllText(path + ".new", Pretty(text), new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(path + ".new", path, null); else File.Move(path + ".new", path);
            }
            catch (Exception e) { Log.Write("settings not saved: {0}", e.Message); }
        }
    }

    static string Pretty(string s)
    {
        var o = new StringBuilder(); int depth = 0; bool quoted = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"' && (i == 0 || s[i - 1] != '\\')) quoted = !quoted;
            if (!quoted && (c == '}' || c == ']')) o.Append("\r\n").Append(' ', --depth * 2);
            o.Append(c);
            if (!quoted && (c == '{' || c == '[')) o.Append("\r\n").Append(' ', ++depth * 2);
            if (!quoted && c == ',') o.Append("\r\n").Append(' ', depth * 2);
        }
        return o.ToString();
    }

    // Takes over the single TV of version 1, whose settings were in TVCast.ini.
    static void ImportIni()
    {
        string ini = Path.Combine(ProgramDir, "TVCast.ini");
        if (!File.Exists(ini)) return;
        var v = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in File.ReadAllLines(ini)) { int eq = line.IndexOf('='); if (eq > 0 && line[0] != '#') v[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim(); }
        Func<string, int, int> number = (k, d) => v.ContainsKey(k) && int.TryParse(v[k], out int n) ? n : d;
        if (!v.ContainsKey("TvAddress")) return;
        int port = number("TvPort", 2870);
        string root = "http://" + v["TvAddress"] + ":" + port;
        var tv = new TvProfile
        {
            Id = "ip:" + v["TvAddress"], Name = "Телевізор", Address = v["TvAddress"], Port = port, ControlUrl = root + "/control/AVTransport", ConnectionUrl = root + "/control/ConnectionManager",
            Quality = "custom", Height = 1080, Fps = number("Fps", 60), Kbit = number("VideoKbit", 45000), Delay = "custom", DelayMs = number("TargetDelayMs", 1000),
            StartBufferMs = number("BufferMs", 300), AudioOffsetMs = number("AudioDelayMs", -150), GoodVariant = "ts", GoodLength = "close", Confirmed = true
        };
        Current.Tvs.Add(tv); Current.LastTv = tv.Id; Current.HttpPort = number("HttpPort", 8095);
        Log.Write("settings imported from TVCast.ini");
        Save();
    }

    public static TvProfile Find(string id) { lock (gate) return Current.Tvs.FirstOrDefault(t => t.Id == id); }

    // Joins a device found on the network with what is stored about it, and returns the stored profile or the new one.
    public static TvProfile Merge(TvProfile found)
    {
        lock (gate)
        {
            var known = Current.Tvs.FirstOrDefault(t => t.Id == found.Id) ?? Current.Tvs.FirstOrDefault(t => t.Address == found.Address && t.Kind == found.Kind && (t.Id.StartsWith("ip:") || found.Id.StartsWith("ip:")));
            if (known == null) { found.CopyChoices(Current.NewTv); return found; }
            if (known.Id != found.Id && !found.Id.StartsWith("ip:")) { if (Current.LastTv == known.Id) Current.LastTv = found.Id; foreach (var r in Current.Results.Where(x => x.TvId == known.Id)) r.TvId = found.Id; known.Id = found.Id; }
            known.Address = found.Address; known.Port = found.Port; known.ControlUrl = found.ControlUrl; known.ConnectionUrl = found.ConnectionUrl;
            if (found.Name.Length > 0) known.Name = found.Name;
            if (found.Brand.Length > 0) known.Brand = found.Brand;
            if (found.Model.Length > 0) known.Model = found.Model;
            known.Hevc |= found.Hevc;
            return known;
        }
    }

    public static void Remember(TvProfile tv)
    {
        lock (gate) { if (!Current.Tvs.Contains(tv)) Current.Tvs.Add(tv); Current.LastTv = tv.Id; }
        Save();
    }

    // Keeps one result for each TV, way and pair of links.
    public static void Store(TuneResult result)
    {
        lock (gate) { Current.Results.RemoveAll(r => r.TvId == result.TvId && r.Link == result.Link && r.TvLink == result.TvLink); Current.Results.Insert(0, result); }
        Save();
    }

    public static void Forget(TvProfile tv)
    {
        lock (gate) { Current.Tvs.Remove(tv); Current.Results.RemoveAll(r => r.TvId == tv.Id); if (Current.LastTv == tv.Id) Current.LastTv = ""; }
        Save();
    }
}

static class Log
{
    static readonly object gate = new object();
    public static readonly string FilePath = Path.Combine(Settings.DataDir, "TVCast.log");

    public static void Reset() { try { File.Delete(FilePath); } catch { } }

    public static void Write(string format, params object[] args)
    {
        string text = args.Length == 0 ? format : string.Format(CultureInfo.InvariantCulture, format, args);
        lock (gate)
        {
            try { File.AppendAllText(FilePath, DateTime.Now.ToString("HH:mm:ss.fff ") + text + Environment.NewLine, Encoding.UTF8); } catch { }
        }
    }
}

static class Net
{
    // Addresses of the adapters that can reach a home network.
    public static List<IPAddress> LocalAddresses()
    {
        var list = new List<KeyValuePair<bool, IPAddress>>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback || n.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
            var p = n.GetIPProperties();
            bool gateway = p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var a in p.UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254.")) list.Add(new KeyValuePair<bool, IPAddress>(gateway, a.Address));
        }
        return list.OrderByDescending(x => x.Key).Select(x => x.Value).ToList();
    }

    public static IPAddress LocalAddressFor(string host)
    {
        using (var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
        {
            s.Connect(host, 9);
            return ((IPEndPoint)s.LocalEndPoint).Address;
        }
    }

    public static TcpClient Connect(string host, int port, int timeoutMs)
    {
        var c = new TcpClient();
        try
        {
            var wait = c.BeginConnect(host, port, null, null);
            if (!wait.AsyncWaitHandle.WaitOne(timeoutMs)) throw new IOException("no answer from " + host + ":" + port);
            c.EndConnect(wait);
            return c;
        }
        catch { c.Close(); throw; }
    }

    // Minimal HTTP exchange over a plain socket: replies of many TVs are not strict HTTP and HttpWebRequest rejects them.
    public static string Http(string url, string method, string headers, string body, int timeoutMs, string endMark)
    {
        var u = new Uri(url);
        byte[] payload = Encoding.UTF8.GetBytes(body ?? "");
        string head = method + " " + u.PathAndQuery + " HTTP/1.1\r\nHost: " + u.Host + ":" + u.Port + "\r\nConnection: close\r\n" + headers + (body == null ? "" : "Content-Length: " + payload.Length + "\r\n") + "\r\n";
        using (var c = Connect(u.Host, u.Port, Math.Min(timeoutMs, 4000)))
        {
            c.ReceiveTimeout = timeoutMs;
            var s = c.GetStream();
            byte[] h = Encoding.ASCII.GetBytes(head);
            s.Write(h, 0, h.Length); if (payload.Length > 0) s.Write(payload, 0, payload.Length);
            var all = new MemoryStream(); var buf = new byte[8192]; int n;
            try
            {
                while (all.Length < 1 << 20 && (n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    all.Write(buf, 0, n);
                    if (endMark != null && Encoding.UTF8.GetString(all.GetBuffer(), 0, (int)all.Length).Contains(endMark)) break;
                }
            }
            catch (IOException) { }
            return Encoding.UTF8.GetString(all.ToArray());
        }
    }

    public static string Between(string text, string pattern) { return WebUtility.HtmlDecode(Regex.Match(text, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase).Groups[1].Value.Trim()); }
}
