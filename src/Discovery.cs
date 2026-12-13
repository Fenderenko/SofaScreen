// Finds TVs on the local network: UPnP renderers through SSDP and Google Cast devices through mDNS.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static class Discovery
{
    static readonly string[] Targets = { "urn:schemas-upnp-org:device:MediaRenderer:1", "urn:schemas-upnp-org:service:AVTransport:1", "ssdp:all" };

    // Reports each device as soon as it is identified. Returns when the search time is over.
    public static void Search(Action<TvProfile> found, int milliseconds, WaitHandle cancel)
    {
        var threads = new List<Thread>();
        foreach (var local in Net.LocalAddresses())
        {
            var address = local;
            threads.Add(Run(() => Ssdp(address, found, milliseconds, cancel)));
            threads.Add(Run(() => Mdns(address, found, milliseconds, cancel)));
        }
        foreach (var t in threads) t.Join(milliseconds + 8000);
    }

    static Thread Run(Action work)
    {
        var t = new Thread(() => { try { work(); } catch (Exception e) { Log.Write("search: {0}", e.Message); } }) { IsBackground = true };
        t.Start(); return t;
    }

    // ------------------------------------------------ SSDP

    static void Ssdp(IPAddress local, Action<TvProfile> found, int milliseconds, WaitHandle cancel)
    {
        var seen = new HashSet<string>(); var readers = new List<Thread>();
        using (var udp = new UdpClient(new IPEndPoint(local, 0)))
        {
            udp.Client.ReceiveTimeout = 300; udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
            var group = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900); long nextSend = 0; int round = 0;
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < milliseconds && !cancel.WaitOne(0); )
            {
                // UDP is lossy and TVs answer slowly, so the question is repeated.
                if (round < 3 && clock.ElapsedMilliseconds >= nextSend)
                {
                    foreach (string st in Targets) { byte[] q = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: " + st + "\r\n\r\n"); udp.Send(q, q.Length, group); }
                    round++; nextSend += 1500;
                }
                string reply; try { var from = new IPEndPoint(IPAddress.Any, 0); reply = Encoding.ASCII.GetString(udp.Receive(ref from)); } catch (SocketException) { continue; }
                string url = Regex.Match(reply, @"^LOCATION:\s*(http://\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline).Groups[1].Value;
                if (url.Length == 0 || !seen.Add(url)) continue;
                readers.Add(Run(() => { var tv = Describe(url); if (tv != null) found(tv); }));
            }
        }
        foreach (var t in readers) t.Join(6000);
    }

    // Reads a device description; null when the device cannot be told to play video.
    public static TvProfile Describe(string url)
    {
        string xml; try { xml = Net.Http(url, "GET", "", null, 4000, "</root>"); } catch { return null; }
        // The renderer may be an embedded device, so the part that holds the transport service is used.
        var service = Regex.Matches(xml, "<service>.*?</service>", RegexOptions.Singleline).Cast<Match>().FirstOrDefault(m => m.Value.Contains("service:AVTransport:"));
        if (service == null) return null;
        int start = xml.LastIndexOf("<device>", service.Index, StringComparison.Ordinal);
        string device = start < 0 ? xml : xml.Substring(start);
        string connection = Regex.Matches(device, "<service>.*?</service>", RegexOptions.Singleline).Cast<Match>().Where(m => m.Value.Contains("service:ConnectionManager:")).Select(m => Net.Between(m.Value, "<controlURL>(.*?)<")).FirstOrDefault();
        string baseUrl = Net.Between(xml, "<URLBase>(.*?)<"); Uri root;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out root)) root = new Uri(url);
        // A description must not be able to direct the control requests to another machine.
        if (root.Host != new Uri(url).Host) root = new Uri(url);
        Func<string, string> absolute = p => string.IsNullOrEmpty(p) ? "" : new Uri(root, p).AbsoluteUri;
        string name = Net.Between(device, "<friendlyName>(.*?)<"), maker = Net.Between(device, "<manufacturer>(.*?)<"), model = Net.Between(device, "<modelName>(.*?)<"), udn = Net.Between(device, "<UDN>(.*?)<");
        var tv = new TvProfile
        {
            Kind = "dlna", Id = udn.Length > 0 ? udn : "ip:" + new Uri(url).Host, Address = new Uri(url).Host, Port = new Uri(url).Port, Name = name, Model = model, Brand = Brands.Detect(maker + " " + name + " " + model),
            ControlUrl = absolute(Net.Between(service.Value, "<controlURL>(.*?)<")), ConnectionUrl = absolute(connection)
        };
        if (tv.ControlUrl.Length == 0 || new Uri(tv.ControlUrl).Host != tv.Address) return null;
        string sink = Renderer.Sink(tv);
        // Loudspeakers and receivers are renderers too; a list that names only audio or images rules a device out.
        if (sink.Length > 0 && sink.IndexOf("video/", StringComparison.OrdinalIgnoreCase) < 0 && !sink.Contains(":*:*")) { Log.Write("search: {0} at {1} has no video", tv.Name, tv.Address); return null; }
        tv.Hevc = sink.IndexOf("hevc", StringComparison.OrdinalIgnoreCase) >= 0 || sink.IndexOf("h265", StringComparison.OrdinalIgnoreCase) >= 0;
        return tv;
    }

    // Finds a renderer when only its address is known: first by asking it directly, then at the usual description addresses.
    public static TvProfile ByAddress(string address)
    {
        TvProfile result = null;
        using (var udp = new UdpClient(new IPEndPoint(Net.LocalAddressFor(address), 0)))
        {
            udp.Client.ReceiveTimeout = 300;
            foreach (string st in Targets) { byte[] q = Encoding.ASCII.GetBytes("M-SEARCH * HTTP/1.1\r\nHOST: " + address + ":1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: " + st + "\r\n\r\n"); udp.Send(q, q.Length, address, 1900); }
            var seen = new HashSet<string>();
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 2500 && result == null; )
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0); string url = Regex.Match(Encoding.ASCII.GetString(udp.Receive(ref from)), @"^LOCATION:\s*(http://\S+)", RegexOptions.IgnoreCase | RegexOptions.Multiline).Groups[1].Value;
                    if (url.Length > 0 && from.Address.ToString() == address && seen.Add(url)) result = Describe(url);
                }
                catch (SocketException) { }
        }
        foreach (string known in new[] { "2870/dmr.xml", "52235/dmr/SamsungMRDesc.xml", "7676/smp_14_", "9197/dmr", "55000/dmr/ddd.xml", "49153/nmrDescription.xml", "49152/description.xml" })
            if (result == null && Answers(address, int.Parse(known.Split('/')[0]))) result = Describe("http://" + address + ":" + known);
        if (result == null && Answers(address, 8009)) result = new TvProfile { Kind = "cast", Id = "ip:" + address, Address = address, Port = 8009, Name = "Google Cast", Brand = "google" };
        return result;
    }

    public static bool Answers(string host, int port) { try { using (Net.Connect(host, port, 700)) return true; } catch { return false; } }

    // ------------------------------------------------ mDNS

    static void Mdns(IPAddress local, Action<TvProfile> found, int milliseconds, WaitHandle cancel)
    {
        const string service = "_googlecast._tcp.local";
        var records = new MdnsRecords(); var reported = new HashSet<string>();
        using (var udp = new UdpClient(new IPEndPoint(local, 0)))
        {
            udp.Client.ReceiveTimeout = 300;
            var group = new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353); long nextSend = 0;
            // The top class bit asks for a direct answer to this socket, which needs no membership in the group.
            byte[] q = MdnsRecords.Question(service);
            for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < milliseconds && !cancel.WaitOne(0); )
            {
                if (clock.ElapsedMilliseconds >= nextSend) { udp.Send(q, q.Length, group); nextSend += 1500; }
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0); records.Read(udp.Receive(ref from));
                    foreach (var tv in records.Devices(service, from.Address.ToString())) if (reported.Add(tv.Id)) found(tv);
                }
                catch (SocketException) { }
                catch (IndexOutOfRangeException) { }
            }
        }
    }
}

