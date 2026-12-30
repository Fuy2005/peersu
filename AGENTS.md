# AGENTS.md — peersu! (`osu!lazer` Steamworks P2P Real-Time Co-op Fork)

## Project Overview
- **`peersu!`** (lowercase, matching `osu!`) is a 2-player real-time Steamworks P2P co-op fork of `ppy/osu` (`osu!lazer`) where two players share one playfield via **Aim** and **Tap** roles (`SteamNetworkingSockets` relay, App ID `480`), packaged via `package-release.ps1` into `dist/peersu!/` (`peersu!.exe`, `logs/`, `bin/`).

## Two-Tier Memory (`GOTCHAS.md` & Embedded Progress)
- **Startup Read:** Always read `GOTCHAS.md` before starting any task, and read `GOALS.md` when working through roadmap tasks (`AGENTS.md` is already loaded in your system prompt—do not waste turns reading `PROGRESS.md` unless searching historical archive entries via `grep`).
- **`GOTCHAS.md` (Permanent Long-Term Memory):**
  - Record newly discovered compiler, Roslyn analyzer, `osu!framework`, Realm, Steamworks quirks, or useful API signatures/parameters found via web search as concise 1-line bullets in `GOTCHAS.md`. Never delete existing entries unless superseded.
- **Rolling Progress Tracking (`### Recent Log Entries` below + `PROGRESS.md` Cold Archive):**
  1. **Before starting any task:** Mark the active Part `[IN PROGRESS]` as a `- ` bullet under `### Recent Log Entries` at the bottom of this file (`AGENTS.md`) (1 short sentence).
  2. **Upon completing any task:** Update that bullet to `[DONE]` under `### Recent Log Entries` in this file (1–2 concise sentences max) and record `dotnet build` status.
  3. **Automatic Rotation (`rotate-progress.ps1`):** Do not manually count, delete, or archive entries in `AGENTS.md` or `PROGRESS.md`—`package-release.ps1` invokes `./rotate-progress.ps1` automatically to move the oldest 8 entries to `PROGRESS.md` whenever `### Recent Log Entries` reaches 10 entries.

## Clean Reference Source (`reference-src/`)
- Never modify files inside `reference-src/`.
- Exclude `reference-src/**` from all `.csproj` compilation globs (`<Compile Remove="reference-src\**" />`, `<None Remove="reference-src\**" />`) and `.gitignore`.

## Technical & Engineering Rules (`osu!lazer` + Steamworks)
- **Verify First — Never Guess:** Inspect `reference-src/`, run `dotnet build`, or use **web search** to verify exact `osu!lazer`, `osu!framework`, `Facepunch.Steamworks`, NuGet, or mirror API details before writing code.
- **Use Web Search Freely:** You have web search available—use it as much as needed to look up unfamiliar code, method signatures, parameters, overloads, types, external APIs, Steamworks SDK behavior, Roslyn analyzer codes, or library errors instead of guessing, and save helpful findings to `GOTCHAS.md`.
- **Graceful Offline Fallback:** Keep `SteamClient.Init(480)` wrapped in `try/catch` in `OsuGameBase` so offline/singleplayer startup works cleanly if Steam is unavailable.
- **Main Thread & Realm Safety:** Marshal all Steamworks callbacks and `SteamNetworkingSockets` packet handlers onto `osu!framework`'s update thread via `Schedule(...)`. Never touch `RealmAccess` or trigger `ReloadMappings()` inside background `Dispose()` (`AsyncDisposalQueue`).
- **Zero Port Forwarding:** Route all P2P traffic through Valve's Steam Datagram Relay (`SteamMatchmaking` + `SteamNetworkingSockets.CreateRelaySocket` / `ConnectRelay`), respecting Steam's 512 KB per-message cap.
- **Build & Packaging Verification:** Run `dotnet build osu.Desktop` (0 warnings, 0 errors) after each Part, and run `package-release.ps1` at the end of a `GOALS.md` run to verify `dist/peersu!/`.
- **Verify via Headless Test (`dotnet test`):** After building `osu.Desktop` with 0 warnings and 0 errors, always add or update headless loopback test cases in `CoopTwoPlayerLoopbackTest` covering any newly added or modified co-op behavior and run `dotnet test osu.Game.Tests --filter FullyQualifiedName~CoopTwoPlayerLoopbackTest`—enforcing Steamworks P2P limits (`≤ 12,288` bytes per message and paced send-queue drain rate so `LimitExceeded` never occurs)—before committing.
- **End-to-End Headless Journeys Only:** Every new test in `CoopTwoPlayerLoopbackTest` MUST simulate the complete user journey—navigating from the real starting screen/state (`Pre-Steps`), firing the actual UI/input trigger, and asserting the resulting screen transition, cleanup, and post-action state (`Post-Steps`)—NEVER isolated method calls with mocked mid-round states.
- **Always Repackage After Code Changes (`package-release.ps1`):** Whenever any C# source file or embedded asset changes, ALWAYS run `./package-release.ps1` after `dotnet build` and `dotnet test` pass so `dist\peersu!\` never lags behind `HEAD`.
- **Preserve Logs Before Packaging:** Before running `./package-release.ps1`, always back up any untracked runtime/test logs inside `dist/peersu!/logs/` so packaging cleanup never deletes evidence needed for debugging.
-- **Sequential Single-Agent Execution:** Never spawn parallel subagents (e.g., `task` tool) for file edits or multi-step code exploration—handle all investigation, edits, builds, tests, and packaging directly in a single sequential execution flow to avoid GPU contention, context fragmentation, and redundant file reads.
- **Instrument Before Guessing:** If runtime logs do not immediately pinpoint the root cause of a bug, add targeted diagnostic logging (exact variable values, timestamps, guard outcomes, and send/receive results) first—never guess or apply speculative fixes without log proof.


