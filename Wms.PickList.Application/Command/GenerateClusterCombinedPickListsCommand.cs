using Dit.Shared.Cqrs.Abstractions;
using Dit.Shared.Cqrs.Handlers;
using Dit.Shared.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wms.Contracts.Interfaces;
using Wms.Persistence.DbContexts;
using Wms.PickList.Application.Common;
using Wms.PickList.Application.Dto;
using Wms.PickList.Application.Enums;
using Wms.PickList.Application.Services;

namespace Wms.PickList.Application.Command;

/// <summary>
/// DEMO-4: Bin to Cluster picklists. Combines the existing allocations of every open order in a cluster into shared
/// PickingToCluster pick lists, in Full Bin Only or All Bin mode. Allocations are regrouped as they are: nothing is
/// released or re-allocated.
/// </summary>
public sealed class GenerateClusterCombinedPickListsCommand(
    string clusterId,
    BinAllocationModeEnum binAllocationMode = BinAllocationModeEnum.AllBin,
    int? clusterCapacity = null) : ICommand<GenerateClusterCombinedPickListsResultDto>
{
    public string ClusterId { get; } = clusterId;
    public BinAllocationModeEnum BinAllocationMode { get; } = binAllocationMode;

    /// <summary>Per-request override of <see cref="PickListSettings.ClusterCapacity"/>. 0 means no cap.</summary>
    public int? ClusterCapacity { get; } = clusterCapacity;

    public sealed class Handler(
        WmsDbContextWrite dbContext,
        ICurrentUser currentUser,
        OrderInventoryAllocationService allocationService,
        IOptions<PickListSettings> settings,
        IFcmNotificationService? fcmService = null,
        ILogger<Work.Application.Tasks.Comand.AddTaskCommand.Handler>? taskLogger = null)
        : ICommandHandler<GenerateClusterCombinedPickListsCommand, GenerateClusterCombinedPickListsResultDto>
    {
        private readonly PickListGenerationService _generationService =
            new(dbContext, currentUser, allocationService, settings, fcmService, taskLogger);

        public async Task<GenerateClusterCombinedPickListsResultDto> HandleAsync(
            GenerateClusterCombinedPickListsCommand command,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(command.ClusterId))
                throw new BusinessRuleException("ClusterId is required.");

            if (!Enum.IsDefined(command.BinAllocationMode))
                throw new BusinessRuleException("BinAllocationMode must be AllBin or FullBinOnly.");

            if (command.ClusterCapacity is < 0)
                throw new BusinessRuleException("ClusterCapacity cannot be negative.");

            var clusterCapacity = command.ClusterCapacity ?? settings.Value.ClusterCapacity;
            if (clusterCapacity < 0)
                clusterCapacity = 0;

            var clusterId = command.ClusterId.Trim();

            var orders = await dbContext.WmsOrders
                .Include(o => o.WmsOrderItems)
                .Where(o => o.ClusterId == clusterId && o.IsPicklistCreated != true)
                .OrderBy(o => o.DeliveryDateTime)
                .ToListAsync(ct);

            if (orders.Count == 0)
                throw new KeyNotFoundException($"No open orders found for cluster '{clusterId}'.");

            var ordersProcessed = 0;
            var pickListsCreated = 0;
            var ordersMarkedGenerated = 0;
            var workersAssigned = 0;
            var workerIndex = 0;
            // DEMO-7 (AS-01): one per-type round-robin state shared by every warehouse run.
            var workerIndexByPickListType = new Dictionary<int, int>();

            // PickListGenerationContext reads the warehouse from its first order, so run once per warehouse.
            foreach (var warehouseOrders in orders.GroupBy(o => o.WarehouseId))
            {
                var options = new PickListGenerationOptions
                {
                    FixedPriority = PickListGenerationOptions.ClusterOrderPriority,
                    WorkerIndex = workerIndex,
                    WorkerIndexByPickListType = workerIndexByPickListType,
                    CombineAcrossOrders = true,
                    BinAllocationMode = command.BinAllocationMode,
                    ClusterCapacity = clusterCapacity
                };

                var run = await _generationService.GenerateAsync(warehouseOrders.ToList(), options, ct);
                workerIndex = run.NextWorkerIndex;
                ordersProcessed += run.Result.OrdersProcessed;
                pickListsCreated += run.Result.PickListsCreated;
                ordersMarkedGenerated += run.Result.OrdersMarkedGenerated;
                workersAssigned += run.Result.WorkersAssigned;
            }

            return new GenerateClusterCombinedPickListsResultDto(
                clusterId,
                command.BinAllocationMode,
                clusterCapacity,
                ordersProcessed,
                pickListsCreated,
                ordersMarkedGenerated,
                workersAssigned);
        }
    }
}
