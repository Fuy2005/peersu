// Copyright. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Online.Steam;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays.Toolbar
{
    /// <summary>
    /// Peersu!'s per-session song-select mode pill (GOALS.md Part 1). A rounded dropdown showing the
    /// local <see cref="CoopSongSelectMode"/> (Free / Mirrored) with a ChevronDown icon, sitting next to
    /// the <see cref="CoopBiasPill"/> in the toolbar while a co-op session is active.
    /// <para>
    /// Mutual exclusion: a player may only switch to <see cref="CoopSongSelectMode.Mirrored"/> while the
    /// peer is in <see cref="CoopSongSelectMode.Free"/>. If the peer is already mirroring this player, the
    /// Mirrored option is unavailable — the pill greys out and shows a tooltip explaining the peer is
    /// currently mirroring them. Switching back to Free is always allowed, and every change goes through
    /// <see cref="SteamP2PSession.SetSongSelectMode"/> (MSG_SONG_SELECT_MODE, reliable) so both sides agree
    /// on who drives and who mirrors.
    /// </para>
    /// </summary>
    public partial class CoopSongSelectModePill : Container
    {
        private const float pill_height = 24;

        // Same capsule width as the bias pill — comfortably fits "Mirrored" + chevron + padding.
        private const float total_width = 108;

        [Resolved(canBeNull: true)]
        private SteamP2PSession session { get; set; }

        private bool shown;
        private CoopSongSelectModeDropdown modeDropdown;

        public CoopSongSelectModePill()
        {
            // Start collapsed (Width 0 + Alpha 0) so the toolbar has no gap before a session exists —
            // same width-based collapse + InvalidateParentAutoSize pattern as CoopBiasPill/CoopRoleSwitch.
            // Never use Show()/Hide() here (Hide expires the lifetime).
            Width = 0;
            Height = pill_height;
            Alpha = 0;
            Margin = new MarginPadding { Top = (Toolbar.HEIGHT - pill_height) / 2 };

            Children = new Drawable[]
            {
                modeDropdown = new CoopSongSelectModeDropdown
                {
                    // Top-left anchored on purpose: the dropdown's height includes the (invisible but
                    // present) menu below the header, so centring it would lift the header out of the
                    // toolbar. Header fills the 24px pill row; the menu drops below when opened.
                    Anchor = Anchor.TopLeft,
                    Origin = Anchor.TopLeft,
                    Width = total_width,
                },
            };
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            if (session == null)
                return;

            // Seed the pill with the local mode, then mirror every later change (a local pick via Current,
            // or MSG_SONG_SELECT_MODE from the peer via LocalSongSelectMode) so the header, the menu
            // selection and any future Settings binding all agree.
            modeDropdown.Current.Value = session.LocalSongSelectMode.Value;

            modeDropdown.Current.ValueChanged += value => onModeChanged(value.NewValue);
            session.LocalSongSelectMode.ValueChanged += value => modeDropdown.Current.Value = value.NewValue;
            session.PeerSongSelectMode.ValueChanged += _ => updateEnabledState();
            session.State.BindValueChanged(_ =>
            {
                updateVisibility();
                updateEnabledState();
            }, false);

            updateVisibility();
            updateEnabledState();
        }

        protected override void Update()
        {
            base.Update();

            // Poll IsCoopSessionActive (plain bool, not bindable) so the pill hides the moment the session
            // ends and returns when it starts.
            updateVisibility();
        }

        private void onModeChanged(CoopSongSelectMode newMode)
        {
            if (session == null || !session.IsCoopSessionActive)
                return;

            // Already in sync (initial seeding or a mirrored update from the peer) — nothing to send.
            if (newMode == session.LocalSongSelectMode.Value)
                return;

            // Mutual-exclusion safety net: if the peer is already mirroring us, Mirrored is unavailable.
            // Revert the header instead of sending an invalid request (SetSongSelectMode also guards).
            if (newMode == CoopSongSelectMode.Mirrored && session.PeerSongSelectMode.Value == CoopSongSelectMode.Mirrored)
            {
                modeDropdown.Current.Value = session.LocalSongSelectMode.Value;
                return;
            }

            session.SetSongSelectMode(newMode);
        }

        /// <summary>
        /// Mirrored is only selectable while the peer is Free. When the peer is mirroring us the pill is
        /// greyed out and non-clickable (with a tooltip explaining why); Free stays reachable either way.
        /// </summary>
        private void updateEnabledState()
        {
            if (modeDropdown == null || session == null || !session.IsCoopSessionActive)
                return;

            bool mirroredAvailable = session.PeerSongSelectMode.Value != CoopSongSelectMode.Mirrored;
            modeDropdown.SetHeaderState(mirroredAvailable, !mirroredAvailable);
        }

        private void updateVisibility()
        {
            bool shouldShow = session != null && session.IsCoopSessionActive;

            if (shouldShow == shown)
                return;

            shown = shouldShow;

            if (shouldShow)
            {
                Width = total_width;
                InvalidateParentAutoSize();
                this.FadeIn(150, Easing.OutQuint);
            }
            else
            {
                this.FadeOut(150, Easing.OutQuint);
                Scheduler.AddDelayed(() =>
                {
                    if (!shown)
                    {
                        Width = 0;
                        InvalidateParentAutoSize();
                    }
                }, 150);
            }
        }

        /// <summary>
        /// A Width change only emits DrawSize invalidation, which auto-sizing containers ignore — this
        /// nudges every ancestor to re-measure so the expanded/collapsed pill gets a layout slot.
        /// </summary>
        private void InvalidateParentAutoSize()
        {
            for (Drawable d = this; d != null; d = d.Parent)
                d.Invalidate(Invalidation.RequiredParentSizeToFit);
        }

        private partial class CoopSongSelectModeDropdown : OsuDropdown<CoopSongSelectMode>
        {
            private CoopSongSelectModeDropdownHeader header;

            public CoopSongSelectModeDropdown()
            {
                // GOALS.md order: Free first (default), Mirrored second.
                Items = new[] { CoopSongSelectMode.Free, CoopSongSelectMode.Mirrored };
            }

            /// <summary>Feeds both the menu entries and the pill header text.</summary>
            protected override LocalisableString GenerateItemText(CoopSongSelectMode item) => item switch
            {
                CoopSongSelectMode.Free => "Free",
                CoopSongSelectMode.Mirrored => "Mirrored",
                _ => item.ToString(),
            };

            protected override DropdownHeader CreateHeader() => header = new CoopSongSelectModeDropdownHeader();

            /// <summary>
            /// <paramref name="clickable"/> gates whether the menu can open; <paramref name="dimmed"/>
            /// greys the capsule and arms the explanatory tooltip (used when Mirrored is unavailable).
            /// </summary>
            public void SetHeaderState(bool clickable, bool dimmed)
            {
                if (header == null)
                    return;

                header.Clickable = clickable;
                header.Dimmed = dimmed;
                header.Alpha = dimmed ? 0.45f : 1f;
            }

            private partial class CoopSongSelectModeDropdownHeader : OsuDropdownHeader, IHasCustomTooltip<string>
            {
                public CoopSongSelectModeDropdownHeader()
                {
                    Height = pill_height;
                    CornerRadius = pill_height / 2;
                    Margin = new MarginPadding();
                    Foreground.Padding = new MarginPadding { Left = 10, Right = 8 };

                    // The base header's text/chevron grid is auto-sized; centre it inside the 24px capsule.
                    if (Foreground.Child is GridContainer grid)
                    {
                        grid.Anchor = Anchor.Centre;
                        grid.Origin = Anchor.Centre;
                    }
                }

                /// <summary>False while Mirrored is unavailable — clicks are swallowed, the menu stays closed.</summary>
                public bool Clickable { get; set; } = true;

                /// <summary>True while the peer is mirroring us (Mirrored unavailable) — greys the pill + tooltip.</summary>
                public bool Dimmed { get; set; }

                public ITooltip<string> GetCustomTooltip() => new SongSelectModeTooltip();

                public string TooltipContent => Dimmed
                    ? "The other player is currently mirroring your song select — Mirrored unlocks when they switch back to Free."
                    : null;

                protected override bool OnClick(ClickEvent e)
                {
                    if (!Clickable)
                        return false;

                    return base.OnClick(e);
                }
            }

            /// <summary>Minimal single-line tooltip, modelled on the existing DateTooltip.</summary>
            private partial class SongSelectModeTooltip : VisibilityContainer, ITooltip<string>
            {
                private readonly OsuSpriteText text;
                private readonly Box background;

                public SongSelectModeTooltip()
                {
                    AutoSizeAxes = Axes.Both;
                    Masking = true;
                    CornerRadius = 5;

                    Children = new Drawable[]
                    {
                        background = new Box
                        {
                            RelativeSizeAxes = Axes.Both,
                            Colour = new Color4(0.12f, 0.12f, 0.12f, 0.92f),
                        },
                        text = new OsuSpriteText
                        {
                            Font = OsuFont.GetFont(size: 12),
                            Padding = new MarginPadding(10),
                            Anchor = Anchor.Centre,
                            Origin = Anchor.Centre,
                        },
                    };
                }

                protected override void PopIn() => this.FadeIn(200, Easing.OutQuint);
                protected override void PopOut() => this.FadeOut(200, Easing.OutQuint);

                public void SetContent(string content) => text.Text = content;

                public void Move(Vector2 pos) => Position = pos;
            }
        }
    }
}