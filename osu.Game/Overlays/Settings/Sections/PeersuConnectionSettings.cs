// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System.Collections.Generic;
using System;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.Steam;
using osu.Game.Overlays.Settings;
using osuTK;
using Steamworks;

namespace osu.Game.Overlays.Settings.Sections
{
    /// <summary>
    /// Peersu! settings tab content, grouped top to bottom as:
    /// General settings, a short gap, Connect (Host/Join over the Steam P2P session),
    /// a short gap, and the OAuth login block at the bottom.
    /// </summary>
    public partial class PeersuConnectionSettings : FillFlowContainer
    {
        [Resolved(canBeNull: true)]
        private SteamP2PSession session { get; set; }

        [Resolved(canBeNull: true)]
        private IAPIProvider api { get; set; }

        [Resolved]
        private OsuConfigManager config { get; set; }

        [Resolved(canBeNull: true)]
        private OsuGame game { get; set; }

        private PlaceholderSettingsTextBox displayNameItem;
        private OsuSpriteText osuAccountStatusText;
        private OsuSpriteText oauthFeedbackText;
        private Container oauthInstructionsRow;
        private LinkFlowContainer oauthInstructions;
        private RoundedButton signInButton;
        private OsuSpriteText statusText;
        private OsuSpriteText steamIdentityText;
        private SettingsCheckbox lanModeItem;
        private FillFlowContainer buttonFlow;
        private RoundedButton hostButton;
        private RoundedButton joinButton;
        private RoundedButton copyButton;
        private RoundedButton disconnectButton;
        private MaskedRoomCodeBox roomCodeBox;
        private ClickableContainer eyeToggle;
        private SpriteIcon eyeIcon;
        private string steamIdentityTextValue;
        private Bindable<bool> lanModeBindable;

        /// <summary>
        /// Set when the Host button is clicked, so the Connecting state can tell "generating a room code"
        /// apart from "joining a lobby" (both run through <see cref="SteamSessionState.Connecting"/>).
        /// Cleared whenever the session returns to Idle.
        /// </summary>
        private bool hostCodeRequested;

        public PeersuConnectionSettings()
        {
            RelativeSizeAxes = Axes.X;
            AutoSizeAxes = Axes.Y;
            Direction = FillDirection.Vertical;
            Spacing = new Vector2(0, 8);
            Padding = SettingsPanel.CONTENT_PADDING;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            // ── General ─────────────────────────────────────────────────────────────────────────
            AddInternal(new OsuSpriteText
            {
                Text = "General",
                Font = OsuFont.GetFont(size: 20),
                Margin = new MarginPadding { Top = 4 },
            });

            AddInternal(displayNameItem = new PlaceholderSettingsTextBox(getDefaultDisplayName())
            {
                LabelText = "Display name",
                Current = config.GetBindable<string>(OsuSetting.PeersuDisplayName),
            });

            var showPeerCursorItem = new SettingsCheckbox
            {
                LabelText = "Show peer menu cursor",
            };
            showPeerCursorItem.Current = config.GetBindable<bool>(OsuSetting.PeersuShowPeerMenuCursor);
            AddInternal(showPeerCursorItem);

            var showPingCounterItem = new SettingsCheckbox
            {
                LabelText = "Show ping counter",
            };
            showPingCounterItem.Current = config.GetBindable<bool>(OsuSetting.PeersuShowPingCounter);
            AddInternal(showPingCounterItem);

            // Peersu!: dims the gameplay cursor on the Aim-biased / Balanced Tap client (there the drawn cursor is the
            // network-injected Aimer position). 0–100%, applied live by CoopInputBridge during co-op rounds.
            AddInternal(new SettingsItemV2(new FormSliderBar<float>
            {
                Caption = "Cursor opacity for tapping in Aim-biased and Balanced modes",
                Current = config.GetBindable<float>(OsuSetting.PeersuAimBiasTapperCursorOpacity),
                KeyboardStep = 0.01f,
                DisplayAsPercentage = true,
            }));

            lanModeBindable = config.GetBindable<bool>(OsuSetting.PeersuLanMode);
            AddInternal(lanModeItem = new SettingsCheckbox
            {
                LabelText = "Enable LAN connection",
                Current = lanModeBindable,
            });

            AddInternal(new Container { Height = 16 });

            // ── Connect ─────────────────────────────────────────────────────────────────────────
            if (session != null)
            {
                AddInternal(new OsuSpriteText
                {
                    Text = "Connection",
                    Font = OsuFont.GetFont(size: 20),
                    Margin = new MarginPadding { Top = 4 },
                });

                string identity;
                try
                {
                    var steamId = SteamClient.SteamId;
                    identity = steamId == 0
                        ? "Steam not initialised (is Steam running and logged in on this machine?)"
                        : "Steam connected";
                }
                catch
                {
                    identity = "Steam unavailable";
                }

                steamIdentityTextValue = identity;

                AddInternal(steamIdentityText = new OsuSpriteText
                {
                    RelativeSizeAxes = Axes.X,
                    Text = lanModeBindable.Value ? "LAN" : steamIdentityTextValue,
                });

                AddInternal(statusText = new OsuSpriteText
                {
                    RelativeSizeAxes = Axes.X,
                    Text = "…",
                });

                // RoundedButton does not auto-size its width to the text — it must be told to
                // fill the flow container (same as every other RoundedButton usage in the game).
                // Membership of the toggleable buttons (Copy code / Disconnect) is managed in
                // updateButtonMembership: a hidden (alpha-0) drawable would still reserve its row
                // inside the flow container, so they are detached/reattached instead.
                buttonFlow = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, 8),
                };

