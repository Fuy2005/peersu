// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Sample;
using osu.Framework.Bindables;
using osu.Framework.Extensions.LocalisationExtensions;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Extensions;
using osu.Framework.Localisation;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Graphics.Carousel;
using osu.Game.Graphics.UserInterface;
using osu.Game.Localisation;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.Steam;
using osu.Game.Overlays;
using osu.Game.Overlays.Notifications;
using osu.Game.Rulesets.Mods;
using osu.Game.Scoring;
using osu.Game.Screens.Edit;
using osu.Game.Screens.Play;
using osu.Game.Users;
using osu.Game.Utils;
using Realms;
using WebCommonStrings = osu.Game.Resources.Localisation.Web.CommonStrings;

namespace osu.Game.Screens.Select
{
    public partial class SoloSongSelect : SongSelect
    {
        protected override UserActivity InitialActivity => new UserActivity.ChoosingBeatmap();

        private PlayerLoader? playerLoader;
        private IReadOnlyList<Mod>? modsAtGameplayStart;

        [Resolved]
        private BeatmapSetOverlay? beatmapOverlay { get; set; }

        [Resolved]
        private BeatmapManager beatmaps { get; set; } = null!;

        [Resolved]
        private IAPIProvider api { get; set; } = null!;

        [Resolved]
        private INotificationOverlay? notifications { get; set; }

        [Resolved]
        private IDialogOverlay? dialogOverlay { get; set; }

        [Resolved(canBeNull: true)]
        private CoopGameplaySync? peersuGameplaySync { get; set; }

        [Resolved]
        private PeersuBeatmapDownloader peersuBeatmapDownloader { get; set; } = null!;

        [Resolved]
        private OsuGame? game { get; set; }

        private Sample? sampleConfirmSelection { get; set; }

        [BackgroundDependencyLoader]
        private void load(AudioManager audio)
        {
            sampleConfirmSelection = audio.Samples.Get(@"SongSelect/confirm-selection");

            AddInternal(new SongSelectTouchInputDetector());
        }

        public override IEnumerable<OsuMenuItem> GetForwardActions(BeatmapInfo beatmap)
        {
            yield return new OsuMenuItem(ButtonSystemStrings.Play.ToSentence(), MenuItemType.Highlighted, () => SelectAndRun(beatmap, OnStart)) { Icon = FontAwesome.Solid.Check };
            yield return new OsuMenuItem(ButtonSystemStrings.Edit.ToSentence(), MenuItemType.Standard, () => Edit(beatmap)) { Icon = FontAwesome.Solid.PencilAlt };

            yield return new OsuMenuItemSpacer();

            if (beatmap.OnlineID > 0)
            {
                yield return new OsuMenuItem(LocalisableString.Interpolate($@"{CommonStrings.Details}..."), MenuItemType.Standard, () => beatmapOverlay?.FetchAndShowBeatmap(beatmap.OnlineID));

                if (beatmap.GetOnlineURL(api, Ruleset.Value) is string url)
                    yield return new OsuMenuItem(CommonStrings.CopyLink, MenuItemType.Standard, () => game?.CopyToClipboard(url));

                yield return new OsuMenuItemSpacer();
            }

            foreach (var i in CreateCollectionMenuActions(beatmap))
                yield return i;

            if (beatmap.LastPlayed == null)
                yield return new OsuMenuItem(SongSelectStrings.MarkAsPlayed, MenuItemType.Standard, () => beatmaps.MarkPlayed(beatmap)) { Icon = FontAwesome.Solid.TimesCircle };
            else
                yield return new OsuMenuItem(SongSelectStrings.RemoveFromPlayed, MenuItemType.Standard, () => beatmaps.MarkNotPlayed(beatmap)) { Icon = FontAwesome.Solid.TimesCircle };

            yield return new OsuMenuItem(SongSelectStrings.ClearAllLocalScores, MenuItemType.Destructive, () => dialogOverlay?.Push(new BeatmapClearScoresDialog(beatmap)))
            {
                Icon = FontAwesome.Solid.Eraser
            };

            if (beatmaps.CanHide(beatmap))
                yield return new OsuMenuItem(WebCommonStrings.ButtonsHide.ToSentence(), MenuItemType.Standard, () => beatmaps.Hide(beatmap));
        }

        protected override void OnStart()
        {
            // Peersu!: client input lock (GOALS.md Part 4) — local start attempts are swallowed while
            // mirroring a host. Host-driven starts (host start packet, auto-start on entering,
            // post-import resolution) set `peersuStartBypassInputLock` for the duration of their call.
            if (peersuSession?.IsClientInputLocked == true && !peersuStartBypassInputLock)
            {
                Logger.Log("Peersu!: local start ignored while mirroring the peer's song selection.", level: LogLevel.Verbose);
                return;
            }

            if (playerLoader != null) return;

            // Peersu! (GOALS.md Part 2): in a Free-mode co-op session a local play attempt first asks the
            // peer to join the selected map and defers the actual start until they accept (OsuGame calls
            // StartPeersuRequestedRound on MapRequestAccepted). Peer-driven starts (bypass flag) and any
            // Mirrored session fall through to the normal start below.
            if (peersuSession?.IsCoopSessionActive == true
                && peersuSession.LocalSongSelectMode.Value == CoopSongSelectMode.Free
                && peersuSession.PeerSongSelectMode.Value == CoopSongSelectMode.Free
                && !peersuStartBypassInputLock)
            {
                if (!sendPeersuMapRequest())
                    Logger.Log(@"Peersu!: map request refused because another request is already pending.", level: LogLevel.Verbose);

                return;
            }

            // Peersu!: the host selected a map this client does not own — it is only mirrored online
            // (preview audio + cover). Gameplay cannot run against the empty preview beatmap, so first
            // re-check the local library (the map may have been installed/imported since the preview was
            // created); if it is still absent, acquire the real .osz via the mirror chain now and let the
            // client join once the import completes (see acquirePeersuOnlineBeatmap / resolvePeersuPendingStart).
            if (Beatmap.Value is OnlineWorkingBeatmap or RemoteCoopWorkingBeatmap)
            {
                if (!tryResolvePeersuLocallyOwnedBeatmap())
                {
                    acquirePeersuOnlineBeatmap();
                    return;
                }
            }

            // Peersu!: flush any debounced selection push first so the client's synced beatmap matches
            // this map before the start announcement arrives (guards make this a no-op for the client).
            game?.flushPeersuSelectionPush();

            // Peersu!: the host announces the round so the client begins the same map; both players
            // then hold their clocks until the ready handshake completes (see Player.StartGameplay).
            peersuGameplaySync?.BroadcastGameplayStart(Beatmap.Value.BeatmapInfo.OnlineID, Beatmap.Value.BeatmapInfo.MD5Hash);

            modsAtGameplayStart = Mods.Value.Select(m => m.DeepClone()).ToArray();

            // Ctrl+Enter should start map with autoplay enabled.
            if (GetContainingInputManager()?.CurrentState?.Keyboard.ControlPressed == true)
            {
                var autoInstance = getAutoplayMod();

                if (autoInstance == null)
                {
                    notifications?.Post(new SimpleNotification
                    {
                        Text = NotificationsStrings.NoAutoplayMod
                    });
                    return;
                }

                var mods = Mods.Value.Append(autoInstance).ToArray();

                if (!ModUtils.CheckCompatibleSet(mods, out var invalid))
                    mods = mods.Except(invalid).Append(autoInstance).ToArray();

                Mods.Value = mods;
            }

            sampleConfirmSelection?.Play();

            this.Push(playerLoader = new PlayerLoader(createPlayer));

            Player createPlayer()
            {
                Player player;

                var replayGeneratingMod = Mods.Value.OfType<ICreateReplayData>().FirstOrDefault();

                if (replayGeneratingMod != null)
                {
                    player = new ReplayPlayer(replayGeneratingMod.CreateScoreFromReplayData);
                }
                else
                {
                    player = new SoloPlayer();
                }

                return player;
            }
        }

