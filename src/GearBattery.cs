// GearBattery: Windows tray icons showing the battery of wireless gear.
//   Mice: ATK X1 Pro, ATK A9 Dragonfly. Keyboards: ATK A87 Pro (dongle or cable), Yunzii RT75 Pro (dongle).
//   Headsets: Logitech G435, HyperX Cloud II Wireless. Controllers: Sony DualSense.
// Protocol details: docs/PROTOCOLS.md. Build: build.ps1. CLI: GearBattery.exe --print | --json
// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

static class Hid
{
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, out CAPS c);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr h, IntPtr d, ref Guid g, int i, ref DID did);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr h, ref DID did, IntPtr buf, int size, out int req, IntPtr d);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string n, uint a, uint s, IntPtr p, uint c, uint f, IntPtr t);

    [StructLayout(LayoutKind.Sequential)] struct DID { public int cbSize; public Guid g; public int flags; public IntPtr r; }
    [StructLayout(LayoutKind.Sequential)]
    struct CAPS
    {
        public ushort Usage, UsagePage, InLen, OutLen, FeatLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] r;
        public ushort a, b, c, d, e, f, g, h, i, j;
    }

    // Returns device path of the collection with this pid + usage page, or null. inLen = input report length.
    // pid is "vvvv&pid_pppp" (USB path form). Bluetooth paths look like "vid&0002vvvv_pid&pppp"; pass bluetooth=true.
    public static string Find(string pid, ushort usagePage, out int inLen) { return FindPath("vid_" + pid, usagePage, 0, out inLen); }

    // Same, for a collection that is read through feature reports of this length (report ID byte included).
    public static string FindFeature(string pid, ushort usagePage, int featLen)
    {
        int inLen; return FindPath("vid_" + pid, usagePage, featLen, out inLen);
    }

    public static string FindBluetooth(string vid, string pid, ushort usagePage, out int inLen)
    {
        return FindPath("vid&0002" + vid + "_pid&" + pid, usagePage, 0, out inLen);
    }

    // featLen 0 = any
    static string FindPath(string part, ushort usagePage, int featLen, out int inLen)
    {
        inLen = 0;
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12); // PRESENT | DEVICEINTERFACE
        IntPtr buf = Marshal.AllocHGlobal(2048);
        try
        {
            var did = new DID(); did.cbSize = Marshal.SizeOf(did);
            for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref did); i++)
            {
                Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                int req;
                if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, 2048, out req, IntPtr.Zero)) continue;
                string path = Marshal.PtrToStringUni(buf + 4);
                if (path.ToLowerInvariant().IndexOf(part) < 0) continue;
                using (var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                {
                    if (h.IsInvalid) continue;
                    IntPtr p; CAPS c;
                    if (!HidD_GetPreparsedData(h, out p)) continue;
                    HidP_GetCaps(p, out c); HidD_FreePreparsedData(p);
                    if (c.UsagePage == usagePage && (featLen == 0 || c.FeatLen == featLen)) { inLen = c.InLen; return path; }
                }
            }
            return null;
        }
        finally { Marshal.FreeHGlobal(buf); SetupDiDestroyDeviceInfoList(set); }
    }

    // Writes one output report and waits for an input report accepted by match. Null on timeout/error.
    public static byte[] Query(string path, int inLen, byte[] report, Func<byte[], bool> match, int timeoutMs)
    {
        var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero); // RW, overlapped
        if (h.IsInvalid) return null;
        try
        {
            using (var fs = new FileStream(h, FileAccess.ReadWrite, 1, true))
            {
                fs.Write(report, 0, report.Length);
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (true)
                {
                    var b = new byte[inLen];
                    var t = fs.ReadAsync(b, 0, inLen);
                    int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0 || !t.Wait(left)) return null; // disposing the stream cancels the pending read
                    if (match(b)) return b;
                }
            }
        }
        catch { return null; }
    }

    [DllImport("hid.dll")] static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);

    [DllImport("hid.dll")] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] buf, int len);
    [DllImport("hid.dll")] static extern bool HidD_GetInputReport(SafeFileHandle h, byte[] buf, int len);

    public static bool GetInputReport(SafeFileHandle h, byte reportId, int len)
    {
        var b = new byte[len]; b[0] = reportId;
        return HidD_GetInputReport(h, b, len);
    }

    // Sends a feature report, waits, and reads the reply as a feature report of the same length. Null on error.
    public static byte[] FeatureQuery(string path, byte[] report, int waitMs)
    {
        using (var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
        {
            if (h.IsInvalid || !HidD_SetFeature(h, report, report.Length)) return null;
            Thread.Sleep(waitMs);
            var b = new byte[report.Length];
            return HidD_GetFeature(h, b, b.Length) ? b : null;
        }
    }

    public static bool GetFeature(SafeFileHandle h, byte reportId, int len)
    {
        var b = new byte[len]; b[0] = reportId;
        return HidD_GetFeature(h, b, len);
    }

    // Raw read/write stream for multi-step protocols. Caller disposes.
    public static FileStream Open(string path)
    {
        var h = CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
        return h.IsInvalid ? null : new FileStream(h, FileAccess.ReadWrite, 1, true);
    }
}

