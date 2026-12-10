using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

// TF10 PRO / Lefun-protocol toolkit
class LefunTool
{
    static readonly Guid SVC_LEFUN = new Guid("000018d0-0000-1000-8000-00805f9b34fb");
    static readonly Guid CH_WRITE  = new Guid("00002d01-0000-1000-8000-00805f9b34fb");
    static readonly Guid CH_NOTIFY = new Guid("00002d00-0000-1000-8000-00805f9b34fb");

    const byte CMD_FIRMWARE = 0x00, CMD_BOND = 0x01, CMD_SETTINGS = 0x02, CMD_BATTERY = 0x03,
               CMD_TIME = 0x04, CMD_ALARM = 0x05, CMD_PROFILE = 0x06, CMD_FEATURES = 0x08,
               CMD_FIND = 0x09, CMD_SEDENTARY = 0x0b, CMD_HYDRATION = 0x0c, CMD_NOTIFICATION = 0x17,
               CMD_LANGUAGE = 0x21;
    const byte OP_GET = 0, OP_SET = 1;

    static BluetoothLEDevice dev;
    static GattCharacteristic wc, nc;
    static BluetoothLEAdvertisementWatcher watcher;
    static ConcurrentQueue<byte[]> rx = new ConcurrentQueue<byte[]>();
    static ulong addr;
    static bool debug = Environment.GetEnvironmentVariable("TF10_DEBUG") == "1";

    static string AddrFile { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tf10tool.addr"); } }

    static int Main(string[] args)
    {
        try { return Run(args).GetAwaiter().GetResult(); }
        catch (Exception e) { Console.WriteLine("FATAL: " + e.Message); return 1; }
    }

    // ---------- framing ----------
    static byte Checksum(byte[] d, int off, int len)
    {
        byte crc = 0;
        for (int i = off; i < off + len; i++)
        {
            crc ^= d[i];
            for (int j = 0; j < 8; j++)
                crc = (byte)(((crc & 1) != 0) ? ((crc >> 1) ^ 0x8C) : (crc >> 1));
        }
        return crc;
    }

    static byte[] Build(byte id, byte[] prms)
    {
        int plen = prms == null ? 0 : prms.Length;
        byte[] f = new byte[plen + 4];
        f[0] = 0xAB;
        f[1] = (byte)f.Length;
        f[2] = id;
        if (plen > 0) Array.Copy(prms, 0, f, 3, plen);
        f[f.Length - 1] = Checksum(f, 0, f.Length - 1);
        return f;
    }

    static bool TryParse(byte[] d, out byte cmd, out byte[] prms)
    {
        cmd = 0; prms = null;
        if (d == null || d.Length < 4 || d[0] != 0x5A) return false;
        int len = d[1];
        if (len < 4 || d.Length < len) return false;
        if (Checksum(d, 0, len - 1) != d[len - 1]) return false;
        cmd = d[2];
        int plen = len - 4;
        prms = new byte[plen];
        Array.Copy(d, 3, prms, 0, plen);
        return true;
    }

    // ---------- connection ----------
    static ulong? LoadAddr()
    {
        try
        {
            if (File.Exists(AddrFile))
            {
                string s = File.ReadAllText(AddrFile).Trim();
                ulong v;
                if (ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)) return v;
            }
        }
        catch { }
        return null;
    }

    static void SaveAddr(ulong v)
    {
        try { File.WriteAllText(AddrFile, v.ToString("X12")); } catch { }
    }

