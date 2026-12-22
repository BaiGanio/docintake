# Workbench

One chapter for each phase in [PLAN.md](../PLAN.md). Read the steps and hints, write the code by hand, then open the full answer to compare.

| # | Chapter | State |
|---|---|---|
| 0 | Setup | to do |
| 1 | [Upload API → Blob + SQL](01-upload-api.md) | ready |
| 2 | [Service Bus + OcrWorker](02-service-bus-ocr-worker.md) | ready |
| 3 | [Document Intelligence](03-document-intelligence.md) | ready |
| 4 | Cosmos DB | to do |
| 5 | Review API + topic + ExportWorker | to do |
| 6 | Observability | to do |
| 7 | Bicep | to do |
| 8 | CI/CD | to do |
| 9 | Event Grid | to do |
| 10 | Logic App | to do |
| 11 | Network hardening | to do |
| 12 | Azure OpenAI classification | to do |
| 14 | Docs | docs are in [architecture](../architecture.md), [ADRs](../adr/) and [runbook](../runbook.md) |

There is no chapter 13. The tests are inside each chapter.

**What was checked:** the C# code of chapters 1–3 was built, and the tests passed, in a temporary copy of the repo (December 2026). The web page was tested in Chrome with a real local API. The GitHub Pages workflow, the Azure commands, the running Function, the real OCR call, and the DBeaver and Storage Explorer steps were **not** run.

New chapter: copy [_TEMPLATE.md](_TEMPLATE.md).
