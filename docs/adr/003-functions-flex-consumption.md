# ADR-003 — Functions Flex Consumption

**Status:** Planned (not built yet). Change to "Accepted" when it works.

## Context

The workers run only when there are messages. We need low cost, scaling by queue length, and VNet integration for phase 11.

Options: Flex Consumption, Premium, Container Apps.

## Decision

Use Azure Functions on the Flex Consumption plan.

## Consequences

- Good: it scales to zero, so an idle project costs little.
- Good: it supports VNet integration. The old Consumption plan does not.
- Bad: cold starts. For background OCR, some seconds are fine.
- Bad: the scale must be limited, or many workers hit the Document Intelligence limit.
- Change to Premium if we need warm instances all the time.
- Change to Container Apps if we need our own containers or want to leave the Functions model.

**Honest note:** we did not measure cost or cold starts.
