// Finds the best picture quality and the shortest steady delay for one TV, one way of connection and one network.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using System.Threading;

// Stored outcome of one test.
public sealed class TuneResult
{
    public string TvId = "", TvName = "", Kind = "", Link = "", When = "", Network = "";
    // How the TV is connected as the user said: "кабель", "Wi-Fi" or "" when not known. Encoder: title of the one used.
    public string TvLink = "", Encoder = "";
    public int Height, Fps, Kbit, DelayMs;
    public string Variant = "", Length = "";
    // Steady: the last check ran without a single stop. DelayTested: the delay was tried out, not derived from the network.
    public bool Steady, DelayTested;
    // Some trouble came from this PC, which could not encode in time.
    public bool PcSlow;

    public string Way { get { return Kind == "cast" ? "Google Cast" : Kind == "browser" ? "Браузер" : "DLNA"; } }
    public string LinkText { get { return "комп'ютер: " + Link + (TvLink.Length > 0 ? ", телевізор: " + TvLink : ""); } }
    public string QualityText { get { return Height + "p, " + Fps + " кадрів/с, " + Math.Round(Kbit / 1000.0) + " Мбіт/с"; } }

    public void ApplyTo(TvProfile tv)
    {
        tv.Quality = "custom"; tv.Height = Height; tv.Fps = Fps; tv.Kbit = Kbit; tv.MaxKbit = 0;
        tv.Delay = "custom"; tv.DelayMs = DelayMs; tv.TunedLink = Link; tv.TunedTvLink = TvLink; tv.PresetId = "";
        if (Variant.Length > 0) { tv.GoodVariant = Variant; tv.GoodLength = Length; tv.Confirmed = true; }
    }
}

sealed class TuneRow { public string Text, Result; public bool Good; }

// Progress of a running test, read by the window.
sealed class TuneReport
{
    readonly List<TuneRow> rows = new List<TuneRow>();
    public volatile string Stage = "Готуюся"; public volatile int Percent;
    public TuneResult Result;
    // Set by the user when the picture is missing or breaks during the current check.
    public volatile bool Complaint;
    public volatile bool PcSlow;
    public void Add(string text, string result, bool good) { lock (rows) rows.Add(new TuneRow { Text = text, Result = result, Good = good }); Log.Write("tune: {0}: {1}", text, result); }
    public TuneRow[] Rows { get { lock (rows) return rows.ToArray(); } }
}

// State of the connection between this PC and a TV.
sealed class NetworkCheck
{
    public string Link = ""; public long LinkMbit; public int PingMs = -1, WorstMs = -1, LostPercent;
    public bool Good { get { return Link == "кабель" && LostPercent == 0 && WorstMs < 40; } }
    public string Text { get { return "комп'ютер: " + Link + (PingMs < 0 ? "" : ", відгук " + Math.Max(1, PingMs) + " мс, найгірший " + Math.Max(1, WorstMs) + " мс" + (LostPercent > 0 ? ", втрат " + LostPercent + "%" : "")); } }

    static NetworkInterface Adapter(string host)
    {
        try { var own = Net.LocalAddressFor(host.Length > 0 ? host : "192.168.0.1"); return NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(own))); } catch { return null; }
    }

    // "кабель" or "Wi-Fi": how this PC is connected to the network of the TV.
    public static string LinkTo(string host) { var n = Adapter(host); return n != null && n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : "кабель"; }

    public static NetworkCheck Measure(string host, WaitHandle stop)
    {
        var r = new NetworkCheck { Link = LinkTo(host) }; var n = Adapter(host); if (n != null) r.LinkMbit = n.Speed / 1000000;
        if (host.Length == 0) return r;
        var times = new List<long>(); int sent = 0;
        using (var ping = new Ping())
            for (; sent < 60 && !stop.WaitOne(40); sent++)
            {
                try { var a = ping.Send(host, 800, new byte[1200]); if (a.Status == IPStatus.Success) times.Add(a.RoundtripTime); } catch (PingException) { }
                // Some TVs never answer; the test then relies on the stream alone.
                if (sent == 5 && times.Count == 0) return r;
            }
        if (times.Count == 0) return r;
        r.PingMs = (int)times.Average(); r.WorstMs = (int)times.Max(); r.LostPercent = (sent - times.Count) * 100 / Math.Max(1, sent);
        return r;
    }
}

