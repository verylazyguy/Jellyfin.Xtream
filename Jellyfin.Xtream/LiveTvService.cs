// Copyright (C) 2022  Kevin Jilissen

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Client;
using Jellyfin.Xtream.Client.Models;
using Jellyfin.Xtream.Service;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream;

/// <summary>
/// Class LiveTvService.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="LiveTvService"/> class.
/// </remarks>
/// <param name="appHost">Instance of the <see cref="IServerApplicationHost"/> interface.</param>
/// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
/// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
/// <param name="memoryCache">Instance of the <see cref="IMemoryCache"/> interface.</param>
/// <param name="xtreamClient">Instance of the <see cref="IXtreamClient"/> interface.</param>
/// <param name="library">The library manager.</param>
/// <param name="timerStore">The timer store.</param>
/// <param name="recordingScheduler">The recording scheduler.</param>
public class LiveTvService(IServerApplicationHost appHost, IHttpClientFactory httpClientFactory, ILogger<LiveTvService> logger, IMemoryCache memoryCache, IXtreamClient xtreamClient, ILibraryManager library, TimerStore timerStore, RecordingScheduler recordingScheduler) : ILiveTvService, ISupportsDirectStreamProvider
{
    /// <inheritdoc />
    public string Name => "Xtream Live";

    /// <inheritdoc />
    public string HomePageUrl => string.Empty;

    /// <inheritdoc />
    public async Task<IEnumerable<ChannelInfo>> GetChannelsAsync(CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        List<ChannelInfo> items = [];
        foreach (StreamInfo channel in await plugin.StreamService.GetLiveStreamsWithOverrides(cancellationToken).ConfigureAwait(false))
        {
            ParsedName parsed = StreamService.ParseName(channel.Name);
            bool renamed = plugin.Configuration.LiveTvOverrides.TryGetValue(channel.StreamId, out Configuration.ChannelOverrides? overrides) && !string.IsNullOrEmpty(overrides?.Name);
            string streamUrl = plugin.StreamService.GetMediaSourceInfo(StreamType.Live, channel.StreamId).Path;
            items.Add(new ChannelInfo()
            {
                Id = StreamService.ToGuid(StreamService.LiveTvPrefix, channel.StreamId, 0, 0).ToString(),
                Number = channel.Num.ToString(CultureInfo.InvariantCulture),
                ImageUrl = channel.StreamIcon,
                Name = renamed ? parsed.Title : StreamService.StripUsaPrefix(parsed.Title),
                Tags = [.. parsed.Tags, streamUrl],
            });
        }

        return items;
    }

