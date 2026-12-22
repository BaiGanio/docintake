# Architecture

> **State: planned.** This describes the target. Most parts are not built yet. Update this page after each phase.

```mermaid
flowchart TB
    user["Clinic user"] -->|"upload"| api["DocIntake.Api"]
    reviewer["Reviewer"] -->|"fix and confirm"| api
    api -->|"file"| blob[("Blob Storage")]
    api -->|"status"| sql[("Azure SQL")]
    blob -->|"BlobCreated"| eg["Event Grid (phase 9)"]
    eg --> queue["Queue: documents-to-ocr"]
    api -.->|"direct send, phases 2 to 8"| queue
    queue --> ocr["OcrWorker"]
    ocr -->|"analyze"| di["Document Intelligence"]
    ocr -->|"OCR JSON"| cosmos[("Cosmos DB")]
    ocr -->|"status"| sql
    api -->|"DocumentConfirmed"| topic["Topic: document-confirmed"]
    topic -->|"export"| export["ExportWorker"]
    topic -->|"notify"| logic["Logic App"]
    export -->|"JSON"| blob
    logic --> email["Email"]
```

## Components

**DocIntake.Api** takes uploads, shows status and lets reviewers fix and confirm fields. It does no OCR, so it stays fast.

**Blob Storage** keeps the original files in `incoming` and the results in `exports`.

**Azure SQL** holds the workflow: one row per document with its status. It is the source of truth for "where is my document?".

**Event Grid** (from phase 9) says "a file arrived" and puts a message in the queue. Until then, the API sends the message itself.

**Service Bus queue `documents-to-ocr`** holds the work. It absorbs peaks, retries failures and keeps bad messages in the dead-letter queue.

**OcrWorker** reads the file, calls OCR, saves the result and decides: `Extracted` or `NeedsReview`.

**Document Intelligence** reads the text and the key-value pairs.

**Cosmos DB** holds the full OCR JSON, by clinic. See [ADR-001](adr/001-sql-and-cosmos.md).

**Service Bus topic `document-confirmed`** tells other systems that a person confirmed the data. Each subscriber gets its own copy.

**ExportWorker** writes the confirmed data as JSON. **Logic App** sends an email.

**Application Insights and Key Vault** serve all parts: logs with one trace id, and the few secrets that remain.

## Status flow

```mermaid
stateDiagram-v2
    [*] --> Received
    Received --> Processing
    Processing --> Extracted
    Processing --> NeedsReview
    Processing --> Failed
    Extracted --> Confirmed
    NeedsReview --> Confirmed
    Failed --> Received: manual replay
```

## Known gaps

- No login. A caller can send any clinic id.
- No virus scan.
- No cleanup job for unused blobs.
- The review threshold is a guess, not a measurement.

## 5-minute walkthrough

Practise this out loud with the diagram.

1. **Problem (30 s):** clinics send scanned papers. People type the data by hand.
2. **Upload (60 s):** API, blob, SQL row. The same file from the same clinic counts once.
3. **OCR (90 s):** queue, worker, confidence, retries, dead-letter queue.
4. **Review and publish (60 s):** a person confirms. A topic tells the other systems.
5. **Operations (60 s):** managed identity, tracing, alert on dead letters, Bicep.

**What breaks first at 100× load?**
Document Intelligence. The free tier allows 1 analyze call per second. The queue holds the extra work, so documents are late but not lost, as long as the retries do not run out. Next steps: paid tier S0 (default 15 calls per second, can be raised), then more workers up to that limit. After that I would watch SQL. I have not run a load test.
