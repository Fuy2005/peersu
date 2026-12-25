## Live Test Follow-Up Fixes (2026-12-25 Run 2)

- [x] **Part 1 — Fix Double-Fail Crash (`Animation cannot be started more than once`) (`Player.cs`, `FailAnimationContainer.cs`):**
  - In `04:17:02`, `onPeersuNewResult` and `applyDeferredPeersuMiss` both triggered `HealthProcessor.TriggerFailure()` -> `Player.PerformFail()` -> `FailAnimationContainer.Start()`, throwing `InvalidOperationException: Animation cannot be started more than once`.
  - Make `Player.PerformFail()` / `FailAnimationContainer.Start()` strictly idempotent so if failure has already been triggered/started, subsequent calls are ignored cleanly.

- [x] **Part 2 — Fix Aspect-Ratio Cursor Drift via `OsuPlayfield` (`512x384`) Coordinate Space (`CoopInputBridge.cs`, `OsuPlayfield.cs`):**
  - When players run different window aspect ratios (e.g., `1920x1080` 16:9 vs `1280x768` 16:10), screen-normalized cursor coordinates drift off-target during gameplay.
  - During active gameplay (`OsuPlayfield` present), convert the Aim player's cursor via `playfield.ToLocalSpace(screenPos)` (`512x384` osu! playfield space) before sending over the relay, and convert back via `playfield.ToScreenSpace(playfieldPos)` on the receiver (keeping screen-normalized `[0..1]` coordinates only when outside gameplay).

- [x] **Part 3 — Fix Per-Card Carousel Star Ratings, Background Updates on Every Map Switch, & HitObject Counts (`BeatmapDifficultyCache.cs`, `RemoteCoopWorkingBeatmap.cs`, `BackgroundScreenBeatmap.cs`, `OsuGameBase.cs`):**
  - Ensure `BeatmapDifficultyCache` looks up each carousel beatmap's own `StarRating` by its `BeatmapOnlineID` / `MD5Hash` from the host's streamed manifest/viewport data instead of returning the selected map's star rating for every card.
  - Ensure `BackgroundScreenBeatmap` reloads the background on **every** host map switch (and when async cover/thumbnail downloads complete), not just the first switch.
  - Populate `RemoteCoopWorkingBeatmap.Beatmap` with synthetic hitobjects matching the host's synced `Circles`, `Sliders`, and `Spinners` counts so `BeatmapDetails` displays exact object counts instead of `0 / 0 / 0`.

- [x] **Part 4 — Fix Missing Transfer Host Button, Preserve Host `Aim / Tap` Role, Guard Disabled Mod Bindables, & Add Import Query Retry (`Toolbar.cs`, `CoopSessionManager.cs`, `OsuGameBase.cs`, `SoloSongSelect.cs`):**
  - Restore the **Transfer Host** button on the top `Toolbar` whenever connected in a co-op session (`State == Connected && !CoopGameplaySync.IsActive`), ensuring it stays visible for the host in menus and Song Select.
  - Ensure the Host's chosen **`Aim` / `Tap` role** (set via the top-HUD sliding pill switch) is never overwritten back to default `Host = Aim / Client = Tap` on connect, song change, or gameplay start—always re-broadcasting the Host's current role state on peer connect and round start so both peers stay inverse-mirrored.
  - Guard all mod-setting bindable writes in `OsuGameBase` against `.Disabled` (so locked mod bindables like `TapBias` during gameplay never throw in the relay receive pump).
  - In `SoloSongSelect.resolvePeersuPendingStart`, retry querying `BeatmapManager` a few times (e.g., 3 retries × 150 ms via `Scheduler`) if `ImportCompleted` fires slightly before Realm indexes the imported beatmap set (`04:08:18`).


- [x] **Part 5 — Isolate `peersu!` OAuth Token Key in `OsuConfigManager` (`OsuConfigManager.cs`, `OAuthTokenStore` / `APIAccess.cs`):**
  - Store `peersu!`'s BYO-OAuth token under a separate `OsuSetting.PeersuToken` key in `game.ini` instead of reading or overwriting official `osu!lazer`'s `OsuSetting.Token` key in shared `%AppData%\osu\game.ini`.
  - This keeps beatmaps, skins, and settings shared with `%AppData%\osu` while leaving official `osu!lazer`'s login token and score submission 100% untouched.

- [ ] **Part 6 — Build & Package Verification:**
  - Verify `dotnet build osu.Desktop` passes with 0 warnings and 0 errors, run `package-release.ps1` to update `dist/peersu!/`, and update `PROGRESS.md`.



