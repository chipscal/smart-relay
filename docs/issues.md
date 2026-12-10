# Issues and local drafts

## 1. Workflow

1. Write one problem or task per Markdown draft under `local/issues/`. Git ignores this directory, including the publication map. Keep each draft self-contained so the GitHub issue has the context a reviewer needs.
2. The owner reviews the drafts and publishes them with the [PowerShell script](../scripts/publish-issue-drafts.ps1). GitHub becomes the record for each published issue.
3. Use `needs-owner` when a decision is still open. Record the decision in the issue body when it is made. Apply `agent-ready` when the acceptance criteria and dependencies are clear enough to start work.
4. Work on one issue per task branch from `main`. Target `main` and add `Closes #<number>` to the pull request. Put issues that provide context under **Related**.

The [GitHub task form](../.github/ISSUE_TEMPLATE/agent-task.yml) uses the same sections for issues entered directly on GitHub.

The [issue-closing workflow](../.github/workflows/close-issues-on-merge.yml) runs after a pull request is merged into `main`. It reads same-repository issue numbers following `Close`, `Fix`, or `Resolve` keywords in the PR description, including their common variants. It skips examples in inline code or fenced blocks, references to pull requests, and issues that GitHub has already closed.

## 2. Labels

Use exactly one `type/` label, exactly one `priority/` label, and one or more `area/` labels. `agent-ready` and `needs-owner` are mutually exclusive.

| Label | Meaning |
| --- | --- |
| `type/bug` | Incorrect behaviour |
| `type/security` | Security or data exposure |
| `type/enhancement` | New behaviour or feature |
| `type/cleanup` | Removal of outdated or unused code or files |
| `type/maintenance` | Tooling, dependencies, repository, or CI maintenance |
| `type/design` | Decision or design review needed |
| `type/triage` | Findings that need verification before work can be scoped |
| `priority/high` | Blocks normal use or risks data loss |
| `priority/normal` | Standard priority |
| `priority/low` | Can wait |
| `area/firmware` | ESP32 firmware and board support |
| `area/app` | .NET MAUI device management app |
| `area/protocol` | Discovery, MQTT, and shared device data formats |
| `area/infra` | Repository tooling, development environment, and CI |
| `area/testing` | Tests and verification procedures |
| `area/docs` | Documentation |
| `agent-ready` | Ready for implementation |
| `needs-owner` | Waiting for the owner's decision |
| `pending-verification` | Pull request with checks deferred to the end of the sprint |

## 3. Draft format

Name each file `short-task-name.md`. The name without `.md` is the draft ID. Use this heading order. **Suggested approach**, **Related**, and **Open questions** are optional.

```markdown
---
title: "Use the endpoint advertised by firmware discovery"
labels: [type/bug, priority/high, area/firmware, area/protocol]
depends_on: []
---

### Summary

Describe the problem and how it was found.

### Where

`smart-relay-esp32/main/src/comm.cpp`

### Details

Describe the observed behaviour, its impact, and the expected result.

### Acceptance criteria

- [ ] The client uses the address and port announced by the main device.

### Verification

Describe the commands or bench steps and the expected observation.

### Dependencies

None
```

Use repository paths in backticks and placeholders for credentials or device-specific values. Distinguish findings confirmed in source from findings reproduced on a device.

- For an existing GitHub blocker, add its number without `#` to `depends_on` and write `- Blocked by #123` under **Dependencies**.
- For a draft blocker, add its ID without `.md` to `depends_on` and write `` - Blocked by `firmware-discovery.md` ``. The script publishes blockers first and replaces backticked draft filenames with issue numbers.
- For related work that can proceed independently, place the issue number or backticked draft filename under **Related**. Use `depends_on: []` and `None` when there are no blockers.

## 4. Publishing drafts

From the repository root, preview the batch first. The preview validates the drafts locally and makes no GitHub calls.

```powershell
.\scripts\publish-issue-drafts.ps1 -DryRun
```

To publish, use an authenticated GitHub CLI account with permission to manage issues and labels. The script uses the GitHub repository configured as this checkout's `origin`.

```powershell
.\scripts\publish-issue-drafts.ps1
```

The script creates or updates the labels, checks numbered blockers, publishes unpublished drafts in dependency order, and records the issue numbers in `local/issues/published.json`. Keep the map so later runs can skip those drafts and resolve references to them. To remove the published Markdown files after review, run `.\scripts\publish-issue-drafts.ps1 -DeletePublished`. The map is kept.

## 5. Sprint verification

When the owner asks for a PR and required checks are still outstanding, defer those checks to sprint end unless the owner gives different instructions. Post them in a top-level **Pending verification** comment in the PR conversation and apply `pending-verification`. Use the same workflow when the owner defers checks on an existing PR. Update the existing comment if the list changes and keep the comment and label after merge so the checks can be found at sprint end.

Write each check as a checklist item with the affected app or firmware target, prerequisites, steps or exact commands, and expected results. Include the relevant build, board role, or platform when it affects the outcome. Use placeholders for environment-specific values.

```markdown
### Pending verification

Deferred to sprint end by the owner.

- [ ] Verify broker discovery from the Android app.
  - Setup — Run the sprint firmware on a Smart Relay WiFi R1 rev. 0.1 in broker mode. Use an Android device on the same IPv4 network.
  - Steps — Open Scan, select the advertised broker, and open Devices.
  - Expected — The main device advertises its IPv4 address and TCP port. Its UID appears after it publishes telemetry.
```

To prepare the sprint procedure, list merged PRs with pending checks and read each PR conversation. Use the merge dates and sprint scope to select the PRs for the procedure. Include unresolved checks from earlier sprints when they apply to the release being verified.

```powershell
gh pr list --base main --state merged --label pending-verification --limit 100 --json number,title,url,mergedAt
```

Increase `--limit` if the result reaches it. Group checks that share a setup and list equivalent checks once. Preserve the links from each check to every PR it covers, and record the firmware and app versions to verify together. The owner runs the procedure. Record the results on the PRs and remove the label after all deferred checks on that PR pass. Leave outstanding checks visible in the comment and keep the label while they need verification.
