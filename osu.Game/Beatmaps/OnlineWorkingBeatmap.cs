// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System.IO;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Online;
using osu.Game.Skinning;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Peersu!: 1:1 preview working beatmap for a host-selected map the client does not own locally.
    /// Streams the set's preview audio (b.ppy.sh) as the global track, shows the online cover as the
    /// background, and exposes the streamed metadata (title/artist/difficulty/stars) — all without
    /// downloading the .osz (zero automatic downloads while the host scrolls).
    /// </summary>
    /// <remarks>
    /// The underlying beatmap is empty, so gameplay must never start against this beatmap —
    /// <see cref="Screens.Select.SoloSongSelect"/> acquires the real map on start instead.
    /// </remarks>
    public class OnlineWorkingBeatmap : WorkingBeatmap
    {
        private readonly LargeTextureStore textures;
        private readonly ITrackStore trackStore;
        private readonly int beatmapSetOnlineID;

        public OnlineWorkingBeatmap(BeatmapInfo beatmapInfo, AudioManager audio, LargeTextureStore textures)
            : base(beatmapInfo, audio)
        {
            this.textures = textures;
            trackStore = audio.GetTrackStore(new TrustedDomainOnlineStore());
            beatmapSetOnlineID = beatmapInfo.BeatmapSet?.OnlineID ?? -1;
        }

        protected override IBeatmap GetBeatmap() => new Beatmap();

        public override Texture GetBackground()
        {
            if (beatmapSetOnlineID <= 0)
                return null;

            // Same online cover source the song-select mirror uses (OnlineBeatmapSetCover).
            return textures.Get($@"https://assets.ppy.sh/beatmaps/{beatmapSetOnlineID}/covers/cover@2x.jpg");
        }

        protected override Track GetBeatmapTrack()
        {
            if (beatmapSetOnlineID > 0)
            {
                try
                {
                    // Streaming preview mp3 from b.ppy.sh — same source the mirror's PreviewTrackManager uses.
                    var track = trackStore.Get($@"https://b.ppy.sh/preview/{beatmapSetOnlineID}.mp3");

                    if (track != null)
                    {
                        track.Looping = true;
                        return track;
                    }
                }
                catch
                {
                    // fall through to the virtual track
                }
            }

            return GetVirtualTrack();
        }

        protected internal override ISkin GetSkin() => null;

        public override Stream GetStream(string storagePath) => null;
    }
}