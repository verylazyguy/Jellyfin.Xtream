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
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Records Xtream live streams for scheduled timers.
/// </summary>
public class RecordingScheduler : IDisposable
{
    private static readonly HttpStatusCode[] Redirects =
    [
        HttpStatusCode.Moved,
        HttpStatusCode.MovedPermanently,
        HttpStatusCode.PermanentRedirect,
        HttpStatusCode.Redirect,
    ];

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _recordings = new(StringComparer.OrdinalIgnoreCase);
    private readonly IApplicationPaths _applicationPaths;
    private readonly IConfigurationManager _configurationManager;
    private readonly HttpClient _httpClient;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly ILogger<RecordingScheduler> _logger;
    private readonly TimerStore _timerStore;
    private int _loopStarted;
    private CancellationTokenSource? _runCts;
    private Task? _loopTask;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecordingScheduler"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="configurationManager">Instance of the <see cref="IConfigurationManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="libraryMonitor">Instance of the <see cref="ILibraryMonitor"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    /// <param name="timerStore">The timer store.</param>
    public RecordingScheduler(
        IApplicationPaths applicationPaths,
        IConfigurationManager configurationManager,
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        ILogger<RecordingScheduler> logger,
        TimerStore timerStore)
    {
        _applicationPaths = applicationPaths;
        _configurationManager = configurationManager;
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _logger = logger;
        _timerStore = timerStore;
        _httpClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        EnsureLoop();
    }

