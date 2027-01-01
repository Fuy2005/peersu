// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Steamworks;
using osu.Framework.Allocation;
using osu.Framework.Audio;
using osu.Framework.Audio.Track;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Development;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Audio;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Textures;
using osu.Framework.Input;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.Handlers.Joystick;
using osu.Framework.Input.Handlers.Midi;
using osu.Framework.Input.Handlers.Mouse;
using osu.Framework.Input.Handlers.Pen;
using osu.Framework.Input.Handlers.Tablet;
using osu.Framework.Input.Handlers.Touch;
using osu.Framework.IO.Stores;
using osu.Framework.Localisation;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Threading;
using osu.Framework.Timing;
using osu.Game.Audio;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Beatmaps.Formats;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Graphics;
using osu.Game.Graphics.Cursor;
using osu.Game.Graphics.UserInterface;
using osu.Game.Input;
using osu.Game.Input.Bindings;
using osu.Game.IO;
using osu.Game.Localisation;
using osu.Game.Online;
using osu.Game.Online.API;
using osu.Game.Online.Chat;
using osu.Game.Online.Leaderboards;
using osu.Game.Online.Metadata;
using osu.Game.Online.Multiplayer;
using osu.Game.Online.RankedPlay;
using osu.Game.Online.Steam;
using osu.Game.Online.Spectator;
using osu.Game.Rulesets.Objects.Types;
using osu.Game.Overlays;
using osu.Game.Overlays.Settings;
using osu.Game.Overlays.Settings.Sections;
using osu.Game.Overlays.Settings.Sections.Input;
using osu.Game.Resources;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Mods;
using osu.Game.Scoring;
using osu.Game.Skinning;
using osu.Game.Utils;
using RuntimeInfo = osu.Framework.RuntimeInfo;

namespace osu.Game
{
    /// <summary>
    /// The most basic <see cref="Game"/> that can be used to host osu! components and systems.
    /// Unlike <see cref="OsuGame"/>, this class will not load any kind of UI, allowing it to be used
    /// for provide dependencies to test cases without interfering with them.
    /// </summary>
    [Cached(typeof(OsuGameBase))]
    public partial class OsuGameBase : Framework.Game, ICanAcceptFiles, IBeatSyncProvider
    {
#if DEBUG
        public const string GAME_NAME = "osu! (development)";
#else
        public const string GAME_NAME = "osu!";
#endif

        public const string OSU_PROTOCOL = "osu://";

        /// <summary>
        /// Steam application ID used by Peersu! for peer-to-peer multiplayer (Steam test app "Spacewar" until a real app id is registered).
        /// </summary>
        protected const int STEAM_APP_ID = 480;

        /// <summary>
        /// Whether the Steamworks client was successfully initialised. When false, the game runs in offline mode
        /// and no peer-to-peer functionality is available.
        /// </summary>
        private bool steamInitialised;

        /// <summary>
        /// The filename of the main client database.
        /// </summary>
        public const string CLIENT_DATABASE_FILENAME = @"client.realm";

        public const int SAMPLE_CONCURRENCY = 6;

        public const double SFX_STEREO_STRENGTH = 0.6;

        /// <summary>
        /// Length of debounce (in milliseconds) for commonly occuring sample playbacks that could stack.
        /// </summary>
        public const int SAMPLE_DEBOUNCE_TIME = 20;

        /// <summary>
        /// The maximum volume at which audio tracks should play back at. This can be set lower than 1 to create some head-room for sound effects.
        /// </summary>
        private const double global_track_volume_adjust = 0.8;

        public virtual bool UseDevelopmentServer => DebugUtils.IsDebugBuild;

        /// <summary>
        /// Always use the production endpoints: BYO OAuth application credentials are registered against
        /// the live osu! website, and the development endpoint rejects them (invalid_client), which left
        /// API requests — and the global leaderboard — hanging forever. <see cref="UseDevelopmentServer"/>
        /// is still consulted for the local config file location.
        /// </summary>
        public virtual EndpointConfiguration CreateEndpoints() => new ProductionEndpointConfiguration();

        protected override OnlineStore CreateOnlineStore() => new TrustedDomainOnlineStore();

        public virtual Version AssemblyVersion => Assembly.GetEntryAssembly()?.GetName().Version ?? new Version();

        /// <summary>
        /// MD5 representation of the game executable.
        /// </summary>
        public string VersionHash { get; private set; }

        public bool IsDeployedBuild => AssemblyVersion.Major > 0;

        public virtual string Version
        {
            get
            {
                if (!IsDeployedBuild)
                    return @"local " + (DebugUtils.IsDebugBuild ? @"debug" : @"release");

                string informationalVersion = Assembly.GetEntryAssembly()?
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion;

                // Example: [assembly: AssemblyInformationalVersion("2025.613.0-tachyon+d934e574b2539e8787956c3c9ecce9dadebb10ee")]
                if (!string.IsNullOrEmpty(informationalVersion))
                    return informationalVersion.Split('+').First();

                Version version = AssemblyVersion;
                return $@"{version.Major}.{version.Minor}.{version.Build}-lazer";
            }
        }

        /// <summary>
        /// The <see cref="Edges"/> that the game should be drawn over at a top level.
        /// Defaults to <see cref="Edges.None"/>.
        /// </summary>
        protected virtual Edges SafeAreaOverrideEdges => Edges.None;

        protected OsuConfigManager LocalConfig { get; private set; }

        protected SessionStatics SessionStatics { get; private set; }

        protected OsuColour Colours { get; private set; }

        protected BeatmapManager BeatmapManager { get; private set; }

        protected BeatmapModelDownloader BeatmapDownloader { get; private set; }

        protected PeersuBeatmapDownloader PeersuBeatmapDownloader { get; private set; }

        protected ScoreManager ScoreManager { get; private set; }

        protected ScoreModelDownloader ScoreDownloader { get; private set; }

        protected SkinManager SkinManager { get; private set; }

        protected RealmRulesetStore RulesetStore { get; private set; }

        protected RealmKeyBindingStore KeyBindingStore { get; private set; }

        protected GlobalCursorDisplay GlobalCursorDisplay { get; private set; }

        protected MusicController MusicController { get; private set; }

        protected IAPIProvider API { get; set; }

        protected Storage Storage { get; set; }

        /// <summary>
        /// The language in which the game is currently displayed in.
        /// </summary>
        public Bindable<Language> CurrentLanguage { get; } = new Bindable<Language>();

        protected Bindable<WorkingBeatmap> Beatmap { get; private set; } // cached via load() method

        /// <summary>
        /// The current ruleset selection for the local user.
        /// </summary>
        [Cached]
        [Cached(typeof(IBindable<RulesetInfo>))]
        protected internal readonly Bindable<RulesetInfo> Ruleset = new Bindable<RulesetInfo>();

        /// <summary>
        /// The current mod selection for the local user.
        /// </summary>
        /// <remarks>
        /// If a mod select overlay is present, mod instances set to this value are not guaranteed to remain as the provided instance and will be overwritten by a copy.
        /// In such a case, changes to settings of a mod will *not* propagate after a mod is added to this collection.
        /// As such, all settings should be finalised before adding a mod to this collection.
        /// </remarks>
        [Cached]
        [Cached(typeof(IBindable<IReadOnlyList<Mod>>))]
        protected readonly Bindable<IReadOnlyList<Mod>> SelectedMods = new Bindable<IReadOnlyList<Mod>>(Array.Empty<Mod>());

        /// <summary>
        /// Mods available for the current <see cref="Ruleset"/>.
        /// </summary>
        public readonly Bindable<Dictionary<ModType, IReadOnlyList<Mod>>> AvailableMods = new Bindable<Dictionary<ModType, IReadOnlyList<Mod>>>(new Dictionary<ModType, IReadOnlyList<Mod>>());

        private BeatmapDifficultyCache difficultyCache;

        private LocalCachedBeatmapMetadataSource localMetadataCache;
        private IBeatmapUpdater beatmapUpdater;
        private OnlineAssetCachingStore onlineAssetStore;

        private UserLookupCache userCache;
        private BeatmapLookupCache beatmapCache;
        protected LeaderboardManager LeaderboardManager { get; private set; }

        private RulesetConfigCache rulesetConfigCache;

        private RankedPlayDivisionStore rankedPlayDivisionStore;

        private SessionAverageHitErrorTracker hitErrorTracker;

        protected SpectatorClient SpectatorClient { get; private set; }

        protected MultiplayerClient MultiplayerClient { get; private set; }

        private MetadataClient metadataClient;

        private SteamP2PSession peersuSession;

        private CoopSongSelectSync peersuSongSelectSync;
        private bool peersuApplyingRemoteState;

        /// <summary>
        /// GOALS.md Part 4: true while <see cref="onPeersuModSyncReceived"/> writes the driver's DA
        /// parameters into the local mod, so the watched-parameter handlers don't mistake those writes
        /// for user edits (and don't revert / re-broadcast them).
        /// </summary>
        private bool peersuApplyingModSync;

        /// <summary>Debounce window for host song-select state pushes (ms) — coalesces rapid scrolling
        /// into a single push so the client doesn't restart its preview audio per card.</summary>
        private const double peersuSelectionPushDebounceMs = 180;
        private ScheduledDelegate peersuSelectionPushHandle;
        private ModSettingChangeTracker peersuModSettingTracker;

        /// <summary>
        /// Peersu! (GOALS.md Part 4) Difficulty Adjust sync state. The driver (whichever side is not
        /// mirroring) broadcasts its DA parameters (CS/OD/HP + Extended Limits) whenever they change;
        /// the mirroring client reverts any local edit back to the last synced values. ApproachRate is
        /// intentionally absent — it stays client-local (each player keeps their own AR).
        /// </summary>
        private ModDifficultyAdjust peersuWatchedDa;
        private readonly List<Action> peersuDaUnsubscribers = new List<Action>();
        private float? peersuSyncedCircleSize;
        private float? peersuSyncedOverallDifficulty;
        private float? peersuSyncedDrainRate;
        private bool peersuSyncedExtendedLimits;
        private ScheduledDelegate peersuDaPushHandle;
        private const double peersuDaPushDebounceMs = 180;

        /// <summary>
        /// Peersu!: cached remote preview beatmaps (host-selected maps this client does not own) per
        /// source key — `online:{setID}` or `local:{md5}` — so re-selecting the same set (e.g. when the
        /// host switches difficulty) reuses the preview instead of restarting the audio.
        /// </summary>
        private readonly Dictionary<string, RemoteCoopWorkingBeatmap> peersuRemotePreviewBeatmaps = new Dictionary<string, RemoteCoopWorkingBeatmap>();
        private WorkingBeatmap peersuBeatmapBeforeMirror;
        private IReadOnlyList<Mod> peersuModsBeforeMirror;
        private bool peersuMirrorSelectionCaptured;

        /// <summary>
        /// Peersu! asset relay: thumbnails and preview clips streamed from the host for maps this client
        /// does not own (1:1 mirror without downloading the .osz). Never null once <see cref="load"/> has run.
        /// </summary>
        protected PeersuAssetRelay PeersuAssetRelay => peersuAssetRelay;
        private PeersuAssetRelay peersuAssetRelay;

        // Peersu! seamless preview handoff state. Every streamed slice extends the relayed clip by a new
        // revision, and swapping to an unloaded track made MusicController fade the playing clip out while
        // BASS still prepared/decoded the replacement — an audible drop (and position jumps) at every slice
        // boundary. Instead the extended-revision track is preloaded in the background and the swap only
        // happens once it reports IsLoaded, carrying the exact playback position over.
        private Track peersuHandoffTrack;
        private ScheduledDelegate peersuHandoffTask;
        private string peersuHandoffMd5Hash;
        private long peersuHandoffStartTick;
        private bool peersuHandoffStallWarned;

        private const double peersu_handoff_fallback_remaining_ms = 250;
        private const long peersu_handoff_fallback_timeout_ms = 3000;

        // Peersu! streamed-preview fade/loop cycle: relayed clips play to their true end (BASS looping is
        // off — see RemoteCoopWorkingBeatmap), then this watchdog runs the loop cycle — fade out over the
        // clip's final 500 ms, wait 1 s of silence, restart from the preview point and fade back in over
        // 500 ms — so the preview loops back to its first slice instead of wrapping mid-clip. The initial
        // start fade-in is handed to MusicController via PeersuNextFadeInOverrideMs (the track change's
        // built-in crossfade ramps it), while loop restarts reuse the same DrawableTrack and ramp here.
        private const double peersu_preview_fade_ms = 500;
        private const double peersu_loop_pause_ms = 1000;

        private ScheduledDelegate peersuPreviewLoopWatchdog;
        private ScheduledDelegate peersuLoopRestartWait;
        private bool peersuPreviewBufferDryLogged;
        private ScheduledDelegate peersuLoopVolumeRamp;
        private bool peersuLoopFadingOut;
        private long peersuLoopLastRestartTick;

        private CoopInputSync peersuInputSync;

        private CoopGameplaySync peersuGameplaySync;

        /// <summary>
        /// Peersu! song-select sync: streams the host's selection to the client and exchanges
        /// locally-installed library manifests. Never null once <see cref="load"/> has run.
        /// </summary>
        protected CoopSongSelectSync PeersuSongSelectSync => peersuSongSelectSync;

        /// <summary>
        /// Peersu! real-time gameplay input sync (cursor + taps). Never null once <see cref="load"/> has run.
        /// </summary>
        protected CoopInputSync PeersuInputSync => peersuInputSync;

