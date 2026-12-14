using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using LandingRecorder.Services;
using LandingRecorder.ViewModels;

namespace LandingRecorder;

public partial class MainWindow : Window
{
    // Space around the plot area inside the graph canvas (axis labels, value labels).
    private const double GraphMargin = 36.0;
    private const double MinRunwayPanelHeight = 80;
    private const double MaxRunwayPanelFraction = 0.6;

    private readonly MainViewModel _viewModel;
    private readonly CanvasPainter _painter;
    private readonly RunwayViewRenderer _runwayView;
    private readonly DispatcherTimer _videoTimer;
    // Scrubbing: MediaElement stalls (frame stops updating until Pause/Play) when flooded with a seek per
    // MouseMove, so drag positions are coalesced into _pendingSeek and applied at most once per _seekTimer tick.
    private readonly DispatcherTimer _seekTimer;
    private TimeSpan? _pendingSeek;
    private bool _isScrubbing;
    private bool _wasMutedBeforeScrub;
    private Point? _magnifierDragStart;
    private Rectangle? _magnifierSelectionOutline;
    private Rectangle? _magnifierInset;
    private Point? _magnifierMoveOffset;
    // The legend keeps its distance from the nearer side of the graph (initially 10 from the right) and from the top,
    // so it grows away from the edge it's docked to and stays put when the window is resized.
    private bool _legendAnchorRight = true;
    private double _legendSideGap = 10;
    private double _legendTop = 10;
    private Point? _legendDragOffset;
    private LineDrag? _lineDrag;
    private double _graphPlotHeight;
    // Runway view height (dragged by its top edge) and the in-progress resize: mouse Y and height at drag start.
    private double _runwayPanelHeight = 150;
    private (double StartY, double StartHeight)? _runwayPanelDrag;
    private double _runwayPanelTop = double.PositiveInfinity;

    /// <summary>An in-progress drag of a plot line's handle: the line and its range/mouse Y at drag start.</summary>
    private sealed record LineDrag(PlotLineViewModel Line, double StartY, double StartMin, double StartMax);

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = new MainViewModel(new SimConnectService(), new JoystickInputService(), new VideoCaptureService(), new SettingsService());
        _painter = new CanvasPainter(GraphCanvas);
        _runwayView = new RunwayViewRenderer(_painter, _viewModel, (startY, height) =>
        {
            _runwayPanelDrag = (startY, height);
            GraphCanvas.CaptureMouse();
        });
        DataContext = _viewModel;
        _viewModel.GraphInvalidated += (_, _) => DrawGraph();
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        GraphCanvas.SizeChanged += (_, _) =>
        {
            PlaceLegend();
            DrawGraph();
        };
        GraphCanvas.LostMouseCapture += (_, _) =>
        {
            // e.g. Alt+Tab mid-drag: no MouseUp arrives, so end the drag/scrub here or playback stays paused.
            _lineDrag = null;
            _runwayPanelDrag = null;
            EndScrub();
        };

        _videoTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _videoTimer.Tick += VideoTimer_Tick;

        _seekTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _seekTimer.Tick += (_, _) => ApplyPendingSeek();

        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        var windowHandle = new WindowInteropHelper(this).EnsureHandle();
        // SimConnect posts its message to this window as soon as data is waiting; receiving it right away (rather
        // than on the next timer tick) is what lets each sim frame be stamped close to its arrival.
        HwndSource.FromHwnd(windowHandle)?.AddHook(WindowProc);

