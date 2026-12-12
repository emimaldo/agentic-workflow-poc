# AgenticWorkflowPoC

Last updated: 2026-12-12

Official companion Proof of Concept for the book **"Building Enterprise Agentic Workflows in .NET"**.

Description
-----------
A deterministic agentic router on .NET 10: the LLM is used strictly as a **semantic parser** that turns a free-text
transfer instruction into a schema-constrained JSON payload. Deterministic C# code owns everything else:
authentication, the tenant context, validation, routing, Human-in-the-Loop (HITL) suspension, re-evaluation and
atomic persistence. Tool calling is disabled (`ChatToolMode.None`); `ChatToolMode.Auto` is never used.

Reference scenario (FinTech)
----------------------------
A tenant writes *"Transfer 12500.00 EUR to DE89 3704 0044 0532 0130 00"*.

1. **Extraction (Ch. 2)** — MEAI/MAF asks the model for `TransferRequestPayload { destinationAccount, amount, currency }`
   using `ChatResponseFormat.ForJsonSchema<T>()`, temperature 0 and no tools.
2. **Validation (Ch. 2)** — `IExtractionValidator<EnrichedTransferCommand>` applies four layers:
   schema (unknown keys rejected) → invariants (IBAN mod-97, ISO 4217 minor units) → grounding (IBAN and amount must
   literally appear in the request; ambiguous `12.500` is rejected, not guessed) → tenant limits.
   The `TenantId` and the **source account** come from the authenticated tenant context, never from the model.
3. **Closed routing (Ch. 2–3)** — `200` executed · `202 Accepted` + `Location` suspended for review · `422` rejected
   (`application/problem+json` with typed codes).
4. **HITL (Ch. 3)** — above the tenant threshold (default 10,000) the plugin mutates the request-scoped `IHitlState`;
   the immutable `SerializedContext` is persisted **before** the 202 is returned.
5. **Resume (Ch. 3)** — an operator (`RequireAdminRole`) approves; the approval is stored atomically (CAS + audit),
   then a `ResumedWorkflowEvent` is written to a bounded `Channel` (`BoundedChannelFullMode.Wait`) to wake the worker.
6. **Bounded Re-evaluation (Ch. 3)** — before debiting, the worker re-runs the same deterministic rules against fresh
   ledger state (balance, freeze, blocked beneficiary, daily limit, current tenant policy). If the world changed, the
   session ends `Invalidated` and nothing is executed. No LLM call happens on this path.
7. **Atomic execution** — one `SERIALIZABLE` transaction with `UPDLOCK, HOLDLOCK`: account lock, idempotency by
   operation id, final guards, debit and transfer record.
8. **State offload (Ch. 4)** — every outcome publishes an immutable `AgentStatePayload` (with its `TenantId`, never the
   prompt) to a bounded `Channel` and returns. `AgentStateDrainWorker` drains it in batches into
   `dbo.AgentWorkflowStates` with a fenced upsert (the generation comes from the lifecycle stage, so a late payload
   never moves a session backwards), through a Polly v8 pipeline (retry, circuit breaker, timeout). A payload that
   cannot be written goes to `dlq.AgentStateDeadLetters`; if SQL Server is down, the batch is retained and producers
   wait. HITL suspensions and transfers are **not** offloaded: they stay synchronous.
9. **Tenant isolation in SQL (Ch. 4)** — `IDbConnectionFactory` pins the tenant in `SESSION_CONTEXT` (read-only) and
   Row-Level Security filters and blocks every tenant table. The HITL work-queue claim is the only cross-tenant query,
   with a scope valid on `dbo.HitlSessions` alone.
10. **Semantic observability (Ch. 5)** — `TenantTelemetryChatClient`, a `DelegatingChatClient` in the MEAI pipeline,
    gives every model call a span with the OpenTelemetry GenAI attributes (model, tokens, `prompt.version`) and
    `tenant.id`, and counts `ai.semantic.token.usage` per tenant. The tenant travels in
    `ChatOptions.AdditionalProperties` and is removed before the call reaches the model. `AgentService` opens the
    business span with the closed outcome. The suspension's W3C `traceparent` is stored with the HITL session, so the
    worker's execution continues the same trace hours later and links the operator's resume request. No span carries
    the prompt, the model output, an IBAN or an amount.

