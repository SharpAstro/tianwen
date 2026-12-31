using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using TianWen.Lib.Astrometry.Catalogs;

namespace TianWen.Lib.Tests;

/// <summary>
/// Minimal fake DB for testing overlay logic without loading the full catalog, and for the photometry of a field a test lays out itself.
/// </summary>
/// <remarks>
/// Written by hand and not a substitute where the code under test asks it often: a substitute keeps every call it gets, with its arguments,
/// for as long as anything refers to it. A folder of lights graded against one left about 245 MB of such calls behind (#2895).
/// </remarks>
internal sealed class FakeCelestialObjectDB : ICelestialObjectDB
{
    private readonly Dictionary<CatalogIndex, CelestialObject> _objects = new Dictionary<CatalogIndex, CelestialObject>();
    private readonly Dictionary<CatalogIndex, IReadOnlySet<CatalogIndex>> _crossIndices = new Dictionary<CatalogIndex, IReadOnlySet<CatalogIndex>>();
    private readonly Dictionary<CatalogIndex, CelestialObjectShape> _shapes = new Dictionary<CatalogIndex, CelestialObjectShape>();
    private readonly Dictionary<CatalogIndex, Tycho2StarLite> _tycho2 = new Dictionary<CatalogIndex, Tycho2StarLite>();
    private readonly FakeGrid _grid;

    public FakeCelestialObjectDB()
    {
        _grid = new FakeGrid();
    }

    public FakeCelestialObjectDB(CelestialObject obj, IReadOnlySet<CatalogIndex>? crossIndices = null,
        CelestialObjectShape? shape = null, double gridRA = 0, double gridDec = 0)
    {
        _grid = new FakeGrid();
        AddObject(obj, crossIndices, shape, gridRA, gridDec);
    }

    public void AddObject(CelestialObject obj, IReadOnlySet<CatalogIndex>? crossIndices = null,
        CelestialObjectShape? shape = null, double gridRA = 0, double gridDec = 0)
    {
        _objects[obj.Index] = obj;
        if (crossIndices is not null)
        {
            _crossIndices[obj.Index] = crossIndices;
        }
        if (shape is { } s)
        {
            _shapes[obj.Index] = s;
        }
        _grid.Add(obj.Index, gridRA, gridDec);
    }

    public IReadOnlySet<CatalogIndex> AllObjectIndices => new HashSet<CatalogIndex>(_objects.Keys);
    public IReadOnlySet<Catalog> Catalogs => new HashSet<Catalog>();
    public IReadOnlyCollection<string> CommonNames => Array.Empty<string>();
    public IRaDecIndex CoordinateGrid => _grid;
    public IRaDecIndex DeepSkyCoordinateGrid => _grid;

    public Task InitDBAsync(
        bool waitForTycho2BulkLoad = false,
        CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task EnsureTycho2DataLoadedAsync(CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>Whether the catalogue has loaded: true, but for a test of what is asked of one before that.</summary>
    public bool IsInitialized { get; set; } = true;

    public int LastInitProcessed => 0;
    public int LastInitFailed => 0;

    public bool TryGetCrossIndices(CatalogIndex catalogIndex, out IReadOnlySet<CatalogIndex> crossIndices)
    {
        var found = _crossIndices.TryGetValue(catalogIndex, out var known);
        crossIndices = known ?? new HashSet<CatalogIndex>();
        return found;
    }

    public bool TryGetShape(CatalogIndex index, out CelestialObjectShape shape)
    {
        return _shapes.TryGetValue(index, out shape);
    }

    public int HipStarCount => 0;

    public bool TryLookupHIP(int hipNumber, out double ra, out double dec, out float vMag, out float bv)
    {
        ra = 0;
        dec = 0;
        vMag = float.NaN;
        bv = float.NaN;
        return false;
    }

    public int Tycho2StarCount => 0;

    /// <summary>What Tycho-2 holds of a star that was added, its proper motion with it; without this it is none of Tycho-2's.</summary>
    public void SetTycho2Star(CatalogIndex index, Tycho2StarLite star) => _tycho2[index] = star;

    public bool TryGetTycho2Star(CatalogIndex index, out Tycho2StarLite star) => _tycho2.TryGetValue(index, out star);

    public int CopyTycho2Stars(Span<Tycho2StarLite> destination, int startIndex = 0) => 0;

    /// <summary>How often an object was looked up by its index.</summary>
    public int LookUps => Volatile.Read(ref _lookUps);
    private int _lookUps;

    public bool TryLookupByIndex(CatalogIndex index, out CelestialObject celestialObject)
    {
        Interlocked.Increment(ref _lookUps);
        return _objects.TryGetValue(index, out celestialObject);
    }

    public bool TryResolveCommonName(string name, out IReadOnlyList<CatalogIndex> matches)
    {
        matches = Array.Empty<CatalogIndex>();
        return false;
    }

    private sealed class FakeGrid : IRaDecIndex
    {
        private readonly List<(CatalogIndex Index, double RA, double Dec)> _entries = new List<(CatalogIndex, double, double)>();

        public FakeGrid() { }

        public void Add(CatalogIndex index, double ra, double dec)
        {
            _entries.Add((index, ra, dec));
        }

        public IReadOnlyCollection<CatalogIndex> this[double raHours, double decDeg]
        {
            get
            {
                var result = new List<CatalogIndex>();
                foreach (var (idx, ra, dec) in _entries)
                {
                    if (Math.Abs(Math.Floor(raHours * 15.0) / 15.0 - Math.Floor(ra * 15.0) / 15.0) < 0.1 &&
                        Math.Abs(Math.Floor(decDeg) - Math.Floor(dec)) < 1.1)
                    {
                        result.Add(idx);
                    }
                }
                return result;
            }
        }
    }
}
