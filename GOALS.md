[x]Upgrade unowned preview audio streaming in `PeersuAssetRelay.cs` (and `CoopProtocol.cs` / `SteamP2PSession.cs` if needed) from a static 10-second loop to seamless sliding-window streaming of the full track:

1. **Immediate First Slice + Background Prefetch (`≤ 160 KB` per slice on `Lane 1` `Reliable`):**
   - When the Peer hovers/selects an unowned beatmap, immediately stream Slice 0 (`~10 seconds` starting at `PreviewTime`, capped at `≤ 163,840` bytes) so audio begins playing right away.
   - As soon as Slice 0 starts playing (and whenever the playback cursor advances within ~5 seconds of the end of the currently buffered audio), automatically request the next sequential `≤ 160 KB` slice (`Slice N+1`) from the Host until the full track is buffered (wrapping back to the start of the track so it loops continuously).
   - Tag every slice request/response with the active beatmap MD5 and immediately cancel/discard any in-flight slice requests or buffered slices when the selected beatmap changes.
2. **Gapless Audio Playback (`ManagedBass`):**
   - Inspect how *osu!framework* / `PeersuAssetRelay` currently decodes and plays `AudioTrack` / `ManagedBass` streams so sequential slices append gaplessly without audible clicks, stops, or restarts between 10-second windows.

Build `osu.Desktop` with 0 warnings and 0 errors, add a headless loopback test in `CoopTwoPlayerLoopbackTest` verifying multi-slice sequential preview streaming (`Slice 0 -> Slice 1 -> Slice 2`) and cancellation on song change, run `dotnet test osu.Game.Tests --filter FullyQualifiedName~CoopTwoPlayerLoopbackTest`, run `./package-release.ps1`, update `PROGRESS.md` and `GOTCHAS.md`, and commit.
