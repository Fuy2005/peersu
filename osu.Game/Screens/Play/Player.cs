// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Input.Bindings;
using osu.Framework.Input.Events;
using osu.Framework.Logging;
using osu.Framework.Screens;
using osu.Framework.Threading;
using osu.Game.Audio;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Graphics.Containers;
using osu.Game.Input.Bindings;
using osu.Game.IO.Archives;
using osu.Game.Online.API;
using osu.Game.Online.Steam;
using osu.Game.Overlays;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Judgements;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Scoring;
using osu.Game.Rulesets.UI;
using osu.Game.Rulesets.UI.Scrolling;
using osu.Game.Scoring;
using osu.Game.Scoring.Legacy;
using osu.Game.Skinning;
using osu.Game.Users;
using osu.Game.Utils;
using osuTK.Graphics;

namespace osu.Game.Screens.Play
{
    [Cached]
    public abstract partial class Player : ScreenWithBeatmapBackground, ISamplePlaybackDisabler, ILocalUserPlayInfo, IKeyBindingHandler<GlobalAction>
    {
        /// <summary>
        /// The delay upon completion of the beatmap before displaying the results screen.
        /// </summary>
        public const double RESULTS_DISPLAY_DELAY = 1000.0;

        /// <summary>
        /// Raised after <see cref="StartGameplay"/> is called.
        /// </summary>
        public event Action OnGameplayStarted;

        public override bool AllowUserExit => false; // handled by HoldForMenuButton

        /// <summary>
        /// Raised after all gameplay has finished.
        /// </summary>
        public event Action OnShowingResults;

        protected override bool PlayExitSound => !isRestarting;

        protected override UserActivity InitialActivity => new UserActivity.InSoloGame(Beatmap.Value.BeatmapInfo, Ruleset.Value);

        public override float BackgroundParallaxAmount => 0.1f;

        public override bool HideOverlaysOnEnter => true;

        public override bool HideMenuCursorOnNonMouseInput => true;

        public override bool RequiresPortraitOrientation
        {
            get
            {
                if (!LoadedBeatmapSuccessfully)
                    return false;

                return DrawableRuleset!.RequiresPortraitOrientation;
            }
        }

        protected override OverlayActivation InitialOverlayActivationMode => OverlayActivation.UserTriggered;

        // We are managing our own adjustments (see OnEntering/OnExiting).
        public override bool? ApplyModTrackAdjustments => false;

        private readonly IBindable<bool> gameActive = new Bindable<bool>(true);

        private readonly Bindable<bool> samplePlaybackDisabled = new Bindable<bool>();

        /// <summary>
        /// Whether gameplay should pause when the game window focus is lost.
        /// </summary>
        protected virtual bool PauseOnFocusLost => true;

        public Action<bool> PrepareLoaderForRestart;

        private bool isRestarting;
        private bool peersuExitControlSent;
        private bool skipExitTransition;

        private readonly Bindable<bool> storyboardReplacesBackground = new Bindable<bool>();

        public IBindable<bool> LocalUserPlaying => localUserPlaying;

        private readonly Bindable<bool> localUserPlaying = new Bindable<bool>();
        private readonly Bindable<LocalUserPlayingState> playingState = new Bindable<LocalUserPlayingState>();

        public int RestartCount;

        /// <summary>
        /// Whether the <see cref="HUDOverlay"/> is currently visible.
        /// </summary>
        public IBindable<bool> ShowingOverlayComponents = new Bindable<bool>();

        protected IBindable<bool> UseResultsV2 => useResultsV2;
        private readonly Bindable<bool> useResultsV2 = new Bindable<bool>();

        /// <summary>
        /// A flag which can be checked to decide whether we are in a state where settings that affect
        /// game balance should be allowed to be applied at the current point in time.
        /// </summary>
        public virtual bool AllowCriticalSettingsAdjustment { get; } = true;

        // Should match PlayerLoader for consistency. Cached here for the rare case we push a Player
        // without the loading screen (one such usage is the skin editor's scene library).
        [Cached]
        private OverlayColourProvider colourProvider = new OverlayColourProvider(OverlayColourScheme.Purple);

        [Resolved]
        private ScoreManager scoreManager { get; set; }

        [Resolved]
        private IAPIProvider api { get; set; }

        [Resolved(canBeNull: true)]
        private CoopGameplaySync peersuGameplaySync { get; set; }

        // Peersu! gameplay-sync state. All of these are touched on the update thread
        // (relay packets are marshalled onto it by SteamP2PSession).
        // Note: PlayerLoader keeps its loading ready gate, and Player adds a second clock-ready gate
        // inside StartGameplay() so both clocks start together after screen-transition / audio-init delays.
        private bool peersuClockStarted;
        private bool peersuAwaitingClockReady;
        private ScheduledDelegate peersuClockReadyTimeoutTask;
        private ScheduledDelegate peersuClockStartDelayTask;
        private const double PEERSU_CLOCK_READY_TIMEOUT = 3000;
        private bool peersuSuppressPlaybackBroadcast;
        private double lastPeersuScoreSendTime = -1000;
        private Action<ValueChangedEvent<long>> peersuOnTotalScoreChanged;
        private Action<ValueChangedEvent<double>> peersuOnHealthChanged;
        // Peersu! post-end overlay: shown after the local player has finished while still waiting for
        // the peer's completion. (The pre-gameplay "waiting for peer" hold lives in PlayerLoader.)
        private PeersuWaitingOverlay peersuWaitingOverlay;

        // Peersu! post-end gate: set while the local player has finished but the peer has not, so the
        // results screen is deferred until the peer completes (or a disconnect / timeout fallback fires).
        private bool peersuAwaitingPeerCompletion;
        private ScoreInfo peersuPendingResults;

        // Peersu! co-op result history and correction state, keyed by beatmap hit-object index.
        // All touched on the update thread (co-op sync events fire there).
        private readonly Dictionary<int, JudgementResult> peersuLocalResults = new();
        private readonly Dictionary<int, HitResult> peersuPendingCorrections = new();
        private readonly Dictionary<int, JudgementResult> peersuDeferredMisses = new();
        private bool peersuFinalizingPeerCompletedRound;
        private List<HitObject> peersuHitObjectJudgementOrder;
        private Dictionary<HitObject, int> peersuHitObjectIndices;
        private Action<JudgementResult> peersuOnNewJudgement;

        // Peersu! Part 5: authoritative HUD snapshot sender loop (~30 Hz + on every judgement).
        private bool peersuHudSyncActive;

        [Resolved]
        private MusicController musicController { get; set; }

        [Resolved]
        private OsuGameBase game { get; set; }

        public GameplayState GameplayState { get; private set; }

        private Ruleset ruleset;

        public BreakOverlay BreakOverlay;

        private LetterboxOverlay letterboxOverlay;

        /// <summary>
        /// Whether the gameplay is currently in a break.
        /// </summary>
        public readonly IBindable<bool> IsBreakTime = new BindableBool();

        private BreakTracker breakTracker;

        protected SkipOverlay SkipIntroOverlay { get; private set; }
        private SkipOverlay skipOutroOverlay;

        protected ScoreProcessor ScoreProcessor { get; private set; }

        protected HealthProcessor HealthProcessor { get; private set; }

        protected DrawableRuleset DrawableRuleset { get; private set; }

        protected HUDOverlay HUDOverlay { get; private set; }

        public bool LoadedBeatmapSuccessfully => DrawableRuleset?.Objects.Any() == true;

        protected GameplayClockContainer GameplayClockContainer { get; private set; }

        public DimmableStoryboard DimmableStoryboard { get; private set; }

        /// <summary>
        /// Whether failing should be allowed.
        /// By default, this checks whether all selected mods allow failing.
        /// </summary>
        protected virtual bool CheckModsAllowFailure() => GameplayState.Mods.OfType<IApplicableFailOverride>().All(m => m.PerformFail());

        public readonly PlayerConfiguration Configuration;

        /// <summary>
        /// The score for the current play session.
        /// Available only after the player is loaded.
        /// </summary>
        public Score Score { get; private set; }

        /// <summary>
        /// Create a new player instance.
        /// </summary>
        protected Player(PlayerConfiguration configuration = null)
        {
            Configuration = configuration ?? new PlayerConfiguration();
        }

        private ScreenSuspensionHandler screenSuspension;

        private DependencyContainer dependencies;

        protected override IReadOnlyDependencyContainer CreateChildDependencies(IReadOnlyDependencyContainer parent)
            => dependencies = new DependencyContainer(base.CreateChildDependencies(parent));

        protected override void LoadComplete()
        {
            base.LoadComplete();

            if (!LoadedBeatmapSuccessfully)
                return;

            PrepareReplay();

            ScoreProcessor.NewJudgement += _ => ScoreProcessor.PopulateScore(Score.ScoreInfo);
            ScoreProcessor.OnResetFromReplayFrame += () => ScoreProcessor.PopulateScore(Score.ScoreInfo);

            HealthProcessor.NewJudgement += _ => HealthProcessor.PopulateScore(Score.ScoreInfo);

            // Peersu! M8b: subscribe to gameplay sync (ready-handshake state, peer playback control)
            // and broadcast throttled score/HUD snapshots to the peer.
            if (peersuGameplaySync != null)
            {
                peersuGameplaySync.StateChanged += onPeersuGameplayStateChanged;
                peersuGameplaySync.PlaybackControlReceived += onPeersuPlaybackControlReceived;
                peersuGameplaySync.GameplayCompleteReceived += onPeersuGameplayComplete;
                peersuGameplaySync.BreakSkipReceived += onPeersuBreakSkipReceived;

                // Peersu! Part 5: judgement corrections and authoritative HUD snapshots.
                peersuGameplaySync.JudgmentSyncReceived += onPeersuJudgmentSync;
                peersuGameplaySync.CoBiasJudgmentEvaluated += onPeersuJudgmentSync;
                peersuGameplaySync.HudSyncReceived += onPeersuHudSync;

                // Peersu! Part 5: push an authoritative HUD snapshot immediately on every judgement
                // (SendHudSnapshot no-ops unless this player holds HUD authority).
                peersuOnNewJudgement = _ => sendPeersuHudSnapshot();
                ScoreProcessor.NewJudgement += peersuOnNewJudgement;

                peersuOnTotalScoreChanged = _ => onPeersuScoreChanged();
                peersuOnHealthChanged = _ => onPeersuScoreChanged();
                ScoreProcessor.TotalScore.ValueChanged += peersuOnTotalScoreChanged;
                HealthProcessor.Health.ValueChanged += peersuOnHealthChanged;
            }

            gameActive.BindValueChanged(_ => updatePauseOnFocusLostState(), true);
        }

        /// <summary>
        /// Run any recording / playback setup for replays.
        /// </summary>
        protected virtual void PrepareReplay()
        {
            DrawableRuleset.SetRecordTarget(Score);
        }

