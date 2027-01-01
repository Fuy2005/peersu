// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using osu.Framework.Extensions;
using osu.Framework.Logging;

namespace osu.Game.Online.API
{
    /// <summary>
    /// Listens for the osu! OAuth authorization-code callback on a local loopback port and hands the
    /// authorization code to <see cref="APIAccess"/>. The port is fixed so that it can be registered as
    /// the callback URL on the osu! OAuth application.
    /// </summary>
    internal static class PeersuOAuthCallback
    {
        /// <summary>
        /// The exact callback URL that must be registered on the osu! OAuth application.
        /// </summary>
        internal const string RedirectUri = "http://127.0.0.1:25568/oauth/callback";

        private const int Port = 25568;

        private static readonly TimeSpan ListenTimeout = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Starts listening for the OAuth authorization-code callback. The listener runs on a dedicated
        /// background thread and keeps accepting connections until a valid callback for
        /// <paramref name="expectedState"/> arrives, the timeout elapses, or <paramref name="cancellationToken"/>
        /// is signalled (e.g. the user restarted sign-in, superseding this attempt). Stray requests that are
        /// not the callback (favicons, browser probes) are ignored so they cannot consume the one real callback.
        /// </summary>
        /// <param name="expectedState">The state value that must be echoed back by osu! for the callback to be honoured.</param>
        /// <param name="cancellationToken">Signalled to abandon this listen attempt without reporting an error.</param>
        /// <param name="onCode">Invoked with the authorization code once a valid callback is received.</param>
        /// <param name="onError">Invoked with a user-facing message if the callback reports an error, times out, or cannot be received.</param>
        internal static void Listen(string expectedState, CancellationToken cancellationToken, Action<string> onCode, Action<string> onError)
        {
            var thread = new Thread(() => run(expectedState, cancellationToken, onCode, onError))
            {
                IsBackground = true,
                Name = "PeersuOAuthCallback",
            };

            thread.Start();
        }