    static async Task<bool> Connect()
    {
        if (dev != null) return true;
        ulong? saved = LoadAddr();

        rx = new ConcurrentQueue<byte[]>();
        watcher = new BluetoothLEAdvertisementWatcher();
        watcher.ScanningMode = BluetoothLEScanningMode.Active;
        bool found = false;
        ulong hit = 0;
        watcher.Received += (s, e) =>
        {
            string nm = e.Advertisement.LocalName ?? "";
            if (nm.IndexOf("TF10", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (saved.HasValue && e.BluetoothAddress == saved.Value))
            {
                hit = e.BluetoothAddress; found = true;
            }
        };
        watcher.Start();
        Console.Write("Scanning for TF10");
        var t0 = DateTime.Now;
        int lastDot = 0;
        while (!found && (DateTime.Now - t0).TotalSeconds < 45)
        {
            await Task.Delay(100);
            int secs = (int)(DateTime.Now - t0).TotalSeconds;
            if (secs > lastDot) { Console.Write("."); lastDot = secs; }
        }
        Console.WriteLine();
        if (!found) { watcher.Stop(); watcher = null; Console.WriteLine("(watch not seen - make sure it is on and awake)"); return false; }

        addr = hit;
        Console.WriteLine("Found {0:X12}, connecting ...", addr);

        foreach (var t in new[] { BluetoothAddressType.Public, BluetoothAddressType.Random })
        {
            for (int i = 0; i < 5 && dev == null; i++)
            {
                try { dev = await BluetoothLEDevice.FromBluetoothAddressAsync(hit, t); } catch { }
                if (dev == null) await Task.Delay(400);
            }
            if (dev != null) break;
        }
        if (dev == null) { Console.WriteLine("Could not open device."); return false; }

        GattDeviceServicesResult res = null;
        for (int i = 0; i < 10; i++)
        {
            try { res = await dev.GetGattServicesAsync(BluetoothCacheMode.Uncached); } catch { }
            if (res != null && res.Status == GattCommunicationStatus.Success) break;
            await Task.Delay(800);
        }
        if (res == null || res.Status != GattCommunicationStatus.Success)
        { Console.WriteLine("GATT service discovery failed."); return false; }

        GattDeviceService svc = null;
        foreach (var s in res.Services) if (s.Uuid == SVC_LEFUN) svc = s;
        if (svc == null) { Console.WriteLine("Lefun service 18D0 not found."); return false; }

        var cr = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        foreach (var c in cr.Characteristics)
        {
            if (c.Uuid == CH_WRITE) wc = c;
            if (c.Uuid == CH_NOTIFY) nc = c;
        }
        if (wc == null) { Console.WriteLine("Write characteristic not found."); return false; }

        if (nc != null)
        {
            nc.ValueChanged += (s, e) =>
            {
                try
                {
                    byte[] b = e.CharacteristicValue.ToArray();
                    if (debug) Console.WriteLine("  [rx] " + BitConverter.ToString(b));
                    rx.Enqueue(b);
                }
                catch { }
            };
            await nc.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify);
        }

        SaveAddr(dev.BluetoothAddress);
        Console.WriteLine("Connected to '{0}'.", dev.Name);
        await Task.Delay(300);
        return true;
    }

    static void Disconnect()
    {
        try { if (watcher != null) watcher.Stop(); } catch { }
        watcher = null;
        try { if (dev != null) dev.Dispose(); } catch { }
        dev = null; wc = null; nc = null;
    }

