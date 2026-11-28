using System.Text.Json;
using BSStore.API.Controllers;
using BSStore.API.Services;
using BSStore.Infrastructure.Data;
using BSStore.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

static class DeploymentDiagnostics
{
    // Reads schema/configuration only; never fetches user records or writes data.
    public static async Task RunAsync()
    {
        var connection = ProductionLatency.Settings(); // Loads the existing project environment.
        var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection.ConnectionString).Options);
        var controller = new DiagnosticsController(db, new R2Settings(config), new ServerFailures());
        var result = (OkObjectResult)await controller.Get(CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(result.Value, new JsonSerializerOptions {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true
        }));
    }
}