        /// <summary>
        /// Peersu! gameplay sync: ready handshake, completion reporting, playback control and score
        /// reconciliation. Never null once <see cref="load"/> has run.
        /// </summary>
        protected CoopGameplaySync PeersuGameplaySync => peersuGameplaySync;

        /// <summary>
        /// Peersu! Steam P2P session. Never null once <see cref="load"/> has run.
        /// </summary>
        protected SteamP2PSession PeersuSession => peersuSession;

        private RealmAccess realm;

        protected SafeAreaContainer SafeAreaContainer { get; private set; }

        /// <summary>
        /// For now, this is used as a source specifically for beat synced components.
        /// Going forward, it could potentially be used as the single source-of-truth for beatmap timing.
        /// </summary>
        private readonly FramedBeatmapClock beatmapClock = new FramedBeatmapClock(applyOffsets: true, requireDecoupling: false);

        protected override Container<Drawable> Content => content;

        private Container content;

        private DependencyContainer dependencies;

        private readonly BindableNumber<double> globalTrackVolumeAdjust = new BindableNumber<double>(global_track_volume_adjust);

        private Bindable<string> frameworkLocale = null!;

        private IBindable<LocalisationParameters> localisationParameters = null!;

        /// <summary>
        /// Number of unhandled exceptions to allow before aborting execution.
        /// </summary>
        /// <remarks>
        /// When an unhandled exception is encountered, an internal count will be decremented.
        /// If the count hits zero, the game will crash.
        /// Each second, the count is incremented until reaching the value specified.
        /// </remarks>
        protected virtual int UnhandledExceptionsBeforeCrash => DebugUtils.IsDebugBuild ? 0 : 1;

        public OsuGameBase()
        {
            Name = GAME_NAME;

            allowableExceptions = UnhandledExceptionsBeforeCrash;
        }

        [BackgroundDependencyLoader]
        private void load(ReadableKeyCombinationProvider keyCombinationProvider, FrameworkConfigManager frameworkConfig)
        {
            try
            {
                using (var str = File.OpenRead(typeof(OsuGameBase).Assembly.Location))
                    VersionHash = str.ComputeMD5Hash();
            }
            catch
            {
                // special case for android builds, which can't read DLLs from a packed apk.
                // should eventually be handled in a better way.
                VersionHash = $"{Version}-{RuntimeInfo.OS}".ComputeMD5Hash();
            }

            Resources.AddStore(new DllResourceStore(OsuResources.ResourceAssembly));

            // Peersu!: fork-owned embedded textures (e.g. Textures/Cursor/peer-cursor.png) resolve through
            // this store — DllResourceStore prefixes manifest names with the assembly name ("osu.Game"), so
            // the embedded resource is registered with a matching LogicalName in osu.Game.csproj.
            Resources.AddStore(new DllResourceStore(typeof(OsuGameBase).Assembly));

            dependencies.Cache(realm = new RealmAccess(Storage, CLIENT_DATABASE_FILENAME, Host.UpdateThread));

            dependencies.CacheAs<RulesetStore>(RulesetStore = new RealmRulesetStore(realm, Storage));
            dependencies.CacheAs<IRulesetStore>(RulesetStore);

            Decoder.RegisterDependencies(RulesetStore);

            dependencies.CacheAs(Storage);

            var largeStore = new LargeTextureStore(Host.Renderer, Host.CreateTextureLoaderStore(new NamespacedResourceStore<byte[]>(Resources, @"Textures")));
            largeStore.AddTextureSource(Host.CreateTextureLoaderStore(CreateOnlineStore()));
            dependencies.Cache(largeStore);

            dependencies.Cache(onlineAssetStore = new OnlineAssetCachingStore(Host, realm));

            dependencies.CacheAs(LocalConfig);
            dependencies.CacheAs<IGameplaySettings>(LocalConfig);

            InitialiseFonts();

            addFilesWarning();

            Audio.Samples.PlaybackConcurrency = SAMPLE_CONCURRENCY;

            dependencies.Cache(SkinManager = new SkinManager(Storage, realm, Host, Resources, Audio, Scheduler));
            dependencies.CacheAs<ISkinSource>(SkinManager);

            EndpointConfiguration endpoints = CreateEndpoints();

            MessageFormatter.WebsiteRootUrl = endpoints.WebsiteUrl;

            // Initialise localisation
            frameworkLocale = frameworkConfig.GetBindable<string>(FrameworkSetting.Locale);
            frameworkLocale.BindValueChanged(_ => updateLanguage());

            localisationParameters = Localisation.CurrentParameters.GetBoundCopy();
            localisationParameters.BindValueChanged(_ => updateLanguage(), true);

            CurrentLanguage.BindValueChanged(val => frameworkLocale.Value = val.NewValue.ToCultureCode());

            dependencies.CacheAs(API ??= new APIAccess(this, LocalConfig, endpoints, VersionHash));

            var defaultBeatmap = new DummyWorkingBeatmap(Audio, Textures);

            dependencies.Cache(difficultyCache = new BeatmapDifficultyCache());

            // ordering is important here to ensure foreign keys rules are not broken in ModelStore.Cleanup()
            dependencies.Cache(ScoreManager = new ScoreManager(RulesetStore, () => BeatmapManager, Storage, realm, API, LocalConfig));

            dependencies.Cache(BeatmapManager = new BeatmapManager(Storage, realm, API, Audio, Resources, Host, defaultBeatmap, difficultyCache, performOnlineLookups: true));
            dependencies.CacheAs<IWorkingBeatmapCache>(BeatmapManager);

            dependencies.Cache(BeatmapDownloader = new BeatmapModelDownloader(BeatmapManager, API));

            // Peersu!: co-op beatmap downloads persist into the repository's "Peersu Songs" folder.
            var peersuBeatmapDownloader = new PeersuBeatmapDownloader(BeatmapManager, API);
            dependencies.Cache(peersuBeatmapDownloader);
            PeersuBeatmapDownloader = peersuBeatmapDownloader;
            dependencies.Cache(ScoreDownloader = new ScoreModelDownloader(ScoreManager, API));

            // Add after all the above cache operations as it depends on them.
            base.Content.Add(difficultyCache);

            // TODO: OsuGame or OsuGameBase?
            dependencies.CacheAs(localMetadataCache = new LocalCachedBeatmapMetadataSource(Storage));
            dependencies.CacheAs(beatmapUpdater = CreateBeatmapUpdater());
            dependencies.CacheAs(SpectatorClient = new OnlineSpectatorClient(endpoints));
            dependencies.CacheAs(MultiplayerClient = new OnlineMultiplayerClient(endpoints));
            dependencies.CacheAs(metadataClient = new OnlineMetadataClient(endpoints));

            base.Content.Add(new BeatmapOnlineChangeIngest(beatmapUpdater, realm, metadataClient));

            BeatmapManager.ProcessBeatmap = (beatmapSet, scope) => beatmapUpdater.Process(beatmapSet, scope);

            dependencies.Cache(userCache = new UserLookupCache());
            base.Content.Add(userCache);

            dependencies.Cache(beatmapCache = new BeatmapLookupCache());
            base.Content.Add(beatmapCache);

            dependencies.CacheAs<IRulesetConfigCache>(rulesetConfigCache = new RulesetConfigCache(realm, RulesetStore));

            dependencies.CacheAs<IRankedPlayDivisionStore>(rankedPlayDivisionStore = new RankedPlayDivisionStore());

            var powerStatus = CreateBatteryInfo();
            if (powerStatus != null)
                dependencies.CacheAs(powerStatus);

            dependencies.Cache(SessionStatics = new SessionStatics());
            dependencies.Cache(hitErrorTracker = new SessionAverageHitErrorTracker());
            dependencies.Cache(Colours = new OsuColour());

            RegisterImportHandler(BeatmapManager);
            RegisterImportHandler(ScoreManager);
            RegisterImportHandler(SkinManager);

            // drop track volume game-wide to leave some head-room for UI effects / samples.
            // this means that for the time being, gameplay sample playback is louder relative to the audio track, compared to stable.
            // we may want to revisit this if users notice or complain about the difference (consider this a bit of a trial).
            Audio.Tracks.AddAdjustment(AdjustableProperty.Volume, globalTrackVolumeAdjust);

            Beatmap = new NonNullableBindable<WorkingBeatmap>(defaultBeatmap);

            dependencies.CacheAs<IBindable<WorkingBeatmap>>(Beatmap);
            dependencies.CacheAs(Beatmap);

            dependencies.Cache(LeaderboardManager = new LeaderboardManager());
            base.Content.Add(LeaderboardManager);

            // add api components to hierarchy.
            if (API is APIAccess apiAccess)
                base.Content.Add(apiAccess);

            base.Content.Add(SpectatorClient);
            base.Content.Add(MultiplayerClient);
            base.Content.Add(metadataClient);

            base.Content.Add(rulesetConfigCache);

            base.Content.Add(rankedPlayDivisionStore);

            PreviewTrackManager previewTrackManager;
            dependencies.Cache(previewTrackManager = new PreviewTrackManager(BeatmapManager.BeatmapTrackStore));
            base.Content.Add(previewTrackManager);

            base.Content.Add(MusicController = new MusicController());
            dependencies.CacheAs(MusicController);

            MusicController.TrackChanged += onTrackChanged;
            base.Content.Add(beatmapClock);

            GlobalActionContainer globalBindings;

            OsuMenuSamples menuSamples;
            dependencies.Cache(menuSamples = new OsuMenuSamples());
            base.Content.Add(menuSamples);

            base.Content.Add(SafeAreaContainer = new SafeAreaContainer
            {
                SafeAreaOverrideEdges = SafeAreaOverrideEdges,
                RelativeSizeAxes = Axes.Both,
                Child = CreateScalingContainer().WithChild(globalBindings = new GlobalActionContainer(this)
                {
                    Children = new Drawable[]
                    {
                        (GlobalCursorDisplay = new GlobalCursorDisplay
                        {
                            RelativeSizeAxes = Axes.Both
                        }).WithChild(content = new OsuTooltipContainer(GlobalCursorDisplay.MenuCursor)
                        {
                            RelativeSizeAxes = Axes.Both
                        }),
                    }
                })
            });

            base.Content.Add(new TouchInputInterceptor());
            base.Content.Add(hitErrorTracker);

            KeyBindingStore = new RealmKeyBindingStore(realm, keyCombinationProvider);
            KeyBindingStore.Register(globalBindings, RulesetStore.AvailableRulesets);
            dependencies.Cache(KeyBindingStore);

            dependencies.Cache(globalBindings);

            Ruleset.BindValueChanged(onRulesetChanged);
            Beatmap.BindValueChanged(onBeatmapChanged);

            // make config aware of how to lookup skins for on-screen display purposes.
            // if this becomes a more common thing, tracked settings should be reconsidered to allow local DI.
            LocalConfig.LookupSkinName = id => SkinManager.Query(s => s.ID == id)?.ToString() ?? "Unknown";
            LocalConfig.LookupKeyBindings = l => KeyBindingStore.GetBindingsStringFor(l);

            // Peersu! Steam P2P session (created regardless of Steam availability; Initialise() below
            // switches it to Unavailable when the Steam client is not valid).
            peersuSession = new SteamP2PSession(Scheduler);
            dependencies.Cache(peersuSession);

            // Peersu! song-select sync: host selection stream + installed-library manifest exchange.
            peersuSongSelectSync = new CoopSongSelectSync(peersuSession);
            peersuSongSelectSync.PeerStateChanged += onPeersuRemoteSelectionChanged;
            dependencies.Cache(peersuSongSelectSync);

            // Peersu! real-time gameplay input sync (Aim cursor stream + combined tap stream).
            peersuInputSync = new CoopInputSync(peersuSession);
            dependencies.Cache(peersuInputSync);

            // Peersu! gameplay sync: ready handshake (map start & finish), playback control and
            // score/HUD reconciliation. Consumed by OsuGame (client auto-start) and Player.
            peersuGameplaySync = new CoopGameplaySync(peersuSession);
            dependencies.Cache(peersuGameplaySync);

            // Peersu! asset relay: thumbnails + preview clips for host-selected maps this client does
            // not own (1:1 mirror without downloading the .osz).
            peersuAssetRelay = new PeersuAssetRelay(peersuSession, BeatmapManager, Audio, dependencies.Get<LargeTextureStore>());
            peersuAssetRelay.ClipReceived += onPeersuPreviewClipReceived;
            peersuAssetRelay.ClipExtended += onPeersuPreviewClipExtended;
            dependencies.Cache(peersuAssetRelay);

            // Driver authority: broadcast selection changes whenever beatmap or mods change.
            Beatmap.BindValueChanged(_ => onPeersuLocalSelectionChanged());
            SelectedMods.BindValueChanged(mods =>
            {
                // Mod setting changes (e.g. DoubleTime speed) alter both the synced mods and the live star rating.
                peersuModSettingTracker?.Dispose();
                peersuModSettingTracker = new ModSettingChangeTracker(mods.NewValue);
                peersuModSettingTracker.SettingChanged += _ => onPeersuLocalSelectionChanged();
                onPeersuLocalSelectionChanged();
            });
            // GOALS.md Part 4: keep an eye on the selected DA mod so its parameter edits are synced.
            SelectedMods.BindValueChanged(_ => updatePeersuDaWatch());
            peersuSession.ModSyncReceived += onPeersuModSyncReceived;

            // Driver authority: when a peer connects, push the current selection immediately so the
            // follower mirrors the driver right away instead of waiting for the first local change.
            peersuSession.PeerConnected += onPeersuPeerConnected;

            // Driver authority: when the peer flips to Mirrored, this peer becomes the song-select
            // driver — flush the current selection immediately so the follower's mirror is never left
            // stale until the first local change.
            peersuSession.PeerSongSelectMode.BindValueChanged(_ => onPeersuPeerSongSelectModeChanged());

            // keep the manifest of locally installed maps fresh (re-sent to the peer on every connect).
            BeatmapManager.PostNotification += _ => updatePeersuInstalledManifest();
            updatePeersuInstalledManifest();

            initialiseSteam();
        }