// Follows the position a TV reports and tells how far its playback has fallen behind real time.
sealed class PlaybackClock
{
    readonly List<double[]> raw = new List<double[]>();
    readonly int window;
    // 0: not known yet, 1: plain time, 2: form used by Sony TVs of 2013 to 2017.
    int form; double origin = double.NaN, total; long previous = -1;
    readonly Queue<double> offsets = new Queue<double>();

    public PlaybackClock(int samplesInWindow) { window = samplesInWindow; }
    public bool Ready { get { return !double.IsNaN(origin); } }
    public int BehindMs { get; private set; }

    // Those TVs multiply the position by a constant modulo 99 hours. Undoing it gives a counter of 242.19 units a second.
    const long Period = 22275; const double UnitsPerSecond = 242.19; static readonly long Inverse = FindInverse();
    static long FindInverse() { for (long i = 1; i < Period; i++) if (1504 * i % Period == 1) return i; return 0; }
    static long Units(double v) { return (long)v / 16 % Period * Inverse % Period; }

    public void Rebase() { origin = double.NaN; offsets.Clear(); BehindMs = 0; }

    public void Feed(double wall, double seconds)
    {
        if (seconds < 0) return;
        if (form == 0)
        {
            raw.Add(new[] { wall, seconds }); double span = wall - raw[0][0]; if (span < 4 || raw.Count < 4) return;
            double speed = (seconds - raw[0][1]) / span, units = 0;
            for (int i = 1; i < raw.Count; i++) units += (Units(raw[i][1]) - Units(raw[i - 1][1]) + Period) % Period;
            bool coded = raw.All(x => x[1] % 16 == 0) && Math.Abs(units / span - UnitsPerSecond) < 50;
            form = coded ? 2 : speed > 0.7 && speed < 1.3 ? 1 : 0;
            if (form == 0) { raw.RemoveAt(0); return; }
        }
        double position = seconds;
        if (form == 2)
        {
            if (seconds % 16 != 0) return;
            long n = Units(seconds); if (previous >= 0) { long step = (n - previous + Period) % Period; if (step < Period / 2) total += step / UnitsPerSecond; }
            previous = n; position = total;
        }
        // Positions change in jumps of up to a second, so the largest value of the last samples is the exact one.
        offsets.Enqueue(position - wall); if (offsets.Count > window) offsets.Dequeue();
        if (offsets.Count < window) return;
        double now = offsets.Max(); if (double.IsNaN(origin)) origin = now;
        BehindMs = (int)((origin - now) * 1000);
    }
}

sealed partial class LiveSession
{
    // Not null: this session tests settings on a copy of the profile instead of showing the screen for its own sake.
    public TuneReport Report;
    // Statistics sent by the page in a TV browser: total of stops, dropped and shown pictures.
    volatile int pageStops, pageDropped, pageShown;
    double tuneTarget = -1;
    PlaybackClock tuneClock; Stopwatch tuneWall;
    const string PcSlow = "комп'ютер не встигає стискати відео";

    static int[][] Ladder(bool dlna)
    {
        return dlna
            ? new[] { new[] { 1080, 60, 45000 }, new[] { 1080, 60, 30000 }, new[] { 1080, 60, 20000 }, new[] { 1080, 30, 20000 }, new[] { 1080, 30, 12000 }, new[] { 720, 30, 8000 }, new[] { 720, 30, 5000 } }
            : new[] { new[] { 1080, 60, 20000 }, new[] { 1080, 60, 12000 }, new[] { 1080, 30, 8000 }, new[] { 720, 30, 5000 }, new[] { 720, 30, 3000 } };
    }

    void Use(int[] q) { Tv.Quality = "custom"; Tv.Height = q[0]; Tv.Fps = q[1]; Tv.Kbit = q[2]; Tv.MaxKbit = 0; }

    // Rate the TV took during the last check, and the highest rate worth trying after a check the network could not carry.
    int trialKbit, ceilingKbit = int.MaxValue;

