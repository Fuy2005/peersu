// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Game.Graphics.Sprites;

namespace osu.Game.Overlays.BeatmapSet.Scores
{
    public partial class NotLoggedInPlaceholder : Container
    {
        public NotLoggedInPlaceholder()
        {
            AutoSizeAxes = Axes.Both;
            Child = new OsuSpriteText
            {
                Text = "You must be logged in to access this feature",
            };
        }
    }
}