        /// <summary>
        /// Peersu!: before falling back to the mirror-chain download for the host-selected remote-preview
        /// beatmap, re-check the local library by the host's exact beatmap md5 and online beatmap id —
        /// the client may already own the map (installed or imported since the preview was created). On
        /// success swaps the active beatmap to the local working beatmap so gameplay starts
        /// normally without a re-download. Returns false when the map is still absent.
        /// </summary>
        private bool tryResolvePeersuLocallyOwnedBeatmap()
        {
            var previewInfo = Beatmap.Value.BeatmapInfo;

            var localBeatmap = !string.IsNullOrEmpty(previewInfo.MD5Hash)
                ? beatmaps.QueryBeatmap(b => b.MD5Hash == previewInfo.MD5Hash)
                : null;

            localBeatmap ??= previewInfo.OnlineID > 0
                ? beatmaps.QueryBeatmap(b => b.OnlineID == previewInfo.OnlineID)
                : null;

            if (localBeatmap == null)
                return false;

            Logger.Log($"Peersu! host-selected map \"{localBeatmap.DifficultyName}\" (md5 {localBeatmap.MD5Hash}) is owned locally — starting without a download.");

            // refetch so the local copy is loaded rather than a stale preview-era cache entry.
            Beatmap.Value = beatmaps.GetWorkingBeatmap(localBeatmap, refetch: true);
            return true;
        }

        /// <summary>
        /// Peersu!: acquire the real .osz for an online-preview beatmap the host selected but this
        /// client does not own. The download pipeline only needs the online set id; the standard
        /// mirror-chain download + import runs from here. The
        /// host's exact target is remembered so the freshly imported set can be resolved back to the
        /// right difficulty before gameplay starts (see <see cref="resolvePeersuPendingStart"/>).
        /// </summary>
        private void acquirePeersuOnlineBeatmap()
        {
            var beatmapInfo = Beatmap.Value.BeatmapInfo;
            var setInfo = beatmapInfo.BeatmapSet;

            if (setInfo == null || setInfo.OnlineID <= 0)
            {
                // Peersu!: the host picked a locally created map (no online set id) — there is no
                // mirror-chain source to download from, so this round can't be played here. Abort it
                // so the session doesn't stay stuck in "gameplay active" (the host releases its own
                // hold via the ready-timeout fallback).
                Logger.Log($"Peersu! host started map \"{beatmapInfo.Metadata?.Title}\" which has no online set id — nothing to download; aborting the round.", level: LogLevel.Verbose);

                peersuGameplaySync?.AbortRound();
                return;
            }

            // remember the host's exact target so the freshly imported set can be resolved back to the
            // right difficulty; prefer the md5 passed with the start packet, then the live song-select
            // selection state (Mirrored flow), then the current beatmap's own md5 (Free-mode flow — the
            // adopted request preview carries the requester's exact md5 and there is no selection sync).
            peersuPendingStartSetOnlineId = setInfo.OnlineID;

            if (string.IsNullOrEmpty(peersuPendingStartMD5Hash))
                peersuPendingStartMD5Hash = peersuSongSelectSync?.State?.Value?.BeatmapMD5Hash;

            if (string.IsNullOrEmpty(peersuPendingStartMD5Hash))
                peersuPendingStartMD5Hash = beatmapInfo.MD5Hash;

            // watch for the import to complete so gameplay can be (re)started against the real map.
            armPeersuPendingStartResolution();

            peersuBeatmapDownloader.Download(new APIBeatmapSet
            {
                OnlineID = setInfo.OnlineID,
                Title = beatmapInfo.Metadata?.Title ?? string.Empty,
                Artist = beatmapInfo.Metadata?.Artist ?? string.Empty,
            }, showNotifications: true);

        }

        private void armPeersuPendingStartResolution()
        {
            if (peersuPendingStartResolutionArmed)
                return;

            peersuPendingStartResolutionArmed = true;
            peersuBeatmapDownloader.ImportCompleted += onPeersuBeatmapImportCompleted;
        }

        private void disarmPeersuPendingStartResolution()
        {
            if (!peersuPendingStartResolutionArmed)
                return;

            peersuPendingStartResolutionArmed = false;
            peersuBeatmapDownloader.ImportCompleted -= onPeersuBeatmapImportCompleted;
        }

        /// <summary>
        /// Peersu! (Run 5 Part 2): the host cancelled the round (exited PlayerLoader) while this client
        /// was still downloading or importing the .osz. The in-flight download is never interrupted — the
        /// map still installs — but the pending auto-launch is cleared so the completed import does not
        /// push PlayerLoader / start solo gameplay. The client simply stays on song select.
        /// </summary>
        private void onPeersuLoadCancelReceived()
        {
            if (!peersuPendingStartResolutionArmed)
                return;

            Logger.Log($"Peersu! host cancelled the round while set {peersuPendingStartSetOnlineId} was still downloading/importing — clearing the pending auto-launch; the download will finish but gameplay will not start.");

            disarmPeersuPendingStartResolution();
            peersuPendingStartSetOnlineId = 0;
            peersuPendingStartMD5Hash = null;
            peersuPendingStartOnlineBeatmapId = 0;
            peersuPendingStartResolveRetries = 0;
        }

        /// <summary>
        /// Peersu!: import-completion callback (raised on the import worker thread). Ignores sets other
        /// than the pending one, then marshals the resolution onto the update thread.
        /// </summary>
        private void onPeersuBeatmapImportCompleted(IBeatmapSetInfo importedSet)
        {
            if (importedSet?.OnlineID != peersuPendingStartSetOnlineId)
                return;

            // one-shot: stop watching so later imports of other sets don't re-trigger this.
            disarmPeersuPendingStartResolution();

            Schedule(() => resolvePeersuPendingStart());
        }

        /// <summary>
        /// Peersu!: resolve the freshly imported set back to the host's exact difficulty and (re)enter
        /// gameplay so the ready handshake can complete. Runs on the update thread.
        /// </summary>
        private void resolvePeersuPendingStart()
        {
            if (!IsAlive)
                return;

            int setOnlineId = peersuPendingStartSetOnlineId;
            string? targetMD5Hash = peersuPendingStartMD5Hash;
            int targetOnlineBeatmapId = peersuPendingStartOnlineBeatmapId;

            var liveSet = beatmaps.QueryBeatmapSet(s => s.OnlineID == setOnlineId && !s.DeletePending);

            if (liveSet == null)
            {
                // Part 4 (Run 2): Realm can index the imported set a frame or two after ImportCompleted
                // fires, so retry the query a few times before giving up on the round.
                if (peersuPendingStartResolveRetries < 3)
                {
                    peersuPendingStartResolveRetries++;
                    Logger.Log($"Peersu! pending start set {setOnlineId} was not queryable yet — retry {peersuPendingStartResolveRetries}/3 in 150 ms.", level: LogLevel.Verbose);
                    Scheduler.AddDelayed(resolvePeersuPendingStart, 150);
                    return;
                }

                peersuPendingStartResolveRetries = 0;

                // the import didn't land (or failed); nothing to resolve — the client keeps the preview.
                Logger.Log($"Peersu! pending start set {setOnlineId} was not queryable after import — aborting the round.", level: LogLevel.Verbose);
                peersuGameplaySync?.AbortRound();
                return;
            }

            peersuPendingStartResolveRetries = 0;

            // clear the pending target so a re-entrant resolution doesn't redo the work.
            peersuPendingStartSetOnlineId = 0;
            peersuPendingStartMD5Hash = null;
            peersuPendingStartOnlineBeatmapId = 0;

            var detachedSet = liveSet.PerformRead(s => s.Detach());

            // prefer the host's exact beatmap (md5), then the online beatmap id, then fall back to the
            // first difficulty so the client still enters gameplay even if the target is missing.
            var beatmap = detachedSet?.Beatmaps.FirstOrDefault(b => b.MD5Hash == targetMD5Hash)
                          ?? detachedSet?.Beatmaps.FirstOrDefault(b => b.OnlineID == targetOnlineBeatmapId)
                          ?? detachedSet?.Beatmaps.FirstOrDefault();

            if (beatmap == null)
            {
                // set imported but the target difficulty is missing — the round can't start here.
                Logger.Log($"Peersu! pending start target was not found in the imported set — aborting the round.", level: LogLevel.Verbose);
                peersuGameplaySync?.AbortRound();
                return;
            }

            // refetch so the just-imported copy is loaded rather than a stale preview-era cache entry.
            Beatmap.Value = beatmaps.GetWorkingBeatmap(beatmap, refetch: true);

            Logger.Log($"Peersu! resolved pending start to \"{beatmap.DifficultyName}\" (md5 {beatmap.MD5Hash}) after import.", level: LogLevel.Verbose);

            // only push gameplay if this screen is still current (the user may have navigated away).
            if (!this.IsCurrentScreen())
            {
                // left song select before the Player started — don't leave the round stuck as active.
                peersuGameplaySync?.AbortRound();
                return;
            }

            // Peersu!: host-driven start (post-import) — bypass the client input lock for this OnStart() call only.
            peersuStartBypassInputLock = true;
            try
            {
                OnStart();
            }
            finally
            {
                peersuStartBypassInputLock = false;
            }
        }

