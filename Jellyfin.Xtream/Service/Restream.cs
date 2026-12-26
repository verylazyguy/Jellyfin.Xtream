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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// A live stream implementation that can be restreamed.
/// </summary>
public class Restream : ILiveStream, IDirectStreamProvider, IDisposable
{
    /// <summary>
    /// The global constant for the restream tuner host.
    /// </summary>
    public const string TunerHost = "Xtream-Restream";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Feed> Feeds = new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> RecordingFiles = new(StringComparer.OrdinalIgnoreCase);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Restream> Active = new(StringComparer.OrdinalIgnoreCase);

    private readonly WrappedBufferStream _buffer;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _tokenSource;
    private readonly string _url;

    private Task? _copyTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="Restream"/> class.
    /// </summary>
    /// <param name="appHost">Instance of the <see cref="IServerApplicationHost"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    /// <param name="mediaSource">The media which must be restreamed.</param>
    public Restream(IServerApplicationHost appHost, IHttpClientFactory httpClientFactory, ILogger logger, MediaSourceInfo mediaSource)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        MediaSource = mediaSource;

        _buffer = new WrappedBufferStream(64 * 1024 * 1024);
        _tokenSource = new CancellationTokenSource();

        OriginalStreamId = MediaSource.Id;
        UniqueId = Guid.NewGuid().ToString();

