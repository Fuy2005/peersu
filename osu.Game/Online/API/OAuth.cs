// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using Newtonsoft.Json;
using osu.Framework.Bindables;

namespace osu.Game.Online.API
{
    /// <summary>
    /// Handles osu! OAuth token acquisition for Peersu.
    /// </summary>
    /// <remarks>
    /// Official osu! password login has been removed from this fork. Tokens are only ever obtained
    /// through the user-configured BYO application credentials, via one of two grants:
    /// <list type="bullet">
    /// <item><description><c>client_credentials</c> (public scope) — an app-level token which does
    /// not identify any user. Used for public endpoints (leaderboards, beatmap lookup).</description></item>
    /// <item><description><c>authorization_code</c> — a <em>user</em> token obtained after the user signs
    /// in through the browser. It identifies the user (username, avatar) and carries a refresh token.
    /// Used for score submission and personal-best display.</description></item>
    /// </list>
    /// If no credentials are configured, no token is requested and the client runs in clean offline mode.
    /// The client secret is stored locally only and is never logged.
    /// </remarks>
    public class OAuth
    {

        private string clientId;
        private string clientSecret;
        private readonly string endpoint;

        public readonly Bindable<OAuthToken> Token = new Bindable<OAuthToken>();

        public string TokenString
        {
            get => Token.Value?.ToString();
            set => Token.Value = string.IsNullOrEmpty(value) ? null : OAuthToken.Parse(value);
        }

        /// <summary>
        /// Whether BYO OAuth credentials have been configured by the user.
        /// </summary>
        public bool IsConfigured => !string.IsNullOrEmpty(clientId) && !string.IsNullOrEmpty(clientSecret);

        /// <summary>
        /// Whether the current token identifies an osu! user (obtained via the authorization_code grant).
        /// App-level <c>client_credentials</c> tokens never carry a refresh token and never identify a user.
        /// </summary>
        public bool HasUserToken => !string.IsNullOrEmpty(Token.Value?.RefreshToken);

        internal OAuth(string clientId, string clientSecret, string endpoint)
        {
            this.clientId = clientId ?? string.Empty;
            this.clientSecret = clientSecret ?? string.Empty;
            this.endpoint = endpoint;
        }

        /// <summary>
        /// Updates locally configured OAuth application credentials without requiring a restart.
        /// A token issued for different credentials must not be reused.
        /// </summary>
        internal bool ConfigureCredentials(string clientId, string clientSecret)
        {
            clientId ??= string.Empty;
            clientSecret ??= string.Empty;

            lock (access_token_retrieval_lock)
            {
                if (this.clientId == clientId && this.clientSecret == clientSecret)
                    return false;

                this.clientId = clientId;
                this.clientSecret = clientSecret;
                Token.Value = null;
                return true;
            }
        }

        /// <summary>
        /// Scopes requested for the authorization-code grant. They are passed dynamically on the authorize
        /// URL (they are NOT configured on the BYO app registration form), form-encoded so osu! receives
        /// <c>scope=identify+public+friends.read</c> (space-delimited per RFC 6749, joined with <c>+</c>).
        /// <c>public</c> covers public read endpoints (beatmap leaderboards/scores); <c>identify</c> and
        /// <c>friends.read</c> cover user and friend data.
        /// </summary>
        private const string AuthorizationScopes = @"identify public friends.read";

        /// <summary>
        /// Constructs the osu! OAuth authorize URL which the user visits to sign in with their osu! account.
        /// </summary>
        /// <param name="redirectUri">Must exactly match the Callback URL registered on the BYO application.</param>
        /// <param name="state">A random value echoed back on the callback; must be validated on receipt.</param>
        internal string BuildAuthorizeUrl(string redirectUri, string state) =>
            $@"{endpoint}/oauth/authorize?client_id={Uri.EscapeDataString(clientId)}&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code&scope={Uri.EscapeDataString(AuthorizationScopes).Replace("%20", "+")}&state={Uri.EscapeDataString(state)}";

        /// <summary>
        /// Exchanges an authorization code (received through the loopback callback after the user signs in)
        /// for a user access token. The returned token identifies the user and carries a refresh token.
        /// </summary>
        internal OAuthToken ExchangeAuthorizationCode(string code, string redirectUri)
        {
            lock (access_token_retrieval_lock)
            {
                if (!IsConfigured) throw new InvalidOperationException(@"No OAuth credentials configured.");

                var request = new AccessTokenRequest
                {
                    Url = $@"{endpoint}/oauth/token",
                    Method = HttpMethod.Post,
                    ClientId = clientId,
                    ClientSecret = clientSecret,
                    GrantType = @"authorization_code",
                    Code = code,
                    RedirectUri = redirectUri,
                };

                using (request)
                {
                    try
                    {
                        request.Perform();
                    }
                    catch (Exception ex)
                    {
                        throw ToAPIException(ex, request);
                    }

                    var token = request.ResponseObject;

                    if (token == null || string.IsNullOrEmpty(token.AccessToken))
                        throw new InvalidOperationException(@"osu! OAuth returned no access token.");

                    return token;
                }
            }
        }

