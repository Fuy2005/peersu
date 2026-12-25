## Live Test Polish & Toolbar Bias Dropdown (2026-12-25 Run 4)

- [x] **Part 1 — Mirror `PlayerLoader` Cancel/Abort & Fix Carousel Scroll Lock (`PlayerLoader.cs`, `CoopGameplaySync.cs`, `CoopProtocol.cs`, `CoopCarouselDrive.cs`):**
  - **Mirror `PlayerLoader` Cancel (`15:38:26`):** When either player cancels/exits `PlayerLoader` before gameplay starts (pressing `Esc` or back button), broadcast an explicit `MSG_PLAYBACK_CONTROL` (`ABORT` / `CANCEL_LOAD`) packet so the peer immediately exits `PlayerLoader` back to `SoloSongSelect`, resets `CoopGameplaySync` round state, and shows a brief `"Map load cancelled"` notification instead of hanging on `"Waiting for peer..."`.
  - **Fix Peer Carousel Scroll Freeze (`15:43:33`):** Ensure `CoopCarouselDrive` never gets stuck in a paused/suppressed scroll state when returning from `PlayerLoader` or after a round abort—always re-enabling viewport scroll tracking on `SoloSongSelect.OnResuming` / `OnEntering`.

- [x] **Part 2 — Fix Missing Backgrounds on Owned Maps & Full-Screen Background Fit (`OsuGameBase.cs`, `RemoteCoopWorkingBeatmap.cs`, `BackgroundScreenBeatmap.cs`):**
  - **Use Local WorkingBeatmap When Owned:** Whenever the peer already owns the host's selected beatmap locally (`BeatmapManager` match by `MD5Hash` or `OnlineID`), always resolve via `BeatmapManager.GetWorkingBeatmap(...)` so the full-res local `.jpg`/`.png` background loads immediately without relying on CDN or relay thumbnails.
  - **Fix Zoomed-In Full-Screen Background Only (Keep Carousel Cards Vanilla):** Keep carousel set panel banners (`PanelSetBackground`) cropped/zoomed like vanilla *osu!lazer*, while ensuring the full-screen background (`BackgroundScreenBeatmap` / `BeatmapBackgroundSprite`) renders relayed thumbnails (`≤640px` JPEG) and remote covers scaled cleanly to fit the full screen area without appearing zoomed-in.

- [x] **Part 3 — Fix `Transfer Host` Toolbar Button Layout & Add Host-Only Skip Break Sync (`Toolbar.cs`, `SkipOverlay.cs`, `Player.cs`, `CoopGameplaySync.cs`):**
  - **Make `Transfer Host` Button Actually Visible (`15:37:28`):** Inspect `Toolbar.cs` where `Peersu! transfer host button now visible` logged—fix its parent container sizing/layout/width (`AutoSizeAxes` / explicit dimensions & `Anchor`/`Origin`) so the **Transfer Host** icon button visibly renders next to the `Aim / Tap` pill for the host (and hides cleanly for the non-host peer).
  - **Host-Only Break/Intro Skip Sync (`SkipOverlay.cs`, `Player.cs`, `CoopGameplaySync.cs`):** Restrict `SkipOverlay` interaction in co-op so **only the Host** can trigger an intro/break skip (hide or disable local skip input on the non-host peer), and when the Host skips, broadcast `MSG_PLAYBACK_CONTROL` (`SKIP`) with the target skip time so the peer immediately executes the same skip simultaneously.

- [x] **Part 4 — Add `Bias: [ (Selected Option) ▾ ]` Quick-Access Dropdown to Top Toolbar (`Toolbar.cs`, `OsuGameBase.cs`, `CoopSessionManager.cs`):**
  - Add a compact control in the top `Toolbar` (visible while connected in a co-op session) formatted as **`Bias:`** (plain label outside the pill) followed by a rounded pill dropdown button **`[ (Selected Option) ▾ ]`** (using a proper downward chevron/triangle `FontAwesome.Solid.CaretDown` / `ChevronDown` icon, not a letter `v`).
  - Clicking the pill as the **Host** opens a clean dropdown menu listing the latency bias modes (`Balanced`, `Aim-Biased`, `Tap-Biased`), updating `OsuSetting.PeersuLatencyBias` (staying 100% synced with the Settings menu dropdown) and broadcasting the active bias mode to the peer.
  - Make the dropdown **interactive only for the Host** and read-only (non-clickable, mirrored text) for the non-host peer.

- [x] **Part 5 — Mirror All Selected Mods Live on Song Select & Prevent `Autopilot` / `Relax` Double Cursor/Inputs (`OsuGameBase.cs`, `CoopInputBridge.cs`, `OsuModAutopilot.cs`, `OsuModRelax.cs`):**
  - **Live Song Select Mod Mirroring:** Ensure **all** mods (`DT`, `NC`, `HT`, `HR`, `EZ`, `HD`, `FL`, `SD`, `PF`, `RX`, `AP`, `SO`, `NF`, etc., plus their customized settings) selected by the Host in `UserModSelectOverlay` immediately deserialize and update `SelectedMods.Value` on the Peer in Song Select (showing the active mod icons and updated star rating/stats live).
  - **Prevent `Autopilot` (`AP`) & `Relax` (`RX`) Duplication in Co-op:**
    - When `Autopilot` is active during co-op gameplay, run `OsuModAutopilot` cursor movement **only** on the `Aim` player (which streams that single cursor to the peer) and suppress local `OsuModAutopilot` cursor control on the `Tap` player so two cursors never appear.
    - When `Relax` is active during co-op gameplay, run `OsuModRelax` auto-tapping **only** on the `Tap` player (which streams those hits to the peer) and suppress local `OsuModRelax` auto-taps on the `Aim` player so hits are never doubled.

- [ ] **Part 6 — Fix Unowned Map Preview Audio Playback in Song Select (`OsuGameBase.cs`, `RemoteCoopWorkingBeatmap.cs`, `PeersuAssetRelay.cs`, `MusicController.cs`):**
  - Trace why unowned maps in Song Select still play no preview audio on the peer (zero clip transfer/playback logs appeared in the latest VM `runtime.log`).
  - Ensure selecting an unowned map (`RemoteCoopWorkingBeatmap`) triggers `PeersuAssetRelay.RequestPreviewClip(...)` over Steamworks P2P (no OAuth/login required), and when the clip arrives, hot-swap `RemoteCoopWorkingBeatmap`'s track and call `MusicController.Play(requestedByUser: false, restart: true)` (seeking to `PreviewTime`) so the preview song actually plays aloud.

- [ ] **Part 7 — Build & Package Verification:**
  - Verify `dotnet build osu.Desktop` passes with 0 warnings and 0 errors, run `package-release.ps1` to update `dist/peersu!/`, and update `PROGRESS.md`.