                hostButton = new RoundedButton
                {
                    RelativeSizeAxes = Axes.X,
                    Text = "Host",
                    Action = () =>
                    {
                        hostCodeRequested = true;
                        session.Host();
                    },
                };
                joinButton = new RoundedButton
                {
                    RelativeSizeAxes = Axes.X,
                    Text = "Join",
                    Action = () =>
                    {
                        hostCodeRequested = false;
                        session.Join(roomCodeBox.Text);
                    },
                };
                copyButton = new RoundedButton
                {
                    RelativeSizeAxes = Axes.X,
                    Text = "Copy code",
                    Action = () => game?.CopyToClipboard(session.RoomCode.Value),
                };
                disconnectButton = new RoundedButton
                {
                    RelativeSizeAxes = Axes.X,
                    Text = "Disconnect",
                    Action = () => session.Leave(),
                };

                AddInternal(buttonFlow);

                roomCodeBox = new MaskedRoomCodeBox
                {
                    RelativeSizeAxes = Axes.X,
                    PlaceholderText = "Enter room code…",
                };

                eyeIcon = new SpriteIcon
                {
                    Anchor = Anchor.Centre,
                    Origin = Anchor.Centre,
                    Size = new Vector2(16),
                    // slash-through eye == characters hidden (the box starts masked)
                    Icon = FontAwesome.Solid.EyeSlash,
                };

                // eye toggle sits on top of the text box's right edge to show/hide the typed code
                eyeToggle = new ClickableContainer
                {
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    Size = new Vector2(32, 32),
                    Margin = new MarginPadding { Right = 4 },
                    Action = toggleCodeVisibility,
                };
                eyeToggle.Add(eyeIcon);

                var codeRow = new Container
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                };
                codeRow.Add(roomCodeBox);
                codeRow.Add(eyeToggle);
                AddInternal(codeRow);

                // No sync-bias setting here: every session starts from Balanced (the in-game toolbar pill
                // is the only bias control). No host-only gating anywhere.

                session.SetLanMode(lanModeBindable.Value);
                lanModeBindable.BindValueChanged(e => Schedule(() =>
                {
                    session.SetLanMode(e.NewValue);
                    updateVisibility();
                }));

                // State/RoomCode fire from Steam callback threads — marshal UI updates to the update thread.
                session.State.BindValueChanged(_ => Schedule(updateVisibility), true);
                session.RoomCode.BindValueChanged(_ => Schedule(updateVisibility), true);

