# AGENTS.md — Peersu! (`osu!lazer` Steamworks P2P Real-Time Co-op Fork)

## Project Vision & Gameplay Architecture
This repository is **`Peersu!`**, a **fork of `ppy/osu` (`osu!lazer`)** modified to support **2-player real-time Steamworks P2P co-op** where two players share control of a single playfield in real time via **Aim** and **Tap** roles.


### Core Co-op Mechanics (Aim + Tap Split & Top-HUD Sliding Switch)
- **Top-HUD Sliding `Aim / Tap` Switch (`Toolbar`):**
  - Instead of using gameplay mods for role selection, add a dedicated **sliding pill switch** directly in `osu!lazer`'s top HUD toolbar (`Toolbar`, alongside the Beatmap Listing / Downloads / Chat buttons) whenever a co-op session is active.
  - **Visual & Interaction Design:**
    - Two-sided pill switch with **`Aim`** on the left and **`Tap`** on the right, where a smooth sliding cover/thumb highlights the active side and covers/dims whichever side is inactive.
    - The Host can click the switch at any time (in the menu or Song Select) to swap roles—sending a role-swap packet over `SteamNetworkingSockets` so the two players' switches are always **inverse mirrors** of each other (if Player 1 has **`Aim`** selected, Player 2's switch automatically slides to **`Tap`**, and vice versa).
- **Role Behavior (`Aim` vs. `Tap`):**
  - **Aim Player:** Controls cursor movement (`MousePosition` / cursor coordinates).
  - **Tap Player:** Controls clicking/tapping inputs (`OsuAction` key presses/releases: left/right click, K1/K2).
  - Both players see the live combined cursor and tap inputs mirrored directly onto their local playfield in real time.
- **Peer-to-Peer Client Execution vs. Host Sync Role:**
  - **Both Clients Run Gameplay Locally (Zero Input Round-Trip Delay):**
    - Neither player waits on the other for local input responsiveness. Both clients capture their assigned local input (`Aim` cursor or `Tap` presses), send it immediately to the peer over `SteamNetworkingSockets`, and apply the incoming remote input stream directly into their local playfield alongside their own input.
    - Both clients run `osu!lazer`'s local audio clock, hitobjects, and visual feedback directly so aiming and tapping feel completely native and responsive.
  - **What "Host" Matters For (Song Select Authority, Ready Handshakes, Playback Sync, & Score Data):**
    - The **Host** controls Song Select browsing/map selection and coordinates session sync:
      1. **Host-Driven Song Select Stream:** Holding the room code (`Lobby ID`), controlling Song Select, and streaming live Song Select state 1:1 to the Client.
      2. **Multiplayer-Style Ready Handshakes (Map Start & Map Finish):**
         - **Match Start Handshake:** When the Host initiates gameplay, both clients load the beatmap (`PlayerLoader` / gameplay assets ready) and exchange explicit `GameplayReady` confirmation packets. Gameplay clock start is held until **both** players confirm they are loaded and ready (preventing one player from starting early while the other is still loading/downloading).
         - **Map Finish / Results Handshake:** When a beatmap finishes (or fails/exits), both clients report completion and wait for mutual confirmation (just like standard `osu!` multiplayer) before advancing/returning together from the results screen to Song Select.
      3. **Playback Sync:** Sending playback triggers (`Start`, `Pause`, `Seek`, `Restart`) with timestamps so both clients stay aligned.
      4. **Score & HUD Data Reconciliation:** Broadcasting authoritative score, combo, health, and results-screen summary data so both players see identical numbers.

### 1:1 Mirrored Host Song Select, Global Background Sync, & On-Demand Map Sync
- **Always-Active Global Background Sync (Main Menu, Settings, & Song Select):**
  - The Client's co-op session manager listens to Host Song Select state packets at the **global `OsuGame` level** (not only while viewing Song Select).
  - Even when the Client is on the **Main Menu**, inside **Settings**, or browsing overlays, the Client's global `Beatmap` (`Bindable<WorkingBeatmap>`) and `SelectedMods` update continuously in the background whenever the Host changes beatmaps, difficulties, or mods—so the Main Menu background/music and global beatmap state stay live-synced at all times.
- **Host-Controlled Song Select with 1:1 Client Mirror:**
  - Only the **Host** browses and selects beatmaps in Song Select.
  - When a Client enters Song Select while connected to a co-op session, their standard Song Select is replaced by a **1:1 Host Song Select Mirror screen** reflecting the same live global co-op selection state.
  - Whenever the Host's selection or mods change, the Host broadcasts a lightweight state packet (`BeatmapSetOnlineID`, `BeatmapOnlineID`, `MD5Hash`, `Title`, `Artist`, `Creator`, `DifficultyName`, `StarRating`, `CS`, `AR`, `OD`, `HP`, `BPM`, `Length`, and active `Mods`).
