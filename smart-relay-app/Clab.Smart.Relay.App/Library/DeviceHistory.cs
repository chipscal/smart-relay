using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Clab.Smart.Relay.App
{
    internal sealed record ObservedDevice(string DeviceUID, string ModelName, Version HardwareRev, Version SoftwareRev,
            int RelayOutputCount, int LatchOutputCount, DateTimeOffset LastSeen, DevicePropertySnapshot[] Telemetry);

    [JsonSerializable(typeof(ObservedDevice))]
    internal sealed partial class DeviceHistoryJsonContext : JsonSerializerContext
    {
    }

    internal sealed class DeviceHistory(ILogger logger)
    {
        private readonly object _fileLock = new();

        private static string BrokerFolder(BrokerInfo broker)
        {
            var identity = broker.IsManual
                    ? $"manual:{(broker.UseTls ? "mqtts" : "mqtt")}:{broker.Endpoint}:{Hash(broker.TrustedCaPem ?? string.Empty)}:{broker.Account}"
                    : string.IsNullOrWhiteSpace(broker.Name)
                            ? $"endpoint:{broker.Host}:{broker.Port}"
                            : $"uid:{broker.Name.ToUpperInvariant()}";
            return Path.Combine(FileSystem.AppDataDirectory, "device-history-v1", Hash(identity));
        }

        private static string Hash(string value)
        {
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        }

        internal ObservedDevice[] Load(BrokerInfo broker)
        {
            lock (_fileLock)
            {
                var records = new List<ObservedDevice>();
                try
                {
                    var folder = BrokerFolder(broker);
                    if (Directory.Exists(folder))
                    {
                        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
                        {
                            try
                            {
                                var record = JsonSerializer.Deserialize(File.ReadAllText(path),
                                        DeviceHistoryJsonContext.Default.ObservedDevice);
                                if (record?.DeviceUID is { Length: > 0 } && record.Telemetry != null &&
                                        Path.GetFileNameWithoutExtension(path) == Hash(record.DeviceUID))
                                    records.Add(record);
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                            {
                                logger.LogWarning("A device history record could not be read.");
                            }
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Device history could not be opened.");
                }

                return records.ToArray();
            }
        }

        internal void Save(BrokerInfo broker, ObservedDevice record)
        {
            lock (_fileLock)
            {
                try
                {
                    var folder = BrokerFolder(broker);
                    Directory.CreateDirectory(folder);
                    var path = Path.Combine(folder, Hash(record.DeviceUID) + ".json");
                    var temporaryPath = path + ".tmp";
                    File.WriteAllText(temporaryPath, JsonSerializer.Serialize(record, DeviceHistoryJsonContext.Default.ObservedDevice));
                    File.Move(temporaryPath, path, overwrite: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning("Device history could not be saved.");
                }
            }
        }
    }
}
