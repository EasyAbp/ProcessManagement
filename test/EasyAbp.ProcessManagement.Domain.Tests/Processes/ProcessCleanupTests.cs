using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EasyAbp.ProcessManagement.EntityFrameworkCore;
using EasyAbp.ProcessManagement.Notifications;
using EasyAbp.ProcessManagement.Options;
using EasyAbp.ProcessManagement.ProcessStateHistories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Volo.Abp;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.Data;
using Volo.Abp.DependencyInjection;
using Volo.Abp.DistributedLocking;
using Volo.Abp.EntityFrameworkCore;
using Volo.Abp.EntityFrameworkCore.Sqlite;
using Volo.Abp.MultiTenancy;
using Volo.Abp.MultiTenancy.ConfigurationStore;
using Volo.Abp.Threading;
using Xunit;

namespace EasyAbp.ProcessManagement.Processes;

public class ProcessCleanupTests : ProcessManagementDomainTestBase
{
    private static readonly Guid SharedTenantId = Guid.NewGuid();
    private static readonly Guid UnreachableTenantId = Guid.NewGuid();
    private static readonly Guid SeparateTenantId = Guid.NewGuid();

    private readonly DateTime _old = DateTime.Now.AddDays(-31);
    private readonly DateTime _recent = DateTime.Now.AddDays(-29);

    private readonly ProcessManager _processManager;
    private readonly IProcessRepository _processRepository;
    private readonly IProcessStateHistoryRepository _historyRepository;
    private readonly INotificationRepository _notificationRepository;
    private readonly ProcessManagementOptions _options;
    private readonly ProcessCleaner _cleaner;
    private readonly ICurrentTenant _currentTenant;
    private readonly IDataFilter _dataFilter;

    public ProcessCleanupTests()
    {
        _processManager = GetRequiredService<ProcessManager>();
        _processRepository = GetRequiredService<IProcessRepository>();
        _historyRepository = GetRequiredService<IProcessStateHistoryRepository>();
        _notificationRepository = GetRequiredService<INotificationRepository>();
        _options = GetRequiredService<IOptions<ProcessManagementOptions>>().Value;
        _cleaner = GetRequiredService<ProcessCleaner>();
        _currentTenant = GetRequiredService<ICurrentTenant>();
        _dataFilter = GetRequiredService<IDataFilter>();
    }

    protected override void AfterAddApplication(IServiceCollection services)
    {
        services.Configure<AbpDefaultTenantStoreOptions>(options => options.Tenants =
        [
            new TenantConfiguration(SharedTenantId, "shared"),
            new TenantConfiguration(UnreachableTenantId, "unreachable")
                { ConnectionStrings = new ConnectionStrings { Default = "unreachable" } },
            new TenantConfiguration(SeparateTenantId, "separate")
                { ConnectionStrings = new ConnectionStrings { Default = "separate" } }
        ]);

        var hostConnection = CreateDatabaseAndGetConnection();
        var separateConnection = CreateDatabaseAndGetConnection();

        services.Configure<AbpDbContextOptions>(options =>
        {
            options.Configure<ProcessManagementDbContext>(context =>
            {
                switch (context.ConnectionString)
                {
                    case "unreachable":
                        context.DbContextOptions.UseSqlite("Data Source=/missing-directory/unreachable.db");
                        break;
                    case "separate":
                        context.DbContextOptions.UseSqlite(separateConnection);
                        break;
                    default:
                        context.DbContextOptions.UseSqlite(hostConnection);
                        break;
                }
            });
        });
    }

    private static SqliteConnection CreateDatabaseAndGetConnection()
    {
        var connection = new AbpUnitTestSqliteConnection("Data Source=:memory:");
        connection.Open();

        new ProcessManagementDbContext(
            new DbContextOptionsBuilder<ProcessManagementDbContext>().UseSqlite(connection).Options
        ).GetService<IRelationalDatabaseCreator>().CreateTables();

        return connection;
    }

    [Fact]
    public async Task Should_Delete_Nothing_By_Default()
    {
        _options.CompletedProcessRetentionPeriod.ShouldBeNull();
        var process = await CreateAsync(DateTime.Now.AddYears(-10), "Exporting", "Succeeded");

        await _cleaner.CleanUpAsync();

        await ShouldRemainAsync(process.Id);
    }

