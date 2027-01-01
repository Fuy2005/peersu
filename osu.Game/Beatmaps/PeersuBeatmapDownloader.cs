// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Threading.Tasks;
using osu.Framework.Bindables;
using osu.Framework.Logging;
using osu.Game.Database;
using osu.Game.Online.API;
using osu.Game.Online.API.Requests;
using osu.Game.Online.API.Requests.Responses;
using osu.Game.Overlays.Notifications;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Peersu!: beatmap downloader used by co-op sessions. Behaves exactly like the standard
    /// osu!lazer download pipeline (same request, mirror-chain fallback and import system) with two additions:
    /// <list type="number">
    /// <item><description>every successfully downloaded <c>.osz</c> is additionally persisted into the
    /// repository's <see cref="PeersuSongsFolder"/> — the only location co-op downloads write to;</description></item>
    /// <item><description><see cref="ImportFromPeersuSongsFolder"/> imports the folder's archives through the
    /// standard osu! import system on startup, so the game reads beatmaps from both the standard
    /// library and the co-op folder;</description></item>
    /// <item><description><see cref="ImportCompleted"/> is raised after a downloaded <c>.osz</c> finishes
    /// importing, letting co-op resolve the fresh set back to the host's chosen difficulty before gameplay;
    /// map-request starts can suppress Lazer notifications.</description></item>
    /// </list>
    /// </summary>
    public class PeersuBeatmapDownloader : ModelDownloader<BeatmapSetInfo, IBeatmapSetInfo>
    {
        private readonly BeatmapManager beatmapManager;
        private readonly IAPIProvider apiProvider;

        public readonly Bindable<bool> PreferNoVideo = new Bindable<bool>();

        /// <summary>
        /// Peersu!: raised on the import worker thread after a downloaded <c>.osz</c> has been imported into
        /// the local library (the set is now queryable). Co-op uses this to resolve a freshly downloaded map
        /// back to the host's chosen difficulty before starting gameplay. Subscribers must marshal to the
        /// update thread themselves.
        /// </summary>
        public event Action<IBeatmapSetInfo>? ImportCompleted;

        public event Action<int>? UpdateDownloadFailed;

        public PeersuBeatmapDownloader(BeatmapManager beatmapManager, IAPIProvider api)
            : base(beatmapManager, api)
        {
            this.beatmapManager = beatmapManager;
            apiProvider = api;

            // forward the base downloader's import-success hook as a public event
            ImportSucceeded += request => ImportCompleted?.Invoke(request.Model);
        }

        public override ArchiveDownloadRequest<IBeatmapSetInfo>? GetExistingDownload(IBeatmapSetInfo model)
            => CurrentDownloads.Find(r => r.Model.OnlineID == model.OnlineID);

        public void Download(IBeatmapSetInfo model, bool? noVideoOverride = null, bool showNotifications = true)
        {
            // safety net: never re-download a set that is already usable in the local library.
            if (model.OnlineID > 0
                && beatmapManager.QueryBeatmapSet(s => s.OnlineID == model.OnlineID && !s.DeletePending) != null)
            {
                if (showNotifications)
                    PostNotification?.Invoke(new SimpleNotification
                    {
                        Text = $@"{model.Metadata.Title} is already installed.",
                    });
                return;
            }

            startWithMirrorFallback(model, noVideoOverride ?? PreferNoVideo.Value, 0, showNotifications);
        }

        /// <summary>Looks up the current website version by difficulty ID.</summary>
        public void LookupOnlineBeatmapSet(int beatmapId, Action<APIBeatmapSet?> completed)
        {
            var request = new GetBeatmapSetRequest(beatmapId, BeatmapSetLookupType.BeatmapId);
            request.Success += result => completed(result);
            request.Failure += _ => completed(null);
            apiProvider.Queue(request);
        }

        /// <summary>
        /// Downloads the website's current archive and imports it as an update to the existing local set,
        /// replacing the older version through lazer's normal update importer.
        /// </summary>
        public bool DownloadAsUpdate(APIBeatmapSet onlineSet, bool showNotifications = true)
        {
            var existing = beatmapManager.QueryBeatmapSet(s => s.OnlineID == onlineSet.OnlineID && !s.DeletePending)
                                         ?.PerformRead(s => s.Detach());
            return startWithMirrorFallback(onlineSet, PreferNoVideo.Value, 0, showNotifications, existing, true);
        }

        /// <summary>
        /// Peersu: mirror-chain download identical to <see cref="BeatmapModelDownloader"/> — try each
        /// <see cref="BeatmapMirrorChain"/> mirror in turn until one succeeds.
        /// </summary>
        private bool startWithMirrorFallback(IBeatmapSetInfo model, bool noVideo, int mirrorIndex, bool showNotifications, BeatmapSetInfo? existingModel = null, bool isUpdate = false)
        {
            var request = new DownloadBeatmapSetRequest(model, noVideo)
            {
                MirrorIndex = mirrorIndex,
            };

            if (mirrorIndex + 1 < BeatmapMirrorChain.Mirrors.Length)
                request.Failure += _ => apiProvider.Schedule(() => startWithMirrorFallback(model, noVideo, mirrorIndex + 1, showNotifications, existingModel, isUpdate));
            else if (isUpdate)
                request.Failure += _ => UpdateDownloadFailed?.Invoke(model.OnlineID);

            // Peersu: persist the archive into the Peersu Songs folder. This handler is subscribed
            // before the base downloader's import handler, so events fire in order: the copy runs
            // while the temp file still exists, then the base importer consumes (and deletes) the
            // temp file — the folder copy survives as the persistent source.
            request.Success += filename => saveToPeersuSongsFolder(filename, model, showNotifications);

            return base.Download(request, existingModel, showNotifications);
        }

        private void saveToPeersuSongsFolder(string tempFile, IBeatmapSetInfo model, bool showNotifications)
        {
            try
            {
                if (!PeersuSongsFolder.EnsureExists())
                {
                    Logger.Log("Peersu! could not create the Peersu Songs folder — the downloaded beatmap will not be persisted there.", level: LogLevel.Verbose);
                    return;
                }

                string peersuFolder = PeersuSongsFolder.FolderPath;
                string downloadedFileName = Path.GetFileName(tempFile);

                string destination = model.OnlineID > 0
                    ? PeersuSongsFolder.GetPathForOnlineSet(model.OnlineID)
                    : Path.Combine(peersuFolder, downloadedFileName);

                File.Copy(tempFile, destination, true);

                Logger.Log($"Peersu! saved downloaded beatmap to {destination}.", level: LogLevel.Verbose);
            }
            catch (Exception ex)
            {
                if (showNotifications)
                    Logger.Error(ex, "Peersu! failed to save the downloaded beatmap into the Peersu Songs folder.");
                else
                    Logger.Log($"Peersu! failed to save the downloaded beatmap into the Peersu Songs folder: {ex}", LoggingTarget.Network, LogLevel.Error);
            }
        }

        /// <summary>
        /// Peersu: import every <c>.osz</c> found in the <see cref="PeersuSongsFolder"/> that is not
        /// already part of the local library, through the standard osu! import system (same code path
        /// as drag-and-drop / normal downloads). Archive files are matched against the library by
        /// their <c>&lt;online set id&gt;.osz</c> naming; anything else falls through to the importer's
        /// own duplicate detection. The folder's archives are never deleted — imports run against
        /// temporary copies.
        /// </summary>
        public void ImportFromPeersuSongsFolder()
        {
            string folder = PeersuSongsFolder.FolderPath;

            if (!Directory.Exists(folder))
                return;

            string[] files;

            try
            {
                files = Directory.GetFiles(folder, "*.osz");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Peersu! could not enumerate the Peersu Songs folder.");
                return;
            }

            if (files.Length == 0)
                return;

            Task.Factory.StartNew(async () =>
            {
                foreach (string file in files)
                {
                    try
                    {
                        string idPart = Path.GetFileNameWithoutExtension(file);

                        // skip archives whose online set is already usable in the local library.
                        if (int.TryParse(idPart, out int onlineSetId) && onlineSetId > 0
                            && beatmapManager.QueryBeatmapSet(s => s.OnlineID == onlineSetId && !s.DeletePending) != null)
                        {
                            continue;
                        }

                        // import a copy so the folder archive survives (the importer deletes its source file).
                        string importDirectory = Path.Combine(Path.GetTempPath(), @"osu\peersu-import");
                        Directory.CreateDirectory(importDirectory);

                        string tempCopy = Path.Combine(importDirectory, Path.GetFileName(file));
                        File.Copy(file, tempCopy, true);

                        await beatmapManager.Import(new[] { tempCopy }).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, $"Peersu! failed to import \"{Path.GetFileName(file)}\" from the Peersu Songs folder.");
                    }
                }
            }, TaskCreationOptions.LongRunning);
        }
    }
}
