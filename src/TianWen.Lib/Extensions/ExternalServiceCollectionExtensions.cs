using System;
using SharpAstro.AppShell;
using TianWen.Lib.Devices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TianWen.Lib.Connections;

namespace TianWen.Lib.Extensions;

public static class ExternalServiceCollectionExtensions
{
    public static IServiceCollection AddExternal(this IServiceCollection services) => services
        .AddSingleton<IUtf8TextBasedConnectionFactory, JsonRPCOverTcpConnectionFactory>()
        .AddTimeProvider()
        .AddSingleton<IExternal, External>()
        // Whether this process binds nothing but loopback (TIANWEN_LOCAL_ONLY), for every device source that would reach the
        // network. TryAdd: the server registers its own first, which also counts its --local-only.
        .AddLocalOnlyMode(LocalOnlyMode.OfThisProcess())
        // OS credential vault on Windows; owner-restricted file elsewhere, and under a data root kept apart from the
        // user's (TIANWEN_DATA_ROOT, a test's node), whose secrets must not reach the user's vault. Behind ICredentialStore.
        // The store makes its folder itself, with the first secret and for its owner alone: it is not created here.
        .AddSingleton<ICredentialStore>(sp => OperatingSystem.IsWindows() && !TianWenDataRoot.IsOverridden
            ? new WindowsCredentialStore("TianWen")
            : new FileCredentialStore(System.IO.Path.Combine(sp.GetRequiredService<IExternal>().AppDataFolder.FullName, "Secrets")))
        // Keeps the computer awake while the node holds hardware (#1957): a power request on Windows, a child on macOS/Linux.
        .AddSingleton<TianWen.Lib.IO.IPowerRequest>(TianWen.Lib.IO.PowerRequests.ForThisOs);

    /// <summary>
    /// Registers <paramref name="mode"/> as this process's <see cref="LocalOnlyMode"/>, unless one is registered already:
    /// a host that decides it from more than the environment (the server's command line) registers its own first.
    /// </summary>
    public static IServiceCollection AddLocalOnlyMode(this IServiceCollection services, LocalOnlyMode mode)
    {
        services.TryAddSingleton(mode);
        return services;
    }

    /// <summary>
    /// Registers only the system clock (<see cref="ITimeProvider"/>). Split out of
    /// <see cref="AddExternal"/> so hosts that cannot use the native <c>External</c> (e.g. a
    /// browser/WASM build with no filesystem/serial/TCP) can still get the one shared clock.
    /// Single clock for the whole system. When the TIANWEN_NOW startup override is active, wrap
    /// the system clock in an OffsetTimeProvider here -- planner, session, fake mount/camera and
    /// mount-reported UTC all resolve ITimeProvider from DI, so they shift together (dev/test only).
    /// </summary>
    public static IServiceCollection AddTimeProvider(this IServiceCollection services) => services
        .AddSingleton<ITimeProvider>(static sp => StartupTimeOverride.TryGet(out _, out var offset)
            ? new SystemTimeProvider(new OffsetTimeProvider(TimeProvider.System, offset))
            : SystemTimeProvider.Instance);
}