        protected override void Dispose(bool isDisposing)
        {
            // stop watching for the pending import if the screen goes away mid-download.
            bool wasAwaitingImport = peersuPendingStartResolutionArmed;
            disarmPeersuPendingStartResolution();

            // Peersu!: the screen went away before the Player started — don't leave the co-op round
            // stuck as active (the host releases its own hold via the ready-timeout fallback).
            if (isDisposing && wasAwaitingImport)
                peersuGameplaySync?.AbortRound();

            base.Dispose(isDisposing);
        }

        /// <summary>
        /// Peersu! client-side entry point: starts the globally-synced beatmap. Invoked from OsuGame
        /// when the host broadcasts a gameplay start while this screen is already the current one.
        /// </summary>
        /// <param name="beatmapOnlineId">online id of the host's chosen beatmap (fallback for the post-import resolution).</param>
        /// <param name="beatmapHash">md5 hash of the host's chosen beatmap (primary key for the post-import resolution).</param>
        public void StartCoopGameplay(int beatmapOnlineId = 0, string? beatmapHash = null)
        {
            peersuAutoStarted = true;

            // remember the host's start target so the freshly imported set can be resolved back to the
            // right difficulty after the download completes (see resolvePeersuPendingStart).
            peersuPendingStartOnlineBeatmapId = beatmapOnlineId;
            peersuPendingStartMD5Hash = beatmapHash;

            // Peersu!: host-driven start — bypass the client input lock for this OnStart() call only.
            peersuStartBypassInputLock = true;
            try
            {
                OnStart();
            }
            finally
            {
                peersuStartBypassInputLock = false;
            }
        }

        private bool peersuAutoStarted;

        private CoopMapRequestInfo? peersuPendingOutgoingRequest;

        /// <summary>
        /// Peersu! (GOALS.md Part 2): the peer accepted our Free-mode map request — this side now owns the
        /// round. Re-runs the deferred local start: it flushes the selection, announces the round (the
        /// session's map-request start authority grants the broadcast even to a non-host requester) and
        /// enters gameplay exactly as a normal local start would.
        /// </summary>
        public void StartPeersuRequestedRound()
        {
            var requested = peersuPendingOutgoingRequest;
            peersuPendingOutgoingRequest = null;

            if (requested != null)
            {
                BeatmapInfo? target = !string.IsNullOrEmpty(requested.BeatmapMD5Hash)
                    ? beatmaps.QueryBeatmap(b => b.MD5Hash == requested.BeatmapMD5Hash)
                    : null;

                if (target == null && requested.BeatmapId > 0)
                    target = beatmaps.QueryBeatmap(b => b.OnlineID == requested.BeatmapId);

                if (target != null && Beatmap.Value?.BeatmapInfo.MD5Hash != target.MD5Hash)
                    Beatmap.Value = beatmaps.GetWorkingBeatmap(target, refetch: true);

                ApplyPeersuRequestedMods(requested);
            }

            peersuStartBypassInputLock = true;

            try
            {
                OnStart();
            }
            finally
            {
                peersuStartBypassInputLock = false;
            }
        }

        /// <summary>
        /// Peersu! (GOALS.md Part 2): adopts the requester's mod selection after accepting their Free-mode
        /// map request. The recipient's personal selection is backed up first and restored on gameplay
        /// exit (see <see cref="revertMods"/>); unknown acronyms are skipped and incompatible combinations
        /// are trimmed so gameplay never starts with a set the ruleset would reject.
        /// Peersu! (GOALS.md Part 4): when the request carries Difficulty Adjust parameters, the adopted
        /// DA mod gets the requester's exact CS / OD / HP / ExtendedLimits. AR is never adopted — the
        /// recipient keeps their own local approach rate.
        /// </summary>
        public void ApplyPeersuRequestedMods(CoopMapRequestInfo info)
        {
            peersuPersonalModsBackup ??= Mods.Value.ToArray();

            var ruleset = Ruleset.Value.CreateInstance();
            var mods = new List<Mod>();

            foreach (var acronym in info.ModTypes ?? new List<string>())
            {
                var mod = ruleset.CreateModFromAcronym(acronym);

                if (mod == null)
                    continue;

                var candidate = mods.Append(mod).ToArray();

                if (!ModUtils.CheckCompatibleSet(candidate, out var incompatible))
                    candidate = candidate.Except(incompatible).ToArray();

                mods = candidate.ToList();
            }

            // GOALS.md Part 4: apply the requester's DA parameters to the adopted DA mod (if any).
            if (info.DaActive)
            {
                var da = mods.OfType<ModDifficultyAdjust>().FirstOrDefault();

                if (da != null)
                {
                    // Extended limits first — they widen the bindables' ranges, so values applied
                    // afterwards are not clamped back.
                    da.ExtendedLimits.Value = info.DaExtendedLimits;

                    if (info.DaCircleSize != null && da.CircleSize != null)
                        da.CircleSize.Value = info.DaCircleSize.Value;

                    if (info.DaOverallDifficulty != null)
                        da.OverallDifficulty.Value = info.DaOverallDifficulty.Value;

                    if (info.DaDrainRate != null)
                        da.DrainRate.Value = info.DaDrainRate.Value;
                }
            }

            Mods.Value = mods;
        }

