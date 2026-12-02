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
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Authorization;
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
public class XtreamPlayController(IHttpClientFactory httpClientFactory, IXtreamClient xtreamClient, IMediaEncoder encoder) : ControllerBase
{
    /// <summary>
    /// Streams a channel item.
    /// </summary>
    /// <param name="id">The channel item id.</param>
    /// <param name="mp4">When non-zero, remux the stream to fragmented mp4.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The upstream stream.</returns>
    [HttpGet("Play/{id}")]
    public async Task<IActionResult> Play(string id, [FromQuery] int mp4, CancellationToken cancellationToken)
    {
        string? upstream = await GetUpstreamAsync(id, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(upstream))
        {
            return NotFound();
        }

        ILogger<XtreamPlayController> logger = HttpContext.RequestServices.GetRequiredService<ILogger<XtreamPlayController>>();
        string? ffmpeg = string.IsNullOrEmpty(encoder.EncoderPath) ? "ffmpeg" : encoder.EncoderPath;
        logger.LogInformation("Xtream play {Id} mp4 {Mp4} ffmpeg {Ffmpeg}", id, mp4, ffmpeg);
        if (mp4 != 0)
        {
            return Remux(upstream, ffmpeg, logger, cancellationToken);
        }

        using HttpRequestMessage request = new(HttpMethod.Get, upstream);
        string userAgent = Plugin.Instance.Configuration.UserAgent;
        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        }

        HttpResponseMessage response = await httpClientFactory.CreateClient()
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            return StatusCode((int)response.StatusCode);
        }

        HttpContext.Response.RegisterForDispose(response);
        string contentType = response.Content.Headers.ContentType?.ToString() ?? "video/mp2t";
        return File(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), contentType);
    }

    private FileStreamResult Remux(string upstream, string ffmpeg, ILogger logger, CancellationToken cancellationToken)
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
        process.StartInfo.ArgumentList.Add("mp4");
        process.StartInfo.ArgumentList.Add("-movflags");
        process.StartInfo.ArgumentList.Add("frag_keyframe+empty_moov+default_base_moof");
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
        return File(process.StandardOutput.BaseStream, "video/mp4");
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
}
