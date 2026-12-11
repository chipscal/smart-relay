using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Clab.Smart.Relay.App
{
    internal enum BrokerSetupOperation : byte
    {
        DISABLE_REMOTE,
        REMOTE_LOGIN,
        REMOTE_CERTIFICATE,
        LOCAL_CLIENT,
        LOCAL_BROKER,
        RESTART_RELAY
    }

    internal enum BrokerSetupResult : byte
    {
        READY,
        RECEIVING,
        APPLYING,
        SAVED,
        INVALID,
        STORAGE_FAILED,
        RESTARTING
    }

    internal sealed record BrokerSetupState(BrokerSetupResult Result, bool SavedBroker, bool BootBroker,
            BrokerSetupOperation RemoteMode);

    internal static class BrokerSetupFrame
    {
        internal const byte Version = 1;
        private const int HeaderSize = 12;
        private const int PemLimit = 2048;
        private const int BundleLimit = 64 * 1024;

        internal static byte[] EncodeCommand(BrokerSetupOperation operation) => [Version, (byte)operation];

        internal static async Task<byte[]> EncodeProfileAsync(string host, ushort port, string username, string password,
                FileResult credentialsFile, bool useCertificate, CancellationToken cancellationToken)
        {
            if (!ManualBrokerProfile.TryNormalizeHost(host, out var normalizedHost) ||
                    normalizedHost.Length is < 1 or > 253 || normalizedHost.Contains('%') || port == 0)
                throw new ArgumentException("Enter a broker hostname or IP address and a port from 1 to 65535.");
            if (credentialsFile == null)
                throw new ArgumentException(useCertificate ? "Select the device certificate ZIP bundle." : "Select the public CA certificate.");

            var ca = Array.Empty<byte>();
            var identity = Array.Empty<byte>();
            var secret = Array.Empty<byte>();
            try
            {
                await using var file = await credentialsFile.OpenReadAsync();
                if (useCertificate)
                {
                    var bundle = new byte[BundleLimit + 1];
                    try
                    {
                        var length = await file.ReadAtLeastAsync(bundle, bundle.Length, false, cancellationToken);
                        if (length > BundleLimit)
                            throw new ArgumentException("Select a device certificate ZIP up to 64 KiB.");
                        using var data = new MemoryStream(bundle, 0, length, writable: false);
                        using var archive = new ZipArchive(data, ZipArchiveMode.Read);
                        ca = await ReadPemAsync(archive, "ca.crt", cancellationToken);
                        identity = await ReadPemAsync(archive, "device.crt", cancellationToken);
                        secret = await ReadPemAsync(archive, "device.key", cancellationToken);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(bundle);
                    }
                }
                else
                {
                    ca = await ReadPemAsync(file, cancellationToken);
                    identity = Encoding.UTF8.GetBytes(username ?? string.Empty);
                    secret = Encoding.UTF8.GetBytes(password ?? string.Empty);
                    if (identity.Length is < 1 or > 255 || secret.Length is < 1 or > 255)
                        throw new ArgumentException("Enter a username and password of 1–255 UTF-8 bytes each.");
                }

                if (ca.Contains((byte)0) || identity.Contains((byte)0) || secret.Contains((byte)0))
                    throw new ArgumentException("CA and credential fields cannot contain NUL bytes.");

                byte[][] fields = [Encoding.ASCII.GetBytes(normalizedHost), ca, identity, secret];
                var toRet = new byte[HeaderSize + fields.Sum(field => field.Length + 1)];
                toRet[0] = Version;
                toRet[1] = (byte)(useCertificate ? BrokerSetupOperation.REMOTE_CERTIFICATE : BrokerSetupOperation.REMOTE_LOGIN);
                BinaryPrimitives.WriteUInt16LittleEndian(toRet.AsSpan(2), port);
                var offset = HeaderSize;
                for (int k = 0; k < fields.Length; k++)
                {
                    var field = fields[k];
                    BinaryPrimitives.WriteUInt16LittleEndian(toRet.AsSpan(4 + 2 * k), (ushort)field.Length);
                    field.CopyTo(toRet, offset);
                    offset += field.Length + 1;
                }
                return toRet;
            }
            catch (InvalidDataException)
            {
                throw new ArgumentException("Select a valid device certificate ZIP exported from Admin.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ca);
                CryptographicOperations.ZeroMemory(identity);
                CryptographicOperations.ZeroMemory(secret);
            }
        }

        private static async Task<byte[]> ReadPemAsync(ZipArchive archive, string name, CancellationToken cancellationToken)
        {
            var entries = archive.Entries.Where(entry => entry.FullName == name).ToArray();
            if (entries.Length != 1)
                throw new ArgumentException($"The device certificate ZIP must contain one {name}.");

            await using var file = entries[0].Open();
            return await ReadPemAsync(file, cancellationToken);
        }

        private static async Task<byte[]> ReadPemAsync(Stream file, CancellationToken cancellationToken)
        {
            var buffer = new byte[PemLimit + 1];
            try
            {
                var length = await file.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
                if (length is < 1 or > PemLimit)
                    throw new ArgumentException("Each PEM file must contain 1–2048 bytes.");
                return buffer[..length];
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }
        }
    }
}
