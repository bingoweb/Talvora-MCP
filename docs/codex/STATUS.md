# Talvora — Codex status

> Single live status for agent work (Codex or ChatGPT via Talvora). English. Newest Log entry on top.
> Cards: every open card is in `docs/codex/ROADMAP.md`. Design specs: `docs/codex/DESIGN-SANTRAL.md` (Control Center, current), `docs/codex/DESIGN-WORKLOG.md` (desktop worklog), `docs/codex/DESIGN-CONTROL-CENTER.md` (Gözlemevi: its information architecture, copy deck §9 and accessibility §10 stay valid).
> Protocol: AGENTS.md → **CONTINUE PROTOCOL**. Shortcut for the user: "Talvora'ya devam et".

## Fixed facts

| | |
|---|---|
| Local folder | `C:\Users\tayla\Talvora-MCP` |
| Remotes | `origin` = local Gitea `ssh://git@127.0.0.1:2222/taylan/Talvora-MCP.git` (primary tracker) · `github` = `https://github.com/bingoweb/Talvora-MCP.git` (**PUBLIC** — never commit secrets, machine-specific credentials or personal data) |
| Branch | `main` only. Do not create branches. Dependabot PRs: apply with scripts/Apply-DependabotPr.ps1 (DEP1), never merge on GitHub; when the queue is empty the agent takes them itself (AGENTS.md → MODERNIZATION FLOW). |
| Commit identity | `Taylan Soylu <6751394+bingoweb@users.noreply.github.com>` (do not change) |
| Push | **Authorized** (Q3, 2026-10-18): after each card `git push origin main` and `git push github main`; never force. |
| Gitea tracker | Mirror each card's Log entry as **one text comment** on Gitea issue **#9** (`taylan/Talvora-MCP`). No attachments. If the comment cannot be posted (connector approval, Gitea down), write `Gitea mirror skipped: <reason>` in the Log entry and continue — never stop or ask the user for it. |
| Audit baseline | Newest Claude audit tag `audit/2026-12-06-72` = the review commit of audit 72. Claude creates and moves `audit/*` tags; the agent never does. |
| Executors | Codex **or** ChatGPT with the Talvora connector — identical rules (AGENTS.md → WHO MUST FOLLOW THESE RULES). Log entries name the executor. |
| Runtime | Windows service `Talvora` (LocalSystem), `127.0.0.1:7676`, installed under `C:\Program Files\Talvora\Versions\<commit>-<stamp>`; tray `Talvora.Tray.exe` in the user session. |
| Toolchain | .NET SDK 10.0.404 exact pin (SDK3, 2026-11-13; runtime 10.0.15) with matching locked NuGet graphs (K0 done). PowerShell 7 required by the interactive runner. |
| Install path | `scripts/Deploy-Windows-Installer.ps1` (SYSTEM task; when called from inside Talvora it does not wait — poll `/healthz.sourceCommit`). Never run `Reset-And-Install.ps1` unless a card says so. |
| Secrets | `C:\ProgramData\Talvora\Secrets\*` belong to the user's other projects. Never read, move, print or delete them. Listing names/ACLs is allowed. `C:\ProgramData\Talvora\Context7\api-key` is the user's Context7 key (CTX3): `talvora_context7_docs` sends it; never read, print, copy or commit it. |
| User preferences | Personal single-user workstation: no local MCP token (Q1). Cosmetics matter a lot: every visible change needs before/after PNGs. The worklog's vertical **code terminal** is the user's favourite feature — never break or shrink it. The user follows Talvora on the **desktop worklog card** and almost never opens the Control Center (2026-11-16): the card comes first in every check and design change. |

## In progress

In progress: (none)

## Agent queue

Legend: `[ ]` todo · `[x]` done · `[~]` done but waiting for user evidence · `[?]` blocked on an open question · `[-]` won't do · `[C]` Claude's item: the agent stops there and reports `Sıra Claude'da: <item>`.

> **Only open work lives in these documents** (user decision 2026-11-07). At every audit Claude removes finished queue lines, Log entries older than the previous audit, answered findings, finished cards and decided proposals that no open card names. Git keeps all of it: `git show audit/<tag>^:<path>` is a file as it was before that audit's cleanup (first cleanup: `audit/2026-11-07-40`). The agent may tick a line `[x]` and leave it there.

