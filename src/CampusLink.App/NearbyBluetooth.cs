using CampusLink.Core;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.Rfcomm;
using Windows.Devices.Enumeration;
using Windows.Networking.Sockets;
using Windows.Storage.Streams;

namespace CampusLink.App;

internal static class NearbyBluetooth
{
    private const byte ServiceData128 = 0x21;
    private static readonly byte[] BeaconId = new Guid("d408f118-c534-4025-8adc-88188e6e229d").ToByteArray(bigEndian:true).Reverse().ToArray();
    private static readonly Guid Service = new("218965a9-fbe0-443d-8d5f-f3c13ed0331c");
    internal sealed record Route(ulong Address, uint Tag);

    internal sealed class ScanSession(BluetoothLEAdvertisementWatcher watcher,
        Windows.Foundation.TypedEventHandler<BluetoothLEAdvertisementWatcher,BluetoothLEAdvertisementReceivedEventArgs> receive) : IDisposable
    {
        internal bool Active => watcher.Status == BluetoothLEAdvertisementWatcherStatus.Started;
        public void Dispose()
        {
            watcher.Received -= receive;
            TryStop(watcher.Stop);
        }
    }

    internal static ScanSession? Scan(Action<Route> found)
    {
        try
        {
            var watcher = new BluetoothLEAdvertisementWatcher();
            using var writer = new DataWriter();
            writer.WriteBytes(BeaconId);
            watcher.AdvertisementFilter.BytePatterns.Add(new(ServiceData128,0,writer.DetachBuffer()));
            watcher.Received += Receive;
            try { watcher.Start(); return new(watcher,Receive); }
            catch { watcher.Received -= Receive; throw; }
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }

        void Receive(BluetoothLEAdvertisementWatcher _,BluetoothLEAdvertisementReceivedEventArgs args)
        {
            foreach (var section in args.Advertisement.GetSectionsByType(ServiceData128))
            {
                var data = section.Data;
                if (data.Length != BeaconId.Length + 10) continue;
                using var reader = DataReader.FromBuffer(data);
                var bytes = new byte[data.Length];
                reader.ReadBytes(bytes);
                if (Decode(bytes) is { } route) found(route);
            }
        }
    }

