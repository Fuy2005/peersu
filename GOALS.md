## Live Test Follow-Up Polish (2026-12-25 Run 5)

- [x] **Part 1 — Fix Host Disk Audio Lookup for Unowned Map Preview Audio (`PeersuAssetRelay.cs`, `OsuGameBase.cs`):**
  - In `network.log` (`23:19:18`), the peer requested preview clips over P2P, but the host logged `Peersu!: cannot serve preview audio for <md5> — the audio file is missing on disk`.
  - Fix the host's audio file resolution in `PeersuAssetRelay` to read the audio stream through *osu!lazer*'s hashed `Storage` / `BeatmapManager` (`beatmapSetInfo.GetPathForFile(beatmapInfo.Metadata.AudioFile)` via `Storage.GetStream(...)` or `WorkingBeatmap.Track`) instead of looking for a raw unhashed file path on disk, so unowned maps play preview audio cleanly on the peer without OAuth/login.

- [x] **Part 2 — Fix Full-Screen Background Black Bars (`FillMode.Fill`) & Map Cancel During Download + Single Cancel Toast (`BackgroundScreenBeatmap.cs`, `RemoteCoopWorkingBeatmap.cs`, `SoloSongSelect.cs`, `CoopGameplaySync.cs`):**
  - **Full-Screen Background Fit (No Black Bars, No Stretching):** Change relayed/remote full-screen background sprites from `FillMode.Fit` (which added side black bars) to `RelativeSizeAxes = Axes.Both`, `FillMode = FillMode.Fill`, `Anchor = Anchor.Centre`, `Origin = Anchor.Centre` (preserving exact aspect ratio—never `FillMode.Stretch`—so the lower-res relayed image frames identically to vanilla full-res backgrounds without black bars or distortion, while keeping carousel banners unchanged).
  - **Cancel Pending Start If Host Cancels During Peer Download (`23:30:23`):** Never cancel an active `.osz` download/import, **but** if the host cancels `PlayerLoader` while the peer is still downloading or importing the beatmap, clear/cancel the pending auto-launch state so when import finishes, the peer stays cleanly on `SoloSongSelect` instead of entering `PlayerLoader` / solo gameplay (`23:30:25`).
  - **Single Cancel Notification:** Remove the two duplicate internal cancel notifications (`Peersu!: peer cancelled the map load — resetting round state...` and `Peersu!: peer cancelled the map load — notifying local player.`) so only a single `"The other player cancelled the map load."` toast appears.

- [x] **Part 3 — Polish Toolbar Bias Dropdown (Remove `"Bias:"` Label + Fix Peer Disabled Bindable Sync) & Make `Transfer Host` Button Visible (`Toolbar.cs`, `OsuGameBase.cs`, `CoopSessionManager.cs`):**
  - **Bias Dropdown Polish (`23:27:01`):** Remove the `"Bias:"` text label outside the toolbar dropdown pill so it displays cleanly as `[ (Selected Option) ▾ ]`. Ensure two-way sync between the toolbar dropdown and `OsuSetting.PeersuLatencyBias` in Settings works on both peers—fixing the peer error `Peersu!: failed to mirror the host's sync bias (Can not set value to "AimBias" as bindable is disabled.)` by updating the peer's local setting cleanly without throwing on a disabled bindable while keeping the toolbar dropdown non-clickable for the peer.
  - **Restore `Transfer Host` Toolbar Button:** Inspect `Toolbar.cs` (`rightToolbar` children) and ensure `CoopTransferHostButton` is actually mounted in the visible right-hand toolbar container with valid non-zero dimensions (`ToolbarButton.WIDTH`) next to the `Aim / Tap` switch whenever `State == Connected && IsHost && !CoopGameplaySync.IsActive`.

- [ ] **Part 4 — Fix `Relax` (`RX`) Aim-Client Ownership & `Autopilot` (`AP`) Tap-Client Single-Cursor Ownership (`CoopInputBridge.cs`, `OsuModRelax.cs`, `OsuModAutopilot.cs`):**
  - **Relax (`RX`):** Drive `OsuModRelax` auto-tapping from the **Aim** player's client (streaming those taps to the Tap player) and suppress local `OsuModRelax` auto-tapping on the Tap player's client.
  - **Autopilot (`AP`):** Drive `OsuModAutopilot` cursor movement from the **Tap** player's client (streaming that single cursor to the Aim player with latency bias correction) and suppress local `OsuModAutopilot` cursor movement on the Aim player's client so only **one** cursor ever appears.

- [ ] **Part 5 — Build & Package Verification:**
  - Verify `dotnet build osu.Desktop` passes with 0 warnings and 0 errors, run `package-release.ps1` to update `dist/peersu!/`, and update `PROGRESS.md`.
