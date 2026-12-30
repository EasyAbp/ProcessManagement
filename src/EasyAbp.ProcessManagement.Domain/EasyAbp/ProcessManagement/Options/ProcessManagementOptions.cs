using System;
using System.Collections.Generic;
using System.Linq;

namespace EasyAbp.ProcessManagement.Options;

public class ProcessManagementOptions
{
    private TimeSpan? _completedProcessRetentionPeriod;

    protected Dictionary<string, ProcessDefinition> ProcessDefinitions { get; } = new();

    /// <summary>
    /// How long a completed process is kept after its last state update. A background worker permanently deletes older
    /// ones, together with their state histories and notifications.
    /// Default: null, which means that nothing is ever deleted.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public TimeSpan? CompletedProcessRetentionPeriod
    {
        get => _completedProcessRetentionPeriod;
        set => _completedProcessRetentionPeriod = value is null || value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(CompletedProcessRetentionPeriod), value,
                "The retention period must be positive. Use null to keep the processes forever.");
    }

    public ProcessDefinition GetProcessDefinition(string processName)
    {
        return ProcessDefinitions[processName];
    }

    public List<ProcessDefinition> GetProcessDefinitions()
    {
        return ProcessDefinitions.Values.ToList();
    }

    public void AddOrUpdateProcessDefinition(ProcessDefinition processDefinition)
    {
        ProcessDefinitions[processDefinition.Name] = processDefinition;
    }
}