using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using TianWen.Lib.Imaging;

namespace TianWen.Lib.Tests;

/// <summary>A small frame's bytes as they cross the wire (<see cref="FrameWire"/>), with a header that says what a test has it say.</summary>
public static class FrameWireBytes
{
    public static byte[] Saying(Action<JsonObject> change)
    {
        var bytes = Frame();
        var length = HeaderLength(bytes);
        var header = JsonNode.Parse(bytes.AsSpan(FrameWire.PreambleLength, length))!.AsObject();
        change(header);
        return WithHeader(bytes, length, Encoding.UTF8.GetBytes(header.ToJsonString()));
    }

    /// <summary>The frame with <paramref name="header"/> where its header was.</summary>
    public static byte[] WithHeader(string header)
    {
        var bytes = Frame();
        return WithHeader(bytes, HeaderLength(bytes), Encoding.UTF8.GetBytes(header));
    }

    /// <summary>The frame with a preamble that says its header is <paramref name="length"/> bytes long.</summary>
    public static byte[] WithHeaderLength(int length)
    {
        var bytes = Frame();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(FrameWire.PreambleLength - sizeof(int)), length);
        return bytes;
    }

    private static int HeaderLength(byte[] bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(FrameWire.PreambleLength - sizeof(int)));

    private static byte[] WithHeader(byte[] bytes, int length, byte[] header)
    {
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(FrameWire.PreambleLength - sizeof(int)), header.Length);
        return [.. bytes.AsSpan(0, FrameWire.PreambleLength), .. header, .. bytes.AsSpan(FrameWire.PreambleLength + length)];
    }

    private static byte[] Frame()
    {
        var meta = new ImageMeta("Frame", new DateTimeOffset(2026, 9, 27, 21, 30, 0, TimeSpan.Zero), TimeSpan.FromSeconds(120), FrameType.Light,
            "Fake Camera", 3.76f, 3.76f, 1000, 1, Filter.Luminance, 1, 1, float.NaN, SensorType.Monochrome, 0, 0, RowOrder.TopDown, -10, 0.5f);
        var image = new Image([new Channel(new float[8, 8], Filter.Luminance, 0, 1, 0)], BitDepth.Int16, pedestal: 0, meta);
        var prepared = FrameWire.Prepare(image);
        var bytes = new byte[prepared.Length];
        FrameWire.Write(image, prepared, bytes);
        return bytes;
    }
}