        [BackgroundDependencyLoader(true)]
        private void load(OsuConfigManager config, OsuGameBase game, CancellationToken cancellationToken)
        {
            var gameplayMods = Mods.Value.Select(m => m.DeepClone()).ToArray();

            if (gameplayMods.Any(m => m is UnknownMod))
            {
                Logger.Log("Gameplay was started with an unknown mod applied.", level: LogLevel.Important);
                return;
            }

            if (Beatmap.Value is DummyWorkingBeatmap)
                return;

            IBeatmap playableBeatmap = loadPlayableBeatmap(gameplayMods, cancellationToken);

            if (playableBeatmap == null)
                return;

            if (!ModUtils.CheckModsBelongToRuleset(ruleset, gameplayMods))
            {
                Logger.Log($@"Gameplay was started with a mod belonging to a ruleset different than '{ruleset.Description}'.", level: LogLevel.Important);
                return;
            }

            if (game != null)
                gameActive.BindTo(game.IsActive);

            DrawableRuleset = ruleset.CreateDrawableRulesetWith(playableBeatmap, gameplayMods);
            dependencies.CacheAs(DrawableRuleset);

            if (DrawableRuleset is IDrawableScrollingRuleset scrollingRuleset)
                dependencies.CacheAs(scrollingRuleset.ScrollingInfo);

            ScoreProcessor = ruleset.CreateScoreProcessor();
            ScoreProcessor.Mods.Value = gameplayMods;
            ScoreProcessor.ApplyBeatmap(playableBeatmap);

            dependencies.CacheAs(ScoreProcessor);

            HealthProcessor = gameplayMods.OfType<IApplicableHealthProcessor>().FirstOrDefault()?.CreateHealthProcessor(playableBeatmap.HitObjects[0].StartTime);
            HealthProcessor ??= ruleset.CreateHealthProcessor(playableBeatmap.HitObjects[0].StartTime);
            HealthProcessor.ApplyBeatmap(playableBeatmap);

            dependencies.CacheAs(HealthProcessor);

            InternalChildren = new Drawable[]
            {
                GameplayClockContainer = CreateGameplayClockContainer(Beatmap.Value, DrawableRuleset.GameplayStartTime),
            };

            AddInternal(screenSuspension = new ScreenSuspensionHandler(GameplayClockContainer));

            Score = CreateScore(playableBeatmap);

            // ensure the score is in a consistent state with the current player.
            Score.ScoreInfo.BeatmapInfo = Beatmap.Value.BeatmapInfo;
            Score.ScoreInfo.BeatmapHash = Beatmap.Value.BeatmapInfo.Hash;
            Score.ScoreInfo.Ruleset = ruleset.RulesetInfo;
            Score.ScoreInfo.Mods = gameplayMods;

            dependencies.CacheAs(GameplayState = new GameplayState(playableBeatmap, ruleset, gameplayMods, Score, ScoreProcessor, HealthProcessor, Beatmap.Value.Storyboard, PlayingState));

            var rulesetSkinProvider = new RulesetSkinProvidingContainer(ruleset, playableBeatmap, Beatmap.Value.Skin);
            config.BindWith(OsuSetting.BeatmapSkins, rulesetSkinProvider.BeatmapSkins);
            config.BindWith(OsuSetting.BeatmapColours, rulesetSkinProvider.BeatmapColours);
            config.BindWith(OsuSetting.BeatmapHitsounds, rulesetSkinProvider.BeatmapHitsounds);

            GameplayClockContainer.Add(new GameplayScrollWheelHandling());

            // needs to exist in frame stable content, but is used by underlay layers so make sure assigned early.
            breakTracker = new BreakTracker(DrawableRuleset.GameplayStartTime, ScoreProcessor)
            {
                Breaks = Beatmap.Value.Beatmap.Breaks
            };

            // load the skinning hierarchy first.
            // this is intentionally done in two stages to ensure things are in a loaded state before exposing the ruleset to skin sources.
            GameplayClockContainer.Add(rulesetSkinProvider);

            if (cancellationToken.IsCancellationRequested)
                return;

            rulesetSkinProvider.AddRange(new Drawable[]
            {
                failAnimationContainer = new FailAnimationContainer(DrawableRuleset)
                {
                    OnComplete = onFailComplete,
                    Children = new[]
                    {
                        // underlay and gameplay should have access to the skinning sources.
                        createUnderlayComponents(Beatmap.Value),
                        createGameplayComponents()
                    }
                },
                FailOverlay = new FailOverlay
                {
                    SaveReplay = Configuration.AllowUserInteraction ? async () => await prepareAndImportScoreAsync(true).ConfigureAwait(false) : null,
                    OnRetry = Configuration.AllowUserInteraction ? () => Restart() : null,
                    OnQuit = () => PerformExitWithConfirmation(),
                },
            });

            if (cancellationToken.IsCancellationRequested)
                return;

            GameplayClockContainer.Add(exitOverlay = new HotkeyExitOverlay
            {
                Depth = float.MinValue,
                Action = () =>
                {
                    if (!this.IsCurrentScreen()) return;

                    PerformExit(skipTransition: true);
                },
            });

            if (Configuration.AllowRestart)
            {
                GameplayClockContainer.Add(retryOverlay = new HotkeyRetryOverlay
                {
                    Depth = float.MinValue,
                    Action = () =>
                    {
                        if (!this.IsCurrentScreen()) return;

                        Restart(true);
                    },
                });
            }

            dependencies.CacheAs(DrawableRuleset.FrameStableClock);
            dependencies.CacheAs<IGameplayClock>(DrawableRuleset.FrameStableClock);

            letterboxOverlay.Clock = DrawableRuleset.FrameStableClock;
            letterboxOverlay.ProcessCustomClock = false;

            // add the overlay components as a separate step as they proxy some elements from the above underlay/gameplay components.
            // also give the overlays the ruleset skin provider to allow rulesets to potentially override HUD elements (used to disable combo counters etc.)
            // we may want to limit this in the future to disallow rulesets from outright replacing elements the user expects to be there.
            failAnimationContainer.Add(createOverlayComponents());

            // Used by ReplaySettingsOverlay for button positioning.
            dependencies.CacheAs(HUDOverlay);

            if (!DrawableRuleset.AllowGameplayOverlays)
            {
                HUDOverlay.ShowHud.Value = false;
                HUDOverlay.ShowHud.Disabled = true;
                BreakOverlay.Hide();
            }

            DrawableRuleset.FrameStableClock.WaitingOnFrames.BindValueChanged(waiting =>
            {
                if (waiting.NewValue)
                    GameplayClockContainer.Stop();
                else
                    GameplayClockContainer.Start();
            });

            DrawableRuleset.IsPaused.BindValueChanged(_ =>
            {
                updateGameplayState();
                updateSampleDisabledState();
            });

            DrawableRuleset.FrameStableClock.IsCatchingUp.BindValueChanged(_ => updateSampleDisabledState());

            DrawableRuleset.HasReplayLoaded.BindValueChanged(_ => updateGameplayState());

            // bind clock into components that require it
            ((IBindable<bool>)DrawableRuleset.IsPaused).BindTo(GameplayClockContainer.IsPaused);

            // Peersu! Part 2: mirror the gameplay pause state onto the co-op sync for co-op pause
            // awareness. The menu-cursor ghost overlay is hidden for the whole co-op round (paused
            // included) — during a round the peer's real cursor is streamed in gamefield space via
            // CoopInputBridge instead of the overlay's window-normalised format (see CoopMenuCursorOverlay).
            // Cast to IBindable<bool> to match the clock's property type — Bindable<T>'s own BindTo overload
            // hides the interface member (same pattern as the ruleset binding just above).
            if (peersuGameplaySync != null)
                ((IBindable<bool>)peersuGameplaySync.IsPaused).BindTo(GameplayClockContainer.IsPaused);

            DrawableRuleset.NewResult += onPeersuNewResult;

            DrawableRuleset.RevertResult += r =>
            {
                HealthProcessor.RevertResult(r);
                ScoreProcessor.RevertResult(r);

                if (peersuGameplaySync?.IsActive == true)
                {
                    int index = getPeersuHitObjectIndex(r.HitObject);

                    if (index >= 0)
                    {
                        peersuLocalResults.Remove(index);
                        peersuPendingCorrections.Remove(index);
                        peersuDeferredMisses.Remove(index);
                    }
                }
            };

            DimmableStoryboard.HasStoryboardEnded.ValueChanged += _ => checkScoreCompleted();

            // Bind the judgement processors to ourselves
            ScoreProcessor.HasCompleted.BindValueChanged(_ => checkScoreCompleted());
            HealthProcessor.Failed += onFail;

            // Provide judgement processors to mods after they're loaded so that they're on the gameplay clock,
            // this is required for mods that apply transforms to these processors.
            ScoreProcessor.OnLoadComplete += _ =>
            {
                foreach (var mod in gameplayMods.OfType<IApplicableToScoreProcessor>())
                    mod.ApplyToScoreProcessor(ScoreProcessor);
            };

            HealthProcessor.OnLoadComplete += _ =>
            {
                foreach (var mod in gameplayMods.OfType<IApplicableToHealthProcessor>())
                    mod.ApplyToHealthProcessor(HealthProcessor);
            };

            IsBreakTime.BindTo(breakTracker.IsBreakTime);
            IsBreakTime.BindValueChanged(onBreakTimeChanged, true);

            config.BindWith(OsuSetting.UseResultsV2, useResultsV2);
        }

        protected virtual GameplayClockContainer CreateGameplayClockContainer(WorkingBeatmap beatmap, double gameplayStart) => new MasterGameplayClockContainer(beatmap, gameplayStart);

        private Drawable createUnderlayComponents(WorkingBeatmap working)
        {
            var container = new Container
            {
                RelativeSizeAxes = Axes.Both,
                Children = new Drawable[]
                {
                    DimmableStoryboard = new DimmableStoryboard(GameplayState.Storyboard, GameplayState.Mods)
                    {
                        RelativeSizeAxes = Axes.Both
                    },
                    letterboxOverlay = new LetterboxOverlay
                    {
                        BreakTracker = breakTracker,
                        Alpha = working.Beatmap.LetterboxInBreaks ? 1 : 0,
                    },
                    new KiaiGameplayFountains(),
                },
            };

            return container;
        }

        private Drawable createGameplayComponents() => new ScalingContainer(ScalingMode.Gameplay)
        {
            Children = new Drawable[]
            {
                DrawableRuleset.With(r =>
                    r.FrameStableComponents.Children = new Drawable[]
                    {
                        ScoreProcessor,
                        HealthProcessor,
                        new ComboEffects(ScoreProcessor),
                        breakTracker,
                    }),
            }
        };