    void Measured(long sentBefore, Stopwatch watch, string trouble)
    {
        var o = offer; if (o == null) return;
        trialKbit = (int)((Interlocked.Read(ref o.Sent) - sentBefore) * 8 / Math.Max(1, watch.ElapsedMilliseconds));
        // A stream close to what the network carries needs a long reserve, so only 80% of a rate that failed is used, as during a show.
        bool network = trouble != null && trouble != PcSlow && trouble != "ви повідомили про збій" && trouble != "показ не почався" && trouble != "захоплення екрана перервалося";
        if (network && trialKbit > 1000) ceilingKbit = Math.Min(ceilingKbit, trialKbit * 8 / 10);
    }

    // The bitrate between a failed and a steady step with the same picture size and rate; 0 when there is nothing to refine.
    int Between(StreamFormat failed, StreamFormat steady)
    {
        if (failed == null || steady == null || failed.Height != steady.Height || failed.Fps != steady.Fps) return 0;
        int high = Math.Min(failed.Kbit, ceilingKbit); if (high - steady.Kbit < 5000) return 0;
        return (high + steady.Kbit) / 2000 * 1000;
    }

    // Records a check; a trouble caused by the encoder of this PC is marked for the advice in the result.
    void Note(string text, string trouble)
    {
        if (trouble == PcSlow) Report.PcSlow = true;
        Report.Add(text, trouble ?? "без зупинок", trouble == null);
    }

    void Finish(StreamFormat f, NetworkCheck net, int delay, bool steady, bool delayTested)
    {
        Report.Percent = 100; Report.Stage = "Готово";
        Report.Result = new TuneResult
        {
            TvId = Tv.Id, TvName = Tv.Label, Kind = Tv.Kind, Link = net.Link, TvLink = Tv.TvLink, Network = net.Text, When = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            Height = f.Height, Fps = f.Fps, Kbit = f.Kbit, DelayMs = (int)Math.Round(delay / 100.0, MidpointRounding.AwayFromZero) * 100, Variant = Tv.GoodVariant, Length = Tv.GoodLength, Steady = steady, DelayTested = delayTested,
            Encoder = pipeline != null ? Encoders.Title(pipeline.EncoderId) : "", PcSlow = Report.PcSlow
        };
        Log.Write("tune: result {0}, delay {1} ms, steady {2}, encoder {3}, pc slow {4}", f.Text, Report.Result.DelayMs, steady, Report.Result.Encoder, Report.PcSlow);
    }

    NetworkCheck CheckNetwork(string host)
    {
        Report.Stage = "Перевіряю мережу"; Report.Percent = 3;
        var net = NetworkCheck.Measure(host, stop); Report.Add("Мережа", net.Text, net.LostPercent < 3 && net.WorstMs < 150);
        if (Tv.TvLink.Length > 0) Report.Add("Телевізор", "підключений: " + Tv.TvLink, true);
        return net;
    }

    // Both ends on a cable and no losses: short pauses are not expected, so no reserve is added.
    bool SteadyLink(NetworkCheck net) { return net.Good && Tv.TvLink != "Wi-Fi"; }

    // Delay to recommend when the TV gives no way to find the shortest steady one.
    int SafeDelay(NetworkCheck net) { return SteadyLink(net) ? 1000 : net.LostPercent > 0 || net.WorstMs > 150 ? 4000 : 2000; }

    static string SecondsText(int ms) { return (ms / 1000.0).ToString("0.0", CultureInfo.GetCultureInfo("uk-UA")) + " с"; }

    // ------------------------------------------------ DLNA

    // Watches the running stream. Returns null when it stayed steady, "" when the user stopped the test, otherwise what went wrong.
    string Observe(Renderer tv, int seconds, int from, int to)
    {
        var o = offer; var p = pipeline; var clock = tuneClock; var begin = Stopwatch.StartNew(); int lowest = int.MaxValue, away = 0, idle = 0; Report.Complaint = false;
        for (int tick = 0; begin.Elapsed.TotalSeconds < seconds; tick++)
        {
            if (stop.WaitOne(250)) return "";
            Report.Percent = from + (int)((to - from) * begin.Elapsed.TotalSeconds / seconds);
            if (Report.Complaint) { Report.Complaint = false; return "ви повідомили про збій"; }
            if (p.Failure != null) return "захоплення екрана перервалося";
            // Checked before the TV: a late encoder also makes the TV stop, but the cause is here.
            if (p.EncoderLagMs > 500) return PcSlow;
            away = o.Clients == 0 ? away + 1 : 0; if (away > 8) return "телевізор перестав читати";
            int lag = o.LagMs; lowest = Math.Min(lowest, lag); if (begin.Elapsed.TotalSeconds > 2 && lag - lowest > 1500) return "мережа або телевізор не встигає";
            double sec = -1; try { tv.Position(out sec); } catch { }
            clock.Feed(tuneWall.Elapsed.TotalSeconds, sec);
            if (clock.BehindMs > 300) return p.EncoderLagMs > 250 ? PcSlow : "зупинка на " + SecondsText(clock.BehindMs);
            if (tick % 4 != 3) continue;
            string st = "PLAYING"; try { st = tv.State(); } catch { }
            idle = st == "PLAYING" ? 0 : idle + 1; if (idle >= 2) return st == "TRANSITIONING" ? "телевізор підвантажує" : "телевізор зупинив показ";
        }
        return null;
    }