        /// <summary>
        /// Peersu! (GOALS.md Part 3): startup watchdog for machines that launch the game before the Steam
        /// client is up. Polls every ~2.5 s for the Steam processes; once one appears the init is retried
        /// on the update thread and the session re-initialised so lobby/relay events subscribe — no
        /// restart required. Cancels itself on success or game exit.
        /// </summary>
        private const double steamWatcherIntervalMs = 2500;

        private ScheduledDelegate steamWatcher;

        private void startSteamWatcher()
        {
            if (steamWatcher != null)
                return;

            Logger.Log("Steam was not available at startup — watching for the Steam client to come up (multiplayer will enable automatically).");
            steamWatcher = Scheduler.AddDelayed(pollSteamWatcher, steamWatcherIntervalMs, true);
        }

        private void pollSteamWatcher()
        {
            // stop watching once the client came up or the game is shutting down.
            if (steamInitialised || !IsAlive)
            {
                steamWatcher?.Cancel();
                return;
            }

            if (!SteamP2PSession.IsSteamClientProcessRunning())
                return;

            // a Steam process is visible — retry the real init on this (update) thread. The client may
            // still be booting/logging in, so a failure here just keeps the watch alive.
            try
            {
                SteamClient.Init(STEAM_APP_ID, false);
                steamInitialised = SteamClient.IsValid;

                if (steamInitialised)
                {
                    Logger.Log($"Steam came up after startup — Peersu! multiplayer enabled (user: {SteamClient.Name}, id: {SteamClient.SteamId}).");
                    steamWatcher?.Cancel();
                    peersuSession?.Initialise();
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Steam retry initialisation failed — keeping the startup watch alive. {ex}");
            }
        }

        /// <summary>
        /// Initialise the Steamworks client for Peersu! peer-to-peer multiplayer.
        /// Failure (Steam not running, offline machine, non-Windows platform) is non-fatal: the game continues
        /// in offline mode with all peer-to-peer features disabled.
        /// </summary>
        private void initialiseSteam()
        {
            if (!RuntimeInfo.IsDesktop)
                return;

            try
            {
                // asyncCallbacks: false — callbacks are pumped manually from Update() via RunCallbacks()
                // so that all Steam events are raised on the framework update thread.
                SteamClient.Init(STEAM_APP_ID, false);
                steamInitialised = SteamClient.IsValid;

                if (steamInitialised)
                    Logger.Log($"Steam initialised successfully (user: {SteamClient.Name}, id: {SteamClient.SteamId}).");
                else
                    Logger.Log("Steam client is not valid — Peersu! will run without peer-to-peer functionality.");
            }
            catch (Exception ex)
            {
                steamInitialised = false;
                Logger.Log($@"Steam initialisation failed — Peersu! will run in offline mode without peer-to-peer functionality. {ex}");
            }

            peersuSession?.Initialise();

            // Peersu! (GOALS.md Part 3): the client wasn't up at startup — watch for its processes and
            // retry the init mid-session. Loopback/autotest mode never watches (no Steam involved).
            if (!steamInitialised && !SteamP2PSession.LoopbackEnabled)
                startSteamWatcher();
        }

        /// <summary>
        /// Whether the Steamworks client is available for peer-to-peer multiplayer.
        /// </summary>
        public bool IsSteamAvailable => steamInitialised;

        #region Peersu! song select sync

        /// <summary>
        /// Host authority: push the current selection (beatmap + mods) to the client. Rapid changes
        /// (scrolling through song select) are coalesced into a single push <see cref="peersuSelectionPushDebounceMs"/>
        /// after the last change, so the client doesn't restart its preview audio for every card it
        /// scrolls past. The final settled state is always pushed; gameplay start flushes any pending
        /// push synchronously via <see cref="flushPeersuSelectionPush"/>.
        /// </summary>
        private void onPeersuLocalSelectionChanged()
        {
            if (peersuApplyingRemoteState || peersuSongSelectSync == null)
                return;

            if (peersuSession.State.Value != SteamSessionState.Connected || !peersuSession.IsSongSelectDriver)
                return;

            peersuSelectionPushHandle?.Cancel();
            peersuSelectionPushHandle = Scheduler.AddDelayed(pushPeersuSelectionState, peersuSelectionPushDebounceMs);
        }

        /// <summary>
        /// Host authority: send the current selection state to the client (guards re-checked here —
        /// this runs deferred from the scheduler).
        /// </summary>
        private void pushPeersuSelectionState()
        {
            peersuSelectionPushHandle = null;

            if (peersuApplyingRemoteState || peersuSongSelectSync == null)
                return;

            if (peersuSession.State.Value != SteamSessionState.Connected || !peersuSession.IsSongSelectDriver)
                return;

            peersuSongSelectSync.PushLocalState(buildPeersuSelectionState());
        }

        /// <summary>
        /// Host authority: cancel any pending debounced selection push and send the current selection
        /// immediately. Called from song select right before broadcasting gameplay start, so the
        /// client's synced beatmap is guaranteed to match the map the host is about to announce
        /// (no-op for the non-host client).
        /// </summary>
        public void flushPeersuSelectionPush()
        {
            peersuSelectionPushHandle?.Cancel();
            peersuSelectionPushHandle = null;
            pushPeersuSelectionState();
        }

        /// <summary>
        /// Host authority: a peer just connected. Push the current selection (with retries — the relay can
        /// reject sends while the connection handshake is still settling) so the client mirrors the host
        /// immediately. No-op when applying remote state or when this client is not the host.
        /// </summary>
        private void onPeersuPeerConnected()
        {
            if (peersuApplyingRemoteState || peersuSongSelectSync == null)
                return;

            if (peersuSession.State.Value != SteamSessionState.Connected || !peersuSession.IsSongSelectDriver)
                return;

            peersuSongSelectSync.PushLocalStateWithRetry(buildPeersuSelectionState());
        }

        /// <summary>
        /// Driver authority: the peer's song-select mode changed. When the peer becomes Mirrored this
        /// peer is now the driver, so flush the current selection immediately (pushPeersuSelectionState
        /// re-checks driver authority, so every other case is a no-op).
        /// </summary>
        private void onPeersuPeerSongSelectModeChanged()
        {
            if (peersuSession == null || peersuSession.PeerSongSelectMode.Value != CoopSongSelectMode.Mirrored)
                return;

            flushPeersuSelectionPush();
        }

        #region Peersu! DA parameter sync (GOALS.md Part 4)

        /// <summary>
        /// GOALS.md Part 4: (re)watch the currently selected Difficulty Adjust mod. Called whenever the
        /// mod list changes. The watched DA mod's CS / OD / HP / Extended-Limits edits are either
        /// broadcast (this side is the driver) or reverted to the last synced values (this side is
        /// mirroring) by the bound handlers below. ApproachRate is deliberately never watched — AR is
        /// client-local.
        /// </summary>
        private void updatePeersuDaWatch()
        {
            foreach (var unsubscribe in peersuDaUnsubscribers)
                unsubscribe();

            peersuDaUnsubscribers.Clear();
            peersuWatchedDa = SelectedMods.Value?.OfType<ModDifficultyAdjust>().FirstOrDefault();

            var da = peersuWatchedDa;

            if (da == null)
                return;

            // One handler per synced parameter: while this side is the driver, a local edit schedules a
            // debounced broadcast; while this side is mirroring, a local edit is reverted to the last
            // value the driver sent. Writes performed by the sync itself are skipped via
            // peersuApplyingModSync, so the revert only ever fires on genuine user edits.
            void watch<T>(Bindable<T> bindable, Action revert)
            {
                void handler(ValueChangedEvent<T> e)
                {
                    if (peersuApplyingRemoteState || peersuApplyingModSync)
                        return;

                    if (peersuSession == null)
                        return;

                    if (peersuSession.IsSongSelectDriver)
                    {
                        schedulePeersuDaPush();
                        onPeersuLocalSelectionChanged();
                    }
                    else
                        revert();
                }

                bindable.ValueChanged += handler;
                peersuDaUnsubscribers.Add(() => bindable.ValueChanged -= handler);
            }

            watch(da.OverallDifficulty, () => da.OverallDifficulty.Value = peersuSyncedOverallDifficulty);
            watch(da.DrainRate, () => da.DrainRate.Value = peersuSyncedDrainRate);
            watch(da.ExtendedLimits, () => da.ExtendedLimits.Value = peersuSyncedExtendedLimits);

            var cs = da.CircleSize;

            if (cs != null)
                watch(cs, () => cs.Value = peersuSyncedCircleSize);
        }

        /// <summary>
        /// GOALS.md Part 4: driver-side — a DA parameter just changed locally. Debounce a broadcast so a
        /// slider drag (which fires many changes) only sends one message.
        /// </summary>
        private void schedulePeersuDaPush()
        {
            peersuDaPushHandle?.Cancel();
            peersuDaPushHandle = Scheduler.AddDelayed(pushPeersuDaState, peersuDaPushDebounceMs);
        }

        private void pushPeersuDaState()
        {
            peersuDaPushHandle = null;

            if (peersuApplyingRemoteState || peersuApplyingModSync || peersuSession == null)
                return;

            if (peersuSession.State.Value != SteamSessionState.Connected || !peersuSession.IsSongSelectDriver)
                return;

            var da = peersuWatchedDa;

            if (da == null)
                return;

            peersuSession.SendModSync(new CoopModSyncState
            {
                Active = true,
                CircleSize = da.CircleSize?.Value,
                OverallDifficulty = da.OverallDifficulty?.Value,
                DrainRate = da.DrainRate?.Value,
                ExtendedLimits = da.ExtendedLimits.Value,
            });
        }

        /// <summary>
        /// GOALS.md Part 4: mirroring side — the driver's DA parameters arrived. Record them as the
        /// revert targets and write them into the local DA mod (AR untouched — client-local). No-op
        /// when this side has no DA selected (DA selection itself travels through the song-select
        /// sync) or when not connected.
        /// </summary>
        private void onPeersuModSyncReceived(CoopModSyncState state)
        {
            if (state == null || peersuApplyingRemoteState)
                return;

            if (peersuSession == null || peersuSession.State.Value != SteamSessionState.Connected || !peersuSession.IsSongSelectMirrored)
                return;

            var da = SelectedMods.Value?.OfType<ModDifficultyAdjust>().FirstOrDefault();

            if (da == null)
                return;

            peersuApplyingModSync = true;

            try
            {
                peersuSyncedCircleSize = state.CircleSize;
                peersuSyncedOverallDifficulty = state.OverallDifficulty;
                peersuSyncedDrainRate = state.DrainRate;
                peersuSyncedExtendedLimits = state.ExtendedLimits;

                if (da.OverallDifficulty != null)
                    da.OverallDifficulty.Value = state.OverallDifficulty;

                if (da.DrainRate != null)
                    da.DrainRate.Value = state.DrainRate;

                var cs = da.CircleSize;

                if (cs != null)
                    cs.Value = state.CircleSize;

                da.ExtendedLimits.Value = state.ExtendedLimits;
            }
            finally
            {
                peersuApplyingModSync = false;
            }
        }

        #endregion

        private bool peersuSelectionLiveStarRatingInFlight;

        /// <summary>
        /// The live star rating of the driver's selection under the current ruleset and mods, for a mirror without the
        /// beatmap file. Cached lookups resolve synchronously; otherwise -1 is sent and the selection is re-pushed
        /// once the computation completes.
        /// </summary>
        private double resolvePeersuSelectionLiveStarRating(BeatmapInfo beatmap)
        {
            if (difficultyCache == null)
                return -1;

            var task = difficultyCache.GetDifficultyAsync(beatmap, Ruleset.Value, SelectedMods.Value);

            if (task.IsCompletedSuccessfully)
                return task.GetResultSafely()?.Stars ?? -1;

            if (!peersuSelectionLiveStarRatingInFlight)
            {
                peersuSelectionLiveStarRatingInFlight = true;

                task.ContinueWith(t => Schedule(() =>
                {
                    peersuSelectionLiveStarRatingInFlight = false;

                    // Failed computations are not cached, so re-pushing on them would loop forever.
                    if (t.IsCompletedSuccessfully && t.GetResultSafely() != null)
                        onPeersuLocalSelectionChanged();
                }), TaskScheduler.Default);
            }

            return -1;
        }

        private CoopSongSelectState buildPeersuSelectionState()
        {
            var state = new CoopSongSelectState
            {
                // Mods travel in wire form (acronym + customized settings) so the peer reproduces the
                // exact selection — e.g. a non-default DoubleTime speed — not just default instances.
                Mods = SelectedMods.Value?.Select(m => new APIMod(m)).ToArray() ?? Array.Empty<APIMod>(),
            };

            var beatmap = Beatmap.Value?.BeatmapInfo;

            if (beatmap != null)
            {
                state.BeatmapSetOnlineID = beatmap.BeatmapSet?.OnlineID ?? -1;
                state.BeatmapOnlineID = beatmap.OnlineID;
                state.BeatmapSetHash = beatmap.BeatmapSet?.Hash ?? string.Empty;
                state.BeatmapMD5Hash = beatmap.MD5Hash ?? string.Empty;
                state.DifficultyName = beatmap.DifficultyName ?? string.Empty;

                var metadata = beatmap.Metadata;

                if (metadata != null)
                {
                    state.Title = metadata.Title ?? string.Empty;
                    state.Artist = metadata.Artist ?? string.Empty;
                    state.Creator = metadata.Author?.Username ?? string.Empty;

                    // Part 6: unicode titles + relay asset availability (the client falls back to the
                    // host's local background/preview clip when it cannot reach the online assets).
                    state.TitleUnicode = string.IsNullOrEmpty(metadata.TitleUnicode) ? state.Title : metadata.TitleUnicode;
                    state.ArtistUnicode = string.IsNullOrEmpty(metadata.ArtistUnicode) ? state.Artist : metadata.ArtistUnicode;
                    // Guard against -1 (legacy beatmaps that have no preview point set) — the
                    // slicer would otherwise start from frame 0 and stream the song from the beginning.
                    state.PreviewTime = Math.Max(0, metadata.PreviewTime);
                    state.RulesetId = beatmap.Ruleset?.OnlineID ?? -1;

                    var set = beatmap.BeatmapSet;

                    if (set != null)
                    {
                        state.HasLocalBackground = !string.IsNullOrEmpty(metadata.BackgroundFile) && set.GetFile(metadata.BackgroundFile) != null;
                        state.HasLocalAudio = !string.IsNullOrEmpty(metadata.AudioFile) && set.GetFile(metadata.AudioFile) != null;
                    }
                }

                state.StarRating = beatmap.StarRating;
                state.AdjustedStarRating = resolvePeersuSelectionLiveStarRating(beatmap);
                state.Length = beatmap.Length;
                state.BPM = beatmap.BPM;

                // Part 4: rank status + object counts are API-only metadata (never stored locally),
                // so sync them from the host's copy; -1 means unknown on the wire.
                state.RankedStatus = beatmap.StatusInt;

                var workingBeatmap = Beatmap.Value;

                if (workingBeatmap != null && workingBeatmap.BeatmapLoaded)
                {
                    var hitObjects = workingBeatmap.Beatmap?.HitObjects;

                    if (hitObjects != null)
                    {
                        // Ruleset-agnostic classification (the core can't reference ruleset object types):
                        // sliders have a path, spinners have a duration but no path, circles have neither.
                        state.CircleCount = hitObjects.Count(h => h is not IHasPath and not IHasDuration);
                        state.SliderCount = hitObjects.Count(h => h is IHasPath);
                        state.SpinnerCount = hitObjects.Count(h => h is IHasDuration and not IHasPath);
                    }
                }

                var difficulty = beatmap.Difficulty;

                if (difficulty != null)
                {
                    state.CircleSize = difficulty.CircleSize;
                    state.ApproachRate = difficulty.ApproachRate;
                    state.OverallDifficulty = difficulty.OverallDifficulty;
                    state.DrainRate = difficulty.DrainRate;
                }
            }

            return state;
        }

        /// <summary>
        /// Client side: a new selection arrived from the host. Apply it globally (beatmap + mods)
        /// so the main-menu background, song select mirror and gameplay all follow the host.
        /// </summary>
        private void onPeersuRemoteSelectionChanged(CoopSongSelectState state)
        {
            if (state == null || peersuApplyingRemoteState)
                return;

            if (peersuSession == null || peersuSession.State.Value != SteamSessionState.Connected || !peersuSession.IsSongSelectMirrored)
                return;

            if (!peersuMirrorSelectionCaptured)
                capturePeersuSelectionBeforeMirror();

            applyPeersuRemoteSelection(state);
        }

        private void capturePeersuSelectionBeforeMirror()
        {
            if (peersuMirrorSelectionCaptured || Beatmap == null || SelectedMods.Disabled)
                return;

            peersuBeatmapBeforeMirror = Beatmap.Value;
            peersuModsBeforeMirror = SelectedMods.Value?.Select(mod => mod.DeepClone()).ToArray() ?? Array.Empty<Mod>();
            peersuMirrorSelectionCaptured = true;
        }

        /// <summary>
        /// Ends song-select-only remote preview work. For a user leaving mirror mode, restore the local
        /// selection. At gameplay start retain the mirrored selection for the round and only stop the
        /// preview stream/watchdog; the normal gameplay lifecycle owns the selected map and mods then.
        /// </summary>
        public void stopPeersuSongSelectMirror(bool restoreLocalSelection)
        {
            if (!peersuMirrorSelectionCaptured && peersuRemotePreviewBeatmaps.Count == 0)
                return;

            string activePreviewMd5 = (Beatmap?.Value as RemoteCoopWorkingBeatmap)?.Md5Hash;

            cancelPeersuPreviewHandoff();
            resetPeersuPreviewLoopState();
            peersuPreviewLoopWatchdog?.Cancel();
            peersuPreviewLoopWatchdog = null;

            if (!string.IsNullOrEmpty(activePreviewMd5))
                peersuAssetRelay?.CancelPreviewStream(activePreviewMd5);

            if (restoreLocalSelection && peersuMirrorSelectionCaptured)
            {
                if (peersuBeatmapBeforeMirror != null && !Beatmap.Disabled)
                    Beatmap.Value = peersuBeatmapBeforeMirror;

                if (peersuModsBeforeMirror != null && !SelectedMods.Disabled)
                    SelectedMods.Value = peersuModsBeforeMirror;

                Logger.Log($"Peersu!: mirror mode ended; restored local song selection and stopped remote preview work (cached previews: {peersuRemotePreviewBeatmaps.Count}).");
            }
            else
                Logger.Log($"Peersu!: gameplay started; stopped song-select mirror preview work and retained the round selection (cached previews: {peersuRemotePreviewBeatmaps.Count}).");

            peersuMirrorSelectionCaptured = false;
            peersuBeatmapBeforeMirror = null;
            peersuModsBeforeMirror = null;
            peersuRemotePreviewBeatmaps.Clear();
        }

        /// <summary>
        /// Client side: re-apply the most recently received host selection (beatmap, mods, preview audio).
        /// SoloSongSelect calls this when entering or resuming while mirroring, so the mirror never sits
        /// on a stale global beatmap (e.g. a main-menu fallback track, or the map just played) while
        /// waiting for the host's next selection push. No-op for the host, when disconnected, or when no
        /// selection has been received yet.
        /// </summary>
        public void reapplyLatestPeersuSelection()
        {
            if (peersuSongSelectSync == null || peersuSession == null || peersuApplyingRemoteState)
                return;

            if (peersuSession.State.Value != SteamSessionState.Connected || !peersuSession.IsSongSelectMirrored)
                return;

            var state = peersuSongSelectSync.State.Value;

            if (state == null || (state.BeatmapSetOnlineID <= 0 && string.IsNullOrEmpty(state.BeatmapMD5Hash)))
                return;

            if (!peersuMirrorSelectionCaptured)
                capturePeersuSelectionBeforeMirror();

            applyPeersuRemoteSelection(state);
        }

        /// <summary>
        /// Peersu! bugfix (free-mode desync): the recipient accepted the requester's Free-mode map
        /// request. Selection sync is Mirrored-only, so in Free+Free nothing moved the recipient's
        /// global beatmap to the requested map — they would play their own selection while the
        /// requester plays the requested one. Adopt it here: the exact difficulty owned locally
        /// (matched by md5, falling back to the online difficulty id) is swapped in directly;
        /// otherwise a remote preview carrying the requested ids is installed so song select's
        /// on-demand download path (SoloSongSelect.acquirePeersuOnlineBeatmap) fetches the real .osz
        /// when the round starts.
        /// </summary>
        public void adoptPeersuRequestedBeatmap(CoopMapRequestInfo info)
        {
            if (info == null)
                return;

            BeatmapInfo target = null;

            if (!string.IsNullOrEmpty(info.BeatmapMD5Hash))
                target = BeatmapManager.QueryBeatmap(b => b.MD5Hash == info.BeatmapMD5Hash);

            // Online ids can identify an older unsubmitted copy and the ranked copy alike. Only use
            // the id when a legacy request has no content hash; otherwise preserve the exact requested
            // version and let the download/start path report if it cannot be obtained.
            if (target == null && string.IsNullOrEmpty(info.BeatmapMD5Hash) && info.BeatmapId > 0)
                target = BeatmapManager.QueryBeatmap(b => b.OnlineID == info.BeatmapId);

            if (target != null)
            {
                setPeersuGlobalBeatmap(BeatmapManager.GetWorkingBeatmap(target));
                Logger.Log($"Peersu!: accepted map request — playing locally owned \"{target.Metadata?.Title}\" ({target.MD5Hash}).", level: LogLevel.Verbose);
                return;
            }

            if (!string.IsNullOrEmpty(info.BeatmapMD5Hash) && info.BeatmapId > 0)
            {
                var sameOnlineId = BeatmapManager.QueryBeatmap(b => b.OnlineID == info.BeatmapId);

                if (sameOnlineId != null)
                    Logger.Log($"Peersu!: accepted request for beatmap {info.BeatmapId}, but local md5 {sameOnlineId.MD5Hash} differs from requested md5 {info.BeatmapMD5Hash}; keeping the exact requested version instead of substituting the local copy.", level: LogLevel.Important);
            }

            // not owned: install a remote preview so the start path downloads the real .osz on demand
            // (same acquisition policy as the Mirrored flow — no download before start).
            var preview = new RemoteCoopWorkingBeatmap(createPeersuFreeModePreviewBeatmapInfo(info), Audio, dependencies.Get<LargeTextureStore>(), peersuAssetRelay);
            string cacheKey = info.SetOrderId > 0 ? $"online:{info.SetOrderId}" : $"local:{info.BeatmapMD5Hash}";
            peersuRemotePreviewBeatmaps[cacheKey] = preview;
            setPeersuGlobalBeatmap(preview);
            requestPeersuPreviewStream(info.BeatmapMD5Hash, Math.Max(0, info.PreviewTimeMs));
            Logger.Log($"Peersu!: accepted map request — \"{info.Title}\" isn't owned locally; installed a remote preview, the .osz will download on start.", level: LogLevel.Verbose);
        }

        private WorkingBeatmap peersuMapRequestAudioBeatmap;
        private RemoteCoopWorkingBeatmap peersuMapRequestAudioPreview;

        /// <summary>
        /// Peersu!: true while a map-request preview is occupying the temporary track slot. Used by
        /// <see cref="Screens.Select.SoloSongSelect"/> to suppress <c>ensureGlobalBeatmapValid</c>
        /// so the host's carousel never jumps to a random map during the preview loop pause.
        /// </summary>
        public bool PeersuIsMapRequestPreviewActive => peersuMapRequestAudioBeatmap != null;

        /// <summary>
        /// Plays the requested map's preview audio without changing the receiver's selected beatmap.
        /// </summary>
        public void startPeersuMapRequestPreviewAudio(CoopMapRequestInfo info)
        {
            if (info == null)
                return;

            BeatmapInfo target = null;

            if (!string.IsNullOrEmpty(info.BeatmapMD5Hash))
                target = BeatmapManager.QueryBeatmap(b => b.MD5Hash == info.BeatmapMD5Hash);

            if (target == null && string.IsNullOrEmpty(info.BeatmapMD5Hash) && info.BeatmapId > 0)
                target = BeatmapManager.QueryBeatmap(b => b.OnlineID == info.BeatmapId);

            if (target != null)
                peersuMapRequestAudioBeatmap = BeatmapManager.GetWorkingBeatmap(target);
            else
            {
                peersuMapRequestAudioPreview = new RemoteCoopWorkingBeatmap(
                    createPeersuFreeModePreviewBeatmapInfo(info),
                    Audio,
                    dependencies.Get<LargeTextureStore>(),
                    peersuAssetRelay);
                peersuMapRequestAudioBeatmap = peersuMapRequestAudioPreview;
            }

            // Map request previews: 100 ms crossfade from whatever was playing before — fast enough to feel
            // responsive but not jarring. Owned maps use the same crossfade so both paths feel identical.
            MusicController.PeersuNextFadeInOverrideMs = 100;
            MusicController.PlayTemporaryTrack(peersuMapRequestAudioBeatmap);
            // A map request previews the requester's selected rate mods (DT/NC, etc.) without
            // changing the recipient's local song-select mod selection or beatmap.
            MusicController.ApplyTemporaryTrackMods(createPeersuMapRequestMods(info));

            if (peersuMapRequestAudioPreview != null)
            {
                if (peersuAssetRelay?.HasCachedClip(info.BeatmapMD5Hash) == true)
                    applyPeersuPreviewRestartPoint(peersuMapRequestAudioPreview, peersuAssetRelay.GetCachedClipResumeOffset(info.BeatmapMD5Hash));

                requestPeersuPreviewStream(info.BeatmapMD5Hash, Math.Max(0, info.PreviewTimeMs));
                ensurePeersuPreviewLoopWatchdog();
            }
            else if (peersuMapRequestAudioBeatmap.TrackLoaded)
            {
                peersuMapRequestAudioBeatmap.PrepareTrackForPreview(looping: true);
            }

            MusicController.Play(restart: true, requestedByUser: false);
        }

        private IEnumerable<Mod> createPeersuMapRequestMods(CoopMapRequestInfo info)
        {
            var ruleset = Ruleset.Value.CreateInstance();
            foreach (string acronym in info.ModTypes)
            {
                var mod = ruleset.CreateModFromAcronym(acronym);
                if (mod != null)
                {
                    if (mod is ModRateAdjust rateAdjust && info.RateAdjustSpeedChange.HasValue)
                        rateAdjust.SpeedChange.Value = info.RateAdjustSpeedChange.Value;

                    if (mod is ModDoubleTime dt && info.RateAdjustPitch.HasValue)
                        dt.AdjustPitch.Value = info.RateAdjustPitch.Value;
                    else if (mod is ModHalfTime ht && info.RateAdjustPitch.HasValue)
                        ht.AdjustPitch.Value = info.RateAdjustPitch.Value;

                    yield return mod;
                }
            }
        }

        public void stopPeersuMapRequestPreviewAudio(bool restoreTrack, bool cancelStream)
        {
            var audioBeatmap = peersuMapRequestAudioBeatmap;
            var remotePreview = peersuMapRequestAudioPreview;

            peersuMapRequestAudioBeatmap = null;
            peersuMapRequestAudioPreview = null;

            // any loop-cycle state belonged to the request preview's clip — drop it before the restore swap.
            resetPeersuPreviewLoopState();

            if (cancelStream && remotePreview != null)
                peersuAssetRelay?.CancelPreviewStream(remotePreview.Md5Hash);

            if (restoreTrack && audioBeatmap != null)
                MusicController.RestoreTemporaryTrack(audioBeatmap);
        }

        /// <summary>
        /// Peersu! bugfix (free-mode desync, defence in depth): when a GAMEPLAY_START announcement
        /// arrives (e.g. the recipient was somewhere other than song select when they accepted, or the
        /// accept-time adoption never ran), make sure the global beatmap matches the announced map
        /// before the start chain runs. Returns true when the beatmap already matches or was swapped
        /// to a local copy; false when the announced map isn't owned locally (the preview / download
        /// path handles that case).
        /// </summary>
        public bool resolvePeersuRequestedBeatmapLocally(int beatmapOnlineId, string beatmapHash)
        {
            var current = Beatmap.Value?.BeatmapInfo;

            if (!string.IsNullOrEmpty(beatmapHash) && current?.MD5Hash == beatmapHash)
                return true;

            BeatmapInfo target = null;

            if (!string.IsNullOrEmpty(beatmapHash))
                target = BeatmapManager.QueryBeatmap(b => b.MD5Hash == beatmapHash);

            if (target == null && string.IsNullOrEmpty(beatmapHash) && beatmapOnlineId > 0)
                target = BeatmapManager.QueryBeatmap(b => b.OnlineID == beatmapOnlineId);

            if (target != null && !CoopProtocol.IsSameBeatmapVersion(beatmapOnlineId, beatmapHash, target.OnlineID, target.MD5Hash))
                target = null;

            if (target == null)
            {
                if (!string.IsNullOrEmpty(beatmapHash) && beatmapOnlineId > 0)
                {
                    var sameOnlineId = BeatmapManager.QueryBeatmap(b => b.OnlineID == beatmapOnlineId);

                    if (sameOnlineId != null)
                        Logger.Log($"Peersu!: requested gameplay version mismatch for beatmap {beatmapOnlineId}; local md5 {sameOnlineId.MD5Hash}, requested md5 {beatmapHash}.", level: LogLevel.Important);
                }

                return false;
            }

            setPeersuGlobalBeatmap(BeatmapManager.GetWorkingBeatmap(target));
            Logger.Log($"Peersu!: gameplay start resolved to locally owned \"{target.Metadata?.Title}\" ({target.MD5Hash}).");
            return true;
        }

        /// <summary>
        /// Peersu! bugfix (free-mode desync): builds the placeholder beatmap metadata for a
        /// free-mode request the recipient doesn't own — enough for the song-select panels and the
        /// mirror-chain download to identify the set / difficulty (no CDN cover here; the relayed
        /// thumbnail takes over once the preview renders).
        /// </summary>
        private BeatmapInfo createPeersuFreeModePreviewBeatmapInfo(CoopMapRequestInfo info)
        {
            return new BeatmapInfo
            {
                MD5Hash = info.BeatmapMD5Hash ?? string.Empty,
                OnlineID = info.BeatmapId,
                DifficultyName = info.DifficultyName,
                StarRating = info.StarRating,
                Length = info.DurationMs,
                BeatmapSet = new BeatmapSetInfo
                {
                    OnlineID = info.SetOrderId,
                },
                Metadata = new BeatmapMetadata
                {
                    Title = info.Title ?? string.Empty,
                    Artist = info.Artist ?? string.Empty,
                    PreviewTime = Math.Max(0, info.PreviewTimeMs),
                },
                // stable per-set audio identity, matching the online-preview convention.
                OnlineMD5Hash = info.SetOrderId > 0 ? $"peersu-online-{info.SetOrderId}" : info.BeatmapMD5Hash ?? string.Empty,
            };
        }

        private void applyPeersuRemoteSelection(CoopSongSelectState state)
        {
            peersuApplyingRemoteState = true;

            try
            {
                // Mods are locked (bindable disabled / leased) during gameplay — assigning to a disabled
                // bindable throws and kills the relay receive pump, so the mirror is skipped entirely in
                // that case. The assignment is additionally wrapped in try-catch as a last resort, so a
                // failure here can never corrupt SelectedMods (e.g. into evaluating owned maps as
                // ★ 0.00) or abort the rest of the relayed message batch.
                if (!SelectedMods.Disabled)
                {
                    try
                    {
                        // GOALS.md Part 4: AR is client-local — the wire's DA parameters never carry an
                        // ApproachRate, so remember the local AR here and re-apply it to the freshly
                        // reconstructed DA below, keeping the client's AR preference across the host's
                        // selection changes.
                        float? localApproachRate = SelectedMods.Value?
                            .OfType<ModDifficultyAdjust>()
                            .FirstOrDefault()
                            ?.ApproachRate?.Value;

                        // Reconstruct the host's mods against the local ruleset — the wire form carries
                        // customized settings (non-default DT speed, Relax's PerfectTiming, ...), so the
                        // mirror is the exact selection, not just default instances. Acronyms unknown to
                        // the local ruleset come back as UnknownMod and are skipped.
                        var ruleset = Ruleset.Value?.CreateInstance();

                        SelectedMods.Value = state.Mods
                            .Select(wire => ruleset != null ? wire.ToMod(ruleset) : null)
                            .Where(m => m != null && m is not UnknownMod)
                            .ToArray();

                        if (localApproachRate != null)
                        {
                            var localDa = SelectedMods.Value?.OfType<ModDifficultyAdjust>().FirstOrDefault();

                            if (localDa?.ApproachRate != null)
                                localDa.ApproachRate.Value = localApproachRate.Value;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Peersu! failed to apply the host's mods — keeping the local selection. {ex.Message}");
                    }
                }

                // Resolve the host's selection against what this client has:
                // 1. an owned set (by online ID) → its matching (or first) beatmap;
                // 2. a locally installed beatmap (by md5 — e.g. maps only in the client's library);
                // 3. otherwise → 1:1 remote preview (CDN cover / relayed thumbnail + relayed clip audio).
                BeatmapInfo ownedBeatmap = null;

                if (state.BeatmapSetOnlineID > 0)
                {
                    var liveSet = BeatmapManager.QueryBeatmapSet(s => s.OnlineID == state.BeatmapSetOnlineID && !s.DeletePending);

                    if (liveSet != null)
                    {
                        var detachedSet = liveSet.PerformRead(s => s.Detach());

                        ownedBeatmap = detachedSet?.DeletePending == false
                            ? detachedSet.Beatmaps.FirstOrDefault(b => b.MD5Hash == state.BeatmapMD5Hash)
                              ?? detachedSet.Beatmaps.FirstOrDefault()
                            : null;
                    }
                }

                if (ownedBeatmap == null && !string.IsNullOrEmpty(state.BeatmapMD5Hash))
                    ownedBeatmap = BeatmapManager.QueryBeatmap(b => b.MD5Hash == state.BeatmapMD5Hash);

                if (ownedBeatmap != null)
                {
                    setPeersuGlobalBeatmap(BeatmapManager.GetWorkingBeatmap(ownedBeatmap));
                    return;
                }

                applyPeersuRemotePreview(state);
            }
            finally
            {
                peersuApplyingRemoteState = false;
            }
        }

        /// <summary>
        /// Peersu!: mirror a host-selected map the client does not own with a 1:1 remote preview —
        /// CDN cover (online sets) or relayed thumbnail, relayed preview-clip audio (relayed via the
        /// asset relay; virtual fallback until the clip arrives), and the streamed metadata everywhere
        /// <see cref="Beatmap"/> is shown (main menu music, Now Playing, song select panels). No .osz is
        /// downloaded here; acquisition happens on start (see <c>SoloSongSelect.OnStart</c>) per the
        /// on-demand download policy.
        /// </summary>
        private void applyPeersuRemotePreview(CoopSongSelectState state)
        {
            // Cache key: online sets are keyed by set ID (difficulty switches reuse the set-level
            // preview instance and keep audio seamless); host-local maps are keyed by md5.
            string cacheKey = state.BeatmapSetOnlineID > 0
                ? $"online:{state.BeatmapSetOnlineID}"
                : $"local:{state.BeatmapMD5Hash}";

            if (!peersuRemotePreviewBeatmaps.TryGetValue(cacheKey, out var preview) || preview == null)
            {
                preview = new RemoteCoopWorkingBeatmap(createPeersuOnlineBeatmapInfo(state), Audio, dependencies.Get<LargeTextureStore>(), peersuAssetRelay);
                peersuRemotePreviewBeatmaps[cacheKey] = preview;

                Logger.Log($"Peersu!: host's map is not owned locally — using remote preview and requesting its audio clip.");
            }
            else
            {
                // Update metadata in place so title/difficulty/stars follow the host's selection
                // without restarting the preview audio.
                updatePeersuOnlineBeatmapInfo(preview.BeatmapInfo, state);
            }

            // keep the relay asset key in sync (difficulty switches change the beatmap md5).
            bool md5Changed = preview.Md5Hash != state.BeatmapMD5Hash;
            // keep the preview offset in sync (difficulty switches change the md5 the relay resolves against).
            preview.UpdateMd5(state.BeatmapMD5Hash);

            // Part 3: sync the host's hit-object counts with the selection so the client's song-select
            // details show the real circles/sliders/spinners instead of 0/0/0 for the empty preview.
            preview.UpdateHitObjectCounts(state.CircleCount, state.SliderCount, state.SpinnerCount);

            // Part 4: reusing a preview instance across difficulties leaves both the cached track and
            // the Beatmap bindable untouched (same instance), so MusicController would keep playing the
            // previous difficulty's clip. When the new difficulty's clip is already cached, swap the
            // audio source now; otherwise the request below swaps it in when the clip arrives (no
            // ClipReceived event fires for cached clips).
            bool needsCachedTrackSwap = (md5Changed || MusicController.CurrentTrack.IsDummyDevice)
                                        && peersuAssetRelay?.HasCachedClip(state.BeatmapMD5Hash) == true;

            if (needsCachedTrackSwap)
            {
                // keep the preview offset in sync with the host's clip cut point.
                preview.Metadata.PreviewTime = state.PreviewTime;
                setPeersuGlobalBeatmap(preview);

                // cached-clip starts instantly — no fade-in; only the loop restart ramps volume up.
                MusicController.PeersuNextFadeInOverrideMs = 0;
                MusicController.ReloadCurrentTrack();
                applyPeersuPreviewRestartPoint(preview, peersuAssetRelay.GetCachedClipResumeOffset(state.BeatmapMD5Hash));
                MusicController.Play(restart: true, requestedByUser: false);
                ensurePeersuPreviewLoopWatchdog();

                Logger.Log($"Peersu!: preview clip for {state.BeatmapMD5Hash} already cached — hot-swapped without re-transferring.");
            }
            else
            {
                setPeersuGlobalBeatmap(preview);
            }

            // ask the host for the preview clip immediately (no-op when already cached/in-flight).
            requestPeersuPreviewStream(state.BeatmapMD5Hash, state.PreviewTime);
        }

        /// <summary>
        /// Peersu!: safely swap the global beatmap bindable. The bindable can be disabled (e.g. the intro
        /// screen freezes it during its exit transition); assigning to a disabled bindable throws and kills
        /// the relay receive pump, so the swap is skipped instead — the next selection change re-applies.
        /// </summary>
        private void setPeersuGlobalBeatmap(WorkingBeatmap beatmap)
        {
            if (beatmap == null || Beatmap.Disabled)
                return;

            try
            {
                Beatmap.Value = beatmap;
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu! failed to swap the global beatmap — the next host selection change will re-apply it. {ex.Message}");
            }
        }

        /// <summary>
        /// Peersu!: stream the preview window for the selected map in bounded, frame-aligned slices.
        /// </summary>
        private void requestPeersuPreviewStream(string md5Hash, int previewTimeMs)
        {
            if (string.IsNullOrEmpty(md5Hash))
                return;

            // Guard against -1 (legacy beatmap format for "no preview set") so the slicer never
            // starts from frame 0 of the full song when no preview point is defined.
            peersuAssetRelay.RequestPreviewStream(md5Hash, Math.Max(0, previewTimeMs));
        }

        /// <summary>
        /// Client side: a relayed preview clip for <paramref name="md5Hash"/> arrived from the host.
        /// If it belongs to the currently displayed remote preview, swap the audio source in and
        /// restart playback from the clip's resume offset.
        /// </summary>
        private void onPeersuPreviewClipReceived(string md5Hash, int resumeOffsetMs)
        {
            // a fresh clip restarts playback from its resume offset — any pending extension handoff is stale.
            cancelPeersuPreviewHandoff();

            var requestPreview = peersuMapRequestAudioPreview;

            if (requestPreview != null
                && requestPreview.Md5Hash == md5Hash
                && MusicController.IsTemporaryTrack(requestPreview))
            {
                requestPreview.Metadata.PreviewTime = resumeOffsetMs;

                // The initial PlayTemporaryTrack already set a 100 ms crossfade; from here the reload
                // just swaps the virtual-silence fallback for the real clip — no fade needed.
                MusicController.ReloadTemporaryTrack(requestPreview);
                applyPeersuPreviewRestartPoint(requestPreview, resumeOffsetMs);
                MusicController.Play(restart: true, requestedByUser: false);
                ensurePeersuPreviewLoopWatchdog();

                Logger.Log($"Peersu!: hot-swapped map-request preview audio for {md5Hash}; restarting from {resumeOffsetMs} ms.");
                return;
            }

            var preview = peersuRemotePreviewBeatmaps.Values.FirstOrDefault(p => p.Md5Hash == md5Hash);

            if (preview == null || Beatmap.Value != preview)
                return;

            // The clip's first sample corresponds to resumeOffsetMs into the original track only for
            // whole-file fallback transfers; pre-cut clips resume from 0. Either way playback seeks
            // into the clip's own timeline via the track's RestartPoint.
            preview.Metadata.PreviewTime = resumeOffsetMs;

            // Mirrored first load: instant swap from the virtual-silence fallback to the real clip —
            // no fade-in; only the loop restart ramps volume up.
            MusicController.PeersuNextFadeInOverrideMs = 0;

            // rebuild the audio source (virtual → clip)…
            MusicController.ReloadCurrentTrack();

            // …then set the restart point on the freshly loaded clip track. Setting it before the
            // reload would leave it on the track being replaced, so whole-file fallback clips would
            // play from the song start instead of the preview point.
            applyPeersuPreviewRestartPoint(preview, resumeOffsetMs);

            MusicController.Play(restart: true, requestedByUser: false);
            ensurePeersuPreviewLoopWatchdog();

            Logger.Log($"Peersu!: hot-swapped preview track for {md5Hash}; restarting playback from {resumeOffsetMs} ms.");
        }

        /// <summary>
        /// Client side: the relayed preview clip for <paramref name="md5Hash"/> grew by one more slice
        /// (sliding-window streaming). Swap in the extended track — the relay keys tracks by clip
        /// revision, so the reload resolves to a fresh track over the larger buffer — and carry the
        /// playback position over, so the window extension is seamless instead of a restart.
        /// </summary>
        private void onPeersuPreviewClipExtended(string md5Hash)
        {
            var requestPreview = peersuMapRequestAudioPreview;

            if (requestPreview != null
                && requestPreview.Md5Hash == md5Hash
                && MusicController.IsTemporaryTrack(requestPreview))
            {
                extendPeersuPreviewTrack(requestPreview, true, md5Hash);
                return;
            }

            var preview = peersuRemotePreviewBeatmaps.Values.FirstOrDefault(p => p.Md5Hash == md5Hash);

            if (preview == null || Beatmap.Value != preview)
                return;

            extendPeersuPreviewTrack(preview, false, md5Hash);
        }

        private void extendPeersuPreviewTrack(RemoteCoopWorkingBeatmap preview, bool temporary, string md5Hash)
        {
            if (peersuHandoffTask != null && peersuHandoffMd5Hash == md5Hash)
                return; // a handoff is already in flight; the poll re-resolves the latest revision each tick.

            cancelPeersuPreviewHandoff();

            var pending = peersuAssetRelay?.GetCachedClipTrack(md5Hash);

            if (pending == null || pending.IsDisposed)
            {
                extendPeersuPreviewTrackImmediate(preview, temporary, md5Hash);
                return;
            }

            peersuHandoffMd5Hash = md5Hash;
            peersuHandoffTrack = pending;
            peersuHandoffStartTick = Environment.TickCount64;
            peersuHandoffStallWarned = false;

            Logger.Log($"Peersu!: preview extension for {md5Hash} — preloading the extended revision before handing off.");

            // polling on the update thread: constructing the track already started its BASS prepare/decode,
            // so IsLoaded flips by itself once the buffer is ready to play from any position.
            peersuHandoffTask = Scheduler.AddDelayed(() => tryPeersuPreviewHandoff(preview, temporary, md5Hash), 100, true);
        }

        /// <summary>
        /// Poll tick for the seamless preview handoff: once the extended-revision track reports loaded, carry
        /// the exact playback position over and swap. MusicController's built-in crossfade (old clip fades out,
        /// new one in) is only audible as a smooth blend when both sides are ready — ramping a track that still
        /// has to decode from scratch is what produced the slice-boundary drops.
        /// </summary>
        private void tryPeersuPreviewHandoff(RemoteCoopWorkingBeatmap preview, bool temporary, string md5Hash)
        {
            if (peersuHandoffTask == null || peersuHandoffMd5Hash != md5Hash)
                return;

            // selection moved on or playback restarted elsewhere — drop this handoff.
            var activePreview = temporary ? peersuMapRequestAudioPreview : Beatmap.Value as RemoteCoopWorkingBeatmap;

            if (activePreview?.Md5Hash != md5Hash)
            {
                cancelPeersuPreviewHandoff();
                return;
            }

            var latest = peersuAssetRelay?.GetCachedClipTrack(md5Hash);

            if (latest == null || latest.IsDisposed)
            {
                // the clip cache lost the track mid-stream — fall back to the old immediate swap once.
                cancelPeersuPreviewHandoff();
                extendPeersuPreviewTrackImmediate(preview, temporary, md5Hash);
                return;
            }

            if (!ReferenceEquals(latest, peersuHandoffTrack))
            {
                // a newer revision arrived while waiting — switch the target without resetting the start timer
                // or returning early, otherwise a steady slice stream starves the handoff indefinitely.
                peersuHandoffTrack = latest;
            }

            if (!latest.IsLoaded)
            {
                // diagnostic: the playing clip is about to run out while the replacement still prepares —
                // this is the only remaining path that can still audibly stall, so log it for re-test evidence.
                var liveTrack = preview.TrackLoaded ? preview.Track : null;

                if (liveTrack != null && !peersuHandoffStallWarned && liveTrack.Length > 0 && liveTrack.Length - liveTrack.CurrentTime < 2000)
                {
                    peersuHandoffStallWarned = true;
                    Logger.Log($"Peersu!: preview preload for {md5Hash} still loading with {(liveTrack.Length - liveTrack.CurrentTime) / 1000:F1}s left on the playing clip.");
                }

                // the preload never reporting loaded must not strand playback at the end of the old clip: once the
                // live clip is (nearly) out of audio or the preload has taken too long, swap immediately instead.
                long waitedMs = Environment.TickCount64 - peersuHandoffStartTick;

                // A stopped track can mean either: (a) the buffer ran dry (we want to swap ASAP once the new
                // track is ready) or (b) the new track's BASS decode hasn't started yet (swapping now would
                // reload the same stale track and play silence). Guard the dry-buffer path with a minimum wait
                // so BASS has time to begin loading the extended revision before we fall back to an immediate swap.
                const long dry_buffer_min_wait_ms = 500;
                bool liveStopped = liveTrack != null && liveTrack.Length > 0 && !liveTrack.IsRunning
                                   && waitedMs >= dry_buffer_min_wait_ms;
                bool liveNearlyOut = liveTrack != null && liveTrack.Length > 0
                                                       && (liveTrack.Length - liveTrack.CurrentTime < peersu_handoff_fallback_remaining_ms || liveStopped);

                if (liveNearlyOut || waitedMs > peersu_handoff_fallback_timeout_ms)
                {
                    Logger.Log($"Peersu!: preview handoff for {md5Hash} fell back to an immediate swap after {waitedMs} ms "
                               + $"(preload loaded={latest.IsLoaded} length={latest.Length / 1000:F1}s; live clip at {(liveTrack?.CurrentTime ?? 0) / 1000:F1}s "
                               + $"of {(liveTrack?.Length ?? 0) / 1000:F1}s, running={liveTrack?.IsRunning}).");

                    cancelPeersuPreviewHandoff();
                    extendPeersuPreviewTrackImmediate(preview, temporary, md5Hash);
                }

                return;
            }

            // loaded: carry the exact position over, then swap — the reload resolves to this same cached
            // instance (the relay keys tracks by clip revision), already decoded and seeked.
            double carryPosition = preview.TrackLoaded ? preview.Track.CurrentTime : 0;

            // the buffer ran dry while this revision loaded: playback stopped at the old clip's end, so resume it.
            bool ranDry = preview.TrackLoaded && !preview.Track.IsRunning && preview.Track.Length > 0
                          && preview.Track.Length - carryPosition <= 1 && !MusicController.UserPauseRequested;
            bool wasPlaying = MusicController.IsPlaying || ranDry;

            MusicController.PeersuNextFadeInOverrideMs = 0;

            if (temporary)
                MusicController.ReloadTemporaryTrack(preview);
            else
                MusicController.ReloadCurrentTrack();

            var swapped = preview.TrackLoaded ? preview.Track : latest;
            swapped.Seek(carryPosition);

            if (wasPlaying || MusicController.IsPlaying)
                MusicController.Play(restart: false, requestedByUser: false);

            Logger.Log($"Peersu!: preview handoff for {md5Hash}: carried at {carryPosition / 1000:F1}s onto the loaded extended revision ({Environment.TickCount64 - peersuHandoffStartTick} ms to load; buffer now {swapped.Length / 1000:F1}s).");

            cancelPeersuPreviewHandoff();
        }

        private void cancelPeersuPreviewHandoff()
        {
            peersuHandoffTask?.Cancel();
            peersuHandoffTask = null;
            peersuHandoffTrack = null;
            peersuHandoffMd5Hash = null;

            // any track swap cancels the in-flight fade state: a reload installs a fresh DrawableTrack whose
            // volume is owned by MusicController's crossfade again, so the loop watchdog must re-detect the
            // final-500 ms window on the new instance instead of keeping stale fade-out bookkeeping.
            peersuLoopFadingOut = false;
        }

        /// <summary>
        /// Peersu!: starts the streamed-preview fade/loop watchdog if it isn't running yet. The watchdog owns
        /// the end-of-track cycle for remote co-op previews (song-select mirror and map-request preview):
        /// fade out over the clip's final 500 ms, wait 1 s of silence, then restart from the preview point
        /// with a 500 ms fade-in. Called from every entry point that starts streamed-preview playback; the
        /// first start fades in through MusicController (PeersuNextFadeInOverrideMs), loop restarts ramp here.
        /// </summary>
        private void ensurePeersuPreviewLoopWatchdog()
        {
            peersuPreviewLoopWatchdog ??= Scheduler.AddDelayed(peersuPreviewLoopWatchdogTick, 100, true);
        }

        /// <summary>
        /// Peersu! watchdog tick (update thread): drives the preview loop cycle on whatever streamed clip is
        /// currently playing. Completion is position-based so it also works when track control is disabled,
        /// and a user pause mid-clip never triggers it. The silent virtual fallback and owned-map request
        /// previews are skipped — only relayed clips participate.
        /// </summary>
        private void peersuPreviewLoopWatchdogTick()
        {
            // an owned-map request preview plays the full local track with vanilla BASS looping — no cycle.
            if (peersuMapRequestAudioBeatmap != null && peersuMapRequestAudioPreview == null
                && MusicController.IsTemporaryTrack(peersuMapRequestAudioBeatmap))
            {
                resetPeersuPreviewLoopState();
                return;
            }

            var activeRemote = peersuMapRequestAudioPreview != null && MusicController.IsTemporaryTrack(peersuMapRequestAudioPreview)
                ? peersuMapRequestAudioPreview
                : Beatmap.Value as RemoteCoopWorkingBeatmap;

            // no streamed clip for the active preview yet (virtual-fallback phase or selection moved on).
            if (activeRemote == null || !peersuAssetRelay.HasCachedClip(activeRemote.Md5Hash))
            {
                resetPeersuPreviewLoopState();
                return;
            }

            var track = MusicController.CurrentTrack;

            if (track == null || !track.TrackLoaded || track.Length <= 0)
                return;

            double remainingMs = track.Length - track.CurrentTime;

            // more slices are on their way: the end of the buffered clip is not the end of the song, so never
            // fade or loop here — the extension handoff carries playback on (and resumes it if the buffer ran dry).
            if (peersuAssetRelay.IsPreviewStreamPending(activeRemote.Md5Hash))
            {
                if (!track.IsRunning && remainingMs <= 1 && !peersuPreviewBufferDryLogged)
                {
                    peersuPreviewBufferDryLogged = true;
                    Logger.Log($"Peersu!: preview for {activeRemote.Md5Hash} ran out of buffered audio at {track.CurrentTime / 1000:F1}s — waiting for the next slice instead of looping.");
                }

                return;
            }

            peersuPreviewBufferDryLogged = false;

            // fade out over the clip's final 500 ms so the loop restart never clicks or cuts abruptly.
            if (!peersuLoopFadingOut && track.IsRunning && remainingMs <= peersu_preview_fade_ms)            {
                peersuLoopFadingOut = true;
                startPeersuPreviewVolumeRamp(track, 0, Math.Max(50, remainingMs));
                Logger.Log($"Peersu!: preview reached its final {peersu_preview_fade_ms} ms ({Math.Max(0, remainingMs) / 1000:F2}s left) — fading out before the loop pause.");
            }

            // completion: the unlooped clip stopped at its end. The guard window keeps a restart we just
            // issued from re-firing inside RestartAsync's brief stopped window (the track is running again
            // well before it elapses; streamed clips are never shorter than this).
            if (peersuLoopRestartWait == null && !track.IsRunning && remainingMs <= 1 && !MusicController.UserPauseRequested
                && Environment.TickCount64 - peersuLoopLastRestartTick > peersu_loop_pause_ms + peersu_preview_fade_ms)
            {
                string md5 = activeRemote.Md5Hash;

                Logger.Log($"Peersu!: preview for {md5} reached the end of its streamed clip — pausing {(peersu_loop_pause_ms / 1000):F0}s before looping back to the preview point.");

                peersuLoopRestartWait = Scheduler.AddDelayed(() =>
                {
                    peersuLoopRestartWait = null;

                    // selection moved on or a handoff swapped the clip while waiting — the new cycle takes over.
                    if (!ReferenceEquals(MusicController.CurrentTrack, track))
                        return;

                    if (MusicController.UserPauseRequested)
                    {
                        // user paused during the loop pause: park at the preview point at full volume instead
                        // of yanking playback back on — resuming then restarts the preview cleanly.
                        track.Seek(track.RestartPoint);
                        track.Volume.Value = 1;
                        peersuLoopFadingOut = false;
                        Logger.Log("Peersu!: preview loop held by user pause — rewound to the preview point without restarting.");
                        return;
                    }

                    MusicController.Play(restart: true, requestedByUser: false);
                    startPeersuPreviewVolumeRamp(track, 1, peersu_preview_fade_ms);
                    peersuLoopLastRestartTick = Environment.TickCount64;

                    Logger.Log($"Peersu!: preview for {md5} looped back to the preview point with a {peersu_preview_fade_ms / 1000:F1}s fade-in.");
                }, peersu_loop_pause_ms);
            }
        }

        /// <summary>
        /// Peersu!: linearly ramps the track's volume to <paramref name="target"/> over
        /// <paramref name="durationMs"/> — update-thread scheduler ticks writing the bindable directly (no
        /// framework transform, so it can never fight MusicController's own crossfades). Any previous ramp is
        /// cancelled first; every tick re-checks that the track is still the current one.
        /// </summary>
        private void startPeersuPreviewVolumeRamp(DrawableTrack track, double target, double durationMs)
        {
            cancelPeersuPreviewLoopRamp();

            double start = track.Volume.Value;
            long startedAt = Environment.TickCount64;

            peersuLoopVolumeRamp = Scheduler.AddDelayed(() =>
            {
                // a swap (selection change, handoff reload) orphans this ramp — drop it.
                if (!ReferenceEquals(MusicController.CurrentTrack, track))
                {
                    cancelPeersuPreviewLoopRamp();
                    return;
                }

                double progress = Math.Min(1, (double)(Environment.TickCount64 - startedAt) / durationMs);
                track.Volume.Value = start + (target - start) * progress;

                if (progress >= 1)
                    cancelPeersuPreviewLoopRamp();
            }, 16, true);
        }

        private void cancelPeersuPreviewLoopRamp()
        {
            peersuLoopVolumeRamp?.Cancel();
            peersuLoopVolumeRamp = null;
        }

        private void resetPeersuPreviewLoopState()
        {
            cancelPeersuPreviewLoopRamp();
            peersuLoopRestartWait?.Cancel();
            peersuLoopRestartWait = null;
            peersuLoopFadingOut = false;
        }

        /// <summary>
        /// Legacy immediate swap used only when the relay has no track to preload: reload first, then seek the
        /// carried position onto whatever instance the reload resolved. Audibly worse (the crossfade ramps an
        /// unloaded track), but it keeps playback alive if the handoff path cannot run.
        /// </summary>
        private void extendPeersuPreviewTrackImmediate(RemoteCoopWorkingBeatmap preview, bool temporary, string md5Hash)
        {
            double currentTime = preview.TrackLoaded ? preview.Track.CurrentTime : 0;
            bool ranDry = preview.TrackLoaded && !preview.Track.IsRunning && preview.Track.Length > 0
                          && preview.Track.Length - currentTime <= 1 && !MusicController.UserPauseRequested;
            bool wasPlaying = MusicController.IsPlaying || ranDry;

            MusicController.PeersuNextFadeInOverrideMs = 0;

            if (temporary)
                MusicController.ReloadTemporaryTrack(preview);
            else
                MusicController.ReloadCurrentTrack();

            if (!preview.TrackLoaded)
                return;

            var track = preview.Track;
            track.Seek(currentTime);

            if (wasPlaying)
                MusicController.Play(restart: false, requestedByUser: false);

            Logger.Log($"Peersu!: immediate-swapped preview clip for {md5Hash} to {track.Length / 1000:F1}s (no preload available); playback carried over at {currentTime / 1000:F1}s.");
        }

        /// <summary>
        /// Sets the restart point on the remote preview's currently loaded track (forcing the track length
        /// to materialise first, since freshly created tracks have not loaded yet), clamped so a clip shorter
        /// than the resume offset never seeks past its end.
        /// </summary>
        private void applyPeersuPreviewRestartPoint(RemoteCoopWorkingBeatmap preview, int resumeOffsetMs)
        {
            if (!preview.TrackLoaded)
                return;

            var track = preview.Track;

            // force the track length to materialise (see WorkingBeatmap.PrepareTrackForPreview).
            if (!track.IsLoaded)
                track.Seek(track.CurrentTime);

            track.RestartPoint = Math.Clamp(resumeOffsetMs, 0, Math.Max(0, track.Length - 100));
        }

        private BeatmapInfo createPeersuOnlineBeatmapInfo(CoopSongSelectState state)
        {
            var info = new BeatmapInfo
            {
                MD5Hash = state.BeatmapMD5Hash,
                OnlineID = state.BeatmapOnlineID,
                // Part 4: sync the ranked status so the client mirror can show the badge (-1 "unknown"
                // maps to None, matching the wire convention).
                StatusInt = state.RankedStatus == -1 ? (int)BeatmapOnlineStatus.None : state.RankedStatus,
                DifficultyName = state.DifficultyName,
                StarRating = state.DisplayedStarRating,
                BPM = state.BPM,
                Length = state.Length,
                BeatmapSet = new BeatmapSetInfo
                {
                    OnlineID = state.BeatmapSetOnlineID,
                },
                Metadata = new BeatmapMetadata
                {
                    Title = state.Title,
                    Artist = state.Artist,
                },
                Difficulty = new BeatmapDifficulty
                {
                    CircleSize = state.CircleSize,
                    ApproachRate = state.ApproachRate,
                    OverallDifficulty = state.OverallDifficulty,
                    DrainRate = state.DrainRate,
                },
            };

            if (!string.IsNullOrEmpty(state.Creator) && info.Metadata.Author != null)
                info.Metadata.Author.Username = state.Creator;

            // Stable audio identity per set: MusicController treats the same set as the same audio
            // (no preview restart when the host switches difficulty within a set), while a different
            // set still gets a fresh preview track.
            info.OnlineMD5Hash = $@"peersu-online-{state.BeatmapSetOnlineID}";

            return info;
        }

        private void updatePeersuOnlineBeatmapInfo(BeatmapInfo beatmapInfo, CoopSongSelectState state)
        {
            beatmapInfo.OnlineID = state.BeatmapOnlineID;
            beatmapInfo.DifficultyName = state.DifficultyName;
            // Remember the previous value — the in-place mutation below does not notify the difficulty
            // cache, so tracked star-rating bindables (header wedge, panel, mod-overlay attributes)
            // would otherwise keep showing the stale rating.
            var previousStarRating = beatmapInfo.StarRating;
            beatmapInfo.StarRating = state.DisplayedStarRating;
            beatmapInfo.BPM = state.BPM;
            beatmapInfo.Length = state.Length;
            // Part 4: keep the mirrored badge in sync across difficulty switches (-1 "unknown" → None).
            beatmapInfo.StatusInt = state.RankedStatus == -1 ? (int)BeatmapOnlineStatus.None : state.RankedStatus;

            if (beatmapInfo.Metadata != null)
            {
                beatmapInfo.Metadata.Title = state.Title;
                beatmapInfo.Metadata.Artist = state.Artist;

                if (!string.IsNullOrEmpty(state.Creator) && beatmapInfo.Metadata.Author != null)
                    beatmapInfo.Metadata.Author.Username = state.Creator;
            }

            if (beatmapInfo.Difficulty != null)
            {
                beatmapInfo.Difficulty.CircleSize = state.CircleSize;
                beatmapInfo.Difficulty.ApproachRate = state.ApproachRate;
                beatmapInfo.Difficulty.OverallDifficulty = state.OverallDifficulty;
                beatmapInfo.Difficulty.DrainRate = state.DrainRate;
            }

            // If the synced rating changed, invalidate the difficulty cache so every tracked
            // star-difficulty bindable re-reads the mirrored value — GetDifficultyAsync falls back
            // to BeatmapInfo.StarRating for remote maps with no local file. Invalidate() schedules
            // its bindable refresh on the update thread, so this is safe from any thread.
            if (Math.Abs(previousStarRating - beatmapInfo.StarRating) > 0.0001)
                difficultyCache?.Invalidate(beatmapInfo, beatmapInfo);
        }

        /// <summary>
        /// Refresh the locally-installed library manifest (beatmap set online IDs + hashes)
        /// so the peer knows which maps this client can play without downloading.
        /// </summary>
        private void updatePeersuInstalledManifest()
        {
            if (peersuSongSelectSync == null || BeatmapManager == null)
                return;

            try
            {
                peersuSongSelectSync.SetLocalLibrary(BeatmapManager.GetAllBeatmapSets()
                    .Where(s => s.OnlineID > 0)
                    .Select(s => new CoopInstalledMap
                    {
                        OnlineID = s.OnlineID,
                        Hash = s.Hash ?? string.Empty,
                    }));
            }
            catch (Exception ex)
            {
                // manifest refresh is best-effort; never let it break the game loop.
                Logger.Log($"Peersu! failed to refresh installed-map manifest. {ex}");
            }
        }

        #endregion

        private void updateLanguage() => CurrentLanguage.Value = LanguageExtensions.GetLanguageFor(frameworkLocale.Value, localisationParameters.Value);

        private void addFilesWarning()
        {
            const string filename = "IMPORTANT READ ME.txt";

            if (!Storage.Exists(filename))
            {
                using (var stream = Storage.CreateFileSafely(filename))
                using (var textWriter = new StreamWriter(stream))
                {
                    textWriter.WriteLine(@"This folder contains all your user files and configuration.");
                    textWriter.WriteLine(@"Please DO NOT make manual changes to this folder.");
                    textWriter.WriteLine();
                    textWriter.WriteLine(@"- If you want to back up your game files, please back up THE ENTIRETY OF THIS DIRECTORY.");
                    textWriter.WriteLine(@"- If you want to delete all of your game files, please delete THE ENTIRETY OF THIS DIRECTORY.");
                    textWriter.WriteLine();
                    textWriter.WriteLine(@"To be very clear, the ""files/"" directory inside this directory stores all the raw pieces of your beatmaps, skins, and replays.");
                    textWriter.WriteLine(@"Importantly, it is NOT the only directory you need a backup of to avoid losing data. If you copy only the ""files/"" directory, YOU WILL LOSE DATA.");
                    textWriter.WriteLine();
                    textWriter.WriteLine(@"For more information on how these files are organised,");
                    textWriter.WriteLine(@"see https://github.com/ppy/osu/wiki/User-file-storage");
                }
            }
        }

        private void onTrackChanged(WorkingBeatmap beatmap, TrackChangeDirection direction) => beatmapClock.ChangeSource(beatmap.Track);

        protected virtual void InitialiseFonts()
        {
            AddFont(Resources, @"Fonts/Torus/Torus-Regular");
            AddFont(Resources, @"Fonts/Torus/Torus-Light");
            AddFont(Resources, @"Fonts/Torus/Torus-SemiBold");
            AddFont(Resources, @"Fonts/Torus/Torus-Bold");

            AddFont(Resources, @"Fonts/Torus-Alternate/Torus-Alternate-Regular");
            AddFont(Resources, @"Fonts/Torus-Alternate/Torus-Alternate-Light");
            AddFont(Resources, @"Fonts/Torus-Alternate/Torus-Alternate-SemiBold");
            AddFont(Resources, @"Fonts/Torus-Alternate/Torus-Alternate-Bold");

            AddFont(Resources, @"Fonts/Inter/Inter-Regular");
            AddFont(Resources, @"Fonts/Inter/Inter-RegularItalic");
            AddFont(Resources, @"Fonts/Inter/Inter-Light");
            AddFont(Resources, @"Fonts/Inter/Inter-LightItalic");
            AddFont(Resources, @"Fonts/Inter/Inter-SemiBold");
            AddFont(Resources, @"Fonts/Inter/Inter-SemiBoldItalic");
            AddFont(Resources, @"Fonts/Inter/Inter-Bold");
            AddFont(Resources, @"Fonts/Inter/Inter-BoldItalic");

            AddFont(Resources, @"Fonts/Noto/Noto-Basic");
            AddFont(Resources, @"Fonts/Noto/Noto-Bopomofo");
            AddFont(Resources, @"Fonts/Noto/Noto-CJK-Basic");
            AddFont(Resources, @"Fonts/Noto/Noto-CJK-Compatibility");
            AddFont(Resources, @"Fonts/Noto/Noto-Hangul");
            AddFont(Resources, @"Fonts/Noto/Noto-Thai");

            AddFont(Resources, @"Fonts/Venera/Venera-Light");
            AddFont(Resources, @"Fonts/Venera/Venera-Bold");
            AddFont(Resources, @"Fonts/Venera/Venera-Black");

            Fonts.AddStore(new OsuIcon.OsuIconStore(Textures));

            var numericStore = new FontStore(Host.Renderer, new TimedExpiryGlyphStore(Resources, @"Fonts/Torus/Torus-Light-Numeric"), scaleAdjust: 600);
            Fonts.AddStore(numericStore);
        }

        protected override void Update()
        {
            long updateStart = Environment.TickCount64;
            base.Update();
            long updateDuration = Environment.TickCount64 - updateStart;

            // The Steam/P2P pump below runs on this same thread. Record unusually long game updates so
            // RTT spikes can be separated from network latency in the runtime/network logs.
            if (updateDuration >= 100 && peersuSession?.IsCoopSessionActive == true)
                Logger.Log($"Peersu!: game update took {updateDuration} ms before the Steam/P2P pump.", LoggingTarget.Network, level: LogLevel.Important);

            // Pump Steam callbacks on the framework update thread (safe to call every frame; no-op when idle).
            if (steamInitialised)
            {
                try
                {
                    SteamClient.RunCallbacks();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Steam callback pump failed, disabling peer-to-peer functionality. {ex}");
                    steamInitialised = false;
                }
            }

            // Drain pending relay packets on the same thread (Steam only delivers messages when
            // Receive() is called; without this no peer message ever arrives). No-op while no
            // co-op session is active.
            peersuSession?.PumpMessages();
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            var localeMappings = Enum.GetValues<Language>().Select(language =>
            {
#if DEBUG
                if (language == Language.debug)
                    return new LocaleMapping("debug", new DebugLocalisationStore());
#endif

                string cultureCode = language.ToCultureCode();

                try
                {
                    return new LocaleMapping(new ResourceManagerLocalisationStore(cultureCode));
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"Could not load localisations for language \"{cultureCode}\"");
                    return null;
                }
            }).Where(m => m != null);

            Localisation.AddLocaleMappings(localeMappings);
        }

        protected override IReadOnlyDependencyContainer CreateChildDependencies(IReadOnlyDependencyContainer parent) =>
            dependencies = new DependencyContainer(base.CreateChildDependencies(parent));

        public override void SetHost(GameHost host)
        {
            base.SetHost(host);

            // may be non-null for certain tests
            Storage ??= host.Storage;

            LocalConfig ??= UseDevelopmentServer
                ? new DevelopmentOsuConfigManager(Storage)
                : new OsuConfigManager(Storage);

            host.ExceptionThrown += onExceptionThrown;
        }

        #region Exit handling

        /// <summary>
        /// Use to programatically exit the game as if the user was triggering via alt-f4.
        /// By default, will keep persisting until an exit occurs (exit may be blocked multiple times).
        /// May be interrupted (see <see cref="OsuGame"/>'s override).
        /// </summary>
        public virtual void AttemptExit()
        {
            if (!OnExiting())
                Exit();
            else
                Scheduler.AddDelayed(AttemptExit, 2000);
        }

        /// <summary>
        /// An action that restarts the application after it has exited.
        /// </summary>
        [CanBeNull]
        public Action RestartOnExitAction { private get; set; }

        /// <summary>
        /// Signals that the application should not be restarted after it is exited.
        /// </summary>
        public void CancelRestartOnExit()
        {
            RestartOnExitAction = null;
        }

        /// <summary>
        /// If supported by the platform, the game will automatically restart after the next exit.
        /// </summary>
        /// <returns>Whether a restart operation was queued.</returns>
        public virtual bool RestartAppWhenExited() => false;

        #endregion

        /// <summary>
        /// Perform migration of user data to a specified path.
        /// </summary>
        /// <param name="path">The path to migrate to.</param>
        /// <returns>Whether migration succeeded to completion. If <c>false</c>, some files were left behind.</returns>
        /// <exception cref="TimeoutException"></exception>
        public bool MigrateUserData(string path)
        {
            Logger.Log($@"Migrating osu! data from ""{Storage.GetFullPath(string.Empty)}"" to ""{path}""...");

            IDisposable realmBlocker = null;

            try
            {
                ManualResetEventSlim readyToRun = new ManualResetEventSlim();

                bool success = false;

                Scheduler.Add(() =>
                {
                    try
                    {
                        realmBlocker = realm.BlockAllOperations("migration");
                        success = true;
                    }
                    catch (Exception ex)
                    {
                        Logger.Log($"Attempting to block all operations failed: {ex}", LoggingTarget.Database);
                    }

                    readyToRun.Set();
                }, false);

                if (!readyToRun.Wait(30000) || !success)
                    throw new TimeoutException("Attempting to block for migration took too long.");

                bool? cleanupSucceeded = (Storage as OsuStorage)?.Migrate(Host.GetStorage(path));

                Logger.Log(@"Migration complete!");
                return cleanupSucceeded != false;
            }
            finally
            {
                realmBlocker?.Dispose();
            }
        }

        protected virtual IBeatmapUpdater CreateBeatmapUpdater() => new BeatmapUpdater(BeatmapManager, difficultyCache, API, localMetadataCache);

        protected override UserInputManager CreateUserInputManager() => new OsuUserInputManager();

        protected virtual BatteryInfo CreateBatteryInfo() => null;

        protected virtual Container CreateScalingContainer() => new DrawSizePreservingFillContainer();

        /// <summary>
        /// Peersu!: the <see cref="GameHost"/> captured during <see cref="CreateStorage"/>, used to relocate
        /// the game's log files into the repository's <c>logs/</c> folder (see <see cref="PeersuLogsFolder"/>).
        /// </summary>
        protected GameHost peersuHost;

        protected override Storage CreateStorage(GameHost host, Storage defaultStorage)
        {
            // Peersu!: remember the host so OsuGame.SetupLogging can redirect log files into the
            // repository's logs/ folder. The framework points Logger.Storage at %AppData%\osu\logs
            // after this method returns, so the redirect has to happen in SetupLogging (later).
            peersuHost = host;

            // Peersu! live-autotest support: --osu-data-path redirects Realm/logs to an isolated
            // directory so multiple game instances can run side by side without storage conflicts.
            string dataPath = Environment.GetEnvironmentVariable("OSU_DATA_PATH");

            if (!string.IsNullOrEmpty(dataPath))
                return new OsuStorage(host, host.GetStorage(dataPath));

            // Share vanilla osu!lazer's storage (%AppData%\osu) so beatmaps, skins, settings and scores
            // are the same as the release build. The framework's default for development builds is
            // %AppData%\osu-development (an empty folder), which is why beatmaps/skins were missing.
            var vanillaStoragePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "osu");

            return new OsuStorage(host, host.GetStorage(vanillaStoragePath));
        }

