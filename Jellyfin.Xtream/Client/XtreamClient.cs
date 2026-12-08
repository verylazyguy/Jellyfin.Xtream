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
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Client.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

#pragma warning disable CS1591
namespace Jellyfin.Xtream.Client;

/// <summary>
/// The Xtream API client implementation.
/// </summary>
/// <remarks>
/// Initializes a new instance of the <see cref="XtreamClient"/> class.
/// </remarks>
/// <param name="client">The HTTP client used.</param>
/// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
public class XtreamClient(HttpClient client, ILogger<XtreamClient> logger) : IDisposable, IXtreamClient
{
    private readonly XmltvGuide _xmltvGuide = new(logger);
    private readonly JsonSerializerSettings _serializerSettings = new()
    {
        Error = NullableEventHandler(logger),
    };

    public void UpdateUserAgent()
    {
        client.DefaultRequestHeaders.UserAgent.Clear();
        string configured = Plugin.Instance.Configuration.UserAgent;
        if (string.IsNullOrWhiteSpace(configured))
        {
            ProductHeaderValue header = new("Jellyfin.Xtream", Assembly.GetExecutingAssembly().GetName().Version?.ToString());
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(header));
        }
        else if (!client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", configured))
        {
            logger.LogError("Failed to set Xtream User-Agent to {UserAgent}", configured);
        }

        logger.LogInformation("Xtream User-Agent is {UserAgent}", client.DefaultRequestHeaders.UserAgent);
    }

    /// <summary>
    /// Ignores error events if the target property is nullable.
    /// </summary>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    /// <returns>An event handler using the given logger.</returns>
    public static EventHandler<ErrorEventArgs> NullableEventHandler(ILogger<XtreamClient> logger)
    {
        return (object? sender, ErrorEventArgs args) =>
        {
            if (args.ErrorContext.OriginalObject?.GetType() is Type type && args.ErrorContext.Member is string jsonName)
            {
                PropertyInfo? property = type.GetProperties().FirstOrDefault((p) =>
                {
                    CustomAttributeData? attribute = p.CustomAttributes.FirstOrDefault(a => a.AttributeType == typeof(JsonPropertyAttribute));
                    if (attribute == null)
                    {
                        return false;
                    }

                    if (attribute.ConstructorArguments.Count > 0)
                    {
                        // Attribute contains a `propertyName`.
                        string? value = attribute.ConstructorArguments.First().Value as string;
                        return jsonName.Equals(value, StringComparison.Ordinal);
                    }
                    else
                    {
                        // Attribute does not contain a `propertyName`, compare with the name of the property itself.
                        return jsonName.Equals(p.Name, StringComparison.Ordinal);
                    }
                });

                if (property != null && Nullable.GetUnderlyingType(property.PropertyType) != null)
                {
                    logger.LogDebug("Property `{0}` (`{1}` in JSON) is nullable, ignoring parsing error!", property.Name, jsonName);
                    logger.LogDebug("Stack trace: {0}", new System.Diagnostics.StackTrace());
                    args.ErrorContext.Handled = true;
                }
            }
        };
    }

    private async Task<T> QueryApi<T>(ConnectionInfo connectionInfo, string urlPath, CancellationToken cancellationToken)
    {
        Uri uri = new Uri(connectionInfo.BaseUrl + urlPath);
        string jsonContent = await client.GetStringAsync(uri, cancellationToken).ConfigureAwait(false);
        return JsonConvert.DeserializeObject<T>(jsonContent, _serializerSettings)!;
    }

