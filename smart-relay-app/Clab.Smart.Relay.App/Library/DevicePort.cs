using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Clab.Smart.Relay.App;

/// @brief I/O port types.
public enum DevicePortType 
{
    EMPTY       = 0x0,
    RELAY       = 'r',
    LATCH       = 'l',
    // LED         = 'e',
    CURRENT     = 'c',
    VOLTAGE     = 'v',
    PULSE       = 'p',
    DIGITAL     = 'd',
    TEMPERATURE = 't'
};

public class DevicePortStatus
{
    private uint    _latchMask;
    private uint    _relayMask;

    public DevicePortStatus()
    {
        _latchMask = 0;
        _relayMask = 0;
    }

    public IEnumerable<DeviceTags> ActiveLatch
    {
        get
        {
            for (int k = 0; k < 8 * sizeof(uint); k++)
            {
                if ((_latchMask & (1U << k)) > 0)
                    yield return DeviceTags.LATCH1 + k;
            }
        }
        set
        {
            _latchMask = 0;
            foreach (var tag in value)
            {
                _latchMask |= (1U << (tag - DeviceTags.LATCH1));
            }
        }
    }

    public IEnumerable<DeviceTags> ActiveRelay
    {
        get
        {
            for (int k = 0; k < 8 * sizeof(uint); k++)
            {
                if ((_relayMask & (1U << k)) > 0)
                    yield return DeviceTags.RELAY1 + k;
            }
        }
        set
        {
            _relayMask = 0;
            foreach (var tag in value)
            {
                _relayMask |= (1U << (tag - DeviceTags.RELAY1));
            }
        }
    }

    public bool ParseFrom(byte[] input)
    {
        if (input == null || input.Length < 2 * sizeof(uint))
            return false;

        ReadMasks(input);
        return true;
    }

    internal static DevicePortStatus FromEncodedOverride(string value)
    {
        Span<byte> bytes = stackalloc byte[2 * sizeof(uint)];
        if (value == null || !Convert.TryFromBase64String(value, bytes, out var length) || length != bytes.Length)
            return null;

        var status = new DevicePortStatus();
        status.ReadMasks(bytes);
        return status;
    }

    private void ReadMasks(ReadOnlySpan<byte> bytes)
    {
        _latchMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        _relayMask = BinaryPrimitives.ReadUInt32LittleEndian(bytes[sizeof(uint)..]);
    }

    public byte[] Serialize()
    {
        var toRet = new byte[2 * sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(toRet, _latchMask);
        BinaryPrimitives.WriteUInt32LittleEndian(toRet.AsSpan(sizeof(uint)), _relayMask);
        return toRet;
    }
}