// Logitech G435 Lightspeed headset, dongle 046d:0adf. Protocol ported from
// github.com/deddroid/logitech-g435-battery (MIT), "adf" path. Reports voltage only; no charging flag.
// 64-byte frames: [cmd, bodyLen, crcLo, crcHi, body...], CRC-16/XMODEM over the frame with CRC bytes zeroed.
static class G435
{
    static ushort Crc(byte[] d)
    {
        int crc = 0;
        foreach (byte b in d)
        {
            crc ^= b << 8;
            for (int i = 0; i < 8; i++) crc = ((crc & 0x8000) != 0 ? (crc << 1) ^ 0x1021 : crc << 1) & 0xFFFF;
        }
        return (ushort)crc;
    }

    static byte[] Frame(byte cmd, params byte[] body)
    {
        var f = new byte[64]; f[0] = cmd; f[1] = (byte)body.Length; Array.Copy(body, 0, f, 4, body.Length);
        ushort c = Crc(f); f[2] = (byte)c; f[3] = (byte)(c >> 8);
        return f;
    }

    // "PA" command: 50 41 category seq len payload
    static byte[] Pa(byte cat, byte seq, byte len, params byte[] p)
    {
        var b = new byte[5 + p.Length]; b[0] = 0x50; b[1] = 0x41; b[2] = cat; b[3] = seq; b[4] = len;
        Array.Copy(p, 0, b, 5, p.Length);
        return Frame(0x80, b);
    }

    public static Reading Read()
    {
        int len; string path = Hid.Find("046d&pid_0adf", 0xFF00, out len);
        if (path == null) return Reading.Off();
        try
        {
            using (var fs = Hid.Open(path))
            {
                if (fs == null) return Reading.Off();
                Task<int> pending = null; var buf = new byte[65];
                Func<byte[], int, List<byte>> transact = (frame, ms) =>
                {
                    var o = new byte[65]; Array.Copy(frame, 0, o, 1, 64); fs.Write(o, 0, 65);
                    var got = new List<byte>(); var end = DateTime.UtcNow.AddMilliseconds(ms);
                    while (true)
                    {
                        int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                        if (left <= 0) break;
                        if (pending == null) { buf = new byte[65]; pending = fs.ReadAsync(buf, 0, 65); }
                        if (!pending.Wait(left)) break; // keep the read pending into the next step
                        pending = null; got.AddRange(buf);
                    }
                    return got;
                };
                transact(Frame(0x84, 1), 50);
                transact(Frame(0x85, 1), 50);
                transact(Frame(0x80, 0x50, 0x41, 0x06, 0x01, 0x0d, 0x00, 0x25, 0x34, 0x12, 0x5a, 0x5a, 0x01, 0x00, 0x00, 0x00, 0xf0, 0x00, 0x00, 0x00), 450);
                transact(Pa(0x0e, 2, 1, 0xe0), 120);       // get remote mode
                transact(Pa(0x0e, 3, 2, 0xe1, 0x01), 120); // remote mode 1: battery query reaches the headset
                transact(Pa(0x0e, 4, 1, 0xe0), 120);
                var r = transact(Pa(0x06, 5, 1, 0x00, 0x31), 250); // get battery
                try { transact(Frame(0x85, 2), 50); } catch { }
                int mv = ParseMv(r);
                return mv < 0 ? Reading.Off() : Reading.On(Percent(mv), false);
            }
        }
        catch { return Reading.Off(); }
    }

