using Microsoft.EntityFrameworkCore;

namespace DocIntake.Core.Data;

public class Document
{
    public Guid Id { get; set; }
    public string ClinicId { get; set; } = "";
    public string FileName { get; set; } = "";
    public string BlobName { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string ContentType { get; set; } = "";
    public DocumentStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public byte[] RowVersion { get; set; } = [];
}

public class DocIntakeDb(DbContextOptions<DocIntakeDb> options): DbContext(options)
{
    public DbSet<Document> Documents => Set<Document>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Document>(e =>
        {
            e.Property(d => d.ClinicId).HasMaxLength(50);
            e.Property(d => d.FileName).HasMaxLength(260);
            e.Property(d => d.BlobName).HasMaxLength(200);
            e.Property(d => d.Sha256).HasMaxLength(64);
            e.Property(d => d.ContentType).HasMaxLength(100);
            e.Property(d => d.RowVersion).IsRowVersion();

            // Same file + same clinic = one document. Another clinic gets its own.
            e.HasIndex(d => new { d.ClinicId, d.Sha256 }).IsUnique();

            // For the list: one clinic, newest first.
            e.HasIndex(d => new { d.ClinicId, d.CreatedAt });
        });
    }
}