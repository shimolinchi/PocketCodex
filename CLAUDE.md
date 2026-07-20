# Claude Instructions

`MEMORY.md` is the only canonical long-term project memory. Read it before substantial work and update it when the user asks to save memory or when durable project decisions materially change.

Do not store project memory in this file. Keep this file limited to Claude Code instructions.

<!-- PocketAgents unified memory: start -->
## Unified Project Memory

1. At every new conversation start, read permanent `~/.pocketagents/MEMORY.md` plus workspace `MEMORY.md`, `AGENTS.md`, and `CLAUDE.md` before the first substantive response.
2. After every completed substantive turn, before the final response, automatically save and compact both memory scopes even without an explicit request.
3. Store cross-project preferences/general conventions in permanent memory; store project decisions, constraints, verified facts, and unfinished work in workspace `MEMORY.md`.
4. Remove obsolete, resolved, unrelated, incidental, and duplicate details while preserving important memory. Compress before deleting; never remove essentials solely for length.
5. Keep each memory file normally within about 3,000 Chinese characters or 1,500 English words as a soft limit.
6. Never save secrets, credentials, raw conversations, transient logs, one-off errors, or guesses. Never use Claude private auto-memory or write memory into `AGENTS.md`, `CLAUDE.md`, or `TASK_MEMORY.md`.
<!-- PocketAgents unified memory: end -->
