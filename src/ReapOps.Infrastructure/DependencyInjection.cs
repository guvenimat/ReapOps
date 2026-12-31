using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Diagnosis;
using ReapOps.Application.GitOps;
using ReapOps.Application.Nodes;
using ReapOps.Application.Topology;
using ReapOps.Application.Ports;
using ReapOps.Infrastructure.Agent;
using ReapOps.Infrastructure.Capacity;
using ReapOps.Infrastructure.GitOps;
using ReapOps.Infrastructure.Notifications;
using ReapOps.Infrastructure.Persistence;
using ReapOps.Infrastructure.Signals;

namespace ReapOps.Infrastructure;

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

public static class DependencyInjection
{
    public static IServiceCollection AddReapOpsInfrastructure(this IServiceCollection services, IConfiguration cfg)
    {
        services.AddSingleton(Database.Create(cfg.GetConnectionString("Postgres")));
        services.AddSingleton<IncidentRepository>();
        services.AddSingleton<IIncidentReader>(sp => sp.GetRequiredService<IncidentRepository>());
        services.AddSingleton<IIncidentStore>(sp => sp.GetRequiredService<IncidentRepository>());
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<DiagnosisRepository>();
        services.AddSingleton<IDiagnosisReader>(sp => sp.GetRequiredService<DiagnosisRepository>());
        services.AddSingleton<ProposalRepository>();
        services.AddSingleton<IProposalReader>(sp => sp.GetRequiredService<ProposalRepository>());
        services.AddSingleton<SettingsRepository>();
        services.AddSingleton<IExecutionGate>(sp => sp.GetRequiredService<SettingsRepository>());
        services.AddSingleton<IAuditReader>(sp => sp.GetRequiredService<SettingsRepository>());
        services.AddSingleton<ExecutionRepository>();
        services.AddSingleton<IExecutionReader>(sp => sp.GetRequiredService<ExecutionRepository>());
        return services;
    }

    public static IServiceCollection AddReapOpsCapacity(this IServiceCollection services)
    {
        services.AddSingleton<KubernetesCapacityClient>();
        services.AddSingleton<ICapacityReader>(sp => sp.GetRequiredService<KubernetesCapacityClient>());
        services.AddSingleton<ICapacityWriter>(sp => sp.GetRequiredService<KubernetesCapacityClient>());
        services.AddSingleton<IAuditWriter, AuditWriter>();
        services.AddSingleton<ReconcileOverrides>();
        return services;
    }

    public static IServiceCollection AddReapOpsCapacityReads(this IServiceCollection services)
    {
        services.TryAddSingleton<KubernetesCapacityClient>();
        services.TryAddSingleton<ICapacityReader>(sp => sp.GetRequiredService<KubernetesCapacityClient>());
        return services;
    }

    public static IServiceCollection AddReapOpsExecutor(this IServiceCollection services)
    {
        services.AddReapOpsCapacityReads();
        services.AddSingleton<ICapacityOverrideCreator>(sp => sp.GetRequiredService<KubernetesCapacityClient>());
        services.AddSingleton<IExecutionStore>(sp => sp.GetRequiredService<ExecutionRepository>());
        services.AddSingleton(sp => new GitHubRepository(sp.GetRequiredService<IConfiguration>()["GitOps:Token"],
            sp.GetRequiredService<GitOpsOptions>(), new HttpClientHandler()));
        services.AddSingleton<IWorkloadLimitsReader>(sp => sp.GetRequiredService<KubernetesReader>());
        services.AddSingleton<IRateLimitReader>(sp => sp.GetRequiredService<KubernetesReader>());
        services.AddSingleton<IGitOpsRepository>(sp => sp.GetRequiredService<GitHubRepository>());
        services.AddSingleton<ICodeRepository>(sp => sp.GetRequiredService<GitHubRepository>());
        services.AddSingleton<PullRequestExecutor>();
        services.AddSingleton(sp => sp.GetRequiredService<GitOpsOptions>().CodeFix);
        services.AddSingleton<CodeFixAgent>();
        services.AddSingleton<CodeFixes>();
        services.AddSingleton<ExecuteApprovedProposals>();
        services.AddSingleton<VerifyExecutions>();
        return services;
    }

    public static IServiceCollection AddReapOpsApprovals(this IServiceCollection services)
    {
        services.AddSingleton<IProposalStore>(sp => sp.GetRequiredService<ProposalRepository>());
        services.AddSingleton<IExecutionGateStore>(sp => sp.GetRequiredService<SettingsRepository>());
        services.TryAddSingleton<INotifier, EmailNotifier>();
        services.AddSingleton<CreateProposal>();
        services.AddSingleton<ApproveProposal>();
        services.AddSingleton<RejectProposal>();
        services.AddSingleton<ExpireProposals>();
        services.AddSingleton<SetKillSwitch>();
        services.AddSingleton<ApprovalQueries>();
        return services;
    }

    public static IServiceCollection AddReapOpsSignals(this IServiceCollection services)
    {
        services.AddSingleton<IMetricsReader, PrometheusReader>();
        services.AddSingleton<KubernetesReader>();
        services.AddSingleton<IClusterReader>(sp => sp.GetRequiredService<KubernetesReader>());
        services.AddSingleton<IRolloutReader>(sp => sp.GetRequiredService<KubernetesReader>());
        services.AddSingleton<INodeReader>(sp => sp.GetRequiredService<KubernetesReader>());
        services.AddSingleton<NodeQueries>();
        services.AddSingleton<NodeRoomCheck>();
        services.AddSingleton<MetricRanges>();
        services.AddSingleton<ITopologyReader>(sp => sp.GetRequiredService<KubernetesReader>());
        services.AddSingleton<TopologyQueries>();
        services.AddSingleton<ConsoleQueries>();
        services.AddSingleton<INotifier, EmailNotifier>();
        return services;
    }

    public static IServiceCollection AddReapOpsAgent(this IServiceCollection services)
    {
        services.AddSingleton<IDiagnosisStore>(sp => sp.GetRequiredService<DiagnosisRepository>());
        services.AddSingleton<IDiagnosisModel>(sp => OpenAiCompatibleModel.IsEnabled(sp.GetRequiredService<IConfiguration>())
            ? ActivatorUtilities.CreateInstance<OpenAiCompatibleModel>(sp) : new UnconfiguredModel());
        services.AddSingleton<IAgentTool, QueryMetricsTool>();
        services.AddSingleton<IAgentTool, ListMetricsTool>();
        services.AddSingleton<IAgentTool, WorkloadStatusTool>();
        services.AddSingleton<IPodLogReader>(sp => sp.GetRequiredService<KubernetesReader>());
        services.AddSingleton<IAgentTool, PodLogsTool>();
        services.AddSingleton<IAgentTool, RecentDeploysTool>();
        services.AddSingleton<IAgentTool, NodeStatusTool>();
        services.AddSingleton<IAgentTool, IncidentHistoryTool>();
        services.AddSingleton<DiagnoseIncident>();
        services.AddSingleton<EvaluateDiagnoses>();
        return services;
    }
}
