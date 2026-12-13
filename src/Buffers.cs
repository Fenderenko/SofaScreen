// Ring buffers that hold the most recent part of a live stream and know where a new reader may start.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

abstract class MediaBuffer
{
    public struct Key { public long Position, Time, Pts; }

    readonly byte[] ring;
    protected readonly List<Key> keys = new List<Key>();
    protected readonly object gate = new object();
    protected readonly Stopwatch clock = Stopwatch.StartNew();
    protected long total;
    long lastVideo;
    bool closed;
    // Initialisation data every reader needs before the live part; null until known, empty when the format has none.
    public byte[] Header { get; protected set; }

    protected MediaBuffer(int size) { ring = new byte[size]; }

    public static MediaBuffer Create(string container, int audioOffsetMs)
    {
        if (container == "mp4") return new Mp4Buffer(audioOffsetMs);
        if (container == "mkv") return new MkvBuffer(audioOffsetMs);
        if (container == "ps") return new PsBuffer();
        return new TsBuffer(audioOffsetMs);
    }

    // Consumes whole units from the start of data and returns how many bytes were taken.
    public abstract int Append(byte[] data, int count);

    protected void Publish(byte[] data, int offset, int count)
    {
        for (int done = 0; done < count; )
        {
            int at = (int)((total + done) % ring.Length), n = Math.Min(count - done, ring.Length - at);
            Buffer.BlockCopy(data, offset + done, ring, at, n); done += n;
        }
        total += count;
        while (keys.Count > 0 && keys[0].Position < total - ring.Length) keys.RemoveAt(0);
        Monitor.PulseAll(gate);
    }

    protected void AddKey(long position, long pts) { keys.Add(new Key { Position = position, Time = clock.ElapsedMilliseconds, Pts = pts }); }
    protected void MarkVideo() { Interlocked.Exchange(ref lastVideo, clock.ElapsedMilliseconds); }

    // Time since the encoder last produced a picture.
    public long VideoIdleMs { get { return clock.ElapsedMilliseconds - Interlocked.Read(ref lastVideo); } }
    public long Total { get { lock (gate) return total; } }
    public void Close() { lock (gate) { closed = true; Monitor.PulseAll(gate); } }
    public bool Closed { get { lock (gate) return closed; } }
    public int BufferedMs { get { lock (gate) return keys.Count == 0 ? 0 : (int)(clock.ElapsedMilliseconds - keys[0].Time); } }

    // Age in milliseconds of the newest keyframe at or before the position.
    public int AgeMs(long position)
    {
        lock (gate)
        {
            for (int i = keys.Count - 1; i >= 0; i--) if (keys[i].Position <= position) return (int)(clock.ElapsedMilliseconds - keys[i].Time);
            return -1;
        }
    }

    // Position of the newest keyframe that is at least backMs old, or the oldest one available.
    public long StartPosition(int backMs)
    {
        lock (gate)
        {
            while (keys.Count == 0 && !closed) Monitor.Wait(gate, 500);
            if (closed) return -1;
            for (int i = keys.Count - 1; i >= 0; i--) if (clock.ElapsedMilliseconds - keys[i].Time >= backMs) return keys[i].Position;
            return keys[0].Position;
        }
    }

    // Finds the first keyframe at or after the position and the one "ahead" keyframes later, waiting until both exist.
    public bool FindKeys(long position, int ahead, out Key from, out Key to)
    {
        from = to = new Key();
        lock (gate)
        {
            while (!closed)
            {
                int i = keys.FindIndex(k => k.Position >= position);
                if (i >= 0 && i + ahead < keys.Count) { from = keys[i]; to = keys[i + ahead]; return true; }
                Monitor.Wait(gate, 500);
            }
            return false;
        }
    }

    // Finds the first keyframe at or after the position and the one "back" keyframes before it, or the oldest one available.
    public bool FindBack(long position, int back, out Key from, out Key to)
    {
        Key next; from = to = new Key(); if (!FindKeys(position, 0, out from, out next)) return false;
        long at = from.Position; lock (gate) { int i = keys.FindIndex(k => k.Position == at); if (i < 0) return false; to = keys[Math.Max(0, i - back)]; return true; }
    }

    public Key[] Keys { get { lock (gate) return keys.ToArray(); } }

