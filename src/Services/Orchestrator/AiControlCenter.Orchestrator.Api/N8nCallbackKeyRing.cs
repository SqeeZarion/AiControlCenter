using System.Security.Cryptography;
using System.Text;
using AiControlCenter.Orchestrator.Application;

namespace AiControlCenter.Orchestrator.Api;

public sealed class N8nCallbackKeyRing(IConfiguration configuration) : IN8nCallbackKeyResolver
{
    public async Task<N8nCallbackKeyBinding> BindCurrentAsync(Guid ownerUserId, Guid connectionId, CancellationToken token)
    {
        var connection = ResolveConnection(ownerUserId, connectionId);
        var secret = await ReadAsync(connection, connection.KeyReference, connection.CurrentVersion, token);
        CryptographicOperations.ZeroMemory(secret);
        return new(connection.KeyReference, connection.CurrentVersion);
    }

    public async Task<bool> VerifyAsync(N8nCallbackBinding binding, string timestamp, byte[] body,
        byte[] signature, CancellationToken token)
    {
        var connection = ResolveConnection(binding.OwnerUserId, binding.ConnectionId, requireCurrent: false);
        // Never consult CurrentVersion here; only the reference/version committed with this execution.
        var secret = await ReadAsync(connection, binding.KeyReference, binding.KeyVersion, token);
        try
        {
            var prefix = Encoding.ASCII.GetBytes(timestamp + ".");
            var signed = new byte[prefix.Length + body.Length];
            prefix.CopyTo(signed, 0); body.CopyTo(signed, prefix.Length);
            return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(secret, signed), signature);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private N8nCallbackConnectionKeys ResolveConnection(Guid owner, Guid id, bool requireCurrent = true)
    {
        var options = configuration.GetSection("AgentRuntimes:N8nAsync").Get<N8nCallbackOptions>();
        var matches = options?.Enabled == true
            ? options.Connections.Where(x => x.OwnerUserId == owner && x.ConnectionId == id).Take(2).ToArray() : [];
        if (matches.Length != 1 || !matches[0].HasValidReference() || requireCurrent && !matches[0].IsValid())
            throw new N8nCallbackKeyUnavailableException();
        return matches[0];
    }

    private static async Task<byte[]> ReadAsync(N8nCallbackConnectionKeys connection, string reference,
        int version, CancellationToken token)
    {
        if (!string.Equals(connection.KeyReference, reference, StringComparison.Ordinal) || version <= 0)
            throw new N8nCallbackKeyUnavailableException();
        var matches = connection.Keys.Where(x => x.Version == version).Take(2).ToArray();
        if (matches.Length != 1) throw new N8nCallbackKeyUnavailableException();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await using var file = new FileStream(matches[0].SecretPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 4096) throw new N8nCallbackKeyUnavailableException();
            using var bounded = new MemoryStream();
            var buffer = new byte[1024];
            int read;
            while ((read = await file.ReadAsync(buffer, deadline.Token)) > 0)
            {
                if (bounded.Length + read > 4096) throw new N8nCallbackKeyUnavailableException();
                bounded.Write(buffer, 0, read);
            }
            var text = new UTF8Encoding(false, true).GetString(bounded.ToArray());
            // Shared with the v2 signer: skip ONE BOM only at file position zero, then
            // strip this explicit edge-whitespace set (including LF/CRLF). Interior bytes,
            // a second BOM and a BOM exposed by whitespace removal remain key material.
            var start = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;
            var end = text.Length;
            while (start < end && IsKeyEdgeWhitespace(text[start])) start++;
            while (end > start && IsKeyEdgeWhitespace(text[end - 1])) end--;
            var secret = Encoding.UTF8.GetBytes(text[start..end]);
            if (secret.Length is < 32 or > 4096)
            { CryptographicOperations.ZeroMemory(secret); throw new N8nCallbackKeyUnavailableException(); }
            return secret;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        { throw new N8nCallbackKeyUnavailableException(); }
    }

    // Explicitly preserves the previous .NET whitespace normalization for non-BOM keys;
    // JavaScript trim() has a different set. Keep the workflow predicate's code-point set identical.
    private static bool IsKeyEdgeWhitespace(char value) => value is >= '\u0009' and <= '\u000D'
        or '\u0020' or '\u0085' or '\u00A0' or '\u1680' or >= '\u2000' and <= '\u200A'
        or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000';
}
