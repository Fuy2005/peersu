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
- Map requests end only via sender cancel, receiver decline, or a 15 s timeout — the receiver stray self-dismiss DENY is gone (no more red-X early ends) and the compact timed-out panel now slides in at the sender exact coordinates on both sides. Peer disconnects end any in-flight request early and show a 3 s orange-exclamation notice ("Peer disconnected", or "Disconnected" for the side that left) overwriting the request UI. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop tests: 62/62 incl. disconnect journeys. Song-select preview audio now hands off streamed slices seamlessly (preloaded revision track + exact position carry + stall diagnostics), pending user re-test.

### Recent Log Entries
- **[DONE] Added the 3 s "Connected" check-mark notice and made preview slice handoffs seamless.** CoopMapRequestToast shows a green-check "Connected" compact notice for 3 s whenever session.PeerConnected fires; preview audio no longer drops or jumps at slice boundaries - the extended-revision track is now preloaded until BASS reports IsLoaded before MusicController reloads it, carrying the exact playback position (the old path crossfaded an unloaded track in, so every slice caused a decode gap and position jitter). Handoff/stall diagnostic logging added for re-test evidence. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop tests: 62/62.
- **[DONE] Fixed receiver-side timed-out panel coordinates, stray red-X early ends, and added peer-disconnect notices.** The compact notice now slides in from the right edge to rest at the sender panel exact anchor on both sides (the old entrance faded the hidden panel in while parked off-screen, so receivers never saw it); removed the 30 s receiver self-dismiss backstop whose DENY surfaced as a red X next to "Map request sent" for prompts the receiver never answered — requests now end only via sender cancel, receiver decline, or timeout. Added PeerConnectionLost: any disconnect ends an in-flight map request on both sides and shows a 3 s orange-exclamation compact notice ("Peer disconnected", or "Disconnected" on the side that left) overwriting the request UI; the recipient prompt hides too. Loopback journeys rewritten/added (no-early-end, disconnect with and without active request). `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop tests: 62/62.
- **[DONE] Enforced the map-request cancel whitelist and fixed flat-list mirror streaming.** Map requests now end ONLY via sender cancel, receiver decline, or a 15-second timeout: on timeout both sides fire MapRequestTimedOut (new MSG_MAP_REQUEST_TIMEOUT payload) and switch to the compact sender-style "Request timed out" panel with an orange exclamation for 1.5 s while the request still counts as active (locks held, new requests refused), then close and unblock a follow-up; late accept/deny during the grace window are ignored locally. Mirrored song select fix: flat difficulty lists (Sort/Group = Difficulty, Group = RankAchieved, Sort+Group = LastPlayed) carry no set panels, so viewport streaming now detects them and mirrors every visible row instead of collapsing to the selected map; selection logic extracted into SoloSongSelect.selectPeersuViewportItemIndices with focused tests plus rewritten timeout loopback journeys. `dotnet build osu.Desktop`: 0 warnings, 0 errors; Coop tests: 60/60; package-release.ps1: 0 warnings, 0 errors.
