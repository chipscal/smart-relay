using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Clab.Smart.Relay.App
{
    internal sealed record AutomationResult(string Status, uint RelayRequests, uint LatchRequests)
    {
        internal bool Applied => Status == "ok";

        internal bool IsRequested(DeviceTags output)
        {
            if (output >= DeviceTags.RELAY1 && output <= DeviceTags.RELAY32)
                return (RelayRequests & (1u << (output - DeviceTags.RELAY1))) != 0;
            if (output >= DeviceTags.LATCH1 && output <= DeviceTags.LATCH32)
                return (LatchRequests & (1u << (output - DeviceTags.LATCH1))) != 0;

            return false;
        }
    }

    public partial class Device
    {
        private readonly ConcurrentDictionary<string, AutomationOperation> _automationOperations = new();
        private AutomationState? _automationState;

        private readonly record struct AutomationState(uint OccupiedRules, uint OccupiedPrograms,
                uint PausedRules, uint PausedPrograms);

        private sealed record AutomationOperation(string Token, DeviceTags Slot, bool? Enabled)
        {
            public TaskCompletionSource<AutomationResult> Completion { get; } =
                    new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        internal bool? GetAutomationEnabled(DeviceTags slot)
        {
            if (slot is >= DeviceTags.REACT0 and <= DeviceTags.REACT31)
                return GetReactionEnabled(slot);

            lock (_stateLock)
            {
                if (_automationState is not { } state)
                    return null;

                if (slot >= DeviceTags.RULE1 && slot <= DeviceTags.RULE32)
                    return GetEnabled(state.OccupiedRules, state.PausedRules, slot - DeviceTags.RULE1);
                if (slot >= DeviceTags.PROG1 && slot <= DeviceTags.PROG32)
                    return GetEnabled(state.OccupiedPrograms, state.PausedPrograms, slot - DeviceTags.PROG1);

                return null;
            }
        }

        private static bool? GetEnabled(uint occupied, uint paused, int index)
        {
            var bit = 1u << index;
            return (occupied & bit) == 0 ? null : (paused & bit) == 0;
        }

        internal async Task RequestAutomationStateAsync(CancellationToken cancellationToken)
        {
            try
            {
                await EnableSelfRefresh().WaitAsync(cancellationToken);
                await _mqttClient.TryPublishAsync($"/dev/{DeviceUID}/automation/query", string.Empty, cancellationToken);
            }
            catch (Exception exception)
            {
                if (exception is not OperationCanceledException)
                    Debug.WriteLine($"Automation state request failed with {exception.GetType().Name}.");
            }
        }

        private Task OnAutomationStateReceivedAsync(string topic, ArraySegment<byte> payload)
        {
            Span<byte> decoded = stackalloc byte[16];
            if (!Convert.TryFromBase64String(Encoding.UTF8.GetString(payload), decoded, out var size) || size != decoded.Length)
                return Task.CompletedTask;

            var state = new AutomationState(BinaryPrimitives.ReadUInt32LittleEndian(decoded),
                    BinaryPrimitives.ReadUInt32LittleEndian(decoded[4..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(decoded[8..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(decoded[12..]));
            if ((state.PausedRules & ~state.OccupiedRules) != 0 || (state.PausedPrograms & ~state.OccupiedPrograms) != 0)
                return Task.CompletedTask;

            lock (_stateLock)
            {
                _automationState = state;
                for (int k = 0; k < 32; k++)
                {
                    if ((state.OccupiedRules & (1u << k)) == 0)
                        Properties.TryRemove(DeviceTags.RULE1 + k, out _);
                    if ((state.OccupiedPrograms & (1u << k)) == 0)
                        Properties.TryRemove(DeviceTags.PROG1 + k, out _);
                }
            }
            OnPropertyChanged?.Invoke(this, EventArgs.Empty);
            return Task.CompletedTask;
        }

        private Task OnAutomationResultReceivedAsync(string topic, ArraySegment<byte> payload)
        {
            var fields = Encoding.UTF8.GetString(payload).Split('|');
            if (fields.Length != 4 || !_automationOperations.TryGetValue(topic, out var operation) ||
                    operation.Token != fields[0] || fields[1] is not ("ok" or "conflict" or "rejected") ||
                    !uint.TryParse(fields[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var relayRequests) ||
                    !uint.TryParse(fields[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var latchRequests))
                return Task.CompletedTask;

            var result = new AutomationResult(fields[1], relayRequests, latchRequests);
            if (result.Applied)
            {
                lock (_stateLock)
                {
                    if (operation.Enabled == null)
                        Properties.TryRemove(operation.Slot, out _);

                    // The state broadcast normally precedes this reply. Apply the confirmed change
                    // here as well in case that broadcast was missed.
                    var isRule = operation.Slot is >= DeviceTags.RULE1 and <= DeviceTags.RULE32;
                    var isProgram = operation.Slot is >= DeviceTags.PROG1 and <= DeviceTags.PROG32;
                    if ((isRule || isProgram) && _automationState is { } state)
                    {
                        var bit = 1u << (operation.Slot - (isRule ? DeviceTags.RULE1 : DeviceTags.PROG1));
                        var occupied = isRule ? state.OccupiedRules : state.OccupiedPrograms;
                        var paused = isRule ? state.PausedRules : state.PausedPrograms;
                        occupied = operation.Enabled == null ? occupied & ~bit : occupied | bit;
                        paused = operation.Enabled == false ? paused | bit : paused & ~bit;
                        _automationState = isRule
                                ? state with { OccupiedRules = occupied, PausedRules = paused }
                                : state with { OccupiedPrograms = occupied, PausedPrograms = paused };
                    }
                }
                OnPropertyChanged?.Invoke(this, EventArgs.Empty);
            }
            operation.Completion.TrySetResult(result);
            return Task.CompletedTask;
        }

        internal Task<AutomationResult> ChangeAutomationAsync(DeviceTags slot, string expected, bool? enabled,
                CancellationToken cancellationToken) =>
                GetAutomationEnabled(slot).HasValue
                        ? SendLifecycleOperationAsync(slot, expected, enabled, cancellationToken)
                        : Task.FromResult<AutomationResult>(null);

        private async Task<AutomationResult> SendLifecycleOperationAsync(DeviceTags slot, string expected, bool? enabled,
                CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(expected))
                return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mqttClient.SessionClosedToken);
            timeout.CancelAfter(PropertyWriteTimeout);
            var alias = slot.ToAlias();
            var resultTopic = $"/dev/{DeviceUID}/prop/{alias}/lifecycle";
            var operation = new AutomationOperation(Guid.NewGuid().ToString("N"), slot, enabled);
            if (!_automationOperations.TryAdd(resultTopic, operation))
                return null;

            try
            {
                await EnableSelfRefresh().WaitAsync(timeout.Token);
                var verb = enabled.HasValue ? "enabled" : "delete";
                var request = enabled.HasValue
                        ? $"{(enabled.Value ? '1' : '0')}|{operation.Token}|{expected}"
                        : $"{operation.Token}|{expected}";
                if (await _mqttClient.TryPublishAsync($"/dev/{DeviceUID}/prop/{alias}/{verb}", request, timeout.Token))
                    return await operation.Completion.Task.WaitAsync(timeout.Token);
            }
            catch (Exception exception)
            {
                if (exception is not OperationCanceledException)
                    Debug.WriteLine($"Automation operation failed with {exception.GetType().Name}.");
            }
            finally
            {
                _automationOperations.TryRemove(new KeyValuePair<string, AutomationOperation>(resultTopic, operation));
            }
            return null;
        }
    }
}
