using System.Net;
using FluentAssertions;
using MassTransit;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Omro.Api;

namespace Omro.IntegrationTests;

public class OmroApiSecurityHardeningTests
{
    [Fact]
    public async Task OmroApi_ShouldHardenHeadersCorsHealthTestEndpointAndAdminRateLimit()
    {
        using var factory = CreateFactory(adminPermitLimit: 2, environment: "Development", enableTestEndpoints: false);
        using var client = factory.CreateClient();

        // /api/test-gemini deshabilitado por defecto incluso en Development -> 404
        var testEndpointRes = await client.PostAsync("/api/test-gemini", null);
        testEndpointRes.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Healthchecks mínimos sin información interna
        foreach (var path in new[] { "/health", "/health/live", "/health/ready" })
        {
            var healthRes = await client.GetAsync(path);
            healthRes.StatusCode.Should().Be(HttpStatusCode.OK);
            var healthBody = await healthRes.Content.ReadAsStringAsync();
            healthBody.Should().Contain("Healthy");
            healthBody.Should().NotContainAny("RabbitMq", "Postgres", "Exception", "ApiKey");
        }

        // Security headers + CORS explícito + Auth Admin + Rate limiting
        var unauthAdminReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/queues/errors");
        unauthAdminReq.Headers.Add("Origin", "https://ops.omro.local");
        var unauthRes = await client.SendAsync(unauthAdminReq);
        unauthRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        unauthRes.Headers.TryGetValues("X-Content-Type-Options", out var nosniff).Should().BeTrue();
        nosniff!.Should().Contain("nosniff");
        unauthRes.Headers.TryGetValues("X-Frame-Options", out var xfo).Should().BeTrue();
        xfo!.Should().Contain("DENY");
        unauthRes.Headers.TryGetValues("Referrer-Policy", out var refPol).Should().BeTrue();
        refPol!.Should().Contain("no-referrer");
        unauthRes.Headers.CacheControl?.NoStore.Should().BeTrue();
        unauthRes.Headers.Contains("Server").Should().BeFalse();
        unauthRes.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowedCors).Should().BeTrue();
        allowedCors!.Should().Contain("https://ops.omro.local");

        var wrongKeyReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/queues/errors");
        wrongKeyReq.Headers.Add("X-Admin-Api-Key", "wrong-secret");
        wrongKeyReq.Headers.Add("Origin", "https://evil.example");
        var wrongKeyRes = await client.SendAsync(wrongKeyReq);
        wrongKeyRes.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongKeyRes.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();

        // La tercera petición al grupo admin supera AdminPermitLimit=2 -> 429
        var rateLimitedReq = new HttpRequestMessage(HttpMethod.Get, "/api/admin/queues/errors");
        rateLimitedReq.Headers.Add("X-Admin-Api-Key", "super-secret-admin-key");
        var rateLimitedRes = await client.SendAsync(rateLimitedReq);
        rateLimitedRes.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task OmroApi_InProduction_ShouldNeverExposeTestGeminiEvenWhenFlagIsTrue()
    {
        using var factory = CreateFactory(adminPermitLimit: 10, environment: "Production", enableTestEndpoints: true);
        using var client = factory.CreateClient();

        var res = await client.PostAsync("/api/test-gemini", null);
        res.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static WebApplicationFactory<OmroApiMarker> CreateFactory(
        int adminPermitLimit,
        string environment,
        bool enableTestEndpoints)
    {
        return new WebApplicationFactory<OmroApiMarker>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.UseSetting("AdminAuth:ApiKey", "super-secret-admin-key");
            builder.UseSetting("Diagnostics:EnableTestEndpoints", enableTestEndpoints.ToString());
            builder.UseSetting("Security:AllowedOrigins:0", "https://ops.omro.local");
            builder.UseSetting("Security:RateLimiting:AdminPermitLimit", adminPermitLimit.ToString());
            builder.UseSetting("Security:RateLimiting:AdminWindowSeconds", "60");

            builder.ConfigureServices(services =>
            {
                var massTransitDescriptors = services
                    .Where(d => d.ServiceType.Namespace?.StartsWith("MassTransit") == true ||
                                d.ImplementationType?.Namespace?.StartsWith("MassTransit") == true)
                    .ToList();
                foreach (var descriptor in massTransitDescriptors)
                {
                    services.Remove(descriptor);
                }

                services.AddMassTransitTestHarness();
            });
        });
    }
}
