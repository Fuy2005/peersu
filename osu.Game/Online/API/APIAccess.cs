// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using JetBrains.Annotations;
using Newtonsoft.Json.Linq;
using osu.Framework.Bindables;
using osu.Framework.Development;
using osu.Framework.Extensions;
using osu.Framework.Extensions.ExceptionExtensions;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics.Containers;
using osu.Framework.Localisation;
using osu.Framework.Logging;
using osu.Game.Configuration;
using osu.Game.Localisation;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Online.Chat;
using osu.Game.Online.Notifications.WebSocket;
using osu.Game.Overlays.Notifications;

namespace osu.Game.Online.API
{
    public partial class APIAccess : CompositeComponent, IAPIProvider
    {
        private readonly OsuGameBase game;
        private readonly OsuConfigManager config;

        private readonly string versionHash;

        private readonly OAuth authentication;

        private readonly Queue<APIRequest> queue = new Queue<APIRequest>();

        public EndpointConfiguration Endpoints { get; }

        /// <summary>
        /// The API response version.
        /// See: https://osu.ppy.sh/docs/index.html#api-versions
        /// </summary>
        public int APIVersion { get; }

        public Exception LastLoginError { get; private set; }

        public string ScoreProcessingNoticeUrl { get; private set; } = string.Empty;

        public SessionVerificationMethod? SessionVerificationMethod { get; private set; }

        public string SecondFactorCode { get; private set; }

        public IBindable<APIUser> LocalUser => localUserState.User;

        public ILocalUserState LocalUserState => localUserState;
        private readonly LocalUserState localUserState;

        public INotificationsClient NotificationsClient { get; }

        public Language Language => game.CurrentLanguage.Value;

        /// <summary>
        /// Peersu: "logged in" now means a valid BYO OAuth token (client_credentials) is available
        /// or configured. Official password login has been removed.
        /// </summary>
        protected bool HasLogin => authentication.Token.Value != null || authentication.IsConfigured;

        private readonly CancellationTokenSource cancellationToken = new CancellationTokenSource();
        private readonly Logger log;

        [CanBeNull]
        public Action<Notification> PostNotification { get; set; }

        public APIAccess(OsuGameBase game, OsuConfigManager config, EndpointConfiguration endpoints, string versionHash)
        {
            this.game = game;
            this.config = config;
            this.versionHash = versionHash;

            if (game.IsDeployedBuild)
                APIVersion = game.AssemblyVersion.Major * 10000 + game.AssemblyVersion.Minor;
            else
            {
                var now = DateTimeOffset.Now;
                APIVersion = now.Year * 10000 + now.Month * 100 + now.Day;
            }

            Endpoints = endpoints;

            // Peersu: official osu! notification socket has been removed; nothing to receive.
            NotificationsClient = new DummyNotificationsClient();

            // Peersu: tokens are only obtained via user-configured BYO OAuth credentials
            // (user tokens via authorization_code, app-level tokens via client_credentials).
            // The secret is read from local config and is never logged.
            authentication = new OAuth(config.Get<string>(OsuSetting.PeersuOAuthClientId), config.Get<string>(OsuSetting.PeersuOAuthClientSecret), Endpoints.APIUrl);

            // Peersu: restore any token saved in a previous session (e.g. a user token carrying a
            // refresh token) before hooking the change handler, so that the signed-in osu! identity
            // survives restarts. Stored under PeersuToken — never the official Token key, which
            // belongs to the osu!lazer install sharing this game.ini.
            authentication.TokenString = config.Get<string>(OsuSetting.PeersuToken);

            log = Logger.GetLogger(LoggingTarget.Network);
            log.Add($@"API endpoint root: {Endpoints.APIUrl}");
            log.Add($@"API request version: {APIVersion}");

            authentication.Token.ValueChanged += onTokenChanged;

            AddInternal(localUserState = new LocalUserState(this, config));

            if (HasLogin)
            {
                // Early call to ensure the local user / "logged in" state is correct immediately.
                localUserState.SetPlaceholderLocalUser(PeersuPlaceholderName());

                // This is required so that Queue() requests during startup sequence don't fail due to "not logged in".
                state.Value = APIState.Connecting;
            }

            var thread = new Thread(run)
            {
                Name = "APIAccess",
                IsBackground = true
            };

            state.BindValueChanged(val =>
            {
                // assume that any change from a failing state means that the previously set outage message is no longer valid.
                if (val.NewValue != APIState.Failing)
                    userFacingOutageMessage.Value = null;
            });

            thread.Start();
        }



