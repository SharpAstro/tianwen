using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// Tests that assert exact counts from the DEBUG buffer-leak table (<c>ChannelBufferLeakTracker</c>), run with nothing else in
/// parallel: the table is the whole process's, so a pooled read on any other thread changes what they count.
/// </summary>
[CollectionDefinition("ChannelBufferLeaks", DisableParallelization = true)]
public sealed class ChannelBufferLeakCollection;
