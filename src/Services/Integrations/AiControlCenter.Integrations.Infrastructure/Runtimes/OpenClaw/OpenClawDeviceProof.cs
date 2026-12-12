using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

internal static class OpenClawDeviceProof
{
    public static byte[] PublicKey(byte[] seed) => new Ed25519PrivateKeyParameters(seed, 0).GeneratePublicKey().GetEncoded();
    public static string DeviceId(byte[] seed) => Convert.ToHexString(SHA256.HashData(PublicKey(seed))).ToLowerInvariant();
    // Pinned upstream buildDeviceAuthPayloadV3. Fixed ASCII metadata avoids cross-language trim/case ambiguity.
    public static string Canonical(string deviceId, long signedAt, string token, string nonce) => string.Join('|',
        "v3", deviceId, "gateway-client", "backend", "operator", "operator.read,operator.write",
        signedAt.ToString(System.Globalization.CultureInfo.InvariantCulture), token, nonce, "linux", "server");
    public static string Sign(byte[] seed, string payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        try
        {
            var signer = new Ed25519Signer();
            signer.Init(true, new Ed25519PrivateKeyParameters(seed, 0));
            signer.BlockUpdate(bytes, 0, bytes.Length);
            return Base64Url(signer.GenerateSignature());
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