- [x] D146 — the manual release publishes on a tag Claude pushed, and the test pins what D144 wired (audit 72)
- [C] RELEASE 0.0.2.1 — Claude pushes the annotated tag `v0.0.2.1` on e3fcac6 to both remotes, cancels the tag-push run of e3fcac6's own workflow (it stops at the missing notes), then runs D146's manual path (first run 47645201886 failed with HTTP 403, audit 72)
- [ ] D147 — web requests carry Talvora's User-Agent (audit 72)
- [ ] D140 — git keeps a repository's own `core.excludesFile` above the user's global one (audit 71)
- [ ] D139 — the PowerShell 7 that Talvora installed is removed safely and carries the pinned version (audit 71)
- [ ] D143 — the PowerShell 7 that Talvora installed moves up with Talvora's pin (user decision 2026-11-27)
- [ ] D141 — the worklog tells the real reason in four more places (audit 71; user decision 2026-11-27)
- [ ] D142 — tests pin what D111, D115, D125 and D133 added (audit 71)
- [ ] D145 — a failed web request says what really happened (audit 72)
- [?] D127 — .NET 11: SDK 11.0.100, `net11.0-windows`, C# 15 (waiting for D135–D138, P-58 decided; Claude reopens it after D138)
- [ ] D135 — the Rust user-session runner `talvora-user-runner` (P-60 decided: stage label in the card)
- [ ] D136 — the service runs user-session commands through `talvora-user-runner`
- [ ] D137 — background user jobs run through `talvora-user-runner relay`
- [ ] D138 — the storage maintenance test runs in the smoke instead of a PowerShell `Add-Type`
- [~] D133 — the worklog follows the shared CI wait tool `ci-bekle` (audit 71: the green form seen live four times; visual pending (Claude): the running and red forms of a real push)
- [ ] D134 — `Get-CiStatus.ps1` and its worklog path retire (P-59 decided: Claude moved the two documents)
- [ ] D116 — Talvora runs the Gitea tunnel itself: newest tunnel-client, no VBScript, no hand pin (user decision 2026-11-22)
- [ ] D117 — Penpot leaves the server, the shared contracts and the tool surface (user decision 2026-11-22)
- [ ] D118 — Penpot leaves the tray, the Control Center and the managed-MCP registry
- [ ] D119 — the installer removes what Talvora put on the machine for Penpot
- [ ] D120 — Remotion 4.0.545 and its current licence page
- [ ] D121 — Stitch leaves the server, the shared contracts and the tool surface (user decision 2026-11-22)
- [ ] D122 — the installer removes the Stitch tools folder
- [ ] D123 — Hostinger's server gets its token as `HOSTINGER_API_TOKEN`
- [ ] D124 — `talvora_delete` gets the `explicitAdmin` option its own refusal promises
- [ ] CTX4 — Context7 evidence only when a lookup was made: the push gate and both gate scripts accept a change that leaves the evidence file untouched (user decision 2026-11-18)
- [ ] CTX5 — the installed smoke asks Context7 live at most once a day
- [ ] D128 — the gate stops on old constructs in changed lines (`modern-tara` 0.6.0: the gate's Modern check and the CI action)
- [ ] D129 — modern constructs in `src/Talvora/Tools` (needs D127, D128)
- [ ] D130 — modern constructs in the rest of `src/Talvora`
- [ ] D131 — modern constructs in `Talvora.Shared`, `Talvora.Tray` and `Talvora.Installer`
- [ ] D132 — modern constructs in the C# test projects
- [C] D118v — README and `docs/media` screenshots retaken without Penpot, both themes; DESIGN-SANTRAL and DESIGN-CONTROL-CENTER without Penpot (Claude; needs D118 installed)

## User queue

- [ ] U16 — İsteğe bağlı: makine (sistem) PATH'inde aynı klasörü gösteren ikinci satırlar var: `C:\Python314\Scripts`, `C:\Python314`, `C:\Program Files\dotnet\`, `C:\Program Files\PowerShell\7\` ve `C:\Program Files\nodejs\`. Zararsızlar; isterseniz U14'teki gibi Sistem değişkenleri → Path → Düzenle'den bu beşini silebilirsiniz.

## Open questions

(none)

## Findings for Claude

(The agent adds one line per observation outside the current card: `file:line — what was seen`. Do not fix them.)

## Log

- 2026-12-06 — D146 (ChatGPT): release publishing now verifies the existing remote tag and its selected commit; version concurrency and absolute regex anchors are enforced. Red first: `RL4: Publishing must verify the existing tag.` ReleaseWorkflowRegression: `RELEASE_WORKFLOW_GREEN`. modern-tara 0.7.0: 0 findings, gate passed. Signed-in Full gate: 76 checks, 0 errors, `Hepsi geçti.` Baseline windows-ci 47648565323 green. Context7: noLookup per card. No deploy or release run (workflow and tests only). Post-push CI not yet run. Gitea issue #9 comment 300.
  - Self-review — cosmetics: no UI changes.
  - Self-review — usability: manual path requires the existing matching tag; live release belongs to the next [C] item.
  - Self-review — Turkish: prescribed refusal strings checked.
  - Self-review — correctness and security: exact tag and commit checks, concurrency, ancestry and CI verification retained; regression green.

- 2026-12-06 — Claude, audit 72 (user: "Talvora'yı denetle"), range `audit/2026-11-27-71..f15a58f`: one agent card, D144. Its commit was the first open item, ends `Card: D144`, stays inside its Files, carries an honest `noLookup`; CI 46021160850 and dry run 46022007456 green. The agent's post-push Log update for D144 sat uncommitted in the tree for nine days while the agent stopped at `[C] RELEASE 0.0.2.1`; committed here. Chain health 11 OK, 5 WARN (AGENTS sections 46,346 chars; STATUS over budget before this cleanup; RELEASE has no ROADMAP card by design; D128's gate and CI). modern-tara 0.6.0 on the range: 0 findings (YAML scripts not covered). Review (Opus, xhigh): the build of `e3fcac6` is right; the test only checks words, so a wrong `--target`, build SHA or step order would stay green; the two concurrency groups are not serialized; `$` lets a trailing newline through → D146. User decision: publish 0.0.2.1 now ("Şimdi yayımla"). Real run 47645201886 built e3fcac6 and failed at Publish with HTTP 403: GitHub's Actions token cannot create a tag on a commit whose workflow files differ from `main` (REST "Create a release"); nothing was published, no tag exists. Claude's D144 design missed this (lesson L151): D146 now has the workflow publish only on an annotated tag Claude pushes first (`--verify-tag`, no `--target`), and the RELEASE line moved behind D146. Worklog history since audit 71 (195 sessions, 8 failed): a refused download showed "Bağlantı kurulamadı" with "Bu adım tamamlanamadı." → D145 (downloads get their own titles; reasons by status class and connection error); DESIGN-WORKLOG §5.3 and §6 got the rows (Claude). Its cause, measured: `talvora_http_download` and `talvora_http_request` send no User-Agent, and upload.wikimedia.org answers 403 without one and 200 with `Talvora/0.0.2.0` → D147. Dependabot PR #23 (Microsoft.Extensions.AI.Abstractions 10.11.1) is red only at the Context7 evidence check, as expected until CTX4; the agent applies it with `Apply-DependabotPr.ps1` when its queue is empty. No open proposals, no findings for Claude, no ready vault ideas. GitHub sayfası: değişiklik gerekmedi. Closing verdict (Opus, xhigh): fix first; applied: D145 rewritten (own download titles, status classes, `HttpIOException`), D147 added from its User-Agent lead, D146 wording, the leftover P-60 Log entry removed. prova: D146 FINE after three rounds; D145 and D147 FINE after the closing fixes. Removed: D144's queue line and ROADMAP card, 23 Log entries older than audit 71, 24 `artifacts/` entries older than seven days. Claude's own slip during cleanup: `prune_artifacts.py` was run with the repository root as `--root` and deleted the root's older entries; every tracked file came back from git, the ignored `.claude/settings.local.json` from the 06:06 shadow copy, the rest were build outputs (lesson L150; the script now refuses any root not named `artifacts` or holding `.git`). Still over budget: AGENTS sections 46,346 characters: a distill is due.
- 2026-11-27 — D144 (Codex): manual release selects an earlier main commit, checks its ancestry and CI, preserves notes and targets it. Red first: `RL4: Manual commit must be a string.` ReleaseWorkflowRegression and DependabotApplyRegression passed; modern-tara gate passed; signed-in Full gate: 76 checks, 0 errors, `Hepsi geçti.` Context7: noLookup per card. No deployment (workflow and tests only). Commit f15a58f pushed to both remotes; windows-ci 46021160850 green (5m 13s). Dry run 46022007456 green, log confirms `e3fcac6ebb778fe4e086f2d0635d4622c238f0fd`; Gitea issue #9 comment 299.
  - Self-review — cosmetics: no UI changes.
  - Self-review — usability: selected commit path verified in the live dry run.
  - Self-review — Turkish: card-prescribed strings checked.
  - Self-review — correctness and security: ancestry, CI, tag checks and regression tests retained; dry run passed.

