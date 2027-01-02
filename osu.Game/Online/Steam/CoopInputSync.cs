// Copyright (c) ppy Pty Ltd. See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using osuTK;
using Steamworks;
using Steamworks.Data;

namespace osu.Game.Online.Steam
{
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Cursor position message. Carries the Aim player's cursor in gamefield coordinates (the canonical
        /// resolution-independent hitobject space — the same space replay frames are recorded in), so the
        /// position maps 1:1 onto the peer's playfield regardless of window size.
        /// Wire format: <c>[id][float x][float y]</c> (9 bytes exactly).
        /// </summary>
        public const byte MSG_CURSOR_MOVE = 0x04;

        /// <summary>
        /// Single tap press/release. Wire format: <c>[id][int actionCode][byte pressed]</c> (6 bytes exactly).
        /// </summary>
        public const byte MSG_TAP = 0x05;

        /// <summary>
        /// Periodic/resync input state snapshot: the sender's cursor position plus the set of action codes
        /// currently held down, so a receiver that missed edge events can converge.
        /// Wire format: <c>[id][byte hasCursor][(float x)(float y)]? [int count](int code)*</c>, count capped at
        /// <see cref="MAX_TRACKED_PRESSED_ACTIONS"/>.
        /// </summary>
        public const byte MSG_INPUT_STATE = 0x06;

        /// <summary>Maximum number of concurrently-held action codes accepted in an input-state snapshot.</summary>
        public const int MAX_TRACKED_PRESSED_ACTIONS = 8;

        // Ruleset-independent tap action codes. Gameplay bridges map these onto their ruleset's action enum
        // (osu! maps 0→LeftButton, 1→RightButton, 2→Smoke).
        public const int ACTION_LEFT_BUTTON = 0;
        public const int ACTION_RIGHT_BUTTON = 1;
        public const int ACTION_SMOKE = 2;

        public static byte[] CursorMovePayload(Vector2 gamefieldPosition)
        {
            using var writer = new BinaryWriter(new MemoryStream(9));
            writer.Write(MSG_CURSOR_MOVE);
            writer.Write(gamefieldPosition.X);
            writer.Write(gamefieldPosition.Y);
            writer.Flush();

            return ((MemoryStream)writer.BaseStream).ToArray();
        }

