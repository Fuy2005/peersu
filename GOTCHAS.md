# GOTCHAS.md — Compiler, Framework & Steamworks Quirks

All verified by compiler/reflection/framework source — keep working around these:

## osu! framework / lazer UI
- `Box` has NO `CornerRadius`/`Masking` — rounded corners need a parent `Container { CornerRadius, Masking = true }` wrapping the `Box`.
- `OsuColour` has no `FromHex` — use `osuTK.Graphics.Color4` literals. Margin type is `MarginPadding` (not `Margin`).
- Hover-out handler is `OnHoverLost(HoverLostEvent)` (void), not `OnHoverLost(HoverEvent)`; `OnHover(HoverEvent)` returns bool.
- `Container.Remove` requires the `disposeImmediately` argument — no single-arg overload exists.
- Framework `Button`/`RoundedButton` does NOT auto-size width to its text — set `RelativeSizeAxes = Axes.X` (e.g. FillFlowContainer rows in settings).
- `OutlinedTextBox` has no disabled state — dim it instead.
- `[BackgroundDependencyLoader]` on nested classes runs AFTER the constructor — defer first-time work into `load()`.
- `Game.Update` is protected — override `protected override` (also in `OsuGameTestScene.TestOsuGame`).
- `SelectedMods` bindable (and individual mod settings like `TapBias`) can be disabled during gameplay — assigning `.Value` throws `InvalidOperationException`; guard both `SelectedMods.Disabled` and per-setting `.Disabled`.
- `MousePositionAbsoluteInput` bypasses `AllowUserCursorMovement` — that is how remote cursor injection works while the movement gate is closed.
- `KeyBindingContainer.TriggerPressed`/`TriggerReleased` propagate straight to the input queue and NEVER consult `KeyBindings` — filtering bindings (Relax `AllowGameplayInputs`, Peersu `AllowUserTapInputs`) blocks local raw input but not programmatic injection. Never block `MouseDownEvent` wholesale to stop taps (breaks overlay clicks).
- Touch input (`OsuTouchInputMapper.OnTouchDown`) bypasses bindings via direct `TriggerPressed` — any new input gate must ALSO be checked in `shouldResultInAction`.
- Never restore `AllowUserTapInputs` / call `ReloadMappings()` inside `Dispose()` on `AsyncDisposalQueue` (non-update thread) — `RealmAccess.ensureUpdateRealm()` throws `InvalidOperationException`; always schedule onto the update thread. (Resolved 2026-12-25: `CoopInputBridge.Dispose` guards the gate restores with `ThreadSafety.IsUpdateThread` and skips them on background teardown — the input manager is disposed with the bridge, so there is nothing left to restore.)
- `osu.Game.Tests` had no `InternalsVisibleTo` to `osu.Game` — keep testable surfaces public (e.g. `CoopProtocol` members). (Project removed 2026-12-22; only `osu.Game.Rulesets.Osu.Tests` remains.)
- Mod settings round-trip: `new APIMod(mod)` records only NON-default settings (`GetUnderlyingSettingValue`); on the peer `IConfiguredMod.ToMod(ruleset)` → `CopyAdjustedSetting` → `Bindable<T>.Parse` resolves enum bindables from name strings via `Enum.Parse` (numbers via `Convert.ChangeType`), so a type-tagged string is enough for enums/exotic values on the wire. Unknown acronym → `ToMod` returns `UnknownMod` (filter it out; it never returns null). `SteamP2PSession.Current` was `internal` — ruleset mods (`CoopRoleGating`) can't see it across assemblies, so it had to become `public`.
- Nullable-flow gotcha in nullable-aware files (no `#nullable disable`): `if (field != null) field.X = ...;` teaches the compiler `field` may be null AFTER the block — a later `field.Y` deref then warns CS8602 even though the field was initialized `null!`. Use an early `if (field == null) return;` instead of a positive guard when you need the non-null state afterwards.
- `Hide()` sets `LifetimeEnd = Clock.CurrentTime` and the framework (`ShouldBeAlive`/`RemoveWhenAfterFade`) PERMANENTLY removes the expired drawable from its parent — a later `Show()` cannot re-add it (this silently killed `CoopTransferHostButton`/`CoopRoleSwitch` after the first round). For toggleable HUD elements keep them in the tree and animate `Alpha` + collapse `Width = 0` instead.
- Inside `Container` subclasses, bare `FadeIn(...)`/`FadeOut(...)` fail CS0103 — qualify as `this.FadeIn(...)`; bare `Schedule(action, ms)` resolves to the `Action<int>` overload (CS1593) — use `Scheduler.AddDelayed(action, ms)` instead.
- Preview track hot-swap ordering: `MusicController.ReloadCurrentTrack()` calls `WorkingBeatmap.LoadTrack()` which REPLACES the `Track` instance — set `Track.RestartPoint` AFTER the reload, never before (the pre-reload value lands on the discarded track and the new clip silently plays from 0). A fresh `Track` has length 0 until loaded; force materialisation with `track.Seek(track.CurrentTime)` before reading `Length`/clamping (same trick as `WorkingBeatmap.PrepareTrackForPreview`).

