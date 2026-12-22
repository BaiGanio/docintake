# ADR-004 — Confidence threshold 0.8 and human review

**Status:** Planned (not built yet). Change to "Accepted" when it works.

## Context

OCR makes mistakes. The service gives a confidence score for each field. A wrong value in a medical document can hurt someone.

## Decision

If one required field is missing or below 0.8, the document gets `NeedsReview`. The threshold is a setting: `Ocr:ReviewThreshold`. A person confirms before data goes to other systems.

## Consequences

- Good: weak results do not pass unseen.
- Good: we can change the number without new code.
- Bad: a wrong value can have a high score. `Extracted` does not mean "correct".
- Bad: a high threshold means more work for reviewers. They may start to click without reading.

**Honest note:** 0.8 is a guess. To set it well, compare OCR results with checked documents and count the errors at different thresholds.
