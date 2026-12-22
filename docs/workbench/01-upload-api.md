# Chapter 1 — Upload API → Blob + SQL

```mermaid
flowchart LR
    user["Clinic user"] --> page["Web page: index.html"]
    page -->|"POST /documents"| api["DocIntake.Api"]
    api -->|"1. check"| rules["UploadRules (Core)"]
    api -->|"2. save file"| blob[("Blob Storage: incoming")]
    api -->|"3. save row, status Received"| sql[("SQL: Documents")]
    page -->|"GET /documents?clinicId="| api
    page -->|"GET /documents/{id}"| api
```

## Goal

A user uploads a PDF, JPEG or PNG. The file goes to Blob Storage. A row goes to SQL. The same file twice from one clinic gives one document. A simple web page shows it all.

## Before you start

- `docker compose ps` shows `azurite` and `sql`.
- `dotnet build` passes.
- Branch: `phase-01-upload-api`.

## Steps

### Step 1 — Keep secrets out of Git

Add `local.settings.json` to `.gitignore`.

**Hint:** the current `.gitignore` has `.env`, but not `local.settings.json`. That file will hold your SQL password. After `git init`, prove it: `git check-ignore -v src/DocIntake.Functions/local.settings.json` must print a line. The GitHub repo is **public**, so do this before the first commit. A password that was pushed once is not secret any more.

**Commit:** `chore: ignore local.settings.json`

### Step 2 — Add packages

```bash
dotnet add src/DocIntake.Core package Microsoft.EntityFrameworkCore.SqlServer -v '10.*'
dotnet add src/DocIntake.Api package Microsoft.EntityFrameworkCore.Design -v '10.*'
dotnet add src/DocIntake.Api package Azure.Storage.Blobs
dotnet add src/DocIntake.Api package Microsoft.Extensions.Azure
dotnet new tool-manifest
dotnet tool install dotnet-ef --version '10.*'
```

**Hint:** the project uses .NET 10, so keep EF Core on version 10 too.

**Commit:** `build: add ef core and blob storage packages`

### Step 3 — Entity and DbContext

Create `src/DocIntake.Core/Data/DocIntakeDb.cs` with `Document` and `DocIntakeDb`.

**Hints**
- Put it in Core. The API needs it now, and the Function needs it in Chapter 2.
- The unique index must be on `ClinicId` **and** `Sha256`. With only `Sha256`, clinic B would get the document id of clinic A.
- Add a second index on `ClinicId` and `CreatedAt`. The document list uses it.
- SQL Server cannot index `nvarchar(max)`. Give the strings a max length.
- `IsRowVersion()` makes SQL change the value on every update. Chapter 5 uses it for conflicts.

<details>
<summary>Full answer: `src/DocIntake.Core/Data/DocIntakeDb.cs`</summary>

```csharp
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

public class DocIntakeDb(DbContextOptions<DocIntakeDb> options) : DbContext(options)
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
```

</details>

**Commit:** `feat(core): add document entity and dbcontext`

### Step 4 — Upload rules

Create `src/DocIntake.Core/UploadRules.cs`. One method takes the clinic id, size, content type and first bytes. It returns an error text or `null`.

**Hints**
- No `IFormFile` here. Plain values make it easy to test.
- The browser can lie about the content type. Also check the first bytes: `%PDF`, `FF D8 FF` (JPEG), `89 50 4E 47` (PNG).
- The clinic id becomes part of the blob name. Allow only `a-z`, `0-9` and `-`.
- Take the extension from the content type, not from the file name.

<details>
<summary>Full answer: `src/DocIntake.Core/UploadRules.cs`</summary>

```csharp
using System.Text.RegularExpressions;

namespace DocIntake.Core;

public static partial class UploadRules
{
    public const long MaxBytes = 10 * 1024 * 1024;

    /// <summary>Returns an error text, or null when the upload is fine.</summary>
    public static string? Validate(string? clinicId, long length, string? contentType, ReadOnlySpan<byte> firstBytes)
    {
        if (!IsClinicId(clinicId))
            return "clinicId must be 1-50 characters: a-z, 0-9 or '-'.";
        if (length == 0) return "The file is empty.";
        if (length > MaxBytes) return "The file is larger than 10 MB.";
        if (ExtensionFor(contentType) is null) return "Only PDF, JPEG and PNG are allowed.";
        if (!SignatureMatches(contentType!, firstBytes)) return "The file content does not match its type.";
        return null;
    }

    public static bool IsClinicId(string? value) => value is not null && ClinicIdPattern().IsMatch(value);

    public static string? ExtensionFor(string? contentType) => contentType switch
    {
        "application/pdf" => ".pdf",
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        _ => null
    };

    private static bool SignatureMatches(string contentType, ReadOnlySpan<byte> b) => contentType switch
    {
        "application/pdf" => b.StartsWith("%PDF"u8),
        "image/jpeg" => b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "image/png" => b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]),
        _ => false
    };

    [GeneratedRegex(@"\A[a-z0-9-]{1,50}\z")]
    private static partial Regex ClinicIdPattern();
}
```

