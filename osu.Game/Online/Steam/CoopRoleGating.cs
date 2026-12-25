// Copyright (c) ppy.p.ltd. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

#nullable disable

namespace osu.Game.Online.Steam
{
    /// <summary>
    /// Peersu!: role-based gating for mods that generate input locally (Autopilot, Relax).
    /// In an active co-op session each input stream has a single owner: the cursor belongs to the
    /// <see cref="CoopRole.Aim"/> player and clicks belong to the <see cref="CoopRole.Tap"/> player.
    /// The mod list is mirrored to both peers, so a mod that automates an input stream would
    /// otherwise run on both sides at once — two cursors for Autopilot, doubled hits for Relax.
    /// These helpers let the mod run its local automation only on the role that owns the stream.
    /// Outside a connected session (or for the owning role) nothing is suppressed.
    /// </summary>
    public static class CoopRoleGating
    {
        /// <summary>
        /// Whether the local player must not run Autopilot's cursor automation.
        /// True when a co-op session is active and the local player is not the Aim (cursor) owner.
        /// </summary>
        public static bool SuppressAutopilot
        {
            get
            {
                var session = SteamP2PSession.Current;
                return session != null && session.IsCoopSessionActive && session.LocalRole.Value != CoopRole.Aim;
            }
        }

        /// <summary>
        /// Whether the local player must not run Relax's auto-tapping.
        /// True when a co-op session is active and the local player is not the Tap (click) owner.
        /// </summary>
        public static bool SuppressRelax
        {
            get
            {
                var session = SteamP2PSession.Current;
                return session != null && session.IsCoopSessionActive && session.LocalRole.Value != CoopRole.Tap;
            }
        }
    }
}