        // Peersu! (GOALS.md Part 2): builds the Free-mode map request from the current selection + mods and
        // sends it to the peer. Returns false when the request could not go out (no selection, not
        // connected, or the single-active-request lock refused it) so the caller can tell the player
        // instead of swallowing the start attempt silently.
        private bool sendPeersuMapRequest()
        {
            var beatmap = Beatmap.Value?.BeatmapInfo;

            if (beatmap == null)
                return false;

            // GOALS.md Part 4: carry the requester's Difficulty Adjust parameters (CS/OD/HP/ExtendedLimits)
            // so the recipient adopts the exact same values on accept. AR is intentionally left out —
            // it stays client-local.
            var da = Mods.Value.OfType<ModDifficultyAdjust>().FirstOrDefault();
            double adjustedStars = game?.getPeersuAdjustedStarRating(beatmap) ?? -1;

            var request = new CoopMapRequestInfo
            {
                BeatmapId = beatmap.OnlineID,
                SetOrderId = beatmap.BeatmapSet?.OnlineID ?? 0,
                DurationMs = (long)beatmap.Length,
                StarRating = (float)(adjustedStars >= 0 ? adjustedStars : beatmap.StarRating),
                ModTypes = Mods.Value.Select(m => m.Acronym).ToList(),
                Title = beatmap.Metadata?.Title ?? string.Empty,
                Artist = beatmap.Metadata?.Artist ?? string.Empty,
                DifficultyName = beatmap.DifficultyName ?? string.Empty,
                MapperName = beatmap.Metadata?.Author?.Username ?? string.Empty,
                // Bugfix (free-mode desync): carry the exact difficulty md5 so the recipient can resolve
                // this map against their local library on accept — online ids alone can't identify
                // locally-created maps at all.
                BeatmapMD5Hash = beatmap.MD5Hash ?? string.Empty,
                PreviewTimeMs = Math.Max(0, (int)(beatmap.Metadata?.PreviewTime ?? 0)),
                DaActive = da != null,
                DaCircleSize = da?.CircleSize?.Value,
                DaOverallDifficulty = da?.OverallDifficulty?.Value,
                DaDrainRate = da?.DrainRate?.Value,
                DaExtendedLimits = da?.ExtendedLimits.Value ?? false,
            };

            if (!peersuSession.SendMapRequest(request))
                return false;

            peersuPendingOutgoingRequest = request;
            return true;
        }

        // Peersu! (GOALS.md Part 2): the recipient's personal mod selection, backed up when the requester's
        // mods are adopted on Accept and restored by revertMods() when gameplay ends.
        private Mod[]? peersuPersonalModsBackup;
        // Peersu!: client input lock (GOALS.md Part 4) bypass. Set only around OnStart() calls that are
        // driven by the host (host start packet, auto-start on entering, post-import resolution) so those
        // pass through the OnStart() guard above; local start attempts leave it false and are swallowed.
        private bool peersuStartBypassInputLock;

        // Peersu!: pending co-op start target. When the host starts a map this client doesn't own, the
        // .osz is downloaded + imported in the background; these fields remember the host's exact target
        // (set online id + beatmap md5, with the online beatmap id as a fallback) so the freshly imported
        // set can be resolved back to the right difficulty before gameplay starts (see
        // resolvePeersuPendingStart). Cleared once resolved or when the screen is disposed.
        private int peersuPendingStartSetOnlineId;
        private string? peersuPendingStartMD5Hash;
        private int peersuPendingStartOnlineBeatmapId;

        // Part 4 (Run 2): import-completion retry counter — Realm may index the imported set slightly
        // after ImportCompleted fires, so resolvePeersuPendingStart re-queries up to 3 times (150 ms
        // apart) before aborting the round.
        private int peersuPendingStartResolveRetries;
        private bool peersuPendingStartResolutionArmed;

        public override void OnEntering(ScreenTransitionEvent e)
        {
            base.OnEntering(e);

            // Peersu!: if the host started a round while this screen was not current (e.g. the client
            // was still on the main menu), auto-start the globally-synced beatmap once, here.
            if (!peersuAutoStarted && peersuGameplaySync?.IsActive == true)
            {
                peersuAutoStarted = true;

                // Peersu!: host-driven auto-start — bypass the client input lock for this OnStart() call only.
                peersuStartBypassInputLock = true;
                try
                {
                    OnStart();
                }
                finally
                {
                    peersuStartBypassInputLock = false;
                }
            }

            startPeersuViewportStreaming();

            // Peersu!: when mirroring a connected host, drive the carousel from the host's streamed
            // viewport snapshots instead of the local beatmap database.
            if (PeersuIsCoopClient)
            {
                startPeersuClientMirror();

                // Peersu!: immediately re-apply the latest cached host selection (background, metadata
                // and preview audio) so the mirror never sits on a stale global beatmap — e.g. a main
                // menu fallback track — while waiting for the host's next selection push.
                game?.reapplyLatestPeersuSelection();

                // Peersu! (Run 4 Part 1): explicitly re-arm carousel scroll tracking on entry too, in
                // case a drive survived from a previous mirror session.
                reenablePeersuCarouselScrollTracking();
            }

            // Peersu! (GOALS.md Part 4): the session can also reach Connected *after* this screen was
            // entered (the client was already sitting on song select when the relay handshake finished)
            // — route a connected non-host into mirror mode the same way.
            if (peersuSession != null)
            {
                peersuSession.State.ValueChanged += onPeersuSessionStateChanged;

                // bugfix: flipping the song-select mode (locally via the pill, or by the peer's 0x1C
                // message) used to leave the carousel in its old drive state — it only re-evaluated on
                // session-state changes. Refresh the carousel role on either side's mode change too.
                peersuSession.LocalSongSelectMode.ValueChanged += onPeersuSongSelectModeChanged;
                peersuSession.PeerSongSelectMode.ValueChanged += onPeersuSongSelectModeChanged;
            }

            // Peersu! (Run 5 Part 2): if the host cancels the round while this client is still
            // downloading/importing the .osz, clear the pending auto-launch so the completed import
            // does not push gameplay (the download itself is left to finish).
            if (peersuGameplaySync != null)
                peersuGameplaySync.LoadCancelReceived += onPeersuLoadCancelReceived;
        }

        public void Edit(BeatmapInfo beatmap)
        {
            if (!this.IsCurrentScreen())
                return;

            SelectAndRun(beatmap, () => this.Push(new EditorLoader()));
        }

        public override void OnResuming(ScreenTransitionEvent e)
        {
            base.OnResuming(e);
            revertMods();

            // Peersu!: returning from gameplay (or any other screen) while mirroring — re-sync the
            // global beatmap to the host's latest cached selection instead of keeping the map just played.
            if (PeersuIsCoopClient)
            {
                game?.reapplyLatestPeersuSelection();

                // Peersu! (Run 4 Part 1): make sure the mirrored carousel is never left stuck in a
                // paused/suppressed scroll state — re-arm scroll tracking and re-apply the latest host
                // viewport (fresh scroll pin + content height).
                reenablePeersuCarouselScrollTracking();
            }
            else if (peersuViewportStreaming)
            {
                // Peersu! (Run 4 Part 1): host side — push a fresh viewport as soon as we resume so a
                // mirrored client is not left tracking a stale offset from while we were in gameplay.
                peersuViewportDirty = true;
            }
        }

        public override bool OnExiting(ScreenExitEvent e)
        {
            if (base.OnExiting(e))
                return true;

            // Peersu!: leaving song select while a co-op start is still waiting on a background
            // download (Player never started) — abort the round so the session doesn't stay stuck
            // in "gameplay active" state.
            if (peersuPendingStartResolutionArmed)
            {
                disarmPeersuPendingStartResolution();
                peersuGameplaySync?.AbortRound();
            }

            if (peersuSession != null)
            {
                peersuSession.State.ValueChanged -= onPeersuSessionStateChanged;

                // Peersu! bugfix: tear down the song-select mode-change subscriptions armed in OnEntering.
                peersuSession.LocalSongSelectMode.ValueChanged -= onPeersuSongSelectModeChanged;
                peersuSession.PeerSongSelectMode.ValueChanged -= onPeersuSongSelectModeChanged;
            }

            if (peersuGameplaySync != null)
                peersuGameplaySync.LoadCancelReceived -= onPeersuLoadCancelReceived;

            stopPeersuViewportStreaming();

            stopPeersuClientMirror();

            revertMods();
            return false;
        }

        private ModAutoplay? getAutoplayMod() => Ruleset.Value.CreateInstance().GetAutoplayMod();

        private void revertMods()
        {
            if (playerLoader == null) return;

            // Peersu! (GOALS.md Part 2): when this side accepted a Free-mode map request the requester's
            // mods were adopted over the personal selection — restore the personal set instead.
            Mods.Value = peersuPersonalModsBackup ?? modsAtGameplayStart;
            peersuPersonalModsBackup = null;

            playerLoader = null;
        }