    SessionResult NoFetch()
    {
        return Firewall.Allows(Tv.Address, server.Port) ? SessionResult.Fail("Телевізор приймає команду, але не забирає відео.", "power")
            : SessionResult.Fail("Windows не пускає телевізор до програми. Надайте дозвіл і підключіться ще раз.", "firewall");
    }

    // Starts one quality and watches it for 20 seconds. Returns null when it was steady, otherwise the trouble;
    // end is set when the session has to end, because the user stopped it or the TV does not take the stream.
    string Trial(Renderer tv, Attempt good, StreamFormat f, int from, int to, ref int unanswered, out SessionResult end)
    {
        end = null; var outcome = Outcome.Rejected; string error = "";
        for (int n = 0; n < 2 && outcome != Outcome.Playing; n++)
        {
            Report.Stage = "Перевіряю якість: " + f.Text; Report.Percent = from; Phase = Phase.Trying; delayMs = -1;
            string bad = Prepare(f, BackMs(good.Form.Container)); if (bad != null) { end = bad.Length == 0 ? new SessionResult() : SessionResult.Fail(bad); return ""; }
            outcome = Start(tv, good, false, ref error); Log.Write("tune: {0} {1}: {2}", good, f.Text, outcome);
            if (outcome == Outcome.Stopped) { end = new SessionResult(); return ""; }
            unanswered = outcome == Outcome.NoRequest ? unanswered + 1 : 0; if (unanswered >= 3) { end = NoFetch(); return ""; }
            if (outcome != Outcome.Playing && stop.WaitOne(1000)) { end = new SessionResult(); return ""; }
        }
        if (outcome != Outcome.Playing) return "показ не почався";
        Phase = Phase.Playing; tuneClock = new PlaybackClock(8); tuneWall = Stopwatch.StartNew(); long sent = Interlocked.Read(ref offer.Sent);
        string trouble = Observe(tv, 20, from, to); if (trouble == "") end = new SessionResult(); else Measured(sent, tuneWall, trouble);
        return trouble;
    }

    void Rest(Renderer tv) { try { tv.Stop(); } catch { } stop.WaitOne(1500); }