    // Finds "07 00 06 (seq|80) 00 mvLo mvHi" with a plausible voltage. -1 if absent (headset off).
    public static int ParseMv(List<byte> b)
    {
        for (int i = 0; i + 7 <= b.Count; i++)
            if (b[i] == 7 && b[i + 1] == 0 && b[i + 2] == 6 && (b[i + 3] & 0x80) != 0 && b[i + 4] == 0)
            {
                int mv = b[i + 5] | b[i + 6] << 8;
                if (mv >= 2500 && mv <= 4600) return mv;
            }
        return -1;
    }

    static readonly int[,] Curve = { {4200,100},{4150,95},{4100,90},{4050,85},{4000,80},{3950,75},{3900,70},
        {3850,62},{3800,55},{3750,45},{3700,35},{3650,25},{3600,15},{3550,10},{3500,5},{3400,0} };

    public static int Percent(int mv)
    {
        if (mv >= 4200) return 100;
        for (int i = 0; i + 1 < Curve.GetLength(0); i++)
        {
            int hiMv = Curve[i, 0], hiP = Curve[i, 1], loMv = Curve[i + 1, 0], loP = Curve[i + 1, 1];
            if (mv >= loMv) return (int)Math.Round(loP + (double)(mv - loMv) / (hiMv - loMv) * (hiP - loP), MidpointRounding.AwayFromZero);
        }
        return 0;
    }
}

// HyperX Cloud II Wireless, Kingston dongle 0951:1718 (the HP dongles 03F0:0696 / 03F0:018B use another protocol).
static class CloudII
{
    public static Reading Read()
    {
        int len; string path = Hid.Find("0951&pid_1718", 0xFF13, out len);
        if (path == null) return null; // dongle not plugged in
        var level = Ask(path, len, 2);
        if (level == null || level[7] > 100) return Reading.Off(); // headset off: the dongle stays silent
        var charge = Ask(path, len, 3);
        return Reading.On(level[7], charge != null && charge[4] == 1);
    }

    static byte[] Ask(string path, int len, byte cmd)
    {
        try
        {
            using (var fs = Hid.Open(path))
            {
                if (fs == null) return null;
                Hid.GetInputReport(fs.SafeFileHandle, 6, len); // the dongle can reject the write without this read
                var q = new byte[62];
                new byte[] { 0x06, 0, 0x02, 0, 0x9A, 0, 0, 0x68, 0x4A, 0x8E, 0x0A, 0, 0, 0, 0xBB, cmd }.CopyTo(q, 0);
                fs.Write(q, 0, q.Length);
                var end = DateTime.UtcNow.AddMilliseconds(1000);
                while (true)
                {
                    var b = new byte[len];
                    var t = fs.ReadAsync(b, 0, len);
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0 || !t.Wait(left)) return null;
                    if (b[0] == 0x0B && b[2] == 0xBB && b[3] == cmd) return b;
                }
            }
        }
        catch { return null; }
    }
}

class Reading
{
    public bool Online; public int Level; public bool Charging;
    public string Name; // set when a category has several models; null = the category's default name
    public Reading As(string name) { Name = name; return this; }
    public static Reading Off() { return new Reading(); }
    public static Reading On(int level, bool charging) { var r = new Reading(); r.Online = true; r.Level = level; r.Charging = charging; return r; }
}