        #region Peersu! client song select mirror

        /// <summary>
        /// True when this instance is the Peersu! follower mirroring the driver's song select (local
        /// mode is Mirrored). The carousel is then driven by the driver's streamed viewport snapshots
        /// rather than the local beatmap database.
        /// </summary>
        protected override bool PeersuIsCoopClient
            => peersuSession?.State.Value == SteamSessionState.Connected && peersuSession.IsSongSelectMirrored;

        private CoopClientCarouselSource? peersuClientSource;

        private void startPeersuClientMirror()
        {
            if (peersuClientSource != null)
                return;

            peersuClientSource = new CoopClientCarouselSource(Ruleset.Value, peersuDifficultyCache);
            PeersuCarousel.EnablePeersuCoopClientMode(peersuClientSource);

            peersuSongSelectSync.PeerViewportReceived += onPeersuViewportReceived;

            // Seed with the latest viewport (if one has already arrived) so the mirror renders
            // immediately — including the host's filter state.
            if (peersuSongSelectSync.LatestViewport != null)
                onPeersuViewportReceived(peersuSongSelectSync.LatestViewport);
        }

        private void stopPeersuClientMirror()
        {
            if (peersuClientSource == null)
                return;

            peersuSongSelectSync.PeerViewportReceived -= onPeersuViewportReceived;
            PeersuCarousel.DisablePeersuCoopClientMode();
            peersuClientSource = null;
        }

        /// <summary>
        /// Peersu! (GOALS.md Run 7 Part 3): tear down any existing mirror and start a fresh one so a
        /// stale drive never stays alive — a surviving source would keep pinning the carousel to an
        /// old scroll offset and re-rendering stale cards (the "bunched/overlapping carousel, scroll
        /// locked until a map is clicked" bug).
        /// </summary>
        private void resetPeersuClientMirror()
        {
            stopPeersuClientMirror();
            startPeersuClientMirror();
        }

        /// <summary>
        /// Peersu! (Run 4 Part 1): re-arm the mirrored carousel's scroll tracking after returning from
        /// PlayerLoader / a round abort. Guarantees the client never stays stuck in a paused/suppressed
        /// scroll state — the drive's tracking flag is re-enabled and the latest host viewport is
        /// re-applied, refreshing the scroll pin and content height.
        /// </summary>
        private void reenablePeersuCarouselScrollTracking()
        {
            if (peersuClientSource?.Drive is { } drive)
                drive.ScrollTrackingEnabled = true;

            if (peersuSongSelectSync.LatestViewport != null)
                onPeersuViewportReceived(peersuSongSelectSync.LatestViewport);
        }

        private void onPeersuViewportReceived(CoopSongSelectViewport viewport)
        {
            peersuClientSource?.ApplySnapshot(viewport);

            // Peersu! (GOALS.md Part 4): mirror the host's filter state (search / sort / group) into
            // the filter bar. While the client input lock is active, local edits to those controls
            // revert to the host's values (see FilterControl.revertLocalFilterEdit).
            FilterControl.ApplyPeersuHostFilter(viewport.SearchText, viewport.SortMode, viewport.GroupMode);
        }

        /// <summary>
        /// Peersu!: re-evaluate whether this screen should drive the carousel locally (host mode: stream
        /// viewports) or mirror the peer's viewport snapshots (client mode). Called whenever the session
        /// state changes while this screen is current — e.g. the relay handshake finishes after song
        /// select was entered, or a disconnect drops back to local mode.
        /// </summary>
        private void reevaluatePeersuCarouselRole()
        {
            if (PeersuIsCoopClient)
            {
                stopPeersuViewportStreaming();

                // Peersu! (Run 7 Part 3): reset the carousel drive cleanly — a stale source from an
                // earlier mirror session would otherwise keep the carousel pinned to an old scroll
                // offset with its cards still on screen.
                resetPeersuClientMirror();

                // GOALS.md Run 6 Part 2 (clean bidirectional transfer): immediately re-apply the latest
                // cached host selection (beatmap, mods, background, preview audio) so the mirror never
                // sits on a stale global beatmap while waiting for the host's first selection push.
                game?.reapplyLatestPeersuSelection();
            }
            else
            {
                // host mode (or no session): tear any client carousel drive down, restore full local
                // control, and force a clean layout pass so the carousel rebuilds from the local library
                // instead of lingering on mirrored cards (Run 7 Part 3). After that the streaming tick
                // pushes the current selection/viewport to the peer.
                stopPeersuClientMirror();
                PeersuCarousel?.RebuildPeersuCarouselLayout();
                startPeersuViewportStreaming();
            }
        }

        /// <summary>
        /// Peersu! (GOALS.md Part 4): the session state changed while this screen is current — e.g. the
        /// relay handshake finished after song select was entered. Re-evaluate the host/client role so a
        /// connected non-host is routed into mirror mode (and a disconnect drops back to local mode).
        /// </summary>
        private void onPeersuSessionStateChanged(ValueChangedEvent<SteamSessionState> state)
        {
            if (!IsLoaded)
                return;

            reevaluatePeersuCarouselRole();
        }

        /// <summary>
        /// Peersu! bugfix: the song-select mode changed on either side (local pill toggle, or the peer's
        /// 0x1C mode message) — re-evaluate the carousel's drive role so it refreshes into its new
        /// mirrored/streaming state immediately instead of keeping the stale one.
        /// </summary>
        private void onPeersuSongSelectModeChanged(ValueChangedEvent<CoopSongSelectMode> mode)
        {
            if (!IsLoaded)
                return;

            Schedule(reevaluatePeersuCarouselRole);
        }

        #endregion

        #region Peersu! host viewport streaming

        [Resolved]
        private CoopSongSelectSync peersuSongSelectSync { get; set; } = null!;

        [Resolved]
        private SteamP2PSession peersuSession { get; set; } = null!;

        [Resolved]
        private RealmAccess peersuRealm { get; set; } = null!;

        private bool peersuViewportStreaming;
        private ModSettingChangeTracker? peersuModSettingTracker;

        /// <summary>Minimum interval between viewport pushes (~30 Hz) — mirrors the host's scroll rate
        /// without flooding the relay.</summary>
        private const double peersuViewportPushInterval = 33;

        private double nextPeersuViewportPushTime;
        private double lastPeersuScrollOffset = double.NaN;
        private int? lastPeersuSelectionIndex;
        private double lastPeersuContentHeight = double.NaN;
        private bool peersuViewportDirty;
        private long peersuViewportSequenceId;

        private void startPeersuViewportStreaming()
        {
            if (peersuViewportStreaming)
                return;

            peersuViewportStreaming = true;
            FilterControl.CriteriaChanged += onPeersuFilterCriteriaChanged;
            // Run 6 Part 3: mod toggles change the streamed card ratings — re-push the viewport so the
            // mirror recomputes (and shows) the adjusted values.
            Mods.BindValueChanged(onPeersuModsChanged, true);
            if (game != null)
                game.PeersuAdjustedStarRatingUpdated += onPeersuAdjustedStarRatingUpdated;
            peersuViewportDirty = true;
        }

        private void stopPeersuViewportStreaming()
        {
            if (!peersuViewportStreaming)
                return;

            peersuViewportStreaming = false;
            FilterControl.CriteriaChanged -= onPeersuFilterCriteriaChanged;
            peersuModSettingTracker?.Dispose();
            peersuModSettingTracker = null;
            // NOTE: Mods.BindValueChanged has no unregistration in this framework version — safe here
            // because OsuScreen.Mods is a per-screen bindable disposed together with this screen.
            if (game != null)
                game.PeersuAdjustedStarRatingUpdated -= onPeersuAdjustedStarRatingUpdated;
        }

