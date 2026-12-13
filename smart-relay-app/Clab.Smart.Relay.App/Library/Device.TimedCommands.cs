using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Clab.Smart.Relay.App
{
    internal sealed record TimedCommandLimits(int SlotCount, uint MinimumDuration, uint MaximumDuration)
    {
        internal bool Supports(DeviceTags slot) => slot >= DeviceTags.CUSTOM0 && slot < DeviceTags.CUSTOM0 + SlotCount;
        internal bool Supports(uint duration) => duration >= MinimumDuration && duration <= MaximumDuration;
    }

    internal sealed record TimedCommandDefinition(DeviceTags Output, uint Duration)
    {
        internal static TimedCommandDefinition Parse(string encoded, TimedCommandLimits limits)
        {
            Span<byte> bytes = stackalloc byte[6];
            if (encoded == null || !Convert.TryFromBase64String(encoded, bytes, out var length) ||
                    length != bytes.Length || bytes[1] >= 32)
                return null;

            var output = bytes[0] switch
            {
                (byte)'r' => DeviceTags.RELAY1 + bytes[1],
                (byte)'l' => DeviceTags.LATCH1 + bytes[1],
                _         => (DeviceTags?)null
            };
            var duration = BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]);
            return output.HasValue && limits.Supports(duration) ? new TimedCommandDefinition(output.Value, duration) : null;
        }

        internal string Encode()
        {
            Span<byte> bytes = stackalloc byte[6];
            var isLatch = Output >= DeviceTags.LATCH1 && Output <= DeviceTags.LATCH32;
            bytes[0] = isLatch ? (byte)'l' : (byte)'r';
            bytes[1] = (byte)(Output - (isLatch ? DeviceTags.LATCH1 : DeviceTags.RELAY1));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[2..], Duration);
            return Convert.ToBase64String(bytes);
        }
    }

    internal enum TimedCommandResult
    {
        UNCONFIRMED,
        ACCEPTED,
        REJECTED,
        BUSY
    }

    public partial class Device
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<TimedCommandResult>> _timedCommandResponses = new();

        internal TimedCommandLimits GetTimedCommandLimits()
        {
            lock (_stateLock)
            {
                Span<byte> bytes = stackalloc byte[10];
                if (!Properties.TryGetValue(DeviceTags.CUSTOM_LIMITS, out var property) || property.Value == null ||
                        !Convert.TryFromBase64String(property.Value, bytes, out var length) || length != bytes.Length ||
                        bytes[0] != 1 || bytes[1] is < 1 or > 8)
                    return null;

                var minimum = BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]);
                var maximum = BinaryPrimitives.ReadUInt32LittleEndian(bytes[6..]);
                return minimum > 0 && minimum <= maximum ? new TimedCommandLimits(bytes[1], minimum, maximum) : null;
            }
        }

        private void ForgetMissingTimedCommand(string alias)
        {
            DeviceTags tag;
            if (alias == "custom_limits")
                tag = DeviceTags.CUSTOM_LIMITS;
            else if (alias == "custom_delete")
                tag = DeviceTags.CUSTOM_DELETE;
            else if (alias.Length == 7 && alias.StartsWith("custom", StringComparison.Ordinal) && alias[6] is >= '0' and <= '7')
                tag = DeviceTags.CUSTOM0 + (alias[6] - '0');
            else
                return;

            bool removed;
            lock (_stateLock)
                removed = Properties.TryRemove(tag, out _);
            if (removed)
                OnPropertyChanged?.Invoke(this, EventArgs.Empty);
        }

        internal bool CanDeleteTimedCommand(DeviceTags slot)
        {
            lock (_stateLock)
                return GetTimedCommandLimits()?.Supports(slot) == true &&
                        Properties.TryGetValue(DeviceTags.CUSTOM_DELETE, out var property) && property.Value == "AQ==";
        }

        internal Task<AutomationResult> DeleteTimedCommandAsync(DeviceTags slot, string expected, CancellationToken cancellationToken) =>
                CanDeleteTimedCommand(slot) ? SendLifecycleOperationAsync(slot, expected, null, cancellationToken) : Task.FromResult<AutomationResult>(null);

        internal async Task<TimedCommandResult> ExecuteTimedCommandAsync(DeviceTags slot, CancellationToken cancellationToken)
        {
            if (_mqttClient.IsClosed || GetTimedCommandLimits()?.Supports(slot) != true)
                return TimedCommandResult.UNCONFIRMED;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _mqttClient.SessionClosedToken);
            timeout.CancelAfter(CommandTimeout);
            var id = Guid.NewGuid().ToString("N");
            var response = new TaskCompletionSource<TimedCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await EnableSelfRefresh().WaitAsync(timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                if (!_timedCommandResponses.TryAdd(id, response) ||
                        !await _mqttClient.TryPublishAsync($"/dev/{DeviceUID}/cmd/custom/exec", $"{id}|{slot.ToAlias()}", timeout.Token))
                    return TimedCommandResult.UNCONFIRMED;

                return await response.Task.WaitAsync(timeout.Token);
            }
            catch (Exception exception)
            {
                if (exception is not OperationCanceledException)
                    Debug.WriteLine($"Timed command failed with {exception.GetType().Name}.");
                return TimedCommandResult.UNCONFIRMED;
            }
            finally
            {
                _timedCommandResponses.TryRemove(new KeyValuePair<string, TaskCompletionSource<TimedCommandResult>>(id, response));
            }
        }

        private void CompleteTimedCommand(ArraySegment<byte> payload, bool rejected)
        {
            if (payload.Count is < 36 or > 51 ||
                    Encoding.ASCII.GetString(payload).Split('|') is not [var id, var status] ||
                    !_timedCommandResponses.TryGetValue(id, out var response))
                return;

            switch (rejected, status)
            {
                case (false, "accepted" or "duplicate"):
                    response.TrySetResult(TimedCommandResult.ACCEPTED);
                    break;
                case (true, "busy"):
                    response.TrySetResult(TimedCommandResult.BUSY);
                    break;
                case (true, "invalid" or "duplicate-rejected" or "capacity"):
                    response.TrySetResult(TimedCommandResult.REJECTED);
                    break;
            }
        }
    }
}