        private static void run(string expectedState, CancellationToken cancellationToken, Action<string> onCode, Action<string> onError)
        {
            TcpListener listener = null;
            SocketException bindError = null;

            // If a sign-in attempt was just superseded, its listener may still hold port 25568 for a few
            // milliseconds while its thread wakes up from the cancellation and stops. Retry briefly so a
            // fast re-click doesn't fail to bind.
            for (int attempt = 0; attempt < 20 && !cancellationToken.IsCancellationRequested; attempt++)
            {
                try
                {
                    var newListener = new TcpListener(IPAddress.Loopback, Port);
                    newListener.Start();
                    listener = newListener;
                    break;
                }
                catch (SocketException ex)
                {
                    bindError = ex;
                    Thread.Sleep(250);
                }
                catch (Exception ex)
                {
                    Logger.Log($"Peersu!: could not start the OAuth callback listener: {ex.Message}");
                    onError($"Could not start the OAuth callback listener on {RedirectUri}: {ex.Message}");
                    return;
                }
            }

            if (listener == null)
            {
                if (cancellationToken.IsCancellationRequested)
                    return; // superseded by a newer attempt — exit silently

                Logger.Log($"Peersu!: could not bind the OAuth callback port: {bindError?.Message}");
                onError($"Could not start the OAuth callback listener on {RedirectUri}: {bindError?.Message}");
                return;
            }

            try
            {
                // Accept connections until a valid callback arrives, the timeout elapses, or the attempt
                // is cancelled (a newer sign-in attempt supersedes this one).
                var deadline = DateTime.UtcNow + ListenTimeout;

                while (!cancellationToken.IsCancellationRequested)
                {
                    TimeSpan remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        onError("Timed out waiting for the osu! sign-in callback. Please try signing in again.");
                        return;
                    }

                    TcpClient client;

                    try
                    {
                        var acceptTask = listener.AcceptTcpClientAsync();

                        if (!acceptTask.Wait(remaining, cancellationToken))
                        {
                            onError("Timed out waiting for the osu! sign-in callback. Please try signing in again.");
                            return;
                        }

                        client = acceptTask.GetResultSafely();
                    }
                    catch (OperationCanceledException)
                    {
                        // attempt cancelled — exit silently, the finally block releases the port
                        return;
                    }

                    using (client)
                    {
                        client.ReceiveTimeout = 5000;
                        client.SendTimeout = 5000;

                        switch (handleConnection(client, expectedState, out string code, out string error))
                        {
                            case CallbackOutcome.Success:
                                Logger.Log("Peersu!: osu! OAuth callback received; exchanging code for token.");
                                onCode(code);
                                return;

                            case CallbackOutcome.Error:
                                Logger.Log($"Peersu!: osu! OAuth callback reported an error: {error}");
                                onError(error);
                                return;

                            case CallbackOutcome.Stale:
                                // a callback from an older (superseded) attempt — ignore it and keep
                                // listening for the current one rather than failing the sign-in
                                Logger.Log("Peersu!: ignored a stale osu! OAuth callback (state mismatch).");
                                break;

                            default:
                                // not the callback endpoint (favicon, browser probe, …) — keep listening
                                break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // cancelled — not an error
            }
            catch (Exception ex)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    Logger.Log($"Peersu!: OAuth callback listener failed: {ex.Message}");
                    onError($"OAuth callback failed: {ex.Message}");
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        private enum CallbackOutcome
        {
            /// <summary>Not the callback endpoint (favicon etc.) — ignore, keep listening.</summary>
            Stray,

            /// <summary>A callback from a superseded attempt (state mismatch).</summary>
            Stale,

            /// <summary>The callback reported an error from osu!.</summary>
            Error,

            /// <summary>A valid callback carrying an authorization code.</summary>
            Success,
        }

        /// <summary>
        /// Reads a single connection, classifies it, and (for real callbacks) responds with a small
        /// HTML page so the browser shows the outcome. The caller closes <paramref name="client"/>.
        /// </summary>
        private static CallbackOutcome handleConnection(TcpClient client, string expectedState, out string code, out string error)
        {
            code = null;
            error = null;

            using (NetworkStream stream = client.GetStream())
            {
                string requestLine = readRequestLine(stream);

                if (string.IsNullOrEmpty(requestLine))
                    return CallbackOutcome.Stray;

                // only GET requests to the exact callback path are real callbacks; everything else
                // (favicons, HEAD probes, other paths) is ignored so it cannot consume the callback
                string[] parts = requestLine.Split(' ');

                if (parts.Length < 2 || parts[0] != "GET" || parts[1].Split('?')[0] != "/oauth/callback")
                    return CallbackOutcome.Stray;

                string query = parts[1].Contains('?') ? parts[1].Split('?')[1] : string.Empty;
                string returnedState = null;
                string callbackCode = null;
                string callbackError = null;

                foreach (string pair in query.Split('&'))
                {
                    if (string.IsNullOrEmpty(pair) || !pair.Contains('='))
                        continue;

                    string key = Uri.UnescapeDataString(pair.Split('=')[0]);
                    // the pair is guaranteed to contain '=' by the check above
                    string value = Uri.UnescapeDataString(pair.Split('=', 2)[1]);

                    switch (key)
                    {
                        case "state":
                            returnedState = value;
                            break;

                        case "code":
                            callbackCode = value;
                            break;

                        case "error":
                            callbackError = value;
                            break;
                    }
                }

                if (!string.IsNullOrEmpty(callbackError))
                {
                    string message = callbackError == "access_denied"
                        ? "Sign-in was cancelled on the osu! website."
                        : $"osu! returned an error: {callbackError}";

                    respond(stream, page("osu! sign-in failed", $"<p>{WebUtility.HtmlEncode(message)}</p><p>You can close this page and try signing in again from osu!.</p>"));
                    error = message;
                    return CallbackOutcome.Error;
                }

                if (string.IsNullOrEmpty(callbackCode))
                {
                    respond(stream, page("osu! sign-in failed", "<p>The callback did not contain an authorization code.</p>"));
                    error = "The osu! OAuth callback did not contain an authorization code.";
                    return CallbackOutcome.Error;
                }

                if (returnedState != expectedState)
                {
                    // state mismatch — this callback belongs to an older sign-in attempt. Tell the
                    // browser the link is stale but keep listening for the current attempt's callback.
                    respond(stream, page("Sign-in link expired", "<p>This sign-in link is from an earlier attempt and is no longer valid.</p><p>Please use the most recent osu! sign-in page, or restart sign-in from osu!.</p>"));
                    return CallbackOutcome.Stale;
                }

                respond(stream, page("Signed in to osu!", "<p>Sign-in complete — you can close this page and return to osu!.</p>"));
                code = callbackCode;
                return CallbackOutcome.Success;
            }
        }

        private static string readRequestLine(NetworkStream stream)
        {
            var buffer = new byte[512];
            var line = new StringBuilder();

            while (line.Length < 8192)
            {
                int read;

                try
                {
                    read = stream.Read(buffer, 0, buffer.Length);
                }
                catch
                {
                    // receive timeout / reset — treat as no request
                    return null;
                }

                if (read <= 0)
                    break;

                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] == (byte)'\n')
                        return line.ToString();

                    if (buffer[i] != (byte)'\r')
                        line.Append((char)buffer[i]);
                }
            }

            return line.Length > 0 ? line.ToString() : null;
        }

        private static void respond(NetworkStream stream, string body)
        {
            try
            {
                byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
                string header = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                byte[] headerBytes = Encoding.ASCII.GetBytes(header);

                stream.Write(headerBytes, 0, headerBytes.Length);
                stream.Write(bodyBytes, 0, bodyBytes.Length);
                stream.Flush();
            }
            catch
            {
                // browser may have disconnected before the response was sent; the callback was still valid
            }
        }

        private static string page(string title, string body) =>
            $"<html><head><title>{title}</title></head><body style=\"font-family:sans-serif;margin:40px;\"><h1>{title}</h1>{body}</body></html>";
    }
}