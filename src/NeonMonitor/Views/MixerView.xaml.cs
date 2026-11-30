using System.Windows.Controls;
using NeonMonitor.ViewModels;

namespace NeonMonitor.Views;

/// <summary>Reiter „Mixer“. DataContext = MixerViewModel; fragt Windows nur ab, solange der Reiter sichtbar ist.</summary>
public partial class MixerView : UserControl
{
    public MixerView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, e) => { if (DataContext is MixerViewModel vm) vm.IsActive = (bool)e.NewValue; };
    }
}