    // Returns 0 when the stream has ended, -1 when the reader fell too far behind and -2 when the wait was interrupted by the timeout.
    public int Read(long position, byte[] target, int timeoutMs = 5000)
    {
        lock (gate)
        {
            var wait = Stopwatch.StartNew();
            while (position >= total && !closed) { if (wait.ElapsedMilliseconds > timeoutMs) return -2; Monitor.Wait(gate, 250); }
            if (closed) return 0;
            if (position < total - ring.Length) return -1;
            int at = (int)(position % ring.Length), n = (int)Math.Min(Math.Min(target.Length, total - position), ring.Length - at);
            Buffer.BlockCopy(ring, at, target, 0, n);
            return n;
        }
    }

    public byte[] Copy(long from, long to)
    {
        var result = new byte[to - from]; var part = new byte[65536]; long at = from;
        while (at < to)
        {
            int n = Read(at, part); if (n <= 0) return null;
            n = (int)Math.Min(n, to - at); Buffer.BlockCopy(part, 0, result, (int)(at - from), n); at += n;
        }
        return result;
    }
}

// ---------------------------------------------------------------- MPEG transport stream

sealed class TsBuffer : MediaBuffer
{
    public const int Packet = 188, VideoPid = 0x100, AudioPid = 0x101;
    readonly long audioShift, clockShift;
    long lastPat;

    // The correction of the constant offset between the capture start of sound and picture is applied to the finished
    // stream: an input offset makes ffmpeg pause the video capture while it waits for the other stream.
    public TsBuffer(int audioOffsetMs) : base(Packet * 340000)
    {
        Header = new byte[0];
        audioShift = audioOffsetMs * 90L;
        // The program clock is moved back as well, so that advanced sound still arrives before it is due.
        clockShift = audioShift < 0 ? audioShift - 9000 : 0;
    }

    public override int Append(byte[] data, int count)
    {
        int whole = count - count % Packet;
        lock (gate)
        {
            for (int o = 0; o < whole; o += Packet)
            {
                int pid = (data[o + 1] & 0x1F) << 8 | data[o + 2];
                if (pid == VideoPid && clockShift != 0) TsEditor.AddPcr(data, o, clockShift);
                if (pid == AudioPid && audioShift != 0) TsEditor.AddPts(data, o, audioShift);
                if (pid == VideoPid) MarkVideo();
                if (pid == 0) lastPat = total + o;
                // Random access indicator on a payload start marks a keyframe; playback starts at the PAT before it.
                else if (pid == VideoPid && (data[o + 1] & 0x40) != 0 && (data[o + 3] & 0x20) != 0 && data[o + 4] > 0 && (data[o + 5] & 0x40) != 0)
                    AddKey(lastPat, TsEditor.ReadPts(data, o));
            }
            Publish(data, 0, whole);
        }
        return whole;
    }
}

// Keeps timestamps and continuity counters seamless for one connection after part of the stream has been left out.
sealed class TsEditor
{
    const int Packet = TsBuffer.Packet, VideoPid = TsBuffer.VideoPid, AudioPid = TsBuffer.AudioPid, NullPid = 0x1FFF;
    readonly int[] counters = new int[8192];
    long shift, lastAudio = -1;
    bool dropAudio;
    long clock27, sinceClock;

    public TsEditor() { for (int i = 0; i < counters.Length; i++) counters[i] = -1; }

    // Ticks of the 90 kHz clock to subtract from everything that follows.
    public void Skip(long ticks) { shift += ticks; }

    static int PesStart(byte[] b, int o)
    {
        if ((b[o + 1] & 0x40) == 0 || (b[o + 3] & 0x10) == 0) return -1;
        int p = o + 4 + ((b[o + 3] & 0x20) != 0 ? 1 + b[o + 4] : 0);
        return p + 14 <= o + Packet && b[p] == 0 && b[p + 1] == 0 && b[p + 2] == 1 && (b[p + 7] & 0x80) != 0 ? p + 9 : -1;
    }

    static long Get(byte[] b, int p) { return (long)(b[p] >> 1 & 7) << 30 | (long)b[p + 1] << 22 | (long)(b[p + 2] >> 1) << 15 | (long)b[p + 3] << 7 | (long)(b[p + 4] >> 1); }

    static void Set(byte[] b, int p, long v)
    {
        b[p] = (byte)((long)(b[p] & 0xF0) | (v >> 29 & 0x0E) | 1L); b[p + 1] = (byte)(v >> 22);
        b[p + 2] = (byte)((v >> 14 & 0xFE) | 1L); b[p + 3] = (byte)(v >> 7); b[p + 4] = (byte)((v << 1 & 0xFE) | 1L);
    }

