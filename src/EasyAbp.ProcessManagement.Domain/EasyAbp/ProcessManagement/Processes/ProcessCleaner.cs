using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using EasyAbp.ProcessManagement.Notifications;
using EasyAbp.ProcessManagement.Options;
using EasyAbp.ProcessManagement.ProcessStateHistories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.Data;
using Volo.Abp.Domain.Services;
using Volo.Abp.MultiTenancy;
using Volo.Abp.Uow;

namespace EasyAbp.ProcessManagement.Processes;

/// <summary>
/// Permanently deletes the completed processes whose
/// <see cref="ProcessManagementOptions.CompletedProcessRetentionPeriod"/> has passed, with their state histories and
/// notifications.
/// </summary>
public class ProcessCleaner : DomainService
{
    /// <summary>
    /// The maximum number of processes, state histories or notifications to delete in a unit of work.
    /// </summary>
    protected virtual int BatchSize => 500;

    protected ProcessManagementOptions Options { get; }
    protected IProcessRepository ProcessRepository { get; }
    protected IProcessStateHistoryRepository ProcessStateHistoryRepository { get; }
    protected INotificationRepository NotificationRepository { get; }
    protected ITenantStore TenantStore { get; }
    protected IDataFilter DataFilter { get; }
    protected IUnitOfWorkManager UnitOfWorkManager { get; }

    public ProcessCleaner(
        IOptions<ProcessManagementOptions> options,
        IProcessRepository processRepository,
        IProcessStateHistoryRepository processStateHistoryRepository,
        INotificationRepository notificationRepository,
        ITenantStore tenantStore,
        IDataFilter dataFilter,
        IUnitOfWorkManager unitOfWorkManager)
    {
        Options = options.Value;
        ProcessRepository = processRepository;
        ProcessStateHistoryRepository = processStateHistoryRepository;
        NotificationRepository = notificationRepository;
        TenantStore = tenantStore;
        DataFilter = dataFilter;
        UnitOfWorkManager = unitOfWorkManager;
    }

    public virtual async Task CleanUpAsync(CancellationToken cancellationToken = default)
    {
        if (Options.CompletedProcessRetentionPeriod is null)
        {
            return;
        }

        var predicate = CreateRemovableProcessPredicate(Clock.Now - Options.CompletedProcessRetentionPeriod.Value);

        // The whole host database is cleaned at once, including the rows of tenants that share it or no longer exist.
        using (DataFilter.Disable<IMultiTenant>())
        {
            await TryCleanUpDatabaseAsync(null, predicate, cancellationToken);
        }

        // It finds something only for the tenants that have their own database.
        foreach (var tenant in await TenantStore.GetListAsync())
        {
            await TryCleanUpDatabaseAsync(tenant.Id, predicate, cancellationToken);
        }
    }

    /// <summary>
    /// A process is completed when it has reached a final state of its definition, and it is not flagged as running or
    /// as waiting for an answer. It cannot change its state any more, so StateUpdateTime is the completion time.
    /// Processes without a definition never match, since it is unknown whether they are completed.
    /// </summary>
    protected virtual Expression<Func<Process, bool>> CreateRemovableProcessPredicate(DateTime threshold)
    {
        Expression<Func<Process, bool>> isInFinalState = x => false;

        foreach (var definition in Options.GetProcessDefinitions())
        {
            var processName = definition.Name;
            var finalStateNames = definition.GetFinalStateNames();

            isInFinalState = isInFinalState.Or(x =>
                x.ProcessName == processName && finalStateNames.Contains(x.StateName));
        }

        return isInFinalState.And(x =>
            x.StateUpdateTime < threshold &&
            x.StateFlag != ProcessStateFlag.Running &&
            x.StateFlag != ProcessStateFlag.Question);
    }