        /// <summary>
        /// Creates an input settings subsection for an <see cref="InputHandler"/>.
        /// </summary>
        /// <remarks>Should be overriden per-platform to provide settings for platform-specific handlers.</remarks>
        public virtual SettingsSubsection CreateSettingsSubsectionFor(InputHandler handler)
        {
            // One would think that this could be moved to the `OsuGameDesktop` class, but doing so means that
            // OsuGameTestScenes will not show any input options (as they are based on OsuGame not OsuGameDesktop).
            //
            // This in turn makes it hard for ruleset creators to adjust input settings while testing their ruleset
            // within the test browser interface.
            if (RuntimeInfo.IsDesktop)
            {
                switch (handler)
                {
                    case ITabletHandler th:
                        return new TabletSettings(th);
                }
            }

            switch (handler)
            {
                case MouseHandler mh:
                    return new MouseSettings(mh);

                case JoystickHandler jh:
                    return new JoystickSettings(jh);

                case TouchHandler th:
                    return new TouchSettings(th);

                case PenHandler ph:
                    return new PenSettings(ph);

                case MidiHandler:
                    return new InputSubsection(handler);

                // return null for handlers that shouldn't have settings.
                default:
                    return null;
            }
        }

        private void onBeatmapChanged(ValueChangedEvent<WorkingBeatmap> beatmap)
        {
            if (IsLoaded && !ThreadSafety.IsUpdateThread)
                throw new InvalidOperationException("Global beatmap bindable must be changed from update thread.");

            Logger.Log($"Game-wide working beatmap updated to {beatmap.NewValue}");
        }

