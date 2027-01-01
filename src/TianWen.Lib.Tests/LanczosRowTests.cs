using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Shouldly;
using TianWen.Lib.Imaging;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// A light is laid on a stack's grid many pixels at a time, and each is what <see cref="Image.Lanczos3Value(ReadOnlySpan{float}, int, int, float, float, float)"/> gives for its place, to the bit: whichever of the ways a row
/// can go (its pixels read from neighbours, from neighbours the other way round or from here and there; a picture above zero or not; a place near the edge or beside one without data).
/// </summary>
public class LanczosRowTests
{
    /// <summary>What a picture is made of.</summary>
    public enum Kind
    {
        /// <summary>A sky far above zero with stars on it.</summary>
        AboveZero,

        /// <summary>A sky whose grain goes below zero, where the sign of a product says which side it counts on.</summary>
        RoundZero,

        /// <summary>A sky with places that have no data.</summary>
        WithHoles,

        /// <summary>One round zero with such places.</summary>
        RoundZeroWithHoles,

        /// <summary>One that is exactly zero in many places.</summary>
        WithZeros,
    }

    public static TheoryData<Kind, float, bool> EveryWay()
    {
        var data = new TheoryData<Kind, float, bool>();
        foreach (var kind in Enum.GetValues<Kind>())
        {
            foreach (var degrees in new[] { 0f, 0.03f, -0.4f, 7f, 90f, 135f, 180f, 180.2f, 269f })
            {
                data.Add(kind, degrees, true);
                data.Add(kind, degrees, false);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryWay))]
    public void EachPixelIsWhatTheKernelGivesForItsPlace(Kind kind, float degrees, bool isClamped)
    {
        var random = new Random(((int)kind * 1000) + (int)degrees);
        var clamp = isClamped ? Image.LanczosClampingThreshold : 1f;
        // The widest reaches past pixel 256, from which on the weights are looked up, and the smallest has one place whose kernel lies in it.
        foreach (var (width, height) in new[] { (700, 60), (61, 47), (6, 6), (7, 5) })
        {
            var picture = Picture(kind, width, height, random);
            var plane = MemoryMarshal.CreateReadOnlySpan(ref picture[0, 0], picture.Length);
            var back = Matrix3x2.CreateRotation(degrees * MathF.PI / 180f, new Vector2(width / 2f, height / 2f)) * Matrix3x2.CreateTranslation((6 * random.NextSingle()) - 3, degrees == 0f ? 1f : (6 * random.NextSingle()) - 3);
            if (degrees == 7f)
            {
                back = Matrix3x2.CreateScale(1.0007f) * back;
            }

            var row = new float[width + 9];
            for (var y = -3; y < height + 3; y++)
            {
                LanczosRow.Fill(plane, width, height, back, -4, y, row, clamp);
                for (var x = 0; x < row.Length; x++)
                {
                    var at = Vector2.Transform(new Vector2(x - 4, y), back);
                    var expected = at.X >= 0 && at.X < width && at.Y >= 0 && at.Y < height ? Image.Lanczos3Value(plane, width, height, at.X, at.Y, clamp) : float.NaN;
                    if (BitConverter.SingleToInt32Bits(row[x]) != BitConverter.SingleToInt32Bits(expected) && !(float.IsNaN(row[x]) && float.IsNaN(expected)))
                    {
                        row[x].ShouldBe(expected, $"{width} x {height}, row {y}, column {x - 4}, at {at}");
                        Assert.Fail($"{row[x]:R} is not {expected:R} to the bit: {width} x {height}, row {y}, column {x - 4}, at {at}");
                    }
                }
            }
        }
    }

    /// <summary>Past pixel 256 what a place lies past a whole pixel is a multiple of 1/32768, and before it a finer one: at every place on either side the weights are the kernel's own.</summary>
    [Fact]
    public void ThePlaceWhereTheWeightsBeginToBeLookedUpIsNoSeam()
    {
        var picture = Picture(Kind.AboveZero, 600, 12, new Random(2));
        var plane = MemoryMarshal.CreateReadOnlySpan(ref picture[0, 0], picture.Length);
        var row = new float[24];
        for (var i = 0; i < 2000; i++)
        {
            // The smallest steps that a place can take there, across the border at 256.
            var back = Matrix3x2.CreateTranslation(BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(245f) + (i * 137)), 0.37f);
            LanczosRow.Fill(plane, 600, 12, back, 0, 5, row, Image.LanczosClampingThreshold);
            for (var x = 0; x < row.Length; x++)
            {
                var at = Vector2.Transform(new Vector2(x, 5), back);
                BitConverter.SingleToInt32Bits(row[x]).ShouldBe(BitConverter.SingleToInt32Bits(Image.Lanczos3Value(plane, 600, 12, at.X, at.Y, Image.LanczosClampingThreshold)), $"at {at.X:R}");
            }
        }
    }

    private static float[,] Picture(Kind kind, int width, int height, Random random)
    {
        var picture = new float[height, width];
        var level = kind switch { Kind.RoundZero or Kind.RoundZeroWithHoles => 0.002f, Kind.WithZeros => 0f, _ => 0.1f };
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                picture[y, x] = kind == Kind.WithZeros && random.Next(3) == 0 ? 0f : level + (0.01f * (random.NextSingle() - 0.5f)) + (random.Next(200) == 0 ? random.NextSingle() : 0f);
            }
        }
        for (var i = 0; kind is Kind.WithHoles or Kind.RoundZeroWithHoles && i < Math.Max(1, picture.Length / 300); i++)
        {
            picture[random.Next(height), random.Next(width)] = float.NaN;
        }
        return picture;
    }
}
