using EvaPulse.Core.Models;

namespace EvaPulse.Core.Statistics;

/// <summary>
/// Running totals over a sequence of finalized samples, fed in send order (or exact
/// reverse send order). O(1) memory whatever the number of samples.
/// </summary>
/// <remarks>
/// Jitter = mean of |RTT(n) − RTT(n−1)| over consecutive samples that carry a response time.
/// Samples without a response time (timeouts, errors) are skipped: the pair is formed
/// with the previous sample that had one, as required by the specification.
/// Arithmetic is done on integer ticks (100 ns) to avoid floating-point drift over long sessions.
/// </remarks>
internal sealed class LatencyAccumulator
{
    private long _completed;
    private long _succeeded;
    private long _targetResponses;
    private long _localErrors;

    private long _latencyCount;
    private long _latencySumTicks;
    private long _minTicks = long.MaxValue;
    private long _maxTicks = long.MinValue;

    private long? _previousLatencyTicks;
    private long _jitterSumTicks;
    private long _jitterPairs;

    public void Add(FinalizedSample sample)
    {
        if (!sample.Outcome.IsCompletedAttempt())
        {
            return;
        }

        _completed++;
        if (sample.Outcome.IsSuccess())
        {
            _succeeded++;
        }

        if (sample.Outcome.IsTargetResponse())
        {
            _targetResponses++;
        }

        if (sample.Outcome == ProbeOutcome.LocalError)
        {
            _localErrors++;
        }

        if (sample.RoundTripTime is not { } rtt)
        {
            return;
        }

        var ticks = rtt.Ticks;
        _latencyCount++;
        _latencySumTicks += ticks;
        _minTicks = Math.Min(_minTicks, ticks);
        _maxTicks = Math.Max(_maxTicks, ticks);

        if (_previousLatencyTicks is { } previous)
        {
            _jitterSumTicks += Math.Abs(ticks - previous);
            _jitterPairs++;
        }

        _previousLatencyTicks = ticks;
    }

    public ProbeStatistics ToStatistics()
    {
        LatencySummary? latency = null;
        if (_latencyCount > 0)
        {
            latency = new LatencySummary(
                SampleCount: _latencyCount,
                MinimumMs: ToMs(_minTicks),
                AverageMs: ToMs(_latencySumTicks / (double)_latencyCount),
                MaximumMs: ToMs(_maxTicks),
                JitterMs: _jitterPairs > 0 ? ToMs(_jitterSumTicks / (double)_jitterPairs) : null,
                JitterPairCount: _jitterPairs);
        }

        return new ProbeStatistics
        {
            Completed = _completed,
            Succeeded = _succeeded,
            Failed = _completed - _succeeded,
            TargetResponses = _targetResponses,
            LocalErrors = _localErrors,
            Latency = latency,
        };
    }

    private static double ToMs(double ticks) => ticks / TimeSpan.TicksPerMillisecond;
}