        private Drawable createOverlayComponents()
        {
            var container = new Container
            {
                RelativeSizeAxes = Axes.Both,
                Children = new[]
                {
                    DimmableStoryboard.OverlayLayerContainer.CreateProxy(),
                    HUDOverlay = new HUDOverlay(DrawableRuleset, GameplayState.Mods, Configuration)
                    {
                        HoldToQuit =
                        {
                            Action = () => PerformExitWithConfirmation(),
                            IsPaused = { BindTarget = GameplayClockContainer.IsPaused },
                            ReplayLoaded = { BindTarget = DrawableRuleset.HasReplayLoaded },
                        },
                        InputCountController =
                        {
                            IsCounting =
                            {
                                Value = false
                            },
                        },
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre
                    },
                    BreakOverlay = new BreakOverlay(ScoreProcessor)
                    {
                        Clock = DrawableRuleset.FrameStableClock,
                        ProcessCustomClock = false,
                        BreakTracker = breakTracker,
                    },
                    // display the cursor above some HUD elements.
                    DrawableRuleset.Cursor?.CreateProxy() ?? new Container(),
                    SkipIntroOverlay = CreateSkipOverlay(DrawableRuleset.GameplayStartTime).With(o =>
                    {
                        o.RequestSkip = RequestIntroSkip;
                    }),
                    skipOutroOverlay = new SkipOverlay(GameplayState.Storyboard.LatestEventTime ?? 0)
                    {
                        RequestSkip = () => progressToResults(false),
                        Alpha = 0
                    },
                    DrawableRuleset.ResumeOverlay?.CreateProxy() ?? new Container(),
                    PauseOverlay = new PauseOverlay
                    {
                        OnResume = Resume,
                        Retries = RestartCount,
                        OnRetry = () => Restart(),
                        OnQuit = () => PerformExitWithConfirmation(),
                    },
                    // Peersu! "waiting for players" overlay. Always the last child so it renders on top
                    // of the other overlays. Hidden by default; shown during the ready handshake and after
                    // the local player has completed while waiting for the peer.
                    peersuWaitingOverlay = new PeersuWaitingOverlay(),
                },
            };

            if (!Configuration.AllowSkipping || !DrawableRuleset.AllowGameplayOverlays)
            {
                SkipIntroOverlay.Expire();
                skipOutroOverlay.Expire();
            }

            return container;
        }

        protected virtual SkipOverlay CreateSkipOverlay(double startTime) => new SkipOverlay(startTime);

        private void onBreakTimeChanged(ValueChangedEvent<bool> isBreakTime)
        {
            updateGameplayState();
            updatePauseOnFocusLostState();
            HUDOverlay.InputCountController.IsCounting.Value = !isBreakTime.NewValue;
        }

        private void updateGameplayState()
        {
            bool inGameplay = !DrawableRuleset.HasReplayLoaded.Value && !GameplayState.HasPassed && !GameplayState.HasFailed;
            bool inBreak = breakTracker.IsBreakTime.Value || DrawableRuleset.IsPaused.Value;

            if (inGameplay)
                playingState.Value = inBreak ? LocalUserPlayingState.Break : LocalUserPlayingState.Playing;
            else
                playingState.Value = LocalUserPlayingState.NotPlaying;

            localUserPlaying.Value = playingState.Value == LocalUserPlayingState.Playing;
            OverlayActivationMode.Value = playingState.Value == LocalUserPlayingState.Playing ? OverlayActivation.Disabled : OverlayActivation.UserTriggered;
        }

        private void updateSampleDisabledState()
        {
            samplePlaybackDisabled.Value = DrawableRuleset.FrameStableClock.IsCatchingUp.Value || GameplayClockContainer.IsPaused.Value;
        }

        private void updatePauseOnFocusLostState()
        {
            if (!PauseOnFocusLost || !pausingSupportedByCurrentState || breakTracker.IsBreakTime.Value)
                return;

            if (gameActive.Value == false)
            {
                bool paused = Pause();

                // if the initial pause could not be satisfied, the pause cooldown may be active.
                // reschedule the pause attempt until it can be achieved.
                if (!paused)
                    Scheduler.AddOnce(updatePauseOnFocusLostState);
            }
        }

        private IBeatmap loadPlayableBeatmap(Mod[] gameplayMods, CancellationToken cancellationToken)
        {
            IBeatmap playable;

            try
            {
                if (Beatmap.Value.Beatmap == null)
                    throw new InvalidOperationException("Beatmap was not loaded");

                var rulesetInfo = Ruleset.Value ?? Beatmap.Value.BeatmapInfo.Ruleset;
                ruleset = rulesetInfo.CreateInstance();

                if (ruleset == null)
                    throw new RulesetLoadException("Instantiation failure");

                try
                {
                    playable = Beatmap.Value.GetPlayableBeatmap(ruleset.RulesetInfo, gameplayMods, cancellationToken);
                }
                catch (BeatmapInvalidForRulesetException)
                {
                    Logger.Log($"The current beatmap is not playable in {ruleset.RulesetInfo.Name}!", level: LogLevel.Important);
                    return null;
                }

                if (playable.HitObjects.Count == 0)
                {
                    Logger.Log("Beatmap contains no hit objects!", level: LogLevel.Important);
                    return null;
                }
            }
            catch (OperationCanceledException)
            {
                // Load has been cancelled. No logging is required.
                return null;
            }
            catch (Exception e)
            {
                Logger.Error(e, "Could not load beatmap successfully!");
                //couldn't load, hard abort!
                return null;
            }

            return playable;
        }

        /// <summary>
        /// Attempts to complete a user request to exit gameplay, with confirmation.
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item>This should only be called in response to a user interaction. Exiting is not guaranteed.</item>
        /// <item>This will interrupt any pending progression to the results screen, even if the transition has begun.</item>
        /// </list>
        ///
        /// This method will show the pause or fail dialog before performing an exit.
        /// If a dialog is not yet displayed, the exit will be blocked and the relevant dialog will display instead.
        /// </remarks>
        /// <returns>Whether this call resulted in a final exit.</returns>
        protected bool PerformExitWithConfirmation()
        {
            bool pauseOrFailDialogVisible =
                PauseOverlay.State.Value == Visibility.Visible || FailOverlay.State.Value == Visibility.Visible;

            if (!pauseOrFailDialogVisible)
            {
                // if the fail animation is currently in progress, accelerate it (it will show the pause dialog on completion).
                if (ValidForResume && GameplayState.HasFailed)
                {
                    failAnimationContainer.FinishTransforms(true);
                    return false;
                }

                // even if this call has requested a dialog, there is a chance the current player mode doesn't support pausing.
                if (pausingSupportedByCurrentState)
                {
                    // in the case a dialog needs to be shown, attempt to pause and show it.
                    // this may fail (see internal checks in Pause()) but the fail cases are temporary, so don't fall through to Exit().
                    Pause();
                    return false;
                }
            }

            return PerformExit();
        }

        /// <summary>
        /// Attempts to complete a user request to exit gameplay.
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item>This should only be called in response to a user interaction. Exiting is not guaranteed.</item>
        /// <item>This will interrupt any pending progression to the results screen, even if the transition has begun.</item>
        /// </list>
        /// </remarks>
        /// <param name="skipTransition">Whether the exit should perform without a transition, because the screen had faded to black already.</param>
        /// <returns>Whether this call resulted in a final exit.</returns>
        protected bool PerformExit(bool skipTransition = false)
        {
            // Matching osu!stable behaviour, if the results screen is pending and the user requests an exit,
            // show the results instead.
            if (GameplayState.HasPassed && !isRestarting)
            {
                progressToResults(false);
                return false;
            }

            // import current score if possible.
            prepareAndImportScoreAsync();

            if (this.IsCurrentScreen())
            {
                skipExitTransition = skipTransition;

                // Peersu!: tell the peer this player is exiting (restarts broadcast PLAYBACK_RESTART
                // from Restart() instead, so they are excluded here).
                if (!isRestarting && peersuGameplaySync != null && (peersuGameplaySync.IsActive || peersuGameplaySync.IsCoopSessionActive))
                {
                    peersuExitControlSent = true;
                    broadcastPeersuPlaybackControl(CoopProtocol.PLAYBACK_EXIT, GameplayClockContainer?.CurrentTime ?? 0);
                }

                // The actual exit is performed if
                // - the pause / fail dialog was not requested
                // - the pause / fail dialog was requested but is already displayed (user showing intention to exit).
                // - the pause / fail dialog was requested but couldn't be displayed due to the type or state of this Player instance.
                this.Exit();
            }
            else
            {
                // May be restarting from results screen.
                if (this.GetChildScreen() != null)
                    this.MakeCurrent();
            }

            return true;
        }

        protected virtual void RequestIntroSkip()
        {
            // Peersu! QoL: host state was removed from gameplay — either player may trigger the intro
            // skip. The post-skip clock position is broadcast below regardless of which side pressed,
            // so the peer always seeks to the exact same time (stale targets are ignored on receipt).
            double timeBefore = GameplayClockContainer?.CurrentTime ?? 0;

            PerformIntroSkip();

            // Peersu! Part 3: broadcast the post-skip clock position (MSG_PLAYBACK_CONTROL / SKIP) so the
            // peer seeks to the exact same time and both players resume in lockstep. MasterGameplayClock-
            // Container.Skip seeks synchronously, so CurrentTime is already the skip target here.
            // Ignore no-op or negligible skips (e.g. clicking skip right at the start of the map).
            double timeAfter = GameplayClockContainer?.CurrentTime ?? 0;

            if (peersuGameplaySync != null && peersuGameplaySync.IsCoopSessionActive && timeAfter > timeBefore + 10)
                broadcastPeersuPlaybackControl(CoopProtocol.PLAYBACK_SKIP, timeAfter);
        }

        /// <summary>
        /// Skip forward to the next valid skip point.
        /// </summary>
        /// <param name="fullLength"><c>true</c> to skip as close to gameplay as possible, or <c>false</c> to skip only to the next valid skip point.</param>
        protected void PerformIntroSkip(bool fullLength = false)
        {
            // user requested skip
            // disable sample playback to stop currently playing samples and perform skip
            samplePlaybackDisabled.Value = true;

            (GameplayClockContainer as MasterGameplayClockContainer)?.Skip(fullLength);

            // return samplePlaybackDisabled.Value to what is defined by the beatmap's current state
            updateSampleDisabledState();
        }

