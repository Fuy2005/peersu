## Live Test Follow-Up Fixes (2026-12-25 Run 3)

- [x] **Part 1 — Hold Both Players in `PlayerLoader` With `"Waiting for peer..."` Text, Remove In-`Player` Waiting Screen, Keep `GameplayClock` 100% Local, & Sync Cursor-Ring Resume (`PlayerLoader.cs`, `Player.cs`, `ResumeOverlay.cs`, `CoopGameplaySync.cs`):**
  - **Hold in `PlayerLoader` & Show `"Waiting for peer..."` Text:** Remove the separate in-`Player` waiting screen/overlay. Instead, keep both players inside `PlayerLoader` (blocking the `PlayerLoader` -> `Player` push) until the local `Player` has finished async loading (`contentLoaded`) **AND** `GameplayReady` has been received from the peer, displaying a `"Waiting for peer..."` status label inside `PlayerLoader` while local loading is complete and waiting on the peer.
  - **Pure `PlayerLoader` Exit Delay & 100% Local `GameplayClock`:**
    - Once both players are loaded inside `PlayerLoader`, release them into `SoloPlayer`: in **Balanced** mode, both push `SoloPlayer` immediately (`0 ms` delay); in **Aim-Biased** or **Tap-Biased** mode, the non-biased player pushes `SoloPlayer` immediately (`0 ms`) while the biased player waits `oneWayPingMs` (`RTT / 2`) inside `PlayerLoader` before pushing `SoloPlayer`.
    - **Keep `GameplayClockContainer` 100% local and untouched once inside `SoloPlayer`** — remove all post-start clock-drift seeks/nudges in `CoopGameplaySync.cs` so audio and hitobjects run natively like local singleplayer, with network sync only updating visuals/inputs and explicit `Pause` / `Resume` / `Restart` / `Exit` / `IntroSkip` triggers.
  - **Sync `ResumeOverlay` ("Click the cursor to resume"):** When unpausing mid-gameplay, broadcast `RESUME` only when `ResumeOverlay` actually completes (either player can click the cursor ring to resume), and on the receiving peer immediately complete/dismiss `ResumeOverlay` so both resume simultaneously.

- [ ] **Part 2 — Fix Peer Main Menu Override, Re-Entry Sync, & Login-Free Song Select Preview Audio (`MusicController.cs`, `SoloSongSelect.cs`, `CoopCarouselDrive.cs`, `OsuGameBase.cs`, `PeersuAssetRelay.cs`):**
  - Prevent `MusicController.EnsurePlayingSomething()` from overwriting `Beatmap.Value` with a random local map when a mirrored co-op client exits `SoloSongSelect` to `MainMenu` (`11:07:41`).
  - When `SoloSongSelect` loads or resumes while connected as a mirrored co-op client, immediately apply the latest cached host selection state so background, metadata, and preview audio match immediately without waiting for the host to change maps.
  - Stop `CoopCarouselDrive` from triggering full carousel rebuilds and resetting `MusicController` preview playback on every scroll-offset tick (`Carousel[op ...]` 50x/sec spam), which was repeatedly cancelling the 100 ms debounced `PeersuAssetRelay` preview audio request before it could play, and ensure `PeersuAssetRelay` P2P preview audio works with zero OAuth/Bancho login required.

- [ ] **Part 3 — Fix Per-Card Carousel Star Ratings & Restore `Transfer Host` Toolbar Button (`BeatmapDifficultyCache.cs`, `CoopCarouselDrive.cs`, `Toolbar.cs`):**
  - Populate each carousel `BeatmapInfo`'s `StarRating` directly from its corresponding entry in the host's streamed manifest/viewport data (and ensure `BeatmapDifficultyCache` returns that per-beatmap star rating rather than `0.00★` or only the active selection's rating).
  - Fix the **Transfer Host** button in `Toolbar.cs` so it is visibly rendered (`Alpha = 1`, proper size/layout) next to the `Aim / Tap` switch whenever connected as the session host (`State == Connected && IsHost && !CoopGameplaySync.IsActive`).

- [ ] **Part 4 — Build & Package Verification:**
  - Verify `dotnet build osu.Desktop` passes with 0 warnings and 0 errors, run `package-release.ps1` to update `dist/peersu!/`, and update `PROGRESS.md`.
