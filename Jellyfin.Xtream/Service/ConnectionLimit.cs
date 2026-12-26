// Copyright (C) 2022 Kevin Jilissen
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Client.Models;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Counts panel streams this plugin has open and refuses a new one at the account limit.
/// </summary>
public static class ConnectionLimit
{
    private static readonly ConcurrentDictionary<string, byte> Held = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase);
    private static int _max = -1;
    private static int _panelActive;
    private static DateTime _checkedUtc = DateTime.MinValue;

    /// <summary>
    /// Gets the number of panel streams this plugin is holding.
    /// </summary>
    public static int HeldCount => Held.Count;

    /// <summary>
    /// Gets whether this plugin already holds the slot.
    /// </summary>
    /// <param name="key">The stream key.</param>
    /// <returns>True when the slot is held.</returns>
    public static bool IsHeld(string key)
    {
        return Held.ContainsKey(key);
    }

    /// <summary>
    /// Records what a held slot is being used for.
    /// </summary>
    /// <param name="key">The stream key.</param>
    /// <param name="label">A short description.</param>
    public static void Note(string key, string label)
    {
        Labels.AddOrUpdate(key, label, (_, existing) => existing.Contains(label, StringComparison.Ordinal) ? existing : existing + "; " + label);
    }

    /// <summary>
    /// Gets a readable list of held slots.
    /// </summary>
    /// <returns>One line, or "none".</returns>
    public static string Describe()
    {
        if (Held.IsEmpty)
        {
            return "none";
        }

        return string.Join(" | ", Held.Keys.Select(key => Labels.TryGetValue(key, out string? label) ? label : key));
    }

    /// <summary>
    /// Takes a slot for a new panel stream. Joining an existing key does not use another slot.
    /// </summary>
    /// <param name="key">The stream key.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>False when the account is already at its limit.</returns>
    public static async Task<bool> TryAcquireAsync(string key, CancellationToken cancellationToken)
    {
        if (Held.ContainsKey(key))
        {
            return true;
        }

        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        lock (Held)
        {
            if (Held.ContainsKey(key))
            {
                return true;
            }

            int used = Held.Count;
            int max = _max < 0 ? 1 : _max;
            if (Plugin.Instance.Configuration.EnforceConnectionLimit && max > 0 && used >= max)
            {
                return false;
            }

            return Held.TryAdd(key, 0);
        }
    }

    /// <summary>
    /// Releases a slot when the panel stream closes.
    /// </summary>
    /// <param name="key">The stream key.</param>
    public static void Release(string key)
    {
        Held.TryRemove(key, out _);
        Labels.TryRemove(key, out _);
    }

    /// <summary>
    /// Drops every slot this plugin is holding.
    /// </summary>
    public static void ReleaseAll()
    {
        foreach (string key in Held.Keys)
        {
            Release(key);
        }
    }

    private static async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow - _checkedUtc < TimeSpan.FromSeconds(15))
        {
            return;
        }

        try
        {
            PlayerApi info = await Plugin.Instance.GetAccountAsync(cancellationToken).ConfigureAwait(false);
            _max = info.UserInfo.MaxConnections;
            _panelActive = info.UserInfo.ActiveCons;
            _checkedUtc = DateTime.UtcNow;
        }
        catch (Exception)
        {
            _checkedUtc = DateTime.UtcNow;
        }
    }
}
