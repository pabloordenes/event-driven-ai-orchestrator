# OMRO — Event-Driven AI Orchestrator

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![OMRO CI Pipeline](https://github.com/pabloordenes/event-driven-ai-orchestrator/actions/workflows/ci.yml/badge.svg?branch=dev)](https://github.com/pabloordenes/event-driven-ai-orchestrator/actions/workflows/ci.yml)

Domain-agnostic, multi-tenant event-driven orchestration engine built on .NET 10 that turns operational anomalies into validated, idempotent resolution plans via hybrid deterministic policies and multi-provider LLM fallback.

---

## Problem & Scope

Operational platforms detect high-risk anomalies (e.g., clinical scheduling disruptions, SLA breaches) but coupling LLM calls, prompt validation, retries, and egress security directly into every host backend creates brittle, duplicated orchestration logic.

- **In scope:** Consuming `AnomalyDetected` and `ResolutionApproved` events from RabbitMQ, evaluating tenant-specific JSON decision tables (`JsonDecisionTablePolicyEngine`), orchestrating resilient multi-provider LLM calls (Groq -> Gemini fallback) with token/cost telemetry, validating generated plans against tenant action catalogs and JSON schemas (`CatalogPlanValidator`), executing crash-recoverable idempotent webhook actions with SSRF protection and tenant auth signing, and exposing a hardened admin/health API.
- **Out of scope:** Host domain state management (owned by tenant backends such as MedCareOS) and end-user UI workflows.

---

## Architecture Overview

```mermaid
flowchart LR
    Host["Host Backends\n(e.g., MedCareOS)"] -- "AnomalyDetected /\nResolutionApproved" --> RMQ[["RabbitMQ\n(MassTransit)"]]
    Ops["Ops / Admin Clients\n(X-Admin-Api-Key)"] --> Api["Omro.Api\nASP.NET Core 10\nHealth + Queue Admin"]
    Api --> RMQ

    RMQ --> Worker["Omro.Worker\nMassTransit Consumers\n(AnomalyEventConsumer,\nResolutionApprovedConsumer)"]
    Worker --> App["Omro.Application\nMediatR CQRS +\nJsonDecisionTablePolicyEngine"]
    App --> DB[("PostgreSQL (Npgsql)\nEF Core: ResolutionTasks,\nActionExecutions, Tenants,\nShadowDecisions, Inbox, LlmUsage")]

    App --> Cog["ResilientCognitiveOrchestrator\n(Groq -> Gemini Fallback\n+ Timeout/Retry/CircuitBreaker)"]
    Cog --> Validator["CatalogPlanValidator\n(JsonSchema.Net)"]
    App --> Exec["ActionExecutionCoordinator\n+ Resilient Webhook Client\n+ SsrfGuard + TenantAuthSigner"]
    Exec -- "Signed HTTPS Webhooks\n(RSA JWT / Tenant Auth)" --> Host
```

### Solution Structure

```text
Omro.slnx
├── Omro.Contracts/          # Shared MassTransit event & plan contracts (AnomalyDetected, ResolutionApproved, StructuredAiPlan)
├── Omro.Domain/             # ResolutionTasks, Tenants, Cognitive, Messaging, Exceptions, Repository interfaces (0 NuGet deps)
├── Omro.Application/        # MediatR commands/handlers, Hybrid Policy Engine, Plan Builders, ActionExecutionCoordinator
├── Omro.Infrastructure/     # EF Core (Npgsql), Groq/Gemini LLM providers, CatalogPlanValidator, SsrfGuard, TenantAuthSigner, HTTP resilience
├── Omro.Worker/             # Background host: MassTransit consumers, TenantSeedHostedService, Seeds (medcare.tenant.json)
├── Omro.Api/                # Lightweight HTTP API: hardened security headers, /health*, /api/admin/queues/*
├── Omro.Domain.Tests/       # 12 unit & agnosticism test suites (xUnit, FluentAssertions)
└── Omro.IntegrationTests/   # 12 integration & security hardening suites (WebApplicationFactory, MassTransit, Moq)
```

---

## Key Engineering Decisions & Trade-offs

| Area | Implementation | Why / Trade-off |
| --- | --- | --- |
| **Split API / Worker Topology** | Separate `Omro.Api` (`Dockerfile.api`, HTTP edge + queue admin + health) and `Omro.Worker` (`Dockerfile.worker`, sole host of MassTransit consumers and DB persistence). | Decouples HTTP surface area from compute/LLM/queue consumption so worker replicas scale independently; requires deploying and configuring two services. |
| **Hybrid Deterministic + LLM Orchestration** | `JsonDecisionTablePolicyEngine` + `DeterministicPlanBuilder` handle known policy rules deterministically, while `ResilientCognitiveOrchestrator` calls `GroqLlmProvider` with automatic fallback to `GeminiLlmProvider` (configurable timeout, retry, and circuit breaker) plus `EfLlmUsageRecorder` / `LlmCostCalculator`. | Controls latency and LLM spend when deterministic rules suffice, while preserving resilience during provider outages; requires maintaining per-tenant decision tables and shadow decision tracking (`IShadowDecisionRepository`). |
| **Strict Plan Validation & Domain Agnosticism** | `AiPlanContractParser` + `CatalogPlanValidator` (`JsonSchema.Net`) validate every AI plan against the tenant's allowed action catalog before persistence/execution; verified by `OmroAgnosticismTests`, `OmroHostAgnosticismTests`, and `MultiTenantAgnosticismProofTests`. | Prevents hallucinated actions or invalid payloads from reaching tenant webhooks and keeps OMRO decoupled from any single vertical; requires tenants to define explicit JSON schemas and seeds (`medcare.tenant.json`). |
| **Crash-Recoverable Idempotent Execution** | `ActionExecutionCoordinator` + `ActionIdempotencyKeyGenerator` + `EfMessageInboxStore` (`IMessageInboxStore`), verified by `ResolutionLifecycleAndCrashRecoveryTests` and `WindowedIngestIdempotencyTests`. | Prevents duplicate side effects on tenant systems during worker crashes or RabbitMQ redeliveries; adds database coordination state (`ActionExecutions`, message inbox). |
| **Egress & API Security Hardening** | Outbound webhooks guarded by `SsrfGuard` (`SystemDnsResolver`), `TenantAuthSigner` (`OmroTokenService` RSA JWTs), and `AddResilientWebhookHttpClient()` (`Microsoft.Extensions.Http.Resilience`). Inbound `Omro.Api` enforces fixed-time `X-Admin-Api-Key` (`CryptographicOperations.FixedTimeEquals`), `AdminApi` rate limiting, explicit CORS, strict security headers, and blocks `guest`/`guest` RabbitMQ credentials outside Development. | Mitigates SSRF against internal networks and protects admin queue operations without requiring a full IdP on the edge API; requires pre-configured `AdminAuth:ApiKey` and tenant signing keys. |
| **Cached Multi-Tenant Configuration** | `CachedTenantConfigProvider` (`IMemoryCache` with absolute, sliding, and negative caching) seeded on startup by `TenantSeedHostedService` (`JsonTenantSeedLoader`). | Eliminates repeated DB lookups on hot event paths while allowing fast bootstrap from `Seeds/`; cached config changes take up to `AbsoluteExpirationSeconds` (default 300s) to propagate. |

---

## API, Consumers & Workers Highlights

| Component | Entry Point / Class | Flow Summary |
| --- | --- | --- |
| **Anomaly Ingestion Consumer** | `AnomalyEventConsumer` (`Omro.Worker`) | Consumes `AnomalyDetected`, enforces inbox/windowed idempotency, loads tenant config, runs deterministic policy or multi-provider LLM orchestration, validates the plan, and persists/proposes the resolution task. |
| **Resolution Approval Consumer** | `ResolutionApprovedConsumer` (`Omro.Worker`) | Consumes `ResolutionApproved` after HITL approval and dispatches validated, idempotent actions to tenant webhooks via `ActionExecutionCoordinator` with SSRF checks and RSA/tenant auth signing. |
| **Tenant Seeder** | `TenantSeedHostedService` (`Omro.Worker`) | Loads JSON tenant definitions from `Omro.Worker/Seeds/` (e.g., `medcare.tenant.json`) into PostgreSQL on startup when `TenantSeeding:SeedOnStartup` is enabled. |
| **Queue Admin Endpoints** | `GET /api/admin/queues/errors`, `POST /api/admin/queues/{queueName}/requeue` (`Omro.Api`) | Inspects MassTransit error queues and requeues up to 500 messages (`maxMessages` 1–500) behind `X-Admin-Api-Key` auth and `AdminApi` rate limiting. |
| **Health & Dev Diagnostics** | `GET /health`, `/health/live`, `/health/ready`, `POST /api/test-gemini` (`Omro.Api`) | Minimal JSON health probes (`{"status":"Healthy"}`); `/api/test-gemini` is strictly gated to Development + `Diagnostics:EnableTestEndpoints=true` to publish a synthetic `AnomalyDetected` event. |

---

## Running Locally

### Prerequisites

- .NET 10 SDK
- PostgreSQL 15+ (local instance or Supabase)
- Docker Desktop (for local RabbitMQ via `docker-compose.yml` or container builds)

### Required Configuration Keys

Configure secrets via `dotnet user-secrets` or environment variables (replace placeholders with your values):

```powershell
# Omro.Worker — required at startup
dotnet user-secrets --project Omro.Worker set "ConnectionStrings:DefaultConnection" "Host=<DB_HOST>;Port=5432;Database=<DB_NAME>;Username=<DB_USER>;Password=<DB_PASSWORD>"

# Omro.Worker — LLM providers & M2M signing
dotnet user-secrets --project Omro.Worker set "Groq:ApiKey" "<YOUR_GROQ_API_KEY>"
dotnet user-secrets --project Omro.Worker set "Gemini:ApiKey" "<YOUR_GEMINI_API_KEY>"
dotnet user-secrets --project Omro.Worker set "ServiceAuth:PrivateKeyContent" "<YOUR_RSA_PRIVATE_KEY_PEM>"

# Omro.Api — required to enable /api/admin/queues/* (returns 503 if unset)
dotnet user-secrets --project Omro.Api set "AdminAuth:ApiKey" "<YOUR_ADMIN_API_KEY>"

# RabbitMQ (defaults to localhost / guest / guest in Development; guest/guest is rejected outside Development)
# RabbitMq:Host, RabbitMq:Username, RabbitMq:Password, RabbitMq:VirtualHost, RabbitMq:RedeliveryMode
```

### Start RabbitMQ, Migrate & Run

```powershell
# 1. Start local RabbitMQ (AMQP 5672, Management UI 15672)
docker compose up -d

# 2. Apply EF Core migrations to PostgreSQL
dotnet ef database update --project Omro.Infrastructure --startup-project Omro.Worker

# 3. Run Worker and API in separate terminals
dotnet run --project Omro.Worker
dotnet run --project Omro.Api
```

### Docker Builds (`Dockerfile.api` & `Dockerfile.worker`)

```powershell
docker build -f Dockerfile.api -t omro-api .
docker build -f Dockerfile.worker -t omro-worker .
```

### Local URLs (`launchSettings.json` & `Program.cs`)

- **Omro.Api HTTP / HTTPS:** `http://localhost:5144` / `https://localhost:7054` (Container: `http://localhost:8080`)
- **OpenAPI JSON (Development only):** `http://localhost:5144/openapi/v1.json`
- **Health Checks:** `http://localhost:5144/health`, `/health/live`, `/health/ready`
- **RabbitMQ Management UI (Docker Compose):** `http://localhost:15672`

---

## Testing & Known Limitations

### Running Tests

```powershell
dotnet test Omro.slnx --configuration Release --verbosity normal
```

- **`Omro.Domain.Tests` (12 suites):** `ResolutionTask` lifecycle, `JsonDecisionTablePolicyEngine`, `DeterministicPlanBuilder`, `CatalogPlanValidator`, `AiPlanContractParser`, `ActionIdempotencyKeyGenerator`, `LlmCostCalculator`, `SsrfGuard`, `TenantAuthSigner`, `OmroTokenServiceHardeningTests`, `TenantConfigDomainTests`, and `OmroAgnosticismTests`.
- **`Omro.IntegrationTests` (12 suites):** `HybridPolicyOrchestrationTests`, `MultiProviderLlmOrchestratorTests`, `PlanValidationIntegrationTests`, `ResolutionLifecycleAndCrashRecoveryTests`, `WindowedIngestIdempotencyTests`, `WebhookDispatcherResilienceTests`, `EgressSecurityHardeningTests`, `OmroApiSecurityHardeningTests`, `TenantConfigProviderTests`, `IngestAnomalyCommandHandlerTests`, `MultiTenantAgnosticismProofTests`, and `OmroHostAgnosticismTests`.

### Known Limitations & Pending Improvements

1. **Minimal health checks only:** `/health`, `/health/live`, and `/health/ready` in `Omro.Api/Program.cs` use `Predicate = _ => false` (process liveness only) and do not yet verify RabbitMQ or PostgreSQL readiness.
2. **Partial Docker Compose stack:** `docker-compose.yml` provisions only RabbitMQ; PostgreSQL, `Omro.Api`, and `Omro.Worker` are started separately.
3. **In-memory redelivery by default & raw OpenAPI JSON:** `Omro.Worker` defaults `RabbitMq:RedeliveryMode` to `QuartzInMemory` (non-durable across worker restarts unless set to `RabbitMqDelayedExchange`), and `Omro.Api` serves `/openapi/v1.json` without a bundled Swagger UI or Scalar UI.