        /// <summary>
        /// Peersu! Part 1 (break skip sync): while the gameplay clock is inside a break period, the
        /// skip key (<see cref="GlobalAction.SkipCutscene"/> — Space / mouse button 5) skips the break.
        /// </summary>
        /// <remarks>
        /// In a co-op session whichever player presses the skip broadcasts the shared post-break target
        /// (MSG_BREAK_SKIP, reliably) before seeking its own clock, so both players land on the exact
        /// same time regardless of who pressed. The receiver's handler ignores stale broadcasts (its
        /// clock already reached the target), so simultaneous presses converge instead of double-seeking
        /// (see <see cref="onPeersuBreakSkipReceived"/>).
        /// </remarks>
        public bool OnPressed(KeyBindingPressEvent<GlobalAction> e)
        {
            if (e.Repeat || e.Action != GlobalAction.SkipCutscene)
                return false;

            // Only active while the clock is actually inside a break period.
            var currentPeriod = breakTracker?.CurrentPeriod.Value;
            if (currentPeriod == null)
                return false;

            double targetSongTimeMs = currentPeriod.Value.End;

            // Broadcast before seeking so the peer's clock lands on the same target time. Both sides
            // compute the identical target from their synced break periods, so this is safe (and
            // required) from either role — a client-only swallow left the pressing player stuck in
            // the break until the host happened to press too.
            if (peersuGameplaySync != null && peersuGameplaySync.IsCoopSessionActive)
            {
                bool sent = peersuGameplaySync.BroadcastBreakSkip(targetSongTimeMs);
                Logger.Log(sent
                    ? $"Peersu!: broadcasting break skip to {targetSongTimeMs:F0} ms."
                    : $"Peersu!: break skip broadcast to {targetSongTimeMs:F0} ms FAILED — peer will not mirror the seek.");
            }

            Logger.Log($"Peersu!: local break skip — seeking to {targetSongTimeMs:F0} ms.");
            Seek(targetSongTimeMs);

            return true;
        }

        public void OnReleased(KeyBindingReleaseEvent<GlobalAction> e)
        {
        }

        /// <summary>
        /// Peersu! Part 1: the host skipped the current beatmap break and broadcast the shared target
        /// time (MSG_BREAK_SKIP). Seek the local clock there so both players resume in sync.
        /// </summary>
        private void onPeersuBreakSkipReceived(double targetSongTimeMs)
        {
            if (GameplayClockContainer == null)
            {
                Logger.Log($"Peersu!: peer break skip to {targetSongTimeMs:F0} ms dropped — no gameplay clock yet.");
                return;
            }

            // Ignore stale broadcasts (the local clock has already reached/passed the target time).
            if (GameplayClockContainer.CurrentTime >= targetSongTimeMs)
            {
                Logger.Log($"Peersu!: peer break skip to {targetSongTimeMs:F0} ms ignored as stale — local clock already at {GameplayClockContainer.CurrentTime:F0} ms.");
                return;
            }

            Logger.Log($"Peersu!: peer break skip received at {targetSongTimeMs:F0} ms (local was {GameplayClockContainer.CurrentTime:F0} ms); seeking immediately.");
            Seek(targetSongTimeMs);
        }

        /// <summary>
        /// Seek to a specific time in gameplay.
        /// </summary>
        /// <param name="time">The destination time to seek to.</param>
        public void Seek(double time) => GameplayClockContainer.Seek(time);

        private ScheduledDelegate frameStablePlaybackResetDelegate;

        /// <summary>
        /// Specify and seek to a custom start time from which gameplay should be observed.
        /// </summary>
        /// <remarks>
        /// This performs a non-frame-stable seek. Intermediate hitobject judgements may not be applied or reverted correctly during this seek.
        /// </remarks>
        /// <param name="time">The destination time to seek to.</param>
        protected void SetGameplayStartTime(double time)
        {
            if (frameStablePlaybackResetDelegate?.Cancelled == false && !frameStablePlaybackResetDelegate.Completed)
                frameStablePlaybackResetDelegate.RunTask();

            bool wasFrameStable = DrawableRuleset.FrameStablePlayback;
            DrawableRuleset.FrameStablePlayback = false;

            GameplayClockContainer.Reset(time);

            // Delay resetting frame-stable playback for one frame to give the FrameStabilityContainer a chance to seek.
            frameStablePlaybackResetDelegate = ScheduleAfterChildren(() => DrawableRuleset.FrameStablePlayback = wasFrameStable);
        }

        /// <summary>
        /// Restart gameplay via a parent <see cref="PlayerLoader"/>.
        /// <remarks>This can be called from a child screen in order to trigger the restart process.</remarks>
        /// </summary>
        /// <param name="quickRestart">Whether a quick restart was requested (skipping intro etc.).</param>
        /// <returns>Whether this call resulted in a restart.</returns>
        public bool Restart(bool quickRestart = false)
        {
            if (!Configuration.AllowRestart)
                return false;

            isRestarting = true;

            // Peersu!: guarantee an active round first — a retry from the fail overlay or the results
            // screen can arrive after the round was already deactivated (both peers reported their
            // completion). Reactivate it while the session is still connected, then tell the peer
            // about the restart and reset the ready state so both fresh player instances re-run the
            // ready handshake instead of trusting stale readiness from the previous run.
            if (peersuGameplaySync != null && peersuGameplaySync.EnsureRoundActiveForRestart())
            {
                peersuGameplaySync.ResetRoundReadyState();
                broadcastPeersuPlaybackControl(CoopProtocol.PLAYBACK_RESTART, GameplayClockContainer?.CurrentTime ?? 0);
            }

            // at the point of restarting the track should either already be paused or the volume should be zero.
            // stopping here is to ensure music doesn't become audible after exiting back to PlayerLoader.
            musicController.Stop();

            skipExitTransition = quickRestart;
            PrepareLoaderForRestart?.Invoke(quickRestart);

            return PerformExit(quickRestart);
        }

        /// <summary>
        /// This delegate, when set, means the results screen has been queued to appear.
        /// The display of the results screen may be delayed by any work being done in <see cref="PrepareScoreForResultsAsync"/>.
        /// </summary>
        /// <remarks>
        /// Once set, this can *only* be cancelled by rewinding, ie. if <see cref="JudgementProcessor.HasCompleted">ScoreProcessor.HasCompleted</see> becomes <see langword="false"/>.
        /// Even if the user requests an exit, it will forcefully proceed to the results screen (see special case in <see cref="OnExiting"/>).
        /// </remarks>
        private ScheduledDelegate resultsDisplayDelegate;

        /// <summary>
        /// A task which asynchronously prepares a completed score for display at results.
        /// This may include performing net requests or importing the score into the database, generally to ensure things are in a sane state for the play session.
        /// </summary>
        private Task<ScoreInfo> prepareScoreForDisplayTask;

        /// <summary>
        /// Handles changes in player state which may progress the completion of gameplay / this screen's lifetime.
        /// </summary>
        private void checkScoreCompleted()
        {
            // If this player instance is in the middle of an exit, don't attempt any kind of state update.
            if (!this.IsCurrentScreen())
                return;

            // Handle cases of arriving at this method when not in a completed state.
            // - When a storyboard completion triggered this call earlier than gameplay finishes.
            // - When a replay has been rewound before a queued resultsDisplayDelegate has run.
            //
            // Currently, even if this scenario is hit, prepareAndImportScoreAsync has already been queued (and potentially run).
            // In the scenarios above, this is a non-issue, but it still feels a bit convoluted to have to cancel in this method.
            // Maybe this can be improved with further refactoring.
            if (!ScoreProcessor.HasCompleted.Value)
            {
                resultsDisplayDelegate?.Cancel();
                resultsDisplayDelegate = null;

                GameplayState.HasPassed = false;
                ValidForResume = true;
                skipOutroOverlay.Hide();
                return;
            }

            // Only show the completion screen if the player hasn't failed
            if (GameplayState.HasFailed)
            {
                // Peersu! (Run 7 Part 3): report the fail the moment it happens instead of waiting for
                // the exit path — the peer's post-end gate resolves immediately rather than arming its
                // safety timeout while we sit on the fail overlay. SendGameplayComplete is idempotent,
                // so the OnExiting send is a harmless no-op afterwards.
                if (peersuGameplaySync != null && peersuGameplaySync.IsActive)
                    peersuGameplaySync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_FAILED);

                return;
            }

            GameplayState.HasPassed = true;

            // Peersu! (Run 7 Part 3): report completion as soon as the score completes, before the
            // results-display delay and storyboard outro — the peer can then clear its own "Waiting for
            // player..." hold early, and our post-end gate only arms if the peer is genuinely still
            // playing. Idempotent, so the later results-path send is a no-op.
            if (peersuGameplaySync != null && peersuGameplaySync.IsActive)
                peersuGameplaySync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED);

            // Setting this early in the process means that even if something were to go wrong in the order of events following, there
            // is no chance that a user could return to the (already completed) Player instance from a child screen.
            ValidForResume = false;

            bool storyboardStillRunning = DimmableStoryboard.ContentDisplayed && !DimmableStoryboard.HasStoryboardEnded.Value;

            // If the current beatmap has a storyboard, this method will be called again on storyboard completion.
            // Alternatively, the user may press the outro skip button, forcing immediate display of the results screen.
            if (storyboardStillRunning)
            {
                skipOutroOverlay.Show();
                return;
            }

