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
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Xtream.Client.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Client;

/// <summary>
/// Loads the panel XMLTV file once and looks up programmes by epg_channel_id.
/// </summary>
public sealed class XmltvGuide : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ILogger _logger;
    private Dictionary<int, string>? _epgChannelIds;
    private Dictionary<int, string>? _streamNames;
    private Dictionary<string, List<EpgInfo>>? _index;
    private DateTime _loadedUtc;
    private TimeSpan _ttl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Initializes a new instance of the <see cref="XmltvGuide"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public XmltvGuide(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Returns XMLTV programmes for the stream, or an empty list.
    /// </summary>
    /// <param name="connectionInfo">Panel credentials.</param>
    /// <param name="userAgent">User-Agent already configured for the panel.</param>
    /// <param name="streamId">Xtream stream id.</param>
    /// <param name="loadStreams">Loads live streams for epg_channel_id.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>Listings for the stream.</returns>
    public async Task<EpgListings> GetAsync(
        ConnectionInfo connectionInfo,
        string userAgent,
        int streamId,
        Func<CancellationToken, Task<List<StreamInfo>>> loadStreams,
        CancellationToken cancellationToken)
    {
        Dictionary<string, List<EpgInfo>> index = await EnsureAsync(connectionInfo, userAgent, loadStreams, cancellationToken).ConfigureAwait(false);
        string epgId = _epgChannelIds != null && _epgChannelIds.TryGetValue(streamId, out string? id) ? id : string.Empty;
        string streamName = _streamNames != null && _streamNames.TryGetValue(streamId, out string? name) ? name : string.Empty;
        if (index.TryGetValue(epgId, out List<EpgInfo>? byId) && epgId.Length > 0)
        {
            return new EpgListings { Listings = byId };
        }

        if (streamName.Length > 0 && index.TryGetValue(streamName, out List<EpgInfo>? byName))
        {
            return new EpgListings { Listings = byName };
        }

        return new EpgListings();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _lock.Dispose();
    }

    private async Task<Dictionary<string, List<EpgInfo>>> EnsureAsync(
        ConnectionInfo connectionInfo,
        string userAgent,
        Func<CancellationToken, Task<List<StreamInfo>>> loadStreams,
        CancellationToken cancellationToken)
    {
        if (_index != null && DateTime.UtcNow - _loadedUtc < _ttl)
        {
            return _index;
        }

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_index != null && DateTime.UtcNow - _loadedUtc < _ttl)
            {
                return _index;
            }

            Dictionary<string, List<EpgInfo>> index = new(StringComparer.OrdinalIgnoreCase);
            Uri uri = new(connectionInfo.BaseUrl + $"/xmltv.php?username={connectionInfo.UserName}&password={connectionInfo.Password}");
            using HttpClient download = new(new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                CheckCertificateRevocationList = true,
            })
            {
                Timeout = TimeSpan.FromMinutes(5),
            };
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                download.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
            }

            using HttpResponseMessage response = await download.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("xmltv.php returned {Status}", (int)response.StatusCode);
                Remember(index, [], TimeSpan.FromMinutes(2));
                return index;
            }

            Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (body.ConfigureAwait(false))
            {
                index = await ParseAsync(body, cancellationToken).ConfigureAwait(false);
            }

            List<StreamInfo> streams = await loadStreams(cancellationToken).ConfigureAwait(false);
            Remember(index, streams, TimeSpan.FromMinutes(30));
            _logger.LogInformation("Loaded XMLTV with {Channels} channel keys", index.Count);
            return index;
        }
        finally
        {
            _lock.Release();
        }
    }

    private void Remember(Dictionary<string, List<EpgInfo>> index, IReadOnlyList<StreamInfo> streams, TimeSpan ttl)
    {
        Dictionary<int, string> ids = [];
        Dictionary<int, string> names = [];
        foreach (StreamInfo stream in streams)
        {
            ids[stream.StreamId] = stream.EpgChannelId ?? string.Empty;
            names[stream.StreamId] = stream.Name ?? string.Empty;
        }

        _epgChannelIds = ids;
        _streamNames = names;
        _index = index;
        _loadedUtc = DateTime.UtcNow;
        _ttl = ttl;
    }

    private static async Task<Dictionary<string, List<EpgInfo>>> ParseAsync(Stream body, CancellationToken cancellationToken)
    {
        Dictionary<string, List<EpgInfo>> index = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, List<string>> namesById = new(StringComparer.OrdinalIgnoreCase);
        int nextId = 1;
        using XmlReader reader = XmlReader.Create(body, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Parse, XmlResolver = null });
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (reader.Name == "channel" && !reader.IsEmptyElement)
            {
                string channelId = reader.GetAttribute("id") ?? string.Empty;
                int channelDepth = reader.Depth;
                while (await reader.ReadAsync().ConfigureAwait(false) && reader.Depth > channelDepth)
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.Name == "display-name" && channelId.Length > 0)
                    {
                        string displayName = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        if (displayName.Length == 0)
                        {
                            continue;
                        }

                        if (!namesById.TryGetValue(channelId, out List<string>? names))
                        {
                            names = [];
                            namesById[channelId] = names;
                        }

                        names.Add(displayName);
                    }
                }

                continue;
            }

            if (reader.Name != "programme")
            {
                continue;
            }

            string channel = reader.GetAttribute("channel") ?? string.Empty;
            if (!TryParseTime(reader.GetAttribute("start"), out DateTime start)
                || !TryParseTime(reader.GetAttribute("stop"), out DateTime stop)
                || stop < DateTime.UtcNow.AddDays(-14))
            {
                continue;
            }

            string title = string.Empty;
            string desc = string.Empty;
            if (!reader.IsEmptyElement)
            {
                int depth = reader.Depth;
                while (await reader.ReadAsync().ConfigureAwait(false) && reader.Depth > depth)
                {
                    if (reader.NodeType != XmlNodeType.Element)
                    {
                        continue;
                    }

                    if (reader.Name == "title" && title.Length == 0)
                    {
                        title = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                    }
                    else if (reader.Name == "desc" && desc.Length == 0)
                    {
                        desc = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                    }
                }
            }

            if (channel.Length == 0 || title.Length == 0)
            {
                continue;
            }

            if (!index.TryGetValue(channel, out List<EpgInfo>? list))
            {
                list = [];
                index[channel] = list;
            }

            list.Add(new EpgInfo
            {
                Description = desc,
                End = stop,
                Id = nextId++,
                Start = start,
                StartLocalTime = DateTime.SpecifyKind(start.ToLocalTime(), DateTimeKind.Unspecified),
                Title = title,
            });
        }

        foreach (KeyValuePair<string, List<string>> pair in namesById)
        {
            if (!index.TryGetValue(pair.Key, out List<EpgInfo>? programmes))
            {
                continue;
            }

            foreach (string displayName in pair.Value)
            {
                if (!index.ContainsKey(displayName))
                {
                    index[displayName] = programmes;
                }
            }
        }

        return index;
    }

    private static bool TryParseTime(string? value, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(value) || value.Length < 14)
        {
            return false;
        }

        string zone = value.Length >= 20 ? value[15..] : "+0000";
        if (zone.Length == 5)
        {
            zone = zone.Insert(3, ":");
        }

        if (!DateTimeOffset.TryParseExact(value[..14] + zone, "yyyyMMddHHmmsszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset parsed))
        {
            return false;
        }

        utc = parsed.UtcDateTime;
        return true;
    }
}
