using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Shouldly;
using TianWen.Lib.Imaging.Dataset;
using Xunit;

namespace TianWen.Lib.Tests;

/// <summary>
/// The readers beside <see cref="TeacherCache"/> for what a trainer keeps with a cache: each slot's noise plane
/// (<c>sigma.f16</c>), the cache's own loss masks (<c>keep.u8</c>), masks packed apart (<c>*.keep.u8</c> with its sidecar)
/// and a teacher's outputs (<c>teacher.f16</c> with <c>teacher.json</c>), on a two-cell cache written here in the trainer's
/// layouts. Every value encodes where it sits, so a read from the wrong offset shows.
/// </summary>
public sealed class TeacherCacheReadersTests : IDisposable
{
    private const int Tile = TeacherCache.Tile;
    private const int Cells = 2;
    private const int Slots = 11;
    private const int Draws = 2;
    private const int Channels = 3;

    private readonly TempFolders _temp = new();

    public void Dispose() => _temp.Dispose();

    private static void WriteHalves(string path, int blocks, int perBlock, Func<int, float> valueOfBlock)
    {
        var data = new Half[blocks * perBlock];
        for (var b = 0; b < blocks; b++)
        {
            data.AsSpan(b * perBlock, perBlock).Fill((Half)valueOfBlock(b));
        }
        File.WriteAllBytes(path, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
    }

    private (string Folder, byte[] Meta) WriteCache(bool sigmaRightSize = true)
    {
        var folder = _temp.Create("cache").FullName;
        var meta = Encoding.UTF8.GetBytes(
            """{"cells": 2, "slots": 11, "injected": true, "draws": 2, "channels": 3, "train_cells": 2, "has_halves": [false, true], "sigma_planes": 4, "keep_planes": 4, "keep_draws": 2, "keys": [["s|cam", 10, 20], ["s|cam", 266, 20]]}""");
        File.WriteAllBytes(Path.Combine(folder, "meta.json"), meta);
        // A cell's slot holds cell * 100 + slot; its plane cell * 100 + slot + 0.5.
        WriteHalves(Path.Combine(folder, "tiles.f16"), Cells * Slots, Channels * Tile * Tile, b => b / Slots * 100 + b % Slots);
        WriteHalves(Path.Combine(folder, TeacherCache.SigmaFileName), sigmaRightSize ? Cells * Slots : Cells * Slots - 1, Tile * Tile, b => b / Slots * 100 + b % Slots + 0.5f);
        var keep = new byte[Cells * Draws * Tile * Tile];
        for (var b = 0; b < Cells * Draws; b++)
        {
            keep.AsSpan(b * Tile * Tile, Tile * Tile).Fill((byte)(b % 2));
        }
        File.WriteAllBytes(Path.Combine(folder, TeacherCache.KeepFileName), keep);
        return (folder, meta);
    }

    [Fact]
    public void TheCachesOwnPlanesAndMasksAreReadByCellAndSlot()
    {
        var (folder, meta) = WriteCache();

        using var cache = TeacherCache.Open(folder);

        cache.Injected.ShouldBeTrue();
        cache.HalvesAt.ShouldBe([false, true]);
        cache.MetaSha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(meta)));
        cache.HasSigma.ShouldBeTrue();
        cache.KeepDraws.ShouldBe(Draws);
        cache.ReadSlot(1, 9)[0].ShouldBe((Half)109);
        var plane = cache.ReadSigma(1, 3).ShouldNotBeNull();
        plane.Length.ShouldBe(Tile * Tile);
        plane[0].ShouldBe((Half)103.5f);
        plane[^1].ShouldBe((Half)103.5f);
        cache.ReadSigma(0, 10).ShouldNotBeNull()[7].ShouldBe((Half)10.5f);
        var mask = cache.ReadKeep(1, 1).ShouldNotBeNull();
        mask.Length.ShouldBe(Tile * Tile);
        mask.ShouldAllBe(v => v == 1);
        cache.ReadKeep(1, 0).ShouldNotBeNull().ShouldAllBe(v => v == 0);
        cache.ReadKeep(0, Draws).ShouldBeNull("a draw past the masks' has none");
    }

    [Fact]
    public void APlaneFileOfTheWrongSizeIsNotRead()
    {
        var (folder, _) = WriteCache(sigmaRightSize: false);

        using var cache = TeacherCache.Open(folder);

        cache.HasSigma.ShouldBeFalse();
        cache.ReadSigma(0, 0).ShouldBeNull();
    }

    [Fact]
    public void AnOpenCacheDoesNotBlockAWriterAndAWriterDoesNotBlockIt()
    {
        var (folder, _) = WriteCache();
        var tiles = Path.Combine(folder, "tiles.f16");

        using (new FileStream(tiles, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var cache = TeacherCache.Open(folder))
        {
            cache.ReadSlot(0, 1)[0].ShouldBe((Half)1);
            using var writer = new FileStream(tiles, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            writer.CanWrite.ShouldBeTrue();
        }
    }

    [Fact]
    public void MasksPackedApartAreReadWhenTheirSidecarNamesThisCache()
    {
        var (folder, _) = WriteCache();
        using var cache = TeacherCache.Open(folder);
        var path = Path.Combine(_temp.Create("keep").FullName, "teach-nostars" + PackedKeepMasks.Extension);
        var bytes = new byte[Cells * 1 * Tile * Tile];
        bytes.AsSpan(Tile * Tile).Fill(1);
        File.WriteAllBytes(path, bytes);
        File.WriteAllText(path + ".json", $$"""{ "cells": 2, "draws": 1, "keys_sha256": "{{cache.KeysSha256}}", "cache": "cache-teach" }""");

        using var masks = PackedKeepMasks.Open(path);

        masks.Cells.ShouldBe(Cells);
        masks.Draws.ShouldBe(1);
        masks.Cache.ShouldBe("cache-teach");
        masks.IsFor(cache).ShouldBeTrue();
        masks.Read(0, 0).ShouldAllBe(v => v == 0);
        masks.Read(1, 0).ShouldAllBe(v => v == 1);
    }

    [Fact]
    public void MasksPackedForAnotherCacheAreNotForThisOne()
    {
        var (folder, _) = WriteCache();
        using var cache = TeacherCache.Open(folder);
        var path = Path.Combine(_temp.Create("keep").FullName, "other" + PackedKeepMasks.Extension);
        File.WriteAllBytes(path, new byte[Cells * Tile * Tile]);
        File.WriteAllText(path + ".json", """{ "cells": 2, "draws": 1, "keys_sha256": "0000" }""");

        using var masks = PackedKeepMasks.Open(path);

        masks.IsFor(cache).ShouldBeFalse();
    }

    [Fact]
    public void AMaskFileWhoseSizeDisagreesWithItsSidecarIsRefused()
    {
        var path = Path.Combine(_temp.Create("keep").FullName, "short" + PackedKeepMasks.Extension);
        File.WriteAllBytes(path, new byte[Tile * Tile]);
        File.WriteAllText(path + ".json", """{ "cells": 2, "draws": 1, "keys_sha256": "0000" }""");

        Should.Throw<InvalidDataException>(() => PackedKeepMasks.Open(path));
    }

    [Fact]
    public void ATeachersOutputsAreReadByCellAndDrawWhenMadeOverThisCache()
    {
        var (folder, meta) = WriteCache();
        using var cache = TeacherCache.Open(folder);
        var teacherFolder = _temp.Create("teacher").FullName;
        // Draw j of cell c holds c * 10 + j.
        WriteHalves(Path.Combine(teacherFolder, TeacherOutputs.FileName), Cells * Draws, Channels * Tile * Tile, b => b / Draws * 10 + b % Draws);
        File.WriteAllText(Path.Combine(teacherFolder, TeacherOutputs.InfoFileName),
            $$"""{"cells": 2, "draws": 2, "members": ["r2i_s0.pt", "r2i_s1.pt"], "views": 8, "cache": "x", "cache_meta_sha256": "{{Convert.ToHexStringLower(SHA256.HashData(meta))}}"}""");

        using var teacher = TeacherOutputs.Open(teacherFolder);

        teacher.Channels.ShouldBe(Channels);
        teacher.Members.ShouldBe(["r2i_s0.pt", "r2i_s1.pt"]);
        teacher.Views.ShouldBe(8);
        teacher.IsFor(cache).ShouldBeTrue();
        var output = teacher.Read(1, 1);
        output.Length.ShouldBe(Channels * Tile * Tile);
        output.Distinct().ShouldBe([(Half)11]);
    }

    /// <summary>The black point's rule a cache's tiles were stretched by, from its <c>meta.json</c>: both settings, one, or none,
    /// and whether it was measured over the well-covered area. A value that is no depth or no quantile is not a rule.</summary>
    [Theory]
    [InlineData("""{"cells": 2, "stretch_black_point_sigma": 10.5, "stretch_black_point_quantile": 0.001, "stretch_well_covered": true}""", 10.5, 0.001, true)]
    [InlineData("""{"cells": 2, "stretch_black_point_sigma": 10.5, "stretch_black_point_quantile": 0.001}""", 10.5, 0.001, false)]
    [InlineData("""{"cells": 2, "stretch_black_point_sigma": 40, "stretch_well_covered": false}""", 40.0, null, false)]
    [InlineData("""{"cells": 2, "stretch_black_point_quantile": 1e-05}""", null, 1e-5, false)]
    [InlineData("""{"cells": 2}""", null, null, false)]
    [InlineData("""{"stretch_black_point_sigma": null, "stretch_black_point_quantile": "0.001", "stretch_well_covered": 1}""", null, null, false)]
    [InlineData("""{"stretch_black_point_sigma": 0, "stretch_black_point_quantile": 0.5}""", null, null, false)]
    [InlineData("""{"stretch_black_point_sigma": -3, "stretch_black_point_quantile": 0}""", null, null, false)]
    [InlineData("""[10.5, 0.001]""", null, null, false)]
    public void ACachesBlackPointRuleIsReadFromItsMeta(string meta, double? depth, double? quantile, bool wellCovered)
        => CacheBlackPoint.Read(Encoding.UTF8.GetBytes(meta)).ShouldBe(new CacheBlackPoint(depth, quantile, wellCovered));
}
