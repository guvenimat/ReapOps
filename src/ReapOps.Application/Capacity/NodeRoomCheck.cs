using ReapOps.Application.Nodes;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.Nodes;

namespace ReapOps.Application.Capacity;

public sealed class NodeRoomCheck(NodeQueries queries)
{
    public async Task<NodeRoomResult> CheckAsync(RaiseTarget target, HpaState hpa, CancellationToken ct)
    {
        var extra = target.MaxReplicas - hpa.MaxReplicas;
        if (extra <= 0) return new NodeRoomResult(true, 0, 0, "the ceiling does not grow");
        var report = await queries.StatusAsync(ct, [target.Namespace]);
        var workload = hpa.ScaleTarget ?? hpa.Name;
        var pods = report.Nodes.SelectMany(n => n.Pods).Concat(report.Unscheduled)
            .Where(p => p.Namespace == target.Namespace && p.Workload == workload).ToList();
        if (pods.Count == 0)
            return new NodeRoomResult(false, 0, extra, $"no pods of {target.Namespace}/{workload} were found, so the requests of one more replica are unknown");
        var perPod = new Resources(pods.Max(p => p.Requests.CpuMillis), pods.Max(p => p.Requests.MemoryBytes));
        return NodeRoom.Check(report.Nodes.Select(s => (s.Node, s.Requested)).ToList(), perPod, extra);
    }
}