    public Task<PlayerApi> GetUserAndServerInfoAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken) =>
        QueryApi<PlayerApi>(
          connectionInfo,
          $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}",
          cancellationToken);

    public Task<List<Series>> GetSeriesByCategoryAsync(ConnectionInfo connectionInfo, int categoryId, CancellationToken cancellationToken) =>
         QueryApi<List<Series>>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_series&category_id={categoryId}",
           cancellationToken);

    public Task<SeriesStreamInfo> GetSeriesStreamsBySeriesAsync(ConnectionInfo connectionInfo, int seriesId, CancellationToken cancellationToken) =>
         QueryApi<SeriesStreamInfo>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_series_info&series_id={seriesId}",
           cancellationToken);

    public Task<List<StreamInfo>> GetVodStreamsByCategoryAsync(ConnectionInfo connectionInfo, int categoryId, CancellationToken cancellationToken) =>
         QueryApi<List<StreamInfo>>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_vod_streams&category_id={categoryId}",
           cancellationToken);

    public Task<VodStreamInfo> GetVodInfoAsync(ConnectionInfo connectionInfo, int streamId, CancellationToken cancellationToken) =>
         QueryApi<VodStreamInfo>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_vod_info&vod_id={streamId}",
           cancellationToken);

    public Task<List<StreamInfo>> GetLiveStreamsAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken) =>
         QueryApi<List<StreamInfo>>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_live_streams",
           cancellationToken);

    public Task<List<StreamInfo>> GetLiveStreamsByCategoryAsync(ConnectionInfo connectionInfo, int categoryId, CancellationToken cancellationToken) =>
         QueryApi<List<StreamInfo>>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_live_streams&category_id={categoryId}",
           cancellationToken);

    public Task<List<Category>> GetSeriesCategoryAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken) =>
         QueryApi<List<Category>>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_series_categories",
           cancellationToken);

    public Task<List<Category>> GetVodCategoryAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken) =>
         QueryApi<List<Category>>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_vod_categories",
           cancellationToken);

    public Task<List<Category>> GetLiveCategoryAsync(ConnectionInfo connectionInfo, CancellationToken cancellationToken) =>
         QueryApi<List<Category>>(
           connectionInfo,
           $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action=get_live_categories",
           cancellationToken);

    public async Task<EpgListings> GetEpgInfoAsync(ConnectionInfo connectionInfo, int streamId, CancellationToken cancellationToken)
    {
        EpgListings xmltv = await _xmltvGuide.GetAsync(
            connectionInfo,
            client.DefaultRequestHeaders.UserAgent.ToString(),
            streamId,
            token => GetLiveStreamsAsync(connectionInfo, token),
            cancellationToken).ConfigureAwait(false);
        EpgListings table = await FetchEpgAsync(connectionInfo, streamId, "get_simple_data_table", cancellationToken).ConfigureAwait(false);
        if (CoversNow(table))
        {
            return table;
        }

        EpgListings shortEpg = await FetchEpgAsync(connectionInfo, streamId, "get_short_epg&limit=300", cancellationToken).ConfigureAwait(false);
        if (CoversNow(shortEpg))
        {
            return shortEpg;
        }

        if (CoversNow(xmltv))
        {
            return xmltv;
        }

        if (table.Listings.Count > 0)
        {
            return table;
        }

        return shortEpg.Listings.Count > 0 ? shortEpg : xmltv;
    }

    private static bool CoversNow(EpgListings listings)
    {
        DateTime start = DateTime.UtcNow.AddHours(-2);
        DateTime end = DateTime.UtcNow.AddHours(12);
        return listings.Listings.Any(epg => epg.End > start && epg.Start < end);
    }

    private async Task<EpgListings> FetchEpgAsync(ConnectionInfo connectionInfo, int streamId, string action, CancellationToken cancellationToken)
    {
        try
        {
            Uri uri = new(connectionInfo.BaseUrl + $"/player_api.php?username={connectionInfo.UserName}&password={connectionInfo.Password}&action={action}&stream_id={streamId}");
            string json = (await client.GetStringAsync(uri, cancellationToken).ConfigureAwait(false)).Trim();
            if (json.Length == 0 || json[0] == '<')
            {
                return new EpgListings();
            }

            List<EpgInfo> listings = json[0] == '['
                ? JsonConvert.DeserializeObject<List<EpgInfo>>(json, _serializerSettings) ?? []
                : JsonConvert.DeserializeObject<EpgListings>(json, _serializerSettings)?.Listings?.ToList() ?? [];
            foreach (EpgInfo epg in listings)
            {
                if (epg.Start.Year < 2000 && epg.StartLocalTime.Year > 2000)
                {
                    epg.Start = DateTime.SpecifyKind(epg.StartLocalTime, DateTimeKind.Local).ToUniversalTime();
                }

                if (epg.End.Year < 2000 && epg.EndLocalTime.Year > 2000)
                {
                    epg.End = DateTime.SpecifyKind(epg.EndLocalTime, DateTimeKind.Local).ToUniversalTime();
                }

                if (epg.Start.Year > 2100)
                {
                    epg.Start = DateTime.UnixEpoch.AddMilliseconds((long)(epg.Start - DateTime.UnixEpoch).TotalSeconds);
                }

                if (epg.End.Year > 2100)
                {
                    epg.End = DateTime.UnixEpoch.AddMilliseconds((long)(epg.End - DateTime.UnixEpoch).TotalSeconds);
                }
            }

            listings.RemoveAll(epg => epg.Start.Year < 2000 || epg.End <= epg.Start);
            return new EpgListings { Listings = listings };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogDebug(ex, "Xtream {Action} failed for stream {StreamId}", action, streamId);
            return new EpgListings();
        }
    }

    /// <summary>
    /// Dispose the HTTP client.
    /// </summary>
    /// <param name="b">Unused.</param>
    protected virtual void Dispose(bool b)
    {
        client?.Dispose();
        _xmltvGuide.Dispose();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }
}
