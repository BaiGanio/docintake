namespace DocIntake.Core;

/// <summary>Sent to the "documents-to-ocr" queue when a new file is stored.</summary>
public sealed record DocumentReceived(Guid DocumentId, string ClinicId, string BlobName, string Sha256);

/// <summary>Published to the "document-confirmed" topic when a reviewer confirms the fields.</summary>
public sealed record DocumentConfirmed(Guid DocumentId, string ClinicId, IReadOnlyDictionary<string, string> Fields, DateTimeOffset ConfirmedAt);