## Steamworks (FacePunch)
- `Steamworks.Data.Lobby` and `Connection` are **structs**: no null checks — use a `hasLobby` bool + `default`. `SteamId` lives in `Steamworks` (not `Steamworks.Data`); compare via `.Id.Value`.
- `Lobby.SetData(string,string)` is synchronous (returns bool); events: `OnLobbyCreated(Result, Lobby)`, `OnLobbyEntered(Lobby)`, `OnLobbyMemberJoined/Leave(Lobby, Friend)`.
- `ConnectionManager.OnConnected`/`OnDisconnected` overrides MUST call base — `Connected` flips only in base, and `PumpMessages` drains only while `Connected`.
- Steam relay messages are capped at 512 KB (524,288 bytes) — larger payloads are rejected `InvalidParam`.
- Two peers under ONE Steam account cannot relay-connect to each other (self-identity → invalid handle); single-machine testing needs `PEERSU_LOOPBACK=1` TCP transport.

## Analyzers / Roslyn / Tooling
- Banned by analyzers: `Task.Result` (RS0030) and `ValueType.Equals(object)` — use event/task-continuation + `Schedule()` patterns instead.
- SDK 10.0.405 Roslyn (compiler 5.9.0-1.26570.119) intermittently reports bogus CS0103 "name does not exist" for identifiers that resolve fine everywhere else (seen on `PeersuSongsFolder.FolderPath` inline in a `Path.Combine` inside a ternary, and a `PeersuBeatmapDownloader` property passed to `Cache<T>()`; both fixed by fully/`this.`-qualifying). Workaround: hoist to a local — don't fight the binder.
- New files use `#nullable disable` to match codebase convention (avoids CS86xx noise).
- PowerShell 5.1 `Get-Content` defaults to ANSI — file rewrites need explicit `-Encoding UTF8` / `[System.IO.File]::WriteAllLines` (no BOM).

## Runtime / Storage / Realm
- Dev build shares vanilla lazer storage `%AppData%\osu` (forced in `OsuGameBase.CreateStorage` when `OSU_DATA_PATH` is unset; autotest isolation still overrides).
- Logs redirect to `<repo>/logs/` by re-pointing `Logger.Storage` in `OsuGame.SetupLogging` (safe: `Logger.writeTo` re-reads static `Logger.Storage` each write). `PeersuLogsFolder`/`PeersuSongsFolder` locate the repo root by walking ≤8 levels up for the `PROGRESS.md` + `osu.Game` marker, with env overrides (`PEERSU_SONGS`).
- Process guard (`OsuProcessGuard`) kills foreign `osu!` processes (different exe path) at startup + every 1 s; skipped when `OSU_DATA_PATH`/`--osu-data-path` is set.
- Beatmap library = standard Realm-backed `BeatmapManager`; `Peersu Songs/` is the co-op-download archive store, imported through the standard pipeline (`ImportFromPeersuSongsFolder`, +2 s after load, dedupe by online set ID).
- Realm LINQ translator rejects BOTH `localArray.Contains(x)` AND relationship traversal (`s.RealmUser.OnlineID == x` → runtime `NotSupportedException`: "The left-hand side of the Equal operator must be a direct access to a persisted property") inside `Where` — never compile-time. For link traversal use the string-based `Filter("User.OnlineID == $0 && …", args)` query engine instead (supports `Link.Property` + `$n` args; see `ScoreInfoExtensions.GetAllLocalScoresForUser`, `BeatmapCarousel.GetBeatmapInfoGuidToTopRankMapping`; `ScoreInfo.RealmUser` maps to Realm name `User`). Also: don't read query rows outside the `RealmAccess.Run` scope — build results (primitives/detached data) inside it, like vanilla does.
- `BeatmapSetInfo.GetPathForFile(filename)` returns a path **relative to the hashed file store** (`<hash[0..1]>/<hash[0..2]>/<hash>`, per `IFileInfo.GetStoragePath` = `Hash.Remove(1)/Hash.Remove(2)/Hash`), NOT an absolute disk path — never pass it to `File.Exists`/`File.ReadAllBytes`. Resolve bytes through `beatmaps.GetWorkingBeatmap(beatmap).GetStream(storagePath)` (the store `WorkingBeatmapCache` uses for tracks/waveforms). `BeatmapManager.QueryBeatmap(...)` returns a **detached** copy (`.Detach()`), so it is safe to capture across threads.