        private void onPeersuModsChanged(ValueChangedEvent<IReadOnlyList<Mod>> value)
        {
            peersuModSettingTracker?.Dispose();
            peersuModSettingTracker = new ModSettingChangeTracker(value.NewValue);
            peersuModSettingTracker.SettingChanged += _ => peersuViewportDirty = true;
            peersuViewportDirty = true;

            // Star-rating audit trail: record every selected-mods transition so live logs can prove whether mod
            // toggles ever reached a viewport re-push (the Dec-29 session logged mods=[] on all pushes — this line
            // distinguishes "user never toggled mods" from "toggle lost somewhere in the pipeline").
            Logger.Log($"Peersu! star audit (driver): selected mods changed to [{string.Join(",", value.NewValue.Select(m => m.Acronym))}] — viewport re-push scheduled.", level: LogLevel.Verbose);
        }

        private void onPeersuAdjustedStarRatingUpdated()
            => peersuViewportDirty = true;

        protected override void Update()
        {
            base.Update();

            if (!peersuViewportStreaming)
                return;

            var carousel = PeersuCarousel;

            if (carousel == null)
                return;

            if (carousel.PeersuScrollOffset != lastPeersuScrollOffset || carousel.PeersuSelectionIndex != lastPeersuSelectionIndex)
                peersuViewportDirty = true;

            // The filtered item list rebuilds asynchronously — its scroll extent changes whenever the result set or
            // row layout changes, so treat that as a dirty signal too. Without it a filter change that leaves scroll
            // and selection untouched (e.g. switching to a flat difficulty grouping) never re-pushes the mirror.
            if (!EqualityComparer<double>.Default.Equals(carousel.PeersuContentHeight, lastPeersuContentHeight))
                peersuViewportDirty = true;

            if (!peersuViewportDirty || !canStreamPeersuViewport() || Time.Current < nextPeersuViewportPushTime)
                return;

            nextPeersuViewportPushTime = Time.Current + peersuViewportPushInterval;

            if (pushPeersuViewport())
            {
                lastPeersuScrollOffset = carousel.PeersuScrollOffset;
                lastPeersuSelectionIndex = carousel.PeersuSelectionIndex;
                lastPeersuContentHeight = carousel.PeersuContentHeight;
                peersuViewportDirty = false;
            }
        }

        private bool canStreamPeersuViewport()
            => peersuSession?.State.Value == SteamSessionState.Connected && peersuSession.IsSongSelectDriver;

        private void onPeersuFilterCriteriaChanged(FilterCriteria criteria)
        {
            peersuViewportDirty = true;

            // The filtered item list rebuilds asynchronously — the immediate push above can still see the pre-filter
            // items, and if scroll/selection never move afterwards no further dirty fires. Re-dirty once after the
            // rebuild settles so the mirror can never stay stuck on a stale slice (e.g. only the selected map).
            Scheduler.AddDelayed(() => peersuViewportDirty = true, 300);
        }

        private bool pushPeersuViewport()
        {
            var viewport = buildPeersuViewport();

            if (viewport == null)
                return false;

            bool pushed = peersuSongSelectSync.PushViewport(viewport);

            // Star-rating audit trail: log only when a card's rating values actually changed since the
            // previous push, so mod toggles / late computations leave evidence in runtime.log without
            // spamming on ordinary scroll pushes.
            if (pushed)
                logPeersuStarRatingAudit(viewport);

            return pushed;
        }

        /// <summary>
        /// Last per-md5 (base, adjusted) rating pair streamed to the mirror — the diff basis for
        /// <see cref="logPeersuStarRatingAudit"/>. Bounded like the other star caches.
        /// </summary>
        private readonly Dictionary<string, (double Base, double Adjusted)> lastPeersuPushedCardRatings = new Dictionary<string, (double, double)>();

        private void logPeersuStarRatingAudit(CoopSongSelectViewport viewport)
        {
            var changes = new List<string>();

            foreach (var card in viewport.Cards)
            {
                string md5 = card.Md5Hash ?? string.Empty;

                if (string.IsNullOrEmpty(md5))
                    continue;

                if (lastPeersuPushedCardRatings.TryGetValue(md5, out var last)
                    && Math.Abs(last.Base - card.StarRating) < 0.0001
                    && Math.Abs(last.Adjusted - card.ModAdjustedStarRating) < 0.0001)
                    continue;

                lastPeersuPushedCardRatings[md5] = (card.StarRating, card.ModAdjustedStarRating);

                changes.Add($"\"{card.Title}\" [{card.DifficultyName}] md5={md5.PadRight(32).Substring(0, 8)} base={card.StarRating:0.00} adj={card.ModAdjustedStarRating:0.00}");
            }

            if (changes.Count == 0)
                return;

            while (lastPeersuPushedCardRatings.Count > 512)
                lastPeersuPushedCardRatings.Remove(lastPeersuPushedCardRatings.Keys.First());

            string suffix = changes.Count > 6 ? $" (+{changes.Count - 6} more)" : string.Empty;
            Logger.Log($"Peersu! star audit (driver): seq={viewport.SequenceId} mods=[{string.Join(",", viewport.Mods)}] {changes.Count} card rating(s) changed: {string.Join("; ", changes.Take(6))}{suffix}", level: LogLevel.Verbose);
        }

        /// <summary>
        /// Builds a compact viewport snapshot containing only visible carousel items and the selected
        /// set's visible difficulties, along with the scroll geometry and mirrored filter state.
        /// </summary>
        private CoopSongSelectViewport? buildPeersuViewport()
        {
            var carousel = PeersuCarousel;

            if (carousel == null)
                return null;

            var items = carousel.GetCarouselItems();

            if (items == null)
                return null;

            double scrollOffset = carousel.PeersuScrollOffset;
            double viewportHeight = carousel.PeersuViewportHeight;

            var viewport = new CoopSongSelectViewport
            {
                SequenceId = ++peersuViewportSequenceId,
                SelectedIndex = carousel.PeersuSelectionIndex ?? -1,
                ScrollOffset = scrollOffset,
                ViewportHeight = viewportHeight,
                ContentHeight = carousel.PeersuContentHeight,
                TotalFilteredCount = carousel.MatchedBeatmapsCount,
                SearchText = FilterControl.PeersuSearchQuery,
                SortMode = FilterControl.PeersuSortMode.ToString(),
                GroupMode = FilterControl.PeersuGroupMode.ToString(),
                Mods = Mods.Value?.Select(m => m.Acronym).ToArray() ?? Array.Empty<string>(),
            };

            foreach (int i in selectPeersuViewportItemIndices(items, scrollOffset, viewportHeight, carousel.PeersuSelectionIndex ?? -1))
            {
                var item = items[i];

                BeatmapInfo? beatmap = item.Model switch
                {
                    GroupedBeatmapSet grouped => getDisplayedBeatmap(grouped.BeatmapSet),
                    GroupedBeatmap grouped => grouped.Beatmap,
                    _ => null,
                };

                if (beatmap == null)
                    continue;

                viewport.Cards.Add(buildPeersuCard(beatmap, item, i, item.CarouselYPosition));
            }

            populatePeersuLocalGrades(viewport);

            return viewport;
        }

