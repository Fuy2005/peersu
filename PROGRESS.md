# PROGRESS.md — Peersu!

## Current Status
- Working through `GOALS.md` Live Test Bug Fixes (Parts 1–4 `[DONE]`, next up: Part 5).

## Recent Log Entries
- **[DONE] GOALS.md Part 4 — client routing to mirrored song select, locked `FilterControl`, `0.00★` flicker & preview audio.** Connected non-host peers now enter the mirrored song select via a session-state watcher, and `FilterControl` reverts local edits while mirroring the host's search/sort/group; the wire state syncs ranked status and circle/slider/spinner counts (ruleset-agnostic interface classification), `BeatmapDifficultyCache` skips recalc for file-less remote beatmaps, and already-cached preview clips now switch `MusicController` immediately on difficulty change (`dotnet build osu.Desktop` → 0 warnings, 0 errors).
- **[DONE] GOALS.md Part 3 — background-thread Realm crash on gameplay exit.** `CoopInputBridge.Dispose` now restores the Aim/Tap input gates only on the update thread (`ThreadSafety.IsUpdateThread` guard) — background disposal-queue teardown skips the Realm-backed binding reload entirely (the input manager is torn down with it), and `OsuInputManager.AllowUserTapInputs` documents the thread constraint (`dotnet build osu.Desktop` → 0 warnings, 0 errors).
- **[DONE] GOALS.md Part 2 — relay pump crash & mod-state guard in `OsuGameBase`.** All `SelectedMods` mutations (relay mirror + ruleset conversion) and `Beatmap.Value` swaps now skip when the bindable is disabled and are wrapped in try-catch, so a locked bindable can never kill the relay receive pump or corrupt state into ★ 0.00 (`dotnet build osu.Desktop` → 0 warnings, 0 errors).
- **[DONE] GOALS.md Part 1 — uninstalled-map start & auto-start-after-download preserved.** Updated `SoloSongSelect.OnStart`, `OsuGame.cs`, and `CoopGameplaySync.AbortRound()` to re-check local `BeatmapManager` before downloading/launching and reset round state on abort (`dotnet build osu.Desktop` → 0 warnings, 0 errors).