        private void onTokenChanged(ValueChangedEvent<OAuthToken> e) => config.SetValue(OsuSetting.PeersuToken, config.Get<bool>(OsuSetting.SavePassword) ? authentication.TokenString : string.Empty);

        /// <summary>
        /// Peersu: the display name used for the placeholder local user until a real osu! identity
        /// (fetched from osu! via the OAuth user token) is known.
        /// </summary>
        private string PeersuPlaceholderName()
        {
            var displayName = config.Get<string>(OsuSetting.PeersuDisplayName);
            if (!string.IsNullOrEmpty(displayName))
                return displayName;

            try
            {
                if (Steamworks.SteamClient.SteamId != 0 && !string.IsNullOrWhiteSpace(Steamworks.SteamClient.Name))
                    return Steamworks.SteamClient.Name;
            }
            catch
            {
            }

            return @"User";
        }

        /// <summary>
        /// Peersu: user-facing feedback from the optional osu! OAuth sign-in flow (shown in settings).
        /// </summary>
        public Bindable<string> OAuthLoginFeedback { get; } = new Bindable<string>();

        private CancellationTokenSource oAuthLoginCts;

        /// <summary>
        /// Peersu: starts the optional osu! OAuth sign-in flow. Opens the user's browser at the osu!
        /// authorize page; the authorization code is received by a local loopback listener and exchanged
        /// for a <em>user</em> token which identifies the osu! account used for score submission and
        /// personal-best display.
        /// </summary>
        public void BeginPeersuOAuthLogin()
        {
            // Settings can be edited after startup. Refresh the service's credentials at the moment the
            // user asks to sign in, rather than requiring a full client restart.
            bool credentialsChanged = authentication.ConfigureCredentials(
                config.Get<string>(OsuSetting.PeersuOAuthClientId),
                config.Get<string>(OsuSetting.PeersuOAuthClientSecret));

            if (credentialsChanged)
            {
                localUserState.ClearLocalUser();
                LastLoginError = null;
                this.state.Value = APIState.Connecting;
            }

            if (!authentication.IsConfigured)
            {
                OAuthLoginFeedback.Value = @"Configure your osu! OAuth application credentials in settings before signing in.";
                return;
            }

            // Every click (re)starts the flow: cancel any in-flight attempt so an abandoned sign-in
            // (e.g. the user closed the browser tab) can never leave the button dead. The stale attempt's
            // callback listener is released via its cancellation token.
            oAuthLoginCts?.Cancel();

            var cts = new CancellationTokenSource();
            oAuthLoginCts = cts;

            string state = Guid.NewGuid().ToString(@"N");
            OAuthLoginFeedback.Value = @"Waiting for you to sign in on the osu! website…";
            log.Add(@"Peersu!: starting osu! OAuth sign-in.");

            PeersuOAuthCallback.Listen(state, cts.Token,
                code => Schedule(() => CompletePeersuOAuthLogin(code)),
                error => Schedule(() =>
                {
                    if (cts.IsCancellationRequested)
                        return; // superseded by a newer attempt — don't clobber its feedback

                    oAuthLoginCts = null;
                    OAuthLoginFeedback.Value = error;
                }));

            try
            {
                string url = authentication.BuildAuthorizeUrl(PeersuOAuthCallback.RedirectUri, state);
                log.Add($@"Peersu!: opening osu! sign-in page: {url}");
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                oAuthLoginCts = null;
                OAuthLoginFeedback.Value = $@"Could not open the osu! sign-in page: {ex.Message}";
                log.Add($@"Peersu!: could not open the osu! sign-in page. {ex.Message}");
            }
        }

