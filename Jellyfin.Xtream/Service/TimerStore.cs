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
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.LiveTv;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Persists Live TV timers for Xtream recordings.
/// </summary>
/// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
public class TimerStore(IApplicationPaths applicationPaths)
{
    private readonly object _fileLock = new();
    private readonly ConcurrentDictionary<string, TimerInfo> _timers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SeriesTimerInfo> _seriesTimers = new(StringComparer.OrdinalIgnoreCase);

    private string TimersPath => Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Xtream.timers.json");

    private string SeriesTimersPath => Path.Combine(applicationPaths.PluginConfigurationsPath, "Jellyfin.Xtream.series-timers.json");

    /// <summary>
    /// Loads persisted timers from disk.
    /// </summary>
    public void Load()
    {
        LoadFile(TimersPath, _timers);
        LoadFile(SeriesTimersPath, _seriesTimers);
    }

    /// <summary>
    /// Gets all one-shot timers.
    /// </summary>
    /// <returns>The timers.</returns>
    public IEnumerable<TimerInfo> GetTimers() => _timers.Values;

    /// <summary>
    /// Gets all series timers.
    /// </summary>
    /// <returns>The series timers.</returns>
    public IEnumerable<SeriesTimerInfo> GetSeriesTimers() => _seriesTimers.Values;

    /// <summary>
    /// Tries to get a timer by id.
    /// </summary>
    /// <param name="id">The timer id.</param>
    /// <param name="timer">The timer when found.</param>
    /// <returns>True when found.</returns>
    public bool TryGetTimer(string id, out TimerInfo? timer) => _timers.TryGetValue(id, out timer);

    /// <summary>
    /// Adds or replaces a timer and persists.
    /// </summary>
    /// <param name="timer">The timer.</param>
    public void UpsertTimer(TimerInfo timer)
    {
        ArgumentException.ThrowIfNullOrEmpty(timer.Id);
        _timers[timer.Id] = timer;
        Save(_timers, TimersPath);
    }

    /// <summary>
    /// Removes a timer and persists.
    /// </summary>
    /// <param name="id">The timer id.</param>
    /// <returns>True when removed.</returns>
    public bool RemoveTimer(string id)
    {
        bool removed = _timers.TryRemove(id, out _);
        if (removed)
        {
            Save(_timers, TimersPath);
        }

        return removed;
    }

    /// <summary>
    /// Adds or replaces a series timer and persists.
    /// </summary>
    /// <param name="timer">The series timer.</param>
    public void UpsertSeriesTimer(SeriesTimerInfo timer)
    {
        ArgumentException.ThrowIfNullOrEmpty(timer.Id);
        _seriesTimers[timer.Id] = timer;
        Save(_seriesTimers, SeriesTimersPath);
    }

    /// <summary>
    /// Removes a series timer and persists.
    /// </summary>
    /// <param name="id">The series timer id.</param>
    /// <returns>True when removed.</returns>
    public bool RemoveSeriesTimer(string id)
    {
        bool removed = _seriesTimers.TryRemove(id, out _);
        if (removed)
        {
            Save(_seriesTimers, SeriesTimersPath);
        }

        return removed;
    }

    /// <summary>
    /// Tries to get a timer by program id.
    /// </summary>
    /// <param name="programId">The program id.</param>
    /// <param name="timer">The timer when found.</param>
    /// <returns>True when found.</returns>
    public bool TryGetTimerByProgramId(string programId, out TimerInfo? timer)
    {
        timer = null;
        if (string.IsNullOrEmpty(programId))
        {
            return false;
        }

        foreach (TimerInfo candidate in _timers.Values)
        {
            if (string.Equals(candidate.ProgramId, programId, StringComparison.OrdinalIgnoreCase))
            {
                timer = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns whether a program already has a timer.
    /// </summary>
    /// <param name="programId">The program id.</param>
    /// <returns>True when a timer exists.</returns>
    public bool HasProgramTimer(string programId) => TryGetTimerByProgramId(programId, out _);

    private static void LoadFile<T>(string path, ConcurrentDictionary<string, T> dest)
        where T : class
    {
        if (!File.Exists(path))
        {
            return;
        }

        string json = File.ReadAllText(path);
        List<T>? items = JsonConvert.DeserializeObject<List<T>>(json);
        if (items is null)
        {
            return;
        }

        dest.Clear();
        foreach (T item in items)
        {
            string? id = item switch
            {
                TimerInfo timer => timer.Id,
                SeriesTimerInfo series => series.Id,
                _ => null
            };

            if (!string.IsNullOrEmpty(id))
            {
                dest[id] = item;
            }
        }
    }

    private void Save<T>(ConcurrentDictionary<string, T> source, string path)
    {
        lock (_fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string json = JsonConvert.SerializeObject(source.Values, Formatting.Indented);
            File.WriteAllText(path, json);
        }
    }
}
