// Windows integration: firewall rule, Miracast, start with Windows, and the helper window for still pictures.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

// The inbound rule that lets TVs fetch the stream: this program only, a few ports, the local network only.
static class Firewall
{
    const string RuleName = "SofaScreen";
    public const int PortCount = 10;
    static string Program { get { return Application.ExecutablePath; } }
    static dynamic Policy() { return Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2")); }

    // Elevated part, started as "/firewall <first port>". Rules left for this program are removed first, because a blocking
    // rule, which Windows creates when its own question is dismissed, wins over an allowing one.
    public static int Apply(string firstPort)
    {
        ushort port; if (!ushort.TryParse(firstPort, out port) || port < 1024 || port > 65000) return 2;
        dynamic policy = Policy(); bool isPublic = ((int)policy.CurrentProfileTypes & 4) != 0;
        var old = new List<string>();
        foreach (dynamic r in policy.Rules) if (string.Equals((string)r.ApplicationName, Program, StringComparison.OrdinalIgnoreCase)) old.Add((string)r.Name);
        foreach (string name in old.Distinct()) Netsh("delete rule name=\"" + name + "\" program=\"" + Program + "\"");
        return Netsh("add rule name=\"" + RuleName + "\" dir=in action=allow program=\"" + Program + "\" protocol=TCP localport=" + port + "-" + (port + PortCount - 1) + " remoteip=LocalSubnet profile=private" + (isPublic ? ",public" : ""));
    }

    static int Netsh(string arguments)
    {
        using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), "advfirewall firewall " + arguments) { UseShellExecute = false, CreateNoWindow = true })) { p.WaitForExit(); return p.ExitCode; }
    }

    static bool Covers(string ports, int port)
    {
        if (string.IsNullOrEmpty(ports) || ports == "*") return true;
        foreach (string part in ports.Split(',')) { var b = part.Split('-'); int from, to; if (int.TryParse(b[0], out from) && int.TryParse(b[b.Length - 1], out to) && port >= from && port <= to) return true; }
        return false;
    }

    // Address null asks about the whole local network. Windows reports a single address as "a", "a/mask" or "a-a".
    public static bool Allows(string address, int port)
    {
        // Traffic to this PC itself never reaches the firewall.
        IPAddress own; if (address != null && IPAddress.TryParse(address, out own) && (IPAddress.IsLoopback(own) || Net.LocalAddresses().Contains(own))) return true;
        try
        {
            dynamic policy = Policy(); int current = policy.CurrentProfileTypes; bool active = false, allowed = false;
            foreach (int profile in new[] { 1, 2, 4 }) if ((current & profile) != 0 && (bool)policy.FirewallEnabled[profile]) active = true;
            if (!active) return true;
            foreach (dynamic r in policy.Rules)
            {
                if (!string.Equals((string)r.ApplicationName, Program, StringComparison.OrdinalIgnoreCase) || !(bool)r.Enabled || (int)r.Direction != 1 || ((int)r.Profiles & current) == 0 || !Covers((string)r.LocalPorts, port)) continue;
                var remote = ((string)r.RemoteAddresses ?? "*").Split(','); bool match = remote.Any(x => x == "*" || x.Equals("LocalSubnet", StringComparison.OrdinalIgnoreCase) || (address != null && x.Split('/', '-')[0] == address));
                if (!match) continue;
                if ((int)r.Action == 0) return false;
                allowed = true;
            }
            return allowed;
        }
        catch (Exception e) { Log.Write("firewall: {0}", e.Message); return true; }
    }

    // Asks for elevation and changes the rule. Returns false when the user declines.
    public static bool Request(int firstPort)
    {
        try { using (var p = Process.Start(new ProcessStartInfo(Program, "/firewall " + firstPort) { Verb = "runas", UseShellExecute = true })) { p.WaitForExit(); return p.ExitCode == 0; } }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}