    public static long ReadPts(byte[] b, int o) { int p = PesStart(b, o); return p < 0 ? -1 : Get(b, p); }

    public static void AddPts(byte[] b, int o, long delta)
    {
        int p = PesStart(b, o); if (p < 0) return;
        Set(b, p, Math.Max(0, Get(b, p) + delta));
        // Pictures with a decoding time of their own carry it right after the presentation time.
        if ((b[p - 2] & 0x40) != 0 && p + 10 <= o + Packet) Set(b, p + 5, Math.Max(0, Get(b, p + 5) + delta));
    }

    static bool HasPcr(byte[] b, int o) { return (b[o + 3] & 0x20) != 0 && b[o + 4] >= 7 && (b[o + 5] & 0x10) != 0; }
    static long GetPcr(byte[] b, int c) { return (long)b[c] << 25 | (long)b[c + 1] << 17 | (long)b[c + 2] << 9 | (long)b[c + 3] << 1 | (long)(b[c + 4] >> 7); }

    public static void AddPcr(byte[] b, int o, long delta)
    {
        if (!HasPcr(b, o)) return;
        int c = o + 6; long v = Math.Max(0, GetPcr(b, c) + delta);
        b[c] = (byte)(v >> 25); b[c + 1] = (byte)(v >> 17); b[c + 2] = (byte)(v >> 9); b[c + 3] = (byte)(v >> 1);
        b[c + 4] = (byte)((v & 1) << 7 | (long)(b[c + 4] & 0x7F));
    }

    public void Process(byte[] b, int count)
    {
        for (int o = 0; o + Packet <= count; o += Packet)
        {
            int pid = (b[o + 1] & 0x1F) << 8 | b[o + 2];
            if (shift != 0) { AddPcr(b, o, -shift); if (pid == VideoPid || pid == AudioPid) AddPts(b, o, -shift); }
            if (pid == AudioPid)
            {
                long pts = ReadPts(b, o);
                // Sound is cut at a frame boundary of its own, so the first frame after a cut may overlap the last one sent.
                if (pts >= 0) { dropAudio = lastAudio >= 0 && pts < lastAudio + 1500; if (!dropAudio) lastAudio = pts; }
                if (dropAudio) { b[o + 1] = NullPid >> 8; b[o + 2] = NullPid & 0xFF; b[o + 3] = 0x10; continue; }
            }
            if ((b[o + 3] & 0x10) == 0 || pid == NullPid) continue;
            int next = counters[pid] < 0 ? b[o + 3] & 0x0F : counters[pid] + 1 & 0x0F;
            counters[pid] = next;
            b[o + 3] = (byte)(b[o + 3] & 0xF0 | next);
        }
    }

    // Converts to 192-byte packets: each one gets a 30-bit arrival time of the 27 MHz clock, interpolated between PCRs.
    public int Stamp(byte[] b, int count, byte[] target, int kbit)
    {
        int n = 0;
        for (int o = 0; o + Packet <= count; o += Packet, n += 192)
        {
            if (HasPcr(b, o)) { clock27 = GetPcr(b, o + 6) * 300; sinceClock = 0; }
            long t = clock27 + sinceClock * 8 * 27000 / Math.Max(1, kbit); sinceClock += Packet;
            target[n] = (byte)(t >> 24 & 0x3F); target[n + 1] = (byte)(t >> 16); target[n + 2] = (byte)(t >> 8); target[n + 3] = (byte)t;
            Buffer.BlockCopy(b, o, target, n + 4, Packet);
        }
        return n;
    }
}

// ---------------------------------------------------------------- fragmented MP4

sealed class Mp4Buffer : MediaBuffer
{
    readonly int audioOffsetMs;
    readonly MemoryStream init = new MemoryStream();
    uint videoTrack = 1, audioTrack = 2, audioScale = 48000;
    byte[] fragment; int fragmentSize; bool fragmentIsKey;
    // Codec string for MediaSource, read from the decoder configuration.
    public string VideoCodec = "avc1.640028";

    public Mp4Buffer(int offset) : base(32 << 20) { audioOffsetMs = offset; }

    static uint U32(byte[] b, int o) { return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }
    static string Type(byte[] b, int o) { return new string(new[] { (char)b[o + 4], (char)b[o + 5], (char)b[o + 6], (char)b[o + 7] }); }