        /// <summary>
        /// Pure card-selection logic for viewport streaming (extracted so focused tests can exercise it): which
        /// carousel items become mirrored cards. Grouped lists render only the selected set's difficulties as rows,
        /// so those stream alongside the headers of sets with visible difficulties. Flat difficulty lists (Sort or
        /// Group = Difficulty, Group = RankAchieved, Sort+Group = LastPlayed) carry no set panels at all — every
        /// in-range difficulty row is a real visible card and must stream; restricting to the selected set there
        /// collapsed the mirror down to a single map after a filter change.
        /// </summary>
        internal static List<int> selectPeersuViewportItemIndices(IList<CarouselItem> items, double scrollOffset, double viewportHeight, int selectedIndex)
        {
            var indices = new List<int>();

            if (items == null || items.Count == 0)
                return indices;

            double visibleTop = scrollOffset;
            double streamedBottom = scrollOffset + viewportHeight + PanelBeatmapStandalone.HEIGHT * 2;
            bool flatDifficultyList = !items.Any(item => item.Model is GroupedBeatmapSet);

            string? selectedSetIdentity = selectedIndex >= 0 && selectedIndex < items.Count
                ? getPeersuSetIdentityKey(items[selectedIndex].Model)
                : null;

            var representedSetIdentities = items
                .Where(item => item.Model is GroupedBeatmap grouped
                               && grouped.Beatmap.BeatmapSet != null
                               && grouped.Beatmap.BeatmapSet.ID.ToString("N") == selectedSetIdentity
                               && item.CarouselYPosition + item.DrawHeight > visibleTop
                               && item.CarouselYPosition < streamedBottom)
                .Select(item => ((GroupedBeatmap)item.Model).Beatmap.BeatmapSet?.ID.ToString("N"))
                .OfType<string>()
                .ToHashSet();

            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];

                // group definitions and any other model never become cards.
                if (item.Model is not GroupedBeatmapSet && item.Model is not GroupedBeatmap)
                    continue;

                double itemTop = item.CarouselYPosition;
                bool inStreamedRange = itemTop + item.DrawHeight > visibleTop && itemTop < streamedBottom;
                bool isDifficulty = item.Model is GroupedBeatmap;
                bool isSelectedSetDifficulty = isDifficulty && getPeersuItemSetIdentityKey(item) == selectedSetIdentity;
                bool setHeaderForVisibleDifficulty = item.Model is GroupedBeatmapSet groupedSet
                                                     && representedSetIdentities.Contains(groupedSet.BeatmapSet.ID.ToString("N"));

                if (isDifficulty && !isSelectedSetDifficulty && !flatDifficultyList)
                    continue;

                if (!inStreamedRange && !setHeaderForVisibleDifficulty)
                    continue;

                indices.Add(i);
            }

