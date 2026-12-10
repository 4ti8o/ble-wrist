using System;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

class Program
{
    static readonly object gate = new object();
    static ulong foundAddr;
    static BluetoothLEAdvertisementType foundType;
    static bool found;
    static ManualResetEventSlim hit = new ManualResetEventSlim(false);

    static void Main(string[] args)
    {
        try { Run().Wait(); }
        catch (Exception e) { Console.WriteLine("FATAL: " + e); }
    }

    static async Task Run()
    {
        var w = new BluetoothLEAdvertisementWatcher();
        w.ScanningMode = BluetoothLEScanningMode.Active;
        w.Received += (s, e) =>
        {
            var a = e.Advertisement;
            string nm = a.LocalName ?? "";
            bool match = nm.IndexOf("TF10", StringComparison.OrdinalIgnoreCase) >= 0
                         || e.BluetoothAddress == 0x3CC712EE13A6UL;
            if (match)
            {
                lock (gate) { foundAddr = e.BluetoothAddress; foundType = e.AdvertisementType; found = true; }
                hit.Set();
            }
        };
        w.Start();
        Console.WriteLine("Scanning for TF10 PRO ...");
        if (!hit.Wait(20000)) { Console.WriteLine("TF10 PRO not seen in 20s"); w.Stop(); return; }
        ulong addr;
        BluetoothLEAdvertisementType atype;
        lock (gate) { addr = foundAddr; atype = foundType; }
        Console.WriteLine("Seen at {0:X12}, advType={1}, connecting ...", addr, atype);

        BluetoothLEDevice dev = null;
        foreach (var t in new[] { BluetoothAddressType.Public, BluetoothAddressType.Random })
        {
            for (int i = 0; i < 5 && dev == null; i++)
            {
                try { dev = await BluetoothLEDevice.FromBluetoothAddressAsync(addr, t); }
                catch (Exception e) { Console.WriteLine("  open({0}) err {1}", t, e.Message); }
                if (dev == null) { await Task.Delay(400); }
            }
            if (dev != null) Console.WriteLine("  opened as {0}", dev.BluetoothAddressType);
        }
        if (dev == null) { Console.WriteLine("Could not open device."); w.Stop(); return; }

        Console.WriteLine("Name='{0}' status={1}", dev.Name, dev.ConnectionStatus);
        GattDeviceServicesResult res = null;
        for (int i = 0; i < 6; i++)
        {
            try { res = await dev.GetGattServicesAsync(BluetoothCacheMode.Uncached); }
            catch (Exception e) { Console.WriteLine("  discovery err: " + e.Message); }
            Console.WriteLine("  try {0}: status={1} conn={2} count={3}", i,
                res == null ? "null" : res.Status.ToString(), dev.ConnectionStatus,
                res == null || res.Services == null ? 0 : res.Services.Count);
            if (res != null && res.Status == GattCommunicationStatus.Success) break;
            await Task.Delay(1500);
        }
        if (res == null) { Console.WriteLine("No discovery."); dev.Dispose(); w.Stop(); return; }

        if (res.Services != null)
        {
            foreach (var svc in res.Services)
            {
                Console.WriteLine("\n[Service] {0}", svc.Uuid);
                GattCharacteristicsResult cr;
                try { cr = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached); }
                catch (Exception e) { Console.WriteLine("   char err: " + e.Message); continue; }
                if (cr.Characteristics == null) continue;
                foreach (var c in cr.Characteristics)
                {
                    Console.WriteLine("   [Char] {0}  props={1}", c.Uuid, c.CharacteristicProperties);
                    if ((c.CharacteristicProperties & GattCharacteristicProperties.Read) != 0)
                    {
                        try
                        {
                            var r = await c.ReadValueAsync(BluetoothCacheMode.Uncached);
                            if (r.Status == GattCommunicationStatus.Success)
                                Console.WriteLine("        read = " + BitConverter.ToString(r.Value.ToArray()));
                            else Console.WriteLine("        read " + r.Status);
                        }
                        catch (Exception e) { Console.WriteLine("        read err: " + e.Message); }
                    }
                }
            }
        }
        dev.Dispose();
        w.Stop();
    }
}
