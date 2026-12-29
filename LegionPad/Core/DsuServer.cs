using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Threading;

namespace LegionPad.Core;

/// <summary>What one DSU slot carries this frame.</summary>
public struct DsuSlotFrame
{
    public bool Connected;
    public Vector3 Gyro;    // °/s
    public Vector3 Accel;   // g
    public ulong TimestampUs;
}

/// <summary>
/// Cemuhook DSU server, protocol version 1001 (UDP). Packet format, sign convention and
/// client bookkeeping follow Handheld Companion's DSU/DSUServer.cs; slots are motion-only
/// (Ryujinx/Cemu read buttons from the virtual DS4, motion from here).
/// </summary>
public sealed class DsuServer : IDisposable
{
    private const ushort ProtocolVersion = 1001;
    private const int Slots = 4;
    private const uint MsgVersion = 0x100000, MsgPorts = 0x100001, MsgPadData = 0x100002;
    private const double ClientTimeoutSec = 5;

    private sealed class Client
    {
        public DateTime AllPads = DateTime.MinValue;
        public readonly DateTime[] PadIds = new DateTime[Slots];
        public DateTime AnyMac = DateTime.MinValue;
    }

    private Socket? _sock;
    private Thread? _rxThread;
    private volatile bool _running;
    private readonly uint _serverId = (uint)Random.Shared.Next();
    private uint _packetCounter;
    private readonly Dictionary<IPEndPoint, Client> _clients = new();
    private readonly DsuSlotFrame[] _slots = new DsuSlotFrame[Slots];
    private readonly object _slotLock = new();

    public int Port { get; private set; }
    public string Status { get; private set; } = "Off";
    public bool Running => _running;

    public int ClientCount
    {
        get { lock (_clients) return _clients.Count; }
    }

    public bool Start(int port)
    {
        if (_running) return true;
        Port = port;
        try
        {
            _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // Windows: don't let ICMP "port unreachable" from a closed client kill ReceiveFrom
            const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);
            _sock.IOControl(SIO_UDP_CONNRESET, new byte[] { 0 }, null);
            _sock.Bind(new IPEndPoint(IPAddress.Loopback, port));
        }
        catch (SocketException ex)
        {
            Status = $"Port {port} unavailable ({ex.SocketErrorCode}) - is another DSU server running?";
            _sock?.Dispose();
            _sock = null;
            return false;
        }