    SessionResult TuneDlna(Renderer tv)
    {
        var net = CheckNetwork(Tv.Address); if (stop.WaitOne(0)) return new SessionResult();
        Attempt good = null; string error = ""; var tested = new HashSet<string>(); int unanswered = 0; Tv.Delay = "custom"; Tv.DelayMs = 2000;
        // The form the TV understands is found with the ordinary quality, because a too demanding one would hide a suitable form.
        foreach (var a in Attempt.Plan(Tv))
        {
            if (Tv.Confirmed && a.Form.Id == Tv.GoodVariant) { good = a; break; }
            Report.Stage = "Шукаю формат, який розуміє телевізор: " + a.Form.Title; Report.Percent = 5; Phase = Phase.Trying; delayMs = -1;
            string bad = Prepare(a.Format(Tv), BackMs(a.Form.Container)); if (bad != null) return bad.Length == 0 ? new SessionResult() : SessionResult.Fail(bad);
            var first = Start(tv, a, !Tv.Confirmed, ref error); Log.Write("tune: {0}: {1}", a, first);
            if (first == Outcome.Stopped) return new SessionResult();
            if (first == Outcome.Playing) { good = a; Tv.GoodVariant = a.Form.Id; Tv.GoodLength = a.Length; break; }
            unanswered = first == Outcome.NoRequest ? unanswered + 1 : 0; if (unanswered >= 3) return NoFetch();
            if (stop.WaitOne(1000)) return new SessionResult();
        }
        if (good == null) return SessionResult.Fail("Жоден формат не підійшов цьому телевізору. Спробуйте інший спосіб підключення.", "other");
        Report.Add("Формат", good.Form.Title, true);

        var ladder = Ladder(true); StreamFormat chosen = null, failed = null, last = null; SessionResult end; bool running = false;
        for (int i = 0; i < ladder.Length && chosen == null; i++)
        {
            Use(ladder[i]); var f = good.Format(Tv);
            // The limits of the form make some steps equal.
            if (!tested.Add(f.Key)) continue; last = f;
            string trouble = Trial(tv, good, f, 5 + i * 40 / ladder.Length, 5 + (i + 1) * 40 / ladder.Length, ref unanswered, out end); if (end != null) return end;
            Note(f.Text, trouble);
            if (trouble == null) { chosen = f; running = true; } else { failed = f; Rest(tv); }
        }
        if (chosen == null)
        {
            if (last == null) return SessionResult.Fail("Телевізор не почав показ жодного разу.", "other");
            Finish(last, net, 4000, false, false); return new SessionResult();
        }

        // The steps are far apart, so the bitrate between the last failed and the first steady one is tried as well.
        for (int n = 0, mid; n < 2 && (mid = Between(failed, chosen)) > 0 && !Report.PcSlow; n++)
        {
            Use(new[] { chosen.Height, chosen.Fps, mid }); var f = good.Format(Tv); Rest(tv);
            string trouble = Trial(tv, good, f, 45 + n * 5, 50 + n * 5, ref unanswered, out end); if (end != null) return end;
            Note("Уточнення: " + f.Text, trouble);
            if (trouble == null) { chosen = f; running = true; } else { failed = f; running = false; }
        }
        if (!running)
        {
            Use(new[] { chosen.Height, chosen.Fps, chosen.Kbit }); Rest(tv);
            string trouble = Trial(tv, good, chosen, 55, 57, ref unanswered, out end); if (end != null) return end;
            if (trouble != null) { Note(chosen.Text + " ще раз", trouble); Finish(chosen, net, SafeDelay(net), false, false); return new SessionResult(); }
        }

        var clock = tuneClock;
        bool measurable = clock.Ready && delayMs > 0 && pipeline.Buffer is TsBuffer;
        if (!measurable) { Report.Add("Затримка", "телевізор не повідомляє її точно, тому вибрано за станом мережі", true); Finish(chosen, net, Math.Max(SafeDelay(net), 1000), true, false); return new SessionResult(); }

        // The delay is shortened step by step while the stream keeps running, until the TV runs out of data.
        int interval = chosen.KeyIntervalMs, best = delayMs, percent = 58;
        while (delayMs - interval >= 500)
        {
            int aim = delayMs - interval; Report.Stage = "Перевіряю затримку " + SecondsText(aim); if (!ChangeDelay(aim)) break;
            string trouble = Observe(tv, 14, percent, percent = Math.Min(80, percent + 7)); if (trouble == "") return new SessionResult();
            Note("Затримка " + SecondsText(aim), trouble);
            if (trouble != null) { delayMs += Math.Max(0, clock.BehindMs); break; }
            best = delayMs;
        }
        // Wireless links have pauses that a short test does not meet, so one more step is kept in reserve.
        int target = SteadyLink(net) ? best : best + interval; bool steady = false;
        for (int i = 0; i < 4 && !steady; i++)
        {
            Report.Stage = "Остаточна перевірка із затримкою " + SecondsText(target); if (Math.Abs(target - delayMs) >= interval / 2) ChangeDelay(target);
            if (stop.WaitOne(3000)) return new SessionResult(); clock.Rebase();
            string trouble = Observe(tv, 40, 80, 99); if (trouble == "") return new SessionResult();
            Note("40 секунд із затримкою " + SecondsText(target), trouble);
            if (trouble == null) steady = true; else { delayMs += Math.Max(0, clock.BehindMs); target += interval; }
            if (offer.Clients == 0) break;
        }
        Finish(chosen, net, target, steady, true); return new SessionResult();
    }

    // ------------------------------------------------ Google Cast