    /// <inheritdoc />
    public Task CancelTimerAsync(string timerId, CancellationToken cancellationToken)
    {
        recordingScheduler.CancelRecording(timerId);
        if (timerStore.TryGetTimer(timerId, out TimerInfo? timer) && timer is not null)
        {
            timer.Status = MediaBrowser.Model.LiveTv.RecordingStatus.Cancelled;
            timerStore.UpsertTimer(timer);
        }

        timerStore.RemoveTimer(timerId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task CreateTimerAsync(TimerInfo info, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(info.ProgramId)
            && timerStore.TryGetTimerByProgramId(info.ProgramId, out TimerInfo? existing)
            && existing is not null
            && existing.Status is not MediaBrowser.Model.LiveTv.RecordingStatus.Cancelled
                and not MediaBrowser.Model.LiveTv.RecordingStatus.Completed
                and not MediaBrowser.Model.LiveTv.RecordingStatus.Error)
        {
            logger.LogInformation("Timer already exists for program {ProgramId} ({TimerId}, {Status})", info.ProgramId, existing.Id, existing.Status);
            recordingScheduler.NotifyTimersChanged();
            return Task.CompletedTask;
        }

        TimerInfo? slot = timerStore.GetTimers().FirstOrDefault(timer =>
            string.Equals(timer.ChannelId, info.ChannelId, StringComparison.OrdinalIgnoreCase)
            && timer.StartDate != default
            && Math.Abs((timer.StartDate - info.StartDate).TotalMinutes) < 2
            && timer.Status is MediaBrowser.Model.LiveTv.RecordingStatus.New or MediaBrowser.Model.LiveTv.RecordingStatus.InProgress);
        if (slot is not null)
        {
            if (!string.IsNullOrEmpty(info.ProgramId))
            {
                slot.ProgramId = info.ProgramId;
            }

            if (!string.IsNullOrEmpty(info.SeriesTimerId))
            {
                slot.SeriesTimerId = info.SeriesTimerId;
                slot.IsSeries = true;
            }

            if (!string.IsNullOrEmpty(info.ShowId))
            {
                slot.ShowId = info.ShowId;
            }

            string name = SeriesName(info.Name);
            if (name.Length > 0)
            {
                slot.Name = name;
            }

            timerStore.UpsertTimer(slot);
            logger.LogInformation("Timer already scheduled {TimerId} {Name} program {ProgramId} start {Start}", slot.Id, slot.Name, slot.ProgramId, slot.StartDate);
            recordingScheduler.NotifyTimersChanged();
            return Task.CompletedTask;
        }

        if (string.IsNullOrEmpty(info.Id))
        {
            info.Id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        }

        if (string.IsNullOrWhiteSpace(info.Name))
        {
            info.Name = "Unknown";
        }

        info.Status = MediaBrowser.Model.LiveTv.RecordingStatus.New;
        if (!info.IsMovie)
        {
            info.IsSeries = true;
            if (string.IsNullOrEmpty(info.ShowId) && !string.IsNullOrEmpty(info.Name))
            {
                info.ShowId = StreamService.GetShowId(info.Name);
            }
        }

        timerStore.UpsertTimer(info);
        logger.LogInformation("Created timer {TimerId} for {Name} on channel {ChannelId}", info.Id, info.Name, info.ChannelId);
        recordingScheduler.NotifyTimersChanged();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IEnumerable<TimerInfo>> GetTimersAsync(CancellationToken cancellationToken)
    {
        recordingScheduler.NotifyTimersChanged();
        return Task.FromResult<IEnumerable<TimerInfo>>(timerStore.GetTimers());
    }

    /// <inheritdoc />
    public Task<IEnumerable<SeriesTimerInfo>> GetSeriesTimersAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult<IEnumerable<SeriesTimerInfo>>(timerStore.GetSeriesTimers());
    }

    /// <inheritdoc />
    public async Task CreateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(info.Id))
        {
            info.Id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        }

        FillFromProgram(info);
        info.RecordAnyChannel = false;
        if (!string.IsNullOrEmpty(info.Name))
        {
            info.SeriesId = StreamService.GetShowId(info.Name);
        }

        timerStore.UpsertSeriesTimer(info);
        logger.LogInformation(
            "Created series timer {SeriesTimerId} for {Name} channel {ChannelId} start {Start} program {ProgramId}",
            info.Id,
            info.Name,
            info.ChannelId,
            info.StartDate,
            info.ProgramId);
        if (info.StartDate != default && !string.IsNullOrEmpty(info.ChannelId))
        {
            await CreateTimerAsync(
                new TimerInfo
                {
                    ChannelId = info.ChannelId,
                    EndDate = info.EndDate == default ? info.StartDate.AddHours(1) : info.EndDate,
                    Id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
                    IsSeries = true,
                    Name = string.IsNullOrWhiteSpace(info.Name) ? "Unknown" : info.Name,
                    Overview = info.Overview,
                    PostPaddingSeconds = info.PostPaddingSeconds,
                    PrePaddingSeconds = info.PrePaddingSeconds,
                    ProgramId = info.ProgramId,
                    SeriesId = info.SeriesId,
                    SeriesTimerId = info.Id,
                    ShowId = info.SeriesId,
                    StartDate = info.StartDate,
                    Status = MediaBrowser.Model.LiveTv.RecordingStatus.New,
                },
                cancellationToken).ConfigureAwait(false);
        }

