// Copyright (c) ppy Pty Ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

using System;
using System.IO;
using System.Text;
using osu.Game.Rulesets.Scoring;

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Peersu! co-op sync bias mode: decides which player holds hit authority for the round,
    /// which side gets the half-ping (RTT / 2) clock offset, and whether local hit prediction
    /// (Relax-style / autopilot-style) runs at all.
    /// </summary>
    public enum CoopSyncBias
    {
        /// <summary>
        /// The Aimer runs the authoritative simulation using their live local cursor and the
        /// incoming tap packets. The Aimer starts their gameplay clock RTT / 2 milliseconds later,
        /// giving the biased player score priority while the Tapper's input packets arrive on time.
        /// The Tapper keeps their own visible cursor 100% aim-packet-driven while locally
        /// auto-judging their key presses (autopilot-style) for zero-latency feedback.
        /// </summary>
        AimBias,

        /// <summary>
        /// The Tapper runs the authoritative simulation using their live local taps and the
        /// incoming aim packets. The Tapper starts their gameplay clock RTT / 2 milliseconds later,
        /// giving the biased player score priority while the Aimer's aim packets arrive on time.
        /// The Aimer runs invisible Relax-style hit prediction locally (their cursor auto-judging
        /// objects it hovers over on beat) for zero-latency hitsounds.
        /// </summary>
        TapBias,

        /// <summary>
        /// Raw forwarding: 0ms clock offset (both clocks start simultaneously 1:1), no
        /// predictive hit overrides and no authoritative simulation. Intended for LAN or
        /// ultra-low-latency connections. The host still owns the HUD snapshot.
        /// </summary>
        Balanced,

        /// <summary>
        /// Co-Bias: both players start at the exact same time (0ms stagger) using the gameplay-start
        /// clock-ready gate. Each player keeps their zero-latency local hit feedback (AimBias tapper
        /// logic for the Tapper, TapBias aimer Relax-style prediction for the Aimer). The Tapper sends
        /// map-clock-timestamped tap edges, the Aimer records a timestamped cursor history and evaluates
        /// each click timestamp (plus every 1 ms while held) against where the cursor actually was at
        /// that exact map-clock time, then sends the corrected result to both clients without replaying
        /// hitsounds.
        /// </summary>
        CoBias,
    }

    /// <summary>
    /// Authoritative HUD snapshot carried by <see cref="CoopProtocol.MSG_HUD_SYNC"/>: the full
    /// HUD state the non-authoritative player's locked HUD mirrors, plus the fail flag applied
    /// onto the end-of-map Results Screen ScoreInfo.
    /// </summary>
    public struct CoopHudSnapshot
    {
        public long TotalScore;
        public double Accuracy;
        public int Combo;
        public int MaxCombo;
        public double Health;
        public int Count300;
        public int Count100;
        public int Count50;
        public int CountMiss;
        public bool HasFailed;
    }

    /// <summary>
    /// Peersu! sync bias / authoritative HUD / judgment correction / latency probe messages
    /// (Part 5 of the roadmap).
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Host-authoritative sync bias setting. Pushed reliably to the peer before gameplay
        /// starts (and whenever the host changes it in the co-op settings UI).
        /// Wire format: <c>[id][byte bias]</c> (2 bytes exactly).
        /// </summary>
        public const byte MSG_SYNC_BIAS = 0x10;

        /// <summary>
        /// Authoritative HUD snapshot, sent at ~30Hz (and immediately on judgment / fail state
        /// changes) by the HUD authority (Aimer in AimBias, Tapper in TapBias, host in Balanced).
        /// Wire format: <c>[id][long totalScore][double accuracy][int combo][int maxCombo]
        /// [double health][int count300][int count100][int count50][int countMiss][bool hasFailed]</c>
        /// (50 bytes exactly).
        /// </summary>
        public const byte MSG_HUD_SYNC = 0x11;

        /// <summary>
        /// Per-object authoritative judgment, sent by the authoritative player (Aimer in
        /// AimBias, Tapper in TapBias) whenever they judge a hit object. The non-authoritative
        /// player applies it only when it differs from its own local prediction (diff-only).
        /// The index uses judgement-processor order, including nested objects before their parent.
        /// Packets are sent reliably without Nagle delay. Wire format:
        /// <c>[id][int hitObjectIndex][byte judgment]</c> (6 bytes exactly).
        /// </summary>
        public const byte MSG_JUDGMENT_SYNC = 0x12;

        /// <summary>
        /// Round-trip time probe. Both peers send this periodically while connected; the
        /// receiver answers with <see cref="MSG_PONG"/> carrying the same timestamp so each
        /// side can compute its own smoothed RTT.
        /// Wire format: <c>[id][long timestampMs]</c> (9 bytes exactly).
        /// </summary>
        public const byte MSG_PING = 0x18;

        /// <summary>
        /// Reply to <see cref="MSG_PING"/> echoing the sender's probe timestamp.
        /// Wire format: <c>[id][long timestampMs]</c> (9 bytes exactly).
        /// </summary>
        public const byte MSG_PONG = 0x19;

        /// <summary>
        /// Map-clock-timestamped tap press/release used in <see cref="CoopSyncBias.CoBias"/> so the Aimer
        /// can evaluate the exact tap timestamp (and every 1 ms while held) against its cursor history.
        /// Wire format: <c>[id][double songTimeMs][int actionCode][byte pressed]</c> (14 bytes exactly).
        /// </summary>
        public const byte MSG_TIMESTAMPED_TAP = 0x27;

        public static byte[] SyncBiasPayload(CoopSyncBias bias)
        {
            return new[] { MSG_SYNC_BIAS, (byte)bias };
        }

        public static bool TryParseSyncBias(byte[] data, out CoopSyncBias bias)
        {
            bias = CoopSyncBias.AimBias;

            if (data == null || data.Length != 2 || data[0] != MSG_SYNC_BIAS)
                return false;

            if (data[1] > 3)
                return false;

            bias = (CoopSyncBias)data[1];
            return true;
        }

        public static byte[] TimestampedTapPayload(double songTimeMs, int actionCode, bool pressed)
        {
            using var stream = new MemoryStream(14);
            using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
            writer.Write(MSG_TIMESTAMPED_TAP);
            writer.Write(songTimeMs);
            writer.Write(actionCode);
            writer.Write((byte)(pressed ? 1 : 0));
            writer.Flush();

            return stream.ToArray();
        }

        public static bool TryParseTimestampedTap(byte[] data, out double songTimeMs, out int actionCode, out bool pressed)
        {
            songTimeMs = 0;
            actionCode = -1;
            pressed = false;

            if (data == null || data.Length != 14 || data[0] != MSG_TIMESTAMPED_TAP)
                return false;

            using var reader = new BinaryReader(new MemoryStream(data));
            reader.ReadByte(); // id
            double rawTime = reader.ReadDouble();
            int rawAction = reader.ReadInt32();
            byte rawPressed = reader.ReadByte();

            if (double.IsNaN(rawTime) || double.IsInfinity(rawTime) || rawAction < 0 || rawPressed > 1)
                return false;

            songTimeMs = rawTime;
            actionCode = rawAction;
            pressed = rawPressed == 1;
            return true;
        }

        public static byte[] HudSyncPayload(CoopHudSnapshot snapshot)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_HUD_SYNC);
                writer.Write(snapshot.TotalScore);
                writer.Write(snapshot.Accuracy);
                writer.Write(snapshot.Combo);
                writer.Write(snapshot.MaxCombo);
                writer.Write(snapshot.Health);
                writer.Write(snapshot.Count300);
                writer.Write(snapshot.Count100);
                writer.Write(snapshot.Count50);
                writer.Write(snapshot.CountMiss);
                writer.Write(snapshot.HasFailed);
            }

            return stream.ToArray();
        }

        public static bool TryParseHudSync(byte[] data, out CoopHudSnapshot snapshot)
        {
            snapshot = default;

            if (data == null || data.Length != 50 || data[0] != MSG_HUD_SYNC)
                return false;

            try
            {
                using var stream = new MemoryStream(data);
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

                reader.ReadByte();

                snapshot.TotalScore = reader.ReadInt64();
                snapshot.Accuracy = reader.ReadDouble();
                snapshot.Combo = reader.ReadInt32();
                snapshot.MaxCombo = reader.ReadInt32();
                snapshot.Health = reader.ReadDouble();
                snapshot.Count300 = reader.ReadInt32();
                snapshot.Count100 = reader.ReadInt32();
                snapshot.Count50 = reader.ReadInt32();
                snapshot.CountMiss = reader.ReadInt32();
                snapshot.HasFailed = reader.ReadBoolean();
            }
            catch (EndOfStreamException)
            {
                return false;
            }

            // Defensive: reject corrupted / out-of-range values rather than poisoning the locked HUD.
            if (double.IsNaN(snapshot.Accuracy) || double.IsInfinity(snapshot.Accuracy) || snapshot.Accuracy < 0 || snapshot.Accuracy > 1)
                return false;

            if (double.IsNaN(snapshot.Health) || double.IsInfinity(snapshot.Health) || snapshot.Health < 0 || snapshot.Health > 1)
                return false;

            return true;
        }

        public static byte[] JudgmentSyncPayload(int hitObjectIndex, HitResult judgment)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_JUDGMENT_SYNC);
                writer.Write(hitObjectIndex);
                writer.Write((byte)judgment);
            }

            return stream.ToArray();
        }

        public static bool TryParseJudgmentSync(byte[] data, out int hitObjectIndex, out HitResult judgment)
        {
            hitObjectIndex = -1;
            judgment = HitResult.None;

            if (data == null || data.Length != 6 || data[0] != MSG_JUDGMENT_SYNC)
                return false;

            hitObjectIndex = BitConverter.ToInt32(data, 1);
            judgment = (HitResult)data[5];

            if (hitObjectIndex < 0)
                return false;

            return true;
        }

        public static byte[] PingPayload(long timestampMs)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_PING);
                writer.Write(timestampMs);
            }

            return stream.ToArray();
        }

        public static byte[] PongPayload(long timestampMs)
        {
            using var stream = new MemoryStream();

            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(MSG_PONG);
                writer.Write(timestampMs);
            }

            return stream.ToArray();
        }

        public static bool TryParsePing(byte[] data, out long timestampMs)
        {
            timestampMs = 0;

            if (data == null || data.Length != 9 || data[0] != MSG_PING)
                return false;

            timestampMs = BitConverter.ToInt64(data, 1);
            return true;
        }

        public static bool TryParsePong(byte[] data, out long timestampMs)
        {
            timestampMs = 0;

            if (data == null || data.Length != 9 || data[0] != MSG_PONG)
                return false;

            timestampMs = BitConverter.ToInt64(data, 1);
            return true;
        }
    }
}