// System sound: WASAPI loopback capture, muting of this PC while the TV plays, and restoring of the previous state.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator
{
    [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IntPtr collection);
    [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice
{
    [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
    [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioClient
{
    [PreserveSig] int Initialize(int mode, uint flags, long duration, long period, IntPtr format, IntPtr session);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int mode, IntPtr format, IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong qpc);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}

[ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioRenderClient
{
    [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
    [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioEndpointVolume
{
    void Reserved1(); void Reserved2();
    [PreserveSig] int GetChannelCount(out uint count);
    [PreserveSig] int SetMasterVolumeLevel(float level, IntPtr context);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, IntPtr context);
    [PreserveSig] int GetMasterVolumeLevel(out float level);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    void Reserved3(); void Reserved4(); void Reserved5(); void Reserved6();
    [PreserveSig] int SetMute(int mute, IntPtr context);
    [PreserveSig] int GetMute(out int mute);
}

[ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] class PolicyConfigClient { }

// Undocumented interface used by the Sound control panel; only SetDefaultEndpoint is called.
[ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPolicyConfig
{
    void Reserved1(); void Reserved2(); void Reserved3(); void Reserved4(); void Reserved5();
    void Reserved6(); void Reserved7(); void Reserved8(); void Reserved9(); void Reserved10();
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
}

sealed class AudioDevice
{
    public string Id, Name, Adapter;
    public bool IsCable { get { return Name.StartsWith("CABLE", StringComparison.OrdinalIgnoreCase); } }
    public string Label { get { return Adapter.Length > 0 ? Name + " (" + Adapter + ")" : Name; } }
}

static class AudioDevices
{
    const string RenderKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render";
    const string NameValue = "{a45c254e-df1c-4efd-8020-67d146a850e0},2", AdapterValue = "{b3f8fa53-0004-438e-9003-51a46e139bfc},6";
    const string IdPrefix = "{0.0.0.00000000}.";

    public static IMMDevice Open(string id)
    {
        IMMDevice device;
        var all = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        int hr = id == null ? all.GetDefaultAudioEndpoint(0, 1, out device) : all.GetDevice(id, out device);
        return hr == 0 ? device : null;
    }

    public static string DefaultId()
    {
        var device = Open(null); string id;
        return device != null && device.GetId(out id) == 0 ? id : null;
    }

    public static List<AudioDevice> Active()
    {
        var list = new List<AudioDevice>();
        using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var root = hive.OpenSubKey(RenderKey))
            if (root != null)
                foreach (string guid in root.GetSubKeyNames())
                    using (var dev = root.OpenSubKey(guid))
                    using (var props = dev.OpenSubKey("Properties"))
                        if (props != null && Convert.ToInt32(dev.GetValue("DeviceState", 0)) == 1)
                            list.Add(new AudioDevice { Id = IdPrefix + guid, Name = Convert.ToString(props.GetValue(NameValue, "")), Adapter = Convert.ToString(props.GetValue(AdapterValue, "")) });
        return list;
    }

    public static bool SetDefault(string id)
    {
        var policy = (IPolicyConfig)new PolicyConfigClient();
        // Console and multimedia roles only: the communications device stays as the user set it.
        bool ok = policy.SetDefaultEndpoint(id, 0) == 0 & policy.SetDefaultEndpoint(id, 1) == 0;
        Log.Write("default audio device -> {0}: {1}", id, ok ? "ok" : "failed");
        return ok;
    }

    public static IAudioEndpointVolume Volume(string id)
    {
        var device = Open(id); if (device == null) return null;
        Guid iid = typeof(IAudioEndpointVolume).GUID; object o;
        return device.Activate(ref iid, 23, IntPtr.Zero, out o) == 0 ? (IAudioEndpointVolume)o : null;
    }
}

// Changes made to the sound of this PC. They are written to a file first, so that a crash can be undone at the next start.
sealed class SoundState
{
    public string PreviousDefault, Chosen, MutedId;
    static readonly string path = Path.Combine(Settings.DataDir, "sound-restore.json");
    static readonly object gate = new object();

    static SoundState Read() { try { return File.Exists(path) ? new JavaScriptSerializer().Deserialize<SoundState>(File.ReadAllText(path)) : null; } catch { return null; } }
    void Write() { File.WriteAllText(path, new JavaScriptSerializer().Serialize(this)); }

    public static void UseDevice(string id)
    {
        lock (gate)
        {
            string now = AudioDevices.DefaultId();
            if (now == id) return;
            var s = Read() ?? new SoundState();
            if (s.PreviousDefault == null) s.PreviousDefault = now;
            s.Chosen = id; s.Write();
            AudioDevices.SetDefault(id);
        }
    }

    public static void Mute(string id)
    {
        lock (gate)
        {
            var v = AudioDevices.Volume(id); int muted;
            if (v == null || v.GetMute(out muted) != 0 || muted != 0) return;
            var s = Read() ?? new SoundState();
            // A second device can be muted after the default device changes; the first one is released at once.
            if (s.MutedId != null && s.MutedId != id) Unmute(s.MutedId);
            s.MutedId = id; s.Write();
            v.SetMute(1, IntPtr.Zero);
            Log.Write("this PC is muted ({0})", id);
        }
    }

    static void Unmute(string id)
    {
        var v = AudioDevices.Volume(id);
        if (v != null) v.SetMute(0, IntPtr.Zero);
        Log.Write("sound on this PC is back ({0})", id);
    }

    public static void Restore()
    {
        lock (gate)
        {
            var s = Read(); if (s == null) return;
            try
            {
                if (s.MutedId != null) Unmute(s.MutedId);
                // Leave the choice alone if the user has picked another device in the meantime.
                if (s.PreviousDefault != null && AudioDevices.DefaultId() == s.Chosen && AudioDevices.Active().Any(d => d.Id.Equals(s.PreviousDefault, StringComparison.OrdinalIgnoreCase))) AudioDevices.SetDefault(s.PreviousDefault);
                File.Delete(path);
            }
            catch (Exception e) { Log.Write("sound restore: {0}", e.Message); }
        }
    }
}

// Captures what is played on one endpoint and writes gap-free PCM to the encoder. Without a device it writes silence.
sealed class LoopbackCapture
{
    readonly string fixedId; readonly bool silent, mute;
    string openId;
    volatile bool running;
    Thread thread;
    public int Rate = 48000, Channels = 2;
    public string Error;
    volatile float peak;
    public float Peak { get { return peak; } }
    // Extra delay of the sound in milliseconds on top of the fixed offset of the stream; it can change while running.
    // Raising it inserts silence; lowering it drops sound, and the encoder then holds the picture back by as much.
    public volatile int ShiftMs;
    // Stream frame at which the test tone starts, -1 when none is due.
    long toneAt = -1;
    const int ToneMs = 80;
    readonly Stopwatch clock = new Stopwatch();
    IAudioClient capture, keepAlive;
    IAudioCaptureClient reader; IAudioRenderClient silence; uint silenceSize;

    // id null follows the default device. muteThisPc silences the captured device; loopback still receives the sound.
    public LoopbackCapture(string id, bool noSound, bool muteThisPc) { fixedId = id; silent = noSound; mute = muteThisPc; }

    static IAudioClient Activate(IMMDevice device)
    {
        Guid iid = typeof(IAudioClient).GUID; object o;
        Marshal.ThrowExceptionForHR(device.Activate(ref iid, 23, IntPtr.Zero, out o));
        return (IAudioClient)o;
    }

    public void Open()
    {
        if (silent || !OpenDevice(true)) Log.Write("audio: {0}", silent ? "sound is off" : "no output device, sending silence");
    }

    // Returns false when there is no usable device or its format differs from the one the encoder was started with.
    bool OpenDevice(bool first)
    {
        CloseDevice();
        string id = fixedId ?? AudioDevices.DefaultId(); if (id == null) return false;
        var device = AudioDevices.Open(id); if (device == null) return false;
        IntPtr format; object o; Guid iid;
        var c = Activate(device);
        Marshal.ThrowExceptionForHR(c.GetMixFormat(out format));
        int channels = Marshal.ReadInt16(format, 2), rate = Marshal.ReadInt32(format, 4);
        if (Marshal.ReadInt16(format, 14) != 32) throw new InvalidOperationException("Unexpected mix format");
        if (!first && (channels != Channels || rate != Rate)) return false;
        Channels = channels; Rate = rate;
        Marshal.ThrowExceptionForHR(c.Initialize(0, 0x00020000, 5000000, 0, format, IntPtr.Zero));
        // Loopback delivers nothing while the endpoint is idle; a silent render stream keeps it running.
        var k = Activate(device);
        Marshal.ThrowExceptionForHR(k.Initialize(0, 0, 5000000, 0, format, IntPtr.Zero));
        iid = typeof(IAudioCaptureClient).GUID; Marshal.ThrowExceptionForHR(c.GetService(ref iid, out o)); reader = (IAudioCaptureClient)o;
        iid = typeof(IAudioRenderClient).GUID; Marshal.ThrowExceptionForHR(k.GetService(ref iid, out o)); silence = (IAudioRenderClient)o;
        k.GetBufferSize(out silenceSize);
        capture = c; keepAlive = k; openId = id;
        if (mute) SoundState.Mute(id);
        Log.Write("audio: loopback {0} Hz, {1} ch, {2}", Rate, Channels, id);
        return true;
    }

    void CloseDevice()
    {
        try { if (capture != null) capture.Stop(); if (keepAlive != null) keepAlive.Stop(); } catch { }
        capture = null; keepAlive = null; reader = null; silence = null; openId = null;
    }

    public void Start(Stream output)
    {
        running = true;
        thread = new Thread(() => { try { Run(output); } catch (Exception e) { if (running) { Error = e.Message; Log.Write("audio: {0}", e.Message); } } finally { CloseDevice(); } });
        thread.IsBackground = true; thread.Priority = ThreadPriority.Highest;
        thread.Start();
    }

    public void Stop() { running = false; if (thread != null) thread.Join(1000); else CloseDevice(); }

    void Run(Stream output)
    {
        int frameBytes = Channels * 4, slack = Rate / 25;
        byte[] buffer = new byte[Rate * frameBytes];
        long inserted = 0, dropped = 0; written = 0;
        if (capture != null) { FillSilence(); keepAlive.Start(); capture.Start(); }
        clock.Restart(); long checkAt = 1000;
        while (running)
        {
            if (clock.ElapsedMilliseconds > checkAt)
            {
                checkAt = clock.ElapsedMilliseconds + 1000; peak *= 0.5f;
                if (!silent && fixedId == null && AudioDevices.DefaultId() != openId) Reopen();
            }
            try
            {
                uint next = 0;
                if (capture != null) { FillSilence(); Marshal.ThrowExceptionForHR(reader.GetNextPacketSize(out next)); }
                if (next > 0)
                {
                    IntPtr data; uint frames, flags; ulong pos, qpc;
                    Marshal.ThrowExceptionForHR(reader.GetBuffer(out data, out frames, out flags, out pos, out qpc));
                    int bytes = (int)frames * frameBytes;
                    if ((flags & 2) != 0) Array.Clear(buffer, 0, bytes); else Marshal.Copy(data, buffer, 0, bytes);
                    reader.ReleaseBuffer(frames);
                    // Video timestamps follow the system clock, so audio that runs ahead of it is dropped.
                    if (written > Expected() + slack) { dropped += frames; continue; }
                    Emit(output, buffer, (int)frames);
                    continue;
                }
            }
            // A removed or reconfigured device; the encoder keeps getting silence until a device can be opened again.
            catch (COMException e) { Log.Write("audio device lost: {0:X8}", e.ErrorCode); CloseDevice(); }
            long missing = Expected() - written;
            if (missing > slack * (capture == null ? 1 : 2))
            {
                int n = (int)Math.Min(missing, Rate / 2);
                Array.Clear(buffer, 0, n * frameBytes);
                Emit(output, buffer, n); inserted += n;
            }
            Thread.Sleep(4);
        }
        Log.Write("audio: {0} frames, {1} inserted, {2} dropped", written, inserted, dropped);
    }

    void Reopen()
    {
        try
        {
            if (OpenDevice(false)) { FillSilence(); keepAlive.Start(); capture.Start(); }
            else if (AudioDevices.DefaultId() != null) Error = "audio format changed";
        }
        catch (Exception e) { Log.Write("audio reopen: {0}", e.Message); CloseDevice(); }
        if (Error != null) throw new IOException(Error);
    }

    void Measure(byte[] b, int count)
    {
        float max = peak;
        for (int i = 0; i + 4 <= count; i += 16) { float v = Math.Abs(BitConverter.ToSingle(b, i)); if (v > max) max = v; }
        peak = max;
    }

    long written;

    // Stream frame that belongs to this moment.
    long Expected() { return (long)(clock.Elapsed.TotalSeconds * Rate) + (long)ShiftMs * Rate / 1000; }

    // Puts a short tone into the sound at the present moment of the stream. It does not pass the Windows mixer,
    // which delays other sound by about one period, so that period is added.
    public void Tone() { if (clock.IsRunning) Interlocked.Exchange(ref toneAt, Expected() + Rate / 100); }

    void Emit(Stream output, byte[] buffer, int frames)
    {
        long at = Interlocked.Read(ref toneAt), length = (long)Rate * ToneMs / 1000;
        if (at >= 0 && at < written + frames && at + length > written)
        {
            int fade = Rate / 400;
            for (long f = Math.Max(written, at); f < Math.Min(written + frames, at + length); f++)
            {
                long d = f - at; float v = (float)(0.45 * Math.Sin(2 * Math.PI * 1000 * d / Rate) * Math.Min(1.0, Math.Min(d, length - d) / (double)fade));
                for (int c = 0; c < Channels; c++) { int o = (int)(f - written) * Channels * 4 + c * 4; byte[] x = BitConverter.GetBytes(BitConverter.ToSingle(buffer, o) * 0.3f + v); Buffer.BlockCopy(x, 0, buffer, o, 4); }
            }
            if (at + length <= written + frames) Interlocked.CompareExchange(ref toneAt, -1, at);
        }
        Measure(buffer, frames * Channels * 4);
        output.Write(buffer, 0, frames * Channels * 4);
        written += frames;
    }

    void FillSilence()
    {
        uint padding; IntPtr p;
        if (keepAlive.GetCurrentPadding(out padding) != 0 || silenceSize - padding < silenceSize / 4) return;
        if (silence.GetBuffer(silenceSize - padding, out p) == 0) silence.ReleaseBuffer(silenceSize - padding, 2);
    }
}
