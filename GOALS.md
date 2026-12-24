[x] Implement Part 1 (Co-op Break Skipping Sync) for peersu!:

================================================================================
PART 1: CO-OP BREAK SKIPPING SYNC (MSG_BREAK_SKIP = 0x17)
================================================================================
1. Protocol & Trigger (CoopProtocol / CoopGameplaySync / Player):
   - Add a reliable break-skip packet (MSG_BREAK_SKIP = 0x17, SendType.NoNagle) containing (double targetSongTimeMs) so both players skip beatmap breaks in lockstep without audio/clock desync.
   - Host-Driven Skip (Default): When the host is in a skippable gameplay break (Player / BreakOverlay skip prompt active) and triggers break skip (via skip button click or GlobalAction.Skip), the host computes the exact target post-break timestamp (targetSongTimeMs) and immediately sends MSG_BREAK_SKIP before seeking its GameplayClock to targetSongTimeMs.
   - Client Skip Handling (IsCoopSessionActive && !IsHost):
     * Prevent the client from unilaterally seeking their local GameplayClock ahead during a break (ignore/hide the local skip trigger on the client so it never desyncs the local clock on its own).
     * On receiving MSG_BREAK_SKIP, immediately seek the client's GameplayClock to targetSongTimeMs (applying the active CoopSyncBias RTT / 2 offset if AimBias or TapBias is active so the relative clock offset remains preserved after the skip).

Verification:
- Ensure "dotnet build osu.Desktop" passes with 0 warnings and 0 errors, and update PROGRESS.md.

[ ] Implement Part 2 (Bidirectional Peer Menu Ghost Cursor) for peersu!:

================================================================================
PART 2: BIDIRECTIONAL PEER MENU GHOST CURSOR (MSG_MENU_CURSOR = 0x0E)
================================================================================
1. Protocol & Network Sync (CoopProtocol / CoopInputSync):
   - Add an unreliable screen-space menu cursor packet (MSG_MENU_CURSOR = 0x0E, 9 bytes exact: byte msgId, float normX, float normY) sent via SendType.NoDelay at ~60Hz whenever SteamP2PSession.IsCoopSessionActive is true and active unpaused gameplay is not running (plus a ~250ms keepalive when stationary so newly connected peers see it immediately).
   - Normalize coordinates to the local window's draw size (normX = clamp(pos.X / drawWidth, 0f, 1f), normY = clamp(pos.Y / drawHeight, 0f, 1f)) so different resolutions/aspect ratios align; reject NaN/Infinity or malformed payloads on receive.
   - Bidirectional: both host and client send and receive menu cursor updates regardless of current Aim/Tap role.
2. Ghost Cursor Visual & Interpolation (CoopMenuCursorOverlay):
   - Passive visual-only overlay (HandleMouseInput => false / ReceivePositionalInputAt returns false so it never blocks local clicks or hover states).
   - Model the visual on osu!lazer's native MenuCursor shape/trail aesthetic, styled with a bright green fill/tint and a bright yellow outline for instant visual clarity.
   - Smoothly interpolate (Interpolation.DampContinuously) between incoming normalized packets in Update() so movement stays fluid at high refresh rates.
3. Layering & Gameplay Visibility (OsuGame):
   - Mount CoopMenuCursorOverlay in OsuGame's screen/overlay container below the Settings / dimming overlay layer so opening Settings or modal overlays dims the ghost cursor naturally behind them.
   - Show whenever SteamP2PSession.IsCoopSessionActive is true AND (!CoopGameplaySync.IsActive OR gameplay is paused). Hide automatically during active unpaused gameplay so both players strictly use their normal loaded skin's gameplay cursor via CoopInputBridge.

Verification:
- Ensure "dotnet build osu.Desktop" passes with 0 warnings and 0 errors, and update PROGRESS.md.

[ ] Implement Part 3 (Top Toolbar "Transfer Host" Button) for peersu!:

================================================================================
PART 3: TOP TOOLBAR "TRANSFER HOST" BUTTON (MSG_HOST_TRANSFER = 0x0F)
================================================================================
1. Protocol & Session State (SteamP2PSession / CoopProtocol):
   - Add a reliable host-transfer packet (MSG_HOST_TRANSFER = 0x0F, 1 byte, SendType.NoNagle). Keep the underlying Steam relay socket/client connection alive -- only swap the logical co-op host role (IsHost bindable/property) so the session does not disconnect.
   - Add SteamP2PSession.TransferHost() (callable only when IsHost && IsCoopSessionActive && !CoopGameplaySync.IsActive): flips local IsHost = false, sends MSG_HOST_TRANSFER, and fires a HostChanged event/bindable update; on receive, the peer sets IsHost = true and fires HostChanged.
