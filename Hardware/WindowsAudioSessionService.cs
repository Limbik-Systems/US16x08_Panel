using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace US16x08_AbletonPanel.Hardware;

/// <summary>
/// Taps the Windows per-application audio mixer (the same sessions the Volume Mixer / sndvol shows) via the
/// Core Audio / WASAPI session APIs. Enumerates each app currently playing audio on the default render
/// endpoint and lets the panel read/set that app's volume + mute and read its live peak meter.
///
/// This is pure control of the Windows software mix (upstream of the USB link to the US-16x08) — the panel
/// is still never in the audio path. All COM calls are made from the UI thread (single apartment); there is
/// no background access, so no cross-thread marshaling.
/// </summary>
public sealed class WindowsAudioSessionService : IDisposable
{
    public sealed record SessionInfo(string Id, string AppName, uint ProcessId, bool IsSystemSounds, float Volume, bool Muted);

    // One live session's COM object (IAudioSessionControl2 also QIs to volume + meter — same identity).
    private sealed class Live
    {
        public ISimpleAudioVolume Volume = null!;
        public IAudioMeterInformation Meter = null!;
        public IChannelAudioVolume? Channels;
        public object Control = null!;   // kept so we can release the RCW
    }

    private readonly Dictionary<string, Live> _live = new();
    private Guid _eventContext = Guid.NewGuid();
    private bool _disposed;

    /// <summary>Enumerate the current render sessions, rebuilding the live COM handle cache. UI thread only.</summary>
    public IReadOnlyList<SessionInfo> Refresh()
    {
        var result = new List<SessionInfo>();
        if (_disposed) return result;

        var fresh = new Dictionary<string, Live>();
        IMMDeviceEnumerator? devEnum = null;
        IMMDevice? device = null;
        object? mgrObj = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            devEnum = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            devEnum.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);

            Guid iidMgr = typeof(IAudioSessionManager2).GUID;
            device.Activate(ref iidMgr, 1 /*CLSCTX_INPROC_SERVER*/, IntPtr.Zero, out mgrObj);
            var mgr = (IAudioSessionManager2)mgrObj;

            mgr.GetSessionEnumerator(out sessions);
            sessions.GetCount(out int count);

