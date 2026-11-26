namespace AiControlCenter.Orchestrator.Api;

public sealed class N8nCallbackOptions
{
    public bool Enabled { get; set; }
    public List<N8nCallbackConnectionKeys> Connections { get; set; } = [];
    public bool IsValid() => !Enabled || Connections.Count > 0
        && Connections.Select(x => (x.OwnerUserId, x.ConnectionId)).Distinct().Count() == Connections.Count
        && Connections.Select(x => x.KeyReference).Distinct(StringComparer.Ordinal).Count() == Connections.Count
        && Connections.All(x => x.IsValid());
}

public sealed class N8nCallbackConnectionKeys
{
    public Guid OwnerUserId { get; set; }
    public Guid ConnectionId { get; set; }
    public string KeyReference { get; set; } = "";
    public int CurrentVersion { get; set; }
    public List<N8nCallbackKeyFile> Keys { get; set; } = [];
    public bool HasValidReference() => OwnerUserId != Guid.Empty && ConnectionId != Guid.Empty
        && KeyReference.Length is > 0 and <= 128 && KeyReference.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    public bool IsValid() => HasValidReference() && CurrentVersion > 0 && Keys.Any(x => x.Version == CurrentVersion)
        && Keys.Select(x => x.Version).Distinct().Count() == Keys.Count
        && Keys.All(x => x.Version > 0 && !string.IsNullOrWhiteSpace(x.SecretPath));
}

public sealed class N8nCallbackKeyFile
{
    public int Version { get; set; }
    public string SecretPath { get; set; } = "";
}
