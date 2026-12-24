// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Extensions;

namespace osu.Game.Online.API
{
    /// <summary>
    /// Listens for the single OAuth authorization-code callback on a loopback port and hands the code
    /// to <see cref="APIAccess"/> for exchange. The port is fixed so that it can be registered as the
    /// callback URL on the osu! OAuth application (https://osu.ppy.sh/home/oauth).
    /// </summary>
    internal static class PeersuOAuthCallback
    {
        /// <summary>
        /// The exact callback URL that must be registered on the BYO osu! OAuth application.
        /// </summary>
        internal const string RedirectUri = @"http://127.0.0.1:25568/oauth/callback";

        private const int Port = 25568;

        private static readonly TimeSpan ListenTimeout = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Starts listening for the OAuth callback. The listener runs on a background thread; the
        /// callbacks are invoked on that background thread (callers must marshal to their own thread).
        /// Only one callback is accepted — the listener is torn down after the first request
        /// (success, error, or timeout).
        /// </summary>
        /// <param name="expectedState">The state value that must be echoed back by osu! for the callback to be accepted.</param>
        /// <param name="onCode">Invoked with the authorization code.</param>
        /// <param name="onError">Invoked with a user-facing error message.</param>
        internal static void Listen(string expectedState, Action<string> onCode, Action<string> onError)
        {
            var thread = new Thread(() => run(expectedState, onCode, onError))
            {
                IsBackground = true,
                Name = @"PeersuOAuthCallback",
            };

            thread.Start();
        }

        private static void run(string expectedState, Action<string> onCode, Action<string> onError)
        {
            TcpListener listener;

            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
            }
            catch (Exception ex)
            {
                onError($@"Could not start the OAuth callback listener on {RedirectUri}: {ex.Message}");
                return;
            }

            try
            {
                // Accept the first connection, with an overall timeout so a forgotten/failed sign-in
                // doesn't leave the listener hanging forever.
                var acceptTask = listener.AcceptTcpClientAsync();

                if (!acceptTask.Wait(ListenTimeout))
                {
                    onError(@"Timed out waiting for the osu! sign-in callback. Please try signing in again.");
                    return;
                }

                using (TcpClient client = acceptTask.GetResultSafely())
                {
                    handleConnection(client, expectedState, onCode, onError);
                }
            }
            catch (Exception ex)
            {
                onError($@"OAuth callback failed: {ex.Message}");
            }
            finally
            {
                listener.Stop();
            }
        }

        private static void handleConnection(TcpClient client, string expectedState, Action<string> onCode, Action<string> onError)
        {
            client.ReceiveTimeout = (int)ListenTimeout.TotalMilliseconds;
            client.SendTimeout = 5000;

            string requestLine;
            string code = null;
            string error = null;

            using (NetworkStream stream = client.GetStream())
            {
                // Read until the end of the request line (first \n). The remainder of the request
                // (headers/body) is irrelevant and intentionally not consumed.
                var buffer = new byte[512];
                var line = new System.Text.StringBuilder();

                while (line.Length < 8192)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);

                    if (read <= 0)
                        break;

                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] == (byte)'\n')
                            goto readDone;

                        line.Append((char)buffer[i]);
                    }
                }

                readDone:
                requestLine = line.ToString();

                // Respond before closing so the browser shows a definitive result.
                string resultBody;

                if (!tryParseCallback(requestLine, expectedState, out code, out error))
                {
                    resultBody = $@"<html><body style='font-family:sans-serif'><h3>osu! sign-in failed</h3><p>{WebUtility.HtmlEncode(error ?? @"Unexpected response.")}</p><p>You can close this window and return to Peersu!.</p></body></html>";
                }
                else
                {
                    resultBody = @"<html><body style='font-family:sans-serif'><h3>osu! sign-in complete</h3><p>You can close this window and return to Peersu!.</p></body></html>";
                }

                byte[] bodyBytes = System.Text.Encoding.UTF8.GetBytes(resultBody);

                string header = $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                byte[] headerBytes = System.Text.Encoding.ASCII.GetBytes(header);

                stream.Write(headerBytes, 0, headerBytes.Length);
                stream.Write(bodyBytes, 0, bodyBytes.Length);
                stream.Flush();
            }

            if (!string.IsNullOrEmpty(error))
                onError(error);
            else
                onCode(code);
        }

        /// <summary>
        /// Parses the request line of the OAuth callback (<c>GET /oauth/callback?code=***&amp;state=...</c>).
        /// </summary>
        /// <returns><c>true</c> if a valid authorization code was found (and <paramref name="code"/> is set);
        /// otherwise <c>false</c> with <paramref name="error"/> describing the problem.</returns>
        private static bool tryParseCallback(string requestLine, string expectedState, out string code, out string error)
        {
            code = null;
            error = null;

            string receivedState = null;
            string callbackError = null;

            if (string.IsNullOrWhiteSpace(requestLine))
            {
                error = @"The OAuth callback received an empty request.";
                return false;
            }

            var parts = requestLine.Trim().Split(' ');

            if (parts.Length < 2 || parts[0] != @"GET")
            {
                error = $@"Unexpected OAuth callback request: {requestLine}";
                return false;
            }

            string target = parts[1];
            int queryStart = target.IndexOf('?');

            if (queryStart < 0)
            {
                error = @"The OAuth callback did not contain an authorization code.";
                return false;
            }

            string path = target.Substring(0, queryStart);

            if (path != @"/oauth/callback")
            {
                error = $@"The OAuth callback was sent to an unexpected path: {path}";
                return false;
            }

            string query = target.Substring(queryStart + 1);

            foreach (string pair in query.Split('&'))
            {
                int separator = pair.IndexOf('=');

                if (separator <= 0)
                    continue;

                string key = pair.Substring(0, separator);
                string value = Uri.UnescapeDataString(pair.Substring(separator + 1).Replace('+', ' '));

                if (key == @"code")
                    code = value;
                else if (key == @"state")
                    receivedState = value;
                else if (key == @"error")
                    callbackError = value;
            }

            if (!string.IsNullOrEmpty(callbackError))
            {
                error = callbackError == @"access_denied"
                    ? @"Sign-in was cancelled on the osu! website."
                    : $@"osu! returned an error: {callbackError}";
                return false;
            }

            if (receivedState != expectedState)
            {
                error = @"The OAuth callback state did not match — the sign-in may have been initiated by another process. Please try again.";
                return false;
            }

            if (string.IsNullOrEmpty(code))
            {
                error = @"The OAuth callback did not contain an authorization code.";
                return false;
            }

            return true;
        }
    }
}