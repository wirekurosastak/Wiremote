using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Wiremote.Platform;

/// <summary>Volume, output devices and the per-app mixer through Core Audio.</summary>
internal sealed class WindowsAudio : IAudio
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _device;
    private readonly object _lock = new();
    private MMDeviceNotificationClient? _notifier;

    private sealed class SessionInfo
    {
        public AudioSessionControl Control { get; }
        public string Name { get; }
        public SessionInfo(AudioSessionControl control, string name) { Control = control; Name = name; }
    }
    private readonly Dictionary<uint, SessionInfo> _sessionCache = new();

    private readonly SessionEventHandler _sessionHandler;
    private AudioEndpointVolumeNotificationDelegate? _volHandler;

    public event Action? Changed;

    public WindowsAudio() => _sessionHandler = new SessionEventHandler(this);

    private void Raise() => Changed?.Invoke();

    private sealed class SessionEventHandler(WindowsAudio owner) : IAudioSessionEventsHandler
    {
        public void OnVolumeChanged(float volume, bool isMuted) => owner.Raise();
        public void OnDisplayNameChanged(string displayName) => owner.Raise();
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
        // Expired sessions are cleaned up when the list is read; doing it inside the callback can deadlock.
        public void OnStateChanged(AudioSessionState state) => owner.Raise();
        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) => owner.Raise();
    }

    public void Start()
    {
        _volHandler = _ => Raise();
        try
        {
            _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (_device != null)
            {
                _device.AudioEndpointVolume.OnVolumeNotification += _volHandler;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("AUDIO", $"Default device init failed: {ex.Message}");
        }

        try
        {
            var method = typeof(MMDeviceEnumerator).GetMethod("CreateNotificationClient", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            if (method != null)
            {
                _notifier = method.Invoke(_enumerator, new object[] { false }) as MMDeviceNotificationClient;
                if (_notifier != null)
                {
                    _notifier.DefaultDeviceChanged += (s, e) =>
                    {
                        if (e.Flow == DataFlow.Render && e.Role == Role.Multimedia)
                            ReacquireDefaultDevice();
                    };
                    _notifier.DeviceAdded += (s, e) => Raise();
                    _notifier.DeviceRemoved += (s, e) => Raise();
                    _notifier.DeviceStateChanged += (s, e) => Raise();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("AUDIO", $"Notifier init failed: {ex.Message}");
        }

        AttachSessionListeners();
    }

    private void AttachSessionListeners()
    {
        lock (_lock)
        {
            if (_device == null) return;
            try
            {
                var mgr = _device.AudioSessionManager;
                mgr.OnSessionCreated += (s, e) =>
                {
                    try
                    {
                        RegisterAllSessions(mgr);
                        Raise();
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("AUDIO", $"Session creation error: {ex.Message}");
                    }
                };
                RegisterAllSessions(mgr);
            }
            catch (Exception ex)
            {
                Log.Error("AUDIO", $"AttachSessionListeners failed: {ex.Message}");
            }
        }
    }

    private void RegisterAllSessions(AudioSessionManager mgr)
    {
        mgr.RefreshSessions();
        using var sessions = mgr.Sessions;
        for (int i = 0; i < sessions.Count; i++)
        {
            var s = sessions[i];
            if (s == null) continue;
            try
            {
                uint pid = s.GetProcessID;
                if (!_sessionCache.ContainsKey(pid))
                {
                    string? name = GetSessionName(s, pid);
                    if (!string.IsNullOrEmpty(name))
                    {
                        _sessionCache[pid] = new SessionInfo(s, name);
                        s.RegisterEventClient(_sessionHandler);
                    }
                    else
                    {
                        s.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("AUDIO", $"Register session failed: {ex.Message}");
            }
        }
    }

    private void CleanupExpiredSessions()
    {
        lock (_lock)
        {
            var toRemove = new List<uint>();
            foreach (var kv in _sessionCache)
            {
                try
                {
                    if (kv.Value.Control.State == AudioSessionState.AudioSessionStateExpired)
                    {
                        kv.Value.Control.UnRegisterEventClient(_sessionHandler);
                        kv.Value.Control.Dispose();
                        toRemove.Add(kv.Key);
                    }
                }
                catch
                {
                    toRemove.Add(kv.Key); // If there is an error with the COM object, discard it.
                }
            }
            foreach (var id in toRemove) _sessionCache.Remove(id);
        }
    }

    private void ClearSessionCache()
    {
        lock (_lock)
        {
            foreach (var kv in _sessionCache)
            {
                try
                {
                    kv.Value.Control.UnRegisterEventClient(_sessionHandler);
                    kv.Value.Control.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warn("AUDIO", $"Session cache clear error: {ex.Message}");
                }
            }
            _sessionCache.Clear();
        }
    }

    private void ReacquireDefaultDevice()
    {
        lock (_lock)
        {
            ClearSessionCache();

            if (_device != null)
            {
                try { _device.AudioEndpointVolume.OnVolumeNotification -= _volHandler; }
                catch { } // Suppressing exceptions is acceptable here because the device is destroyed
            }

            try 
            { 
                _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); 
            }
            catch 
            { 
                _device = null; 
            }

            if (_device != null)
            {
                try { _device.AudioEndpointVolume.OnVolumeNotification += _volHandler; }
                catch (Exception ex) { Log.Warn("AUDIO", $"Vol handler reattach error: {ex.Message}"); }
            }

            AttachSessionListeners();
        }

        Raise();
    }

    public VolumeState GetVolume()
    {
        lock (_lock)
        {
            if (_device == null) return new VolumeState(50, false);
            try
            {
                int vol = (int)Math.Round(_device.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
                bool mute = _device.AudioEndpointVolume.Mute;
                return new VolumeState(vol, mute);
            }
            catch (Exception ex)
            {
                Log.Warn("AUDIO", $"GetVolume error: {ex.Message}");
                return new VolumeState(50, false);
            }
        }
    }

    public void SetVolume(int percent)
    {
        lock (_lock)
        {
            if (_device == null) return;
            try
            {
                percent = Math.Max(0, Math.Min(100, percent));
                _device.AudioEndpointVolume.MasterVolumeLevelScalar = percent / 100.0f;
                if (percent == 0) _device.AudioEndpointVolume.Mute = true;
                else if (_device.AudioEndpointVolume.Mute) _device.AudioEndpointVolume.Mute = false;
            }
            catch (Exception ex) { Log.Error("AUDIO", $"SetVolume failed: {ex.Message}"); }
        }
    }

    public void ToggleMute()
    {
        lock (_lock)
        {
            if (_device == null) return;
            try
            {
                _device.AudioEndpointVolume.Mute = !_device.AudioEndpointVolume.Mute;
            }
            catch (Exception ex) { Log.Error("AUDIO", $"ToggleMute failed: {ex.Message}"); }
        }
    }

    private string? GetSessionName(AudioSessionControl s, uint pid)
    {
        if (pid == 0) return "System Sounds";
        string? name = null;
        try
        {
            var dn = s.DisplayName;
            if (!string.IsNullOrWhiteSpace(dn) && !dn.StartsWith("@")) name = dn;
        }
        catch (Exception ex) 
        { 
            Log.Warn("AUDIO", $"GetSessionName display name error: {ex.Message}"); 
        }

        if (string.IsNullOrEmpty(name))
        {
            try
            {
                using var p = Process.GetProcessById((int)pid);
                name = p.ProcessName;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Access Denied (e.g. elevated processes), ignore to prevent spam
            }
            catch (Exception ex)
            {
                // Process is already dead or other error
                Log.Warn("AUDIO", $"GetSessionName process name error: {ex.Message}");
            }
        }

        if (string.IsNullOrEmpty(name)) name = $"PID {pid}";

        string lower = name.ToLower();
        if (lower == "rtkuwp" || lower == "searchhost" || lower == "startmenuexperiencehost" || lower == "shellexperiencehost")
            return null;

        return name;
    }

    public IReadOnlyList<AudioSession> GetSessions()
    {
        var list = new List<AudioSession>();
        lock (_lock)
        {
            CleanupExpiredSessions();

            foreach (var kv in _sessionCache)
            {
                try
                {
                    var info = kv.Value;
                    var s = info.Control;
                    if (s.State == AudioSessionState.AudioSessionStateExpired) continue;

                    int vol = (int)Math.Round(s.SimpleAudioVolume.Volume * 100);
                    bool mute = s.SimpleAudioVolume.Mute;
                    list.Add(new AudioSession(kv.Key, info.Name, vol, mute));
                }
                catch (Exception ex)
                {
                    Log.Warn("AUDIO", $"Build session JSON error: {ex.Message}");
                }
            }
        }
        return list;
    }

    public void SetSessionVolume(long id, int percent)
    {
        uint pid = (uint)id;
        lock (_lock)
        {
            if (_sessionCache.TryGetValue(pid, out var info))
            {
                try
                {
                    var s = info.Control;
                    s.SimpleAudioVolume.Volume = percent / 100f;
                    if (percent == 0) s.SimpleAudioVolume.Mute = true;
                    else if (s.SimpleAudioVolume.Mute) s.SimpleAudioVolume.Mute = false;
                }
                catch (Exception ex) { Log.Error("APPVOL", $"SetSessionVolume failed: {ex.Message}"); }
            }
        }
    }

    public void ToggleSessionMute(long id)
    {
        uint pid = (uint)id;
        lock (_lock)
        {
            if (_sessionCache.TryGetValue(pid, out var info))
            {
                try
                {
                    var s = info.Control;
                    s.SimpleAudioVolume.Mute = !s.SimpleAudioVolume.Mute;
                }
                catch (Exception ex) { Log.Error("APPVOL", $"ToggleSessionMute failed: {ex.Message}"); }
            }
        }
    }

    public IReadOnlyList<AudioDevice> GetDevices()
    {
        var list = new List<AudioDevice>();
        try
        {
            string defId = "";
            try 
            { 
                using var def = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); 
                defId = def.ID; 
            } 
            catch (Exception ex) { Log.Warn("DEVICE", $"DefDevice get failed: {ex.Message}"); }

            using var devices = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int i = 0; i < devices.Count; i++)
            {
                try
                {
                    using var d = devices[i];
                    list.Add(new AudioDevice(d.ID, d.FriendlyName, d.ID == defId));
                }
                catch (Exception ex)
                {
                    Log.Warn("DEVICE", $"Enumerate device iter failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex) { Log.Error("DEVICE", $"enumerate failed: {ex.Message}"); }
        return list;
    }

    public void SetDevice(string deviceId)
    {
        try
        {
            var cfg = (Interop.IPolicyConfig)new Interop.CPolicyConfigClient();
            cfg.SetDefaultEndpoint(deviceId, Interop.ERole.eConsole);
            cfg.SetDefaultEndpoint(deviceId, Interop.ERole.eMultimedia);
            cfg.SetDefaultEndpoint(deviceId, Interop.ERole.eCommunications);
            Marshal.ReleaseComObject(cfg);
        }
        catch (Exception ex)
        {
            Log.Error("DEVICE", $"SetDevice failed: {ex.Message}");
            return;
        }

        try
        {
            Thread.Sleep(100);
            ReacquireDefaultDevice();
        }
        catch (Exception ex)
        {
            Log.Error("DEVICE", $"ReacquireDefaultDevice failed after SetDevice: {ex.Message}");
        }
    }

    public void Dispose()
    {
        ClearSessionCache();
        try
        {
            if (_device != null)
            {
                _device.AudioEndpointVolume.OnVolumeNotification -= _volHandler;
                _device.Dispose();
                _device = null;
            }
        } 
        catch (Exception ex) { Log.Warn("AUDIO", $"Device cleanup error: {ex.Message}"); }

        try
        {
            _enumerator?.Dispose();
        } 
        catch (Exception ex) { Log.Warn("AUDIO", $"Enumerator cleanup error: {ex.Message}"); }
    }
}