2. Toolbar Button (Toolbar):
   - Add a compact "Transfer Host" button right next to CoopRoleSwitch in the top toolbar, visible only when IsHost && IsCoopSessionActive && !CoopGameplaySync.IsActive.
   - Clicking it calls session.TransferHost().
3. Screen & Sync Handoff (OsuGame / CoopSongSelectSync):
   - When host transfers while on Song Select: the former host exits SoloSongSelect and pushes CoopSongSelectMirrorScreen (and stops streaming viewport/selection), while the new host exits CoopSongSelectMirrorScreen, pushes SoloSongSelect, and immediately pushes their local library manifest + current beatmap selection/viewport.
   - Ensure CoopSongSelectMirror overlay visibility and SoloSongSelect.OnStart host checks react cleanly to the updated IsHost state.

Verification:
- Ensure "dotnet build osu.Desktop" passes with 0 warnings and 0 errors, and update PROGRESS.md.

[ ] Implement Part 4 (Custom Friend, Mod & Peer Local Leaderboards) for peersu!:

================================================================================
PART 4: CUSTOM FRIEND, MOD & PEER LOCAL LEADERBOARDS
================================================================================
1. OAuth Scope & Friend List Caching (CoopOAuthClient / OsuWebApiClient):
   - Request friends.read alongside identify and public in the OAuth2 authorization URL (https://osu.ppy.sh/oauth/authorize).
   - Once authenticated, fetch GET https://osu.ppy.sh/api/v2/friends once per session and cache the returned friend User objects (id, username, avatar_url, is_supporter) in memory so subsequent beatmap selections do not re-query the friend list.
   - Always include the local signed-in user and any connected co-op peer's osu! UserID in the friend/lobby pool automatically.
2. Per-Beatmap Friend Score Fetching & Rate-Limit Protection:
   - When viewing Friend leaderboards on Song Select (BeatmapLeaderboard / LeaderboardManager), fetch scores for the active beatmap (beatmap.OnlineID) across the connected co-op peer + cached friends via GET https://osu.ppy.sh/api/v2/beatmaps/{beatmap}/scores/users/{user} (with optional ruleset query parameter).
   - Rate-limit safety: Cap initial automatic fetches per beatmap (e.g., connected peer + first 15-20 friends) with concurrency throttling and per-beatmap in-memory caching (Dictionary<int, List<ScoreInfo>>) so switching beatmaps or toggling filters never exceeds osu!'s 60 req/min limit; handle HTTP 429 responses gracefully with backoff.
3. Local Mod Filtering (BeatmapLeaderboard / SongSelect):
   - Enable local mod-filtered leaderboard views without requiring osu!supporter server endpoints:
     * Friend / Co-op Scope: Filter the cached friend + peer scores locally against the player's currently selected mods (SelectedMods.Value, matching exact mod acronyms/combinations) and re-sort by total score / PP in the UI with zero extra API calls.
     * Global Scope: When the user toggles mod filtering on the Global leaderboard, fetch GET https://osu.ppy.sh/api/v2/beatmaps/{beatmap}/scores and filter the returned top scores locally by matching mods in-memory.
4. Peer Local Scores Sync in Local Leaderboard Tab (MSG_PEER_LOCAL_SCORES = 0x10):
   - Add a reliable P2P packet (MSG_PEER_LOCAL_SCORES = 0x10, SendType.NoNagle) carrying the selected beatmap's MD5 hash (BeatmapInfo.MD5Hash) and a serialized list of the sender's local ScoreInfo entries for that beatmap (player display name / osu! UserID, total score, accuracy, max combo, rank/grade, hit statistics, mod acronyms, PP if available, and timestamp).
   - Whenever a beatmap is selected in Song Select (or a new local/co-op score is completed on that map) while SteamP2PSession.IsCoopSessionActive is true, query the local Realm score database for matching scores on that beatmap MD5 and send MSG_PEER_LOCAL_SCORES to the peer (caching per beatmap MD5 for the session).
   - In BeatmapLeaderboard / LeaderboardManager, when the Local leaderboard scope is active during a co-op session, merge the received peer local scores alongside the player's own Realm local scores (deduplicating identical co-op scores if both clients recorded the same play, tagging/attributing the peer's username clearly, and sorting by total score). Clear peer local scores cleanly on session disconnect.