    // Plays one quality for 25 seconds. Returns null when steady, "" when the session has to end (end is then set).
    string CastTrial(CastClient cast, List<string> ways, ref string good, StreamFormat[] played, int from, int to, out SessionResult end)
    {
        end = null; bool playing = false; StreamFormat f = null;
        foreach (string way in good != null ? new List<string> { good } : ways)
        {
            f = CastFormat(way); Report.Stage = "Перевіряю якість: " + f.Text; Report.Percent = from; string bad;
            playing = StartCast(cast, way, f, out bad); if (bad != null) { end = bad.Length == 0 ? new SessionResult() : SessionResult.Fail(bad); return ""; }
            if (playing) { good = way; Tv.GoodVariant = way; break; }
            if (!cast.Open) { end = SessionResult.Fail("Телевізор закрив з'єднання."); return ""; }
        }
        played[0] = f;
        if (good == null) { end = SessionResult.Fail("Телевізор не зміг відтворити потік. Спробуйте спосіб «Через браузер».", "other"); return ""; }
        if (!playing) return "показ не почався";
        Phase = Phase.Playing; if (stop.WaitOne(4000)) { end = new SessionResult(); return ""; } Report.Complaint = false;
        string trouble = CastWatch(cast, from, to, out end); return trouble;
    }

    string CastWatch(CastClient cast, int from, int to, out SessionResult end)
    {
        end = null; int stalls = 0; double start = cast.Position; var run = Stopwatch.StartNew(); long sent = Interlocked.Read(ref offer.Sent); string trouble = null;
        while (trouble == null && run.Elapsed.TotalSeconds < 25)
        {
            if (stop.WaitOne(500)) { end = new SessionResult(); return ""; }
            Report.Percent = from + (int)((to - from) * run.Elapsed.TotalSeconds / 25);
            try { cast.AskStatus(); } catch (IOException) { }
            if (!cast.Open) { end = SessionResult.Fail("Телевізор закрив з'єднання."); return ""; }
            if (Report.Complaint) trouble = "ви повідомили про збій";
            else if (pipeline.Failure != null) trouble = "захоплення екрана перервалося";
            else if (pipeline.EncoderLagMs > 500) trouble = PcSlow;
            else if (cast.PlayerState == "BUFFERING" && ++stalls > 1) trouble = "телевізор підвантажує";
            else if (cast.PlayerState == "IDLE") trouble = "телевізор зупинив показ";
            else if (run.Elapsed.TotalSeconds > 10 && run.Elapsed.TotalSeconds - (cast.Position - start) > 2.5) trouble = "відтворення відстає";
        }
        Measured(sent, run, trouble); return trouble;
    }

    SessionResult TuneCast(CastClient cast, List<string> ways)
    {
        var net = CheckNetwork(Tv.Address); string good = null; var ladder = Ladder(false); StreamFormat chosen = null, failed = null, last = null; int lastDelay = 2000;
        var played = new StreamFormat[1]; SessionResult end;
        for (int i = 0; i < ladder.Length && chosen == null; i++)
        {
            Use(ladder[i]);
            string trouble = CastTrial(cast, ways, ref good, played, 5 + i * 70 / ladder.Length, 5 + (i + 1) * 70 / ladder.Length, out end); if (end != null) return end;
            last = played[0]; Note(last.Text, trouble); if (delayMs > 0) lastDelay = delayMs;
            if (trouble == null) chosen = last; else failed = last;
        }
        if (chosen == null) { Finish(last, net, lastDelay, false, false); return new SessionResult(); }
        for (int n = 0, mid; n < 2 && (mid = Between(failed, chosen)) > 0 && !Report.PcSlow; n++)
        {
            Use(new[] { chosen.Height, chosen.Fps, mid });
            string trouble = CastTrial(cast, ways, ref good, played, 78 + n * 10, 88 + n * 10, out end); if (end != null) return end;
            Note("Уточнення: " + played[0].Text, trouble); if (trouble == null) { chosen = played[0]; if (delayMs > 0) lastDelay = delayMs; } else failed = played[0];
        }
        Report.Add("Затримка", lastDelay > 0 ? "близько " + SecondsText(lastDelay) + ", її визначає сам телевізор" : "її визначає сам телевізор", true);
        Finish(chosen, net, lastDelay, true, false); return new SessionResult();
    }