                // Peersu!: apply the initial state synchronously here. The Schedule()-based bindings above
                // only deliver their initial run once the drawable is in the hierarchy (and Schedule during
                // load can be dropped entirely), which left Copy Room Code / Leave Session visible and the
                // status text stale on a cold start until the first state change (e.g. after host + leave).
                updateVisibility();

                AddInternal(new Container { Height = 16 });
            }

            // ── OAuth login (bottom of the tab) ─────────────────────────────────────────────────
            AddInternal(new OsuSpriteText
            {
                Text = "OAuth login",
                Font = OsuFont.GetFont(size: 20),
                Margin = new MarginPadding { Top = 4 },
            });

            AddInternal(makeTextSetting("OAuth client ID", OsuSetting.PeersuOAuthClientId));

            var secretItem = new SecretSettingsItem
            {
                LabelText = "OAuth client secret (stored locally only).",
            };
            secretItem.Current = config.GetBindable<string>(OsuSetting.PeersuOAuthClientSecret);
            AddInternal(secretItem);

            // osu! account sign-in state (scores / personal bests are tied to the signed-in account).
            AddInternal(osuAccountStatusText = new OsuSpriteText
            {
                RelativeSizeAxes = Axes.X,
                Text = "…",
            });

            AddInternal(signInButton = new RoundedButton
            {
                RelativeSizeAxes = Axes.X,
                Text = "Sign in with osu!",
                Action = () => api?.BeginPeersuOAuthLogin(),
            });

            oauthInstructions = new LinkFlowContainer(text => text.Font = OsuFont.GetFont(size: 13))
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Margin = new MarginPadding { Top = 4 },
            };
            oauthInstructions.AddText("To sign in, go to ");
            oauthInstructions.AddLink("osu! account settings", "https://osu.ppy.sh/home/account/edit");
            oauthInstructions.AddText(", scroll down to OAuth, and register a new OAuth application with the Callback URL: ");
            oauthInstructions.AddArbitraryDrawable(new CopyableCallbackLink(
                PeersuOAuthCallback.RedirectUri,
                () => game?.CopyToClipboard(PeersuOAuthCallback.RedirectUri)));
            oauthInstructions.AddText(". Then enter the client ID and secret above and click sign in.");

            AddInternal(oauthInstructionsRow = new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
            });

            AddInternal(oauthFeedbackText = new OsuSpriteText
            {
                RelativeSizeAxes = Axes.X,
                Text = string.Empty,
            });

            if (api != null)
            {
                api.OAuthLoginFeedback.BindValueChanged(f => oauthFeedbackText.Text = f.NewValue ?? string.Empty, true);
                api.LocalUser.ValueChanged += onOsuAccountChanged;
                api.State.ValueChanged += onAPIStateChanged;
            }

            updateOsuAccountStatus();
        }

        private void updateVisibility()
        {
            if (session == null)
                return;

            bool lanMode = session.LanMode;
            var state = session.State.Value;
            string roomCode = session.RoomCode.Value;

            steamIdentityText.Text = lanMode ? "LAN" : steamIdentityTextValue;
            roomCodeBox.PlaceholderText = lanMode ? "Enter IP address…" : "Enter room code…";
            copyButton.Text = lanMode ? "Copy IP" : "Copy code";

            // Peersu!: exact status strings — no filler words.
            statusText.Text = state switch
            {
                SteamSessionState.Unavailable => "Steam is unavailable — peer-to-peer co-op is disabled.",
                SteamSessionState.Idle => string.Empty,
                SteamSessionState.Connecting => hostCodeRequested ? (lanMode ? "Starting listener" : "Generating code") : "Connecting...",
                SteamSessionState.Hosting => string.IsNullOrEmpty(roomCode) ? (lanMode ? "Starting listener" : "Generating code") : "Ready to connect",
                SteamSessionState.Connected => "Connected",
                _ => string.Empty,
            };

            if (state == SteamSessionState.Idle)
                hostCodeRequested = false;

            // place the generated room code into the input box once hosting is live (the code can land
            // while the state is still Connecting, so this runs on every state/code change); clear it
            // again when the session ends so a stale code never leaks into the next join.
            if (!string.IsNullOrEmpty(roomCode) && state is SteamSessionState.Hosting or SteamSessionState.Connected)
            {
                if (roomCodeBox.Text != roomCode)
                    roomCodeBox.Text = roomCode;
            }
            else if (string.IsNullOrEmpty(roomCode) && state == SteamSessionState.Idle && roomCodeBox.Text.Length > 0)
            {
                roomCodeBox.Text = string.Empty;
            }

            bool idle = state == SteamSessionState.Idle;
            bool canToggleLan = state is SteamSessionState.Idle or SteamSessionState.Unavailable;

            lanModeBindable.Disabled = !canToggleLan;
            hostButton.Enabled.Value = idle;
            joinButton.Enabled.Value = idle;
            // the text box has no disabled state; dim it instead and rely on the state guard in Join().
            roomCodeBox.Alpha = idle ? 1f : 0.4f;
            eyeToggle.Alpha = idle ? 1f : 0.4f;

            updateButtonMembership(state, roomCode);
        }

        /// <summary>
        /// Keeps the button flow showing exactly the buttons the current state calls for, in the canonical
        /// order Host, Join, Copy code, Disconnect. Drawables are detached/reattached rather than hidden —
        /// a hidden (alpha-0) drawable would still reserve its row inside the flow container.
        /// </summary>
        private void updateButtonMembership(SteamSessionState state, string roomCode)
        {
            var desired = new List<RoundedButton>();

            // default view: Host + Join (dimmed when Steam is unavailable); both disappear once in a session.
            if (state is SteamSessionState.Idle or SteamSessionState.Unavailable)
            {
                desired.Add(hostButton);
                desired.Add(joinButton);
            }

            // Copy only makes sense when there is an actual room code to copy — and only while HOSTING:
            // the joined peer never gets the Copy code button. Disconnect is appended last, so it always
            // sits below every other button in the flow.
            if (!string.IsNullOrEmpty(roomCode) && state == SteamSessionState.Hosting)
                desired.Add(copyButton);

            // Disconnect is offered for the whole lifetime of a session (Connecting included).
            if (state is SteamSessionState.Connecting or SteamSessionState.Hosting or SteamSessionState.Connected)
                desired.Add(disconnectButton);

            // Rebuild the flow in the canonical order above (Disconnect always last) — detach/reattach
            // rather than hide, since a hidden (alpha-0) drawable would still reserve its row.
            var previouslyPresent = new HashSet<RoundedButton>(buttonFlow.Children.OfType<RoundedButton>());

            foreach (var button in buttonFlow.Children.ToArray())
                buttonFlow.Remove(button, false);

            foreach (var button in desired)
            {
                buttonFlow.Add(button);

                if (!previouslyPresent.Contains(button))
                {
                    button.Alpha = 0f;
                    button.FadeIn(150);
                }
            }
        }

        private void toggleCodeVisibility()
        {
            roomCodeBox.ToggleMasked();
            // slash-through eye == characters hidden, open eye == characters visible
            eyeIcon.Icon = roomCodeBox.Masked ? FontAwesome.Solid.EyeSlash : FontAwesome.Solid.Eye;
        }

        private string getDefaultDisplayName()
        {
            if (api?.IsLoggedIn == true && api.LocalUser.Value is APIMe me && !string.IsNullOrWhiteSpace(me.Username))
                return me.Username;

            try
            {
                if (SteamClient.SteamId != 0 && !string.IsNullOrWhiteSpace(SteamClient.Name))
                    return SteamClient.Name;
            }
            catch
            {
            }

            return "User";
        }

        private void updateOsuAccountStatus()
        {
            if (osuAccountStatusText == null || api == null)
                return;

            bool signedIn = api.IsLoggedIn && api.LocalUser.Value is APIMe;
            osuAccountStatusText.Text = signedIn && api.LocalUser.Value is APIMe me
                ? $"Signed in to osu! as {me.Username}."
                : "Not signed in to osu!";

            displayNameItem?.SetPlaceholder(getDefaultDisplayName());

            if (signedIn)
                oauthInstructionsRow.Clear(false);
            else if (!oauthInstructionsRow.Children.Contains(oauthInstructions))
                oauthInstructionsRow.Add(oauthInstructions);
        }

        private void onOsuAccountChanged(ValueChangedEvent<APIUser> _) => Schedule(updateOsuAccountStatus);

        private void onAPIStateChanged(ValueChangedEvent<APIState> _) => Schedule(updateOsuAccountStatus);

        protected override void Dispose(bool isDisposing)
        {
            if (api != null)
            {
                api.LocalUser.ValueChanged -= onOsuAccountChanged;
                api.State.ValueChanged -= onAPIStateChanged;
            }

            base.Dispose(isDisposing);
        }

        private SettingsTextBox makeTextSetting(string label, OsuSetting setting)
        {
            var item = new SettingsTextBox
            {
                LabelText = label,
            };
            item.Current = config.GetBindable<string>(setting);
            return item;
        }

        /// <summary>
        /// A <see cref="SettingsTextBox"/> with custom low-opacity placeholder text shown when empty.
        /// </summary>
        private partial class PlaceholderSettingsTextBox : SettingsTextBox
        {
            private string placeholder;
            private OutlinedTextBox textBox;

            public PlaceholderSettingsTextBox(string placeholder)
            {
                this.placeholder = placeholder ?? string.Empty;
            }

            public void SetPlaceholder(string value)
            {
                placeholder = value ?? string.Empty;
                if (textBox != null)
                    textBox.PlaceholderText = placeholder;
            }

            protected override Drawable CreateControl() => textBox = new OutlinedTextBox
            {
                RelativeSizeAxes = Axes.X,
                CommitOnFocusLost = true,
                PlaceholderText = placeholder,
            };
        }

        /// <summary>
        /// A settings row which masks its input (used for the OAuth client secret).
        /// </summary>
        private partial class SecretSettingsItem : SettingsItem<string>
        {
            protected override Drawable CreateControl() => new MaskedRoomCodeBox
            {
                RelativeSizeAxes = Axes.X,
                CommitOnFocusLost = true,
            };
        }

        private partial class CopyableCallbackLink : CompositeDrawable, IHasTooltip
        {
            private readonly Action copyCallback;
            private bool copied;

            public LocalisableString TooltipText => copied ? "Copied to clipboard!" : "Click to copy to clipboard";

            public CopyableCallbackLink(string callbackUrl, Action copyCallback)
            {
                this.copyCallback = copyCallback;
                AutoSizeAxes = Axes.Both;
                InternalChildren = new Drawable[]
                {
                    new OsuSpriteText
                    {
                        Text = callbackUrl,
                        Font = OsuFont.GetFont(size: 13, weight: FontWeight.Bold),
                    },
                    new Box
                    {
                        RelativeSizeAxes = Axes.X,
                        Height = 1,
                        Anchor = Anchor.BottomLeft,
                        Origin = Anchor.BottomLeft,
                    },
                };
            }

            protected override bool OnHover(HoverEvent e)
            {
                return true;
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                copied = false;
                base.OnHoverLost(e);
            }

            protected override bool OnClick(ClickEvent e)
            {
                copyCallback?.Invoke();
                copied = true;
                return true;
            }
        }

        /// <summary>
        /// A text box which renders its content as '*' characters while <see cref="Masked"/> is true.
        /// </summary>
        private partial class MaskedRoomCodeBox : OutlinedTextBox
        {
            public bool Masked { get; private set; } = true;

            public void ToggleMasked()
            {
                Masked = !Masked;

                // rebuild the visible characters so the new mask state applies to text that's already there
                var current = Text;
                Text = string.Empty;
                Text = current;
            }

            protected override Drawable GetDrawableCharacter(char c) =>
                Masked
                    ? new OsuSpriteText { Text = "*", Font = Font }
                    : base.GetDrawableCharacter(c);
        }
    }
}
