using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace TianWen.Lib.Astrometry.Catalogs;

// What a person decided about the names: the bake (tools/bake-object-imagery --names) writes it into the file with the rest.
internal static partial class ObjectNameTable
{
    /// <summary>
    /// The name each of these objects is shown by, on the map, in its panel and as a target. For an object no catalogue names, and for
    /// one whose catalogued name is not what people say: M17 was the "Checkmark Nebula", 47 Tucanae "ksi Tuc", M45 the "Seven Sisters".
    /// </summary>
    /// <remarks>
    /// Only a name in common use is here. The articles know hundreds more that one author gave ("Termite Hole Cluster", "Hoopskirt
    /// Cluster"); those are found by the search and M46 stays a number. A name after which a source stands comes from no article of ours.
    /// </remarks>
    internal static readonly ImmutableArray<(string Object, string Name)> Usual =
    [
        ("Barnard 150", "Seahorse Nebula"),
        ("Barnard 175", "Wolf's Cave Nebula"),
        ("C9", "Cave Nebula"),
        ("CG 4", "God's Hand"), // ESO 1503
        ("Cr 399", "Coathanger"),
        ("GUM 16", "Vela Supernova Remnant"),
        ("HR 6515", "Kepler's Supernova"),
        ("IC 63", "Ghost of Cassiopeia"),
        ("IC 342", "Hidden Galaxy"),
        ("IC 410", "Tadpoles Nebula"), // APOD 2020-06-18
        ("IC 417", "Spider Nebula"),
        ("IC 418", "Spirograph Nebula"),
        ("IC 1795", "Fish Head Nebula"),
        ("IC 1805", "Heart Nebula"),
        ("IC 1848", "Soul Nebula"),
        ("IC 2177", "Seagull Nebula"),
        ("IC 2391", "Omicron Velorum Cluster"),
        ("IC 2602", "Southern Pleiades"),
        ("IC 2944", "Running Chicken Nebula"),
        ("IC 3568", "Lemon Slice Nebula"),
        ("IC 4406", "Retina Nebula"),
        ("IC 4592", "Blue Horsehead Nebula"),
        ("IC 4628", "Prawn Nebula"),
        ("IC 4715", "Small Sagittarius Star Cloud"),
        ("IC 5148", "Spare Tyre Nebula"),
        ("LDN 66", "Snake Nebula"),
        ("LDN 1235", "Shark Nebula"), // APOD 2025-03-18
        ("LDN 1251", "Rotten Fish Nebula"), // APOD 2025-07-10
        ("LDN 1622", "Boogeyman Nebula"),
        ("LDN 1773", "Pipe Nebula"),
        ("Mel 22", "Pleiades"),
        ("NGC 55", "String of Pearls Galaxy"),
        ("NGC 104", "47 Tucanae"),
        ("NGC 246", "Skull Nebula"),
        ("NGC 253", "Sculptor Galaxy"),
        ("NGC 281", "Pacman Nebula"),
        ("NGC 300", "Sculptor Pinwheel Galaxy"),
        ("NGC 404", "Mirach's Ghost"),
        ("NGC 598", "Triangulum Galaxy"),
        ("NGC 628", "Phantom Galaxy"),
        ("NGC 891", "Silver Sliver Galaxy"),
        ("NGC 1068", "Squid Galaxy"),
        ("NGC 1313", "Topsy Turvy Galaxy"),
        ("NGC 1360", "Robin's Egg Nebula"),
        ("NGC 1365", "Great Barred Spiral Galaxy"), // APOD 2026-12-21
        ("NGC 1501", "Oyster Nebula"),
        ("NGC 1514", "Crystal Ball Nebula"),
        ("NGC 1535", "Cleopatra's Eye Nebula"),
        ("NGC 1566", "Spanish Dancer Galaxy"), // APOD 2019-07-02
        ("NGC 1579", "Northern Trifid Nebula"),
        ("NGC 1788", "Cosmic Bat Nebula"),
        ("NGC 1909", "Witch Head Nebula"),
        ("NGC 1912", "Starfish Cluster"),
        ("NGC 1931", "Fly Nebula"),
        ("NGC 1960", "Pinwheel Cluster"),
        ("NGC 1977", "Running Man Nebula"),
        ("NGC 1982", "De Mairan's Nebula"),
        ("NGC 2035", "Dragon's Head Nebula"),
        ("NGC 2080", "Ghost Head Nebula"),
        ("NGC 2099", "Salt and Pepper Cluster"),
        ("NGC 2169", "37 Cluster"),
        ("NGC 2170", "Angel Nebula"), // APOD 2026-05-19
        ("NGC 2261", "Hubble's Variable Nebula"),
        ("NGC 2281", "Broken Heart Cluster"),
        ("NGC 2287", "Little Beehive Cluster"),
        ("NGC 2323", "Heart-Shaped Cluster"),
        ("NGC 2359", "Thor's Helmet"),
        ("NGC 2362", "Tau Canis Majoris Cluster"),
        ("NGC 2371", "Double Bubble Nebula"),
        ("NGC 2419", "Intergalactic Wanderer"),
        ("NGC 2442", "Meathook Galaxy"),
        ("NGC 2467", "Skull and Crossbones Nebula"),
        ("NGC 2516", "Southern Beehive Cluster"),
        ("NGC 2537", "Bear-Paw Galaxy"),
        ("NGC 2632", "Beehive Cluster"),
        ("NGC 2683", "UFO Galaxy"),
        ("NGC 2841", "Tiger's Eye Galaxy"),
        ("NGC 3132", "Southern Ring Nebula"),
        ("NGC 3184", "Little Pinwheel Galaxy"),
        ("NGC 3199", "Banana Nebula"),
        ("NGC 3242", "Ghost of Jupiter"),
        ("NGC 3324", "Gabriela Mistral Nebula"),
        ("NGC 3372", "Carina Nebula"),
        ("NGC 3556", "Surfboard Galaxy"),
        ("NGC 3576", "Statue of Liberty Nebula"),
        ("NGC 3628", "Hamburger Galaxy"),
        ("NGC 4244", "Silver Needle Galaxy"),
        ("NGC 4254", "Coma Pinwheel Galaxy"),
        ("NGC 4435", "Eyes Galaxies"),
        ("NGC 4438", "Eyes Galaxies"),
        ("NGC 4486", "Virgo A"),
        ("NGC 4656", "Hockey Stick Galaxy"),
        ("NGC 4676", "Mice Galaxies"),
        ("NGC 4736", "Croc's Eye Galaxy"),
        ("NGC 4755", "Jewel Box"),
        ("NGC 5189", "Spiral Planetary Nebula"),
        ("NGC 5457", "Pinwheel Galaxy"),
        ("NGC 5907", "Splinter Galaxy"),
        ("NGC 6087", "S Normae Cluster"),
        ("NGC 6210", "Turtle Nebula"),
        ("NGC 6231", "Northern Jewel Box"),
        ("NGC 6337", "Cheerio Nebula"),
        ("NGC 6357", "Lobster Nebula"), // ESO 1309, APOD 2022-11-01; OpenNGC has it for M17
        ("NGC 6503", "Lost in Space Galaxy"),
        ("NGC 6572", "Emerald Nebula"),
        ("NGC 6618", "Omega Nebula"),
        ("NGC 6656", "Great Sagittarius Cluster"),
        ("NGC 6705", "Wild Duck Cluster"),
        ("NGC 6744", "Pavo Galaxy"),
        ("NGC 6751", "Glowing Eye Nebula"),
        ("NGC 6752", "Great Peacock Globular"),
        ("NGC 6781", "Snowglobe Nebula"),
        ("NGC 6811", "Hole in the Cluster"),
        ("NGC 6872", "Condor Galaxy"),
        ("NGC 6913", "Cooling Tower Cluster"),
        ("NGC 6960", "Western Veil"),
        ("NGC 6992", "Eastern Veil"),
        ("NGC 6995", "Eastern Veil"),
        ("NGC 7008", "Fetus Nebula"),
        ("NGC 7026", "Cheeseburger Nebula"),
        ("NGC 7027", "Jewel Bug Nebula"),
        ("NGC 7078", "Great Pegasus Cluster"),
        ("NGC 7479", "Superman Galaxy"),
        ("NGC 7538", "Northern Lagoon Nebula"),
        ("NGC 7662", "Blue Snowball Nebula"),
        ("NGC 7742", "Fried Egg Galaxy"),
        ("NGC 7789", "Caroline's Rose"),
        ("Sh2-101", "Tulip Nebula"),
        ("Sh2-129", "Flying Bat Nebula"), // APOD 2020-10-07
        ("Sh2-132", "Lion Nebula"), // APOD 2024-06-10
        ("Sh2-157", "Lobster Claw Nebula"), // the Claw, APOD 2026-04-01
        ("Sh2-240", "Spaghetti Nebula"),
        ("Sh2-264", "Lambda Orionis Ring"),
    ];

