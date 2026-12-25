# PROGRESS.md — Peersu!

## Current Status
- Working through `GOALS.md` Live Test Bug Fixes (Part 1 `[DONE]`, Part 2 `[DONE]`, next: Part 3).

## Recent Log Entries
- **[DONE] GOALS.md Part 2 — relay pump crash & mod-state guard in `OsuGameBase`.** All `SelectedMods` mutations (relay mirror + ruleset conversion) and `Beatmap.Value` swaps now skip when the bindable is disabled and are wrapped in try-catch, so a locked bindable can never kill the relay receive pump or corrupt state into ★ 0.00 (`dotnet build osu.Desktop` → 0 warnings, 0 errors).
- **[DONE] GOALS.md Part 1 — uninstalled-map start & auto-start-after-download preserved.** Updated `SoloSongSelect.OnStart`, `OsuGame.cs`, and `CoopGameplaySync.AbortRound()` to re-check local `BeatmapManager` before downloading/launching and reset round state on abort (`dotnet build osu.Desktop` → 0 warnings, 0 errors).
