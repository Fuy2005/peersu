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
        private const float header_height = 100;

        /// <summary>
        /// Title line size — the "(song title)" part keeps this size; "by (artist)" renders at a quarter of
        /// it and the mapper line at half of it (see <see cref="updateTitleFlow"/>).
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

        private Sprite headerBackground;
        private FillFlowContainer modRows;
        private OsuTextFlowContainer titleFlow;
        private OsuSpriteText mapperText;
        private OsuSpriteText metaText;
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
            AutoSizeAxes = Axes.Y;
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
                new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Children = new Drawable[]
                    {
                        new Container
                        {
                            RelativeSizeAxes = Axes.X,
                            Height = header_height,
                            Children = new Drawable[]
                            {
                                headerBackground = new Sprite
                                {
                                    RelativeSizeAxes = Axes.Both,
                                    FillMode = FillMode.Fill,
                                    Colour = new Color4(0.45f, 0.45f, 0.45f, 1),
                                },
                                // Peersu!: title/artist/mapper block sits directly under the "Map request"
                                // header. Line 1 is "(song title)" at the original title size with "by
                                // (artist)" inline on the same baseline at a quarter of that size; the mapper
                                // gets its own line at half the title size. All brightened to white.
                                new FillFlowContainer
                                {
                                    Anchor = Anchor.TopLeft,
                                    Origin = Anchor.TopLeft,
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 2),
                                    Padding = new MarginPadding { Top = 10, Horizontal = 10 },
                                    Children = new Drawable[]
                                    {
                                        new OsuSpriteText
                                        {
                                            Text = "Map request",
                                            Font = new FontUsage("trebuchetms", 11, "Bold"),
                                            Colour = Color4.White,
                                        },
                                        titleFlow = new OsuTextFlowContainer
                                        {
                                            RelativeSizeAxes = Axes.X,
                                            AutoSizeAxes = Axes.Y,
                                        },
                                        mapperText = new OsuSpriteText
                                        {
                                            Font = new FontUsage("trebuchetms", title_font_size / 2),
                                            Colour = Color4.White,
                                            ShadowColour = Color4.Black,
                                            ShadowOffset = new Vector2(0, 0.08f),
                                            MaxWidth = panel_width - 20,
                                        },
                                    },
                                },
                            },
                        },
                        new FillFlowContainer
                        {
                            RelativeSizeAxes = Axes.X,
                            AutoSizeAxes = Axes.Y,
                            Direction = FillDirection.Vertical,
                            Spacing = new Vector2(0, 6),
                            Padding = new MarginPadding(10),
                            Children = new Drawable[]
                            {
                                metaText = new OsuSpriteText
                                {
                                    Font = new FontUsage("trebuchetms", 12),
                                    Colour = Color4.White,
                                    MaxWidth = panel_width - 20,
                                },
                                modRows = new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Vertical,
                                    Spacing = new Vector2(0, 3),
                                },
                                new FillFlowContainer
                                {
                                    RelativeSizeAxes = Axes.X,
                                    AutoSizeAxes = Axes.Y,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(8, 0),
                                    Margin = new MarginPadding { Top = 2 },
                                    Children = new Drawable[]
                                    {
                                        new RoundedButton
                                        {
                                            Text = "Accept",
                                            Width = 100,
                                            Height = 34,
                                            Action = onAccept,
                                        },
                                        new DangerousRoundedButton
                                        {
                                            Text = "Deny",
                                            Width = 100,
                                            Height = 34,
                                            Action = onDeny,
                                        },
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
            updateTitleFlow(info);
            mapperText.Text = info.MapperName ?? string.Empty;

            updateMetaText(info, info.StarRating);
            requestModAdjustedStarRating(info);

            modRows.Clear();

            if (info.ModTypes != null)
            {
                for (int i = 0; i < info.ModTypes.Count; i += 3)
                {
                    modRows.Add(new OsuSpriteText
                    {
                        Text = string.Join(" + ", info.ModTypes.Skip(i).Take(3)),
                        Font = new FontUsage("trebuchetms", 12, "Bold"),
                        Colour = Color4.White,
                    });
                }
            }

            displayedMd5 = info.BeatmapMD5Hash ?? string.Empty;
            updateHeaderBackground();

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

        /// <summary>
        /// Rebuilds the "(song title) by (artist)" line: the title at the original title size, followed on the
        /// same baseline by "by (artist)" at a quarter of that size (skipped entirely when the artist is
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
                    s.Font = new FontUsage("trebuchetms", title_font_size / 4);
                    s.Colour = Color4.White;
                    s.ShadowColour = Color4.Black;
                    s.ShadowOffset = new Vector2(0, 0.08f);
                });
        }

        private void updateMetaText(CoopMapRequestInfo info, double starRating)
        {
            var meta = string.IsNullOrEmpty(info.DifficultyName) ? string.Empty : info.DifficultyName;

            if (starRating > 0)
                meta += string.IsNullOrEmpty(meta) ? $"★ {starRating:0.00}" : $"  •  ★ {starRating:0.00}";

            if (info.DurationMs > 0)
            {
                var ts = TimeSpan.FromMilliseconds(info.DurationMs);
                meta += string.IsNullOrEmpty(meta)
                    ? $"{(int)ts.TotalMinutes}:{ts.Seconds:00}"
                    : $"  •  {(int)ts.TotalMinutes}:{ts.Seconds:00}";
            }

            metaText.Text = meta;
        }

        private void requestModAdjustedStarRating(CoopMapRequestInfo info)
        {
            starDifficultyCancellationSource?.Cancel();
            starDifficultyCancellationSource?.Dispose();
            starDifficultyCancellationSource = null;

            if (beatmaps == null || difficultyCache == null || ruleset?.Value == null)
                return;

            BeatmapInfo localBeatmap = null;

            if (!string.IsNullOrEmpty(info.BeatmapMD5Hash))
                localBeatmap = beatmaps.QueryBeatmap(b => b.MD5Hash == info.BeatmapMD5Hash);

            if (localBeatmap == null && info.BeatmapId > 0)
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
