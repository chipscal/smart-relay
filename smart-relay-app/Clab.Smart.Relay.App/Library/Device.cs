using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Clab.Smart.Relay.App;

internal enum DeviceCommandResult
{
    UNCONFIRMED,
    REJECTED,
    ACKNOWLEDGED
}

internal enum PropertyQueryResult
{
    UNCONFIRMED,
    NOT_FOUND,
    VALUE
}


public partial class Device(string deviceUID, MQTTClient mqttClient)
{
    
    public const string BaseTopicFormat         = "/dev/{0}";
    public const string TelemTopicFormat        = "/dev/{0}/telem";
    public const string PropValueTopicFormat    = "/dev/{0}/prop/{1}/value";
    public const string CmdAckTopicFormat       = "/dev/{0}/cmd/{1}/{2}";
    public const string PropDesiredTopicFormat  = "/dev/{0}/prop/{1}/desired";
    public const string CmdExecTopicFormat      = "/dev/{0}/cmd/{1}/exec";


    public string   DeviceUID           { get; private set; } = deviceUID;
    public string   ModelName           { get; private set; }

    public Version  HardwareRev         { get; private set; }
    public Version  SoftwareRev         { get; private set; }

    public int      CurrentInputCount           { get; private set; }
    public int      VoltageInputCount           { get; private set; }
    public int      PulseInputCount             { get; private set; }
    public int      TemperatureInputCount       { get; private set; }
    public int      DigitalInputCount           { get; private set; }
    public int      RelayOutputCount            { get; private set; }
    public int      LatchOutputCount            { get; private set; }

    public ConcurrentDictionary<DeviceTags, DeviceProperty>         Telemetry  { get; } = new();
    public ConcurrentDictionary<DeviceTags, DeviceSettableProperty> Properties { get; } = new();

    public event EventHandler OnTelemetryUpdate;
    public event EventHandler OnPropertyChanged;

    private static readonly TimeSpan PropertyQueryTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan PropertyWriteTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly Regex PropertyValueTopic = new(@"^/dev/(\w+)/prop/(\w+)/value$");
    private static readonly object CommandTimestampLock = new();
    private static uint _lastCommandTimestamp;

    private readonly MQTTClient _mqttClient = mqttClient;
    private readonly object _stateLock = new();
    private readonly object _subscriptionLock = new();
    private readonly object _propertyQueryLock = new();
    private readonly Dictionary<string, PropertyQuery> _propertyQueries = new();
    private readonly ConcurrentDictionary<string, PropertyWrite> _propertyWrites = new();
    private readonly ConcurrentDictionary<(string Command, uint Timestamp), TaskCompletionSource<DeviceCommandResult>>
            _commandResponses = new();
    private Task _selfRefreshSubscriptions;
    private long _lastTelemetryTimestamp;
    private DateTimeOffset? _lastSeen;
    private DateTimeOffset? _telemetryClock;
    private DevicePropertySnapshot[] _restoredTelemetry;

    internal long LastTelemetryTimestamp => Volatile.Read(ref _lastTelemetryTimestamp);
    internal DateTimeOffset? LastSeen
    {
        get
        {
            lock (_stateLock)
                return _lastSeen;
        }
    }

    internal DateTimeOffset? TelemetryClock
    {
        get
        {
            lock (_stateLock)
                return _telemetryClock;
        }
    }

    internal void RestoreObservation(ObservedDevice record)
    {
        ModelName = record.ModelName;
        HardwareRev = record.HardwareRev;
        SoftwareRev = record.SoftwareRev;
        RelayOutputCount = record.RelayOutputCount;
        LatchOutputCount = record.LatchOutputCount;
        _lastSeen = record.LastSeen;
        _restoredTelemetry = record.Telemetry.Where(property => property != null).ToArray();
    }

