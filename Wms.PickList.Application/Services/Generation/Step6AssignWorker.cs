using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wms.Contracts.HttpCurrentUser;
using Wms.Contracts.Interfaces;
using Wms.Domain.Enums;
using Wms.Persistence.DbContexts;
using Wms.PickList.Application.Common;
using Wms.PickList.Application.Enums;
using Wms.Work.Application.Worker.Query;

namespace Wms.PickList.Application.Services.Generation;

/// <summary>
/// Step 6: Create PICK tasks for allocated pick lists and assign them to warehouse workers (round-robin).
/// DEMO-7 (AS-01): with <see cref="PickListSettings.EnableSeparatePickersPerType"/> on, a pick list type that has a pool
/// in <see cref="PickListSettings.PickersByPickListType"/> is assigned round robin within that pool only.
/// </summary>
internal sealed class Step6AssignWorker(
    WmsDbContextWrite dbContext,
    ICurrentUser currentUser,
    IFcmNotificationService? fcmService = null,
    ILogger<Work.Application.Tasks.Comand.AddTaskCommand.Handler>? logger = null,
    PickListSettings? settings = null) : PickListGenerationStepBase(dbContext)
{
    private const string PickTaskType = nameof(TaskTypeEnum.PICK);
    private const string PickListReferenceName = "PickList";

    protected override async Task ExecuteCoreAsync(PickListGenerationContext context, CancellationToken ct)
    {
        var workers = await LoadAssignableWorkersAsync(context, ct);
        //if (workers.Count == 0)
        //    return;

        foreach (var pickList in context.PickLists)
            await AssignWorkerAsync(context, pickList, workers, ct);
    }

    /// <summary>
    /// Loads the workers eligible for PICK tasks in the context's warehouse. Call once before assigning.
    /// </summary>
    public async Task<IReadOnlyList<Wms.Domain.Entities.Worker>> LoadAssignableWorkersAsync(
        PickListGenerationContext context,
        CancellationToken ct)
    {
        if (context.PickLists.Count == 0)
            return [];

        var warehouseId = context.WarehouseId;

        if (currentUser.WarehouseId == null || currentUser.WarehouseId == 0)
            currentUser = new SystemUser(warehouseId);

        GetAssignableWorkersQuery.Handler getAssignableWorkersHandler = new(DbContext, currentUser);
        var assignableResult = await getAssignableWorkersHandler.HandleAsync(new GetAssignableWorkersQuery
        {
            TaskType = PickTaskType,
            Page = 1,
            PageSize = 1000
        }, ct);

        var assignableWorkerUuids = assignableResult.Results.Select(r => r.WorkerUuid).ToList();
        if (assignableWorkerUuids.Count == 0)
            return [];

        return await DbContext.Workers.Where(w => assignableWorkerUuids.Contains(w.WorkerUuid)).OrderBy(w => w.Id).ToListAsync(ct);
    }

    /// <summary>
    /// Creates a PICK task for a single pick list and assigns it to the next worker (round-robin).
    /// </summary>
    public async Task AssignWorkerAsync(
        PickListGenerationContext context,
        Wms.Domain.Entities.PickList pickList,
        IReadOnlyList<Wms.Domain.Entities.Worker> workers,
        CancellationToken ct)
    {
        if (pickList.Status != nameof(PickListStatus.PENDING))
            return;

        // DEMO-7 (AS-01): per-type pool when configured, else today's shared round robin.
        var sharedIndex = context.WorkerIndex;
        var worker = PickerPoolRules.SelectWorker(
            workers,
            w => w.Id.ToString(),
            (int?)(PickListTypeEnum?)pickList.PickListType ?? 0,
            settings?.PickersByPickListType,
            settings?.EnableSeparatePickersPerType == true,
            context.WorkerIndexByPickListType,
            ref sharedIndex);
        context.WorkerIndex = sharedIndex;

        var dto = new Work.Application.Tasks.Dto.AddTaskDto
        {
            TaskName = $"Pick-{pickList.PickListNumber}",
            Type = PickTaskType,
            Priority = pickList.Priority ?? 1,
            ReferenceId = pickList.PickListUuid,
            ReferenceName = PickListReferenceName,
            OrderRef = pickList.PickListNumber,
            WorkerUuidList = worker is null ? [] : [worker.WorkerUuid]
        };

        var addTaskHandler = new Work.Application.Tasks.Comand.AddTaskCommand.Handler(DbContext, currentUser, fcmService, logger);
        await addTaskHandler.HandleAsync(new Work.Application.Tasks.Comand.AddTaskCommand(dto), ct);

        // No assignable worker (none loaded, or the type's pool has none available): the PICK task stays unassigned, as
        // before, and the pick list stays PENDING with no worker. Fixes the NullReferenceException on worker.Id below.
        if (worker is null)
            return;

        pickList.AssignedWorkerId = worker.Id;
        pickList.ModifiedDate = context.Now;

        context.Counters.WorkersAssigned++;
        context.Counters.WorkerAssignmentStepsExecuted++;
    }
}
