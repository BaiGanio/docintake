# DocIntake — Build Plan

A small document intake pipeline on Azure. A clinic uploads scanned documents (referrals, lab results). The system reads them with OCR, a person checks the fields, and other systems get the confirmed data.

**Stack:** .NET 10, ASP.NET Core minimal API, Azure Functions (isolated worker), Blob Storage, Service Bus, Event Grid, Azure AI Document Intelligence, Azure SQL, Cosmos DB, Key Vault, Application Insights, Logic Apps, Bicep, GitHub Actions.

**Rules for the whole project**
- Fake data only. Never upload real patient documents.
- No secrets in code or in Git. Locally: `.env` and `local.settings.json` (both git-ignored). In Azure: managed identity + Key Vault.
- Step-by-step chapters with code, tests and Q&A: [workbench/](workbench/README.md).
- One phase = one branch = one PR into `main`. Write what you learned in the PR description.
- After each Azure session: check costs. At the end: `az group delete -n rg-docintake-dev --yes`.

---

## Target architecture

~~~
                 (Phase 10) Logic App: email intake / notifications
                                   │
 Clinic user ──► DocIntake.Api ──► Blob Storage  "incoming/<clinicId>/<yyyy>/<MM>/<sha256>.pdf"
   (upload)        │   │                 │
                   │   │                 │ BlobCreated  (Phase 9: Event Grid)
                   │   ▼                 ▼
                   │  Azure SQL     Service Bus queue  "documents-to-ocr"
                   │  (Documents,        │
                   │   status)           ▼
                   │               Function: OcrWorker ──► Document Intelligence
                   │                     │                   (prebuilt-layout)
                   │                     ├──► Cosmos DB  "ocr-results"  (full OCR JSON, pk /clinicId)
                   │                     └──► Azure SQL  status = NeedsReview | Extracted
                   │
 Reviewer ───────► GET /review-queue, PUT fields, POST confirm
                                         │
                                         ▼
                          Service Bus topic  "document-confirmed"
                             ├── sub "export"  ──► Function: ExportWorker ──► Blob "exports/"
                             └── sub "notify"  ──► Logic App ──► email

 Everything ──► Application Insights / Log Analytics (one correlation id end to end)
~~~

**Status flow** (`DocIntake.Core/DocumentStatus.cs`):

~~~
Received ──► Processing ──► Extracted ───┐
                 │      └─► NeedsReview ─┴─► Confirmed
                 └────────► Failed  (message dead-lettered)
~~~

---

## Phase overview

| # | Phase | Time | Azure cost |
|---|---|---|---|
| 0 | Setup | 1 h | none |
| 1 | Upload API → Blob + SQL (local) | 1 evening | none |
| 2 | Service Bus + OcrWorker with fake OCR | 1–2 evenings | Service Bus Standard (billed per hour) |
| 3 | Real OCR with Document Intelligence | 1 evening | free tier F0 |
| 4 | Cosmos DB for OCR results | 1 evening | free tier |
| 5 | Review API + topic + ExportWorker | 1 evening | small |
| 6 | Observability: App Insights, KQL, alerts | 1 evening | 5 GB/month free |
| 7 | Bicep: everything as code + managed identities | 2 evenings | small |
| 8 | CI/CD: GitHub Actions with OIDC | 1 evening | none |
| 9 | Event Grid: BlobCreated → Service Bus | 1 evening | ~free |
| 10 | Logic App: email notification | 1 evening | pay per action, cents |
| 11 | Network hardening (Private Endpoints) — 1 day, then delete | 1 evening | **costs per hour** |
| 12 | Bonus: Azure OpenAI document classification | 1 evening | small |
| 14 | Docs: ADRs, runbook, 5-minute walkthrough | 1 evening | none |

**Fast track (if time is short):** 0 → 1 → 2 → 3 → 6 → 7. That covers messaging, OCR, monitoring and IaC.

---

## Phase 0 — Setup · 1 hour

The solution skeleton already exists and builds.

