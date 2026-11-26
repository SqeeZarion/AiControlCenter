using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using AiControlCenter.Orchestrator.Api;
using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using AiControlCenter.Orchestrator.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.Services.IntegrationTests;

public sealed partial class N8nGatewayWorkerE2eTests
{
    [Fact]
    public Task BomKeyFileAllowsOneSignedWorkflowCallback() => RunSignedScenarioAsync(false, false, bomKey: true);

    [Fact]
    public async Task WorkflowSignerMatchesKeyRingForBomLineEndingsAndRejectsEmptyMaterial()
    {
        var owner = Guid.NewGuid();
        var connection = Guid.NewGuid();
        ConfigureCallbackKeys(owner, connection);
        await using var scope = orchestrator!.Factory.Services.CreateAsyncScope();
        var ring = scope.ServiceProvider.GetRequiredService<N8nCallbackKeyRing>();
        var binding = new N8nCallbackBinding(Guid.NewGuid(), owner, connection, N8nCallbackEndpoints.Contract,
            "e2e-callback-key", 1);
        KeyEncodingCase[] cases =
        [
            new("plain", "", "", 96, false, true),
            new("LF", "", "\n", 96, false, true),
            new("CRLF", "", "\r\n", 96, false, true),
            new("BOM", "\uFEFF", "", 96, false, true),
            new("BOM+LF", "\uFEFF", "\n", 96, false, true),
            new("BOM+CRLF", "\uFEFF", "\r\n", 96, false, true),
            new("legacy-edge-whitespace", "\u0085 \t", "\r\n\u0085\u00A0", 96, false, true),
            new("interior-BOM", "", "", 96, true, true),
            new("second-BOM-is-key-material", "\uFEFF\uFEFF", "", 96, false, true),
            new("BOM-not-at-file-start", "\n\uFEFF", "", 96, false, true),
            new("empty", "", "", 0, false, false),
            new("BOM-only", "\uFEFF", "", 0, false, false),
            new("line-endings-only", "\r\n", new string('\n', 40), 0, false, false),
            new("31-bytes-after-BOM", "\uFEFF", "", 31, false, false),
        ];
        foreach (var item in cases)
        {
            var material = callbackSecret[..item.KeyLength];
            if (item.Interior) material = material.Insert(12, "\uFEFF");
            await File.WriteAllBytesAsync(Path.Combine(temporaryDirectory, "callback.key"),
                Encoding.UTF8.GetBytes(item.Prefix + material + item.Suffix));
            // Run the EXACT signer's Code node under the pinned n8n container's Node runtime.
            // Secret comes only from its synthetic environment, never command arguments/output.
            var executed = await n8n.ExecAsync(["node", "-e", """
                const fs=require('node:fs');
                const spec=JSON.parse(process.argv[1]);
                const base=JSON.parse(process.env.AICC_N8N_CALLBACK_KEYS_JSON)['e2e-callback-key']['1'];
                let material=base.slice(0,spec.keyLength);
                if(spec.interior) material=material.slice(0,12)+'\uFEFF'+material.slice(12);
                const selected=spec.prefix+material+spec.suffix;
                const code=JSON.parse(fs.readFileSync('/tmp/async-workflow.json','utf8')).nodes.find(n=>n.id==='async-result').parameters.jsCode;
                const request={contractVersion:'aicontrolcenter.n8n-async.v2',callbackCorrelationId:'synthetic',executionId:'synthetic',connectionId:'synthetic',callbackKeyReference:'e2e-callback-key',callbackKeyVersion:1,callbackUrl:'http://not-called.invalid'};
                try {
                  const result=new Function('$json','$execution','$env','require',code)({request},{id:'encoding-fixture'},{AICC_N8N_CALLBACK_KEYS_JSON:JSON.stringify({'e2e-callback-key':{'1':selected}})},require)[0].json;
                  console.log(JSON.stringify({accepted:true,payload:result.payload,timestamp:result.timestamp,signature:result.signature}));
                } catch(error) {
                  console.log(JSON.stringify({accepted:false,code:error.message==='callback_key_unavailable'?'callback_key_unavailable':'unexpected-signer-error'}));
                }
                """, JsonSerializer.Serialize(new { prefix = item.Prefix, suffix = item.Suffix, keyLength = item.KeyLength, interior = item.Interior })]);
            Assert.True(executed.ExitCode == 0, "Signer fixture failed; raw output suppressed.");
            using var response = JsonDocument.Parse(executed.Stdout); // In-memory only; never print signature/body.
            Assert.True(response.RootElement.GetProperty("accepted").GetBoolean() == item.Valid,
                "Signer key acceptance mismatch; key/signature/output suppressed.");
            if (item.Valid)
            {
                var pinned = await ring.BindCurrentAsync(owner, connection, default);
                Assert.Equal("e2e-callback-key", pinned.Reference);
                Assert.Equal(1, pinned.Version);
                var expectedKey = item.Name is "second-BOM-is-key-material" or "BOM-not-at-file-start"
                    ? "\uFEFF" + material : material;
                var timestamp = response.RootElement.GetProperty("timestamp").GetString()!;
                var payload = Encoding.UTF8.GetBytes(response.RootElement.GetProperty("payload").GetString()!);
                var signature = Convert.FromHexString(response.RootElement.GetProperty("signature").GetString()!);
                var expectedSignature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(expectedKey),
                    Encoding.ASCII.GetBytes(timestamp + ".").Concat(payload).ToArray());
                Assert.True(CryptographicOperations.FixedTimeEquals(expectedSignature, signature),
                    "Normalized key bytes changed; key/signature/output suppressed.");
                Assert.True(await ring.VerifyAsync(binding, response.RootElement.GetProperty("timestamp").GetString()!,
                    payload, signature, default),
                    "Signer/key-ring HMAC mismatch; key/signature/output suppressed.");
            }
            else
            {
                Assert.Equal("callback_key_unavailable", response.RootElement.GetProperty("code").GetString());
                await Assert.ThrowsAsync<N8nCallbackKeyUnavailableException>(() => ring.BindCurrentAsync(owner, connection, default));
            }
        }
        await using var db = new OrchestratorDbContext(Options<OrchestratorDbContext>("orchestrator"));
        Assert.Empty(await db.ExternalExecutions.ToArrayAsync());
        Assert.Empty(await db.Set<N8nCallbackReceipt>().ToArrayAsync());
        Assert.Empty(await AsyncExecutionsAsync());
        output.WriteLine("Exact workflow Code node/key-ring normalization: 10 valid variants (plain, LF, CRLF, optional leading BOM, legacy edges, retained interior/second/noninitial BOM), 4 rejected (empty, BOM-only, line-endings-only, 31 normalized bytes); no workflow dispatch or persisted binding/receipt; secret output suppressed.");
    }

    private sealed record KeyEncodingCase(string Name, string Prefix, string Suffix, int KeyLength, bool Interior, bool Valid);
}
