using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TianWen.Lib.Imaging.Stacking;

namespace TianWen.Compute;

/// <summary>How a host gets its stacks added up on a graphics card.</summary>
public static class ComputeServiceCollectionExtensions
{
    /// <summary>
    /// Registers this computer's graphics cards for the stacker. Nothing is asked of a driver before a stack is to be drizzled, and a computer without a card that will do stacks on the processor, to
    /// the same picture.
    /// </summary>
    public static IServiceCollection AddGraphicsCards(this IServiceCollection services)
    {
        services.TryAddSingleton<IGraphicsCards, GraphicsCards>();
        return services;
    }
}