Verification:
- Ensure "dotnet build osu.Desktop" passes with 0 warnings and 0 errors, and update PROGRESS.md.

[ ] Implement Part 5 (Client Input Lock on Song Select & Role Switch) for peersu!:

================================================================================
PART 5: CLIENT INPUT LOCK ON SONG SELECT & ROLE SWITCH
================================================================================
When SteamP2PSession.IsCoopSessionActive && !IsHost, keep the client's UI looking 100% identical to vanilla osu!lazer (no dimmed widgets, disabled styling, or extra UI banners) while silently ignoring any local attempt to manipulate the carousel, selection, filters, mods, role switch, or gameplay start:
1. Ignore Map Panel Hover & Click Selection (BeatmapCarousel / CarouselPanel / CoopSongSelectMirrorScreen):
   - When IsCoopSessionActive && !IsHost, early-return false / no-op on beatmap/set panel OnHover, OnHoverLost, and OnClick handlers so hovering over maps does not highlight/expand panels and clicking a map does not change Beatmap.Value or WorkingBeatmap.
2. Block All Carousel Manipulation (BeatmapCarousel / ScrollContainer):
   - Swallow OnScroll, OnDragStart, OnDrag, and keyboard carousel navigation (Up, Down, Left, Right, PageUp, PageDown, Home, End, and F2 / SelectRandom) on the client so only incoming host sync packets move or update the carousel viewport and active selection.
3. Prevent Local Map Start (SoloSongSelect / CoopSongSelectMirrorScreen / Footer Start Button):
   - Guard OnStart(), Enter / GlobalAction.Select, and the bottom-right osu! start logo button so pressing or clicking them does nothing on the client -- gameplay can only be initiated by the host's start packet.
4. Mod Select Overlay Openable Only (Non-Interactable Inside):
   - Allow the client to open and close ModSelectOverlay normally (F1 or clicking the footer Mods button) so they can inspect the active mods and mod descriptions/multipliers.
   - While IsCoopSessionActive && !IsHost, block all interactions inside ModSelectOverlay that alter SelectedMods.Value or mod settings -- ignore clicking mod icons/panels, clicking preset buttons, clicking "Deselect All", adjusting mod customization sliders/toggles, or pressing mod toggle hotkeys so SelectedMods.Value stays strictly controlled by the host.
5. Lock Search Box & All Filters:
   - Search Box (FilterControl / SearchTextBox): Prevent focus and ignore text input/clear actions on the Song Select search box when !IsHost.
   - Filters & Sorting: Ignore changes to sort criteria (SortMode), group mode, ruleset filter tabs, star-rating range sliders, and collection/converted-beatmap toggles on the client so the carousel's filtered item list stays 1:1 with the host's manifest.
6. Lock CoopRoleSwitch on Client:
   - When IsCoopSessionActive && !IsHost, make CoopRoleSwitch in the top toolbar non-interactable (ignore clicks/input on the client while keeping its visual appearance normal so only the host can switch Aim/Tap roles).
7. Keep Safe Areas Interactive:
   - Do NOT block clicks on the Beatmap Leaderboard tabs (Local, Friends, Global) or the remaining Top Toolbar buttons (such as opening/closing the co-op session overlay or settings) so the client can still browse leaderboards and inspect the lobby while waiting for the host.

Verification:
- Ensure "dotnet build osu.Desktop" passes with 0 warnings and 0 errors, and update PROGRESS.md.

[ ] Implement Part 6 (Sync Bias Modes, Diff-Only Hit Correction & Authoritative HUD Sync) for peersu!:

================================================================================
PART 6: SYNC BIAS MODES, DIFF-ONLY HIT CORRECTION & AUTHORITATIVE HUD SYNC
================================================================================
1. Sync Bias Setting (CoopSyncBias Enum & Co-op Overlay Control):
   - Add a 3-way sync mode setting (CoopSyncBias: AimBias [Default], TapBias, Balanced) in the co-op session settings UI, controlled by the host and synced reliably to the peer before gameplay starts.