        private void onRulesetChanged(ValueChangedEvent<RulesetInfo> r)
        {
            if (IsLoaded && !ThreadSafety.IsUpdateThread)
                throw new InvalidOperationException("Global ruleset bindable must be changed from update thread.");

            Ruleset instance = null;

            if (r.NewValue?.Available == true)
            {
                try
                {
                    instance = r.NewValue.CreateInstance();
                }
                catch (Exception e)
                {
                    Rulesets.RulesetStore.LogRulesetFailure(r.NewValue, e);
                }
            }

            if (instance == null)
            {
                // reject the change if the ruleset is not available.
                revertRulesetChange();
                return;
            }

            var dict = new Dictionary<ModType, IReadOnlyList<Mod>>();

            try
            {
                foreach (ModType type in Enum.GetValues<ModType>())
                {
                    dict[type] = instance.GetModsFor(type)
                                         // Rulesets should never return null mods, but let's be defensive just in case.
                                         // ReSharper disable once ConditionIsAlwaysTrueOrFalse
                                         .Where(mod => mod != null)
                                         .ToList();
                }
            }
            catch (Exception e)
            {
                Rulesets.RulesetStore.LogRulesetFailure(r.NewValue, e);
                revertRulesetChange();
                return;
            }

            AvailableMods.Value = dict;

            if (SelectedMods.Disabled)
                return;

            var convertedMods = SelectedMods.Value.Select(mod =>
            {
                var newMod = instance.CreateModFromAcronym(mod.Acronym);
                newMod?.CopyCommonSettingsFrom(mod);
                return newMod;
            }).Where(newMod => newMod != null).ToList();

            if (!ModUtils.CheckValidForGameplay(convertedMods, out var invalid))
                invalid.ForEach(newMod => convertedMods.Remove(newMod));

            // last-resort guard: never let a locked/leased mods bindable take the pump down (GOALS.md
            // 2026-12-25 Part 2). On failure the previous mods stay in place.
            try
            {
                SelectedMods.Value = convertedMods;
            }
            catch (Exception ex)
            {
                Logger.Log($"Peersu! failed to convert the mods for the new ruleset — keeping the previous selection. {ex.Message}");
            }

            void revertRulesetChange() => Ruleset.Value = r.OldValue?.Available == true ? r.OldValue : RulesetStore.AvailableRulesets.First();
        }

