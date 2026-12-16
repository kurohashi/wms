namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// DEMO-7: seam for route dock and dispatch times (PR-03, Q9). Those columns live in Wms.Domain / Wms.Persistence,
/// which this repository does not contain, so the domain owners register the real provider. Route ids are the same
/// int RouteId used by <c>PickListGenerationContext.OrderRouteByOrderId</c>.
/// </summary>
public interface IRouteDockTimeProvider
{
    /// <summary>Times for the given routes. A route missing from the result has unknown times.</summary>
    Task<IReadOnlyDictionary<int, RouteTimes>> GetRouteTimesAsync(IReadOnlyCollection<int> routeIds, CancellationToken ct);
}

/// <summary>
/// DEMO-7: default provider, registered with TryAddScoped. Knows no route times, so dock-time priority falls through
/// to the order's delivery slot end time (WmsOrder.DeliveryDateTime) until a real provider is registered.
/// </summary>
public sealed class NullRouteDockTimeProvider : IRouteDockTimeProvider
{
    private static readonly IReadOnlyDictionary<int, RouteTimes> Empty = new Dictionary<int, RouteTimes>();

    public Task<IReadOnlyDictionary<int, RouteTimes>> GetRouteTimesAsync(IReadOnlyCollection<int> routeIds, CancellationToken ct) =>
        Task.FromResult(Empty);
}
