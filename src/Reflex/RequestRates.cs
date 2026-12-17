using System.Net;

namespace Reflex;

// Starter values for the demo, independent of the learned concurrency distribution.
public sealed record RateLimits(int PerIp = 60, int Appointments = 120, int Global = 300);
public enum RateLimitHit { None, Ip, Appointments, Global }

public sealed class RequestRates
{
    private readonly TimeProvider _clock;
    private readonly RateLimits _limits;
    private readonly Lock _gate = new();
    private readonly Dictionary<IPAddress, int> _clients = new();
    private long _start;
    private int _all, _appointments;

    public RequestRates(RateLimits limits, TimeProvider? clock = null)
    {
        if (limits.PerIp < 1 || limits.Appointments < 1 || limits.Global < 1)
            throw new ArgumentOutOfRangeException(nameof(limits), "All request rates must be positive.");
        _limits = limits;
        _clock = clock ?? TimeProvider.System;
        _start = _clock.GetTimestamp();
    }

    // A refused arrival consumes no further budget. At most Global addresses survive one window.
    public RateLimitHit Check(IPAddress address, bool appointment)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            if (_clock.GetElapsedTime(_start, now) >= TimeSpan.FromSeconds(1))
            {
                _start = now;
                _clients.Clear();
                _all = _appointments = 0;
            }

            var count = _clients.GetValueOrDefault(address);
            if (count >= _limits.PerIp) return RateLimitHit.Ip;
            if (appointment && _appointments >= _limits.Appointments) return RateLimitHit.Appointments;
            if (_all >= _limits.Global) return RateLimitHit.Global;

            _clients[address] = count + 1;
            if (appointment) _appointments++;
            _all++;
            return RateLimitHit.None;
        }
    }
}