static class Gear
{
    // 101B = 8K wireless dongle, 1016 = mouse plugged in by cable (charging). Same protocol on both.
    public static Reading Mouse() { return Mouse(true); }

    // A battery request over the air restarts the device's sleep timer (measured on the A87: it never slept
    // with 1-minute polling, and slept after ~3 min without). So the tray only asks over the air while the
    // device is in use (wireless=false otherwise) and returns null = "no new reading, keep the last one".
    // Cable connections are always read: the device is powered then.
    public static Reading Mouse(bool wireless)
    {
        if (wireless)
        {
            var r = MouseVia("373b&pid_101b"); if (r.Online) return r;
            var a9 = DragonflyA9(); if (a9 != null) return a9.As("ATK A9 Dragonfly");
        }
        var cable = MouseVia("373b&pid_1016");
        return cable.Online || wireless ? cable : null;
    }

    // A9 Dragonfly dongle: same protocol as the X1 Pro. Null = dongle not plugged in.
    // Command 3 is answered by the dongle itself: [6] = 0 while the mouse sleeps. The battery request would only time out then.
    static Reading DragonflyA9()
    {
        int len; string path = Hid.Find("373b&pid_11d9", 0xFF02, out len);
        if (path == null) return null;
        var q = new byte[17]; q[0] = 8; q[1] = 3; q[16] = 0x4A;
        var link = Hid.Query(path, len, q, x => x[0] == 8 && x[1] == 3, 500);
        return link != null && link[2] == 0 && link[6] == 0 ? Reading.Off() : MouseVia("373b&pid_11d9");
    }

    static Reading MouseVia(string pid)
    {
        int len; string path = Hid.Find(pid, 0xFF02, out len);
        if (path == null) return Reading.Off();
        var r = new byte[17]; r[0] = 8; r[1] = 4;
        int sum = 0; for (int i = 0; i < 16; i++) sum += r[i];
        r[16] = (byte)(0x55 - (sum & 0xFF));
        var b = Hid.Query(path, len, r, x => x[0] == 8 && x[1] == 4, 1500);
        if (b == null || b[2] != 0) return Reading.Off();
        return Reading.On(b[6], b[7] != 0);
    }

    // The RT75 Pro receiver answers from its own state, so it is asked even while the keyboard is idle.
    public static Reading Keyboard() { return Keyboard(true); }

    public static Reading Keyboard(bool wireless)
    {
        var a87 = A87Pro(wireless);
        if (a87 == null || a87.Online) return a87;
        var rt75 = Rt75Pro();
        return rt75 == null ? a87 : rt75.As("Yunzii RT75 Pro");
    }

    public static Reading Headset()
    {
        var g435 = G435.Read(); if (g435.Online) return g435;
        var cloud = CloudII.Read();
        return cloud == null ? g435 : cloud.As("HyperX Cloud II Wireless");
    }

    // Yunzii RT75 Pro over its 2.4 GHz receiver (3151:5038). The receiver reports the keyboard's level itself.
    // Not available over the USB cable (3151:5030) or Bluetooth, and there is no charging flag.
    // Reply: [2] battery %, [4] 0 = keyboard online, [7] paired kind (1 keyboard, 2 mouse, 3 both).
    static Reading Rt75Pro()
    {
        string path = Hid.FindFeature("3151&pid_5038", 0xFFFF, 65);
        if (path == null) return null; // receiver not plugged in
        var q = new byte[65]; q[1] = 0xF7; q[8] = 0x08; // [8] = 0xFF - sum of [1..7]
        for (int i = 0; i < 3; i++) // the vendor app shares this channel, so a reply can belong to its request
        {
            var b = Hid.FeatureQuery(path, q, 100);
            if (b == null || (b[7] != 1 && b[7] != 3) || b[4] > 1 || b[2] > 100) continue;
            return b[4] == 0 && b[2] > 0 ? Reading.On(b[2], false) : Reading.Off();
        }
        return Reading.Off();
    }