            progressToResults(true);
        }

        /// <summary>
        /// Queue the results screen for display.
        /// </summary>
        /// <remarks>
        /// A final display will only occur once all work is completed in <see cref="PrepareScoreForResultsAsync"/>. This means that even after calling this method, the results screen will never be shown until <see cref="JudgementProcessor.HasCompleted">ScoreProcessor.HasCompleted</see> becomes <see langword="true"/>.
        /// </remarks>
        /// <param name="withDelay">Whether a minimum delay (<see cref="RESULTS_DISPLAY_DELAY"/>) should be added before the screen is displayed.</param>
        private void progressToResults(bool withDelay)
        {
            if (!Configuration.ShowResults)
                return;

            // Setting this early in the process means that even if something were to go wrong in the order of events following, there
            // is no chance that a user could return to the (already completed) Player instance from a child screen.
            ValidForResume = false;

            double delay = withDelay ? RESULTS_DISPLAY_DELAY : 0;

            resultsDisplayDelegate?.Cancel();
            resultsDisplayDelegate = new ScheduledDelegate(() =>
            {
                if (prepareScoreForDisplayTask == null)
                {
                    // Try importing score since the task hasn't been invoked yet.
                    prepareAndImportScoreAsync();
                    return;
                }

                if (!prepareScoreForDisplayTask.IsCompleted)
                    // If the asynchronous preparation has not completed, keep repeating this delegate.
                    return;

                resultsDisplayDelegate?.Cancel();

                if (prepareScoreForDisplayTask.GetResultSafely() == null)
                {
                    // If score import did not occur, we do not want to show the results screen.
                    return;
                }

                if (!this.IsCurrentScreen())
                    // This player instance may already be in the process of exiting.
                    return;

                // Peersu! post-end gate (stable-style): if a co-op round is active and the peer has not
                // reported completion yet, send our own completion and wait for theirs before displaying
                // results. The deferred push happens in onPeersuGameplayComplete / the fallbacks below.
                if (peersuGameplaySync != null && peersuGameplaySync.IsActive && !peersuGameplaySync.PeerPlayerCompleted)
                {
                    peersuGameplaySync.SendGameplayComplete(GameplayState.HasPassed
                        ? CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED
                        : CoopProtocol.GAMEPLAY_OUTCOME_FAILED);

                    peersuAwaitingPeerCompletion = true;
                    peersuPendingResults = prepareScoreForDisplayTask.GetResultSafely();

                    peersuWaitingOverlay?.ShowWaiting("Waiting for peer");
                    Scheduler.AddDelayed(onPeersuPostEndTimeoutFallback, PEERSU_POST_END_TIMEOUT);
                    return;
                }

                OnShowingResults?.Invoke();

                // Peersu! M8b: report completion to the peer as soon as results are about to display.
                if (peersuGameplaySync != null && peersuGameplaySync.IsActive)
                    peersuGameplaySync.SendGameplayComplete(GameplayState.HasPassed
                        ? CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED
                        : CoopProtocol.GAMEPLAY_OUTCOME_FAILED);
                this.Push(CreateResults(prepareScoreForDisplayTask.GetResultSafely()));
            }, Time.Current + delay, 50);

            Scheduler.Add(resultsDisplayDelegate);
        }

        /// <summary>
        /// Asynchronously run score preparation operations (database import, online submission etc.).
        /// </summary>
        /// <param name="forceImport">Whether the score should be imported even if non-passing (or the current configuration doesn't allow for it).</param>
        /// <returns>The final score.</returns>
        [ItemCanBeNull]
        private Task<ScoreInfo> prepareAndImportScoreAsync(bool forceImport = false)
        {
            // Ensure we are not writing to the replay any more, as we are about to consume and store the score.
            DrawableRuleset.SetRecordTarget(null);

            if (prepareScoreForDisplayTask != null)
                return prepareScoreForDisplayTask;

            // We do not want to import the score in cases where we don't show results
            bool canShowResults = Configuration.ShowResults && ScoreProcessor.HasCompleted.Value && GameplayState.HasPassed;
            if (!canShowResults && !forceImport)
                return Task.FromResult<ScoreInfo>(null);

            // Clone score before beginning any async processing.
            // - Must be run synchronously as the score may potentially be mutated in the background.
            // - Must be cloned for the same reason.
            Score scoreCopy = Score.DeepClone();

            return prepareScoreForDisplayTask = Task.Run(async () =>
            {
                try
                {
                    await PrepareScoreForResultsAsync(scoreCopy).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, @"Score preparation failed!");
                }

                try
                {
                    await ImportScore(scoreCopy).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, @"Score import failed!");
                }

                return scoreCopy.ScoreInfo;
            });
        }

        #region Fail Logic

        protected FailOverlay FailOverlay { get; private set; }

        private FailAnimationContainer failAnimationContainer;

        private bool onFail()
        {
            // Failing after the quit sequence has started may cause weird side effects with the fail animation / effects.
            if (GameplayState.HasQuit)
                return false;

            if (!CheckModsAllowFailure())
                return false;

            PerformFail();
            return true;
        }

        /// <summary>
        /// Called when the player is determined to have failed.
        /// </summary>
        protected virtual void PerformFail()
        {
            // Peersu!: failing is strictly single-use. Co-op judgement corrections can revert and re-apply
            // results after the fail has already been triggered (a correction revert clears
            // HealthProcessor's fail flag), which would otherwise re-enter this path and restart the fail
            // animation / re-conclude the score. Ignore any repeat trigger cleanly.
            if (GameplayState.HasFailed)
                return;

            Debug.Assert(!GameplayState.HasFailed);
            Debug.Assert(!GameplayState.HasPassed);
            Debug.Assert(!GameplayState.HasQuit);

            GameplayState.HasFailed = true;

            // Peersu! (Run 7 Part 3): tell the peer we failed immediately so their post-end gate can
            // resolve without arming the safety timeout. Idempotent; the OnExiting FAILED/EXITED send
            // becomes a no-op.
            if (peersuGameplaySync != null && peersuGameplaySync.IsActive)
                peersuGameplaySync.SendGameplayComplete(CoopProtocol.GAMEPLAY_OUTCOME_FAILED);

            updateGameplayState();

            // There is a chance that we could be in a paused state as the ruleset's internal clock (see FrameStabilityContainer)
            // could process an extra frame after the GameplayClock is stopped.
            // In such cases we want the fail state to precede a user triggered pause.
            if (PauseOverlay.State.Value == Visibility.Visible)
                PauseOverlay.Hide();

            bool restartOnFail = GameplayState.Mods.OfType<IApplicableFailOverride>().Any(m => m.RestartOnFail);
            if (!restartOnFail)
                failAnimationContainer.Start();

            // Failures can be triggered either by a judgement, or by a mod.
            //
            // For the case of a judgement, due to ordering considerations, ScoreProcessor will not have received
            // the final judgement which triggered the failure yet (see DrawableRuleset.NewResult handling above).
            //
            // A schedule here ensures that any lingering judgements from the current frame are applied before we
            // finalise the score as "failed".
            Schedule(() =>
            {
                ConcludeFailedScore(Score);

                if (restartOnFail)
                    Restart(true);
            });
        }

        /// <summary>
        /// Performs last operations on the supplied <paramref name="score"/> before this <see cref="Player"/> is definitively exited due to failing.
        /// </summary>
        protected virtual void ConcludeFailedScore(Score score)
        {
            ScoreProcessor.FailScore(score.ScoreInfo);
        }

        /// <summary>
        /// Invoked when the fail animation has finished.
        /// </summary>
        private void onFailComplete()
        {
            GameplayClockContainer.Stop();

            FailOverlay.Retries = RestartCount;
            FailOverlay.Show();
        }

        #endregion

        #region Pause Logic

        public bool IsResuming { get; private set; }

        /// <summary>
        /// The amount of gameplay time after which a second pause is allowed.
        /// </summary>
        protected virtual double PauseCooldownDuration => 1000;

        protected PauseOverlay PauseOverlay { get; private set; }

        private double? lastPauseActionTime;

        private HotkeyRetryOverlay retryOverlay;
        private HotkeyExitOverlay exitOverlay;

        protected bool PauseCooldownActive =>
            PlayingState.Value == LocalUserPlayingState.Playing && lastPauseActionTime.HasValue && GameplayClockContainer.CurrentTime < lastPauseActionTime + PauseCooldownDuration;

        /// <summary>
        /// A set of conditionals which defines whether the current game state and configuration allows for
        /// pausing to be attempted via <see cref="Pause"/>. If false, the game should generally exit if a user pause
        /// is attempted.
        /// </summary>
        private bool pausingSupportedByCurrentState =>
            // must pass basic screen conditions (beatmap loaded, instance allows pause)
            LoadedBeatmapSuccessfully && Configuration.AllowPause && ValidForResume
            // replays cannot be paused and exit immediately
            && !DrawableRuleset.HasReplayLoaded.Value
            // cannot pause if we are already in a fail state
            && !GameplayState.HasFailed;

        private bool canResume =>
            // cannot resume from a non-paused state
            GameplayClockContainer.IsPaused.Value
            // cannot resume if we are already in a fail state
            && !GameplayState.HasFailed
            // already resuming
            && !IsResuming;

        public virtual bool Pause()
        {
            if (!pausingSupportedByCurrentState) return false;

            if (!IsResuming && PauseCooldownActive)
                return false;

            if (IsResuming)
            {
                DrawableRuleset.CancelResume();
                IsResuming = false;
            }

            GameplayClockContainer.Stop();
            PauseOverlay.Show();
            lastPauseActionTime = GameplayClockContainer.CurrentTime;
            broadcastPeersuPlaybackControl(CoopProtocol.PLAYBACK_PAUSE, lastPauseActionTime ?? 0);
            return true;
        }

        public void Resume()
        {
            if (!canResume) return;

            IsResuming = true;
            PauseOverlay.Hide();

            // breaks and time-based conditions may allow instant resume.
            if (breakTracker.IsBreakTime.Value)
                completeResume();
            else
                DrawableRuleset.RequestResume(completeResume);

            void completeResume()
            {
                // Peersu! Run 3: broadcast RESUME only once the resume overlay has actually completed
                // (the cursor-ring click finished), so the peer resumes at the same moment we do — if
                // the ring is cancelled, no RESUME is sent and the peer stays paused.
                broadcastPeersuPlaybackControl(CoopProtocol.PLAYBACK_RESUME, lastPauseActionTime ?? 0);
                GameplayClockContainer.Start();
                IsResuming = false;
            }
        }

        #endregion

        #region Peersu! gameplay sync

        /// <summary>
        /// Peersu! M8b: broadcast a playback control action to the peer, unless suppressed (i.e. this
        /// pause/resume was itself triggered by the peer's packet).
        /// </summary>
        private void broadcastPeersuPlaybackControl(byte control, double timestampMs)
        {
            if (peersuSuppressPlaybackBroadcast)
                return;

            bool exitDuringInactiveRound = control == CoopProtocol.PLAYBACK_EXIT && peersuGameplaySync?.IsCoopSessionActive == true;

            if (peersuGameplaySync == null || (!peersuGameplaySync.IsActive && !exitDuringInactiveRound))
            {
                Logger.Log($"Peersu!: playback control {DescribePlaybackControl(control)} not sent — no active co-op round or eligible session.");
                return;
            }

            Logger.Log($"Peersu!: broadcasting playback control {DescribePlaybackControl(control)} at {timestampMs:F0} ms.");

            if (!peersuGameplaySync.BroadcastPlaybackControl(control, timestampMs))
                Logger.Log($"Peersu!: playback control {DescribePlaybackControl(control)} send FAILED — peer will not mirror this action.");
        }

        private static string DescribePlaybackControl(byte control)
        {
            switch (control)
            {
                case CoopProtocol.PLAYBACK_PAUSE: return "PAUSE";
                case CoopProtocol.PLAYBACK_RESUME: return "RESUME";
                case CoopProtocol.PLAYBACK_RESTART: return "RESTART";
                case CoopProtocol.PLAYBACK_EXIT: return "EXIT";
                case CoopProtocol.PLAYBACK_SKIP: return "SKIP";
                default: return $"UNKNOWN(0x{control:X2})";
            }
        }

        /// <summary>
        /// Peersu! M8b: apply a playback control action received from the peer. Raised on the update
        /// thread. Pause, resume, restart and exit all mirror the peer's decision.
        /// </summary>
        private void onPeersuPlaybackControlReceived(byte control, double timestampMs)
        {
            if (peersuGameplaySync == null)
                return;

            // Peersu! (Run 7 Part 3 bugfix): restart and exit can arrive after the local round was
            // deactivated. Restart reactivates round state; exit is still valid while this Player
            // remains the current screen.
            if (!peersuGameplaySync.IsActive)
            {
                if (control == CoopProtocol.PLAYBACK_RESTART)
                {
                    if (!peersuGameplaySync.EnsureRoundActiveForRestart())
                        return;
                }
                else if (control == CoopProtocol.PLAYBACK_SKIP && this.IsCurrentScreen())
                {
                    // Peersu! bugfix (skip mirroring): a skip can arrive while the local round state is
                    // momentarily inactive (e.g. a start/complete race). The consumer applies it with a
                    // forward-only stale guard, so executing here is safe and keeps both clocks aligned
                    // instead of silently dropping the peer's skip.
                    Logger.Log("Peersu!: applying peer skip despite inactive local round state.");
                }
                else if (control != CoopProtocol.PLAYBACK_EXIT || !this.IsCurrentScreen())
                {
                    Logger.Log($"Peersu!: playback control {DescribePlaybackControl(control)} dropped — local round is not active.");
                    return;
                }
            }

            switch (control)
            {
                case CoopProtocol.PLAYBACK_PAUSE:
                    Logger.Log($"Peersu!: peer paused at {timestampMs:F0} ms; mirroring pause.");
                    if (!GameplayClockContainer.IsPaused.Value)
                    {
                        peersuSuppressPlaybackBroadcast = true;
                        Pause();
                        peersuSuppressPlaybackBroadcast = false;
                    }
                    Seek(timestampMs);
                    lastPauseActionTime = timestampMs;
                    break;

                case CoopProtocol.PLAYBACK_RESUME:
                    Logger.Log($"Peersu!: peer resumed at {timestampMs:F0} ms; completing local resume immediately.");
                    resumeFromPeer();
                    break;

                case CoopProtocol.PLAYBACK_RESTART:
                    Logger.Log("Peersu!: peer restarted gameplay; restarting locally.");
                    // Reset the ready state so both fresh players re-run the handshake, and suppress
                    // our own playback broadcasts so the mirrored actions are not echoed back.
                    peersuSuppressPlaybackBroadcast = true;
                    peersuGameplaySync.ResetRoundReadyState();
                    Restart();
                    peersuSuppressPlaybackBroadcast = false;
                    break;

                case CoopProtocol.PLAYBACK_EXIT:
                    Logger.Log("Peersu!: peer exited gameplay; exiting locally.");
                    peersuExitControlSent = true;
                    peersuSuppressPlaybackBroadcast = true;
                    PerformExit();
                    peersuSuppressPlaybackBroadcast = false;
                    break;

                case CoopProtocol.PLAYBACK_SKIP:
                    // Peersu! Part 3: the host skipped a skippable section (e.g. the intro) and carried its
                    // post-skip clock position. Seek there so both players resume at the exact same time.
                    // Ignore stale broadcasts — the local clock already reached or passed the target.
                    Logger.Log("Peersu!: peer skip received; mirroring skip target.");

                    if (GameplayClockContainer == null)
                        Logger.Log($"Peersu!: peer skip to {timestampMs:F0} ms dropped — no gameplay clock yet.");
                    else if (GameplayClockContainer.CurrentTime >= timestampMs)
                        Logger.Log($"Peersu!: peer skip to {timestampMs:F0} ms ignored as stale — local clock already at {GameplayClockContainer.CurrentTime:F0} ms.");
                    else
                        Seek(timestampMs);
                    break;
            }
        }

        /// <summary>
        /// Peersu! Run 3: the peer resumed. Immediately complete (or cancel) the local resume overlay and
        /// restart the clock — no waiting for the cursor ring — so both sides resume at the same moment.
        /// Never re-broadcasts.
        /// </summary>
        private void resumeFromPeer()
        {
            if (IsResuming)
            {
                // We were mid cursor-ring resume — finish it now instead of waiting for the ring click.
                DrawableRuleset.CancelResume();
                IsResuming = false;
            }

            if (!GameplayClockContainer.IsPaused.Value)
                return;

            PauseOverlay.Hide();
            GameplayClockContainer.Start();
        }

        /// <summary>
        /// Peersu! M8b: throttled score/HUD snapshot broadcast (max one send per 500 ms).
        /// </summary>
        private void onPeersuScoreChanged()
        {
            if (peersuGameplaySync == null || !peersuGameplaySync.IsActive)
                return;

            if (Clock.CurrentTime - lastPeersuScoreSendTime < PEERSU_SCORE_SEND_INTERVAL)
                return;

            lastPeersuScoreSendTime = Clock.CurrentTime;
            peersuGameplaySync.SendScoreSnapshot(ScoreProcessor.TotalScore.Value, HealthProcessor.Health.Value);
        }

        private const double PEERSU_SCORE_SEND_INTERVAL = 500;

        /// <summary>How often the authoritative player broadcasts a HUD snapshot (Peersu! Part 5).</summary>
        private const double PEERSU_HUD_SYNC_INTERVAL = 33;

        /// <summary>
        /// Peersu! Run 3: ready-handshake state changes. The ready hold itself now lives in PlayerLoader
        /// (both players stay there until both confirm ready), so the only state change Player still cares
        /// about is the post-end gate: if the peer disconnected while we were waiting for their completion,
        /// show the results immediately. (The normal "peer finished" case is handled by
        /// onPeersuGameplayComplete.)
        /// </summary>
        private void onPeersuGameplayStateChanged()
        {
            if (peersuAwaitingPeerCompletion && !peersuGameplaySync.IsActive)
            {
                if (peersuGameplaySync.IsCoopSessionActive)
                    Logger.Log("Peersu!: peer exited gameplay while waiting for results; showing results anyway.", level: LogLevel.Verbose);
                else
                    Logger.Log("Peersu!: peer disconnected while waiting for results; showing results anyway.", level: LogLevel.Important);

                showPendingResults();
            }
        }

        /// <summary>
        /// Peersu! Run 3: start the gameplay clock (idempotent). The clock is 100% local — no stagger
        /// seek and no network-driven nudges: PlayerLoader already holds both players until both confirm
        /// ready, and the bias-aware one-way-latency delay happens inside the loader before Player is
        /// pushed.
        /// </summary>
        private void startHeldGameplayClock()
        {
            if (peersuClockStarted)
                return;

            peersuClockStarted = true;

            GameplayClockContainer.Reset(startClock: true);

            // Peersu! (intro-skip handshake): apply an intro skip the peer fired while this client was still
            // loading/holding, now that this round is accepted and its clock has started. Reset above moved the
            // clock back to its start position, so a live seek applied before it ran is re-applied here from the
            // queue; the forward-only guard keeps a target this clock already passed from rewinding it.
            double? pendingSkip = peersuGameplaySync?.ConsumePendingPlaybackSkip();

            if (pendingSkip.HasValue && GameplayClockContainer.CurrentTime < pendingSkip.Value)
            {
                Logger.Log($"Peersu!: applying queued peer intro skip at {pendingSkip.Value:F0} ms on round acceptance.");
                GameplayClockContainer.Seek(pendingSkip.Value);
            }

            // Peersu! Part 5: clear any stale correction / deferral state and start the authoritative HUD
            // snapshot loop (both no-op outside an active co-op round).
            peersuLocalResults.Clear();
            peersuPendingCorrections.Clear();
            peersuDeferredMisses.Clear();
            peersuFinalizingPeerCompletedRound = false;
            startPeersuHudSyncLoop();

            if (Configuration.AutomaticallySkipIntro)
                SkipIntroOverlay.SkipWhenReady();
        }

        #region Peersu! Part 5 — sync bias: judgment correction + authoritative HUD sync

        /// <summary>
        /// Routes a local judgement: the authoritative player (AimBias Aimer / TapBias Tapper) applies it
        /// normally and broadcasts it for correction; a non-authoritative player adopts any correction that
        /// already arrived, or defers the miss feedback until the authoritative result confirms it.
        /// </summary>
        private void onPeersuNewResult(JudgementResult result)
        {
            if (peersuFinalizingPeerCompletedRound)
                return;

            bool coOpActive = peersuGameplaySync != null && peersuGameplaySync.IsActive;

            // Authority (or no co-op round): apply normally; the authority additionally broadcasts the judgment.
            if (!coOpActive || peersuGameplaySync.IsSimulationAuthority)
            {
                applyJudgementResultLocally(result);

                if (coOpActive)
                {
                    int index = getPeersuHitObjectIndex(result.HitObject);

                    if (index >= 0)
                    {
                        peersuLocalResults[index] = result;
                        peersuGameplaySync.SendJudgmentSync(index, result.Type);
                    }
                }

                return;
            }

            int hitObjectIndex = getPeersuHitObjectIndex(result.HitObject);

            // Case 3 (inverted): a correction arrived before this local judgement happened — adopt it if different.
            HitResult authoritativeJudgment = HitResult.None;
            bool correctionPending = hitObjectIndex >= 0
                                     && peersuPendingCorrections.TryGetValue(hitObjectIndex, out authoritativeJudgment);

            if (correctionPending)
            {
                peersuPendingCorrections.Remove(hitObjectIndex);

                if (authoritativeJudgment != result.Type)
                    result.Type = authoritativeJudgment;
            }

            if (result.Type == HitResult.Miss && !correctionPending)
            {
                // Defer the miss feedback until the authoritative result confirms it (or the fallback fires).
                // The drawable already resolved the object locally; only the scoring / health application waits.
                if (hitObjectIndex >= 0)
                {
                    peersuDeferredMisses[hitObjectIndex] = result;
                    schedulePeersuDeferredMissFallback(hitObjectIndex);
                }

                return;
            }

            applyJudgementResultLocally(result);

            if (hitObjectIndex >= 0)
                peersuLocalResults[hitObjectIndex] = result;
        }

        /// <summary>
        /// An authoritative judgment arrived for a hit object: resolve a deferred local miss with it, revert and
        /// re-apply a differing local hit result, or queue it for the local judgement that has not happened yet.
        /// </summary>
        private void onPeersuJudgmentSync(int hitObjectIndex, HitResult judgment)
        {
            if (peersuGameplaySync == null || !peersuGameplaySync.IsActive || peersuGameplaySync.IsSimulationAuthority)
                return;

            // Case 1: a local miss was deferred awaiting exactly this confirmation.
            if (peersuDeferredMisses.TryGetValue(hitObjectIndex, out JudgementResult deferredMiss))
            {
                peersuDeferredMisses.Remove(hitObjectIndex);

                if (judgment != deferredMiss.Type)
                    deferredMiss.Type = judgment;

                applyJudgementResultLocally(deferredMiss);

                peersuLocalResults[hitObjectIndex] = deferredMiss;

                return;
            }

            // Case 2: a local hit result exists — revert it and re-apply the authoritative judgment (diff-only).
            if (peersuLocalResults.TryGetValue(hitObjectIndex, out JudgementResult localResult))
            {
                if (localResult.Type == judgment)
                    return;

                HealthProcessor.RevertResult(localResult);
                ScoreProcessor.RevertResult(localResult);

                // Create a fresh JudgementResult instance instead of mutating localResult in place:
                // GameplayState.ApplyResult writes a Bindable<JudgementResult>, which ignores same-reference
                // assignments and would swallow the correction (e.g. Great → Miss) for any listener.
                var corrected = new JudgementResult(localResult.HitObject, localResult.Judgement)
                {
                    Type = judgment,
                    RawTime = localResult.RawTime,
                    GameplayRate = localResult.GameplayRate,
                };

                applyJudgementResultLocally(corrected);
                peersuLocalResults[hitObjectIndex] = corrected;

                return;
            }

            // Case 3: the local judgement for this object has not happened yet — queue the correction.
            peersuPendingCorrections[hitObjectIndex] = judgment;
        }

        private void applyJudgementResultLocally(JudgementResult result)
        {
            HealthProcessor.ApplyResult(result);
            ScoreProcessor.ApplyResult(result);
            GameplayState.ApplyResult(result);
        }

        /// <summary>
        /// Fallback for a deferred miss: if no authoritative correction arrives within the round-trip slack,
        /// apply the local miss after all.
        /// </summary>
        private void schedulePeersuDeferredMissFallback(int hitObjectIndex)
        {
            double fallbackDelay = Math.Max(200, peersuGameplaySync.SmoothedRttMs + 100);
            Scheduler.AddDelayed(() => applyDeferredPeersuMiss(hitObjectIndex), fallbackDelay);
        }

        private void applyDeferredPeersuMiss(int hitObjectIndex)
        {
            // No-ops once the screen has exited (dictionaries cleared) or a correction resolved the miss.
            if (!peersuDeferredMisses.TryGetValue(hitObjectIndex, out JudgementResult deferredMiss))
                return;

            peersuDeferredMisses.Remove(hitObjectIndex);
            applyJudgementResultLocally(deferredMiss);
            peersuLocalResults[hitObjectIndex] = deferredMiss;
        }

        private int getPeersuHitObjectIndex(HitObject hitObject)
        {
            if (GameplayState?.Beatmap == null)
                return -1;

            ensurePeersuHitObjectIndices();

            return peersuHitObjectIndices != null && peersuHitObjectIndices.TryGetValue(hitObject, out int index)
                ? index
                : -1;
        }

        private void ensurePeersuHitObjectIndices()
        {
            if (peersuHitObjectIndices != null || GameplayState?.Beatmap == null)
                return;

            peersuHitObjectJudgementOrder = CoopHitObjectOrder.Enumerate(GameplayState.Beatmap.HitObjects);
            peersuHitObjectIndices = new Dictionary<HitObject, int>(peersuHitObjectJudgementOrder.Count);

            for (int i = 0; i < peersuHitObjectJudgementOrder.Count; i++)
                peersuHitObjectIndices.Add(peersuHitObjectJudgementOrder[i], i);
        }

        /// <summary>
        /// Broadcasts the authoritative HUD snapshot (~30 Hz loop plus an immediate push on every judgement;
        /// SendHudSnapshot no-ops unless this player holds HUD authority).
        /// </summary>
        private void sendPeersuHudSnapshot()
        {
            if (peersuGameplaySync == null)
                return;

            peersuGameplaySync.SendHudSnapshot(new CoopHudSnapshot
            {
                TotalScore = ScoreProcessor.TotalScore.Value,
                Accuracy = ScoreProcessor.Accuracy.Value,
                Combo = ScoreProcessor.Combo.Value,
                MaxCombo = ScoreProcessor.HighestCombo.Value,
                Health = HealthProcessor.Health.Value,
                Count300 = getPeersuScoreCount(HitResult.Great),
                Count100 = getPeersuScoreCount(HitResult.Ok),
                Count50 = getPeersuScoreCount(HitResult.Meh),
                CountMiss = getPeersuScoreCount(HitResult.Miss),
                HasFailed = HealthProcessor.HasFailed,
            });
        }

        private int getPeersuScoreCount(HitResult result)
            => ScoreProcessor.Statistics.TryGetValue(result, out int count) ? count : 0;

        private void startPeersuHudSyncLoop()
        {
            if (peersuHudSyncActive)
                return;

            peersuHudSyncActive = true;
            schedulePeersuHudSyncTick();
        }

        private void schedulePeersuHudSyncTick()
        {
            Scheduler.AddDelayed(peersuHudSyncTick, PEERSU_HUD_SYNC_INTERVAL);
        }

        private void peersuHudSyncTick()
        {
            if (!peersuHudSyncActive)
                return;

            sendPeersuHudSnapshot();
            schedulePeersuHudSyncTick();
        }

        /// <summary>
        /// Applies the authoritative HUD snapshot locally. TotalScore / Accuracy / Health are set directly (they
        /// are recomputed from the authority's counters on the next local judgement, and reverting a judgement
        /// restores absolute health rather than a delta). Combo / HighestCombo are deliberately not mirrored —
        /// their reverts use deltas a snap would corrupt; judgment sync keeps them converging instead.
        /// </summary>
        private void onPeersuHudSync(CoopHudSnapshot snapshot)
        {
            if (peersuGameplaySync == null || peersuGameplaySync.IsHudAuthority)
                return;

            ScoreProcessor.TotalScore.Value = snapshot.TotalScore;
            ScoreProcessor.Accuracy.Value = snapshot.Accuracy;
            HealthProcessor.Health.Value = snapshot.Health;

            if (snapshot.HasFailed && !HealthProcessor.HasFailed)
                HealthProcessor.TriggerFailure();
        }

        #endregion

        /// <summary>
        /// Peersu!: maximum time to wait for the peer's completion before forcing the results screen.
        /// Disconnects are still detected immediately via onPeerDisconnected -> StateChanged.
        /// </summary>
        private const double PEERSU_POST_END_TIMEOUT = 15000;

        /// <summary>
        /// Peersu!: the peer reported finishing the round. If we were waiting on them, display the
        /// deferred results screen.
        /// </summary>
        private void onPeersuGameplayComplete(byte outcome)
        {
            if (peersuAwaitingPeerCompletion)
            {
                showPendingResults();
                return;
            }

            if (outcome != CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED
                || !this.IsCurrentScreen()
                || ScoreProcessor.HasCompleted.Value
                || GameplayState?.Beatmap == null)
                return;

            ensurePeersuHitObjectIndices();

            double finalJudgementTime = CoopHitObjectOrder.LastJudgementTime(peersuHitObjectJudgementOrder, GameplayClockContainer.CurrentTime);
            var missingJudgements = CoopHitObjectOrder.CreateMissingJudgements(
                peersuHitObjectJudgementOrder,
                peersuLocalResults,
                peersuPendingCorrections,
                peersuDeferredMisses).ToArray();

            peersuFinalizingPeerCompletedRound = missingJudgements.Length > 0;

            foreach (var (index, result) in missingJudgements)
            {
                result.GameplayRate ??= GameplayClockContainer.GetTrueGameplayRate();

                if (peersuGameplaySync.IsSimulationAuthority)
                    peersuGameplaySync.SendJudgmentSync(index, result.Type);

                applyJudgementResultLocally(result);
                peersuLocalResults[index] = result;
            }

            if (missingJudgements.Length > 0)
                Logger.Log($"Peersu!: peer completed first; finalized {missingJudgements.Length} unresolved local judgements.");

            resumeFromPeer();
            Seek(finalJudgementTime + 1);
            Logger.Log("Peersu!: peer completed first; advanced the local clock through the final judgement window.");
        }

        /// <summary>
        /// Peersu!: post-end gate fallback — the peer did not complete within the timeout. Show the
        /// results anyway rather than hanging indefinitely.
        /// </summary>
        private void onPeersuPostEndTimeoutFallback()
        {
            if (!peersuAwaitingPeerCompletion)
                return;

            Logger.Log("Peersu!: peer did not finish within the time limit; showing results anyway.", level: LogLevel.Important);
            showPendingResults();
        }

        /// <summary>
        /// Peersu!: display the results screen deferred by the post-end gate. Idempotent — safe to call
        /// from the completion handler, the disconnect fallback and the timeout fallback.
        /// </summary>
        private void showPendingResults()
        {
            if (!peersuAwaitingPeerCompletion)
                return;

            peersuAwaitingPeerCompletion = false;

            var results = peersuPendingResults;
            peersuPendingResults = null;

            peersuWaitingOverlay?.FadeOutWaiting();

            if (results != null && this.IsCurrentScreen())
            {
                OnShowingResults?.Invoke();
                this.Push(CreateResults(results));
            }
        }

        #endregion

        #region Screen Logic

        public override void OnEntering(ScreenTransitionEvent e)
        {
            base.OnEntering(e);

            if (!LoadedBeatmapSuccessfully)
                return;

            Alpha = 0;
            this
                .ScaleTo(0.7f)
                .ScaleTo(1, 750, Easing.OutQuint)
                .Delay(250)
                .FadeIn(250);

            ApplyToBackground(b =>
            {
                b.IgnoreUserSettings.Value = false;
                b.BlurAmount.Value = 0;
                b.FadeColour(Color4.White, 250);

                // bind component bindables.
                ((IBindable<bool>)b.IsBreakTime).BindTo(breakTracker.IsBreakTime);

                b.StoryboardReplacesBackground.BindTo(storyboardReplacesBackground);

                failAnimationContainer.Background = b;
            });

            HUDOverlay.IsPlaying.BindTo(localUserPlaying);
            ShowingOverlayComponents.BindTo(HUDOverlay.ShowHud);

            DimmableStoryboard.IsBreakTime.BindTo(breakTracker.IsBreakTime);

            storyboardReplacesBackground.Value = GameplayState.Storyboard.ReplacesBackground && GameplayState.Storyboard.HasDrawable;

            foreach (var mod in GameplayState.Mods.OfType<IApplicableToPlayer>())
                mod.ApplyToPlayer(this);

            foreach (var mod in GameplayState.Mods.OfType<IApplicableToHUD>())
                mod.ApplyToHUD(HUDOverlay);

            foreach (var mod in GameplayState.Mods.OfType<IApplicableToTrack>())
                mod.ApplyToTrack(GameplayClockContainer.AdjustmentsFromMods);

            updateGameplayState();

            GameplayClockContainer.FadeInFromZero(750, Easing.OutQuint);

            StartGameplay();
            OnGameplayStarted?.Invoke();
        }

        /// <summary>
        /// Called to trigger the starting of the gameplay clock and underlying gameplay.
        /// This will be called on entering the player screen once. A derived class may block the first call to this to delay the start of gameplay.
        /// </summary>
        protected virtual void StartGameplay()
        {
            if (GameplayClockContainer.IsRunning)
                Logger.Error(new InvalidOperationException($"{nameof(StartGameplay)} should not be called when the gameplay clock is already running"), "Clock failure");

            if (peersuGameplaySync != null && peersuGameplaySync.IsActive)
            {
                peersuGameplaySync.SendClockReady();

                if (!peersuGameplaySync.BothClocksReady)
                {
                    peersuAwaitingClockReady = true;
                    peersuGameplaySync.PeerClockReadyReceived += onPeersuPeerClockReady;
                    peersuClockReadyTimeoutTask = Scheduler.AddDelayed(onPeersuClockReadyTimeout, PEERSU_CLOCK_READY_TIMEOUT);
                    return;
                }

                schedulePeersuClockStart();
                return;
            }

            startHeldGameplayClock();
        }

        private void onPeersuPeerClockReady()
        {
            if (!peersuAwaitingClockReady || peersuGameplaySync == null || !peersuGameplaySync.BothClocksReady)
                return;

            cleanupPeersuClockReadyWait();
            schedulePeersuClockStart();
        }

        private void onPeersuClockReadyTimeout()
        {
            if (!peersuAwaitingClockReady)
                return;

            Logger.Log("Peersu!: peer clock-ready confirmation timed out; starting gameplay clock anyway.", level: LogLevel.Important);
            cleanupPeersuClockReadyWait();
            startHeldGameplayClock();
        }

        private void cleanupPeersuClockReadyWait()
        {
            peersuAwaitingClockReady = false;
            peersuClockReadyTimeoutTask?.Cancel();
            peersuClockReadyTimeoutTask = null;

            if (peersuGameplaySync != null)
                peersuGameplaySync.PeerClockReadyReceived -= onPeersuPeerClockReady;
        }

        private void schedulePeersuClockStart()
        {
            if (peersuClockStarted || IsDisposed || !this.IsCurrentScreen())
                return;

            string modeName = peersuGameplaySync.SyncBias switch
            {
                CoopSyncBias.Balanced => "Unfiltered",
                CoopSyncBias.AimBias => "Aim-Biased",
                CoopSyncBias.TapBias => "Tap-Biased",
                CoopSyncBias.CoBias => "Balanced",
                _ => peersuGameplaySync.SyncBias.ToString(),
            };
            double stagger = peersuGameplaySync.ClockReadyStaggerMs;
            Logger.Log($"Peersu!: {modeName} clock start uses {stagger:F0} ms stagger (raw RTT {peersuGameplaySync.LatestPingSampleMs:F0} ms, EMA {peersuGameplaySync.SmoothedRttMs:F0} ms, stable baseline {peersuGameplaySync.ClockStartRttMs:F0} ms).", level: LogLevel.Verbose);

            if (stagger > 0)
            {
                peersuClockStartDelayTask = Scheduler.AddDelayed(() =>
                {
                    peersuClockStartDelayTask = null;

                    if (!IsDisposed && this.IsCurrentScreen())
                        startHeldGameplayClock();
                }, stagger);
            }
            else
            {
                startHeldGameplayClock();
            }
        }

        public override void OnSuspending(ScreenTransitionEvent e)
        {
            Debug.Assert(!ValidForResume);

            screenSuspension?.RemoveAndDisposeImmediately();

            // If these are not disposed, audio volume dimming can get stuck.
            retryOverlay?.RemoveAndDisposeImmediately();
            exitOverlay?.RemoveAndDisposeImmediately();

            fadeOut();
            base.OnSuspending(e);
        }

        public override bool OnExiting(ScreenExitEvent e)
        {
            screenSuspension?.RemoveAndDisposeImmediately();

            if (!isRestarting && !peersuExitControlSent && peersuGameplaySync?.IsCoopSessionActive == true
                && GameplayState != null && !GameplayState.HasPassed && !GameplayState.HasFailed && !GameplayState.HasQuit)
            {
                peersuExitControlSent = true;
                broadcastPeersuPlaybackControl(CoopProtocol.PLAYBACK_EXIT, GameplayClockContainer?.CurrentTime ?? 0);
            }

            // Peersu! M8b: unsubscribe from gameplay sync and report the final completion state to
            // the peer (completed / failed / exited). No-op if already reported via results screen.
            cleanupPeersuClockReadyWait();
            peersuClockStartDelayTask?.Cancel();
            peersuClockStartDelayTask = null;

            if (peersuGameplaySync != null)
            {
                peersuGameplaySync.StateChanged -= onPeersuGameplayStateChanged;
                peersuGameplaySync.PlaybackControlReceived -= onPeersuPlaybackControlReceived;
                peersuGameplaySync.GameplayCompleteReceived -= onPeersuGameplayComplete;
                peersuGameplaySync.BreakSkipReceived -= onPeersuBreakSkipReceived;

                // Peersu! Part 5: stop the HUD snapshot loop, detach the judgment-correction / HUD-sync
                // handlers, and clear the correction state (pending fallbacks become no-ops).
                peersuHudSyncActive = false;
                peersuGameplaySync.JudgmentSyncReceived -= onPeersuJudgmentSync;
                peersuGameplaySync.CoBiasJudgmentEvaluated -= onPeersuJudgmentSync;
                peersuGameplaySync.HudSyncReceived -= onPeersuHudSync;

                if (peersuOnNewJudgement != null)
                    ScoreProcessor.NewJudgement -= peersuOnNewJudgement;

                peersuLocalResults.Clear();
                peersuPendingCorrections.Clear();
                peersuDeferredMisses.Clear();
                peersuHitObjectJudgementOrder = null;
                peersuHitObjectIndices = null;

                // Peersu! Part 2: detach the gameplay-pause mirror bound during clock setup and reset it, so a
                // stale paused flag can never leak onto the co-op sync after this screen exits.
                peersuGameplaySync.IsPaused.UnbindBindings();
                peersuGameplaySync.IsPaused.Value = false;

                // Cancel any deferred post-end results push (the screen is going away).
                peersuAwaitingPeerCompletion = false;
                peersuPendingResults = null;

                if (ScoreProcessor != null && peersuOnTotalScoreChanged != null)
                {
                    ScoreProcessor.TotalScore.ValueChanged -= peersuOnTotalScoreChanged;
                    HealthProcessor.Health.ValueChanged -= peersuOnHealthChanged;
                }

                // Restarted runs are excluded: reporting the old run's EXITED completion would leave
                // stale completion state that breaks the next round's ready/completion handshake.
                if (peersuGameplaySync.IsActive && !isRestarting && GameplayState != null)
                {
                    byte outcome = CoopProtocol.GAMEPLAY_OUTCOME_EXITED;

                    if (GameplayState.HasPassed)
                        outcome = CoopProtocol.GAMEPLAY_OUTCOME_COMPLETED;
                    else if (GameplayState.HasFailed)
                        outcome = CoopProtocol.GAMEPLAY_OUTCOME_FAILED;

                    peersuGameplaySync.SendGameplayComplete(outcome);
                }
            }

            // Eagerly clean these up as disposal of child components is asynchronous and may leave sounds playing beyond user expectations.
            failAnimationContainer?.Stop();
            PauseOverlay?.StopAllSamples();
            FailOverlay?.StopAllSamples();

            if (LoadedBeatmapSuccessfully && !GameplayState.HasPassed)
            {
                Debug.Assert(resultsDisplayDelegate == null);

                if (!GameplayState.HasFailed)
                    GameplayState.HasQuit = true;

                if (DrawableRuleset.ReplayScore == null)
                    ScoreProcessor.FailScore(Score.ScoreInfo);
            }

            // GameplayClockContainer performs seeks / start / stop operations on the beatmap's track.
            // as we are no longer the current screen, we cannot guarantee the track is still usable.
            (GameplayClockContainer as MasterGameplayClockContainer)?.StopUsingBeatmapClock();

            musicController.ResetTrackAdjustments();

            fadeOut();

            return base.OnExiting(e);
        }

        /// <summary>
        /// Creates the player's <see cref="Scoring.Score"/>.
        /// </summary>
        /// <param name="beatmap"></param>
        /// <returns>The <see cref="Scoring.Score"/>.</returns>
        protected virtual Score CreateScore(IBeatmap beatmap) => new Score
        {
            ScoreInfo = new ScoreInfo
            {
                User = api.LocalUser.Value,
                ClientVersion = game.Version,
            },
        };

        /// <summary>
        /// Imports the player's <see cref="Scoring.Score"/> to the local database.
        /// </summary>
        /// <param name="score">The <see cref="Scoring.Score"/> to import.</param>
        /// <returns>The imported score.</returns>
        protected virtual Task ImportScore(Score score)
        {
            // Replays are already populated and present in the game's database, so should not be re-imported.
            if (DrawableRuleset.ReplayScore != null)
                return Task.CompletedTask;

            ByteArrayArchiveReader replayReader = null;

            if (score.ScoreInfo.Ruleset.IsLegacyRuleset())
            {
                using (var stream = new MemoryStream())
                {
                    new LegacyScoreEncoder(score, GameplayState.Beatmap).Encode(stream);
                    replayReader = new ByteArrayArchiveReader(stream.ToArray(), "replay.osr");
                }
            }

            // the import process will re-attach managed beatmap/rulesets to this score. we don't want this for now, so create a temporary copy to import.
            var importableScore = score.ScoreInfo.DeepClone();

            var imported = scoreManager.Import(importableScore, replayReader);
            Debug.Assert(imported != null);

            imported.PerformRead(s =>
            {
                // because of the clone above, it's required that we copy back the post-import hash/ID to use for availability matching.
                score.ScoreInfo.Hash = s.Hash;
                score.ScoreInfo.ID = s.ID;
                score.ScoreInfo.Files.AddRange(s.Files.Detach());
            });

            return Task.CompletedTask;
        }

        /// <summary>
        /// Prepare the <see cref="Scoring.Score"/> for display at results.
        /// </summary>
        /// <param name="score">The <see cref="Scoring.Score"/> to prepare.</param>
        /// <returns>A task that prepares the provided score. On completion, the score is assumed to be ready for display.</returns>
        protected virtual Task PrepareScoreForResultsAsync(Score score) => Task.CompletedTask;

        /// <summary>
        /// Creates the results screen for a <see cref="ScoreInfo"/>.
        /// </summary>
        /// <param name="score">The <see cref="ScoreInfo"/> to be displayed in the results screen.</param>
        protected abstract IOsuScreen CreateResults(ScoreInfo score);

        private void fadeOut()
        {
            if (!skipExitTransition)
                this.FadeOut(250);

            if (this.IsCurrentScreen())
            {
                ApplyToBackground(b =>
                {
                    b.IgnoreUserSettings.Value = true;

                    // May be null if the load never completed.
                    if (breakTracker != null)
                    {
                        b.IsBreakTime.UnbindFrom(breakTracker.IsBreakTime);
                        b.IsBreakTime.Value = false;
                    }
                });

                storyboardReplacesBackground.Value = false;
            }
        }

        #endregion

        IBindable<bool> ISamplePlaybackDisabler.SamplePlaybackDisabled => samplePlaybackDisabled;

        public IBindable<LocalUserPlayingState> PlayingState => playingState;
    }
}