    // ------------------------------------------------ TV browser

    // Runs in the place of the normal loop once a permitted page has told what it can play.
    SessionResult TuneBrowser()
    {
        Phase = Phase.WaitingViewer; while (browserMode.Length == 0) if (stop.WaitOne(200)) return new SessionResult();
        var net = CheckNetwork(pageAddress); bool hls = browserMode == "hls"; var ladder = Ladder(false); StreamFormat f = null, chosen = null, failed = null;
        for (int i = 0; i < ladder.Length && chosen == null; i++)
        {
            Use(ladder[i]); f = BrowserFormat(hls);
            string trouble = PageTrial(f, hls, 5 + i * 45 / ladder.Length, 5 + (i + 1) * 45 / ladder.Length); if (trouble == "") return new SessionResult();
            Note(f.Text, trouble); if (trouble == null) chosen = f; else failed = f;
        }
        for (int n = 0, mid; chosen != null && n < 2 && (mid = Between(failed, chosen)) > 0 && !Report.PcSlow; n++)
        {
            Use(new[] { chosen.Height, chosen.Fps, mid }); var m = BrowserFormat(hls);
            string trouble = PageTrial(m, hls, 50 + n * 5, 55 + n * 5); if (trouble == "") return new SessionResult();
            Note("Уточнення: " + m.Text, trouble); if (trouble == null) chosen = m; else failed = m;
        }
        bool steady = chosen != null; if (!steady) chosen = f;
        if (steady && pipeline.Format.Key != chosen.Key) { string again = PageTrial(chosen, hls, 60, 62); if (again == "") return new SessionResult(); }
        double best = 1; bool tried = false;
        if (steady && !hls)
            foreach (double t in new[] { 0.6, 0.35, 0.2 })
            {
                tuneTarget = t; tried = true; string name = "Затримка " + SecondsText((int)(t * 1000) + 250); Report.Stage = name; if (stop.WaitOne(4000)) return new SessionResult();
                string trouble = WatchPage(14, 63, 95); if (trouble == "") return new SessionResult();
                Note(name, trouble); if (trouble != null) break; best = t;
            }
        if (!SteadyLink(net) && best < 0.6) best = best < 0.3 ? 0.35 : 0.6;
        tuneTarget = -1; Finish(chosen, net, hls ? 4000 : (int)(best * 1000) + 250, steady, tried); return new SessionResult();
    }

    // Offers one quality to the page and watches it. Returns null when steady, "" when the user stopped the test.
    string PageTrial(StreamFormat f, bool hls, int from, int to)
    {
        tuneTarget = 1; Report.Percent = from; Report.Stage = "Перевіряю якість: " + f.Text;
        string bad = OfferToBrowser(f, hls); if (bad != null) return bad.Length == 0 ? "" : bad;
        for (int wait = 0; offer.Sent == 0 && wait < 100; wait++) if (stop.WaitOne(200)) return "";
        if (offer.Sent == 0) return "сторінка не почала показ";
        Phase = Phase.Playing; if (stop.WaitOne(5000)) return "";
        long sent = Interlocked.Read(ref offer.Sent); var run = Stopwatch.StartNew();
        string trouble = WatchPage(18, from, to); if (trouble != "") Measured(sent, run, trouble); return trouble;
    }

    string WatchPage(int seconds, int from, int to)
    {
        int stops = pageStops, dropped = pageDropped, shown = pageShown; Report.Complaint = false; var run = Stopwatch.StartNew();
        while (run.Elapsed.TotalSeconds < seconds)
        {
            if (stop.WaitOne(250)) return ""; Report.Percent = from + (int)((to - from) * run.Elapsed.TotalSeconds / seconds);
            if (Report.Complaint) return "ви повідомили про збій"; if (pipeline.Failure != null) return "захоплення екрана перервалося";
            if (pipeline.EncoderLagMs > 500) return PcSlow;
            if (pageStops > stops + 1) return "зображення зупинялося";
            if ((DateTime.UtcNow - offer.LastRead).TotalSeconds > 8) return "сторінка перестала читати";
        }
        // The browser skips pictures when the TV is too slow to decode them.
        int all = pageShown - shown; return all > 100 && (pageDropped - dropped) * 100 / all > 8 ? "телевізор пропускає кадри" : null;
    }
}