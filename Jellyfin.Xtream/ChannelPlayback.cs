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
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading;
using Jellyfin.Xtream.Service;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Xtream;

/// <summary>
/// Points channel items at a local proxy so Jellyfin does not open the provider URL itself.
/// </summary>
public static class ChannelPlayback
{
    private static readonly ConcurrentDictionary<string, long> Durations = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records the runtime used to build a seekable VOD playlist.
    /// </summary>
    /// <param name="id">The channel item id.</param>
    /// <param name="ticks">The runtime in ticks.</param>
    public static void NoteDuration(string id, long ticks)
    {
        if (ticks > 0)
        {
            Durations[id] = ticks;
        }
    }

    /// <summary>
    /// Gets a previously recorded runtime.
    /// </summary>
    /// <param name="id">The channel item id.</param>
    /// <param name="ticks">The runtime in ticks.</param>
    /// <returns>True when a runtime is known.</returns>
    public static bool TryDuration(string id, out long ticks)
    {
        return Durations.TryGetValue(id, out ticks);
    }

    /// <summary>
    /// Rewrites a media source to the local play endpoint.
    /// </summary>
    /// <param name="source">The upstream media source.</param>
    /// <param name="appHost">The server host.</param>
    /// <param name="itemId">The channel item id.</param>
    public static void UseLocalProxy(MediaSourceInfo source, IServerApplicationHost appHost, string itemId)
    {
        string play = "/Xtream/Play/" + itemId;
        source.Id = itemId;
        source.Path = appHost.GetSmartApiUrl(IPAddress.Any) + play;
        source.EncoderPath = appHost.GetApiUrlForLocalAccess() + play;
        source.Protocol = MediaProtocol.Http;
        source.IsRemote = true;
        source.SupportsDirectPlay = true;
        source.SupportsDirectStream = true;
        source.SupportsTranscoding = true;
        source.SupportsProbing = false;
    }

    /// <summary>
    /// Writes the media source file Jellyfin reads during PlaybackInfo.
    /// </summary>
    /// <param name="appHost">The server host.</param>
    /// <param name="externalId">The channel item id.</param>
    /// <param name="channelName">The channel name used in the item id hash.</param>
    /// <param name="itemType">The library item type.</param>
    /// <param name="source">The media source.</param>
    public static void Persist(IServerApplicationHost appHost, string externalId, string channelName, Type itemType, MediaSourceInfo source)
    {
        ILibraryManager library = appHost.Resolve<ILibraryManager>();
        Guid internalId = library.GetNewItemId(externalId + channelName + "16", itemType);
        if (library.GetItemById(internalId) is not BaseItem item)
        {
            return;
        }

        item.Path = source.Path;
        if (item is Video video && !video.IsShortcut)
        {
            video.IsShortcut = true;
            video.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).GetAwaiter().GetResult();
        }

        string path = Path.Combine(item.GetInternalMetadataPath(), "channelmediasourceinfos.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { source }, Jellyfin.Extensions.Json.JsonDefaults.Options));
    }

    /// <summary>
    /// Keeps a service prefix in the title and ignores it when sorting.
    /// </summary>
    /// <param name="appHost">The server host.</param>
    /// <param name="externalId">The channel item id.</param>
    /// <param name="channelName">The channel name used in the item id hash.</param>
    /// <param name="itemType">The library item type.</param>
    /// <param name="displayName">The title, including any service prefix.</param>
    public static void KeepPrefixSort(IServerApplicationHost appHost, string externalId, string channelName, Type itemType, string displayName)
    {
        string sortName = StreamService.StripServicePrefix(displayName);
        if (string.Equals(sortName, displayName, StringComparison.Ordinal))
        {
            return;
        }

        ILibraryManager library = appHost.Resolve<ILibraryManager>();
        Guid internalId = library.GetNewItemId(externalId + channelName + "16", itemType);
        if (library.GetItemById(internalId) is not BaseItem item
            || (item.Name == displayName && item.ForcedSortName == sortName))
        {
            return;
        }

        item.Name = displayName;
        item.ForcedSortName = sortName;
        item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Writes a playable source for an Xtream channel item.
    /// </summary>
    /// <param name="appHost">The server host.</param>
    /// <param name="item">The library item.</param>
    /// <param name="force">Write a source even when the external id is not one of ours.</param>
    /// <returns>True when a source file was written.</returns>
    public static bool Save(IServerApplicationHost appHost, BaseItem item, bool force = false)
    {
        string? playId = null;
        bool catchup = false;
        if (item.ExternalId is not null && Guid.TryParse(item.ExternalId, out Guid guid))
        {
            StreamService.FromGuid(guid, out int prefix, out int _, out int _, out int _);
            if (prefix == StreamService.StreamPrefix
                || prefix == StreamService.EpisodePrefix
                || prefix == StreamService.CatchupPlayPrefix
                || prefix == StreamService.CatchupSavedPrefix
                || prefix == StreamService.CatchupSlotPrefix
                || prefix == StreamService.CatchupStreamPrefix)
            {
                playId = item.ExternalId;
                catchup = prefix != StreamService.StreamPrefix && prefix != StreamService.EpisodePrefix;
            }
        }

        if (playId is null && !force)
        {
            return false;
        }

        string play = playId is not null
            ? appHost.GetSmartApiUrl(IPAddress.Any) + "/Xtream/Play/" + playId
            : item.Path?.StartsWith("http", StringComparison.OrdinalIgnoreCase) == true
                ? item.Path
                : appHost.GetSmartApiUrl(IPAddress.Any) + "/Xtream/Play/" + item.Id;
        MediaSourceInfo source = new()
        {
            Container = catchup ? "ts" : "mp4",
            Id = item.ExternalId,
            IsRemote = true,
            MediaStreams = [new() { Codec = "h264", Index = 0, IsDefault = true, Type = MediaStreamType.Video }],
            Path = play,
            Protocol = MediaProtocol.Http,
            SupportsDirectPlay = true,
            SupportsDirectStream = true,
            SupportsProbing = false,
        };
        string path = Path.Combine(item.GetInternalMetadataPath(), "channelmediasourceinfos.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new[] { source }, Jellyfin.Extensions.Json.JsonDefaults.Options));
        if (item is Video video)
        {
            video.IsShortcut = true;
            if (!string.Equals(video.Path, play, StringComparison.Ordinal))
            {
                video.Path = play;
            }

            video.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).GetAwaiter().GetResult();
        }

        return true;
    }

    /// <summary>
    /// Maps a container extension to a small integer stored in a channel item id.
    /// </summary>
    /// <param name="extension">The container extension.</param>
    /// <returns>The extension code.</returns>
    public static int ExtensionCode(string? extension) => extension?.ToLowerInvariant() switch
    {
        "mp4" => 1,
        "mkv" => 2,
        "avi" => 3,
        "ts" => 4,
        "m3u8" => 5,
        _ => 0,
    };

    /// <summary>
    /// Maps an extension code back to a container extension.
    /// </summary>
    /// <param name="code">The extension code.</param>
    /// <returns>The extension, or mp4 when unknown.</returns>
    public static string ExtensionFromCode(int code) => code switch
    {
        2 => "mkv",
        3 => "avi",
        4 => "ts",
        5 => "m3u8",
        _ => "mp4",
    };
}