// The few DNS record types needed to describe a service.
sealed class MdnsRecords
{
    readonly Dictionary<string, HashSet<string>> pointers = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, KeyValuePair<int, string>> hosts = new Dictionary<string, KeyValuePair<int, string>>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Dictionary<string, string>> texts = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> addresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static byte[] Question(string name)
    {
        var m = new MemoryStream(); m.Write(new byte[] { 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, 0, 12);
        foreach (string part in name.Split('.')) { m.WriteByte((byte)part.Length); m.Write(Encoding.ASCII.GetBytes(part), 0, part.Length); }
        m.Write(new byte[] { 0, 0, 12, 0x80, 1 }, 0, 5);
        return m.ToArray();
    }

    static int U16(byte[] b, int o) { return b[o] << 8 | b[o + 1]; }

    static string Name(byte[] b, ref int o)
    {
        var s = new StringBuilder(); int at = o, jumps = 0; bool jumped = false;
        while (b[at] != 0)
        {
            if ((b[at] & 0xC0) == 0xC0) { int to = (b[at] & 0x3F) << 8 | b[at + 1]; if (!jumped) o = at + 2; jumped = true; if (++jumps > 20) return ""; at = to; continue; }
            if (s.Length > 0) s.Append('.');
            s.Append(Encoding.UTF8.GetString(b, at + 1, b[at])); at += b[at] + 1;
        }
        if (!jumped) o = at + 1;
        return s.ToString();
    }

    public void Read(byte[] b)
    {
        int o = 12;
        for (int i = U16(b, 4); i > 0; i--) { Name(b, ref o); o += 4; }
        for (int i = U16(b, 6) + U16(b, 8) + U16(b, 10); i > 0; i--)
        {
            string name = Name(b, ref o); int type = U16(b, o), size = U16(b, o + 8), p = o + 10; o = p + size;
            if (type == 12) { if (!pointers.ContainsKey(name)) pointers[name] = new HashSet<string>(); pointers[name].Add(Name(b, ref p)); }
            else if (type == 33) { int port = U16(b, p + 4); p += 6; hosts[name] = new KeyValuePair<int, string>(port, Name(b, ref p)); }
            else if (type == 1 && size == 4) addresses[name] = b[p] + "." + b[p + 1] + "." + b[p + 2] + "." + b[p + 3];
            else if (type == 16)
            {
                var t = new Dictionary<string, string>();
                while (p < o) { string pair = Encoding.UTF8.GetString(b, p + 1, b[p]); p += b[p] + 1; int eq = pair.IndexOf('='); if (eq > 0) t[pair.Substring(0, eq)] = pair.Substring(eq + 1); }
                texts[name] = t;
            }
        }
    }

    public IEnumerable<TvProfile> Devices(string service, string sender)
    {
        HashSet<string> names; if (!pointers.TryGetValue(service, out names)) yield break;
        foreach (string n in names)
        {
            KeyValuePair<int, string> host; Dictionary<string, string> t;
            if (!hosts.TryGetValue(n, out host) || !texts.TryGetValue(n, out t)) continue;
            Func<string, string> text = k => t.ContainsKey(k) ? t[k] : "";
            // Bit 0 of the capabilities: the device has a video output. Loudspeakers and groups do not.
            int ca; if (int.TryParse(text("ca"), out ca) && (ca & 1) == 0) continue;
            string address = addresses.ContainsKey(host.Value) ? addresses[host.Value] : sender;
            string brand = Brands.Detect(text("md") + " " + text("fn"));
            yield return new TvProfile { Kind = "cast", Id = "cast:" + (text("id").Length > 0 ? text("id") : address), Address = address, Port = host.Key, Name = text("fn").Length > 0 ? text("fn") : n.Split('.')[0], Model = text("md"), Brand = brand.Length > 0 ? brand : "google" };
        }
    }
}