~~~
docintake/
├── DocIntake.slnx
├── global.json                 (pins .NET SDK 10)
├── docker-compose.yml          (Azurite + SQL Server)
├── .env.example
├── src/
│   ├── DocIntake.Core/         (status enum, message contracts)
│   ├── DocIntake.Api/          (minimal API, /health)
│   └── DocIntake.Functions/    (isolated worker, no functions yet)
└── tests/DocIntake.Tests/      (xUnit)
~~~

**Tasks**
1. Install tools:
   ~~~bash
   brew tap azure/functions
   brew install azure-functions-core-tools@4
   az bicep install
   az login
   ~~~
2. Start local emulators:
   ~~~bash
   cp .env.example .env          # change the password
   docker compose up -d
   ~~~
3. Copy `src/DocIntake.Functions/local.settings.example.json` to `local.settings.json`.
4. Create the Azure resource group and a **budget alert** (Portal → Cost Management → Budgets, e.g. €15 with an email alert):
   ~~~bash
   az group create -n rg-docintake-dev -l westeurope
   ~~~
5. `git init`, first commit, push to a public GitHub repo. First add `local.settings.json` to `.gitignore` ([chapter 1](workbench/01-upload-api.md), step 1).

**Done when**
- [ ] `dotnet build` and `dotnet test` pass.
- [ ] `curl http://localhost:5014/health` → `{"status":"ok"}` (run `dotnet run --project src/DocIntake.Api`).
- [ ] `func --version` prints 4.x.
- [ ] `docker compose ps` shows azurite and sql running.

**What can go wrong**
- SQL Server image on Apple Silicon: needs Rosetta in Docker Desktop (Settings → General → "Use Rosetta"). The compose file already sets `platform: linux/amd64`.
- SA password too weak → container stops. Use 8+ chars with upper, lower, digit, symbol.

---

## Phase 1 — Upload API → Blob + SQL · 1 evening

**Goal:** a user uploads a PDF/JPG/PNG. The file goes to Blob Storage. A row goes to SQL with status `Received`. The same file twice = one document.

**Tasks**
1. Packages: EF Core SqlServer in `DocIntake.Core`; Blobs, `Microsoft.Extensions.Azure` and EF Core Design in `DocIntake.Api`.
2. Entity + DbContext in `DocIntake.Core/Data`, because the Function needs them too. Unique index on `(ClinicId, Sha256)`: two clinics may upload the same file.
3. Endpoint `POST /documents` (multipart: `clinicId` + `file`):
   - Reject: no file, bad clinic id, size > 10 MB, not PDF/JPEG/PNG (type and first bytes) → `400` with ProblemDetails.
   - Same clinic + same SHA-256 exists → `200 OK` with the existing id.
   - Upload to container `incoming`, blob name `<clinicId>/<yyyy>/<MM>/<sha256>.<ext>`. Overwrite is allowed, so a second try after a failed SQL insert works.
   - Insert the SQL row. Return `201 Created` + `Location: /documents/{id}`.

   Full code: [chapter 1](workbench/01-upload-api.md).
4. `GET /documents/{id}` → id, status, file name, dates. `GET /documents?clinicId=` → the newest 50 of one clinic.
5. EF migration: `dotnet ef migrations add Init -p src/DocIntake.Core -s src/DocIntake.Api` and `dotnet ef database update -p src/DocIntake.Core -s src/DocIntake.Api`.
6. Web page `src/DocIntake.Api/wwwroot/index.html` (already written): the API serves it. GitHub Pages shows the same file with sample data.
7. Make 5 fake sample documents in `samples/`: a referral letter in Word or Google Docs (patient name, date of birth, referring doctor, reason, date) → export as PDF. Make one photo of a printed copy (JPG) and one blank page.

**Done when**
- [ ] Upload a PDF → 201. Upload it again → 200 with the same id.
- [ ] The blob is visible in Azurite (VS Code "Azure Storage" extension or Azure Storage Explorer).
- [ ] A 12 MB file → 400. A `.txt` file → 400.

**What can go wrong**
- Forgot `stream.Position = 0` after hashing → you upload an empty blob.
- Content type from the browser can lie. Also check the first bytes (`%PDF` for PDF). Good talking point.

---

## Phase 2 — Service Bus + OcrWorker (fake OCR) · 1–2 evenings