    // 111F = 2.4 GHz dongle (ask dongle if the keyboard is connected first), 111E = keyboard on its USB cable.
    // The [AA FD] link status is answered by the dongle itself and does not keep the keyboard awake
    // (it slept normally while this was sent every 15 s). Only the battery request goes over the air.
    static Reading A87Pro(bool wireless)
    {
        int len; string path = Hid.Find("373b&pid_111f", 0xFF60, out len);
        if (path != null)
        {
            var s = new byte[33]; s[1] = 0xAA; s[2] = 0xFD;
            var st = Hid.Query(path, len, s, x => x[1] == 0x55 && x[2] == 0xFD, 1000);
            if (st != null && st[3] != 2) // 2 = keyboard disconnected / asleep
            {
                if (!wireless) return null; // awake but idle: don't restart its sleep timer
                var viaDongle = KeyboardBattery(path, len);
                if (viaDongle.Online) return viaDongle;
            }
        }
        path = Hid.Find("373b&pid_111e", 0xFF60, out len);
        return path == null ? Reading.Off() : KeyboardBattery(path, len);
    }

    // Sony DualSense (054C:0CE6) and DualSense Edge (054C:0DF2), USB or Bluetooth. Read-only: the controller
    // streams input reports constantly; the status byte holds battery (low nibble 0-10) and charge state (high nibble).
    // USB: report 0x01, status at [53]. Bluetooth: report 0x31, status at [54]. Bluetooth sends short 0x01 reports
    // (no battery) until feature report 0x05 (calibration) is read, which is what Steam and Linux hid-playstation do.
    public static Reading DualSense()
    {
        foreach (var pid in new[] { "0ce6", "0df2" })
        {
            int len; string path = Hid.Find("054c&pid_" + pid, 0x0001, out len);
            if (path != null) { var r = DualSenseRead(path, len, false); if (r.Online) return r; }
            path = Hid.FindBluetooth("054c", pid, 0x0001, out len);
            if (path != null) { var r = DualSenseRead(path, len, true); if (r.Online) return r; }
        }
        return Reading.Off();
    }

    static Reading DualSenseRead(string path, int len, bool bluetooth)
    {
        try
        {
            using (var fs = Hid.Open(path))
            {
                if (fs == null) return Reading.Off();
                if (bluetooth) Hid.GetFeature(fs.SafeFileHandle, 0x05, 41);
                var end = DateTime.UtcNow.AddMilliseconds(1500);
                var b = new byte[len];
                while (true)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return Reading.Off();
                    var t = fs.ReadAsync(b, 0, len);
                    if (!t.Wait(left)) return Reading.Off();
                    int at = b[0] == 0x01 && t.Result >= 54 ? 53 : b[0] == 0x31 && t.Result >= 55 ? 54 : -1;
                    if (at < 0) continue; // short Bluetooth report, wait for a full one
                    int cap = b[at] & 0x0F, state = b[at] >> 4; // state: 0 on battery, 1 charging, 2 full
                    if (state == 2) return Reading.On(100, true);
                    if (state > 2) return Reading.Off(); // charging error / temperature states
                    return Reading.On(Math.Min(cap * 10 + 5, 100), state == 1);
                }
            }
        }
        catch { return Reading.Off(); }
    }

    // Reply [02 96 24 level charge]. The firmware gives no level while charging (ATK HUB hides it too): Level = -1.
    static Reading KeyboardBattery(string path, int len)
    {
        var r = new byte[33]; r[1] = 0x02; r[2] = 0x96; r[3] = 0x24;
        var b = Hid.Query(path, len, r, x => x[1] == 0x02 && x[2] == 0x96 && x[3] == 0x24, 1500);
        if (b == null) return Reading.Off();
        return b[5] != 0 ? Reading.On(-1, true) : Reading.On(b[4], false);
    }
}

