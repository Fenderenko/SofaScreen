// Screen capture and encoding: picks a capture method and an encoder that work on this PC and runs ffmpeg.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Win32;

sealed class StreamFormat
{
    // "ts", "mkv", "mp4" or "ps".
    public string Container = "ts", Video = "h264", Audio = "ac3";
    public int Height = 1080, Fps = 60, Kbit = 20000, KeyIntervalMs = 400, AudioOffsetMs;
    // Keeps the rate constant on a still picture. TVs that buffer by size then start after the same short time.
    public bool Steady = true;
    public int Width { get { return Height == 1080 ? 1920 : Height == 720 ? 1280 : Height == 576 || Height == 480 ? 720 : Height * 16 / 9 / 2 * 2; } }
    public string Key { get { return string.Join("/", Container, Video, Audio, Height, Fps, Kbit, KeyIntervalMs, AudioOffsetMs, Steady); } }
    public string Text { get { return Height + "p, " + Fps + " кадрів/с, " + Math.Round(Kbit / 1000.0) + " Мбіт/с"; } }
}

static class Encoders
{
    // Order of preference; libx264 always works but loads the processor.
    public static readonly string[] All = { "h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264" };

    public static string Title(string id)
    {
        switch (id)
        {
            case "h264_nvenc": return "Відеокарта NVIDIA";
            case "h264_qsv": return "Графіка Intel";
            case "h264_amf": return "Відеокарта AMD";
            case "h264_mf": return "Кодувальник Windows";
            default: return "Процесор";
        }
    }

    public static string Arguments(string encoder, StreamFormat f)
    {
        string rate = string.Format(CultureInfo.InvariantCulture, " -b:v {0}k -maxrate {0}k -bufsize {1}k -g {2} -bf 0", f.Kbit, f.Kbit / 2, Math.Max(1, f.Fps * f.KeyIntervalMs / 1000));
        if (f.Video == "mpeg2") return "-c:v mpeg2video -pix_fmt yuv420p" + rate + (f.Steady ? " -minrate " + f.Kbit + "k" : "");
        string level = f.Height <= 720 ? (f.Fps > 30 ? "3.2" : "3.1") : f.Fps > 30 ? "4.2" : "4.1", profile = " -profile:v " + (f.Height <= 720 ? "main" : "high") + " -level " + level;
        switch (encoder)
        {
            case "h264_nvenc": return "-c:v h264_nvenc -preset p5 -tune hq -rc cbr -cbr_padding " + (f.Steady ? 1 : 0) + " -delay 0" + profile + rate;
            case "h264_qsv": return "-c:v h264_qsv -preset veryfast -async_depth 1 -low_delay_brc 1" + profile + rate;
            case "h264_amf": return "-c:v h264_amf -usage lowlatency -quality quality -rc cbr -filler_data " + (f.Steady ? 1 : 0) + profile + rate;
            case "h264_mf": return "-c:v h264_mf -rate_control cbr -scenario live_streaming -profile:v " + (f.Height <= 720 ? 77 : 100) + rate;
            default: return "-c:v libx264 -preset veryfast -tune zerolatency -x264-params \"nal-hrd=" + (f.Steady ? "cbr" : "vbr") + ":repeat-headers=1\"" + profile + rate;
        }
    }

