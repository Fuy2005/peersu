// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Localisation;
using osu.Game.Online.Steam;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Skinning;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Peersu! 1:1 preview working beatmap for a host-selected map the client does not own locally.
    /// Background and preview audio come from two sources depending on the map's online status:
    /// <list type="bullet">
    /// <item><description><c>OnlineID &gt; 0</c> — the relayed host background file first (1:1 framing with
    /// the host's full-screen background), then — while in flight, or when the host cannot relay one —
    /// the osu! CDN cover (<c>assets.ppy.sh</c>, best variant) and the relayed thumbnail
    /// (MSG_BEATMAP_THUMB_DATA).</description></item>
    /// <item><description><c>OnlineID &lt;= 0</c> (local-only on the host) — relayed thumbnail and relayed
    /// preview clip (MSG_BEATMAP_AUDIO_DATA) served by the host's <see cref="PeersuAssetRelay"/>.</description></item>
    /// </list>
    /// While assets are still in flight the background is blank and the preview track is the virtual
    /// fallback, so the mirror never blocks on the network.
    /// </summary>
    /// <remarks>
    /// The underlying beatmap is empty — gameplay must never start against this instance.
    /// <see cref="Screens.Select.SoloSongSelect"/> acquires the real map (download or relayed transfer) on start.
    /// </remarks>
    public class RemoteCoopWorkingBeatmap : WorkingBeatmap
    {
        private readonly LargeTextureStore textures;
        private readonly PeersuAssetRelay relay;
        private readonly int beatmapSetOnlineID;
        private string md5Hash;

        // Hit-object counts synced from the host's selection state (-1 = unknown). Reported through
        // GetPlayableBeatmap() so the client's song-select details show the real counts instead of
        // 0/0/0 for the empty underlying beatmap.
        private int circleCount = -1;
        private int sliderCount = -1;
        private int spinnerCount = -1;

        /// <summary>CDN cover variants tried in order (highest quality first).</summary>
        private static readonly string[] cdnCoverVariants = { "raw.jpg", "cover@2x.jpg", "cover.jpg" };

        public RemoteCoopWorkingBeatmap(BeatmapInfo beatmapInfo, AudioManager audio, LargeTextureStore textures, PeersuAssetRelay relay)
            : base(beatmapInfo, audio)
        {
            this.textures = textures;
            this.relay = relay;

            beatmapSetOnlineID = beatmapInfo.BeatmapSet?.OnlineID ?? -1;
            md5Hash = beatmapInfo.MD5Hash ?? string.Empty;
        }

        /// <summary>
        /// Stable identity of this preview's asset sources. Two remote preview beatmaps represent the same
        /// remote map (and must transfer tracks between each other) exactly when their source keys match.
        /// </summary>
        public string SourceKey => beatmapSetOnlineID > 0 ? $"online:{beatmapSetOnlineID}" : $"local:{md5Hash}";

        /// <summary>The md5 this preview resolves relay assets against.</summary>
        public string Md5Hash => md5Hash;

        /// <summary>
        /// Set by <see cref="GetBackground"/> when the texture it returned is the square osu! CDN cover
        /// rather than the host's relayed background file. A square cover crop-filled into a widescreen
        /// over-zooms heavily horizontally, so consumers (e.g.
        /// <see cref="Graphics.Backgrounds.BeatmapBackground"/>) should skip it and use a neutral
        /// fallback instead — the correctly-framed relayed thumbnail takes priority and triggers a
        /// background reload once it arrives.
        /// </summary>
        public bool LastBackgroundIsCdnCover { get; private set; }

        /// <summary>
        /// Updates the md5 this preview resolves relay assets against. Difficulty switches within the same
        /// set reuse the set-level preview instance while the beatmap md5 changes.
        /// </summary>
        public void UpdateMd5(string md5Hash)
        {
            this.md5Hash = md5Hash ?? string.Empty;
            BeatmapInfo.MD5Hash = this.md5Hash;
        }

        /// <summary>
        /// Syncs the hit-object counts the host classified from its loaded copy of the selected map
        /// (-1 = unknown). Reported through <see cref="GetPlayableBeatmap"/> so the client's
        /// song-select details show the real circles/sliders/spinners instead of 0/0/0.
        /// </summary>
        public void UpdateHitObjectCounts(int circleCount, int sliderCount, int spinnerCount)
        {
            this.circleCount = circleCount;
            this.sliderCount = sliderCount;
            this.spinnerCount = spinnerCount;
        }

        /// <summary>
        /// Peersu!: when the host synced hit-object counts with the selection, return a statistics
        /// stand-in reporting them — the underlying beatmap is empty (no local files), so the normal
        /// conversion would produce a beatmap reporting 0/0/0 for the song-select details display.
        /// Nothing plays or computes difficulty against this instance (the real map is acquired on
        /// start), so skipping the conversion is safe.
        /// </summary>
        public override IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken token)
        {
            if (circleCount < 0 || sliderCount < 0 || spinnerCount < 0)
                return base.GetPlayableBeatmap(ruleset, mods, token);

            return new SyncedStatisticsBeatmap(this);
        }

        /// <summary>
        /// A beatmap stand-in reporting the host-synced hit-object counts through
        /// <see cref="GetStatistics"/> (mirroring <c>OsuBeatmap</c>'s circle/slider/spinner rows).
        /// </summary>
        private class SyncedStatisticsBeatmap : Beatmap
        {
            private readonly RemoteCoopWorkingBeatmap owner;

            public SyncedStatisticsBeatmap(RemoteCoopWorkingBeatmap owner)
            {
                this.owner = owner;
                BeatmapInfo = owner.BeatmapInfo;
            }

            public override IEnumerable<BeatmapStatistic> GetStatistics()
            {
                int circles = Math.Max(0, owner.circleCount);
                int sliders = Math.Max(0, owner.sliderCount);
                int spinners = Math.Max(0, owner.spinnerCount);
                int sum = Math.Max(1, circles + sliders);

                return new[]
                {
                    new BeatmapStatistic
                    {
                        Name = BeatmapStatisticStrings.Circles,
                        Content = circles.ToString(),
                        CreateIcon = () => new BeatmapStatisticIcon(BeatmapStatisticsIconType.Circles),
                        BarDisplayLength = circles / (float)sum,
                    },
                    new BeatmapStatistic
                    {
                        Name = BeatmapStatisticStrings.Sliders,
                        Content = sliders.ToString(),
                        CreateIcon = () => new BeatmapStatisticIcon(BeatmapStatisticsIconType.Sliders),
                        BarDisplayLength = sliders / (float)sum,
                    },
                    new BeatmapStatistic
                    {
                        Name = BeatmapStatisticStrings.Spinners,
                        Content = spinners.ToString(),
                        CreateIcon = () => new BeatmapStatisticIcon(BeatmapStatisticsIconType.Spinners),
                        BarDisplayLength = Math.Min(spinners / 10f, 1),
                    },
                };
            }
        }

        protected override IBeatmap GetBeatmap() => new Beatmap();

        public override Texture GetBackground()
        {
            // 1. relayed thumbnail — the host's actual set background file (downscaled to 640 px JPEG),
            // i.e. the very image the host frames full-screen. Preferring it keeps the framing 1:1 with
            // the host: the square CDN cover would be crop-filled into heavy side over-zoom on a
            // widescreen (the "over-zoomed remote background" report). The request is always fired,
            // also for online sets, so the thumbnail arrives even when the CDN resolves.
            if (!string.IsNullOrEmpty(md5Hash) && relay != null)
            {
                var thumbnail = relay.GetCachedThumbnail(md5Hash);

                if (thumbnail != null)
                {
                    LastBackgroundIsCdnCover = false;
                    return thumbnail;
                }

                // ask the host for one (no-op when already cached, in-flight, or not a client).
                relay.RequestThumbnail(md5Hash);
            }

            // 2. online CDN cover (online sets only) — shown while the thumbnail is in flight, and as
            // the fallback when the host cannot relay one (set missing host-side).
            if (beatmapSetOnlineID > 0)
            {
                foreach (string variant in cdnCoverVariants)
                {
                    var texture = tryLoadCdnCover(variant);

                    if (texture != null)
                    {
                        // flag the square cover so full-screen consumers can skip it (over-zoom) —
                        // see LastBackgroundIsCdnCover.
                        LastBackgroundIsCdnCover = true;
                        return texture;
                    }
                }
            }

            LastBackgroundIsCdnCover = false;
            return null;
        }

        private Texture tryLoadCdnCover(string variant)
        {
            try
            {
                return textures.Get($@"https://assets.ppy.sh/beatmaps/{beatmapSetOnlineID}/covers/{variant}");
            }
            catch
            {
                // CDN miss (or offline) — fall through to the relayed thumbnail.
                return null;
            }
        }

        /// <summary>
        /// Online ID of the mirrored beatmap set (-1 for a host-local-only map, which has no CDN art).
        /// Exposed so callers can decide whether a CDN cover exists without touching the network.
        /// </summary>
        public int BeatmapSetOnlineId => beatmapSetOnlineID;

        /// <summary>
        /// Relay-cached background only — never touches the network, unlike <see cref="GetBackground"/>
        /// which may block for seconds on synchronous CDN fetches (GOTCHAS: LargeTextureStore.Get is a
        /// synchronous network call). Still fires the thumbnail request so the host's art arrives via
        /// relay. Callers that must not stall the update thread (the map-request prompt header) apply
        /// this first and fill from the CDN off-thread afterwards via <see cref="LoadCdnCoverBlocking"/>.
        /// </summary>
        public Texture GetCachedBackground()
        {
            if (!string.IsNullOrEmpty(md5Hash) && relay != null)
            {
                var thumbnail = relay.GetCachedThumbnail(md5Hash);

                if (thumbnail != null)
                {
                    LastBackgroundIsCdnCover = false;
                    return thumbnail;
                }

                // ask the host for one (no-op when already cached, in-flight, or not a client).
                relay.RequestThumbnail(md5Hash);
            }

            return null;
        }

        /// <summary>
        /// Tries every CDN cover variant in order on the calling thread. This is blocking network work —
        /// only call it from a background task and Schedule back to the update thread before applying the
        /// result (see GOTCHAS). Returns null for local-only sets or when every variant misses.
        /// </summary>
        public Texture LoadCdnCoverBlocking()
        {
            if (beatmapSetOnlineID <= 0)
                return null;

            foreach (string variant in cdnCoverVariants)
            {
                var texture = tryLoadCdnCover(variant);

                if (texture != null)
                    return texture;
            }

            return null;
        }

        protected override Track GetBeatmapTrack()
        {
            // Relayed preview clip (pre-cut at the host's PreviewTime, looped like a vanilla song-select preview).
            if (!string.IsNullOrEmpty(md5Hash) && relay != null)
            {
                var clip = relay.GetCachedClipTrack(md5Hash);

                if (clip != null)
                {
                    // Peersu!: streamed clips must NOT loop inside BASS — playing to the true end lets
                    // the client-side preview-loop watchdog run its full cycle (fade out over the final
                    // 500 ms → 1 s of silence → restart from the preview point with a 500 ms fade-in),
                    // so the preview loops back to its first slice instead of wrapping mid-clip. The
                    // MusicController auto-skip guard keeps a completed mirror from being replaced by a
                    // local track while that cycle runs.
                    clip.Looping = false;
                    return clip;
                }
            }

            // Peersu!: the virtual fallback must loop as well — if it completed unlooped, the
            // MusicController auto-skip would replace the mirrored host selection with a random
            // local track (and the mirror would only recover on the next selection push). The silent
            // fallback simply keeps "playing" until the relayed clip hot-swaps in; the mirror never
            // blocks on the network.
            var fallback = GetVirtualTrack(1000);
            fallback.Looping = true;
            return fallback;
        }

        /// <summary>
        /// Peersu!: song select re-applies <see cref="PrepareTrackForPreview"/> (looping: true) on every
        /// track change via its TrackChanged hook, which would flip the streamed clip back to BASS-looped.
        /// Keep the relayed clip unlooped so it always plays to its end and the preview-loop watchdog's
        /// fade-out → pause → restart cycle stays in charge; the silent virtual fallback keeps looping.
        /// </summary>
        public override void PrepareTrackForPreview(bool looping, double? offsetFromPreviewPoint = null)
        {
            base.PrepareTrackForPreview(looping, offsetFromPreviewPoint);

            if (relay != null && !string.IsNullOrEmpty(md5Hash))
            {
                var clip = relay.GetCachedClipTrack(md5Hash);

                if (clip != null && ReferenceEquals(Track, clip))
                    clip.Looping = false;
            }
        }

        /// <summary>
        /// Preview-only beatmap: gameplay never runs against this instance, so no skin is ever resolved.
        /// </summary>
        protected internal override ISkin GetSkin() => null;

        /// <summary>
        /// Remote previews are interchangeable only for the same remote map — see <see cref="SourceKey"/>.
        /// Synthetic infos have null Files, so the base transfer-equality check would accept any two
        /// remote previews; this override rejects cross-map transfers.
        /// </summary>
        public override bool TryTransferTrack(WorkingBeatmap nextWorking)
        {
            if (nextWorking is RemoteCoopWorkingBeatmap other && other.SourceKey != SourceKey)
                return false;

            return base.TryTransferTrack(nextWorking);
        }

        public override Stream GetStream(string storagePath) => null;
    }
}