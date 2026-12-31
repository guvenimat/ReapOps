using System.Text.Json.Serialization;
using Npgsql;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Incidents;
using ReapOps.Application.Nodes;
using ReapOps.Application.Topology;
using ReapOps.Application.Ports;
using ReapOps.Domain.Approvals;
using ReapOps.Domain.Capacity;
using ReapOps.Domain.Common;
using ReapOps.Domain.Incidents;

namespace ReapOps.Api;

public sealed record IncidentCounts(int Critical, int Warning, int Info, int Acknowledged);

public sealed record OverviewView(IncidentCounts Incidents, IReadOnlyList<SloStatus> Slos, int? NodesReady, int? NodesTotal, int PendingApprovals,
    KillSwitchState KillSwitch);

public sealed record LoginRequest(string? Name, string? Password);
public sealed record OperatorView(string Name, bool NamedAccount);
public sealed record ErrorView(string Error);
public sealed record IncidentListView(IReadOnlyList<IncidentSummary> Incidents);
public sealed record CreateProposalRequest(Guid? DiagnosisId, string? ActionId, Dictionary<string, string>? Parameters);
public sealed record DecisionRequest(string? Hash, string? Reason);
public sealed record KillSwitchRequest(bool ExecutionEnabled, string? Reason);
public sealed record ProposalView(Guid Id, Guid IncidentId, Guid? DiagnosisId, string ActionId, IReadOnlyDictionary<string, string> Parameters,
    Domain.Agent.Risk Risk, string Hash, int RequiredApprovals, ProposalStatus Status, string CreatedBy, DateTime CreatedAt, DateTime ExpiresAt,
    string? ClosedBy, string? CloseReason, DateTime? ClosedAt, IReadOnlyList<Approval> Approvals, string? Blocked, ExecutionView? Execution,
    string? Warning = null)
{
    public static ProposalView From(Proposal p, bool namedAccounts, Execution? execution = null) => new(p.Id, p.IncidentId, p.DiagnosisId, p.ActionId,
        p.Parameters, p.Risk, p.Hash, p.RequiredApprovals, p.Status, p.CreatedBy, p.CreatedAt, p.ExpiresAt, p.ClosedBy, p.CloseReason, p.ClosedAt, p.Approvals,
        p.Status == ProposalStatus.Pending && p.RequiredApprovals > 1 && !namedAccounts
            ? $"Needs {p.RequiredApprovals} approvals from named accounts; the shared console login cannot approve it. Configure Console:Operators."
            : null,
        execution is null ? null : new ExecutionView(execution.Status.ToString().ToLowerInvariant(), execution.Message, execution.Target,
            execution.OverrideRef, execution.PullRequestUrl, execution.ExpiresAt, execution.UpdatedAt, execution.Verification is not { } v ? null
                : new VerificationView(ExecutionVerification.Name(v.Status), v.StartedAt, v.EndsAt, v.Detail, v.DecidedAt, v.FollowUpProposalId)));
}
public sealed record ExecutionView(string Status, string? Message, string? Target, string? OverrideRef, string? PullRequestUrl, DateTime? ExpiresAt, DateTime UpdatedAt,
    VerificationView? Verification = null);
public sealed record VerificationView(string Status, DateTime StartedAt, DateTime EndsAt, string? Detail, DateTime? DecidedAt, Guid? FollowUpProposalId);
public sealed record ProposalListView(IReadOnlyList<ProposalView> Proposals, bool NamedAccounts);
public sealed record ActionListView(IReadOnlyList<Domain.Agent.CatalogAction> Actions);
public sealed record AuditListView(IReadOnlyList<AuditEntry> Entries, int Page, int PageSize);

public sealed class SeverityConverter() : JsonStringEnumConverter<Severity>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);
public sealed class StatusConverter() : JsonStringEnumConverter<IncidentStatus>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);
public sealed class ConfidenceConverter() : JsonStringEnumConverter<Domain.Agent.Confidence>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);
public sealed class DiagnosisStatusConverter() : JsonStringEnumConverter<Domain.Agent.DiagnosisStatus>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);
public sealed class AgentModeConverter() : JsonStringEnumConverter<Domain.Agent.AgentMode>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);
public sealed class RiskConverter() : JsonStringEnumConverter<Domain.Agent.Risk>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);
public sealed class ProposalStatusConverter() : JsonStringEnumConverter<ProposalStatus>(System.Text.Json.JsonNamingPolicy.SnakeCaseLower);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, Converters = [typeof(SeverityConverter), typeof(StatusConverter), typeof(ConfidenceConverter), typeof(DiagnosisStatusConverter), typeof(AgentModeConverter),
    typeof(RiskConverter), typeof(ProposalStatusConverter)])]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(OperatorView))]
