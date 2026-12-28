// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Humanizer;
using osu.Framework.Logging;
using osu.Game.Extensions;
using osu.Game.Localisation;
using osu.Game.Online.API;
using osu.Game.Overlays.Dialog;
using osu.Game.Overlays.Notifications;

namespace osu.Game.Database
{
    public abstract partial class ModelDownloader<TModel, T> : IModelDownloader<T>
        where TModel : class, IHasGuidPrimaryKey, ISoftDelete, IEquatable<TModel>, T
        where T : class
    {
        public Action<Notification>? PostNotification { protected get; set; }

        public Action<PopupDialog>? PresentDialog { protected get; set; }

        public event Action<ArchiveDownloadRequest<T>>? DownloadBegan;

        public event Action<ArchiveDownloadRequest<T>>? DownloadFailed;

        /// <summary>
        /// Peersu!: invoked on the import worker thread immediately after a download's import completes
        /// successfully (the model is now queryable in the local store). Derived downloaders that need to
        /// react to import completion (e.g. Peersu resolving a freshly downloaded co-op map) set this; it is
        /// null by default, so existing behaviour is unchanged.
        /// </summary>
        protected Action<ArchiveDownloadRequest<T>>? ImportSucceeded;

        private readonly IModelImporter<TModel> importer;
        private readonly IAPIProvider? api;

        protected readonly List<ArchiveDownloadRequest<T>> CurrentDownloads = new List<ArchiveDownloadRequest<T>>();

        protected ModelDownloader(IModelImporter<TModel> importer, IAPIProvider? api)
        {
            this.importer = importer;
            this.api = api;
        }

        protected bool Download(ArchiveDownloadRequest<T> request, TModel? originalModel, bool showNotifications = true)
        {
            if (!canDownload(request.Model)) return false;

            Action<Notification>? postNotification = showNotifications ? PostNotification : null;

            DownloadNotification notification = new DownloadNotification
            {
                Text = NotificationsStrings.Downloading(request.Model.GetDisplayString()),
            };

            request.DownloadProgressed += progress =>
            {
                notification.State = ProgressNotificationState.Active;
                notification.Progress = progress;
            };

            request.Success += filename =>
            {
                Task.Factory.StartNew(async () =>
                {
                    bool importSuccessful = false;

                    try
                    {
                        if (originalModel != null)
                            importSuccessful = (await importer.ImportAsUpdate(notification, new ImportTask(filename), originalModel).ConfigureAwait(false)) != null;
                        else
                            importSuccessful = (await importer.Import(notification, new[] { new ImportTask(filename) }).ConfigureAwait(false)).Any();
                    }
                    finally
                    {
                        // for now a failed import will be marked as a failed download for simplicity.
                        if (!importSuccessful)
                            DownloadFailed?.Invoke(request);
                        else
                            ImportSucceeded?.Invoke(request);

                        CurrentDownloads.Remove(request);
                    }
                }, TaskCreationOptions.LongRunning);
            };

            request.Failure += triggerFailure;

            notification.CancelRequested += () =>
            {
                request.Cancel();
                return true;
            };

            CurrentDownloads.Add(request);
            postNotification?.Invoke(notification);

            api?.PerformAsync(request);

            DownloadBegan?.Invoke(request);
            return true;

            void triggerFailure(Exception error)
            {
                CurrentDownloads.Remove(request);

                DownloadFailed?.Invoke(request);

                notification.State = ProgressNotificationState.Cancelled;

                if (!(error is OperationCanceledException))
                {
                    if (error is WebException webException && webException.Message == @"TooManyRequests")
                    {
                        notification.Close(false);
                        postNotification?.Invoke(new TooManyDownloadsNotification());
                    }
                    else if (showNotifications)
                        Logger.Error(error, $"{importer.HumanisedModelName.Titleize()} download failed!");
                    else
                        Logger.Log($"{importer.HumanisedModelName.Titleize()} download failed: {error}", LoggingTarget.Network, LogLevel.Error);
                }
            }
        }

        public abstract ArchiveDownloadRequest<T>? GetExistingDownload(T model);

        private bool canDownload(T model) => GetExistingDownload(model) == null && api != null;

        private partial class DownloadNotification : ProgressNotification
        {
            protected override Notification CreateCompletionNotification() => new SilencedProgressCompletionNotification
            {
                Activated = CompletionClickAction,
                Text = CompletionText
            };

            private partial class SilencedProgressCompletionNotification : ProgressCompletionNotification
            {
                public SilencedProgressCompletionNotification()
                {
                    IsImportant = false;
                }
            }
        }
    }
}
