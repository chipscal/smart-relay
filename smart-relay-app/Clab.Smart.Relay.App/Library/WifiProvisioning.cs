using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Plugin.BLE;
using Plugin.BLE.Abstractions;
using Plugin.BLE.Abstractions.Contracts;
using Plugin.BLE.Abstractions.Exceptions;
#if WINDOWS
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Foundation;
using Windows.Security.Cryptography;
using WireCharacteristic = Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristic;
#else
using WireCharacteristic = Plugin.BLE.Abstractions.Contracts.ICharacteristic;
#endif

namespace Clab.Smart.Relay.App
{
    internal sealed record NearbyRelay(string DeviceUID, IDevice Device);

    internal enum WifiSetupResult : byte
    {
        READY,
        APPLYING,
        SAVED,
        NETWORK_FAILED,
        STORAGE_FAILED
    }

    internal sealed partial class WifiProvisioning
    {
        private const int InitialPin = 762801;
        private const int CompleteLocalNameRecord = 0x09;
        private const int HeaderSize = 7;
        private const int FragmentSize = 20;
        private const byte ProtocolVersion = 1;

        private static readonly Guid ServiceId = new("fc5820b0-0d4a-4873-9022-1de995f67110");
        private static readonly Guid CommandId = new("fc5820b0-0d4a-4873-9022-1de995f67111");
        private static readonly Guid StatusId  = new("fc5820b0-0d4a-4873-9022-1de995f67112");
        private static readonly Guid TimeServerId = new("fc5820b0-0d4a-4873-9022-1de995f67113");
        private static readonly Guid BrokerSetupId = new("fc5820b0-0d4a-4873-9022-1de995f67114");
        private static readonly Regex DeviceUIDPattern = new("^R1[0-9A-Fa-f]{12}$");
        private static readonly Regex TimeServerPattern = new(
                @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z");

        private static string PinKey(string deviceUID) => $"wifi-ble-pin-v1:{deviceUID}";

        internal Task<string> GetStoredPinAsync(string deviceUID) => SecureStorage.Default.GetAsync(PinKey(deviceUID));

        private static string GetAdvertisedUID(IDevice device)
        {
            var data = device.AdvertisementRecords?.Where(record => (int)record.Type == CompleteLocalNameRecord)
                    .Select(record => record.Data).FirstOrDefault();
            return data != null ? Encoding.UTF8.GetString(data) : device.Name ?? string.Empty;
        }

        internal async Task<NearbyRelay[]> ScanAsync(CancellationToken cancellationToken)
        {
#if ANDROID
            var permission = OperatingSystem.IsAndroidVersionAtLeast(31)
                    ? await Permissions.RequestAsync<Permissions.Bluetooth>()
                    : await Permissions.RequestAsync<Permissions.LocationWhenInUse>();
            if (permission != PermissionStatus.Granted)
                throw new InvalidOperationException("Allow Bluetooth discovery in system settings.");
#endif
            var bluetooth = CrossBluetoothLE.Current;
#if IOS || MACCATALYST
            // Creating the CoreBluetooth manager starts its permission and state callbacks.
            for (int k = 0; k < 20 && bluetooth.State == BluetoothState.Unknown; k++)
                await Task.Delay(250, cancellationToken);
#endif
            if (bluetooth.State != BluetoothState.On)
                throw new InvalidOperationException("Turn on Bluetooth and allow the app to use it.");

            var adapter = bluetooth.Adapter;
            adapter.ScanTimeout = 5000;
            adapter.ScanMode = ScanMode.LowLatency;
            var devices = new Dictionary<string, NearbyRelay>(StringComparer.OrdinalIgnoreCase);
            EventHandler<Plugin.BLE.Abstractions.EventArgs.DeviceEventArgs> onAdvertisement = (_, args) =>
            {
                var name = GetAdvertisedUID(args.Device);
                if (!DeviceUIDPattern.IsMatch(name))
                    return;

                lock (devices)
                    devices[name] = new NearbyRelay(name.ToUpperInvariant(), args.Device);
            };
            adapter.DeviceAdvertised += onAdvertisement;
            try
            {
                await adapter.StartScanningForDevicesAsync(allowDuplicatesKey: true, cancellationToken: cancellationToken);
                lock (devices)
                    return devices.Values.OrderBy(device => device.DeviceUID).ToArray();
            }
            finally
            {
                adapter.DeviceAdvertised -= onAdvertisement;
            }
        }

        internal static (byte[] Network, byte[] Password) EncodeCredentials(string network, string password)
        {
            var networkBytes = Encoding.UTF8.GetBytes(network ?? string.Empty);
            var passwordBytes = Encoding.UTF8.GetBytes(password ?? string.Empty);
            if (networkBytes.Length is < 1 or > 32 || networkBytes.Contains((byte)0))
                throw new ArgumentException("Enter a network name of 1–32 UTF-8 bytes.");

            if ((passwordBytes.Length != 0 && passwordBytes.Length is < 8 or > 64) ||
                    passwordBytes.Contains((byte)0) ||
                    (passwordBytes.Length == 64 && !(password ?? string.Empty).All(Uri.IsHexDigit)))
                throw new ArgumentException("Use an empty password for an open network, 8–63 UTF-8 bytes, or a 64-digit hex key.");

            return (networkBytes, passwordBytes);
        }

        internal Task<WifiSetupResult?> ApplyAsync(NearbyRelay relay, byte[] network, byte[] password,
                Func<bool, string, Task<string>> getPairingPinAsync, Action onApplying, CancellationToken cancellationToken,
                Func<string, Task<string>> editTimeServerAsync = null) =>
                ApplyCoreAsync(relay, network, password, getPairingPinAsync, onApplying, cancellationToken, editTimeServerAsync, null);

        internal async Task<BrokerSetupState> ConfigureBrokerAsync(NearbyRelay relay,
                Func<bool, string, Task<string>> getPairingPinAsync, byte[] frame, Action onWriting,
                CancellationToken cancellationToken)
        {
            BrokerSetupState toRet = null;
            try
            {
                await ApplyCoreAsync(relay, null, null, getPairingPinAsync, null, cancellationToken, null, async (characteristic, token) =>
                {
                    var current = await ReadBrokerStateAsync(characteristic, token);
                    if (frame == null)
                    {
                        toRet = current;
                        return;
                    }
                    if (current.Result == BrokerSetupResult.APPLYING)
                        throw new InvalidOperationException("The relay is saving another MQTT change. Try again shortly.");
                    if (current.Result == BrokerSetupResult.RESTARTING)
                        throw new InvalidOperationException("The relay is already restarting. Scan again in a moment.");
                    if (!current.SavedBroker && frame[1] is ((byte)BrokerSetupOperation.REMOTE_LOGIN or
                            (byte)BrokerSetupOperation.REMOTE_CERTIFICATE))
                        throw new InvalidOperationException("Save the local broker role before saving a remote profile.");

                    onWriting();
                    await WriteFrameAsync(characteristic, frame, token, wideOffset: true);
                    while (true)
                    {
                        current = await ReadBrokerStateAsync(characteristic, token);
                        if (current.Result is BrokerSetupResult.SAVED or BrokerSetupResult.INVALID or BrokerSetupResult.STORAGE_FAILED or
                                BrokerSetupResult.RESTARTING)
                        {
                            toRet = current;
                            return;
                        }
                        await Task.Delay(250, token);
                    }
                });
                return toRet;
            }
            finally
            {
                if (frame != null)
                    CryptographicOperations.ZeroMemory(frame);
            }
        }

        private async Task<WifiSetupResult?> ApplyCoreAsync(NearbyRelay relay, byte[] network, byte[] password,
                Func<bool, string, Task<string>> getPairingPinAsync, Action onApplying, CancellationToken cancellationToken,
                Func<string, Task<string>> editTimeServerAsync, Func<WireCharacteristic, CancellationToken, Task> configureBrokerAsync,
                Func<WireCharacteristic, WireCharacteristic, CancellationToken, Task> firmwareActionAsync = null,
                bool firmwareTransfer = false)
        {
            var device = relay.Device;
#if WINDOWS
            var windowsStep = "open Bluetooth device";
            BluetoothLEDevice nativeDevice = null;
            IReadOnlyList<GattDeviceService> discoveredServices = [];
#else
            var adapter = CrossBluetoothLE.Current.Adapter;
#endif
            try
            {
#if WINDOWS
                if (device.NativeDevice is not BluetoothLEDevice discoveredDevice)
                    throw new InvalidOperationException("The Bluetooth device is no longer available. Scan again.");

                // Uncached GATT discovery establishes the Windows connection.
                nativeDevice = await BluetoothLEDevice.FromIdAsync(discoveredDevice.DeviceId).AsTask(cancellationToken);
                if (nativeDevice == null)
                    throw new InvalidOperationException("Windows could not open the Bluetooth device. Scan again.");

                windowsStep = "enumerate GATT services";
                var services = await nativeDevice.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
                if (services.Status != GattCommunicationStatus.Success)
                    throw new InvalidOperationException($"Bluetooth service discovery failed ({services.Status}, ATT error {services.ProtocolError}).");

                discoveredServices = services.Services;
                var nativeService = discoveredServices.FirstOrDefault(service => service.Uuid == ServiceId);
                if (nativeService == null)
                    throw new InvalidOperationException($"Windows found {discoveredServices.Count} GATT services, but the Wi-Fi setup service was missing.");

                windowsStep = "request access to Wi-Fi setup service";
                var access = await nativeService.RequestAccessAsync().AsTask(cancellationToken);
                if (access != DeviceAccessStatus.Allowed)
                    throw new InvalidOperationException($"Windows could not grant access to the Wi-Fi setup service ({access}).");

                windowsStep = "discover Wi-Fi setup characteristics";
                var characteristics = await nativeService.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
                if (characteristics.Status != GattCommunicationStatus.Success)
                    throw new InvalidOperationException($"Bluetooth characteristic discovery failed ({characteristics.Status}, ATT error {characteristics.ProtocolError}).");

                var command = characteristics.Characteristics.FirstOrDefault(characteristic => characteristic.Uuid == CommandId);
                var status = characteristics.Characteristics.FirstOrDefault(characteristic => characteristic.Uuid == StatusId);
                var timeServer = characteristics.Characteristics.FirstOrDefault(characteristic => characteristic.Uuid == TimeServerId);
                var brokerSetup = characteristics.Characteristics.FirstOrDefault(characteristic => characteristic.Uuid == BrokerSetupId);
#else
                await adapter.ConnectToDeviceAsync(device, cancellationToken: cancellationToken);
                var service = await device.GetServiceAsync(ServiceId, cancellationToken)
                        ?? throw new InvalidOperationException("This device does not offer Wi-Fi setup over Bluetooth.");
                var command = await service.GetCharacteristicAsync(CommandId, cancellationToken);
                var status = await service.GetCharacteristicAsync(StatusId, cancellationToken);
                var timeServer = editTimeServerAsync == null ? null : await service.GetCharacteristicAsync(TimeServerId, cancellationToken);
                var brokerSetup = configureBrokerAsync == null ? null : await service.GetCharacteristicAsync(BrokerSetupId, cancellationToken);
#endif
                if (command == null || status == null)
                    throw new InvalidOperationException("This device does not expose the expected Wi-Fi setup characteristics.");

#if WINDOWS
                windowsStep = "read Wi-Fi setup status";
#endif
                var (configured, state) = await ReadStateAsync(status, cancellationToken);
                if (state is WifiSetupResult.APPLYING or WifiSetupResult.SAVED)
                    throw new InvalidOperationException("The board is finishing another change. Scan again in a moment.");

                if (editTimeServerAsync != null)
                {
                    if (timeServer == null)
                        throw new InvalidOperationException("Update the relay firmware to configure its time server.");
                    if (!configured)
                        throw new InvalidOperationException("Save the relay's Wi-Fi settings first to set its individual Bluetooth PIN.");
                }
                if (configureBrokerAsync != null)
                {
#if !WINDOWS
                    if (brokerSetup == null)
                        throw new InvalidOperationException("Update the relay firmware to configure MQTT over Bluetooth.");
#endif
                    if (!configured)
                        throw new InvalidOperationException("Save Wi-Fi settings first to set the relay's individual Bluetooth PIN.");
                }
                if (firmwareActionAsync != null && !configured)
                    throw new InvalidOperationException("Complete the relay's first Wi-Fi setup to set its individual Bluetooth PIN.");

                var key = PinKey(relay.DeviceUID);
                string storedPin;
                try
                {
                    storedPin = await GetStoredPinAsync(relay.DeviceUID);
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException($"Could not read the Bluetooth PIN from secure storage ({exception.GetType().Name}).");
                }
                var currentPin = configured ? storedPin : InitialPin.ToString("D6", CultureInfo.InvariantCulture);
                var pin = await getPairingPinAsync(configured, currentPin);
                if (pin == null)
                    return null;

                if (pin.Length != 6 || !pin.All(char.IsAsciiDigit))
                    throw new ArgumentException("The Bluetooth PIN must have six digits.");

#if WINDOWS
                windowsStep = "authenticate pairing and read protected characteristic";
                await PairWindowsAsync(nativeDevice, pin, cancellationToken);
                command.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
#endif
                await AuthenticateAsync(command, cancellationToken);

                uint replacement = uint.MaxValue;
                if (!configured)
                {
                    if (!uint.TryParse(storedPin, CultureInfo.InvariantCulture, out replacement) ||
                            replacement > 999999 || replacement == InitialPin)
                    {
                        do
                        {
                            replacement = (uint)RandomNumberGenerator.GetInt32(1_000_000);
                        } while (replacement == InitialPin);
                    }

                    // Persist the candidate first so an interrupted response cannot strand the board.
                    await SavePinAsync(key, replacement.ToString("D6", CultureInfo.InvariantCulture));
                }
                else if (storedPin == null)
                {
                    await SavePinAsync(key, pin);
                }

                if (firmwareActionAsync != null)
                {
#if WINDOWS
                    windowsStep = "open the firmware update service";
                    var firmwareService = discoveredServices.FirstOrDefault(service => service.Uuid == FirmwareServiceId);
                    if (firmwareService == null ||
                            await firmwareService.RequestAccessAsync().AsTask(cancellationToken) != DeviceAccessStatus.Allowed)
                        throw new InvalidOperationException("Windows could not open the relay's firmware update service.");

                    var firmwareCharacteristics = await firmwareService.GetCharacteristicsAsync(BluetoothCacheMode.Uncached)
                            .AsTask(cancellationToken);
                    if (firmwareCharacteristics.Status != GattCommunicationStatus.Success)
                        throw new InvalidOperationException($"Firmware characteristic discovery failed ({firmwareCharacteristics.Status}).");

                    var control = firmwareCharacteristics.Characteristics.FirstOrDefault(characteristic => characteristic.Uuid == FirmwareControlId);
                    var data    = firmwareCharacteristics.Characteristics.FirstOrDefault(characteristic => characteristic.Uuid == FirmwareDataId);
                    foreach (var characteristic in new[] { control, data })
                        if (characteristic != null)
                            characteristic.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
                    windowsStep = "communicate with the firmware update service";
#else
                    var firmwareService = await device.GetServiceAsync(FirmwareServiceId, cancellationToken)
                            ?? throw new InvalidOperationException("The selected relay has no Bluetooth firmware update service.");
                    var control = await firmwareService.GetCharacteristicAsync(FirmwareControlId, cancellationToken);
                    var data    = await firmwareService.GetCharacteristicAsync(FirmwareDataId, cancellationToken);
#if ANDROID
                    if (firmwareTransfer)
                        await device.RequestMtuAsync(247, cancellationToken);
#endif
#endif
                    if (control == null || data == null)
                        throw new InvalidOperationException("The relay needs firmware that supports updates from the app. Flash it over USB first.");

                    await firmwareActionAsync(control, data, cancellationToken);
                    return null;
                }

                if (configureBrokerAsync != null)
                {
#if WINDOWS
                    if (brokerSetup == null)
                    {
                        windowsStep = "rediscover the MQTT setup characteristic";
                        var mqttSetup = await nativeService.GetCharacteristicsForUuidAsync(BrokerSetupId, BluetoothCacheMode.Uncached)
                                .AsTask(cancellationToken);
                        if (mqttSetup.Status != GattCommunicationStatus.Success)
                            throw new InvalidOperationException($"Windows MQTT characteristic discovery failed ({mqttSetup.Status}, ATT error {mqttSetup.ProtocolError}).");
                        brokerSetup = mqttSetup.Characteristics.FirstOrDefault();
                        if (brokerSetup == null)
                        {
                            var discovered = string.Join(", ", characteristics.Characteristics.Select(characteristic => characteristic.Uuid));
                            System.Diagnostics.Debug.WriteLine($"MQTT setup characteristic {BrokerSetupId} was not found. Discovered: {discovered}.");
                            throw new InvalidOperationException(
                                    "Windows found the Wi-Fi setup service but not its MQTT characteristic. Check the relay's boot log for 'BLE MQTT setup characteristic ready', then scan again.");
                        }
                    }
                    windowsStep = "configure MQTT over Bluetooth";
                    brokerSetup.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
#endif
                    await configureBrokerAsync(brokerSetup, cancellationToken);
                    return null;
                }

                if (editTimeServerAsync == null)
                {
#if WINDOWS
                    windowsStep = "write Wi-Fi settings";
#endif
                    await WriteCredentialsAsync(command, network, password, replacement, cancellationToken);
                }
                else
                {
#if WINDOWS
                    windowsStep = "read the time server setting";
                    timeServer.ProtectionLevel = GattProtectionLevel.EncryptionAndAuthenticationRequired;
#endif
                    var currentServer = await ReadCharacteristicAsync(timeServer, cancellationToken, requireSuccess: true);
                    var editedServer = await editTimeServerAsync(Encoding.ASCII.GetString(currentServer));
                    if (editedServer == null)
                        return null;

#if WINDOWS
                    windowsStep = "write the time server setting";
#endif
                    await WriteFrameAsync(timeServer, EncodeTimeServer(editedServer), cancellationToken);
                }
                onApplying();
#if WINDOWS
                windowsStep = "read the relay's save result";
#endif
                while (true)
                {
                    var (_, result) = await ReadStateAsync(status, cancellationToken);
                    if (result is WifiSetupResult.SAVED or WifiSetupResult.NETWORK_FAILED or WifiSetupResult.STORAGE_FAILED)
                        return result;

                    await Task.Delay(400, cancellationToken);
                }
            }
#if WINDOWS
            catch (COMException exception)
            {
                var message = $"Windows Bluetooth could not {windowsStep} (HRESULT 0x{exception.HResult:X8}).";
                System.Diagnostics.Debug.WriteLine(message);
                if (windowsStep == "discover Wi-Fi setup characteristics" && exception.HResult == unchecked((int)0x80070016))
                    message += " If this persists after scanning again, remove the relay from Windows Bluetooth settings and reconnect with its saved PIN.";
                throw new InvalidOperationException(message, exception);
            }
#endif
            finally
            {
#if WINDOWS
                foreach (var service in discoveredServices)
                    service.Dispose();

                nativeDevice?.Dispose();
#else
                if (adapter.ConnectedDevices.Contains(device))
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await adapter.DisconnectDeviceAsync(device, timeout.Token);
                    }
                    catch (Exception exception)
                    {
                        System.Diagnostics.Debug.WriteLine($"Closing Bluetooth setup failed with {exception.GetType().Name}.");
                    }
                }
#endif
            }
        }

