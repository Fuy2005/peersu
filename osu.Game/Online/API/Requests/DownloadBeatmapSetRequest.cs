// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.IO.Network;
using osu.Game.Beatmaps;

namespace osu.Game.Online.API.Requests
{
    public class DownloadBeatmapSetRequest : ArchiveDownloadRequest<IBeatmapSetInfo>
    {
        private readonly bool noVideo;

        /// <summary>
        /// Peersu: index into <see cref="BeatmapMirrorChain.Mirrors"/> for the mirror currently being tried.
        /// Official bancho is never contacted for downloads.
        /// </summary>
        public int MirrorIndex { get; set; }

        public DownloadBeatmapSetRequest(IBeatmapSetInfo set, bool noVideo)
            : base(set)
        {
            this.noVideo = noVideo;
        }

        protected override WebRequest CreateWebRequest()
        {
            var req = base.CreateWebRequest();
            req.Timeout = 60000;
            return req;
        }

        protected override string FileExtension => ".osz";

        protected override string Target => $@"beatmapsets/{Model.OnlineID}/download{(noVideo ? "?noVideo=1" : "")}";

        /// <summary>
        /// Peersu: download from the community mirror chain instead of bancho.
        /// </summary>
        protected override string Uri => $@"{BeatmapMirrorChain.Mirrors[MirrorIndex]}{Model.OnlineID}";

        /// <summary>
        /// Peersu: mirrors are public; allow downloading while not logged in.
        /// </summary>
        public override bool RequiresAuthentication => false;
    }
}
