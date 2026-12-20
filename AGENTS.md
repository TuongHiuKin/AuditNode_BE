# AuditNode Backend — Codex Guidance

At the beginning of every prompt, read and follow `.codex/BEHAVIOR.md`. It selects applicable skills automatically from `../agent-standards/manifest.json`; do not require the user to invoke a skill explicitly.

For a cross-application task, follow each project's root `AGENTS.md` and treat the API contract as the integration boundary.

- Read `docs/ARCHITECTURE.md` and `docs/API.md` before changing backend architecture or API endpoints.
- Register new application-facing services and repositories in `AuditNode.API/Program.cs`.
- Keep credentials and environment-specific settings out of tracked files.
- Run `dotnet build` and `dotnet test` before reporting backend changes complete.

## Unattended TDD flow

Cards also run with nobody watching, so four things are stated here rather than assumed:

- **A contract change is named in the brief.** `contract change: <test>` means `tdd-red` may edit
  that one test, and the card lists it under `## Contract changes`. Without that line a contract
  test is read-only for the worker.
- **`tdd-red` ends after pushing.** In unattended mode its step 8 is: commit, push, comment
  `tests ready for approval` on the task's pull request, end the card. Approval arrives through
  `hermes\inbox\`; the worker does not sit waiting in the session and does not start `tdd-green`
  by itself.
- **E2E runs against the task's slot.** In a task folder the stack is started by
  `hermes\tools\slots.mjs`, which writes `e2e\.slot.json` in the `AuditNode.Frontend` worktree.
  Run `npx playwright test --project=fullstack` from that directory, adding the spec paths the
  card's `e2e_scope` names. Do not start a second stack and do not export the `E2E_*` variables by
  hand.
- **Contract tests have one shape.** Backend contract tests carry
  `[Trait("Category", "Contract")]` and run with `dotnet test --filter Category=Contract`.
