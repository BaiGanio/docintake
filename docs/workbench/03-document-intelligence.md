# Chapter 3 — Real OCR with Document Intelligence

```mermaid
flowchart LR
    worker["OcrWorker"] --> proc["DocumentProcessor"]
    proc -->|"IOcrClient"| choice{"Ocr:UseFake"}
    choice -->|"true"| fake["FakeOcrClient"]
    choice -->|"false"| real["DocumentIntelligenceOcrClient"]
    real -->|"prebuilt-layout"| di["Azure Document Intelligence"]
    real -->|"key-value pairs"| mapper["FieldMapper (Core)"]
    mapper -->|"5 fields"| rules["OcrRules (Core)"]
    rules -->|"Extracted or NeedsReview"| sql[("SQL: Documents")]
```

## Goal

Replace the fake OCR with the real service. Turn labels like "DOB:" into fixed field names. Send weak results to a person.

## Before you start

- Chapter 2 is done.
- **Fake data only.** Never upload a real patient document.
- Free tier (F0) limits: 1 analyze call per second, first 2 pages only, files up to 4 MB. Check the [current limits](https://learn.microsoft.com/en-us/azure/ai-services/document-intelligence/service-limits).
- Branch: `phase-03-document-intelligence`.

## Steps

### Step 1 — Create the resource

```bash
DI=di-docintake-<you>
az cognitiveservices account create -g rg-docintake-dev -n $DI \
  --kind FormRecognizer --sku F0 -l westeurope --custom-domain $DI --yes
az role assignment create --role "Cognitive Services User" \
  --assignee $(az ad signed-in-user show --query id -o tsv) \
  --scope $(az cognitiveservices account show -g rg-docintake-dev -n $DI --query id -o tsv)
```

**Hints**
- `FormRecognizer` is the old name. Azure still uses it here.
- Login with your identity works only with `--custom-domain`.

**Commit:** none. This step only changes Azure.

### Step 2 — Map labels to fields

Create `src/DocIntake.Core/Ocr/FieldMapper.cs`. Input: pairs from OCR. Output: always the same 5 fields.

**Hints**
- Clean each label first: lower case, no ":", single spaces.
- A missing or empty field gets confidence 0. Then `OcrRules` picks `NeedsReview` with no extra code.
- Two labels can mean the same field. Keep the one with the highest confidence.
- No Azure types in this file. Then the tests need no Azure.

<details>
<summary>Full answer: `src/DocIntake.Core/Ocr/FieldMapper.cs`</summary>

```csharp
namespace DocIntake.Core.Ocr;

/// <summary>One key and value as the OCR service found them.</summary>
public sealed record OcrPair(string Key, string? Value, float Confidence);

public static class FieldMapper
{
    private static readonly string[] Required =
        ["PatientName", "DateOfBirth", "ReferringDoctor", "Reason", "DocumentDate"];

    private static readonly Dictionary<string, string> Aliases = new()
    {
        ["patient name"] = "PatientName",
        ["name of patient"] = "PatientName",
        ["dob"] = "DateOfBirth",
        ["date of birth"] = "DateOfBirth",
        ["referring doctor"] = "ReferringDoctor",
        ["referred by"] = "ReferringDoctor",
        ["reason"] = "Reason",
        ["reason for referral"] = "Reason",
        ["date"] = "DocumentDate",
        ["document date"] = "DocumentDate"
    };

    /// <summary>Always returns every required field. A missing field has confidence 0.</summary>
    public static IReadOnlyList<OcrField> Map(IEnumerable<OcrPair> pairs)
    {
        var best = pairs
            .Where(p => !string.IsNullOrWhiteSpace(p.Value) && Aliases.ContainsKey(Normalize(p.Key)))
            .GroupBy(p => Aliases[Normalize(p.Key)])
            .ToDictionary(g => g.Key, g => g.MaxBy(p => p.Confidence)!);

        return Required
            .Select(name => best.TryGetValue(name, out var p)
                ? new OcrField(name, p.Value!.Trim(), p.Confidence)
                : new OcrField(name, null, 0f))
            .ToList();
    }

    public static string Normalize(string key) =>
        string.Join(' ', key.Replace(":", " ").ToLowerInvariant()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
```

</details>

**Commit:** `feat(core): map ocr labels to fields`

### Step 3 — The real client

```bash
dotnet add src/DocIntake.Functions package Azure.AI.DocumentIntelligence
dotnet add src/DocIntake.Functions package Azure.Identity
```

Create `src/DocIntake.Functions/DocumentIntelligenceOcrClient.cs`.

**Hints**
- `prebuilt-layout` does not return key-value pairs by default. Turn on the `KeyValuePairs` feature.
- `kv.Value` can be `null`: a label with no answer.
- Log field names and confidence. Never log values.

<details>
<summary>Full answer: `src/DocIntake.Functions/DocumentIntelligenceOcrClient.cs`</summary>

```csharp
using Azure;
using Azure.AI.DocumentIntelligence;
using DocIntake.Core.Ocr;
using Microsoft.Extensions.Logging;

namespace DocIntake.Functions;

public sealed class DocumentIntelligenceOcrClient(
    DocumentIntelligenceClient client, ILogger<DocumentIntelligenceOcrClient> log) : IOcrClient
{
    private const string Model = "prebuilt-layout";

    public async Task<OcrResult> AnalyzeAsync(Stream document, CancellationToken ct)
    {
        var options = new AnalyzeDocumentOptions(Model, await BinaryData.FromStreamAsync(document, ct));
        options.Features.Add(DocumentAnalysisFeature.KeyValuePairs);

        Operation<AnalyzeResult> op = await client.AnalyzeDocumentAsync(WaitUntil.Completed, options, ct);

        var pairs = op.Value.KeyValuePairs
            .Select(kv => new OcrPair(kv.Key.Content, kv.Value?.Content, kv.Confidence));
        var fields = FieldMapper.Map(pairs);

        // Names and confidence only. Never log the values: they are patient data.
        foreach (var f in fields)
            log.LogInformation("Field {Field} has confidence {Confidence}", f.Name, f.Confidence);

        return new OcrResult(Model, op.Value.Pages.Count, fields, op.GetRawResponse().Content.ToString());
    }
}
```

</details>

**Commit:** `feat(worker): add document intelligence client`

### Step 4 — Switch with a setting

In `src/DocIntake.Functions/Program.cs`, replace the `FakeOcrClient` line. Add these usings:

```csharp
using Azure.AI.DocumentIntelligence;
using Azure.Core;
using Azure.Identity;
```

```csharp
using Microsoft.Extensions.Configuration;
```

**Hint:** the free tier answers 429 (too many requests) quickly. If you only throw, the queue uses all 5 tries at once. Let the client wait and retry inside one try.

<details>
<summary>Full answer: the new registration</summary>

```csharp
if (config.GetValue("Ocr:UseFake", true))
{
    builder.Services.AddSingleton<IOcrClient, FakeOcrClient>();
}
else
{
    var options = new DocumentIntelligenceClientOptions();
    options.Retry.Mode = RetryMode.Exponential;       // 429 = too many requests: wait, then try again
    options.Retry.Delay = TimeSpan.FromSeconds(2);
    options.Retry.MaxDelay = TimeSpan.FromSeconds(30);
    options.Retry.MaxRetries = 6;
    builder.Services.AddSingleton(new DocumentIntelligenceClient(
        new Uri(config["DocumentIntelligence:Endpoint"]!), new DefaultAzureCredential(), options));
    builder.Services.AddSingleton<IOcrClient, DocumentIntelligenceOcrClient>();
}
```

</details>

**Commit:** `feat(worker): choose fake or real ocr by setting`

### Step 5 — Settings

In `local.settings.json`, set `DocumentIntelligence__Endpoint` and `"Ocr__UseFake": "false"`.

In `host.json`, set `"maxConcurrentCalls": 1`.

**Hint:** the free tier allows 1 call per second. Four workers at once only make more 429 errors.

**Commit:** `chore(worker): process one message at a time` (only `host.json`)

### Step 6 — Make samples and try them

1. Write a fake referral letter with these labels: `Patient name:`, `Date of birth:`, `Referring doctor:`, `Reason:`, `Date:`.
2. Export it as `samples/referral.pdf`.
3. Print it and take a photo: `samples/referral-photo.jpg`. Keep it under 4 MB.
4. Export an empty page: `samples/blank.pdf`.
5. Upload all three. Use `type=image/jpeg` for the photo.

**Hint:** the field values are not saved yet. That is Chapter 4. For now, look at the names and confidence in the log.

**Commit:** `chore(samples): add fake referral documents`

## Tests

These tests need no Azure and no Docker.

**`tests/DocIntake.Tests/FieldMapperTests.cs`**

```csharp
using DocIntake.Core;
using DocIntake.Core.Ocr;

namespace DocIntake.Tests;

public class FieldMapperTests
{
    [Theory]
    [InlineData("Patient name:")]
    [InlineData("NAME OF  PATIENT")]
    public void Different_labels_give_the_same_field(string label)
    {
        var fields = FieldMapper.Map([new OcrPair(label, " Test Person ", 0.9f)]);

        Assert.Equal("Test Person", fields.Single(f => f.Name == "PatientName").Value);
    }

    [Fact]
    public void A_blank_page_needs_review()
    {
        var fields = FieldMapper.Map([]);

        Assert.Equal(5, fields.Count);
        Assert.All(fields, f => Assert.Equal(0f, f.Confidence));
        Assert.Equal(DocumentStatus.NeedsReview, OcrRules.Decide(fields, 0.8f));
    }

    [Fact]
    public void The_most_confident_answer_wins()
    {
        var fields = FieldMapper.Map(
        [
            new OcrPair("DOB", "01/01/1900", 0.3f),
            new OcrPair("Date of birth:", "02/02/1980", 0.9f)
        ]);

        Assert.Equal("02/02/1980", fields.Single(f => f.Name == "DateOfBirth").Value);
    }
}
```

**Commit:** `test(core): cover field mapper`

## Done when

- [ ] `dotnet test` passes.
- [ ] Clean PDF → 5 fields in the log. The status is `Extracted` if all are 0.8 or higher.
- [ ] Phone photo → lower confidence. Often `NeedsReview`, but a good photo can pass.
- [ ] Blank page → `NeedsReview`, all fields 0.
- [ ] No patient value is in the log.

## Q and A

**Why `prebuilt-layout` and not a custom model?**
It needs no training, so I can start now. It only knows labels that I listed. With many letter types, a custom model may read better, but it needs labelled samples.

**What does confidence 0.8 mean?**
It is a score from the service. It does not promise that 80% are correct. A wrong value can have a high score.

**How did you choose 0.8?**
It is a starting guess. I did not measure it. To choose well, I need a set of checked documents, and I must compare errors with review work. See [ADR-004](../adr/004-confidence-threshold-human-review.md).

**Can a wrong value pass without review?**
Yes. `Extracted` means "the machine is confident", not "correct". For medical data, I would add checks, such as a valid date of birth, and review random samples.

**What happens at 429?**
The client waits and tries again, up to 6 times. If it still fails, the message goes back to the queue. After 5 deliveries it goes to the DLQ. A long overload can still end there.

**The API accepts 10 MB, but the free tier takes 4 MB. What happens?**
The service refuses the file. The message fails 5 times and the document becomes `Failed`. Retries do not help here. A better version would fail at once on such errors, or use the paid tier S0.

**What about labels in other languages?**
The mapper knows only English labels. An unknown label is ignored, so the field is missing and a person must look. It fails in a safe way, but it does not scale.

**Where does the patient data go?**
To the Azure resource in the region I chose. Before real use, someone must check the data terms, retention and local health law. I did not do that, because the project uses fake data.

**What did you not test?**
The automated tests do not call the real service. I check it by hand with three samples.

## Commit

You made one small commit after each step. `git status` must show nothing left to commit.
