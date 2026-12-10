using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.DataVisualization.Charting;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
    }
}

class MainForm : Form
{
    // ---- protocol ----
    static readonly Guid SVC_LEFUN = new Guid("000018d0-0000-1000-8000-00805f9b34fb");
    static readonly Guid CH_WRITE  = new Guid("00002d01-0000-1000-8000-00805f9b34fb");
    static readonly Guid CH_NOTIFY = new Guid("00002d00-0000-1000-8000-00805f9b34fb");
    const byte CMD_FIRMWARE = 0x00, CMD_BOND = 0x01, CMD_SETTINGS = 0x02, CMD_BATTERY = 0x03,
               CMD_TIME = 0x04, CMD_ALARM = 0x05, CMD_PROFILE = 0x06, CMD_FEATURES = 0x08,
               CMD_FIND = 0x09, CMD_FIND_PHONE = 0x0a, CMD_SEDENTARY = 0x0b, CMD_HYDRATION = 0x0c,
               CMD_REMOTE_CAM = 0x0e, CMD_PPG_START = 0x0f, CMD_PPG_RESULT = 0x10, CMD_PPG_DATA = 0x11,
               CMD_STEPS_DATA = 0x12, CMD_ACTIVITY_DATA = 0x13, CMD_SLEEP_TIME = 0x14, CMD_SLEEP_DATA = 0x15,
               CMD_NOTIFICATION = 0x17, CMD_LANGUAGE = 0x21;
    const byte OP_GET = 0, OP_SET = 1;

    BluetoothLEDevice dev;
    GattCharacteristic wc, nc;
    BluetoothLEAdvertisementWatcher watcher;
    ConcurrentQueue<byte[]> rx = new ConcurrentQueue<byte[]>();
    SemaphoreSlim notifLock = new SemaphoreSlim(1, 1);
    ulong addr;
    string addrFile;

    // ---- ui ----
    Label lblStatus, lblFw, lblBatt, lblTime;
    Button btnConnect, btnDisconnect;
    RadioButton rb24, rb12, rbMetric, rbImperial;
    NumericUpDown numOption, numHeight, numWeight, numAge, numSed, numHyd, numLang;
    CheckBox cbRaise, cbSed, cbHyd, cbCam, cbAnti;
    ComboBox cmbGender;
    DataGridView grid;
    TextBox txtRaw, txtRawOut, txtLog;
    TabControl tabs;

    // ---- reader ----
    string readerFile = "";
    string readerText = "";
    List<string> readerPages = new List<string>();
    int readerPage = 0;
    bool readerStop = false;
    Label lblReaderFile, lblReaderPage, lblReaderStatus;
    NumericUpDown numReaderChars, numReaderFrom, numReaderTo;
    TextBox txtReaderPreview;
    Button btnReaderPause;
    ProgressBar progReader;
    bool readerPaused = false;

    // ---- notifications ----
    static readonly string[] notifTypeNames = { "Text / SMS", "WeChat", "QQ", "Call", "WhatsApp", "Line", "Facebook", "Twitter", "LinkedIn", "KakaoTalk" };
    static readonly byte[] notifService = { 0x02, 0x08, 0x04, 0x01, 0x10, 0x10, 0x10, 0x10, 0x10, 0x10 };
    static readonly byte[] notifExt = { 0, 0, 0, 0, 4, 5, 1, 2, 3, 6 };
    ComboBox cmbNotifType;
    TextBox txtNotifBody;
    Label lblNotifCount;
    ListBox lstNotifHistory;
    TextBox txtWatchNotif;
    List<NotifEntry> notifHistory = new List<NotifEntry>();
    class NotifEntry { public DateTime Time; public int TypeIndex; public string Text; }

    // ---- live / health ----
    ConcurrentQueue<string> liveFeed = new ConcurrentQueue<string>();
    System.Windows.Forms.Timer liveTimer;
    TextBox txtLive;
    Label lblLiveLatest;
    CheckBox cbLiveRecord;
    NumericUpDown numDays;
    string lastRealtime;

    // ---- health / charts ----
    Chart chartHealth;
    ComboBox cmbChart;
    Label lblHealthSummary;
    List<StepDay> stepDays = new List<StepDay>();
    List<ActPoint> actPoints = new List<ActPoint>();
    List<SleepSeg> sleepSegs = new List<SleepSeg>();
    List<PpgPoint> hrPoints = new List<PpgPoint>();
    List<PpgPoint> spo2Points = new List<PpgPoint>();
    List<PpgPoint> bpPoints = new List<PpgPoint>();
    int sleepMinutesTotal = 0;
    int todaySteps = -1;

    class StepDay { public string Date; public int Steps; public int Dist; public int Cal; }
    class ActPoint { public string Label; public int Steps; public int Dist; public int Cal; }
    class SleepSeg { public string Label; public int Type; }
    class PpgPoint { public string Label; public int V1; public int V2; }

