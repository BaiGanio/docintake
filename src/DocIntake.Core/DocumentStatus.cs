namespace DocIntake.Core;

/// <summary>Lifecycle of one uploaded document. See docs/PLAN.md, Phase 2.</summary>
public enum DocumentStatus
{
    Received = 0,      // file is in Blob Storage, row is in SQL
    Processing = 1,    // OCR worker picked it up
    NeedsReview = 2,   // OCR done, at least one field below the confidence threshold
    Extracted = 3,     // OCR done, all fields above the threshold
    Confirmed = 4,     // a person checked and confirmed the fields
    Failed = 5         // gave up (message went to the dead-letter queue)
}