    /// <summary>
    /// Names the search answers to beside those of the articles, and nothing else shows: a second name of an object of
    /// <see cref="Usual"/>, and the ones people look for a group or a part by, which lead to the object it is in or about.
    /// </summary>
    internal static readonly ImmutableArray<(string Object, string Name)> ForTheSearch =
    [
        ("Barnard 78", "Dark Horse Nebula"), // the hind part of it, with the Pipe
        ("HD 44179", "Red Rectangle Nebula"),
        ("HR 4210", "Homunculus Nebula"),
        ("IC 1396", "Elephant's Trunk Nebula"),
        ("IC 4703", "Pillars of Creation"),
        ("LDN 1235", "Dark Shark Nebula"),
        ("NGC 457", "Dragonfly Cluster"),
        ("NGC 1502", "Kemble's Cascade"),
        ("NGC 2264", "Cone Nebula"),
        ("NGC 2264", "Fox Fur Nebula"),
        ("NGC 3627", "Leo Triplet"),
        ("NGC 4406", "Markarian's Chain"),
        ("NGC 6188", "Fighting Dragons of Ara"), // APOD 2026-07-07
        ("NGC 6357", "War and Peace Nebula"),
        ("NGC 7331", "Deer Lick Group"),
        ("Sh2-240", "Simeis 147"),
        ("Sh2-308", "Dolphin Head Nebula"), // APOD 2023-03-29
    ];