    internal ObservedDevice CaptureObservation()
    {
        lock (_stateLock)
        {
            if (LastTelemetryTimestamp == 0 || !_lastSeen.HasValue)
                return null;

            return new ObservedDevice(DeviceUID, ModelName, HardwareRev, SoftwareRev,
                    RelayOutputCount, LatchOutputCount, _lastSeen.Value,
                    Telemetry.Values.Select(property => new DevicePropertySnapshot(property.Tag, property.Value)).ToArray());
        }
    }

    private sealed class PropertyQuery(uint timestamp)
    {
        public uint Timestamp { get; } = timestamp;
        public int WaiterCount { get; set; }
        public bool HasStarted { get; set; }
        public TaskCompletionSource<PropertyQueryResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PropertyWrite(string value, CancellationToken cancellationToken)
    {
        public string Value { get; } = value;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public Task EnableSelfRefresh()
    {
        lock (_subscriptionLock)
        {
            if (_selfRefreshSubscriptions == null || _selfRefreshSubscriptions.IsFaulted)
                _selfRefreshSubscriptions = SubscribeForSelfRefreshAsync();

            return _selfRefreshSubscriptions;
        }
    }

    private async Task SubscribeForSelfRefreshAsync()
    {
        var telemTopic = string.Format(TelemTopicFormat, DeviceUID);
        await _mqttClient.SubscribeAsync(telemTopic, RefreshFromTelemetryHandle);

        var propTopic = string.Format(PropValueTopicFormat, DeviceUID, "+");
        await _mqttClient.SubscribeAsync(propTopic, OnPropertyValueReceivedAsync);

        var ackTopic = string.Format(CmdAckTopicFormat, DeviceUID, "+", "#");
        await _mqttClient.SubscribeAsync(ackTopic, OnCommandResponseAsync);

        await _mqttClient.SubscribeAsync($"/dev/{DeviceUID}/automation/state", OnAutomationStateReceivedAsync);
        await _mqttClient.SubscribeAsync($"/dev/{DeviceUID}/prop/+/lifecycle", OnAutomationResultReceivedAsync);
    }

    private Task OnPropertyValueReceivedAsync(string topic, ArraySegment<byte> payload)
    {
        var match = PropertyValueTopic.Match(topic);
        if (!match.Success || match.Groups[1].Value != DeviceUID)
            return Task.CompletedTask;

        var alias = match.Groups[2].Value;
        var tag = DevicePropertyUtils.FromAlias(alias);
        var value = Encoding.UTF8.GetString(payload);
        _propertyWrites.TryGetValue(alias, out var write);
        PropertyQuery query;
        lock (_propertyQueryLock)
        {
            if (!_propertyQueries.TryGetValue(alias, out query) || !query.HasStarted)
                query = null;
        }
        lock (_stateLock)
        {
            var property = Properties.GetOrAdd(tag, _ => new DeviceSettableProperty(this) { Tag = tag });
            property.Value = value;
            property.LastUpdate = DateTime.UtcNow;
            if (write != null && !write.CancellationToken.IsCancellationRequested && write.Value == value)
            {
                property.ConfirmDesired(value, property.LastUpdate);
                write.Completion.TrySetResult(true);
            }
        }

        if (query != null)
            CompletePropertyQuery(alias, query, PropertyQueryResult.VALUE);

        OnPropertyChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    private Task RefreshFromTelemetryHandle(string topic, ArraySegment<byte> payload)
    {
        var previousTimestamp = LastTelemetryTimestamp;
        RefreshFromTelemetry(payload);
        if (LastTelemetryTimestamp != previousTimestamp)
            OnTelemetryUpdate?.Invoke(this, EventArgs.Empty);

        return Task.CompletedTask;
    }

    private Task OnCommandResponseAsync(string topic, ArraySegment<byte> payload)
    {
        if (topic.Split('/') is not ["", "dev", var deviceUID, "cmd", var command, "ack" or "nack"] || deviceUID != DeviceUID)
            return Task.CompletedTask;

        var rejected = topic.EndsWith("/nack", StringComparison.Ordinal);
        if (command == "custom")
        {
            CompleteTimedCommand(payload, rejected);
            return Task.CompletedTask;
        }

        Span<byte> buffer = stackalloc byte[sizeof(uint)];
        if (!Convert.TryFromBase64String(Encoding.UTF8.GetString(payload), buffer, out var length) || length != buffer.Length)
            return Task.CompletedTask;

        var timestamp = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
        if (rejected)
            Debug.WriteLine($"Command[{timestamp}] topic: {topic} result: fail");
        if (command == "query" && rejected)
        {
            KeyValuePair<string, PropertyQuery> request;
            lock (_propertyQueryLock)
                request = _propertyQueries.FirstOrDefault(entry => entry.Value.HasStarted && entry.Value.Timestamp == timestamp);

            if (request.Value != null)
            {
                ForgetMissingTimedCommand(request.Key);
                ForgetMissingReaction(request.Key);
                CompletePropertyQuery(request.Key, request.Value, PropertyQueryResult.NOT_FOUND);
            }
        }
        if (_commandResponses.TryGetValue((command, timestamp), out var response))
            response.TrySetResult(rejected ? DeviceCommandResult.REJECTED : DeviceCommandResult.ACKNOWLEDGED);

        return Task.CompletedTask;
    }

    public void RefreshFromTelemetry(ArraySegment<byte> payload)
    {
        lock (_stateLock)
            ApplyTelemetry(payload);
    }

    internal DeviceSnapshot GetSnapshot()
    {
        lock (_stateLock)
        {
            return new DeviceSnapshot(ModelName, HardwareRev, SoftwareRev, RelayOutputCount, LatchOutputCount,
                    _restoredTelemetry ?? Telemetry.Values.Select(property => new DevicePropertySnapshot(property.Tag, property.Value)).ToArray(),
                    Properties.Values.Select(property => new DevicePropertySnapshot(property.Tag, property.Value)).ToArray());
        }
    }

    internal DeviceChannels GetChannels()
    {
        lock (_stateLock)
        {
            if (LastTelemetryTimestamp == 0)
                return null;

            return new DeviceChannels(
                    CurrentInputCount, VoltageInputCount, PulseInputCount, TemperatureInputCount, DigitalInputCount,
                    RelayOutputCount, LatchOutputCount);
        }
    }

    internal (int Slots, int? Conditions) GetRuleLimits()
    {
        lock (_stateLock)
        {
            Span<byte> limits = stackalloc byte[2];
            if (Properties.TryGetValue(DeviceTags.RULE_LIMITS, out var property) && property.Value != null &&
                    Convert.TryFromBase64String(property.Value, limits, out var size) && size == limits.Length &&
                    limits[0] is >= 1 and <= DeviceRule.MaxSlots &&
                    limits[1] is >= 1 and <= DeviceRule.MaxConditions)
                return (limits[0], limits[1]);

            return (DeviceRule.MaxSlots, null);
        }
    }

    internal int GetProgramSlotCount()
    {
        return GetReportedProgramSlotCount() ?? (DeviceTags.PROG32 - DeviceTags.PROG1 + 1);
    }

    internal int? GetReportedProgramSlotCount()
    {
        var maxSlots = DeviceTags.PROG32 - DeviceTags.PROG1 + 1;
        lock (_stateLock)
        {
            Span<byte> limit = stackalloc byte[1];
            if (Properties.TryGetValue(DeviceTags.PROGRAM_LIMITS, out var property) && property.Value != null &&
                    Convert.TryFromBase64String(property.Value, limit, out var size) && size == limit.Length &&
                    limit[0] <= maxSlots)
                return limit[0];

            return null;
        }
    }

    internal bool CanEditTimingProperty(DeviceTags tag)
    {
        lock (_stateLock)
        {
            if (LastTelemetryTimestamp == 0)
                return false;

            if (tag.IsPulseFilter())
                return tag - DeviceTags.PULSE_FILTER1 < PulseInputCount;

            return (tag >= DeviceTags.RELAY_DELAYS1 && tag <= DeviceTags.RELAY_DELAYS32 &&
                    tag - DeviceTags.RELAY_DELAYS1 < RelayOutputCount) ||
                    (tag >= DeviceTags.LATCH_DELAYS1 && tag <= DeviceTags.LATCH_DELAYS32 &&
                    tag - DeviceTags.LATCH_DELAYS1 < LatchOutputCount);
        }
    }

    private void ApplyTelemetry(ArraySegment<byte> payload)
    {
        // HREV|SREV|n_curr[0:3],n_volt[4:7]|n_pulse[0:3],n_temperature[4:7]
        // n_latch|n_relay|n_digital|reserved[0:7]
        // Latch0|Latch1|Latch2|Latch3 (bit mask)
        // Relay0|Relay1|Relay2|Relay3 (bit mask)
        // Digital0|Digital1|Digital2|Digital3 (bit mask)
        // Current0_LSB|Current0_MSB|...|CurrentN_LSB|CurrentN_MSB
        // Voltage0_LSB|Voltage0_MSB|...|VoltageN_LSB|VoltageN_MSB
        // Pulse0_LSB|Pulse0_MSB|...|PulseN_LSB|PulseN_MSB
        // Temperature0_LSB|Temperature0_MSB|...|TemperatureN_LSB|TemperatureN_MSB
        Debug.WriteLine("Received telemetry!");

        int offset = 0;
        var decoded = Convert.FromBase64String(Encoding.UTF8.GetString(payload));

        var buffer = new byte[sizeof(uint)];
        Array.Copy(decoded, offset, buffer, 0, sizeof(uint));
        offset += sizeof(uint);
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));
        
        var ts = BitConverter.ToUInt32(buffer);
        var publishDate = ts == 0 ? DateTime.UtcNow : DateTime.UnixEpoch.AddSeconds(ts);

        // 1st DWORD
        byte hRev               = decoded[offset];
        byte sRev               = decoded[offset + 1];
        byte numCurrent         = (byte)((decoded[offset + 2] & 0xF0) >> 4);
        byte numVoltage         = (byte)(decoded[offset + 2] & 0x0F);
        byte numPulse           = (byte)((decoded[offset + 3] & 0xF0) >> 4);
        byte numTemperature     = (byte)(decoded[offset + 3] & 0x0F);

        // 2nd DWORD
        byte numLatch           = decoded[offset + 4];
        byte numRelay           = decoded[offset + 5];
        byte numDigital         = decoded[offset + 6];
        byte reserved           = decoded[offset + 7];
        if (reserved != 0)
        {
            Debug.WriteLine("Malformed telemetry!!!");
            return;
        }
        offset += 8;

        HardwareRev = new Version(hRev, 0);
        SoftwareRev = new Version(sRev >> 4, sRev & 0x0F);
        CurrentInputCount = numCurrent;
        VoltageInputCount = numVoltage;
        PulseInputCount = numPulse;
        TemperatureInputCount = numTemperature;

        LatchOutputCount = numLatch;
        RelayOutputCount = numRelay;
        DigitalInputCount = numDigital;

        // Latch
        Array.Copy(decoded, offset, buffer, 0, sizeof(uint));
        offset += sizeof(uint);
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));
        
        
        var latchMask = BitConverter.ToUInt32(buffer);
        for (int k = 0; k < numLatch; k++)
        {
            var tag = DeviceTags.LATCH1 + k;

            DeviceProperty toUpsert = null;
            lock (Telemetry)
            {
                toUpsert = Telemetry.GetValueOrDefault(tag);
                if (toUpsert == null)
                {
                    toUpsert = new DeviceProperty(this);
                    Telemetry[tag] = toUpsert;
                }
            }

            toUpsert.Tag = tag;
            toUpsert.Value = (latchMask & (1 << k)) > 0 ? "on" : "off";
            toUpsert.LastUpdate = publishDate;


            lock (Properties)
            {
                tag = DeviceTags.LATCH_DELAYS1 + k;
                var propToUpsert = Properties.GetValueOrDefault(tag);
                if (propToUpsert == null)
                {
                    propToUpsert = new DeviceSettableProperty(this);
                    propToUpsert.Tag = tag;
                    Properties[tag] = propToUpsert;
                }
            }

        }