    // Identifies the graphics hardware and drivers the test result belongs to.
    static string Hardware()
    {
        var parts = new List<string>();
        using (var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            if (root != null)
                foreach (string name in root.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
                    try { using (var k = root.OpenSubKey(name)) parts.Add(k.GetValue("DriverDesc") + " " + k.GetValue("DriverVersion")); } catch { }
        return string.Join("; ", parts) + "; " + new FileInfo(Pipeline.Ffmpeg).Length;
    }

    // Being compiled in proves nothing, so each candidate encodes a short clip and must be faster than real time.
    static bool Works(string encoder, StreamFormat f)
    {
        int frames = f.Fps * 2; var watch = Stopwatch.StartNew();
        string args = string.Format("-hide_banner -v error -f lavfi -i testsrc2=s={0}x{1}:r={2} -frames:v {3} -pix_fmt nv12 {4} -f null -", f.Width, f.Height, f.Fps, frames, Arguments(encoder, f));
        using (var p = Process.Start(new ProcessStartInfo(Pipeline.Ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true }))
        {
            var error = new StringBuilder(); p.ErrorDataReceived += (s, e) => { if (e.Data != null && error.Length < 300) error.Append(e.Data).Append(' '); }; p.BeginErrorReadLine();
            if (!p.WaitForExit(8000)) { p.Kill(); Log.Write("encoder {0}: too slow", encoder); return false; }
            bool ok = p.ExitCode == 0 && watch.Elapsed.TotalSeconds < 3;
            Log.Write("encoder {0}: {1}, {2} ms {3}", encoder, ok ? "works" : "not usable", watch.ElapsedMilliseconds, ok ? "" : error.ToString());
            return ok;
        }
    }

    static readonly Dictionary<string, bool> chosen = new Dictionary<string, bool>();

    public static string Choose()
    {
        var s = Settings.Current;
        // A chosen encoder that this PC does not have is replaced by a working one.
        if (s.Encoder != "auto") { if (!chosen.ContainsKey(s.Encoder)) chosen[s.Encoder] = Works(s.Encoder, new StreamFormat()); if (chosen[s.Encoder]) return s.Encoder; }
        string hardware = Hardware();
        if (s.TestedEncoder.Length > 0 && s.TestedOn == hardware) return s.TestedEncoder;
        var f = new StreamFormat();
        string best = All.FirstOrDefault(e => Works(e, f)) ?? "libx264";
        s.TestedEncoder = best; s.TestedOn = hardware; Settings.Save();
        return best;
    }

    // Called when the stored choice stops working, for example after a driver update.
    public static void Forget() { Settings.Current.TestedEncoder = ""; }
}

static class Capture
{
    public static readonly string[] All = { "gfxcapture", "ddagrab", "gdigrab" };
    static int skipped;

    public static string Title(string id) { return id == "gfxcapture" ? "Сучасний (Windows Graphics Capture)" : id == "ddagrab" ? "Швидкий (Desktop Duplication)" : "Сумісний (GDI)"; }

    static int Build()
    {
        using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")) return int.Parse(Convert.ToString(k.GetValue("CurrentBuild")), CultureInfo.InvariantCulture);
    }

    // Before build 20348 Windows Graphics Capture draws a yellow frame around the screen, so it is not the first choice there.
    static string[] Order() { int b = Build(); return b >= 20348 ? All : b >= 18362 ? new[] { "ddagrab", "gfxcapture", "gdigrab" } : new[] { "ddagrab", "gdigrab" }; }

    public static string Choose()
    {
        string set = Settings.Current.Capture;
        if (set != "auto") return set;
        var order = Order(); return order[Math.Min(skipped, order.Length - 1)];
    }

    // Moves to the next method after one has failed to deliver a picture.
    public static bool Next() { if (Settings.Current.Capture != "auto" || skipped >= Order().Length - 1) return false; skipped++; return true; }
    public static void Reset() { skipped = 0; }
}

// Runs one ffmpeg process: screen and sound in, one finished stream in memory out.
sealed class Pipeline : IDisposable
{
    // Next to the program, or in the data folder where the program downloads it when its own folder is not writable.
    public static string Ffmpeg { get { string own = Path.Combine(Settings.ProgramDir, "ffmpeg.exe"); return File.Exists(own) ? own : Path.Combine(Settings.DataDir, "ffmpeg.exe"); } }
    public readonly StreamFormat Format;
    public readonly MediaBuffer Buffer;
    public readonly string EncoderId, CaptureId;
    readonly LoopbackCapture audio;
    readonly Stopwatch age = Stopwatch.StartNew();
    Process ffmpeg;
    long lastTotal; long lastChange;
    // Real time minus the time of the encoded stream, from the progress reports of ffmpeg; the smallest value is the normal start-up offset.
    volatile int encoderLag, lowestLag = int.MaxValue;

    public Pipeline(StreamFormat format)
    {
        Format = format;
        EncoderId = format.Video == "mpeg2" ? "mpeg2video" : Encoders.Choose(); CaptureId = Capture.Choose();
        var s = Settings.Current;
        string device = s.AudioDevice.Length > 0 && AudioDevices.Active().Any(d => d.Id.Equals(s.AudioDevice, StringComparison.OrdinalIgnoreCase)) ? s.AudioDevice : null;
        // Programs play to the default device, so a chosen one becomes the default while the stream runs.
        if (device != null && s.SoundMode != "none") SoundState.UseDevice(device);
        audio = new LoopbackCapture(device, s.SoundMode == "none", s.SoundMode == "tv");
        Buffer = MediaBuffer.Create(format.Container, format.AudioOffsetMs);
        try { audio.Open(); Start(); } catch { Dispose(); throw; }
    }

    public float SoundLevel { get { return audio.Peak; } }
    public int SoundShiftMs { get { return audio.ShiftMs; } set { audio.ShiftMs = value; } }
    public void Tone() { audio.Tone(); }
    public bool PictureIsStill { get { return Buffer.VideoIdleMs > 120; } }

    // How far encoding has fallen behind real time since the start. It grows only when this PC cannot encode fast enough.
    public int EncoderLagMs { get { int low = lowestLag; return low == int.MaxValue ? 0 : encoderLag - low; } }

    // Progress lines are "key=value"; out_time_us is the time of the encoded stream.
    bool Progress(string line)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(line, @"^[a-z0-9_]+=")) return false;
        long us;
        if (line.StartsWith("out_time_us=") && long.TryParse(line.Substring(12), out us) && us > 0)
        {
            int lag = (int)(age.ElapsedMilliseconds - us / 1000); encoderLag = lag;
            // The first seconds include the start of the capture.
            if (age.ElapsedMilliseconds > 4000 && lag < lowestLag) lowestLag = lag;
            if (EncoderLagMs > 500 && age.ElapsedMilliseconds % 10 < 2) Log.Write("encoder is {0} ms behind", EncoderLagMs);
        }
        return true;
    }