        _ = ExpandSeriesTimerAsync(info, CancellationToken.None);
        recordingScheduler.NotifyTimersChanged();
    }

    /// <inheritdoc />
    public Task UpdateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(info.Name))
        {
            info.SeriesId = StreamService.GetShowId(info.Name);
        }

        timerStore.UpsertSeriesTimer(info);
        recordingScheduler.NotifyTimersChanged();
        _ = ExpandSeriesTimerAsync(info, CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task UpdateTimerAsync(TimerInfo updatedTimer, CancellationToken cancellationToken)
    {
        timerStore.UpsertTimer(updatedTimer);
        return Task.CompletedTask;
    }

    private async Task ExpandSeriesTimerAsync(SeriesTimerInfo series, CancellationToken cancellationToken)
    {
        try
        {
        if (!string.IsNullOrEmpty(series.ChannelId))
        {
            foreach (TimerInfo extra in timerStore.GetTimers())
            {
                if (string.Equals(extra.SeriesTimerId, series.Id, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(extra.ChannelId, series.ChannelId, StringComparison.OrdinalIgnoreCase))
                {
                    recordingScheduler.CancelRecording(extra.Id);
                    timerStore.RemoveTimer(extra.Id);
                }
            }
        }

        foreach (ChannelInfo channel in await GetChannelsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(series.ChannelId)
                && !string.Equals(channel.Id, series.ChannelId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IEnumerable<ProgramInfo> programs = await GetProgramsAsync(
                channel.Id,
                DateTime.UtcNow.AddHours(-2),
                DateTime.UtcNow.AddDays(14),
                cancellationToken).ConfigureAwait(false);

            foreach (ProgramInfo program in programs)
            {
                if (!ProgramMatchesSeries(series, program))
                {
                    continue;
                }

                if (series.RecordNewOnly && program.IsRepeat)
                {
                    continue;
                }

                if (series.Days is { Count: > 0 }
                    && !series.Days.Contains(program.StartDate.ToUniversalTime().DayOfWeek))
                {
                    continue;
                }

                TimerInfo episode = new()
                {
                    ChannelId = program.ChannelId,
                    EndDate = program.EndDate,
                    EpisodeTitle = program.EpisodeTitle,
                    Id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
                    IsSeries = true,
                    Name = program.Name,
                    Overview = program.Overview,
                    PostPaddingSeconds = series.PostPaddingSeconds,
                    PrePaddingSeconds = series.PrePaddingSeconds,
                    ProgramId = program.Id,
                    SeriesId = series.SeriesId,
                    SeriesTimerId = series.Id,
                    ShowId = program.ShowId,
                    StartDate = program.StartDate,
                    Status = MediaBrowser.Model.LiveTv.RecordingStatus.New,
                };

                await CreateTimerAsync(episode, cancellationToken).ConfigureAwait(false);
            }
        }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to expand series timer {SeriesTimerId} {Name}", series.Id, series.Name);
        }
    }

    private static bool ProgramMatchesSeries(SeriesTimerInfo series, ProgramInfo program)
    {
        string seriesName = SeriesName(series.Name);
        string programName = SeriesName(program.Name);
        if (seriesName.Length > 0 && string.Equals(seriesName, programName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrEmpty(series.SeriesId)
            && !string.IsNullOrEmpty(program.ShowId)
            && string.Equals(series.SeriesId, program.ShowId, StringComparison.OrdinalIgnoreCase);
    }

    private static string SeriesName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        string trimmed = name.Trim();
        return trimmed.StartsWith("Live: ", StringComparison.OrdinalIgnoreCase)
            ? trimmed["Live: ".Length..].Trim()
            : trimmed;
    }

    private void FillFromProgram(SeriesTimerInfo info)
    {
        if (string.IsNullOrEmpty(info.ProgramId) || !Guid.TryParse(info.ProgramId, out Guid programId))
        {
            return;
        }

        if (library.GetItemById(programId) is not LiveTvProgram program)
        {
            return;
        }

        if (info.StartDate == default)
        {
            info.StartDate = program.StartDate;
        }

        if (info.EndDate == default && program.EndDate.HasValue)
        {
            info.EndDate = program.EndDate.Value;
        }

        if (string.IsNullOrEmpty(info.ChannelId) && program.ChannelId != Guid.Empty)
        {
            BaseItem? channel = library.GetItemById(program.ChannelId);
            if (!string.IsNullOrEmpty(channel?.ExternalId))
            {
                info.ChannelId = channel.ExternalId;
            }
        }

        if (!string.IsNullOrEmpty(program.ExternalId))
        {
            info.ProgramId = program.ExternalId;
        }

        string name = SeriesName(program.Name);
        if (name.Length > 0)
        {
            info.Name = name;
        }
    }

    /// <inheritdoc />
    public Task CancelSeriesTimerAsync(string timerId, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        SeriesTimerInfo? series = timerStore.GetSeriesTimers().FirstOrDefault(item =>
            string.Equals(item.Id, timerId, StringComparison.OrdinalIgnoreCase));
        if (series is null)
        {
            logger.LogWarning("Xtream series timer {TimerId} was not found", timerId);
        }

        foreach (TimerInfo timer in timerStore.GetTimers().ToList())
        {
            bool child = string.Equals(timer.SeriesTimerId, timerId, StringComparison.OrdinalIgnoreCase)
                || (series is not null && string.Equals(timer.SeriesTimerId, series.Id, StringComparison.OrdinalIgnoreCase));
            if (!child)
            {
                continue;
            }

            recordingScheduler.CancelRecording(timer.Id);
            timerStore.RemoveTimer(timer.Id);
        }

        if (series is not null)
        {
            timerStore.RemoveSeriesTimer(series.Id);
        }
        else
        {
            timerStore.RemoveSeriesTimer(timerId);
        }

        logger.LogInformation("Cancelled Xtream series timer {TimerId}", series?.Id ?? timerId);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken)
    {
        return Task.FromResult(new List<MediaSourceInfo> { LiveSource(channelId, false), LiveSource(channelId, true) });
    }

    /// <inheritdoc />
    public Task<MediaSourceInfo> GetChannelStream(string channelId, string streamId, CancellationToken cancellationToken)
    {
        return Task.FromResult(LiveSource(channelId, false));
    }

    private MediaSourceInfo LiveSource(string channelId, bool hls)
    {
        Guid guid = Guid.Parse(channelId);
        StreamService.FromGuid(guid, out int prefix, out int streamId, out int _, out int _);
        if (prefix != StreamService.LiveTvPrefix)
        {
            throw new ArgumentException("Unsupported channel");
        }

        MediaSourceInfo source = Plugin.Instance.StreamService.GetMediaSourceInfo(StreamType.Live, streamId, restream: true);
        source.SupportsTranscoding = true;
        source.IsInfiniteStream = true;
        source.Container = "ts";
        TimerInfo? recording = timerStore.GetTimers().FirstOrDefault(timer =>
            timer.Status == MediaBrowser.Model.LiveTv.RecordingStatus.InProgress
            && string.Equals(timer.ChannelId, channelId, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(timer.RecordingPath)
            && File.Exists(timer.RecordingPath));
        if (recording is not null)
        {
            source.Path = appHost.GetSmartApiUrl(System.Net.IPAddress.Any).TrimEnd('/') + "/Xtream/Timeshift/" + channelId;
            source.Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http;
            source.RequiresOpening = false;
            source.RequiresClosing = false;
            source.SupportsDirectPlay = true;
            source.SupportsDirectStream = true;
            source.SupportsProbing = true;
        }
        else if (hls)
        {
            source.Id += "-hls";
            source.Name = "HLS";
            source.Container = "hls";
        }

        return source;
    }

    /// <inheritdoc />
    public Task CloseLiveStream(string id, CancellationToken cancellationToken)
    {
        logger.LogInformation("Closing livestream {ChannelId}", id);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<SeriesTimerInfo> GetNewTimerDefaultsAsync(CancellationToken cancellationToken, ProgramInfo? program = null)
    {
        return Task.FromResult(new SeriesTimerInfo
        {
            PostPaddingSeconds = 120,
            PrePaddingSeconds = 120,
            RecordAnyChannel = false,
            RecordAnyTime = true,
            RecordNewOnly = false
        });
    }

    /// <inheritdoc />
    public async Task<IEnumerable<ProgramInfo>> GetProgramsAsync(string channelId, DateTime startDateUtc, DateTime endDateUtc, CancellationToken cancellationToken)
    {
        Guid guid = Guid.Parse(channelId);
        StreamService.FromGuid(guid, out int prefix, out int streamId, out int _, out int _);
        if (prefix != StreamService.LiveTvPrefix)
        {
            throw new ArgumentException("Unsupported channel");
        }

        string key = $"xtream-epg-{channelId}";
        ICollection<ProgramInfo>? items = null;
        if (memoryCache.TryGetValue(key, out ICollection<ProgramInfo>? o))
        {
            items = o;
        }
        else
        {
            items = new List<ProgramInfo>();
            Plugin plugin = Plugin.Instance;
            {
                EpgListings epgs = await xtreamClient.GetEpgInfoAsync(plugin.Creds, streamId, cancellationToken).ConfigureAwait(false);
                string streamUrl = plugin.StreamService.GetMediaSourceInfo(StreamType.Live, streamId).Path;
                int listingCount = epgs.Listings?.Count ?? 0;

                foreach (EpgInfo epg in epgs.Listings ?? [])
                {
                    string showId = StreamService.GetShowId(epg.Title);
                    items.Add(new()
                    {
                        Id = StreamService.ToGuid(StreamService.EpgPrefix, streamId, epg.Id, 0).ToString(),
                        ChannelId = channelId,
                        StartDate = epg.Start,
                        EndDate = epg.End,
                        Name = epg.Title,
                        Overview = string.IsNullOrEmpty(epg.Description) ? streamUrl : epg.Description + "\n\n" + streamUrl,
                        IsMovie = false,
                        IsSeries = true,
                        SeriesId = showId,
                        ShowId = showId,
                    });
                }

                string lastKey = key + "-last";
                if (listingCount > 0)
                {
                    memoryCache.Set(lastKey, items, DateTimeOffset.Now.AddDays(2));
                }
                else if (memoryCache.TryGetValue(lastKey, out ICollection<ProgramInfo>? saved) && saved is { Count: > 0 })
                {
                    items = saved;
                }
                else if (listingCount == 0)
                {
                    string title = "No EPG";
                    foreach (StreamInfo channel in await plugin.StreamService.GetLiveStreamsWithOverrides(cancellationToken).ConfigureAwait(false))
                    {
                        if (channel.StreamId == streamId)
                        {
                            ParsedName parsed = StreamService.ParseName(channel.Name);
                            title = StreamService.StripUsaPrefix(parsed.Title);
                            break;
                        }
                    }

                    DateTime block = DateTime.UtcNow;
                    block = new DateTime(block.Year, block.Month, block.Day, block.Hour - (block.Hour % 2), 0, 0, DateTimeKind.Utc);
                    for (int i = 0; i < 12; i++)
                    {
                        items.Add(new ProgramInfo
                        {
                            ChannelId = channelId,
                            StartDate = block.AddHours(i * 2),
                            EndDate = block.AddHours((i + 1) * 2),
                            Id = StreamService.ToGuid(StreamService.EpgPrefix, streamId, -2 - i, 0).ToString(),
                            IsMovie = false,
                            IsSeries = false,
                            Name = title,
                        });
                    }
                }

                if (items.Count > 0)
                {
                    memoryCache.Set(key, items, DateTimeOffset.Now.AddMinutes(10));
                }
            }
        }

        ICollection<ProgramInfo> programs = items ?? [];
        List<ProgramInfo> inWindow = programs.Where(epg => epg.EndDate >= startDateUtc && epg.StartDate < endDateUtc).ToList();
        if (inWindow.Count == 0)
        {
            string reason = programs.Count == 0
                ? $"Xtream returned no EPG listings for stream {streamId}."
                : $"Xtream returned {programs.Count} listings ({programs.Min(epg => epg.StartDate):u}–{programs.Max(epg => epg.EndDate):u}) but none overlap {startDateUtc:u}–{endDateUtc:u}.";

            inWindow.Add(new ProgramInfo
            {
                ChannelId = channelId,
                EndDate = startDateUtc.AddHours(1) < endDateUtc ? startDateUtc.AddHours(1) : endDateUtc,
                Id = StreamService.ToGuid(StreamService.EpgPrefix, streamId, -1, 0).ToString(),
                IsMovie = false,
                IsSeries = false,
                Name = "No EPG",
                Overview = reason,
                StartDate = startDateUtc,
            });
        }

        return inWindow;
    }

    /// <inheritdoc />
    public Task ResetTuner(string id, CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<ILiveStream> GetChannelStreamWithDirectStreamProvider(string channelId, string streamId, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        Guid guid = Guid.Parse(channelId);
        StreamService.FromGuid(guid, out int prefix, out int channel, out int _, out int _);
        if (prefix != StreamService.LiveTvPrefix)
        {
            throw new ArgumentException("Unsupported channel");
        }

        Plugin plugin = Plugin.Instance;
        MediaSourceInfo mediaSourceInfo = plugin.StreamService.GetMediaSourceInfo(StreamType.Live, channel, restream: true);
        ILiveStream? stream = currentLiveStreams.Find(stream => stream.TunerHostId == Restream.TunerHost && stream.MediaSource.Id == mediaSourceInfo.Id);

        if (stream == null)
        {
            stream = new Restream(appHost, httpClientFactory, logger, mediaSourceInfo);
            await stream.Open(cancellationToken).ConfigureAwait(false);
        }

        stream.ConsumerCount++;
        return stream;
    }
}
