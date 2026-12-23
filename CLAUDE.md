# DocIntake

Learning project: a document intake pipeline on Azure with .NET 10. The user writes the code by hand to learn. The plan is in `docs/PLAN.md`.

## Rules

- **Never commit or push unless the user says so for that change.** This includes `git init`, tags and pull requests.
- **After each code or file change, give a commit message** in the reply, so the user can review and commit. Use Conventional Commits, e.g. `docs(workbench): add chapter 4`.
- Do not write into `src/` or `tests/` unless the user asks. Code examples go into the workbench chapters.
- Fake data only. No secrets in files that Git tracks.
- Never log patient values. Log ids, field names and confidence.

## Commands

```bash
docker compose up -d                      # Azurite + SQL Server
dotnet build
dotnet test                               # needs Docker from chapter 1 on
dotnet run --project src/DocIntake.Api    # http://localhost:5014
cd src/DocIntake.Functions && func start  # from chapter 2 on
```

## Workbench chapters (`docs/workbench/`)

- One chapter per phase, 0–12 and 14. No chapter 13: tests are inside each chapter.
- Follow `_TEMPLATE.md`. Use chapters 1–3 as the model. Update the table in `docs/workbench/README.md`.
- Start with a Mermaid diagram of the components and their relations.
- Steps have detailed hints. Main code is in a closed `<details>` block. Test code is open and exact, 2–3 tests at most.
- End each step and each test part with a `**Commit:**` line, so commits stay small. If no tracked file changes, write "none" and why.
- Q and A: questions from a job interviewer about this exact code. Honest answers, weak spots too.
- Simple English, short sentences.
- Build the code and run the tests in a temporary copy before you put them in a chapter. Apply the earlier chapters first. Say clearly what was not run.

## Design decisions to keep

- Entities, DbContext, migrations and testable logic are in `DocIntake.Core`. API and Functions stay thin.
- Let EF Core make `Document.Id` (SQL Server order). No `Guid.NewGuid()` or v7 in app code. Sort by `CreatedAt`.
- Duplicate check is per clinic: unique index on `(ClinicId, Sha256)`.
- Web page: one file, `src/DocIntake.Api/wwwroot/index.html`, Bootstrap, no build step. On `github.io` it shows sample data. Keep it working in both places.
- `GET /documents` always needs `clinicId` and returns at most 50 rows.
- The GitHub repo is public.
- `OcrWorker` marks `Failed` and dead-letters on the 5th delivery. There is no DLQ watcher function, because it would empty the DLQ.
- A replay from the DLQ needs status `Received` in SQL first (`docs/runbook.md`).
- Keep EF Core on 10.x.
- ADRs in `docs/adr/` are "planned" until the user has built that part.
