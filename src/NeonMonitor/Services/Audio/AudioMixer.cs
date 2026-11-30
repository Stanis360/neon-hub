using System.Diagnostics;
using System.Runtime.InteropServices;
using NeonMonitor.Infrastructure;

namespace NeonMonitor.Services.Audio;

/// <summary>Ein Regler im Mixer: Gesamtlautstärke, eine App (alle ihre Prozesse zusammen) oder die Systemklänge.</summary>
public sealed record AudioChannel(string Id, string Name, int Volume, bool Muted, bool IsMaster);

/// <summary>
/// Lautstärke je App über die Windows-Core-Audio-Schnittstelle (dieselbe, die der Windows-Lautstärkemixer nutzt).
/// <para>
/// Gesammelt wird über alle aktiven Ausgabegeräte – so erscheint z. B. Discord auch dann, wenn es auf dem Headset
/// statt dem Standardgerät läuft. Mehrere Prozesse einer App (Browser, Discord, Steam) werden zu einem Regler
/// zusammengefasst und gemeinsam gestellt. Jeder Aufruf fragt Windows neu ab; das ist schnell genug für
/// Abfragen im Sekundentakt und hält keine Geräte fest (z. B. wenn das Headset abgezogen wird).
/// </para>
/// </summary>
public static class AudioMixer
{
    public const string MasterId = "master";
    public const string SystemId = "system";

    private static readonly Dictionary<uint, (string Key, string Name)> NameCache = new();
    private static Guid _context = Guid.NewGuid(); // eigene Kennung für Änderungen (Windows meldet sie an andere Programme)

