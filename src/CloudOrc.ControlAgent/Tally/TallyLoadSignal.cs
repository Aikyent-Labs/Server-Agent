using System.Diagnostics;
using System.Runtime.Versioning;

namespace CloudOrc.ControlAgent.Tally;

/// <summary>Whole-machine load the Tally gateway's governor reads. Null = unknown (no throttling).</summary>
public interface ITallyLoadSignal
{
    double? CpuPercent { get; }
}

/// <summary>
/// Total CPU from the "Processor / % Processor Time / _Total" counter, sampled at most every 2 s and cached, so
/// the gateway can ask on every call for free. A machine with disabled performance counters reports null and the
/// governor simply stays at the configured limits.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCpuLoadSignal : ITallyLoadSignal, IDisposable
{
    private static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(2);
    private readonly PerformanceCounter? _counter;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private DateTimeOffset _sampledAt = DateTimeOffset.MinValue;
    private double? _last;

    public WindowsCpuLoadSignal(TimeProvider time)
    {
        _time = time;
        try
        {
            _counter = new PerformanceCounter("Processor", "% Processor Time", "_Total", readOnly: true);
            _counter.NextValue(); // rate counter: the first read is always 0
        }
        catch
        {
            _counter = null;
        }
    }

    public double? CpuPercent
    {
        get
        {
            if (_counter is null)
            {
                return null;
            }

            lock (_gate)
            {
                var now = _time.GetUtcNow();
                if (now - _sampledAt >= SampleEvery)
                {
                    try
                    {
                        _last = Math.Round(_counter.NextValue(), 1);
                    }
                    catch
                    {
                        _last = null;
                    }

                    _sampledAt = now;
                }

                return _last;
            }
        }
    }

    public void Dispose() => _counter?.Dispose();
}
