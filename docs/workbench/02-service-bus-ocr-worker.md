# Chapter 2 — Service Bus + OcrWorker (fake OCR)

```mermaid
flowchart LR
    api["DocIntake.Api"] -->|"DocumentReceived"| queue["Queue: documents-to-ocr"]
    queue -->|"trigger"| worker["OcrWorker (Function)"]
    worker --> proc["DocumentProcessor (Core)"]
    proc -->|"read file"| blob[("Blob Storage: incoming")]
    proc -->|"IOcrClient"| ocr["FakeOcrClient"]
    proc -->|"update status"| sql[("SQL: Documents")]
    worker -->|"5th try failed"| dlq["Dead-letter queue"]
```

## Goal

After an upload, a message goes to a queue. A Function takes it and runs a fake OCR. You learn retries, the dead-letter queue (DLQ: the place for messages that failed too often) and safe repeats.

## Before you start

- Chapter 1 is done.
- `az login` works, and the group `rg-docintake-dev` exists.
- `func --version` prints 4.x. If not: `brew tap azure/functions && brew install azure-functions-core-tools@4`.
- **Cost:** Service Bus Standard has a base price while it exists.
- Branch: `phase-02-service-bus`.

## Steps

### Step 1 — Create the queue

```bash
SB=sb-docintake-<you>
az servicebus namespace create -g rg-docintake-dev -n $SB --sku Standard
az servicebus queue create -g rg-docintake-dev --namespace-name $SB -n documents-to-ocr \
  --max-delivery-count 5 --lock-duration PT1M \
  --enable-duplicate-detection true --duplicate-detection-history-time-window PT10M
az role assignment create --role "Azure Service Bus Data Owner" \
  --assignee $(az ad signed-in-user show --query id -o tsv) \
  --scope $(az servicebus namespace show -g rg-docintake-dev -n $SB --query id -o tsv)
```

**Hints**
- You can turn on duplicate detection only when you create the queue.
- A new role can take a few minutes to work. `Unauthorized` right after this step is normal.

**Commit:** none. This step only changes Azure.

### Step 2 — Send the message from the API

```bash
dotnet add src/DocIntake.Api package Azure.Messaging.ServiceBus
dotnet add src/DocIntake.Api package Azure.Identity
dotnet user-secrets set ServiceBus:Namespace 'sb-docintake-<you>.servicebus.windows.net' -p src/DocIntake.Api
```

Create `src/DocIntake.Api/DocumentQueue.cs` with `IDocumentQueue` and `ServiceBusDocumentQueue`.

**Hints**
- The interface lets the tests run without Azure.
- Use the document id as `MessageId`. The queue then drops a repeat inside 10 minutes.
- Create one sender and keep it. It is safe to share.

<details>
<summary>Full answer: `src/DocIntake.Api/DocumentQueue.cs`</summary>

```csharp
using Azure.Messaging.ServiceBus;
using DocIntake.Core;

namespace DocIntake.Api;

public interface IDocumentQueue
{
    Task SendAsync(DocumentReceived message, CancellationToken ct);
}

public sealed class ServiceBusDocumentQueue(ServiceBusClient client) : IDocumentQueue
{
    private readonly ServiceBusSender _sender = client.CreateSender("documents-to-ocr");

    public Task SendAsync(DocumentReceived message, CancellationToken ct) =>
        _sender.SendMessageAsync(new ServiceBusMessage(BinaryData.FromObjectAsJson(message))
        {
            MessageId = message.DocumentId.ToString(),   // the queue drops a repeat within 10 minutes
            Subject = nameof(DocumentReceived),
            ContentType = "application/json"
        }, ct);
}
```

</details>

Now change `src/DocIntake.Api/DocumentEndpoints.cs`:
1. Add `IDocumentQueue queue` to the parameters of `UploadAsync`.
2. Send after the SQL insert.
3. If the document exists and still has status `Received`, send again.

**Hint:** point 3 is a small repair. If the first send failed, the user can upload the file again to restart it.

<details>
<summary>Full answer: the changed parts</summary>

Replace the "Already known?" block:

```csharp
        if (existing is not null)
        {
            // Still waiting? The first send may have failed, so send again.
            if (existing.Status == DocumentStatus.Received)
                await queue.SendAsync(ToMessage(existing), ct);
            return Results.Ok(new { existing.Id, existing.Status });
        }
```

