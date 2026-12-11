using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Clab.Smart.Relay.App
{
    [JsonSerializable(typeof(ManualBrokerProfile))]
    internal sealed partial class ManualBrokerJsonContext : JsonSerializerContext
    {
    }

    internal sealed record ManualBrokerProfile(string Host, int Port, string Username, string Password,
            bool UseTls, string TrustedCaPem)
    {
        private const string StorageKey = "last-remote-broker-v1";

        public override string ToString() => CreateBroker().Endpoint;

        internal BrokerInfo CreateBroker()
        {
            return new BrokerInfo
            {
                Host         = Host,
                Port         = Port,
                UseTls       = UseTls,
                IsManual     = true,
                Account      = Username,
                TrustedCaPem = TrustedCaPem
            };
        }

        internal static bool TryNormalizeHost(string input, out string host)
        {
            host = input?.Trim() ?? string.Empty;
            if (IPAddress.TryParse(host, out var address))
            {
                host = address.ToString();
                return true;
            }

            if (Uri.CheckHostName(host) != UriHostNameType.Dns)
                return false;

            try
            {
                host = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host.TrimEnd('.')).ToLowerInvariant();
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        internal static async Task<ManualBrokerProfile> LoadLastRemoteAsync()
        {
            var saved = await SecureStorage.Default.GetAsync(StorageKey);
            if (saved == null)
                return null;

            var toRet = JsonSerializer.Deserialize(saved, ManualBrokerJsonContext.Default.ManualBrokerProfile);
            if (toRet is not { UseTls: true, Port: >= 1 and <= 65535 } ||
                    !TryNormalizeHost(toRet.Host, out var host) || host != toRet.Host ||
                    string.IsNullOrEmpty(toRet.Username) != string.IsNullOrEmpty(toRet.Password))
                throw new JsonException("Invalid stored broker profile.");

            return toRet;
        }

        internal Task SaveLastRemoteAsync()
        {
            if (!UseTls)
                throw new InvalidOperationException("The saved remote broker must use TLS.");

            return SecureStorage.Default.SetAsync(StorageKey,
                    JsonSerializer.Serialize(this, ManualBrokerJsonContext.Default.ManualBrokerProfile));
        }

        internal static void ForgetLastRemote()
        {
            SecureStorage.Default.Remove(StorageKey);
        }
    }
}
