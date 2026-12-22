# Runbook

> **State: planned.** Nobody has tested these steps yet. Test them at the end of phase 2, then remove this line.

Status numbers in SQL: `Received` 0, `Processing` 1, `NeedsReview` 2, `Extracted` 3, `Confirmed` 4, `Failed` 5.

## Messages in the dead-letter queue

**Sign:** the alert "DeadletteredMessages > 0", or documents with status `Failed`.

### 1. Look

1. Open the portal → Service Bus namespace → Queues → `documents-to-ocr` → Service Bus Explorer → Dead-letter.
2. Use **Peek**. It does not remove the message.
3. Read `DeadLetterReason` and note the `DocumentId`.

| Reason | Meaning | Fix |
|---|---|---|
| `OcrFailed` | OCR failed 5 times | Read the description and the logs. Look for a bad file, a file that is too large, or 429 errors. |
| `NotFound` | No SQL row for this id | Find out why the row is missing. Do not replay before it exists. |
| `MaxDeliveryCountExceeded` | The worker crashed 5 times | Read the Function logs. SQL may still say `Processing`. |

### 2. Fix the cause

Do not replay before this. The message will only fail again.

### 3. Replay

1. Set the status back. If you skip this, the worker sees `Failed` and skips the message.
   ```sql
   UPDATE Documents SET Status = 0, UpdatedAt = SYSDATETIMEOFFSET()
   WHERE Id = '<DocumentId>' AND Status IN (1, 5);
   ```
2. Wait until 10 minutes after the last send of this message. Before that, duplicate detection can drop it with no error.
3. In Service Bus Explorer, select the message in the dead-letter queue and re-send it.
4. Check `GET /documents/{id}`. The status must change to `Extracted` or `NeedsReview`.
5. Check the dead-letter queue. If the old message is still there, remove it. This cannot be undone.

Try one message first. Then do the rest.

## Document stuck in `Received`

**Cause:** the message was not sent, or the worker does not run.

1. Check that the Function runs and the queue gets shorter.
2. If the queue is empty, upload the same file again for the same clinic. The API sends a new message.

## Document stuck in `Processing`

**Cause:** the worker crashed on every try.

1. Look for the message in the dead-letter queue.
2. Follow "Replay" above.