    // Null while everything runs, otherwise a short technical reason.
    public string Failure
    {
        get
        {
            if (ffmpeg == null || ffmpeg.HasExited) return "encoder stopped";
            if (audio.Error != null) return audio.Error;
            long now = Buffer.Total;
            if (now != lastTotal) { lastTotal = now; lastChange = age.ElapsedMilliseconds; }
            return age.ElapsedMilliseconds - lastChange > (now == 0 ? 12000 : 6000) ? "no picture from the screen capture" : null;
        }
    }

    // ffmpeg 9.1 dropped the input form of -thread_queue_size and refuses to start when it is given. Probed once per file.
    static string probedFile; static bool inputQueues;
    static bool InputQueues()
    {
        var file = new FileInfo(Ffmpeg); string key = file.FullName + "|" + (file.Exists ? file.Length + "|" + file.LastWriteTimeUtc.Ticks : "");
        lock (typeof(Pipeline))
        {
            if (key == probedFile) return inputQueues;
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(file.FullName, "-hide_banner -v quiet -thread_queue_size 8 -f lavfi -i nullsrc=s=16x16:d=0.1 -f null -") { UseShellExecute = false, CreateNoWindow = true }))
                    if (p.WaitForExit(5000)) inputQueues = p.ExitCode == 0; else { try { p.Kill(); } catch { } inputQueues = false; }
            }
            catch { inputQueues = false; }
            probedFile = key; Log.Write("ffmpeg input queue sizes: {0}", inputQueues ? "accepted" : "left out");
            return inputQueues;
        }
    }

    string Arguments(string pipeName)
    {
        var s = Settings.Current; var f = Format; bool sd = f.Height < 720;
        // SD pictures are anamorphic: the wide picture is made first and then squeezed to 720 columns.
        int w = sd ? f.Height * 16 / 9 / 2 * 2 : f.Width, h = f.Height;
        string matrix = sd ? "smpte170m" : "bt709", input, filters = "";
        string place = s.Fit == "stretch" ? "scale={0}:{1}" : s.Fit == "fill" ? "scale={0}:{1}:force_original_aspect_ratio=increase,crop={0}:{1}" : "scale={0}:{1}:force_original_aspect_ratio=decrease,pad={0}:{1}:(ow-iw)/2:(oh-ih)/2";
        place = string.Format(place, w, h) + ",";
        if (CaptureId == "gfxcapture")
        {
            // It survives fullscreen transitions that end a Desktop Duplication session. The rate is not limited to that of the
            // stream: at 60 it beats against a 144 Hz display and drops every few frames. Scaling is done on the graphics card.
            string size = s.Fit == "fill" ? "" : ":width=" + w + ":height=" + h + ":resize_mode=" + (s.Fit == "stretch" ? "scale" : "scale_aspect");
            input = "-f lavfi -i gfxcapture=monitor_idx=" + s.Screen + ":capture_cursor=" + (s.Cursor ? 1 : 0) + ":max_framerate=240" + size;
            filters = "hwdownload,format=bgra," + (s.Fit == "fill" ? place : "");
        }
        else if (CaptureId == "ddagrab")
        {
            input = "-f lavfi -i ddagrab=output_idx=" + s.Screen + ":draw_mouse=" + (s.Cursor ? 1 : 0) + ":framerate=" + f.Fps;
            filters = "hwdownload,format=bgra," + place;
        }
        else
        {
            var b = System.Windows.Forms.Screen.AllScreens[Math.Min(s.Screen, System.Windows.Forms.Screen.AllScreens.Length - 1)].Bounds;
            input = string.Format("-f gdigrab -framerate {0} -draw_mouse {1} -offset_x {2} -offset_y {3} -video_size {4}x{5} -i desktop", f.Fps, s.Cursor ? 1 : 0, b.X, b.Y, b.Width, b.Height);
            filters = place;
        }
        // The colour conversion runs on the CPU: scale_d3d11 fails on NVIDIA drivers, and encoders given RGB use the BT.601 matrix.
        filters += "scale=" + (sd ? f.Width + ":" + h + ":" : "") + "out_color_matrix=" + (sd ? "bt601" : "bt709") + ":out_range=tv,format=nv12" + (sd ? ",setdar=16/9" : ",setsar=1");
        string sound = f.Audio == "aac" ? "-c:a aac -b:a 192k" : f.Audio == "mp2" ? "-c:a mp2 -b:a 256k" : f.Audio == "mp3" ? "-c:a libmp3lame -b:a 256k" : "-c:a ac3 -b:a 384k";
        string container =
            f.Container == "mp4" ? "-f mp4 -movflags +empty_moov+default_base_moof+frag_keyframe -frag_duration 60000 -flush_packets 1" :
            f.Container == "mkv" ? "-f matroska -live 1 -cluster_time_limit 100 -flush_packets 1" :
            f.Container == "ps" ? "-f vob -muxrate " + (f.Kbit + 1500) * 1000 + " -flush_packets 1" :
            "-f mpegts -mpegts_flags +pat_pmt_at_frames -muxdelay 0 -muxpreload 0 -flush_packets 1";
        bool queues = InputQueues();
        return "-hide_banner -loglevel warning -nostats -progress pipe:2 -stats_period 1 " + (queues ? "-thread_queue_size 64 " : "") + input +
            (queues ? " -thread_queue_size 1024" : "") + " -f f32le -ar " + audio.Rate + " -ac " + audio.Channels + " -i \\\\.\\pipe\\" + pipeName +
            " -map 0:v -map 1:a -vf " + filters + " -fps_mode cfr -r " + f.Fps + " " + Encoders.Arguments(EncoderId, f) +
            " -color_primaries " + matrix + " -color_trc " + matrix + " -colorspace " + matrix + " -color_range tv " + sound + " -ac 2 -ar 48000 " + container + " pipe:1";
    }

    void Start()
    {
        string pipeName = "tvcast_" + Process.GetCurrentProcess().Id + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        var pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 1 << 20);
        string args = Arguments(pipeName);
        Log.Write("ffmpeg {0}", args);
        ffmpeg = new Process { StartInfo = new ProcessStartInfo(Ffmpeg, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
        ffmpeg.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data) && !Progress(e.Data)) Log.Write("ffmpeg: {0}", e.Data); };
        ffmpeg.Start(); ffmpeg.BeginErrorReadLine();
        try { ffmpeg.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
        pipe.BeginWaitForConnection(r =>
        {
            try { pipe.EndWaitForConnection(r); audio.Start(pipe); } catch (Exception e) { Log.Write("pipe: {0}", e.Message); }
        }, null);

        var source = ffmpeg.StandardOutput.BaseStream; var target = Buffer;
        var t = new Thread(() =>
        {
            byte[] data = new byte[1 << 18]; int have = 0, n;
            try
            {
                while ((n = source.Read(data, have, data.Length - have)) > 0)
                {
                    have += n;
                    int taken = target.Append(data, have);
                    if (taken > 0) { System.Buffer.BlockCopy(data, taken, data, 0, have - taken); have -= taken; }
                    // A large keyframe may not fit into the read buffer.
                    if (have == data.Length) Array.Resize(ref data, data.Length * 2);
                }
            }
            catch (Exception e) { Log.Write("reader: {0}", e.Message); }
            target.Close();
            try { pipe.Dispose(); } catch { }
        });
        t.IsBackground = true; t.Priority = ThreadPriority.AboveNormal; t.Start();
    }

    public void Dispose()
    {
        audio.Stop();
        if (ffmpeg != null)
        {
            try { if (!ffmpeg.HasExited) { ffmpeg.Kill(); ffmpeg.WaitForExit(3000); } else Log.Write("ffmpeg exit code {0}", ffmpeg.ExitCode); } catch { }
            ffmpeg.Dispose(); ffmpeg = null;
        }
        Buffer.Close();
    }
}