    [Fact]
    public void Should_Reject_A_Period_That_Is_Not_Positive()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => _options.CompletedProcessRetentionPeriod = TimeSpan.Zero);
        Should.Throw<ArgumentOutOfRangeException>(() =>
            _options.CompletedProcessRetentionPeriod = TimeSpan.FromDays(-1));
        _options.CompletedProcessRetentionPeriod.ShouldBeNull();
    }

    [Fact]
    public async Task Should_Delete_Only_Old_Completed_Processes_With_Their_Children()
    {
        _options.CompletedProcessRetentionPeriod = TimeSpan.FromDays(30);

        await CreateAsync(_old, "Exporting", "Succeeded");
        await CreateAsync(_old, "Exporting", "ExportFailed");
        await CreateAsync(_old, "FailedToStartExporting");
        var softDeleted = await CreateAsync(_old, "Exporting", "Succeeded");
        await WithUnitOfWorkAsync(() => _processRepository.DeleteAsync(softDeleted.Id));

        var recent = await CreateAsync(_recent, "Exporting", "Succeeded");
        var ready = await CreateAsync(_old);
        var exporting = await CreateAsync(_old, "Exporting");

        // It is in a final state, but still reports that it is running.
        var running = await CreateAsync(_old, "Exporting", "Succeeded");
        await ReportAsync(running, _old, ProcessStateFlag.Running);

        var question = await CreateAsync(_old, "Exporting", "ExportFailed");
        await ReportAsync(question, _old, ProcessStateFlag.Question);

        // It was completed long ago, but got new information recently.
        var updated = await CreateAsync(_old, "Exporting", "Succeeded");
        await ReportAsync(updated, _recent, ProcessStateFlag.Success);

        await _cleaner.CleanUpAsync();

        await ShouldRemainAsync(recent.Id, ready.Id, exporting.Id, running.Id, question.Id, updated.Id);
    }

    [Fact]
    public async Task Should_Keep_Processes_Without_A_Definition()
    {
        _options.CompletedProcessRetentionPeriod = TimeSpan.FromDays(30);
        _options.AddOrUpdateProcessDefinition(new ProcessDefinition("Removed", null)
            .AddState(new ProcessStateDefinition("Done", null, null, ProcessStateFlag.Success)));

        var process = await CreateAsync(_old, "Removed", []);

        // A different application, which does not know the definition.
        var cleaner = new ProcessCleaner(
            Microsoft.Extensions.Options.Options.Create(new ProcessManagementOptions
                { CompletedProcessRetentionPeriod = TimeSpan.FromDays(30) }),
            _processRepository, _historyRepository, _notificationRepository, GetRequiredService<ITenantStore>(),
            _dataFilter, GetRequiredService<Volo.Abp.Uow.IUnitOfWorkManager>())
        {
            LazyServiceProvider = GetRequiredService<IAbpLazyServiceProvider>()
        };

        await cleaner.CleanUpAsync();
        await ShouldRemainAsync(process.Id);

        await _cleaner.CleanUpAsync();
        await ShouldRemainAsync();
    }

    [Fact]
    public async Task Should_Delete_In_Several_Batches()
    {
        _options.CompletedProcessRetentionPeriod = TimeSpan.FromDays(30);

        // More processes, and more children of a single process, than two batches can take.
        Process process = null!;
        await WithUnitOfWorkAsync(async () =>
        {
            for (var i = 0; i < 1100; i++)
            {
                process = await _processManager.CreateAsync(new CreateProcessModel(
                    ProcessManagementConsts.InstantNotificationProcess.ProcessName, null, "groupKey"), _old);
                await _processRepository.InsertAsync(process);
            }

            await _notificationRepository.InsertManyAsync(
                Enumerable.Range(0, 1100).Select(_ => NewNotification(process)));
        });

        await _cleaner.CleanUpAsync();

        await ShouldRemainAsync();
    }

    [Fact]
    public async Task Should_Clean_Host_And_All_Tenants_Even_If_A_Tenant_Database_Is_Unreachable()
    {
        _options.CompletedProcessRetentionPeriod = TimeSpan.FromDays(30);

        // The last one is a tenant that does not exist any more.
        var tenantIds = new Guid?[] { null, SharedTenantId, SeparateTenantId, Guid.NewGuid() };
        var recentIds = new Guid[tenantIds.Length];

        for (var i = 0; i < tenantIds.Length; i++)
        {
            using (_currentTenant.Change(tenantIds[i]))
            {
                await CreateAsync(_old, "Exporting", "Succeeded");
                var recent = await CreateAsync(_recent, "Exporting", "Succeeded");
                recent.TenantId.ShouldBe(tenantIds[i]);
                recentIds[i] = recent.Id;
            }
        }

        await _cleaner.CleanUpAsync();

        for (var i = 0; i < tenantIds.Length; i++)
        {
            using (_currentTenant.Change(tenantIds[i]))
            {
                await ShouldRemainAsync(recentIds[i]);
            }
        }
    }

    [Fact]
    public async Task Worker_Should_Run_Soon_After_Start_And_Only_With_The_Lock()
    {
        _options.CompletedProcessRetentionPeriod = TimeSpan.FromDays(30);

        var process = await CreateAsync(_old, "Exporting", "Succeeded");

        var distributedLock = GetRequiredService<IAbpDistributedLock>();
        var worker = new TestWorker(GetRequiredService<AbpAsyncTimer>(), GetRequiredService<IServiceScopeFactory>(),
            distributedLock) { LazyServiceProvider = GetRequiredService<IAbpLazyServiceProvider>() };

        worker.Period.ShouldBe((int)TimeSpan.FromDays(1).TotalMilliseconds);

        await using (await distributedLock.TryAcquireAsync(ProcessCleanupWorker.DistributedLockName))
        {
            await worker.RunAsync(ServiceProvider);
            await ShouldRemainAsync(process.Id);
        }

        await worker.StartAsync();
        await worker.FirstRun.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await worker.StopAsync();

        worker.Period.ShouldBe((int)TimeSpan.FromDays(1).TotalMilliseconds);
        await ShouldRemainAsync();
    }

    private Task<Process> CreateAsync(DateTime completionTime, params string[] nextStateNames)
    {
        return CreateAsync(completionTime, "FakeExport", nextStateNames);
    }

    /// <summary>
    /// Creates a process with one notification, and moves it through the states until the completion time.
    /// </summary>
    private async Task<Process> CreateAsync(DateTime completionTime, string processName, string[] nextStateNames)
    {
        return await WithUnitOfWorkAsync(async () =>
        {
            var process = await _processManager.CreateAsync(new CreateProcessModel(processName, null, "groupKey"),
                completionTime.AddHours(-nextStateNames.Length));

            for (var i = 0; i < nextStateNames.Length; i++)
            {
                await _processManager.UpdateStateAsync(process, new UpdateProcessStateModel(
                    completionTime.AddHours(i + 1 - nextStateNames.Length), nextStateNames[i]));
            }

            await _processRepository.InsertAsync(process, true);
            await _notificationRepository.InsertAsync(NewNotification(process), true);

            return process;
        });
    }

    private async Task ReportAsync(Process process, DateTime time, ProcessStateFlag flag)
    {
        await WithUnitOfWorkAsync(async () =>
        {
            process = await _processRepository.GetAsync(process.Id);
            await _processManager.UpdateStateAsync(process,
                new UpdateProcessStateModel(time.AddMinutes(1), process.StateName, null, flag, null));
            await _processRepository.UpdateAsync(process, true);
        });
    }

    private static Notification NewNotification(Process process)
    {
        return new Notification(Guid.NewGuid(), new ProcessEto
        {
            Id = process.Id,
            TenantId = process.TenantId,
            ProcessName = process.ProcessName,
            CorrelationId = process.CorrelationId,
            GroupKey = process.GroupKey,
            StateName = process.StateName,
            StateFlag = process.StateFlag,
            StateUpdateTime = process.StateUpdateTime
        }, Guid.NewGuid());
    }

    /// <summary>
    /// Checks the rows of the current tenant, including the soft-deleted ones.
    /// </summary>
    private async Task ShouldRemainAsync(params Guid[] processIds)
    {
        using (_dataFilter.Disable<ISoftDelete>())
        {
            await WithUnitOfWorkAsync(async () =>
            {
                (await _processRepository.GetListAsync()).Select(x => x.Id)
                    .ShouldBe(processIds, ignoreOrder: true);
                (await _historyRepository.GetListAsync()).Select(x => x.ProcessId).Distinct()
                    .ShouldBe(processIds, ignoreOrder: true);
                (await _notificationRepository.GetListAsync()).Select(x => x.ProcessId).Distinct()
                    .ShouldBe(processIds, ignoreOrder: true);
            });
        }
    }

    [DisableConventionalRegistration]
    private class TestWorker : ProcessCleanupWorker
    {
        public TaskCompletionSource FirstRun { get; } = new();

        protected override TimeSpan StartDelay => TimeSpan.FromMilliseconds(50);

        public TestWorker(AbpAsyncTimer timer, IServiceScopeFactory serviceScopeFactory,
            IAbpDistributedLock distributedLock) : base(timer, serviceScopeFactory, distributedLock)
        {
        }

        public Task RunAsync(IServiceProvider serviceProvider)
        {
            return base.DoWorkAsync(new PeriodicBackgroundWorkerContext(serviceProvider));
        }

        protected override async Task DoWorkAsync(PeriodicBackgroundWorkerContext workerContext)
        {
            await base.DoWorkAsync(workerContext);
            FirstRun.TrySetResult();
        }
    }
}

public abstract class ProcessCleanupRegistrationTests : ProcessManagementDomainTestBase
{
    protected readonly IBackgroundWorkerManager WorkerManager = Substitute.For<IBackgroundWorkerManager>();

    protected override void AfterAddApplication(IServiceCollection services)
    {
        services.AddSingleton(WorkerManager);
    }

    public class WithoutPeriod : ProcessCleanupRegistrationTests
    {
        [Fact]
        public void Should_Not_Add_The_Worker()
        {
            WorkerManager.DidNotReceive()
                .AddAsync(Arg.Any<ProcessCleanupWorker>(), Arg.Any<CancellationToken>());
        }
    }

    public class WithPeriod : ProcessCleanupRegistrationTests
    {
        protected override void AfterAddApplication(IServiceCollection services)
        {
            base.AfterAddApplication(services);
            services.Configure<ProcessManagementOptions>(options =>
                options.CompletedProcessRetentionPeriod = TimeSpan.FromDays(30));
        }

        [Fact]
        public void Should_Add_The_Worker()
        {
            WorkerManager.Received(1)
                .AddAsync(Arg.Any<ProcessCleanupWorker>(), Arg.Any<CancellationToken>());
        }
    }
}