[JsonSerializable(typeof(ErrorView))]
[JsonSerializable(typeof(IncidentListView))]
[JsonSerializable(typeof(IncidentDetail))]
[JsonSerializable(typeof(CreateProposalRequest))]
[JsonSerializable(typeof(DecisionRequest))]
[JsonSerializable(typeof(KillSwitchRequest))]
[JsonSerializable(typeof(ProposalView))]
[JsonSerializable(typeof(ProposalListView))]
[JsonSerializable(typeof(KillSwitchState))]
[JsonSerializable(typeof(AuditListView))]
[JsonSerializable(typeof(ActionListView))]
[JsonSerializable(typeof(NodeReport))]
[JsonSerializable(typeof(NodeStatus))]
[JsonSerializable(typeof(MetricRange))]
[JsonSerializable(typeof(TopologyView))]
[JsonSerializable(typeof(OverviewView))]
[JsonSerializable(typeof(WorkloadDetail))]
[JsonSerializable(typeof(IncidentChart))]
public sealed partial class ApiJsonContext : JsonSerializerContext;

public static class ConsoleApi
{
    public static void MapConsoleApi(this WebApplication app)
    {
        app.MapGet("/livez", () => Results.Text("ok"));
        app.MapGet("/healthz", async (NpgsqlDataSource db, CancellationToken ct) =>
        {
            try
            {
                await using var conn = await db.OpenConnectionAsync(ct);
                return Results.Text("ok");
            }
            catch (NpgsqlException)
            {
                return Results.Text("database unreachable", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        var api = app.MapGroup("/api");
        api.MapPost("/auth/login", async Task<IResult> (LoginRequest req, OperatorSessions sessions, LoginThrottle throttle, HttpContext ctx,
            CancellationToken ct) =>
        {
            using var nameLease = throttle.AttemptForName(req.Name);
            if (!nameLease.IsAcquired) return TooManyAttempts(ctx, nameLease);
            using var hashLease = await throttle.HashingAsync(ct);
            if (!hashLease.IsAcquired) return TooManyAttempts(ctx, hashLease);
            if (sessions.Login(req.Name, req.Password) is not { } op)
                return Results.Json(new ErrorView("Wrong name or password"), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status401Unauthorized);
            ctx.Response.Cookies.Append(OperatorSessions.Cookie, sessions.Issue(op, DateTime.UtcNow), new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = ctx.Request.IsHttps,
                MaxAge = OperatorSessions.Lifetime,
            });
            return Results.Json(new OperatorView(op.Name, op.NamedAccount), ApiJsonContext.Default.OperatorView);
        });
        api.MapPost("/auth/logout", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Delete(OperatorSessions.Cookie);
            return Results.NoContent();
        });
        api.MapGet("/me", (HttpContext ctx) => Results.Json(new OperatorView(Op(ctx).Name, Op(ctx).NamedAccount), ApiJsonContext.Default.OperatorView));

        api.MapGet("/incidents", async (string? status, IncidentQueries queries, CancellationToken ct) =>
        {
            IncidentStatus? s = status switch
            {
                "open" => IncidentStatus.Open,
                "acknowledged" => IncidentStatus.Acknowledged,
                "resolved" => IncidentStatus.Resolved,
                _ => null,
            };
            if (s is null && !string.IsNullOrEmpty(status))
                return Results.Json(new ErrorView("status must be open, acknowledged or resolved"), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status400BadRequest);
            return Results.Json(new IncidentListView(await queries.ListAsync(s, ct)), ApiJsonContext.Default.IncidentListView);
        });
        api.MapGet("/incidents/{id:guid}", async (Guid id, IncidentQueries queries, CancellationToken ct) =>
            await queries.DetailAsync(id, ct) is { } detail
                ? Results.Json(detail, ApiJsonContext.Default.IncidentDetail)
                : Results.Json(new ErrorView("Incident not found"), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status404NotFound));
        api.MapPost("/incidents/{id:guid}/acknowledge", async (Guid id, HttpContext ctx, AcknowledgeIncident ack, CancellationToken ct) =>
            await Change(() => ack.RunAsync(id, Op(ctx).Name, ct)));
        api.MapPost("/incidents/{id:guid}/resolve", async (Guid id, HttpContext ctx, ResolveIncident resolve, CancellationToken ct) =>
            await Change(() => resolve.RunAsync(id, Op(ctx).Name, ct)));

        api.MapGet("/actions", () => Results.Json(new ActionListView(Domain.Agent.ActionCatalog.All.Where(a => a.Id != Domain.Agent.ActionCatalog.Observe).ToList()),
            ApiJsonContext.Default.ActionListView));
        api.MapGet("/incidents/{id:guid}/proposals", async Task<IResult> (Guid id, ApprovalQueries queries, IExecutionReader executions, OperatorSessions sessions,
            CancellationToken ct) =>
        {
            var byProposal = (await executions.ForIncidentAsync(id, ct)).ToDictionary(e => e.ProposalId);
            return Results.Json(new ProposalListView((await queries.ForIncidentAsync(id, ct))
                .Select(p => ProposalView.From(p, sessions.NamedAccounts, byProposal.GetValueOrDefault(p.Id))).ToList(),
                sessions.NamedAccounts), ApiJsonContext.Default.ProposalListView);
        });
        api.MapPost("/incidents/{id:guid}/proposals", async Task<IResult> (Guid id, CreateProposalRequest req, HttpContext ctx, CreateProposal create,
            OperatorSessions sessions, ILoggerFactory logs, CancellationToken ct) => await Decide(async () =>
        {
            var request = new ProposalRequest(req.DiagnosisId, req.ActionId ?? "", req.Parameters ?? []);
            if (await create.RunAsync(id, request, Op(ctx).Name, ct) is not { } created) return NotFound("Incident not found");
            if (created.NotifyError is { } error)
                logs.CreateLogger("ReapOps.Api.Proposals").LogWarning("Proposal {Proposal} was created but the email failed: {Error}", created.Proposal.Id, error);
            return Results.Json(ProposalView.From(created.Proposal, sessions.NamedAccounts) with { Warning = created.Warning }, ApiJsonContext.Default.ProposalView,
                statusCode: StatusCodes.Status201Created);
        }));
        api.MapPost("/proposals/{id:guid}/approve", async Task<IResult> (Guid id, DecisionRequest req, HttpContext ctx, ApproveProposal approve, OperatorSessions sessions,
            CancellationToken ct) => await Decide(async () =>
                await approve.RunAsync(id, new Approver(Op(ctx).Name, Op(ctx).NamedAccount), req.Hash ?? "", ct) is { } p
                    ? Results.Json(ProposalView.From(p, sessions.NamedAccounts), ApiJsonContext.Default.ProposalView)
                    : NotFound("Proposal not found")));
        api.MapPost("/proposals/{id:guid}/reject", async Task<IResult> (Guid id, DecisionRequest req, HttpContext ctx, RejectProposal reject, OperatorSessions sessions,
            CancellationToken ct) => await Decide(async () =>
                await reject.RunAsync(id, Op(ctx).Name, req.Hash ?? "", req.Reason ?? "", ct) is { } p
                    ? Results.Json(ProposalView.From(p, sessions.NamedAccounts), ApiJsonContext.Default.ProposalView)
                    : NotFound("Proposal not found")));

        api.MapGet("/settings/kill-switch", async (ApprovalQueries queries, CancellationToken ct) =>
            Results.Json(await queries.KillSwitchAsync(ct), ApiJsonContext.Default.KillSwitchState));
        api.MapPost("/settings/kill-switch", async Task<IResult> (KillSwitchRequest req, HttpContext ctx, SetKillSwitch set, ApprovalQueries queries,
            CancellationToken ct) => await Decide(async () =>
        {
            await set.RunAsync(req.ExecutionEnabled, Op(ctx).Name, req.Reason, ct);
            return Results.Json(await queries.KillSwitchAsync(ct), ApiJsonContext.Default.KillSwitchState);
        }));

        api.MapGet("/audit", async (int? page, int? page_size, ApprovalQueries queries, CancellationToken ct) =>
        {
            var size = Math.Clamp(page_size ?? 50, 1, ApprovalQueries.MaxPageSize);
            var p = Math.Max(page ?? 0, 0);
            return Results.Json(new AuditListView(await queries.AuditAsync(p, size, ct), p, size), ApiJsonContext.Default.AuditListView);
        });
        api.MapGet("/nodes", async Task<IResult> (NodeQueries nodes, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(await nodes.StatusAsync(ct), ApiJsonContext.Default.NodeReport);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                return Unavailable(ex.Message);
            }
        });
        api.MapGet("/nodes/{name}", async Task<IResult> (string name, NodeQueries nodes, CancellationToken ct) =>
        {
            try
            {
                return (await nodes.StatusAsync(ct)).Nodes.FirstOrDefault(n => n.Node.Name == name) is { } node
                    ? Results.Json(node, ApiJsonContext.Default.NodeStatus)
                    : NotFound("Node not found");
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                return Unavailable(ex.Message);
            }
        });
        api.MapGet("/metrics/range", async Task<IResult> (string? series, string? node, string? workload, int? minutes, string? client, string? server,
            string? source, MetricRanges ranges, CancellationToken ct) =>
        {
            try
            {
                var edge = client is null && server is null ? null : new EdgeRef(client ?? "", server ?? "", source ?? "service_graph");
                return Results.Json(await ranges.RangeAsync(series, node, workload, minutes, ct, edge), ApiJsonContext.Default.MetricRange);
            }
            catch (DomainException ex)
            {
                return Results.Json(new ErrorView(ex.Message), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                return Unavailable(ex.Message);
            }
        });
        api.MapConsoleViews();
    }

    public static void MapConsoleViews(this RouteGroupBuilder api)
    {
        api.MapGet("/topology", async Task<IResult> (string? @namespace, TopologyQueries topology, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(await topology.BuildAsync(@namespace, ct), ApiJsonContext.Default.TopologyView);
            }
            catch (DomainException ex)
            {
                return Results.Json(new ErrorView(ex.Message), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                return Unavailable(ex.Message);
            }
        });
        api.MapGet("/overview", async (IIncidentReader incidents, INodeReader nodes, IProposalReader proposals, ApprovalQueries approvals,
            ConsoleQueries console, CancellationToken ct) =>
        {
            var active = await incidents.ActiveAsync(ct);
            int? ready = null, total = null;
            try
            {
                var list = await nodes.NodesAsync(ct);
                (ready, total) = (list.Count(n => n.IsReady), list.Count);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
            }
            var counts = new IncidentCounts(active.Count(i => i.Severity == Severity.Critical), active.Count(i => i.Severity == Severity.Warning),
                active.Count(i => i.Severity == Severity.Info), active.Count(i => i.Status == IncidentStatus.Acknowledged));
            return Results.Json(new OverviewView(counts, await console.SlosAsync(null, ct), ready, total, (await proposals.PendingAsync(ct)).Count,
                await approvals.KillSwitchAsync(ct)), ApiJsonContext.Default.OverviewView);
        });
        api.MapGet("/workloads/{namespace}/{name}", async Task<IResult> (string @namespace, string name, ConsoleQueries console, CancellationToken ct) =>
        {
            try
            {
                return Results.Json(await console.WorkloadAsync(@namespace, name, ct), ApiJsonContext.Default.WorkloadDetail);
            }
            catch (DomainException ex)
            {
                return Results.Json(new ErrorView(ex.Message), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status400BadRequest);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                return Unavailable(ex.Message);
            }
        });
        api.MapGet("/incidents/{id:guid}/chart", async Task<IResult> (Guid id, ConsoleQueries console, CancellationToken ct) =>
            await console.ChartAsync(id, ct) is { } chart ? Results.Json(chart, ApiJsonContext.Default.IncidentChart) : NotFound("Incident not found"));
    }

    static IResult Unavailable(string message) =>
        Results.Json(new ErrorView(message), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status503ServiceUnavailable);

    static IResult TooManyAttempts(HttpContext ctx, System.Threading.RateLimiting.RateLimitLease lease)
    {
        ctx.Response.Headers.RetryAfter = LoginThrottle.RetryAfterSeconds(lease).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new ErrorView("Too many sign-in attempts; try again later"), ApiJsonContext.Default.ErrorView,
            statusCode: StatusCodes.Status429TooManyRequests);
    }

    static IResult NotFound(string message) =>
        Results.Json(new ErrorView(message), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status404NotFound);

    public static int StatusFor(DomainException ex) => ex.Code switch
    {
        "proposal.action" or "proposal.parameters" or "proposal.reason" or "proposal.diagnosis" or "kill_switch.reason" => StatusCodes.Status400BadRequest,
        "approval.named_accounts_required" => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status409Conflict,
    };

    static async Task<IResult> Decide(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (DomainException ex)
        {
            return Results.Json(new ErrorView(ex.Message), ApiJsonContext.Default.ErrorView, statusCode: StatusFor(ex));
        }
    }

    static Operator Op(HttpContext ctx) => (Operator)ctx.Items[nameof(Operator)]!;

    static async Task<IResult> Change(Func<Task<IncidentChange>> action)
    {
        try
        {
            return await action() == IncidentChange.Changed
                ? Results.NoContent()
                : Results.Json(new ErrorView("Incident not found"), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status404NotFound);
        }
        catch (DomainException ex)
        {
            return Results.Json(new ErrorView(ex.Message), ApiJsonContext.Default.ErrorView, statusCode: StatusCodes.Status409Conflict);
        }
    }
}
