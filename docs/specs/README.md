# docs/specs index

Per-subsystem deep references. Browse here; the few auto-loaded ones are `@`-linked in CLAUDE.md.
Nav starts at /CODE_MAP.md. Keep this index complete — a guard test fails on any unlisted spec.

- [agent-output.md](agent-output.md) — long shell results shortened for agents by a Claude Code hook (`tools/agent-output`, tried, not in use)
- [architecture-overview.md](architecture-overview.md) — Architecture Overview
- [atuin-adapter.md](atuin-adapter.md) — Atuin Plugin Adapter Design
- [autosuggestions.md](autosuggestions.md) — Fish-Style Autosuggestions
- [browse.md](browse.md) — `browse` Object Workbench
- [command-assist.md](command-assist.md) — Command Assist Specification (AI prompt → reviewed command)
- [compact-output.md](compact-output.md) — Compact Output Specification (opt-in bounded digest)
- [compiled-plan-lane.md](compiled-plan-lane.md) — Compiled Plan Lane Specification (plan IR + decline contract)
- [completion-providers.md](completion-providers.md) — Tab Completion Providers Specification
- [config-format.md](config-format.md) — Config File Format Specification (PLANNED, not implemented; format decision is KDL, `~/.psbash/config.kdl`)
- [ctrlr-ui.md](ctrlr-ui.md) — Ctrl-R Full-Screen Search UI
- [cwd-awareness.md](cwd-awareness.md) — CWD-Aware History Design
- [design-decisions.md](design-decisions.md) — Design Decisions and Rationale
- [emitter-strategy.md](emitter-strategy.md) — Emitter Strategy Specification
- [environment-model.md](environment-model.md) — shell variables, the export attribute (`ShellExports`), how a child's environment is built, one storage per variable (`BashVariableLookup`, §8), and a session's secrets (`ShellSecrets`, §13)
- [error-handling.md](error-handling.md) — Error Handling Specification
- [flagspec-extraction.md](flagspec-extraction.md) — FlagSpecs Extraction Plan
- [frecency-jump.md](frecency-jump.md) — Frecency Directory Jump (zoxide-style `z` / `zi`)
- [history-store-interface.md](history-store-interface.md) — IHistoryStore Interface Specification
- [host-lifecycle-contract.md](host-lifecycle-contract.md) — Host Lifecycle Metadata and Ownership Contract
- [host-terminal.md](host-terminal.md) — a terminal an in-process embedding lends to programs (`IHostTerminal`, the lookup hook, which programs go there)
- [system-warnings.md](system-warnings.md) — warnings about system settings (`PSBASH_NO_WARN`): ids, defaults, when shown
- [platform-dependencies.md](platform-dependencies.md) — Platform Dependencies (signals, struct stat, system tools, process info, ioctl: one home)
- [spec-suite.md](spec-suite.md) — fast bash-conformance corpus + runner (built: in-host execution, Oils + Differential corpus under `spec/`; not yet a release gate)
- [spec-gaps.md](spec-gaps.md) — known bash divergences (XFAIL cases) in the spec corpus, grouped by area
- [xfail-triage.md](xfail-triage.md) — XFAIL backlog by agent-relevance tier (agent-facing scripting first, interactive-only last)
- [bash-feature-coverage.md](bash-feature-coverage.md) — measured bash-feature coverage (344-snippet probe vs bash 5.2): what matches, what is fixed, what is open
- [executor-slots.md](executor-slots.md) — one command per host + launcher-side executor slots (replaces the global exec gate and nested hosts)
- [shell-fds-and-bash-source.md](shell-fds-and-bash-source.md) — `BASH_SOURCE`, the descriptor table (fds 0..N, `exec` in any context, dup-as-copy, `>&N` / `2>&3` routing), `read -u`, `exec cmd`
- [background-jobs.md](background-jobs.md) — process-isolated `&` design (DESIGN; fork semantics, cross-platform process management); §12 live job output
- [stdio-messaging.md](stdio-messaging.md) — output channels, fds and per-channel credit (in-host mux implemented; wire channels designed)
- [interactive-completion.md](interactive-completion.md) — Interactive Completion Specification
- [intentional-differences.md](intentional-differences.md) — Intentional Differences from bash / GNU (platform, architecture, deliberate choices, refused options)
- [keybindings.md](keybindings.md) — Interactive Shell Keybindings
- [lineeditor-vt100-design.md](lineeditor-vt100-design.md) — LineEditor VT100 Design
- [on-cd-hooks.md](on-cd-hooks.md) — On-CD Hook Cmdlet API Specification
- [parser-grammar.md](parser-grammar.md) — Parser Grammar Specification (v2 AST)
- [paths.md](paths.md) — Paths: forward-slash `C:/x` out (`BashPath.ToShell`), one inbound mapper (`RuntimePath`/`WindowsPath`); producer inventory, PATH policy
- [regex-ere.md](regex-ere.md) — `[[ s =~ re ]]`: THE POSIX ERE engine (`BashEre`, glibc port), BASH_REMATCH, bounds, other ERE consumers
- [program-files.md](program-files.md) — how a resolved program file starts (`ProgramFile`: `#!` dispatch, PATHEXT, execute bit) at every site
- [plugin-architecture.md](plugin-architecture.md) — Plugin Architecture Specification
- [pty.md](pty.md) — PTY Architecture Specification
- [runtime-command-reference.md](runtime-command-reference.md) — Command Reference
- [runtime-functions.md](runtime-functions.md) — Runtime Functions Specification
- [runtime-migrated-cmdlets.md](runtime-migrated-cmdlets.md) — Migrated Binary Cmdlets (REFACTOR-2)
- [shell-implementation-phases.md](shell-implementation-phases.md) — Shell Implementation Phases
- [sqlite-history-schema.md](sqlite-history-schema.md) — SQLite History Store Schema
- [styled-output.md](styled-output.md) — Styled Output (interactive Format-Styled, buttons + detail expansion, opt-in default)
- [transpile-fuzz-grammar.md](transpile-fuzz-grammar.md) — Transpile Fuzz Grammar & Parseability Contract (never emit broken PowerShell)
- [workspace-cache.md](workspace-cache.md) — In-process cache of small files' bytes: what may be cached and when a hit counts

## Platform dependencies

Every OS/arch-dependent fact lives in `src/PsBash.Transpiler/Platform/`: see [platform-dependencies.md](platform-dependencies.md).