        // Relay
        Array.Copy(decoded, offset, buffer, 0, sizeof(uint));
        offset += sizeof(uint);
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));
        
        
        var relayMask = BitConverter.ToUInt32(buffer);
        for (int k = 0; k < numRelay; k++)
        {
            var tag = DeviceTags.RELAY1 + k;

            DeviceProperty toUpsert = null;
            lock (Telemetry)
            {
                toUpsert = Telemetry.GetValueOrDefault(tag);
                if (toUpsert == null)
                {
                    toUpsert = new DeviceProperty(this);
                    Telemetry[tag] = toUpsert;
                }
            }

            toUpsert.Tag = tag;
            toUpsert.Value = (relayMask & (1 << k)) > 0 ? "on" : "off";
            toUpsert.LastUpdate = publishDate;

            lock (Properties)
            {
                tag = DeviceTags.RELAY_DELAYS1 + k;
                var propToUpsert = Properties.GetValueOrDefault(tag);
                if (propToUpsert == null)
                {
                    propToUpsert = new DeviceSettableProperty(this);
                    propToUpsert.Tag = tag;
                    Properties[tag] = propToUpsert;
                }
            }
        }

        // Digital
        Array.Copy(decoded, offset, buffer, 0, sizeof(uint));
        offset += sizeof(uint);
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));
        
        
        var digitalMask = BitConverter.ToUInt32(buffer);
        for (int k = 0; k < numDigital; k++)
        {
            var tag = DeviceTags.DIGITAL_INPUT1 + k;

            DeviceProperty toUpsert = null;
            lock (Telemetry)
            {
                toUpsert = Telemetry.GetValueOrDefault(tag);
                if (toUpsert == null)
                {
                    toUpsert = new DeviceProperty(this);
                    Telemetry[tag] = toUpsert;
                }
            }

            toUpsert.Tag = tag;
            toUpsert.Value = (digitalMask & (1 << k)) > 0 ? "on" : "off";
            toUpsert.LastUpdate = publishDate;
        }

        // Current sensors
        for (int k = 0; k < numCurrent; k++)
        {
            var tag = DeviceTags.A_CURRENT_INPUT1 + k;

            DeviceProperty toUpsert = null;
            lock (Telemetry)
            {
                toUpsert = Telemetry.GetValueOrDefault(tag);
                if (toUpsert == null)
                {
                    toUpsert = new DeviceProperty(this);
                    Telemetry[tag] = toUpsert;
                }
            }
            Array.Copy(decoded, offset, buffer, 0, sizeof(UInt16));
            offset += sizeof(UInt16);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(buffer, 0, sizeof(UInt16));

            var value = BitConverter.ToUInt16(buffer, 0);

            toUpsert.Tag = tag;
            toUpsert.Value = (value / 1000.0).ToString("0.00"); //mA
            toUpsert.LastUpdate = publishDate;
        }

        // Voltage sensors
        for (int k = 0; k < numVoltage; k++)
        {
            var tag = DeviceTags.A_VOLTAGE_INPUT1 + k;

            DeviceProperty toUpsert = null;
            lock (Telemetry)
            {
                toUpsert = Telemetry.GetValueOrDefault(tag);
                if (toUpsert == null)
                {
                    toUpsert = new DeviceProperty(this);
                    Telemetry[tag] = toUpsert;
                }
            }
            Array.Copy(decoded, offset, buffer, 0, sizeof(UInt16));
            offset += sizeof(UInt16);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(buffer, 0, sizeof(UInt16));

            var value = BitConverter.ToUInt16(buffer, 0);

            toUpsert.Tag = tag;
            toUpsert.Value = (value / 1000.0).ToString("0.00"); //V
            toUpsert.LastUpdate = publishDate;
        }

        // Pulse sensors
        for (int k = 0; k < numPulse; k++)
        {
            var tag = DeviceTags.PULSE_INPUT1 + k;

            DeviceProperty toUpsert = null;
            lock (Telemetry)
            {
                toUpsert = Telemetry.GetValueOrDefault(tag);
                if (toUpsert == null)
                {
                    toUpsert = new DeviceProperty(this);
                    Telemetry[tag] = toUpsert;
                }
            }

            Array.Copy(decoded, offset, buffer, 0, sizeof(UInt16));
            offset += sizeof(UInt16);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(buffer, 0, sizeof(UInt16));

            var value = BitConverter.ToUInt16(buffer, 0);

            toUpsert.Tag = tag;
            toUpsert.Value = value.ToString();
            toUpsert.LastUpdate = publishDate;

            lock (Properties)
            {
                tag = DeviceTags.PULSE_FILTER1 + k;
                var propToUpsert = Properties.GetValueOrDefault(tag);
                if (propToUpsert == null)
                {
                    propToUpsert = new DeviceSettableProperty(this);
                    propToUpsert.Tag = tag;
                    Properties[tag] = propToUpsert;
                }
            }
        }

        for (int k = 0; k < numTemperature; k++)
        {
            var tag = DeviceTags.TEMPERATURE_INPUT1 + k;

            DeviceProperty toUpsert = null;
            lock (Telemetry)
            {
                toUpsert = Telemetry.GetValueOrDefault(tag);
                if (toUpsert == null)
                {
                    toUpsert = new DeviceProperty(this);
                    Telemetry[tag] = toUpsert;
                }
            }

            Array.Copy(decoded, offset, buffer, 0, sizeof(UInt16));
            offset += sizeof(UInt16);
            if (!BitConverter.IsLittleEndian)
                Array.Reverse(buffer, 0, sizeof(UInt16));

            var value = BitConverter.ToUInt16(buffer, 0);

            toUpsert.Tag = tag;
            toUpsert.Value = (value / 100.0).ToString("0.00"); //K
            toUpsert.LastUpdate = publishDate;
        }

        ModelName = Encoding.UTF8.GetString(decoded, offset, decoded.Length - offset);

        // Control properties
        lock (Properties)
        {
            var tag = DeviceTags.OVERRIDE;
            var propToUpsert = Properties.GetValueOrDefault(tag);
            if (propToUpsert == null)
            {
                propToUpsert = new DeviceSettableProperty(this);
                propToUpsert.Tag = tag;
                Properties[tag] = propToUpsert;
            }
        }

        _restoredTelemetry = null;
        _telemetryClock = ts == 0 ? null : publishDate;
        _lastSeen = DateTimeOffset.UtcNow;
        Volatile.Write(ref _lastTelemetryTimestamp, Stopwatch.GetTimestamp());
    }

    public async Task RestartAsync()
    {
        var topic = string.Format(CmdExecTopicFormat, DeviceUID, "restart");
        
        var ts = (int)(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        await _mqttClient.EnqueueMessageAsync(topic, GenerateMQTTCommandPayload(ts, null));
    }

    internal async Task<bool> TryRestartAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mqttClient.SessionClosedToken);
        timeout.CancelAfter(CommandTimeout);
        timeout.Token.ThrowIfCancellationRequested();
        return await TryPublishCommandAsync("restart", NextCommandTimestamp(), default, timeout.Token);
    }

    public async Task HardRestartAsync()
    {
        var topic = string.Format(CmdExecTopicFormat, DeviceUID, "restart-hard");
        
        var ts = (int)(DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        await _mqttClient.EnqueueMessageAsync(topic, GenerateMQTTCommandPayload(ts, null));
    }

    public async Task<bool> RefreshLatchAsync(CancellationToken cancellationToken = default)
    {
        return await RequestLatchRefreshAsync(cancellationToken) == DeviceCommandResult.ACKNOWLEDGED;
    }

    internal Task<DeviceCommandResult> RequestLatchRefreshAsync(CancellationToken cancellationToken) =>
            RequestAcknowledgedCommandAsync("refresh", default, cancellationToken);

    public async Task<bool> TryQueryProperty(DeviceTags tag, CancellationToken cancellationToken = default)
    {
        return await QueryPropertyAsync(tag, cancellationToken) == PropertyQueryResult.VALUE;
    }

    internal async Task<PropertyQueryResult> QueryPropertyAsync(DeviceTags tag, CancellationToken cancellationToken)
    {
        if (_mqttClient.IsClosed || cancellationToken.IsCancellationRequested)
            return PropertyQueryResult.UNCONFIRMED;

        var alias = tag.ToAlias();
        PropertyQuery query;
        bool sendRequest;
        lock (_propertyQueryLock)
        {
            sendRequest = !_propertyQueries.TryGetValue(alias, out query);
            if (sendRequest)
            {
                query = new PropertyQuery(NextCommandTimestamp());
                _propertyQueries.Add(alias, query);
            }

            query.WaiterCount++;
        }

        try
        {
            if (sendRequest)
                _ = SendPropertyQueryAsync(alias, query);

            return await query.Completion.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return PropertyQueryResult.UNCONFIRMED;
        }
        finally
        {
            lock (_propertyQueryLock)
            {
                if (--query.WaiterCount == 0)
                    CompletePropertyQuery(alias, query, PropertyQueryResult.UNCONFIRMED);
            }
        }
    }

    private async Task SendPropertyQueryAsync(string alias, PropertyQuery query)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_mqttClient.SessionClosedToken);
        timeout.CancelAfter(PropertyQueryTimeout);
        using var expiry = timeout.Token.Register(() => CompletePropertyQuery(alias, query, PropertyQueryResult.UNCONFIRMED));

        try
        {
            await EnableSelfRefresh().WaitAsync(timeout.Token);
            lock (_propertyQueryLock)
            {
                if (query.Completion.Task.IsCompleted)
                    return;

                query.HasStarted = true;
            }

            var topic = string.Format(CmdExecTopicFormat, DeviceUID, "query");
            var payload = GenerateMQTTCommandPayload(unchecked((int)query.Timestamp), Encoding.UTF8.GetBytes(alias));
            if (await _mqttClient.TryPublishAsync(topic, payload, timeout.Token))
                await query.Completion.Task;
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException)
                Debug.WriteLine($"Property query failed with {exception.GetType().Name}.");
        }
        finally
        {
            CompletePropertyQuery(alias, query, PropertyQueryResult.UNCONFIRMED);
        }
    }

    private void CompletePropertyQuery(string alias, PropertyQuery query, PropertyQueryResult result)
    {
        lock (_propertyQueryLock)
        {
            if (!_propertyQueries.TryGetValue(alias, out var currentQuery) || currentQuery != query)
                return;

            _propertyQueries.Remove(alias);
            query.Completion.TrySetResult(result);
        }
    }

    private static uint NextCommandTimestamp()
    {
        lock (CommandTimestampLock)
        {
            var unixTime = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            _lastCommandTimestamp = Math.Max(unixTime, _lastCommandTimestamp + 1);
            return _lastCommandTimestamp;
        }
    }
    
    internal async Task<bool> TrySetPropertyAsync(DeviceTags tag, string desired, CancellationToken cancellationToken)
    {
        if (_mqttClient.IsClosed || cancellationToken.IsCancellationRequested || string.IsNullOrEmpty(desired))
            return false;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mqttClient.SessionClosedToken);
        timeout.CancelAfter(PropertyWriteTimeout);
        var alias = tag.ToAlias();
        var write = new PropertyWrite(desired, timeout.Token);

        try
        {
            await EnableSelfRefresh().WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (!_propertyWrites.TryAdd(alias, write))
                return false;

            var topic = string.Format(PropDesiredTopicFormat, DeviceUID, alias);
            return await _mqttClient.TryPublishAsync(topic, desired, timeout.Token) &&
                    await write.Completion.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Property write failed with {exception.GetType().Name}.");
            return false;
        }
        finally
        {
            _propertyWrites.TryRemove(new KeyValuePair<string, PropertyWrite>(alias, write));
        }
    }

    public async Task<bool> AcknowledgedCommandAsync(string command, ArraySegment<byte> payload, CancellationToken cancellationToken = default)
    {
        return await RequestAcknowledgedCommandAsync(command, payload, cancellationToken) == DeviceCommandResult.ACKNOWLEDGED;
    }

    private async Task<DeviceCommandResult> RequestAcknowledgedCommandAsync(string command, ArraySegment<byte> payload,
            CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(command) || _mqttClient.IsClosed || cancellationToken.IsCancellationRequested)
            return DeviceCommandResult.UNCONFIRMED;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mqttClient.SessionClosedToken);
        timeout.CancelAfter(CommandTimeout);
        var key = (Command: command, Timestamp: NextCommandTimestamp());
        var response = new TaskCompletionSource<DeviceCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await EnableSelfRefresh().WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            if (!_commandResponses.TryAdd(key, response) ||
                    !await TryPublishCommandAsync(command, key.Timestamp, payload, timeout.Token))
                return DeviceCommandResult.UNCONFIRMED;

            return await response.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            return DeviceCommandResult.UNCONFIRMED;
        }
        finally
        {
            _commandResponses.TryRemove(new KeyValuePair<(string, uint), TaskCompletionSource<DeviceCommandResult>>(key, response));
        }
    }

    private Task<bool> TryPublishCommandAsync(string command, uint timestamp, ArraySegment<byte> payload,
            CancellationToken cancellationToken)
    {
        var topic = string.Format(CmdExecTopicFormat, DeviceUID, command);
        var message = GenerateMQTTCommandPayload(unchecked((int)timestamp), payload);
        return _mqttClient.TryPublishAsync(topic, message, cancellationToken);
    }

    internal static string GenerateMQTTCommandPayload(int ts, ReadOnlySpan<byte> payload)
    {
        var stream = new MemoryStream();

        
        if (!BitConverter.IsLittleEndian)
            ts = BinaryPrimitives.ReverseEndianness(ts);
        stream.Write(BitConverter.GetBytes(ts));

        stream.Write(payload);

        return Convert.ToBase64String(stream.ToArray());
    }
}

public class DeviceProperty(Device device)
{
    public DeviceTags   Tag         { get; set; }
    public string       Value       { get; set; }
    public DateTime     LastUpdate  { get; set; }

    protected Device    _device = device;


    public Task<bool> QueryAsync(CancellationToken cancellationToken = default)
    {
        return _device.TryQueryProperty(Tag, cancellationToken);
    }
}

public class DeviceSettableProperty(Device device) : DeviceProperty(device)
{
    public string       Desired     { get; private set; }
    public DateTime     LastSync    { get; private set; }

    /// <summary>
    /// Publishes a desired value and waits for the device to confirm it.
    /// </summary>
    public Task<bool> TrySetAsync(string desired, CancellationToken cancellationToken = default)
    {
        return _device.TrySetPropertyAsync(Tag, desired, cancellationToken);
    }

    internal void ConfirmDesired(string value, DateTime confirmedAt)
    {
        Desired = value;
        LastSync = confirmedAt;
    }
}
