using System;
using System.Collections.Generic;
using System.Linq;

namespace TianWen.Lib.Astrometry.Catalogs;

/// <summary>
/// The names of an object that has one people call it by (<see cref="ObjectNameTable.Usual"/>):
/// <see cref="CelestialObject.DisplayName"/> answers with that one, whatever the others are.
/// </summary>
/// <remarks>
/// A set of its own and no field of <see cref="CelestialObject"/>: a hundred or so objects of the catalogue's tens of thousands have one.
/// The same name in another spelling is left out ("the Running Man Nebula", "omega Nebula"), or a label that lists an object's names
/// would say it twice.
/// </remarks>
internal sealed class NamesWithUsual(string usual, IEnumerable<string> names)
    : HashSet<string>(names.Where(n => !ObjectNameTable.Folded(n).Equals(ObjectNameTable.Folded(usual), StringComparison.Ordinal)).Append(usual))
{
    /// <summary>The name the object is shown by, which is in the set.</summary>
    public string Usual => usual;
}