        private void CompletePeersuOAuthLogin(string code)
        {
            try
            {
                var token = authentication.ExchangeAuthorizationCode(code, PeersuOAuthCallback.RedirectUri);
                authentication.Token.Value = token;
                oAuthLoginCts = null;
                OAuthLoginFeedback.Value = @"Signed in — fetching your osu! profile…";
                log.Add(@"Peersu!: osu! OAuth sign-in succeeded; fetching profile.");

                // kick the connection flow; attemptConnect() will fetch /me with the new user token.
                state.Value = APIState.Connecting;
            }
            catch (Exception ex)
            {
                oAuthLoginCts = null;
                OAuthLoginFeedback.Value = $@"Sign-in failed: {ex.Message}";
                log.Add($@"Peersu!: osu! OAuth token exchange failed. {ex.Message}");
            }
        }

        void IAPIProvider.Schedule(Action action) => base.Schedule(action);

        public string AccessToken => authentication.RequestAccessToken();

        public Guid SessionIdentifier { get; } = Guid.NewGuid();

        /// <summary>
        /// Number of consecutive requests which failed due to network issues.
        /// </summary>
        private int failureCount;

        private readonly Stopwatch livenessStopwatch = new Stopwatch();

        /// <summary>
        /// The main API thread loop, which will continue to run until the game is shut down.
        /// </summary>
        private void run()
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (state.Value == APIState.Failing)
                {
                    log.Add($@"{nameof(APIAccess)} is in a failing state, waiting a bit before we try again...");
                    Thread.Sleep(5000);

                    // if the liveness probe actively returns a failure state, there's no need to be retrying anything
                    if (!probeLiveness(out _))
                        continue;

                    // In any other circumstance, let's attempt the full reconnection flow.
                }

                // Ensure that we have valid credentials.
                // If not, setting the offline state will allow the game to prompt the user to provide new credentials.
                if (!HasLogin)
                {
                    state.Value = APIState.Offline;

                    // Peersu: still serve public (unauthenticated) requests such as leaderboards
                    // and search while offline; authenticated writes will fail with 401.
                    processQueuedRequests();

                    Thread.Sleep(50);
                    continue;
                }

                Debug.Assert(HasLogin);

                // Ensure that we are in an online state. If not, attempt to connect.
                if (state.Value != APIState.Online)
                {
                    attemptConnect();

                    if (state.Value != APIState.Online)
                    {
                        Thread.Sleep(50);
                        continue;
                    }
                }

                // hard bail if we can't get a valid access token.
                if (authentication.RequestAccessToken() == null)
                {
                    Logout();
                    continue;
                }

                if (livenessStopwatch.Elapsed.TotalMinutes >= 1)
                {
                    bool alive = probeLiveness(out string reason);

                    if (!alive)
                    {
                        triggerOutage(reason);
                        livenessStopwatch.Stop();
                        continue;
                    }

                    livenessStopwatch.Restart();
                }

