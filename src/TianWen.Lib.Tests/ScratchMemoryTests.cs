using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// <see cref="ScratchMemory"/> (#2895): a large block is the system's own memory, off the collector's heap and gone when it is disposed; a small
/// one is an array of the shared pool; and a caller cannot tell the two apart.
/// </summary>
public class ScratchMemoryTests
{
    private const int Small = 100;
    // 4 MB of floats.
    private const int Large = 1 << 20;

    [Theory]
    [InlineData(Small)]
    [InlineData(Large)]
    public void ABlockIsAsLongAsAskedAndIsOneThroughItsSpanAndItsMemory(int length)
    {
        using var block = ScratchMemory.Rent<float>(length);
        block.AsSpan().Length.ShouldBe(length);
        block.AsMemory().Length.ShouldBe(length);

        // Written on other threads through the memory, as a transform's bands write it, and read here through the span.
        var memory = block.AsMemory();
        Parallel.For(0, 4, part =>
        {
            var values = memory.Span;
            for (var i = part * length / 4; i < (part + 1) * length / 4; i++)
            {
                values[i] = i;
            }
        });

        var span = block.AsSpan();
        var wrong = 0;
        for (var i = 0; i < span.Length; i++)
        {
            wrong += span[i] == i ? 0 : 1;
        }
        wrong.ShouldBe(0);
    }

    [Fact]
    public void ABlockIsTheSystemsFromAMegabyteOn()
    {
        const int floats = ScratchMemory.SystemFrom / sizeof(float);
        using var below = ScratchMemory.Rent<float>(floats - 1);
        using var from = ScratchMemory.Rent<float>(floats);

        below.IsTheSystems.ShouldBeFalse();
        from.IsTheSystems.ShouldBeTrue();
    }

    [Fact]
    public void ALargeBlockIsNotOnTheCollectorsHeap()
    {
        var least = AllocationReadings.Least(static () =>
        {
            using var block = ScratchMemory.Rent<double>(Large);
            return block.AsSpan().Length;
        }, out var length, out _);

        length.ShouldBe(Large);
        least.ShouldBeLessThan(200, "bytes for 8 MB: the object that holds the block");
    }

    [Theory]
    [InlineData(Small)]
    [InlineData(Large)]
    public void ADisposedBlockIsNotReadAndIsDisposedOnce(int length)
    {
        var block = ScratchMemory.Rent<float>(length);
        ((IDisposable)block).Dispose();
        ((IDisposable)block).Dispose();

        Should.Throw<ObjectDisposedException>(() => block.AsSpan().Length);
        // A second array out of the pool is another one: disposing twice did not put the first there twice.
        using var one = ScratchMemory.Rent<float>(length);
        using var other = ScratchMemory.Rent<float>(length);
        one.AsSpan().Fill(1);
        other.AsSpan().Fill(2);
        one.AsSpan().ToArray().Count(static value => value != 1).ShouldBe(0);
    }
}
