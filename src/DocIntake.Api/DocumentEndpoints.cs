using System.Security.Cryptography;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using DocIntake.Core;
using DocIntake.Core.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DocIntake.Api;

public static class DocumentEndpoints
{
    public static void MapDocuments(this WebApplication app)
    {
        app.MapPost("/documents", UploadAsync).DisableAntiforgery();
        app.MapGet("/documents", ListAsync);
        app.MapGet("/documents/{id:guid}", GetAsync);
    }

    private static async Task<IResult> UploadAsync(
        [FromForm] string? clinicId, IFormFile? file,
        BlobServiceClient blobs, DocIntakeDb db, CancellationToken ct)
    {
        if (file is null)
            return Results.Problem("A file is required.", statusCode: 400);

        await using var stream = file.OpenReadStream();

        // 1. Validate
        var head = new byte[8];
        var read = await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var error = UploadRules.Validate(clinicId, file.Length, file.ContentType, head.AsSpan(0, read));
        if (error is not null)
            return Results.Problem(error, statusCode: 400);

        // 2. Hash
        stream.Position = 0;
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));

        // 3. Already known?
        var existing = await FindAsync(db, clinicId!, sha, ct);
        if (existing is not null)
            return Results.Ok(new { existing.Id, existing.Status });

        // 4. Blob first. Same name = same bytes, so overwrite is safe on a second try.
        stream.Position = 0;
        var now = DateTimeOffset.UtcNow;
        var blobName = FormattableString.Invariant(
            $"{clinicId}/{now:yyyy}/{now:MM}/{sha}{UploadRules.ExtensionFor(file.ContentType)}");
        var container = blobs.GetBlobContainerClient("incoming");
        await container.CreateIfNotExistsAsync(cancellationToken: ct);
        await container.GetBlobClient(blobName).UploadAsync(stream, new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = file.ContentType }
        }, ct);

        // 5. SQL row second
        var doc = new Document
        {
            ClinicId = clinicId!,
            FileName = Path.GetFileName(file.FileName),
            BlobName = blobName,
            Sha256 = sha,
            ContentType = file.ContentType,
            Status = DocumentStatus.Received,
            CreatedAt = now
        };
        db.Documents.Add(doc);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Another request saved the same file a moment ago. Return that one.
            var winner = await FindAsync(db, clinicId!, sha, ct);
            return Results.Ok(new { winner!.Id, winner.Status });
        }

        return Results.Created($"/documents/{doc.Id}", new { doc.Id, doc.Status });
    }

    private static async Task<IResult> ListAsync(string? clinicId, DocIntakeDb db, CancellationToken ct)
    {
        if (!UploadRules.IsClinicId(clinicId))
            return Results.Problem("clinicId must be 1-50 characters: a-z, 0-9 or '-'.", statusCode: 400);

        var docs = await db.Documents.AsNoTracking()
            .Where(d => d.ClinicId == clinicId)
            .OrderByDescending(d => d.CreatedAt)
            .Take(50)
            .Select(d => new { d.Id, d.Status, d.FileName, d.CreatedAt, d.UpdatedAt })
            .ToListAsync(ct);
        return Results.Ok(docs);
    }

    private static async Task<IResult> GetAsync(Guid id, DocIntakeDb db, CancellationToken ct)
    {
        var doc = await db.Documents.AsNoTracking()
            .Where(d => d.Id == id)
            .Select(d => new { d.Id, d.Status, d.FileName, d.CreatedAt, d.UpdatedAt })
            .FirstOrDefaultAsync(ct);
        return doc is null ? Results.NotFound() : Results.Ok(doc);
    }

    private static Task<Document?> FindAsync(DocIntakeDb db, string clinicId, string sha, CancellationToken ct) =>
        db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.ClinicId == clinicId && d.Sha256 == sha, ct);
}