</details>

**Commit:** `feat(core): add upload rules`

### Step 5 — Endpoints

Create `src/DocIntake.Api/DocumentEndpoints.cs` with `POST /documents`, `GET /documents?clinicId=` and `GET /documents/{id}`.

The order in `POST` matters:
1. Validate. Return 400 if it is bad.
2. Compute the SHA-256.
3. Look for the same clinic + hash. Return 200 if found.
4. Upload the blob.
5. Insert the row. Return 201.

**Hints**
- Set `stream.Position = 0` after each read. If you forget, you save an empty blob.
- Blob first, row second. If step 5 fails, you have an unused blob. The other order gives a row that points to nothing.
- Allow overwrite. The name contains the hash, so the same name means the same bytes. Without overwrite, a second try after a failed step 5 gets an error from Blob Storage.
- Do not set `Id`. EF Core fills it in at `db.Documents.Add(doc)`, in an order that suits SQL Server.
- Two requests can pass step 3 together. The unique index stops the second one. Catch SQL error 2601 or 2627 and return the first document.
- The list needs a limit. Without `Take(50)`, it gets slower with every upload.
- The list always needs a clinic id. Never return the documents of all clinics.

<details>
<summary>Full answer: `src/DocIntake.Api/DocumentEndpoints.cs`</summary>

```csharp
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
```

</details>

**Commit:** `feat(api): add document upload, list and get endpoints`

### Step 6 — Connect it in Program.cs

Register the DbContext and the blob client. Then call `app.MapDocuments()`. Also turn on static files, so the API can show the web page.

**Hint:** `JsonStringEnumConverter` makes the reply say `"Received"` and not `0`.

<details>
<summary>Full answer: `src/DocIntake.Api/Program.cs`</summary>

```csharp
using System.Text.Json.Serialization;
using DocIntake.Api;
using DocIntake.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Azure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));   // "Received", not 0
builder.Services.AddDbContext<DocIntakeDb>(o => o.UseSqlServer(builder.Configuration["Sql"]));
builder.Services.AddAzureClients(c =>
    c.AddBlobServiceClient(builder.Configuration["Storage:ConnectionString"]));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseDefaultFiles();   // "/" shows index.html
app.UseStaticFiles();    // serves wwwroot/

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapDocuments();

app.Run();
```

</details>

Add this to `src/DocIntake.Api/appsettings.Development.json`:

```json
"Storage": { "ConnectionString": "UseDevelopmentStorage=true" }
```

The SQL text has a password. Put it in user secrets, outside the repo:

```bash
dotnet user-secrets init -p src/DocIntake.Api
dotnet user-secrets set Sql 'Server=localhost,1433;Database=docintake;User Id=sa;Password=<from .env>;TrustServerCertificate=True' -p src/DocIntake.Api
```

**Hint:** use single quotes. In zsh, `!` inside double quotes has a special meaning.

**Commit:** `feat(api): connect sql, blob storage and web page`

### Step 7 — Create the database

```bash
dotnet ef migrations add Init -p src/DocIntake.Core -s src/DocIntake.Api
dotnet ef database update -p src/DocIntake.Core -s src/DocIntake.Api
```

**Hint:** `-p` is where the migration files go. `-s` is the app that has the settings.

**Commit:** `feat(core): add init migration`

### Step 8 — The web page

The page is ready: `src/DocIntake.Api/wwwroot/index.html`. You do not have to write it. Read the `<script>` part, because it calls your endpoints.

**Hints**
- It is one file with Bootstrap. There is no build step.
- The API serves the page, so page and API have the same address. You need no CORS setup.
- File names go in with `textContent`, not `innerHTML`. A file name with HTML inside cannot run code.
- The page asks again every 5 seconds while a document waits. In this chapter, every document stays "Waiting". The worker comes in Chapter 2.

**Commit:** none. You change no file here.

### Step 9 — Try it by hand

```bash
mkdir -p samples
printf '%%PDF-1.7\nhello\n' > samples/ok.pdf
dotnet run --project src/DocIntake.Api

# in a second terminal
curl -i -F clinicId=clinic-01 -F 'file=@samples/ok.pdf;type=application/pdf' http://localhost:5014/documents
```

Then open `http://localhost:5014` and upload the same file on the page.

**Hint:** `ok.pdf` is not a real PDF. It only has the right first bytes. Make the real fake letters for Chapter 3.

