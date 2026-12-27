// Copyright (c) ppy Pty Ltd <contact>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Logging;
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

        // Bugfix (overlay never appeared): Drawable.IsPresent is alpha-based, and UpdateSubTree() skips both
        // Scheduler tasks AND Update() while a drawable is invisible (Alpha <= ~0.0001). This component starts
        // at Alpha = 0, so the original Schedule(ShowRequest)-style show path could never run. Transforms still
        // process while invisible and session events fire on the update thread, so Show/Hide are invoked
        // directly from the event handlers below (no latching, no Update() override).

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
                                    // Button actions fire from input on the update thread — invoke directly (no Schedule).
                                    Action = onAccept,
                                },
                                denyButton = new DangerousRoundedButton
                                {
                                    Text = "Deny",
                                    Action = onDeny,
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

        // Diagnostic logs stay Verbose: OsuGame.forwardGeneralLogToNotifications posts every Important-level
        // entry as an on-screen error notification, which would double up over this overlay.
        private void onMapRequestReceived(CoopMapRequestInfo info)
        {
            Logger.Log($"Peersu!: overlay event MapRequestReceived fired for '{info?.Title ?? "(null)"}' — showing prompt.", level: LogLevel.Verbose);
            ShowRequest(info);
        }

        private void onMapRequestCancelled()
        {
            Logger.Log("Peersu!: overlay event MapRequestCancelled fired — hiding prompt.", level: LogLevel.Verbose);
            HideOverlay();
        }

        // Bugfix (free-mode load deadlock): an unanswered prompt self-dismisses after the session's
        // incoming timeout — close the overlay so the player isn't left staring at a dead prompt.
        private void onMapRequestDismissed()
        {
            Logger.Log("Peersu!: overlay event MapRequestDismissed fired — hiding prompt.", level: LogLevel.Verbose);
            HideOverlay();
        }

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

            Logger.Log($"Peersu!: recipient prompt is now SHOWING ('{info.Title}' — FadeIn started).", level: LogLevel.Verbose);
        }

        private void onAccept()
        {
            Logger.Log("Peersu!: overlay Accept clicked — responding accept to peer.", level: LogLevel.Verbose);
            session.RespondToMapRequest(true);
            HideOverlay();
        }

        private void onDeny()
        {
            Logger.Log("Peersu!: overlay Deny clicked — responding deny to peer.", level: LogLevel.Verbose);
            session.RespondToMapRequest(false);
            HideOverlay();
        }

        private void HideOverlay()
        {
            this.FadeOut(200, Easing.Out);
            Logger.Log("Peersu!: recipient prompt hidden (FadeOut started).", level: LogLevel.Verbose);
        }
    }
}