                processQueuedRequests();
                Thread.Sleep(50);
            }
        }

        /// <summary>
        /// Query the liveness probe to check whether to transition to / remain in <see cref="APIState.Failing"/> state.
        /// </summary>
        /// <returns>
        /// <see langword="true"/> if the liveness probe is disabled, returns that online functions are available, returns an unknown response, or cannot be reached.
        /// <see langword="false"/> if the liveness probe explicitly returns that online functions are not available. A user-facing message may be returned via <paramref name="reason"/>.
        /// </returns>
        private bool probeLiveness([CanBeNull] out string reason)
        {
            if (Endpoints.LivenessProbeUrl == null)
            {
                reason = null;
                return true;
            }

            var req = new OsuJsonWebRequest<LivenessProbeResponse>(Endpoints.LivenessProbeUrl);

            try
            {
                req.Perform();
            }
            catch (Exception ex)
            {
                Logger.Log($"Liveness probe failed: {ex}", LoggingTarget.Network);
                reason = null;
                return true;
            }

            if (req.Aborted || req.ResponseObject == null)
            {
                reason = null;
                return true;
            }

            reason = req.ResponseObject.Reason;
            return req.ResponseObject.Status != LivenessProbeResponse.LivenessStatus.Down;
        }

        private void triggerOutage(string reason)
        {
            state.Value = APIState.Failing;
            LocalisableString userFacingMessage = reason ?? NotificationsStrings.ServerOutageExplanation;

            userFacingOutageMessage.Value = userFacingMessage;

            Schedule(() =>
            {
                if (PostNotification != null)
                    PostNotification?.Invoke(new OutageNotification(userFacingMessage));
                else
                    log.Add(userFacingMessage.ToString(), LogLevel.Important);
            });
        }

        /// <summary>
        /// Dequeue from the queue and run each request synchronously until the queue is empty.
        /// </summary>
        private void processQueuedRequests()
        {
            while (true)
            {
                APIRequest req;

                lock (queue)
                {
                    if (queue.Count == 0) return;

                    req = queue.Dequeue();
                }

                handleRequest(req);
            }
        }

        /// <summary>
        /// From a non-connected state, perform a full connection flow, obtaining OAuth tokens and populating the local user and friends.
        /// </summary>
        /// <remarks>
        /// This method takes control of <see cref="state"/> and transitions from <see cref="APIState.Connecting"/> to either
        /// - <see cref="APIState.RequiresSecondFactorAuth"/> (pending 2fa)
        /// - <see cref="APIState.Online"/>  (successful connection)
        /// - <see cref="APIState.Failing"/> (failed connection but retrying)
        /// - <see cref="APIState.Offline"/> (failed and can't retry, clear credentials and require user interaction)
        /// </remarks>
        /// <returns>Whether the connection attempt was successful.</returns>
        private void attemptConnect()
        {
            if (LocalUser.IsDefault)
                Scheduler.Add(localUserState.SetPlaceholderLocalUser, PeersuPlaceholderName(), false);

            // only check the liveness probe when actually connecting, and not when waiting for the second factor.
            // `attemptConnect()` runs on a tight 50ms loop while waiting for the second factor,
            // so probing during that time would result in a lot of traffic hitting the probe.
            if (state.Value != APIState.RequiresSecondFactorAuth && !probeLiveness(out string reason))
            {
                triggerOutage(reason);
                return;
            }

            if (authentication.IsConfigured)
            {
                // Peersu BYO mode: ensure a valid token is available. A user token (obtained via the
                // OAuth sign-in flow) is refreshed through its refresh token; otherwise an app-level
                // token is requested via client_credentials (no osu! account identified).
                if (!authentication.HasValidAccessToken)
                {
                    state.Value = APIState.Connecting;
                    LastLoginError = null;

                    try
                    {
                        authentication.RefreshOrAcquireToken();
                    }
                    catch (Exception e)
                    {
                        LastLoginError = e;
                        log.Add($@"OAuth token request failed: {LastLoginError.Message}");
                        state.Value = APIState.Failing;
                        return;
                    }
                }

                if (authentication.HasValidAccessToken)
                {
                    if (authentication.HasUserToken && !(LocalUser.Value is APIMe))
                    {
                        // We hold a user token but haven't loaded the osu! identity yet. Fetch /me so
                        // that score submission and personal-best display use the signed-in account.
                        state.Value = APIState.Connecting;
                        LastLoginError = null;

                        var meReq = new GetMeRequest();

                        meReq.Success += me =>
                        {
                            Debug.Assert(ThreadSafety.IsUpdateThread);

                            localUserState.SetLocalUser(me);
                            state.Value = APIState.Online;
                            livenessStopwatch.Restart();
                            failureCount = 0;
                        };

                        meReq.Failure += ex =>
                        {
                            Debug.Assert(ThreadSafety.IsUpdateThread);

                            if (ex is APIException apiException && apiException.StatusCode < HttpStatusCode.InternalServerError)
                            {
                                // The osu! token was rejected (revoked/expired). Drop it and retry from
                                // scratch; the next attempt falls back to an app-level token if needed.
                                log.Add($@"osu! user token rejected while fetching /me: {ex.Message}");
                                authentication.Token.Value = null;
                                LastLoginError = ex;
                                state.Value = APIState.Failing;
                            }
                            else if (ex is not WebRequestFlushedException)
                            {
                                LastLoginError = ex;
                                state.Value = APIState.Failing;
                            }
                        };

                        if (!handleRequest(meReq))
                        {
                            state.Value = APIState.Failing;
                            return;
                        }

                        // The Success/Failure events fire on the update thread; wait for one of them to
                        // move us out of Connecting before returning, so we don't queue duplicate /me
                        // requests while the first is still in flight.
                        while (state.Value == APIState.Connecting && !cancellationToken.IsCancellationRequested)
                            Thread.Sleep(50);

                        return;
                    }

                    if (LocalUser.IsDefault)
                        Scheduler.Add(localUserState.SetPlaceholderLocalUser, PeersuPlaceholderName(), false);

                    state.Value = APIState.Online;
                    livenessStopwatch.Restart();
                    failureCount = 0;
                }

                return;
            }

            switch (state.Value)
            {
                case APIState.RequiresSecondFactorAuth:
                {
                    if (string.IsNullOrEmpty(SecondFactorCode))
                        return;

                    state.Value = APIState.Connecting;
                    LastLoginError = null;

                    var verificationRequest = new VerifySessionRequest(SecondFactorCode);

                    verificationRequest.Success += () => state.Value = APIState.Online;
                    verificationRequest.Failure += ex =>
                    {
                        state.Value = APIState.RequiresSecondFactorAuth;

                        if (verificationRequest.RequiredVerificationMethod != null)
                        {
                            SessionVerificationMethod = verificationRequest.RequiredVerificationMethod;
                            LastLoginError = new APIException($"Must use {SessionVerificationMethod.GetDescription().ToLowerInvariant()} to complete verification.", ex);
                        }
                        else
                        {
                            LastLoginError = ex;
                        }

                        SecondFactorCode = null;
                    };

                    if (!handleRequest(verificationRequest))
                    {
                        state.Value = APIState.Failing;
                        return;
                    }

                    if (state.Value != APIState.Online)
                        return;

                    break;
                }

                default:
                {
                    var userReq = new GetMeRequest();

                    userReq.Failure += ex =>
                    {
                        if (ex is APIException apiException && apiException.StatusCode < HttpStatusCode.InternalServerError)
                        {
                            LastLoginError = ex;
                            log.Add($@"Login failed for username {LocalUser.Value.Username} on user retrieval ({LastLoginError.Message})!");
                            Logout();
                        }
                        else if (ex is WebException webException && webException.Message == @"Unauthorized")
                        {
                            log.Add(@"Login no longer valid");
                            Logout();
                        }
                        else if (ex is not WebRequestFlushedException)
                        {
                            state.Value = APIState.Failing;
                        }
                    };

                    userReq.Success += me =>
                    {
                        Debug.Assert(ThreadSafety.IsUpdateThread);

                        localUserState.SetLocalUser(me);
                        ScoreProcessingNoticeUrl = me.ScoreProcessingNoticeUrl;
                        SessionVerificationMethod = me.SessionVerificationMethod;
                        state.Value = SessionVerificationMethod == null ? APIState.Online : APIState.RequiresSecondFactorAuth;
                        livenessStopwatch.Restart();
                        failureCount = 0;
                    };

                    if (!handleRequest(userReq))
                    {
                        state.Value = APIState.Failing;
                        return;
                    }

                    break;
                }
            }

            // The Success callback event is fired on the main thread, so we should wait for that to run before proceeding.
            // Without this, we will end up circulating this Connecting loop multiple times and queueing up many web requests
            // before actually going online.
            while (State.Value == APIState.Connecting && !cancellationToken.IsCancellationRequested)
                Thread.Sleep(500);
        }

        public void Perform(APIRequest request)
        {
            try
            {
                request.AttachAPI(this);
                request.Perform();
            }
            catch (Exception e)
            {
                // todo: fix exception handling
                request.Fail(e);
            }
        }

        public Task PerformAsync(APIRequest request) =>
            Task.Factory.StartNew(() => Perform(request), TaskCreationOptions.LongRunning);

        public void Login(string username, string password)
        {
            // Peersu: official osu! password login has been removed.
            // Credentials are configured in Settings (BYO client_credentials) instead.
            log.Add(@"osu! password login is unavailable in Peersu; configure BYO OAuth credentials in Settings.");
        }

        public void AuthenticateSecondFactor(string code)
        {
            Debug.Assert(State.Value == APIState.RequiresSecondFactorAuth);

            SecondFactorCode = code;
        }

        public IHubClientConnector GetHubConnector(string clientName, string endpoint) =>
            new HubClientConnector(clientName, endpoint, this, versionHash);

        public IChatClient GetChatClient() => new WebSocketChatClient(this);

        public RegistrationRequest.RegistrationRequestErrors CreateAccount(string email, string username, string password)
        {
            Debug.Assert(State.Value == APIState.Offline);

            var req = new RegistrationRequest
            {
                Url = $@"{Endpoints.APIUrl}/users",
                Method = HttpMethod.Post,
                Username = username,
                Email = email,
                Password = password
            };

            try
            {
                req.Perform();
            }
            catch (Exception e)
            {
                try
                {
                    return JObject.Parse(req.GetResponseString().AsNonNull()).SelectToken(@"form_error", true).AsNonNull().ToObject<RegistrationRequest.RegistrationRequestErrors>();
                }
                catch
                {
                    try
                    {
                        // attempt to parse a non-form error message
                        var response = JObject.Parse(req.GetResponseString().AsNonNull());

                        string redirect = (string)response.SelectToken(@"url", false);
                        string message = (string)response.SelectToken(@"error", false);

                        if (!string.IsNullOrEmpty(redirect) || !string.IsNullOrEmpty(message))
                        {
                            return new RegistrationRequest.RegistrationRequestErrors
                            {
                                Redirect = redirect,
                                Message = message,
                            };
                        }

                        // if we couldn't deserialize the error message let's throw the original exception outwards.
                        e.Rethrow();
                    }
                    catch
                    {
                        // if we couldn't deserialize the error message let's throw the original exception outwards.
                        e.Rethrow();
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Handle a single API request.
        /// Ensures all exceptions are caught and dealt with correctly.
        /// </summary>
        /// <param name="req">The request.</param>
        /// <returns>true if the request succeeded.</returns>
        private bool handleRequest(APIRequest req)
        {
            try
            {
                req.AttachAPI(this);
                req.Perform();

                if (req.CompletionState != APIRequestCompletionState.Completed)
                    return false;

                // Reset failure count if this request succeeded.
                failureCount = 0;
                return true;
            }
            catch (HttpRequestException re)
            {
                log.Add($"{nameof(HttpRequestException)} while performing request {req}: {re.Message}");
                handleFailure();
                return false;
            }
            catch (SocketException se)
            {
                log.Add($"{nameof(SocketException)} while performing request {req}: {se.Message}");
                handleFailure();
                return false;
            }
            catch (WebException we)
            {
                log.Add($"{nameof(WebException)} while performing request {req}: {we.Message}");
                handleWebException(we);
                return false;
            }
            catch (WebRequestFlushedException wrf)
            {
                log.Add(wrf.Message);
                return false;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Error occurred while handling an API request.");
                return false;
            }
        }

        private readonly Bindable<APIState> state = new Bindable<APIState>();

        /// <summary>
        /// The current connectivity state of the API.
        /// </summary>
        public IBindable<APIState> State => state;

        public IBindable<LocalisableString?> UserFacingOutageMessage => userFacingOutageMessage;

        private readonly Bindable<LocalisableString?> userFacingOutageMessage = new Bindable<LocalisableString?>(string.Empty);

        private void handleWebException(WebException we)
        {
            HttpStatusCode statusCode = (we.Response as HttpWebResponse)?.StatusCode
                                        ?? (we.Status == WebExceptionStatus.UnknownError ? HttpStatusCode.NotAcceptable : HttpStatusCode.RequestTimeout);

            // special cases for un-typed but useful message responses.
            switch (we.Message)
            {
                case "Unauthorized":
                case "Forbidden":
                    statusCode = HttpStatusCode.Unauthorized;
                    break;
            }

            switch (statusCode)
            {
                case HttpStatusCode.Unauthorized:
                    Logout();
                    break;

                case HttpStatusCode.RequestTimeout:
                    handleFailure();
                    break;
            }
        }

        private void handleFailure()
        {
            failureCount++;
            log.Add($@"API failure count is now {failureCount}");

            if (failureCount >= 3)
            {
                state.Value = APIState.Failing;
                flushQueue();
            }
        }

        /// <summary>
        /// Whether a user-authorized osu! account is connected. An app-level client-credentials token
        /// keeps public endpoints available but does not count as a signed-in user.
        /// </summary>
        public bool IsLoggedIn => State.Value != APIState.Offline && authentication.HasUserToken && LocalUser.Value is APIMe;

        public void Queue(APIRequest request)
        {
            lock (queue)
            {
                request.AttachAPI(this);

                if (state.Value == APIState.Offline && request.RequiresAuthentication)
                {
                    request.Fail(new WebException(@"User not logged in"));
                    return;
                }

                queue.Enqueue(request);
            }
        }

        private void flushQueue(bool failOldRequests = true)
        {
            lock (queue)
            {
                var oldQueueRequests = queue.ToArray();

                queue.Clear();

                if (failOldRequests)
                {
                    foreach (var req in oldQueueRequests)
                        req.Fail(new WebRequestFlushedException(state.Value));
                }
            }
        }

        public void Logout()
        {
            SecondFactorCode = null;
            authentication.Clear();

            localUserState.ClearLocalUser();

            state.Value = APIState.Offline;
            flushQueue();
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            flushQueue();
            cancellationToken.Cancel();
        }

        internal class WebRequestFlushedException : Exception
        {
            public WebRequestFlushedException(APIState state)
                : base($@"Request failed from flush operation (state {state})")
            {
            }
        }
    }

    internal class GuestUser : APIUser
    {
        public GuestUser()
        {
            Username = @"Guest";
            Id = SYSTEM_USER_ID;
        }
    }

    public enum APIState
    {
        /// <summary>
        /// We cannot login (not enough credentials).
        /// </summary>
        Offline,

        /// <summary>
        /// We are having connectivity issues.
        /// </summary>
        Failing,

        /// <summary>
        /// Waiting on second factor authentication.
        /// </summary>
        RequiresSecondFactorAuth,

        /// <summary>
        /// We are in the process of (re-)connecting.
        /// </summary>
        Connecting,

        /// <summary>
        /// We are online.
        /// </summary>
        Online
    }
}
