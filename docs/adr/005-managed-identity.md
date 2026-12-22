# ADR-005 — Managed identity, no keys

**Status:** Planned (not built yet). Change to "Accepted" when it works.

## Context

The apps talk to Storage, Service Bus, SQL, Cosmos DB and Document Intelligence. Keys can leak, and someone must rotate them.

## Decision

In Azure, each app uses its managed identity with the smallest role that works. In code, use `DefaultAzureCredential`. Turn off key access where the service allows it.

## Consequences

- Good: no service keys in code, settings or Git.
- Good: each app has its own rights, and we can see them in Bicep.
- Bad: more setup. New roles need some minutes to work.
- Bad: Cosmos DB and SQL have their own role systems, so the setup is not the same everywhere.
- Bad: `DefaultAzureCredential` tries several logins. A wrong local login gives confusing errors.

**Exceptions:** local SQL Server uses a password, and local Azurite uses its public test key. The email connector in the Logic App signs in with a user account.
