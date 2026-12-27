# bake-galaxy-sources

Bakes `src/TianWen.Lib/Astrometry/Catalogs/galaxy_sources.gz`: of every catalogued galaxy of two arc minutes and more,
what Gaia DR3 lists inside it and is a part of it, not a star of ours in front: its clouds of gas, its star clusters and its
brightest stars (#2974). `GalaxySourceTable` reads it, and `CatalogFrameStars` leaves those places off a photo's star list.
ASTAP's star databases are made from Gaia and hold them like stars, so what goes by the list took a galaxy's knots out with
the stars.

```bash
dotnet run --project tools/bake-galaxy-sources/BakeGalaxySources.csproj -c Release -- \
  --output src/TianWen.Lib/Astrometry/Catalogs/galaxy_sources.gz --cache <a folder> > bake-report.md
```

Run it by hand and commit the output. Gaia's answers are kept in the cache folder, one file a galaxy, so a run that was
stopped goes on where it was; a table is written only once every galaxy has its answer. A full run is about two hours of
requests, two at a time, to VizieR's mirror at Harvard (`I/355/gaiadr3`, sources to G 20.5). `--only NGC5236,NGC5128` asks
about those alone, `--list` prints the galaxies it would ask about. The table is binary, so the report on stdout is the review.

## How a galaxy's own source is told from a star

1. **It is still.** Neither its parallax nor its motion reaches five times its error. A star of ours bright enough to matter
   on a photo nearly always moves; the galaxies are too far away for theirs to show.
2. **It is no point.** The light of its two colour spectra, which Gaia reads over 3.5 arc seconds, is more than 1.6 times the
   light in the picture (a star's is 1.2 to 1.3), or it has none, or its place fits no single point (excess noise of more than
   five times its error).
3. **Of the bright ones** (G under 17) Gaia's own class must say it is no single star too: by the first two alone one in five
   of them was a star of ours.

4. **It is not beside a star of ours.** Next to a bright star Gaia lists false companions: faint, without a motion, and with
   the star's light in their spectra. Nothing within 1.5 arc seconds of a star that is about as bright or brighter is taken.

How many of those are faint stars all the same is counted in the sky beside each galaxy, from 1.25 half lengths outwards. A
galaxy where more than a quarter would be stars is tried again with Gaia's class asked of every source; where that leaves
too many as well, nothing of it is in the table and its star list stays as it was. The Magellanic Clouds stay out: their
stars show one by one.

## The last run (2026-12-26)

18,622 places.

| Rule | Galaxies | Sources | By chance |
|---|---|---|---|
| still and no point | 1362 | 18511 | 1051 |
| the same, and no single star by Gaia's own class | 110 | 213 | 18 |
| left out, too many by chance | 92 | 692 | 489 |

The largest counts, own sources and how many of them would be stars of ours: Andromeda 5344 (583), M33 4444 (49), NGC 6822 548
(62), M83 432 (4), NGC 55 375 (3), Centaurus A 312 (32), NGC 253 291 (2). In 324 more galaxies nothing at all was found.