## Autonomous Roadmap Loop (`GOALS.md`)
- Work sequentially through `GOALS.md` starting at the first unchecked Part (`[ ]`).
- After implementing a Part, run `dotnet build osu.Desktop` and verify **0 warnings and 0 errors**:
  - **If the build passes:** Mark that Part `[x]` in `GOALS.md`, update `### Recent Log Entries` in `AGENTS.md`, run `./package-release.ps1`, create a clean `git commit` for that Part, and immediately proceed to the next unchecked Part without pausing or asking questions.
  - **If the build fails:** Fix errors/warnings and re-run `dotnet build osu.Desktop` (up to 3 attempts). Only stop if blocked after 3 attempts or missing an external asset.
- Continue looping until all Parts in `GOALS.md` are `[x]` and `package-release.ps1` succeeds. Never stop to ask the user a question.

## Reasoning & Execution Budget
- **Verify via Compiler, Not Mental Simulation:** NEVER burn reasoning words trying to mentally simulate framework APIs or analyzer rules—check `reference-src/`, search the web, or run `dotnet build` for immediate ground-truth feedback.

## Current Status & Recent Log Entries
### Current Status
- Carousel star-rating root cause found and fixed: vanilla never trusts stored `BeatmapInfo.StarRating` for display — it seeds with it but converges to a live difficulty-cache computation; the peersu! carousel short-circuited on any stored value >= 0, so stale/contaminated records (library-wide ~3.79★ and ~5.59★ clusters) streamed verbatim as constant-looking cards. Carousel cards and mirrored selection state now always compute via `BeatmapDifficultyCache` (shared internal `selectPeersuBaseStarRatingValue` decision), and the Realm write-back heals stale values instead of only filling -1s. `dotnet build osu.Desktop`: 0 warnings, 0 errors; tests: 74/74 (55 Coop loopback journeys + 6 repair units + 5 new resolution units + select fixtures). Pending user live confirmation.

### Recent Log Entries
- **[DONE] Peersu! settings-tab UI rework:** regrouped the tab into Connection settings / short gap / Other settings / short gap / OAuth login at the bottom; connection buttons renamed Host / Join / Copy code / Disconnect with state-driven membership (Host+Join default view, Copy code+Disconnect appear in-session, generated room code autofilled into the masked code box with eye toggle) and the exact status strings "Generating code" / "Ready to connect" / "Connecting..." / "Connected"; map-request prompt title/artist bumped +2px and moved directly under the header. `dotnet build osu.Desktop`: 0 warnings, 0 errors; tests: 76/76.
- **[DONE] Fixed song-select carousel star ratings to match vanilla's live-computation semantics:** realm forensics showed the library carries stale-but-plausible stored values (clustered ~3.79★ and ~5.59★ bands) that vanilla never displays — it seeds with them but converges to `BeatmapDifficultyCache` computations — while the peersu! carousel short-circuited on any stored value >= 0 and streamed them verbatim. Carousel cards and mirrored selection state now always kick off a difficulty-cache computation, prefer the fresh result, seed with the stored value until it lands, and write healed values back to Realm; the shared decision is pinned by 5 new focused units alongside the existing wire journeys. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop + star-rating tests: 74/74.
