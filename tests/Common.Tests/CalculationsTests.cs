using System;
using NetDeamon.apps;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// The basic calculations every app shares (src/Common/Calculations.cs) — each exists once, the callers
/// differ only in their parameters. The cases pin the results of the copies they replaced.
/// </summary>
public class CalculationsTests
{
  static readonly DateTime T = new(2026, 10, 23, 14, 0, 0);

  // ── TimeRange ────────────────────────────────────────────────────────────────────────

  [Fact]
  public void Overlap_PartialNoneAndContained()
  {
    Assert.Equal(TimeSpan.FromMinutes(5), TimeRange.Overlap(T, T.AddMinutes(15), T.AddMinutes(10), T.AddHours(1)));
    Assert.Equal(TimeSpan.Zero, TimeRange.Overlap(T, T.AddMinutes(15), T.AddMinutes(15), T.AddHours(1)));
    Assert.Equal(TimeSpan.FromMinutes(15), TimeRange.Overlap(T, T.AddMinutes(15), T.AddHours(-1), T.AddHours(1)));
  }

  [Fact]
  public void SlotFraction_RestOfTheRunningSlot_AndThePartAlreadyOver()
  {
    var now = T.AddMinutes(12);
    Assert.Equal(0.2, TimeRange.SlotFraction(T, now, DateTime.MaxValue), 6); // simulation: the rest
    Assert.Equal(0.8, TimeRange.SlotFraction(T, T.Date, now), 6);            // PV day ratio: the part over
    Assert.Equal(1.0, TimeRange.SlotFraction(T.AddMinutes(15), now, DateTime.MaxValue), 6);
  }

  [Theory]
  [InlineData(14, 0, 0, 15, 14, 0)]
  [InlineData(14, 29, 59, 15, 14, 15)]
  [InlineData(14, 59, 30, 60, 14, 0)]
  public void Floor_QuarterAndHour(int h, int m, int s, int minutes, int eh, int em) =>
    Assert.Equal(new DateTime(2026, 10, 23, eh, em, 0), new DateTime(2026, 10, 23, h, m, s).Floor(minutes));

  [Theory]
  [InlineData(0, 0, 0)]    // on a quarter → itself
  [InlineData(0, 30, 15)]  // seconds past it → the next one
  [InlineData(14, 0, 15)]
  public void Ceiling_Quarter(int m, int s, int expectedMinute) =>
    Assert.Equal(T.AddMinutes(expectedMinute), T.AddMinutes(m).AddSeconds(s).Ceiling(15));

  // ── Energy, SoC ──────────────────────────────────────────────────────────────────────

  [Fact]
  public void Energy_PowerTimeAndSlots()
  {
    Assert.Equal(925, Energy.Wh(1850, TimeSpan.FromMinutes(30)), 6);
    Assert.Equal(97, Energy.Minutes(3000, 1850));       // was EnergyNeededWh * 60 / power
    Assert.Equal(0, Energy.Minutes(3000, 0));
    Assert.Equal(462, Energy.SlotWh(1850));
    Assert.Equal(1848, Energy.SlotW(462));
  }

  [Fact]
  public void Soc_WhAndChargeMinutes()
  {
    Assert.Equal(2560, Soc.ToWh(25, 10240));
    Assert.Equal(25, Soc.FromWh(2600, 10240));
    // Rounded up, so every whole % reads back as itself (12 % of 11 520 Wh = 1 382.4 → 1 383, not 1 382 = 11.99 %).
    Assert.Equal(1383, Soc.ToWh(12, 11_520));
    foreach (int cap in new[] { 10_000, 10_240, 11_520, 11_523 })
      for (int p = 0; p <= 100; p++)
        Assert.Equal(p, Soc.FromWh(Soc.ToWh(p, cap), cap));
    Assert.Equal(25.390625, Soc.FromWhExact(2600, 10240), 6);
    Assert.Equal(2.5, Mean.Percentile([4, 1, 3, 2], 0.5), 6);
    Assert.Equal(3.4, Mean.Percentile([1, 2, 3, 4], 0.8), 6);
    Assert.True(double.IsNaN(Mean.Percentile([], 0.8)));
    // 20 → 80 % of 10.24 kWh × 0.95 at 3680 W (16 A × 230 V): 6144 × 0.95 / 3680 h = 95 min
    Assert.Equal(95, Soc.ChargeMinutes(20, 80, 10240, 0.95, 3680));
    // Discharging: falling SoC at negative power gives the time until the lower SoC.
    Assert.Equal(95, Soc.ChargeMinutes(80, 20, 10240, 0.95, -3680));
  }

  // ── Means ────────────────────────────────────────────────────────────────────────────

  [Fact]
  public void WeightedMean_SameAsTheBlendsItReplaced()
  {
    // Battery average cost: 5 kWh at 0.10 + 1 kWh at 0.40
    Assert.Equal(0.15, Mean.Weighted(0.10, 5, 0.40, 1), 6);
  }

  [Fact]
  public void AgeWeight_ByDateNotByTime()
  {
    Assert.Equal(1.0, Mean.AgeWeight(T.AddHours(5), T, 10), 6);                  // today
    Assert.Equal(Math.Exp(-0.1), Mean.AgeWeight(T.AddHours(-15), T, 10), 6);     // yesterday 23:00 = 1 day
    Assert.Equal(Math.Exp(-0.2), Mean.AgeWeight(T.AddDays(2), T, 10), 6);        // ahead counts the same
  }

