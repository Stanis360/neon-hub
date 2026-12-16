using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using NeonMonitor.Services.Audio;

namespace NeonMonitor.ViewModels;

/// <summary>Ein Regler im Mixer-Reiter.</summary>
public sealed class MixerChannelViewModel : ObservableObject
{
    private double _volume;
    private bool _muted;
    private DateTime _touched;

    public MixerChannelViewModel(AudioChannel c)
    {
        Id = c.Id;
        IsMaster = c.IsMaster;
        Name = c.Name;
        _volume = c.Volume;
        _muted = c.Muted;
        ToggleMuteCommand = new RelayCommand(() =>
        {
            _touched = DateTime.UtcNow;
            Muted = !Muted;
            var m = Muted;
            Task.Run(() => AudioMixer.Set(Id, null, m));
        });
    }

    public string Id { get; }
    public bool IsMaster { get; }
    public string Name { get; private set; }
    public ICommand ToggleMuteCommand { get; }

    /// <summary>0–100; Änderungen über den Schieber gehen sofort an Windows.</summary>
    public double Volume
    {
        get => _volume;
        set
        {
            if (!SetProperty(ref _volume, Math.Round(value))) return;
            OnPropertyChanged(nameof(VolumeText));
            _touched = DateTime.UtcNow;
            var v = (int)_volume;
            Task.Run(() => AudioMixer.Set(Id, v, null));
        }
    }

    public string VolumeText => $"{_volume:0} %";

    public bool Muted
    {
        get => _muted;
        private set { if (SetProperty(ref _muted, value)) OnPropertyChanged(nameof(MuteIcon)); }
    }

    public string MuteIcon => Muted ? "🔇" : "🔊";

    /// <summary>Werte von Windows übernehmen – außer kurz nach einer eigenen Änderung (sonst springt der Schieber).</summary>
    internal void Update(AudioChannel c)
    {
        if (DateTime.UtcNow - _touched < TimeSpan.FromSeconds(1.5)) return;
        if (SetProperty(ref _volume, (double)c.Volume, nameof(Volume))) OnPropertyChanged(nameof(VolumeText));
        Muted = c.Muted;
        if (Name != c.Name) { Name = c.Name; OnPropertyChanged(nameof(Name)); }
    }
}

/// <summary>
/// Reiter „Mixer“: Lautstärke für alles, was gerade Ton abspielt (wie der Windows-Lautstärkemixer, nur schneller
/// erreichbar). Aktualisiert sich alle 2 Sekunden, solange der Reiter sichtbar ist.
/// </summary>
public sealed class MixerViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _refreshing;
    private bool _isEmpty;
    private string _diagnostics = "";

    public MixerViewModel()
    {
        _timer.Tick += (_, _) => Refresh();
        RefreshCommand = new RelayCommand(Refresh);
    }

    public ObservableCollection<MixerChannelViewModel> Channels { get; } = new();
    public ICommand RefreshCommand { get; }

    /// <summary>Keine App spielt gerade Ton ab.</summary>
    public bool IsEmpty { get => _isEmpty; private set => SetProperty(ref _isEmpty, value); }

    /// <summary>Warum keine App erscheint (Geräte, Sitzungen, Fehler) – nur sichtbar, wenn der Mixer leer ist.</summary>
    public string Diagnostics { get => _diagnostics; private set => SetProperty(ref _diagnostics, value); }

    /// <summary>Von der Ansicht gesetzt: nur abfragen, solange der Reiter zu sehen ist.</summary>
    public bool IsActive
    {
        set
        {
            if (value) { Refresh(); _timer.Start(); }
            else _timer.Stop();
        }
    }

    private async void Refresh()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var channels = await Task.Run(AudioMixer.GetChannels);
            // Abgleichen statt neu aufbauen: so bleibt ein gerade gezogener Schieber erhalten
            for (var i = Channels.Count - 1; i >= 0; i--)
                if (channels.All(c => c.Id != Channels[i].Id)) Channels.RemoveAt(i);
            for (var i = 0; i < channels.Count; i++)
            {
                var existing = Channels.FirstOrDefault(c => c.Id == channels[i].Id);
                if (existing is null) Channels.Insert(Math.Min(i, Channels.Count), new MixerChannelViewModel(channels[i]));
                else
                {
                    existing.Update(channels[i]);
                    var at = Channels.IndexOf(existing);
                    if (at != i && i < Channels.Count) Channels.Move(at, i);
                }
            }
            IsEmpty = Channels.Count(c => !c.IsMaster) == 0;
            Diagnostics = IsEmpty ? AudioMixer.Diagnostics : "";
        }
        finally { _refreshing = false; }
    }
}
