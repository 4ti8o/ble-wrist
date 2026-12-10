using System;
using System.Collections.Generic;
using System.Threading;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth.Advertisement;

class Program
{
    class Info
    {
        public int Count;
        public int BestRssi = -999;
        public string Name = "";
        public HashSet<string> Svcs = new HashSet<string>();
        public HashSet<string> Mfg = new HashSet<string>();
    }

    static void Main(string[] args)
    {
        int seconds = 15;
        if (args.Length > 0) int.TryParse(args[0], out seconds);

        var seen = new Dictionary<ulong, Info>();
        var w = new BluetoothLEAdvertisementWatcher();
        w.ScanningMode = BluetoothLEScanningMode.Active;

        w.Received += (s, e) =>
        {
            try
            {
                Info info;
                if (!seen.TryGetValue(e.BluetoothAddress, out info)) { info = new Info(); seen[e.BluetoothAddress] = info; }
                info.Count++;
                if (e.RawSignalStrengthInDBm > info.BestRssi) info.BestRssi = e.RawSignalStrengthInDBm;
                var a = e.Advertisement;
                if (!string.IsNullOrEmpty(a.LocalName)) info.Name = a.LocalName;
                if (a.ServiceUuids != null) foreach (var g in a.ServiceUuids) info.Svcs.Add(g.ToString());
                if (a.ManufacturerData != null) foreach (var m in a.ManufacturerData)
                    info.Mfg.Add(string.Format("0x{0:X4}={1}", m.CompanyId, BitConverter.ToString(m.Data.ToArray())));
            }
            catch { }
        };

        w.Start();
        Thread.Sleep(seconds * 1000);
        w.Stop();

        Console.WriteLine("Unique advertisers: " + seen.Count + " over " + seconds + "s\n");
        foreach (var kv in seen)
        {
            var i = kv.Value;
            Console.WriteLine(string.Format("{0:X12}  hits={1,3}  rssi={2,4}  name='{3}'  svc=[{4}]  mfg=[{5}]",
                kv.Key, i.Count, i.BestRssi, i.Name, string.Join(",", i.Svcs), string.Join(",", i.Mfg)));
        }
    }
}