**Goal:** after upload, a message goes to a queue. A Function picks it up and "does OCR" (fake for now). Learn retries, dead-letter queue, idempotency.

**Use a real Azure Service Bus** (Standard tier: topics are needed in Phase 5). Use **your own Entra identity**, no connection strings.

**Tasks**
1. Create the namespace and queue:
   ~~~bash
   az servicebus namespace create -g rg-docintake-dev -n sb-docintake-<you> --sku Standard
   az servicebus queue create -g rg-docintake-dev --namespace-name sb-docintake-<you> \
     -n documents-to-ocr --max-delivery-count 5 --lock-duration PT1M \
     --enable-duplicate-detection true --duplicate-detection-history-time-window PT10M
   # give yourself data-plane rights (RBAC)
   az role assignment create --role "Azure Service Bus Data Owner" \
     --assignee $(az ad signed-in-user show --query id -o tsv) \
     --scope $(az servicebus namespace show -g rg-docintake-dev -n sb-docintake-<you> --query id -o tsv)
   ~~~
2. API: after the SQL insert, send `DocumentReceived` through `IDocumentQueue`. `MessageId` = document id. If the same file comes again and the status is still `Received`, send again.
3. Core: `IOcrClient`, `OcrRules` and `DocumentProcessor` (the logic, easy to test).
4. Functions: `FakeOcrClient`. The marker text `FAKE-OCR-FAIL` or `FAKE-OCR-LOW` inside the file picks the result, because OCR does not see the file name.
5. `OcrWorker` on `documents-to-ocr`. An error → Service Bus tries again. On the 5th delivery it sets status `Failed` and dead-letters the message with a reason. The message stays in the DLQ for the alert (Phase 6) and the replay (runbook).

Full code: [chapter 2](workbench/02-service-bus-ocr-worker.md).

**Done when**
- [ ] Upload → status goes `Received → Processing → NeedsReview/Extracted` in a few seconds.
- [ ] Upload `bad.pdf` → 5 tries → message in DLQ → status `Failed`. You can see the DLQ in the portal (Service Bus Explorer).
- [ ] Send the same message again by hand with a new `MessageId` (Service Bus Explorer → Send) → processed once.

**What can go wrong**
- **Dual write:** SQL insert works, Service Bus send fails → document stuck in `Received`. Fix later with the **outbox pattern** (save the message in SQL in the same transaction, a background job sends it) or with Event Grid in Phase 9. Write this down as ADR-002 (Phase 14).
- Lock expires during slow OCR → message is delivered again. Lock is 1 minute; the trigger renews it automatically, but keep the work short.

---

## Phase 3 — Real OCR with Document Intelligence · 1 evening

**Tasks**
1. Create the resource (free tier) and give yourself access:
   ~~~bash
   az cognitiveservices account create -g rg-docintake-dev -n di-docintake-<you> \
     --kind FormRecognizer --sku F0 -l westeurope --custom-domain di-docintake-<you> --yes
   az role assignment create --role "Cognitive Services User" \
     --assignee $(az ad signed-in-user show --query id -o tsv) \
     --scope $(az cognitiveservices account show -g rg-docintake-dev -n di-docintake-<you> --query id -o tsv)
   ~~~
2. Package `Azure.AI.DocumentIntelligence`. Implement `DocumentIntelligenceOcrClient : IOcrClient` with `prebuilt-layout` and the `KeyValuePairs` feature. Full code: [chapter 3](workbench/03-document-intelligence.md).
3. Map OCR keys to your fields: "Patient name", "Name of patient" → `PatientName`; "DOB", "Date of birth" → `DateOfBirth`; and so on. Missing field = confidence 0 → `NeedsReview`.
4. Switch with config: `Ocr__UseFake=false`.
5. Handle `429 Too Many Requests` (the free tier is slow and limited): let the client wait and retry. Service Bus retries at once, so 5 tries are gone quickly. Set `maxConcurrentCalls` to 1.

**Done when**
- [ ] The clean PDF → `Extracted` with correct fields.
- [ ] The phone photo → `NeedsReview` (lower confidence).
- [ ] The blank page → `NeedsReview` with missing fields.

