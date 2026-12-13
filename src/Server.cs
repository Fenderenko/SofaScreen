// HTTP server for TVs: endless stream, HLS, and the page with a WebSocket stream for TV browsers.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

// One way of offering a running pipeline to a TV, with counters that show what the TV does with it.
sealed class Offer
{
    public Pipeline Source;
    // Random part of the address, so that other devices cannot guess it.
    public readonly string Token = Guid.NewGuid().ToString("N").Substring(0, 12);
    public string Extension = "ts", Mime = "video/mpeg", Features = "";
    // How the missing length of a live stream is expressed: "close", "chunked" or "fake".
    public string Length = "close";
    public bool Stamped, Hls;
    public int BackMs = 300;

    public int Requests, Clients;
    public long Sent;
    // Capture time of the first frame given to the newest reader, and how far that reader is behind the encoder.
    public DateTime FirstFrame = DateTime.UtcNow, LastRead = DateTime.MinValue;
    public volatile int LagMs;
    // Keyframe intervals to leave out (positive) or to send again (negative).
    public volatile int PendingSkip;
    public string Path { get { return "/tv/" + Token + (Hls ? "/live.m3u8" : "/screen." + Extension); } }
}

sealed class HttpRequest
{
    public string Method, Path, Text; public bool Old;
    public IPAddress Remote; public TcpClient Client; public NetworkStream Stream;
    public string Header(string name) { return Regex.Match(Text, "^" + Regex.Escape(name) + @":[ \t]*(.*?)\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline).Groups[1].Value; }
}

sealed class StreamServer : IDisposable
{
    readonly TcpListener listener;
    public readonly int Port;
    readonly HashSet<string> allowed = new HashSet<string>();
    volatile bool running = true;
    public volatile Offer Current;
    // Handles addresses outside /tv/; returns false for an unknown one.
    public Func<HttpRequest, bool> Page = r => false;

    public StreamServer(int firstPort)
    {
        for (int i = 0; ; i++)
            try { listener = new TcpListener(IPAddress.Any, firstPort + i); listener.Start(); Port = firstPort + i; break; }
            catch (SocketException) { if (i == Firewall.PortCount - 1) throw; }
        var t = new Thread(Accept) { IsBackground = true }; t.Start();
    }

    public void Allow(string address) { lock (allowed) allowed.Add(address); }
    public bool IsAllowed(IPAddress a) { lock (allowed) return allowed.Contains(a.ToString()); }

    public void Dispose() { running = false; listener.Stop(); }

    void Accept()
    {
        while (running)
        {
            TcpClient c; try { c = listener.AcceptTcpClient(); } catch { return; }
            var t = new Thread(() => { try { Serve(c); } catch (Exception e) { Log.Write("http: {0}", e.Message); } finally { c.Close(); } });
            t.IsBackground = true; t.Start();
        }
    }

    public static void Reply(HttpRequest r, string status, string type, byte[] body, string headers = "")
    {
        byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\nX-Content-Type-Options: nosniff\r\n" + headers + "\r\n");
        r.Stream.Write(h, 0, h.Length);
        if (r.Method != "HEAD") r.Stream.Write(body, 0, body.Length);
    }

    public static void NotFound(HttpRequest r) { Reply(r, "404 Not Found", "text/plain", new byte[0]); }

    void Serve(TcpClient client)
    {
        client.NoDelay = true; client.SendBufferSize = 65536; client.SendTimeout = 30000; client.ReceiveTimeout = 10000;
        var s = client.GetStream(); var head = new StringBuilder(); int end = 0;
        // Read byte by byte up to the blank line, so that nothing of a WebSocket conversation is consumed.
        while (head.Length < 16384 && end < 4) { int b = s.ReadByte(); if (b < 0) return; head.Append((char)b); end = b == "\r\n\r\n"[end] ? end + 1 : b == '\r' ? 1 : 0; }
        var first = head.ToString().Split('\r')[0].Split(' '); if (first.Length < 2) return;
        var r = new HttpRequest { Method = first[0], Path = first[1], Old = first.Length < 3 || first[2] == "HTTP/1.0", Text = head.ToString(), Client = client, Stream = s, Remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address };
        var offer = Current;
        if (!r.Path.StartsWith("/tv/")) { if (!Page(r)) NotFound(r); return; }
        // The screen contents are private: only the chosen TV, or a viewer the user has accepted, may read them.
        if (offer == null || !IsAllowed(r.Remote) || !r.Path.StartsWith("/tv/" + offer.Token + "/")) { Log.Write("http: refused {0} {1}", r.Remote, r.Path); NotFound(r); return; }
        if (!r.Path.Contains("/seg/")) Log.Write("http {0}: {1}", r.Remote, r.Text.Trim().Replace("\r\n", " | "));
        if (r.Method != "GET" && r.Method != "HEAD") { Reply(r, "405 Method Not Allowed", "text/plain", new byte[0]); return; }
        if (offer.Hls) ServeHls(r, offer); else ServeStream(r, offer);
    }

    // ------------------------------------------------ endless stream

    void ServeStream(HttpRequest r, Offer o)
    {
        // HTTP/1.0 readers know neither chunks nor persistent connections.
        string length = r.Old ? "close" : o.Length;
        var h = new StringBuilder("HTTP/1.1 200 OK\r\nContent-Type: " + o.Mime + "\r\nServer: Windows/10 UPnP/1.0 SofaScreen/" + Updates.Current.ToString(2) + "\r\nAccept-Ranges: none\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n");
        if (o.Features.Length > 0) h.Append("transferMode.dlna.org: Streaming\r\ncontentFeatures.dlna.org: " + o.Features + "\r\n");
        if (r.Header("getMediaInfo.sec").Length > 0) h.Append("MediaInfo.sec: SEC_Duration=0;\r\n");
        if (r.Text.IndexOf("realTimeInfo.dlna.org", StringComparison.OrdinalIgnoreCase) >= 0) h.Append("realTimeInfo.dlna.org: DLNA.ORG_TLAG=*\r\n");
        if (length == "chunked") h.Append("Transfer-Encoding: chunked\r\n"); else if (length == "fake") h.Append("Content-Length: 107374182400\r\n");
        byte[] head = Encoding.ASCII.GetBytes(h.Append("\r\n").ToString());
        r.Stream.Write(head, 0, head.Length);
        // A HEAD request only asks for the headers and must not disturb a running reader.
        if (r.Method == "HEAD") return;

        Interlocked.Increment(ref o.Requests); Interlocked.Increment(ref o.Clients);
        var watch = Stopwatch.StartNew(); long sent = 0; var buffer = o.Source.Buffer;
        try
        {
            long pos = buffer.StartPosition(o.BackMs); if (pos < 0) return;
            // Counts only the connection used for playback, not the short probes before it.
            Interlocked.Exchange(ref o.Sent, 0);
            o.FirstFrame = DateTime.UtcNow.AddMilliseconds(-buffer.AgeMs(pos)); o.PendingSkip = 0;
            bool ts = buffer is TsBuffer; var editor = ts ? new TsEditor() : null;
            byte[] chunk = new byte[188 * 350], stamped = o.Stamped ? new byte[192 * 350] : null;
            if (buffer.Header.Length > 0) Send(r.Stream, buffer.Header, buffer.Header.Length, length);
            while (running && Current == o)
            {
                int n = buffer.Read(pos, chunk);
                if (n == 0) break;
                if (n == -2) continue;
                if (n < 0) { Log.Write("http: reader too slow, skipping ahead"); pos = buffer.StartPosition(o.BackMs); if (pos < 0) break; continue; }
                int skip = ts ? o.PendingSkip : 0; MediaBuffer.Key cut = new MediaBuffer.Key(), resume = cut;
                if (skip != 0)
                {
                    // Data up to the cut is sent as usual; a skipped part is then withheld while the TV plays what it holds.
                    MediaBuffer.Key ignored;
                    if (!buffer.FindKeys(pos, 0, out cut, out ignored)) break;
                    if (cut.Position > pos + n) skip = 0; else n = (int)(cut.Position - pos);
                }
                if (ts) editor.Process(chunk, n);
                if (o.Stamped) Send(r.Stream, stamped, editor.Stamp(chunk, n, stamped, o.Source.Format.Kbit + 900), length); else if (n > 0) Send(r.Stream, chunk, n, length);
                pos += n; sent += n; Interlocked.Add(ref o.Sent, n); o.LastRead = DateTime.UtcNow;
                if (skip != 0)
                {
                    o.PendingSkip = 0;
                    if (skip > 0 ? !buffer.FindKeys(pos, skip, out cut, out resume) : !buffer.FindBack(pos, -skip, out cut, out resume)) break;
                    editor.Skip(resume.Pts - cut.Pts); pos = resume.Position;
                    Log.Write("http: {0} {1} ms", skip > 0 ? "left out" : "sent again", Math.Abs(resume.Pts - cut.Pts) / 90);
                }
                o.LagMs = buffer.AgeMs(pos);
            }
        }
        catch (IOException e) { Log.Write("http {0}: {1}", r.Remote, e.InnerException is SocketException ? ((SocketException)e.InnerException).SocketErrorCode.ToString() : e.Message); }
        finally
        {
            Interlocked.Decrement(ref o.Clients);
            Log.Write("http {0}: connection ended after {1:F1} s, {2:F1} MB", r.Remote, watch.Elapsed.TotalSeconds, sent / 1e6);
        }
    }

    static void Send(Stream s, byte[] data, int count, string length)
    {
        if (length != "chunked") { s.Write(data, 0, count); return; }
        byte[] size = Encoding.ASCII.GetBytes(count.ToString("X", CultureInfo.InvariantCulture) + "\r\n");
        s.Write(size, 0, size.Length); s.Write(data, 0, count); s.Write(new byte[] { 13, 10 }, 0, 2);
    }

    // ------------------------------------------------ HLS

    // Each segment is the data between two keyframes, taken from memory. The time of a keyframe names its segment.
    static void ServeHls(HttpRequest r, Offer o)
    {
        var buffer = o.Source.Buffer; const string cors = "Access-Control-Allow-Origin: *\r\nCache-Control: no-cache\r\n";
        if (r.Path.EndsWith("/live.m3u8"))
        {
            for (int i = 0; i < 100 && buffer.Keys.Length < 4 && !buffer.Closed; i++) Thread.Sleep(100);
            var keys = buffer.Keys; if (keys.Length < 4) { NotFound(r); return; }
            if (o.Requests == 0) o.FirstFrame = DateTime.UtcNow.AddMilliseconds(-buffer.AgeMs(keys[keys.Length - 4].Position));
            Interlocked.Increment(ref o.Requests); o.LastRead = DateTime.UtcNow;
            int from = Math.Max(0, keys.Length - 7), ms = o.Source.Format.KeyIntervalMs;
            var list = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:" + Math.Max(1, (int)Math.Ceiling(ms / 1000.0)) + "\n#EXT-X-MEDIA-SEQUENCE:" + Sequence(keys[from], ms) + "\n");
            for (int i = from; i + 1 < keys.Length; i++)
                list.AppendFormat(CultureInfo.InvariantCulture, "#EXTINF:{0:F3},\nseg/{1}.ts\n", (keys[i + 1].Pts - keys[i].Pts) / 90000.0, Sequence(keys[i], ms));
            Reply(r, "200 OK", "application/vnd.apple.mpegurl", Encoding.ASCII.GetBytes(list.ToString()), cors);
            return;
        }
        long wanted; var m = Regex.Match(r.Path, @"/seg/(\d+)\.ts$");
        if (!m.Success || !long.TryParse(m.Groups[1].Value, out wanted)) { NotFound(r); return; }
        var all = buffer.Keys; int at = Array.FindIndex(all, k => Sequence(k, o.Source.Format.KeyIntervalMs) == wanted);
        byte[] data = at < 0 || at + 1 >= all.Length ? null : buffer.Copy(all[at].Position, all[at + 1].Position);
        if (data == null) { NotFound(r); return; }
        Reply(r, "200 OK", "video/mp2t", data, cors);
        Interlocked.Add(ref o.Sent, data.Length); o.LastRead = DateTime.UtcNow;
    }

    static long Sequence(MediaBuffer.Key k, int intervalMs) { return (long)Math.Round(k.Pts / 90.0 / intervalMs); }
}

// ---------------------------------------------------------------- WebSocket

static class WebSockets
{
    public static bool Accept(HttpRequest r)
    {
        string key = r.Header("Sec-WebSocket-Key"), origin = r.Header("Origin");
        // Another web page open in the viewer's browser must not be able to read the stream.
        if (key.Length == 0 || (origin.Length > 0 && !origin.Equals("http://" + r.Header("Host"), StringComparison.OrdinalIgnoreCase))) { StreamServer.NotFound(r); return false; }
        string answer; using (var sha = SHA1.Create()) answer = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + answer + "\r\n\r\n");
        r.Stream.Write(h, 0, h.Length);
        return true;
    }

    public static void Send(Stream s, byte[] data, int count, bool text)
    {
        byte[] h = count < 126 ? new byte[] { 0, (byte)count } : count < 65536 ? new byte[] { 0, 126, (byte)(count >> 8), (byte)count } : new byte[] { 0, 127, 0, 0, 0, 0, (byte)(count >> 24), (byte)(count >> 16), (byte)(count >> 8), (byte)count };
        h[0] = (byte)(text ? 0x81 : 0x82);
        s.Write(h, 0, h.Length); s.Write(data, 0, count);
    }

    // Reads one short message from the browser; null when the connection is closed.
    public static string Receive(Stream s)
    {
        byte[] h = Exactly(s, 2); if (h == null) return null;
        int op = h[0] & 15, n = h[1] & 127; if (op == 8 || n > 125 || (h[1] & 128) == 0) return null;
        byte[] mask = Exactly(s, 4), d = Exactly(s, n); if (mask == null || d == null) return null;
        for (int i = 0; i < n; i++) d[i] ^= mask[i & 3];
        return op == 1 ? Encoding.UTF8.GetString(d) : "";
    }

    static byte[] Exactly(Stream s, int n)
    {
        var b = new byte[n]; int at = 0;
        while (at < n) { int k = s.Read(b, at, n - at); if (k <= 0) return null; at += k; }
        return b;
    }
}
