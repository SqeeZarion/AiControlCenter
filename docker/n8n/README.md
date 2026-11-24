# AiControlCenter n8n runtime workflow

The pinned `docker.n8n.io/n8nio/n8n:2.47.5` container exposes its local editor only at
`http://localhost:5678`. Inside Compose, Integrations reaches it through
`http://n8n:5678`; n8n is isolated on the `runtime-adapters` network and has no Docker-network
route to the AiControlCenter PostgreSQL or RabbitMQ services.

`workflows/aicontrolcenter-n8n-webhook-v1.json` is a deterministic, no-AI workflow for
`aicontrolcenter.n8n-webhook.v1`. It validates the request envelope and returns the real
`$execution.id` from n8n. It has no outbound nodes and performs no external side effects.

## Local secret setup

Set the following only in the ignored `.env` file:

```dotenv
N8N_ENCRYPTION_KEY=<32-or-more-random-characters>
N8N_INSTANCE_OWNER_EMAIL=n8n-admin@localhost.invalid
N8N_INSTANCE_OWNER_FIRST_NAME=AiControlCenter
N8N_INSTANCE_OWNER_LAST_NAME=Administrator
N8N_INSTANCE_OWNER_PASSWORD_HASH=<bcrypt-hash-of-the-local-owner-password>
N8N_AICONTROLCENTER_WEBHOOK_SECRET=<48-random-bytes-as-Base64URL>
```

The password hash is required by n8n 2.x; a plaintext owner password is not accepted. Never
commit either the hash, the source password, the encryption key, or the webhook secret.

## Import and publish

1. Start n8n and wait for `http://localhost:5678/healthz/readiness`.
2. Create an n8n **JWT Auth** credential named `AiControlCenter runtime webhook JWT v1`
   with ID `AiCCN8nJwtV1`, key type `Passphrase`, algorithm `HS256`, and secret
   `<N8N_AICONTROLCENTER_WEBHOOK_SECRET>`. AiControlCenter sends a one-minute signed JWT;
   it never sends the signing secret itself.
3. Import `workflows/aicontrolcenter-n8n-webhook-v1.json`.
4. Publish workflow ID `AiCCN8nWebhookV1` (n8n 2.x uses publish/unpublish rather than the
   legacy active flag).
5. In AiControlCenter create an owner-scoped n8n runtime connection:

```text
Endpoint: http://n8n:5678
Secret: <the same N8N_AICONTROLCENTER_WEBHOOK_SECRET>
Configuration: {"contract":"aicontrolcenter.n8n-webhook.v1","webhookPath":"webhook/aicontrolcenter-agent-v1"}
```

The secret is write-only in both products. n8n encrypts the JWT Auth credential with
`N8N_ENCRYPTION_KEY`; AiControlCenter encrypts its copy with the Integrations Data Protection
key ring. Production webhook URLs contain no secret. n8n validates the HS256 signature through
its official JWT credential path instead of comparing a raw bearer secret.

## Experimental, default deny and controlled admission

The stock webhook contract does not provide durable pre-execution deduplication. Two
concurrent requests with the same key produced two real upstream executions (`8`, `9`).
By default the adapter advertises `Experimental=true`, `VerifiedContract=false` and
`SupportsIdempotency=false`; legacy Healthy connections are also blocked.
Integrations now has a PostgreSQL durable admission decorator before HTTP dispatch, keyed by
owner, connection and idempotency key, with content-hash conflict detection and persisted result
replay. A specific owner/connection can now receive an Admin-approved, persisted controlled
grant only after server-side inspection of the active published JWT workflow against the embedded
template. The inspection API key is deployment-controlled, read-only (`workflow:read`) and separate
from the write-only JWT signing secret. Health or a claimed version cannot issue a grant.
`Experimental=true` and `SupportsIdempotency=false` remain; only the approved connection may report
`VerifiedContract=true`/`ControlledExecutionEnabled=true`. See the
[grant/revoke runbook and dispatch race boundary](../../docs/architecture/agent-runtime-adapters.md#контрольований-допуск-n8n--22-листопада-2026) and
[durable admission](../../docs/architecture/agent-runtime-adapters.md#durable-admission-до-n8n-http-dispatch--20-листопада-2026).
Never enable retry/fallback/Resume for an ambiguous outcome. Keep admission tombstones: they
are not leases and cannot be automatically expired/reclaimed. This is not exactly-once.

The opt-in diagnostic `scripts/verification/Test-N8nWebhookConcurrency.ps1
-ConfirmDeterministicWorkflow` sends only two local deterministic requests and prints safe
execution metadata. It bypasses Integrations admission and does not prove its deduplication;
do not use it for acceptance of the new guard. Automated isolated tests exercise the production
DI adapter and independently count real n8n executions; they do not touch the standard stack.
