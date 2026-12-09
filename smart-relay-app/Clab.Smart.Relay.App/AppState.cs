using System.Collections.Concurrent;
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

    public class AppState(ILogger<AppState> logger)
    {
        private static readonly TimeSpan FirstConnectionTimeout = TimeSpan.FromSeconds(10);
        private static readonly Regex DeviceTopic = new(@"^/dev/(\w+)/");

        private readonly SemaphoreSlim                         _sessionOperations = new(1, 1);
        private readonly object                                _sessionLock       = new();
        private readonly ConcurrentDictionary<string, Device>  _knownDevices      = new();

        private MQTTClient          _mqttClient;
        private BrokerInfo          _broker;
        private MqttConnectionState _connectionState;

        public IReadOnlyDictionary<string, Device> KnownDevices => _knownDevices;

        public event EventHandler OnNewDeviceFound;
        public event EventHandler MqttConnectionChanged;

        public (BrokerInfo Broker, MqttConnectionState State) MqttConnection
        {
            get
            {
                lock (_sessionLock)
                    return (_broker, _connectionState);
            }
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
                        Address  = broker.Host.ToString(),
                        Port     = broker.Port,
                        Username = username,
                        Password = password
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

                _knownDevices[deviceUID] = device;
            }

            await device.EnableSelfRefresh();

            lock (_sessionLock)
                if (_mqttClient != client)
                    return;

            OnNewDeviceFound?.Invoke(this, EventArgs.Empty);
        }
    }
}
