using System.Net;
using System.Security.Cryptography;

internal sealed record BanRule(int Status, int After, int Seconds);
internal sealed record FailureWindow(int Count, long Until, bool Blocked);
internal sealed record FailureSnapshot(string Salt, Dictionary<string, FailureWindow> Windows);

// Called under the firewall lock. Each key covers one IP and one operation or the site-wide probe rule.
// The first matching response opens a fixed minute. A ban has its own expiry.
internal sealed class FailureTracker
{
    private const int Capacity = 4096;
    private string _salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly Dictionary<string, FailureWindow> _windows = new();

    public bool HasEntries => _windows.Count > 0;

    public string Key(string route, IPAddress address) =>
        Discovery.Digest($"{_salt}\n{route}\n{address.MapToIPv6()}");

    public int RetryAfter(string key, long now) =>
        _windows.TryGetValue(key, out var window) && window.Blocked && window.Until > now
            ? (int)Math.Clamp(window.Until - now, 1, 3600) : 0;

    public bool Record(string key, int after, int seconds, long now)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Until <= now)
        {
            if (window == null && _windows.Count >= Capacity) return false;
            window = new(0, now + 60, false);
        }
        if (!window.Blocked)
            _windows[key] = window.Count + 1 >= after
                ? new(after, now + seconds, true)
                : window with { Count = window.Count + 1 };
        return true;
    }

    public FailureSnapshot? Capture(long now)
    {
        foreach (var (key, window) in _windows)
            if (window.Until <= now) _windows.Remove(key);
        return _windows.Count == 0 ? null : new(_salt, new(_windows));
    }

    public void Restore(FailureSnapshot snapshot, long now)
    {
        _salt = snapshot.Salt;
        foreach (var (key, window) in snapshot.Windows)
            if (window.Until > now && _windows.Count < Capacity) _windows.Add(key, window);
    }
}
