// Copyright (c) ppy Pty Ltd <contact@ppy.ltd>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// A Peersu! co-op role. The two players always hold inverse roles:
    /// the <see cref="Aim"/> player drives cursor movement, the <see cref="Tap"/> player drives click inputs.
    /// </summary>
    public enum CoopRole
    {
        Aim,
        Tap,
    }

    /// <summary>
    /// Minimal wire protocol for Peersu! relay messages.
    /// M6 uses single role-change packets; later milestones (Song Select sync, ready handshakes,
    /// input streams, score data) will extend this with framed message types.
    /// </summary>
    public static partial class CoopProtocol
    {
        public const byte MSG_ROLE_CHANGE = 0x01;

        /// <summary>Builds a role-change packet advertising <param name="role"/> as the sender's new role.</summary>
        public static byte[] RoleChangePayload(CoopRole role) => new[] { MSG_ROLE_CHANGE, (byte)role };

        /// <summary>
        /// Parses a role-change packet. Returns false for anything that is not a well-formed
        /// role-change message, so callers can safely chain this with future message parsers.
        /// </summary>
        public static bool TryParseRoleChange(byte[] data, out CoopRole role)
        {
            role = CoopRole.Aim;

            if (data == null || data.Length != 2 || data[0] != MSG_ROLE_CHANGE)
                return false;

            role = data[1] == (byte)CoopRole.Aim ? CoopRole.Aim : CoopRole.Tap;
            return true;
        }

        /// <summary>The inverse of <param name="role"/> (the two peers always mirror each other).</summary>
        public static CoopRole Opposite(CoopRole role) =>
            role == CoopRole.Aim ? CoopRole.Tap : CoopRole.Aim;
    }
}