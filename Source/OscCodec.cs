using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace TotalmixOSC;

internal readonly record struct OscMessage(string Address, object Value);

internal static class OscCodec
{
    private static byte[] Pad(byte[] value)
    {
        int size = (value.Length + 3) & ~3;
        Array.Resize(ref value, size);
        return value;
    }
    private static byte[] Str(string value) => Pad(Encoding.UTF8.GetBytes(value + "\0"));
    public static byte[] Encode(string address, object value = null)
    {
        if (!address.StartsWith('/')) throw new ArgumentException("OSC address must start with '/'.");
        string tag; byte[] payload;
        switch (value)
        {
            case null: tag = ","; payload = []; break;
            case bool b: tag = b ? ",T" : ",F"; payload = []; break;
            case int i: tag = ",i"; payload = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(payload, i); break;
            case float f: tag = ",f"; payload = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(payload, BitConverter.SingleToInt32Bits(f)); break;
            case double d: tag = ",f"; payload = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(payload, BitConverter.SingleToInt32Bits((float)d)); break;
            default: tag = ",s"; payload = Str(Convert.ToString(value) ?? ""); break;
        }
        return Str(address).Concat(Str(tag)).Concat(payload).ToArray();
    }
    private static (string Text, int Next) ReadString(byte[] data, int offset)
    {
        int end = Array.IndexOf(data, (byte)0, offset);
        if (end < 0) throw new InvalidDataException("Unterminated OSC string.");
        return (Encoding.UTF8.GetString(data, offset, end - offset), (end + 4) & ~3);
    }
    public static IReadOnlyList<OscMessage> Decode(byte[] packet)
    {
        if (packet.Length >= 16 && Encoding.ASCII.GetString(packet, 0, 8) == "#bundle\0")
        {
            var all = new List<OscMessage>(); int offset = 16;
            while (offset + 4 <= packet.Length)
            {
                int size = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(offset, 4)); offset += 4;
                if (size <= 0 || offset + size > packet.Length) throw new InvalidDataException("Invalid OSC bundle size.");
                all.AddRange(Decode(packet.AsSpan(offset, size).ToArray())); offset += size;
            }
            return all;
        }
        var (address, pos) = ReadString(packet, 0);
        var (tags, next) = ReadString(packet, pos); pos = next;
        if (!tags.StartsWith(',')) throw new InvalidDataException("Missing OSC type tag.");
        var values = new List<object>();
        foreach (char tag in tags.Skip(1))
        {
            switch (tag)
            {
                case 'i': values.Add(BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(pos, 4))); pos += 4; break;
                case 'f': values.Add(BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(pos, 4)))); pos += 4; break;
                case 's': var (text, p) = ReadString(packet, pos); values.Add(text); pos = p; break;
                case 'T': values.Add(true); break;
                case 'F': values.Add(false); break;
                case 'N': case 'I': values.Add(null); break;
                default: throw new InvalidDataException($"Unsupported OSC tag {tag}.");
            }
        }
        return [new OscMessage(address, values.Count switch { 0 => null, 1 => values[0], _ => values })];
    }
}

internal sealed class OscReceiver : IDisposable
{
    private readonly UdpClient udp;
    private readonly CancellationTokenSource cancel = new();
    public event Action<OscMessage, IPEndPoint> Message;
    public event Action<string> Error;
    public OscReceiver(int port)
    {
        udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        _ = ReceiveLoop();
    }
    private async Task ReceiveLoop()
    {
        while (!cancel.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(cancel.Token);
                foreach (var message in OscCodec.Decode(result.Buffer)) Message?.Invoke(message, result.RemoteEndPoint);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { if (!cancel.IsCancellationRequested) Error?.Invoke(ex.Message); }
        }
    }
    public void Dispose() { cancel.Cancel(); udp.Dispose(); cancel.Dispose(); }
}

internal sealed class OscSender : IDisposable
{
    private readonly UdpClient udp = new();
    private readonly object sendLock = new();
    public void Send(string host, int port, string address, object value = null)
    {
        var bytes = OscCodec.Encode(address, value);
        lock (sendLock) udp.Send(bytes, bytes.Length, host, port);
    }
    public void Dispose() => udp.Dispose();
}
