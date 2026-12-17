using System.Net;

namespace Reflex;

// Starter values, independent of the learned concurrency distribution.
public sealed record RateLimits(int PerIp = 60, int PerEndpoint = 120, int Global = 300);
public enum RateLimitHit { None, Ip, Endpoint, Global }

public readonly record struct RateSnapshot(long Requests, long PeakIp, long PeakEndpoint, long PeakGlobal,
    bool IpSampleLimited);

public sealed class RequestRates
{
    private readonly TimeProvider _clock;
    private readonly RateLimits _limits;
    private readonly Lock _gate = new();
    private readonly Dictionary<IPAddress, int> _clients = new();
    // Measure arrivals separately so a refusal cannot hide the size of a burst.
    private readonly Dictionary<IPAddress, long> _arrivals = new();
    private readonly Dictionary<string, long> _endpointArrivals = new();
    private readonly Dictionary<string, int> _endpoints = new();
    private long _requests, _incoming, _peakIp, _peakEndpoint, _peakGlobal;
    private bool _ipSampleLimited;
    private long _start;
    private int _all;

    public RequestRates(RateLimits limits, TimeProvider? clock = null)
    {
        if (limits.PerIp < 1 || limits.PerEndpoint < 1 || limits.Global < 1)
            throw new ArgumentOutOfRangeException(nameof(limits), "All request rates must be positive.");
        _limits = limits;
        _clock = clock ?? TimeProvider.System;
        _start = _clock.GetTimestamp();
    }

    public RateSnapshot Snapshot()
    {
        lock (_gate)
            return new(_requests, _peakIp, _peakEndpoint, _peakGlobal, _ipSampleLimited);
    }

    // Both address tables are bounded independently by the global budget.
    public RateLimitHit Check(IPAddress address, string? route, int? endpointLimit = null)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        lock (_gate)
        {
            var now = _clock.GetTimestamp();
            if (_clock.GetElapsedTime(_start, now) >= TimeSpan.FromSeconds(1))
            {
                _start = now;
                _clients.Clear();
                _arrivals.Clear();
                _incoming = 0;
                _endpointArrivals.Clear();
                _endpoints.Clear();
                _all = 0;
            }

            _requests++;
            _peakGlobal = Math.Max(_peakGlobal, ++_incoming);
            if (route != null && (_endpointArrivals.TryGetValue(route, out var total) || _endpointArrivals.Count < 1024))
            {
                _endpointArrivals[route] = total + 1;
                _peakEndpoint = Math.Max(_peakEndpoint, total + 1);
            }
            if (_arrivals.TryGetValue(address, out var seen) || _arrivals.Count < _limits.Global)
            {
                _arrivals[address] = seen + 1;
                _peakIp = Math.Max(_peakIp, seen + 1);
            }
            else
                _ipSampleLimited = true;

            var count = _clients.GetValueOrDefault(address);
            if (count >= _limits.PerIp) return RateLimitHit.Ip;
            if (route != null && _endpoints.GetValueOrDefault(route) >= (endpointLimit ?? _limits.PerEndpoint)) return RateLimitHit.Endpoint;
            if (_all >= _limits.Global) return RateLimitHit.Global;

            _clients[address] = count + 1;
            if (route != null) _endpoints[route] = _endpoints.GetValueOrDefault(route) + 1;
            _all++;
            return RateLimitHit.None;
        }
    }
}
