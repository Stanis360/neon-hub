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
/// <para>
/// Jedes Gerät und jede Sitzung wird einzeln abgesichert: Ein Fehler bei einer App blendet nicht mehr alle anderen
/// aus. Was übersprungen wurde und warum, steht in <see cref="Diagnostics"/> (wird im Mixer angezeigt, wenn keine
/// App erscheint) und einmal im Log.
/// </para>
/// </summary>
public static class AudioMixer
{
    public const string MasterId = "master";
    public const string SystemId = "system";

    // PC-Ansicht, Handy und Schieber fragen aus verschiedenen Threads ab. Die COM-Wrapper werden je Objekt geteilt –
    // ohne Sperre könnte ein Aufruf einen Wrapper freigeben, den ein anderer gerade benutzt.
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, (string Key, string Name)> NameCache = new();
    private static Guid _context = Guid.NewGuid(); // eigene Kennung für Änderungen (Windows meldet sie an andere Programme)
    private static string _lastLogged = "";

    /// <summary>Kurzer Bericht der letzten Abfrage (Geräte, Sitzungen, Übersprungenes, Fehler) – leer, solange alles passt.</summary>
    public static string Diagnostics { get; private set; } = "";

    /// <summary>Alle Regler: zuerst die Gesamtlautstärke, dann die Apps (alphabetisch), zuletzt die Systemklänge.</summary>
    public static List<AudioChannel> GetChannels() => OperatingSystem.IsWindows() ? OnAudioThread(ReadChannels) ?? new() : new();

    /// <summary>Lautstärke (0–100) und/oder Stumm für einen Regler setzen. false, wenn es den Regler nicht (mehr) gibt.</summary>
    public static bool Set(string id, int? volume, bool? mute) =>
        OperatingSystem.IsWindows() && OnAudioThread(() => SetCore(id, volume, mute));

