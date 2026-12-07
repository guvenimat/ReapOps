using ReapOps.Application.Capacity;
using ReapOps.Controller;
using ReapOps.Infrastructure;

if (args is ["health", "heartbeat", var maxAge])
{
    var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(ReconcileLoop.HeartbeatFile);
    Environment.ExitCode = File.Exists(ReconcileLoop.HeartbeatFile) && age < TimeSpan.FromSeconds(int.Parse(maxAge)) ? 0 : 1;
    return;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddJsonFile("capacity.json", optional: true);
var capacity = new CapacityOptions();
builder.Configuration.GetSection("Capacity").Bind(capacity);
builder.Services.AddSingleton(capacity);
builder.Services.AddReapOpsInfrastructure(builder.Configuration).AddReapOpsCapacity();

if (args.Contains("sweep"))
{
    using var host = builder.Build();
    var log = host.Services.GetRequiredService<ILogger<Program>>();
    try
    {
        var result = await host.Services.GetRequiredService<ReconcileOverrides>().SweepAsync(CancellationToken.None);
        log.LogInformation("Sweep checked {Overrides} overrides, restored {Restored}, failed {Failed}", result.Overrides, result.Restored, result.Failed);
        foreach (var error in result.Errors) log.LogError("Sweep error: {Error}", error);
        Environment.ExitCode = result.Errors.Count > 0 || result.Failed > 0 ? 1 : 0;
    }
    catch (Exception ex) when (ex is Npgsql.NpgsqlException or InvalidOperationException or HttpRequestException)
    {
        log.LogError("Sweep failed: {Message}", ex.Message);
        Environment.ExitCode = 1;
    }
    return;
}

builder.Services.AddHostedService<ReconcileLoop>();
builder.Build().Run();