2. Role-Authoritative Simulation & Half-Ping (RTT / 2) Clock Offset (CoopGameplaySync / CoopInputBridge):
   - Measure smoothed Steam P2P round-trip latency (RTT) between host and client.
   - AimBias (Default):
     * Authority: The Aimer (whether host or client) runs the authoritative gameplay simulation using their live local cursor and incoming tap packets.
     * Clock Offset: The Tapper starts their GameplayClock RTT / 2 milliseconds earlier than the Aimer so their tap packets travel over Steam and land on the Aimer's machine aligned with the Aimer's live beatmap time.
     * Tapper Local Hit Prediction: Keep the Tapper's visible gameplay cursor 100% driven by the Aimer's incoming aim packets (never move the visual cursor automatically), but run invisible Autopilot-style hit registration locally on the Tapper's key presses so hit circles pop and play crisp, zero-latency hitsounds immediately on beat.
   - TapBias:
     * Authority: The Tapper (whether host or client) runs the authoritative gameplay simulation using their live local taps and incoming aim packets.
     * Clock Offset: The Aimer starts their GameplayClock RTT / 2 milliseconds earlier than the Tapper so their aim packets travel over Steam and arrive on the Tapper's screen aligned with the Tapper's live beatmap time.
     * Aimer Local Hit Prediction: On the Aimer's client, run invisible Relax-style hit registration locally as the Aimer's cursor passes over active hit objects on beat so circles pop and play zero-latency hitsounds immediately while aiming.
   - Balanced (Raw):
     * Authority & Clock: 0ms clock offset (both clocks start simultaneously 1:1) with raw input forwarding and no predictive Relax/Autopilot hit overrides, intended for LAN or ultra-low-latency connections.
3. Diff-Only Post-Hit Correction & Deferred Miss Confirmation (MSG_JUDGMENT_SYNC = 0x12):
   - In AimBias and TapBias, whenever the authoritative player (Aimer in AimBias, Tapper in TapBias) judges a hit object, send a reliable/no-nagle per-object judgment packet (MSG_JUDGMENT_SYNC = 0x12, SendType.NoNagle) containing (int hitObjectIndex, byte authoritativeHitResult) to the non-authoritative player:
     * If predicted non-miss matches authoritative result: When the non-authoritative player's local prediction already registered a hit (e.g., 100 or 300) and MSG_JUDGMENT_SYNC returns the exact same HitResult, do NOTHING (no duplicate hitsound, no redundant popup, no visual hitch).
     * If predicted non-miss differs from authoritative result: Only when authoritativeHitResult != predictedHitResult (for example, local prediction registered a 100 on a late tap in AimBias, or grazed a circle in TapBias, but the authoritative player resolved it as a Miss or different judgment), immediately replace the displayed judgment visual with the authoritative HitResult and play the corresponding feedback sound (e.g., combobreak/miss sound if downgraded to Miss).
     * Defer local Miss display until authoritative confirmation: If the non-authoritative player's local prediction detects a Miss (or object timeout without a local hit), suppress playing the local miss/combobreak sound and suppress showing the miss judgment visual until MSG_JUDGMENT_SYNC arrives for that hitObjectIndex (with a safe fallback timeout of ~RTT + 100ms in case of packet loss), then display and play sound for whatever authoritativeHitResult actually occurred.
4. Authoritative HUD & Results Screen Sync (MSG_HUD_SYNC = 0x11):
   - Add an unreliable HUD sync packet (MSG_HUD_SYNC = 0x11, SendType.NoDelay) sent at ~30Hz (and immediately on judgment/fail state changes) by whichever player holds hit authority for the active mode (Aimer in AimBias, Tapper in TapBias, Host in Balanced).
   - Payload carries long totalScore, double accuracy, int combo, int maxCombo, double health, int count300, int count100, int count50, int countMiss, and bool hasFailed.
   - On the non-authoritative player's client, lock the gameplay HUD (ScoreCounter, AccuracyDisplay, ComboCounter, HealthDisplay, and judgment/hit counters) to mirror incoming MSG_HUD_SYNC values, and apply the authoritative stats/grade onto the end-of-map Results Screen (ScoreInfo) so both players always see identical scores, combos, HP, and rankings.

Verification:
- Ensure "dotnet build osu.Desktop" passes with 0 warnings and 0 errors, and update PROGRESS.md.

[ ] Implement Part 7 (Remote Beatmap Metadata, Lazy Viewport Backgrounds & 100ms-Debounced PreviewTime Audio Streaming) for peersu!:

