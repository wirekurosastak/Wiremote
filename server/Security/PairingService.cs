using System.Security.Cryptography;
using System.Text;

namespace Wiremote.Security;

/// <summary>A short window in which one new device can pair with a one-time code.</summary>
public sealed class PairingService(TimeProvider time)
{
    public static readonly TimeSpan WindowLength = TimeSpan.FromMinutes(2);
    public const int CodeLength = 8;
    public const int MaxAttempts = 10;

    private sealed class Window(string code, DateTimeOffset expires)
    {
        public readonly string Code = code;
        public readonly DateTimeOffset Expires = expires;
        public readonly TaskCompletionSource<Device?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Failures;
    }

    private readonly Lock _gate = new();
    private Window? _window;

    /// <summary>Opens a new window and closes the previous one. The task ends with the paired device, or null.</summary>
    public (string Code, Task<Device?> Result) Open(CancellationToken ct)
    {
        string code = Base32.Encode(RandomNumberGenerator.GetBytes(5), CodeLength);
        var window = new Window(code, time.GetUtcNow() + WindowLength);
        lock (_gate)
        {
            _window?.Result.TrySetResult(null);
            _window = window;
        }
        return (code, WaitAsync(window, ct));
    }

    private async Task<Device?> WaitAsync(Window window, CancellationToken ct)
    {
        try
        {
            return await window.Result.Task.WaitAsync(window.Expires - time.GetUtcNow(), time, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            lock (_gate)
            {
                if (_window == window) _window = null;
            }
        }
    }

    /// <summary>Uses the code up and calls <paramref name="create"/>. Null when there is no window or the code is wrong.</summary>
    public T? TryRedeem<T>(string code, Func<(T Value, Device Device)> create) where T : class
    {
        byte[] given = Encoding.UTF8.GetBytes(Base32.Normalize(code));
        lock (_gate)
        {
            var window = _window;
            if (window == null || time.GetUtcNow() >= window.Expires) return null;
            if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(window.Code)))
            {
                if (++window.Failures >= MaxAttempts)
                {
                    _window = null;
                    window.Result.TrySetResult(null);
                    Log.Warn("PAIR", "Too many wrong codes. The pairing window is closed.");
                }
                return null;
            }
            _window = null;
            var (value, device) = create();
            window.Result.TrySetResult(device);
            return value;
        }
    }
}
