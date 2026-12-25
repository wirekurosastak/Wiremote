using System.Management;

namespace Wiremote.Platform;

/// <summary>Laptop screens through WMI. Desktop monitors usually report no brightness.</summary>
internal sealed class WindowsBrightness : IBrightness
{
    private ManagementEventWatcher? _watcher;
    
    public event Action? Changed;

    /// <summary>Windows reports changes by itself.</summary>
    public void SetWatching(bool watching) { }

    public void Start()
    {
        try
        {
            var query = new WqlEventQuery("SELECT * FROM __InstanceModificationEvent WITHIN 2 WHERE TargetInstance ISA 'WmiMonitorBrightness'");
            _watcher = new ManagementEventWatcher(new ManagementScope("root\\WMI"), query);
            _watcher.EventArrived += OnBrightnessChanged;
            _watcher.Start();
        }
        catch (Exception ex)
        {
            // Desktop computers often lack WmiMonitorBrightness, so this is not necessarily a critical error.
            Log.Warn("BRIGHT", $"Watcher init skipped (Not supported or error): {ex.Message}");
        }
    }

    private void OnBrightnessChanged(object sender, EventArrivedEventArgs e) => Changed?.Invoke();

    public BrightnessState Get()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            using var collection = searcher.Get();
            foreach (ManagementObject o in collection)
            {
                using (o)
                {
                    return new BrightnessState(true, Convert.ToInt32(o["CurrentBrightness"]));
                }
            }
        }
        catch (ManagementException)
        {
            // No WMI brightness support (e.g., desktop monitor)
        }
        catch (Exception ex)
        {
            Log.Warn("BRIGHT", $"GetBrightness error: {ex.Message}");
        }
        return new BrightnessState(false, 0);
    }

    private readonly object _setLock = new object();
    private int _targetBrightness = -1;
    private bool _isProcessingSet = false;

    public void Set(int percent)
    {
        lock (_setLock)
        {
            _targetBrightness = percent;
            if (_isProcessingSet) return;
            _isProcessingSet = true;
        }

        Task.Run(() =>
        {
            while (true)
            {
                int val;
                lock (_setLock)
                {
                    if (_targetBrightness < 0)
                    {
                        _isProcessingSet = false;
                        break;
                    }
                    val = _targetBrightness;
                    _targetBrightness = -1;
                }

                try
                {
                    using var searcher = new ManagementObjectSearcher("root\\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
                    using var collection = searcher.Get();
                    foreach (ManagementObject o in collection)
                    {
                        using (o)
                        {
                            o.InvokeMethod("WmiSetBrightness", new object[] { (uint)1, (byte)val });
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error("BRIGHT", $"SetBrightness failed: {ex.Message}");
                }
            }
        });
    }

    public void Dispose()
    {
        if (_watcher != null)
        {
            try
            {
                _watcher.Stop();
                _watcher.EventArrived -= OnBrightnessChanged;
                _watcher.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error("BRIGHT", $"Cleanup error: {ex.Message}");
            }
            finally
            {
                _watcher = null;
            }
        }
    }
}