================================================================================
PART 7: REMOTE BEATMAP METADATA, LAZY BACKGROUNDS & 100MS PREVIEW AUDIO
================================================================================
1. Full Beatmap Metadata in Sliding-Window Manifest (CoopSongSelectSync / CoopProtocol):
   - Keep the existing sliding-window manifest architecture (~1,000 maps around the host's selection, keeping ~500 in memory on the client for fast scrolling) and attach lightweight metadata to each entry (no image or audio bytes in the manifest):
     * Set fields: OnlineSetID, Artist, ArtistUnicode, Title, TitleUnicode, Creator (mapper username), RankedStatus (BeatmapOnlineStatus), HasLocalBackground (bool), and HasLocalAudio (bool).
     * Difficulty fields: OnlineBeatmapID, MD5Hash, DifficultyName, RulesetID, StarRating (double), CircleSize (float), ApproachRate (float), OverallDifficulty (float), DrainRate (float), BPM (double), LengthMs (double), MaxCombo (int), and PreviewTime (int).
   - Populate all of the above fields onto the synthetic BeatmapSetInfo, BeatmapMetadata, BeatmapDifficulty, and BeatmapInfo objects inside the ~500-map in-memory cache so carousel panels, star rating badges, difficulty breakdown bars, BPM/length pills, and ranked status icons render identically to locally installed maps during fast scrolling.
2. Strictly Visible-Viewport Backgrounds (Never Bulk-Fetch the 500-Map Window):
   - Do NOT fetch backgrounds for all ~500 cached maps in memory -- only trigger cover/background loads for the currently selected beatmap set and the ~6-10 sets actually visible on screen in the carousel viewport, debounced (~150ms) so fast scrolling stays completely smooth. Store loaded textures in a bounded in-memory LRU texture cache (max 32 textures).
   - For visible/selected sets with OnlineSetID > 0, first attempt loading the cover texture asynchronously from osu!'s public asset CDN (https://assets.ppy.sh/beatmaps/{OnlineSetID}/covers/raw.jpg with fallback to cover@2x.jpg / cover.jpg or the configured mirror URL).
   - If OnlineSetID <= 0 (unsubmitted/custom map) or the HTTP request returns 404 (while HasLocalBackground == true), send MSG_BEATMAP_THUMB_REQ = 0x13 (SendType.NoNagle) with MD5Hash to the host. On receiving MSG_BEATMAP_THUMB_REQ, the host reads the background image from its local files/ store, downscales/encodes it into a compact JPEG (max width ~640px, quality ~75, ~25-60 KB), caches it in memory, and sends it back via MSG_BEATMAP_THUMB_DATA = 0x14 (SendType.Reliable).
   - Supply the resolved texture to both BeatmapBackgroundSprite and the visible carousel panel wedges via RemoteCoopWorkingBeatmap.GetBackground().
3. Vanilla-Style PreviewTime Audio Clip Streaming for Selected Map Only (MSG_BEATMAP_AUDIO_REQ = 0x15 / MSG_BEATMAP_AUDIO_DATA = 0x16):
   - Only request preview audio when the host settles on a currently selected non-downloaded beatmap set for 100ms (canceling any in-flight transfer immediately if the host moves to a different map).
   - Send MSG_BEATMAP_AUDIO_REQ = 0x15 (SendType.NoNagle) with the selected beatmap's MD5Hash and PreviewTime.
   - On receiving MSG_BEATMAP_AUDIO_REQ, the host reads the beatmap's audio file from its local files/ store and extracts/slices a lightweight ~15-20 second preview clip starting at PreviewTime (falling back to sending the full audio file only if it's already small, e.g., <=1.5 MB). Split the clip bytes into <=64 KB chunks and send them via MSG_BEATMAP_AUDIO_DATA = 0x16 (SendType.Reliable) with (string md5Hash, int previewTimeMs, ushort chunkIndex, ushort totalChunks, byte[] chunkData), pacing 2-4 chunks per tick and aborting immediately if a newer MSG_BEATMAP_AUDIO_REQ arrives.
   - Reassemble the preview clip in memory (caching the last ~8 received preview tracks in a separate audio LRU cache), wrap it in an osu.Framework TrackBass stream, and pass it to MusicController via RemoteCoopWorkingBeatmap.GetTrack() so it plays and loops from PreviewTime just like vanilla osu!lazer song select previews.

Final Verification & Packaging:
- Ensure "dotnet build osu.Desktop" passes with 0 warnings and 0 errors, test running "package-release.ps1" to verify the clean dist\peersu!\ layout (peersu!.exe, logs/, bin/), and update PROGRESS.md.
