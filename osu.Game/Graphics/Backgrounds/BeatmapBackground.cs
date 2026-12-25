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
            Sprite.Texture = background ?? textures.Get(fallbackTextureName);

            // Peersu!: remote preview covers and relayed thumbnails carry arbitrary aspect ratios —
            // fit them inside the fullscreen area instead of the vanilla crop-to-fill so they don't
            // appear zoomed in. Local beatmaps keep the vanilla cropped fill.
            Sprite.FillMode = background != null && Beatmap is RemoteCoopWorkingBeatmap ? FillMode.Fit : FillMode.Fill;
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
