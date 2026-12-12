// Test-only onboarding via official SDK + host approval, never part of application transport.
import fs from "node:fs";
import crypto from "node:crypto";
import { execFileSync } from "node:child_process";
const phase = process.argv[2],
  root = phase === "prepare" ? (process.argv[3] ?? "/fixture") : "/fixture";
const read = (n) => JSON.parse(fs.readFileSync(root + "/" + n, "utf8"));
const write = (n, v) =>
  fs.writeFileSync(root + "/" + n, JSON.stringify(v), { mode: 0o600 });
const ensure = (x, code) => {
  if (!x) throw Object.assign(new Error("fixture failed"), { code });
};
try {
  if (phase === "prepare") {
    const settings = Object.fromEntries(
      ["gatewayToken", "backendKey", "controlKey", "databasePassword"].map(
        (k) => [k, crypto.randomBytes(32).toString("hex")],
      ),
    );
    // Synthetic instruction sentinels. Only boolean role assertions leave the backend.
    settings.baseInstructions = "AICC_PREPARED_AGENT_SYSTEM_RULE_20261103";
    settings.additionalInstructions = "AICC_ADDITIONAL_SYSTEM_RULE_20261103";
    settings.userInput = "AICC_USER_INPUT_ONLY_20261103";
    write("settings.json", settings);
    write("gateway.seed.json", {
      gateway: {
        mode: "local",
        bind: "lan",
        port: 18789,
        auth: { mode: "token", token: settings.gatewayToken },
        tls: {
          enabled: true,
          autoGenerate: false,
          certPath: "/home/node/.openclaw/tls/server.crt",
          keyPath: "/home/node/.openclaw/tls/server.key",
        },
        controlUi: { enabled: false },
      },
      agents: {
        defaults: {
          workspace: "/home/node/.openclaw/workspace",
          skipBootstrap: true,
          timeoutSeconds: 90,
          heartbeat: { every: "0m" },
          model: { primary: "local/fixture-openclaw-no-ai", fallbacks: [] },
          models: { "local/fixture-openclaw-no-ai": {} },
        },
      },
      models: {
        mode: "replace",
        providers: {
          local: {
            baseUrl: "http://local-backend:9000/v1",
            apiKey: settings.backendKey,
            api: "openai-completions",
            models: [
              {
                id: "fixture-openclaw-no-ai",
                name: "Fixed local test response",
                reasoning: false,
                input: ["text"],
                contextWindow: 32768,
                maxTokens: 512,
                cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 },
                compat: { supportsTools: false },
              },
            ],
          },
        },
      },
      logging: { audit: { enabled: true, executionIdentity: true } },
      tools: { deny: ["*"] },
      cron: { enabled: false },
      browser: { enabled: false },
      diagnostics: { enabled: false },
      channels: {},
    });
    write("client.seed.json", {
      gateway: {
        mode: "remote",
        remote: { url: "wss://gateway:18789", transport: "direct" },
      },
    });
    console.log(JSON.stringify({ prepared: true }));
  } else if (phase === "init") {
    for (const name of ["gateway", "client"]) {
      const state = "/" + name + "-state";
      fs.chownSync(state, 0, 0);
      fs.mkdirSync(state + "/workspace", { recursive: true });
      fs.copyFileSync(
        root + "/" + name + ".seed.json",
        state + "/openclaw.json",
      );
      fs.chmodSync(state + "/openclaw.json", 0o600);
      fs.chownSync(state + "/workspace", 1000, 1000);
      fs.chownSync(state + "/openclaw.json", 1000, 1000);
      if (name === "gateway") {
        fs.writeFileSync(
          state + "/workspace/AGENTS.md",
          "# Prepared agent rules\n" +
            read("settings.json").baseInstructions +
            "\n",
          { mode: 0o600 },
        );
        fs.chownSync(state + "/workspace/AGENTS.md", 1000, 1000);
        fs.mkdirSync(state + "/tls", { recursive: true });
        execFileSync(
          "openssl",
          [
            "req",
            "-x509",
            "-newkey",
            "rsa:2048",
            "-nodes",
            "-keyout",
            state + "/tls/server.key",
            "-out",
            state + "/tls/server.crt",
            "-days",
            "2",
            "-subj",
            "/CN=gateway",
            "-addext",
            "subjectAltName=DNS:gateway",
          ],
          { stdio: "ignore" },
        );
        fs.chmodSync(state + "/tls/server.key", 0o600);
        for (const p of ["tls", "tls/server.key", "tls/server.crt"])
          fs.chownSync(state + "/" + p, 1000, 1000);
        write("tls-pin.json", {
          fingerprint: new crypto.X509Certificate(
            fs.readFileSync(state + "/tls/server.crt"),
          ).fingerprint256,
        });
      }
      fs.chownSync(state, 1000, 1000);
    }
    for (const f of fs.readdirSync(root))
      if (fs.statSync(root + "/" + f).isFile())
        fs.chmodSync(root + "/" + f, 0o644);
    fs.chmodSync(root, 0o777);
    if (fs.existsSync("/transport-state")) {
      fs.chownSync("/transport-state", 1000, 1000);
      fs.chmodSync("/transport-state", 0o700);
      for (const f of fs.readdirSync("/transport-state")) {
        fs.chownSync("/transport-state/" + f, 1000, 1000);
        fs.chmodSync("/transport-state/" + f, 0o600);
      }
    }
    console.log(JSON.stringify({ initialized: true }));
  } else if (phase === "enroll" || phase === "export") {
    const { t: GatewayClient } = await import("/app/dist/client-CV3aBhuW.mjs");
    const { r: loadIdentity } =
      await import("/app/dist/device-identity-async-BBs_AIYT.mjs");
    const settings = read("settings.json"),
      pin = read("tls-pin.json").fingerprint;
    let resolve, reject;
    const ready = new Promise((a, b) => {
      resolve = a;
      reject = b;
    });
    const client = new GatewayClient({
      url: "wss://gateway:18789",
      tlsFingerprint: pin,
      clientName: "gateway-client",
      clientVersion: "2026.11.3",
      platform: "linux",
      deviceFamily: "server",
      mode: "backend",
      role: "operator",
      scopes: ["operator.read", "operator.write"],
      minProtocol: 4,
      maxProtocol: 4,
      token: settings.gatewayToken,
      onHelloOk: resolve,
      onConnectError: reject,
    });
    client.start();
    try {
      const hello = await ready;
      ensure(
        phase === "export" &&
          hello.protocol === 4 &&
          hello.auth?.role === "operator" &&
          hello.auth?.deviceToken,
        "paired_token_missing",
      );
      ensure(
        JSON.stringify([...hello.auth.scopes].sort()) ===
          JSON.stringify(["operator.read", "operator.write"]),
        "unexpected_scope",
      );
      const identity = await loadIdentity(),
        seed = crypto
          .createPrivateKey(identity.privateKeyPem)
          .export({ format: "jwk" }).d;
      write("paired.json", {
        PrivateSeedBase64: Buffer.from(seed, "base64url").toString("base64"),
        DeviceToken: hello.auth.deviceToken,
        Scopes: ["operator.read", "operator.write"],
      });
      console.log(
        JSON.stringify({
          paired: true,
          protocol: hello.protocol,
          scopes: hello.auth.scopes,
        }),
      );
    } catch (error) {
      ensure(
        phase === "enroll" && error?.details?.code === "PAIRING_REQUIRED",
        "pairing_not_requested",
      );
      console.log(
        JSON.stringify({
          pairingRequired: true,
          requestId: error.details.requestId,
        }),
      );
    } finally {
      await client.stopAndWait();
    }
  } else if (phase === "approve") {
    ensure(/^[a-zA-Z0-9-]+$/.test(process.argv[3] ?? ""), "request_id_invalid");
    execFileSync(
      "node",
      ["/app/openclaw.mjs", "devices", "approve", process.argv[3], "--json"],
      { stdio: ["ignore", "pipe", "pipe"] },
    );
    console.log(JSON.stringify({ approved: true }));
  } else if (phase === "interop") {
    const { n: canonicalV3 } =
      await import("/app/dist/device-auth-BT2rF0Jc.mjs");
    // The canonical proof contains the synthetic device token: never export it
    // to the shared fixture directory or include it in evidence artifacts.
    const privateRoot = "/transport-state",
      privateDirectory = fs.statSync(privateRoot);
    ensure(
      privateDirectory.uid === process.getuid() &&
        (privateDirectory.mode & 0o077) === 0,
      "proof_directory_not_private",
    );
    ensure(!fs.existsSync(root + "/proof.json"), "proof_in_public_fixture");
    const paired = read("paired.json"),
      proof = JSON.parse(fs.readFileSync(privateRoot + "/proof.json", "utf8"));
    const expected = canonicalV3({
      deviceId: proof.deviceId,
      clientId: "gateway-client",
      clientMode: "backend",
      role: "operator",
      scopes: paired.Scopes,
      signedAtMs: 123456789,
      token: paired.DeviceToken,
      nonce: "fixture-interop-nonce",
      platform: "linux",
      deviceFamily: "server",
    });
    const key = crypto.createPublicKey({
      key: Buffer.concat([
        Buffer.from("302a300506032b6570032100", "hex"),
        Buffer.from(proof.publicKey, "base64url"),
      ]),
      format: "der",
      type: "spki",
    });
    ensure(
      expected === proof.canonical &&
        crypto.verify(
          null,
          Buffer.from(expected),
          key,
          Buffer.from(proof.signature, "base64url"),
        ),
      "ed25519_interop_failed",
    );
    console.log(
      JSON.stringify({
        canonicalMatchesPinnedUpstream: true,
        proofReadFromPrivateDirectory: true,
        proofAbsentFromPublicFixture: true,
        proofReaderUid: process.getuid(),
        nodeVerifiedDotNetSignature: true,
      }),
    );
  } else if (phase === "count") {
    const { DatabaseSync } = await import("node:sqlite");
    const db = new DatabaseSync("/home/node/.openclaw/state/openclaw.sqlite", {
      readOnly: true,
    });
    const exists = db
      .prepare(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='execution_identity_contexts'",
      )
      .get();
    const rows = exists
      ? db
          .prepare(
            "SELECT DISTINCT run_id FROM execution_identity_contexts WHERE run_id IS NOT NULL",
          )
          .all()
      : [];
    db.close();
    console.log(
      JSON.stringify({
        upstreamRuns: rows.map((x) => x.run_id),
        count: rows.length,
      }),
    );
  } else
    throw Object.assign(new Error("fixture failed"), { code: "unknown_phase" });
} catch (error) {
  console.log(
    JSON.stringify({
      fixtureFailed: true,
      code:
        typeof error.code === "string" && /^[a-z_]+$/.test(error.code)
          ? error.code
          : "setup_failed",
    }),
  );
  process.exitCode = 1;
}
