# ADR-001 — SQL for workflow, Cosmos DB for OCR JSON

**Status:** Planned (not built yet). Change to "Accepted" when it works.

## Context

We store two kinds of data. The workflow is small and has a fixed shape: status, clinic, dates. The OCR result is large JSON, and its shape changes with the document type.

## Decision

Azure SQL holds the workflow. Cosmos DB holds the OCR result, with partition key `/clinicId`.

## Consequences

- Good: SQL gives transactions, a unique index and easy reports.
- Good: Cosmos DB reads one result by id and clinic at low cost.
- Bad: two databases to run, secure and pay for.
- Bad: no shared transaction. OCR data can exist while the status is old. The save to Cosmos is an upsert, so a retry is safe.
- Bad: one very large clinic can become a hot partition.

**Honest note:** a JSON column in SQL, or a JSON file in Blob Storage, would be enough at this size. We also choose Cosmos DB to learn it.