        private int allowableExceptions;

        /// <summary>
        /// Allows a maximum of one unhandled exception, per second of execution.
        /// </summary>
        /// <returns>Whether to ignore the exception and continue running.</returns>
        private bool onExceptionThrown(Exception ex)
        {
            if (Interlocked.Decrement(ref allowableExceptions) < 0)
            {
                Logger.Log("Too many unhandled exceptions, crashing out.");
                RulesetStore?.TryDisableCustomRulesetsCausing(ex);
                return false;
            }

            Logger.Log($"Unhandled exception has been allowed with {allowableExceptions} more allowable exceptions.");
            // restore the stock of allowable exceptions after a short delay.
            Task.Delay(1000).ContinueWith(_ => Interlocked.Increment(ref allowableExceptions));

            return true;
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            RulesetStore?.Dispose();
            LocalConfig?.Dispose();

            beatmapUpdater?.Dispose();

            onlineAssetStore?.Dispose();

            realm?.Dispose();

            steamWatcher?.Cancel();

            peersuAssetRelay?.Dispose();
            peersuGameplaySync?.Dispose();
            peersuInputSync?.Dispose();
            peersuSongSelectSync?.Dispose();

            // Peersu!: stop the streamed-preview fade/loop watchdog and any in-flight ramp/pause delegate.
            peersuPreviewLoopWatchdog?.Cancel();
            peersuPreviewLoopWatchdog = null;
            resetPeersuPreviewLoopState();

            // GOALS.md Part 4: stop watching the DA mod and drop any pending sync broadcast.
            peersuDaPushHandle?.Cancel();
            peersuDaPushHandle = null;

            foreach (var unsubscribe in peersuDaUnsubscribers)
                unsubscribe();

            peersuDaUnsubscribers.Clear();
            peersuWatchedDa = null;

            if (peersuSession != null)
                peersuSession.ModSyncReceived -= onPeersuModSyncReceived;

            peersuSession?.Dispose();

            if (Host != null)
                Host.ExceptionThrown -= onExceptionThrown;

            RestartOnExitAction?.Invoke();

            if (steamInitialised)
            {
                try
                {
                    SteamClient.Shutdown();
                }
                catch (Exception ex)
                {
                    Logger.Log($"Steam shutdown failed during disposal. {ex}");
                }

                steamInitialised = false;
            }
        }

        ControlPointInfo IBeatSyncProvider.ControlPoints => Beatmap.Value.BeatmapLoaded ? Beatmap.Value.Beatmap.ControlPointInfo : null;
        IClock IBeatSyncProvider.Clock => beatmapClock;
        ChannelAmplitudes IHasAmplitudes.CurrentAmplitudes => Beatmap.Value.TrackLoaded ? Beatmap.Value.Track.CurrentAmplitudes : ChannelAmplitudes.Empty;
    }
}