  [Fact]
  public void HourOfDayProfile_WeightedPerHour_SkipsNaN()
  {
    (DateTime, double)[] values = [(T, 100), (T.AddDays(-1), 200), (T.AddHours(1), double.NaN), (T.AddMinutes(30), 300)];
    var profile = Mean.HourOfDayProfile(values, T, 10);
    double w1 = Math.Exp(-0.1);
    Assert.Equal((100 + 200 * w1 + 300) / (2 + w1), profile[14], 6);
    Assert.Equal(0, profile[15]); // only NaN
    Assert.Equal(0, profile[3]);  // no values
  }

  [Fact]
  public void LinearFit_PlainAndWeighted()
  {
    double[] xs = [0, 1, 2, 3], ys = [1, 3, 5, 7];
    var fit = Regression.LinearFit(xs, ys)!.Value;
    Assert.Equal(2, fit.Slope, 9);
    Assert.Equal(1, fit.Intercept, 9);
    // Weight 0 drops the outlier entirely.
    var weighted = Regression.LinearFit([0, 1, 2, 3, 4], [1, 3, 5, 7, 100], [1, 1, 1, 1, 0])!.Value;
    Assert.Equal(2, weighted.Slope, 9);
    Assert.Null(Regression.LinearFit([2, 2, 2], [1, 2, 3]));                 // no spread in x
    Assert.Equal(4, Regression.InterceptFor(xs, ys, null, slope: 0), 9);      // limited slope: through the means
  }

  [Fact]
  public void DayLog_KeepsTheLastDays()
  {
    var log = new DayLog<DateTime>(2, d => d);
    log.Restore([T.Date.AddDays(-3), T.Date.AddDays(-1), T.Date.AddDays(-2)]);
    Assert.Equal([T.Date.AddDays(-2), T.Date.AddDays(-1)], log.Items);
    log.Add(T.Date);
    Assert.Equal([T.Date.AddDays(-1), T.Date], log.Items);
    Assert.True(log.Has(T.Date));
    Assert.False(log.Has(T.Date.AddDays(-2)));
  }

  [Fact]
  public void Slug_LowerCaseUnderscores() => Assert.Equal("ev_charger", "EV Charger".ToSlug());

  [Fact]
  public void StepFunction_PiecesClippedToThePeriod()
  {
    (DateTime, string)[] changes = [(T.AddMinutes(-10), "a"), (T.AddMinutes(20), "b"), (T.AddMinutes(90), "c")];
    var pieces = StepFunction.Pieces(changes, T, T.AddHours(1));
    Assert.Equal([("a", TimeSpan.FromMinutes(20)), ("b", TimeSpan.FromMinutes(40))], pieces);
  }

  // ── CounterReader ────────────────────────────────────────────────────────────────────

  [Fact]
  public void CounterReader_ABlipToZeroAndBack_BooksNothingTwice()
  {
    // Review 2026-12-18: read pairwise, 20 → 0 → 20 kWh was a reset and then the whole day again (20 kWh booked twice).
    var c = new CounterReader();
    Assert.Equal(0f, c.Next(20f));
    Assert.Equal(0f, c.Next(0f));
    Assert.Equal(0f, c.Next(0f));            // the same reading again (a reader called every cycle) confirms nothing
    Assert.Equal(0.1f, c.Next(20.1f), 4);    // back: a glitch, only the real increase
    Assert.Equal(0f, c.Next(19.95f));        // noise under the level: nothing, the base stays
    Assert.Equal(0.05f, c.Next(20.15f), 4);
    Assert.Equal(0.15f, Energy.CounterIncrease([20f, 0f, 0f, 20.1f, 19.95f, 20.15f]), 4);   // the batch rule agrees
  }

  [Fact]
  public void CounterReader_AReset_ConfirmedByAnotherReadingStillDown()
  {
    var c = new CounterReader();
    c.Next(5f);
    Assert.Equal(0f, c.Next(0f));     // midnight: waits
    Assert.Equal(0f, c.Next(0f));     // still 0 (no import yet): waits
    Assert.Equal(0.1f, c.Next(0.1f), 4);   // another reading still down: the reset, everything since it
    Assert.Equal(0.2f, c.Next(0.3f), 4);
  }

  // ── HaState ──────────────────────────────────────────────────────────────────────────

  [Theory]
  [InlineData("21.5", 21.5)]
  [InlineData("-3", -3.0)]
  [InlineData("NaN", null)]          // some copies took it (HeatingTest: the level, the tank fit)
  [InlineData("inf", null)]
  [InlineData("unavailable", null)]
  [InlineData(null, null)]
  public void HaState_Number_FiniteOnly(string? state, double? expected) => Assert.Equal(expected, HaState.Number(state));

  [Fact]
  public void HaState_OnOffAndTime()
  {
    Assert.True(HaState.OnOff("ON"));
    Assert.False(HaState.OnOff("off"));
    Assert.Null(HaState.OnOff("unknown"));
    Assert.True(HaState.TryParseTime(" 7:05 ", out var t));
    Assert.Equal(new TimeOnly(7, 5), t);
    Assert.True(HaState.TryParseTime("22:30:00", out t));
    Assert.False(HaState.TryParseTime("later", out _));
  }
}