        /// <summary>
        /// Requests an app-level access token using the <c>client_credentials</c> grant (public scope).
        /// This token does NOT identify any user — see <see cref="ExchangeAuthorizationCode"/> for user tokens.
        /// </summary>
        internal void AuthenticateWithClientCredentials()
        {
            if (!IsConfigured) throw new InvalidOperationException(@"No OAuth credentials configured.");

            var request = new AccessTokenRequest
            {
                Url = $@"{endpoint}/oauth/token",
                Method = HttpMethod.Post,
                ClientId = clientId,
                ClientSecret = clientSecret,
                GrantType = @"client_credentials",
            };

            using (request)
            {
                try
                {
                    request.Perform();
                }
                catch (Exception ex)
                {
                    Token.Value = null;
                    throw ToAPIException(ex, request);
                }

                Token.Value = request.ResponseObject;
            }
        }

        private static readonly Lock access_token_retrieval_lock = new Lock();

        /// <summary>
        /// Ensures a valid access token is available, obtaining a fresh one if needed. User tokens
        /// (authorization_code grant) are refreshed through their refresh token; app-level tokens
        /// (client_credentials grant) are re-requested.
        /// </summary>
        internal void RefreshOrAcquireToken()
        {
            lock (access_token_retrieval_lock)
            {
                if (accessTokenValid) return;

                string refreshToken = Token.Value?.RefreshToken;

                if (!string.IsNullOrEmpty(refreshToken))
                {
                    try
                    {
                        RefreshUserToken(refreshToken);
                        return;
                    }
                    catch (Exception ex)
                    {
                        // Only a definitive server rejection (4xx) means "this refresh token is dead".
                        // Network failures are transient — surface them instead of discarding the token.
                        if (!(ex is APIException apiEx) || apiEx.StatusCode >= HttpStatusCode.InternalServerError)
                            throw;

                        // The refresh token was rejected (revoked, expired, or issued to a different client).
                        // Discard it and fall back to a fresh app-level token if credentials are configured.
                        Token.Value = null;
                    }
                }

                if (IsConfigured)
                    AuthenticateWithClientCredentials();
            }
        }

        /// <summary>
        /// Refreshes a user token through its refresh token. The osu! API rotates refresh tokens, so the
        /// response contains a new one which replaces the old through <see cref="Token"/>.
        /// </summary>
        private void RefreshUserToken(string refreshToken)
        {
            var request = new AccessTokenRequest
            {
                Url = $@"{endpoint}/oauth/token",
                Method = HttpMethod.Post,
                ClientId = clientId,
                ClientSecret = clientSecret,
                GrantType = @"refresh_token",
                RefreshToken = refreshToken,
            };

            using (request)
            {
                try
                {
                    request.Perform();
                }
                catch (Exception ex)
                {
                    throw ToAPIException(ex, request);
                }

                var token = request.ResponseObject;

                if (token == null || string.IsNullOrEmpty(token.AccessToken))
                    throw new InvalidOperationException(@"osu! OAuth returned no access token on refresh.");

                Token.Value = token;
            }
        }

        /// <summary>
        /// Converts a token request failure into a user-facing exception when osu! returned a structured error.
        /// </summary>
        private static Exception ToAPIException(Exception ex, AccessTokenRequest request)
        {
            try
            {
                var error = JsonConvert.DeserializeObject<OAuthError>(request.GetResponseString() ?? string.Empty);
                if (error != null)
                    return new APIException(error.UserDisplayableError, ex, request.ResponseStatusCode);
            }
            catch
            {
            }

            return ex;
        }

        /// <summary>
        /// Should be run before any API request to make sure we have a valid access token.
        /// </summary>
        /// <returns>Whether a valid token is available.</returns>
        internal bool HasValidAccessToken => RequestAccessToken() != null;

        internal string RequestAccessToken()
        {
            try
            {
                RefreshOrAcquireToken();
            }
            catch
            {
                // network/credential failure — no token this time; callers handle retry/offline state.
                return null;
            }

            return Token.Value?.AccessToken;
        }

        internal void Clear()
        {
            lock (access_token_retrieval_lock)
                Token.Value = null;
        }

        private bool accessTokenValid => Token.Value?.IsValid ?? false;

        private class AccessTokenRequest : OsuJsonWebRequest<OAuthToken>
        {
            internal string ClientId;
            internal string ClientSecret;
            internal string GrantType;
            internal string Code;
            internal string RedirectUri;
            internal string RefreshToken;

            protected override void PrePerform()
            {
                AddParameter("grant_type", GrantType);
                AddParameter("client_id", ClientId);
                AddParameter("client_secret", ClientSecret);

                if (GrantType == @"authorization_code")
                {
                    AddParameter("code", Code);
                    AddParameter("redirect_uri", RedirectUri);
                }
                else if (GrantType == @"refresh_token")
                {
                    AddParameter("refresh_token", RefreshToken);
                }

                // The app-level client_credentials grant sends an explicit "public" scope. User-facing grants
                // don't re-declare scopes here: they were already requested on the authorize URL (see
                // AuthorizationScopes), so osu! issues exactly the scopes granted during authorization.
                if (GrantType == @"client_credentials")
                    AddParameter("scope", @"public");

                base.PrePerform();
            }
        }

        private class OAuthError
        {
            public string UserDisplayableError => !string.IsNullOrEmpty(Hint) ? Hint : ErrorIdentifier;

            [JsonProperty("error")]
            public string ErrorIdentifier { get; set; }

            [JsonProperty("hint")]
            public string Hint { get; set; }

            [JsonProperty("message")]
            public string Message { get; set; }
        }
    }
}
