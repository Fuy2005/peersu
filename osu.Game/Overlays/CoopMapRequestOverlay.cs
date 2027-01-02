// Copyright (c) ppy Pty Ltd <contact>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Audio;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Game.Beatmaps;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Online.Steam;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Utils;
using osuTK;
using osuTK.Graphics;

namespace osu.Game.Overlays
{
    /// <summary>
    /// Recipient-side prompt for a free-mode map request.
    /// </summary>
    public partial class CoopMapRequestOverlay : Container
    {
        private const float panel_width = 360;

        /// <summary>
        /// Title line size — the artist renders at half this size and the difficulty at three quarters.
        /// </summary>
        private const float title_font_size = 21.8f;

        private readonly SteamP2PSession session;

        [Resolved(canBeNull: true)]
        private PeersuAssetRelay assetRelay { get; set; }

        [Resolved]
        private AudioManager audio { get; set; }

        [Resolved]
        private LargeTextureStore textures { get; set; }

        [Resolved(canBeNull: true)]
        private BeatmapManager beatmaps { get; set; }

        [Resolved(canBeNull: true)]
        private BeatmapDifficultyCache difficultyCache { get; set; }

        [Resolved(canBeNull: true)]
        private IBindable<RulesetInfo> ruleset { get; set; }

        [Resolved(canBeNull: true)]
        private PeersuBeatmapDownloader beatmapDownloader { get; set; }

        private Sprite headerBackground;
        private OsuTextFlowContainer titleFlow;
        private OsuTextFlowContainer difficultyFlow;
        private OsuSpriteText statusText;
        private OsuTextFlowContainer statsFlow;
        private OsuTextFlowContainer modsText;
        private FillFlowContainer normalActionRow;
        private FillFlowContainer outdatedPanel;
        private OsuSpriteText outdatedText;
        private RoundedButton updateButton;
        private string displayedMd5 = string.Empty;
        private bool promptShowing;
        private CoopMapRequestInfo currentRequest;
        private RemoteCoopWorkingBeatmap requestBackgroundBeatmap;

        /// <summary>Md5 whose CDN cover fill is currently in flight (null = none). Guards against stacking fills for the same request.</summary>
        private string cdnFillInFlightMd5;
        private CancellationTokenSource starDifficultyCancellationSource;