- **1:1 Visual & Audio Preview (Even Without Downloading the `.osz`):**
  - **If the Client already has the map locally (`MD5Hash` match):** Update the Client's global `Beatmap.Value` directly so the local background, audio track, Main Menu visualizer, and Song Select mirror display the exact map with an **`Installed`** badge.
  - **If the Client does NOT have the map (`BeatmapSetOnlineID > 0`):** Render a **1:1 visual & audio mirror** using `osu!lazer`'s built-in online beatmap cover (`OnlineBeatmapSetCover` / `assets.ppy.sh/beatmaps/{BeatmapSetOnlineID}/covers/cover@2x.jpg`), streaming audio preview (`PreviewTrackManager` / `b.ppy.sh/preview/{BeatmapSetOnlineID}.mp3`), full difficulty stats, and active mod icons—paired with a **`Not Installed`** badge and **zero automatic `.osz` downloads while scrolling**.
- **Shared Library Awareness & On-Demand Map Acquisition:**
  - On connect, the Client sends a compact manifest of its installed beatmap hashes/set IDs so the Host sees a badge in Song Select indicating whether the Client already owns each map.
  - Full `.osz` download (`BeatmapModelDownloader` for online maps) or reliable chunked P2P `.osz` file transfer over `SteamNetworkingSockets` (for unuploaded local maps where `BeatmapSetOnlineID <= 0`) **only** triggers when the Host explicitly locks in/starts the chosen map (or the Client clicks **Download**).

---

## Clean Reference Source Code
- Keep a **clean, unmodified copy of upstream `ppy/osu`** in `reference-src/` strictly for architectural reference when inspecting `osu.Game` and `osu!framework` internals.
- **Rules for `reference-src/`:**
  - Never modify files inside `reference-src/`.
  - Exclude `reference-src/**` from all `.csproj` compilation globs (`<Compile Remove="reference-src\**" />`, `<None Remove="reference-src\**" />`) and `.gitignore` so `dotnet build` never compiles duplicate types.

## Progress Tracking (`PROGRESS.md`)
- Maintain `PROGRESS.md` in the repository root as the single source of truth for implementation state.
- **Mandatory workflow:**
  1. **Before starting any task:** Update `PROGRESS.md` to mark the active task as `[IN PROGRESS]` with brief notes on the plan and files to touch.
  2. **Immediately upon completing any task:** Update `PROGRESS.md` to mark the task `[DONE]`, note any architectural decisions or quirks encountered, and record the `dotnet build` status.
  3. Keep entries concise and factual so future sessions or context compactions can resume cleanly without re-reading the entire codebase.

## Technical & Engineering Rules (`osu!lazer` + Steamworks)
- **Never Guess — Verify First:** NEVER guess API signatures, NuGet package structures, `Facepunch.Steamworks` usage, or `osu!lazer` class/method internals. Whenever uncertain about anything, inspect `reference-src/` directly or use web search to verify exact usage before writing code.
- **Graceful Offline Fallback:** Wrap `SteamClient.Init(480)` in a `try/catch` block in `OsuGameBase`. If Steam is not running or fails to initialize, log a warning and allow normal offline/singleplayer startup without crashing.
- **Main Thread Marshaling (`Schedule()`):** All Steamworks callbacks, matchmaking events, and `SteamNetworkingSockets` packet handlers arrive on background/callback threads. Always marshal state mutations, UI notifications, and gameplay input/state injection onto `osu!framework`'s main update thread via `Schedule(...)`.
- **Zero Port Forwarding:** All P2P connections must route through Valve's Steam Datagram Relay (`SteamMatchmaking` + `SteamNetworkingSockets.CreateRelaySocket` / `ConnectRelay`).
- **Build Verification:** Run `dotnet build osu.Desktop/osu.Desktop.csproj` and repackage `dist` after completing each milestone to verify zero compile errors. 

## Autonomous Roadmap Loop (`GOALS.md`)
- Active feature specifications live in `GOALS.md` in the repository root, ordered sequentially (`Part 1` through `Part 7`).
- When told to work on or continue `GOALS.md`, find the **first unchecked Part (`[ ]`)**, read its full specification, and implement it completely.
- After implementing a Part, run `dotnet build osu.Desktop` and verify **0 warnings and 0 errors**:
  - **If the build passes:** Mark that Part `[x]` in `GOALS.md`, append a concise entry to `PROGRESS.md`, make a clean `git commit` for that Part (so progress is safely checkpointed), and **immediately proceed to the next unchecked Part without pausing or asking for confirmation**.
  - **If the build fails:** Fix the compiler errors/warnings and re-run `dotnet build osu.Desktop` (up to 3 attempts). Only stop and report the blocker if the build still fails after 3 fix attempts or requires a missing external asset/decision.
- Continue looping until all Parts in `GOALS.md` are marked `[x]` and final `package-release.ps1` verification succeeds.
- Never stop to ask the user a direct question, or for any other reason

## Speed & Tool Discipline
- Think as thoroughly as needed for C# architecture and edge cases, but keep reasoning action-oriented—never repeat checks you already verified.
- Batch target file reads in parallel in 1 turn, cap searches at 2 per Part, and write code immediately instead of over-exploring `reference-src/`.
