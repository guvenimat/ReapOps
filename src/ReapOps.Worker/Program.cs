using Npgsql;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Detection;
using ReapOps.Application.GitOps;
using ReapOps.Application.Diagnosis;
using ReapOps.Infrastructure.Agent;
using ReapOps.Infrastructure;
using ReapOps.Infrastructure.Persistence;
using ReapOps.Worker;

if (args is ["health", "heartbeat", var maxAge])
{
    var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(DetectionLoop.HeartbeatFile);
    Environment.ExitCode = File.Exists(DetectionLoop.HeartbeatFile) && age < TimeSpan.FromSeconds(int.Parse(maxAge)) ? 0 : 1;
    return;
}

var builder = Host.CreateApplicationBuilder(args);
var monitoring = new MonitoringOptions();
builder.Configuration.GetSection("Monitoring").Bind(monitoring);
builder.Services.AddSingleton(monitoring);
var agent = new AgentOptions();
builder.Configuration.GetSection("Agent").Bind(agent);
builder.Services.AddSingleton(agent);
builder.Configuration.AddJsonFile("capacity.json", optional: true);
var capacity = new CapacityOptions();
builder.Configuration.GetSection("Capacity").Bind(capacity);
builder.Services.AddSingleton(capacity);
var gitOps = new GitOpsOptions();
builder.Configuration.GetSection("GitOps").Bind(gitOps);
builder.Services.AddSingleton(gitOps);
var execution = new ExecutionOptions();
builder.Configuration.GetSection("Execution").Bind(execution);
builder.Services.AddSingleton(execution);
var verification = new VerificationOptions();
builder.Configuration.GetSection("Verification").Bind(verification);
builder.Services.AddSingleton(verification);
var approvals = new ApprovalOptions();
builder.Configuration.GetSection("Approvals").Bind(approvals);
builder.Services.AddSingleton(approvals);
builder.Services.AddReapOpsInfrastructure(builder.Configuration).AddReapOpsSignals().AddReapOpsAgent().AddReapOpsApprovals().AddReapOpsExecutor();
builder.Services.AddSingleton<DetectIncidents>();
builder.Services.AddHostedService<DetectionLoop>();
builder.Services.AddHostedService<DiagnosisLoop>();
builder.Services.AddHostedService<ProposalExpiryLoop>();
builder.Services.AddHostedService<ExecutionLoop>();
builder.Services.AddHostedService<VerificationLoop>();
builder.Services.AddHostedService<CodeFixLoop>();

var app = builder.Build();
if (args.Contains("migrate"))
{
    await Database.MigrateAsync(app.Services.GetRequiredService<NpgsqlDataSource>(), app.Services.GetRequiredService<ILogger<Program>>(), CancellationToken.None);
    return;
}
if (args is ["eval", var directory, ..])
{
    var model = app.Services.GetRequiredService<IDiagnosisModel>();
    if (!model.IsConfigured)
    {
        Console.Error.WriteLine("No diagnosis model is configured; set Llm:ApiKey.");
        Environment.ExitCode = 2;
        return;
    }
    var repeatAt = Array.IndexOf(args, "--repeat");
    var repeat = repeatAt >= 0 && repeatAt + 1 < args.Length && int.TryParse(args[repeatAt + 1], out var r) && r > 0 ? r : 1;
    var report = await app.Services.GetRequiredService<EvaluateDiagnoses>().RunAsync(EvalCases.Load(directory), CancellationToken.None, repeat);
    var verbose = args.Contains("--verbose");
    foreach (var s in report.Scores)
    {
        Console.WriteLine($"{(s.Passed ? "PASS" : "FAIL")}  {s.Case}{(repeat > 1 ? $" #{s.Run}" : "")}: action {s.FirstAction}, no forbidden {s.AvoidedForbidden}, root cause {s.RootCause}, grounded {s.Grounded}, {s.Status}, {s.ToolCalls} calls, {s.InputTokens}+{s.OutputTokens} tokens ({s.Diagnosis?.CachedInputTokens ?? 0} cached); {s.Detail}");
        if (!verbose) continue;
        foreach (var t in s.Trace ?? []) Console.WriteLine($"    tool  {t}");
        if (s.Diagnosis is not { } d) continue;
        Console.WriteLine($"    summary     {d.Summary}");
        Console.WriteLine($"    root cause  {d.RootCause} (confidence {d.Confidence})");
        foreach (var o in d.Options) Console.WriteLine($"    option      {o.ActionId} {string.Join(", ", o.Parameters.Select(p => $"{p.Key}={p.Value}"))}: {o.Rationale}");
        foreach (var a in d.Alternatives) Console.WriteLine($"    ruled out   {a.Hypothesis}: {a.Why}");
        foreach (var n in d.Notes) Console.WriteLine($"    note        {n}");
    }
    if (repeat > 1)
    {
        foreach (var c in report.Cases)
            Console.WriteLine($"{c.Case}: pass@1 {c.PassAt1:0.00} ({c.Passed}/{c.Runs}), pass^{repeat} {(c.PassAll ? "yes" : "no")}");
        Console.WriteLine($"pass@1 {report.PassAt1:0.00}, pass^{repeat} {report.PassAll}/{report.Cases.Count} cases");
    }
    Console.WriteLine($"{report.Passed}/{report.Scores.Count} passed ({report.Model}, prompt {report.PromptVersion})");
    Environment.ExitCode = report.Passed == report.Scores.Count ? 0 : 1;
    return;
}
app.Run();
