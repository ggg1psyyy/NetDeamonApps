using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace NetDeamon.apps.PVControl;

/// <summary>
/// A total PVControl adds to itself (the cost sums, the cost meters, a load's energy and cost): a start value — once known —
/// plus everything added since the app started. Until the start value is known what is added waits on top of it, so a
/// start while HA's state isn't readable yet never begins at 0 (live 2026-12-07 12:07:07: HA had restored the import sum
/// to 1103.51 €, PVControl's cache still read "unavailable" and the sum went on from 0.03 €).
/// </summary>
/// <param name="entityId">The HA sensor that shows it.</param>
/// <param name="min">Lowest plausible start value.</param>
/// <param name="max">Highest plausible start value.</param>
public sealed class RunningTotal(string entityId, double min = double.MinValue, double max = double.MaxValue)
{
  private double? _start;

  /// <summary>The HA sensor that shows the total.</summary>
  public string EntityId { get; } = entityId;

  /// <summary>What was added since the app started.</summary>
  public double Added { get; private set; }

  /// <summary>The start value is known (only then is the total published or saved).</summary>
  public bool Known => _start is not null;

  /// <summary>The total; null while the start value isn't known.</summary>
  public double? Value => _start is { } s ? s + Added : null;

  /// <summary>The total, or what was added so far while the start value isn't known.</summary>
  public double Current => Value ?? Added;

  /// <summary>Adds an amount (a non-finite one is ignored).</summary>
  /// <param name="delta">The amount.</param>
  public void Add(double delta)
  {
    if (double.IsFinite(delta)) Added += delta;
  }

  /// <summary>A plausible start value.</summary>
  /// <param name="v">The value.</param>
  public bool InRange(double v) => double.IsFinite(v) && v >= min && v <= max;

  /// <summary>Sets the start value, once; what was added before stays on top of it.</summary>
  /// <param name="start">The start value.</param>
  /// <returns>True if it was set now.</returns>
  public bool Seed(double start)
  {
    if (_start is not null || !InRange(start)) return false;
    _start = start;
    return true;
  }
}

/// <summary>
/// The totals PVControl keeps (<see cref="RunningTotal"/>), saved in a file next to the plugin on every change — the
/// totals' own copy, so neither an unreadable HA state nor the MQTT broker's retained state decides them (live
/// 2026-12-07 18:33: after a power cut the broker held totals 17 minutes old, the heat pump's 0.07 € lower). Kept by the
/// deploy (deploy.py's KEEP).
/// </summary>
public sealed class TotalStore
{
  /// <summary>The file's name in the plugin's folder.</summary>
  public const string FileName = "totals.json";

  private readonly string? _path;
  private readonly Dictionary<string, double> _saved;
  private readonly List<RunningTotal> _totals = [];
  // The handlers of different HA entities (each cost meter, import, export) run in parallel: one at a time in here.
  private readonly object _lock = new();

  /// <summary>Reads the file.</summary>
  /// <param name="path">The file; null = keep nothing (tests).</param>
  public TotalStore(string? path)
  {
    _path = path;
    var loaded = path is null ? null : Load(path);
    _saved = loaded ?? [];
    FileExisted = loaded is not null;
  }

  /// <summary>The file existed and was readable at the start: a total it doesn't have is a new one (starts at 0).</summary>
  public bool FileExisted { get; }

  /// <summary>HA's start has settled (<see cref="PVControl.SettleAgainAfter"/>): a total HA still has no number for is a
  /// new one (starts at 0).</summary>
  public bool Settled { get; set; }

  /// <summary>The totals tracked.</summary>
  public IReadOnlyList<RunningTotal> Totals { get { lock (_lock) return [.. _totals]; } }

  /// <summary>Tracks a total; its start value comes from the file if it has a plausible one.</summary>
  /// <param name="total">The total.</param>
  /// <returns>The total.</returns>
  public RunningTotal Track(RunningTotal total)
  {
    lock (_lock)
    {
      if (!_totals.Contains(total)) _totals.Add(total);
      if (_saved.TryGetValue(total.EntityId, out double saved))
        total.Seed(saved);
      return total;
    }
  }

  /// <summary>
  /// The start value of a total the file didn't have: HA's state if it is a plausible number, else 0 for a new total (the
  /// file existed, or HA's start has settled), else still unknown.
  /// </summary>
  /// <param name="total">The total.</param>
  /// <param name="haState">The sensor's state in HA.</param>
  /// <returns>The total is known now.</returns>
  public bool SeedFromHa(RunningTotal total, string? haState)
  {
    lock (_lock)
    {
      if (total.Known) return true;
      if (Parse(haState) is { } ha && total.InRange(ha))
        return total.Seed(ha);
      if (FileExisted || Settled)
        return total.Seed(0);
      return false;
    }
  }

  /// <summary>A state as a number; null for unknown, unavailable, None or text.</summary>
  /// <param name="state">The state.</param>
  public static double? Parse(string? state) =>
    double.TryParse(state, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

  /// <summary>The value as published to HA.</summary>
  /// <param name="v">The value.</param>
  public static string Format(double v) => Math.Round(v, 6).ToString(CultureInfo.InvariantCulture);

  /// <summary>Writes the known totals (and the file's others) — flushed to disk, then the file replaced in one step.</summary>
  /// <returns>Null if written (or nothing to write to), else the error.</returns>
  public string? Save()
  {
    if (_path is null) return null;
    lock (_lock)
    {
      foreach (var t in _totals)
        if (t.Value is { } v) _saved[t.EntityId] = v;
      try
      {
        AppFiles.WriteAtomic(_path, JsonSerializer.Serialize(new SortedDictionary<string, double>(_saved)));
        return null;
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException)
      {
        return e.Message;
      }
    }
  }

  /// <summary>Reads the file.</summary>
  /// <param name="path">The file.</param>
  /// <returns>The totals by sensor id; null if the file is missing, empty or unreadable.</returns>
  public static Dictionary<string, double>? Load(string path)
  {
    try
    {
      if (!File.Exists(path)) return null;
      var d = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(path));
      return d is { Count: > 0 } ? d.Where(kv => double.IsFinite(kv.Value)).ToDictionary() : null;
    }
    catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }
}
