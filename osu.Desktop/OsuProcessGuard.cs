// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace osu.Desktop
{
    /// <summary>
    /// Mutual-exclusion killswitch between this build (Peersu!) and any other osu! process on the
    /// machine (vanilla osu!lazer, osu!stable, or another install of this build).
    /// </summary>
    /// <remarks>
    /// Peersu! shares the default osu! storage directory (<c>%AppData%\osu</c>), whose Realm database
    /// holds an exclusive process lock and whose logs/cache are written continuously. Two osu!-family
    /// processes against the same storage corrupt it or deadlock on its lock file. The guard therefore
    /// terminates any osu! process that is not part of this Peersu! install, both at startup and for the
    /// lifetime of the game. A process belongs to this install when it runs from this exact executable
    /// (e.g. the two Peersu! peers of a local co-op test) or from the same packaged-release layout
    /// (<c>&lt;package root&gt;\bin\osu!.exe</c> below the same <c>peersu!.exe</c> launcher — including
    /// the game a launcher started, which this process may be itself). Processes that can't be identified
    /// (elevated, or already exited) are never killed.
    /// </remarks>
    public static class OsuProcessGuard
    {
        /// <summary>Windows process name shared by every osu! family executable (osu!.exe).</summary>
        private const string osu_process_name = "osu!";

        /// <summary>Executable name of the packaged-release launcher, sitting at the package root.</summary>
        private const string package_launcher_name = "peersu!.exe";

        /// <summary>Name of the packaged-release game binaries folder, directly below the launcher.</summary>
        private const string package_game_folder_name = "bin";

        /// <summary>Scan interval of the background watcher, in milliseconds.</summary>
        private const int watcher_interval_ms = 1000;

        private static readonly string ownModulePath = Environment.ProcessPath ?? string.Empty;

        /// <summary>
        /// Terminates every running osu! process that is not part of this Peersu! install. Safe to call
        /// at any time; failures are logged and skipped so the guard can never crash the game.
        /// </summary>
        public static void KillForeignInstances()
        {
            foreach (var process in Process.GetProcessesByName(osu_process_name))
            {
                try
                {
                    if (process.Id == Environment.ProcessId)
                        continue;

                    string? modulePath = TryGetModulePath(process);

                    // Can't identify the process (elevated, or already exited): never kill what can't be verified.
                    if (modulePath == null)
                        continue;

                    // Same executable as this one (e.g. a second Peersu! peer): leave it alone.
                    if (string.Equals(modulePath, ownModulePath, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Packaged release: a game binary under the same package root as this one is Peersu!
                    // itself — this covers the game a peersu!.exe launcher started (this process may be
                    // that child) as well as any peer launched from the same package.
                    if (IsPackagedGameExe(modulePath)
                        && string.Equals(GetPackageRoot(modulePath), GetPackageRoot(ownModulePath), StringComparison.OrdinalIgnoreCase))
                        continue;

                    process.Kill();
                    Console.Error.WriteLine($"[Peersu!] killed foreign osu! process {process.Id} ({modulePath}) — only one osu! may use the shared storage at a time.");
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[Peersu!] failed to kill foreign osu! process: {ex.Message}");
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        /// <summary>
        /// Starts a background watcher that keeps killing foreign osu! processes for the lifetime of
        /// this instance (the thread is a background thread and dies with the process).
        /// </summary>
        public static void StartWatcher()
        {
            new Thread(() =>
            {
                while (true)
                {
                    Thread.Sleep(watcher_interval_ms);
                    KillForeignInstances();
                }
            })
            {
                IsBackground = true,
                Name = "PeersuOsuProcessGuard",
            }.Start();
        }

        /// <summary>
        /// True when <paramref name="modulePath" /> points at a packaged-release game binary, i.e.
        /// <c>&lt;package root&gt;\bin\osu!.exe</c> below a <c>peersu!.exe</c> launcher at the package
        /// root (the layout <c>package-release.ps1</c> assembles into <c>dist\peersu!\</c>).
        /// </summary>
        private static bool IsPackagedGameExe(string? modulePath)
        {
            if (modulePath == null)
                return false;

            string? gameFolder = Path.GetDirectoryName(modulePath);

            return gameFolder != null
                   && string.Equals(Path.GetFileName(gameFolder), package_game_folder_name, StringComparison.OrdinalIgnoreCase)
                   && File.Exists(Path.Combine(Path.GetDirectoryName(gameFolder) ?? string.Empty, package_launcher_name));
        }

        /// <summary>
        /// The package root for a packaged-release game binary (<c>&lt;package root&gt;\bin\osu!.exe</c>
        /// → <c>&lt;package root&gt;\</c>), or <c>null</c> when the path is not part of a packaged release.
        /// </summary>
        private static string? GetPackageRoot(string? modulePath)
        {
            if (!IsPackagedGameExe(modulePath))
                return null;

            string? gameFolder = Path.GetDirectoryName(modulePath);
            return gameFolder == null ? null : Path.GetDirectoryName(gameFolder);
        }

        /// <summary>
        /// The executable path of a process, or <c>null</c> when it can't be determined (the process runs
        /// elevated and access is denied, or it exited mid-scan). Such processes are never killed.
        /// </summary>
        private static string? TryGetModulePath(Process process)
        {
            try
            {
                return process.MainModule?.FileName;
            }
            catch
            {
                return null;
            }
        }
    }
}