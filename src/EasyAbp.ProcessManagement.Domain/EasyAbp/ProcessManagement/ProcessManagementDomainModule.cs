using System.Threading.Tasks;
using EasyAbp.ProcessManagement.Localization;
using EasyAbp.ProcessManagement.Options;
using EasyAbp.ProcessManagement.Processes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Volo.Abp;
using Volo.Abp.BackgroundWorkers;
using Volo.Abp.DistributedLocking;
using Volo.Abp.Mapperly;
using Volo.Abp.Domain;
using Volo.Abp.Domain.Entities.Events.Distributed;
using Volo.Abp.Localization;
using Volo.Abp.Modularity;
using Volo.Abp.Threading;
using Volo.Abp.Users;

namespace EasyAbp.ProcessManagement;

[DependsOn(
    typeof(AbpMapperlyModule),
    typeof(AbpDddDomainModule),
    typeof(AbpBackgroundWorkersModule),
    typeof(AbpDistributedLockingAbstractionsModule),
    typeof(AbpUsersAbstractionModule),
    typeof(ProcessManagementDomainSharedModule)
)]
public class ProcessManagementDomainModule : AbpModule
{
    public override void ConfigureServices(ServiceConfigurationContext context)
    {
        context.Services.AddMapperlyObjectMapper<ProcessManagementDomainModule>();

        Configure<AbpDistributedEntityEventOptions>(options =>
        {
            options.AutoEventSelectors.Add<Process>();
            options.EtoMappings.Add<Process, ProcessEto>(typeof(ProcessManagementDomainModule));
        });

        Configure<ProcessManagementOptions>(options =>
        {
            var definition = new ProcessDefinition(
                    ProcessManagementConsts.InstantNotificationProcess.ProcessName,
                    ProcessManagementConsts.InstantNotificationProcess.ProcessDisplayName)
                .AddState(new ProcessStateDefinition(
                    ProcessManagementConsts.InstantNotificationProcess.TheOnlyStateName,
                    ProcessManagementConsts.InstantNotificationProcess.TheOnlyStateDisplayName,
                    null, ProcessStateFlag.Information));

            options.AddOrUpdateProcessDefinition(definition);
        });
    }

    public override void OnApplicationInitialization(ApplicationInitializationContext context)
    {
        AsyncHelper.RunSync(() => OnApplicationInitializationAsync(context));
    }

    public override async Task OnApplicationInitializationAsync(ApplicationInitializationContext context)
    {
        var options = context.ServiceProvider.GetRequiredService<IOptions<ProcessManagementOptions>>().Value;

        if (options.CompletedProcessRetentionPeriod.HasValue)
        {
            await context.AddBackgroundWorkerAsync<ProcessCleanupWorker>();
        }
    }
}