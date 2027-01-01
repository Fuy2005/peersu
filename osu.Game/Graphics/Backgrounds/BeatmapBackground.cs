// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Textures;
using osu.Game.Beatmaps;

namespace osu.Game.Graphics.Backgrounds
{
    public partial class BeatmapBackground : Background
    {
        public readonly WorkingBeatmap Beatmap;

        private readonly string fallbackTextureName;

        public BeatmapBackground(WorkingBeatmap beatmap, string fallbackTextureName = @"Backgrounds/bg1")
        {
            Beatmap = beatmap;
            this.fallbackTextureName = fallbackTextureName;
        }

        [BackgroundDependencyLoader]
        private void load(LargeTextureStore textures)
        {
            var background = Beatmap?.GetBackground();

            // Peersu! bugfix: a remote preview's square CDN cover crop-filled into a widescreen
            // over-zooms heavily horizontally (the "background over-zoomed for the mirrored player"
            // report). Skip it in favour of the neutral fallback — the correctly-framed relayed
            // thumbnail takes priority and triggers a background reload once it arrives.
            if (background != null && Beatmap is RemoteCoopWorkingBeatmap remoteCoop && remoteCoop.LastBackgroundIsCdnCover)
                background = null;

            Sprite.Texture = background ?? textures.Get(fallbackTextureName);

            // Peersu!: relayed thumbnails and remote covers carry arbitrary aspect ratios, but must frame
            // identically to vanilla full-resolution backgrounds — crop-to-fill (FillMode.Fill). Never
            // FillMode.Fit (letterboxes the image with side black bars) and never FillMode.Stretch (distorts
            // the aspect ratio). RelativeSizeAxes.Both / Anchor.Centre / Origin.Centre come from the base.
            Sprite.FillMode = FillMode.Fill;
        }

        public override bool Equals(Background other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;

            return other.GetType() == GetType()
                   && ((BeatmapBackground)other).Beatmap == Beatmap;
        }
    }
}
