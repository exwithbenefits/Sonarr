using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Instrumentation;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.DataAugmentation.Scene;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Datastore.Events;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.MediaFiles.Events;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.RootFolders;
using NzbDrone.Core.SeriesStats;
using NzbDrone.Core.Tv;
using NzbDrone.Core.Tv.Commands;
using NzbDrone.Core.Tv.Events;
using NzbDrone.Core.Validation;
using NzbDrone.Core.Validation.Paths;
using NzbDrone.SignalR;
using Sonarr.Http;
using Sonarr.Http.Extensions;
using Sonarr.Http.REST;
using Sonarr.Http.REST.Attributes;

namespace Sonarr.Api.V3.Series
{
    [V3ApiController]
    public class SeriesController : RestControllerWithSignalR<SeriesResource, NzbDrone.Core.Tv.Series>,
                                IHandle<EpisodeImportedEvent>,
                                IHandle<EpisodeFileDeletedEvent>,
                                IHandle<SeriesUpdatedEvent>,
                                IHandle<SeriesEditedEvent>,
                                IHandle<SeriesDeletedEvent>,
                                IHandle<SeriesRenamedEvent>,
                                IHandle<SeriesBulkEditedEvent>,
                                IHandle<MediaCoversUpdatedEvent>
    {
        private readonly ISeriesService _seriesService;
        private readonly IAddSeriesService _addSeriesService;
        private readonly ISeriesStatisticsService _seriesStatisticsService;
        private readonly ISceneMappingService _sceneMappingService;
        private readonly IMapCoversToLocal _coverMapper;
        private readonly IManageCommandQueue _commandQueueManager;
        private readonly IRootFolderService _rootFolderService;

        // Large libraries: a scheduled Refresh Series run touches tens of thousands of series and used to push
        // one SignalR message per series as it happened, several times per second for hours, which kept the
        // browser busy re-processing its full series list. Updates are now collected and sent in batches,
        // with repeated updates for the same series collapsed into one.
        private const int BroadcastBatchDelayMs = 2000;
        private static readonly Logger BroadcastLogger = NzbDroneLogger.GetLogger(typeof(SeriesController));
        private readonly ConcurrentDictionary<int, byte> _pendingBroadcasts = new ();
        private readonly object _broadcastTimerLock = new ();
        private Timer _broadcastTimer;
        private int _broadcastScheduled;

        public SeriesController(IBroadcastSignalRMessage signalRBroadcaster,
                            ISeriesService seriesService,
                            IAddSeriesService addSeriesService,
                            ISeriesStatisticsService seriesStatisticsService,
                            ISceneMappingService sceneMappingService,
                            IMapCoversToLocal coverMapper,
                            IManageCommandQueue commandQueueManager,
                            IRootFolderService rootFolderService,
                            RootFolderValidator rootFolderValidator,
                            MappedNetworkDriveValidator mappedNetworkDriveValidator,
                            SeriesPathValidator seriesPathValidator,
                            SeriesExistsValidator seriesExistsValidator,
                            SeriesAncestorValidator seriesAncestorValidator,
                            SystemFolderValidator systemFolderValidator,
                            QualityProfileExistsValidator qualityProfileExistsValidator,
                            RootFolderExistsValidator rootFolderExistsValidator,
                            SeriesFolderAsRootFolderValidator seriesFolderAsRootFolderValidator)
            : base(signalRBroadcaster)
        {
            _seriesService = seriesService;
            _addSeriesService = addSeriesService;
            _seriesStatisticsService = seriesStatisticsService;
            _sceneMappingService = sceneMappingService;

            _coverMapper = coverMapper;
            _commandQueueManager = commandQueueManager;
            _rootFolderService = rootFolderService;

            SharedValidator.RuleFor(s => s.Path).Cascade(CascadeMode.Stop)
                .IsValidPath()
                .SetValidator(rootFolderValidator)
                .SetValidator(mappedNetworkDriveValidator)
                .SetValidator(seriesPathValidator)
                .SetValidator(seriesAncestorValidator)
                .SetValidator(systemFolderValidator)
                .When(s => s.Path.IsNotNullOrWhiteSpace());

            PostValidator.RuleFor(s => s.Path).Cascade(CascadeMode.Stop)
                .NotEmpty()
                .IsValidPath()
                .When(s => s.RootFolderPath.IsNullOrWhiteSpace());
            PostValidator.RuleFor(s => s.RootFolderPath).Cascade(CascadeMode.Stop)
                .NotEmpty()
                .IsValidPath()
                .SetValidator(rootFolderExistsValidator)
                .SetValidator(seriesFolderAsRootFolderValidator)
                .When(s => s.Path.IsNullOrWhiteSpace());

            PutValidator.RuleFor(s => s.Path).Cascade(CascadeMode.Stop)
                .NotEmpty()
                .IsValidPath();

            SharedValidator.RuleFor(s => s.QualityProfileId).Cascade(CascadeMode.Stop)
                .ValidId()
                .SetValidator(qualityProfileExistsValidator);

            PostValidator.RuleFor(s => s.Title).NotEmpty();
            PostValidator.RuleFor(s => s.TvdbId).GreaterThan(0).SetValidator(seriesExistsValidator);
        }

        [HttpGet]
        [Produces("application/json")]
        public async Task<IActionResult> AllSeries(int? tvdbId, bool includeSeasonImages = false)
        {
            if (tvdbId.HasValue)
            {
                var seriesResources = new List<SeriesResource>();
                seriesResources.AddIfNotNull(_seriesService.FindByTvdbId(tvdbId.Value).ToResource(includeSeasonImages));

                MapCoversToLocal(seriesResources.ToArray());

                var seriesStats = seriesResources.Count > 0
                    ? _seriesStatisticsService.SeriesStatistics(seriesResources.Select(s => s.Id).ToList()).ToDictionary(x => x.SeriesId)
                    : new Dictionary<int, SeriesStatistics>();
                LinkSeriesStatistics(seriesResources, seriesStats);
                PopulateAlternateTitles(seriesResources);
                seriesResources.ForEach(LinkRootFolderPath);

                return new JsonResult(seriesResources);
            }

            var syncIOFeature = HttpContext.Features.Get<IHttpBodyControlFeature>();
            if (syncIOFeature != null)
            {
                syncIOFeature.AllowSynchronousIO = true;
            }

            Response.ContentType = "application/json";
            Response.StatusCode = 200;

            var jsonOptions = STJson.GetSerializerSettings();
            jsonOptions.WriteIndented = false;

            await using var writer = new Utf8JsonWriter(Response.Body, new JsonWriterOptions { Indented = false });
            writer.WriteStartArray();

            const int batchSize = 1000;
            var page = 1;
            var hasMore = true;

            while (hasMore)
            {
                var pagingSpec = new PagingSpec<NzbDrone.Core.Tv.Series>
                {
                    Page = page,
                    PageSize = batchSize,
                    SortKey = "Series.id",
                    SortDirection = SortDirection.Ascending
                };

                pagingSpec = _seriesService.Paged(pagingSpec);

                var seriesIds = pagingSpec.Records.Select(s => s.Id).ToList();
                var batchStats = _seriesStatisticsService.SeriesStatistics(seriesIds);
                var sdict = batchStats.ToDictionary(x => x.SeriesId);

                foreach (var series in pagingSpec.Records)
                {
                    var resource = series.ToResource(includeSeasonImages);
                    _coverMapper.ConvertToLocalUrls(resource.Id, resource.Images);
                    PopulateAlternateTitles(resource);
                    LinkRootFolderPath(resource);

                    if (sdict.TryGetValue(resource.Id, out var stats))
                    {
                        LinkSeriesStatistics(resource, stats);
                    }

                    JsonSerializer.Serialize(writer, resource, jsonOptions);
                }

                await writer.FlushAsync();
                await Response.Body.FlushAsync();

                hasMore = pagingSpec.Records.Count == batchSize;
                page++;
            }

            writer.WriteEndArray();
            await writer.FlushAsync();

            return new EmptyResult();
        }

        [HttpGet("paged")]
        [Produces("application/json")]
        public PagingResource<SeriesResource> GetSeriesPaged(
            [FromQuery] PagingRequestResource paging,
            bool includeSeasonImages = false,
            bool? monitored = null)
        {
            var pagingResource = new PagingResource<SeriesResource>(paging);
            var pagingSpec = pagingResource.MapToPagingSpec<SeriesResource, NzbDrone.Core.Tv.Series>(
                new HashSet<string>(global::System.StringComparer.OrdinalIgnoreCase)
                {
                    "sortTitle",
                    "status",
                    "network",
                    "added",
                    "Series.id"
                },
                "sortTitle",
                SortDirection.Ascending);

            if (monitored.HasValue)
            {
                pagingSpec.FilterExpressions.Add(v => v.Monitored == monitored.Value);
            }

            pagingSpec = _seriesService.Paged(pagingSpec);

            var seriesIds = pagingSpec.Records.Select(s => s.Id).ToList();
            var batchStats = _seriesStatisticsService.SeriesStatistics(seriesIds);
            var sdict = batchStats.ToDictionary(x => x.SeriesId);

            var records = new List<SeriesResource>(pagingSpec.Records.Count);

            foreach (var series in pagingSpec.Records)
            {
                var resource = series.ToResource(includeSeasonImages);
                _coverMapper.ConvertToLocalUrls(resource.Id, resource.Images);
                PopulateAlternateTitles(resource);
                LinkRootFolderPath(resource);

                if (sdict.TryGetValue(resource.Id, out var stats))
                {
                    LinkSeriesStatistics(resource, stats);
                }

                records.Add(resource);
            }

            return new PagingResource<SeriesResource>
            {
                Page = pagingSpec.Page,
                PageSize = pagingSpec.PageSize,
                SortDirection = pagingSpec.SortDirection,
                SortKey = pagingSpec.SortKey,
                TotalRecords = pagingSpec.TotalRecords,
                Records = records
            };
        }

        [NonAction]
        public override ActionResult<SeriesResource> GetResourceByIdWithErrorHandler(int id)
        {
            return base.GetResourceByIdWithErrorHandler(id);
        }

        [RestGetById]
        [Produces("application/json")]
        public ActionResult<SeriesResource> GetResourceByIdWithErrorHandler(int id, [FromQuery] bool includeSeasonImages = false)
        {
            try
            {
                return GetSeriesResourceById(id, includeSeasonImages);
            }
            catch (ModelNotFoundException)
            {
                return NotFound();
            }
        }

        protected override SeriesResource GetResourceById(int id)
        {
            var includeSeasonImages = Request?.GetBooleanQueryParameter("includeSeasonImages", false) ?? false;

            // Parse IncludeImages and use it
            return GetSeriesResourceById(id, includeSeasonImages);
        }

        private SeriesResource GetSeriesResourceById(int id, bool includeSeasonImages = false)
        {
            var series = _seriesService.GetSeries(id);

            // Parse IncludeImages and use it
            return GetSeriesResource(series, includeSeasonImages);
        }

        [RestPostById]
        [Consumes("application/json")]
        [Produces("application/json")]
        public ActionResult<SeriesResource> AddSeries([FromBody] SeriesResource seriesResource)
        {
            var series = _addSeriesService.AddSeries(seriesResource.ToModel());

            return Created(series.Id);
        }

        [RestPutById]
        [Consumes("application/json")]
        [Produces("application/json")]
        public ActionResult<SeriesResource> UpdateSeries([FromBody] SeriesResource seriesResource, [FromQuery] bool moveFiles = false)
        {
            var series = _seriesService.GetSeries(seriesResource.Id);

            if (moveFiles)
            {
                var sourcePath = series.Path;
                var destinationPath = seriesResource.Path;

                _commandQueueManager.Push(new MoveSeriesCommand
                {
                    SeriesId = series.Id,
                    SourcePath = sourcePath,
                    DestinationPath = destinationPath
                }, trigger: CommandTrigger.Manual);
            }

            var model = seriesResource.ToModel(series);

            _seriesService.UpdateSeries(model);

            BroadcastResourceChange(ModelAction.Updated, seriesResource);

            return Accepted(seriesResource.Id);
        }

        [RestDeleteById]
        public void DeleteSeries(int id, bool deleteFiles = false, bool addImportListExclusion = false)
        {
            _seriesService.DeleteSeries(new List<int> { id }, deleteFiles, addImportListExclusion);
        }

        private SeriesResource GetSeriesResource(NzbDrone.Core.Tv.Series series, bool includeSeasonImages)
        {
            if (series == null)
            {
                return null;
            }

            var resource = series.ToResource(includeSeasonImages);
            MapCoversToLocal(resource);
            FetchAndLinkSeriesStatistics(resource);
            PopulateAlternateTitles(resource);
            LinkRootFolderPath(resource);

            return resource;
        }

        private void MapCoversToLocal(params SeriesResource[] series)
        {
            foreach (var seriesResource in series)
            {
                _coverMapper.ConvertToLocalUrls(seriesResource.Id, seriesResource.Images);
            }
        }

        private void FetchAndLinkSeriesStatistics(SeriesResource resource)
        {
            LinkSeriesStatistics(resource, _seriesStatisticsService.SeriesStatistics(resource.Id));
        }

        private void LinkSeriesStatistics(List<SeriesResource> resources, Dictionary<int, SeriesStatistics> seriesStatistics)
        {
            foreach (var series in resources)
            {
                if (seriesStatistics.TryGetValue(series.Id, out var stats))
                {
                    LinkSeriesStatistics(series, stats);
                }
            }
        }

        private void LinkSeriesStatistics(SeriesResource resource, SeriesStatistics seriesStatistics)
        {
            // Only set last aired from statistics if it's missing from the series itself
            resource.LastAired ??= seriesStatistics.LastAired;

            resource.PreviousAiring = seriesStatistics.PreviousAiring;
            resource.NextAiring = seriesStatistics.NextAiring;
            resource.Statistics = seriesStatistics.ToResource(resource.Seasons);

            if (seriesStatistics.SeasonStatistics != null)
            {
                foreach (var season in resource.Seasons)
                {
                    season.Statistics = seriesStatistics.SeasonStatistics.SingleOrDefault(s => s.SeasonNumber == season.SeasonNumber).ToResource();
                }
            }
        }

        private void PopulateAlternateTitles(List<SeriesResource> resources)
        {
            foreach (var resource in resources)
            {
                PopulateAlternateTitles(resource);
            }
        }

        private void PopulateAlternateTitles(SeriesResource resource)
        {
            var mappings = _sceneMappingService.FindByTvdbId(resource.TvdbId);

            if (mappings == null)
            {
                return;
            }

            resource.AlternateTitles = mappings.ConvertAll(AlternateTitleResourceMapper.ToResource);
        }

        private void LinkRootFolderPath(SeriesResource resource)
        {
            resource.RootFolderPath = _rootFolderService.GetBestRootFolderPath(resource.Path);
        }

        [NonAction]
        public void Handle(EpisodeImportedEvent message)
        {
            QueueSeriesBroadcast(message.ImportedEpisode.SeriesId);
        }

        [NonAction]
        public void Handle(EpisodeFileDeletedEvent message)
        {
            if (message.Reason == DeleteMediaFileReason.Upgrade)
            {
                return;
            }

            QueueSeriesBroadcast(message.EpisodeFile.SeriesId);
        }

        [NonAction]
        public void Handle(SeriesUpdatedEvent message)
        {
            QueueSeriesBroadcast(message.Series.Id);
        }

        [NonAction]
        public void Handle(SeriesEditedEvent message)
        {
            var resource = GetSeriesResource(message.Series, false);
            resource.EpisodesChanged = message.EpisodesChanged;
            BroadcastResourceChange(ModelAction.Updated, resource);
        }

        [NonAction]
        public void Handle(SeriesDeletedEvent message)
        {
            foreach (var series in message.Series)
            {
                BroadcastResourceChange(ModelAction.Deleted, GetSeriesResource(series, false));
            }
        }

        [NonAction]
        public void Handle(SeriesRenamedEvent message)
        {
            QueueSeriesBroadcast(message.Series.Id);
        }

        [NonAction]
        public void Handle(SeriesBulkEditedEvent message)
        {
            foreach (var series in message.Series)
            {
                BroadcastResourceChange(ModelAction.Updated, GetSeriesResource(series, false));
            }
        }

        [NonAction]
        public void Handle(MediaCoversUpdatedEvent message)
        {
            if (message.Updated)
            {
                QueueSeriesBroadcast(message.Series.Id);
            }
        }

        private void QueueSeriesBroadcast(int seriesId)
        {
            _pendingBroadcasts.TryAdd(seriesId, 0);

            if (Interlocked.CompareExchange(ref _broadcastScheduled, 1, 0) != 0)
            {
                return;
            }

            lock (_broadcastTimerLock)
            {
                _broadcastTimer ??= new Timer(_ => FlushSeriesBroadcasts(), null, Timeout.Infinite, Timeout.Infinite);
                _broadcastTimer.Change(BroadcastBatchDelayMs, Timeout.Infinite);
            }
        }

        private void FlushSeriesBroadcasts()
        {
            // Reset first so anything queued while flushing schedules another flush.
            Interlocked.Exchange(ref _broadcastScheduled, 0);

            foreach (var seriesId in _pendingBroadcasts.Keys.ToList())
            {
                _pendingBroadcasts.TryRemove(seriesId, out _);

                try
                {
                    BroadcastResourceChange(ModelAction.Updated, seriesId);
                }
                catch (ModelNotFoundException)
                {
                    // Deleted before the batch went out; the delete was broadcast already.
                }
                catch (Exception ex)
                {
                    // Never let this escape: an unhandled exception on a timer thread kills the process.
                    BroadcastLogger.Warn(ex, "Failed to broadcast update for series {0}", seriesId);
                }
            }
        }
    }
}
