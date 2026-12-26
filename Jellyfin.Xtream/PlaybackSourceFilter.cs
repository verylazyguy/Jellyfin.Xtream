// Copyright (C) 2022 Kevin Jilissen

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program. If not, see <https://www.gnu.org/licenses/>.

using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Xtream.Service;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream;

/// <summary>
/// Answers PlaybackInfo for Xtream items before Jellyfin indexes an empty source list.
/// </summary>
public sealed class PlaybackSourceFilter(ILibraryManager library, ILogger<PlaybackSourceFilter> logger) : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.Use(async (context, nextContext) =>
            {
                if (await TryHandleAsync(context).ConfigureAwait(false))
                {
                    return;
                }

                if (!TryDetail(context.Request.Path.Value, out Guid detailId) || XtreamItem(detailId) is not BaseItem detail || !SeekableFile(detail))
                {
                    await nextContext().ConfigureAwait(false);
                    return;
                }

                Stream original = context.Response.Body;
                using MemoryStream buffer = new();
                context.Response.Body = buffer;
                await nextContext().ConfigureAwait(false);
                buffer.Position = 0;
                string body = await new StreamReader(buffer).ReadToEndAsync().ConfigureAwait(false);
                body = body.Replace("\"CanDownload\":false", "\"CanDownload\":true", StringComparison.Ordinal);
                context.Response.Body = original;
                context.Response.ContentLength = System.Text.Encoding.UTF8.GetByteCount(body);
                await context.Response.WriteAsync(body).ConfigureAwait(false);
            });
            next(app);
        };
    }

    private async Task<bool> TryHandleAsync(HttpContext context)
    {
        string? path = context.Request.Path.Value;
        if (path is null)
        {
            return false;
        }

        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (TryDownload(parts, out Guid downloadId) && XtreamItem(downloadId) is BaseItem download && SeekableFile(download))
        {
            context.Request.Path = "/Xtream/Play/" + download.ExternalId;
            context.Request.QueryString = new QueryString("?download=1&name=" + Uri.EscapeDataString(download.Name));
            return false;
        }

        if (path.Contains("/PlaybackInfo", StringComparison.OrdinalIgnoreCase))
        {
            return await AnswerPlaybackInfoAsync(context, parts).ConfigureAwait(false);
        }

        int videos = Array.FindIndex(parts, part => part.Equals("videos", StringComparison.OrdinalIgnoreCase));
        if (videos >= 0 && videos + 2 < parts.Length
            && parts[videos + 2].StartsWith("live.m3u8", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(parts[videos + 1], out Guid liveItemId)
            && LiveExternalId(liveItemId) is string externalId)
        {
            string hls = "/Xtream/Hls/" + externalId + "/index.m3u8";
            context.Response.Redirect(hls);
            logger.LogInformation("Xtream redirected live HLS {ItemId} to {Url}", liveItemId, hls);
            return true;
        }

        int stream = Array.FindIndex(parts, part => part.StartsWith("stream", StringComparison.OrdinalIgnoreCase));
        if (videos < 0 || videos + 1 >= parts.Length || stream < 0 || !Guid.TryParse(parts[videos + 1], out Guid itemId))
        {
            return false;
        }

        BaseItem? item = XtreamItem(itemId);
        if (item is null)
        {
            return false;
        }

        string play = PlayUrl(context, item);
        context.Response.Redirect(play);
        logger.LogInformation("Xtream redirected stream for {Name} to {Url}", item.Name, play);
        return true;
    }

    private async Task<bool> AnswerPlaybackInfoAsync(HttpContext context, string[] parts)
    {
        int index = Array.IndexOf(parts, "Items");
        if (index < 0 || index + 1 >= parts.Length || !Guid.TryParse(parts[index + 1], out Guid itemId))
        {
            return false;
        }

        BaseItem? item = XtreamItem(itemId);
        if (item is null)
        {
            return false;
        }

        string play = PlayUrl(context, item);
        if (item.ExternalId is not null && item.RunTimeTicks is long noted)
        {
            ChannelPlayback.NoteDuration(item.ExternalId, noted);
        }

        string runtime = item.RunTimeTicks is long ticks
            ? "\"RunTimeTicks\":" + ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + ","
            : string.Empty;
        bool hls = play.Contains("/Hls/", StringComparison.Ordinal);
        string flags = hls
            ? "\"SupportsDirectPlay\":true,\"SupportsDirectStream\":false,\"SupportsTranscoding\":true,\"TranscodingUrl\":\"" + play + "\",\"TranscodingSubProtocol\":\"hls\",\"TranscodingContainer\":\"ts\""
            : "\"SupportsDirectPlay\":true,\"SupportsDirectStream\":true,\"SupportsTranscoding\":false";
        string json = "{\"MediaSources\":[{\"Id\":\"" + item.ExternalId
            + "\",\"Path\":\"" + play
            + "\",\"Protocol\":\"Http\",\"Container\":\"" + (hls ? "hls" : Container(context)) + "\",\"IsRemote\":true," + flags + ",\"RequiredHttpHeaders\":[],"
            + runtime
            + "\"MediaStreams\":[{\"Codec\":\"h264\",\"Type\":\"Video\",\"Index\":0,\"IsDefault\":true},{\"Codec\":\"aac\",\"Type\":\"Audio\",\"Index\":1,\"IsDefault\":true}]}],\"PlaySessionId\":\""
            + Guid.NewGuid().ToString("N") + "\"}";
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(json).ConfigureAwait(false);
        logger.LogInformation("Xtream answered PlaybackInfo for {Name} at {Url}", item.Name, play);
        return true;
    }

    private static string PlayUrl(HttpContext context, BaseItem item)
    {
        string agent = context.Request.Headers.UserAgent.ToString();
        bool ios = agent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
            || agent.Contains("iPad", StringComparison.OrdinalIgnoreCase)
            || agent.Contains("CFNetwork", StringComparison.OrdinalIgnoreCase);
        bool browser = agent.Contains("Mozilla", StringComparison.OrdinalIgnoreCase)
            && !ios
            && !agent.Contains("TV", StringComparison.OrdinalIgnoreCase)
            && !agent.Contains("Tizen", StringComparison.OrdinalIgnoreCase)
            && !agent.Contains("Web0S", StringComparison.OrdinalIgnoreCase);
        string query = ios || !browser || SeekableFile(item) ? string.Empty : "?mp4=1";
        string path = ios && !SeekableFile(item) ? "/Xtream/Hls/" + item.ExternalId + "/index.m3u8" : "/Xtream/Play/" + item.ExternalId + query;
        return $"//{context.Request.Host}{path}";
    }

    private static string Container(HttpContext context)
    {
        string agent = context.Request.Headers.UserAgent.ToString();
        bool ios = agent.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
            || agent.Contains("iPad", StringComparison.OrdinalIgnoreCase)
            || agent.Contains("CFNetwork", StringComparison.OrdinalIgnoreCase);
        return agent.Contains("Mozilla", StringComparison.OrdinalIgnoreCase) && !ios ? "mp4" : ios ? "hls" : "ts";
    }

    private static bool IsLive(Guid id)
    {
        StreamService.FromGuid(id, out int prefix, out int _, out int _, out int _);
        return prefix == StreamService.LiveTvPrefix;
    }

    private string? LiveExternalId(Guid itemId)
    {
        if (IsLive(itemId))
        {
            return itemId.ToString();
        }

        BaseItem? item = library.GetItemById(itemId);
        if (item?.ExternalId is string external && Guid.TryParse(external, out Guid externalId) && IsLive(externalId))
        {
            return external;
        }

        return null;
    }

    private static bool TryDownload(string[] parts, out Guid id)
    {
        if (parts.Length >= 3
            && parts[^1].Equals("Download", StringComparison.OrdinalIgnoreCase)
            && parts[^3].Equals("Items", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(parts[^2], out id))
        {
            return true;
        }

        id = Guid.Empty;
        return false;
    }

    private static bool TryDetail(string? path, out Guid id)
    {
        id = Guid.Empty;
        if (path is null)
        {
            return false;
        }

        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2
            && parts[^2].Equals("Items", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(parts[^1], out id);
    }

    private static bool SeekableFile(BaseItem item)
    {
        if (item.ExternalId is null || !Guid.TryParse(item.ExternalId, out Guid guid))
        {
            return false;
        }

        StreamService.FromGuid(guid, out int prefix, out int _, out int _, out int _);
        return prefix is StreamService.StreamPrefix or StreamService.EpisodePrefix;
    }

    private BaseItem? XtreamItem(Guid itemId)
    {
        BaseItem? item = library.GetItemById(itemId);
        if (item?.ExternalId is null || item.ChannelId == Guid.Empty)
        {
            return null;
        }

        BaseItem? channel = library.GetItemById(item.ChannelId);
        return channel?.Name?.StartsWith("Xtream", StringComparison.Ordinal) == true ? item : null;
    }
}
