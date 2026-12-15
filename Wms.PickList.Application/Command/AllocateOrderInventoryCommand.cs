using Dit.Shared.Cqrs.Abstractions;
using Dit.Shared.Cqrs.Handlers;
using Microsoft.Extensions.Options;
using Wms.PickList.Application.Common;
using Wms.PickList.Application.Services;

namespace Wms.PickList.Application.Command;

public sealed class AllocateOrderInventoryCommand(long orderId) : ICommand<AllocateOrderInventoryResult>
{
    public long OrderId { get; } = orderId;

    public sealed class Handler(OrderInventoryAllocationService allocationService, IOptions<PickListSettings> settings)
        : ICommandHandler<AllocateOrderInventoryCommand, AllocateOrderInventoryResult>
    {
        // DEMO-5: with the Cluster to Route switch on, a route order may take stock from cluster bins.
        public async Task<AllocateOrderInventoryResult> HandleAsync(
            AllocateOrderInventoryCommand command,
            CancellationToken ct = default) =>
            await allocationService.AllocateAsync(command.OrderId, settings.Value.EnableClusterToRoute, ct);
    }
}
