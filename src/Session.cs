// One connection to a TV: tries the suitable ways one after another, keeps the stream running and reports what happens.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

enum Phase { Preparing, Trying, WaitingViewer, Playing }

sealed class SessionResult
{
    // Null message: a normal stop. Help names the advice the window shows: "network", "firewall", "power", "other" or "".
    public string Message, Help = "";
    public static SessionResult Fail(string message, string help = "") { return new SessionResult { Message = message, Help = help }; }
}

sealed partial class LiveSession
{
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);

    public readonly TvProfile Tv;
    readonly ManualResetEvent stop = new ManualResetEvent(false);
    StreamServer server; volatile Pipeline pipeline; volatile Offer offer;

    // Read by the window.
    public volatile Phase Phase = Phase.Preparing;
    public volatile string Stage = "Готую зображення і звук", Hint = "", FormatText = "", PageUrl = "", WayText = "";
    public volatile int Step, Steps;
    // Asks the user whether picture and sound are there; set after the first start on a TV.
    public volatile bool NeedsAnswer;
    // Address of a device that has opened the page and waits for permission.
    public volatile string Viewer = "";
    volatile int delayMs = -1; public int DelayMs { get { return delayMs; } }
    volatile string answer = "";
    volatile string browserMode = "";

    public LiveSession(TvProfile tv) { Tv = tv; }

    public void Stop() { stop.Set(); }
    public long Sent { get { var o = offer; return o == null ? 0 : Interlocked.Read(ref o.Sent); } }
    public float SoundLevel { get { var p = pipeline; return p == null ? 0 : p.SoundLevel; } }

    // Sound offset of the running stream, changed without a restart; null when nothing runs.
    public int? SoundOffsetMs
    {
        get { var p = pipeline; return p == null ? (int?)null : p.Format.AudioOffsetMs + p.SoundShiftMs; }
        set { var p = pipeline; if (p != null && value.HasValue) p.SoundShiftMs = value.Value - p.Format.AudioOffsetMs; }
    }
    // True when the sound has been moved earlier than the stream started with; the encoder then holds the picture back.
    public bool SoundHeldBack { get { var p = pipeline; return p != null && p.SoundShiftMs < 0; } }
    public void Tone() { var p = pipeline; if (p != null) p.Tone(); }
    public bool PictureIsStill { get { var p = pipeline; return p != null && p.PictureIsStill; } }
    // What the running stream uses, for the settings pages: "" when nothing runs.
    public string EncoderId { get { var p = pipeline; return p == null ? "" : p.EncoderId; } }
    public string CaptureId { get { var p = pipeline; return p == null ? "" : p.CaptureId; } }
    public string AudioCodec { get { var p = pipeline; return p == null ? "" : p.Format.Audio; } }
    // Variant id and length mode of DLNA, or the way of Google Cast ("mkv", "mp4", "hls").
    public volatile string VariantId = "", LengthMode = "";

    // "ok", "nopicture", "nosound" or "stutter".
    public void Answer(string a) { NeedsAnswer = false; answer = a; }

    public void AnswerViewer(bool allow)
    {
        string v = Viewer; Viewer = ""; if (v.Length == 0) return;
        if (allow) { server.Allow(v); var list = Settings.Current.AllowedViewers; if (!list.Contains(v)) { list.Add(v); Settings.Save(); } } else lock (refused) refused.Add(v);
    }
    readonly HashSet<string> refused = new HashSet<string>();

    static int StepsTo(int delay, int target, int interval) { return Math.Max(0, (delay - target + interval / 4) / interval); }

    // Delay at the start of the stream, or the one the user has chosen to keep; offered as the value to return to.
    volatile int homeDelayMs = -1; public int HomeDelayMs { get { return homeDelayMs; } set { homeDelayMs = value; } }
    public bool DelayAdjustable { get { var o = offer; var p = pipeline; return o != null && p != null && Phase == Phase.Playing && delayMs > 0 && !o.Hls && (p.Buffer is TsBuffer || Tv.Kind == "browser"); } }
    volatile bool rebase;

    // Changes the delay of a running stream in steps of one keyframe interval: a part is left out, or the last part is sent
    // once more so that the TV holds a larger reserve. Returns false when nothing can be changed.
    public bool ChangeDelay(int targetMs)
    {
        var o = offer; if (!DelayAdjustable || o.PendingSkip != 0) return false;
        // The page in a browser holds the reserve itself and follows a new target within seconds.
        if (Tv.Kind == "browser") { tuneTarget = Math.Max(0.2, BrowserTarget + (targetMs - delayMs) / 1000.0); delayMs = (int)(tuneTarget * 1000) + 250; return true; }
        int interval = pipeline.Format.KeyIntervalMs, skip = (int)Math.Round((delayMs - targetMs) / (double)interval); if (skip == 0) return false;
        o.PendingSkip = skip; delayMs -= skip * interval; rebase = true;
        Log.Write("delay changed by {0} ms to {1} ms", -skip * interval, delayMs);
        return true;
    }

    public SessionResult Run()
    {
        // The desktop cannot be captured while the display is off.
        if (Settings.Current.KeepAwake) SetThreadExecutionState(0x80000003);
        try
        {
            Capture.Reset();
            Log.Write("connecting to {0} ({1}, {2}, {3})", Tv.Label, Tv.Kind, Tv.Brand, Tv.Model);
            if (Miracast.Active) { Stage = "Відключаю дублювання екрана Windows"; Hint = "Воно займає програвач телевізора."; if (!Miracast.Disconnect(stop)) return stop.WaitOne(0) ? new SessionResult() : SessionResult.Fail("Телевізор зайнятий дублюванням екрана Windows. Натисніть Win + K, відключіть його й спробуйте ще раз."); Hint = ""; }
            server = new StreamServer(Settings.Current.HttpPort);
            if (Report == null) FollowNetwork();
            return Tv.Kind == "cast" ? RunCast() : Tv.Kind == "browser" ? RunBrowser() : RunDlna();
        }
        catch (FileNotFoundException) { return SessionResult.Fail("Бракує складника ffmpeg. Завантажте його на головній сторінці.", "ffmpeg"); }
        catch (System.ComponentModel.Win32Exception e) { Log.Write("fatal: {0}", e); return SessionResult.Fail("Не вдалося запустити ffmpeg.exe. Видаліть його й завантажте знову на головній сторінці.", "ffmpeg"); }
        catch (Exception e) { Log.Write("fatal: {0}", e); return SessionResult.Fail("Сталася помилка: " + e.Message); }
        finally
        {
            if (pipeline != null) { pipeline.Dispose(); pipeline = null; }
            if (server != null) server.Dispose();
            SoundState.Restore();
            SetThreadExecutionState(0x80000000);
        }
    }

    // Values found for a cable do not fit Wi-Fi and the other way round, so a tested TV gets those found for the present link.
    void FollowNetwork()
    {
        if (Tv.TunedLink.Length == 0) return; string link = NetworkCheck.LinkTo(Tv.Address); if (link == Tv.TunedLink && Tv.TvLink == Tv.TunedTvLink) return;
        var r = Settings.Current.Results.FirstOrDefault(x => x.TvId == Tv.Id && x.Link == link && x.TvLink == Tv.TvLink);
        Log.Write("links are now {0}/{1}, settings were tested for {2}/{3}; {4}", link, Tv.TvLink, Tv.TunedLink, Tv.TunedTvLink, r == null ? "no result for them" : "switching");
        if (r != null) { r.ApplyTo(Tv); Settings.Save(); }
    }

    // ------------------------------------------------ pipeline

    // Makes sure that a stream of this format is running. A failed capture method or encoder is replaced by the next one.
    string Prepare(StreamFormat f, int backMs)
    {
        var p = pipeline;
        if (p != null && p.Format.Key == f.Key && p.Failure == null && p.Buffer.BufferedMs >= backMs) return null;
        for (int round = 0; round < 6; round++)
        {
            if (pipeline != null) { pipeline.Dispose(); pipeline = null; }
            if (Phase != Phase.Trying) { Stage = "Готую зображення і звук"; }
            p = pipeline = new Pipeline(f); FormatText = f.Text + ", " + Encoders.Title(p.EncoderId);
            while (p.Buffer.BufferedMs < backMs + 500 && p.Failure == null) if (stop.WaitOne(50)) return "";
            string failure = p.Failure; if (failure == null) return null;
            Log.Write("pipeline failed: {0} ({1}, {2})", failure, p.CaptureId, p.EncoderId);
            if (round % 2 == 0) continue;
            if (!Capture.Next()) { Capture.Reset(); Encoders.Forget(); }
        }
        return "Не вдалося захопити екран. Спробуйте інший спосіб захоплення: «Зображення» → «Стискання й захоплення екрана».";
    }

    // Age of the data a TV gets first. Formats that cannot be shortened later start closer to the live edge.
    int BackMs(string container) { int target = Tv.TargetDelayMs; return Math.Max(Tv.StartBufferMs, container == "ts" ? (target > 1500 ? target - 500 : 0) : target - 1500); }

    string Url(Offer o) { return "http://" + Net.LocalAddressFor(Tv.Address) + ":" + server.Port + o.Path; }

    // ------------------------------------------------ DLNA

    enum Outcome { Playing, Rejected, NoRequest, Stopped, Broken }

    SessionResult RunDlna()
    {
        Stage = "Шукаю телевізор у мережі";
        Renderer tv = new Renderer(Tv.ControlUrl); string state = null;
        try { state = tv.State(); } catch (Exception e) { Log.Write("tv: {0}", e.Message); }
        if (state == null)
        {
            // The address or the port may have changed since the last time.
            TvProfile again = null; var found = new ManualResetEvent(false);
            Discovery.Search(t => { if (t.Id == Tv.Id || (Tv.Id.StartsWith("ip:") && t.Address == Tv.Address && t.Kind == "dlna")) { again = t; found.Set(); } }, 5000, found);
            if (stop.WaitOne(0)) return new SessionResult();
            if (again == null) return SessionResult.Fail("Телевізор не відповідає", "network");
            var known = Settings.Merge(again); Tv.Address = known.Address; Tv.Port = known.Port; Tv.ControlUrl = known.ControlUrl; Tv.ConnectionUrl = known.ConnectionUrl; tv = new Renderer(Tv.ControlUrl);
        }
        server.Allow(Tv.Address);
        if (Report != null) try { return TuneDlna(tv); } finally { try { tv.Stop(); } catch (Exception e) { Log.Write("tv stop: {0}", e.Message); } }
        var plan = Attempt.Plan(Tv); int at = 0, unanswered = 0, repeats = 0, resyncs = 0; bool worked = false; string lastError = "";
        Phase = Phase.Trying; Steps = plan.Count;
        try
        {
            while (at < plan.Count)
            {
                var a = plan[at]; var format = a.Format(Tv); Step = at + 1; WayText = a.Form.Title; VariantId = a.Form.Id; LengthMode = a.Length;
                Phase = Phase.Trying; delayMs = -1; answer = "";
                Stage = "Готую зображення і звук"; Hint = at == 0 || worked ? "" : "Телевізор не прийняв попередній формат. Пробую інший: " + a.Form.Title + ".";
                string bad = Prepare(format, BackMs(a.Form.Container)); if (bad != null) return bad.Length == 0 ? new SessionResult() : SessionResult.Fail(bad);
                var result = Start(tv, a, at == 0 && !Tv.Confirmed, ref lastError);
                Log.Write("attempt {0}: {1}", a, result);
                if (result == Outcome.Stopped) return new SessionResult();
                if (result == Outcome.Broken) { if (++repeats > 4) return SessionResult.Fail("Захоплення екрана переривається. Подробиці в журналі."); continue; }
                if (result != Outcome.Playing)
                {
                    // A TV that has already played this form sometimes misses a start; a repeat usually helps.
                    bool known = worked || a.Form.Id == Tv.GoodVariant;
                    if (known && ++repeats < 3) continue;
                    unanswered = result == Outcome.NoRequest ? unanswered + 1 : 0; repeats = 0;
                    if (unanswered >= 3 || (known && result == Outcome.NoRequest))
                        return !Firewall.Allows(Tv.Address, server.Port)
                            ? SessionResult.Fail("Windows не пускає телевізор до програми. Надайте дозвіл і підключіться ще раз.", "firewall")
                            : SessionResult.Fail("Телевізор приймає команду, але не забирає відео.", "power");
                    worked = false; at++; continue;
                }
                worked = true; repeats = 0; unanswered = 0;
                if (Tv.GoodVariant != a.Form.Id || Tv.GoodLength != a.Length) { Tv.GoodVariant = a.Form.Id; Tv.GoodLength = a.Length; }
                Settings.Remember(Tv); NeedsAnswer = !Tv.Confirmed;
                string end = Watch(tv, ref resyncs);
                Log.Write("stream ended: {0}", end);
                NeedsAnswer = false;
                if (end == "stop") return new SessionResult();
                if (end == "tv") return SessionResult.Fail("Телевізор припинив показ. Можливо, його вимкнули або перемкнули на інше джерело.");
                if (end == "nopicture") { string video = a.Form.Video + a.Form.MaxHeight; Tv.GoodVariant = ""; do at++; while (at < plan.Count && plan[at].Form.Video + plan[at].Form.MaxHeight == video && plan[at].Form.Container == a.Form.Container); worked = false; }
                if (end == "nosound") { var order = new[] { "ac3", "aac", "mp2", "mp3" }; int now = Array.IndexOf(order, format.Audio); if (now + 1 >= order.Length) return SessionResult.Fail("Жоден формат звуку не підійшов. Перевірте гучність телевізора і вкладку «Звук»."); Tv.AudioCodec = order[now + 1]; }
                if (end == "slow") { Tv.MaxKbit = Math.Max(3000, Tv.MaxKbit > 0 && Tv.MaxKbit < format.Kbit ? Tv.MaxKbit : format.Kbit * 6 / 10); Hint = "Мережа не встигає, зменшую якість."; Log.Write("bitrate limit {0} kbit/s", Tv.MaxKbit); }
                Settings.Save();
                if (stop.WaitOne(1500)) return new SessionResult();
            }
            return SessionResult.Fail("Жоден формат не підійшов цьому телевізору" + (lastError.Length > 0 ? " (" + lastError + ")" : "") + ". Спробуйте інший спосіб підключення.", "other");
        }
        finally { try { tv.Stop(); } catch (Exception e) { Log.Write("tv stop: {0}", e.Message); } }
    }

    Outcome Start(Renderer tv, Attempt a, bool firstContact, ref string error)
    {
        var p = pipeline; string features = a.Form.Features(p.Format.Fps);
        var o = new Offer { Source = p, Extension = a.Form.Container == "ps" ? "mpg" : a.Form.Container, Mime = a.Form.Mime, Features = features, Length = a.Length, Stamped = a.Form.Stamped, BackMs = BackMs(a.Form.Container) };
        offer = o; server.Current = o;
        Stage = "Чекаю на телевізор"; if (firstContact) Hint = "Якщо на екрані телевізора з'явився запит, натисніть «Дозволити».";
        for (int i = 1; ; i++)
            try { tv.Play(Url(o), o.Mime, features); break; }
            catch (Exception e)
            {
                Log.Write("tv play, try {0}: {1}", i, e.Message); error = e.Message; var soap = e as SoapException;
                // 714 and 716: the type or the address is refused, so a repeat cannot help. Other errors pass while the TV leaves another source.
                if (i == 3 || (soap != null && (soap.Code == 714 || soap.Code == 716))) return Outcome.Rejected;
                if (stop.WaitOne(2000)) return Outcome.Stopped;
            }

        var clock = Stopwatch.StartNew(); long requestedAt = -1, idleAt = -1; bool playing = false;
        while (!playing)
        {
            if (stop.WaitOne(150)) return Outcome.Stopped;
            if (p.Failure != null) return Outcome.Broken;
            string st = ""; try { st = tv.State(); } catch { }
            long now = clock.ElapsedMilliseconds;
            if (o.Requests > 0 && requestedAt < 0) { requestedAt = now; Hint = ""; Stage = "Телевізор отримує відео"; }
            if (requestedAt < 0) { if (now > (firstContact ? 30000 : 10000)) return Outcome.NoRequest; continue; }
            if (st == "PLAYING" && o.Clients > 0) playing = true;
            // Readers that keep a full connection open are showing the picture even if their state says nothing useful.
            else if (o.Clients > 0 && st != "TRANSITIONING" && st != "STOPPED" && st != "NO_MEDIA_PRESENT" && now - requestedAt > 8000) playing = true;
            bool idle = o.Clients == 0 || st == "STOPPED" || st == "NO_MEDIA_PRESENT"; if (!idle) idleAt = -1; else if (idleAt < 0) idleAt = now;
            if (!playing && ((idleAt >= 0 && now - idleAt > 5000) || now - requestedAt > 15000)) return Outcome.Rejected;
        }

        // TVs report PLAYING up to seconds before the picture moves; the first change of the position is the real start.
        Stage = "Телевізор починає показ"; double sec;
        for (var begin = Stopwatch.StartNew(); begin.Elapsed.TotalSeconds < 8; )
        {
            if (stop.WaitOne(40)) return Outcome.Stopped;
            string text; try { text = tv.Position(out sec); } catch { continue; }
            // Some TVs write the position in a form of their own, so any value other than zero counts as a moving picture.
            if (text.Length == 0 || sec == 0 || text.StartsWith("NOT_") || text.IndexOfAny("123456789".ToCharArray()) < 0 || o.Clients == 0) continue;
            int delay = (int)(DateTime.UtcNow - o.FirstFrame).TotalMilliseconds;
            // Whole-second clocks change only after the first second has been shown.
            if (sec > 0 && sec < 5) delay = Math.Max(300, delay - (int)(sec * 1000));
            int skip = p.Buffer is TsBuffer ? StepsTo(delay, Tv.TargetDelayMs, p.Format.KeyIntervalMs) : 0;
            Log.Write("tv: picture started, delay {0} ms, shortening by {1} ms", delay, skip * p.Format.KeyIntervalMs);
            if (skip > 0) o.PendingSkip = skip;
            delayMs = delay - skip * p.Format.KeyIntervalMs; break;
        }
        return o.Clients > 0 ? Outcome.Playing : Outcome.Rejected;
    }

    // Follows a running stream. Returns why it ended: "stop", "tv", "restart", "slow", or the user's answer.
    string Watch(Renderer tv, ref int resyncs)
    {
        var o = offer; var p = pipeline; Phase = Phase.Playing; Stage = "Екран і звук на телевізорі"; Hint = "";
        var clock = Stopwatch.StartNew(); var playback = new PlaybackClock(5); homeDelayMs = delayMs;
        int idle = 0, lowestLag = int.MaxValue, behind = 0; long lastResync = -120000, countFrom = 0, sentBefore = Interlocked.Read(ref o.Sent);
        for (int tick = 1; !stop.WaitOne(1000); tick++)
        {
            if (p.Failure != null) return "restart";
            string a = answer; answer = "";
            if (a == "ok") { Tv.Confirmed = true; Settings.Save(); } else if (a == "stutter") return "slow"; else if (a.Length > 0) return a;

            // Growing distance of the reader means that the TV has paused and now shows an older picture.
            if (rebase) { rebase = false; playback.Rebase(); lowestLag = int.MaxValue; behind = 0; }
            int lag = o.LagMs; if (tick < 20 || lag < lowestLag) lowestLag = Math.Min(lowestLag, lag);
            int grown = lag - lowestLag;
            if (tick % 3 == 0)
            {
                string st; double sec = -1;
                try { st = tv.State(); tv.Position(out sec); } catch (Exception e) { st = "ERROR " + e.Message; }
                if (st == "PLAYING" || (o.Clients > 0 && (DateTime.UtcNow - o.LastRead).TotalSeconds < 5)) idle = 0; else { idle++; Log.Write("tv: {0}, readers {1}", st, o.Clients); }
                // Stopped with the remote control, switched to another source or turned off.
                if (idle >= 3 && o.Clients == 0) return "tv";
                playback.Feed(clock.Elapsed.TotalSeconds, sec);
            }
            grown = Math.Max(grown, playback.BehindMs);
            behind = grown > 1500 ? behind + 1 : 0;
            if (behind >= 4)
            {
                behind = 0; bool soon = clock.ElapsedMilliseconds - lastResync < 60000; lastResync = clock.ElapsedMilliseconds;
                double taken = (Interlocked.Read(ref o.Sent) - sentBefore) * 8.0 / Math.Max(1, clock.ElapsedMilliseconds - countFrom);
                Log.Write("tv: behind by {0} ms more, takes {1:F0} of {2} kbit/s", grown, taken, p.Format.Kbit);
                // Steadily taking less than is produced is a lack of speed, not a single hiccup; the new rate is set from the measured one.
                if (taken < p.Format.Kbit * 0.9 && p.Format.Steady && Settings.Current.AutoBitrate) { Tv.MaxKbit = (int)(taken * 0.75); return "slow"; }
                resyncs = soon ? resyncs + 1 : 1;
                if (resyncs >= 3 && Settings.Current.AutoBitrate) { resyncs = 0; return "slow"; }
                if (delayMs > 0) delayMs += grown;
                if (Settings.Current.AutoResync && p.Buffer is TsBuffer) { int skip = grown / p.Format.KeyIntervalMs; o.PendingSkip = skip; if (delayMs > 0) delayMs -= skip * p.Format.KeyIntervalMs; }
                playback.Rebase(); lowestLag = int.MaxValue; tick = 0; countFrom = clock.ElapsedMilliseconds; sentBefore = Interlocked.Read(ref o.Sent);
            }
            if (tick % 60 == 0) Log.Write("running: sent {0:F0} MB, readers {1}, lag {2} ms, delay {3} ms", Interlocked.Read(ref o.Sent) / 1e6, o.Clients, o.LagMs, delayMs);
        }
        return "stop";
    }

    // ------------------------------------------------ Google Cast

    SessionResult RunCast()
    {
        server.Allow(Tv.Address);
        var ways = new List<string> { "mkv", "mp4", "hls" }; if (ways.Remove(Tv.GoodVariant)) ways.Insert(0, Tv.GoodVariant);
        if (Tv.Variant != "auto" && ways.Contains(Tv.Variant)) ways = new List<string> { Tv.Variant };
        Phase = Phase.Trying; Steps = ways.Count; Stage = "З'єднуюся з телевізором"; int restarts = 0, silent = 0;
        CastClient cast; try { cast = new CastClient(Tv.Address, Tv.Port); } catch (Exception e) { Log.Write("cast: {0}", e.Message); return SessionResult.Fail("Телевізор не відповідає", "network"); }
        using (cast)
        {
            Stage = "Запускаю програвач на телевізорі";
            try { cast.Launch(stop); } catch (IOException e) { Log.Write("cast: {0}", e.Message); return SessionResult.Fail("Телевізор не запустив програвач Google Cast. Перевірте, чи має він доступ до інтернету.", "other"); }
            if (Report != null) return TuneCast(cast, ways);
            for (int at = 0; at < ways.Count; )
            {
                if (stop.WaitOne(0)) return new SessionResult();
                string way = ways[at]; Step = at + 1; answer = ""; var f = CastFormat(way); int kbit = f.Kbit;
                string bad; bool playing = StartCast(cast, way, f, out bad); if (bad != null) return bad.Length == 0 ? new SessionResult() : SessionResult.Fail(bad);
                var o = offer;
                if (!playing)
                {
                    if (!cast.Open) return SessionResult.Fail("Телевізор закрив з'єднання.");
                    if (o.Requests == 0) silent++; else silent = 0;
                    if (silent > 0 && !Firewall.Allows(Tv.Address, server.Port)) return SessionResult.Fail("Windows не пускає телевізор до програми. Надайте дозвіл і підключіться ще раз.", "firewall");
                    at++; continue;
                }
                Tv.GoodVariant = way; Settings.Remember(Tv); NeedsAnswer = !Tv.Confirmed; Phase = Phase.Playing; Stage = "Екран і звук на телевізорі"; Hint = "";
                string end = "stop"; int stalled = 0;
                while (!stop.WaitOne(1000))
                {
                    if (pipeline.Failure != null) { end = "restart"; break; }
                    if (!cast.Open || cast.PlayerState == "IDLE") { end = cast.IdleReason == "ERROR" ? "restart" : "tv"; break; }
                    string a = answer; answer = ""; if (a == "ok") { Tv.Confirmed = true; Settings.Save(); } else if (a == "stutter") { end = "slow"; break; } else if (a.Length > 0) { end = "next"; break; }
                    try { cast.AskStatus(); } catch (IOException) { end = "tv"; break; }
                    stalled = cast.PlayerState == "BUFFERING" ? stalled + 1 : 0; if (stalled > 12) { end = "restart"; break; }
                }
                NeedsAnswer = false; Log.Write("cast ended: {0}", end);
                if (end == "stop") return new SessionResult();
                if (end == "tv") return SessionResult.Fail("Телевізор припинив показ.");
                if (end == "next") { Tv.GoodVariant = ""; at++; }
                if (end == "slow") { Tv.MaxKbit = Math.Max(2000, kbit * 6 / 10); Settings.Save(); }
                if (end == "restart" && ++restarts > 5) return SessionResult.Fail("Трансляція постійно переривається. Спробуйте нижчу якість або інший спосіб підключення.", "other");
            }
        }
        return SessionResult.Fail("Телевізор не зміг відтворити потік. Спробуйте спосіб «Через браузер».", "other");
    }

    StreamFormat CastFormat(string way)
    {
        int h, fps, kbit; Quality.Resolve(Tv, out h, out fps, out kbit);
        return new StreamFormat { Container = way == "hls" ? "ts" : way, Audio = "aac", Height = h, Fps = fps, Kbit = kbit, KeyIntervalMs = 1000, AudioOffsetMs = Tv.AudioOffsetMs, Steady = false };
    }

    // Loads the stream into the receiver and waits until it plays. bad: a message that ends the session, "" when the user stopped it.
    bool StartCast(CastClient cast, string way, StreamFormat f, out string bad)
    {
        bool hls = way == "hls"; Phase = Phase.Trying; delayMs = -1; WayText = "Google Cast, " + (hls ? "HLS" : way == "mkv" ? "Matroska" : "MP4"); VariantId = way; LengthMode = "";
        bad = Prepare(f, hls ? 4000 : 1000); if (bad != null) return false;
        var o = new Offer { Source = pipeline, Hls = hls, Extension = way, Mime = hls ? "application/x-mpegURL" : way == "mkv" ? "video/x-matroska" : "video/mp4", Length = "chunked", BackMs = 300 };
        offer = o; server.Current = o; Stage = "Чекаю на телевізор"; cast.Load(Url(o), o.Mime, Environment.MachineName, hls);
        for (var clock = Stopwatch.StartNew(); cast.Open && cast.Error == null && clock.Elapsed.TotalSeconds < 20 && !(cast.PlayerState == "IDLE" && cast.IdleReason == "ERROR"); )
        {
            if (stop.WaitOne(200)) { bad = ""; return false; }
            try { cast.AskStatus(); } catch (IOException) { break; }
            double at = cast.Position; if (cast.PlayerState != "PLAYING" || at <= 0.2) continue;
            if (!hls) delayMs = (int)(DateTime.UtcNow - o.FirstFrame).TotalMilliseconds - (int)(at * 1000);
            return true;
        }
        Log.Write("cast: {0} refused ({1} {2} {3}), requests {4}", way, cast.PlayerState, cast.IdleReason, cast.Error, o.Requests);
        return false;
    }

    // ------------------------------------------------ TV browser

    StreamFormat BrowserFormat(bool hls)
    {
        int h, fps, kbit; Quality.Resolve(Tv, out h, out fps, out kbit);
        return new StreamFormat { Container = hls ? "ts" : "mp4", Audio = "aac", Height = h, Fps = fps, Kbit = kbit, KeyIntervalMs = hls ? 1000 : 500, AudioOffsetMs = Tv.AudioOffsetMs, Steady = false };
    }

    string OfferToBrowser(StreamFormat f, bool hls)
    {
        offer = null; server.Current = null; string bad = Prepare(f, hls ? 4000 : 500); if (bad != null) return bad;
        offer = server.Current = new Offer { Source = pipeline, Hls = hls, Extension = "mp4" }; return null;
    }

    SessionResult RunBrowser()
    {
        foreach (string v in Settings.Current.AllowedViewers) server.Allow(v);
        var local = Net.LocalAddresses().FirstOrDefault(); if (local == null) return SessionResult.Fail("Комп'ютер не підключений до мережі.", "network");
        PageUrl = "http://" + local + ":" + server.Port; WayText = "Через браузер"; server.Page = Page;
        Phase = Phase.WaitingViewer; Stage = "Відкрийте цю адресу в браузері телевізора"; Steps = 0;
        if (RemoteOpen.Supported(Tv)) new Thread(() =>
        {
            Hint = "Пробую відкрити сторінку на телевізорі сама. Якщо він запитає дозвіл, погодьтеся.";
            Hint = RemoteOpen.Try(Tv, PageUrl, stop) ? "Телевізор отримав команду відкрити сторінку. Якщо вона не з'явилася, введіть адресу вручну." : "Відкрити автоматично не вдалося. Введіть адресу в браузері телевізора.";
        }) { IsBackground = true }.Start();
        if (Report != null) return TuneBrowser();
        string mode = ""; int failures = 0; var seen = DateTime.MinValue;
        while (!stop.WaitOne(200))
        {
            if (browserMode.Length > 0 && (browserMode != mode || pipeline == null || pipeline.Failure != null))
            {
                if (pipeline != null && pipeline.Failure != null && ++failures > 5) return SessionResult.Fail("Захоплення екрана переривається. Подробиці в журналі.");
                mode = browserMode; bool hls = mode == "hls";
                string bad = OfferToBrowser(BrowserFormat(hls), hls); if (bad != null) return bad.Length == 0 ? new SessionResult() : SessionResult.Fail(bad);
            }
            var o = offer; bool reading = o != null && (o.Clients > 0 || (o.Hls && (DateTime.UtcNow - o.LastRead).TotalSeconds < 6));
            if (reading) { seen = DateTime.UtcNow; if (Phase != Phase.Playing) { Phase = Phase.Playing; Stage = "Екран і звук на телевізорі"; Hint = ""; Settings.Remember(Tv); } }
            else if (Phase == Phase.Playing && (DateTime.UtcNow - seen).TotalSeconds > 8) { Phase = Phase.WaitingViewer; Stage = "Відкрийте цю адресу в браузері телевізора"; }
            if (!reading && o != null && (DateTime.UtcNow - seen).TotalSeconds > 60 && seen != DateTime.MinValue) { browserMode = mode = ""; offer = server.Current = null; pipeline.Dispose(); pipeline = null; SoundState.Restore(); seen = DateTime.MinValue; }
            delayMs = reading && !o.Hls ? (int)(BrowserTarget * 1000) + 250 : -1; if (homeDelayMs < 0) homeDelayMs = delayMs;
        }
        return new SessionResult();
    }

    // Reserve the page keeps in the browser; capture, encoding and transfer add about a quarter of a second.
    double BrowserTarget { get { return tuneTarget > 0 ? tuneTarget : Math.Max(0.2, Tv.TargetDelayMs / 1000.0 - 0.25); } }
    volatile string pageAddress = "";

    static int Number(string query, string name) { int n; return int.TryParse(Regex.Match(query, "[?&]" + name + @"=(\d{1,9})(&|$)").Groups[1].Value, out n) ? n : 0; }

    bool Page(HttpRequest r)
    {
        // A name instead of an address in the Host field means that some web site points at this PC.
        IPAddress host; if (!IPAddress.TryParse(r.Header("Host").Split(':')[0], out host)) return false;
        string path = r.Path.Split('?')[0];
        if (path == "/") { StreamServer.Reply(r, "200 OK", "text/html; charset=utf-8", WebPage.Bytes, "Cache-Control: no-store\r\nX-Frame-Options: DENY\r\n"); return true; }
        if (path == "/state")
        {
            string from = r.Remote.ToString(), reply; var o = offer;
            string wanted = r.Path.Contains("mse=1") ? "mse" : r.Path.Contains("hls=1") ? "hls" : "";
            bool no; lock (refused) no = refused.Contains(from);
            if (no) reply = "{\"state\":\"denied\"}";
            else if (wanted.Length == 0) reply = "{\"state\":\"no\"}";
            else if (!server.IsAllowed(r.Remote)) { if (Viewer.Length == 0) { Viewer = from; Log.Write("page opened by {0}: {1}", from, r.Header("User-Agent")); } reply = "{\"state\":\"ask\"}"; }
            else
            {
                pageAddress = from; pageStops = Number(r.Path, "stops"); pageDropped = Number(r.Path, "drop"); pageShown = Number(r.Path, "shown");
                if (browserMode != wanted && (o == null || o.Clients == 0)) browserMode = wanted;
                if (o == null || o.Hls != (wanted == "hls")) reply = "{\"state\":\"wait\"}";
                else if (o.Hls) reply = "{\"state\":\"play\",\"kind\":\"hls\",\"url\":\"" + o.Path + "\"}";
                else reply = "{\"state\":\"play\",\"kind\":\"mse\",\"url\":\"/ws/" + o.Token + "\",\"codec\":\"" + ((Mp4Buffer)o.Source.Buffer).VideoCodec + "\",\"target\":" + BrowserTarget.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}";
            }
            StreamServer.Reply(r, "200 OK", "application/json", Encoding.UTF8.GetBytes(reply), "Cache-Control: no-store\r\n"); return true;
        }
        var current = offer;
        if (current != null && !current.Hls && path == "/ws/" + current.Token && server.IsAllowed(r.Remote)) { if (WebSockets.Accept(r)) Push(r, current); return true; }
        return false;
    }

    // Sends the fragmented MP4 stream over a WebSocket, starting at the newest keyframe.
    void Push(HttpRequest r, Offer o)
    {
        var buffer = o.Source.Buffer; var chunk = new byte[1 << 17]; Interlocked.Increment(ref o.Clients);
        try
        {
            long pos = buffer.StartPosition(0); if (pos < 0) return;
            WebSockets.Send(r.Stream, buffer.Header, buffer.Header.Length, false);
            while (server.Current == o && !stop.WaitOne(0))
            {
                int n = buffer.Read(pos, chunk, 1000); if (n == 0) break; if (n == -2) continue;
                if (n < 0 || buffer.AgeMs(pos) > 4000) { pos = buffer.StartPosition(0); if (pos < 0) break; Log.Write("page: too slow, skipping ahead"); continue; }
                WebSockets.Send(r.Stream, chunk, n, false);
                pos += n; Interlocked.Add(ref o.Sent, n); o.LastRead = DateTime.UtcNow; o.LagMs = buffer.AgeMs(pos);
            }
        }
        catch (IOException) { }
        finally { Interlocked.Decrement(ref o.Clients); }
    }
}
