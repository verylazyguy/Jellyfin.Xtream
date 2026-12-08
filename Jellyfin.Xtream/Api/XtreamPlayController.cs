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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Client;
using Jellyfin.Xtream.Client.Models;
using Jellyfin.Xtream.Service;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Api;

/// <summary>
/// Proxies Catch-up, Series, and VOD playback so Jellyfin does not open the provider URL itself.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("Xtream")]
public class XtreamPlayController(IHttpClientFactory httpClientFactory, IXtreamClient xtreamClient, IMediaEncoder encoder, Service.TimerStore timerStore) : ControllerBase
{
    /// <summary>
    /// Streams a channel item.
    /// </summary>
    /// <param name="id">The channel item id.</param>
    /// <param name="mp4">When non-zero, remux the stream to fragmented mp4.</param>
    /// <param name="ts">When non-zero, remux the stream to MPEG-TS.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The upstream stream.</returns>
    [HttpGet("Play/{id}")]
    public async Task<IActionResult> Play(string id, [FromQuery] int mp4, [FromQuery] int ts, CancellationToken cancellationToken)
    {
        string? upstream = await GetUpstreamAsync(id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(upstream))
        {
            return NotFound();
        }

        bool local = upstream.Contains("/Xtream/Live/", StringComparison.Ordinal) || upstream.Contains("/Xtream/Timeshift/", StringComparison.Ordinal);
        string slot = "play:" + id;
        if (!local && !await Service.ConnectionLimit.TryAcquireAsync(slot, cancellationToken).ConfigureAwait(false))
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, "Xtream connection limit reached");
        }

        if (!local)
        {
            HttpContext.Response.RegisterForDispose(new ReleaseSlot(slot));
        }

        ILogger<XtreamPlayController> logger = HttpContext.RequestServices.GetRequiredService<ILogger<XtreamPlayController>>();
        string? ffmpeg = string.IsNullOrEmpty(encoder.EncoderPath) ? "ffmpeg" : encoder.EncoderPath;
        logger.LogInformation("Xtream play {Id} mp4 {Mp4} ts {Ts} ffmpeg {Ffmpeg}", id, mp4, ts, ffmpeg);
        if (mp4 != 0 || ts != 0)
        {
            return Remux(upstream, ffmpeg, logger, ts != 0 ? "mpegts" : "mp4", cancellationToken);
        }

        using HttpRequestMessage request = new(HttpMethod.Get, upstream);
        string userAgent = HttpContext.Items["xtream-ua"] as string ?? Plugin.Instance.Configuration.UserAgent;
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        if (HttpContext.Request.Headers.TryGetValue("Range", out Microsoft.Extensions.Primitives.StringValues range))
        {
            request.Headers.TryAddWithoutValidation("Range", range.ToString());
        }

        HttpResponseMessage response = await httpClientFactory.CreateClient()
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.PartialContent)
        {
            response.Dispose();
            return StatusCode((int)response.StatusCode);
        }

        HttpContext.Response.RegisterForDispose(response);
        HttpContext.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentLength is long length)
        {
            HttpContext.Response.Headers.AcceptRanges = "bytes";
            HttpContext.Response.ContentLength = length;
        }

        if (response.Content.Headers.ContentRange is System.Net.Http.Headers.ContentRangeHeaderValue contentRange)
        {
            HttpContext.Response.Headers.ContentRange = contentRange.ToString();
        }

        string contentType = response.Content.Headers.ContentType?.ToString() ?? "video/mp2t";
        return File(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), contentType);
    }

    private FileStreamResult Remux(string upstream, string ffmpeg, ILogger logger, string format, CancellationToken cancellationToken)
    {
        Process process = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                WorkingDirectory = Path.GetDirectoryName(ffmpeg) ?? string.Empty,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        process.StartInfo.ArgumentList.Add("-hide_banner");
        process.StartInfo.ArgumentList.Add("-nostdin");
        process.StartInfo.ArgumentList.Add("-loglevel");
        process.StartInfo.ArgumentList.Add("warning");
        string userAgent = HttpContext.Items["xtream-ua"] as string ?? Plugin.Instance.Configuration.UserAgent;
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            userAgent = "IPTVSmartersPro";
        }

        process.StartInfo.ArgumentList.Add("-user_agent");
        process.StartInfo.ArgumentList.Add(userAgent);
        process.StartInfo.ArgumentList.Add("-headers");
        process.StartInfo.ArgumentList.Add("User-Agent: " + userAgent + "\r\n");
        logger.LogInformation("Xtream ffmpeg User-Agent {Agent}", userAgent);

        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(upstream);
        process.StartInfo.ArgumentList.Add("-c:v");
        process.StartInfo.ArgumentList.Add("libx264");
        process.StartInfo.ArgumentList.Add("-preset");
        process.StartInfo.ArgumentList.Add("veryfast");
        process.StartInfo.ArgumentList.Add("-pix_fmt");
        process.StartInfo.ArgumentList.Add("yuv420p");
        process.StartInfo.ArgumentList.Add("-c:a");
        process.StartInfo.ArgumentList.Add("aac");
        process.StartInfo.ArgumentList.Add("-ac");
        process.StartInfo.ArgumentList.Add("2");

        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add(format);
        if (format == "mp4")
        {
            process.StartInfo.ArgumentList.Add("-movflags");
            process.StartInfo.ArgumentList.Add("frag_keyframe+empty_moov+default_base_moof");
        }

        process.StartInfo.ArgumentList.Add("pipe:1");
        process.Start();
        _ = Task.Run(
            async () =>
            {
                while (await process.StandardError.ReadLineAsync(cancellationToken).ConfigureAwait(false) is string line)
                {
                    logger.LogWarning("Xtream ffmpeg: {Line}", line);
                }
            },
            cancellationToken);
        cancellationToken.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        });
        HttpContext.Response.RegisterForDispose(process);
        return File(process.StandardOutput.BaseStream, format == "mp4" ? "video/mp4" : "video/mp2t");
    }

    private async Task<string?> GetUpstreamAsync(string id, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(id, out Guid guid))
        {
            return null;
        }

        StreamService.FromGuid(guid, out int prefix, out int i1, out int i2, out int i3);
        MediaSourceInfo source;
        if (prefix == StreamService.StreamPrefix)
        {
            source = Plugin.Instance.StreamService.GetMediaSourceInfo(StreamType.Vod, i3, ChannelPlayback.ExtensionFromCode(i1));
        }
        else if (prefix == StreamService.EpisodePrefix)
        {
            source = Plugin.Instance.StreamService.GetMediaSourceInfo(StreamType.Series, i3, ChannelPlayback.ExtensionFromCode(i1));
        }
        else if (prefix == StreamService.CatchupSlotPrefix)
        {
            DateTime start = i2 > 1_000_000_000
                ? DateTimeOffset.FromUnixTimeSeconds(i2).UtcDateTime
                : DateTime.SpecifyKind(DateTime.UnixEpoch.AddMinutes(i2), DateTimeKind.Utc);
            HttpContext.RequestServices.GetRequiredService<ILogger<XtreamPlayController>>().LogInformation(
                "Xtream catch-up stream {Stream} start {Start:yyyy-MM-dd:HH-mm} duration {Duration}",
                i1,
                start,
                i3);
            return await FirstCatchupAsync(i1, start, Math.Max(1, i3), cancellationToken).ConfigureAwait(false);
        }
        else if (prefix == StreamService.CatchupStreamPrefix || prefix == StreamService.CatchupPlayPrefix || prefix == StreamService.CatchupSavedPrefix)
        {
            DateTime start = DateTime.UnixEpoch.AddDays(i3);
            int duration = 60;
            EpgListings epgs = await xtreamClient.GetEpgInfoAsync(Plugin.Instance.Creds, i1, cancellationToken).ConfigureAwait(false);
            EpgInfo? match = epgs.Listings.FirstOrDefault(epg => epg.Id == i2);
            if (match is not null)
            {
                start = match.StartLocalTime == default ? match.Start : match.StartLocalTime;
                duration = Math.Max(1, (int)Math.Ceiling((match.End - match.Start).TotalMinutes));
            }

            return await FirstCatchupAsync(i1, start, duration, cancellationToken).ConfigureAwait(false);
        }
        else if (prefix == StreamService.LiveTvPrefix)
        {
            return $"{Request.Scheme}://{Request.Host}/Xtream/Live/{id}";
        }
        else
        {
            return null;
        }

        return source.Path;
    }

    private async Task<string?> FirstCatchupAsync(int streamId, DateTime start, int durationMinutes, CancellationToken cancellationToken)
    {
        ILogger logger = HttpContext.RequestServices.GetRequiredService<ILogger<XtreamPlayController>>();
        string pass = Plugin.Instance.Configuration.Password;
        string configured = Plugin.Instance.Configuration.UserAgent;
        string[] agents = string.IsNullOrWhiteSpace(configured)
            ? ["IPTVSmartersPro", "VLC/3.0.20 LibVLC/3.0.20"]
            : [configured, "IPTVSmartersPro", "VLC/3.0.20 LibVLC/3.0.20"];
        using HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false, CheckCertificateRevocationList = true }) { Timeout = TimeSpan.FromSeconds(20) };
        foreach (string url in StreamService.CatchupCandidates(streamId, start, durationMinutes))
        {
            foreach (string agent in agents)
            {
                string? playable = await ProbeAsync(client, logger, url, agent, pass, cancellationToken).ConfigureAwait(false);
                if (playable is not null)
                {
                    HttpContext.Items["xtream-ua"] = agent;
                    return playable;
                }
            }
        }

        return null;
    }

    private static async Task<string?> ProbeAsync(HttpClient client, ILogger logger, string url, string agent, string pass, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", agent);
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        string? location = response.Headers.Location is Uri found ? new Uri(request.RequestUri!, found).ToString() : null;
        logger.LogInformation("Xtream catch-up {Status} {Url} {Location} ua {Agent}", (int)response.StatusCode, Hide(url, pass), Hide(location, pass), agent);
        if (IsStream(response))
        {
            return url;
        }

        if (location is null || (int)response.StatusCode is < 300 or >= 400)
        {
            return null;
        }

        using HttpRequestMessage next = new(HttpMethod.Get, location);
        next.Headers.TryAddWithoutValidation("User-Agent", agent);
        using HttpResponseMessage followed = await client.SendAsync(next, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Xtream catch-up followed {Status} {Url} ua {Agent}", (int)followed.StatusCode, Hide(location, pass), agent);
        return IsStream(followed) ? location : null;
    }

    private static bool IsStream(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        string? media = response.Content.Headers.ContentType?.MediaType;
        return media is null || !media.Contains("html", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Hide(string? url, string pass)
    {
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(pass))
        {
            return url;
        }

        return url.Replace(pass, "pass", StringComparison.Ordinal);
    }

    /// <summary>
    /// Serves an in-progress recording. A seek past the live edge starts at the current end.
    /// </summary>
    /// <param name="id">The live channel id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The recording, followed through to live.</returns>
    [HttpGet("Timeshift/{id}")]
    public async Task Timeshift(string id, CancellationToken cancellationToken)
    {
        TimerInfo? timer = timerStore.GetTimers().FirstOrDefault(item =>
            item.Status == MediaBrowser.Model.LiveTv.RecordingStatus.InProgress
            && string.Equals(item.ChannelId, id, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(item.RecordingPath)
            && System.IO.File.Exists(item.RecordingPath));
        if (timer?.RecordingPath is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        FileStream file = new(timer.RecordingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
        long length = file.Length;
        long start = 0;
        string range = Request.Headers.Range.ToString();
        if (range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            string startText = range["bytes=".Length..].Split('-')[0];
            if (long.TryParse(startText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long requested) && requested > 0)
            {
                start = requested;
            }
        }

        if (start >= length)
        {
            start = length;
        }

        file.Seek(start, SeekOrigin.Begin);
        Response.StatusCode = StatusCodes.Status206PartialContent;
        Response.ContentType = "video/mp2t";
        Response.Headers.AcceptRanges = "bytes";
        Response.Headers.ContentRange = "bytes " + start.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-*/*";
        byte[] buffer = new byte[64 * 1024];
        while (!cancellationToken.IsCancellationRequested)
        {
            int read = await file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (!timerStore.TryGetTimer(timer.Id, out TimerInfo? current) || current?.Status != MediaBrowser.Model.LiveTv.RecordingStatus.InProgress)
                {
                    break;
                }

                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            await Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        }
        finally
        {
            await file.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Streams a live channel from the single shared panel connection.
    /// </summary>
    /// <param name="id">The live channel id.</param>
    /// <returns>The shared MPEG-TS stream.</returns>
    [HttpGet("Live/{id}")]
    public IActionResult Live(string id)
    {
        if (!Guid.TryParse(id, out Guid guid))
        {
            return NotFound();
        }

        StreamService.FromGuid(guid, out int prefix, out int streamId, out int _, out int _);
        if (prefix != StreamService.LiveTvPrefix)
        {
            return NotFound();
        }

        MediaSourceInfo source = Plugin.Instance.StreamService.GetMediaSourceInfo(StreamType.Live, streamId);
        Stream? feed = Restream.OpenFeed(source.Id, source.Path);
        if (feed is null)
        {
            return StatusCode(StatusCodes.Status429TooManyRequests, "Xtream connection limit reached");
        }

        return File(feed, "video/mp2t");
    }

    /// <summary>
    /// Serves the HLS playlist and segments used by iOS.
    /// </summary>
    /// <param name="id">The channel item id.</param>
    /// <param name="file">The playlist or segment name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The HLS file.</returns>
    [HttpGet("Hls/{id}/{file}")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "The id is a playback GUID and the file name is checked before use.")]
    public async Task<IActionResult> Hls(string id, string file, CancellationToken cancellationToken)
    {
        if (file.Contains('/', StringComparison.Ordinal) || file.Contains('\\', StringComparison.Ordinal) || file.Contains("..", StringComparison.Ordinal))
        {
            return BadRequest();
        }

        string dir = Path.Combine(Path.GetTempPath(), "xtream-hls", id);
        Directory.CreateDirectory(dir);
        if (!System.IO.File.Exists(Path.Combine(dir, "index.m3u8")))
        {
            string? upstream = await GetUpstreamAsync(id, cancellationToken).ConfigureAwait(false);
            if (upstream is null)
            {
                return NotFound();
            }

            StartHls(id, upstream, dir);
        }

        string path = Path.Combine(dir, file);
        StreamService.FromGuid(Guid.TryParse(id, out Guid liveId) ? liveId : Guid.Empty, out int livePrefix, out int _, out int _, out int _);
        bool live = livePrefix == StreamService.LiveTvPrefix;
        if (live && !System.IO.File.Exists(path) && !file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            string? latest = Directory.EnumerateFiles(dir, "*.ts").OrderByDescending(System.IO.File.GetLastWriteTimeUtc).FirstOrDefault();
            if (latest is not null)
            {
                return Redirect(Path.GetFileName(latest));
            }
        }

        for (int i = 0; i < 150 && !System.IO.File.Exists(path); i++)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        if (!System.IO.File.Exists(path))
        {
            return NotFound();
        }

        string type = file.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ? "application/vnd.apple.mpegurl" : "video/mp2t";
        return File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), type);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "The id is a playback GUID and the directory is under the temp path.")]
    private void StartHls(string id, string upstream, string dir)
    {
        string started = Path.Combine(dir, ".started");
        if (System.IO.File.Exists(started))
        {
            return;
        }

        System.IO.File.WriteAllText(started, "1");

        string ffmpeg = string.IsNullOrEmpty(encoder.EncoderPath) ? "ffmpeg" : encoder.EncoderPath;
        Process process = new()
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                WorkingDirectory = dir,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        process.StartInfo.ArgumentList.Add("-hide_banner");
        process.StartInfo.ArgumentList.Add("-nostdin");
        process.StartInfo.ArgumentList.Add("-loglevel");
        process.StartInfo.ArgumentList.Add("warning");
        string userAgent = string.IsNullOrWhiteSpace(Plugin.Instance.Configuration.UserAgent) ? "IPTVSmartersPro" : Plugin.Instance.Configuration.UserAgent;
        process.StartInfo.ArgumentList.Add("-user_agent");
        process.StartInfo.ArgumentList.Add(userAgent);
        process.StartInfo.ArgumentList.Add("-i");
        process.StartInfo.ArgumentList.Add(upstream);
        process.StartInfo.ArgumentList.Add("-c:v");
        process.StartInfo.ArgumentList.Add("libx264");
        process.StartInfo.ArgumentList.Add("-preset");
        process.StartInfo.ArgumentList.Add("veryfast");
        process.StartInfo.ArgumentList.Add("-pix_fmt");
        process.StartInfo.ArgumentList.Add("yuv420p");
        process.StartInfo.ArgumentList.Add("-c:a");
        process.StartInfo.ArgumentList.Add("aac");
        process.StartInfo.ArgumentList.Add("-ac");
        process.StartInfo.ArgumentList.Add("2");
        process.StartInfo.ArgumentList.Add("-f");
        process.StartInfo.ArgumentList.Add("hls");
        process.StartInfo.ArgumentList.Add("-hls_time");
        process.StartInfo.ArgumentList.Add("4");
        process.StartInfo.ArgumentList.Add("-hls_list_size");
        process.StartInfo.ArgumentList.Add("0");
        process.StartInfo.ArgumentList.Add("-hls_playlist_type");
        process.StartInfo.ArgumentList.Add("event");
        process.StartInfo.ArgumentList.Add("-hls_flags");
        process.StartInfo.ArgumentList.Add("independent_segments");
        process.StartInfo.ArgumentList.Add(Path.Combine(dir, "index.m3u8"));
        process.Start();
        ILogger logger = HttpContext.RequestServices.GetRequiredService<ILogger<XtreamPlayController>>();
        logger.LogInformation("Xtream HLS started for {Id}", id);
    }

    private sealed class ReleaseSlot : IDisposable
    {
        private readonly string _slot;

        public ReleaseSlot(string slot)
        {
            _slot = slot;
        }

        public void Dispose()
        {
            Service.ConnectionLimit.Release(_slot);
        }
    }
}
