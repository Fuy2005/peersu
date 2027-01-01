// Copyright (c) ppy Pty Ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Peersu! co-op song-select mode (GOALS.md Part 1). Per-session only — never persisted to
    /// <see cref="Configuration.OsuSetting"/> — so every room starts fresh from <see cref="Free"/>.
    /// </summary>
    public enum CoopSongSelectMode
    {
        /// <summary>
        /// Local solo browsing: each player navigates their own carousel, selects their own maps and
        /// starts their own rounds. No carousel/selection mirroring is active on either side (the
        /// existing live gameplay sync still runs).
        /// </summary>
        Free,

        /// <summary>
        /// This player's song select is driven by the peer: the peer becomes the active carousel /
        /// mod / start driver (live carousel stream, ghost cursor, mod mirror and preview-audio relay)
        /// and this player's local song-select input is locked. Mutual exclusion is enforced in the UI —
        /// only one side can be <see cref="Mirrored"/> at a time, so the peer always stays in
        /// <see cref="Free"/> and acts as the driver.
        /// </summary>
        Mirrored,
    }

    /// <summary>
    /// Peersu! song-select mode exchange message (GOALS.md Part 1).
    /// </summary>
    public static partial class CoopProtocol
    {
        /// <summary>
        /// Song-select mode change. Sent reliably whenever a player flips their per-session
        /// <see cref="CoopSongSelectMode"/>; the receiver stores it as the peer's mode so both sides
        /// agree on who is the driver (<see cref="MSG_SONG_SELECT_MODE"/> of the side set to
        /// <see cref="CoopSongSelectMode.Mirrored"/>) and who is mirroring.
        /// Wire format: <c>[id][byte mode]</c> (2 bytes exactly).
        /// </summary>
        public const byte MSG_SONG_SELECT_MODE = 0x1C;

        public static byte[] SongSelectModePayload(CoopSongSelectMode mode)
        {
            return new[] { MSG_SONG_SELECT_MODE, (byte)mode };
        }

        public static bool TryParseSongSelectMode(byte[] data, out CoopSongSelectMode mode)
        {
            mode = CoopSongSelectMode.Free;

            if (data == null || data.Length != 2 || data[0] != MSG_SONG_SELECT_MODE)
                return false;

            if (data[1] < 0 || data[1] > 1)
                return false;

            mode = (CoopSongSelectMode)data[1];
            return true;
        }
    }
}