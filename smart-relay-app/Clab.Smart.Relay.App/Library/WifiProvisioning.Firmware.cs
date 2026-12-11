using System.Buffers.Binary;
#if WINDOWS
using WireCharacteristic = Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristic;
#else
using WireCharacteristic = Plugin.BLE.Abstractions.Contracts.ICharacteristic;
#endif

namespace Clab.Smart.Relay.App
{
    internal sealed record RelayFirmwareImage(byte[] Bytes, ushort ChipID, byte[] Fingerprint)
    {
        private const int MaximumImageSize = 2 * 1024 * 1024;
        private const int AppDescriptionOffset = 32;
        private const int MinimumImageSize = 288;
        private const int ProjectNameOffset = AppDescriptionOffset + 48;
        private const int FingerprintOffset = AppDescriptionOffset + 144;

        internal static async Task<RelayFirmwareImage> ReadAsync(FileResult file, CancellationToken cancellationToken)
        {
            if (!string.Equals(Path.GetExtension(file.FileName), ".bin", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Select the Smart Relay application .bin file.");

            using var stream = await file.OpenReadAsync();
            using var image = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (image.Length + count > MaximumImageSize)
                    throw new ArgumentException("The Smart Relay firmware image must fit in a 2 MiB OTA partition.");
                image.Write(buffer, 0, count);
            }

            var bytes = image.ToArray();
            var projectNameLength = "smart-relay-esp32"u8.Length;
            if (bytes.Length < MinimumImageSize || bytes[0] != 0xe9 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(AppDescriptionOffset)) != 0xabcd5432 ||
                    !bytes.AsSpan(ProjectNameOffset, projectNameLength).SequenceEqual("smart-relay-esp32"u8) ||
                    bytes[ProjectNameOffset + projectNameLength] != 0)
                throw new ArgumentException("Select a Smart Relay application image. The bootloader and merged flash images cannot be sent here.");

            return new RelayFirmwareImage(bytes, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(12)),
                    bytes.AsSpan(FingerprintOffset, 8).ToArray());
        }
    }

    internal enum FirmwareUpdateResult
    {
        CANCELLED,
        CONFIRMED,
        ROLLED_BACK,
        UNCONFIRMED
    }

    internal sealed partial class WifiProvisioning
    {
        private const byte FirmwareProtocolVersion = 3;
        private const int FirmwareOffsetSize = sizeof(uint);

        private static readonly Guid FirmwareServiceId = new("d6f1d96d-594c-4c53-b1c6-144a1dfde6d8");
        private static readonly Guid FirmwareControlId = new("7ad671aa-21c0-46a4-b722-270e3ae3d830");
        private static readonly Guid FirmwareDataId    = new("23408888-1f40-4cd8-9b89-ca8d45f8a5b0");

        internal async Task<FirmwareUpdateResult> UpdateFirmwareAsync(NearbyRelay relay, RelayFirmwareImage image,
                Func<bool, string, Task<string>> getPairingPinAsync, Action<int> onProgress,
                Action onFinalizing, Action onVerifying, CancellationToken cancellationToken)
        {
            string pin = null;
            byte? targetSlot = null;
            var finishAcknowledged = false;
            var previouslyRolledBack = false;
            try
            {
                await ApplyCoreAsync(relay, null, null, async (configured, storedPin) =>
                {
                    pin = await getPairingPinAsync(configured, storedPin);
                    return pin;
                }, null, cancellationToken, null, null, async (control, data, token) =>
                {
                    var capabilities = await ReadFirmwareControlAsync(control, token);
                    var blockSize = BinaryPrimitives.ReadUInt16LittleEndian(capabilities.AsSpan(3));
                    var capacity = BinaryPrimitives.ReadUInt32LittleEndian(capabilities.AsSpan(5));
                    var chipID = BinaryPrimitives.ReadUInt16LittleEndian(capabilities.AsSpan(9));
                    if (capabilities[1] != 0)
                        throw new InvalidOperationException("The relay is already handling an update.");
                    if (chipID != image.ChipID)
                        throw new ArgumentException("The firmware image targets a different ESP32 chip.");
                    if (capabilities[2] is < 0x10 or > 0x1f || image.Bytes.Length > capacity)
                        throw new ArgumentException("The firmware image does not fit in the relay's available OTA slot.");
                    if (blockSize is 0 or > 244)
                        throw new InvalidOperationException("The Bluetooth connection reported an unsupported block size.");

                    var slot = capabilities[2];
                    var before = await ReadFirmwareResultAsync(data, token);
                    previouslyRolledBack = MatchesFirmware(before, 11, slot, 2, image.Fingerprint);

                    var begin = new byte[5] { 1, 0, 0, 0, 0 };
                    BinaryPrimitives.WriteUInt32LittleEndian(begin.AsSpan(1), (uint)image.Bytes.Length);
                    using var upload = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var blockTimeout = TimeSpan.FromSeconds(30);
                    try
                    {
                        upload.CancelAfter(blockTimeout);
                        await WriteCharacteristicAsync(control, begin, upload.Token);
                        var progress = -1;
                        var packet = new byte[FirmwareOffsetSize + blockSize];
                        for (int k = 0; k < image.Bytes.Length; k += blockSize)
                        {
                            var length = Math.Min(blockSize, image.Bytes.Length - k);
                            var chunk = length == blockSize ? packet : new byte[FirmwareOffsetSize + length];
                            BinaryPrimitives.WriteUInt32LittleEndian(chunk, (uint)k);
                            Array.Copy(image.Bytes, k, chunk, FirmwareOffsetSize, length);
                            upload.CancelAfter(blockTimeout);
                            await WriteCharacteristicAsync(data, chunk, upload.Token);
                            var percentage = (k + length) * 100 / image.Bytes.Length;
                            if (percentage != progress)
                            {
                                progress = percentage;
                                onProgress(progress);
                            }
                        }

                        upload.Token.ThrowIfCancellationRequested();
                        onFinalizing();
                        using var finish = CancellationTokenSource.CreateLinkedTokenSource(token);
                        finish.CancelAfter(TimeSpan.FromSeconds(20));
                        targetSlot = slot;
                        await WriteCharacteristicAsync(control, [2], finish.Token);
                        finishAcknowledged = true;
                    }
                    catch (OperationCanceledException) when (!targetSlot.HasValue && !token.IsCancellationRequested)
                    {
                        throw new InvalidOperationException("The Bluetooth transfer timed out before the relay could restart.");
                    }
                    finally
                    {
                        if (!targetSlot.HasValue)
                            await TryCancelFirmwareAsync(control);
                    }
                }, firmwareTransfer: true);
            }
            catch (GattWriteRejectedException exception) when (targetSlot.HasValue && !finishAcknowledged)
            {
                throw new InvalidOperationException("The relay rejected the firmware image before restarting.", exception);
            }
            catch (Exception exception) when (targetSlot.HasValue)
            {
                System.Diagnostics.Debug.WriteLine($"Firmware finalization response unavailable ({exception.GetType().Name}).");
            }

            if (!targetSlot.HasValue)
                return FirmwareUpdateResult.CANCELLED;

            onVerifying();
            using var verification = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            verification.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), verification.Token);
                while (!verification.IsCancellationRequested)
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(verification.Token);
                    attempt.CancelAfter(TimeSpan.FromSeconds(15));
                    try
                    {
                        var nearby = await ScanAsync(attempt.Token);
                        var restarted = nearby.FirstOrDefault(device => device.DeviceUID == relay.DeviceUID);
                        if (restarted != null)
                        {
                            var outcome = FirmwareUpdateResult.UNCONFIRMED;
                            await ApplyCoreAsync(restarted, null, null, (_, _) => Task.FromResult(pin), null,
                                    attempt.Token, null, null, async (control, data, token) =>
                            {
                                if ((await ReadFirmwareControlAsync(control, token))[1] != 0)
                                    return;

                                var boot = await ReadFirmwareResultAsync(data, token);
                                if (MatchesFirmware(boot, 1, targetSlot.Value, 1, image.Fingerprint))
                                    outcome = FirmwareUpdateResult.CONFIRMED;
                                else if ((finishAcknowledged || !previouslyRolledBack) &&
                                        MatchesFirmware(boot, 11, targetSlot.Value, 2, image.Fingerprint))
                                    outcome = FirmwareUpdateResult.ROLLED_BACK;
                            });
                            if (outcome != FirmwareUpdateResult.UNCONFIRMED)
                                return outcome;
                        }
                    }
                    catch (Exception exception)
                    {
                        System.Diagnostics.Debug.WriteLine($"Firmware boot check will retry ({exception.GetType().Name}).");
                    }

                    await Task.Delay(750, verification.Token);
                }
            }
            catch (OperationCanceledException) when (verification.IsCancellationRequested)
            {
            }

            return FirmwareUpdateResult.UNCONFIRMED;
        }

        private static async Task TryCancelFirmwareAsync(WireCharacteristic control)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await WriteCharacteristicAsync(control, [3], timeout.Token);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Firmware cancellation response unavailable ({exception.GetType().Name}).");
            }
        }

        private static async Task<byte[]> ReadFirmwareControlAsync(WireCharacteristic characteristic, CancellationToken cancellationToken)
        {
            var value = await ReadCharacteristicAsync(characteristic, cancellationToken, requireSuccess: true);
            if (value is not { Length: 11 } || value[0] != FirmwareProtocolVersion)
                throw new InvalidOperationException("The relay needs firmware that supports updates from the app. Flash it over USB first.");
            return value;
        }

        private static async Task<byte[]> ReadFirmwareResultAsync(WireCharacteristic characteristic, CancellationToken cancellationToken)
        {
            var value = await ReadCharacteristicAsync(characteristic, cancellationToken, requireSuccess: true);
            if (value is not { Length: 21 } || value[0] != FirmwareProtocolVersion)
                throw new InvalidOperationException("The relay replied with an unsupported firmware update result.");
            return value;
        }

        private static bool MatchesFirmware(byte[] result, int offset, byte slot, byte state, byte[] fingerprint) =>
                result[offset] == slot && result[offset + 1] == state &&
                result.AsSpan(offset + 2, fingerprint.Length).SequenceEqual(fingerprint);
    }
}