    internal static byte[] Encode(Route route)
    {
        // 16-byte service UUID + 6-byte classic Bluetooth address + 4-byte temporary TLS tag.
        // Including the section header and standard flags this fits in a legacy 31-byte advertisement.
        var bytes = new byte[BeaconId.Length + 10];
        BeaconId.CopyTo(bytes,0);
        Span<byte> address = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(address,route.Address);
        address[2..].CopyTo(bytes.AsSpan(BeaconId.Length));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(BeaconId.Length + 6),route.Tag);
        return bytes;
    }

    internal static Route? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != BeaconId.Length + 10 || !bytes.StartsWith(BeaconId)) return null;
        Span<byte> address = stackalloc byte[8];
        address.Clear();
        bytes.Slice(BeaconId.Length,6).CopyTo(address[2..]);
        ulong radio = BinaryPrimitives.ReadUInt64BigEndian(address);
        return radio is 0 or 0xffffffffffff ? null : new(radio,BinaryPrimitives.ReadUInt32BigEndian(bytes[(BeaconId.Length + 6)..]));
    }

    internal static async Task<NearbyPairingChannel> ListenAsync(NearbyPairingIdentity identity, Action<bool> status, CancellationToken token)
    {
        var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(token);
        if (adapter is null || !adapter.IsClassicSupported || !adapter.IsLowEnergySupported || adapter.BluetoothAddress == 0)
            throw new IOException("找不到支持附近配对的蓝牙适配器。");
        var provider = await RfcommServiceProvider.CreateAsync(RfcommServiceId.FromUuid(Service)).AsTask(token);
        using var listener = new StreamSocketListener();
        var connections = Channel.CreateBounded<StreamSocket>(2);
        listener.ConnectionReceived += Receive;
        var publisher = new BluetoothLEAdvertisementPublisher();
        using var writer = new DataWriter();
        writer.WriteBytes(Encode(new(adapter.BluetoothAddress,identity.Tag)));
        publisher.Advertisement.DataSections.Add(new(ServiceData128,writer.DetachBuffer()));
        using var advertising = CancellationTokenSource.CreateLinkedTokenSource(token);
        publisher.StatusChanged += Changed;
        try
        {
            await listener.BindServiceNameAsync(provider.ServiceId.AsString(),
                SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(token);
            provider.StartAdvertising(listener,true);
            publisher.Start();
            status(publisher.Status == BluetoothLEAdvertisementPublisherStatus.Started);
            if (publisher.Status == BluetoothLEAdvertisementPublisherStatus.Aborted)
                throw new IOException("无法开始蓝牙广播。");
            while (true)
            {
                var socket = await connections.Reader.ReadAsync(advertising.Token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(advertising.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(8));
                try { return await NearbyPairingChannel.AcceptStreamAsync(new RadioStream(socket),identity,true,deadline.Token); }
                catch (Exception ex) when (!token.IsCancellationRequested && (NearbyPairingChannel.IsLinkError(ex) || Unavailable(ex)))
                { socket.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("蓝牙广播已停止。"); }
        finally
        {
            publisher.StatusChanged -= Changed;
            status(false);
            TryStop(publisher.Stop);
            TryStop(provider.StopAdvertising);
            listener.ConnectionReceived -= Receive;
            connections.Writer.TryComplete();
            while (connections.Reader.TryRead(out var queued)) queued.Dispose();
        }

        void Changed(BluetoothLEAdvertisementPublisher _,BluetoothLEAdvertisementPublisherStatusChangedEventArgs args)
        {
            status(args.Status == BluetoothLEAdvertisementPublisherStatus.Started);
            if (args.Status == BluetoothLEAdvertisementPublisherStatus.Aborted)
                try { advertising.Cancel(); } catch (ObjectDisposedException) { }
        }

        void Receive(StreamSocketListener _,StreamSocketListenerConnectionReceivedEventArgs args)
        {
            if (!connections.Writer.TryWrite(args.Socket)) args.Socket.Dispose();
        }
    }

    internal static async Task<NearbyPairingChannel> ConnectAsync(Route route,CancellationToken token)
    {
        using var device = await FindClassicAsync(route.Address,token);
        var services = await device.GetRfcommServicesForIdAsync(RfcommServiceId.FromUuid(Service),BluetoothCacheMode.Uncached).AsTask(token);
        try
        {
            if (services.Error != BluetoothError.Success || services.Services.Count == 0)
                throw new IOException("对方的蓝牙连接服务不可用。");
            var service = services.Services[0];
            var socket = new StreamSocket();
            try
            {
                await socket.ConnectAsync(service.ConnectionHostName,service.ConnectionServiceName,
                    SocketProtectionLevel.BluetoothEncryptionAllowNullAuthentication).AsTask(token);
                return await NearbyPairingChannel.ConnectStreamAsync(new RadioStream(socket),route.Tag,true,token);
            }
            catch { socket.Dispose(); throw; }
        }
        finally { foreach (var service in services.Services) service.Dispose(); }
    }

    private static async Task<BluetoothDevice> FindClassicAsync(ulong address,CancellationToken token)
    {
        if (await BluetoothDevice.FromBluetoothAddressAsync(address).AsTask(token) is { } known) return known;

        // BLE sightings don't necessarily populate Windows' separate Classic discovery cache.
        const string property = "System.Devices.Aep.DeviceAddress";
        var watcher = DeviceInformation.CreateWatcher(
            "(System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\")",
            [property],DeviceInformationKind.AssociationEndpoint);
        var match = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Added += Found;
        watcher.Updated += Updated;
        try
        {
            watcher.Start();
            string id = await match.Task.WaitAsync(token);
            return await BluetoothDevice.FromIdAsync(id).AsTask(token)
                ?? throw new IOException("Windows 无法访问对方的蓝牙设备。");
        }
        finally { watcher.Added -= Found; watcher.Updated -= Updated; TryStop(watcher.Stop); }

        void Found(DeviceWatcher _,DeviceInformation info) => Observe(info.Id,info.Properties);
        void Updated(DeviceWatcher _,DeviceInformationUpdate info) => Observe(info.Id,info.Properties);
        void Observe(string id,IReadOnlyDictionary<string,object> properties)
        {
            if (properties.TryGetValue(property,out var value) && value is string mac &&
                ulong.TryParse(mac.Replace(":",""),System.Globalization.NumberStyles.HexNumber,null,out var found) && found == address)
                match.TrySetResult(id);
        }
    }

    // Combine WinRT's separately projected input/output streams for SslStream; socket owns both.
    internal sealed class RadioStream(StreamSocket socket) : Stream
    {
        private readonly Stream input = socket.InputStream.AsStreamForRead(0);
        private readonly Stream output = socket.OutputStream.AsStreamForWrite(0);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset,SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() { }
        public override int Read(byte[] buffer,int offset,int count) => input.Read(buffer,offset,count);
        public override void Write(byte[] buffer,int offset,int count) => output.Write(buffer,offset,count);
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
        {
            // SslStream probes with an empty buffer before reading a TLS frame.
            // WinRT socket input rejects a zero count instead of returning 0.
            if (buffer.IsEmpty)
            {
                token.ThrowIfCancellationRequested();
                return 0;
            }
            try { return await input.ReadAsync(buffer,token).ConfigureAwait(false); }
            catch (Exception ex) when (Unavailable(ex)) { throw new IOException("蓝牙连接已断开。",ex); }
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken token=default)
        {
            try { await output.WriteAsync(buffer,token).ConfigureAwait(false); }
            catch (Exception ex) when (Unavailable(ex)) { throw new IOException("蓝牙连接已断开。",ex); }
        }
        protected override void Dispose(bool disposing) { if (disposing) TryStop(socket.Dispose); base.Dispose(disposing); }
    }

    private static void TryStop(Action stop) { try { stop(); } catch (Exception ex) when (Unavailable(ex)) { } }
    internal static bool Unavailable(Exception ex) =>
        ex is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException;
}
