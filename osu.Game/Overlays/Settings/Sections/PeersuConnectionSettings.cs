// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Game.Configuration;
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
    /// Host/Join controls for the Peersu! Steam P2P session, backed by <see cref="SteamP2PSession"/>.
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

        private OsuSpriteText osuAccountStatusText;
        private OsuSpriteText oauthFeedbackText;
        private RoundedButton signInButton;
        private OsuSpriteText statusText;
        private OsuSpriteText steamIdentityText;
        private RoundedButton hostButton;
        private RoundedButton joinButton;
        private RoundedButton copyButton;
        private RoundedButton leaveButton;
        private MaskedRoomCodeBox roomCodeBox;
        private ClickableContainer eyeToggle;
        private SpriteIcon eyeIcon;
        private SettingsEnumDropdown<CoopSyncBias> syncBiasDropdown;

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
            AddInternal(new OsuSpriteText
            {
                Text = "Online account (optional — bring-your-own osu! OAuth client)",
                Margin = new MarginPadding { Top = 4 },
            });

            AddInternal(makeTextSetting("Display name (defaults to Steam persona if empty)", OsuSetting.PeersuDisplayName));
            AddInternal(makeTextSetting("OAuth client ID", OsuSetting.PeersuOAuthClientId));

            var secretItem = new SecretSettingsItem
            {
                LabelText = "OAuth client secret (stored locally only, never sent anywhere but osu! OAuth)",
            };
            secretItem.Current = config.GetBindable<string>(OsuSetting.PeersuOAuthClientSecret);
            AddInternal(secretItem);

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

            AddInternal(oauthFeedbackText = new OsuSpriteText
            {
                RelativeSizeAxes = Axes.X,
                Text = string.Empty,
            });

            if (api != null)
            {
                api.OAuthLoginFeedback.BindValueChanged(f => oauthFeedbackText.Text = f.NewValue ?? string.Empty, true);
                api.LocalUser.BindValueChanged(_ => updateOsuAccountStatus(), true);
            }

            if (session == null)
            {
                // no Peersu session available (e.g. minimal test hosts) — only the online account settings are shown.
                return;
            }

            AddInternal(statusText = new OsuSpriteText
            {
                RelativeSizeAxes = Axes.X,
                Text = "…"
            });

            // Diagnostic: show which Steam identity THIS instance is actually bound to. Each machine's
            // Peersu! always binds to the Steam client running locally on that machine — if two peers show
            // the same identity here, they are two accounts-in-name-only and relay connections between them
            // will be refused (Steam rejects self-identity lobby joins / relay connects).
            string identity;
            try
            {
                var steamId = SteamClient.SteamId;
                identity = steamId == 0
                    ? "Steam identity: not initialised (is Steam running and logged in on this machine?)"
                    : $"Steam identity: {SteamClient.Name} ({steamId})";
            }
            catch
            {
                identity = "Steam identity: unavailable";
            }

            AddInternal(steamIdentityText = new OsuSpriteText
            {
                RelativeSizeAxes = Axes.X,
                Text = identity,
            });

            AddInternal(new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 8),
                Children = new Drawable[]
                {
                    // RoundedButton does not auto-size its width to the text — it must be told to
                    // fill the flow container (same as every other RoundedButton usage in the game).
                    hostButton = new RoundedButton
                    {
                        RelativeSizeAxes = Axes.X,
                        Text = "Host Game",
                        Action = () => session.Host()
                    },
                    joinButton = new RoundedButton
                    {
                        RelativeSizeAxes = Axes.X,
                        Text = "Join Game",
                        Action = () => session.Join(roomCodeBox.Text)
                    },
                    copyButton = new RoundedButton
                    {
                        RelativeSizeAxes = Axes.X,
                        Text = "Copy Room Code",
                        Action = () => game?.CopyToClipboard(session.RoomCode.Value)
                    },
                    leaveButton = new RoundedButton
                    {
                        RelativeSizeAxes = Axes.X,
                        Text = "Leave Session",
                        Action = () => session.Leave()
                    },
                }
            });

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
                Icon = FontAwesome.Solid.Eye,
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

            // sync bias mode (GOALS.md Part 5): host-only control — clients mirror the host's value
            // through the built-in MSG_SYNC_BIAS packet and see the dropdown disabled.
            syncBiasDropdown = new SettingsEnumDropdown<CoopSyncBias>
            {
                LabelText = "Sync bias mode (host controls)",
            };
            syncBiasDropdown.Current.Value = session.SyncBias.Value;
            syncBiasDropdown.Current.Disabled = !session.IsHost;

            syncBiasDropdown.Current.ValueChanged += value =>
            {
                if (!session.IsHost)
                {
                    // clients mirror the host's bias; reject local edits. (Part 4, Run 2: the dropdown's
                    // bindable is disabled for clients — writing to it would throw.)
                    if (!syncBiasDropdown.Current.Disabled)
                        syncBiasDropdown.Current.Value = session.SyncBias.Value;
                    return;
                }

                session.SetSyncBias(value.NewValue);
            };

            session.SyncBias.ValueChanged += value =>
            {
                if (syncBiasDropdown == null)
                    return;

                // Part 4 (Run 2): while the dropdown is disabled (client — host-only control) it must
                // not be written to; a disabled-bindable write here threw inside the relay receive pump
                // and killed it mid-gameplay. The value re-syncs when the dropdown becomes enabled again
                // (see the IsHostBindable handler below).
                if (syncBiasDropdown.Current.Disabled)
                    return;

                if (value.NewValue != syncBiasDropdown.Current.Value)
                    syncBiasDropdown.Current.Value = value.NewValue;
            };

            session.IsHostBindable.ValueChanged += _ =>
            {
                if (syncBiasDropdown == null)
                    return;

                bool isHost = session.IsHost;
                syncBiasDropdown.Current.Disabled = !isHost;

                // Part 4 (Run 2): while disabled the incoming host bias was ignored, so re-sync the
                // dropdown once it becomes editable again to avoid showing a stale value.
                if (isHost && session.SyncBias.Value != syncBiasDropdown.Current.Value)
                    syncBiasDropdown.Current.Value = session.SyncBias.Value;
            };

            AddInternal(syncBiasDropdown);

            // State/RoomCode fire from Steam callback threads — marshal UI updates to the update thread.
            session.State.BindValueChanged(_ => Schedule(updateVisibility), true);
            session.RoomCode.BindValueChanged(_ => Schedule(updateVisibility), true);
            session.PeerCount.BindValueChanged(_ => Schedule(updateVisibility), true);

            // Peersu!: apply the initial state synchronously here. The Schedule()-based bindings above
            // only deliver their initial run once the drawable is in the hierarchy (and Schedule during
            // load can be dropped entirely), which left Copy Room Code / Leave Session visible and the
            // status text stale on a cold start until the first state change (e.g. after host + leave).
            updateVisibility();
            updateOsuAccountStatus();
        }

        private void updateVisibility()
        {
            if (session == null)
                return;

            var state = session.State.Value;
            string roomCode = session.RoomCode.Value;

            statusText.Text = state switch
            {
                SteamSessionState.Unavailable => "Steam is unavailable — peer-to-peer co-op is disabled.",
                SteamSessionState.Idle => "Not in a session. Host a game to create a room code, or join one below.",
                SteamSessionState.Connecting => "Connecting…",
                SteamSessionState.Hosting => "Hosting — waiting for player 2… (share the code via Copy Room Code)",
                SteamSessionState.Connected => $"Connected — peers: {session.PeerCount.Value}",
                _ => string.Empty
            };

            bool canManageSession = state == SteamSessionState.Idle;
            bool inSession = state is SteamSessionState.Connecting or SteamSessionState.Hosting or SteamSessionState.Connected;

            hostButton.Enabled.Value = canManageSession;
            joinButton.Enabled.Value = canManageSession;
            // the text box has no disabled state; dim it instead and rely on the state guard in Join().
            roomCodeBox.Alpha = canManageSession ? 1f : 0.4f;
            eyeToggle.Alpha = canManageSession ? 1f : 0.4f;

            // Copy only makes sense when there is an actual room code to copy (hosting or connected
            // with a live code); hide it entirely otherwise.
            if (!string.IsNullOrEmpty(roomCode) && state is SteamSessionState.Hosting or SteamSessionState.Connected)
            {
                copyButton.Show();
                copyButton.Enabled.Value = true;
            }
            else
            {
                copyButton.Hide();
            }

            // Leave is only offered while actually in a session.
            if (inSession)
                leaveButton.Show();
            else
                leaveButton.Hide();
        }

        private void toggleCodeVisibility()
        {
            roomCodeBox.ToggleMasked();
            eyeIcon.Icon = roomCodeBox.Masked ? FontAwesome.Solid.Eye : FontAwesome.Solid.EyeSlash;
        }

        private void updateOsuAccountStatus()
        {
            if (osuAccountStatusText == null || api == null)
                return;

            osuAccountStatusText.Text = api.LocalUser.Value is APIMe me
                ? $"Signed in to osu! as {me.Username}."
                : "Not signed in to osu! — scores and personal bests are tied to the signed-in account.";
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