        var recovered = _viewModel.Initialize(windowHandle);
        if (recovered.Count > 0)
        {
            MessageBox.Show(this,
                $"The app stopped during a recording last time. The recorded data was recovered to:\n\n{string.Join("\n", recovered)}\n\nIts video may be incomplete or unplayable.",
                "Recording recovered", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == MainViewModel.SimConnectWindowMessage)
        {
            _viewModel.ProcessSimConnectMessages();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsVideoPlaying):
                if (_viewModel.IsVideoPlaying)
                {
                    if (VideoPlayer.NaturalDuration.HasTimeSpan &&
                        VideoPlayer.Position >= VideoPlayer.NaturalDuration.TimeSpan - TimeSpan.FromMilliseconds(200))
                    {
                        VideoPlayer.Position = TimeSpan.Zero;
                        _viewModel.SelectNearestPointByTime(0, keepVisible: true);
                    }
                    VideoPlayer.Play();
                    _videoTimer.Start();
                }
                else
                {
                    VideoPlayer.Pause();
                    _videoTimer.Stop();
                }
                break;

            case nameof(MainViewModel.VideoSource):
                if (_viewModel.VideoSource is null)
                {
                    // Stop() alone (or the binding nulling Source) leaves the last rendered frame
                    // on screen; Close() releases the media and clears the video surface.
                    VideoPlayer.Stop();
                    VideoPlayer.Close();
                    _videoTimer.Stop();
                }
                ClearMagnifier();
                break;
        }
    }

    private void VideoPlayer_MediaOpened(object sender, RoutedEventArgs e)
    {
        VideoPlayer.Position = TimeSpan.Zero;
        if (_viewModel.IsVideoPlaying)
        {
            VideoPlayer.Play();
            _videoTimer.Start();
        }
        else
        {
            // LoadedBehavior="Manual" means MediaElement never decodes/displays a frame until
            // Play() is called at least once - Play() then immediately Pause() renders frame
            // zero without actually starting playback, so a freshly opened video shows its
            // first frame instead of a blank player.
            VideoPlayer.Play();
            VideoPlayer.Pause();
        }
        DrawGraph();
    }

    private void VideoPlayer_MediaEnded(object sender, RoutedEventArgs e)
    {
        _viewModel.PauseVideoCommand.Execute(null);
        DrawGraph();
    }

    private void VideoTimer_Tick(object? sender, EventArgs e)
    {
        if (VideoPlayer.Source is null || _viewModel.Points.Count == 0)
        {
            return;
        }

        // keepVisible: the graph pages along with playback, so the cursor stays in view and easy to grab.
        _viewModel.SelectNearestPointByTime(VideoPlayer.Position.TotalSeconds, keepVisible: true);
    }

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (!ConfirmLeavingRecording())
        {
            e.Cancel = true;
        }
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        _videoTimer.Stop();
        _seekTimer.Stop();
        _viewModel.Dispose();
    }

    /// <summary>
    /// Before the displayed recording is replaced (Load, Clean, a new recording) or the app closes: if its plot lines
    /// were changed but not saved, asks whether to save them. False when the user cancels, or the save failed.
    /// </summary>
    private bool ConfirmLeavingRecording()
    {
        if (!_viewModel.HasUnsavedChanges)
        {
            return true;
        }

        var answer = MessageBox.Show(this,
            "The plot lines of this recording were changed but not saved.\n\nSave them into the recording's file?",
            "Unsaved changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel)
        {
            return false;
        }

        return answer == MessageBoxResult.No || TrySaveRecording();
    }

    private bool TrySaveRecording()
    {
        try
        {
            _viewModel.SaveRecording();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save the recording: {ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    /// <summary>Saves the recording into its own file: no file dialog, so it always stays next to its video.</summary>
    private void SaveButton_Click(object sender, RoutedEventArgs e) => TrySaveRecording();

    private void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        // Starting a recording replaces the displayed one; stopping doesn't need to ask.
        if (!_viewModel.IsRecording && !ConfirmLeavingRecording())
        {
            return;
        }

        _viewModel.ToggleRecordingCommand.Execute(null);
    }

    private void CleanButton_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmLeavingRecording())
        {
            _viewModel.ResetCommand.Execute(null);
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var settingsWindow = new SettingsWindow(_viewModel.CreateSettingsEditor()) { Owner = this };
        bool? confirmed;
        // No auto-started recording underneath the dialog: it would make OK fail.
        using (_viewModel.SuspendAutoStart())
        {
            confirmed = settingsWindow.ShowDialog();
        }

        if (confirmed != true || settingsWindow.DataContext is not SettingsViewModel editor)
        {
            return;
        }

        try
        {
            _viewModel.ApplyAndSaveSettings(editor.ToSettings());
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save settings: {ex.Message}", "Settings Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void RecordingPlotLinesButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new RecordingPlotLinesWindow(_viewModel.CreateRecordingPlotLinesEditor(), _viewModel.SaveDefaultPlotLines) { Owner = this };
        bool? confirmed;
        // No auto-started recording underneath the dialog: it would replace the recording being edited.
        using (_viewModel.SuspendAutoStart())
        {
            confirmed = window.ShowDialog();
        }

        if (confirmed != true || window.DataContext is not RecordingPlotLinesViewModel editor)
        {
            return;
        }

        try
        {
            // Applied on screen only; Save writes them into the recording's file.
            _viewModel.ApplyRecordingPlotLines(editor.ToSettings());
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to apply the recording's plot lines: {ex.Message}", "Plot lines", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmLeavingRecording())
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            DefaultExt = "json",
            Title = "Load recording",
            InitialDirectory = _viewModel.RecordingsFolderForDialogs,
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            _viewModel.LoadPoints(dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to load file: {ex.Message}", "Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PlotLineRange_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PlotLineViewModel line })
        {
            _viewModel.ZoomPlotLine(line, e.Delta);
            e.Handled = true;
        }
    }

    /// <summary>Shift+wheel over the graph scrolls it in time, like the scrollbar below it (a notch = a tenth of the window).</summary>
    private void GraphCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Shift || !_viewModel.CanScrollView)
        {
            return;
        }

        var start = _viewModel.ViewStartSeconds;
        _viewModel.ScrollViewTo(start - e.Delta / 120.0 * _viewModel.ViewWindowSeconds / 10);
        if (_viewModel.ViewStartSeconds != start) // Not already at that end.
        {
            PauseForUserScroll();
        }
        e.Handled = true;
    }

    /// <summary>
    /// Raised only by user interaction with the scrollbar, not by binding updates. Its arrows, track and thumb raise it
    /// only when the value changed, but releasing the thumb always raises EndScroll, even for a click without a drag.
    /// </summary>
    private void ViewScrollBar_Scroll(object sender, ScrollEventArgs e)
    {
        if (e.ScrollEventType != ScrollEventType.EndScroll)
        {
            PauseForUserScroll();
        }
    }

    /// <summary>
    /// Playback pages the graph to keep its cursor in view, which would snap a user's scroll straight back, so
    /// scrolling pauses it. Unlike a scrub it stays paused: scrolling doesn't move the video position, so resuming
    /// would page the view back to the cursor.
    /// </summary>
    private void PauseForUserScroll()
    {
        if (_viewModel.IsVideoPlaying)
        {
            _viewModel.PauseVideoCommand.Execute(null);
        }
    }

    private void GraphCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // The runway view's X axis is distance, not time, so clicks there (e.g. on its labels) don't scrub.
        if (_viewModel.Points.Count == 0 || e.GetPosition(GraphCanvas).Y >= _runwayPanelTop)
        {
            return;
        }
        BeginScrub();
        UpdateGraphSelection(e.GetPosition(GraphCanvas).X);
        GraphCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void GraphCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_runwayPanelDrag is { } panelDrag && GraphCanvas.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            // Dragging the top edge up makes the panel taller (and the graph shorter).
            _runwayPanelHeight = Math.Clamp(panelDrag.StartHeight - (e.GetPosition(GraphCanvas).Y - panelDrag.StartY), MinRunwayPanelHeight, GraphCanvas.ActualHeight * MaxRunwayPanelFraction);
            DrawGraph();
        }
        else if (_lineDrag is not null && GraphCanvas.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateLineDrag(e.GetPosition(GraphCanvas).Y);
        }
        else if (GraphCanvas.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            UpdateGraphSelection(e.GetPosition(GraphCanvas).X);
        }
        else if (GraphCanvas.IsMouseCaptured && e.RightButton == MouseButtonState.Pressed
                 && _magnifierDragStart is Point dragStart && _magnifierSelectionOutline is not null)
        {
            var rect = new Rect(dragStart, e.GetPosition(GraphCanvas));
            Canvas.SetLeft(_magnifierSelectionOutline, rect.X);
            Canvas.SetTop(_magnifierSelectionOutline, rect.Y);
            _magnifierSelectionOutline.Width = rect.Width;
            _magnifierSelectionOutline.Height = rect.Height;
        }
    }

    private void GraphCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_runwayPanelDrag is not null)
        {
            _runwayPanelDrag = null;
            GraphCanvas.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_lineDrag is not null)
        {
            _lineDrag = null;
            GraphCanvas.ReleaseMouseCapture();
            e.Handled = true;
            DrawGraph(); // Restore the handle's normal outline.
            return; // A handle drag never scrubbed the video, so there's no playback to resume.
        }

        EndScrub();
        if (GraphCanvas.IsMouseCaptured)
        {
            GraphCanvas.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void BeginScrub()
    {
        if (VideoPlayer.Source is null)
        {
            return;
        }

        _isScrubbing = true;
        _videoTimer.Stop(); // Otherwise it keeps moving the selection to the (paused) video position mid-drag.
        VideoPlayer.Pause();
        // ScrubbingEnabled plays a short audio snippet on every seek, which sounds like chopping while dragging.
        _wasMutedBeforeScrub = VideoPlayer.IsMuted;
        VideoPlayer.IsMuted = true;
        _seekTimer.Start();
    }

    /// <summary>Applies the final drag position and resumes playback if it was playing. Safe to call twice.</summary>
    private void EndScrub()
    {
        if (!_isScrubbing)
        {
            return;
        }

        _isScrubbing = false;
        _seekTimer.Stop();
        ApplyPendingSeek();
        VideoPlayer.IsMuted = _wasMutedBeforeScrub;
        if (VideoPlayer.Source is not null && _viewModel.IsVideoPlaying)
        {
            VideoPlayer.Play();
            _videoTimer.Start();
        }
    }

    private void ApplyPendingSeek()
    {
        if (_pendingSeek is TimeSpan target && VideoPlayer.Source is not null)
        {
            VideoPlayer.Position = target;
        }
        _pendingSeek = null;
    }

    private void GraphCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _magnifierDragStart = e.GetPosition(GraphCanvas);
        _magnifierSelectionOutline = new Rectangle
        {
            Stroke = Brushes.Yellow,
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Fill = new SolidColorBrush(Color.FromArgb(40, 255, 255, 0))
        };
        Canvas.SetLeft(_magnifierSelectionOutline, _magnifierDragStart.Value.X);
        Canvas.SetTop(_magnifierSelectionOutline, _magnifierDragStart.Value.Y);
        MagnifierCanvas.Children.Add(_magnifierSelectionOutline);
        GraphCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void GraphCanvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_magnifierDragStart is not Point dragStart)
        {
            return;
        }
        _magnifierDragStart = null;

        var selection = new Rect(dragStart, e.GetPosition(GraphCanvas));

        if (_magnifierSelectionOutline is not null)
        {
            MagnifierCanvas.Children.Remove(_magnifierSelectionOutline);
            _magnifierSelectionOutline = null;
        }
        if (GraphCanvas.IsMouseCaptured)
        {
            GraphCanvas.ReleaseMouseCapture();
        }
        e.Handled = true;

        // A plain right-click (no meaningful drag) clears any existing magnifier instead of
        // drawing a degenerate zero-size one.
        const double minDragSize = 8.0;
        if (selection.Width < minDragSize || selection.Height < minDragSize)
        {
            ClearMagnifier();
            return;
        }

        ShowMagnifier(selection);
    }

    private void ShowMagnifier(Rect selection)
    {
        var canvasWidth = GraphCanvas.ActualWidth;
        var canvasHeight = GraphCanvas.ActualHeight;
        if (canvasWidth <= 0 || canvasHeight <= 0)
        {
            return;
        }

        const double scale = 2.0;
        var insetWidth = Math.Min(canvasWidth, selection.Width * scale);
        var insetHeight = Math.Min(canvasHeight, selection.Height * scale);
        var left = Math.Clamp(selection.X - (insetWidth - selection.Width) / 2, 0, Math.Max(0, canvasWidth - insetWidth));
        var top = Math.Clamp(selection.Y - (insetHeight - selection.Height) / 2, 0, Math.Max(0, canvasHeight - insetHeight));

        ClearMagnifier();

        _magnifierInset = new Rectangle
        {
            Width = insetWidth,
            Height = insetHeight,
            Stroke = Brushes.Yellow,
            StrokeThickness = 2,
            // Absolute units take the Viewbox directly in VideoPlayer's own local coordinate
            // space (the same space GraphCanvas's selection was measured in, since the two
            // controls are coincident siblings) - RelativeToBoundingBox was tried here first,
            // but MediaElement's "bounding box" for Stretch="Uniform" content didn't match
            // either the full control or the letterboxed sub-rect cleanly enough to be worth
            // the inference; Absolute sidesteps that ambiguity entirely.
            Fill = new VisualBrush(VideoPlayer)
            {
                Viewbox = selection,
                ViewboxUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.Fill
            }
        };
        Canvas.SetLeft(_magnifierInset, left);
        Canvas.SetTop(_magnifierInset, top);
        _magnifierInset.Cursor = Cursors.SizeAll;
        _magnifierInset.MouseLeftButtonDown += MagnifierInset_MouseLeftButtonDown;
        _magnifierInset.MouseMove += MagnifierInset_MouseMove;
        _magnifierInset.MouseLeftButtonUp += MagnifierInset_MouseLeftButtonUp;
        _magnifierInset.MouseRightButtonDown += MagnifierInset_MouseRightButtonDown;
        MagnifierCanvas.Children.Add(_magnifierInset);
    }

    private void ClearMagnifier()
    {
        if (_magnifierInset is not null)
        {
            MagnifierCanvas.Children.Remove(_magnifierInset);
            _magnifierInset = null;
        }
        _magnifierMoveOffset = null;
    }

    private void MagnifierInset_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var inset = (Rectangle)sender;
        var mousePos = e.GetPosition(MagnifierCanvas);
        _magnifierMoveOffset = new Point(mousePos.X - Canvas.GetLeft(inset), mousePos.Y - Canvas.GetTop(inset));
        inset.CaptureMouse();
        e.Handled = true;
    }

    private void MagnifierInset_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Rectangle inset || !inset.IsMouseCaptured || _magnifierMoveOffset is not Point offset)
        {
            return;
        }

        var mousePos = e.GetPosition(MagnifierCanvas);
        var canvasWidth = GraphCanvas.ActualWidth;
        var canvasHeight = GraphCanvas.ActualHeight;

        var left = Math.Clamp(mousePos.X - offset.X, 0, Math.Max(0, canvasWidth - inset.Width));
        var top = Math.Clamp(mousePos.Y - offset.Y, 0, Math.Max(0, canvasHeight - inset.Height));
        Canvas.SetLeft(inset, left);
        Canvas.SetTop(inset, top);
    }

    private void MagnifierInset_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var inset = (Rectangle)sender;
        if (inset.IsMouseCaptured)
        {
            inset.ReleaseMouseCapture();
        }
        _magnifierMoveOffset = null;
        e.Handled = true;
    }

    private void MagnifierInset_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        ClearMagnifier();
        e.Handled = true;
    }

    // Re-placed whenever the legend (a loaded recording widens its range column, collapsing) or the graph changes size,
    // so it never sticks out past the graph's edge.
    private void LegendPanel_SizeChanged(object sender, SizeChangedEventArgs e) => PlaceLegend();

    /// <summary>Positions the legend from its anchor (<see cref="_legendAnchorRight"/>, side gap, top), kept inside the graph.</summary>
    private void PlaceLegend()
    {
        var width = LegendPanel.ActualWidth;
        var canvasWidth = GraphCanvas.ActualWidth;
        if (width <= 0 || canvasWidth <= 0)
        {
            return;
        }

        var left = _legendAnchorRight ? canvasWidth - width - _legendSideGap : _legendSideGap;
        left = Math.Clamp(left, 0, Math.Max(0, canvasWidth - width));
        var top = Math.Clamp(_legendTop, 0, Math.Max(0, GraphCanvas.ActualHeight - LegendPanel.ActualHeight));
        LegendPanel.Margin = new Thickness(left, top, 0, 0);
    }

    private void LegendCaption_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var captionBar = (UIElement)sender;
        var mousePos = e.GetPosition(GraphCanvas);
        _legendDragOffset = new Point(mousePos.X - LegendPanel.Margin.Left, mousePos.Y - LegendPanel.Margin.Top);
        captionBar.CaptureMouse();
        e.Handled = true;
    }

    private void LegendCaption_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement captionBar || !captionBar.IsMouseCaptured || _legendDragOffset is not Point offset)
        {
            return;
        }

        var mousePos = e.GetPosition(GraphCanvas);
        var canvasWidth = GraphCanvas.ActualWidth;
        var canvasHeight = GraphCanvas.ActualHeight;

        var width = LegendPanel.ActualWidth;
        var left = Math.Clamp(mousePos.X - offset.X, 0, Math.Max(0, canvasWidth - width));
        var top = Math.Clamp(mousePos.Y - offset.Y, 0, Math.Max(0, canvasHeight - LegendPanel.ActualHeight));
        LegendPanel.Margin = new Thickness(left, top, 0, 0);

        // Dock to whichever side the legend is now nearer to.
        _legendAnchorRight = left + width / 2 > canvasWidth / 2;
        _legendSideGap = _legendAnchorRight ? canvasWidth - width - left : left;
        _legendTop = top;
    }

    private void LegendCaption_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var captionBar = (UIElement)sender;
        if (captionBar.IsMouseCaptured)
        {
            captionBar.ReleaseMouseCapture();
        }
        _legendDragOffset = null;
        e.Handled = true;
    }

    private void LegendCollapseToggle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var collapsing = LegendBody.Visibility == Visibility.Visible;
        LegendBody.Visibility = collapsing ? Visibility.Collapsed : Visibility.Visible;
        LegendCollapseGlyph.Text = collapsing ? "▶" : "▼";
        e.Handled = true;
    }

    /// <summary>Moves the cursor to the time under canvas X <paramref name="x"/> (within the visible window) and seeks the video there.</summary>
    private void UpdateGraphSelection(double x)
    {
        var plotWidth = GraphCanvas.ActualWidth - GraphMargin * 2;
        if (plotWidth <= 0 || x < GraphMargin || x > GraphCanvas.ActualWidth - GraphMargin)
        {
            _viewModel.ClearSelection();
            return;
        }

        var window = _viewModel.ViewWindowSeconds;
        var selectedTime = _viewModel.ViewStartSeconds + Math.Clamp((x - GraphMargin) / plotWidth, 0, 1) * window;
        _viewModel.SelectNearestPointByTime(selectedTime);

        if (VideoPlayer.Source is not null)
        {
            _pendingSeek = TimeSpan.FromSeconds(selectedTime);
            if (!_isScrubbing)
            {
                ApplyPendingSeek();
            }
        }
    }

    /// <summary>
    /// Redraws the graph for the visible time window (at most <see cref="MainViewModel.MaxViewSeconds"/>, scrolled
    /// by the scrollbar below it), so a redraw only touches the points of that window however long the data is.
    /// </summary>
    private void DrawGraph()
    {
        var width = GraphCanvas.ActualWidth;
        var height = GraphCanvas.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        var points = _viewModel.Points;

        _painter.Clear();

        // The runway view takes the bottom of the canvas; the graph (with its time axis) shrinks above it.
        var runwayPanelHeight = _viewModel.ShowRunwayView ? Math.Clamp(_runwayPanelHeight, MinRunwayPanelHeight, height * MaxRunwayPanelFraction) : 0;
        var fullHeight = height;
        height -= runwayPanelHeight;
        _runwayPanelTop = runwayPanelHeight > 0 ? height : double.PositiveInfinity;

        var margin = GraphMargin;
        var plotWidth = width - margin * 2;
        var plotHeight = height - margin * 2;
        var halfHeight = plotHeight / 2;
        var zeroY = margin + halfHeight;
        var viewStart = _viewModel.ViewStartSeconds;
        var window = _viewModel.ViewWindowSeconds;
        double TimeToX(double timeSeconds) => margin + (timeSeconds - viewStart) / window * plotWidth;

        const int horizontalGridlineDivisions = 4;
        for (var i = 1; i <= horizontalGridlineDivisions; i++)
        {
            var offset = (i / (double)horizontalGridlineDivisions) * halfHeight;
            _painter.Line(margin, zeroY - offset, width - margin, zeroY - offset, Colors.White, 0.10);
            _painter.Line(margin, zeroY + offset, width - margin, zeroY + offset, Colors.White, 0.10);
        }

        _painter.Line(margin, zeroY, width - margin, zeroY, Colors.Aqua, 0.35);

        for (var tick = 0; tick <= 5; tick++)
        {
            var x = margin + (tick / 5.0) * plotWidth;
            _painter.Line(x, margin, x, height - margin, Colors.White, 0.22);
            _painter.Text(x - 10, height - margin + 16, $"{viewStart + window * tick / 5.0:F1}s", 12);
        }

        // Above the runway view, sit on the tick-label row (the middle of it is free) instead of below it.
        _painter.Text(width / 2 - 20, runwayPanelHeight > 0 ? height - margin + 16 : height - 8, "Time", 12);

        var (first, count) = _viewModel.GetVisiblePointRange();
        var visible = Enumerable.Range(first, count).Select(index => points[index]);

        if (_viewModel.TouchdownVisible)
        {
            foreach (var point in visible)
            {
                if (point.TouchdownSim && point.TimeSeconds >= viewStart && point.TimeSeconds <= viewStart + window)
                {
                    var markerX = TimeToX(point.TimeSeconds);
                    _painter.DashedLine(markerX, margin, markerX, height - margin, Brushes.Yellow);
                }
            }
        }

        // Each line maps its own [Min, Max] display range onto the full plot height; values are clamped
        // so an out-of-range spike doesn't draw off-canvas. Points where a variable is missing or the
        // formula result isn't finite are skipped. Lines whose variables aren't in the data aren't drawn at all.
        double ToY(PlotLineViewModel line, double value)
        {
            var span = line.Max - line.Min;
            return height - margin - ((Math.Clamp(value, line.Min, line.Max) - line.Min) / span) * plotHeight;
        }

        var drawnLines = _viewModel.PlotLines.Where(line => line.ShouldDraw).ToList();
        var lineHandles = new List<(PlotLineViewModel Line, Point Start, double StartValue)>();
        _graphPlotHeight = plotHeight;

        // The visible points include one just outside each edge (so lines run to the edges); clip to the plot area.
        var plotClip = new RectangleGeometry(new Rect(margin, 0, Math.Max(0, plotWidth), height));
        plotClip.Freeze();

        if (count > 1)
        {
            foreach (var line in drawnLines)
            {
                var polylinePoints = new PointCollection(count);
                double? startValue = null;
                Point? startPoint = null;
                foreach (var point in visible)
                {
                    if (line.Evaluate(point) is double value)
                    {
                        var screenPoint = new Point(TimeToX(point.TimeSeconds), ToY(line, value));
                        polylinePoints.Add(screenPoint);
                        // The handle sits at the first value inside the window.
                        if (startValue is null && point.TimeSeconds >= viewStart)
                        {
                            startValue = value;
                            startPoint = screenPoint;
                        }
                    }
                }

                if (polylinePoints.Count > 1)
                {
                    polylinePoints.Freeze();
                    _painter.Add(new Polyline
                    {
                        Stroke = CanvasPainter.HexBrush(line.Color),
                        StrokeThickness = 2,
                        Points = polylinePoints,
                        Clip = plotClip,
                        IsHitTestVisible = false,
                    });
                    if (startPoint is Point start && startValue is double value)
                    {
                        lineHandles.Add((line, start, value));
                    }
                }
            }
        }

        // Handles are added after all polylines so they stay clickable on top of every line.
        foreach (var (line, start, startValue) in lineHandles)
        {
            AddLineHandle(line, start, startValue);
        }

        if (_viewModel.SelectedPointIndex is int selectedIndex && selectedIndex < points.Count
            && points[selectedIndex].TimeSeconds >= viewStart && points[selectedIndex].TimeSeconds <= viewStart + window)
        {
            var selectedPoint = points[selectedIndex];
            var selectedX = TimeToX(selectedPoint.TimeSeconds);
            _painter.Line(selectedX, margin, selectedX, height - margin, Colors.White, 0.9);
            _painter.ValueLabel(selectedX + 6, height - margin - 20, $"{selectedPoint.TimeSeconds:F2}s", Brushes.White);

            foreach (var line in drawnLines)
            {
                if (line.Evaluate(selectedPoint) is double value)
                {
                    _painter.ValueLabel(selectedX + 6, ToY(line, value) - 9, line.FormatValue(value), CanvasPainter.HexBrush(line.Color));
                }
            }
        }

        if (runwayPanelHeight > 0)
        {
            _runwayView.Draw(new Rect(0, height, width, fullHeight - height), margin);
        }
    }

    /// <summary>
    /// A dot at the start of a plot line: drag it vertically to pan the line's range, right-click it to reset the
    /// range to the configured default, scroll over it to zoom
    /// around the dot's own value, so the dot stays put under the mouse (the legend's scroll instead follows the
    /// line's scale mode, which would make the dot run away). The graph is rebuilt on every tick, so the dot
    /// is recreated constantly — drag state therefore lives in <see cref="_lineDrag"/> and the mouse is captured
    /// by <see cref="GraphCanvas"/> (which persists), not by the dot itself.
    /// </summary>
    private void AddLineHandle(PlotLineViewModel line, Point start, double startValue)
    {
        const double size = 11;
        var handle = new Ellipse
        {
            Width = size,
            Height = size,
            Fill = CanvasPainter.HexBrush(line.Color),
            Stroke = Brushes.White,
            StrokeThickness = _lineDrag?.Line == line ? 2 : 1,
            Cursor = Cursors.SizeNS,
            ToolTip = $"{line.ShortName}: drag to move, scroll to scale, right-click to reset",
        };
        Canvas.SetLeft(handle, start.X - size / 2);
        Canvas.SetTop(handle, start.Y - size / 2);

        handle.MouseLeftButtonDown += (_, e) =>
        {
            _lineDrag = new LineDrag(line, e.GetPosition(GraphCanvas).Y, line.Min, line.Max);
            GraphCanvas.CaptureMouse();
            e.Handled = true; // Don't start scrubbing.
        };
        // Handled so the canvas doesn't also start a magnifier selection (its right-button-up handler is a
        // no-op when no selection was started).
        handle.MouseRightButtonDown += (_, e) =>
        {
            _viewModel.ResetPlotLineRange(line);
            e.Handled = true;
        };
        handle.MouseWheel += (_, e) =>
        {
            // Anchor at the value the dot is drawn at (clamped into range, like its on-screen position).
            _viewModel.ZoomPlotLineAround(line, e.Delta, Math.Clamp(startValue, line.Min, line.Max));
            e.Handled = true;
        };

        _painter.Add(handle);
    }

    private void UpdateLineDrag(double mouseY)
    {
        if (_lineDrag is not { } drag || _graphPlotHeight <= 0)
        {
            return;
        }

        // Shift the range by the dragged distance in value units, so the line follows the mouse
        // (dragging down raises min/max, which moves the line down). Computed from the range at drag start
        // to avoid accumulating drift.
        var shift = (mouseY - drag.StartY) / _graphPlotHeight * (drag.StartMax - drag.StartMin);
        _viewModel.SetPlotLineRange(drag.Line, drag.StartMin + shift, drag.StartMax + shift);
    }
}
