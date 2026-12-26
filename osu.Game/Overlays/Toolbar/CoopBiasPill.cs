// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Graphics.UserInterface;
using osu.Game.Online.Steam;

namespace osu.Game.Overlays.Toolbar
{
    /// <summary>
    /// Peersu!'s top-bar quick-access latency-bias pill (GOALS.md Part 4).
    /// A single rounded pill button showing the currently selected latency bias mode with a ChevronDown
    /// icon — no separate "Bias:" label, so it reads cleanly as [ (selected option) ▾ ]. While a co-op
    /// session is active the host can click the pill to pick Balanced / Aim-Biased / Tap-Biased; the
    /// choice goes through <see cref="SteamP2PSession.SetSyncBias"/> (MSG_SYNC_BIAS broadcast to the
    /// peer) and stays in sync with the Settings → Peersu dropdown, which binds the same
    /// <see cref="SteamP2PSession.SyncBias"/> value. Clients see a read-only mirror of the host's
    /// mode and cannot open the menu.
    /// </summary>
    public partial class CoopBiasPill : Container
    {
        private const float pill_height = 24;

        // The pill is now the capsule itself (the standalone "Bias:" label was removed), so this is the
        // capsule width only — the same 108px that fit "Aim-Biased" + chevron + padding in run 4.
        private const float total_width = 108;

        [Resolved(canBeNull: true)]
        private SteamP2PSession session { get; set; }

        private bool shown;
        private CoopBiasDropdown biasDropdown;

        public CoopBiasPill()
        {
            // Start collapsed (Width 0 + Alpha 0) so the toolbar has no gap before a session exists —
            // same width-based collapse + InvalidateParentAutoSize pattern as CoopRoleSwitch /
            // CoopTransferHostButton. Never use Show()/Hide() here (Hide expires the lifetime —
            // run 2 regression).
            Width = 0;
            Height = pill_height;
            Alpha = 0;
            Margin = new MarginPadding { Top = (Toolbar.HEIGHT - pill_height) / 2 };

            Children = new Drawable[]
            {
                biasDropdown = new CoopBiasDropdown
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

            // Seed the pill with the session's current mode, then mirror every later change (host
            // pick via Current, or MSG_SYNC_BIAS from the peer via SyncBias) so the pill header,
            // menu selection and the Settings dropdown all agree — same wiring as the
            // PeersuConnectionSettings SyncBias dropdown.
            // Current must stay enabled on the client too: the mirror subscriber below writes the host's
            // value into it on every received MSG_SYNC_BIAS. An earlier revision disabled it to "lock" the
            // peer's pill, which made that mirror write throw "Can not set value ... as bindable is
            // disabled" inside the session's receive pump — the host's bias never landed. Client-side
            // read-only is enforced via SetHeaderClickable(false) (menu never opens) + the IsHost guard in
            // onBiasChanged (mirrored writes never echo back).
            biasDropdown.Current.Value = session.SyncBias.Value;
            biasDropdown.SetHeaderClickable(session.IsHost);

            biasDropdown.Current.ValueChanged += value => onBiasChanged(value.NewValue);
            session.SyncBias.ValueChanged += value => biasDropdown.Current.Value = value.NewValue;

            session.State.BindValueChanged(_ => updateVisibility(), false);
            session.IsHostBindable.BindValueChanged(_ => updateHostState(), false);

            updateVisibility();
            updateHostState();
        }

        protected override void Update()
        {
            base.Update();

            // Poll IsCoopSessionActive (plain bool, not bindable) like CoopTransferHostButton so the
            // pill hides the moment the session ends and returns when it starts.
            updateVisibility();
        }

        private void onBiasChanged(CoopSyncBias newBias)
        {
            // Only the host's choice propagates: SetSyncBias stores the value and broadcasts
            // MSG_SYNC_BIAS to the peer. Client-side Current changes come from the mirror handler
            // above and must never echo back.
            if (session == null || !session.IsCoopSessionActive || !session.IsHost)
                return;

            // Already in sync (initial seeding or a mirrored update) — nothing to send.
            if (newBias == session.SyncBias.Value)
                return;

            session.SetSyncBias(newBias);
        }

        private void updateHostState()
        {
            if (biasDropdown == null || session == null)
                return;

            // Read-only for clients: the pill header refuses clicks outright, so the menu never opens
            // (Current stays enabled on purpose — see the mirror-subscriber note in load()).
            biasDropdown.SetHeaderClickable(session.IsHost);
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
        /// Notifies the toolbar's auto-sizing ancestors that this control's slot width changed —
        /// Width alone doesn't re-measure the toolbar's FillFlowContainers (see CoopTransferHostButton
        /// for the full rationale; run 3's invisible-button bug came from missing this).
        /// </summary>
        private void InvalidateParentAutoSize()
        {
            for (Drawable d = this; d != null; d = d.Parent)
                d.Invalidate(Invalidation.RequiredParentSizeToFit);
        }

        private partial class CoopBiasDropdown : OsuDropdown<CoopSyncBias>
        {
            private CoopBiasDropdownHeader header;

            public CoopBiasDropdown()
            {
                // Order matches GOALS.md: Balanced, Aim-Biased, Tap-Biased.
                Items = new[] { CoopSyncBias.Balanced, CoopSyncBias.AimBias, CoopSyncBias.TapBias };
            }

            /// <summary>
            /// Feeds both the menu entries and the pill header text (the framework renders the header
            /// label from the selected item's text) — e.g. CoopSyncBias.AimBias → "Aim-Biased".
            /// </summary>
            protected override LocalisableString GenerateItemText(CoopSyncBias item) => item switch
            {
                CoopSyncBias.Balanced => "Balanced",
                CoopSyncBias.AimBias => "Aim-Biased",
                CoopSyncBias.TapBias => "Tap-Biased",
                _ => item.ToString(),
            };

            protected override DropdownHeader CreateHeader() => header = new CoopBiasDropdownHeader();

            public void SetHeaderClickable(bool clickable)
            {
                if (header != null)
                    header.Clickable = clickable;
            }

            /// <summary>
            /// Pill-button styling on top of the base OsuDropdownHeader: a rounded 24px capsule with
            /// the selected option's text on the left and the ChevronDown icon on the right (both
            /// provided by the base class). <see cref="Clickable"/> is flipped off for non-host
            /// clients so the menu can never open for them.
            /// </summary>
            private partial class CoopBiasDropdownHeader : OsuDropdownHeader
            {
                public CoopBiasDropdownHeader()
                {
                    Height = pill_height;
                    CornerRadius = pill_height / 2;
                    Margin = new MarginPadding();
                    Foreground.Padding = new MarginPadding { Left = 10, Right = 8 };

                    // The base header's text/chevron grid is auto-sized; centre it vertically inside
                    // the shorter capsule (the base relies on height 40 ≈ grid height for this).
                    if (Foreground.Child is GridContainer grid)
                    {
                        grid.Anchor = Anchor.Centre;
                        grid.Origin = Anchor.Centre;
                    }
                }

                /// <summary>False for the non-host peer — clicks are swallowed, menu stays closed.</summary>
                public bool Clickable { get; set; } = true;

                protected override bool OnClick(ClickEvent e)
                {
                    if (!Clickable)
                        return false;

                    return base.OnClick(e);
                }
            }
        }
    }
}