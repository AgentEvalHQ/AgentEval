using AgentEval.Comparison;
using AgentEval.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace AgentEval.Tests.Comparison;

public sealed class ComparisonUncertaintyCalculatorTests
{
    private readonly IComparisonUncertaintyCalculator _calculator = new ComparisonUncertaintyCalculator();
    [Fact]
    public void PassRate_ReferenceAndBoundaryCounts_PreservesExactIntervalsAndNoData()
    {
        // Independent R binom.test references already pinned by the shared ExactTests suite.
        var middle = _calculator.PassRate(7, 14);
        Assert.Equal(.5, middle.Value); Assert.Equal(.23036054144806234, middle.Interval!.Lower, 10);
        Assert.Equal(.76963945855193772, middle.Interval.Upper, 10);
        var zero = _calculator.PassRate(0, 3); Assert.Equal(0, zero.Value); Assert.Equal(0, zero.Interval!.Lower);
        Assert.Equal(1 - Math.Pow(.025, 1.0 / 3), zero.Interval.Upper, 12);
        var all = _calculator.PassRate(3, 3); Assert.Equal(1, all.Interval!.Upper); Assert.True(all.Interval.Lower < 1);
        var empty = _calculator.PassRate(0, 0); Assert.Null(empty.Value); Assert.Null(empty.Interval); Assert.Equal("no-recorded-trials", empty.NotEstablishedReason);
        Assert.True(_calculator.PassRate(1, 1).Interval!.Lower < 1); // A recorded single Bernoulli trial has a wide exact interval.
    }
    [Fact]
    public void BoundedMean_SmallConstantSamples_DoNotInventCertainty()
    {
        var single = _calculator.BoundedMean([100], 0, 100);
        Assert.Equal(100, single.Value); Assert.Null(single.Interval); Assert.Equal("fewer-than-two-recorded-scores", single.NotEstablishedReason);
        var repeated = _calculator.BoundedMean([100, 100, 100], 0, 100);
        Assert.Equal(100, repeated.Value); Assert.True(repeated.Interval!.Lower < 100); Assert.Equal(100, repeated.Interval.Upper);
        var empty = _calculator.BoundedMean([], 0, 100); Assert.Null(empty.Value); Assert.Null(empty.Interval);
        var noScale = _calculator.BoundedMean([3, 4], null, null); Assert.Null(noScale.Interval); Assert.Equal("metric-bounds-not-recorded", noScale.NotEstablishedReason);
    }
    [Fact]
    public void BoundedMean_AnalyticConstantRange_RespectsMetricUnitsAndSampleSize()
    {
        var values = Enumerable.Repeat(50.0, 50).ToArray(); var result = _calculator.BoundedMean(values, 0, 100);
        var radius = 100 * Math.Sqrt(Math.Log(40) / 100); // Hoeffding's original two-sided bound at alpha=.05.
        Assert.Equal(50 - radius, result.Interval!.Lower, 10); Assert.Equal(50 + radius, result.Interval.Upper, 10);
        var scaled = _calculator.BoundedMean(values.Select(x => x / 100).ToArray(), 0, 1);
        Assert.Equal(result.Interval.Lower / 100, scaled.Interval!.Lower, 12); Assert.Equal(.95, scaled.Interval.Level);
        var larger = _calculator.BoundedMean(Enumerable.Repeat(50.0, 200).ToArray(), 0, 100);
        Assert.True(larger.Interval!.Lower > result.Interval.Lower);
    }
    [Fact]
    public void Difference_SmallOppositeTrials_ShowsUnresolvedEffectAndBothDenominators()
    {
        var means = _calculator.BoundedMeanDifference([0, 0, 0], [100, 100, 100], 0, 100);
        Assert.Equal(100, means.Value); Assert.Equal(3, means.BaselineN); Assert.Equal(3, means.CandidateN);
        Assert.True(means.Interval!.Lower < 0); Assert.Equal(100, means.Interval.Upper); Assert.Equal(.95, means.Interval.Level);
        Assert.Equal("interval-contains-zero", means.Resolution);
        var rates = _calculator.PassRateDifference(0, 3, 3, 3);
        Assert.Equal(1, rates.Value); Assert.True(rates.Interval!.Lower < 0); Assert.Equal(1, rates.Interval.Upper);
        // Exact simultaneous envelope: each arm spends alpha=.025, not two unrelated 95% intervals.
        Assert.Equal(2 * Math.Pow(.0125, 1.0 / 3) - 1, rates.Interval.Lower, 12);
        var missing = _calculator.BoundedMeanDifference([], [80, 90], 0, 100);
        Assert.Null(missing.Value); Assert.Null(missing.Interval); Assert.Equal("baseline-no-recorded-scores", missing.NotEstablishedReason);
        Assert.Equal("not-established", missing.Resolution);
        var resolved = _calculator.BoundedMeanDifference(Enumerable.Repeat(0d, 100).ToArray(), Enumerable.Repeat(100d, 100).ToArray(), 0, 100);
        Assert.Equal("interval-excludes-zero", resolved.Resolution);
    }
    [Fact]
    public void Difference_ReverseArms_NegatesEstimateAndIntervalWithoutAssumingPairing()
    {
        var forward = _calculator.BoundedMeanDifference([20, 30, 40], [60, 70], 0, 100);
        var reverse = _calculator.BoundedMeanDifference([60, 70], [20, 30, 40], 0, 100);
        Assert.Equal(-forward.Value, reverse.Value); Assert.Equal(-forward.Interval!.Upper, reverse.Interval!.Lower, 12);
        Assert.Equal(-forward.Interval.Lower, reverse.Interval.Upper, 12);
        var rates = _calculator.PassRateDifference(7, 14, 12, 15); var reverseRates = _calculator.PassRateDifference(12, 15, 7, 14);
        Assert.Equal(-rates.Interval!.Upper, reverseRates.Interval!.Lower, 12);
    }
    [Fact]
    public void Inputs_InvalidCountsBoundsOrNonfiniteScores_RefuseWithoutPlaceholderIntervals()
    {
        Assert.Throws<ArgumentException>(() => _calculator.PassRate(2, 1));
        Assert.Throws<ArgumentException>(() => _calculator.PassRate(-1, 1));
        Assert.Throws<ArgumentException>(() => _calculator.PassRate(0, ComparisonUncertaintyCalculator.MaximumSamples + 1));
        Assert.Throws<ArgumentException>(() => _calculator.BoundedMean([double.NaN, 1], 0, 1));
        Assert.Throws<ArgumentException>(() => _calculator.BoundedMean([0, 2], 0, 1));
        Assert.Null(_calculator.BoundedMean([0, 1], double.NegativeInfinity, 1).Interval);
        Assert.Null(_calculator.BoundedMean([0, 1], 2, 1).Interval);
    }
    [Fact]
    public void Registration_AddAgentEval_ResolvesSharedUncertaintyService()
    {
        var services = new ServiceCollection(); services.AddAgentEval(); using var provider = services.BuildServiceProvider();
        Assert.IsType<ComparisonUncertaintyCalculator>(provider.GetRequiredService<IComparisonUncertaintyCalculator>());
    }
    [Fact]
    public void PassRate_MaximumRecordedSamples_StaysFiniteAndWithinProbabilityBounds()
    {
        var result = _calculator.PassRate(10_000, 20_000);
        Assert.True(double.IsFinite(result.Interval!.Lower)); Assert.InRange(result.Interval.Lower, 0, .5);
        Assert.InRange(result.Interval.Upper, .5, 1);
    }
}
