// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.

#nullable disable

using System.IO;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Online.Steam;
using osu.Game.Skinning;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Peersu! 1:1 preview working beatmap for a host-selected map the client does not own locally.
    /// Background and preview audio come from two sources depending on the map's online status:
    /// <list type="bullet">
    /// <item><description><c>OnlineID &gt; 0</c> — the osu! CDN cover (<c>assets.ppy.sh</c>, best variant
    /// available) first, then — when no CDN cover resolves but the host owns the map — a relayed thumbnail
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
        /// Updates the md5 this preview resolves relay assets against. Difficulty switches within the same
        /// set reuse the set-level preview instance while the beatmap md5 changes.
        /// </summary>
        public void UpdateMd5(string md5Hash)
        {
            this.md5Hash = md5Hash ?? string.Empty;
            BeatmapInfo.MD5Hash = this.md5Hash;
        }

        protected override IBeatmap GetBeatmap() => new Beatmap();

        public override Texture GetBackground()
        {
            // 1. online CDN cover (online sets only) — no relay round-trip needed when the CDN has it.
            if (beatmapSetOnlineID > 0)
            {
                foreach (string variant in cdnCoverVariants)
                {
                    var texture = tryLoadCdnCover(variant);

                    if (texture != null)
                        return texture;
                }
            }

            // 2. relayed thumbnail (local-only maps, and CDN-missing fallback).
            if (!string.IsNullOrEmpty(md5Hash) && relay != null)
            {
                var thumbnail = relay.GetCachedThumbnail(md5Hash);

                if (thumbnail != null)
                    return thumbnail;

                // ask the host for one (no-op when already cached, in-flight, or not a client).
                relay.RequestThumbnail(md5Hash);
            }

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

        protected override Track GetBeatmapTrack()
        {
            // Relayed preview clip (pre-cut at the host's PreviewTime, looped like a vanilla song-select preview).
            if (!string.IsNullOrEmpty(md5Hash) && relay != null)
            {
                var clip = relay.GetCachedClipTrack(md5Hash);

                if (clip != null)
                {
                    clip.Looping = true;
                    return clip;
                }
            }

            // No relayed clip yet — return null so WorkingBeatmap.LoadTrack() falls back to the
            // virtual preview track; the mirror never blocks on the network.
            return null;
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