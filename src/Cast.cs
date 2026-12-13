// Google Cast sender for the default media receiver: TLS connection, protobuf framing and JSON messages.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

sealed class CastClient : IDisposable
{
    const string Space = "urn:x-cast:com.google.cast.", Receiver = "receiver-0", App = "CC1AD845";
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    readonly TcpClient tcp; readonly SslStream tls; readonly object sendGate = new object();
    volatile bool open = true;
    int request;
    // Session of the running receiver application and the address of its messages.
    volatile string session, transport, launchError;
    public volatile string PlayerState = "", IdleReason = "", Error;
    double position = -1; public double Position { get { return Volatile.Read(ref position); } }
    int mediaSession = -1;
    public bool Open { get { return open; } }

    public CastClient(string host, int port)
    {
        tcp = Net.Connect(host, port, 4000); tcp.NoDelay = true;
        // Cast devices present a certificate of their own that no public authority has signed.
        tls = new SslStream(tcp.GetStream(), false, (s, c, chain, e) => true);
        tls.AuthenticateAsClient(host, null, SslProtocols.Tls12, false);
        new Thread(Read) { IsBackground = true }.Start();
        Send(Receiver, "tp.connection", new Dictionary<string, object> { { "type", "CONNECT" }, { "origin", new Dictionary<string, object>() } });
        new Thread(() => { while (open) { try { Send(Receiver, "tp.heartbeat", Message("PING")); } catch { Close("connection lost"); } Thread.Sleep(5000); } }) { IsBackground = true }.Start();
    }

    static Dictionary<string, object> Message(string type) { return new Dictionary<string, object> { { "type", type } }; }
    Dictionary<string, object> Request(string type) { var m = Message(type); m["requestId"] = Interlocked.Increment(ref request); return m; }