**What can go wrong**
- The free tier reads only the **first 2 pages** and files up to 4 MB. Keep samples short.
- Keys can have a trailing colon ("Patient name:"). Normalize: trim, lower, remove ":".

---

## Phase 4 — Cosmos DB for OCR results · 1 evening

**Why both SQL and Cosmos?** SQL holds the **workflow** (status, who, when — relational, transactions, reports). Cosmos holds the **raw OCR JSON** (big, different shape per document type, read by id). Write this as **ADR-001**.

**Tasks**
1. Create an account with the **free tier** (only one per subscription):
   ~~~bash
   az cosmosdb create -g rg-docintake-dev -n cosmos-docintake-<you> --enable-free-tier true \
     --default-consistency-level Session --disable-key-based-metadata-write-access true
   az cosmosdb sql database create -g rg-docintake-dev -a cosmos-docintake-<you> -n docintake
   az cosmosdb sql container create -g rg-docintake-dev -a cosmos-docintake-<you> -d docintake \
     -n ocr-results -p /clinicId --throughput 400
   # data-plane role (Cosmos has its own RBAC, not the normal Azure roles)
   az cosmosdb sql role assignment create -g rg-docintake-dev -a cosmos-docintake-<you> \
     --role-definition-id 00000000-0000-0000-0000-000000000002 \
     --principal-id $(az ad signed-in-user show --query id -o tsv) --scope "/"
   ~~~
2. Package `Microsoft.Azure.Cosmos`. Save after OCR:
   ~~~csharp
   public sealed record OcrDocument(string id, string clinicId, string modelId, int pageCount,
       IReadOnlyList<OcrField> fields, string rawJson, DateTimeOffset createdAt);

   await container.UpsertItemAsync(item, new PartitionKey(item.clinicId), cancellationToken: ct);
   ~~~
   `UpsertItemAsync` = idempotent: the same document twice overwrites, no duplicate.
3. `GET /documents/{id}/ocr` in the API → point read: `ReadItemAsync<OcrDocument>(id, new PartitionKey(clinicId))`. Log `response.RequestCharge` (RUs).

**Done when**
- [ ] Point read costs ~1–2 RU (check the log). A cross-partition query costs more — try one and compare.
- [ ] You can explain why `/clinicId` and not `/status` as the partition key.

---

## Phase 5 — Review API + topic + ExportWorker · 1 evening

**Tasks**
1. `GET /review-queue?clinicId=` → documents in `NeedsReview`, oldest first.
2. `PUT /documents/{id}/fields` → reviewer fixes values. Send `If-Match` with the RowVersion (as base64). Mismatch → `409 Conflict` (two reviewers edited the same doc).
3. `POST /documents/{id}/confirm` → status `Confirmed` → publish `DocumentConfirmed` to topic `document-confirmed`.
   ~~~bash
   az servicebus topic create -g rg-docintake-dev --namespace-name sb-docintake-<you> -n document-confirmed
   az servicebus topic subscription create -g rg-docintake-dev --namespace-name sb-docintake-<you> \
     --topic-name document-confirmed -n export
   az servicebus topic subscription create -g rg-docintake-dev --namespace-name sb-docintake-<you> \
     --topic-name document-confirmed -n notify
   ~~~
4. `ExportWorker` Function on `document-confirmed/export` → writes `exports/<clinicId>/<id>.json` to Blob.
5. History table `DocumentEvents` (audit: who did what, and when):
   - Columns: `Id` (bigint identity), `DocumentId`, `Action` (`FieldsEdited`, `Confirmed`), `ChangedFields` (field **names** only, never patient values), `Actor`, `At`.
   - The app only inserts rows. It never updates or deletes them.
   - Save the event in the same `SaveChangesAsync` as the document change. Then both are saved, or neither.
   - Indexes: `(DocumentId, At)` and `At`.
   - `GET /documents/{id}/events` → oldest first.
   - There is no login yet, so `Actor` is a test name. A real audit needs the user from the token.

