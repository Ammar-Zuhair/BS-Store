using System.Text.Json;
using BSStore.API.Controllers;
using BSStore.API.Middleware;
using BSStore.API.Services;
using BSStore.Domain.Exceptions;
using BSStore.Infrastructure.Data;
using BSStore.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

static class ServerFailureChecks
{
    static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    public static async Task RunAsync()
    {
        var captured = new StringWriter();
        var original = Console.Error;
        var failures = new ServerFailures();
        try
        {
            Console.SetError(captured);
            foreach (var (error, status, code) in new (Exception, int, string)[] {
                (new StorageConfigurationException("R2_ACCOUNT_ID", "fake-sensitive-value"), 503, "STORAGE_CONFIGURATION_REQUIRED"),
                (new DbUpdateException("fake-sensitive-value", new PostgresException("fake-sensitive-value", "ERROR", "ERROR", "42703")), 503, "DATABASE_SCHEMA_REQUIRED"),
                (new PostgresException("fake-sensitive-value", "ERROR", "ERROR", "42501"), 503, "DATABASE_PERMISSION_REQUIRED"),
                (new PostgresException("fake-sensitive-value", "ERROR", "ERROR", "25006"), 503, "DATABASE_READ_ONLY"),
                (new InvalidOperationException("fake-sensitive-value"), 500, "INTERNAL_SERVER_ERROR") })
            {
                var context = new DefaultHttpContext();
                context.Request.Method = "POST";
                context.Request.Path = "/private-customer-path";
                context.Request.QueryString = new QueryString("?token=fake-sensitive-value");
                context.Response.Body = new MemoryStream();
                var middleware = new ExceptionHandlingMiddleware(_ => throw error, NullLogger<ExceptionHandlingMiddleware>.Instance, failures);
                await middleware.InvokeAsync(context);
                context.Response.Body.Position = 0;
                using var body = await JsonDocument.ParseAsync(context.Response.Body);
                Check(context.Response.StatusCode == status && body.RootElement.GetProperty("code").GetString() == code, "Correct failure category/status");
                var reference = body.RootElement.GetProperty("traceId").GetString();
                Check(reference?.Length == 32 && context.Response.Headers["X-Request-ID"] == reference && failures.Recent.Last().RequestId == reference,
                    "Response, header and protected diagnostics share an error reference");
                Check(context.Response.Headers.CacheControl == "no-store", "Error response cannot be cached");
            }
            Check(captured.ToString().Contains("bsstore.request_failed") && captured.ToString().Contains("R2_ACCOUNT_ID"), "Errors reach stderr with no logging providers");
            Check(!captured.ToString().Contains("fake-sensitive-value") && !captured.ToString().Contains("private-customer-path"), "Logs omit exception messages, SQL, tokens and raw paths");
            var businessContext = new DefaultHttpContext();
            businessContext.Response.Body = new MemoryStream();
            await new ExceptionHandlingMiddleware(_ => throw new BusinessRuleException("Invalid operation"), NullLogger<ExceptionHandlingMiddleware>.Instance, failures).InvokeAsync(businessContext);
            Check(businessContext.Response.StatusCode == 400 && failures.Recent.Length == 5, "Business rejections retain their existing response and do not fill failure storage");
            var disconnected = new DefaultHttpContext();
            disconnected.RequestAborted = new CancellationToken(true);
            await new ExceptionHandlingMiddleware(_ => throw new OperationCanceledException(disconnected.RequestAborted), NullLogger<ExceptionHandlingMiddleware>.Instance, failures).InvokeAsync(disconnected);
            Check(failures.Recent.Length == 5, "Disconnected callers are not reported as server errors");
            for (var i = 0; i < 100; i++) failures.Add(failures.Recent[0] with { RequestId = i.ToString() });
            Check(failures.Recent.Length == 50 && failures.Recent.Last().RequestId == "99", "Failure memory is bounded to the newest 50 records");
        }
        finally { Console.SetError(original); }

        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["STORAGE_PROVIDER"] = "r2" }).Build();
        var resolved = false;
        using var services = new ServiceCollection().AddSingleton(db).AddSingleton(new R2Settings(config))
            .AddSingleton<R2ObjectStore>(_ => { resolved = true; throw new StorageConfigurationException("R2_ACCOUNT_ID", "missing"); })
            .AddSingleton(NullLogger<CatalogueImageCleanup>.Instance as Microsoft.Extensions.Logging.ILogger<CatalogueImageCleanup>)
            .AddScoped<CatalogueImageCleanup>().BuildServiceProvider();
        using var scope = services.CreateScope();
        var cleanup = scope.ServiceProvider.GetRequiredService<CatalogueImageCleanup>();
        var admin = new AdminController(db, null!, cleanup);
        Check(await admin.AddGovernorate(new("Temporary isolated test"), default) is OkObjectResult, "Admin can create text data without R2 configuration");
        var governorate = await db.Governorates.SingleAsync();
        Check(await admin.UpdateGovernorate(governorate.Id, new("Updated isolated test"), default) is OkObjectResult, "Admin can update text data without R2 configuration");
        Check(await admin.DeleteGovernorate(governorate.Id, default) is OkObjectResult, "Admin can delete text data without R2 configuration");
        cleanup.Queue([$"catalogue/products/{Guid.NewGuid():N}.jpg"]);
        await db.SaveChangesAsync();
        Check(!resolved, "Catalogue writes persist cleanup work without opening storage");
        await cleanup.ProcessAsync(default);
        Check(resolved && await db.AppSettings.AnyAsync(), "Unavailable storage leaves cleanup jobs retryable");
        resolved = false;
        var images = new ImagesController(scope.ServiceProvider);
        Check(images.Get("products", "invalid.jpg") is NotFoundResult && !resolved, "Invalid image URLs return 404 before resolving storage");
        Console.WriteLine("PASS server error references, filtered-log fallback, secret redaction, bounded admin diagnostics, cancellation and admin CRUD without storage configuration");
    }
}