    // CastMessage fields: 1 version, 2 source, 3 destination, 4 namespace, 5 payload type, 6 text. A frame starts with its length.
    void Send(string to, string space, Dictionary<string, object> message)
    {
        var m = new MemoryStream(); m.WriteByte(0x08); m.WriteByte(0);
        Field(m, 2, "sender-0"); Field(m, 3, to); Field(m, 4, Space + space); m.WriteByte(0x28); m.WriteByte(0); Field(m, 6, json.Serialize(message));
        byte[] body = m.ToArray(), size = { (byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length };
        lock (sendGate) { tls.Write(size, 0, 4); tls.Write(body, 0, body.Length); tls.Flush(); }
    }

    static void Field(Stream s, int number, string text)
    {
        byte[] b = Encoding.UTF8.GetBytes(text); s.WriteByte((byte)(number << 3 | 2));
        int n = b.Length; while (n > 127) { s.WriteByte((byte)(n & 127 | 128)); n >>= 7; }
        s.WriteByte((byte)n); s.Write(b, 0, b.Length);
    }

    static long Varint(byte[] b, ref int o) { long v = 0; int shift = 0; while (true) { byte x = b[o++]; v |= (long)(x & 127) << shift; if (x < 128) return v; shift += 7; } }

    bool Fill(byte[] b) { int at = 0; while (at < b.Length) { int n = tls.Read(b, at, b.Length - at); if (n <= 0) return false; at += n; } return true; }

    void Read()
    {
        try
        {
            var size = new byte[4];
            while (open && Fill(size))
            {
                int length = size[0] << 24 | size[1] << 16 | size[2] << 8 | size[3]; if (length < 0 || length > 1 << 20) break;
                var b = new byte[length]; if (!Fill(b)) break;
                string from = "", text = ""; int o = 0;
                while (o < length)
                {
                    int tag = (int)Varint(b, ref o);
                    if ((tag & 7) == 0) { Varint(b, ref o); continue; }
                    if ((tag & 7) != 2) break;
                    int n = (int)Varint(b, ref o); if (n < 0 || o + n > length) break;
                    if (tag >> 3 == 2) from = Encoding.UTF8.GetString(b, o, n); else if (tag >> 3 == 6) text = Encoding.UTF8.GetString(b, o, n);
                    o += n;
                }
                if (text.Length > 0) Handle(from, json.Deserialize<Dictionary<string, object>>(text));
            }
        }
        catch (Exception e) { if (open) Log.Write("cast: {0}", e.Message); }
        Close("connection closed");
    }

    static object At(object o, params object[] path)
    {
        foreach (object key in path)
        {
            var d = o as Dictionary<string, object>; var a = o as System.Collections.ArrayList;
            if (d != null && key is string && d.ContainsKey((string)key)) o = d[(string)key]; else if (a != null && key is int && a.Count > (int)key) o = a[(int)key]; else return null;
        }
        return o;
    }

    void Handle(string from, Dictionary<string, object> m)
    {
        switch (Convert.ToString(At(m, "type")))
        {
            case "PING": Send(from, "tp.heartbeat", Message("PONG")); break;
            case "CLOSE": if (from == transport) Close("the receiver was closed"); break;
            case "LAUNCH_ERROR": launchError = Convert.ToString(At(m, "reason")); break;
            case "RECEIVER_STATUS":
                if (Convert.ToString(At(m, "status", "applications", 0, "appId")) == App) { transport = Convert.ToString(At(m, "status", "applications", 0, "transportId")); session = Convert.ToString(At(m, "status", "applications", 0, "sessionId")); }
                // Another program took the TV over, or the receiver was stopped with the remote control.
                else if (session != null) Close("the receiver was closed");
                break;
            case "LOAD_FAILED": case "LOAD_CANCELLED": case "INVALID_REQUEST": Error = Convert.ToString(At(m, "type")) + " " + Convert.ToString(At(m, "detailedErrorCode")); break;
            case "MEDIA_STATUS":
                var s = At(m, "status", 0); if (s == null) break;
                if (At(s, "mediaSessionId") != null) mediaSession = Convert.ToInt32(At(s, "mediaSessionId"));
                IdleReason = Convert.ToString(At(s, "idleReason")); PlayerState = Convert.ToString(At(s, "playerState"));
                if (At(s, "currentTime") != null) Volatile.Write(ref position, Convert.ToDouble(At(s, "currentTime"), CultureInfo.InvariantCulture));
                break;
        }
    }

    void Close(string reason) { if (!open) return; open = false; if (Error == null) Error = reason; try { tcp.Close(); } catch { } }

    public void Launch(WaitHandle stop)
    {
        var m = Request("LAUNCH"); m["appId"] = App; Send(Receiver, "receiver", m);
        for (int i = 0; i < 150 && transport == null; i++)
        {
            if (launchError != null) throw new IOException("receiver not started: " + launchError);
            if (!open) throw new IOException(Error);
            if (stop.WaitOne(100)) return;
        }
        if (transport == null) throw new IOException("receiver not started in time");
        Send(transport, "tp.connection", new Dictionary<string, object> { { "type", "CONNECT" }, { "origin", new Dictionary<string, object>() } });
    }

    public void Load(string url, string mime, string title, bool hls)
    {
        Error = null; PlayerState = ""; IdleReason = ""; Volatile.Write(ref position, -1);
        var media = new Dictionary<string, object> { { "contentId", url }, { "contentType", mime }, { "streamType", "LIVE" }, { "metadata", new Dictionary<string, object> { { "metadataType", 0 }, { "title", title } } } };
        if (hls) media["hlsSegmentFormat"] = "ts";
        var m = Request("LOAD"); m["media"] = media; m["autoplay"] = true; Send(transport, "media", m);
    }

    public void AskStatus() { Send(transport, "media", Request("GET_STATUS")); }

    public void Dispose()
    {
        try { if (open && session != null) { var m = Request("STOP"); m["sessionId"] = session; Send(Receiver, "receiver", m); Thread.Sleep(200); } } catch { }
        open = false; try { tls.Dispose(); tcp.Close(); } catch { }
    }
}
