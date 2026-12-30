using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Shouldly;
using TianWen.AI.Imaging.RcAstro;
using TianWen.Lib.Imaging;
using TianWen.Lib.Imaging.Enhancement;
using TianWen.Lib.Imaging.Stacking;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// An enhance hands a picture of gigabytes from step to step, and what runs a step, a program of its own among them, wants several times the picture for itself. So what a step is done with is let go, and what the
/// program no longer uses goes back to the system before another program starts (<see cref="ManagedHeap"/>).
/// </summary>
[Collection("Allocations")]
public class EnhanceMemoryTests(ITestOutputHelper output)
{
    /// <summary>
    /// Serves every role with a copy of what it is handed, and answers as a program does that was started and waited for: whoever waits runs on inside of the answer. At each call it counts which of the pictures that it was
    /// handed before are still held by somebody, <paramref name="source"/> aside, which is the caller's.
    /// </summary>
    private sealed class Counting(Image source) : IStarRemover, IDenoiseEnhancer, IGradientCorrector, IImageDeblurrer, IDisposable
    {
        [ThreadStatic]
        private static bool _isAnswering;

        private readonly List<WeakReference> _handed = [];
        private readonly AutoResetEvent _answerLeft = new(false);

        public List<int> StillHeld { get; } = [];

        /// <summary>Whether a call came from inside of the answer to the one before it, where all that waited for that answer is still on the stack.</summary>
        public bool CalledFromInside { get; private set; }

        public string Name => "Test/Counting";

        public void Dispose() => _answerLeft.Dispose();

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            CalledFromInside |= _isAnswering;
            // The thread that gave the last answer may still be on its way out, with what it was answering for on its stack: it says when it has left.
            if (StillHeld.Count > 0 && !_isAnswering)
            {
                _answerLeft.WaitOne(TimeSpan.FromSeconds(10)).ShouldBeTrue("the last answer is still being given");
            }
            StillHeld.Add(Held());
            var (copy, answer) = (Copy(input), new TaskCompletionSource<Image>());
            ThreadPool.QueueUserWorkItem(_ =>
            {
                _isAnswering = true;
                answer.SetResult(copy);
                _isAnswering = false;
                _answerLeft.Set();
            });
            return answer.Task;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int Held()
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            return _handed.Count(static plane => plane.IsAlive);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private Image Copy(Image input)
        {
            if (input.GetChannelArray(0) != source.GetChannelArray(0))
            {
                _handed.Add(new WeakReference(input.GetChannelArray(0)));
            }
            var planes = new float[input.ChannelCount][,];
            for (var c = 0; c < planes.Length; c++)
            {
                planes[c] = new float[input.Height, input.Width];
                input.GetChannelSpan(c).CopyTo(MemoryMarshal.CreateSpan(ref planes[c][0, 0], planes[c].Length));
            }
            return new Image(planes, input.BitDepth, input.MaxValue, input.MinValue, input.Pedestal, input.ImageMeta);
        }
    }

    /// <summary>
    /// What one step makes the next one reads, and after that nobody. Yet each lay in memory until the last step, for a local that lives across an await is kept until its method ends, and a step that was begun from inside
    /// of the last one's answer found all of that one's pictures still in use.
    /// </summary>
    [Fact]
    public async Task AStepLetsGoOfThePicturesThatItRead()
    {
        var source = Sky(96, 80);
        using var enhancer = new Counting(source);
        var pipeline = new SharpenPipeline(starRemover: enhancer, denoiser: enhancer, gradientCorrector: enhancer, deblurrer: enhancer);
        var program = pipeline.CanonicalProgram(source, EnhanceOptions.Default);

        var result = await pipeline.ProcessAsync(new SharpenRequest(source, program.ToSteps(), SharpenIntermediates.None), EnhanceOptions.Default, cancellationToken: TestContext.Current.CancellationToken);

        result.Final.ShouldNotBeNull();
        output.WriteLine("held at each call, of the pictures handed over before it: " + string.Join(", ", enhancer.StillHeld));
        enhancer.StillHeld.Count.ShouldBeGreaterThanOrEqualTo(4, "deblur, gradient, star remover, denoiser");
        enhancer.CalledFromInside.ShouldBeFalse();
        enhancer.StillHeld.ShouldAllBe(static held => held == 0);
    }

