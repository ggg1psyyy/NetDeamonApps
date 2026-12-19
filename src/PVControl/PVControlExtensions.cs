using System;
using NetDaemon.Client;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace NetDeamon.apps
{

  /// <summary>
  /// An energy counter with coarse steps made continuous: the last counter value plus the power
  /// integrated since it last changed, at most one step.
  /// </summary>
  /// <param name="resolutionWh">Step of the counter in Wh (inverter's PV energy today: 100).</param>
  public sealed class CounterInterpolator(int resolutionWh)
  {
    private int? _counter;
    private double _sinceStepWh;
    private DateTime? _powerAt;
    private int _powerW;

    /// <summary>Adds a power reading.</summary>
    /// <param name="at">Time of the reading.</param>
    /// <param name="watts">Power in W; negative counts as 0.</param>
    public void AddPower(DateTime at, int watts)
    {
      Accumulate(at);
      _powerW = Math.Max(0, watts);
      _powerAt = at;
    }

    /// <summary>The counter made continuous.</summary>
    /// <param name="now">Current time.</param>
    /// <param name="counterWh">Counter as read now, in Wh.</param>
    /// <returns>Counter + energy since its last step (at most one step), in Wh.</returns>
    public int Value(DateTime now, int counterWh)
    {
      if (counterWh != _counter)
      {
        _counter = counterWh;
        _sinceStepWh = 0;
        if (_powerAt is not null) _powerAt = now;
      }
      Accumulate(now);
      return counterWh + (int)Math.Min(_sinceStepWh, resolutionWh);
    }

    /// <summary>Integrates the last power reading up to a time.</summary>
    /// <param name="at">Integrate until here.</param>
    private void Accumulate(DateTime at)
    {
      if (_powerAt is { } p && at > p)
      {
        _sinceStepWh += Energy.Wh(_powerW, at - p);
        _powerAt = at;
      }
    }
  }

  /// <summary>
  /// Time-weighted average of a value over a time window: each value holds until the next one, the one in force at the
  /// window's start counts from there, the latest until now (sensors that report only on change still have their current
  /// state). It averaged the samples: the inputs mix state events with a value added every cycle, so the event rate
  /// weighted the mean — a battery that reported 50 changes while ramping counted them 50 times against a minute of a
  /// steady value (review 2026-12-18, the user).
  /// </summary>
  /// <param name="window">Window length.</param>
  /// <param name="utcNow">Clock (UTC); null = system clock. For tests.</param>
  public class RunningIntAverage(TimeSpan window, Func<DateTime>? utcNow = null)
  {
    private Queue<(DateTime timestamp, int value)> _Values = [];
    private TimeSpan _Window = window;
    private readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);
    // State events add values while the cycle reads the average (another thread): the queue is never enumerated while
    // it changes (review 2026-12-18).
    private readonly Lock _lock = new();

    /// <summary>Adds a value with the current time.</summary>
    /// <param name="value">Value to add.</param>
    public void AddValue(int value)
    {
      lock (_lock)
      {
        _Values.Enqueue((_utcNow(), value));
        _latest = value;
        Prune();
      }
    }

    /// <summary>Drops the values that ended before the window: the one in force at its start stays (and the latest).</summary>
    private void Prune()
    {
      DateTime start = _utcNow() - _Window;
      while (_Values.Count > 1 && _Values.ElementAt(1).timestamp <= start)
        _Values.Dequeue();
    }
    /// <summary>Number of values in the window.</summary>
    public int Count
    {
      get { lock (_lock) return _Values.Count; }
    }
    /// <summary>
    /// Average of the values in the window; null without any value yet (a sensor unavailable since the start). It was
    /// int.MinValue, which callers' <c>?? 0</c> didn't catch: the import cap's extra loads summed to −2.1 GW (review
    /// 2026-12-18).
    /// </summary>
    public int? Average
    {
      get
      {
        List<(DateTime, double?)> changes;
        lock (_lock)
        {
          if (_Values.Count == 0) return null;
          Prune();
          changes = _Values.Select(v => (v.timestamp, (double?)v.value)).ToList();
        }
        DateTime now = _utcNow();
        // no time passed yet (one value, added just now): that value
        return StepFunction.TimeWeightedAverage(changes, now - _Window, now) is { } mean ? (int)Math.Round(mean, 0) : changes[^1].Item2 is { } v ? (int)v : null;
      }
    }

    private int? _latest;

    /// <summary>The latest value (the sensor's current state); null without any value yet.</summary>
    public int? Latest { get { lock (_lock) return _latest; } }

    /// <summary>Average of the values in the window, 0 W without any value yet (<see cref="Average"/> to tell).</summary>
    public int GetAverage() => Average ?? 0;
    /// <summary>Drops all values and starts again with 0.</summary>
    public void Reset()
    {
      lock (_lock) _Values = [];
      AddValue(0);
    }
  }
}