Add this before `return Results.Created`:

```csharp
        // 6. Tell the worker
        await queue.SendAsync(ToMessage(doc), ct);
```

Add this helper:

```csharp
    private static DocumentReceived ToMessage(Document d) => new(d.Id, d.ClinicId, d.BlobName, d.Sha256);
```

</details>

In `src/DocIntake.Api/Program.cs`, add `using Azure.Identity;` and replace the `AddAzureClients` call.

**Hint:** `DefaultAzureCredential` uses your `az login` here. In Azure it uses the managed identity. The code is the same.

<details>
<summary>Full answer: the new registration</summary>

```csharp
builder.Services.AddAzureClients(c =>
{
    c.AddBlobServiceClient(builder.Configuration["Storage:ConnectionString"]);
    c.AddServiceBusClientWithNamespace(builder.Configuration["ServiceBus:Namespace"]);
    c.UseCredential(new DefaultAzureCredential());
});
builder.Services.AddSingleton<IDocumentQueue, ServiceBusDocumentQueue>();
```

</details>

**Hint:** the API tests from Chapter 1 can fail from here until you change the helper in [Tests](#tests).

**Commit:** `feat(api): send document message to service bus`

### Step 3 — The OCR contract

Create `src/DocIntake.Core/Ocr/Ocr.cs`: the records, `IOcrClient`, `IDocumentFiles` and `OcrRules`.

**Hint:** `Any()` on an empty list is `false`. Without the `Count == 0` check, a blank page would become `Extracted`.

<details>
<summary>Full answer: `src/DocIntake.Core/Ocr/Ocr.cs`</summary>

```csharp
namespace DocIntake.Core.Ocr;

public sealed record OcrField(string Name, string? Value, float Confidence);
public sealed record OcrResult(string ModelId, int PageCount, IReadOnlyList<OcrField> Fields, string RawJson);

public interface IOcrClient
{
    Task<OcrResult> AnalyzeAsync(Stream document, CancellationToken ct);
}

public interface IDocumentFiles
{
    Task<Stream> OpenReadAsync(string blobName, CancellationToken ct);
}

public static class OcrRules
{
    /// <summary>No fields, or one weak field, means a person must look.</summary>
    public static DocumentStatus Decide(IReadOnlyList<OcrField> fields, float threshold) =>
        fields.Count == 0 || fields.Any(f => f.Confidence < threshold)
            ? DocumentStatus.NeedsReview
            : DocumentStatus.Extracted;
}
```

</details>

**Commit:** `feat(core): add ocr contract and review rules`

### Step 4 — DocumentProcessor

Create `src/DocIntake.Core/Ocr/DocumentProcessor.cs`. It holds the logic. The Function class stays thin, so you can test without a Functions host.

**Hints**
- Check the status first. Only `Received` and `Processing` may continue. This makes a repeat safe.
- `Processing` must continue too. The earlier try may have crashed.
- Do not catch the OCR error here. The queue needs the error to try again.
- `MarkFailedAsync` uses `ExecuteUpdateAsync`. It works even if the DbContext holds old data after an error.

<details>
<summary>Full answer: `src/DocIntake.Core/Ocr/DocumentProcessor.cs`</summary>

```csharp
using DocIntake.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntake.Core.Ocr;

public enum ProcessOutcome { Done, AlreadyDone, NotFound }
public sealed record OcrSettings(float ReviewThreshold);

public sealed class DocumentProcessor(DocIntakeDb db, IDocumentFiles files, IOcrClient ocr, OcrSettings settings)
{
    public async Task<ProcessOutcome> ProcessAsync(DocumentReceived evt, CancellationToken ct)
    {
        var doc = await db.Documents.FindAsync([evt.DocumentId], ct);
        if (doc is null) return ProcessOutcome.NotFound;

        // Processing is allowed: an earlier try may have crashed halfway.
        if (doc.Status is not (DocumentStatus.Received or DocumentStatus.Processing))
            return ProcessOutcome.AlreadyDone;

        doc.Status = DocumentStatus.Processing;
        doc.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        await using var stream = await files.OpenReadAsync(doc.BlobName, ct);
        var result = await ocr.AnalyzeAsync(stream, ct);      // throws -> Service Bus tries again

        doc.Status = OcrRules.Decide(result.Fields, settings.ReviewThreshold);
        doc.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return ProcessOutcome.Done;
    }

    public Task MarkFailedAsync(Guid documentId, CancellationToken ct) =>
        db.Documents
            .Where(d => d.Id == documentId &&
                        (d.Status == DocumentStatus.Received || d.Status == DocumentStatus.Processing))
            .ExecuteUpdateAsync(s => s
                .SetProperty(d => d.Status, DocumentStatus.Failed)
                .SetProperty(d => d.UpdatedAt, DateTimeOffset.UtcNow), ct);
}
```

</details>

**Commit:** `feat(core): add document processor`

### Step 5 — The Function

```bash
dotnet add src/DocIntake.Functions package Microsoft.Azure.Functions.Worker.Extensions.ServiceBus
dotnet add src/DocIntake.Functions package Azure.Storage.Blobs
dotnet add src/DocIntake.Functions package Microsoft.Extensions.Azure
```

Create three files in `src/DocIntake.Functions/`.

**Hints**
- `host.json` has `autoCompleteMessages: false`. You must complete or dead-letter each message.
- If you throw, the queue gives the message back **at once**. There is no wait between tries.
- On the 5th try, set status `Failed` and dead-letter the message yourself. The message stays in the DLQ, so a person can look at it.
- The fake OCR cannot see the file name. It looks for a marker text inside the file.

<details>
<summary>Full answer: `FakeOcrClient.cs`</summary>

```csharp
using System.Text;
using DocIntake.Core.Ocr;

namespace DocIntake.Functions;

/// <summary>No real OCR. A marker text inside the file picks the result.</summary>
public sealed class FakeOcrClient : IOcrClient
{
    public async Task<OcrResult> AnalyzeAsync(Stream document, CancellationToken ct)
    {
        using var reader = new StreamReader(document, Encoding.Latin1);
        var text = await reader.ReadToEndAsync(ct);

        if (text.Contains("FAKE-OCR-FAIL"))
            throw new InvalidOperationException("Fake OCR failure.");

        var confidence = text.Contains("FAKE-OCR-LOW") ? 0.4f : 0.95f;
        return new OcrResult("fake", 1, [new OcrField("PatientName", "Test Person", confidence)], "{}");
    }
}
```

</details>

<details>
<summary>Full answer: `BlobDocumentFiles.cs`</summary>

```csharp
using Azure.Storage.Blobs;
using DocIntake.Core.Ocr;

namespace DocIntake.Functions;

public sealed class BlobDocumentFiles(BlobServiceClient blobs) : IDocumentFiles
{
    public Task<Stream> OpenReadAsync(string blobName, CancellationToken ct) =>
        blobs.GetBlobContainerClient("incoming").GetBlobClient(blobName)
            .OpenReadAsync(cancellationToken: ct);
}
```

</details>

<details>
<summary>Full answer: `OcrWorker.cs`</summary>

```csharp
using Azure.Messaging.ServiceBus;
using DocIntake.Core;
using DocIntake.Core.Ocr;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace DocIntake.Functions;

public sealed class OcrWorker(DocumentProcessor processor, ILogger<OcrWorker> log)
{
    private const int MaxDeliveryCount = 5;   // keep equal to the queue setting

    [Function(nameof(OcrWorker))]
    public async Task Run(
        [ServiceBusTrigger("documents-to-ocr", Connection = "ServiceBus")] ServiceBusReceivedMessage msg,
        ServiceBusMessageActions actions, CancellationToken ct)
    {
        var evt = msg.Body.ToObjectFromJson<DocumentReceived>()!;
        ProcessOutcome outcome;
        try
        {
            outcome = await processor.ProcessAsync(evt, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && msg.DeliveryCount >= MaxDeliveryCount)
        {
            // Last try. Log the type only: an error text could hold patient data.
            log.LogError("OCR gave up on {DocumentId}: {ErrorType}", evt.DocumentId, ex.GetType().Name);
            await processor.MarkFailedAsync(evt.DocumentId, ct);
            await actions.DeadLetterMessageAsync(msg, null, "OcrFailed", ex.GetType().Name, ct);
            return;
        }

        if (outcome == ProcessOutcome.NotFound)
        {
            await actions.DeadLetterMessageAsync(msg, null, "NotFound", "No SQL row", ct);
            return;
        }

        log.LogInformation("OCR message for {DocumentId}: {Outcome}", evt.DocumentId, outcome);
        await actions.CompleteMessageAsync(msg, ct);
    }
}
```

</details>

<details>
<summary>Full answer: `Program.cs`</summary>

```csharp
using System.Globalization;
using DocIntake.Core.Data;
using DocIntake.Core.Ocr;
using DocIntake.Functions;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Azure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);
var config = builder.Configuration;

builder.Services.AddDbContext<DocIntakeDb>(o => o.UseSqlServer(config["Sql"]));
builder.Services.AddAzureClients(c => c.AddBlobServiceClient(config["Storage:ConnectionString"]));
builder.Services.AddSingleton(new OcrSettings(
    float.Parse(config["Ocr:ReviewThreshold"] ?? "0.8", CultureInfo.InvariantCulture)));
builder.Services.AddSingleton<IDocumentFiles, BlobDocumentFiles>();
builder.Services.AddSingleton<IOcrClient, FakeOcrClient>();
builder.Services.AddScoped<DocumentProcessor>();

builder.Build().Run();
```

</details>

**Commit:** `feat(worker): add ocr worker with fake ocr`

### Step 6 — Local settings

```bash
cp src/DocIntake.Functions/local.settings.example.json src/DocIntake.Functions/local.settings.json
```

Set `ServiceBus__fullyQualifiedNamespace` and the password in `Sql`. Add one line to `Values`:

```json
"Storage__ConnectionString": "UseDevelopmentStorage=true"
```

**Hint:** `__` in a setting name becomes `:` in .NET.

**Commit:** none. Git ignores `local.settings.json`.

### Step 7 — Try it by hand

```bash
printf '%%PDF-1.7\nFAKE-OCR-LOW\n'  > samples/low.pdf
printf '%%PDF-1.7\nFAKE-OCR-FAIL\n' > samples/bad.pdf
dotnet run --project src/DocIntake.Api          # terminal 1
cd src/DocIntake.Functions && func start        # terminal 2
```

Upload `low.pdf` and `bad.pdf` with the `curl` line from Chapter 1. Then call `GET /documents/{id}`.

**Commit:** `chore(samples): add low and failing ocr samples`

## Tests

### Change the helper

The API now needs a queue. Give the tests a fake one.

**`tests/DocIntake.Tests/FakeQueue.cs`**

```csharp
using System.Collections.Concurrent;
using DocIntake.Api;
using DocIntake.Core;

namespace DocIntake.Tests;

public sealed class FakeQueue : IDocumentQueue
{
    public ConcurrentQueue<DocumentReceived> Sent { get; } = new();

    public Task SendAsync(DocumentReceived message, CancellationToken ct)
    {
        Sent.Enqueue(message);
        return Task.CompletedTask;
    }
}
```

Replace the helper from Chapter 1:

**`tests/DocIntake.Tests/ApiFactory.cs`**

```csharp
using DocIntake.Api;
using DocIntake.Core.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

    public FakeQueue Queue { get; } = new();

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
        builder.ConfigureTestServices(s =>
        {
            s.RemoveAll<IDocumentQueue>();
            s.AddSingleton<IDocumentQueue>(Queue);
        });
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        await _sql.DisposeAsync();
        await _azurite.DisposeAsync();
    }
}
```

**Commit:** `test(api): use a fake queue`

### Test 1 — The upload sends a message

Add this to `UploadApiTests`:

```csharp
    [Fact]
    public async Task Upload_sends_one_message_to_the_queue()
    {
        var reply = await factory.CreateClient().PostAsync("/documents", Form("clinic-01", "%PDF-1.7 queue"));

        var body = await reply.Content.ReadFromJsonAsync<UploadReply>();
        Assert.Single(factory.Queue.Sent, m => m.DocumentId == body!.Id);
    }
```

**Commit:** `test(api): check that an upload sends a message`

### Tests 2 and 3 — The processor

**`tests/DocIntake.Tests/DocumentProcessorTests.cs`**

```csharp
using DocIntake.Core;
using DocIntake.Core.Data;
using DocIntake.Core.Ocr;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntake.Tests;

public class DocumentProcessorTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Theory]
    [InlineData(0.95f, DocumentStatus.Extracted)]
    [InlineData(0.40f, DocumentStatus.NeedsReview)]
    public async Task Confidence_decides_the_status(float confidence, DocumentStatus expected)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocIntakeDb>();
        var evt = await SeedAsync(db);

        var outcome = await Processor(db, new StubOcr(confidence)).ProcessAsync(evt, default);

        Assert.Equal(ProcessOutcome.Done, outcome);
        Assert.Equal(expected, (await db.Documents.FindAsync(evt.DocumentId))!.Status);
    }

    [Fact]
    public async Task Same_message_twice_runs_OCR_once()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DocIntakeDb>();
        var evt = await SeedAsync(db);
        var ocr = new StubOcr(0.95f);
        var processor = Processor(db, ocr);

        await processor.ProcessAsync(evt, default);
        var second = await processor.ProcessAsync(evt, default);

        Assert.Equal(ProcessOutcome.AlreadyDone, second);
        Assert.Equal(1, ocr.Calls);
    }

    private static DocumentProcessor Processor(DocIntakeDb db, IOcrClient ocr) =>
        new(db, new StubFiles(), ocr, new OcrSettings(0.8f));

    private static async Task<DocumentReceived> SeedAsync(DocIntakeDb db)
    {
        var id = Guid.NewGuid();
        var doc = new Document { Id = id, ClinicId = "clinic-01", Sha256 = id.ToString("N"), BlobName = "x.pdf" };
        db.Documents.Add(doc);
        await db.SaveChangesAsync();
        return new DocumentReceived(id, doc.ClinicId, doc.BlobName, doc.Sha256);
    }

    private sealed class StubFiles : IDocumentFiles
    {
        public Task<Stream> OpenReadAsync(string blobName, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream());
    }

    private sealed class StubOcr(float confidence) : IOcrClient
    {
        public int Calls { get; private set; }

        public Task<OcrResult> AnalyzeAsync(Stream document, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new OcrResult("stub", 1, [new OcrField("PatientName", "Test Person", confidence)], "{}"));
        }
    }
}
```

**Commit:** `test(core): cover document processor`

## Done when

- [ ] `dotnet test` passes.
- [ ] `ok.pdf` → `Extracted`. `low.pdf` → `NeedsReview`.
- [ ] `bad.pdf` → 5 tries → `Failed`. The message is in the DLQ with reason `OcrFailed`.
- [ ] Send one message again by hand with a **new** `MessageId` (portal → Service Bus Explorer). The log says `AlreadyDone`.

## Q and A

**Why a queue? Why not call OCR in the API?**
OCR is slow and can fail. With a queue, the user gets a quick answer. Work waits safely when OCR is down.

**Is each message processed exactly once?**
No. Service Bus can deliver a message more than once. The status check makes a repeat harmless. If the worker crashes after OCR but before the save, OCR runs again and costs again.

**What if two workers get the same document at the same time?**
`RowVersion` lets only one save win. The other gets an error, and its message comes back. OCR may still run twice.

**What if the SQL insert works but the send fails?**
The document stays in `Received`, and the user gets an error. This is the dual-write problem: two systems, no shared transaction. A new upload of the same file sends again. That is a patch. Good fixes are an outbox or Event Grid. See [ADR-002](../adr/002-event-grid-to-service-bus.md).

**Why do you dead-letter by hand on try 5?**
Then I can set `Failed` in SQL and give a clear reason. The weak spot: if the whole process dies on all 5 tries, Service Bus dead-letters the message, but SQL still says `Processing`. The runbook covers this.

**Retries happen at once. Is that good?**
Not for long problems. If a service is down for one minute, 5 fast tries are used up. The clients retry with waits inside one try. For longer problems, I would schedule the message for later.

**What if OCR takes longer than the 1-minute lock?**
The Functions host renews the lock while the function runs, up to a limit (5 minutes by default). After that, the message can come back.

**What did you not test?**
The unit and integration tests do not cover the trigger, the lock or the DLQ. I check those by hand against real Azure.

## Commit

You made one small commit after each step. `git status` must show nothing left to commit.
