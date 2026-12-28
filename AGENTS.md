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
- **Sequential Single-Agent Execution:** Never spawn parallel subagents—execute file edits, `dotnet build`, and `git commit` directly and sequentially in the main thread so your local GPU is never split across multiple model streams.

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
- Fixed aim-bias tapper hit registration (removed phantom local-hit prediction; real clicks judge against the injected peer cursor with MSG_JUDGMENT_SYNC authority corrections) and hardened intro/break skip mirroring (send/receive/stale logging, peer SKIP applies even when the local round is inactive). `dotnet build osu.Desktop`: 0 warnings, 0 errors; loopback tests: 49/49 incl. a full-round journey test (map request → ready → intro skips both ways → break skips both ways → results). Packaging `dist/peersu!/` next.

### Recent Log Entries
- **[DONE] Fixed aim-bias hit registration and hardened intro/break skip mirroring.** Removed the AimBias-Tapper phantom local-hit prediction (fabricated `TriggerPressed` presses auto-judged objects without input and swallowed the Tapper's real clicks via the Unique-mode key-binding guard); the AimBias Tapper now judges real clicks against the injected peer cursor with MSG_JUDGMENT_SYNC authority corrections, matching the tap-bias feel. Added break-skip/playback-control send-failure and receiver stale-target logging in Player.cs, let peer `PLAYBACK_SKIP` apply even when the local round state is inactive (no silent drops), and added a loopback journey test running the complete round — map request → acceptance → ready handshake → intro skips fired by both players → AimBias judgment correction → break skips fired by both players → completion handshake → results post-state. `dotnet build osu.Desktop`: 0 warnings, 0 errors; loopback: 49/49.
- **[DONE] Bug-fix pass for star ratings, map requests, and preview audio.** Fixed mirrored/free-mode carousel star rating refreshes (removed `!session.IsHost` gate, recreated cancelled tokens on visibility return, tracked mod settings), calculated/sent modded star rating on map request UI, moved map-request title/artist up (`Bottom = 16`) and enlarged by 10% (`19.8`/`13.2`), prevented self-evicting clip cache slices (`versionedClipCache`), added MP3 sync scan + cached-clip hot-swap + preview-point preparation for owned requests, locked outgoing request map/mods for `StartPeersuRequestedRound`, and bumped map-request generation counters + cancelled `autoHideTask` + added transition logging. `dotnet build osu.Desktop`: 0 warnings, 0 errors; focused tests: 54/54.
- **[DONE] Fixed peer-finalization, request preview/audio, wait timing, and carousel star refresh.** Resolve missing final judgements before peer completion, keep requested-map preview audio temporary and streamed in Free mode, place and dim the request panel below the collection row, and refresh every reused difficulty rating. `dotnet build osu.Desktop`: 0 warnings, 0 errors; loopback: 47/47; focused judgement/carousel tests: 7/7; Release package build: 0 warnings, 0 errors. Live PC-VM behavior still needs confirmation.
- **[DONE] Fixed request-panel placement, bias corrections, and mirrored round completion.** Positioned both panels directly below the collection row; dim the request cover itself instead of overlaying its text; sync nested judgements and advance the unfinished peer through the final judgement window. `dotnet build osu.Desktop`: 0 warnings, 0 errors; focused tests: 48/48; `package-release.ps1`: 0 warnings, 0 errors. Live PC-VM behavior still needs confirmation.
- **[DONE] Cursor streaming rate update.** Gameplay and menu cursor movement sends are capped at 240 Hz while stationary keep-alives and immediate menu click edges remain unchanged. `dotnet build osu.Desktop`: 0 warnings, 0 errors; loopback: 47/47; `package-release.ps1`: 0 warnings, 0 errors.
- **[DONE] Mirrored scroll/gameplay stability pass.** Limit streamed carousel rows to visible entries and the selected set, increase scroll/clock update rates, project fresh peer-clock samples, and polish the request preview/shadows/spinner. `dotnet build osu.Desktop`: 0 warnings, 0 errors; loopback: 47/47; `package-release.ps1`: 0 warnings, 0 errors.