    public MainForm()
    {
        addrFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tf10gui.addr");
        Text = "TF10 PRO Control";
        Width = 820; Height = 720;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9f);
        BuildUi();
        this.Shown += async (s, e) => { await Guard(ConnectAsync); };
        this.FormClosing += (s, e) => Disconnect();
    }

    void Log(string msg)
    {
        if (txtLog.IsDisposed) return;
        if (txtLog.InvokeRequired) { txtLog.BeginInvoke((Action)(() => Log(msg))); return; }
        txtLog.AppendText(string.Format("[{0}] {1}{2}", DateTime.Now.ToString("HH:mm:ss"), msg, Environment.NewLine));
    }

    void SetStatus(string s, Color c)
    {
        if (lblStatus.InvokeRequired) { lblStatus.BeginInvoke((Action)(() => SetStatus(s, c))); return; }
        lblStatus.Text = s; lblStatus.ForeColor = c;
    }

    void UpdateButtons()
    {
        if (btnConnect.InvokeRequired) { btnConnect.BeginInvoke((Action)UpdateButtons); return; }
        bool c = dev != null;
        btnConnect.Enabled = !c;
        btnDisconnect.Enabled = c;
    }

    async Task Guard(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { Log("ERROR: " + ex.Message); }
        finally { UpdateButtons(); }
    }

    // ================= engine =================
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
        f[0] = 0xAB; f[1] = (byte)f.Length; f[2] = id;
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

    ulong? LoadAddr()
    {
        try { if (File.Exists(addrFile)) { ulong v; if (ulong.TryParse(File.ReadAllText(addrFile).Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v)) return v; } }
        catch { }
        return null;
    }

    async Task ConnectAsync()
    {
        if (dev != null) return;
        SetStatus("Scanning...", Color.DarkOrange);
        Log("Scanning for TF10 (make sure the watch is awake) ...");
        ulong? saved = LoadAddr();
        rx = new ConcurrentQueue<byte[]>();
        watcher = new BluetoothLEAdvertisementWatcher();
        watcher.ScanningMode = BluetoothLEScanningMode.Active;
        bool found = false; ulong hit = 0;
        watcher.Received += (s, e) =>
        {
            string nm = e.Advertisement.LocalName ?? "";
            if (nm.IndexOf("TF10", StringComparison.OrdinalIgnoreCase) >= 0 || (saved.HasValue && e.BluetoothAddress == saved.Value))
            { hit = e.BluetoothAddress; found = true; }
        };
        watcher.Start();
        var t0 = DateTime.Now;
        while (!found && (DateTime.Now - t0).TotalSeconds < 45) await Task.Delay(150);
        if (!found) { try { watcher.Stop(); } catch { } watcher = null; SetStatus("Not found", Color.Firebrick); Log("Watch not seen. Wake its screen and retry."); return; }
        addr = hit;
        SetStatus("Connecting...", Color.DarkOrange);
        Log(string.Format("Found {0:X12}. Connecting...", addr));

        foreach (var t in new[] { BluetoothAddressType.Public, BluetoothAddressType.Random })
        {
            for (int i = 0; i < 5 && dev == null; i++)
            {
                try { dev = await BluetoothLEDevice.FromBluetoothAddressAsync(hit, t); } catch { }
                if (dev == null) await Task.Delay(400);
            }
            if (dev != null) break;
        }
        if (dev == null) { SetStatus("Open failed", Color.Firebrick); Log("Could not open device."); return; }

        GattDeviceServicesResult res = null;
        for (int i = 0; i < 10; i++)
        {
            try { res = await dev.GetGattServicesAsync(BluetoothCacheMode.Uncached); } catch { }
            if (res != null && res.Status == GattCommunicationStatus.Success) break;
            await Task.Delay(800);
        }
        if (res == null || res.Status != GattCommunicationStatus.Success) { SetStatus("Discovery failed", Color.Firebrick); Log("GATT discovery failed."); return; }

        GattDeviceService svc = null;
        foreach (var s in res.Services) if (s.Uuid == SVC_LEFUN) svc = s;
        if (svc == null) { SetStatus("Wrong device", Color.Firebrick); Log("Lefun service not found."); return; }

        var cr = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        foreach (var c in cr.Characteristics)
        {
            if (c.Uuid == CH_WRITE) wc = c;
            if (c.Uuid == CH_NOTIFY) nc = c;
        }
        if (wc == null) { SetStatus("No write char", Color.Firebrick); Log("Write characteristic missing."); return; }

        if (nc != null)
        {
            nc.ValueChanged += (s, e) =>
            {
                try
                {
                    byte[] b = e.CharacteristicValue.ToArray();
                    byte cmd; byte[] p;
                    if (TryParse(b, out cmd, out p))
                    {
                        string line = string.Format("{0:HH:mm:ss.fff}  cmd=0x{1:X2}  {2}", DateTime.Now, cmd, DecodeFrame(cmd, p));
                        liveFeed.Enqueue(line);
                        lastRealtime = line;
                        OnLiveFrame(cmd, p);
                    }
                    rx.Enqueue(b);
                }
                catch { }
            };
            await nc.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify);
        }
        try { File.WriteAllText(addrFile, dev.BluetoothAddress.ToString("X12")); } catch { }
        SetStatus("Connected: " + dev.Name, Color.ForestGreen);
        Log("Connected to '" + dev.Name + "'.");
        await RefreshAll();
    }
    void Disconnect()
    {
        try { if (watcher != null) watcher.Stop(); } catch { }
        watcher = null;
        try { if (dev != null) dev.Dispose(); } catch { }
        dev = null; wc = null; nc = null;
        SetStatus("Disconnected", Color.Firebrick);
        UpdateButtons();
    }

    async Task<List<byte[]>> Exchange(byte id, byte[] prms, int timeoutMs, bool multiple)
    {
        if (dev == null) throw new InvalidOperationException("Not connected");
        byte[] tmp; while (rx.TryDequeue(out tmp)) { }
        byte[] frame = Build(id, prms);
        var st = await wc.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        var list = new List<byte[]>();
        int end = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < end)
        {
            byte[] n;
            if (rx.TryDequeue(out n))
            {
                byte c; byte[] p;
                if (TryParse(n, out c, out p) && c == id) { list.Add(p); if (!multiple) return list; }
            }
            else await Task.Delay(40);
        }
        return list;
    }

    async Task<List<byte[]>> ExchangeUntil(byte id, byte[] prms, int timeoutMs, Func<byte[], bool> done)
    {
        if (dev == null) throw new InvalidOperationException("Not connected");
        byte[] tmp; while (rx.TryDequeue(out tmp)) { }
        byte[] frame = Build(id, prms);
        await wc.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        var list = new List<byte[]>();
        int end = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < end && list.Count < 600)
        {
            byte[] n;
            if (rx.TryDequeue(out n))
            {
                byte c; byte[] p;
                if (TryParse(n, out c, out p) && c == id)
                {
                    list.Add(p);
                    if (done != null && done(p)) return list;
                }
            }
            else await Task.Delay(30);
        }
        return list;
    }

    static byte[] E(params byte[] b) { return b; }
    static bool Ok(byte[] p) { return p != null && p.Length >= 1 && p[p.Length - 1] == 1; }

    // ================= commands =================
    async Task RefreshAll()
    {
        await DoFirmware();
        await DoBattery();
        await DoGetTime();
        await DoGetSettings();
        await DoGetFeatures();
        await DoGetProfile();
        await DoGetAlarms();
    }

    async Task DoFirmware()
    {
        var r = await Exchange(CMD_FIRMWARE, new byte[0], 3000, false);
        if (r.Count == 0 || r[0].Length < 16) { lblFw.Text = "Firmware: (no response)"; return; }
        byte[] p = r[0];
        int support = p[0] | (p[1] << 8);
        int devType = (p[2] << 8) | p[3];
        string typeCode = Encoding.ASCII.GetString(p, 4, 4);
        int hw = (p[8] << 8) | p[9];
        int sw = (p[10] << 8) | p[11];
        string vendor = Encoding.ASCII.GetString(p, 12, 4);
        lblFw.Text = string.Format("Firmware: type {0} / hw {1} / sw {2} / vendor {3} / dev 0x{4:X4} / sup {5}",
            typeCode, hw, sw, vendor, devType, support);
        Log("Firmware read.");
    }

    async Task DoBattery()
    {
        var r = await Exchange(CMD_BATTERY, new byte[0], 3000, false);
        lblBatt.Text = (r.Count > 0 && r[0].Length >= 1) ? "Battery: " + r[0][0] + "%" : "Battery: (no response)";
    }

    async Task DoGetTime()
    {
        var r = await Exchange(CMD_TIME, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 7) { lblTime.Text = "Device time: (no response)"; return; }
        byte[] p = r[0];
        lblTime.Text = string.Format("Device time: 20{0:D2}-{1:D2}-{2:D2} {3:D2}:{4:D2}:{5:D2}", p[1], p[2], p[3], p[4], p[5], p[6]);
    }

    async Task DoSetTime()
    {
        DateTime dt = DateTime.Now;
        var r = await Exchange(CMD_TIME, E(OP_SET, (byte)(dt.Year - 2000), (byte)dt.Month, (byte)dt.Day, (byte)dt.Hour, (byte)dt.Minute, (byte)dt.Second), 3000, false);
        Log(Ok(r.Count > 0 ? r[0] : null) ? "Time set to PC clock." : "Time set failed/unsupported.");
        await DoGetTime();
    }

    async Task DoGetSettings()
    {
        var r = await Exchange(CMD_SETTINGS, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 4) { Log("No settings response."); return; }
        byte[] p = r[0];
        rb12.Checked = p[2] == 1; rb24.Checked = p[2] != 1;
        rbMetric.Checked = p[3] == 0; rbImperial.Checked = p[3] == 1;
        if (p[1] <= 24) numOption.Value = p[1];
        Log(string.Format("Settings: {0}, {1}, option1={2}", p[2] == 1 ? "12h" : "24h", p[3] == 0 ? "metric" : "imperial", p[1]));
    }

    async Task DoSetSettings()
    {
        byte ampm = (byte)(rb12.Checked ? 1 : 0);
        byte unit = (byte)(rbImperial.Checked ? 1 : 0);
        byte opt = (byte)numOption.Value;
        var r = await Exchange(CMD_SETTINGS, E(OP_SET, opt, ampm, unit), 3000, false);
        Log(Ok(r.Count > 0 ? r[0] : null) ? "Settings applied." : "Settings set failed/unsupported.");
        await DoGetSettings();
    }

    async Task<int> GetFeaturesRaw()
    {
        var r = await Exchange(CMD_FEATURES, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 3) return -1;
        return (r[0][1] << 8) | r[0][2];
    }

    async Task DoGetFeatures()
    {
        int f = await GetFeaturesRaw();
        if (f < 0) { Log("No features response."); return; }
        cbRaise.Checked = ((f >> 0) & 1) == 1;
        cbSed.Checked = ((f >> 1) & 1) == 1;
        cbHyd.Checked = ((f >> 2) & 1) == 1;
        cbCam.Checked = ((f >> 3) & 1) == 1;
        cbAnti.Checked = ((f >> 5) & 1) == 1;
        Log("Features read (0x" + f.ToString("X4") + ").");
    }

    async Task DoSetFeatures()
    {
        int f = 0;
        if (cbRaise.Checked) f |= 1 << 0;
        if (cbSed.Checked) f |= 1 << 1;
        if (cbHyd.Checked) f |= 1 << 2;
        if (cbCam.Checked) f |= 1 << 3;
        if (cbAnti.Checked) f |= 1 << 5;
        var r = await Exchange(CMD_FEATURES, E(OP_SET, (byte)((f >> 8) & 0xFF), (byte)(f & 0xFF)), 3000, false);
        Log(Ok(r.Count > 0 ? r[0] : null) ? "Features applied." : "Features set failed/unsupported.");
        await DoGetFeatures();
    }

    async Task DoGetProfile()
    {
        var r = await Exchange(CMD_PROFILE, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 5) { Log("No profile response."); return; }
        byte[] p = r[0];
        cmbGender.SelectedIndex = p[1] == 1 ? 1 : 0;
        SafeSet(numHeight, p[2]); SafeSet(numWeight, p[3]); SafeSet(numAge, p[4]);
        Log(string.Format("Profile: {0}, {1}cm, {2}kg, {3}y", p[1] == 1 ? "male" : "female", p[2], p[3], p[4]));
    }

    async Task DoSetProfile()
    {
        byte gender = (byte)(cmbGender.SelectedIndex == 1 ? 1 : 0);
        var r = await Exchange(CMD_PROFILE, E(OP_SET, gender, (byte)numHeight.Value, (byte)numWeight.Value, (byte)numAge.Value), 3000, false);
        Log(Ok(r.Count > 0 ? r[0] : null) ? "Profile applied." : "Profile set failed/unsupported.");
        await DoGetProfile();
    }

    async Task DoGetAlarms()
    {
        var r = await Exchange(CMD_ALARM, E(OP_GET), 2500, true);
        if (r.Count == 0) { Log("No alarm response."); return; }
        foreach (var p in r)
        {
            if (p.Length < 8) continue;
            int idx = p[1];
            if (idx < 0 || idx >= grid.Rows.Count) continue;
            var row = grid.Rows[idx];
            row.Cells[1].Value = p[2] == 1;
            row.Cells[2].Value = p[6].ToString();
            row.Cells[3].Value = p[7].ToString();
            row.Cells[4].Value = DaysToString(p[5]);
        }
        Log("Alarms read.");
    }

    async Task DoSetAlarms()
    {
        for (int i = 0; i < grid.Rows.Count; i++)
        {
            var row = grid.Rows[i];
            bool on = row.Cells[1].Value != null && Convert.ToBoolean(row.Cells[1].Value);
            int hour = ParseInt(row.Cells[2].Value, 0); int minute = ParseInt(row.Cells[3].Value, 0);
            byte dow = DaysToMask(Convert.ToString(row.Cells[4].Value));
            var r = await Exchange(CMD_ALARM, E(OP_SET, (byte)i, (byte)(on ? 1 : 0), (byte)0, (byte)0, dow, (byte)hour, (byte)minute), 3000, false);
            Log(string.Format("Alarm #{0}: {1}", i, Ok(r.Count > 0 ? r[0] : null) ? "OK" : "failed/unsupported"));
        }
        await DoGetAlarms();
    }

    async Task DoGetInterval(byte id, NumericUpDown num, string label)
    {
        var r = await Exchange(id, E(OP_GET), 3000, false);
        if (r.Count == 0 || r[0].Length < 2) { Log("No " + label + " response."); return; }
        if (r[0][1] > num.Maximum) num.Maximum = r[0][1];
        num.Value = r[0][1];
        Log(label + ": " + r[0][1]);
    }

    async Task DoSetInterval(byte id, NumericUpDown num, string label)
    {
        var r = await Exchange(id, E(OP_SET, (byte)num.Value), 3000, false);
        Log(Ok(r.Count > 0 ? r[0] : null) ? label + " applied." : label + " set failed/unsupported.");
        await DoGetInterval(id, num, label);
    }

    async Task DoLanguage()
    {
        var r = await Exchange(CMD_LANGUAGE, E((byte)numLang.Value), 3000, false);
        Log(Ok(r.Count > 0 ? r[0] : null) ? "Language applied." : "Language set failed/unsupported.");
    }

    async Task DoFind()
    {
        var r = await Exchange(CMD_FIND, new byte[0], 3000, false);
        Log(Ok(r.Count > 0 ? r[0] : null) ? "Find-device sent (watch should buzz)." : "Find-device failed/unsupported.");
    }

    async Task DoBond()
    {
        var r = await Exchange(CMD_BOND, new byte[0], 5000, false);
        if (r.Count == 0 || r[0].Length < 1) { Log("No bonding response."); return; }
        Log(r[0][0] == 0 ? "Already bonded." : r[0][0] == 1 ? "Bonding successful." : "Bond status " + r[0][0]);
    }

    async Task DoRaw()
    {
        byte[] frame = ParseHex(txtRaw.Text);
        if (frame == null || frame.Length < 2) { Log("Bad hex."); return; }
        byte[] tmp; while (rx.TryDequeue(out tmp)) { }
        Log("TX: " + BitConverter.ToString(frame));
        await wc.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
        int end = Environment.TickCount + 2500;
        var sb = new StringBuilder();
        while (Environment.TickCount < end)
        {
            byte[] n;
            if (rx.TryDequeue(out n)) sb.AppendLine(BitConverter.ToString(n));
            else await Task.Delay(40);
        }
        txtRawOut.Text = sb.ToString();
    }

    // ================= reader (PDF/TXT -> notifications) =================
    static string SanitizeForWatch(string s)
    {
        var sb = new StringBuilder(s.Length);
        bool lastSpace = false;
        foreach (char ch in s)
        {
            char c = ch;
            if (c == '\r' || c == '\n' || c == '\t') c = ' ';
            else if (c == '\u2018' || c == '\u2019') c = '\'';
            else if (c == '\u201C' || c == '\u201D') c = '"';
            else if (c == '\u2013' || c == '\u2014' || c == '\u2212') c = '-';
            else if (c == '\u2022') c = '*';
            else if (c == '\u00A0') c = ' ';
            if (c < 32 || c > 126) c = ' ';
            if (c == ' ') { if (lastSpace) continue; lastSpace = true; }
            else lastSpace = false;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    static string ExtractPdf(string pdf)
    {
        string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pdf2txt.py");
        if (!File.Exists(script)) throw new FileNotFoundException("pdf2txt.py not found next to the app.");
        string outFile = Path.Combine(Path.GetTempPath(), "tf10pdf_" + Guid.NewGuid().ToString("N") + ".txt");
        var psi = new ProcessStartInfo();
        psi.FileName = "python";
        psi.Arguments = "\"" + script + "\" \"" + pdf + "\" \"" + outFile + "\"";
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        var p = Process.Start(psi);
        string outp = p.StandardOutput.ReadToEnd();
        string err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 || !File.Exists(outFile))
            throw new Exception("PDF extraction failed: " + (err.Length > 0 ? err : outp));
        string text = File.ReadAllText(outFile, Encoding.UTF8);
        try { File.Delete(outFile); } catch { }
        if (text.Trim().Length == 0) throw new Exception("No text extracted (likely a scanned/image PDF).");
        return text;
    }

    async Task DoOpenDoc()
    {
        string file;
        using (var dlg = new OpenFileDialog())
        {
            dlg.Filter = "Documents (*.pdf;*.txt)|*.pdf;*.txt|PDF (*.pdf)|*.pdf|Text (*.txt)|*.txt|All files (*.*)|*.*";
            if (dlg.ShowDialog() != DialogResult.OK) return;
            file = dlg.FileName;
        }
        readerStop = true; // cancel any in-flight send
        readerPaused = false; UpdatePauseButton();
        string ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext == ".pdf")
            readerText = await Task.Run(() => ExtractPdf(file));
        else
            readerText = await Task.Run(() => File.ReadAllText(file));
        readerFile = file;
        readerPage = 0;
        lblReaderFile.Text = Path.GetFileName(file);
        Repaginate();
        Log(string.Format("Loaded '{0}': {1} chars, {2} pages.", Path.GetFileName(file), readerText.Length, readerPages.Count));
    }

    void Repaginate()
    {
        if (numReaderChars == null) return;
        int size = (int)numReaderChars.Value;
        readerPages.Clear();
        string t = SanitizeForWatch(readerText);
        int i = 0;
        while (i < t.Length)
        {
            int n = Math.Min(size, t.Length - i);
            if (i + n < t.Length)
            {
                int cut = t.LastIndexOf(' ', i + n - 1);
                if (cut > i) n = cut - i + 1;
            }
            string page = t.Substring(i, n).Trim();
            if (page.Length > 0) readerPages.Add(page);
            i += n;
            while (i < t.Length && t[i] == ' ') i++;
        }
        if (readerPage >= readerPages.Count) readerPage = Math.Max(0, readerPages.Count - 1);
        if (numReaderFrom != null)
        {
            int max = Math.Max(1, readerPages.Count);
            numReaderFrom.Maximum = max; numReaderTo.Maximum = max;
            numReaderFrom.Value = 1;
            numReaderTo.Value = max;
        }
        if (progReader != null) progReader.Maximum = Math.Max(1, readerPages.Count);
        ShowPage();
    }

    void ShowPage()
    {
        if (txtReaderPreview == null) return;
        if (readerPages.Count == 0)
        {
            txtReaderPreview.Text = "";
            lblReaderPage.Text = "Page -/-";
            if (progReader != null) progReader.Value = 0;
            return;
        }
        if (readerPage < 0) readerPage = 0;
        if (readerPage >= readerPages.Count) readerPage = readerPages.Count - 1;
        txtReaderPreview.Text = readerPages[readerPage];
        lblReaderPage.Text = string.Format("Page {0} / {1}", readerPage + 1, readerPages.Count);
        if (progReader != null) progReader.Value = Math.Min(progReader.Maximum, readerPage + 1);
    }

    void ReaderPrev() { if (readerPage > 0) { readerPage--; ShowPage(); } }
    void ReaderNext() { if (readerPage + 1 < readerPages.Count) { readerPage++; ShowPage(); } }
    void DoStop() { readerStop = true; readerPaused = false; UpdatePauseButton(); if (lblReaderStatus != null) lblReaderStatus.Text = "Stopping..."; }

    async Task SendNotificationText(string text)
    {
        await SendNotification(text, 0x02, 0, false, true);
    }

    async Task SendNotification(string text, byte serviceType, byte extType, bool extended, bool cancellable)
    {
        if (dev == null || wc == null) throw new InvalidOperationException("Not connected");
        byte[] bytes = Encoding.ASCII.GetBytes(text);
        if (bytes.Length > 254) Array.Resize(ref bytes, 254);
        if (bytes.Length == 0) return;
        int maxPayload = extended ? 12 : 13;
        int total = (bytes.Length + maxPayload - 1) / maxPayload;
        int hdr = extended ? 4 : 3;
        await notifLock.WaitAsync();
        try
        {
            for (int piece = 0; piece < total; piece++)
            {
                if (cancellable && readerStop) throw new OperationCanceledException("Stopped");
                int off = piece * maxPayload;
                int cnt = Math.Min(maxPayload, bytes.Length - off);
                byte[] prms = new byte[hdr + cnt];
                prms[0] = serviceType;
                prms[1] = (byte)total;
                prms[2] = (byte)(piece + 1);
                if (extended) prms[3] = extType;
                Array.Copy(bytes, off, prms, hdr, cnt);
                await wc.WriteValueAsync(Build(CMD_NOTIFICATION, prms).AsBuffer(), GattWriteOption.WriteWithoutResponse);
                await Task.Delay(120);
            }
        }
        finally { notifLock.Release(); }
    }

    async Task DoSendPage()
    {
        if (dev == null) { Log("Not connected."); return; }
        if (readerPages.Count == 0) { Log("Open a document first."); return; }
        readerStop = false; readerPaused = false; UpdatePauseButton();
        try
        {
            await SendNotificationText(readerPages[readerPage]);
            progReader.Value = Math.Min(progReader.Maximum, readerPage + 1);
            lblReaderStatus.Text = string.Format("Sent page {0}/{1}", readerPage + 1, readerPages.Count);
            Log(string.Format("Sent page {0}/{1} ({2} chars).", readerPage + 1, readerPages.Count, readerPages[readerPage].Length));
        }
        catch (OperationCanceledException) { Log("Send stopped."); }
    }

    async Task DoSendFromHere()
    {
        await SendLoop(readerPage, readerPages.Count - 1);
    }

    async Task DoSendRange()
    {
        int from = (int)numReaderFrom.Value - 1;
        int to = (int)numReaderTo.Value - 1;
        await SendLoop(from, to);
    }

    async Task SendLoop(int from, int to)
    {
        if (dev == null) { Log("Not connected."); return; }
        if (readerPages.Count == 0) { Log("Open a document first."); return; }
        from = Math.Max(0, Math.Min(from, readerPages.Count - 1));
        to = Math.Max(from, Math.Min(to, readerPages.Count - 1));
        readerStop = false; readerPaused = false; UpdatePauseButton();
        progReader.Maximum = Math.Max(1, readerPages.Count);
        for (int i = from; i <= to; i++)
        {
            if (readerStop) { Log("Send stopped at page " + (i + 1) + "."); break; }
            if (dev == null) { Log("Disconnected."); break; }
            await WaitIfPaused();
            if (readerStop) break;
            readerPage = i;
            ShowPage();
            lblReaderStatus.Text = string.Format("Sending {0}/{1}...", i + 1, readerPages.Count);
            try
            {
                await SendNotificationText(readerPages[i]);
            }
            catch (OperationCanceledException) { Log("Send stopped at page " + (i + 1) + "."); break; }
            progReader.Value = Math.Min(progReader.Maximum, i + 1);
            Log(string.Format("Sent page {0}/{1} ({2} chars).", i + 1, readerPages.Count, readerPages[i].Length));
            if (i < to) await Task.Delay(400);
        }
        if (!readerStop) lblReaderStatus.Text = "Done.";
        ShowPage();
    }

    async Task WaitIfPaused()
    {
        while (readerPaused && !readerStop) await Task.Delay(200);
    }

    void TogglePause()
    {
        readerPaused = !readerPaused;
        UpdatePauseButton();
        Log(readerPaused ? "Paused." : "Resumed.");
    }

    void UpdatePauseButton()
    {
        if (btnReaderPause != null) btnReaderPause.Text = readerPaused ? "Resume" : "Pause";
    }

    // ================= notifications (compose / history / clear) =================
    string NotifHistoryFile { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "notifications_history.txt"); } }

    void LoadHistory()
    {
        notifHistory.Clear();
        try
        {
            if (File.Exists(NotifHistoryFile))
            {
                foreach (var line in File.ReadAllLines(NotifHistoryFile))
                {
                    var parts = line.Split(new[] { '|' }, 3);
                    if (parts.Length < 3) continue;
                    DateTime dt; int ti;
                    if (!DateTime.TryParse(parts[0], out dt)) continue;
                    if (!int.TryParse(parts[1], out ti)) ti = 0;
                    notifHistory.Add(new NotifEntry { Time = dt, TypeIndex = ti, Text = parts[2] });
                }
            }
        }
        catch { }
        RefreshHistoryList();
    }

    void SaveHistory()
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var e in notifHistory)
                sb.AppendLine(string.Format("{0:yyyy-MM-dd HH:mm:ss}|{1}|{2}", e.Time, e.TypeIndex, e.Text.Replace("|", "/")));
            File.WriteAllText(NotifHistoryFile, sb.ToString());
        }
        catch { }
    }

    void RefreshHistoryList()
    {
        if (lstNotifHistory == null) return;
        lstNotifHistory.BeginUpdate();
        lstNotifHistory.Items.Clear();
        foreach (var e in notifHistory)
        {
            string t = e.Text;
            if (t.Length > 70) t = t.Substring(0, 70) + "...";
            int ti = Math.Max(0, Math.Min(notifTypeNames.Length - 1, e.TypeIndex));
            lstNotifHistory.Items.Add(string.Format("{0} [{1}] {2}", e.Time.ToString("MM-dd HH:mm"), notifTypeNames[ti], t));
        }
        lstNotifHistory.EndUpdate();
    }

    void AddHistory(int ti, string text)
    {
        notifHistory.Insert(0, new NotifEntry { Time = DateTime.Now, TypeIndex = ti, Text = text });
        while (notifHistory.Count > 200) notifHistory.RemoveAt(notifHistory.Count - 1);
        SaveHistory();
        RefreshHistoryList();
    }

    async Task DoNotifSend()
    {
        if (dev == null) { Log("Not connected."); return; }
        string text = SanitizeForWatch(txtNotifBody.Text);
        if (text.Length == 0) { Log("Type a message first."); return; }
        int ti = cmbNotifType.SelectedIndex; if (ti < 0) ti = 0;
        await SendNotification(text, notifService[ti], notifExt[ti], notifService[ti] == 0x10, false);
        AddHistory(ti, text);
        Log("Notification sent (" + notifTypeNames[ti] + ").");
    }

    async Task DoNotifResend()
    {
        int i = lstNotifHistory.SelectedIndex;
        if (i < 0 || i >= notifHistory.Count) { Log("Select a history item first."); return; }
        if (dev == null) { Log("Not connected."); return; }
        var e = notifHistory[i];
        int ti = Math.Max(0, Math.Min(notifTypeNames.Length - 1, e.TypeIndex));
        await SendNotification(e.Text, notifService[ti], notifExt[ti], notifService[ti] == 0x10, false);
        Log("Resent selected notification.");
    }

    void DoNotifLoad()
    {
        int i = lstNotifHistory.SelectedIndex;
        if (i < 0 || i >= notifHistory.Count) return;
        var e = notifHistory[i];
        cmbNotifType.SelectedIndex = Math.Max(0, Math.Min(notifTypeNames.Length - 1, e.TypeIndex));
        txtNotifBody.Text = e.Text;
    }

    void DoNotifDelete()
    {
        int i = lstNotifHistory.SelectedIndex;
        if (i < 0 || i >= notifHistory.Count) return;
        notifHistory.RemoveAt(i);
        SaveHistory();
        RefreshHistoryList();
    }

    void DoNotifClearHistory()
    {
        if (notifHistory.Count == 0) return;
        if (MessageBox.Show("Delete all saved notification history?", "Confirm", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        notifHistory.Clear();
        SaveHistory();
        RefreshHistoryList();
    }

    async Task DoWatchNotifProbe(bool clear)
    {
        if (dev == null) { Log("Not connected."); return; }
        if (txtWatchNotif != null) { txtWatchNotif.Clear(); txtWatchNotif.Text = (clear ? "Deleting on watch (probe)..." : "Reading from watch (probe)...") + Environment.NewLine; }
        Log(clear ? "Probing notification-delete frames..." : "Probing notification-read frames...");
        var frames = new List<byte[]>();
        if (clear)
        {
            frames.Add(Build(CMD_NOTIFICATION, new byte[] { 0x00, 0x01, 0x01 }));
            frames.Add(Build(CMD_NOTIFICATION, new byte[] { 0x1F, 0x01, 0x01 }));
            frames.Add(Build(CMD_NOTIFICATION, new byte[] { 0x00 }));
            frames.Add(Build(CMD_NOTIFICATION, new byte[] { 0x02, 0x00, 0x00 }));
            frames.Add(Build(CMD_NOTIFICATION, new byte[] { 0xFF, 0x01, 0x01 }));
        }
        else
        {
            frames.Add(Build((byte)0x16, new byte[] { 0x00 }));
            frames.Add(Build(CMD_NOTIFICATION, new byte[] { 0x00 }));
            frames.Add(Build(CMD_NOTIFICATION, new byte[] { 0x01 }));
            frames.Add(Build((byte)0x18, new byte[] { 0x00 }));
        }
        int hits = 0;
        foreach (var f in frames)
        {
            byte[] tmp; while (rx.TryDequeue(out tmp)) { }
            Log("TX " + BitConverter.ToString(f));
            await wc.WriteValueAsync(f.AsBuffer(), GattWriteOption.WriteWithoutResponse);
            int end = Environment.TickCount + 900;
            while (Environment.TickCount < end)
            {
                byte[] n;
                if (rx.TryDequeue(out n))
                {
                    Log("RX " + BitConverter.ToString(n));
                    if (AppendWatchNotif(n)) hits++;
                }
                else await Task.Delay(40);
            }
        }
        if (txtWatchNotif != null && hits == 0)
        {
            txtWatchNotif.AppendText(clear
                ? "No watch response. Lefun has no documented notification-delete command."
                : "No watch response. Lefun notifications are send-only; the watch does not expose stored notifications.");
            txtWatchNotif.AppendText(Environment.NewLine);
        }
        Log(clear ? "Delete-on-watch probe finished." : "Read-from-watch probe finished.");
    }

    bool AppendWatchNotif(byte[] frame)
    {
        byte cmd; byte[] p;
        if (!TryParse(frame, out cmd, out p)) return false;
        if (cmd != CMD_NOTIFICATION && cmd != 0x16 && cmd != 0x18) return false;
        string txt = ExtractText(p);
        if (txtWatchNotif != null)
            txtWatchNotif.AppendText(string.Format("{0:HH:mm:ss} cmd=0x{1:X2} {2}{3}{4}",
                DateTime.Now, cmd, p == null ? "" : BitConverter.ToString(p),
                txt.Length > 0 ? "  => " : "", txt) + Environment.NewLine);
        return txt.Length > 0;
    }

    static string ExtractText(byte[] p)
    {
        if (p == null || p.Length == 0) return "";
        var sb = new StringBuilder();
        foreach (byte b in p) if (b >= 32 && b < 127) sb.Append((char)b);
        string s = sb.ToString().Trim();
        return s.Length >= 3 ? s : "";
    }

    // ================= live feed / data collection =================
    string LiveLogFile { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "live_log.txt"); } }

    void DrainLive()
    {
        if (txtLive == null) return;
        var sb = new StringBuilder();
        int n = 0; string line;
        while (n < 60 && liveFeed.TryDequeue(out line)) { sb.AppendLine(line); n++; }
        if (n == 0) return;
        txtLive.AppendText(sb.ToString());
        if (txtLive.TextLength > 60000) txtLive.Text = txtLive.Text.Substring(txtLive.TextLength - 40000);
        txtLive.SelectionStart = txtLive.TextLength;
        txtLive.ScrollToCaret();
        if (lblLiveLatest != null && lastRealtime != null) lblLiveLatest.Text = "Last: " + lastRealtime;
        if (cbLiveRecord != null && cbLiveRecord.Checked)
        { try { File.AppendAllText(LiveLogFile, sb.ToString()); } catch { } }
    }

    string CsvPath(string name) { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name); }

    async Task<StepDay> DoSteps(int daysAgo)
    {
        var r = await Exchange(CMD_STEPS_DATA, E((byte)daysAgo), 4000, false);
        if (r.Count == 0 || r[0].Length < 16) { Log("No steps data (daysAgo=" + daysAgo + ")."); return null; }
        byte[] p = r[0];
        int steps = BeInt(p, 4), dist = BeInt(p, 8), cal = BeInt(p, 12);
        string date = string.Format("20{0:D2}-{1:D2}-{2:D2}", p[1], p[2], p[3]);
        Log(string.Format("Steps {0}: {1} steps, {2} m, {3} kcal", date, steps, dist, cal));
        AppendCsv(CsvPath("steps.csv"), "date,daysAgo,steps,distance_m,calories", string.Format("{0},{1},{2},{3},{4}", date, daysAgo, steps, dist, cal));
        if (daysAgo == 0) { todaySteps = steps; UpdateHealthSummary(); }
        return new StepDay { Date = date, Steps = steps, Dist = dist, Cal = cal };
    }

    async Task Do7DaySteps()
    {
        stepDays.Clear();
        for (int d = 6; d >= 0; d--) { var sd = await DoSteps(d); if (sd != null) stepDays.Add(sd); await Task.Delay(150); }
        if (cmbChart != null) cmbChart.SelectedIndex = 0;
        RefreshChart();
    }

    async Task DoActivity(int daysAgo)
    {
        var r = await ExchangeUntil(CMD_ACTIVITY_DATA, E((byte)daysAgo), 8000, p => p.Length >= 3 && p[1] > 0 && p[2] >= p[1]);
        if (r.Count == 0) { Log("No activity data (daysAgo=" + daysAgo + ")."); return; }
        Log(string.Format("Activity daysAgo {0}: {1} records.", daysAgo, r[0].Length >= 2 ? r[0][1] : 0));
        actPoints.Clear();
        foreach (var p in r)
        {
            if (p.Length < 14) continue;
            string date = string.Format("20{0:D2}-{1:D2}-{2:D2}", p[3], p[4], p[5]);
            string time = string.Format("{0:D2}:{1:D2}", p[6], p[7]);
            int steps = BeShort(p, 8), dist = BeShort(p, 10), cal = BeShort(p, 12);
            Log(string.Format("  #{0}/{1} {2} {3}: {4} steps, {5} m, {6} kcal", p[2], p[1], date, time, steps, dist, cal));
            AppendCsv(CsvPath("activity.csv"), "date,time,daysAgo,steps,distance_m,calories", string.Format("{0},{1},{2},{3},{4},{5}", date, time, daysAgo, steps, dist, cal));
            actPoints.Add(new ActPoint { Label = time, Steps = steps, Dist = dist, Cal = cal });
        }
        if (cmbChart != null) cmbChart.SelectedIndex = 1;
        RefreshChart();
    }

    async Task DoSleepTime(int daysAgo)
    {
        var r = await Exchange(CMD_SLEEP_TIME, E((byte)daysAgo), 4000, false);
        if (r.Count == 0 || r[0].Length < 6) { Log("No sleep summary (daysAgo=" + daysAgo + ")."); return; }
        byte[] p = r[0];
        int mins = BeShort(p, 4);
        sleepMinutesTotal = mins;
        string date = string.Format("20{0:D2}-{1:D2}-{2:D2}", p[1], p[2], p[3]);
        Log(string.Format("Sleep {0}: {1} min ({2}h{3:D2}m)", date, mins, mins / 60, mins % 60));
        AppendCsv(CsvPath("sleep.csv"), "date,daysAgo,minutes", string.Format("{0},{1},{2}", date, daysAgo, mins));
        UpdateHealthSummary();
    }

    async Task DoSleepStages(int daysAgo)
    {
        var r = await ExchangeUntil(CMD_SLEEP_DATA, E((byte)daysAgo), 8000, p => p.Length >= 5 && BeShort(p, 3) >= BeShort(p, 1));
        if (r.Count == 0) { Log("No sleep stages (daysAgo=" + daysAgo + ")."); return; }
        Log(string.Format("Sleep stages daysAgo {0}: {1} records.", daysAgo, r.Count));
        sleepSegs.Clear();
        foreach (var p in r)
        {
            if (p.Length < 11) continue;
            int type = p[10];
            string tn = type == 1 ? "awake" : type == 2 ? "light" : type == 3 ? "deep" : ("type" + type);
            string date = string.Format("20{0:D2}-{1:D2}-{2:D2}", p[5], p[6], p[7]);
            string time = string.Format("{0:D2}:{1:D2}", p[8], p[9]);
            Log(string.Format("  {0} {1} {2}", date, time, tn));
            AppendCsv(CsvPath("sleep_stages.csv"), "date,time,daysAgo,type", string.Format("{0},{1},{2},{3}", date, time, daysAgo, tn));
            sleepSegs.Add(new SleepSeg { Label = time, Type = type });
        }
        if (cmbChart != null) cmbChart.SelectedIndex = 2;
        RefreshChart();
    }

    async Task DoStartPpg(int type)
    {
        var r = await Exchange(CMD_PPG_START, E((byte)(1 << type)), 5000, false);
        if (r.Count > 0 && r[0].Length >= 2) Log("PPG start (type " + type + "): " + (r[0][1] == 1 ? "ok" : "failed"));
        else Log("PPG start (type " + type + "): no response.");
        Log("Watch will push live readings to the feed above.");
    }

    async Task DoPpgData(int type)
    {
        var r = await ExchangeUntil(CMD_PPG_DATA, E((byte)(1 << type)), 8000, p => p.Length >= 3 && p[1] > 0 && p[2] >= p[1]);
        if (r.Count == 0) { Log("No PPG history (type " + type + ")."); return; }
        Log("PPG history type " + type + ": " + r.Count + " records.");
        var target = type == 0 ? hrPoints : type == 2 ? spo2Points : bpPoints;
        target.Clear();
        foreach (var p in r)
        {
            if (p.Length < 10) continue;
            int t = LowestBit(p[0]);
            int dl = t == 1 ? 2 : 1;
            if (p.Length < 9 + dl) continue;
            string v = t == 0 ? (p[9] + " bpm") : t == 2 ? (p[9] + "%") : (p[9] + "/" + p[10]);
            string date = string.Format("20{0:D2}-{1:D2}-{2:D2}", p[3], p[4], p[5]);
            string time = string.Format("{0:D2}:{1:D2}:{2:D2}", p[6], p[7], p[8]);
            Log(string.Format("  {0} {1} = {2}", date, time, v));
            AppendCsv(CsvPath("ppg.csv"), "type,date,time,value1,value2", string.Format("{0},{1},{2},{3},{4}", t, date, time, p[9], dl > 1 ? p[10] : 0));
            target.Add(new PpgPoint { Label = time, V1 = p[9], V2 = dl > 1 ? p[10] : 0 });
        }
        if (cmbChart != null) cmbChart.SelectedIndex = type == 0 ? 3 : type == 2 ? 4 : 5;
        RefreshChart();
        UpdateHealthSummary();
    }

    // ================= health charts =================
    void OnLiveFrame(byte cmd, byte[] p)
    {
        if (cmd == CMD_PPG_RESULT && p != null && p.Length >= 2)
        {
            int t = LowestBit(p[0]);
            int v1 = p[1];
            int v2 = p.Length > 2 ? p[2] : 0;
            string label = DateTime.Now.ToString("HH:mm:ss");
            if (!IsDisposed) BeginInvoke((Action)(() => AddPpgPoint(t, v1, v2, label)));
        }
    }

    int ModeForPpg(int type) { return type == 0 ? 3 : type == 2 ? 4 : 5; }

    void AddPpgPoint(int type, int v1, int v2, string label)
    {
        var target = type == 0 ? hrPoints : type == 2 ? spo2Points : bpPoints;
        target.Add(new PpgPoint { Label = label, V1 = v1, V2 = v2 });
        while (target.Count > 200) target.RemoveAt(0);
        UpdateHealthSummary();
        if (cmbChart != null && cmbChart.SelectedIndex == ModeForPpg(type)) RefreshChart();
    }

    void UpdateHealthSummary()
    {
        if (lblHealthSummary == null) return;
        int steps = todaySteps;
        if (steps < 0 && stepDays.Count > 0) steps = stepDays[stepDays.Count - 1].Steps;
        string hr = hrPoints.Count > 0 ? hrPoints[hrPoints.Count - 1].V1 + " bpm" : "-";
        string spo2 = spo2Points.Count > 0 ? spo2Points[spo2Points.Count - 1].V1 + "%" : "-";
        string bp = bpPoints.Count > 0 ? bpPoints[bpPoints.Count - 1].V1 + "/" + bpPoints[bpPoints.Count - 1].V2 : "-";
        string sleep = sleepMinutesTotal > 0 ? (sleepMinutesTotal / 60) + "h" + (sleepMinutesTotal % 60).ToString("D2") + "m" : "-";
        lblHealthSummary.Text = string.Format("Steps {0} | Sleep {1} | HR {2} | SpO2 {3} | BP {4}",
            steps >= 0 ? steps.ToString() : "-", sleep, hr, spo2, bp);
    }

    void RefreshChart()
    {
        if (chartHealth == null) return;
        chartHealth.Series.Clear();
        chartHealth.Titles.Clear();
        int mode = cmbChart == null ? 0 : cmbChart.SelectedIndex;
        if (mode == 0)
        {
            if (stepDays.Count == 0) chartHealth.Titles.Add("Steps: no data yet (click 7-day steps)");
            else
            {
                var s = new Series("Steps");
                s.ChartType = SeriesChartType.Column;
                s.IsValueShownAsLabel = true;
                s.Color = Color.SteelBlue;
                foreach (var d in stepDays)
                {
                    string lbl = d.Date.Length >= 5 ? d.Date.Substring(5) : d.Date;
                    s.Points.AddXY(lbl, d.Steps);
                }
                chartHealth.Series.Add(s);
                chartHealth.Titles.Add("Steps - last " + stepDays.Count + " days");
            }
        }
        else if (mode == 1)
        {
            if (actPoints.Count == 0) chartHealth.Titles.Add("Activity: no data yet (click Activity)");
            else
            {
                var s = new Series("Steps");
                s.ChartType = SeriesChartType.Line;
                s.BorderWidth = 2;
                s.MarkerStyle = MarkerStyle.Circle;
                s.MarkerSize = 6;
                s.Color = Color.SeaGreen;
                foreach (var p in actPoints) s.Points.AddXY(p.Label, p.Steps);
                chartHealth.Series.Add(s);
                chartHealth.Titles.Add("Activity for selected day");
            }
        }
        else if (mode == 2)
        {
            int awake = 0, light = 0, deep = 0;
            foreach (var g in sleepSegs)
            {
                if (g.Type == 1) awake++;
                else if (g.Type == 2) light++;
                else if (g.Type == 3) deep++;
            }
            if (awake + light + deep == 0) chartHealth.Titles.Add("Sleep stages: no data yet (click Sleep stages)");
            else
            {
                var s = new Series("Sleep");
                s.ChartType = SeriesChartType.Pie;
                int i0 = s.Points.AddXY("Awake", awake); s.Points[i0].Color = Color.Orange;
                int i1 = s.Points.AddXY("Light", light); s.Points[i1].Color = Color.DodgerBlue;
                int i2 = s.Points.AddXY("Deep", deep); s.Points[i2].Color = Color.DarkBlue;
                s.IsValueShownAsLabel = true;
                chartHealth.Series.Add(s);
                chartHealth.Titles.Add("Sleep stages" + (sleepMinutesTotal > 0
                    ? " (" + (sleepMinutesTotal / 60) + "h" + (sleepMinutesTotal % 60).ToString("D2") + "m)"
                    : ""));
            }
        }
        else if (mode == 3 || mode == 4)
        {
            var list = mode == 3 ? hrPoints : spo2Points;
            string name = mode == 3 ? "Heart rate" : "SpO2";
            if (list.Count == 0) chartHealth.Titles.Add(name + ": no data yet");
            else
            {
                var s = new Series(name);
                s.ChartType = SeriesChartType.Line;
                s.BorderWidth = 2;
                s.MarkerStyle = MarkerStyle.Circle;
                s.MarkerSize = 5;
                s.Color = mode == 3 ? Color.Crimson : Color.MediumPurple;
                foreach (var p in list) s.Points.AddXY(p.Label, p.V1);
                chartHealth.Series.Add(s);
                chartHealth.Titles.Add(name);
            }
        }
        else
        {
            if (bpPoints.Count == 0) chartHealth.Titles.Add("Blood pressure: no data yet");
            else
            {
                var sys = new Series("Systolic");
                sys.ChartType = SeriesChartType.Line;
                sys.BorderWidth = 2;
                sys.MarkerStyle = MarkerStyle.Circle;
                sys.Color = Color.Firebrick;
                var dia = new Series("Diastolic");
                dia.ChartType = SeriesChartType.Line;
                dia.BorderWidth = 2;
                dia.MarkerStyle = MarkerStyle.Circle;
                dia.Color = Color.RoyalBlue;
                foreach (var p in bpPoints) { sys.Points.AddXY(p.Label, p.V1); dia.Points.AddXY(p.Label, p.V2); }
                chartHealth.Series.Add(sys);
                chartHealth.Series.Add(dia);
                chartHealth.Titles.Add("Blood pressure");
            }
        }
        if (chartHealth.ChartAreas.Count > 0)
        {
            var ca = chartHealth.ChartAreas[0];
            ca.AxisX.LabelStyle.Angle = (mode == 0 || mode == 1) ? -45 : 0;
            ca.AxisX.Interval = mode == 0 ? 1 : 0;
        }
        chartHealth.Invalidate();
    }

    // ================= helpers =================
    static int BeInt(byte[] p, int o) { return (p[o] << 24) | (p[o + 1] << 16) | (p[o + 2] << 8) | p[o + 3]; }
    static int BeShort(byte[] p, int o) { return (p[o] << 8) | p[o + 1]; }
    static int LowestBit(int v) { if (v == 0) return -1; int i = 0; while ((v & 1) == 0) { i++; v >>= 1; } return i; }

    static string DecodeFrame(byte cmd, byte[] p)
    {
        try
        {
            switch (cmd)
            {
                case CMD_FIND_PHONE: return "Find-phone request (watch -> phone)";
                case CMD_REMOTE_CAM: return "Remote camera triggered (watch -> phone)";
                case CMD_PPG_RESULT:
                    {
                        if (p == null || p.Length < 1) return "PPG result";
                        int t = LowestBit(p[0]);
                        if (t == 0) return "PPG heart rate = " + (p.Length > 1 ? p[1].ToString() : "?") + " bpm";
                        if (t == 1) return "PPG blood pressure = " + (p.Length > 2 ? (p[1] + "/" + p[2]) : "?");
                        if (t == 2) return "PPG SpO2 = " + (p.Length > 1 ? p[1].ToString() : "?") + "%";
                        return "PPG type " + t;
                    }
                case CMD_PPG_DATA:
                    {
                        if (p == null || p.Length < 10) return "PPG data";
                        int t = LowestBit(p[0]);
                        int dl = t == 1 ? 2 : 1;
                        if (p.Length < 9 + dl) return "PPG data";
                        string v = t == 0 ? (p[9] + " bpm") : t == 2 ? (p[9] + "%") : (p[9] + "/" + p[10]);
                        return string.Format("PPG[{0}] #{1}/{2} 20{3:D2}-{4:D2}-{5:D2} {6:D2}:{7:D2}:{8:D2} = {9}", t, p[2], p[1], p[3], p[4], p[5], p[6], p[7], p[8], v);
                    }
                case CMD_STEPS_DATA:
                    {
                        if (p == null || p.Length < 16) return "Steps data";
                        return string.Format("Steps 20{0:D2}-{1:D2}-{2:D2}: {3} steps, {4} m, {5} kcal", p[1], p[2], p[3], BeInt(p, 4), BeInt(p, 8), BeInt(p, 12));
                    }
                case CMD_ACTIVITY_DATA:
                    {
                        if (p == null || p.Length < 14) return "Activity data";
                        return string.Format("Activity #{0}/{1} 20{2:D2}-{3:D2}-{4:D2} {5:D2}:{6:D2}: {7} steps, {8} m, {9} kcal", p[2], p[1], p[3], p[4], p[5], p[6], p[7], BeShort(p, 8), BeShort(p, 10), BeShort(p, 12));
                    }
                case CMD_SLEEP_TIME:
                    {
                        if (p == null || p.Length < 6) return "Sleep time";
                        return string.Format("Sleep 20{0:D2}-{1:D2}-{2:D2}: {3} min", p[1], p[2], p[3], BeShort(p, 4));
                    }
                case CMD_SLEEP_DATA:
                    {
                        if (p == null || p.Length < 11) return "Sleep stage";
                        int tp = p[10];
                        string tn = tp == 1 ? "awake" : tp == 2 ? "light" : tp == 3 ? "deep" : ("type" + tp);
                        return string.Format("Sleep stage 20{0:D2}-{1:D2}-{2:D2} {3:D2}:{4:D2} {5}", p[5], p[6], p[7], p[8], p[9], tn);
                    }
                case CMD_NOTIFICATION: return "Notification ack";
                case CMD_BATTERY: return p != null && p.Length > 0 ? ("Battery = " + p[0] + "%") : "Battery";
                default: return "";
            }
        }
        catch { return ""; }
    }

    static void AppendCsv(string path, string header, string row)
    {
        try
        {
            bool exists = File.Exists(path);
            using (var sw = new StreamWriter(path, true, Encoding.UTF8))
            {
                if (!exists) sw.WriteLine(header);
                sw.WriteLine(row);
            }
        }
        catch { }
    }
    static void SafeSet(NumericUpDown n, int v) { if (v >= n.Minimum && v <= n.Maximum) n.Value = v; else n.Value = Math.Max(n.Minimum, Math.Min(n.Maximum, v)); }
    static int ParseInt(object o, int def) { try { return int.Parse(Convert.ToString(o)); } catch { return def; } }
    static string DaysToString(byte mask)
    {
        string[] d = { "Su", "Mo", "Tu", "We", "Th", "Fr", "Sa" };
        var sb = new StringBuilder();
        for (int i = 0; i < 7; i++) if ((mask & (1 << i)) != 0) { if (sb.Length > 0) sb.Append(","); sb.Append(d[i]); }
        return sb.ToString();
    }
    static byte DaysToMask(string s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        s = s.Trim().ToLowerInvariant();
        if (s == "all") return 0x7F;
        if (s == "weekdays") return 0x3E;
        if (s == "weekend") return 0x41;
        string[] map = { "su", "mo", "tu", "we", "th", "fr", "sa" };
        byte m = 0;
        foreach (var t in s.Split(','))
            for (int i = 0; i < 7; i++) if (t.Trim() == map[i]) m |= (byte)(1 << i);
        return m;
    }
    static byte[] ParseHex(string s)
    {
        if (s == null) return null;
        s = s.Replace(" ", "").Replace("-", "").Replace("0x", "").Replace("0X", "");
        if (s.Length % 2 != 0) return null;
        try { byte[] b = new byte[s.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = byte.Parse(s.Substring(i * 2, 2), NumberStyles.HexNumber); return b; }
        catch { return null; }
    }

    // ================= ui build =================
    void BuildUi()
    {
        var top = new Panel { Dock = DockStyle.Top, Height = 46 };
        lblStatus = new Label { Text = "Disconnected", ForeColor = Color.Firebrick, AutoSize = true, Location = new Point(12, 15), Font = new Font("Segoe UI Semibold", 10f) };
        btnConnect = new Button { Text = "Connect", Width = 100, Height = 28, Location = new Point(560, 9) };
        btnDisconnect = new Button { Text = "Disconnect", Width = 100, Height = 28, Location = new Point(668, 9), Enabled = false };
        btnConnect.Click += async (s, e) => await Guard(ConnectAsync);
        btnDisconnect.Click += (s, e) => Disconnect();
        top.Controls.Add(lblStatus); top.Controls.Add(btnConnect); top.Controls.Add(btnDisconnect);
        this.Controls.Add(top);

        txtLog = new TextBox { Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Dock = DockStyle.Bottom, Height = 130, BackColor = Color.Black, ForeColor = Color.Gainsboro, Font = new Font("Consolas", 8.5f) };
        this.Controls.Add(txtLog);

        tabs = new TabControl { Dock = DockStyle.Fill };
        this.Controls.Add(tabs);
        tabs.BringToFront();

        tabs.TabPages.Add(BuildDeviceTab());
        tabs.TabPages.Add(BuildSettingsTab());
        tabs.TabPages.Add(BuildFeaturesTab());
        tabs.TabPages.Add(BuildProfileTab());
        tabs.TabPages.Add(BuildAlarmsTab());
        tabs.TabPages.Add(BuildRemindersTab());
        tabs.TabPages.Add(BuildReaderTab());
        tabs.TabPages.Add(BuildNotificationsTab());
        tabs.TabPages.Add(BuildHealthTab());
        tabs.TabPages.Add(BuildToolsTab());

        liveTimer = new System.Windows.Forms.Timer();
        liveTimer.Interval = 300;
        liveTimer.Tick += (s, e) => DrainLive();
        liveTimer.Start();
    }

    Button Btn(string text, int x, int y, int w, EventHandler h)
    {
        var b = new Button { Text = text, Location = new Point(x, y), Width = w, Height = 28 };
        b.Click += h;
        return b;
    }
    Label Lbl(string text, int x, int y)
    {
        return new Label { Text = text, Location = new Point(x, y), AutoSize = true };
    }

    TabPage BuildDeviceTab()
    {
        var t = new TabPage("Device");
        lblFw = new Label { Location = new Point(15, 20), AutoSize = true, Text = "Firmware: -" };
        lblBatt = new Label { Location = new Point(15, 48), AutoSize = true, Text = "Battery: -", Font = new Font("Segoe UI Semibold", 10f) };
        lblTime = new Label { Location = new Point(15, 78), AutoSize = true, Text = "Device time: -", Font = new Font("Segoe UI Semibold", 10f) };
        t.Controls.Add(lblFw); t.Controls.Add(lblBatt); t.Controls.Add(lblTime);
        t.Controls.Add(Btn("Refresh all", 15, 120, 110, async (s, e) => await Guard(RefreshAll)));
        t.Controls.Add(Btn("Set time to PC", 135, 120, 120, async (s, e) => await Guard(DoSetTime)));
        return t;
    }

    TabPage BuildSettingsTab()
    {
        var t = new TabPage("Display && Units");
        var g1 = new GroupBox { Text = "Time format", Location = new Point(15, 15), Size = new Size(220, 80) };
        rb24 = new RadioButton { Text = "24-hour", Location = new Point(15, 25), AutoSize = true, Checked = true };
        rb12 = new RadioButton { Text = "12-hour (AM/PM)", Location = new Point(15, 50), AutoSize = true };
        g1.Controls.Add(rb24); g1.Controls.Add(rb12);
        var g2 = new GroupBox { Text = "Units", Location = new Point(250, 15), Size = new Size(220, 80) };
        rbMetric = new RadioButton { Text = "Metric", Location = new Point(15, 25), AutoSize = true, Checked = true };
        rbImperial = new RadioButton { Text = "Imperial", Location = new Point(15, 50), AutoSize = true };
        g2.Controls.Add(rbMetric); g2.Controls.Add(rbImperial);
        t.Controls.Add(g1); t.Controls.Add(g2);
        t.Controls.Add(Lbl("Option1 (device-specific, 0-24):", 15, 115));
        numOption = new NumericUpDown { Location = new Point(230, 112), Width = 70, Minimum = 0, Maximum = 24, Value = 0 };
        t.Controls.Add(numOption);
        t.Controls.Add(Btn("Read", 15, 155, 90, async (s, e) => await Guard(DoGetSettings)));
        t.Controls.Add(Btn("Apply", 115, 155, 90, async (s, e) => await Guard(DoSetSettings)));
        return t;
    }

    TabPage BuildFeaturesTab()
    {
        var t = new TabPage("Features");
        cbRaise = new CheckBox { Text = "Raise to wake", Location = new Point(20, 25), AutoSize = true };
        cbSed = new CheckBox { Text = "Sedentary reminder (enable)", Location = new Point(20, 55), AutoSize = true };
        cbHyd = new CheckBox { Text = "Hydration reminder (enable)", Location = new Point(20, 85), AutoSize = true };
        cbCam = new CheckBox { Text = "Remote camera", Location = new Point(20, 115), AutoSize = true };
        cbAnti = new CheckBox { Text = "Anti-lost", Location = new Point(20, 145), AutoSize = true };
        t.Controls.Add(cbRaise); t.Controls.Add(cbSed); t.Controls.Add(cbHyd); t.Controls.Add(cbCam); t.Controls.Add(cbAnti);
        t.Controls.Add(Btn("Read", 20, 190, 90, async (s, e) => await Guard(DoGetFeatures)));
        t.Controls.Add(Btn("Apply", 120, 190, 90, async (s, e) => await Guard(DoSetFeatures)));
        return t;
    }

    TabPage BuildProfileTab()
    {
        var t = new TabPage("Profile");
        t.Controls.Add(Lbl("Gender:", 20, 30));
        cmbGender = new ComboBox { Location = new Point(120, 27), Width = 120, DropDownStyle = ComboBoxStyle.DropDownList };
        cmbGender.Items.Add("Female"); cmbGender.Items.Add("Male"); cmbGender.SelectedIndex = 1;
        t.Controls.Add(cmbGender);
        t.Controls.Add(Lbl("Height (cm):", 20, 65));
        numHeight = new NumericUpDown { Location = new Point(120, 62), Width = 80, Minimum = 40, Maximum = 210, Value = 170 };
        t.Controls.Add(numHeight);
        t.Controls.Add(Lbl("Weight (kg):", 20, 100));
        numWeight = new NumericUpDown { Location = new Point(120, 97), Width = 80, Minimum = 5, Maximum = 200, Value = 70 };
        t.Controls.Add(numWeight);
        t.Controls.Add(Lbl("Age (years):", 20, 135));
        numAge = new NumericUpDown { Location = new Point(120, 132), Width = 80, Minimum = 0, Maximum = 110, Value = 30 };
        t.Controls.Add(numAge);
        t.Controls.Add(Btn("Read", 20, 175, 90, async (s, e) => await Guard(DoGetProfile)));
        t.Controls.Add(Btn("Apply", 120, 175, 90, async (s, e) => await Guard(DoSetProfile)));
        return t;
    }

    TabPage BuildAlarmsTab()
    {
        var t = new TabPage("Alarms");
        grid = new DataGridView
        {
            Location = new Point(15, 15),
            Size = new Size(760, 220),
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        grid.Columns.Add("c0", "#");
        grid.Columns[0].FillWeight = 20; grid.Columns[0].ReadOnly = true;
        var onCol = new DataGridViewCheckBoxColumn { Name = "c1", HeaderText = "On" };
        onCol.FillWeight = 25; grid.Columns.Add(onCol);
        grid.Columns.Add("c2", "Hour"); grid.Columns[2].FillWeight = 25;
        grid.Columns.Add("c3", "Minute"); grid.Columns[3].FillWeight = 25;
        grid.Columns.Add("c4", "Days (e.g. Su,Mo,.. | all | weekdays)"); grid.Columns[4].FillWeight = 120;
        for (int i = 0; i < 5; i++)
        {
            int r = grid.Rows.Add();
            grid.Rows[r].Cells[0].Value = i.ToString();
            grid.Rows[r].Cells[1].Value = false;
            grid.Rows[r].Cells[2].Value = "0";
            grid.Rows[r].Cells[3].Value = "0";
            grid.Rows[r].Cells[4].Value = "";
        }
        t.Controls.Add(grid);
        t.Controls.Add(Btn("Read", 15, 250, 90, async (s, e) => await Guard(DoGetAlarms)));
        t.Controls.Add(Btn("Apply all", 115, 250, 100, async (s, e) => await Guard(DoSetAlarms)));
        return t;
    }

    TabPage BuildRemindersTab()
    {
        var t = new TabPage("Reminders");
        t.Controls.Add(Lbl("Sedentary interval (device units):", 20, 30));
        numSed = new NumericUpDown { Location = new Point(300, 27), Width = 80, Minimum = 1, Maximum = 255, Value = 60 };
        t.Controls.Add(numSed);
        t.Controls.Add(Btn("Read", 20, 65, 90, async (s, e) => await Guard(() => DoGetInterval(CMD_SEDENTARY, numSed, "Sedentary"))));
        t.Controls.Add(Btn("Apply", 120, 65, 90, async (s, e) => await Guard(() => DoSetInterval(CMD_SEDENTARY, numSed, "Sedentary"))));

        t.Controls.Add(Lbl("Hydration interval (device units):", 20, 120));
        numHyd = new NumericUpDown { Location = new Point(300, 117), Width = 80, Minimum = 1, Maximum = 255, Value = 90 };
        t.Controls.Add(numHyd);
        t.Controls.Add(Btn("Read", 20, 155, 90, async (s, e) => await Guard(() => DoGetInterval(CMD_HYDRATION, numHyd, "Hydration"))));
        t.Controls.Add(Btn("Apply", 120, 155, 90, async (s, e) => await Guard(() => DoSetInterval(CMD_HYDRATION, numHyd, "Hydration"))));
        return t;
    }

    TabPage BuildToolsTab()
    {
        var t = new TabPage("Tools");
        t.Controls.Add(Lbl("Language number (0-255):", 20, 30));
        numLang = new NumericUpDown { Location = new Point(220, 27), Width = 80, Minimum = 0, Maximum = 255, Value = 0 };
        t.Controls.Add(numLang);
        t.Controls.Add(Btn("Apply", 320, 25, 80, async (s, e) => await Guard(DoLanguage)));
        t.Controls.Add(Btn("Find device (buzz)", 20, 70, 140, async (s, e) => await Guard(DoFind)));
        t.Controls.Add(Btn("Request bond", 170, 70, 110, async (s, e) => await Guard(DoBond)));

        t.Controls.Add(Lbl("Raw frame (hex) - advanced:", 20, 120));
        txtRaw = new TextBox { Location = new Point(20, 142), Width = 520, Text = "AB-05-04-00-C1" };
        t.Controls.Add(txtRaw);
        t.Controls.Add(Btn("Send", 550, 140, 80, async (s, e) => await Guard(DoRaw)));
        txtRawOut = new TextBox { Location = new Point(20, 180), Width = 610, Height = 120, Multiline = true, ScrollBars = ScrollBars.Vertical, ReadOnly = true, Font = new Font("Consolas", 8.5f) };
        t.Controls.Add(txtRawOut);
        return t;
    }

    TabPage BuildReaderTab()
    {
        var t = new TabPage("Reader");
        t.Controls.Add(Btn("Open PDF / TXT...", 15, 12, 150, async (s, e) => await Guard(DoOpenDoc)));
        lblReaderFile = new Label { Location = new Point(175, 17), AutoSize = true, Text = "(no file)" };
        t.Controls.Add(lblReaderFile);

        t.Controls.Add(Lbl("Chars / notification:", 15, 52));
        numReaderChars = new NumericUpDown { Location = new Point(165, 49), Width = 70, Minimum = 20, Maximum = 254, Value = 120 };
        numReaderChars.ValueChanged += (s, e) => { Repaginate(); };
        t.Controls.Add(numReaderChars);
        lblReaderPage = new Label { Location = new Point(250, 53), AutoSize = true, Text = "Page -/-" };
        lblReaderStatus = new Label { Location = new Point(370, 53), AutoSize = true, Text = "" };
        t.Controls.Add(lblReaderPage); t.Controls.Add(lblReaderStatus);

        txtReaderPreview = new TextBox
        {
            Location = new Point(15, 82),
            Width = 755,
            Height = 200,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Consolas", 9f),
            BackColor = Color.White
        };
        t.Controls.Add(txtReaderPreview);

        t.Controls.Add(Btn("< Prev", 15, 292, 80, (s, e) => ReaderPrev()));
        t.Controls.Add(Btn("Next >", 105, 292, 80, (s, e) => ReaderNext()));
        t.Controls.Add(Btn("Send this page", 195, 292, 110, async (s, e) => await Guard(DoSendPage)));
        t.Controls.Add(Btn("Send from here", 315, 292, 120, async (s, e) => await Guard(DoSendFromHere)));
        btnReaderPause = Btn("Pause", 445, 292, 80, (s, e) => TogglePause());
        t.Controls.Add(btnReaderPause);
        t.Controls.Add(Btn("Stop", 535, 292, 70, (s, e) => DoStop()));

        t.Controls.Add(Lbl("From", 15, 336));
        numReaderFrom = new NumericUpDown { Location = new Point(55, 333), Width = 60, Minimum = 1, Maximum = 1, Value = 1 };
        t.Controls.Add(numReaderFrom);
        t.Controls.Add(Lbl("To", 125, 336));
        numReaderTo = new NumericUpDown { Location = new Point(150, 333), Width = 60, Minimum = 1, Maximum = 1, Value = 1 };
        t.Controls.Add(numReaderTo);
        t.Controls.Add(Btn("Send range", 220, 330, 100, async (s, e) => await Guard(DoSendRange)));
        progReader = new ProgressBar { Location = new Point(335, 333), Width = 435, Height = 22 };
        t.Controls.Add(progReader);

        t.Controls.Add(Lbl("Each page = one notification. Watch shows ~125 chars, so keep ~120. Pause works between pages. Open the watch's notification list to read.", 15, 372));
        return t;
    }

    TabPage BuildNotificationsTab()
    {
        var t = new TabPage("Notifications");
        t.Controls.Add(Lbl("Type:", 15, 18));
        cmbNotifType = new ComboBox { Location = new Point(70, 15), Width = 180, DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (var n in notifTypeNames) cmbNotifType.Items.Add(n);
        cmbNotifType.SelectedIndex = 0;
        t.Controls.Add(cmbNotifType);

        lblNotifCount = new Label { Location = new Point(270, 18), AutoSize = true, Text = "0 / 254 (watch ~120)" };
        t.Controls.Add(lblNotifCount);

        txtNotifBody = new TextBox { Location = new Point(15, 45), Width = 755, Height = 80, Multiline = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 9f) };
        txtNotifBody.TextChanged += (s, e) => { if (lblNotifCount != null) lblNotifCount.Text = SanitizeForWatch(txtNotifBody.Text).Length + " / 254 (watch ~120)"; };
        t.Controls.Add(txtNotifBody);

        t.Controls.Add(Btn("Send", 15, 135, 80, async (s, e) => await Guard(DoNotifSend)));
        t.Controls.Add(Btn("Read / load", 103, 135, 100, (s, e) => DoNotifLoad()));
        t.Controls.Add(Btn("Resend", 211, 135, 110, async (s, e) => await Guard(DoNotifResend)));
        t.Controls.Add(Btn("Delete selected", 329, 135, 120, (s, e) => DoNotifDelete()));
        t.Controls.Add(Btn("Clear history", 457, 135, 110, (s, e) => DoNotifClearHistory()));

        t.Controls.Add(Lbl("Sent history (newest first) - double-click to read:", 15, 173));
        lstNotifHistory = new ListBox { Location = new Point(15, 193), Width = 760, Height = 135, Font = new Font("Consolas", 8.5f) };
        lstNotifHistory.DoubleClick += (s, e) => DoNotifLoad();
        t.Controls.Add(lstNotifHistory);

        t.Controls.Add(Lbl("Watch notifications (experimental - stock Lefun is send-only):", 15, 336));
        txtWatchNotif = new TextBox { Location = new Point(15, 356), Width = 610, Height = 110, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f), BackColor = Color.White };
        t.Controls.Add(txtWatchNotif);
        t.Controls.Add(Btn("Read from watch", 635, 356, 140, async (s, e) => await Guard(() => DoWatchNotifProbe(false))));
        t.Controls.Add(Btn("Delete on watch", 635, 392, 140, async (s, e) => await Guard(() => DoWatchNotifProbe(true))));
        t.Controls.Add(Lbl("Host history is saved to notifications_history.txt. Watch probes try likely frames; empty means unsupported.", 15, 472));

        LoadHistory();
        return t;
    }

    TabPage BuildHealthTab()
    {
        var t = new TabPage("Health");
        t.Controls.Add(Lbl("Chart:", 15, 14));
        cmbChart = new ComboBox { Location = new Point(65, 11), Width = 185, DropDownStyle = ComboBoxStyle.DropDownList };
        cmbChart.Items.Add("Steps (7 days)");
        cmbChart.Items.Add("Activity (day)");
        cmbChart.Items.Add("Sleep stages");
        cmbChart.Items.Add("Heart rate");
        cmbChart.Items.Add("SpO2");
        cmbChart.Items.Add("Blood pressure");
        cmbChart.SelectedIndex = 0;
        cmbChart.SelectedIndexChanged += (s, e) => RefreshChart();
        t.Controls.Add(cmbChart);

        lblHealthSummary = new Label { Location = new Point(265, 15), AutoSize = true, Text = "No data yet" };
        t.Controls.Add(lblHealthSummary);

        t.Controls.Add(Lbl("Days ago:", 15, 46));
        numDays = new NumericUpDown { Location = new Point(85, 43), Width = 55, Minimum = 0, Maximum = 6, Value = 0 };
        t.Controls.Add(numDays);
        t.Controls.Add(Btn("Steps today", 150, 41, 100, async (s, e) => await Guard(() => DoSteps(0))));
        t.Controls.Add(Btn("7-day steps", 258, 41, 100, async (s, e) => await Guard(Do7DaySteps)));
        t.Controls.Add(Btn("Activity", 366, 41, 90, async (s, e) => await Guard(() => DoActivity((int)numDays.Value))));
        t.Controls.Add(Btn("Sleep summary", 464, 41, 110, async (s, e) => await Guard(() => DoSleepTime((int)numDays.Value))));
        t.Controls.Add(Btn("Sleep stages", 582, 41, 110, async (s, e) => await Guard(() => DoSleepStages((int)numDays.Value))));

        t.Controls.Add(Btn("Start HR", 15, 78, 90, async (s, e) => await Guard(() => DoStartPpg(0))));
        t.Controls.Add(Btn("Start SpO2", 113, 78, 100, async (s, e) => await Guard(() => DoStartPpg(2))));
        t.Controls.Add(Btn("Start BP", 221, 78, 90, async (s, e) => await Guard(() => DoStartPpg(1))));
        t.Controls.Add(Btn("HR history", 319, 78, 100, async (s, e) => await Guard(() => DoPpgData(0))));
        t.Controls.Add(Btn("SpO2 history", 427, 78, 110, async (s, e) => await Guard(() => DoPpgData(2))));
        t.Controls.Add(Btn("BP history", 545, 78, 100, async (s, e) => await Guard(() => DoPpgData(1))));

        chartHealth = new Chart { Location = new Point(15, 115), Size = new Size(760, 250), BackColor = Color.White };
        chartHealth.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        var ca = new ChartArea("ca");
        ca.BackColor = Color.WhiteSmoke;
        ca.AxisX.MajorGrid.LineColor = Color.Gainsboro;
        ca.AxisY.MajorGrid.LineColor = Color.Gainsboro;
        ca.AxisX.LabelStyle.Font = new Font("Segoe UI", 8f);
        ca.AxisY.LabelStyle.Font = new Font("Segoe UI", 8f);
        chartHealth.ChartAreas.Add(ca);
        var lg = new Legend("lg");
        lg.Docking = Docking.Top;
        chartHealth.Legends.Add(lg);
        t.Controls.Add(chartHealth);

        lblLiveLatest = new Label { Location = new Point(15, 374), AutoSize = true, Text = "Last: (waiting for data)", Font = new Font("Segoe UI Semibold", 9f) };
        t.Controls.Add(lblLiveLatest);
        cbLiveRecord = new CheckBox { Text = "Save feed to live_log.txt", Location = new Point(500, 371), AutoSize = true };
        t.Controls.Add(cbLiveRecord);
        t.Controls.Add(Btn("Clear", 690, 366, 70, (s, e) => { if (txtLive != null) txtLive.Clear(); }));

        txtLive = new TextBox { Location = new Point(15, 394), Width = 760, Height = 96, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f), BackColor = Color.Black, ForeColor = Color.Gainsboro };
        txtLive.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
        t.Controls.Add(txtLive);

        RefreshChart();
        UpdateHealthSummary();
        return t;
    }
}
