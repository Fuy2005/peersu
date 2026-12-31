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
- The entire custom star-rating system is deleted and replaced with vanilla osu!lazer code: all peersu!-added rating machinery (host-side adjusted/base resolution, streamed-star card path, difficulty-cache audit logging, stored-rating repair scan, `ModAdjustedStarRating`/`AdjustedStarRating` wire fields) is gone; `PanelBeatmap`, `BackgroundDataStoreProcessor`, and the difficulty-cache computation are vanilla again. The only remaining peersu! hook in the rating path is `BeatmapDifficultyCache`'s fileless-beatmap fallback, so mirrored maps (no local file) display the host-synced rating instead of a computed 0.00*. The map-request overlay's local rating refinement is a separate feature and was left untouched. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop loopback + carousel-source tests: 59/59; database/select namespaces: 8/8.

### Recent Log Entries
- **[DONE] Streamed previews no longer stop early:** the host's MP3 frame table now resyncs past junk between frames (embedded tags, corrupt frames, joined edits) instead of ending the stream there, and logs its coverage; the client loop watchdog never fades/loops while more slices are pending, and the extension handoff resumes playback if the buffer ran dry, and falls back to an immediate swap (logging the preload state) when the preloaded revision never reports loaded — user logs showed song-select handoffs stuck in preload, so slice 0 ran out and looped. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop + carousel tests: 61/61; not packaged (no `dist` on this VM).
- **[DONE] Mirrored carousel ratings follow the host's mods:** restored host-sent live ratings (`CoopViewportCard.ModAdjustedStarRating`, `CoopSongSelectState.AdjustedStarRating`, -1 until computed) taken from the host's `BeatmapDifficultyCache` under its current ruleset/mods, re-pushed on mods, mod-setting, ruleset changes and late computations; mirrors display them for fileless cards and fall back to the stored rating. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop + carousel tests: 60/60; not packaged (no `dist` on this VM).
- **[DONE] Fixed carousel star ratings stuck at stored base values:** `BeatmapDifficultyCache`'s fileless-beatmap fallback keyed on `BeatmapInfo.Path == null`, but every carousel item is detached via `beatmap_set_mapper` (which omits `BeatmapSetInfo.Files`), so every local card short-circuited to the stored rating and never recomputed for mods; the fallback now re-checks realm by ID before treating a beatmap as fileless (mirrored maps still get the host-synced rating). `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop loopback + carousel-source tests: 59/59.
- **[DONE] Deleted the entire custom star-rating system, restored vanilla osu!lazer:** removed peersu!'s adjusted/base rating engines, streamed-star display path (incl. `PanelBeatmapStandalone`'s mirrored-card branch), audit logging, stored-rating repair scan, and the `ModAdjustedStarRating`/`AdjustedStarRating` wire fields (both peers ship the same build, so the format change is safe); `PanelBeatmap` and `BackgroundDataStoreProcessor` restored byte-identical to vanilla; kept only the difficulty-cache fileless-beatmap fallback so mirrored maps show the host-synced rating; deleted/retargeted the focused star tests. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop tests: 59/59; dist logs backed up, repackaged.
