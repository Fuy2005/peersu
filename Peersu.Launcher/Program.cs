// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full license text.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Peersu.Launcher
{
    /// <summary>
    /// Peersu!: entry point of the packaged release (<c>dist\peersu!\peersu!.exe</c>).
    /// Starts the game (<c>bin\osu!.exe</c>, relative to the launcher's own directory) and
    /// forwards every command-line argument to it. The launcher stays alive for the game's
    /// lifetime so the game's exit code propagates back and the process tree stays clean.
    /// </summary>
    internal static class Program
    {
        /// <summary>Returned when the packaged game could not be found (incomplete package).</summary>
        private const int exit_code_game_missing = 1;

        /// <summary>Returned when the game could not be started.</summary>
        private const int exit_code_launch_failed = 2;

        /// <summary>Folder holding the packaged game binaries, next to the launcher.</summary>
        private const string game_folder_name = "bin";

        /// <summary>Executable name of the packaged game.</summary>
        private const string game_executable_name = "osu!.exe";

        private static int Main()
        {
            string gameExecutablePath = Path.Combine(AppContext.BaseDirectory, game_folder_name, game_executable_name);

            if (!File.Exists(gameExecutablePath))
            {
                ShowErrorMessageBox(
                    $"The Peersu! game could not be found:{Environment.NewLine}{Environment.NewLine}{gameExecutablePath}{Environment.NewLine}{Environment.NewLine}The package appears to be incomplete — please reinstall it.");
                return exit_code_game_missing;
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = gameExecutablePath,
                WorkingDirectory = Path.Combine(AppContext.BaseDirectory, game_folder_name),
                UseShellExecute = false,
            };

            // Forward every argument the launcher received (index 0 is the launcher's own path).
            foreach (string argument in Environment.GetCommandLineArgs().Skip(1))
                startInfo.ArgumentList.Add(argument);

            try
            {
                using Process? game = Process.Start(startInfo);

                if (game == null)
                    return exit_code_launch_failed;

                game.WaitForExit();
                return game.ExitCode;
            }
            catch (Exception exception)
            {
                ShowErrorMessageBox(
                    $"The Peersu! game could not be started:{Environment.NewLine}{Environment.NewLine}{exception.Message}");
                return exit_code_launch_failed;
            }
        }

        /// <summary>
        /// Best-effort error dialog for the (unlikely) cases where the package is broken.
        /// Never throws: the exit code still reports the failure if the dialog can't be shown.
        /// </summary>
        private static void ShowErrorMessageBox(string message)
        {
            try
            {
                MessageBoxW(IntPtr.Zero, message, "Peersu!", 0x00000010); // MB_ICONERROR
            }
            catch
            {
                // ignore — the exit code reports the failure regardless.
            }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
    }
}