Repository structure
--------------------
- `src/AgenticWorkflowPoC.Api` — controllers, router (`AgentService`), extraction validator, telemetry middleware, HITL worker, state channel and drain worker, DI.
- `src/AgenticWorkflowPoC.Plugins` — `FinancialTransferPlugin`, `TransferPolicy`, `IHitlState`, ledger contracts.
- `src/AgenticWorkflowPoC.Core` — entities (`TransferRequestPayload`, `EnrichedTransferCommand`, `HitlSession`, `AgentStatePayload`, `TenantPolicy`) and interfaces.
- `src/AgenticWorkflowPoC.Infrastructure` — Dapper + T-SQL persistence (`IDbConnectionFactory`, `SqlLedger`, `SqlHitlSessionRepository`, `SqlAgentStateStore`).
- `tests/AgenticWorkflowPoC.Tests` — zero-token unit/E2E tests (`FakeChatClient`) and SQL Server tests (Testcontainers).

Requirements
------------
- .NET 10 SDK
- (Optional) Docker — enables the SQL Server integration tests; they are skipped without it.
- (Optional) Ollama at `http://localhost:11434` (e.g. `llama3.1`) and SQL Server for real, durable runs.

Quickstart (zero-token, in-memory)
----------------------------------
```bash
dotnet test AgenticWorkflowPoC.sln
```

```bash
export API_KEY='replace-with-a-local-secret'
export Authentication__ApiKeys__0__Key="$API_KEY"
export Authentication__ApiKeys__0__TenantId='tenant-local'
export Authentication__ApiKeys__0__Role='Admin'
./scripts/run-dev.sh
```

`run-dev.sh` enables `USE_FAKE_CHAT=true` (deterministic model, in-memory HITL store and ledger) and passes a dev
tenant policy for `tenant-local` (operating account `OPS-EUR-001`, 50,000 EUR). The fake model always answers with a
12,500.00 EUR transfer to `DE89370400440532013000` (set `FAKE_HIGH_VALUE_TRANSFER=false` for 250.00 EUR), so prompts
must contain those literals to pass grounding. **In-memory mode is not durable across restarts.**

Example requests
----------------
Invoke — suspended for review (HTTP 202 + `Location`):

```bash
curl -i -X POST http://localhost:5002/api/agent/invoke \
  -H "X-Api-Key: $API_KEY" -H "Content-Type: application/json" \
  -d '{"sessionId":"7e0d34ab-41cd-4f87-b6d2-ef1328c17939","prompt":"Transfer 12500.00 EUR to DE89 3704 0044 0532 0130 00"}'
```

```http
HTTP/1.1 202 Accepted
Location: http://localhost:5002/api/v1/tenants/tenant-local/sessions/7e0d34ab-41cd-4f87-b6d2-ef1328c17939

{"sessionId":"7e0d34ab-...","status":"Suspended","message":"Transfer of 12,500.00 EUR exceeds the approval threshold of 10,000.00; manual sign-off required."}
```

Poll the session, then approve it as an operator:

```bash
curl -s http://localhost:5002/api/v1/tenants/tenant-local/sessions/7e0d34ab-41cd-4f87-b6d2-ef1328c17939 \
  -H "X-Api-Key: $API_KEY"
```

```bash
curl -i -X POST http://localhost:5002/api/v1/tenants/tenant-local/sessions/7e0d34ab-41cd-4f87-b6d2-ef1328c17939/resume \
  -H "X-Api-Key: $API_KEY" -H "Content-Type: application/json" -d '{"isApproved":true}'
```

The session moves `PendingReview → Approved → Processing → Completed` (or `Invalidated` with an `invalidationReason`
if re-evaluation fails). A hallucinated field, an ungrounded IBAN/amount, or insufficient funds returns `422`:

```json
{"status":422,"title":"The request was rejected by deterministic validation.","errors":[{"code":"Ungrounded","message":"The amount does not appear in the request."}]}
```

SQL Server (durable mode)
-------------------------
- Fresh database: run `schema.sql`, then `scripts/seed-dev.sql` for dev data.
- Upgrading an existing database: apply `scripts/001-…` (if `dbo.HitlSessions` is missing), `scripts/002-…`,
  `scripts/003-fintech-ledger.sql` (creates the ledger, drops the
  former staff demo table), `scripts/004-hitl-serialized-context.sql`, `scripts/005-hitl-tenant-scoped-key.sql`
  (HITL key becomes `(TenantId, SessionId)`), `scripts/006-retire-agent-sessions.sql`,
  `scripts/007-agent-workflow-state.sql` (state projection and dead letter queue) and `scripts/008-tenant-rls.sql`
  (Row-Level Security) and `scripts/009-hitl-trace-context.sql` (trace context for HITL continuity), in order. All are
  idempotent.
- Configure `ConnectionStrings:AgenticDatabase` (validated at startup), `TenantPolicies:{tenantId}:*` and the API keys
  outside source control.
