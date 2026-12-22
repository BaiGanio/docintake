# DocIntake

A small document intake pipeline on Azure: upload scanned documents, extract fields with OCR, let a person review them, and publish the confirmed data.

**Stack:** .NET 10 · ASP.NET Core minimal API · Azure Functions (isolated) · Blob Storage · Service Bus · Event Grid · Azure AI Document Intelligence · Azure SQL · Cosmos DB · Key Vault · Application Insights · Logic Apps · Bicep · GitHub Actions

Fake data only.

## Run locally

~~~bash
cp .env.example .env                 # set a local SQL password
docker compose up -d                 # Azurite + SQL Server
dotnet build && dotnet test
dotnet run --project src/DocIntake.Api
curl http://localhost:5014/health
~~~

## Plan

See [docs/PLAN.md](docs/PLAN.md). Step-by-step chapters: [docs/workbench](docs/workbench/README.md). Status:

- [x] Phase 0 — Setup (skeleton)
- [ ] Phase 1 — Upload API → Blob + SQL
- [ ] Phase 2 — Service Bus + OcrWorker (fake OCR)
- [ ] Phase 3 — Document Intelligence
- [ ] Phase 4 — Cosmos DB
- [ ] Phase 5 — Review API + topic
- [ ] Phase 6 — Observability
- [ ] Phase 7 — Bicep
- [ ] Phase 8 — CI/CD
- [ ] Phase 9 — Event Grid
- [ ] Phase 10 — Logic App
- [ ] Phase 11 — Network hardening
- [ ] Phase 12 — Azure OpenAI classification
- [ ] Phase 14 — Docs / ADRs (planned version written; update while you build)
