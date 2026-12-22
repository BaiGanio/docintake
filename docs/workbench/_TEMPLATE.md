# Chapter N — Title

```mermaid
flowchart LR
    a["Component A"] -->|"what goes across"| b["Component B"]
```

## Goal

What works at the end. 2–3 sentences.

## Before you start

- What must be done or running.
- **Cost:** only if this chapter creates something that costs money.
- Branch: `phase-NN-name`.

## Steps

### Step 1 — Name

What to do, with the exact file path or command.

**Hints**
- Why it is done this way.
- What goes wrong if you skip it.

<details>
<summary>Full answer: `path/to/File.cs`</summary>

```csharp
// complete code that was built and tested
```

</details>

**Commit:** `type(scope): message` (or: none, and say why)

## Tests

2–3 tests with exact, open code. For Azure setup chapters: a small check script.

**Commit:** `test(scope): message`

## Done when

- [ ] A result you can see.

## Q and A

**A question a job interviewer would ask about this code?**
An honest answer. Say what is weak, not measured or not tested.

## Commit

You made one small commit after each step. `git status` must show nothing left to commit.