#### Look inside: SQL and files

**SQL, with DBeaver**

1. Click **New Database Connection** and pick **SQL Server**.
2. Fill in these values:

   | Field | Value |
   |---|---|
   | Host | `localhost` |
   | Port | `1433` |
   | Database | `docintake` |
   | Authentication | SQL Server Authentication |
   | User name | `sa` |
   | Password | `SQL_SA_PASSWORD` from `.env` |

3. Tick **Trust server certificate**.
4. Click **Test Connection**, then **Finish**.
5. Open `docintake` → Schemas → `dbo` → Tables → `Documents`. Your upload is one row.

**Files, with Azure Storage Explorer**

1. Install it: `brew install --cask microsoft-azure-storage-explorer`.
2. Open it and skip the sign-in. You need no Azure account.
3. Open Emulator & Attached → Storage Accounts → (Emulator - Default Ports) → Blob Containers → `incoming`.
4. Open the folders until you see the file.

**Hints**
- The SQL container signs its own certificate. Without the tick, DBeaver refuses it.
- Before Step 7, `docintake` does not exist. Connect to `master` to test the connection earlier.
- `incoming` appears after the first upload.
- `ok.pdf` does not open in a PDF viewer, because it is not a real PDF.

**Commit:** `chore(samples): add small upload sample`

### Step 10 — Show the page on GitHub Pages

1. Create `.github/workflows/pages.yml`.
2. On GitHub: Settings → Pages → Source → **GitHub Actions**.
3. Push to `main`. The page address is in the workflow run.

**Hints**
- GitHub Pages only serves files. It cannot run the API or SQL.
- The page sees the `github.io` address and shows sample data. Upload says that this is a demo.

<details>
<summary>Full answer: `.github/workflows/pages.yml`</summary>

```yaml
name: pages
on:
  push:
    branches: [main]
    paths: ['src/DocIntake.Api/wwwroot/**', '.github/workflows/pages.yml']
  workflow_dispatch:
permissions:
  contents: read
  pages: write
  id-token: write
jobs:
  deploy:
    runs-on: ubuntu-latest
    environment:
      name: github-pages
      url: ${{ steps.deployment.outputs.page_url }}
    steps:
      - uses: actions/checkout@v7
      - uses: actions/configure-pages@v6
      - uses: actions/upload-pages-artifact@v5
        with:
          path: src/DocIntake.Api/wwwroot
      - id: deployment
        uses: actions/deploy-pages@v5
```

</details>

**Commit:** `ci: publish web page to github pages` (do this before the push)

## Tests

You need Docker. The tests start their own SQL Server and Azurite, then delete them.

```bash
dotnet add tests/DocIntake.Tests package Microsoft.AspNetCore.Mvc.Testing -v '10.*'
dotnet add tests/DocIntake.Tests package Testcontainers.MsSql
dotnet add tests/DocIntake.Tests package Testcontainers.Azurite
dotnet add tests/DocIntake.Tests reference src/DocIntake.Api
```

### Test 1 — The rules (no Docker)

**`tests/DocIntake.Tests/UploadRulesTests.cs`**

```csharp
using DocIntake.Core;

namespace DocIntake.Tests;

public class UploadRulesTests
{
    private static readonly byte[] Pdf = "%PDF-1.7"u8.ToArray();

    [Fact]
    public void A_real_pdf_is_accepted() =>
        Assert.Null(UploadRules.Validate("clinic-01", 1000, "application/pdf", Pdf));

    [Theory]
    [InlineData("clinic-01", 12 * 1024 * 1024, "application/pdf")]   // too big
    [InlineData("clinic-01", 1000, "text/plain")]                    // wrong type
    [InlineData("clinic-01", 1000, "image/png")]                     // says PNG, bytes are PDF
    [InlineData("../other", 1000, "application/pdf")]                // bad clinic id
    public void A_bad_upload_is_rejected(string clinicId, long length, string contentType) =>
        Assert.NotNull(UploadRules.Validate(clinicId, length, contentType, Pdf));
}
```

**Commit:** `test(core): cover upload rules` (only `UploadRulesTests.cs`)

### Tests 2 and 3 — The real API

First the helper that starts the containers:

**`tests/DocIntake.Tests/ApiFactory.cs`**

```csharp
using DocIntake.Core.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.Azurite;
using Testcontainers.MsSql;

namespace DocIntake.Tests;

/// <summary>Runs the real API against throw-away SQL Server and Azurite containers.</summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly MsSqlContainer _sql =
        new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    private readonly AzuriteContainer _azurite =
        new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest")
            .WithCommand("--skipApiVersionCheck").Build();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_sql.StartAsync(), _azurite.StartAsync());
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DocIntakeDb>().Database.MigrateAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Sql", _sql.GetConnectionString());
        builder.UseSetting("Storage:ConnectionString", _azurite.GetConnectionString());
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        await _sql.DisposeAsync();
        await _azurite.DisposeAsync();
    }
}
```

