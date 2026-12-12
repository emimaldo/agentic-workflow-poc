# Manuscript errata

Discrepancies between the manuscript of *Building Enterprise Agentic Workflows in .NET* and this repository,
found while implementing each chapter. **The code in this repository is the reference:** fix the manuscript,
never bend the code to match it.

- **Fix:** the manuscript is wrong (an API that does not exist, code that does not compile, an incorrect claim).
- **Add:** the manuscript is right but leaves out something a reader needs, usually found by the tests.

Each chapter's code is tagged (`ch02-03`, `ch04`, …), so a corrected sample can point to a fixed snapshot.

## Chapter 2

| Section | Manuscript | Correct / repository |
|---|---|---|
| Fix | `chatClient.CompleteAsync(...)` / `ChatCompletion` | `GetResponseAsync(...)` / `ChatResponse` (MEAI GA) |
| Fix | `FunctionChoiceBehavior.Auto()` | Semantic Kernel term; MEAI uses `ChatToolMode` (here: `ChatToolMode.None`) |
| Fix | `ValidationResult<T>` next to `using System.ComponentModel.DataAnnotations` | Ambiguous with `DataAnnotations.ValidationResult` (does not compile); renamed `ExtractionResult<T>` |

## Chapter 3

| Section | Manuscript | Correct / repository |
|---|---|---|
| Fix | `FakeChatCompletionService` | `FakeChatClient : IChatClient` |
| Fix | Resume returns `Results.Ok(...)` | `202 Accepted` + `Location`: execution is asynchronous and happens after Bounded Re-evaluation |
| Fix | `IHitlState.Suspend(reason, context)` stores the context | Same; the persisted column is `SerializedContext` |
| Add | `WebApplicationFactory` + `ConfigureAppConfiguration` for zero-token tests | Configuration added there arrives after top-level `Program` code reads it. A value that decides registrations (`USE_FAKE_CHAT`) must be passed with `UseSetting` |

## Chapter 4

| Section | Manuscript | Correct / repository |
|---|---|---|
| 4.1 · Fix | Blocking the HTTP thread on database writes causes thread-pool starvation | With async Dapper, `await` returns the thread to the pool while SQL Server works; offloading saves request latency, not threads. Starvation comes from blocking calls (`.Result`, `.Wait()`, synchronous I/O). In this domain the request still writes the ledger and `HitlSessions` synchronously, so the offload removes one write per request |
| 4.3 · Add | The consumer uses `TenantId` to apply Row-Level Security | Pin `TenantId` in `SESSION_CONTEXT` with `@read_only = 1` on every connection (`IDbConnectionFactory`); the pool's `sp_reset_connection` clears it (verified with a one-connection pool). RLS filters `sysadmin` too, so seed scripts and manual queries must set the context first. A cross-tenant worker query needs its own narrow scope (here `hitl-claim`, valid on `HitlSessions` only) |
| 4.3 · Add | — | RLS does not hide existence through unique constraints: moving a row to a key another tenant already holds fails with 2627 (PK) before the block predicate (33504). Tenant-owned keys must lead with `TenantId` |
| 4.4 · Fix | Polly v7 `Policy.Handle<SqlException>().WaitAndRetryAsync` | Polly v8 `ResiliencePipeline` |
| 4.4 · Fix | `UPDATE ... WITH (UPDLOCK)` upsert | Needs `UPDLOCK, HOLDLOCK` under `SERIALIZABLE` to prevent the insert race |
| 4.4 · Fix | `AgentStatePayload.TenantId` is `Guid` | `TenantId` is a `string` everywhere else |
| 4.4 · Fix | After exhausting retries the message goes to a DLQ, e.g. "a tabla de fallback aislada" | A fallback table on the same SQL Server does not survive an outage of that server. When the DLQ cannot be written either, retain the batch and stop reading the channel: backpressure reaches the producers and nothing is discarded |
| 4.4 · Add | — | SQL Server keeps a session's isolation level when a pooled connection is reused. After a `SERIALIZABLE` transaction, reset to `READ COMMITTED` (or declare it per batch); otherwise `READPAST` queries fail and reads take range locks. Found by the Testcontainers suite |
| 4.4 · Add | — | Since .NET 10, `BackgroundService` starts `ExecuteAsync` through `Task.Run`; a stop requested before it starts cancels it outright. To drain on shutdown, complete the channel in `StopAsync` and drain with a token tied to the host's shutdown timeout, not `stoppingToken` |
| 4.4 · Add | — | Coalescing a batch to the newest payload per session must carry over the context, which only the first stage (`Suspended`) carries |

## Chapter 5

Found while planning and implementing, verified against `Microsoft.Extensions.AI` 10.11 and OpenTelemetry semantic conventions v1.45.0.