**Done when**
- [ ] Confirm → JSON file appears in `exports/`.
- [ ] Two PUTs with the same old RowVersion → second one gets 409, and only one event is saved.
- [ ] Edit + confirm → `GET /documents/{id}/events` shows 2 rows in the right order, with no patient values.

---

## Phase 6 — Observability · 1 evening

**Tasks**
1. Create Log Analytics workspace + Application Insights (workspace-based):
   ~~~bash
   az monitor log-analytics workspace create -g rg-docintake-dev -n log-docintake
   az monitor app-insights component create -g rg-docintake-dev -a appi-docintake -l westeurope \
     --workspace log-docintake
   ~~~
2. API: package `Azure.Monitor.OpenTelemetry.AspNetCore` → `builder.Services.AddOpenTelemetry().UseAzureMonitor();`
3. Functions: packages `Microsoft.Azure.Functions.Worker.ApplicationInsights` + `Microsoft.ApplicationInsights.WorkerService` → `builder.Services.AddApplicationInsightsTelemetryWorkerService().ConfigureFunctionsApplicationInsights();`
4. Set `APPLICATIONINSIGHTS_CONNECTION_STRING` locally.
5. Use structured logs with ids only, **never patient data**:
   ~~~csharp
   log.LogInformation("OCR done for {DocumentId} in {ElapsedMs} ms, status {Status}", doc.Id, sw.ElapsedMilliseconds, doc.Status);
   ~~~
6. Save these KQL queries in `docs/kql/`:
   ~~~kusto
   // One document end to end (Service Bus carries the trace context automatically)
   union AppRequests, AppDependencies, AppTraces, AppExceptions
   | where TimeGenerated > ago(1h)
   | where Properties.DocumentId == "<id>" or OperationId == "<operation id>"
   | order by TimeGenerated asc

   // OCR duration percentiles
   AppTraces
   | where Message startswith "OCR done"
   | extend ms = toint(Properties.ElapsedMs)
   | summarize p50 = percentile(ms, 50), p95 = percentile(ms, 95), n = count() by bin(TimeGenerated, 15m)
   ~~~
7. Alert: Service Bus metric **DeadletteredMessages > 0** on `documents-to-ocr` → email (Portal → Alerts → Create).

**Done when**
- [ ] Application Map shows API → Service Bus → Function → Document Intelligence / SQL / Cosmos.
- [ ] Upload `bad.pdf` → you get the DLQ alert email.

---

## Phase 7 — Bicep: everything as code · 2 evenings

**Goal:** delete the resource group, run one command, get everything back. Apps use **managed identities**, never keys.

**Structure**
~~~
infra/
├── main.bicep                 (params: env, location, suffix)
├── main.dev.bicepparam
└── modules/
    ├── monitoring.bicep       (Log Analytics + App Insights)
    ├── storage.bicep          (containers: incoming, exports; allowSharedKeyAccess: false)
    ├── servicebus.bicep       (queue, topic, 2 subscriptions)
    ├── cosmos.bicep           (account, db, container, data-plane role assignments)
    ├── sql.bicep              (server with Entra-only auth, database: serverless / free offer)
    ├── keyvault.bicep         (enableRbacAuthorization: true)
    ├── docintel.bicep
    ├── functionapp.bicep      (Flex Consumption, system-assigned identity)
    ├── api.bicep              (App Service B1 or Container Apps, system-assigned identity)
    └── roles.bicep            (all role assignments in one place)
~~~

**Role assignments** (check ids with `az role definition list --name "<role>" --query [].name -o tsv`):

| Who | Role | Scope |
|---|---|---|
| API | Storage Blob Data Contributor | storage account |
| API | Azure Service Bus Data Sender | namespace |
| Function | Storage Blob Data Contributor | storage account |
| Function | Azure Service Bus Data Receiver + Data Sender | namespace |
| Function | Cognitive Services User | Document Intelligence |
| Function | Cosmos DB Built-in Data Contributor (`00000000-0000-0000-0000-000000000002`, Cosmos data-plane role) | Cosmos account |
| Both | Key Vault Secrets User | Key Vault |
| Both | SQL: `CREATE USER [name] FROM EXTERNAL PROVIDER` (run once as Entra admin) | database |