    static IEnumerable<KeyValuePair<string, int[]>> Boxes(byte[] b, int from, int to)
    {
        while (from + 8 <= to)
        {
            int size = (int)U32(b, from); if (size < 8 || from + size > to) yield break;
            yield return new KeyValuePair<string, int[]>(Type(b, from), new[] { from + 8, from + size });
            from += size;
        }
    }

    static int[] Find(byte[] b, int from, int to, params string[] path)
    {
        foreach (string name in path)
        {
            var hit = Boxes(b, from, to).FirstOrDefault(x => x.Key == name); if (hit.Value == null) return null;
            from = hit.Value[0]; to = hit.Value[1];
        }
        return new[] { from, to };
    }

    public override int Append(byte[] data, int count)
    {
        int o = 0;
        while (o + 8 <= count)
        {
            int size = (int)U32(data, o); if (size < 8) throw new InvalidDataException("bad mp4 box");
            if (o + size > count) break;
            string type = Type(data, o);
            if (Header == null)
            {
                init.Write(data, o, size);
                if (type == "moov") { ReadMovie(data, o + 8, o + size); lock (gate) { Header = init.ToArray(); Monitor.PulseAll(gate); } }
            }
            else if (type == "moof") { fragment = new byte[size]; fragmentSize = size; Buffer.BlockCopy(data, o, fragment, 0, size); fragmentIsKey = ReadFragment(fragment); }
            else if (type == "mdat" && fragment != null)
                lock (gate)
                {
                    if (fragmentIsKey) AddKey(total, 0);
                    Publish(fragment, 0, fragmentSize); Publish(data, o, size); fragment = null;
                }
            o += size;
        }
        return o;
    }

    void ReadMovie(byte[] b, int from, int to)
    {
        foreach (var trak in Boxes(b, from, to).Where(x => x.Key == "trak"))
        {
            var tkhd = Find(b, trak.Value[0], trak.Value[1], "tkhd"); var hdlr = Find(b, trak.Value[0], trak.Value[1], "mdia", "hdlr"); var mdhd = Find(b, trak.Value[0], trak.Value[1], "mdia", "mdhd");
            uint id = U32(b, tkhd[0] + (b[tkhd[0]] == 1 ? 20 : 12)), scale = U32(b, mdhd[0] + (b[mdhd[0]] == 1 ? 20 : 12));
            bool video = b[hdlr[0] + 8] == 'v';
            if (video) videoTrack = id; else { audioTrack = id; audioScale = scale; }
        }
        for (int i = from; i + 8 < to; i++) if (b[i] == 'a' && b[i + 1] == 'v' && b[i + 2] == 'c' && b[i + 3] == 'C') { VideoCodec = "avc1." + b[i + 5].ToString("x2") + b[i + 6].ToString("x2") + b[i + 7].ToString("x2"); break; }
    }

    // Applies the sound offset and reports whether the fragment starts with a keyframe.
    bool ReadFragment(byte[] b)
    {
        bool key = false;
        foreach (var traf in Boxes(b, 8, b.Length).Where(x => x.Key == "traf"))
        {
            int from = traf.Value[0], to = traf.Value[1];
            var tfhd = Find(b, from, to, "tfhd"); uint track = U32(b, tfhd[0] + 4), hf = U32(b, tfhd[0]) & 0xFFFFFF;
            if (track == audioTrack)
            {
                var tfdt = Find(b, from, to, "tfdt"); if (tfdt == null) continue;
                bool wide = b[tfdt[0]] == 1; int p = tfdt[0] + 4;
                long t = wide ? (long)U32(b, p) << 32 | U32(b, p + 4) : U32(b, p);
                t = Math.Max(0, t + audioOffsetMs * (long)audioScale / 1000);
                for (int i = 0, n = wide ? 8 : 4; i < n; i++) b[p + i] = (byte)(t >> (n - 1 - i) * 8);
            }
            if (track != videoTrack) continue;
            MarkVideo();
            var trun = Find(b, from, to, "trun"); if (trun == null) continue;
            uint rf = U32(b, trun[0]) & 0xFFFFFF, flags = 0x10000; int q = trun[0] + 8 + ((rf & 1) != 0 ? 4 : 0);
            if ((rf & 4) != 0) flags = U32(b, q);
            else if ((rf & 0x400) != 0) flags = U32(b, q + ((rf & 0x100) != 0 ? 4 : 0) + ((rf & 0x200) != 0 ? 4 : 0));
            else if ((hf & 0x20) != 0) flags = U32(b, tfhd[0] + 8 + ((hf & 1) != 0 ? 8 : 0) + ((hf & 2) != 0 ? 4 : 0) + ((hf & 8) != 0 ? 4 : 0) + ((hf & 0x10) != 0 ? 4 : 0));
            // sample_is_non_sync_sample
            key = (flags & 0x10000) == 0;
        }
        return key;
    }
}

