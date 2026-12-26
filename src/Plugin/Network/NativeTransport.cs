using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;

namespace EnhancedAutopilot.Prototype;

internal static class NativeTransport
{
    // The game reads the array before invoking the handler. Keep requests small
    // even on hostile input. 255 stop IDs need 1020 bytes plus identities/seed.
    // ArrayMaxSize = 2^n-1 also bounds all values of the encoded size field.
    internal const int MaxQueryBytes = 4095;
    // Reserve room in the peer's 16-bit byte array for the game header, plugin
    // identifier, opcode, bitfield and versioned envelope even without deflate.
    internal const int MaxStateBytes = ushort.MaxValue - 32;
    internal const byte Protocol = 1;

    internal struct Query(NativeHeader header, IWriteMessage message) : INetSerializableStruct
    {
        [NetworkSerialize(1)] public byte Version = Protocol;
        [NetworkSerialize(2)] public byte Channel = (byte)header;
        [NetworkSerialize(3)] public int Bits = message.LengthBits;
        [NetworkSerialize(4, ArrayMaxSize = MaxQueryBytes)] public byte[] Bytes = Pack(message, MaxQueryBytes);
    }

    internal struct State(NativeHeader header, IWriteMessage message) : INetSerializableStruct
    {
        [NetworkSerialize(1)] public byte Version = Protocol;
        [NetworkSerialize(2)] public byte Channel = (byte)header;
        [NetworkSerialize(3)] public int Bits = message.LengthBits;
        [NetworkSerialize(4, ArrayMaxSize = ushort.MaxValue)] public byte[] Bytes = Pack(message, MaxStateBytes);
    }

    // The plugin loader owns the service, including removal of its registrations
    // at unload. Never dispose it from a round reset or register a header twice.
    // A failed registration remains retryable through NetworkChannels.
    private sealed class Registration(IGameNetwork network)
    {
        internal readonly IGameNetwork Network = network;
        internal readonly Dictionary<NativeHeader, Delegate> Handlers = new();
        internal bool Headers;

        internal bool NeedsHandler(NativeHeader header, Delegate handler)
        {
            if (!Headers)
            {
                Network.RegisterNetworkHeaders<NativeHeader>();
                Headers = true;
            }
            if (!Handlers.TryGetValue(header, out var previous)) return true;
            if (previous != handler) throw new InvalidOperationException($"Conflicting handler for {header}.");
            return false;
        }
    }

    private static readonly ConditionalWeakTable<IGameNetwork, Registration> registrations = new();
    private static Registration? current;
    private static Registration Active => current ?? throw new InvalidOperationException("Network service is inactive.");

    internal static void Start(IGameNetwork network)
    {
        ArgumentNullException.ThrowIfNull(network);
        if (current != null && !ReferenceEquals(current.Network, network))
            throw new InvalidOperationException("Network service already active.");
        current = registrations.GetValue(network, static service => new Registration(service));
    }

    internal static void Stop() => current = null;

    private static bool IsQuery(NativeHeader header) => header is >= NativeHeader.NavigationQuery and <= NativeHeader.JournalQuery;
    private static bool IsState(NativeHeader header) => header is >= NativeHeader.NavigationState and <= NativeHeader.JournalState;

    // Unused buffer capacity is never sent. The original, possibly non-byte-
    // aligned bit count distinguishes optional fields from transport padding.
    private static byte[] Pack(IWriteMessage message, int limit)
    {
        int bits = message.LengthBits;
        if (bits <= 0 || bits > limit * 8 || message.BitPosition != bits)
            throw new InvalidDataException($"Invalid network payload length ({bits} bits).");
        var bytes = message.Buffer.AsSpan(0, (bits + 7) / 8).ToArray();
        if ((bits & 7) != 0) bytes[^1] &= (byte)((1 << (bits & 7)) - 1);
        return bytes;
    }

    private static IReadMessage? Unpack(NativeHeader header, byte version, byte channel, int bits, byte[]? bytes)
    {
        int limit = IsQuery(header) ? MaxQueryBytes : MaxStateBytes;
        if (version != Protocol || channel != (byte)header || bits <= 0 || bits > limit * 8 ||
            bytes == null || bytes.Length != (bits + 7) / 8 ||
            (bits & 7) != 0 && (bytes[^1] >> (bits & 7)) != 0) return null;
        return new ReadWriteMessage(bytes, 0, bits, false);
    }

#if CLIENT
    internal static void Listen(NativeHeader header, Action<IReadMessage> handler)
    {
        if (!IsState(header)) throw new ArgumentOutOfRangeException(nameof(header));
        var registration = Active;
        if (!registration.NeedsHandler(header, handler)) return;
        registration.Network.RegisterHandler<NativeHeader, State>(header, data =>
        {
            if (ReferenceEquals(current, registration) &&
                Unpack(header, data.Version, data.Channel, data.Bits, data.Bytes) is {} message)
                handler(message);
        });
        registration.Handlers.Add(header, handler);
    }

    internal static void Send(NativeHeader header, IWriteMessage message)
    {
        if (!IsQuery(header)) throw new ArgumentOutOfRangeException(nameof(header));
        Active.Network.Send(header, new Query(header, message));
    }
#else
    internal static void Listen(NativeHeader header, Action<IReadMessage, Client> handler)
    {
        if (!IsQuery(header)) throw new ArgumentOutOfRangeException(nameof(header));
        var registration = Active;
        if (!registration.NeedsHandler(header, handler)) return;
        registration.Network.RegisterHandler<NativeHeader, Query>(header, (data, sender) =>
        {
            if (ReferenceEquals(current, registration) && sender != null &&
                Unpack(header, data.Version, data.Channel, data.Bits, data.Bytes) is {} message)
                handler(message, sender);
        });
        registration.Handlers.Add(header, handler);
    }

    internal static void SendToClient(Client client, NativeHeader header, IWriteMessage message)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (!IsState(header)) throw new ArgumentOutOfRangeException(nameof(header));
        Active.Network.SendToClient(client, header, new State(header, message));
    }
#endif
}