| Section | Manuscript | Correct / repository |
|---|---|---|
| Middleware · Fix | `CompleteAsync(IList<ChatMessage>, ...)` returning `ChatCompletion`; `result.Message.Text` | `GetResponseAsync(IEnumerable<ChatMessage>, ...)` returning `ChatResponse`; `response.Text` |
| Middleware · Fix | `options?.AdditionalProperties.TryGetValue("tenant.id", out var tenantObj)`, then `tenantObj?.ToString()` | Does not compile: `tenantObj` is unassigned when `options` is null (CS0165). It also throws `NullReferenceException` when `AdditionalProperties` is null. Use `options?.AdditionalProperties?.TryGetValue(...) == true` and fall back explicitly |
| Middleware · Fix | `activity?.SetStatus(ActivityStatusCode.Error, ex.Message)` | Puts the exception message in the trace, which can carry data or internal names. Record `error.type` (the exception type) only |
| Middleware · Add | `tenant.id` travels in `ChatOptions.AdditionalProperties` | Provider adapters may forward additional properties to the model (OllamaSharp maps only the Ollama options it knows; other adapters forward more). The middleware must remove `tenant.id` from a copy of the options before delegating |
| Middleware · Add | The plugin calls `IChatClient` directly | When the model is called through a Microsoft Agent Framework `AIAgent`, pass the options with `ChatClientAgentRunOptions`: their `AdditionalProperties` reach the middleware (verified by a test) |
| DI · Fix | `.Use<TenantTelemetryChatClient>()` | `ChatClientBuilder` has no generic `Use<T>()`. Use `.Use(inner => new TenantTelemetryChatClient(inner))` |
| DI · Add | `services.AddChatClient(...).Use<TenantTelemetryChatClient>()` | A test or local profile that replaces `IChatClient` with a fake (`RemoveAll<IChatClient>()`) drops the middleware too, so the telemetry is never tested. Register the raw model client as a keyed service and build the pipeline on top of it: fakes replace the keyed client and keep the middleware |
| DI · Fix | `new OpenAIClient(apiKey).AsChatClient("gpt-4o")` | `new OpenAIClient(apiKey).GetChatClient("gpt-4o").AsIChatClient()` (MEAI GA) |
| DI · Fix | `.UseDistributedCache()` on the extraction client | Caches responses across tenants unless the cache key includes the tenant. Placed inside the telemetry middleware, a cached answer is also counted as tokens consumed: the tenant is billed for a call that never reached the model. Avoid on extraction |
| Plugin · Fix | `$"Extract SWIFT transfer data ... Payload: {textPayload}"` | Mixes instructions and user text in one string, which invites prompt injection. Send the instructions as the system message and the text as the user message (Chapter 2) |
| Diagram · Fix | "Persists IHitlState + TraceId" | A child activity needs the parent's trace id **and** span id: persist the full W3C `traceparent` |
| Diagram · Fix | The note after step 5 reads only "C" | Truncated text |
| Diagram · Fix | Resume executes the transfer and returns `200 OK` | Same as Chapter 3: `202 Accepted`, and the worker executes after Bounded Re-evaluation |
| CI paragraph · Fix | `FakeChatCompletionService` emits the telemetry "recording 0 tokens" | `FakeChatClient` reports fixed token counts, so a test can tell a working counter from a broken one. "Zero tokens" still holds for cost: no model is called |

## Chapters 6 and 7

Known before implementing; to be confirmed when each chapter is planned.

| Chapter | Manuscript | Correct / repository |
|---|---|---|
| 6 · Fix | `WITH (NOLOCK)` on `dbo.PromptRegistry` | Dirty reads can activate an uncommitted prompt version; use `READ COMMITTED` (snapshot) |
| 7 · Fix | `ChatToolCallBehavior.RequireAny()` | `ChatToolMode.RequireAny` |
| 7 · Fix | `Microsoft.Agent.Framework.Mcp`, `IMcpClientFactory` | Not real APIs; use the official MCP C# SDK client types |

## Discussion points

Claims that are not wrong APIs but deserve a nuance in the text.

| Chapter | Claim | Nuance |
|---|---|---|
| 5 | The token counter is "designed for SaaS billing and auditing" | Metrics are good for showback and alerting, not for invoicing or audit: a crash before export loses the measurement, backends aggregate and expire data, and an audit needs one immutable record per call. Billing needs a durable ledger |
| 5 | The DI pipeline guarantees "that no model invocation bypasses" the observability layer | It covers calls made through the registered `IChatClient`. A client created with `new` bypasses it; an architecture rule or test is what enforces it |
| 5 | A missing tenant falls back to `SYSTEM_ORPHAN` | Right for telemetry (never fail a request over a tag), but for costs it is consumption billed to nobody. `SYSTEM_ORPHAN` should raise an alert, since it should never appear |
| 5 | The trace is the evidence of which prompt produced which transfer | Production traces are sampled, and the sampling flag travels in the stored `traceparent`: if the suspending trace was not sampled, the execution that continues it is not recorded either. Financial and HITL flows need a sampling rule of their own (always keep transfers and suspensions), and the audit record remains the immutable state in SQL Server |
| 5 | Observability lives in the `DelegatingChatClient` middleware | The middleware sees the model call only, not the closed outcome (200, 202, 422) or the session; in a grounding rejection the model answered correctly and C# overruled it. The router needs a business span of its own, and the HITL continuity stores that span's context |
| 5 | The middleware emits standard attributes | The OpenTelemetry GenAI conventions are in Development status (v1.45.0): names have changed before (`gen_ai.system` became `gen_ai.provider.name`). Pin the convention version and keep attribute names in one place |
| 5 | `tenant.id` as a metric dimension, for SaaS | Fine with tens or hundreds of tenants; with thousands it multiplies the time series. Aggregate metrics by plan or tier and keep the tenant on traces |
| 5 | `gen_ai.operation.name = "invoke_workflow"` on the model call | The value exists in the GenAI conventions ("Invoke GenAI workflow"), but for a single model call they use `chat`; `invoke_workflow` describes the workflow-level span better. The repository keeps the manuscript's value on the model span |
| 5 | The middleware "starts" the TraceId | In an ASP.NET Core API the trace starts with the HTTP server span; the middleware's span is a child |
| 5 | The resumed execution continues the original TraceId | Valid in OpenTelemetry, with a cost: a trace that spans hours renders as two dots with a long gap, and backends that wait a fixed time for a trace's spans may drop or orphan the late one. Span links are the alternative. The repository follows the manuscript and links the resume request |