        public CoopMapRequestOverlay(SteamP2PSession session)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));

            Anchor = Anchor.TopRight;
            Origin = Anchor.TopRight;
            Width = panel_width;
            Height = panel_width * 9f / 16f;
            X = Width;
            Alpha = 0;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            CornerRadius = 8;
            Masking = true;

            InternalChildren = new Drawable[]
            {
                new Box
                {
                    RelativeSizeAxes = Axes.Both,
                    Colour = new Color4(48, 48, 54, 248),
                },
                new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Children = new Drawable[]
                    {
                        new Container
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Children = new Drawable[]
                            {
                                headerBackground = new Sprite
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    FillMode = FillMode.Fill,
                                    Colour = new Color4(0.45f, 0.45f, 0.45f, 1),
                                },
                                // Status shares the header line; mapper stays directly under the title.
                                new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 2),
                                    Padding = new MarginPadding { Top = 10, Horizontal = 10 },
                                    Children = new Drawable[]
                                    {
                                        new FillFlowContainer
                                        {
                                            AutoSizeAxes = Axes.Both,
                                            Direction = FillDirection.Horizontal,
                                            Spacing = new Vector2(8, 0),
                                            Children = new Drawable[]
                                            {
                                                new OsuSpriteText
                                                {
                                                    Text = "Map request",
                                                    Font = new FontUsage("trebuchetms", 11, "Bold"),
                                                    Colour = Color4.White,
                                                },
                                                statusText = new OsuSpriteText
                                                {
                                                    Font = new FontUsage("trebuchetms", 11, "Bold"),
                                                },
                                            },
                                        },
                                        titleFlow = new OsuTextFlowContainer
                                        {
                                            RelativeSizeAxes = Axes.X,
                                            AutoSizeAxes = Axes.Y,
                                        },
                                        difficultyFlow = new OsuTextFlowContainer
                                        {
                                            RelativeSizeAxes = Axes.X,
                                            AutoSizeAxes = Axes.Y,
                                        },
                                    },
                                },
                            },
                        },
                        new FillFlowContainer
                        {
                            Anchor = Anchor.BottomLeft,
                            Origin = Anchor.BottomLeft,
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Spacing = new Vector2(0, 6),
                            Padding = new MarginPadding(10),
                            Children = new Drawable[]
                            {
                                statsFlow = new OsuTextFlowContainer { RelativeSizeAxes = Axes.X, AutoSizeAxes = Axes.Y },
                                modsText = new OsuTextFlowContainer { RelativeSizeAxes = Axes.X, AutoSizeAxes = Axes.Y },
                                outdatedPanel = new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 4),
                                    Height = 0,
                                    Alpha = 0,
                                    Children = new Drawable[]
                                    {
                                        outdatedText = new OsuSpriteText
                                        {
                                            Text = "Map is outdated",
                                            Font = new FontUsage("trebuchetms", 13, "Bold"),
                                            Colour = Color4.White,
                                        },
                                        new FillFlowContainer
                                        {
                                            RelativeSizeAxes = Axes.X,
                                            AutoSizeAxes = Axes.Y,
                                            Direction = FillDirection.Horizontal,
                                            Spacing = new Vector2(8, 0),
                                            Children = new Drawable[]
                                            {
                                                updateButton = new RoundedButton
                                                {
                                                    Text = "Update",
                                                    Width = 100,
                                                    Height = 34,
                                                    BackgroundColour = new Color4(42, 125, 205, 255),
                                                    Action = onUpdateAndAccept,
                                                },
                                                new DangerousRoundedButton
                                                {
                                                    Text = "Decline",
                                                    Width = 100,
                                                    Height = 34,
                                                    Action = onDeny,
                                                },
                                            },
                                        },
                                    },
                                },
                                normalActionRow = new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    Height = 34,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(8, 0),
                                    Margin = new MarginPadding { Top = 2 },
                                    Children = new Drawable[]
                                    {
                                        new RoundedButton { Text = "Accept", Width = 100, Height = 34, Action = onAccept },
                                        new DangerousRoundedButton { Text = "Deny", Width = 100, Height = 34, Action = onDeny },
                                    },
                                },
                            },
                        },
                    },
                },
            };

            session.MapRequestReceived += onMapRequestReceived;
            session.MapRequestCancelled += onMapRequestCancelled;
            session.MapRequestDismissed += onMapRequestDismissed;
            session.MapRequestTimedOut += onMapRequestTimedOut;
            session.PeerConnectionLost += onPeerConnectionLost;

            if (assetRelay != null)
                assetRelay.ThumbnailReceived += onThumbnailReceived;

            if (beatmapDownloader != null)
            {
                beatmapDownloader.ImportCompleted += onBeatmapUpdateImported;
                beatmapDownloader.UpdateDownloadFailed += onBeatmapUpdateFailed;
            }
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            starDifficultyCancellationSource?.Cancel();
            starDifficultyCancellationSource?.Dispose();
            starDifficultyCancellationSource = null;

            session.MapRequestReceived -= onMapRequestReceived;
            session.MapRequestCancelled -= onMapRequestCancelled;
            session.MapRequestDismissed -= onMapRequestDismissed;
            session.MapRequestTimedOut -= onMapRequestTimedOut;
            session.PeerConnectionLost -= onPeerConnectionLost;

            if (assetRelay != null)
                assetRelay.ThumbnailReceived -= onThumbnailReceived;

            if (beatmapDownloader != null)
            {
                beatmapDownloader.ImportCompleted -= onBeatmapUpdateImported;
                beatmapDownloader.UpdateDownloadFailed -= onBeatmapUpdateFailed;
            }
        }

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

        private void onMapRequestDismissed()
        {
            Logger.Log("Peersu!: overlay event MapRequestDismissed fired — hiding prompt.", level: LogLevel.Verbose);
            HideOverlay();
        }

        /// <summary>
        /// Timeout rule: the request went unanswered for 15 s. The big prompt hides here; both players' compact
        /// "Request timed out" panels (the sender-style toast, shown on this side too) take over the slot for
        /// the grace window while the session still counts the request as active.
        /// </summary>
        private void onMapRequestTimedOut()
        {
            Logger.Log("Peersu!: overlay event MapRequestTimedOut fired — hiding prompt; compact timed-out panel takes over.", level: LogLevel.Verbose);
            HideOverlay();
        }

        /// <summary>
        /// Disconnect safety net: the connection dropped (or this side left) — hide the recipient prompt so
        /// it can never outlive the peer it was asked about; the compact toast shows the disconnect notice.
        /// </summary>
        private void onPeerConnectionLost(bool isLocal)
        {
            if (!promptShowing)
                return;

            Logger.Log("Peersu!: peer connection lost — recipient prompt hidden (disconnect notice takes over).", level: LogLevel.Verbose);
            HideOverlay();
        }

        private void ShowRequest(CoopMapRequestInfo info)
        {
            if (info == null)
                return;

            currentRequest = info;
            latestOnlineSet = null;
            latestOnlineMd5 = string.Empty;
            updatingForAccept = false;
            normalActionRow.Height = 34;
            normalActionRow.Alpha = 1;
            outdatedPanel.Height = 0;
            outdatedPanel.Alpha = 0;
            updateTitleFlow(info);
            updateDifficultyAndMapper(info);
            updateStatus(info);
            updateMetaText(info, info.ModAdjustedStarRating >= 0 ? info.ModAdjustedStarRating : 0);
            requestModAdjustedStarRating(info);
            modsText.Clear();
            modsText.AddText(formatMods(info), s =>
            {
                s.Font = new FontUsage("trebuchetms", 13, "Bold");
                s.Colour = Color4.White;
            });

            displayedMd5 = info.BeatmapMD5Hash ?? string.Empty;
            updateHeaderBackground();
            checkWebsiteVersion(info);

            this.MoveToX(Width, 0)
                .FadeIn(200, Easing.Out)
                .MoveToX(0, 350, Easing.Out);

            promptShowing = true;
            Logger.Log($"Peersu!: recipient prompt is now SHOWING ('{info.Title}' — FadeIn started).", level: LogLevel.Verbose);
        }

        private void onThumbnailReceived(string md5Hash)
        {
            if (md5Hash == displayedMd5)
                updateHeaderBackground();
        }

        private void updateHeaderBackground()
        {
            if (requestBackgroundBeatmap == null || requestBackgroundBeatmap.Md5Hash != displayedMd5)
                requestBackgroundBeatmap = new RemoteCoopWorkingBeatmap(createBackgroundBeatmapInfo(), audio, textures, assetRelay);

            // Relay-cached art is a local lookup — apply it synchronously so the 1:1 framed thumbnail never waits.
            var cached = requestBackgroundBeatmap.GetCachedBackground();

            if (cached != null)
            {
                headerBackground.Texture = cached;
                return;
            }

            // No cached art yet: show the blank header immediately and fill from the CDN off the update
            // thread. The old synchronous GetBackground() blocked here for up to three failing/slow CDN
            // fetches (proven by live logs: a ~2 s stall between MapRequestReceived and the prompt's
            // entrance), freezing the whole game while any compact notice shared this slot — exactly the
            // "old panel flashes before the new card" window.
            headerBackground.Texture = null;

            var beatmap = requestBackgroundBeatmap;
            string md5 = displayedMd5;

            if (beatmap.BeatmapSetOnlineId <= 0 || cdnFillInFlightMd5 == md5)
                return; // local-only set (no CDN art exists) or a fill for this request is already in flight

            cdnFillInFlightMd5 = md5;

            Task.Run(() => beatmap.LoadCdnCoverBlocking())
                .ContinueWith(completed => Schedule(() =>
                {
                    if (cdnFillInFlightMd5 == md5)
                        cdnFillInFlightMd5 = null;

                    Texture texture;

                    try
                    {
                        texture = completed.GetResultSafely();
                    }
                    catch
                    {
                        return; // task faulted — leave the blank header in place
                    }

                    // Apply only while this request is still current and nothing better has landed: a newer
                    // request took over, or the relayed 1:1 thumbnail arrived first (onThumbnailReceived) and
                    // must not be overwritten by the square cover.
                    if (texture == null || displayedMd5 != md5 || headerBackground.Texture != null)
                        return;

                    headerBackground.Texture = texture;
                }), TaskScheduler.Default);
        }

        private BeatmapInfo createBackgroundBeatmapInfo()
        {
            var info = currentRequest;

            return new BeatmapInfo
            {
                MD5Hash = displayedMd5,
                OnlineID = info?.BeatmapId ?? -1,
                DifficultyName = info?.DifficultyName ?? string.Empty,
                StarRating = info?.StarRating ?? 0,
                BeatmapSet = new BeatmapSetInfo
                {
                    OnlineID = info?.SetOrderId ?? -1,
                },
                Metadata = new BeatmapMetadata
                {
                    Title = info?.Title ?? string.Empty,
                    Artist = info?.Artist ?? string.Empty,
                    PreviewTime = Math.Max(0, info?.PreviewTimeMs ?? 0),
                },
            };
        }

        private void onAccept()
        {
            if (!promptShowing)
                return;

            Logger.Log("Peersu!: overlay Accept clicked — responding accept to peer.", level: LogLevel.Verbose);
            session.RespondToMapRequest(true);
            HideOverlay();
        }

        private void onDeny()
        {
            if (!promptShowing)
                return;

            Logger.Log("Peersu!: overlay Deny clicked — responding deny to peer.", level: LogLevel.Verbose);
            session.RespondToMapRequest(false);
            HideOverlay();
        }

        private void checkWebsiteVersion(CoopMapRequestInfo info)
        {
            if (beatmapDownloader == null || info.BeatmapId <= 0 || string.IsNullOrEmpty(info.BeatmapMD5Hash))
                return;

            beatmapDownloader.LookupOnlineBeatmapSet(info.BeatmapId, onlineSet => Schedule(() =>
            {
                if (!promptShowing || currentRequest != info || onlineSet == null)
                    return;

                var onlineBeatmap = onlineSet.Beatmaps.FirstOrDefault(b => b.OnlineID == info.BeatmapId);

                if (onlineBeatmap == null || string.IsNullOrEmpty(onlineBeatmap.MD5Hash))
                    return;

                bool localHasCurrentVersion = beatmaps?.QueryBeatmap(b => b.MD5Hash == onlineBeatmap.MD5Hash) != null;
                bool requestIsCurrentVersion = CoopProtocol.IsSameBeatmapVersion(info.BeatmapId, info.BeatmapMD5Hash, onlineBeatmap.OnlineID, onlineBeatmap.MD5Hash);

                if (localHasCurrentVersion && requestIsCurrentVersion)
                    return;

                latestOnlineSet = onlineSet;
                latestOnlineMd5 = onlineBeatmap.MD5Hash;
                outdatedText.Text = "Map is outdated";
                normalActionRow.Height = 0;
                normalActionRow.Alpha = 0;
                outdatedPanel.Height = 58;
                outdatedPanel.Alpha = 1;
            }));
        }

        private APIBeatmapSet latestOnlineSet;
        private string latestOnlineMd5 = string.Empty;
        private bool updatingForAccept;

        private void onUpdateAndAccept()
        {
            if (!promptShowing || currentRequest == null || latestOnlineSet == null || string.IsNullOrEmpty(latestOnlineMd5) || updatingForAccept)
                return;

            bool localHasCurrentVersion = beatmaps?.QueryBeatmap(b => b.MD5Hash == latestOnlineMd5) != null;

            if (localHasCurrentVersion)
            {
                acceptAtVersion(latestOnlineMd5);
                return;
            }

            if (beatmapDownloader == null)
                return;

            updatingForAccept = true;
            updateButton.Text = "Updating...";
            if (!beatmapDownloader.DownloadAsUpdate(latestOnlineSet))
            {
                updatingForAccept = false;
                updateButton.Text = "Update";
                outdatedText.Text = "Update already in progress. Try again shortly.";
            }
        }

        private void onBeatmapUpdateImported(IBeatmapSetInfo set)
        {
            if (!updatingForAccept || latestOnlineSet == null || set?.OnlineID != latestOnlineSet.OnlineID)
                return;

            Schedule(() => acceptWhenImportedQueryable(latestOnlineMd5, 0));
        }

        private void acceptWhenImportedQueryable(string md5Hash, int attempt)
        {
            if (!updatingForAccept)
                return;

            // Realm's read view on the update thread can lag slightly behind the import worker thread.
            // Wait briefly for the imported beatmap to become queryable so adoptPeersuRequestedBeatmap
            // picks up the local copy instead of installing a remote preview and re-downloading the .osz.
            if (beatmaps != null && beatmaps.QueryBeatmap(b => b.MD5Hash == md5Hash) == null && attempt < 10)
            {
                Scheduler.AddDelayed(() => acceptWhenImportedQueryable(md5Hash, attempt + 1), 50);
                return;
            }

            updatingForAccept = false;
            acceptAtVersion(md5Hash);
        }

        private void onBeatmapUpdateFailed(int onlineSetId)
        {
            if (!updatingForAccept || latestOnlineSet == null || onlineSetId != latestOnlineSet.OnlineID)
                return;

            Schedule(() =>
            {
                updatingForAccept = false;
                updateButton.Text = "Update";
                outdatedText.Text = "Update failed. Try again.";
            });
        }

        private void acceptAtVersion(string md5Hash)
        {
            if (currentRequest == null)
                return;

            currentRequest.BeatmapMD5Hash = md5Hash;
            session.RespondToMapRequest(true, md5Hash);
            HideOverlay();
        }

        /// <summary>
        /// Rebuilds the "(song title) by (artist)" line: the title at the original title size, followed on the
        /// same baseline by "by (artist)" at half of that size (skipped entirely when the artist is
        /// unknown). Both parts are bright white with the same black shadow the old title block used.
        /// </summary>
        private void updateTitleFlow(CoopMapRequestInfo info)
        {
            titleFlow.Clear();

            titleFlow.AddText(string.IsNullOrEmpty(info.Title) ? "(unknown title)" : info.Title, s =>
            {
                s.Font = new FontUsage("trebuchetms", title_font_size);
                s.Colour = Color4.White;
                s.ShadowColour = Color4.Black;
                s.ShadowOffset = new Vector2(0, 0.08f);
            });

            string artist = info.Artist ?? string.Empty;

            if (!string.IsNullOrEmpty(artist))
                titleFlow.AddText($" by {artist}", s =>
                {
                    s.Font = new FontUsage("trebuchetms", title_font_size / 2);
                    s.Colour = Color4.White;
                    s.ShadowColour = Color4.Black;
                    s.ShadowOffset = new Vector2(0, 0.08f);
                });
        }

        private void updateDifficultyAndMapper(CoopMapRequestInfo info)
        {
            difficultyFlow.Clear();
            difficultyFlow.AddText(string.IsNullOrEmpty(info.DifficultyName) ? "(unknown difficulty)" : info.DifficultyName, s =>
            {
                s.Font = new FontUsage("trebuchetms", title_font_size * 0.75f);
                s.Colour = Color4.White;
                s.ShadowColour = Color4.Black;
                s.ShadowOffset = new Vector2(0, 0.08f);
            });

            if (!string.IsNullOrEmpty(info.MapperName))
                difficultyFlow.AddText($"  Mapped by {info.MapperName}", s =>
                {
                    s.Font = new FontUsage("trebuchetms", title_font_size * 0.375f + 2f, "Bold");
                    s.Colour = Color4.White;
                    s.ShadowColour = Color4.Black;
                    s.ShadowOffset = new Vector2(0, 0.08f);
                });
        }

        private static string formatMods(CoopMapRequestInfo info)
        {
            var mods = info.ModTypes ?? new List<string>();
            if (mods.Count == 0)
                return string.Empty;

            return string.Join(" + ", mods.Select(acronym =>
            {
                if (info.RateAdjustSpeedChange.HasValue && isRateAdjustMod(acronym))
                {
                    float speed = info.RateAdjustSpeedChange.Value;
                    bool isDefaultRate = ((string.Equals(acronym, "DT", StringComparison.OrdinalIgnoreCase)
                                           || string.Equals(acronym, "NC", StringComparison.OrdinalIgnoreCase))
                                          && Math.Abs(speed - 1.5f) < 0.001f)
                                         || ((string.Equals(acronym, "HT", StringComparison.OrdinalIgnoreCase)
                                              || string.Equals(acronym, "DC", StringComparison.OrdinalIgnoreCase))
                                             && Math.Abs(speed - 0.75f) < 0.001f);

                    if (!isDefaultRate)
                        return $"{acronym} ({speed:0.0#})";
                }

                return acronym;
            }));
        }

        private static bool isRateAdjustMod(string acronym)
            => string.Equals(acronym, "DT", StringComparison.OrdinalIgnoreCase)
               || string.Equals(acronym, "NC", StringComparison.OrdinalIgnoreCase)
               || string.Equals(acronym, "HT", StringComparison.OrdinalIgnoreCase)
               || string.Equals(acronym, "DC", StringComparison.OrdinalIgnoreCase);

        private static void addStat(List<(string text, Color4 colour)> items, string label, float? value, bool adjusted)
        {
            if (value.HasValue)
                items.Add(($"{label} {value.Value:0.##}", adjusted ? new Color4(255, 95, 95, 255) : Color4.White));
        }

        private void updateStatus(CoopMapRequestInfo info)
        {
            var status = info.BeatmapId <= 0 ? BeatmapOnlineStatus.None : (BeatmapOnlineStatus)info.BeatmapStatus;
            string label;
            Color4 colour;

            switch (status)
            {
                case BeatmapOnlineStatus.Ranked:
                case BeatmapOnlineStatus.Approved:
                case BeatmapOnlineStatus.Qualified:
                    label = "Ranked";
                    colour = new Color4(90, 210, 120, 255);
                    break;
                case BeatmapOnlineStatus.Loved:
                    label = "Loved";
                    colour = new Color4(255, 130, 180, 255);
                    break;
                case BeatmapOnlineStatus.Graveyard:
                    label = "Graveyard";
                    colour = new Color4(230, 100, 100, 255);
                    break;
                case BeatmapOnlineStatus.WIP:
                    label = "WIP";
                    colour = new Color4(230, 170, 90, 255);
                    break;
                case BeatmapOnlineStatus.Pending:
                    label = "Pending";
                    colour = new Color4(230, 200, 90, 255);
                    break;
                default:
                    label = "Not submitted";
                    colour = new Color4(190, 190, 190, 255);
                    break;
            }

            statusText.Text = label;
            statusText.Colour = colour;
        }

        private void updateMetaText(CoopMapRequestInfo info, double starRating)
        {
            var items = new List<(string text, Color4 colour)>();

            if (starRating > 0)
            {
                var starColour = Math.Abs(starRating - info.StarRating) > 0.01 ? new Color4(255, 95, 95, 255) : Color4.White;
                items.Add(($"★ {starRating:0.00}", starColour));
            }

            if (info.DurationMs > 0)
            {
                var ts = TimeSpan.FromMilliseconds(info.DurationMs);
                var lengthColour = info.LengthAdjusted ? new Color4(255, 95, 95, 255) : Color4.White;
                items.Add(($"{(int)ts.TotalMinutes}:{ts.Seconds:00}", lengthColour));
            }

            if (info.Bpm > 0)
                items.Add(($"{info.Bpm:0.##} BPM", Color4.White));

            addStat(items, "CS", info.CircleSize, info.CircleSizeAdjusted);
            addStat(items, "AR", info.ApproachRate, info.ApproachRateAdjusted);
            addStat(items, "ACC", info.OverallDifficulty, info.OverallDifficultyAdjusted);
            addStat(items, "HP", info.DrainRate, info.DrainRateAdjusted);

            statsFlow.Clear();

            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    statsFlow.AddText(" · ", s =>
                    {
                        s.Font = new FontUsage("trebuchetms", 12);
                        s.Colour = Color4.White;
                    });
                }

                var (text, colour) = items[i];
                statsFlow.AddText(text, s =>
                {
                    s.Font = new FontUsage("trebuchetms", 12);
                    s.Colour = colour;
                });
            }
        }

        private void requestModAdjustedStarRating(CoopMapRequestInfo info)
        {
            starDifficultyCancellationSource?.Cancel();
            updatingForAccept = false;
            starDifficultyCancellationSource?.Dispose();
            starDifficultyCancellationSource = null;

            if (beatmaps == null || difficultyCache == null || ruleset?.Value == null)
                return;

            BeatmapInfo localBeatmap = null;

            if (!string.IsNullOrEmpty(info.BeatmapMD5Hash))
                localBeatmap = beatmaps.QueryBeatmap(b => b.MD5Hash == info.BeatmapMD5Hash);

            if (localBeatmap == null && string.IsNullOrEmpty(info.BeatmapMD5Hash) && info.BeatmapId > 0)
                localBeatmap = beatmaps.QueryBeatmap(b => b.OnlineID == info.BeatmapId);

            if (localBeatmap == null)
                return;

            var rulesetInstance = ruleset.Value.CreateInstance();

            if (rulesetInstance == null)
                return;

            var mods = new List<Mod>();

            foreach (var acronym in info.ModTypes ?? new List<string>())
            {
                var mod = rulesetInstance.CreateModFromAcronym(acronym);

                if (mod == null)
                    continue;

                var candidate = mods.Append(mod).ToArray();

                if (!ModUtils.CheckCompatibleSet(candidate, out var incompatible))
                    candidate = candidate.Except(incompatible).ToArray();

                mods = candidate.ToList();
            }

            if (info.DaActive)
            {
                var da = mods.OfType<ModDifficultyAdjust>().FirstOrDefault();

                if (da != null)
                {
                    da.ExtendedLimits.Value = info.DaExtendedLimits;

                    if (info.DaCircleSize != null && da.CircleSize != null)
                        da.CircleSize.Value = info.DaCircleSize.Value;

                    if (info.DaOverallDifficulty != null)
                        da.OverallDifficulty.Value = info.DaOverallDifficulty.Value;

                    if (info.DaDrainRate != null)
                        da.DrainRate.Value = info.DaDrainRate.Value;
                }
            }

            var cts = new CancellationTokenSource();
            starDifficultyCancellationSource = cts;

            difficultyCache.GetDifficultyAsync(localBeatmap, ruleset.Value, mods, cts.Token)
                           .ContinueWith(task =>
                           {
                               Schedule(() =>
                               {
                                   if (cts.IsCancellationRequested || currentRequest != info || !task.IsCompletedSuccessfully)
                                       return;

                                   var result = task.GetResultSafely();

                                   if (result != null && result.Value.Stars >= 0)
                                       updateMetaText(info, result.Value.Stars);
                               });
                           }, TaskScheduler.Default);
        }

        private void HideOverlay()
        {
            promptShowing = false;
            starDifficultyCancellationSource?.Cancel();
            this.MoveToX(Width, 350, Easing.Out)
                .FadeOut(200, Easing.Out);
            Logger.Log("Peersu!: recipient prompt hidden (FadeOut started).", level: LogLevel.Verbose);
        }
    }
}