        private static async Task SavePinAsync(string key, string pin)
        {
            try
            {
                await SecureStorage.Default.SetAsync(key, pin);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"Could not save the Bluetooth PIN in secure storage ({exception.GetType().Name}).");
            }
        }

#if WINDOWS
        private static async Task PairWindowsAsync(BluetoothLEDevice nativeDevice, string pin, CancellationToken cancellationToken)
        {
            var pairing = nativeDevice.DeviceInformation.Pairing;
            if (!pairing.IsPaired)
            {
                var custom = pairing.Custom;
                TypedEventHandler<DeviceInformationCustomPairing, DevicePairingRequestedEventArgs> onPairing =
                        (_, args) => args.Accept(pin);
                custom.PairingRequested += onPairing;
                try
                {
                    var result = await custom.PairAsync(DevicePairingKinds.ProvidePin,
                            DevicePairingProtectionLevel.EncryptionAndAuthentication).AsTask(cancellationToken);
                    if (result.Status is not (DevicePairingResultStatus.Paired or DevicePairingResultStatus.AlreadyPaired))
                        throw new InvalidOperationException($"Bluetooth pairing failed ({result.Status}). Check the PIN and try again.");
                }
                finally
                {
                    custom.PairingRequested -= onPairing;
                }
            }
        }
