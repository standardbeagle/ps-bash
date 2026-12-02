# docs/

User documentation lives on the website, https://dev.standardbeagle.com/ps-bash/, built from
`site/src/content/docs/` (Astro Starlight, in `site/`). That is the single source; edit pages there.

| Moved page (stub here) | Website | Source |
|---|---|---|
| [`install.md`](install.md) | [install](https://dev.standardbeagle.com/ps-bash/install/) | [install.mdx](../site/src/content/docs/install.mdx) |
| [`agent-setup.md`](agent-setup.md) | [agents/setup](https://dev.standardbeagle.com/ps-bash/agents/setup/) | [setup.mdx](../site/src/content/docs/agents/setup.mdx) |
| [`sessions.md`](sessions.md) | [agents/sessions](https://dev.standardbeagle.com/ps-bash/agents/sessions/) | [sessions.mdx](../site/src/content/docs/agents/sessions.mdx) |
| [`known-issues.md`](known-issues.md) | [reference/known-issues](https://dev.standardbeagle.com/ps-bash/reference/known-issues/) | [known-issues.mdx](../site/src/content/docs/reference/known-issues.mdx) |
| [`shell-guide.md`](shell-guide.md) | [guides/interactive-shell](https://dev.standardbeagle.com/ps-bash/guides/interactive-shell/), [guides/shell-configuration](https://dev.standardbeagle.com/ps-bash/guides/shell-configuration/) | [interactive-shell.mdx](../site/src/content/docs/guides/interactive-shell.mdx), [shell-configuration.mdx](../site/src/content/docs/guides/shell-configuration.mdx) |

What stays in this directory (contributor and reference material):

- `specs/`: per-subsystem specs; `specs/README.md` is the index a guard test checks. `specs/intentional-differences.md` is the full list of deliberate differences from bash/GNU (the website's Known issues page summarizes it).
- `strata-integration.md`: building with the optional Strata dependency (contributors).
- `planning/production-user-journeys.md` and the `production-readiness-review-*` reports: the product contract and its release evidence.
- `bugs/`: incident write-ups that code, CI or other docs cite; `testing/`: the QA rubric and parity audit.
- `spikes/`: experiments, the open XFAIL backlog and the release-gate scripts; `research/`: on-cd hook patterns.
- `fleet/prompts/`: review prompts used by the release gate; `solutions/`: write-ups of solved problems.
- `plans/`: a plan stays here while the work it describes is open, and is removed once it lands.

How to build, test and contribute is in [CONTRIBUTING.md](../CONTRIBUTING.md).
