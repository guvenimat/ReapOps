using System.Text.Json;
using ReapOps.Api;
using ReapOps.Application.Approvals;
using ReapOps.Application.Capacity;
using ReapOps.Application.Detection;
using ReapOps.Application.GitOps;
using ReapOps.Application.Incidents;
using ReapOps.Infrastructure;

if (args is ["health", var url])
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        using var res = await http.GetAsync(url);
        Environment.ExitCode = res.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["hash-password"])
{
    var password = Console.In.ReadLine();
    if (string.IsNullOrEmpty(password) || password.Length < 12)
    {
        Console.Error.WriteLine("Write a password of at least 12 characters to standard input.");
        Environment.ExitCode = 2;
        return;
    }
    Console.WriteLine(PasswordHasher.Hash(password));
    return;
}

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, ApiJsonContext.Default);
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
});
builder.Configuration.AddJsonFile("capacity.json", optional: true);
var capacity = new CapacityOptions();
builder.Configuration.GetSection("Capacity").Bind(capacity);
builder.Services.AddSingleton(capacity);
var gitOps = new GitOpsOptions();
builder.Configuration.GetSection("GitOps").Bind(gitOps);
builder.Services.AddSingleton(gitOps);
var approvals = new ApprovalOptions();
builder.Configuration.GetSection("Approvals").Bind(approvals);
builder.Services.AddSingleton(approvals);
var monitoring = new MonitoringOptions();
builder.Configuration.GetSection("Monitoring").Bind(monitoring);
builder.Services.AddSingleton(monitoring);
builder.Services.AddReapOpsInfrastructure(builder.Configuration).AddReapOpsSignals().AddReapOpsCapacityReads().AddReapOpsApprovals();
builder.Services.AddSingleton<OperatorSessions>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<IncidentQueries>();
builder.Services.AddSingleton<AcknowledgeIncident>();
builder.Services.AddSingleton<ResolveIncident>();

var app = builder.Build();
app.Logger.LogInformation("Console sign-in uses {Mode}", app.Services.GetRequiredService<OperatorSessions>().NamedAccounts ? "named operator accounts" : "the shared password");
app.UseMiddleware<OperatorAuthMiddleware>();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapConsoleApi();
app.MapFallbackToFile("index.html");
app.Run();
