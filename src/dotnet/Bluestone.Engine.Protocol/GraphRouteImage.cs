using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Bluestone.Engine.Protocol;

/// <summary>Route specs submitted with one audio graph. Each frame has the normal control-channel bounds.</summary>
public static class GraphRouteImage
{
    public static void Write(Stream stream, IEnumerable<SetRoute> routes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(routes);
        var buffer = new byte[EngineLimits.MaxFrameBytes + sizeof(int)];
        foreach (var route in routes)
        {
            var length = EngineChannel.Encode(route, buffer.AsSpan(sizeof(int)));
            BinaryPrimitives.WriteInt32LittleEndian(buffer, length);
            stream.Write(buffer.AsSpan(0, length + sizeof(int)));
        }
    }

    public static ImmutableArray<SetRoute> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var buffer = new byte[EngineLimits.MaxFrameBytes];
        Span<byte> header = stackalloc byte[sizeof(int)];
        var routes = ImmutableArray.CreateBuilder<SetRoute>();
        var handles = new HashSet<int>();
        while (stream.Position < stream.Length)
        {
            stream.ReadExactly(header);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 2 or > EngineLimits.MaxFrameBytes)
            {
                throw new InvalidDataException("Invalid graph route frame length.");
            }

            var frame = buffer.AsSpan(0, length);
            stream.ReadExactly(frame);
            if (EngineChannel.Decode(frame) is not SetRoute route || route.Source is null && route.Instrument is null
                || !handles.Add(route.Route))
            {
                throw new InvalidDataException("Expected a unique graph-owned live route.");
            }

            routes.Add(route);
        }

        return routes.ToImmutable();
    }
}
