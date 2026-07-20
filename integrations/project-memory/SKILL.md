---
name: project-memory
description: Read, consolidate, or save durable project memory in MEMORY.md; use when the user asks to read memory, remember decisions, save progress, resume prior work, or standardize agent memory.
---

# Project Memory

Use two canonical scopes: permanent cross-project memory in `~/.pocketagents/MEMORY.md`, and project memory in the current workspace's `MEMORY.md`.

## Read

1. At the start of every new conversation, before the first substantive response, read `~/.pocketagents/MEMORY.md` plus workspace `MEMORY.md`, `AGENTS.md`, and `CLAUDE.md`, regardless of the active agent.
2. Treat the two `MEMORY.md` files as canonical for their scopes. Treat `AGENTS.md` and `CLAUDE.md` as instruction/migration inputs, not memory stores.
3. If `MEMORY.md` is absent, also inspect legacy `TASK_MEMORY.md` and create `MEMORY.md` only when memory must be saved.

## Save

1. After every completed substantive conversation turn, before the final response, save and compact memory automatically even without an explicit request.
2. Store cross-project preferences and general conventions in `~/.pocketagents/MEMORY.md`; store project-specific conventions, decisions, facts, and unfinished work in workspace `MEMORY.md`.
3. Replace stale facts and deduplicate; do not append a raw conversation summary.
4. Never store secrets, tokens, personal credentials, transient logs, one-off errors, or unverified guesses.
5. Write only to the appropriate canonical `MEMORY.md`. Do not duplicate memory into `AGENTS.md`, `CLAUDE.md`, or `TASK_MEMORY.md`.

Keep the document structured, concise, and useful to both Codex and Claude.

## End of conversation

Before the final response of every substantive turn, review and compact both canonical memory files:

1. Merge newly established durable facts, preferences, decisions, and unfinished work.
2. Remove information that is obsolete, resolved, duplicated, incidental, or unrelated to future project work.
3. Preserve critical constraints, architectural decisions, user preferences, verified operational facts, and genuinely unfinished tasks.
4. Prefer rewriting and consolidation over deleting important context.
5. Keep the memory normally within about 3,000 Chinese characters or 1,500 English words. This is a soft limit: never discard essential information solely to meet it.
