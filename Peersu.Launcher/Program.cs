// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace Peersu.Launcher
{
    /// <summary>
    /// Peersu!: entry point of the packaged release (<c>dist\peersu!\peersu!.exe</c>).
    /// Checks GitHub Releases for a newer version before launch, updates <c>bin\</c> (and
    /// the launcher exe itself when present) if the latest tag doesn't match <c>version.txt</c>,
    /// then starts <c>bin\osu!.exe</c> and forwards every command-line argument to it.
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

        /// <summary>File next to the launcher storing the currently installed GitHub release tag.</summary>
        private const string version_file_name = "version.txt";

        /// <summary>GitHub API endpoint returning the latest published release for this repo.</summary>
        private const string latest_release_api_url = "https://api.github.com/repos/Fuy2005/peersu/releases/latest";

        private static readonly TimeSpan metadata_timeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan download_timeout = TimeSpan.FromMinutes(5);

        private static int Main()
        {
            CleanupOldLauncher();
            TryUpdateFromGitHub().GetAwaiter().GetResult();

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

        private static void CleanupOldLauncher()
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exePath))
                    return;

                string oldExePath = exePath + ".old";
                if (File.Exists(oldExePath))
                    File.Delete(oldExePath);
            }
            catch
            {
                // Best-effort cleanup only.
            }
        }

        private static async Task TryUpdateFromGitHub()
        {
            string? tempZipPath = null;
            string? tempExtractDir = null;

            try
            {
                string baseDir = AppContext.BaseDirectory;
                string versionPath = Path.Combine(baseDir, version_file_name);
                string localVersion = File.Exists(versionPath)
                    ? File.ReadAllText(versionPath).Trim()
                    : string.Empty;

                using var metadataClient = new HttpClient { Timeout = metadata_timeout };
                metadataClient.DefaultRequestHeaders.UserAgent.ParseAdd("peersu-launcher");

                using HttpResponseMessage response = await metadataClient.GetAsync(latest_release_api_url).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return;

                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;

                if (!root.TryGetProperty("tag_name", out JsonElement tagElement))
                    return;

                string? latestTag = tagElement.GetString()?.Trim();
                if (string.IsNullOrEmpty(latestTag))
                    return;

                if (VersionsMatch(localVersion, latestTag))
                    return;

                string? downloadUrl = FindZipAssetUrl(root);
                if (string.IsNullOrEmpty(downloadUrl))
                    return;

                tempZipPath = Path.Combine(Path.GetTempPath(), $"peersu-update-{Guid.NewGuid():N}.zip");
                tempExtractDir = Path.Combine(Path.GetTempPath(), $"peersu-extract-{Guid.NewGuid():N}");

                using var downloadClient = new HttpClient { Timeout = download_timeout };
                downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("peersu-launcher");

                await using (Stream remoteStream = await downloadClient.GetStreamAsync(downloadUrl).ConfigureAwait(false))
                await using (FileStream localFile = File.Create(tempZipPath))
                {
                    await remoteStream.CopyToAsync(localFile).ConfigureAwait(false);
                }

                ZipFile.ExtractToDirectory(tempZipPath, tempExtractDir, overwriteFiles: true);

                string? extractedPackageRoot = FindExtractedPackageRoot(tempExtractDir);
                if (extractedPackageRoot == null)
                    return;

                string extractedBinDir = Path.Combine(extractedPackageRoot, game_folder_name);
                string targetBinDir = Path.Combine(baseDir, game_folder_name);
                string backupBinDir = Path.Combine(baseDir, game_folder_name + ".old");

                if (Directory.Exists(backupBinDir))
                    Directory.Delete(backupBinDir, recursive: true);

                bool hadExistingBin = Directory.Exists(targetBinDir);
                if (hadExistingBin)
                    Directory.Move(targetBinDir, backupBinDir);

                try
                {
                    Directory.Move(extractedBinDir, targetBinDir);
                }
                catch
                {
                    if (hadExistingBin && Directory.Exists(backupBinDir) && !Directory.Exists(targetBinDir))
                        Directory.Move(backupBinDir, targetBinDir);
                    throw;
                }

                if (Directory.Exists(backupBinDir))
                {
                    try
                    {
                        Directory.Delete(backupBinDir, recursive: true);
                    }
                    catch
                    {
                        // Non-fatal: the new bin\ is already in place.
                    }
                }

                // Update launcher exe itself if included in the release zip (Windows allows renaming a running exe).
                string extractedLauncher = Path.Combine(extractedPackageRoot, "peersu!.exe");
                string? currentExePath = Environment.ProcessPath;
                if (File.Exists(extractedLauncher) && !string.IsNullOrEmpty(currentExePath))
                {
                    try
                    {
                        string oldExePath = currentExePath + ".old";
                        if (File.Exists(oldExePath))
                            File.Delete(oldExePath);

                        File.Move(currentExePath, oldExePath);
                        File.Copy(extractedLauncher, currentExePath, overwrite: true);
                    }
                    catch
                    {
                        // Non-fatal: bin\ is already updated.
                    }
                }

                File.WriteAllText(versionPath, latestTag);
            }
            catch
            {
                // Fail silently and proceed to launch the existing local build.
            }
            finally
            {
                TryDeleteFile(tempZipPath);
                TryDeleteDirectory(tempExtractDir);
            }
        }

        private static bool VersionsMatch(string localVersion, string latestTag)
        {
            if (string.IsNullOrWhiteSpace(localVersion) || string.IsNullOrWhiteSpace(latestTag))
                return false;

            string normLocal = localVersion.Trim().TrimStart('v', 'V');
            string normLatest = latestTag.Trim().TrimStart('v', 'V');

            return string.Equals(normLocal, normLatest, StringComparison.OrdinalIgnoreCase);
        }

        private static string? FindZipAssetUrl(JsonElement releaseRoot)
        {
            if (!releaseRoot.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array)
                return null;

            string? fallbackUrl = null;

            foreach (JsonElement asset in assets.EnumerateArray())
            {
                if (!asset.TryGetProperty("name", out JsonElement nameElement) ||
                    !asset.TryGetProperty("browser_download_url", out JsonElement urlElement))
                {
                    continue;
                }

                string? name = nameElement.GetString();
                string? url = urlElement.GetString();

                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url))
                    continue;

                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (name.Contains("peersu", StringComparison.OrdinalIgnoreCase))
                    return url;

                fallbackUrl ??= url;
            }

            return fallbackUrl;
        }

        private static string? FindExtractedPackageRoot(string extractDir)
        {
            if (Directory.Exists(Path.Combine(extractDir, game_folder_name)))
                return extractDir;

            foreach (string subDir in Directory.EnumerateDirectories(extractDir))
            {
                if (Directory.Exists(Path.Combine(subDir, game_folder_name)))
                    return subDir;
            }

            return null;
        }

        private static void TryDeleteFile(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private static void TryDeleteDirectory(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return;

            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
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
