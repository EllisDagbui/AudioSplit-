using System.Windows;
using System.Windows.Input;
using AudioSplit.ViewModels;

namespace AudioSplit.Views;

public partial class LagCalibratorWindow : Window
{
    private readonly LagCalibratorViewModel _viewModel;

    public LagCalibratorWindow(LagCalibratorViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
        _viewModel.RequestClose += OnRequestClose;
    }

    private void OnRequestClose()
    {
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && _viewModel.IsManualTabSelected && _viewModel.IsBeatPlaying)
        {
            if (_viewModel.TapBeatCommand.CanExecute(null))
                _viewModel.TapBeatCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.RequestClose -= OnRequestClose;
        _viewModel.Dispose();
        base.OnClosed(e);
    }
}