        _running = true;
        _rxThread = new Thread(ReceiveLoop) { IsBackground = true, Name = "DSU rx" };
        _rxThread.Start();
        Status = $"Listening on 127.0.0.1:{port}";
        return true;
    }

    public void Stop()
    {
        _running = false;
        try { _sock?.Close(); } catch { }
        _sock = null;
        _rxThread?.Join(500);
        lock (_clients) _clients.Clear();
        Status = "Off";
    }

    public void Dispose() => Stop();

    /// <summary>Publish the latest motion for each slot (called from the input loop).</summary>
    public void SetSlots(ReadOnlySpan<DsuSlotFrame> frames)
    {
        lock (_slotLock)
            for (int i = 0; i < Slots && i < frames.Length; i++)
                _slots[i] = frames[i];
    }

    // ------------------------------------------------------------------ receive

    private void ReceiveLoop()
    {
        byte[] buf = new byte[1024];
        EndPoint from = new IPEndPoint(IPAddress.Any, 0);

        while (_running)
        {
            int n;
            try
            {
                n = _sock!.ReceiveFrom(buf, ref from);
            }
            catch (SocketException)
            {
                if (!_running) break;
                continue;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            // copy: the EndPoint passed to ReceiveFrom may be reused, and it's a dictionary key
            var src = (IPEndPoint)from;
            try { Handle(buf, n, new IPEndPoint(src.Address, src.Port)); }
            catch { /* malformed packet */ }
        }
    }

    private void Handle(byte[] msg, int len, IPEndPoint from)
    {
        if (len < 20 || msg[0] != 'D' || msg[1] != 'S' || msg[2] != 'U' || msg[3] != 'C')
            return;

        ushort version = BitConverter.ToUInt16(msg, 4);
        if (version > ProtocolVersion) return;

        int size = BitConverter.ToUInt16(msg, 6) + 16;
        if (size > len) return;

        uint crc = BitConverter.ToUInt32(msg, 8);
        byte[] check = new byte[size];
        Array.Copy(msg, check, size);
        check[8] = check[9] = check[10] = check[11] = 0;
        if (Crc32.Compute(check) != crc) return;

        uint type = BitConverter.ToUInt32(msg, 16);
        int idx = 20;

        switch (type)
        {
            case MsgVersion:
                {
                    byte[] payload = new byte[8];
                    BitConverter.TryWriteBytes(payload.AsSpan(0), MsgVersion);
                    BitConverter.TryWriteBytes(payload.AsSpan(4), ProtocolVersion);
                    Send(from, payload);
                    break;
                }

            case MsgPorts:
                {
                    int count = BitConverter.ToInt32(msg, idx);
                    idx += 4;
                    if (count < 0 || count > Slots || idx + count > size) return;

                    for (int i = 0; i < count; i++)
                    {
                        byte slot = msg[idx + i];
                        if (slot >= Slots) return;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        byte slot = msg[idx + i];
                        byte[] payload = new byte[16];
                        BitConverter.TryWriteBytes(payload.AsSpan(0), MsgPorts);
                        WriteSlotHeader(payload, 4, slot);
                        payload[15] = 0;
                        Send(from, payload);
                    }
                    break;
                }

            case MsgPadData:
                {
                    byte flags = msg[idx];
                    byte id = msg[idx + 1];
                    lock (_clients)
                    {
                        _clients.TryGetValue(from, out Client? c);
                        if (c is null) { c = new Client(); _clients[from] = c; }

                        DateTime now = DateTime.UtcNow;
                        if (flags == 0) c.AllPads = now;
                        if ((flags & 0x01) != 0 && id < Slots) c.PadIds[id] = now;
                        if ((flags & 0x02) != 0) c.AnyMac = now; // MACs are per slot; treat as "all"
                    }
                    break;
                }
        }
    }

    // ------------------------------------------------------------------ send

    /// <summary>slot, state, model, connection, mac[6], battery = 11 bytes</summary>
    private void WriteSlotHeader(byte[] b, int at, byte slot)
    {
        bool connected;
        lock (_slotLock) connected = _slots[slot].Connected;

        b[at + 0] = slot;
        b[at + 1] = connected ? (byte)2 : (byte)0;          // connected / disconnected
        b[at + 2] = 2;                                      // DS4 model
        b[at + 3] = connected ? (byte)1 : (byte)0;          // USB
        for (int i = 0; i < 6; i++) b[at + 4 + i] = connected ? (byte)(0x10 + slot) : (byte)0;
        b[at + 10] = connected ? (byte)0x05 : (byte)0;      // battery: full
    }

    /// <summary>Call at the output rate (250 Hz). Sends pad data for every connected slot to subscribed clients.</summary>
    public void Pump()
    {
        if (!_running || _sock is null) return;

        DsuSlotFrame[] frames = new DsuSlotFrame[Slots];
        lock (_slotLock) Array.Copy(_slots, frames, Slots);

        List<IPEndPoint>? targets = null;
        for (byte slot = 0; slot < Slots; slot++)
        {
            if (!frames[slot].Connected) continue;

            targets = Subscribers(slot, targets);
            if (targets.Count == 0) continue;

            byte[] p = BuildPadData(slot, in frames[slot]);
            foreach (IPEndPoint ep in targets)
                SendRaw(ep, p);
        }
    }

    private List<IPEndPoint> Subscribers(byte slot, List<IPEndPoint>? reuse)
    {
        var list = reuse ?? new List<IPEndPoint>();
        list.Clear();
        DateTime now = DateTime.UtcNow;

        lock (_clients)
        {
            List<IPEndPoint>? dead = null;
            foreach (var (ep, c) in _clients)
            {
                bool wantsSlot =
                    (now - c.AllPads).TotalSeconds < ClientTimeoutSec ||
                    (now - c.PadIds[slot]).TotalSeconds < ClientTimeoutSec ||
                    (now - c.AnyMac).TotalSeconds < ClientTimeoutSec;

                if (wantsSlot)
                {
                    list.Add(ep);
                    continue;
                }

                bool alive = (now - c.AllPads).TotalSeconds < ClientTimeoutSec || (now - c.AnyMac).TotalSeconds < ClientTimeoutSec;
                foreach (DateTime t in c.PadIds)
                    alive |= (now - t).TotalSeconds < ClientTimeoutSec;

                if (!alive) (dead ??= new()).Add(ep);
            }

            if (dead is not null)
                foreach (IPEndPoint ep in dead) _clients.Remove(ep);
        }

        return list;
    }

    private byte[] BuildPadData(byte slot, in DsuSlotFrame f)
    {
        // 16 header + 84 payload = 100 bytes, as in Handheld Companion
        byte[] p = new byte[100];
        int i = WriteHeader(p);

        BitConverter.TryWriteBytes(p.AsSpan(i), MsgPadData); i += 4;
        WriteSlotHeader(p, i, slot); i += 11;
        p[i++] = 1;                                                          // active
        BitConverter.TryWriteBytes(p.AsSpan(i), Interlocked.Increment(ref _packetCounter)); i += 4;

        // buttons / sticks / analog buttons / touch: neutral (motion-only slot)
        p[i++] = 0; p[i++] = 0;      // buttons 1, 2
        p[i++] = 0; p[i++] = 0;      // PS, touch click
        p[i++] = 128; p[i++] = 128;  // left stick (Y inverted by convention, 128 = centre)
        p[i++] = 128; p[i++] = 128;  // right stick
        i += 12;                     // analog: dpad x4, face x4, R1, L1, R2, L2
        i += 12;                     // two touch points (6 bytes each)

        BitConverter.TryWriteBytes(p.AsSpan(i), f.TimestampUs); i += 8;

        // Handheld Companion's DSU sign convention: accel all negated, gyro (x, -y, -z)
        BitConverter.TryWriteBytes(p.AsSpan(i), -f.Accel.X); i += 4;
        BitConverter.TryWriteBytes(p.AsSpan(i), -f.Accel.Y); i += 4;
        BitConverter.TryWriteBytes(p.AsSpan(i), -f.Accel.Z); i += 4;
        BitConverter.TryWriteBytes(p.AsSpan(i), f.Gyro.X); i += 4;
        BitConverter.TryWriteBytes(p.AsSpan(i), -f.Gyro.Y); i += 4;
        BitConverter.TryWriteBytes(p.AsSpan(i), -f.Gyro.Z); i += 4;

        FinishPacket(p);
        return p;
    }

    private int WriteHeader(byte[] p)
    {
        p[0] = (byte)'D'; p[1] = (byte)'S'; p[2] = (byte)'U'; p[3] = (byte)'S';
        BitConverter.TryWriteBytes(p.AsSpan(4), ProtocolVersion);
        BitConverter.TryWriteBytes(p.AsSpan(6), (ushort)(p.Length - 16));
        // 8..11 crc, filled by FinishPacket
        BitConverter.TryWriteBytes(p.AsSpan(12), _serverId);
        return 16;
    }

    private static void FinishPacket(byte[] p)
    {
        p[8] = p[9] = p[10] = p[11] = 0;
        BitConverter.TryWriteBytes(p.AsSpan(8), Crc32.Compute(p));
    }

    private void Send(IPEndPoint to, byte[] payload)
    {
        byte[] p = new byte[payload.Length + 16];
        WriteHeader(p);
        Array.Copy(payload, 0, p, 16, payload.Length);
        FinishPacket(p);
        SendRaw(to, p);
    }

    private void SendRaw(IPEndPoint to, byte[] p)
    {
        try { _sock?.SendTo(p, to); }
        catch { /* client went away */ }
    }
}

/// <summary>Standard CRC-32 (IEEE 802.3), as used by the DSU protocol.</summary>
internal static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }
}
