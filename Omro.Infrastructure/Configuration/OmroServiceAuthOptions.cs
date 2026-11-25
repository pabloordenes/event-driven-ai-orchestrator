namespace Omro.Infrastructure.Configuration;

public class OmroServiceAuthOptions
{
    public const string SectionName = "ServiceAuth";

    public string Issuer { get; set; } = "omro-orchestrator";
    public string Audience { get; set; } = string.Empty;
    public string Role { get; set; } = "omro_service";
    public string KeyId { get; set; } = "omro-default-v1";
    public int TokenLifetimeSeconds { get; set; } = 300;
    public bool AllowEphemeralKey { get; set; } = false;
    public string PrivateKeyPath { get; set; } = string.Empty;
    public string PrivateKeyContent { get; set; } = string.Empty;
}