Then the tests:

**`tests/DocIntake.Tests/UploadApiTests.cs`**

```csharp
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace DocIntake.Tests;

public class UploadApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record UploadReply(Guid Id, string Status);

    [Fact]
    public async Task Same_file_twice_gives_the_same_id()
    {
        var client = factory.CreateClient();

        var first = await client.PostAsync("/documents", Form("clinic-01", "%PDF-1.7 same"));
        var second = await client.PostAsync("/documents", Form("clinic-01", "%PDF-1.7 same"));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var a = await first.Content.ReadFromJsonAsync<UploadReply>();
        var b = await second.Content.ReadFromJsonAsync<UploadReply>();
        Assert.Equal(a!.Id, b!.Id);
        Assert.Equal("Received", a.Status);
    }

    [Fact]
    public async Task Same_file_from_two_clinics_gives_two_documents()
    {
        var client = factory.CreateClient();

        var a = await client.PostAsync("/documents", Form("clinic-a", "%PDF-1.7 shared"));
        var b = await client.PostAsync("/documents", Form("clinic-b", "%PDF-1.7 shared"));

        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);

        // The list shows only the documents of the clinic you ask for.
        var idA = (await a.Content.ReadFromJsonAsync<UploadReply>())!.Id;
        var list = await client.GetFromJsonAsync<UploadReply[]>("/documents?clinicId=clinic-a");
        Assert.Equal(idA, Assert.Single(list!).Id);
    }

    private static MultipartFormDataContent Form(string clinicId, string content)
    {
        var file = new ByteArrayContent(System.Text.Encoding.ASCII.GetBytes(content));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        return new MultipartFormDataContent
        {
            { new StringContent(clinicId), "clinicId" },
            { file, "file", "sample.pdf" }
        };
    }
}
```

**Hint:** `MigrateAsync()` needs the migration from Step 7.

**Commit:** `test(api): cover upload with real sql and azurite` (with the test `.csproj`)

## Done when

- [ ] `dotnet test` passes.
- [ ] First upload → 201. Same upload again → 200 with the same id.
- [ ] Same file with `clinicId=clinic-02` → 201 with a new id.
- [ ] The web page uploads a file and shows it in the list. Another clinic ID does not show it.
- [ ] A 12 MB file → 400. A `.txt` file → 400.
- [ ] You see the blob in Azurite (Azure Storage Explorer).

## Q and A

**Why do you hash the file?**
To find copies. The hash comes from the content, so a new file name does not matter. It finds only exact copies. A second scan of the same paper has a different hash.

**Why is the check in code not enough? You already have an index.**
The check gives a fast, friendly answer. The index gives the guarantee. Two requests at the same time can both pass the check.

**Why a Guid id, and why not `Guid.CreateVersion7()`?**
A Guid is hard to guess, and the app can make it before the save. Random Guids are bad for the SQL index, because new rows land in random places. Version 7 has the time at the start, but SQL Server sorts by the last part first, so v7 still looks random there. EF Core makes Guids in SQL Server order. In PostgreSQL I would use v7. At this size, I did not measure a speed difference. An id that is hard to guess does not replace a login check.

**Can you sort by id to get the time order?**
No. I sort by `CreatedAt`. The id order is only there to help the index.

**Blob and SQL are two systems. What if one fails?**
There is no shared transaction. I write the blob first, so the worst case is an unused blob. A second upload repairs it. I do not have a cleanup job for unused blobs.

**Is the upload safe?**
Partly. I check size, type, first bytes and clinic id. I do not scan for viruses. The first bytes do not prove that the whole file is good.

**Who can upload?**
Right now, everyone. There is no login, and the caller can send any clinic id. In production, the clinic id must come from the user's token. Both `GET` endpoints need the same check. Now anyone who knows a clinic id can see its file names. That is fine only with fake data.

**What happens when a clinic has 10,000 documents?**
The list shows only the newest 50. There is no paging yet. I would add "older than this date" paging, because the index on clinic and date fits it.

**Why plain HTML and not React?**
The page has one form and one list. One file needs no build and also works on GitHub Pages. For a big review screen, I would think again.

**Why not let the browser upload directly to Blob Storage?**
That scales better, because the API does not carry the bytes. It needs short-lived upload links (SAS) and a check after the upload. For 10 MB files, the API is simpler.

**Why Testcontainers and not an in-memory database?**
The in-memory provider does not enforce the unique index. My most important test would prove nothing.

## Commit

You made one small commit after each step. `git status` must show nothing left to commit.
