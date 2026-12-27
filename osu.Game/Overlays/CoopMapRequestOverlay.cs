// Copyright (c) ppy Pty Ltd <contact>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;
using osuTK;
using osuTK.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.Steam;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Recipient-side prompt for a free-mode map request (GOALS.md Part 2): when the peer asks this
    /// player to join the map they just selected, a centred panel appears with the map's metadata
    /// (title / artist / stars / length / mods) and Accept / Deny buttons. Accepting tells the session
    /// (which then triggers the mod-sync + download for that round); denying simply declines.
    /// </summary>
    public partial class CoopMapRequestOverlay : Container
    {
        private readonly SteamP2PSession session;

        private Container background;
        private OsuSpriteText titleText;
        private OsuSpriteText artistText;
        private OsuSpriteText metaText;
        private RoundedButton acceptButton;
        private DangerousRoundedButton denyButton;

        public CoopMapRequestOverlay(SteamP2PSession session)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));

            Anchor = Anchor.Centre;
            Origin = Anchor.Centre;
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            Child = background = new Container
            {
                AutoSizeAxes = Axes.Both,
                CornerRadius = 12,
                Masking = true,
                Colour = new Color4(20, 20, 30, 245),
                Child = new FillFlowContainer
                {
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 6),
                    Padding = new MarginPadding(20),
                    Children = new Drawable[]
                    {
                        new OsuSpriteText
                        {
                            Text = "Map Request",
                            Font = new FontUsage("trebuchetms", 12, "Bold"),
                            Colour = Color4.Gray,
                        },
                        titleText = new OsuSpriteText
                        {
                            Font = new FontUsage("trebuchetms", 20, "Bold"),
                            Colour = Color4.White,
                            MaxWidth = 420,
                        },
                        artistText = new OsuSpriteText
                        {
                            Font = new FontUsage("trebuchetms", 14),
                            Colour = Color4.LightGray,
                            MaxWidth = 420,
                        },
                        metaText = new OsuSpriteText
                        {
                            Font = new FontUsage("trebuchetms", 13),
                            Colour = new Color4(0.85f, 0.85f, 0.85f, 1f),
                            MaxWidth = 420,
                        },
                        new FillFlowContainer
                        {
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(10, 0),
                            Margin = new MarginPadding { Top = 10 },
                            Children = new Drawable[]
                            {
                                acceptButton = new RoundedButton
                                {
                                    Text = "Accept",
                                    Action = () => Schedule(onAccept),
                                },
                                denyButton = new DangerousRoundedButton
                                {
                                    Text = "Deny",
                                    Action = () => Schedule(onDeny),
                                },
                            },
                        },
                    },
                },
            };

            session.MapRequestReceived += onMapRequestReceived;
            session.MapRequestCancelled += onMapRequestCancelled;
            session.MapRequestDismissed += onMapRequestDismissed;
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            session.MapRequestReceived -= onMapRequestReceived;
            session.MapRequestCancelled -= onMapRequestCancelled;
            session.MapRequestDismissed -= onMapRequestDismissed;
        }

        private void onMapRequestReceived(CoopMapRequestInfo info) => Schedule(() => ShowRequest(info));

        private void onMapRequestCancelled() => Schedule(HideOverlay);

        // Bugfix (free-mode load deadlock): an unanswered prompt self-dismisses after the session's
        // incoming timeout — close the overlay so the player isn't left staring at a dead prompt.
        private void onMapRequestDismissed() => Schedule(HideOverlay);

        private void ShowRequest(CoopMapRequestInfo info)
        {
            titleText.Text = string.IsNullOrEmpty(info.Title) ? "(unknown title)" : info.Title;
            artistText.Text = info.Artist;

            var meta = string.Empty;

            if (!string.IsNullOrEmpty(info.DifficultyName))
                meta += info.DifficultyName;

            if (info.StarRating > 0)
                meta += string.IsNullOrEmpty(meta) ? $"★ {info.StarRating:0.00}" : $"  •  ★ {info.StarRating:0.00}";

            if (info.DurationMs > 0)
            {
                var ts = TimeSpan.FromMilliseconds(info.DurationMs);
                meta += string.IsNullOrEmpty(meta)
                    ? $"{ts.Minutes}:{ts.Seconds:00}"
                    : $"  •  {ts.Minutes}:{ts.Seconds:00}";
            }

            if (info.ModTypes != null && info.ModTypes.Count > 0)
            {
                var modNames = string.Join(" + ", info.ModTypes);
                meta += string.IsNullOrEmpty(meta) ? modNames : $"  •  {modNames}";
            }

            metaText.Text = meta;

            this.FadeIn(200, Easing.Out);
        }

        private void onAccept()
        {
            session.RespondToMapRequest(true);
            HideOverlay();
        }

        private void onDeny()
        {
            session.RespondToMapRequest(false);
            HideOverlay();
        }

        private void HideOverlay() => this.FadeOut(200, Easing.Out);
    }
}