// ---------------------------------------------------------------- Matroska

sealed class MkvBuffer : MediaBuffer
{
    const uint Ebml = 0x1A45DFA3, Segment = 0x18538067, Cluster = 0x1F43B675, SimpleBlock = 0xA3;
    readonly int audioOffsetMs;
    readonly MemoryStream init = new MemoryStream();

    public MkvBuffer(int offset) : base(48 << 20) { audioOffsetMs = offset; }

    // Reads an element id and size; returns the header length, 0 when more data is needed. Size is -1 when unknown.
    static int Element(byte[] b, int o, int end, out uint id, out long size)
    {
        id = 0; size = 0; if (o >= end) return 0;
        int n = 1; while (n <= 4 && (b[o] & 0x80 >> n - 1) == 0) n++;
        if (n > 4) throw new InvalidDataException("bad mkv element");
        if (o + n >= end) return 0;
        for (int i = 0; i < n; i++) id = id << 8 | b[o + i];
        int p = o + n, m = 1; while (m <= 8 && (b[p] & 0x80 >> m - 1) == 0) m++;
        if (m > 8) throw new InvalidDataException("bad mkv size");
        if (p + m > end) return 0;
        size = b[p] & (0xFF >> m); bool unknown = size == 0xFF >> m;
        for (int i = 1; i < m; i++) { size = size << 8 | b[p + i]; unknown &= b[p + i] == 0xFF; }
        if (unknown) size = -1;
        return n + m;
    }

    public override int Append(byte[] data, int count)
    {
        int o = 0;
        while (true)
        {
            uint id; long size; int head = Element(data, o, count, out id, out size);
            if (head == 0) break;
            // The segment never ends in a live stream; its children follow directly.
            if (id == Segment) { init.Write(data, o, head); o += head; continue; }
            if (size < 0) throw new InvalidDataException("mkv element of unknown size");
            if (o + head + size > count) break;
            int length = head + (int)size;
            if (id == Cluster)
            {
                if (Header == null) lock (gate) Header = init.ToArray();
                bool key = ReadCluster(data, o + head, o + length);
                lock (gate) { if (key) AddKey(total, 0); Publish(data, o, length); }
            }
            else if (Header == null) init.Write(data, o, length);
            o += length;
        }
        return o;
    }

    bool ReadCluster(byte[] b, int from, int to)
    {
        bool key = false, seen = false;
        while (from < to)
        {
            uint id; long size; int head = Element(b, from, to, out id, out size); if (head == 0 || size < 0) break;
            int p = from + head;
            // Block layout: track number, signed relative time in milliseconds, flags.
            if (id == SimpleBlock && size > 4)
            {
                if (b[p] == 0x81) { MarkVideo(); if (!seen) { key = (b[p + 3] & 0x80) != 0; seen = true; } }
                else if (audioOffsetMs != 0)
                {
                    int t = Math.Max(short.MinValue, Math.Min(short.MaxValue, (short)(b[p + 1] << 8 | b[p + 2]) + audioOffsetMs));
                    b[p + 1] = (byte)(t >> 8); b[p + 2] = (byte)t;
                }
            }
            from = p + (int)size;
        }
        return key;
    }
}

// ---------------------------------------------------------------- MPEG program stream

sealed class PsBuffer : MediaBuffer
{
    public PsBuffer() : base(32 << 20) { Header = new byte[0]; }

    static int NextPack(byte[] b, int from, int end)
    {
        for (int i = from; i + 4 <= end; i++) if (b[i] == 0 && b[i + 1] == 0 && b[i + 2] == 1 && b[i + 3] == 0xBA) return i;
        return -1;
    }

    public override int Append(byte[] data, int count)
    {
        int o = 0;
        while (true)
        {
            int next = NextPack(data, o + 4, count); if (next < 0) return o;
            bool key = false;
            // A sequence header precedes every intra picture.
            for (int i = o + 4; i + 4 <= next && !key; i++) key = data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 && data[i + 3] == 0xB3;
            lock (gate) { MarkVideo(); if (key) AddKey(total, 0); Publish(data, o, next - o); }
            o = next;
        }
    }
}