- **Row-Level Security filters every session, `sa` included.** To query tenant tables by hand, pin the tenant first:

  ```sql
  EXEC sys.sp_set_session_context @key = N'TenantId', @value = N'tenant-local';
  SELECT SessionId, Stage, Generation, OutcomeCode, ContextJson, OccurredAt, UpdatedAt
  FROM dbo.AgentWorkflowStates
  ORDER BY UpdatedAt DESC;
  ```

- Dead letters (`dlq.AgentStateDeadLetters`, not tenant-filtered) keep the serialized payload and the SQL error
  number, never the exception message. Once the cause is fixed, `scripts/dlq-replay-agent-state.sql` replays them
  through the same fenced upsert.

Debugging locally (Linux, macOS, Windows)
-----------------------------------------
1. Copy the development settings template (the copy is gitignored) and replace the API key and SQL password:

   ```bash
   cp src/AgenticWorkflowPoC.Api/appsettings.Development.example.json src/AgenticWorkflowPoC.Api/appsettings.Development.json
   ```

   ```powershell
   Copy-Item src/AgenticWorkflowPoC.Api/appsettings.Development.example.json src/AgenticWorkflowPoC.Api/appsettings.Development.json
   ```

2. Start the API under the debugger (F5 in Visual Studio, Rider or VS Code with C# Dev Kit), picking a launch profile:

   | Profile | URL | Model | HITL store and ledger |
   |---|---|---|---|
   | `fake` | `http://localhost:5002` | `FakeChatClient` (zero tokens) | In memory, seeded from `DevLedger` |
   | `http` | `http://localhost:5270` | Ollama (`Ollama:Model`) | SQL Server (`docker compose up -d`, then the scripts above) |

   Without an IDE: `dotnet run --project src/AgenticWorkflowPoC.Api --launch-profile fake`.

3. Drive the flow with the helper, which reads the API key from `appsettings.Development.json`:

   ```bash
   scripts/try-transfer.sh invoke "Transfer 12500 EUR to DE89 3704 0044 0532 0130 00"
   scripts/try-transfer.sh get <sessionId>
   scripts/try-transfer.sh resume <sessionId> true
   ```

   ```powershell
   ./scripts/try-transfer.ps1 invoke "Transfer 12500 EUR to DE89 3704 0044 0532 0130 00"
   ./scripts/try-transfer.ps1 get <sessionId>
   ./scripts/try-transfer.ps1 resume <sessionId> true
   ```

   The PowerShell helper needs PowerShell 7+. For the `http` profile set `BASE_URL=http://localhost:5270`
   (`$env:BASE_URL = 'http://localhost:5270'` in PowerShell). Useful breakpoints: `AgentService.InvokeAsync`,
   `TransferExtractionValidator`, `FinancialTransferPlugin.ExecuteTransferAsync` and `HitlWorkProcessor`.

In the `Development` environment the ASP.NET Core error page echoes request headers, including `X-Api-Key`: redact it
before pasting logs into an issue.

Configuration reference
-----------------------
| Key | Purpose |
|---|---|
| `Authentication:ApiKeys:{n}:Key / TenantId / Role / Subject` | API keys → tenant claim, role (`Admin` for operators) and audit subject. PoC mechanism, not a substitute for an identity provider. |
| `TenantPolicies:{tenantId}:OperatingAccountId` | Account debited for the tenant (never taken from the prompt). Unconfigured tenants fail closed. |
| `TenantPolicies:{tenantId}:HitlThreshold / MaxPerTransfer / DailyLimit / AllowedCurrencies:{n}` | Deterministic financial policy. |
| `HitlWorker:ChannelCapacity / SweepInterval` | Bounded resume-signal channel and durable-queue sweep (default 1024 / 30 s). |
| `AgentStateOffload:Capacity / BatchSize` | Bounded state channel and drain batch (default 2048 / 64). |
| `AgentStateOffload:MaxRetryAttempts / RetryBaseDelay / AttemptTimeout / BreakDuration / HoldDelay` | Drain resilience: retries (4, from 200 ms, exponential with jitter), per-attempt timeout (5 s), circuit break (15 s) and the pause while a batch is retained (5 s). |
| `OpenTelemetry:Endpoint` | OTLP/gRPC collector for traces and metrics (e.g. `http://localhost:4317`). Unset: nothing is exported. |
| `USE_FAKE_CHAT`, `FAKE_HIGH_VALUE_TRANSFER`, `DevLedger:Accounts:{n}:*` | Zero-token local mode. |

Observability (Chapter 5)
-------------------------
Run the Aspire Dashboard as a local OpenTelemetry backend, point the API at it and open the UI:

```bash
docker compose up -d aspire-dashboard
```

Set `OpenTelemetry:Endpoint` to `http://localhost:4317` (in `appsettings.Development.json` or as `--OpenTelemetry:Endpoint=...`),
start the API and open `http://localhost:18888`. The dashboard runs without login: local development only.

| Question | Where to look |
|---|---|
| Tokens per tenant this month | Metric `ai.semantic.token.usage`, grouped by `tenant.id` (and `gen_ai.token.type`) |
| Which intent, model and prompt version ran | Span `ChatCompletion.SemanticExtraction`: `gen_ai.request.model`, `gen_ai.usage.*`, `prompt.version`, under `workflow transfer` |
| What happened to a suspended request | The 202's trace: `workflow execute` appears in it when the worker runs, with a link to the resume request's trace |
| Is the state offload healthy | `agent_state.channel.depth`, `agent_state.holds`, `agent_state.dead_letters`, and Polly's metrics |

Continuing the original trace keeps one TraceId from the instruction to the transfer. A trace that spans hours shows
a long gap between the 202 and the execution, and backends that wait a fixed time for a trace's spans may treat the
late span as an orphan.

Flow (Mermaid)
--------------

```mermaid
flowchart LR
  User -->|API key + prompt| API[AgentController]
  API --> Validator[TransferExtractionValidator]
  Validator -->|JSON schema, no tools| LLM[(IChatClient / AIAgent)]
  Validator -->|schema · invariants · grounding · tenant limits| Router[AgentService]
  Router --> Plugin[FinancialTransferPlugin]
  Plugin -->|<= threshold| Exec[SqlTransferExecutor]
  Plugin -->|> threshold: IHitlState| HITL[(HitlSessions)]
  HITL -->|202 + Location| User
  Operator -->|resume, RequireAdminRole| Sessions[TenantSessionsController]
  Sessions -->|CAS + audit| HITL
  Sessions -->|ResumedWorkflowEvent| Channel[[Bounded Channel]]
  Channel --> Worker[HitlSessionWorker]
  Worker -->|Bounded Re-evaluation| Plugin
  Router -.->|AgentStatePayload| StateChannel[[Bounded state Channel]]
  Worker -.->|AgentStatePayload| StateChannel
  StateChannel --> Drain[AgentStateDrainWorker]
  Drain -->|Polly v8, fenced upsert| States[(AgentWorkflowStates)]
  Drain -->|exhausted or non-transient| DLQ[(dlq.AgentStateDeadLetters)]
  Validator -.->|tenant.id in ChatOptions| Telemetry[TenantTelemetryChatClient]
  Telemetry -.->|OTLP: spans + token metrics| OTel[(OpenTelemetry backend)]
```

Testing
-------
- Unit/E2E tests are zero-token: `FakeChatClient` replaces the model and records the `ChatOptions` it receives.
- `Integration/SqlPersistenceTests`, `AgentStateStoreSqlTests` and `TenantRlsSqlTests` run the shipped T-SQL against
  SQL Server 2022 via Testcontainers (Docker required; set `SKIP_DOCKER_TESTS=true` to skip them explicitly): fenced
  upserts under concurrency, the pooled-isolation errata, the dead letter replay and Row-Level Security per table.
- `Services/TenantTelemetryChatClientTests`, `HitlTraceContinuityTests` and `Integration/ObservabilityE2ETests` listen
  to spans and metrics in-process (no exporter): GenAI attributes, tokens per tenant, the span tree, HITL continuity,
  and that no span carries the prompt, the IBAN, the amount or the source account.
- `Services/AgentStateDrainWorkerTests` script store failures to prove retries, dead-lettering, and that nothing is
  discarded (and producers wait) while SQL Server is down.

```bash
dotnet test tests/AgenticWorkflowPoC.Tests --filter FullyQualifiedName~BoundedReevaluation
```

Manuscript errata
-----------------
Discrepancies between the book and this repository are tracked per chapter in `docs/ERRATA.md`. The code here is the
reference.

Contributing
------------
See `CONTRIBUTING.md` for PR and code-style guidance.

License
-------
Add a `LICENSE` file if you want to publish this repository.

Contact
-------
Open issues or PRs at https://github.com/emimaldo/agentic-workflow-poc

Important notes (2026-09-05)
-----------------------------
- The controller logic was refactored into `IAgentService` / `AgentService` to enforce SRP. Business logic and JSON parsing now live in `src/AgenticWorkflowPoC.Api/Services`.
- The model extraction prompt is centralized in `AgentDefaults.ExtractionPrompt`.
- The repository history was rewritten to remove accidentally committed secrets. If you cloned before 2026-09-05, please re-clone:

```bash
rm -rf agentic-workflow-poc
git clone https://github.com/emimaldo/agentic-workflow-poc.git
```

Run the full test suite after cloning:

```bash
dotnet restore
dotnet test AgenticWorkflowPoC.sln
```