**Example module pattern**
~~~bicep
param principalId string
param serviceBusName string

resource sb 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: serviceBusName
}

var sbDataReceiver = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0')

resource receiverRole 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(sb.id, principalId, sbDataReceiver)
  scope: sb
  properties: {
    roleDefinitionId: sbDataReceiver
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}
~~~

**Tips**
- For the Flex Consumption Function App, start from Microsoft's official Flex Consumption Bicep sample (search "azure-functions-flex-consumption-samples"). It is long; do not write it from zero.
- Always run `az deployment group what-if` first:
  ~~~bash
  az deployment group what-if -g rg-docintake-dev -f infra/main.bicep -p infra/main.dev.bicepparam
  az deployment group create  -g rg-docintake-dev -f infra/main.bicep -p infra/main.dev.bicepparam
  ~~~
- Use `uniqueString(resourceGroup().id)` for global names (storage, Cosmos, Service Bus).

**Done when**
- [ ] `az group delete` → `az deployment group create` → everything works again.
- [ ] No connection string with a key anywhere in app settings (only endpoints / namespaces).

---

## Phase 8 — CI/CD with GitHub Actions (OIDC) · 1 evening

**Tasks**
1. Create an app registration with a **federated credential** (no client secret):
   ~~~bash
   APP_ID=$(az ad app create --display-name gh-docintake --query appId -o tsv)
   az ad sp create --id $APP_ID
   az ad app federated-credential create --id $APP_ID --parameters '{
     "name": "gh-dev", "issuer": "https://token.actions.githubusercontent.com",
     "subject": "repo:<github-user>/docintake:environment:dev",
     "audiences": ["api://AzureADTokenExchange"] }'
   az role assignment create --assignee $APP_ID --role Contributor \
     --scope $(az group show -n rg-docintake-dev --query id -o tsv)
   ~~~
   (Role assignments in Bicep need more than Contributor: add "Role Based Access Control Administrator" on the resource group, limited to the roles you use.)
2. GitHub: create environment `dev`, add secrets `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`.
3. `.github/workflows/ci.yml`: on PR → build + test.
4. `.github/workflows/deploy.yml`: on push to main:
   ~~~yaml
   permissions: { id-token: write, contents: read }
   jobs:
     deploy:
       runs-on: ubuntu-latest
       environment: dev
       steps:
         - uses: actions/checkout@v4
         - uses: actions/setup-dotnet@v4
           with: { global-json-file: global.json }
         - run: dotnet test
         - uses: azure/login@v2
           with:
             client-id: ${{ secrets.AZURE_CLIENT_ID }}
             tenant-id: ${{ secrets.AZURE_TENANT_ID }}
             subscription-id: ${{ secrets.AZURE_SUBSCRIPTION_ID }}
         - run: az deployment group create -g rg-docintake-dev -f infra/main.bicep -p infra/main.dev.bicepparam
         - run: dotnet publish src/DocIntake.Functions -c Release -o out/func
         - uses: Azure/functions-action@v1
           with: { app-name: <function app name>, package: out/func }
         - run: dotnet publish src/DocIntake.Api -c Release -o out/api
         - uses: azure/webapps-deploy@v3
           with: { app-name: <api app name>, package: out/api }
   ~~~

**Done when**
- [ ] A PR shows a green build. Merge → deploy runs → `/health` works in Azure.

---

## Phase 9 — Event Grid: BlobCreated → Service Bus · 1 evening

**Goal:** fix the dual-write problem from Phase 2. The API only uploads the blob (with metadata) and writes SQL. **Event Grid** sends `BlobCreated` to the queue.

**Tasks**
1. Set blob metadata on upload: `documentId`, `clinicId`.
2. Event Grid system topic on the storage account → subscription → endpoint type **Service Bus queue** `documents-to-ocr`. Filter: subject begins with `/blobServices/default/containers/incoming/`, event type `Microsoft.Storage.BlobCreated`. Put it in Bicep.
3. Change `OcrWorker` to read the Event Grid schema (`subject` = blob path, `data.url`). Read metadata from the blob to get `documentId`.
4. Remove the Service Bus send from the API.

