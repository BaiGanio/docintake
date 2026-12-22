# ADR-002 — Event Grid → Service Bus instead of a direct send

**Status:** Planned (not built yet). Change to "Accepted" when it works.

## Context

In phase 2, the API writes to SQL and then sends a message. If the send fails, the document stays in `Received`. This is the dual-write problem.

Options: an outbox table with a background sender, or Event Grid on the storage account.

## Decision

From phase 9, the API does not send. Event Grid sends `BlobCreated` to the queue `documents-to-ocr`. Until then, the API sends directly, and a second upload of the same file sends again.

## Consequences

- Good: a stored file creates the message. The API has no Service Bus send for uploads.
- Good: the queue still gives retries, dead-lettering and back-pressure.
- Bad: Event Grid can deliver twice. The status check in `DocumentProcessor` handles this.
- Bad: the API still writes to two places, Blob and SQL.
- **To solve in phase 9:** the API saves the blob before the SQL row. The message can arrive before the row exists, and the worker would dead-letter it as `NotFound`. Let the worker retry with a delay, or write the row first.
- **To solve in phase 9:** a second upload that overwrites the blob creates a new event. That is safe only because of the status check.

**Honest note:** an outbox gives a stronger guarantee inside our own code, but needs more code.