        _url = MediaSource.Path;
        string path = $"/LiveTv/LiveStreamFiles/{UniqueId}/stream.ts";
        MediaSource.Path = appHost.GetSmartApiUrl(IPAddress.Any) + path;
        MediaSource.EncoderPath = appHost.GetApiUrlForLocalAccess() + path;
        MediaSource.Protocol = MediaProtocol.Http;
    }

    /// <inheritdoc />
    public int ConsumerCount { get; set; }

    /// <inheritdoc />
    public string OriginalStreamId { get; set; }

    /// <inheritdoc />
    public string TunerHostId => TunerHost;

    /// <inheritdoc />
    public bool EnableStreamSharing => true;

    /// <inheritdoc />
    public MediaSourceInfo MediaSource { get; set; }

    /// <inheritdoc />
    public string UniqueId { get; init; }

    /// <summary>
    /// Closes every restream and shared feed this plugin opened.
    /// </summary>
    public static void StopAll()
    {
        foreach (Restream restream in Active.Values)
        {
            try
            {
                restream._tokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            restream.Dispose();
        }

        foreach (Feed feed in Feeds.Values)
        {
            feed.Stop();
        }

        Feeds.Clear();
        Active.Clear();
    }

    /// <inheritdoc />
    public Task Open(CancellationToken openCancellationToken)
    {
        _ = openCancellationToken;
        if (_copyTask != null)
        {
            _logger.LogWarning("Restream for channel {ChannelId} is already open.", MediaSource.Id);
            return Task.CompletedTask;
        }

        Active[MediaSource.Id] = this;
        _logger.LogInformation("Starting restream for channel {ChannelId}.", MediaSource.Id);
        _copyTask = PumpAsync(_tokenSource.Token);
        return Task.CompletedTask;
    }

    private async Task PumpAsync(CancellationToken cancellationToken)
    {
        Stream? feed = OpenFeed(MediaSource.Id, _url);
        if (feed is null)
        {
            Active.TryRemove(MediaSource.Id, out _);
            _copyTask = null;
            return;
        }

        try
        {
            await feed.CopyToAsync(_buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await feed.DisposeAsync().ConfigureAwait(false);
            Active.TryRemove(MediaSource.Id, out _);
            _copyTask = null;
        }
    }

    /// <inheritdoc />
    public async Task Close()
    {
        Active.TryRemove(MediaSource.Id, out _);
        if (_copyTask == null)
        {
            return;
        }

        await _tokenSource.CancelAsync().ConfigureAwait(false);
        await _copyTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes the file a recording is writing so playback can read it.
    /// </summary>
    /// <param name="mediaSourceId">The media source id.</param>
    /// <param name="path">The recording file, or null when the recording stops.</param>
    public static void SetRecordingFile(string mediaSourceId, string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            RecordingFiles.TryRemove(mediaSourceId, out _);
            return;
        }

        RecordingFiles[mediaSourceId] = path;
    }

    /// <summary>
    /// Gets the recording file published for a channel or media source.
    /// </summary>
    /// <param name="key">The channel id or media source id.</param>
    /// <param name="path">The recording file.</param>
    /// <returns>True when a recording file is available.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "The path is a recording file this plugin wrote, not a request path.")]
    public static bool TryRecordingFile(string key, out string? path)
    {
        return RecordingFiles.TryGetValue(key, out path) && File.Exists(path);
    }

    /// <summary>
    /// Stops playback from a recording file.
    /// </summary>
    /// <param name="path">The recording file.</param>
    public static void ClearRecordingFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        foreach (System.Collections.Generic.KeyValuePair<string, string> pair in RecordingFiles)
        {
            if (string.Equals(pair.Value, path, StringComparison.OrdinalIgnoreCase))
            {
                RecordingFiles.TryRemove(pair.Key, out _);
            }
        }
    }

    /// <summary>
    /// Returns a reader for an already open live stream, so a recording does not open a second connection.
    /// </summary>
    /// <param name="mediaSourceId">The media source id.</param>
    /// <returns>The reader, or null when nobody is watching.</returns>
    public static Stream? SharedReader(string mediaSourceId)
    {
        return Active.TryGetValue(mediaSourceId, out Restream? restream)
            ? new WrappedBufferReadStream(restream._buffer, () => restream._copyTask != null)
            : null;
    }

    /// <inheritdoc />
    public Stream GetStream()
    {
        if (_copyTask == null)
        {
            _logger.LogWarning("Restream for channel {ChannelId} was not opened.", MediaSource.Id);
            _ = Open(CancellationToken.None);
        }

        _logger.LogInformation("Opening restream {Count} for channel {ChannelId}.", ConsumerCount, MediaSource.Id);
        if (RecordingFiles.TryGetValue(MediaSource.Id, out string? recording) && File.Exists(recording))
        {
            _logger.LogInformation("Restream {ChannelId} is reading recording {Path}", MediaSource.Id, recording);
            return new GrowingFileStream(recording);
        }

        return new WrappedBufferReadStream(_buffer, null, true);
    }

    /// <summary>
    /// Disposes the fields.
    /// </summary>
    /// <param name="disposing">Whether or not to dispose.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            Active.TryRemove(MediaSource.Id, out _);
            _buffer.Dispose();
            _tokenSource.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Implement IDisposable.
        // Do not make this method virtual.
        // A derived class should not be able to override this method.
        Dispose(true);
        // This object will be cleaned up by the Dispose method.
        // Therefore, you should call GC.SuppressFinalize to
        // take this object off the finalization queue
        // and prevent finalization code for this object
        // from executing a second time.
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Opens the one panel connection for this channel and returns a reader.
    /// </summary>
    /// <param name="key">The media source id.</param>
    /// <param name="panelUrl">The panel stream URL.</param>
    /// <returns>A reader, or null when the account is at its connection limit.</returns>
    public static Stream? OpenFeed(string key, string panelUrl)
    {
        if (Feeds.TryGetValue(key, out Feed? existing))
        {
            existing.Increment();
            return new FeedStream(existing, key);
        }

        if (!ConnectionLimit.TryAcquireAsync(key, CancellationToken.None).GetAwaiter().GetResult())
        {
            return null;
        }

        ConnectionLimit.Note(key, "upstream " + panelUrl[(panelUrl.LastIndexOf('/') + 1)..]);

        Feed created = new(key, panelUrl);
        if (!Feeds.TryAdd(key, created))
        {
            created.Stop();
            ConnectionLimit.Release(key);
            return OpenFeed(key, panelUrl);
        }

        created.Increment();
        return new FeedStream(created, key);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "Stopped when the last reader leaves.")]
    private sealed class Feed
    {
        private readonly WrappedBufferStream _buffer = new(64 * 1024 * 1024);
        private readonly CancellationTokenSource _cts = new();
        private readonly byte[] _header = new byte[64 * 1024];
        private readonly string _key;
        private int _refs;
        private int _headerLength;

        public Feed(string key, string url)
        {
            _key = key;
            _ = Run(url, _cts.Token);
        }

        public WrappedBufferStream Buffer => _buffer;

        public int HeaderLength => Volatile.Read(ref _headerLength);

        public bool IsOpen => !_cts.IsCancellationRequested;

        public void CopyHeader(byte[] destination, int destinationOffset, int sourceOffset, int count)
        {
            Array.Copy(_header, sourceOffset, destination, destinationOffset, count);
        }

        public void Increment()
        {
            Interlocked.Increment(ref _refs);
        }

        public int Decrement()
        {
            return Interlocked.Decrement(ref _refs);
        }

        public void Stop()
        {
            _cts.Cancel();
        }

        private async Task Run(string url, CancellationToken cancellationToken)
        {
            using HttpClient client = new() { Timeout = Timeout.InfiniteTimeSpan };
            string userAgent = Plugin.Instance.Configuration.UserAgent;
            if (string.IsNullOrWhiteSpace(userAgent))
            {
                userAgent = "IPTVSmartersPro";
            }

            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    await using (input.ConfigureAwait(false))
                    {
                        byte[] chunk = new byte[16 * 1024];
                        while (true)
                        {
                            int n = await input.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                            if (n == 0)
                            {
                                break;
                            }

                            if (_headerLength < _header.Length)
                            {
                                int take = Math.Min(n, _header.Length - _headerLength);
                                chunk.AsSpan(0, take).CopyTo(_header.AsSpan(_headerLength));
                                Volatile.Write(ref _headerLength, _headerLength + take);
                            }

                            await _buffer.WriteAsync(chunk.AsMemory(0, n), cancellationToken).ConfigureAwait(false);
                        }
                    }

                    break;
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }

            Stop();
            if (Feeds.TryRemove(_key, out _))
            {
                ConnectionLimit.Release(_key);
            }
        }
    }

    private sealed class FeedStream : Stream
    {
        private readonly Feed _feed;
        private readonly WrappedBufferReadStream _inner;
        private readonly string _key;
        private int _released;
        private int _headerSent;

        public FeedStream(Feed feed, string key)
        {
            _feed = feed;
            _inner = new WrappedBufferReadStream(feed.Buffer, () => feed.IsOpen);
            _key = key;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _inner.Position;
            set
            {
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int headerLength = _feed.HeaderLength;
            if (_headerSent < headerLength)
            {
                int take = Math.Min(count, headerLength - _headerSent);
                _feed.CopyHeader(buffer, offset, _headerSent, take);
                _headerSent += take;
                return take;
            }

            return _inner.Read(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _released, 1) == 0)
            {
                _inner.Dispose();
                if (Feeds.TryGetValue(_key, out Feed? feed) && feed.Decrement() <= 0 && Feeds.TryRemove(_key, out _))
                {
                    feed.Stop();
                    ConnectionLimit.Release(_key);
                }
            }

            base.Dispose(disposing);
        }
    }

    private sealed class GrowingFileStream : Stream
    {
        private readonly FileStream _file;
        private readonly string _path;

        public GrowingFileStream(string path)
        {
            _path = path;
            _file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _file.Length;

        public override long Position
        {
            get => _file.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _file.Read(buffer, offset, count);
            while (read == 0 && RecordingFiles.Values.Contains(_path))
            {
                Thread.Sleep(200);
                read = _file.Read(buffer, offset, count);
            }

            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _file.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
