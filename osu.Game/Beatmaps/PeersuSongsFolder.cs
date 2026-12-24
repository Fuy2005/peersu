// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Peersu!: resolves the dedicated <c>Peersu Songs/</c> folder inside the repository where
    /// beatmaps downloaded through a co-op session are stored.
    /// <para>
    /// The game reads beatmaps from both the standard osu!lazer library and this folder; co-op
    /// downloads only ever write here. The folder is located by walking up from the executable
    /// directory until a directory containing the <c>PROGRESS.md</c> repository marker is found,
    /// so development builds (which run from <c>osu.Desktop/bin/...</c>) resolve to the repo root.
    /// The <c>PEERSU_SONGS</c> environment variable overrides the location (used by autotest/VM
    /// setups that keep the folder somewhere else).
    /// </para>
    /// </summary>
    public static class PeersuSongsFolder
    {
        private const string folder_name = "Peersu Songs";
        private const string repository_marker = "PROGRESS.md";
        private const string environment_override = "PEERSU_SONGS";

        private static string? resolvedPath;

        /// <summary>
        /// Absolute path of the Peersu Songs folder. The folder itself is only guaranteed to exist
        /// after <see cref="EnsureExists"/> has been called.
        /// </summary>
        public static string FolderPath
        {
            get
            {
                resolvedPath ??= resolve();
                return resolvedPath;
            }
        }

        private static string resolve()
        {
            var envOverride = Environment.GetEnvironmentVariable(environment_override);

            if (!string.IsNullOrEmpty(envOverride))
                return envOverride;

            try
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);

                // walk up from the executable directory (dev builds live several levels below the repo root)
                for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                {
                    if (File.Exists(Path.Combine(dir.FullName, repository_marker))
                        && Directory.Exists(Path.Combine(dir.FullName, "osu.Game")))
                    {
                        return Path.Combine(dir.FullName, folder_name);
                    }
                }
            }
            catch
            {
                // fall through to the executable-relative fallback below.
            }

            // fallback: keep the folder next to the executable (installed/portable builds outside a repo checkout).
            return Path.Combine(AppContext.BaseDirectory, folder_name);
        }

        /// <summary>
        /// Ensure the folder exists, creating it if necessary.
        /// </summary>
        /// <returns><c>true</c> if the folder is available, <c>false</c> if it could not be created.</returns>
        public static bool EnsureExists()
        {
            try
            {
                Directory.CreateDirectory(FolderPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Storage path for the archive of an online beatmap set. Files are named
        /// <c>&lt;online set id&gt;.osz</c> so the startup import scan can match them against the
        /// local library without parsing archive contents.
        /// </summary>
        public static string GetPathForOnlineSet(int onlineSetId) => Path.Combine(FolderPath, $@"{onlineSetId}.osz");
    }
}