static class Autostart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "SofaScreen", OldName = "TVCast";
    static string Command { get { return "\"" + Application.ExecutablePath + "\" /tray"; } }
    public static bool Enabled
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && (k.GetValue(Name) != null || k.GetValue(OldName) != null); }
        set { using (var k = Registry.CurrentUser.CreateSubKey(Key)) { k.DeleteValue(OldName, false); if (value) k.SetValue(Name, Command); else k.DeleteValue(Name, false); } }
    }

    // Moves an entry of the old name, or one left by a moved or renamed copy, to this program.
    public static void Refresh()
    {
        try
        {
            using (var k = Registry.CurrentUser.OpenSubKey(Key))
                if (k == null || (k.GetValue(OldName) == null && (k.GetValue(Name) == null || Convert.ToString(k.GetValue(Name)) == Command))) return;
            Enabled = true;
        }
        catch (Exception e) { Log.Write("autostart: {0}", e.Message); }
    }
}
// The TV refuses DLNA playback (error 501) while it is showing a Miracast session.
static class Miracast
{
    const int PathSize = 72, ModeSize = 64, TechnologyOffset = 36, OutputMiracast = 15;
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] path, ref uint modes, byte[] mode, IntPtr topology);
    [DllImport("user32.dll")] static extern int SetDisplayConfig(uint paths, byte[] path, uint modes, byte[] mode, uint flags);

    // Returns the active display paths, with the wireless ones left out of "kept".
    static bool Query(out byte[] kept, out uint keptCount, out byte[] modes, out uint modeCount)
    {
        uint paths; kept = null; keptCount = 0; modes = null;
        const uint activeOnly = 2;
        if (GetDisplayConfigBufferSizes(activeOnly, out paths, out modeCount) != 0) return false;
        var all = new byte[paths * PathSize]; modes = new byte[modeCount * ModeSize];
        if (QueryDisplayConfig(activeOnly, ref paths, all, ref modeCount, modes, IntPtr.Zero) != 0) return false;
        kept = new byte[paths * PathSize];
        for (int i = 0; i < paths; i++)
            if (BitConverter.ToInt32(all, i * PathSize + TechnologyOffset) != OutputMiracast)
                Buffer.BlockCopy(all, i * PathSize, kept, (int)keptCount++ * PathSize, PathSize);
        return keptCount < paths;
    }

    public static bool Active { get { byte[] p, m; uint pc, mc; return Query(out p, out pc, out m, out mc); } }

    // Turns off the wireless display only; other monitors keep their configuration.
    public static bool Disconnect(WaitHandle stop)
    {
        byte[] p, m; uint pc, mc;
        if (!Query(out p, out pc, out m, out mc)) return true;
        if (pc == 0) return false;
        // SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES
        int r = SetDisplayConfig(pc, p, mc, m, 0x80 | 0x20 | 0x400);
        Log.Write("disconnecting Miracast: {0}", r);
        for (int i = 0; i < 20 && Active; i++) if (stop.WaitOne(500)) return false;
        if (Active) return false;
        // The audio endpoint list and the TV need a moment to settle.
        stop.WaitOne(3000);
        return true;
    }
}

// Windows.Graphics.Capture delivers a frame only when the screen changes, which would stall the stream on a paused picture.
// A click-through 1x1 window then alternates between two near-black shades. It is shown only while the picture is still,
// because any window above a fullscreen video disturbs its frame pacing.
sealed class FrameTicker : Form
{
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 15 };
    bool phase;
    public Func<bool> Needed = () => true;

    public FrameTicker()
    {
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false;
        MinimumSize = new Size(1, 1); Bounds = new Rectangle(0, 0, 1, 1); BackColor = Color.Black;
        timer.Tick += (s, e) =>
        {
            bool needed = Needed();
            if (Visible != needed) Visible = needed;
            if (!needed) return;
            phase = !phase; BackColor = phase ? Color.FromArgb(0, 0, 8) : Color.Black; Update();
        };
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        // WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
        get { var p = base.CreateParams; p.ExStyle |= 0x8 | 0x20 | 0x80 | 0x08000000; return p; }
    }

    protected override void OnShown(EventArgs e) { base.OnShown(e); Size = new Size(1, 1); timer.Start(); }
    protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }
}

