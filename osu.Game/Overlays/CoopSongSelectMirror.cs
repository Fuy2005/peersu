// Copyright (c) ppy Pty Ltd <contact>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osuTK;
using osuTK.Graphics;
using osu.Game.Audio;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Drawables;
using osu.Game.Database;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.Steam;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Client-side 1:1 mirror of the host's Song Select selection: cover, metadata, installed badge,
    /// preview audio (for maps not installed locally) and an on-demand download button.
    /// Automatically visible while a co-op session is active and the local player is not the host.
    /// </summary>
    public partial class CoopSongSelectMirror : Container, IPreviewTrackOwner
    {
        private const float panel_width = 340;
        private const float cover_size = 84;

        private readonly SteamP2PSession session;
        private readonly CoopSongSelectSync songSelectSync;

        [Resolved]
        private BeatmapManager beatmapManager { get; set; }

        [Resolved]
        private PeersuBeatmapDownloader peersuBeatmapDownloader { get; set; }

        [Resolved]
        private BeatmapLookupCache beatmapCache { get; set; }

        [Resolved]
        private PreviewTrackManager previewTrackManager { get; set; }

        private Container background;
        private Container content;
        private Container coverContainer;
        private OsuSpriteText titleText;
        private OsuSpriteText artistText;
        private OsuSpriteText metaText;
        private OsuSpriteText badgeText;
        private RoundedButton downloadButton;

        private APIBeatmapSet apiSet;
        private PreviewTrack previewTrack;
        private CancellationTokenSource apiFetchCancellation;
        private CoopSongSelectState currentState = new CoopSongSelectState();

        public CoopSongSelectMirror(SteamP2PSession session, CoopSongSelectSync songSelectSync)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
            this.songSelectSync = songSelectSync ?? throw new ArgumentNullException(nameof(songSelectSync));

            Width = panel_width;
            AutoSizeAxes = Axes.Y;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            Child = background = new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                CornerRadius = 10,
                Masking = true,
                Child = content = new Container
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Padding = new MarginPadding(10),
                    Children = new Drawable[]
                    {
                        coverContainer = new Container
                        {
                            Size = new Vector2(cover_size),
                            CornerRadius = 6,
                            Masking = true,
                            Child = new Box
                            {
                                RelativeSizeAxes = Axes.Both,
                                Colour = Color4.Black,
                            },
                        },
                        new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Spacing = new Vector2(0, 2),
                            Margin = new MarginPadding { Left = 10 },
                            Children = new Drawable[]
                            {
                                titleText = new OsuSpriteText
                                {
                                    Font = new FontUsage("trebuchetms", 18, "Bold"),
                                    MaxWidth = panel_width - cover_size - 40,
                                    Text = "Waiting for host…",
                                },
                                artistText = new OsuSpriteText
                                {
                                    Font = new FontUsage("trebuchetms", 13),
                                    Colour = Color4.Gray,
                                    MaxWidth = panel_width - cover_size - 40,
                                },
                                metaText = new OsuSpriteText
                                {
                                    Font = new FontUsage("trebuchetms", 12),
                                    Colour = new Color4(0.85f, 0.85f, 0.85f, 1f),
                                    MaxWidth = panel_width - cover_size - 40,
                                },
                                new FillFlowContainer
                                {
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(8, 0),
                                    Children = new Drawable[]
                                    {
                                        badgeText = new OsuSpriteText
                                        {
                                            Font = new FontUsage("trebuchetms", 12, "Bold"),
                                            Colour = Color4.Gray,
                                        },
                                        downloadButton = new RoundedButton
                                        {
                                            Text = "Download",
                                            Action = () => StartDownload(),
                                            Alpha = 0,
                                        },
                                    },
                                },
                            },
                        },
                    },
                },
            };

            background.Colour = new Color4(20, 20, 30, 230);

            session.State.BindValueChanged(_ => Schedule(UpdateVisibility), true);
            songSelectSync.State.BindValueChanged(onSyncStateChanged, true);

            // host transfer (MSG_HOST_TRANSFER) flips IsHost without changing State — re-evaluate
            // visibility so the demoted host's mirror shows up and the promoted client's hides.
            session.IsHostBindable.BindValueChanged(_ => Schedule(UpdateVisibility), true);
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            apiFetchCancellation?.Cancel();
            StopPreview();
        }

        private void UpdateVisibility()
        {
            // the mirror is a client-side view of the host's selection; the host already sees it natively.
            bool visible = session.State.Value is SteamSessionState.Hosting or SteamSessionState.Connected && !session.IsHost;

            if (visible == (Alpha > 0))
                return;

            if (visible)
            {
                ShowMirror();
                RefreshFromState();
            }
            else
            {
                HideMirror();
                StopPreview();
            }
        }

        private void ShowMirror() => this.FadeIn(300, Easing.OutQuint);

        private void HideMirror() => this.FadeOut(200, Easing.OutQuint);

        private void onSyncStateChanged(ValueChangedEvent<CoopSongSelectState> state)
        {
            currentState = state.NewValue;

            if (Alpha > 0)
                RefreshFromState();
        }

        private void RefreshFromState()
        {
            apiFetchCancellation?.Cancel();

            StopPreview();
            apiSet = null;
            coverContainer.Child = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = Color4.Black,
            };

            if (currentState.BeatmapSetOnlineID <= 0 && currentState.BeatmapOnlineID <= 0)
            {
                titleText.Text = "Waiting for host…";
                artistText.Text = string.Empty;
                metaText.Text = string.Empty;
                badgeText.Text = string.Empty;
                downloadButton.Alpha = 0;
                return;
            }

            titleText.Text = string.IsNullOrEmpty(currentState.Title) ? "(unknown title)" : currentState.Title;
            artistText.Text = currentState.Artist;

            var difficultyParts = new List<string> { currentState.DifficultyName };

            if (currentState.StarRating > 0)
                difficultyParts.Add($"★ {currentState.StarRating:0.00}");

            if (currentState.Mods?.Length > 0)
                difficultyParts.Add(string.Join(" + ", currentState.Mods));

            metaText.Text = string.Join("  •  ", difficultyParts);

            bool installed = IsLocallyInstalled(currentState.BeatmapSetOnlineID);
            badgeText.Text = installed ? "Installed" : "Not Installed";
            badgeText.Colour = installed ? Color4.LawnGreen : Color4.OrangeRed;

            downloadButton.Alpha = installed || apiSet == null ? 0 : 1;

            // fetch online metadata (cover + preview URL) for the host's selection.
            int fetchBeatmapId = currentState.BeatmapOnlineID > 0 ? currentState.BeatmapOnlineID : -1;

            if (fetchBeatmapId <= 0)
            {
                downloadButton.Alpha = 0;
                return;
            }

            apiFetchCancellation = new CancellationTokenSource();
            var token = apiFetchCancellation.Token;

            Task.Run(async () =>
            {
                APIBeatmap beatmap = null;

                try
                {
                    beatmap = await beatmapCache.GetBeatmapAsync(fetchBeatmapId, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // superseded by a newer selection.
                }
                catch (Exception)
                {
                    // offline or API failure: text-only mirror is fine.
                }

                if (beatmap == null || token.IsCancellationRequested)
                    return;

                Schedule(() => OnApiSetReceived(beatmap.BeatmapSet, installed));
            });
        }

        private void OnApiSetReceived(APIBeatmapSet receivedSet, bool installed)
        {
            if (receivedSet == null || Alpha <= 0)
                return;

            apiSet = receivedSet;

            coverContainer.Child = new OnlineBeatmapSetCover(receivedSet)
            {
                RelativeSizeAxes = Axes.Both,
            };

            downloadButton.Alpha = installed ? 0 : 1;

            // preview audio only for maps the client does not have installed — installed maps
            // already play through the global beatmap sync.
            if (!installed)
                StartPreview(receivedSet);
        }

        private bool IsLocallyInstalled(int beatmapSetOnlineId)
        {
            if (beatmapSetOnlineId <= 0 || beatmapManager == null)
                return false;

            return beatmapManager.QueryBeatmapSet(s => s.OnlineID == beatmapSetOnlineId && !s.DeletePending) != null;
        }

        private void StartPreview(APIBeatmapSet apiSet)
        {
            if (previewTrackManager == null || apiSet.OnlineID <= 0)
                return;

            LoadComponentAsync(previewTrack = previewTrackManager.Get(apiSet), onPreviewLoaded);
        }

        private void onPreviewLoaded(PreviewTrack loadedPreview)
        {
            // schedule to after the next audio frame (framework preview tracks must not start mid-frame).
            Schedule(() =>
            {
                if (loadedPreview != previewTrack)
                {
                    loadedPreview.Dispose();
                    return;
                }

                AddInternal(loadedPreview);
                loadedPreview.Start();
            });
        }

        private void StopPreview()
        {
            if (previewTrack == null)
                return;

            previewTrack.Stop();
            previewTrack.Expire();
            previewTrack = null;
        }

        private void StartDownload()
        {
            if (apiSet == null || peersuBeatmapDownloader == null)
                return;

            peersuBeatmapDownloader.Download(apiSet);

            // the download button is single-purpose here: hide it once requested.
            downloadButton.Alpha = 0;
        }
    }
}