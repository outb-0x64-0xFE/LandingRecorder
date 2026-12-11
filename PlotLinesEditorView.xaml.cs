using System.Windows;
using System.Windows.Controls;
using LandingRecorder.ViewModels;

namespace LandingRecorder;

public partial class PlotLinesEditorView : UserControl
{
    public PlotLinesEditorView()
    {
        InitializeComponent();
    }

    private void PaletteColor_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string hex } && ColorPopup.DataContext is PlotLineEditorViewModel line)
        {
            line.Color = hex;
        }
        ColorPopup.IsOpen = false;
    }
}
