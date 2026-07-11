---
name: project-memory
description: Read, consolidate, or save durable project memory in MEMORY.md; use when the user asks to read memory, remember decisions, save progress, resume prior work, or standardize agent memory.
---

# Project Memory

Use `MEMORY.md` in the current workspace as the single source of truth.

## Read

1. Read `MEMORY.md`, `AGENTS.md`, and `CLAUDE.md` before resuming prior work or answering questions that depend on project history, regardless of which agent is active.
2. Treat `MEMORY.md` as canonical. Treat `AGENTS.md` and `CLAUDE.md` as agent instruction entry points and migration inputs, not parallel memory stores.
3. If `MEMORY.md` is absent, also inspect legacy `TASK_MEMORY.md` and create `MEMORY.md` only when memory must be saved.

## Save

1. Read existing `MEMORY.md`, `AGENTS.md`, and `CLAUDE.md` first.
2. Merge durable user preferences, project conventions, architecture decisions, verified facts, and actionable unfinished work.
3. Replace stale facts and deduplicate; do not append a raw conversation summary.
4. Never store secrets, tokens, personal credentials, transient logs, one-off errors, or unverified guesses.
5. Write only to `MEMORY.md`. Do not duplicate memory into `AGENTS.md`, `CLAUDE.md`, or `TASK_MEMORY.md`.

Keep the document structured, concise, and useful to both Codex and Claude.
