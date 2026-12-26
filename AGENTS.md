# AGENTS.md — peersu! (`osu!lazer` Steamworks P2P Real-Time Co-op Fork)

## Project Overview
- **`peersu!`** (lowercase, matching `osu!`) is a 2-player real-time Steamworks P2P co-op fork of `ppy/osu` (`osu!lazer`) where two players share one playfield via **Aim** and **Tap** roles (`SteamNetworkingSockets` relay, App ID `480`), packaged via `package-release.ps1` into `dist/peersu!/` (`peersu!.exe`, `logs/`, `bin/`).

## Two-Tier Memory (`GOTCHAS.md` & `PROGRESS.md`)
- **Startup Read:** Always read `AGENTS.md`, `GOTCHAS.md`, `PROGRESS.md`, and `GOALS.md` before starting any task.
- **`GOTCHAS.md` (Permanent Long-Term Memory):**
  - Record newly discovered compiler, Roslyn analyzer, `osu!framework`, Realm, Steamworks quirks, or useful API signatures/parameters found via web search as concise 1-line bullets in `GOTCHAS.md`. Never delete existing entries unless superseded.
- **`PROGRESS.md` (Rolling Short-Term Memory):**
  1. **Before starting any task:** Mark the active Part `[IN PROGRESS]` under `## Recent Log Entries` in `PROGRESS.md` (1 short sentence).
  2. **Upon completing any task:** Update that entry to `[DONE]` in `PROGRESS.md` (1–2 concise sentences max) and record `dotnet build` status.
  3. **10-Entry Rotation Rule:** Whenever `## Recent Log Entries` reaches 10 entries, append the oldest 8 entries to `PROGRESS_ARCHIVE.md` and keep only the 2 most recent entries in `PROGRESS.md` alongside `## Current Status`.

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
- **Always Repackage After Code Changes (`package-release.ps1`):** Whenever any C# source file or embedded asset changes, ALWAYS run `./package-release.ps1` after `dotnet build` and `dotnet test` pass so `dist\peersu!\` never lags behind `HEAD`.
- **Sequential Single-Agent Execution:** Never spawn parallel subagents—execute file edits, `dotnet build`, and `git commit` directly and sequentially in the main thread so your local GPU is never split across multiple model streams.


## Autonomous Roadmap Loop (`GOALS.md`)
- Work sequentially through `GOALS.md` starting at the first unchecked Part (`[ ]`).
- After implementing a Part, run `dotnet build osu.Desktop` and verify **0 warnings and 0 errors**:
  - **If the build passes:** Mark that Part `[x]` in `GOALS.md`, update `PROGRESS.md`, create a clean `git commit` for that Part, and immediately proceed to the next unchecked Part without pausing or asking questions.
  - **If the build fails:** Fix errors/warnings and re-run `dotnet build osu.Desktop` (up to 3 attempts). Only stop if blocked after 3 attempts or missing an external asset.
- Continue looping until all Parts in `GOALS.md` are `[x]` and `package-release.ps1` succeeds. Never stop to ask the user a question.

## Reasoning & Execution Budget
- **Soft Cap (800 Thinking Words):** Keep internal reasoning concise and action-oriented. Once your thinking reaches ~800 words on any single turn, write `"I'm thinking too long"` and IMMEDIATELY pivot toward concluding your thought and selecting your next concrete tool call (`grep`, file read/edit, web search, or `dotnet build`).
- **Hard Cap (2,000 Thinking Words):** Never exceed 2,000 words of reasoning in a single turn. If you reach 2,000 words without a finalized plan, stop deliberating IMMEDIATELY and execute your highest-confidence tool call to gather ground truth.
- **Verify via Compiler, Not Mental Simulation:** NEVER burn reasoning words trying to mentally simulate framework APIs or analyzer rules—check `reference-src/`, search the web, or run `dotnet build` for immediate ground-truth feedback.