            for (int i = 0; i < count; i++)
            {
                object? ctlObj = null;
                try
                {
                    sessions.GetSession(i, out IAudioSessionControl ctl);
                    ctlObj = ctl;
                    var ctl2 = (IAudioSessionControl2)ctl;

                    ctl2.GetState(out AudioSessionState state);
                    if (state == AudioSessionState.Expired)
                    {
                        if (ctlObj != null && Marshal.IsComObject(ctlObj)) Marshal.ReleaseComObject(ctlObj);
                        continue;
                    }

                    ctl2.GetSessionInstanceIdentifier(out string id);
                    if (string.IsNullOrEmpty(id) || fresh.ContainsKey(id))
                    {
                        if (ctlObj != null && Marshal.IsComObject(ctlObj)) Marshal.ReleaseComObject(ctlObj);
                        continue;
                    }

                    bool isSystem = ctl2.IsSystemSoundsSession() == 0; // S_OK => system sounds
                    ctl2.GetProcessId(out uint pid);
                    string name = ResolveName(ctl2, isSystem, pid);

                    var vol = (ISimpleAudioVolume)ctl2;
                    var meter = (IAudioMeterInformation)ctl2;
                    IChannelAudioVolume? chan = null;
                    try { chan = (IChannelAudioVolume)ctl2; } catch { }
                    float level = 1f; bool mute = false;
                    try { vol.GetMasterVolume(out level); } catch { }
                    try { vol.GetMute(out mute); } catch { }

                    fresh[id] = new Live { Volume = vol, Meter = meter, Channels = chan, Control = ctl2 };
                    result.Add(new SessionInfo(id, name, pid, isSystem, level, mute));
                }
                catch
                {
                    if (ctlObj != null && Marshal.IsComObject(ctlObj)) { try { Marshal.ReleaseComObject(ctlObj); } catch { } }
                }
            }
        }
        catch
        {
            // Core Audio unavailable (no endpoint, remote session, etc.) — return whatever we gathered.
        }
        finally
        {
            ReleaseAllLive();
            _live.Clear();
            foreach (var kv in fresh) _live[kv.Key] = kv.Value;

            if (sessions != null && Marshal.IsComObject(sessions)) { try { Marshal.ReleaseComObject(sessions); } catch { } }
            if (mgrObj != null && Marshal.IsComObject(mgrObj)) { try { Marshal.ReleaseComObject(mgrObj); } catch { } }
            if (device != null && Marshal.IsComObject(device)) { try { Marshal.ReleaseComObject(device); } catch { } }
            if (devEnum != null && Marshal.IsComObject(devEnum)) { try { Marshal.ReleaseComObject(devEnum); } catch { } }
        }

        return result;
    }

    public float GetPeak(string id)
    {
        if (_live.TryGetValue(id, out var l)) { try { l.Meter.GetPeakValue(out float p); return p; } catch { } }
        return 0f;
    }

    /// <summary>Per-channel (L/R) peak for the session. Mono sessions return the same value on both.</summary>
    public unsafe (float Left, float Right) GetStereoPeak(string id)
    {
        if (_live.TryGetValue(id, out var l))
        {
            try
            {
                l.Meter.GetMeteringChannelCount(out uint ch);
                if (ch >= 2 && ch <= 32)
                {
                    float* peaks = stackalloc float[(int)ch];
                    l.Meter.GetChannelsPeakValues(ch, peaks);
                    return (peaks[0], peaks[1]);
                }
                l.Meter.GetPeakValue(out float p);
                return (p, p);
            }
            catch { }
        }
        return (0f, 0f);
    }

    /// <summary>Balance -1 (full left) .. 0 (center) .. +1 (full right), derived from the L/R channel volumes.</summary>
    public float GetBalance(string id)
    {
        if (_live.TryGetValue(id, out var l) && l.Channels != null)
        {
            try
            {
                l.Channels.GetChannelCount(out uint ch);
                if (ch >= 2)
                {
                    l.Channels.GetChannelVolume(0, out float left);
                    l.Channels.GetChannelVolume(1, out float right);
                    return Math.Clamp(right - left, -1f, 1f);
                }
            }
            catch { }
        }
        return 0f;
    }

    public void SetBalance(string id, float balance)
    {
        if (_live.TryGetValue(id, out var l) && l.Channels != null)
        {
            try
            {
                l.Channels.GetChannelCount(out uint ch);
                if (ch < 2) return;
                float p = Math.Clamp(balance, -1f, 1f);
                // Per-channel writes (no array marshaling) — same proven pattern as SetMasterVolume/SetMute.
                l.Channels.SetChannelVolume(0, p <= 0f ? 1f : (1f - p), ref _eventContext);   // left
                l.Channels.SetChannelVolume(1, p >= 0f ? 1f : (1f + p), ref _eventContext);   // right
            }
            catch { }
        }
    }

    public void SetVolume(string id, float level)
    {
        if (_live.TryGetValue(id, out var l))
        {
            try { l.Volume.SetMasterVolume(Math.Clamp(level, 0f, 1f), ref _eventContext); } catch { }
        }
    }

    public void SetMute(string id, bool mute)
    {
        if (_live.TryGetValue(id, out var l))
        {
            try { l.Volume.SetMute(mute, ref _eventContext); } catch { }
        }
    }

    private static string ResolveName(IAudioSessionControl2 ctl, bool isSystem, uint pid)
    {
        if (isSystem) return "System sounds";
        try
        {
            using var p = Process.GetProcessById((int)pid);
            string n = p.ProcessName;
            if (!string.IsNullOrWhiteSpace(n)) return n;
        }
        catch { }
        try
        {
            ctl.GetDisplayName(out string dn);
            if (!string.IsNullOrWhiteSpace(dn) && !dn.StartsWith('@')) return dn;
        }
        catch { }
        return pid == 0 ? "System" : $"PID {pid}";
    }

    private void ReleaseAllLive()
    {
        foreach (var l in _live.Values)
        {
            try { if (l.Control != null && Marshal.IsComObject(l.Control)) Marshal.ReleaseComObject(l.Control); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseAllLive();
        _live.Clear();
    }

    // ===================== Core Audio COM interop =====================

    private enum EDataFlow { eRender, eCapture, eAll }
    private enum ERole { eConsole, eMultimedia, eCommunications }
    private enum AudioSessionState { Inactive, Active, Expired }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice endpoint);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        void RegisterEndpointNotificationCallback(IntPtr client);
        void UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        void OpenPropertyStore(uint access, out IntPtr properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr sessionGuid, uint streamFlags, out IAudioSessionControl control);
        void GetSimpleAudioVolume(IntPtr sessionGuid, uint crossProcess, out ISimpleAudioVolume volume);
        void GetSessionEnumerator(out IAudioSessionEnumerator sessionEnum);
        void RegisterSessionNotification(IntPtr notification);
        void UnregisterSessionNotification(IntPtr notification);
        void RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr notification);
        void UnregisterDuckNotification(IntPtr notification);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, out IAudioSessionControl session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        void GetState(out AudioSessionState state);
        void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid eventContext);
        void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid eventContext);
        void GetGroupingParam(out Guid groupingParam);
        void SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        void RegisterAudioSessionNotification(IntPtr newNotifications);
        void UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        void GetState(out AudioSessionState state);
        void GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid eventContext);
        void GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        void SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid eventContext);
        void GetGroupingParam(out Guid groupingParam);
        void SetGroupingParam(ref Guid groupingParam, ref Guid eventContext);
        void RegisterAudioSessionNotification(IntPtr newNotifications);
        void UnregisterAudioSessionNotification(IntPtr newNotifications);
        // IAudioSessionControl2
        void GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        void GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string retVal);
        void GetProcessId(out uint retVal);
        [PreserveSig] int IsSystemSoundsSession();
        void SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, ref Guid eventContext);
        void GetMasterVolume(out float level);
        void SetMute(bool mute, ref Guid eventContext);
        void GetMute(out bool mute);
    }

    [ComImport, Guid("1C158861-B533-4B30-B1CF-E853E51C59B8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IChannelAudioVolume
    {
        void GetChannelCount(out uint count);
        void SetChannelVolume(uint index, float level, ref Guid eventContext);
        void GetChannelVolume(uint index, out float level);
        unsafe void SetAllVolumes(uint count, float* volumes, ref Guid eventContext);
        unsafe void GetAllVolumes(uint count, float* volumes);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        void GetPeakValue(out float peak);
        void GetMeteringChannelCount(out uint count);
        unsafe void GetChannelsPeakValues(uint count, float* peaks);
        void QueryHardwareSupport(out uint response);
    }
}
