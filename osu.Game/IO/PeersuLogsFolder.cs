// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;

namespace osu.Game.IO
{
    /// <summary>
    /// Peersu!: resolves the <c>logs/</c> folder inside the repository where game log files are written,
    /// instead of the framework default <c>%AppData%\osu\logs</c>.
    /// <para>
    /// The folder is located by walking up from the executable directory until a directory containing the
    /// <c>PROGRESS.md</c> repository marker is found, so development builds (which run from
    /// <c>osu.Desktop/bin/...</c>) resolve to the repo root. Returns <c>null</c> when no repository checkout
    /// is found (installed builds), in which case logging is left at the framework default.
    /// </para>
    /// </summary>
    public static class PeersuLogsFolder
    {
        private const string folder_name = "logs";
        private const string repository_marker = "PROGRESS.md";
        private const string package_marker = "peersu!.exe";

        /// <summary>
        /// Absolute path of the Peersu logs folder, or <c>null</c> if the repository root could not be located.
        /// </summary>
        public static string? Resolve()
        {
            try
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);

                // walk up from the executable directory (dev builds live several levels below the repo root)
                for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
                {
                    // packaged release: <package root>\bin\osu!.exe resolves to <package root>\logs, next to peersu!.exe.
                    if (File.Exists(Path.Combine(dir.FullName, package_marker)))
                    {
                        return Path.Combine(dir.FullName, folder_name);
                    }

                    // development build: PROGRESS.md next to the osu.Game project resolves to the repository's logs folder.
                    if (File.Exists(Path.Combine(dir.FullName, repository_marker))
                        && Directory.Exists(Path.Combine(dir.FullName, "osu.Game")))
                    {
                        return Path.Combine(dir.FullName, folder_name);
                    }
                }
            }
            catch
            {
                // no repository checkout located; fall through so logging stays at the default location.
            }

            return null;
        }
    }
}