#endif

        private static async Task AuthenticateAsync(WireCharacteristic command, CancellationToken cancellationToken)
        {
            // The protected read proves the current connection is encrypted before sending any credentials.
            for (int k = 0; ; k++)
            {
                try
                {
                    var data = await ReadCharacteristicAsync(command, cancellationToken);
                    if (data is [ProtocolVersion])
                        return;
                }
                catch (CharacteristicReadException) when (k < 29)
                {
                    // Some platforms return the first protected read before the OS pairing prompt finishes.
                }

                if (k >= 29)
                    throw new InvalidOperationException("Bluetooth authentication failed. Check the PIN and reconnect.");

                await Task.Delay(1000, cancellationToken);
            }
        }

        private static byte[] EncodeTimeServer(string server)
        {
            server = server.Trim();
            if (server.Length > 253 || (server.Length != 0 && !TimeServerPattern.IsMatch(server)))
                throw new ArgumentException("Enter a hostname or IPv4 address without a port, or leave it empty for the default.");

            var toRet = new byte[1 + server.Length];
            toRet[0] = (byte)server.Length;
            Encoding.ASCII.GetBytes(server.AsSpan(), toRet.AsSpan(1));
            return toRet;
        }

        private static Task WriteCredentialsAsync(WireCharacteristic command, byte[] network, byte[] password,
                uint replacement, CancellationToken cancellationToken)
        {
            var payload = new byte[HeaderSize + network.Length + password.Length];
            payload[0] = ProtocolVersion;
            payload[1] = (byte)network.Length;
            payload[2] = (byte)password.Length;
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(3), replacement);
            network.CopyTo(payload, HeaderSize);
            password.CopyTo(payload, HeaderSize + network.Length);
            return WriteFrameAsync(command, payload, cancellationToken);
        }

        private static async Task WriteFrameAsync(WireCharacteristic command, byte[] payload,
                CancellationToken cancellationToken, bool wideOffset = false)
        {
            try
            {
                var offsetSize = wideOffset ? 2 : 1;
                var fragmentSize = FragmentSize - offsetSize;
                for (int k = 0; k < payload.Length; k += fragmentSize)
                {
                    var length = Math.Min(fragmentSize, payload.Length - k);
                    var chunk = new byte[offsetSize + length];
                    if (wideOffset)
                        BinaryPrimitives.WriteUInt16LittleEndian(chunk, (ushort)k);
                    else
                        chunk[0] = (byte)k;
                    Array.Copy(payload, k, chunk, offsetSize, length);
                    try
                    {
                        await WriteCharacteristicAsync(command, chunk, cancellationToken);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(chunk);
                    }
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payload);
            }
        }

        private sealed class GattWriteRejectedException(string message) : InvalidOperationException(message);

        private static async Task WriteCharacteristicAsync(WireCharacteristic characteristic, byte[] payload,
                CancellationToken cancellationToken)
        {
#if WINDOWS
            var result = await characteristic.WriteValueWithResultAsync(CryptographicBuffer.CreateFromByteArray(payload),
                    GattWriteOption.WriteWithResponse).AsTask(cancellationToken);
            if (result.Status == GattCommunicationStatus.ProtocolError)
                throw new GattWriteRejectedException($"The relay rejected the Bluetooth write (ATT error {result.ProtocolError}).");
            if (result.Status != GattCommunicationStatus.Success)
                throw new InvalidOperationException($"Bluetooth write failed ({result.Status}).");
#else
            characteristic.WriteType = CharacteristicWriteType.WithResponse;
            var resultCode = await characteristic.WriteAsync(payload, cancellationToken);
            if (resultCode is >= 1 and <= 0x13)
                throw new GattWriteRejectedException($"The relay rejected the Bluetooth write (ATT error {resultCode}).");
            if (resultCode != 0)
                throw new InvalidOperationException($"Bluetooth write failed (GATT status {resultCode}).");
#endif
        }

        private static async Task<BrokerSetupState> ReadBrokerStateAsync(WireCharacteristic characteristic,
                CancellationToken cancellationToken)
        {
            var data = await ReadCharacteristicAsync(characteristic, cancellationToken, requireSuccess: true);
            if (data is not [BrokerSetupFrame.Version, <= (byte)BrokerSetupResult.RESTARTING, <= 1, <= 1,
                    <= (byte)BrokerSetupOperation.REMOTE_CERTIFICATE])
                throw new InvalidOperationException("The relay replied with an unsupported MQTT setup status.");

            return new BrokerSetupState((BrokerSetupResult)data[1], data[2] == 1, data[3] == 1, (BrokerSetupOperation)data[4]);
        }

        private static async Task<byte[]> ReadCharacteristicAsync(WireCharacteristic characteristic,
                CancellationToken cancellationToken, bool requireSuccess = false)
        {
#if WINDOWS
            var read = await characteristic.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(cancellationToken);
            if (requireSuccess && read.Status != GattCommunicationStatus.Success)
                throw new InvalidOperationException($"Bluetooth status read failed ({read.Status}, ATT error {read.ProtocolError}).");

            return read.Status == GattCommunicationStatus.Success ? read.Value.ToArray() : null;
#else
            var (data, resultCode) = await characteristic.ReadAsync(cancellationToken);
            if (requireSuccess && resultCode != 0)
                throw new InvalidOperationException($"Bluetooth status read failed (GATT status {resultCode}).");

            return resultCode == 0 ? data : null;
#endif
        }

        private static async Task<(bool Configured, WifiSetupResult Result)> ReadStateAsync(WireCharacteristic status,
                CancellationToken cancellationToken)
        {
            var data = await ReadCharacteristicAsync(status, cancellationToken, requireSuccess: true);
            if (data is not [ProtocolVersion, <= 1, <= (byte)WifiSetupResult.STORAGE_FAILED])
                throw new InvalidOperationException("The device replied with an unsupported Wi-Fi setup status.");

            return (data[1] != 0, (WifiSetupResult)data[2]);
        }
    }
}