    /// <summary>Is handed the stacks as they are combined, counts at its call which of them are still held by somebody, and ends the enhance there.</summary>
    private sealed class LookingForStacks : IDenoiseEnhancer
    {
        public const string Says = "that is all this test wants to know";

        private readonly List<WeakReference> _planes = [];

        public int Stacks { get; private set; }

        public int? StillHeld { get; private set; }

        public string Name => "Test/LookingForStacks";

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Take(IntegrationResult stack)
        {
            Stacks++;
            _planes.Add(new WeakReference(stack.Master.GetChannelArray(0)));
            if (stack.StandardError is { } error)
            {
                _planes.Add(new WeakReference(error.GetChannelArray(0)));
            }
        }

        public Task<Image> EnhanceAsync(Image input, CancellationToken cancellationToken = default)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            StillHeld = _planes.Count(static plane => plane.IsAlive);
            return Task.FromException<Image>(new InvalidOperationException(Says));
        }
    }

    /// <summary>
    /// The stacks of a mosaic's panels are together larger than the mosaic, and once they are joined nobody needs them: 8.6 GB of a mosaic of 22 nights lay beside its enhance. A stack as it was combined, the joined
    /// picture's or an ordinary one's, is not needed either once it is on the scale that it is written in. That the enhance failed is in the stack's result.
    /// </summary>
    [Theory(Timeout = 120_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheStacksAreLetGoBeforeTheirPictureIsEnhanced(bool mosaic)
    {
        var ct = TestContext.Current.CancellationToken;
        using var workspace = new TempStackingWorkspace();
        var sky = await MosaicStackTests.DrawnSky.OfAsync(SensorType.Monochrome, ct);
        (double X, double Y)[] at = mosaic ? [(0, 0), (0.6, 0.02), (0.03, 0.6), (0.62, 0.61)] : [(0, 0)];
        foreach (var each in at)
        {
            // A group of fewer than four lights is not stacked at all.
            sky.Take(workspace.LightsDir, "Vela", each, count: mosaic ? 2 : 4);
        }
        var looking = new LookingForStacks();

        GroupResult? result = null;
        var options = new StackingOptions(workspace.RootDir, workspace.OutputDir, RenderOutputs: MasterRenderOutputs.None) { Mosaic = mosaic, Enhance = true, ForcedStrategy = IntegrationStrategyKind.InRamAllFrames };
        var pipeline = new StackingPipeline(options, new XunitLogger(output), sky.Catalogue, sharpenPipeline: new SharpenPipeline(denoiser: looking)) { StackCombined = looking.Take };
        await foreach (var each in pipeline.RunAsync(ct))
        {
            result = each;
        }

        result.ShouldNotBeNull().NotEnhanced.ShouldHaveSingleItem().Why.ShouldBe(LookingForStacks.Says);
        // The panels and what they are joined into, or the one stack.
        looking.Stacks.ShouldBe(mosaic ? at.Length + 1 : 1);
        looking.StillHeld.ShouldBe(0);
    }

    /// <summary>.NET keeps the room of what it collected for the program's next pictures, and an ordinary forced collection changes nothing of that.</summary>
    [Fact]
    public void WhatIsNoLongerUsedGoesBackToTheSystem()
    {
        const int Megabytes = 128;
        Array2DPool<float>.Return(Array2DPool<float>.Rent(64, 64));
        Array2DPool<float>.TotalPooled.ShouldBeGreaterThan(0);
        var before = HeldWithAPictureOf(Megabytes);

        ManagedHeap.GiveBack();

        Array2DPool<float>.TotalPooled.ShouldBe(0, "the pictures that are kept for the next ones go too");
        var after = Held();
        output.WriteLine($"{before >> 20} MB with it, {after >> 20} after");
        (before - after).ShouldBeGreaterThanOrEqualTo((Megabytes * 9L / 10) << 20);
        // Whoever asks next how much is free (MemoryBudget) reads what the last collection found when it began, and is told of what was given back.
        GC.GetGCMemoryInfo(GCKind.Any).Index.ShouldBeGreaterThan(GC.GetGCMemoryInfo(GCKind.FullBlocking).Index);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static long HeldWithAPictureOf(int megabytes)
        {
            var picture = new float[megabytes, 1 << 18];
            MemoryMarshal.CreateSpan(ref picture[0, 0], picture.Length).Fill(1f);
            var held = Held();
            GC.KeepAlive(picture);
            return held;
        }

        // What the system counts, for .NET's own count leaves out the room that it keeps for the next pictures: by that one, any collection gives everything back. Windows may take a program's pages out of the working
        // set at any time, so there it is what was promised to the program, and elsewhere what lies in memory.
        static long Held()
        {
            using var process = Process.GetCurrentProcess();
            return OperatingSystem.IsWindows() ? process.PrivateMemorySize64 : process.WorkingSet64;
        }
    }

    /// <summary>RC-Astro is started once a step, and once a photo where a stack takes the stars out of each: it gets the memory where there is much to give, and the program does not stand still for little.</summary>
    [Fact]
    public async Task BeforeAnotherProgramStartsItGetsWhatIsNoLongerUsedWhereThatIsMuch()
    {
        var ct = TestContext.Current.CancellationToken;
        var missing = Path.Combine(TempFolders.Root, "no-such-folder", "rc-astro");
        var cli = new RcAstroCli(missing, static (_, _) => throw new InvalidOperationException("nobody asks for a licence here"));

        // It is not there, so its start is the last thing that happens, and what was made until then has been given back.
        MakeMuch();
        await Should.ThrowAsync<Win32Exception>(() => cli.RunAsync("sxt", "in.fits", "out.fits", [], cancellationToken: ct));
        ManagedHeap.GiveBackForAnother().ShouldBeFalse("just given back");

        MakeMuch();
        ManagedHeap.GiveBackForAnother().ShouldBeTrue();

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void MakeMuch()
        {
            for (var made = 0L; made <= ManagedHeap.Worthwhile; made += 1 << 28)
            {
                GC.KeepAlive(GC.AllocateUninitializedArray<byte>(1 << 28));
            }
        }
    }

    /// <summary>What RC-Astro said on the two computers where it got too little, and a failure of another kind, which stays as it is.</summary>
    [Theory]
    [InlineData("a-in.fits: OpenCV(4.12.0) alloc.cpp:73: error: (-4:Insufficient memory) Failed to allocate 1857257232 bytes in function 'cv::OutOfMemoryError'", true)]
    [InlineData("a-in.fits: ml-onnx.cpp:1760 - ONNX inference failed: Non-zero status code returned while running Mul node. Status Message: bad allocation", true)]
    [InlineData("a-in.fits: ONNX inference failed: std::bad_alloc", true)]
    [InlineData("a-in.fits: cannot open the file", false)]
    public void TooLittleMemoryForTheProgramIsSaidInPlainWords(string itSays, bool isShortOfMemory)
    {
        var words = RcAstroCli.FailureOf("sxt", 1, itSays);

        output.WriteLine(words);
        words.ShouldStartWith("RC-Astro 'sxt' failed (exit 1): ");
        words.ShouldEndWith(itSays);
        words.Contains("Close other programs").ShouldBe(isShortOfMemory);
    }

    private static Image Sky(int width, int height)
    {
        var random = new Random(3);
        var planes = new float[3][,];
        for (var c = 0; c < 3; c++)
        {
            planes[c] = new float[height, width];
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    planes[c][y, x] = 0.1f + (0.02f * random.NextSingle()) + (x % 24 == 12 && y % 20 == 10 ? 0.7f : 0f);
                }
            }
        }
        return new Image(planes, BitDepth.Float32, 1f, 0f, 0f, new ImageMeta { SensorType = SensorType.Color });
    }
}
