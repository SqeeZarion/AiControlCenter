using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiControlCenter.Integrations.Application;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record OpenClawProfileConfiguration(string ContractVersion, int ProtocolVersion, string AgentId,
    string InstructionMode, string TlsPolicy, string? TlsSha256)
{
    public const string Contract = "aicontrolcenter.openclaw.connection.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    public static OpenClawProfileConfiguration Parse(string json)
    {
        try
        {
            var profile = JsonSerializer.Deserialize<OpenClawProfileConfiguration>(json, JsonOptions)
                ?? throw new JsonException();
            profile.Validate();
            return profile;
        }
        catch (JsonException) { throw new OpenClawConnectionException("openclaw_profile_invalid", 400); }
    }
    public void Validate()
    {
        if (ContractVersion != Contract || ProtocolVersion != 4 || InstructionMode != "AdditionalSystemInstructions"
            || string.IsNullOrWhiteSpace(AgentId) || AgentId.Length > 64
            || !char.IsAsciiLetterOrDigit(AgentId[0]) || AgentId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            || AgentId.Any(char.IsAsciiLetterUpper)
            || (TlsPolicy == "SystemTrust" ? TlsSha256 is not null
                : TlsPolicy != "PinnedCertificate" || TlsSha256?.Length != 64 || !TlsSha256.All(Uri.IsHexDigit)))
            throw new OpenClawConnectionException("openclaw_profile_invalid", 400);
    }
}

public sealed record SetOpenClawProfileCommand(string Endpoint, OpenClawProfileConfiguration Configuration, uint Version);
public sealed record ImportOpenClawDeviceCommand(string PrivateSeedBase64, string DeviceToken, int ProfileRevision)
{
    public override string ToString() => "[OpenClaw paired-device import: material suppressed]";
}
public sealed record OpenClawProfileDto(Guid ConnectionId, string Endpoint, int ProfileRevision, uint Version,
    OpenClawProfileConfiguration Configuration, int? CredentialVersion, bool CredentialsMatchProfile,
    DateTimeOffset? CredentialValidatedAt, bool VerifiedContract = false, bool SupportsStart = false);

public interface IOpenClawConnectionManagement
{
    Task<OpenClawProfileDto> GetAsync(Guid owner, Guid connection, CancellationToken token);
    Task<OpenClawProfileDto> SetProfileAsync(Guid owner, Guid connection, SetOpenClawProfileCommand command, CancellationToken token);
    Task<OpenClawProfileDto> ImportAsync(Guid owner, Guid connection, ImportOpenClawDeviceCommand command, CancellationToken token);
    Task<OpenClawProfileDto> VerifyStoredAsync(Guid owner, Guid connection, CancellationToken token);
}

public sealed class OpenClawConnectionException(string code, int statusCode = 409)
    : Exception("OpenClaw connection operation failed; inspect the safe code.")
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}