    /// <summary>
    /// Cancels an in-progress recording if one is running.
    /// </summary>
    /// <param name="timerId">The timer id.</param>
    public void CancelRecording(string timerId)
    {
        if (_recordings.TryRemove(timerId, out CancellationTokenSource? cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    /// <summary>
    /// Evaluates timers immediately (e.g. after create/update).
    /// </summary>
    public void NotifyTimersChanged()
    {
        EnsureLoop();
        try
        {
            Tick();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Xtream recording scheduler tick failed");
        }
    }

    private void EnsureLoop()
    {
        if (Interlocked.CompareExchange(ref _loopStarted, 1, 0) != 0)
        {
            return;
        }

        _timerStore.Load();
        _runCts = new CancellationTokenSource();
        _loopTask = RunAsync(_runCts.Token);
        _logger.LogInformation("Xtream recording scheduler started");
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            Tick();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Xtream recording scheduler tick failed");
        }

        using PeriodicTimer timer = new(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Xtream recording scheduler tick failed");
            }
        }
    }

    private void Tick()
    {
        DateTime now = DateTime.UtcNow;
        foreach (TimerInfo info in _timerStore.GetTimers())
        {
            if (info.Status is RecordingStatus.Cancelled or RecordingStatus.Completed)
            {
                continue;
            }

            if (_recordings.ContainsKey(info.Id))
            {
                continue;
            }

            DateTime start = ToUtc(info.StartDate).AddSeconds(-Math.Max(info.PrePaddingSeconds, 0));
            DateTime end = ComputeStopUtc(info, now, start);

            if (now < start)
            {
                continue;
            }

            if (end <= now)
            {
                if (info.Status == RecordingStatus.New)
                {
                    _logger.LogWarning("Skipping timer {TimerId} ({Name}): end {End} is already past", info.Id, info.Name, end);
                    info.Status = RecordingStatus.Cancelled;
                    _timerStore.UpsertTimer(info);
                }

                continue;
            }

            if (info.Status == RecordingStatus.Error)
            {
                info.Status = RecordingStatus.New;
            }

            StartRecording(info, end);
        }
    }

    private static DateTime ComputeStopUtc(TimerInfo info, DateTime now, DateTime startUtc)
    {
        DateTime end = ToUtc(info.EndDate).AddSeconds(Math.Max(info.PostPaddingSeconds, 0));
        if (end > now)
        {
            return end;
        }

        if (info.EndDate.Kind == DateTimeKind.Unspecified)
        {
            DateTime localAsUtc = info.EndDate.ToUniversalTime().AddSeconds(Math.Max(info.PostPaddingSeconds, 0));
            if (localAsUtc > now)
            {
                return localAsUtc;
            }
        }

        if (now - startUtc < TimeSpan.FromHours(6))
        {
            return now.AddHours(2);
        }

        return end;
    }

    private void StartRecording(TimerInfo info, DateTime endUtc)
    {
        if (!_recordings.TryAdd(info.Id, new CancellationTokenSource()))
        {
            return;
        }

        CancellationTokenSource cts = _recordings[info.Id];
        TimeSpan remaining = endUtc - DateTime.UtcNow;
        if (remaining < TimeSpan.FromSeconds(30))
        {
            remaining = TimeSpan.FromSeconds(30);
        }

        cts.CancelAfter(remaining);
        info.Status = RecordingStatus.InProgress;
        _timerStore.UpsertTimer(info);
        _logger.LogInformation(
            "Queueing Xtream recording {Name} ({TimerId}) until {End} channel {ChannelId}",
            info.Name,
            info.Id,
            endUtc,
            info.ChannelId);
        _ = RecordAsync(info, cts, endUtc);
    }

    private async Task RecordAsync(TimerInfo info, CancellationTokenSource cts, DateTime endUtc)
    {
        try
        {
            if (!Guid.TryParse(info.ChannelId, out Guid guid))
            {
                throw new ArgumentException($"Channel id is not a GUID: {info.ChannelId}");
            }

            StreamService.FromGuid(guid, out int prefix, out int streamId, out int _, out int _);
            if (prefix != StreamService.LiveTvPrefix)
            {
                throw new ArgumentException($"Unsupported channel prefix {prefix} for {info.ChannelId}");
            }

            MediaSourceInfo source = Plugin.Instance.StreamService.GetMediaSourceInfo(StreamType.Live, streamId);
            string path = GetRecordingFilePath(info);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            info.RecordingPath = path;
            _timerStore.UpsertTimer(info);
            WriteRecordingNfo(info);

            _logger.LogInformation("Starting Xtream recording {Name} from {Url} to {Path}", info.Name, source.Path, path);

            _libraryMonitor.ReportFileSystemChangeBeginning(path);
            FileMode mode = FileMode.Create;
            try
            {
                while (DateTime.UtcNow < endUtc && !cts.IsCancellationRequested)
                {
                    try
                    {
                        HttpResponseMessage response = await _httpClient
                            .GetAsync(source.Path, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                            .ConfigureAwait(false);
                        try
                        {
                            if (Redirects.Contains(response.StatusCode) && response.Headers.Location is not null)
                            {
                                Uri location = response.Headers.Location;
                                response.Dispose();
                                response = await _httpClient
                                    .GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                                    .ConfigureAwait(false);
                            }

                            response.EnsureSuccessStatusCode();
                            Stream input = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                            await using (input.ConfigureAwait(false))
                            {
                                FileStream output = new(path, mode, FileAccess.Write, FileShare.Read);
                                await using (output.ConfigureAwait(false))
                                {
                                    await input.CopyToAsync(output, cts.Token).ConfigureAwait(false);
                                }
                            }
                        }
                        finally
                        {
                            response.Dispose();
                        }

                        mode = FileMode.Append;
                        if (DateTime.UtcNow >= endUtc)
                        {
                            break;
                        }

                        _logger.LogWarning("Xtream recording {Name} disconnected; appending to {Path}", info.Name, path);
                        await Task.Delay(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Xtream recording {Name} interrupted; retrying the same file", info.Name);
                        mode = File.Exists(path) ? FileMode.Append : FileMode.Create;
                        await Task.Delay(TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _libraryMonitor.ReportFileSystemChangeComplete(path, true);
            }

            info.Status = File.Exists(path) && new FileInfo(path).Length > 0
                ? RecordingStatus.Completed
                : RecordingStatus.Error;
        }
        catch (OperationCanceledException)
        {
            bool hasFile = !string.IsNullOrEmpty(info.RecordingPath)
                && File.Exists(info.RecordingPath)
                && new FileInfo(info.RecordingPath).Length > 0;
            info.Status = hasFile ? RecordingStatus.Completed : RecordingStatus.Cancelled;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Xtream recording failed for {Name} channel {ChannelId}", info.Name, info.ChannelId);
            info.Status = RecordingStatus.Error;
        }
        finally
        {
            if (info.Status == RecordingStatus.Completed && !string.IsNullOrEmpty(info.RecordingPath))
            {
                ImportRecording(info);
            }

            if (_timerStore.TryGetTimer(info.Id, out _))
            {
                _timerStore.UpsertTimer(info);
            }

            if (_recordings.TryRemove(info.Id, out CancellationTokenSource? removed))
            {
                removed.Dispose();
            }

            _logger.LogInformation("Finished Xtream recording {Name} with status {Status} path {Path}", info.Name, info.Status, info.RecordingPath);
        }
    }

    private void ImportRecording(TimerInfo info)
    {
        WriteRecordingNfo(info);
        string path = info.RecordingPath;
        string nfoPath = Path.ChangeExtension(path, ".nfo");
        _libraryMonitor.ReportFileSystemChanged(nfoPath);
        _libraryMonitor.ReportFileSystemChanged(path);
        _libraryManager.QueueLibraryScan();
        _logger.LogInformation("Queued library import for recording {Path}", path);
    }

    private static void WriteRecordingNfo(TimerInfo info)
    {
        string path = info.RecordingPath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        string show = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(info.Name) ? "Recording" : info.Name);
        string episode = WebUtility.HtmlEncode(
            string.IsNullOrWhiteSpace(info.EpisodeTitle) ? info.Name ?? "Recording" : info.EpisodeTitle);
        string plot = WebUtility.HtmlEncode(info.Overview ?? string.Empty);
        string id = WebUtility.HtmlEncode(info.Id ?? string.Empty);
        string aired = ToLocal(info.StartDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string nfoPath = Path.ChangeExtension(path, ".nfo");

        if (info.IsMovie)
        {
            File.WriteAllText(
                nfoPath,
                "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>" + Environment.NewLine
                + "<movie>" + Environment.NewLine
                + "  <title>" + show + "</title>" + Environment.NewLine
                + "  <originaltitle>" + show + "</originaltitle>" + Environment.NewLine
                + "  <plot>" + plot + "</plot>" + Environment.NewLine
                + "  <uniqueid type=\"jellyfin-xtream\" default=\"true\">" + id + "</uniqueid>" + Environment.NewLine
                + "  <lockdata>true</lockdata>" + Environment.NewLine
                + "</movie>" + Environment.NewLine);
            return;
        }

        string? showDir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(showDir))
        {
            File.WriteAllText(
                Path.Combine(showDir, "tvshow.nfo"),
                "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>" + Environment.NewLine
                + "<tvshow>" + Environment.NewLine
                + "  <title>" + show + "</title>" + Environment.NewLine
                + "  <plot>" + plot + "</plot>" + Environment.NewLine
                + "  <uniqueid type=\"jellyfin-xtream\" default=\"true\">" + WebUtility.HtmlEncode(info.ShowId ?? id) + "</uniqueid>" + Environment.NewLine
                + "  <lockdata>true</lockdata>" + Environment.NewLine
                + "</tvshow>" + Environment.NewLine);
        }

        string season = info.SeasonNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        string episodeNo = info.EpisodeNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        File.WriteAllText(
            nfoPath,
            "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>" + Environment.NewLine
            + "<episodedetails>" + Environment.NewLine
            + "  <title>" + episode + "</title>" + Environment.NewLine
            + "  <showtitle>" + show + "</showtitle>" + Environment.NewLine
            + "  <plot>" + plot + "</plot>" + Environment.NewLine
            + "  <aired>" + aired + "</aired>" + Environment.NewLine
            + (string.IsNullOrEmpty(season) ? string.Empty : "  <season>" + season + "</season>" + Environment.NewLine)
            + (string.IsNullOrEmpty(episodeNo) ? string.Empty : "  <episode>" + episodeNo + "</episode>" + Environment.NewLine)
            + "  <uniqueid type=\"jellyfin-xtream\" default=\"true\">" + id + "</uniqueid>" + Environment.NewLine
            + "  <lockdata>true</lockdata>" + Environment.NewLine
            + "</episodedetails>" + Environment.NewLine);
    }

    private string GetRecordingFilePath(TimerInfo info)
    {
        LiveTvOptions options = _configurationManager.GetConfiguration<LiveTvOptions>("livetv");
        string folder = options.RecordingPath;
        if (string.IsNullOrWhiteSpace(folder))
        {
            folder = Path.Combine(_applicationPaths.DataPath, "livetv", "recordings");
        }

        string show = SanitizeFileName(string.IsNullOrWhiteSpace(info.Name) ? "Recording" : info.Name);
        string aired = ToLocal(info.StartDate).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string episode = SanitizeFileName(string.IsNullOrWhiteSpace(info.EpisodeTitle) ? info.Id ?? "episode" : info.EpisodeTitle);
        if (info.IsMovie)
        {
            return Path.Combine(folder, "Xtream", "Movies", show, show + ".ts");
        }

        return Path.Combine(folder, "Xtream", show, show + " - " + aired + " - " + episode + ".ts");
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(c, '_');
        }

        return name;
    }

    private static DateTime ToLocal(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Local => value,
            DateTimeKind.Utc => value.ToLocalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToLocalTime(),
        };
    }

    private static DateTime ToUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases unmanaged resources.
    /// </summary>
    /// <param name="disposing">True when called from Dispose.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed)
        {
            return;
        }

        if (disposing)
        {
            _runCts?.Cancel();
            _runCts?.Dispose();
            _httpClient.Dispose();
            foreach (CancellationTokenSource cts in _recordings.Values)
            {
                cts.Dispose();
            }
        }

        _disposed = true;
    }
}
