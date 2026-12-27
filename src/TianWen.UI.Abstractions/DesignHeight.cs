using System;
using System.Numerics;
using DIR.Lib;

namespace TianWen.UI.Abstractions
{
    /// <summary>
    /// The layout engine's height of a node, in DESIGN units, for a builder that has to choose a shape before anything is
    /// arranged. The same tree is shared by a window and a terminal, where a row is one whole cell and small gaps and
    /// paddings are nothing, so a height added up from the constants the body draws with is wrong on one of them.
    /// </summary>
    public static class DesignHeight
    {
        /// <summary>Room enough that nothing is cut by it, the value the engine itself measures widths with; not int.MaxValue, which its arithmetic can overflow.</summary>
        private const int Unbounded = 1_000_000;

        /// <summary>
        /// The height in design units of a node at a width in design units, measured by the engine over
        /// <paramref name="context"/>. The surface units of one design unit are the host's own, per axis: the DPI scale
        /// on a window, and one part in a cell's width and height on a terminal.
        /// </summary>
        public static Func<Layout.Node, float, float> Of<T>(Layout.IMeasureContext<T> context, float surfacePerDesignX, float surfacePerDesignY)
            where T : INumber<T>
            => (node, width) => float.CreateSaturating(Layout.Engine.Measure(node,
                    new Layout.Size<T>(T.CreateSaturating(width * surfacePerDesignX), T.CreateSaturating(Unbounded)), context).Height)
                / surfacePerDesignY;
    }
}
