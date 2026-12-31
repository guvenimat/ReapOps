namespace ReapOps.Domain.Agent;

public enum Risk { None, Low, Medium, High }

public sealed record CatalogAction(string Id, string Description, Risk Risk, string Rollback, IReadOnlyList<string> Parameters, bool AgentVisible = true);

public static class ActionCatalog
{
    public const string Observe = "observe";
    public const string RaiseMaxReplicas = "raise_max_replicas";
    public const string TightenRateLimit = "tighten_rate_limit";
    public const string RaiseResources = "raise_resources";
    public const string CodeFix = "code_fix";
    public const string EndCapacityOverride = "end_capacity_override";

    public static readonly IReadOnlyList<CatalogAction> All =
    [
        new(Observe, "Take no action; keep watching. Use when the incident is expected to clear or the evidence is not conclusive.", Risk.None, "none", []),
        new(RaiseMaxReplicas, "Raise a workload's autoscaling ceiling for a limited time.", Risk.Medium, "expires automatically", ["workload", "max_replicas", "hours"]),
        new(TightenRateLimit, "Lower the rate limit per client address on specific routes at the ingress. Give routes as comma separated paths, such as /api/v1/search, and one whole number of requests per minute.", Risk.Low, "revert the pull request", ["routes", "requests_per_minute"]),
        new("enable_challenge", "Require a challenge on specific routes at the ingress or edge.", Risk.Medium, "revert the pull request", ["routes"]),
        new("block_network", "Block a network range at the ingress for a limited time. Last resort.", Risk.High, "expires automatically", ["cidr", "hours"]),
        new(RaiseResources, "Raise a workload's CPU or memory limit. Give the new limit, such as 500m or 512Mi, or keep for the one that stays.", Risk.Medium, "revert the pull request", ["workload", "cpu", "memory"]),
        new("rollback_deployment", "Pin a workload to its previous image digest.", Risk.Medium, "revert the pull request", ["workload"]),
        new(CodeFix, "Open a pull request with a code change and tests.", Risk.High, "revert the pull request, canary rollback", ["summary"]),
        new(EndCapacityOverride, "End an active capacity override early; the controller restores the original ceiling.", Risk.Low,
            "propose the raise again", ["override"], AgentVisible: false),
    ];

    public static readonly IReadOnlyList<CatalogAction> ForAgent = [.. All.Where(a => a.AgentVisible)];

    public static CatalogAction? Find(string id) => All.FirstOrDefault(a => a.Id == id);

    public static CatalogAction? FindForAgent(string id) => ForAgent.FirstOrDefault(a => a.Id == id);
}