class Tray
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    readonly NotifyIcon icon = new NotifyIcon();
    readonly string name, glyph;
    readonly bool hideWhenOff; // true: icon only appears while the device answers (controller, headset)
    Reading last;

    public Tray(string name, string glyph, ContextMenuStrip menu, bool hideWhenOff)
    {
        this.name = name; this.glyph = glyph; this.hideWhenOff = hideWhenOff; icon.ContextMenuStrip = menu;
        Show(Reading.Off());
    }

    public bool Visible { get { return icon.Visible; } }

    public void Show(Reading r)
    {
        if (r == null) return; // no new reading this round: keep the icon as it is
        icon.Visible = r.Online || !hideWhenOff;
        // Device asleep: keep showing the last known value, greyed out.
        bool stale = !r.Online && last != null;
        // Charging with unknown level (-1): keep the last known level.
        if (r.Online && r.Level < 0) r = Reading.On(last != null ? last.Level : -1, r.Charging).As(r.Name);
        if (r.Online) last = r;
        Reading v = r.Online ? r : last;

        string text = v == null ? "-" : v.Level < 0 ? "+" : v.Level.ToString();
        Color col = v == null || stale ? Color.Gray
                  : v.Charging ? Color.LimeGreen
                  : v.Level <= 20 ? Color.Red
                  : Color.White;

        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        using (var font = new Font("Segoe UI", text.Length >= 3 ? 14f : 19f, FontStyle.Bold, GraphicsUnit.Pixel))
        using (var glyphFont = new Font("Segoe MDL2 Assets", 12f, GraphicsUnit.Pixel))
        using (var brush = new SolidBrush(col))
        using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.DrawString(glyph, glyphFont, Brushes.White, new RectangleF(0, 0, 32, 13), fmt);
            g.DrawString(text, font, brush, new RectangleF(-4, 11, 40, 22), fmt);
            IntPtr h = bmp.GetHicon();
            Icon old = icon.Icon;
            icon.Icon = Icon.FromHandle(h);
            if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
        }

        string tip = (r.Name ?? (v != null ? v.Name : null) ?? name) + ": " + (v == null ? "not connected" : v.Level < 0 ? "level unknown" : v.Level + "%");
        if (v != null && v.Charging) tip += " (charging)";
        if (stale) tip += " (asleep, last known)";
        icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
    }

    public void Hide() { icon.Visible = false; }
}

