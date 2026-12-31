using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Meitou.Simulation;
using Meitou.Simulation.Network;

namespace WorkManager;

// In a shared game the mod's simulation side only runs on the server, and everyone playing has just the interface, the one hosting too. So the
// server sends along what the interface shows. My other mods have the same file

// What goes from the server to the players. Received: it came from a server, and wasn't made in this game
sealed record Shared<T>(T Value, bool Received);

static class Coop
{
    const int AskedForMs = 4000;
    static long _askedUntil = long.MinValue;

    // Whether this game is someone else's, or the one you host: the simulation runs on a server
    public static volatile bool Joined;

    public static bool Server(World world) => world.Settings.Server is not null;

    // The server can't see if a window is open, so the players' windows keep asking while they are
    public static void Ask(World world)
    {
        if (Server(world)) _askedUntil = Environment.TickCount64 + AskedForMs;
    }

    public static bool Asked => Environment.TickCount64 < _askedUntil;

    // How often an open window asks for news. In your own game only while it's paused, since the simulation's own turns don't come then
    public static bool Due(bool paused, long asked, int everyMs) => (paused || Joined) && Environment.TickCount64 - asked > (Joined ? Math.Max(1000, everyMs) : everyMs);
}

static class Coop<T> where T : notnull
{
    static Shared<T>? _sent, _applied;

    // The same object for as long as nothing changed, so it's only packed once
    public static object Send(T now)
    {
        if (_sent is null || !EqualityComparer<T>.Default.Equals(_sent.Value, now)) _sent = new Shared<T>(now, false);
        return _sent;
    }

    // Every frame: what the server sent takes the place of what the simulation would have filled in here
    public static void Receive(WorldSnapshot snapshot, Action<T> apply)
    {
        var got = snapshot.Extra<Shared<T>>();
        if (got is { Received: false }) Coop.Joined = false;
        if (got is not { Received: true }) return;
        Coop.Joined = true;
        if (ReferenceEquals(got, _applied)) return;
        _applied = got;
        apply(got.Value);
    }
}

sealed class SharedCodec<T> : ISnapshotExtraCodec<Shared<T>> where T : notnull
{
    const int Most = 8 << 20;   // more than this isn't ours

    static readonly JsonSerializerOptions Options = new() { IncludeFields = true, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    Shared<T>? _packed;
    byte[] _bytes = [];

    public void Write(BinaryWriter writer, Shared<T> shared)
    {
        if (!ReferenceEquals(shared, _packed))
        {
            var packed = new MemoryStream();
            using (var small = new DeflateStream(packed, CompressionLevel.Fastest, leaveOpen: true)) JsonSerializer.Serialize(small, shared.Value, Options);
            (_bytes, _packed) = (packed.ToArray(), shared);
        }
        writer.Write(_bytes.Length);
        writer.Write(_bytes);
    }

    public Shared<T> Read(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length is < 0 or > Most) throw new InvalidDataException("Something broken from the server.");
        using var small = new DeflateStream(new MemoryStream(reader.ReadBytes(length)), CompressionMode.Decompress);
        return new Shared<T>(JsonSerializer.Deserialize<T>(small, Options) ?? throw new InvalidDataException("Something empty from the server."), true);
    }
}
