using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Clab.Smart.Relay.App
{
    public enum MqttConnectionState
    {
        DISCONNECTED,
        CONNECTING,
        CONNECTED,
        FAILED,
        RECONNECTING
    }

    internal enum IndexedSaveResult
    {
        SAVED,
        SLOT_CHANGED,
        SLOT_UNCONFIRMED,
        SAVE_UNCONFIRMED
    }

    public class AppState(ILogger<AppState> logger)
    {
        private static readonly TimeSpan FirstConnectionTimeout = TimeSpan.FromSeconds(10);
        private static readonly Regex DeviceTopic = new(@"^/dev/(\w+)/");

        private readonly SemaphoreSlim                         _sessionOperations = new(1, 1);
        private readonly object                                _sessionLock       = new();
        private readonly ConcurrentDictionary<string, Device>  _knownDevices      = new();
        private readonly DeviceHistory                         _deviceHistory     = new(logger);

        private MQTTClient          _mqttClient;
        private BrokerInfo          _broker;
        private MqttConnectionState _connectionState;
        private long                _connectedAt;

        public IReadOnlyDictionary<string, Device> KnownDevices => _knownDevices;

        public event EventHandler DevicesChanged;
        public event EventHandler MqttConnectionChanged;

        public (BrokerInfo Broker, MqttConnectionState State) MqttConnection
        {
            get
            {
                lock (_sessionLock)
                    return (_broker, _connectionState);
            }
        }

        internal (BrokerInfo Broker, MqttConnectionState State, long ConnectedAt, Device[] Devices) GetDeviceListSnapshot()
        {
            lock (_sessionLock)
                return (_broker, _connectionState, _connectedAt, _knownDevices.Values.ToArray());
        }

        internal bool CanOpenDevice(Device device)
        {
            lock (_sessionLock)
                return CanViewDevice(device) && device.LastTelemetryTimestamp >= _connectedAt;
        }

        internal bool CanViewDevice(Device device)
        {
            lock (_sessionLock)
                return _connectionState == MqttConnectionState.CONNECTED &&
                        _knownDevices.TryGetValue(device.DeviceUID, out var currentDevice) && currentDevice == device;
        }

        internal DeviceChannels GetDeviceChannels(string deviceUID)
        {
            lock (_sessionLock)
            {
                return deviceUID != null && _knownDevices.TryGetValue(deviceUID, out var device) ? device.GetChannels() : null;
            }
        }

        internal DeviceChannels GetLiveDeviceChannels(string deviceUID)
        {
            lock (_sessionLock)
                return deviceUID != null && _knownDevices.TryGetValue(deviceUID, out var device) && CanOpenDevice(device)
                        ? device.GetChannels() : null;
        }

        internal async Task<IndexedSaveResult> SaveIndexedPropertyAsync(Device device, DeviceTags slot, string original,
                string desired, CancellationToken cancellationToken)
        {
            var result = await device.QueryPropertyAsync(slot, cancellationToken);
            if (result == PropertyQueryResult.UNCONFIRMED || cancellationToken.IsCancellationRequested || !CanOpenDevice(device))
                return IndexedSaveResult.SLOT_UNCONFIRMED;

            var current = result == PropertyQueryResult.VALUE
                    ? device.GetSnapshot().Properties.FirstOrDefault(property => property.Tag == slot)?.Value
                    : null;
            if (current == desired)
                return IndexedSaveResult.SAVED;

            var slotMatches = original == null ? result == PropertyQueryResult.NOT_FOUND : current == original;
            if (!slotMatches)
                return IndexedSaveResult.SLOT_CHANGED;

            return await device.TrySetPropertyAsync(slot, desired, cancellationToken)
                    ? IndexedSaveResult.SAVED : IndexedSaveResult.SAVE_UNCONFIRMED;
        }

        public async Task<bool> MqttConnectAsync(BrokerInfo broker, string username, string password)
        {
            await _sessionOperations.WaitAsync();
            try
            {
                await ResetSessionAsync(broker, MqttConnectionState.CONNECTING);

                try
                {
                    var client = new MQTTClient(new MqttSettings
                    {
                        Address      = broker.Host,
                        Port         = broker.Port,
                        Username     = username,
                        Password     = password,
                        UseTls       = broker.UseTls,
                        TrustedCaPem = broker.TrustedCaPem
                    });
                    var firstConnection = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                    client.ConnectedAsync += _ =>
                    {
                        SetConnectionState(client, MqttConnectionState.CONNECTED);
                        firstConnection.TrySetResult(true);
                        return Task.CompletedTask;
                    };
                    client.DisconnectedAsync += _ =>
                    {
                        if (firstConnection.Task.IsCompletedSuccessfully && firstConnection.Task.Result)
                            SetConnectionState(client, MqttConnectionState.RECONNECTING);

                        return Task.CompletedTask;
                    };
                    client.ConnectingFailedAsync += _ =>
                    {
                        firstConnection.TrySetResult(false);
                        return Task.CompletedTask;
                    };

                    lock (_sessionLock)
                        _mqttClient = client;

                    await client.SubscribeAsync(string.Format(Device.BaseTopicFormat, "#"),
                            (topic, payload) => DiscoveredDeviceAsync(client, topic, payload));
                    foreach (var record in await Task.Run(() => _deviceHistory.Load(broker)))
                    {
                        if (!DeviceTopic.IsMatch(string.Format(Device.TelemTopicFormat, record.DeviceUID)))
                            continue;

                        var device = new Device(record.DeviceUID, client);
                        device.RestoreObservation(record);
                        device.OnTelemetryUpdate += OnDeviceUpdated;
                        _knownDevices[device.DeviceUID] = device;
                        await device.EnableSelfRefresh();
                    }

                    await client.StartAsync();
                    if (await firstConnection.Task.WaitAsync(FirstConnectionTimeout))
                        return true;
                }
                catch (Exception exception)
                {
                    logger.LogWarning("MQTT connection failed with {ExceptionType}.", exception.GetType().Name);
                }

                await ResetSessionAsync(broker, MqttConnectionState.FAILED);
                return false;
            }
            finally
            {
                _sessionOperations.Release();
            }
        }

        public async Task MqttDisconnectAsync()
        {
            await _sessionOperations.WaitAsync();
            try
            {
                await ResetSessionAsync(null, MqttConnectionState.DISCONNECTED);
            }
            finally
            {
                _sessionOperations.Release();
            }
        }

        private async Task ResetSessionAsync(BrokerInfo broker, MqttConnectionState state)
        {
            MQTTClient client;
            lock (_sessionLock)
            {
                client = _mqttClient;
                _mqttClient = null;
                _broker = broker;
                _connectionState = state;
                _connectedAt = 0;
                foreach (var device in _knownDevices.Values)
                    device.OnTelemetryUpdate -= OnDeviceUpdated;

                _knownDevices.Clear();
            }

            MqttConnectionChanged?.Invoke(this, EventArgs.Empty);
            if (client == null)
                return;

            try
            {
                await client.CloseAsync();
            }
            catch (Exception exception)
            {
                logger.LogWarning("Closing the MQTT session failed with {ExceptionType}.", exception.GetType().Name);
            }
        }

        private void SetConnectionState(MQTTClient client, MqttConnectionState state)
        {
            lock (_sessionLock)
            {
                if (_mqttClient != client || _connectionState == state)
                    return;

                _connectionState = state;
                _connectedAt = state == MqttConnectionState.CONNECTED ? Stopwatch.GetTimestamp() : 0;
            }

            MqttConnectionChanged?.Invoke(this, EventArgs.Empty);
        }

        private async Task DiscoveredDeviceAsync(MQTTClient client, string topic, ArraySegment<byte> payload)
        {
            var match = DeviceTopic.Match(topic);
            if (!match.Success)
                return;

            var deviceUID = match.Groups[1].Value;
            Device device;
            lock (_sessionLock)
            {
                if (_mqttClient != client || _knownDevices.ContainsKey(deviceUID))
                    return;

                device = new Device(deviceUID, client);
                if (string.Format(Device.TelemTopicFormat, deviceUID) == topic)
                    device.RefreshFromTelemetry(payload);

                device.OnTelemetryUpdate += OnDeviceUpdated;
                _knownDevices[deviceUID] = device;
            }

            await device.EnableSelfRefresh();
            OnDeviceUpdated(device, EventArgs.Empty);
        }

        private void OnDeviceUpdated(object sender, EventArgs e)
        {
            var device = (Device)sender;
            lock (_sessionLock)
            {
                if (!_knownDevices.TryGetValue(device.DeviceUID, out var currentDevice) || currentDevice != device)
                    return;

                var record = device.CaptureObservation();
                if (record != null)
                    _deviceHistory.Save(_broker, record);
            }

            DevicesChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