    /// <summary>
    /// Führt die Core-Audio-Aufrufe auf einem eigenen STA-Thread aus – so wie der Windows-Lautstärkemixer.
    /// Auf Threads aus dem Threadpool (MTA) lieferten die Sitzungen bei manchen PCs keinen Lautstärkeregler.
    /// </summary>
    private static T? OnAudioThread<T>(Func<T> work)
    {
        T? result = default;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { Log.Warn($"Mixer: {Describe(ex)}"); }
        }) { IsBackground = true, Name = "NeonMonitor Audio" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static List<AudioChannel> ReadChannels()
    {
        var result = new List<AudioChannel>();
        if (!OperatingSystem.IsWindows()) return result;
        var stats = new Stats();
        lock (Gate)
        {
            IMMDeviceEnumerator? enumerator = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                try
                {
                    if (MasterVolume(enumerator) is { } master)
                    {
                        try
                        {
                            master.GetMasterVolumeLevelScalar(out var level);
                            master.GetMute(out var muted);
                            result.Add(new AudioChannel(MasterId, "Gesamt", ToPercent(level), muted, true));
                        }
                        finally { Release(master); }
                    }
                }
                catch (Exception ex) { stats.Fail("Gesamt", ex); }

                var apps = new Dictionary<string, (string Name, List<float> Levels, bool AllMuted)>();
                ForEachSession(enumerator, stats, (key, name, volume) =>
                {
                    Check(volume.GetMasterVolume(out var level), "GetMasterVolume");
                    Check(volume.GetMute(out var muted), "GetMute");
                    if (!apps.TryGetValue(key, out var entry)) entry = (name, new List<float>(), true);
                    entry.Levels.Add(level);
                    apps[key] = (entry.Name, entry.Levels, entry.AllMuted && muted);
                    return false;
                });
                stats.Apps = apps.Count;
                result.AddRange(apps
                    .OrderBy(a => a.Key == SystemId ? 1 : 0).ThenBy(a => a.Value.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(a => new AudioChannel(a.Key, a.Value.Name, ToPercent(a.Value.Levels.Max()), a.Value.AllMuted, false)));
            }
            catch (Exception ex) { stats.Fail("Mixer", ex); }
            finally { Release(enumerator); }
            Report(stats);
        }
        return result;
    }

    private static bool SetCore(string id, int? volume, bool? mute)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var level = volume is { } v ? Math.Clamp(v, 0, 100) / 100f : (float?)null;
        lock (Gate)
        {
            IMMDeviceEnumerator? enumerator = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (id == MasterId)
                {
                    if (MasterVolume(enumerator) is not { } master) return false;
                    try
                    {
                        if (level is { } l) Check(master.SetMasterVolumeLevelScalar(l, ref _context), "SetMasterVolumeLevelScalar");
                        if (mute is { } m) Check(master.SetMute(m, ref _context), "SetMute");
                        return true;
                    }
                    finally { Release(master); }
                }

                var found = false;
                ForEachSession(enumerator, new Stats(), (key, _, vol) =>
                {
                    if (key != id) return false;
                    if (level is { } l) Check(vol.SetMasterVolume(l, ref _context), "SetMasterVolume");
                    if (mute is { } m) Check(vol.SetMute(m, ref _context), "SetMute");
                    found = true;
                    return false; // weiter: alle Prozesse der App
                });
                return found;
            }
            catch (Exception ex)
            {
                Log.Warn($"Mixer „{id}“ setzen: {Describe(ex)}");
                return false;
            }
            finally { Release(enumerator); }
        }
    }

    private static int ToPercent(float level) => (int)Math.Round(Math.Clamp(level, 0, 1) * 100);

    // ---------------- Bericht ----------------

    /// <summary>Was eine Abfrage gefunden und übersprungen hat.</summary>
    private sealed class Stats
    {
        public int Devices, Sessions, Expired, Apps;
        public readonly List<string> Problems = new();

        public void Skip(string what)
        {
            if (Problems.Count < 4 && !Problems.Contains(what)) Problems.Add(what);
        }

        public void Fail(string where, Exception ex) => Skip($"{where}: {Describe(ex)}");
    }

    private static string Describe(Exception ex) => $"{ex.GetType().Name} 0x{ex.HResult:X8} – {ex.Message}";

    private static void Check(int hr, string call)
    {
        if (hr < 0) throw new COMException($"{call} fehlgeschlagen", hr);
    }

    private static void Report(Stats stats)
    {
        var text = stats.Problems.Count == 0 && stats.Apps > 0
            ? ""
            : $"Geräte: {stats.Devices} · Sitzungen: {stats.Sessions} (abgelaufen: {stats.Expired}) · Apps: {stats.Apps}"
              + (stats.Problems.Count > 0 ? " · " + string.Join(" · ", stats.Problems) : "");
        Diagnostics = text;
        if (stats.Problems.Count > 0 && text != _lastLogged) Log.Warn($"Mixer lesen: {text}");
        _lastLogged = stats.Problems.Count > 0 ? text : "";
    }

    // ---------------- Geräte und Sitzungen ----------------

    private const int ERender = 0, EMultimedia = 1, DeviceStateActive = 1, ClsCtxAll = 23;
    private static readonly Guid IidAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
            try { Marshal.ReleaseComObject(com); } catch { /* schon freigegeben */ }
    }

    private static IAudioEndpointVolume? MasterVolume(IMMDeviceEnumerator enumerator)
    {
        if (enumerator.GetDefaultAudioEndpoint(ERender, EMultimedia, out var device) != 0 || device is null) return null;
        try
        {
            var iid = IidAudioEndpointVolume;
            return device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out var obj) == 0 ? obj as IAudioEndpointVolume : null;
        }
        finally { Release(device); }
    }

    /// <summary>
    /// Ruft <paramref name="action"/> für jede laufende Audio-Sitzung aller aktiven Ausgabegeräte auf
    /// (App-Schlüssel, Anzeigename, Lautstärke-Schnittstelle). Abgelaufene Sitzungen werden übersprungen,
    /// Fehler bei einem Gerät oder einer Sitzung in <paramref name="stats"/> vermerkt – die übrigen laufen weiter.
    /// </summary>
    private static void ForEachSession(IMMDeviceEnumerator enumerator, Stats stats, Func<string, string, SessionVolume, bool> action)
    {
        var hr = enumerator.EnumAudioEndpoints(ERender, DeviceStateActive, out var devices);
        if (hr != 0 || devices is null) { stats.Skip($"EnumAudioEndpoints 0x{hr:X8}"); return; }
        try
        {
            Check(devices.GetCount(out var count), "Geräte zählen");
            stats.Devices = (int)count;
            for (uint d = 0; d < count; d++)
            {
                try
                {
                    if (DeviceSessions(devices, d, stats, action)) return;
                }
                catch (Exception ex) { stats.Fail($"Gerät {d + 1}", ex); }
            }
        }
        finally { Release(devices); }
    }

    /// <summary>Alle Sitzungen eines Geräts. true = <paramref name="action"/> wollte abbrechen.</summary>
    private static bool DeviceSessions(IMMDeviceCollection devices, uint index, Stats stats, Func<string, string, SessionVolume, bool> action)
    {
        var hr = devices.Item(index, out var device);
        if (hr != 0 || device is null) { stats.Skip($"Gerät {index + 1}: Item 0x{hr:X8}"); return false; }
        object? obj = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            var iid = IidAudioSessionManager2;
            hr = device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out obj);
            if (hr != 0 || obj is not IAudioSessionManager2 manager) { stats.Skip($"Gerät {index + 1}: SessionManager 0x{hr:X8}"); return false; }
            hr = manager.GetSessionEnumerator(out sessions);
            if (hr != 0 || sessions is null) { stats.Skip($"Gerät {index + 1}: SessionEnumerator 0x{hr:X8}"); return false; }
            Check(sessions.GetCount(out var n), "Sitzungen zählen");
            for (var i = 0; i < n; i++)
            {
                try
                {
                    if (Session(sessions, i, stats, action)) return true;
                }
                catch (Exception ex) { stats.Fail($"Sitzung {i + 1}", ex); }
            }
            return false;
        }
        finally
        {
            Release(sessions);
            Release(obj);
            Release(device);
        }
    }

    /// <summary>
    /// Eine Sitzung: Zustand prüfen, App bestimmen, Lautstärke an <paramref name="action"/> geben.
    /// Alles über rohe Zeiger: Die .NET-Wrapper fragen über die Objekt-Identität (IUnknown) nach, und dort fehlt bei
    /// manchen PCs der Lautstärkeregler (E_NOINTERFACE), obwohl die Sitzung selbst ihn hat.
    /// </summary>
    private static bool Session(IAudioSessionEnumerator sessions, int index, Stats stats, Func<string, string, SessionVolume, bool> action)
    {
        var hr = sessions.GetSession(index, out var raw);
        if (hr != 0 || raw == IntPtr.Zero) { stats.Skip($"GetSession 0x{hr:X8}"); return false; }
        var control2 = IntPtr.Zero;
        var volume = IntPtr.Zero;
        try
        {
            stats.Sessions++;
            var session = new SessionControl(raw);
            if (session.GetState(out var state) == 0 && state == 2) { stats.Expired++; return false; } // AudioSessionStateExpired
            control2 = Query(raw, IidAudioSessionControl2, out var hrControl);
            volume = Query(raw, IidSimpleAudioVolume, out var hrVolume);
            if (volume == IntPtr.Zero && control2 != IntPtr.Zero) volume = Query(control2, IidSimpleAudioVolume, out _);
            if (volume == IntPtr.Zero)
            {
                stats.Skip($"Sitzung ohne Lautstärkeregler 0x{hrVolume:X8} (Control2 0x{hrControl:X8})");
                return false;
            }
            var (key, name) = control2 != IntPtr.Zero ? Identify(new SessionControl(control2)) : ("pid0", "Unbekannte App");
            return action(key, name, new SessionVolume(volume));
        }
        finally
        {
            if (volume != IntPtr.Zero) Marshal.Release(volume);
            if (control2 != IntPtr.Zero) Marshal.Release(control2);
            Marshal.Release(raw);
        }
    }

    private static readonly Guid IidSimpleAudioVolume = new("87CE5498-68D6-44E5-9215-6F7E2F5AFB75");
    private static readonly Guid IidAudioSessionControl2 = new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");

    /// <summary>QueryInterface auf einem rohen Zeiger; Ergebnis mit <see cref="Marshal.Release"/> freigeben (0 bei Fehler).</summary>
    private static IntPtr Query(IntPtr unknown, Guid iid, out int hr)
    {
        hr = Marshal.QueryInterface(unknown, in iid, out var result);
        return hr == 0 ? result : IntPtr.Zero;
    }

    /// <summary>App-Schlüssel (Exe-Name klein) und lesbarer Name, z. B. „discord“ → „Discord“.</summary>
    private static (string Key, string Name) Identify(SessionControl control)
    {
        if (control.IsSystemSoundsSession() == 0) return (SystemId, "Systemklänge");
        if (control.GetProcessId(out var pid) < 0 || pid == 0) return ("pid0", "Unbekannte App");
        if (NameCache.TryGetValue(pid, out var cached)) return cached;
        if (NameCache.Count > 500) NameCache.Clear(); // Prozess-IDs werden wiederverwendet
        var result = DescribeProcess(pid);
        NameCache[pid] = result;
        return result;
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
        // Roher IAudioSessionControl-Zeiger (siehe Session): selbst freigeben
        [PreserveSig] int GetSession(int index, out IntPtr session);
    }

    /// <summary>
    /// IAudioSessionControl / IAudioSessionControl2 (audiopolicy.h) über den rohen Zeiger. vtable: IUnknown (0–2),
    /// IAudioSessionControl: GetState 3 … UnregisterAudioSessionNotification 11,
    /// IAudioSessionControl2: GetSessionIdentifier 12, GetSessionInstanceIdentifier 13, GetProcessId 14, IsSystemSoundsSession 15.
    /// GetProcessId und IsSystemSoundsSession nur auf einem IAudioSessionControl2-Zeiger aufrufen.
    /// </summary>
    private readonly unsafe struct SessionControl
    {
        private readonly IntPtr _p;
        public SessionControl(IntPtr p) => _p = p;

        private void* Slot(int i) => (*(void***)_p)[i];

        public int GetState(out int state)
        {
            int s;
            var hr = ((delegate* unmanaged<IntPtr, int*, int>)Slot(3))(_p, &s);
            state = s;
            return hr;
        }

        public int GetProcessId(out uint pid)
        {
            uint p;
            var hr = ((delegate* unmanaged<IntPtr, uint*, int>)Slot(14))(_p, &p);
            pid = p;
            return hr;
        }

        public int IsSystemSoundsSession() => ((delegate* unmanaged<IntPtr, int>)Slot(15))(_p);
    }

    /// <summary>
    /// ISimpleAudioVolume (audioclient.h) über den rohen Zeiger, ohne .NET-COM-Wrapper.
    /// Reihenfolge in der vtable: QueryInterface, AddRef, Release, SetMasterVolume, GetMasterVolume, SetMute, GetMute.
    /// </summary>
    private readonly unsafe struct SessionVolume
    {
        private readonly IntPtr _p;
        public SessionVolume(IntPtr p) => _p = p;

        private void* Slot(int i) => (*(void***)_p)[i];

        public int SetMasterVolume(float level, ref Guid context)
        {
            fixed (Guid* c = &context) return ((delegate* unmanaged<IntPtr, float, Guid*, int>)Slot(3))(_p, level, c);
        }

        public int GetMasterVolume(out float level)
        {
            float l;
            var hr = ((delegate* unmanaged<IntPtr, float*, int>)Slot(4))(_p, &l);
            level = l;
            return hr;
        }

        public int SetMute(bool mute, ref Guid context)
        {
            fixed (Guid* c = &context) return ((delegate* unmanaged<IntPtr, int, Guid*, int>)Slot(5))(_p, mute ? 1 : 0, c);
        }

        public int GetMute(out bool mute)
        {
            int m;
            var hr = ((delegate* unmanaged<IntPtr, int*, int>)Slot(6))(_p, &m);
            mute = m != 0;
            return hr;
        }
    }
}