    /// <summary>Alle Regler: zuerst die Gesamtlautstärke, dann die Apps (alphabetisch), zuletzt die Systemklänge.</summary>
    public static List<AudioChannel> GetChannels()
    {
        var result = new List<AudioChannel>();
        if (!OperatingSystem.IsWindows()) return result;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                if (MasterVolume(enumerator) is { } master)
                {
                    master.GetMasterVolumeLevelScalar(out var level);
                    master.GetMute(out var muted);
                    result.Add(new AudioChannel(MasterId, "Gesamt", ToPercent(level), muted, true));
                    Marshal.ReleaseComObject(master);
                }

                var apps = new Dictionary<string, (string Name, List<float> Levels, bool AllMuted)>();
                ForEachSession(enumerator, (key, name, volume) =>
                {
                    volume.GetMasterVolume(out var level);
                    volume.GetMute(out var muted);
                    if (!apps.TryGetValue(key, out var entry)) entry = (name, new List<float>(), true);
                    entry.Levels.Add(level);
                    apps[key] = (entry.Name, entry.Levels, entry.AllMuted && muted);
                    return false;
                });
                result.AddRange(apps
                    .OrderBy(a => a.Key == SystemId ? 1 : 0).ThenBy(a => a.Value.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(a => new AudioChannel(a.Key, a.Value.Name, ToPercent(a.Value.Levels.Max()), a.Value.AllMuted, false)));
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch (Exception ex)
        {
            Log.Warn($"Mixer lesen: {ex.Message}");
        }
        return result;
    }

    /// <summary>Lautstärke (0–100) und/oder Stumm für einen Regler setzen. false, wenn es den Regler nicht (mehr) gibt.</summary>
    public static bool Set(string id, int? volume, bool? mute)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var level = volume is { } v ? Math.Clamp(v, 0, 100) / 100f : (float?)null;
        try
        {
            var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                if (id == MasterId)
                {
                    if (MasterVolume(enumerator) is not { } master) return false;
                    if (level is { } l) master.SetMasterVolumeLevelScalar(l, ref _context);
                    if (mute is { } m) master.SetMute(m, ref _context);
                    Marshal.ReleaseComObject(master);
                    return true;
                }

                var found = false;
                ForEachSession(enumerator, (key, _, vol) =>
                {
                    if (key != id) return false;
                    if (level is { } l) vol.SetMasterVolume(l, ref _context);
                    if (mute is { } m) vol.SetMute(m, ref _context);
                    found = true;
                    return false; // weiter: alle Prozesse der App
                });
                return found;
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        catch (Exception ex)
        {
            Log.Warn($"Mixer „{id}“ setzen: {ex.Message}");
            return false;
        }
    }

    private static int ToPercent(float level) => (int)Math.Round(Math.Clamp(level, 0, 1) * 100);

    // ---------------- Geräte und Sitzungen ----------------

    private const int ERender = 0, EMultimedia = 1, DeviceStateActive = 1, ClsCtxAll = 23;
    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private static IAudioEndpointVolume? MasterVolume(IMMDeviceEnumerator enumerator)
    {
        if (enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out var device) != 0 || device is null) return null;
        try
        {
            var iid = IidAudioEndpointVolume;
            return device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var obj) == 0 ? obj as IAudioEndpointVolume : null;
        }
        finally { Marshal.ReleaseComObject(device); }
    }

    /// <summary>
    /// Ruft <paramref name="action"/> für jede laufende Audio-Sitzung aller aktiven Ausgabegeräte auf
    /// (App-Schlüssel, Anzeigename, Lautstärke-Schnittstelle). Abgelaufene Sitzungen werden übersprungen.
    /// </summary>
    private static void ForEachSession(IMMDeviceEnumerator enumerator, Func<string, string, ISimpleAudioVolume, bool> action)
    {
        if (enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out var devices) != 0 || devices is null) return;
        try
        {
            devices.GetCount(out var count);
            for (uint d = 0; d < count; d++)
            {
                if (devices.Item(d, out var device) != 0 || device is null) continue;
                try
                {
                    var iid = IidAudioSessionManager2;
                    if (device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var obj) != 0 || obj is not IAudioSessionManager2 manager) continue;
                    try
                    {
                        if (manager.GetSessionEnumerator(out var sessions) != 0 || sessions is null) continue;
                        try
                        {
                            sessions.GetCount(out var n);
                            for (var i = 0; i < n; i++)
                            {
                                if (sessions.GetSession(i, out var s) != 0 || s is not IAudioSessionControl2 control) continue;
                                try
                                {
                                    control.GetState(out var state);
                                    if (state == 2) continue; // AudioSessionStateExpired
                                    var (key, name) = Identify(control);
                                    if (control is ISimpleAudioVolume volume && action(key, name, volume)) return;
                                }
                                finally { Marshal.ReleaseComObject(control); }
                            }
                        }
                        finally { Marshal.ReleaseComObject(sessions); }
                    }
                    finally { Marshal.ReleaseComObject(manager); }
                }
                finally { Marshal.ReleaseComObject(device); }
            }
        }
        finally { Marshal.ReleaseComObject(devices); }
    }

    /// <summary>App-Schlüssel (Exe-Name klein) und lesbarer Name, z. B. „discord“ → „Discord“.</summary>
    private static (string Key, string Name) Identify(IAudioSessionControl2 control)
    {
        if (control.IsSystemSoundsSession() == 0) return (SystemId, "Systemklänge");
        control.GetProcessId(out var pid);
        lock (NameCache)
        {
            if (NameCache.TryGetValue(pid, out var cached)) return cached;
            if (NameCache.Count > 500) NameCache.Clear(); // Prozess-IDs werden wiederverwendet
            var result = DescribeProcess(pid);
            NameCache[pid] = result;
            return result;
        }
    }

    private static (string Key, string Name) DescribeProcess(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            var exe = p.ProcessName;
            var key = exe.ToLowerInvariant();
            // Bekannte Spiele (z. B. FactoryGameEGS-Win64-Shipping → Satisfactory), sonst die Programmbeschreibung
            var game = Recording.GameNames.FromApplication(exe + ".exe");
            if (!string.Equals(game, exe, StringComparison.OrdinalIgnoreCase)) return (key, game);
            string? description = null;
            try { description = p.MainModule?.FileVersionInfo.FileDescription; } catch { /* geschützter Prozess */ }
            return (key, string.IsNullOrWhiteSpace(description) ? exe : description.Trim());
        }
        catch
        {
            return ($"pid{pid}", $"Prozess {pid}");
        }
    }

    // ---------------- COM-Schnittstellen (Windows Core Audio, mmdeviceapi.h / audiopolicy.h) ----------------

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? obj);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        // Als IUnknown holen und per Cast (QueryInterface) zu IAudioSessionControl2/ISimpleAudioVolume wechseln
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object? session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);
        [PreserveSig] int GetGroupingParam(out Guid group);
        [PreserveSig] int SetGroupingParam(ref Guid group, ref Guid context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr events);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr events);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession(); // S_OK (0) = Systemklänge
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6F7E2F5AFB75"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