    protected virtual async Task TryCleanUpDatabaseAsync(Guid? tenantId, Expression<Func<Process, bool>> predicate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            using (CurrentTenant.Change(tenantId))
            // Process is soft-deleted, those rows should be removed as well.
            using (DataFilter.Disable<ISoftDelete>())
            {
                var count = await CleanUpDatabaseAsync(predicate, cancellationToken);

                if (count > 0)
                {
                    Logger.LogInformation("Deleted {ProcessCount} old completed processes (tenant: {TenantId}).",
                        count, tenantId);
                }
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // A failure, e.g. an unreachable tenant database, should not stop the cleanup of the others.
            Logger.LogError(e, "Failed to clean up the old completed processes (tenant: {TenantId}).", tenantId);
        }
    }

    protected virtual async Task<int> CleanUpDatabaseAsync(Expression<Func<Process, bool>> predicate,
        CancellationToken cancellationToken)
    {
        var total = 0;

        while (true)
        {
            var processIds = await RunBatchAsync(
                () => GetRemovableProcessIdsAsync(predicate, null, cancellationToken), cancellationToken);

            if (processIds.Count == 0)
            {
                return total;
            }

            // The processes go last. If the cleanup is interrupted, the next run finds them again.
            while (await RunBatchAsync(
                       () => DeleteStateHistoriesAsync(processIds, predicate, cancellationToken), cancellationToken))
            {
            }

            while (await RunBatchAsync(
                       () => DeleteNotificationsAsync(processIds, predicate, cancellationToken), cancellationToken))
            {
            }

            await RunBatchAsync(async () =>
            {
                var ids = await GetRemovableProcessIdsAsync(predicate, processIds, cancellationToken);
                await ProcessRepository.DeleteDirectAsync(
                    predicate.And(x => ids.Contains(x.Id)), cancellationToken);
                total += ids.Count;
                return true;
            }, cancellationToken);
        }
    }

    protected virtual async Task<TResult> RunBatchAsync<TResult>(Func<Task<TResult>> batch,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var uow = UnitOfWorkManager.Begin(requiresNew: true);

        var result = await batch();

        await uow.CompleteAsync(cancellationToken);

        return result;
    }

    /// <param name="predicate">The condition of the removable processes.</param>
    /// <param name="processIds">If not null, only those of the given processes that are still removable.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    protected virtual async Task<List<Guid>> GetRemovableProcessIdsAsync(Expression<Func<Process, bool>> predicate,
        List<Guid>? processIds, CancellationToken cancellationToken)
    {
        var processes = (await ProcessRepository.GetQueryableAsync()).Where(predicate);

        if (processIds is not null)
        {
            processes = processes.Where(x => processIds.Contains(x.Id));
        }

        return await AsyncExecuter.ToListAsync(
            processes.OrderBy(x => x.StateUpdateTime).Select(x => x.Id).Take(BatchSize), cancellationToken);
    }

    /// <returns>False if there was nothing left to delete.</returns>
    protected virtual async Task<bool> DeleteStateHistoriesAsync(List<Guid> processIds,
        Expression<Func<Process, bool>> predicate, CancellationToken cancellationToken)
    {
        // Additional information can still be reported for a completed process, which then has to be kept.
        processIds = await GetRemovableProcessIdsAsync(predicate, processIds, cancellationToken);

        var ids = await AsyncExecuter.ToListAsync((await ProcessStateHistoryRepository.GetQueryableAsync())
            .Where(x => processIds.Contains(x.ProcessId))
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .Take(BatchSize), cancellationToken);

        if (ids.Count > 0)
        {
            await ProcessStateHistoryRepository.DeleteDirectAsync(x => ids.Contains(x.Id), cancellationToken);
        }

        return ids.Count > 0;
    }

    /// <returns>False if there was nothing left to delete.</returns>
    protected virtual async Task<bool> DeleteNotificationsAsync(List<Guid> processIds,
        Expression<Func<Process, bool>> predicate, CancellationToken cancellationToken)
    {
        processIds = await GetRemovableProcessIdsAsync(predicate, processIds, cancellationToken);

        var ids = await AsyncExecuter.ToListAsync((await NotificationRepository.GetQueryableAsync())
            .Where(x => processIds.Contains(x.ProcessId))
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .Take(BatchSize), cancellationToken);

        if (ids.Count > 0)
        {
            await NotificationRepository.DeleteDirectAsync(x => ids.Contains(x.Id), cancellationToken);
        }

        return ids.Count > 0;
    }
}