            return indices;
        }

        private static string? getPeersuItemSetIdentityKey(CarouselItem item)
            => item.Model switch
            {
                GroupedBeatmap grouped => grouped.Beatmap.BeatmapSet?.ID.ToString("N"),
                _ => null,
            };

        private static string? getPeersuSetIdentityKey(object model)
            => model switch
            {
                GroupedBeatmapSet groupedSet => groupedSet.BeatmapSet.ID.ToString("N"),
                GroupedBeatmap groupedBeatmap => groupedBeatmap.Beatmap.BeatmapSet?.ID.ToString("N"),
                _ => null,
            };

        /// <summary>
        /// A set panel shows its difficulties as separate entries; the card represents the set, so it
        /// carries the beatmap the host currently has selected when that set is displayed, otherwise
        /// the set's first difficulty.
        /// </summary>
        private BeatmapInfo? getDisplayedBeatmap(BeatmapSetInfo set)
        {
            var selected = Beatmap.Value?.BeatmapInfo;

            if (selected != null && set.Beatmaps.Any(b => b.Hash == selected.Hash))
                return selected;

            return set.Beatmaps.FirstOrDefault();
        }

        [Resolved]
        private BeatmapDifficultyCache peersuDifficultyCache { get; set; } = null!;

        [Resolved]
        private RealmAccess peersuRealmAccess { get; set; } = null!;

        /// <summary>
        /// Star ratings computed through the local difficulty cache for every visible card, keyed by
        /// md5 so repeated viewport pushes reuse the computed value; the viewport is marked dirty once
        /// a rating finishes so the mirror picks it up. Mirrors vanilla song select, where the displayed
        /// rating always converges to a live computation instead of trusting the stored Realm value.
        /// </summary>
        private readonly Dictionary<string, double> peersuComputedStarRatings = new Dictionary<string, double>();
        private readonly HashSet<string> peersuStarRatingsInFlight = new HashSet<string>();

        /// <summary>
        /// Per-md5 computation attempt counters. A failed computation (corrupt/missing file,
        /// interrupted lookup) is retried with a short backoff up to <see cref="peersuStarRatingMaxAttempts"/>
        /// times so transient failures self-heal instead of leaving the streamed card at "-" for the
        /// rest of the session.
        /// </summary>
        private const int peersuStarRatingMaxAttempts = 3;
        private readonly Dictionary<string, int> peersuStarRatingAttempts = new Dictionary<string, int>();

        /// <summary>
        /// Pure base-rating decision shared by the carousel cards (<see cref="resolvePeersuCardStarRating"/>)
        /// and the mirrored selection state (OsuGameBase.resolvePeersuBaseStarRating): a fresh
        /// difficulty-cache computation always wins over the stored Realm value, which can be stale or
        /// contaminated; until it lands the stored value seeds the display — matching vanilla's
        /// approximate-start bindable in BeatmapDifficultyCache.GetBindableDifficulty — and 0 covers the
        /// "nothing known yet" case.
        /// </summary>
        internal static double selectPeersuBaseStarRatingValue(double storedStarRating, string md5, IReadOnlyDictionary<string, double> computedRatings)
        {
            if (!string.IsNullOrEmpty(md5) && computedRatings.TryGetValue(md5, out double computed))
                return computed;

            return storedStarRating >= 0 ? storedStarRating : 0;
        }

        /// <summary>
        /// Vanilla never trusts the stored Realm value for display: GetBindableDifficulty seeds with it
        /// but immediately converges to a live difficulty-cache computation (see reference
        /// BeatmapDifficultyCache.GetBindableDifficulty / PanelBeatmap.computeStarRating). Stored values
        /// can be stale or contaminated, so every card kicks off a computation and prefers the fresh
        /// result once it lands; until then the stored value seeds the card (better than "-"), matching
        /// vanilla's approximate-start bindable.
        /// </summary>
        private double resolvePeersuCardStarRating(BeatmapInfo beatmap)
        {
            string md5 = beatmap.MD5Hash ?? string.Empty;

            if (!string.IsNullOrEmpty(md5) && !peersuComputedStarRatings.ContainsKey(md5))
                requestPeersuStarRatingComputation(beatmap, md5);

            return selectPeersuBaseStarRatingValue(beatmap.StarRating, md5, peersuComputedStarRatings);
        }

        private void requestPeersuStarRatingComputation(BeatmapInfo beatmap, string md5)
        {
            if (!peersuStarRatingsInFlight.Add(md5))
                return;

            // The difficulty cache computes on its own scheduler; the continuation marshals back to
            // the update thread via Schedule() before touching the caches or pushing the viewport.
            peersuDifficultyCache.GetDifficultyAsync(beatmap).ContinueWith(task =>
            {
                Schedule(() =>
                {
                    peersuStarRatingsInFlight.Remove(md5);

                    StarDifficulty? starDifficulty = task.IsCompletedSuccessfully ? task.GetResultSafely() : null;

                    if (starDifficulty != null && starDifficulty.Value.Stars >= 0)
                    {
                        peersuComputedStarRatings[md5] = starDifficulty.Value.Stars;
                        peersuViewportDirty = true;
                        writeBackPeersuStarRating(beatmap, md5, starDifficulty.Value.Stars);
                        return;
                    }

                    // Computation failed (corrupt/missing file, interrupted lookup) — retry with a
                    // short backoff so transient failures self-heal; give up after a few attempts so
                    // a permanently broken map doesn't loop forever. The card keeps its "-" display
                    // until a retry succeeds.
                    int attempts = peersuStarRatingAttempts.TryGetValue(md5, out int previous) ? previous + 1 : 1;
                    peersuStarRatingAttempts[md5] = attempts;

                    if (attempts >= peersuStarRatingMaxAttempts)
                    {
                        Logger.Log($"Peersu! star rating computation failed {attempts}x for md5 {md5} — leaving the card unrated.", level: LogLevel.Important);
                        return;
                    }

                    Scheduler.AddDelayed(() =>
                    {
                        // A concurrent viewport push may have resolved the rating in the meantime.
                        if (peersuComputedStarRatings.ContainsKey(md5) || peersuStarRatingsInFlight.Contains(md5))
                            return;

                        requestPeersuStarRatingComputation(beatmap, md5);
                    }, 1500);
                });
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Persists a freshly computed star rating to the host's Realm record so later viewport pushes,
        /// future sessions and vanilla's sort/filter (which read the stored field) all see the real
        /// value. Writes whenever the stored value differs from the fresh computation — including stale
        /// or contaminated positive values — matching <see cref="osu.Game.Database.BackgroundDataStoreProcessor"/>
        /// recompute semantics. Best effort — the in-memory cache keeps serving the current session regardless.
        /// </summary>
        private void writeBackPeersuStarRating(BeatmapInfo beatmap, string md5, double stars)
        {
            try
            {
                Guid id = beatmap.ID;

                peersuRealmAccess.Write(realm =>
                {
                    if (realm.Find<BeatmapInfo>(id) is BeatmapInfo live && Math.Abs(live.StarRating - stars) > 0.005)
                        live.StarRating = stars;
                });
            }
            catch (Exception e)
            {
                Logger.Log($"Peersu! star rating write-back failed for md5 {md5}: {e}", level: LogLevel.Important);
            }
        }

        private CoopViewportCard buildPeersuCard(BeatmapInfo beatmap, CarouselItem item, int cardIndex, double contentTop)
        {
            var metadata = beatmap.Metadata;
            var difficulty = beatmap.Difficulty;
            var set = beatmap.BeatmapSet;

            return new CoopViewportCard
            {
                CardIndex = cardIndex,
                ItemType = item.Model is GroupedBeatmapSet ? CoopViewportItemType.BeatmapSet : CoopViewportItemType.Difficulty,
                BeatmapSetIdentity = set?.ID.ToString("N") ?? string.Empty,
                ContentTop = contentTop,
                DrawHeight = item.DrawHeight,
                IsExpanded = item.IsExpanded,
                BeatmapSetOnlineId = set?.OnlineID ?? -1,
                BeatmapOnlineId = beatmap.OnlineID,
                Md5Hash = beatmap.MD5Hash ?? string.Empty,
                Title = metadata?.Title ?? string.Empty,
                Artist = metadata?.Artist ?? string.Empty,
                Mapper = metadata?.Author?.Username ?? string.Empty,
                DifficultyName = beatmap.DifficultyName ?? string.Empty,
                StarRating = resolvePeersuCardStarRating(beatmap),
                // Run 6 Part 3: host-computed rating under the current SelectedMods (-1 until computed
                // or when no mods are active) — the mirror shows this on cards instead of the static
                // base value, so mod toggles update every visible card on both sides.
                ModAdjustedStarRating = game?.getPeersuAdjustedStarRating(beatmap) ?? -1,
                CircleSize = difficulty?.CircleSize ?? 0,
                ApproachRate = difficulty?.ApproachRate ?? 0,
                OverallDifficulty = difficulty?.OverallDifficulty ?? 0,
                DrainRate = difficulty?.DrainRate ?? 0,
                Bpm = beatmap.BPM,
                // BeatmapInfo.Length is in milliseconds (see IBeatmap.CalculatePlayableLength).
                LengthSeconds = beatmap.Length / 1000.0,
                // Hit-object counts are API-only (never stored locally); -1 tells the mirror "unknown".
                CountCircles = -1,
                CountSliders = -1,
                CountSpinners = -1,
                RankedStatus = beatmap.StatusInt == (int)BeatmapOnlineStatus.None ? -1 : beatmap.StatusInt,
                // Part 6: metadata the client mirror needs (unicode titles, relay asset availability,
                // preview time and ruleset) — see CoopViewportCard.
                TitleUnicode = string.IsNullOrEmpty(metadata?.TitleUnicode) ? metadata?.Title ?? string.Empty : metadata.TitleUnicode,
                ArtistUnicode = string.IsNullOrEmpty(metadata?.ArtistUnicode) ? metadata?.Artist ?? string.Empty : metadata.ArtistUnicode,
                HasLocalBackground = set != null && !string.IsNullOrEmpty(metadata?.BackgroundFile) && set.GetFile(metadata.BackgroundFile) != null,
                HasLocalAudio = set != null && !string.IsNullOrEmpty(metadata?.AudioFile) && set.GetFile(metadata.AudioFile) != null,
                MaxCombo = -1,
                PreviewTime = metadata?.PreviewTime ?? -1,
                RulesetId = beatmap.Ruleset?.OnlineID ?? -1,
            };
        }

        /// <summary>
        /// Attaches the host's local best rank (XH/X/S/…) to each card, matching the local score rows
        /// against the cards' difficulty md5s. Only scores owned by the local user count.
        /// </summary>
        /// <remarks>
        /// Realm's LINQ provider can't translate <c>localArray.Contains(property)</c> or relationship
        /// traversals inside a query, so the user/ruleset/DeletePending filter runs as a string-based
        /// <c>Filter</c> query (Realm's query engine supports link traversal) and card md5 matching
        /// happens in memory. Best ranks are cached for the lifetime of this screen — scores only
        /// change after gameplay, which recreates it — and invalidated if the user or ruleset changes
        /// mid-screen.
        /// </remarks>
        private Dictionary<string, (long TotalScore, int RankInt)>? peersuBestScoreCache;
        private string? peersuBestScoreCacheKey;

        private void populatePeersuLocalGrades(CoopSongSelectViewport viewport)
        {
            bool anyHashedCards = false;

            foreach (var card in viewport.Cards)
            {
                if (!string.IsNullOrEmpty(card.Md5Hash))
                {
                    anyHashedCards = true;
                    break;
                }
            }

            if (!anyHashedCards)
                return;

            string cacheKey = $"{api.LocalUser.Value.Id}:{Ruleset.Value.ShortName}";

            var bestScores = peersuBestScoreCache;

            if (bestScores == null || peersuBestScoreCacheKey != cacheKey)
            {
                bestScores = fetchPeersuLocalBestScoreCache();
                peersuBestScoreCache = bestScores;
                peersuBestScoreCacheKey = cacheKey;
            }

            foreach (var card in viewport.Cards)
            {
                if (!string.IsNullOrEmpty(card.Md5Hash) && bestScores.TryGetValue(card.Md5Hash, out var best))
                    card.LocalGrade = ((ScoreRank)best.RankInt).ToString();
            }
        }

        private Dictionary<string, (long TotalScore, int RankInt)> fetchPeersuLocalBestScoreCache()
        {
            int localUserId = api.LocalUser.Value.Id;
            string rulesetShortName = Ruleset.Value.ShortName;

            // Realm's LINQ translator rejects relationship traversals in `Where` (`s.RealmUser.OnlineID == x`
            // → "The left-hand side of the Equal operator must be a direct access to a persisted property"),
            // but the string-based `Filter` query engine supports link traversal + `$n` arguments — same
            // pattern as `ScoreInfoExtensions.GetAllLocalScoresForUser` / `BeatmapCarousel`. The user link's
            // Realm name is `User` (`[MapTo("User")]` on `ScoreInfo.RealmUser`). Everything is read inside
            // the realm scope; the cache only holds detached primitives.
            return peersuRealm.Run(r =>
            {
                var cache = new Dictionary<string, (long TotalScore, int RankInt)>();

                foreach (var score in r.All<ScoreInfo>().Filter(
                             @"User.OnlineID == $0 && Ruleset.ShortName == $1 && DeletePending == false",
                             localUserId, rulesetShortName))
                {
                    if (!cache.TryGetValue(score.BeatmapHash, out var best) || score.TotalScore > best.TotalScore)
                        cache[score.BeatmapHash] = (score.TotalScore, score.RankInt);
                }

                return cache;
            });
        }

        #endregion
    }
}
