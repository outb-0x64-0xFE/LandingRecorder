using System.Windows;
using LandingRecorder.Models;
using LandingRecorder.ViewModels;

namespace LandingRecorder;

public partial class RecordingPlotLinesWindow : Window
{
    private readonly Action<IReadOnlyList<PlotLineSettings>> _saveAsDefaults;

    /// <param name="saveAsDefaults">Stores lines as the default plot lines in settings.json ("Save as default plot lines").</param>
    public RecordingPlotLinesWindow(RecordingPlotLinesViewModel viewModel, Action<IReadOnlyList<PlotLineSettings>> saveAsDefaults)
    {
        InitializeComponent();
        DataContext = viewModel;
        _saveAsDefaults = saveAsDefaults;
    }

    private void SaveAsDefaults_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not RecordingPlotLinesViewModel { IsValid: true } editor)
        {
            return;
        }

        try
        {
            _saveAsDefaults(editor.ToSettings());
            editor.StatusText = "Saved as the default plot lines in Settings.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save settings: {ex.Message}", "Settings Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is RecordingPlotLinesViewModel { IsValid: true })
        {
            DialogResult = true;
        }
    }
}
