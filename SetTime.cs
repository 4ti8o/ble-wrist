using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

class Program
{
    static readonly Guid SVC_LEFUN = new Guid("000018d0-0000-1000-8000-00805f9b34fb");
    static readonly Guid CH_WRITE  = new Guid("00002d01-0000-1000-8000-00805f9b34fb");
    static readonly Guid CH_NOTIFY = new Guid("00002d00-0000-1000-8000-00805f9b34fb");

    static readonly object gate = new object();
    static ulong foundAddr;
    static ManualResetEventSlim hit = new ManualResetEventSlim(false);

    static void Main(string[] args)
    {
        try { Run().Wait(); }
        catch (Exception e) { Console.WriteLine("FATAL: " + e); }
    }

    static byte Crc8(IEnumerable<byte> data)
    {
        byte crc = 0;
        foreach (var b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (byte)(((crc & 1) != 0) ? ((crc >> 1) ^ 0x8C) : (crc >> 1));
        }
        return crc;
    }

    static byte[] BuildSetTime(DateTime now)
    {
        var b = new List<byte> { 0xAB, 0x0B, 0x04, 0x01,
            (byte)(now.Year - 2000), (byte)now.Month, (byte)now.Day,
            (byte)now.Hour, (byte)now.Minute, (byte)now.Second };
        b.Add(Crc8(b));
        return b.ToArray();
    }

    static async Task Run()
    {
        var w = new BluetoothLEAdvertisementWatcher();
        w.ScanningMode = BluetoothLEScanningMode.Active;
        w.Received += (s, e) =>
        {
            var nm = e.Advertisement.LocalName ?? "";
            if (nm.IndexOf("TF10", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                lock (gate) { foundAddr = e.BluetoothAddress; }
                hit.Set();
            }
        };
        w.Start();
        Console.WriteLine("Scanning for TF10 ...");
        if (!hit.Wait(25000)) { Console.WriteLine("Not found."); w.Stop(); return; }
        ulong addr;
        lock (gate) { addr = foundAddr; }
        Console.WriteLine("Found {0:X12}. Connecting ...", addr);

        BluetoothLEDevice dev = null;
        foreach (var t in new[] { BluetoothAddressType.Public, BluetoothAddressType.Random })
        {
            for (int i = 0; i < 5 && dev == null; i++)
            {
                try { dev = await BluetoothLEDevice.FromBluetoothAddressAsync(addr, t); } catch { }
                if (dev == null) await Task.Delay(400);
            }
            if (dev != null) break;
        }
        if (dev == null) { Console.WriteLine("Open failed."); w.Stop(); return; }
        Console.WriteLine("Device: {0}", dev.Name);

        GattDeviceServicesResult res = null;
        for (int i = 0; i < 8; i++)
        {
            try { res = await dev.GetGattServicesAsync(BluetoothCacheMode.Uncached); } catch { }
            if (res != null && res.Status == GattCommunicationStatus.Success) break;
            await Task.Delay(1000);
        }
        if (res == null || res.Status != GattCommunicationStatus.Success)
        { Console.WriteLine("Service discovery failed."); dev.Dispose(); w.Stop(); return; }

        GattDeviceService svc = null;
        foreach (var s in res.Services) if (s.Uuid == SVC_LEFUN) svc = s;
        if (svc == null) { Console.WriteLine("Lefun service not found."); dev.Dispose(); w.Stop(); return; }

        var cr = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached);
        GattCharacteristic wc = null, nc = null;
        foreach (var c in cr.Characteristics)
        {
            if (c.Uuid == CH_WRITE) wc = c;
            if (c.Uuid == CH_NOTIFY) nc = c;
        }
        Console.WriteLine("Write char: {0}  Notify char: {1}", wc != null, nc != null);
        if (wc == null) { Console.WriteLine("No write char."); dev.Dispose(); w.Stop(); return; }

        if (nc != null)
        {
            nc.ValueChanged += (s, e) =>
            {
                try { Console.WriteLine("  << notify: " + BitConverter.ToString(e.CharacteristicValue.ToArray())); }
                catch { }
            };
            var ccc = await nc.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify);
            Console.WriteLine("Notify enable: {0}", ccc);
        }

        var frame = BuildSetTime(DateTime.Now);
        Console.WriteLine("Time now: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        Console.WriteLine("Frame   : " + BitConverter.ToString(frame));
        try
        {
            var st = await wc.WriteValueAsync(frame.AsBuffer(), GattWriteOption.WriteWithoutResponse);
            Console.WriteLine("Write (no-response) -> {0}", st);
        }
        catch (Exception e) { Console.WriteLine("Write no-resp err: " + e.Message); }

        await Task.Delay(1500);
        await Task.Delay(2500);
        Console.WriteLine("Done. Check the watch face.");
        dev.Dispose();
        w.Stop();
    }
}