- 2026-11-27 — Claude, audit 71 (user: "Talvora'yı denetle"), range `audit/2026-11-22-70..98f72cf`: seven agent cards (D125, D126, D111, D113, D114, D133, D115) and four proposals (P-57 to P-60). Every card commit was the first open item, ends `Card: <ID>`, stays inside its Files (D125 also changed `StructuredResultFailure.cs`, which the bfc505b card text allows), carries an honest `noLookup`, and its CI run is green; HEAD CI 45939939263 green. Signed-in Full gate in a fresh clone: `76 kontrol, 0 hata · Hepsi geçti.` (3.3 min). Chain health 12 OK, 4 WARN (AGENTS sections 46,346 and STATUS 46,961 chars over budget; D128's missing modern gate and CI). modern-tara 0.6.0: one finding (IDE0305, `Program.D125.cs:133`) → D142. Catalogues `csharp.md` and `powershell.md` refreshed (2026-11-27). Three reviewers with mutation runs (Opus; installer at xhigh): D114 uninstall can leave a half-deleted PowerShell on PATH (reproduced; Claude measured the rename-first fix) and the marker hard-codes 7.7.0 (Claude's card text) → D139; D126's `-c core.excludesFile` overrides a repository's own setting (reproduced with git 2.56.1) and `--file` skips `[include]` → D140; a thrown delivery-gate block still shows "Bu adım tamamlanamadı.", a 2-hour follow limit reads "İşlem hata ile bitti.", a stale ci-bekle log could read green, D115's text "güvenli tüneli kurulamadı" (Claude's card) → D141; 9 + 10 + 6 + 2 surviving mutants and two cleanups → D142. Screen pass on the live card: a failed `talvora_run_process` shows `Komut hata ile bitti` / `Komut 3 çıkış koduyla bitti.` exactly as D125 prescribes; its error output appears nowhere → user decision (D141). User decision: the PowerShell 7 copy Talvora installed moves up with the pin → D143. Live checks: D125 `[x]`; D115 `[x]` by code review only: its tunnel-only path has not run since the 2026-11-25 install (tray.log has no tunnel-only failure), and D142 pins its wiring; D133 stays `[~]` (green form seen four times; running and red forms wait for a real push). P-59 and P-60 decided (above). Findings for Claude answered: DESIGN-WORKLOG and CONTEXT7 now carry the ci-bekle form; D127's documentation text now names Roslyn 5.12.0. The D125 modern constructs of bfc505b are all in the commit: no `[C]` follow-up. Closing verdict (Opus, xhigh): fix first; applied the same day: the security fix D113 must ship now (decisions: a security fix ships as soon as it is verified), and only `e3fcac6` carries it without D114's uninstall defect, but a tag runs the workflow of the tagged commit, so D144 adds a manual release path on `main` (user: "işin tamamını ChatGPT'ye ver"), then Claude's `[C] RELEASE 0.0.2.1` (notes `docs/releases/0.0.2.1.md` committed). D139 rewritten: a real running PowerShell blocks the rename (measured by the reviewer: access denied, 83 entries left), so an in-use copy goes to the existing `ScheduleDirectoryDeletionOnReboot`; D143 stages while Talvora runs and swaps after the old tray and service stop, never aborting the install; D140 uses `git config get` (git 2.46+); D141 gives gate blocks without `evidence` their own sentence and words the two-hour limit without a settable static; D134 keeps D142's ci-bekle case. User rule restated ("provalar ve testler aynı işi iki kere yapmamak kuralına uygun olacak"): from then on prova only read; `~/.claude/agents/prova.md` now says so. GitHub sayfası: değişiklik gerekmedi. prova: D140 and D141/D142 FINE after three rounds, D139/D143 after four (Claude re-measured the folder rename with a running process after prova caught a flawed first probe; CI image windows-2025 20261116 runs PowerShell 7.6.10 on .NET 10, so `ZipFile.ExtractToDirectoryAsync(Stream, …)` compiles in the harness there). Removed: six finished queue lines and their ROADMAP cards (D125, D126, D113, D114, D115, D111), six Log entries older than audit 70, both answered findings, 92 `artifacts/` entries older than seven days. Still over budget: AGENTS sections 46,346 characters (was 41,313 at audit 70) and STATUS 36,398: a distill is due.
