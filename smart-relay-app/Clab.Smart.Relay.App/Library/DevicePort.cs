using System;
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
        if (input.Length < 2 * sizeof(UInt32))
            return false;

        var buffer = new byte[sizeof(uint)];

        Array.Copy(input, 0, buffer, 0, sizeof(uint));
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));

        _latchMask = BitConverter.ToUInt32(buffer);

        Array.Copy(input, sizeof(uint), buffer, 0, sizeof(uint));
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));
        
        
        _relayMask = BitConverter.ToUInt32(buffer);

        return true;
    }

    public byte[] Serialize()
    {
        var toRet = new byte[2 * sizeof(uint)];

        var buffer = BitConverter.GetBytes(_latchMask);
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));

        Array.Copy(buffer, 0, toRet, 0, sizeof(uint));

        buffer = BitConverter.GetBytes(_relayMask);
        if (!BitConverter.IsLittleEndian)
            Array.Reverse(buffer, 0, sizeof(uint));

        Array.Copy(buffer, 0, toRet, sizeof(uint), sizeof(uint));


        return toRet;
    }
}