**Done when**
- [ ] Upload → OCR still runs, and the API has no Service Bus code.
- [ ] You can explain: "Event Grid = something happened. Service Bus = work to do. Event Grid → Service Bus gives me retries, DLQ and back-pressure."

**What can go wrong**
- Event Grid is at-least-once → duplicates possible. Your status check from Phase 2 already handles it.

---

## Phase 10 — Logic App: email notification · 1 evening

**Tasks**
1. Create a **Logic App (Consumption)** in the portal.
2. Trigger: Service Bus → "When a message is received in a topic subscription (auto-complete)" → topic `document-confirmed`, subscription `notify`. Connect with **managed identity** (turn on the Logic App's identity, give it Data Receiver).
3. Parse JSON (schema from `DocumentConfirmed`).
4. Action: Outlook.com / Office 365 → "Send an email": "Document <id> for clinic <clinicId> was confirmed."
5. Export the Logic App definition (Code view) to `infra/logicapp/notify.json`.

**Bonus:** a second Logic App: "When a new email arrives with attachment" → save attachment to Blob `incoming/` → the same pipeline runs. This is a realistic "legacy fax/email intake" story.

**Done when**
- [ ] Confirm a document → email arrives.
- [ ] You can explain when you choose Logic Apps vs Functions.

---

## Phase 11 — Network hardening · 1 evening, then delete

**Warning:** Private Endpoints cost per hour. Service Bus Private Endpoints need the **Premium** tier (expensive) — skip Service Bus here, just know this fact. Build it, test it, delete it the same day.

**Tasks**
1. VNet `vnet-docintake` with subnets: `snet-func` (delegated to `Microsoft.App/environments` for Flex Consumption), `snet-pe` (private endpoints).
2. Private Endpoints + Private DNS zones for: Storage (blob) `privatelink.blob.core.windows.net`, Key Vault `privatelink.vaultcore.azure.net`, Cosmos `privatelink.documents.azure.com`, SQL `privatelink.database.windows.net`.
3. Function App: VNet integration into `snet-func`.
4. Turn off public network access on Storage, Key Vault, Cosmos, SQL.

**Done when**
- [ ] The pipeline still works in Azure.
- [ ] From your laptop, `az storage blob list --auth-mode login ...` fails (public access off).
- [ ] `nslookup <storage>.blob.core.windows.net` from inside the VNet returns a `10.x` address.

---

## Phase 12 — Bonus: Azure OpenAI classification · 1 evening

**Goal:** before OCR field mapping, classify the document: `referral`, `lab_result`, `invoice`, `other`.

**Tasks**
1. Create an Azure OpenAI / Foundry resource, deploy a small model, give the Function "Cognitive Services OpenAI User".
2. Send **only the OCR text of page 1**, not the image. Remove names if not needed.
3. Ask for **structured output** (JSON schema): `{ "type": "referral|lab_result|invoice|other", "confidence": 0..1 }`.
4. Store the type in SQL. Low confidence → `NeedsReview`.

**Talking points:** data stays in your Azure tenant and region, prompts are not used for training, human-in-the-loop for medical data.

---

## Phase 14 — Docs · 1 evening

- `docs/architecture.md` — the diagram + one paragraph per component.
- `docs/adr/` — one page each (Context, Decision, Consequences):
  - ADR-001 SQL for workflow + Cosmos for OCR JSON
  - ADR-002 Event Grid → Service Bus instead of direct send (dual write)
  - ADR-003 Functions Flex Consumption vs Premium vs Container Apps
  - ADR-004 Confidence threshold 0.8 + human review
  - ADR-005 Managed identity everywhere, no keys
- `docs/runbook.md` — "Messages in the DLQ: how to look, fix, replay" (Service Bus Explorer → resubmit).
- **Practice:** explain the whole system out loud in **5 minutes**, in English, with the diagram. Then answer: "What breaks first at 100× load?" (Document Intelligence rate limits → queue absorbs it; scale out workers; consider S0 tier.)

---

## Cleanup

~~~bash
az group delete -n rg-docintake-dev --yes --no-wait
az ad app delete --id <APP_ID>      # the GitHub OIDC app registration
~~~
