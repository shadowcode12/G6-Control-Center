using System.Windows;
using System.Windows.Controls;
using G6ControlCenter.ViewModels;

namespace G6ControlCenter.Views;

public partial class HelpCenterView : UserControl
{
    public HelpCenterView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is HelpCenterViewModel oldVm)
            oldVm.ConfirmEmergencyReset = null;

        if (e.NewValue is HelpCenterViewModel newVm)
        {
            newVm.ConfirmEmergencyReset = () =>
                MessageBox.Show(
                    "Reset Fans, CPU Power/Tuning, GPU Clocks, Battery Charge Limit, Keyboard Lighting, and Optimizer back to safe defaults, and re-lock all 6 sections to SAFE MODE?",
                    "Emergency Hardware Reset",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No) == MessageBoxResult.Yes;
        }
    }
}