    /// <summary>One line of the file.</summary>
    /// <param name="Usual">Whether the object is shown by this name; the others are for the search.</param>
    internal readonly record struct Row(string Name, CatalogIndex Index, bool Usual);

    /// <summary>
    /// The rows of the file: the articles' names, and what is kept by hand. A usual name takes the place of the same name in another
    /// spelling of the articles' ("Statue Of Liberty Nebula").
    /// </summary>
    internal static List<Row> WithHandKept(IEnumerable<(string Name, CatalogIndex Index)> fromArticles)
    {
        var rows = new Dictionary<(string Folded, CatalogIndex Index), Row>();
        foreach (var (name, index) in fromArticles)
        {
            rows.TryAdd((Folded(name), index), new(name, index, Usual: false));
        }
        foreach (var (designation, name) in ForTheSearch)
        {
            rows.TryAdd((Folded(name), IndexOf(designation)), new(name, IndexOf(designation), Usual: false));
        }
        foreach (var (designation, name) in Usual)
        {
            rows[(Folded(name), IndexOf(designation))] = new(name, IndexOf(designation), Usual: true);
        }

        return [.. rows.Values];
    }

    private static CatalogIndex IndexOf(string designation)
        => CatalogUtils.TryGetCleanedUpCatalogName(designation, out var index)
            ? index
            : throw new InvalidOperationException($"'{designation}' in {nameof(ObjectNameTable)} is no designation.");
}
