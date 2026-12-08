using CampusLink.Core;
using System.Runtime.InteropServices;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Storage.Streams;

namespace CampusLink.App;

/// <summary>Best-effort BLE discovery, using service data for a CampusLink-specific 128-bit UUID.</summary>
internal static class NearbyBluetooth
{
    private const byte ServiceData128 = 0x21;
    private static readonly byte[] Service = new Guid("8475650b-f4b2-45d4-8276-d164f4504e39").ToByteArray(bigEndian:true).Reverse().ToArray();

    internal sealed class Radio(Func<bool> active,Action stop) : IDisposable
    {
        internal bool Active
        {
            get { try { return active(); } catch (Exception ex) when (Unavailable(ex)) { return false; } }
        }
        public void Dispose() { try { stop(); } catch (Exception ex) when (Unavailable(ex)) { } }
    }

    internal static Radio? Publish(NearbyBeacon beacon)
    {
        try
        {
            using var writer = new DataWriter();
            writer.WriteBytes(Service);
            writer.WriteBytes(beacon.Encode());
            var publisher = new BluetoothLEAdvertisementPublisher();
            publisher.Advertisement.DataSections.Add(new(ServiceData128,writer.DetachBuffer()));
            publisher.Start();
            return new(() => publisher.Status == BluetoothLEAdvertisementPublisherStatus.Started,
                publisher.Stop);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal static Radio? Scan(Action<NearbyBeacon> found)
    {
        try
        {
            var watcher = new BluetoothLEAdvertisementWatcher();
            using var writer = new DataWriter();
            writer.WriteBytes(Service);
            watcher.AdvertisementFilter.BytePatterns.Add(new(ServiceData128,0,writer.DetachBuffer()));
            watcher.Received += Receive;
            watcher.Start();
            return new(() => watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started, () =>
            {
                watcher.Received -= Receive;
                watcher.Stop();
            });

            void Receive(BluetoothLEAdvertisementWatcher _,BluetoothLEAdvertisementReceivedEventArgs args)
            {
                foreach (var section in args.Advertisement.GetSectionsByType(ServiceData128))
                {
                    var data = section.Data;
                    if (data.Length != Service.Length + NearbyBeacon.PayloadSize) continue;
                    using var reader = DataReader.FromBuffer(data);
                    var bytes = new byte[data.Length];
                    reader.ReadBytes(bytes);
                    if (bytes.AsSpan().StartsWith(Service) && NearbyBeacon.Decode(bytes.AsSpan(Service.Length)) is { } beacon)
                        found(beacon);
                }
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static bool Unavailable(Exception ex) =>
        ex is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException;
}
