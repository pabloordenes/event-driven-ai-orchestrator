using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using MassTransit;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Omro.Api.Services;
using Omro.Contracts.Events;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

var forwardLimit = Math.Max(1, builder.Configuration.GetValue<int?>("Security:ForwardedHeaders:ForwardLimit") ?? 1);
var forwardedEnabled = builder.Configuration.GetValue<bool?>("Security:ForwardedHeaders:Enabled") ?? true;
var knownProxies = builder.Configuration.GetSection("Security:ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
var knownNetworks = builder.Configuration.GetSection("Security:ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [];

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = forwardLimit;

    foreach (var proxyIp in knownProxies)
    {
        if (IPAddress.TryParse(proxyIp?.Trim(), out var parsedIp))
        {
            options.KnownProxies.Add(parsedIp);
        }
    }

    foreach (var cidr in knownNetworks)
    {
        if (!string.IsNullOrWhiteSpace(cidr) &&
            System.Net.IPNetwork.TryParse(cidr.Trim(), out var parsedNetwork))
        {
            options.KnownIPNetworks.Add(parsedNetwork);
        }
    }
});

var allowedOrigins = (builder.Configuration.GetSection("Security:AllowedOrigins").Get<string[]>() ?? [])
    .Where(o => !string.IsNullOrWhiteSpace(o) && !string.Equals(o.Trim(), "*", StringComparison.Ordinal))
    .Select(o => o.Trim().TrimEnd('/'))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddPolicy("ExplicitCors", policy =>
    {
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod();
        }
    });
});

var adminPermitLimit = Math.Max(1, builder.Configuration.GetValue<int?>("Security:RateLimiting:AdminPermitLimit") ?? 60);
var adminWindowSeconds = Math.Max(1, builder.Configuration.GetValue<int?>("Security:RateLimiting:AdminWindowSeconds") ?? 60);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("AdminApi", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            $"omro:admin:{ip}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = adminPermitLimit,
                Window = TimeSpan.FromSeconds(adminWindowSeconds),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

builder.Services.AddHealthChecks();
builder.Services.AddScoped<IOmroQueueAdminService, OmroRabbitMqQueueAdminService>();

// MassTransit únicamente como publicador para endpoints de diagnóstico en Development
builder.Services.AddMassTransit(x =>
{
    x.UsingRabbitMq((context, cfg) =>
    {
        var rmqHost = builder.Configuration["RabbitMq:Host"] ?? "localhost";
        var rmqUser = builder.Configuration["RabbitMq:Username"] ?? "guest";
        var rmqPass = builder.Configuration["RabbitMq:Password"] ?? "guest";

        if (!builder.Environment.IsDevelopment() &&
            string.Equals(rmqUser, "guest", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(rmqPass, "guest", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Las credenciales por defecto de RabbitMQ ('guest'/'guest') están prohibidas fuera de Development.");
        }
        var rmqVHost = builder.Configuration["RabbitMq:VirtualHost"];
        if (string.IsNullOrWhiteSpace(rmqVHost))
        {
            rmqVHost = rmqHost is "localhost" or "127.0.0.1" or "rabbitmq" ? "/" : rmqUser;
        }

        cfg.Host(rmqHost, rmqVHost, h =>
        {
            h.Username(rmqUser);
            h.Password(rmqPass);
        });

        cfg.ConfigureEndpoints(context);
    });
});

builder.Services.AddOpenApi();

var app = builder.Build();

if (forwardedEnabled)
{
    app.UseForwardedHeaders();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.Use(async (context, next) =>
{
    context.Response.OnStarting(static state =>
    {
        var httpContext = (HttpContext)state;
        var headers = httpContext.Response.Headers;

        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] =
            "accelerometer=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()";
        headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";

        if (httpContext.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            headers["Cache-Control"] = "no-store, no-cache, must-revalidate";
            headers["Pragma"] = "no-cache";
        }

        return Task.CompletedTask;
    }, context);

    await next();
});

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    if (builder.Configuration.GetValue<bool>("Diagnostics:EnableTestEndpoints"))
    {
        app.MapPost("/api/test-gemini", async (IPublishEndpoint publisher) =>
            {
                var simulacro = new AnomalyDetected(
                    TenantId: Guid.NewGuid(),
                    CorrelationId: Guid.NewGuid(),
                    AnomalyType: "GenericAnomaly",
                    ResourceId: Guid.NewGuid(),
                    RiskProbability: 0.90m,
                    Attributes: new Dictionary<string, string>()
                );

                await publisher.Publish(simulacro);
                return Results.Ok(new { Mensaje = "Anomalía inyectada en RabbitMQ", Datos = simulacro });
            })
            .WithName("TestGeminiOrchestrator");
    }
}

app.UseHttpsRedirection();
app.UseRouting();
app.UseCors("ExplicitCors");
app.UseRateLimiter();

var adminGroup = app.MapGroup("/api/admin/queues")
    .RequireRateLimiting("AdminApi")
    .AddEndpointFilter(async (ctx, next) =>
    {
        var configuredKey = ctx.HttpContext.RequestServices
            .GetRequiredService<IConfiguration>()["AdminAuth:ApiKey"];

        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (!ctx.HttpContext.Request.Headers.TryGetValue("X-Admin-Api-Key", out var providedValues))
        {
            return Results.Unauthorized();
        }

        var expectedBytes = Encoding.UTF8.GetBytes(configuredKey);
        var actualBytes = Encoding.UTF8.GetBytes(providedValues.ToString().Trim());
        if (expectedBytes.Length != actualBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
        {
            return Results.Unauthorized();
        }

        return await next(ctx);
    });

adminGroup.MapGet("/errors", async (IOmroQueueAdminService adminService, CancellationToken ct) =>
{
    var summaries = await adminService.GetErrorQueueSummariesAsync(ct);
    return Results.Ok(summaries);
});

adminGroup.MapPost("/{queueName}/requeue", async (
    string queueName,
    int? maxMessages,
    IOmroQueueAdminService adminService,
    CancellationToken ct) =>
{
    var limit = maxMessages ?? 50;
    if (limit is < 1 or > 500)
        return Results.BadRequest(new { message = "maxMessages debe estar entre 1 y 500." });

    try
    {
        var result = await adminService.RequeueErrorMessagesAsync(queueName, limit, ct);
        return Results.Ok(result);
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { message = ex.Message, allowedQueues = adminService.AllowedQueues });
    }
});

static Task WriteMinimalHealthResponse(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json; charset=utf-8";
    var status = report.Status == HealthStatus.Healthy ? "Healthy" : "Unhealthy";
    return context.Response.WriteAsync(JsonSerializer.Serialize(new { status }));
}

app.MapHealthChecks("/health", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = WriteMinimalHealthResponse
});

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = WriteMinimalHealthResponse
});

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = WriteMinimalHealthResponse
});

app.Run();

namespace Omro.Api
{
    public sealed class OmroApiMarker;
}