// Windows broadcasts WM_DEVICECHANGE / DBT_DEVNODES_CHANGED to top-level windows when any device is plugged in,
// unplugged, or connects over Bluetooth. Used to refresh right away instead of waiting for the next poll.
// Also listens to keyboard Raw Input (RIDEV_INPUTSINK, no hook, no added key latency) to know when a key was
// last pressed, so the keyboard is only asked for its battery while it's in use.
class DeviceWatcher : NativeWindow
{
    [StructLayout(LayoutKind.Sequential)] struct RID { public ushort page, usage; public uint flags; public IntPtr target; }
    [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(RID[] d, uint n, uint size);

    readonly Action changed;
    public int LastKeyTick = Environment.TickCount; // counts as "just used" at startup, for a first reading

    public DeviceWatcher(Action changed)
    {
        this.changed = changed; CreateHandle(new CreateParams());
        var rid = new RID { page = 1, usage = 6, flags = 0x100, target = Handle }; // keyboards, even when not focused
        RegisterRawInputDevices(new[] { rid }, 1, (uint)Marshal.SizeOf(typeof(RID)));
    }

    public bool KeyboardUsedWithin(int ms) { return unchecked(Environment.TickCount - LastKeyTick) < ms; }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x00FF) LastKeyTick = Environment.TickCount; // WM_INPUT
        else if (m.Msg == 0x219 && m.WParam.ToInt32() == 7) changed();
        base.WndProc(ref m);
    }
}

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // CLI mode: "GearBattery.exe --print" (text) or "GearBattery.exe --json"; pipe it (| Out-String) since it's a GUI exe.
        if (args.Length > 0 && (args[0] == "--print" || args[0] == "--json"))
        {
            bool json = Array.IndexOf(args, "--json") >= 0;
            var lines = new List<string>();
            foreach (var p in new[] {
                Tuple.Create("mouse", "ATK X1 Pro", (Func<Reading>)Gear.Mouse),
                Tuple.Create("keyboard", "ATK A87 Pro", (Func<Reading>)Gear.Keyboard),
                Tuple.Create("headset", "Logitech G435", (Func<Reading>)Gear.Headset),
                Tuple.Create("controller", "Sony DualSense", (Func<Reading>)Gear.DualSense) })
            {
                var r = p.Item3();
                string level = r.Online && r.Level >= 0 ? r.Level.ToString() : "null";
                if (json)
                    lines.Add("  {\"id\": \"" + p.Item1 + "\", \"name\": \"" + (r.Name ?? p.Item2) + "\", \"online\": " + (r.Online ? "true" : "false")
                        + ", \"level\": " + level + ", \"charging\": " + (r.Online && r.Charging ? "true" : "false") + "}");
                else
                    Console.WriteLine(p.Item1 + ": " + (!r.Online ? "offline" : (r.Level >= 0 ? r.Level + "%" : "level unknown") + (r.Charging ? " (charging)" : "")));
            }
            if (json) Console.WriteLine("[\n" + string.Join(",\n", lines) + "\n]");
            return;
        }
        Application.EnableVisualStyles();
        var menu = new ContextMenuStrip();
        var kbd = new Tray("A87 Pro", "", menu, false);   // Segoe MDL2 KeyboardClassic
        var mouse = new Tray("X1 Pro", "", menu, false);  // Segoe MDL2 Mouse
        var headset = new Tray("G435", "", menu, true); // Segoe MDL2 Headphone
        var pad = new Tray("DualSense", "", menu, true); // Segoe MDL2 Game controller
        var timer = new System.Windows.Forms.Timer { Interval = 100 };
        bool busy = false;
        int tick = 0;

        DeviceWatcher watcher = null;
        Point lastCursor = new Point(-1, -1);

        // Headset read takes ~1.2 s and talks to the headset radio, so only every 5 minutes (or on Refresh).
        // Mouse/keyboard are asked over the air only if used since the last poll (see Gear.Mouse), so they can sleep.
        Func<bool, bool, Task> poll = async (withHeadset, all) =>
        {
            if (busy) return; busy = true;
            try
            {
                var cursor = Cursor.Position;
                bool mouseUsed = all || cursor != lastCursor; lastCursor = cursor;
                bool keysUsed = all || watcher.KeyboardUsedWithin(65000);
                mouse.Show(await Task.Run(() => Gear.Mouse(mouseUsed)));
                kbd.Show(await Task.Run(() => Gear.Keyboard(keysUsed)));
                // While the headset icon is hidden (headset off), check every minute so it shows up soon after power-on.
                if (withHeadset || all || !headset.Visible) headset.Show(await Task.Run(() => Gear.Headset()));
                pad.Show(await Task.Run(() => Gear.DualSense()));
            }
            finally { busy = false; }
        };

        menu.Items.Add("Refresh", null, async (s, e) => await poll(true, true));
        menu.Items.Add("Exit", null, (s, e) => { mouse.Hide(); kbd.Hide(); headset.Hide(); pad.Hide(); Application.Exit(); });
        timer.Tick += async (s, e) => { timer.Interval = 60000; await poll(tick++ % 5 == 0, tick == 1); }; // first tick reads everything

        // Plug/unplug or Bluetooth connect: refresh 2 s later (devices need a moment to start answering).
        var soon = new System.Windows.Forms.Timer { Interval = 2000 };
        soon.Tick += async (s, e) => { if (busy) return; soon.Stop(); await poll(true, true); };
        watcher = new DeviceWatcher(() => { soon.Stop(); soon.Start(); });
        timer.Start();
        Application.Run();
        GC.KeepAlive(watcher);
    }
}
