using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Omro.Application.Interfaces;
using Omro.Application.Tenants;
using Omro.Domain.Tenants;
using Omro.Infrastructure.Configuration;
using Omro.Infrastructure.Security;

namespace Omro.Domain.Tests.Security;

public class OmroTokenServiceHardeningTests
{
    [Fact]
    public void GenerateToken_ShouldAlwaysEmitKidRs256ShortTtlAndMinimalClaims()
    {
        using var rsa = RSA.Create(2048);
        var privatePem = rsa.ExportRSAPrivateKeyPem();
        var tenantId = Guid.NewGuid();

        using var service = new OmroTokenService(
            Options.Create(new OmroServiceAuthOptions
            {
                Issuer = "omro-orchestrator",
                Audience = "tenant-api",
                Role = "omro_service",
                KeyId = "omro-prod-v1",
                TokenLifetimeSeconds = 9999, // Debe acotarse a <= 300s
                PrivateKeyContent = privatePem
            }),
            NullLogger<OmroTokenService>.Instance);

        var defaultToken = service.GenerateToken();
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var defaultJwt = handler.ReadJwtToken(defaultToken);

        defaultJwt.Header.Alg.Should().Be(SecurityAlgorithms.RsaSha256);
        defaultJwt.Header.Kid.Should().Be("omro-prod-v1");
        (defaultJwt.ValidTo - defaultJwt.ValidFrom).TotalSeconds.Should().BeLessThanOrEqualTo(300);
        defaultJwt.Claims.Select(c => c.Type).Should().Contain(["role", "jti", "iss", "aud"]);
        defaultJwt.Claims.Select(c => c.Type).Should().NotContain("tid");

        var scopedToken = service.GenerateToken(
            "omro-orchestrator",
            "tenant-api",
            "omro_service",
            tenantId: tenantId,
            keyId: "omro-prod-v2");
        var scopedJwt = handler.ReadJwtToken(scopedToken);
        scopedJwt.Header.Kid.Should().Be("omro-prod-v2");
        scopedJwt.Claims.First(c => c.Type == "tid").Value.Should().Be(tenantId.ToString());
    }

    [Fact]
    public void Constructor_ShouldNeverFallbackToAiServicePrivateKey()
    {
        using var aiRsa = RSA.Create(2048);
        var aiPrivatePem = aiRsa.ExportRSAPrivateKeyPem();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AiService:PrivateKeyContent"] = aiPrivatePem
            })
            .Build();

        using var service = new OmroTokenService(
            Options.Create(new OmroServiceAuthOptions()),
            NullLogger<OmroTokenService>.Instance,
            config);

        var token = service.GenerateToken();
        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };

        Action validateAgainstAiKey = () => handler.ValidateToken(
            token,
            new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new RsaSecurityKey(aiRsa),
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateLifetime = false
            },
            out _);

        validateAgainstAiKey.Should().Throw<SecurityTokenInvalidSignatureException>();
    }

    [Fact]
    public void Constructor_InProductionWithoutConfiguredKey_ShouldFailFast()
    {
        var prodEnv = new FakeHostEnvironment(Environments.Production);

        Action act = () =>
        {
            using var _ = new OmroTokenService(
                Options.Create(new OmroServiceAuthOptions()),
                NullLogger<OmroTokenService>.Instance,
                configuration: null,
                hostEnvironment: prodEnv);
        };

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*ServiceAuth:PrivateKeyContent*obligatorio*");
    }

    [Fact]
    public void Services_WhenProvidedWeakRsaKeyUnder2048Bits_ShouldReject()
    {
        using var weakRsa = RSA.Create(1024);
        var weakPem = weakRsa.ExportRSAPrivateKeyPem();

        Action tokenServiceAct = () =>
        {
            using var _ = new OmroTokenService(
                Options.Create(new OmroServiceAuthOptions { PrivateKeyContent = weakPem }),
                NullLogger<OmroTokenService>.Instance);
        };

        tokenServiceAct.Should().Throw<InvalidOperationException>()
            .WithMessage("*2048 bits*");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TenantSecrets:weak-key"] = weakPem
            })
            .Build();

        using var signer = new TenantAuthSigner(new ConfigurationSecretResolver(config));
        var tenant = CreateTenant(
            Guid.NewGuid(),
            new TenantAuthProfile(TenantAuthScheme.Rs256Jwt, "omro-orchestrator", "tenant-api", "omro_service", "weak-key", null, null));

        Action signerAct = () => signer.Sign(new TenantSigningContext(
            tenant,
            "POST",
            new Uri("https://tenant.example/hook"),
            Encoding.UTF8.GetBytes("{}"),
            DateTimeOffset.UtcNow));

        signerAct.Should().Throw<TenantAuthConfigurationException>()
            .WithMessage("*2048 bits*");
    }

    [Fact]
    public void TenantAuthSigner_WhenCustomKeyHasNoKid_ShouldEmitDeterministicSha256Kid()
    {
        using var customRsa = RSA.Create(2048);
        var pem = customRsa.ExportRSAPrivateKeyPem();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TenantSecrets:tenant-key-1"] = pem
            })
            .Build();

        using var signer = new TenantAuthSigner(new ConfigurationSecretResolver(config));
        var tenant = CreateTenant(
            Guid.NewGuid(),
            new TenantAuthProfile(TenantAuthScheme.Rs256Jwt, "omro-orchestrator", "tenant-api", "omro_service", "tenant-key-1", null, null));

        var headers = signer.Sign(new TenantSigningContext(
            tenant,
            "POST",
            new Uri("https://tenant.example/hook"),
            Encoding.UTF8.GetBytes("{}"),
            DateTimeOffset.UtcNow));

        var handler = new JwtSecurityTokenHandler { MapInboundClaims = false };
        var jwt = handler.ReadJwtToken(headers.BearerToken);
        jwt.Header.Kid.Should().StartWith("sha256-");
        jwt.Header.Kid.Should().HaveLength("sha256-".Length + 16);
    }

    private static TenantConfiguration CreateTenant(Guid tenantId, TenantAuthProfile auth) =>
        new(
            TenantId: tenantId,
            TenantSlug: "test-tenant",
            DisplayName: "Test Tenant",
            IsActive: true,
            BasePromptContext: "Prompt",
            AutonomousExecutionEnabled: false,
            FeatureFlags: new Dictionary<string, JsonElement>(),
            HitlProposalTtlMinutes: 180,
            HitlProposalMinLeadMinutes: 60,
            DedupWindowMinutes: 60,
            AllowedOrigins: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "https://tenant.example" },
            Auth: auth,
            MaxPayloadBytes: 65536,
            EgressTimeoutSeconds: 15,
            LlmSettings: new TenantLlmSettings(),
            ConfigVersion: 1,
            Actions: new Dictionary<string, TenantActionDescriptor>(),
            Policies: new Dictionary<string, TenantPolicyDescriptor>());

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Omro.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