    // ---------- exchange ----------
    static async Task<List<byte[]>> Exchange(byte id, byte[] prms, int timeoutMs, bool multiple)
    {
        byte[] tmp;
        while (rx.TryDequeue(out tmp)) { }
        byte[] frame = Build(id, prms);
        if (debug) Console.WriteLine("  [tx] " + BitConverter.ToString(frame));
        var st = await wc.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        if (st != GattCommunicationStatus.Success)
            Console.WriteLine("  (write status: " + st + ")");
        var list = new List<byte[]>();
        int end = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < end)
        {
            byte[] n;
            if (rx.TryDequeue(out n))
            {
                byte c; byte[] p;
                if (TryParse(n, out c, out p) && c == id)
                {
                    list.Add(p);
                    if (!multiple) return list;
                }
            }
            else await Task.Delay(40);
        }
        return list;
    }

    static byte[] E(params byte[] b) { return b; }
    static bool Status(byte[] p) { return p != null && p.Length >= 1 && p[p.Length - 1] == 1; }
    static string Hex(byte[] b) { return b == null ? "" : BitConverter.ToString(b); }

    // ---------- command implementations ----------
    static async Task CmdFirmware()
    {
        var r = await Exchange(CMD_FIRMWARE, new byte[0], 3000, false);
        if (r.Count == 0 || r[0].Length < 16) { Console.WriteLine("No firmware info (unsupported?)."); return; }
        byte[] p = r[0];
        int support = p[0] | (p[1] << 8);
        int devType = (p[2] << 8) | p[3];
        string typeCode = Encoding.ASCII.GetString(p, 4, 4);
        int hw = (p[8] << 8) | p[9];
        int sw = (p[10] << 8) | p[11];
        string vendor = Encoding.ASCII.GetString(p, 12, 4);
        Console.WriteLine("Firmware:");
        Console.WriteLine("  support code    : {0}", support);
        Console.WriteLine("  device type     : 0x{0:X4}", devType);
        Console.WriteLine("  type code       : {0}", typeCode);
        Console.WriteLine("  hardware version: {0}", hw);
        Console.WriteLine("  software version: {0}", sw);
        Console.WriteLine("  vendor code     : {0}", vendor);
    }

    static async Task CmdBattery()
    {
        var r = await Exchange(CMD_BATTERY, new byte[0], 3000, false);
        if (r.Count == 0 || r[0].Length < 1) { Console.WriteLine("No battery response."); return; }
        Console.WriteLine("Battery: {0}%", r[0][0]);
    }

    static async Task CmdGetTime()
    {
        var r = await Exchange(CMD_TIME, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 7) { Console.WriteLine("No time response."); return; }
        byte[] p = r[0];
        Console.WriteLine("Device time: 20{0:D2}-{1:D2}-{2:D2} {3:D2}:{4:D2}:{5:D2}", p[1], p[2], p[3], p[4], p[5], p[6]);
    }

    static async Task CmdSetTime(DateTime dt)
    {
        var r = await Exchange(CMD_TIME, E(OP_SET, (byte)(dt.Year - 2000), (byte)dt.Month, (byte)dt.Day,
            (byte)dt.Hour, (byte)dt.Minute, (byte)dt.Second), 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null)
            ? "Time set OK -> " + dt.ToString("yyyy-MM-dd HH:mm:ss")
            : "Time set failed/unsupported.");
    }

    static void PrintSettings(byte[] p)
    {
        if (p == null || p.Length < 4) { Console.WriteLine("Bad settings response."); return; }
        string opt = p[1] == 0xFF ? "n/a" : p[1].ToString();
        string ampm = p[2] == 0 ? "24h" : (p[2] == 1 ? "12h" : "n/a");
        string unit = p[3] == 0 ? "metric" : (p[3] == 1 ? "imperial" : "n/a");
        Console.WriteLine("Settings: time={0}  units={1}  option1={2}", ampm, unit, opt);
    }

    static async Task CmdGetSettings()
    {
        var r = await Exchange(CMD_SETTINGS, E(OP_GET), 3000, false);
        if (r.Count == 0) { Console.WriteLine("No settings response."); return; }
        PrintSettings(r[0]);
    }

    static async Task CmdSetSettings(NamedArgs a)
    {
        byte option = a.Has("option") ? byte.Parse(a.Get("option")) : (byte)0xFF;
        byte ampm = (byte)0xFF;
        if (a.Has("12h")) ampm = 1;
        if (a.Has("24h")) ampm = 0;
        byte unit = (byte)0xFF;
        if (a.Has("metric")) unit = 0;
        if (a.Has("imperial")) unit = 1;
        var r = await Exchange(CMD_SETTINGS, E(OP_SET, option, ampm, unit), 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null) ? "Settings applied." : "Settings set failed/unsupported.");
        await CmdGetSettings();
    }

    static void PrintFeatures(int f)
    {
        string[] names = { "raise-to-wake", "sedentary-reminder", "hydration-reminder", "remote-camera", "unknown4", "anti-lost" };
        Console.WriteLine("Features (0x{0:X4}):", f);
        for (int i = 0; i < names.Length; i++)
            Console.WriteLine("  [{0}] {1,-20} {2}", i, names[i], ((f >> i) & 1) == 1 ? "ON" : "off");
    }

    static async Task<int> GetFeaturesRaw()
    {
        var r = await Exchange(CMD_FEATURES, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 3) return -1;
        return (r[0][1] << 8) | r[0][2];
    }

    static async Task CmdGetFeatures()
    {
        int f = await GetFeaturesRaw();
        if (f < 0) { Console.WriteLine("No features response."); return; }
        PrintFeatures(f);
    }

    static async Task CmdSetFeatures(NamedArgs a)
    {
        int f = await GetFeaturesRaw();
        if (f < 0) { Console.WriteLine("Could not read current features; aborting."); return; }
        string[] keys = { "raise", "sedentary", "hydration", "camera", "u4", "antilost" };
        for (int i = 0; i < keys.Length; i++)
        {
            if (a.Has(keys[i]))
            {
                bool on = a.Get(keys[i]).ToLower() == "on" || a.Get(keys[i]) == "1";
                if (on) f |= (1 << i); else f &= ~(1 << i);
            }
        }
        var r = await Exchange(CMD_FEATURES, E(OP_SET, (byte)((f >> 8) & 0xFF), (byte)(f & 0xFF)), 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null) ? "Features applied." : "Features set failed/unsupported.");
        await CmdGetFeatures();
    }

    static void PrintProfile(byte[] p)
    {
        if (p == null || p.Length < 5) { Console.WriteLine("Bad profile response."); return; }
        string g = p[1] == 0 ? "female" : (p[1] == 1 ? "male" : "?" + p[1]);
        Console.WriteLine("Profile: gender={0}  height={1}cm  weight={2}kg  age={3}", g, p[2], p[3], p[4]);
    }

    static async Task CmdGetProfile()
    {
        var r = await Exchange(CMD_PROFILE, E(OP_GET), 3000, false);
        if (r.Count == 0) { Console.WriteLine("No profile response."); return; }
        PrintProfile(r[0]);
    }

    static async Task CmdSetProfile(NamedArgs a)
    {
        byte[] cur = null;
        var r0 = await Exchange(CMD_PROFILE, E(OP_GET), 2500, false);
        if (r0.Count > 0 && r0[0].Length >= 5) cur = r0[0];
        byte gender = a.Has("gender") ? (byte)(a.Get("gender").ToLower().StartsWith("m") ? 1 : 0) : (cur != null ? cur[1] : (byte)0);
        byte height = a.Has("height") ? byte.Parse(a.Get("height")) : (cur != null ? cur[2] : (byte)170);
        byte weight = a.Has("weight") ? byte.Parse(a.Get("weight")) : (cur != null ? cur[3] : (byte)70);
        byte age = a.Has("age") ? byte.Parse(a.Get("age")) : (cur != null ? cur[4] : (byte)30);
        var r = await Exchange(CMD_PROFILE, E(OP_SET, gender, height, weight, age), 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null) ? "Profile applied." : "Profile set failed/unsupported.");
        await CmdGetProfile();
    }

    static string DowString(byte mask)
    {
        string[] d = { "Su", "Mo", "Tu", "We", "Th", "Fr", "Sa" };
        var sb = new StringBuilder();
        for (int i = 0; i < 7; i++) if ((mask & (1 << i)) != 0) sb.Append(d[i]).Append(" ");
        return sb.ToString().Trim();
    }

    static async Task CmdGetAlarms()
    {
        var r = await Exchange(CMD_ALARM, E(OP_GET), 2500, true);
        if (r.Count == 0) { Console.WriteLine("No alarm response."); return; }
        Console.WriteLine("Alarms:");
        foreach (var p in r)
        {
            if (p.Length < 8) continue;
            Console.WriteLine("  #{0} {1} {2:D2}:{3:D2} snoozes={4} snoozeMin={5} days=[{6}]",
                p[1], p[2] == 1 ? "ON " : "off", p[6], p[7], p[3], p[4], DowString(p[5]));
        }
    }

    static async Task CmdSetAlarm(NamedArgs a, string[] pos)
    {
        if (pos.Length < 3) { Console.WriteLine("Usage: alarm set <index 0-4> <HH:MM> [--days ...] [--off]"); return; }
        byte index = byte.Parse(pos[1]);
        string[] hm = pos[2].Split(':');
        byte hour = byte.Parse(hm[0]);
        byte minute = byte.Parse(hm[1]);
        bool enabled = !a.Has("off");
        byte dow = 0;
        if (a.Has("days"))
        {
            string s = a.Get("days").ToLower();
            if (s == "all") dow = 0x7F;
            else if (s == "weekdays") dow = 0x3E; // Mon-Fri
            else if (s == "weekend") dow = 0x41; // Sun+Sat
            else
            {
                string[] map = { "su", "mo", "tu", "we", "th", "fr", "sa" };
                foreach (var t in s.Split(','))
                    for (int i = 0; i < 7; i++) if (t.Trim() == map[i]) dow |= (byte)(1 << i);
            }
        }
        byte snoozes = a.Has("snoozes") ? byte.Parse(a.Get("snoozes")) : (byte)0;
        byte snoozeMin = a.Has("snooze-min") ? byte.Parse(a.Get("snooze-min")) : (byte)0;
        var r = await Exchange(CMD_ALARM, E(OP_SET, index, (byte)(enabled ? 1 : 0), snoozes, snoozeMin, dow, hour, minute), 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null) ? "Alarm applied." : "Alarm set failed/unsupported.");
        await CmdGetAlarms();
    }

    static async Task CmdGetInterval(byte id, string label)
    {
        var r = await Exchange(id, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 2) { Console.WriteLine("No " + label + " response."); return; }
        Console.WriteLine("{0}: interval={1}", label, r[0][1]);
    }

    static async Task CmdSetInterval(byte id, string label, string val)
    {
        byte v;
        if (!byte.TryParse(val, out v) || v == 0) { Console.WriteLine(label + " interval must be 1-255."); return; }
        var r = await Exchange(id, E(OP_SET, v), 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null) ? label + " interval applied." : label + " set failed/unsupported.");
        await CmdGetInterval(id, label);
    }

    static async Task CmdLanguage(string val)
    {
        byte lang;
        if (!byte.TryParse(val, out lang)) { Console.WriteLine("Language must be a number 0-255."); return; }
        var r = await Exchange(CMD_LANGUAGE, E(lang), 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null) ? "Language applied." : "Language set failed/unsupported.");
    }

    static async Task CmdFind()
    {
        var r = await Exchange(CMD_FIND, new byte[0], 3000, false);
        Console.WriteLine(Status(r.Count > 0 ? r[0] : null) ? "Find-device triggered (watch should buzz)." : "Find-device failed/unsupported.");
    }

    static async Task CmdBond()
    {
        var r = await Exchange(CMD_BOND, new byte[0], 5000, false);
        if (r.Count == 0 || r[0].Length < 1) { Console.WriteLine("No bonding response."); return; }
        Console.WriteLine(r[0][0] == 0 ? "Already bonded." : (r[0][0] == 1 ? "Bonding successful." : "Bonding status " + r[0][0]));
    }

    static async Task CmdGetAll()
    {
        await CmdFirmware();
        Console.WriteLine();
        await CmdBattery();
        Console.WriteLine();
        await CmdGetTime();
        Console.WriteLine();
        await CmdGetSettings();
        Console.WriteLine();
        await CmdGetFeatures();
        Console.WriteLine();
        await CmdGetProfile();
        Console.WriteLine();
        await CmdGetAlarms();
    }

    static async Task CmdRaw(string hex)
    {
        byte[] frame = ParseHex(hex);
        if (frame == null || frame.Length < 2) { Console.WriteLine("Bad hex."); return; }
        byte[] tmp; while (rx.TryDequeue(out tmp)) { }
        Console.WriteLine("TX: " + BitConverter.ToString(frame));
        await wc.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        int end = Environment.TickCount + 6000;
        while (Environment.TickCount < end)
        {
            byte[] n;
            if (rx.TryDequeue(out n)) Console.WriteLine("RX: " + BitConverter.ToString(n));
            else await Task.Delay(40);
        }
    }

    static async Task CmdNotify(string text)
    {
        if (string.IsNullOrEmpty(text)) { Console.WriteLine("Usage: notify <text>"); return; }
        var sb = new StringBuilder();
        foreach (char ch in text) { char c = ch; if (c < 32 || c > 126) c = '?'; sb.Append(c); }
        byte[] bytes = Encoding.ASCII.GetBytes(sb.ToString());
        if (bytes.Length > 254) Array.Resize(ref bytes, 254);
        int total = (bytes.Length + 12) / 13;
        Console.WriteLine(string.Format("Sending notification ({0} chars, {1} pieces): {2}", bytes.Length, total, sb.ToString()));
        for (int piece = 0; piece < total; piece++)
        {
            int off = piece * 13;
            int cnt = Math.Min(13, bytes.Length - off);
            byte[] prms = new byte[3 + cnt];
            prms[0] = 0x02;              // SERVICE_TYPE_TEXT
            prms[1] = (byte)total;       // total pieces
            prms[2] = (byte)(piece + 1); // current piece (1-based)
            Array.Copy(bytes, off, prms, 3, cnt);
            byte[] frame = Build(CMD_NOTIFICATION, prms);
            if (debug) Console.WriteLine("  [tx] " + BitConverter.ToString(frame));
            await wc.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
            await Task.Delay(120);
        }
        Console.WriteLine("Notification sent.");
    }

    static byte[] ParseHex(string s)
    {
        s = s.Replace(" ", "").Replace("-", "").Replace("0x", "").Replace("0X", "");
        if (s.Length % 2 != 0) return null;
        try
        {
            byte[] b = new byte[s.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = byte.Parse(s.Substring(i * 2, 2), NumberStyles.HexNumber);
            return b;
        }
        catch { return null; }
    }

    // ---------- dispatch ----------
    static async Task Execute(string[] args)
    {
        if (args.Length == 0) return;
        string cmd = args[0].ToLowerInvariant();
        string[] rest = new string[args.Length - 1];
        Array.Copy(args, 1, rest, 0, rest.Length);
        var a = new NamedArgs(rest);
        string[] pos = a.Positional.ToArray();

        bool needsConn = !(cmd == "help" || cmd == "scan");
        if (needsConn && !await Connect())
        {
            Console.WriteLine("Not connected.");
            return;
        }

        switch (cmd)
        {
            case "help": Help(); break;
            case "scan": await ScanOnly(); break;
            case "info":
                await CmdFirmware(); Console.WriteLine(); await CmdBattery(); break;
            case "getall": await CmdGetAll(); break;
            case "battery": await CmdBattery(); break;
            case "firmware": await CmdFirmware(); break;
            case "time": await CmdGetTime(); break;
            case "settime":
                {
                    DateTime dt = DateTime.Now;
                    if (pos.Length > 0)
                    {
                        if (!DateTime.TryParse(pos[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                        { Console.WriteLine("Bad datetime (use \"YYYY-MM-DD HH:MM:SS\")."); break; }
                    }
                    await CmdSetTime(dt); break;
                }
            case "getsettings": await CmdGetSettings(); break;
            case "settings": await CmdSetSettings(a); break;
            case "getfeatures": await CmdGetFeatures(); break;
            case "features": await CmdSetFeatures(a); break;
            case "getprofile": await CmdGetProfile(); break;
            case "profile": await CmdSetProfile(a); break;
            case "alarm":
                if (pos.Length >= 1 && pos[0].ToLower() == "set") await CmdSetAlarm(a, pos);
                else await CmdGetAlarms();
                break;
            case "sedentary":
                if (pos.Length >= 1 && pos[0].ToLower() == "get") await CmdGetInterval(CMD_SEDENTARY, "Sedentary");
                else if (pos.Length >= 1) await CmdSetInterval(CMD_SEDENTARY, "Sedentary", pos[0]);
                else await CmdGetInterval(CMD_SEDENTARY, "Sedentary");
                break;
            case "hydration":
                if (pos.Length >= 1 && pos[0].ToLower() == "get") await CmdGetInterval(CMD_HYDRATION, "Hydration");
                else if (pos.Length >= 1) await CmdSetInterval(CMD_HYDRATION, "Hydration", pos[0]);
                else await CmdGetInterval(CMD_HYDRATION, "Hydration");
                break;
            case "language": await CmdLanguage(pos.Length > 0 ? pos[0] : "0"); break;
            case "find": await CmdFind(); break;
            case "bond": await CmdBond(); break;
            case "raw": await CmdRaw(pos.Length > 0 ? pos[0] : ""); break;
            case "notify": await CmdNotify(pos.Length > 0 ? string.Join(" ", pos) : ""); break;
            default: Console.WriteLine("Unknown command '" + cmd + "'. Type help."); break;
        }
    }

    static async Task ScanOnly()
    {
        var w = new BluetoothLEAdvertisementWatcher();
        w.ScanningMode = BluetoothLEScanningMode.Active;
        var seen = new Dictionary<ulong, string>();
        w.Received += (s, e) =>
        {
            string nm = e.Advertisement.LocalName ?? "";
            if (nm.Length > 0) seen[e.BluetoothAddress] = nm;
        };
        w.Start();
        Console.WriteLine("Scanning 8s ...");
        await Task.Delay(8000);
        w.Stop();
        foreach (var kv in seen) Console.WriteLine("  {0:X12}  {1}", kv.Key, kv.Value);
    }

    static async Task Repl()
    {
        if (!await Connect()) { Console.WriteLine("Could not connect."); return; }
        Console.WriteLine("Interactive mode. Type 'help' for commands, 'exit' to quit.");
        try
        {
            while (true)
            {
                Console.Write("tf10> ");
                string line = Console.ReadLine();
                if (line == null) break;
                line = line.Trim();
                if (line.Length == 0) continue;
                if (line == "exit" || line == "quit" || line == "q") break;
                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                await Execute(parts);
            }
        }
        finally { Disconnect(); }
    }

    static async Task<int> Run(string[] args)
    {
        var list = new List<string>();
        string forcedAddr = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--addr" && i + 1 < args.Length) { forcedAddr = args[i + 1]; i++; }
            else if (args[i] == "--debug") debug = true;
            else list.Add(args[i]);
        }
        if (forcedAddr != null) { try { File.WriteAllText(AddrFile, forcedAddr); } catch { } }

        if (list.Count == 0 || list[0].ToLower() == "menu")
        {
            await Repl();
            return 0;
        }
        if (list[0].ToLower() == "scan")
        {
            await ScanOnly();
            return 0;
        }
        try { await Execute(list.ToArray()); }
        finally { Disconnect(); }
        return 0;
    }

    static void Help()
    {
        Console.WriteLine(@"TF10 PRO / Lefun toolkit
Usage: tf10tool [--debug] [command] [options]      (no command = interactive menu)

Commands:
  scan                       scan for nearby BLE devices
  info                       firmware + battery
  getall                     dump all readable settings at once
  battery                    battery level
  firmware                   firmware/version info
  time                       read device clock
  settime [""YYYY-MM-DD HH:MM:SS""]   set clock (default: PC time)
  getsettings                read 12/24h + units
  settings [--12h|--24h] [--metric|--imperial] [--option N]
  getfeatures                read feature bitmask
  features [--raise on|off] [--sedentary on|off] [--hydration on|off]
           [--camera on|off] [--antilost on|off]
  getprofile                 read user profile
  profile [--gender m|f] [--height cm] [--weight kg] [--age n]
  alarm                      list alarms
  alarm set <0-4> <HH:MM> [--days all|weekdays|weekend|Su,Mo,..] [--off]
            [--snoozes n] [--snooze-min m]
  sedentary [get|<minutes>]  sedentary reminder interval
  hydration [get|<minutes>]  hydration reminder interval
  language <n>               set UI language (device-specific number)
  find                       make the watch buzz (find device)
  bond                       request bonding
  raw <hex>                  send a raw frame and dump replies
  notify <text>              push a text notification (max 254 chars)

Notes: sends are protocol-level; unsupported ones simply report no response.");
    }

    // ---------- simple named-arg parser ----------
    class NamedArgs
    {
        public readonly List<string> Positional = new List<string>();
        readonly Dictionary<string, string> named = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public NamedArgs(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string s = args[i];
                if (s.StartsWith("--"))
                {
                    string key = s.Substring(2);
                    string val = "1";
                    int eq = key.IndexOf('=');
                    if (eq >= 0) { val = key.Substring(eq + 1); key = key.Substring(0, eq); }
                    else if (i + 1 < args.Length && !args[i + 1].StartsWith("--") && !IsBoolFlag(key))
                    { val = args[i + 1]; i++; }
                    named[key] = val;
                }
                else Positional.Add(s);
            }
        }

        static bool IsBoolFlag(string k)
        {
            k = k.ToLowerInvariant();
            return k == "12h" || k == "24h" || k == "metric" || k == "imperial" || k == "off";
        }

        public bool Has(string k) { return named.ContainsKey(k); }
        public string Get(string k) { string v; return named.TryGetValue(k, out v) ? v : null; }
    }
}