        public static bool TryParseCursorMove(byte[] data, out Vector2 gamefieldPosition)
        {
            gamefieldPosition = Vector2.Zero;

            if (data == null || data.Length != 9 || data[0] != MSG_CURSOR_MOVE)
                return false;

            using var reader = new BinaryReader(new MemoryStream(data));
            reader.ReadByte(); // id (already validated)
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();

            if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y))
                return false;

            gamefieldPosition = new Vector2(x, y);
            return true;
        }

        public static byte[] TapPayload(int actionCode, bool pressed)
        {
            using var writer = new BinaryWriter(new MemoryStream(6));
            writer.Write(MSG_TAP);
            writer.Write(actionCode);
            writer.Write((byte)(pressed ? 1 : 0));
            writer.Flush();

            return ((MemoryStream)writer.BaseStream).ToArray();
        }

        public static bool TryParseTap(byte[] data, out int actionCode, out bool pressed)
        {
            actionCode = -1;
            pressed = false;

            if (data == null || data.Length != 6 || data[0] != MSG_TAP)
                return false;

            using var reader = new BinaryReader(new MemoryStream(data));
            reader.ReadByte(); // id (already validated)
            actionCode = reader.ReadInt32();
            byte pressedByte = reader.ReadByte();

            if (pressedByte > 1 || actionCode < 0)
                return false;

            pressed = pressedByte == 1;
            return true;
        }

        public static byte[] InputStatePayload(Vector2? cursorPosition, IReadOnlyList<int> pressedActionCodes)
        {
            // worst-case sizing is fine; BinaryWriter over MemoryStream grows as needed.
            using var writer = new BinaryWriter(new MemoryStream());
            writer.Write(MSG_INPUT_STATE);
            writer.Write(cursorPosition.HasValue ? (byte)1 : (byte)0);

            if (cursorPosition.HasValue)
            {
                writer.Write(cursorPosition.Value.X);
                writer.Write(cursorPosition.Value.Y);
            }

            int count = Math.Min(pressedActionCodes?.Count ?? 0, MAX_TRACKED_PRESSED_ACTIONS);
            writer.Write(count);

            for (int i = 0; i < count; i++)
                writer.Write(pressedActionCodes[i]);

            writer.Flush();

            return ((MemoryStream)writer.BaseStream).ToArray();
        }

        public static bool TryParseInputState(byte[] data, out Vector2? cursorPosition, out List<int> pressedActionCodes)
        {
            cursorPosition = null;
            pressedActionCodes = new List<int>();

            if (data == null || data.Length < 3 || data[0] != MSG_INPUT_STATE)
                return false;

            try
            {
                using var reader = new BinaryReader(new MemoryStream(data));
                reader.ReadByte(); // id (already validated)

                byte hasCursor = reader.ReadByte();
                if (hasCursor > 1)
                    return false;

                if (hasCursor == 1)
                {
                    float x = reader.ReadSingle();
                    float y = reader.ReadSingle();

                    if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y))
                        return false;

                    cursorPosition = new Vector2(x, y);
                }

                int count = reader.ReadInt32();
                if (count < 0 || count > MAX_TRACKED_PRESSED_ACTIONS)
                    return false;

                if (data.Length < reader.BaseStream.Position + count * 4)
                    return false;

                for (int i = 0; i < count; i++)
                {
                    int code = reader.ReadInt32();
                    if (code < 0)
                        return false;

                    pressedActionCodes.Add(code);
                }
            }
            catch (EndOfStreamException)
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Screen-space menu cursor position. Normalized to 0..1 of the window (normX = x / drawWidth,
        /// normY = y / drawHeight, both clamped) so the position maps 1:1 onto the receiver's window regardless
        /// of resolution / window size. Sent with <see cref="SendType.Unreliable"/> | <see cref="SendType.NoNagle"/>
        /// (ephemeral positional data) at ~60 Hz whenever a co-op
        /// session is active and unpaused gameplay is not running, plus a ~250 ms keep-alive while idle, so both
        /// peers can mirror each other's menu cursor. Unlike gameplay input this is role-agnostic — both the Aim
        /// and Tap peers send and receive it.
        /// Wire format: <c>[id][float normX][float normY][bool isPressed]</c> (10 bytes). Legacy 9-byte
        /// packets without the press flag are still accepted and parsed as not-pressed.
        /// </summary>
        public const byte MSG_MENU_CURSOR = 0x0E;

        public static byte[] MenuCursorPayload(float normalizedX, float normalizedY, bool isPressed)
        {
            using var writer = new BinaryWriter(new MemoryStream(10));
            writer.Write(MSG_MENU_CURSOR);
            writer.Write(normalizedX);
            writer.Write(normalizedY);
            writer.Write(isPressed);
            writer.Flush();

            return ((MemoryStream)writer.BaseStream).ToArray();
        }

        public static bool TryParseMenuCursor(byte[] data, out float normalizedX, out float normalizedY, out bool isPressed)
        {
            normalizedX = 0;
            normalizedY = 0;
            isPressed = false;

            // 10 bytes = current format (with press flag); 9 bytes = legacy format (treated as not pressed).
            if (data == null || (data.Length != 10 && data.Length != 9) || data[0] != MSG_MENU_CURSOR)
                return false;

            using var reader = new BinaryReader(new MemoryStream(data));
            reader.ReadByte(); // id (already validated)
            float x = reader.ReadSingle();
            float y = reader.ReadSingle();
            isPressed = data.Length == 10 && reader.ReadBoolean();

            if (float.IsNaN(x) || float.IsNaN(y) || float.IsInfinity(x) || float.IsInfinity(y))
                return false;

            normalizedX = Math.Clamp(x, 0f, 1f);
            normalizedY = Math.Clamp(y, 0f, 1f);
            return true;
        }
    }

    /// <summary>
    /// Real-time gameplay input streaming between the two co-op peers.
    /// Role gating: exactly one peer owns the cursor stream and one owns the tap stream (the raw Aim/Tap
    /// roles, or the automation owner while Autopilot/Relax are active); each client applies the peer's input
    /// onto its local playfield, so both players see the combined cursor + taps. Incoming events fire on the
    /// update thread (inherited from <see cref="SteamP2PSession"/>).
    /// </summary>
    public class CoopInputSync : IDisposable
    {
        /// <summary>Raised on the update thread with the peer's cursor position in gamefield coordinates.</summary>
        public event Action<Vector2> PeerCursorMoved;

        /// <summary>Raised on the update thread when the peer presses/releases a gameplay action.</summary>
        public event Action<int, bool> PeerTap;

        /// <summary>Raised on the update thread with a full input-state snapshot from the peer (gamefield cursor + held actions).</summary>
        public event Action<Vector2?, IReadOnlyList<int>> PeerInputState;

        /// <summary>Raised on the update thread with the peer's menu cursor position, normalized to 0..1 of the window,
        /// and whether the peer's left mouse button is currently pressed (see <see cref="CoopProtocol.MSG_MENU_CURSOR"/>).</summary>
        public event Action<float, float, bool> PeerMenuCursorMoved;

        private readonly SteamP2PSession session;
        private bool disposed;

        public CoopInputSync(SteamP2PSession session)
        {
            ArgumentNullException.ThrowIfNull(session);

            this.session = session;

            session.MessageReceived += ProcessIncomingMessage;
        }

        /// <summary>Whether a relay peer is connected and input streaming is meaningful.</summary>
        public bool IsActive => session.State.Value == SteamSessionState.Connected;

        /// <summary>The local player's co-op role.</summary>
        public CoopRole LocalRole => session.LocalRole.Value;

        /// <summary>
        /// Set by the ruleset's input bridge from the local beatmap's mod list while Relax is active.
        /// Relax's auto-tap is generated by the Aim peer, so this shifts tap-stream ownership from the raw
        /// role to the automation owner.
        /// </summary>
        public bool RelaxActive { get; set; }

        /// <summary>
        /// Set by the ruleset's input bridge from the local beatmap's mod list while Autopilot is active.
        /// Autopilot's cursor is generated by the Tap peer, so this shifts cursor-stream ownership from the
        /// raw role to the automation owner.
        /// </summary>
        public bool AutopilotActive { get; set; }

        /// <summary>
        /// Whether this peer is allowed to stream cursor moves. Normally the Aim role, but while Autopilot
        /// is active the Tap role owns the cursor (its client drives the automation and streams a single
        /// cursor to the Aim peer), so ownership follows the automation rather than the raw role.
        /// </summary>
        public bool IsCursorSender => IsActive && ((session.LocalRole.Value == CoopRole.Aim && !AutopilotActive)
                                                   || (session.LocalRole.Value == CoopRole.Tap && AutopilotActive));

        /// <summary>
        /// Whether this peer is allowed to stream tap edges. Normally the Tap role, but while Relax is
        /// active the Aim role owns the taps (its client drives the auto-tap and streams them to the Tap
        /// peer), so ownership follows the automation rather than the raw role.
        /// </summary>
        public bool IsTapSender => IsActive && ((session.LocalRole.Value == CoopRole.Tap && !RelaxActive)
                                                || (session.LocalRole.Value == CoopRole.Aim && RelaxActive));

        /// <summary>
        /// Streams a cursor position (gamefield coordinates) to the peer. Only the cursor-owning peer sends
        /// cursor data; returns false otherwise or when no peer is connected. Ephemeral positional data —
        /// unreliable + no-nagle keeps the freshest sample flowing without retransmit stalls.
        /// </summary>
        public bool SendCursorMove(Vector2 gamefieldPosition)
        {
            if (disposed || !IsCursorSender)
                return false;

            return session.SendMessage(CoopProtocol.CursorMovePayload(gamefieldPosition), SendType.Unreliable | SendType.NoNagle);
        }

        /// <summary>
        /// Streams a single tap edge (press or release) to the peer. Only the tap-owning peer sends taps;
        /// returns false otherwise or when no peer is connected. Discrete input events are reliable —
        /// a lost edge would desync the hit sequence.
        /// </summary>
        public bool SendTap(int actionCode, bool pressed)
        {
            if (disposed || !IsTapSender)
                return false;

            return session.SendMessage(CoopProtocol.TapPayload(actionCode, pressed), SendType.Reliable | SendType.NoNagle);
        }

        /// <summary>
        /// Streams a full input-state snapshot (cursor + currently held actions) for resync. Returns false
        /// when no peer is connected.
        /// </summary>
        public bool SendInputState(Vector2? cursorPosition, IReadOnlyList<int> pressedActionCodes)
        {
            if (disposed || !IsActive)
                return false;

            return session.SendMessage(CoopProtocol.InputStatePayload(cursorPosition, pressedActionCodes));
        }

        /// <summary>
        /// Streams the local menu cursor position (normalized to 0..1 of the window) and the current left-button
        /// press state to the peer. Role-agnostic: unlike gameplay cursor/tap streaming, both the Aim and Tap peers
        /// send and receive menu cursors so each can draw the other's ghost cursor (including click feedback) while
        /// in menus. Ephemeral positional data — unreliable + no-nagle; returns false when disposed or no peer is
        /// connected.
        /// </summary>
        public bool SendMenuCursor(float normalizedX, float normalizedY, bool isPressed)
        {
            if (disposed || !IsActive)
                return false;

            return session.SendMessage(CoopProtocol.MenuCursorPayload(normalizedX, normalizedY, isPressed), SendType.Unreliable | SendType.NoNagle);
        }

        /// <summary>
        /// Processes a raw relay message from the peer, dispatching cursor/tap/input-state events as parsed.
        /// Public so headless tests can simulate peer messages without a live Steam connection.
        /// </summary>
        public void ProcessIncomingMessage(byte[] data)
        {
            if (disposed)
                return;

            if (CoopProtocol.TryParseCursorMove(data, out Vector2 cursorPosition))
                PeerCursorMoved?.Invoke(cursorPosition);
            else if (CoopProtocol.TryParseTap(data, out int actionCode, out bool pressed))
                PeerTap?.Invoke(actionCode, pressed);
            else if (CoopProtocol.TryParseInputState(data, out Vector2? stateCursor, out List<int> heldActions))
                PeerInputState?.Invoke(stateCursor, heldActions);
            else if (CoopProtocol.TryParseMenuCursor(data, out float menuCursorX, out float menuCursorY, out bool menuCursorPressed))
                PeerMenuCursorMoved?.Invoke(menuCursorX, menuCursorY, menuCursorPressed);
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;

            session.MessageReceived -= ProcessIncomingMessage;
        }
    }
}