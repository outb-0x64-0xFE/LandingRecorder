using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using LandingRecorder.Models;
using LandingRecorder.Mvvm;
using LandingRecorder.Services;

namespace LandingRecorder.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    /// <summary>The window message the View forwards to <see cref="ProcessSimConnectMessages"/>.</summary>
    public const int SimConnectWindowMessage = SimConnectService.WindowMessageId;

    /// <summary>The graph shows at most this much time at once; longer data is scrolled (<see cref="ViewStartSeconds"/>).</summary>
    public const double MaxViewSeconds = 30;

    // While video plays, the view pages forward once the cursor passes this fraction of it, leaving the
    // cursor at the remaining fraction from the left edge.
    private const double AutoScrollTriggerFraction = 0.85;
    private const double AutoScrollLeadFraction = 0.15;

    private const int VideoFramesPerSecond = 60;

    private static readonly TimeSpan ConnectedTickInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan DisconnectedTickInterval = TimeSpan.FromSeconds(5);

    // Nearby airports are looked up (while low enough) this often, or sooner after moving this far.
    private static readonly TimeSpan AirportLookupInterval = TimeSpan.FromSeconds(30);
    private const double AirportLookupDistanceFeet = 3000 / RunwayGeometry.MetersPerFoot;
    private const double AirportLookupMinRepeatDistanceFeet = 300 / RunwayGeometry.MetersPerFoot;
    // While recording, the known runways are checked for ones near the aircraft this often (or when new ones arrive).
    private static readonly TimeSpan NearbyRunwayCheckInterval = TimeSpan.FromSeconds(1);
    // How long the auto-save at stop waits for runway data still on its way.
    private static readonly TimeSpan RunwayDataSaveWait = TimeSpan.FromSeconds(2);
    private const double RunwayZoomFactor = 1.1;

    private readonly SimConnectService _simConnectService;
    private readonly JoystickInputService _joystickInput;
    private readonly VideoCaptureService _videoCaptureService;
    private readonly SettingsService _settingsService;
    private readonly DispatcherTimer _timer;
    private readonly List<DataPoint> _points = [];
    private readonly RelayCommand _resetCommand;
    private readonly RelayCommand _playVideoCommand;
    private readonly RelayCommand _pauseVideoCommand;

    private AppSettings _settings = new();
    private IReadOnlyList<JoystickAxisRef> _recordedJoystickAxes = [];
    private bool _isRecording;
    private bool _autoCaptureEnabled;
    private int _autoStartSuspensions;
    // True while StartRecording/StopRecording runs, see BeginRecordingTransition.
    private bool _recordingTransition;
    // Stopwatch (QPC) timestamp of data t=0: the same clock WGC stamps video frames with, see AlignToVideo.
    private long _startTimestamp;
    // Name → slot layout shared by the live recording's points (compact values, see RecordedValues).
    private RecordedValueLayout _valueLayout = new();
    // Crash-safety journal of the live recording (and of a stopped one until its deferred save is written).
    private RecordingJournalWriter? _journal;
    // Set by each recorded frame; the next timer tick redraws (frames can arrive faster than redraws are useful).
    private bool _graphDirty;

    // The visible time window: [_viewStartSeconds, + ViewWindowSeconds]. While recording, the view follows the
    // latest data unless the user scrolled back (following resumes when scrolled to the end again).
    private double _viewStartSeconds;
    private bool _followLatest;

    private bool _touchdownVisible = true;
    private bool _runwayVisible = true;
    private double _runwayLateralZoom = 1;

    // Runways near the displayed data and the runway end each point is about (parallel to _points).
    private readonly RunwayTrack _runwayTrack = new();
    private bool _hasPositionData;
    private DateTime _lastAirportLookupUtc = DateTime.MinValue;
    private PositionSample? _lastAirportLookupPosition;
    private bool _airportLookupActive;
    // Set once the landing is under way (threshold crossed or touchdown): no lookups until climbing above the
    // lookup height again, since the runways are known by then and lookups during the rollout only cost the sim.
    private bool _airportLookupLanded;
    private long _lastNearbyRunwayCheckTimestamp;
    private int _knownRunwayCountAtLastCheck = -1;
    // A stopped recording's auto-save, held back briefly while runway data is still arriving.
    private string? _deferredSavePath;
    private DateTime _deferredSaveDeadlineUtc;

    // Variables (name -> units) present in the displayed data: the loaded file's header, or what the
    // current/last live recording captured. Null when there's no data. Drives each PlotLine's availability.
    private IReadOnlyDictionary<string, string>? _dataVariables;

    // Plot lines of the displayed recording (copied from the defaults at recording start, or stored in the loaded
    // file); null means none of its own (no data, or a file from before plot lines were stored): the defaults apply.
    private IReadOnlyList<PlotLineSettings>? _recordingPlotLines;
    // File the displayed recording was loaded from or saved to; where Save writes it.
    private string? _recordingFilePath;
    // Plot lines applied but not yet written (see HasUnsavedChanges).
    private bool _hasUnsavedChanges;
    // When the auto-save failed: the file the recording should have been saved to (Save retries it), and the
    // journal kept for recovery (deleted once Save succeeds).
    private string? _unsavedRecordingPath;
    private string? _keptJournalPath;

    // The touchdown and auto-start edges between consecutive frames; reset on every connection change.
    private readonly FlightEdgeDetector _flightEdges = new();
    private DateTime? _groundContactTimeUtc;
    private string? _videoOutputPath;
    private string? _recordingDataPath;
    private Uri? _videoSource;
    private bool _isVideoPlaying;

    public MainViewModel(SimConnectService simConnectService, JoystickInputService joystickInputService, VideoCaptureService videoCaptureService, SettingsService settingsService)
    {
        _simConnectService = simConnectService;
        _joystickInput = joystickInputService;
        _videoCaptureService = videoCaptureService;
        _settingsService = settingsService;

        _simConnectService.ConnectionStateChanged += SimConnectService_ConnectionStateChanged;
        _simConnectService.FrameReceived += SimConnectService_FrameReceived;

        _timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher.CurrentDispatcher)
        {
            Interval = DisconnectedTickInterval
        };
        _timer.Tick += Tick;

        ToggleRecordingCommand = new RelayCommand(() =>
        {
            if (_recordingTransition)
            {
                return; // A click pumped into the middle of a start/stop; see BeginRecordingTransition.
            }

            if (IsRecording)
            {
                StopRecording();
            }
            else
            {
                StartRecording();
            }
        });
        // Not while recording: clearing the data under a live recording would save it without its header.
        _resetCommand = new RelayCommand(Reset, () => !IsRecording);
        ResetCommand = _resetCommand;
        _playVideoCommand = new RelayCommand(() => SetIsVideoPlaying(true), () => CanPlayVideo);
        _pauseVideoCommand = new RelayCommand(() => SetIsVideoPlaying(false), () => CanPauseVideo);
        PlayVideoCommand = _playVideoCommand;
        PauseVideoCommand = _pauseVideoCommand;
    }

    // --- Recording / status ---
    public bool IsRecording
    {
        get => _isRecording;
        private set
        {
            if (SetProperty(ref _isRecording, value))
            {
                OnPropertyChanged(nameof(RecordButtonLabel), nameof(StatusText), nameof(CanSave), nameof(CanLoad), nameof(CanOpenSettings), nameof(CanEditRecordingPlotLines), nameof(CanClean));
                _resetCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool AutoCaptureEnabled
    {
        get => _autoCaptureEnabled;
        set => SetProperty(ref _autoCaptureEnabled, value);
    }

    /// <summary>
    /// Pauses auto-start until the returned object is disposed. The View holds it while the Settings or Plot lines
    /// dialog is open: frames keep being handled under a modal dialog, and a recording started meanwhile would make
    /// the dialog's OK fail (settings and a recording's plot lines can't be changed while recording).
    /// </summary>
    public IDisposable SuspendAutoStart()
    {
        _autoStartSuspensions++;
        return new AutoStartSuspension(this);
    }

    private sealed class AutoStartSuspension(MainViewModel owner) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                owner._autoStartSuspensions--;
            }
        }
    }

    public string AutoCaptureLabel =>
        $"Auto ({_settings.AutoStartHeightFeet:0.#}ft / +{_settings.AutoStopDelayAfterTouchdownSeconds:0.#}s)";

    public string RecordButtonLabel => IsRecording ? "Stop recording" : "Start recording";

    public string StatusText => IsRecording ? "Recording" : HasUnsavedChanges ? "Unsaved changes" : "Idle";

    public bool IsSimConnected => _simConnectService.IsConnected;

    public string SimConnectStatusText => IsSimConnected ? "SimConnect: connected" : "SimConnect: not connected";

    /// <summary>
    /// Whether the displayed recording has changes its file doesn't have yet: plot lines applied in the Plot lines
    /// window (OK applies them on screen; Save writes them).
    /// </summary>
    public bool HasUnsavedChanges => _hasUnsavedChanges;

    /// <summary>
    /// Save writes the displayed recording into its own file — there's no "save as": a copy elsewhere wouldn't be
    /// next to its video. Enabled when there are unsaved changes, or when the recording isn't in its file at all
    /// (its auto-save failed), to retry.
    /// </summary>
    public bool CanSave => !IsRecording && _points.Count > 0 && (HasUnsavedChanges || _recordingFilePath is null);

    /// <summary>Clean is disabled while recording (see <see cref="ResetCommand"/>).</summary>
    public bool CanClean => !IsRecording;

    public bool CanLoad => !IsRecording;

    public bool CanOpenSettings => !IsRecording;

    /// <summary>Whether the plot lines of the displayed recording can be edited (there is one, and it isn't being recorded).</summary>
    public bool CanEditRecordingPlotLines => !IsRecording && _points.Count > 0;

    /// <summary>The plot lines the displayed data is drawn with: its own, or the defaults from settings.json.</summary>
    private IReadOnlyList<PlotLineSettings> ActivePlotLines => _recordingPlotLines ?? _settings.PlotLines;

    /// <summary>Folder the Load dialog opens in: the configured recordings folder, if it exists.</summary>
    public string? RecordingsFolderForDialogs =>
        Directory.Exists(_settings.GetRecordingsFolder()) ? _settings.GetRecordingsFolder() : null;

    // --- Graph data (read by View's DrawGraph) ---
    public IReadOnlyList<DataPoint> Points => _points;

    public int? SelectedPointIndex { get; private set; }

    /// <summary>Configured plot lines (rebuilt whenever settings are applied), drawn and listed in the legend.</summary>
    public ObservableCollection<PlotLineViewModel> PlotLines { get; } = [];

    public bool TouchdownVisible
    {
        get => _touchdownVisible;
        set
        {
            if (SetProperty(ref _touchdownVisible, value))
            {
                GraphInvalidated?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool RunwayVisible
    {
        get => _runwayVisible;
        set
        {
            if (SetProperty(ref _runwayVisible, value))
            {
                GraphInvalidated?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    // --- Visible time window (the graph's horizontal scrollbar) ---
    /// <summary>Time of the last point (points are in time order); 0 without data.</summary>
    public double DurationSeconds => _points.Count > 0 ? Math.Max(0, _points[^1].TimeSeconds) : 0;

    /// <summary>Width of the visible window: the whole data when shorter than <see cref="MaxViewSeconds"/> (at least 1 s).</summary>
    public double ViewWindowSeconds => TimeWindow.WindowSeconds(DurationSeconds, MaxViewSeconds);

    /// <summary>Largest <see cref="ViewStartSeconds"/>: 0 when everything fits, so the scrollbar has nothing to scroll.</summary>
    public double ViewScrollMaximum => Math.Max(0, DurationSeconds - ViewWindowSeconds);

    /// <summary>Start of the visible window (two-way bound to the scrollbar).</summary>
    public double ViewStartSeconds
    {
        get => _viewStartSeconds;
        set => ScrollViewTo(value);
    }

    public bool CanScrollView => ViewScrollMaximum > 0;

    /// <summary>Text under the graph, e.g. "12.0–42.0 s of 190.3 s"; empty while everything fits.</summary>
    public string ViewRangeText => CanScrollView
        ? $"{_viewStartSeconds:0.0}–{_viewStartSeconds + ViewWindowSeconds:0.0} s of {DurationSeconds:0.0} s"
        : "";

    /// <summary>Scrolls the visible window (clamped); scrolling to the end resumes following live data.</summary>
    public void ScrollViewTo(double startSeconds)
    {
        var start = Math.Clamp(double.IsFinite(startSeconds) ? startSeconds : 0, 0, ViewScrollMaximum);
        _followLatest = start >= ViewScrollMaximum - 0.01;
        if (start != _viewStartSeconds)
        {
            _viewStartSeconds = start;
            NotifyViewChanged();
            GraphInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Index range of the points to draw for the visible window, including one point on each side so lines run
    /// to the edges. Empty (Count 0) without data.
    /// </summary>
    public (int First, int Count) GetVisiblePointRange() => TimeWindow.VisibleRange(_points, _viewStartSeconds, ViewWindowSeconds);

    /// <summary>Whether the runway view is shown: enabled in the legend and the displayed data has positions.</summary>
    public bool ShowRunwayView => RunwayVisible && _hasPositionData;

    /// <summary>Lateral magnification of the runway view (1 = the runway takes a third of its height).</summary>
    public double RunwayLateralZoom => _runwayLateralZoom;

    /// <summary>The runway situation at the cursor (or the latest point without one); null if not near a runway.</summary>
    public RunwaySituation? GetRunwaySituation() =>
        RunwaySituation.Build(_points, _runwayTrack, SelectedPointIndex ?? _points.Count - 1, _settings);

    /// <summary>Position sample at the cursor (or the latest point), for the runway view's text when no runway applies.</summary>
    public PositionSample? GetCursorPosition()
    {
        var index = SelectedPointIndex ?? _points.Count - 1;
        return index >= 0 && index < _points.Count ? _points[index].Position : null;
    }

    public void ZoomRunwayView(int wheelDelta)
    {
        _runwayLateralZoom = Math.Clamp(_runwayLateralZoom * Math.Pow(RunwayZoomFactor, wheelDelta / 120.0), 0.05, 50);
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public void ResetRunwayViewZoom()
    {
        _runwayLateralZoom = 1;
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? GraphInvalidated;

    // --- Video ---
    public Uri? VideoSource => _videoSource;

    public bool IsVideoPlaying => _isVideoPlaying;

    public bool CanPlayVideo => VideoSource is not null && !IsVideoPlaying;

    public bool CanPauseVideo => IsVideoPlaying;

    // --- Commands ---
    public ICommand ToggleRecordingCommand { get; }

    public ICommand ResetCommand { get; }

    public ICommand PlayVideoCommand { get; }

    public ICommand PauseVideoCommand { get; }

    /// <summary>
    /// Loads settings, recovers recordings left behind by a crash, connects and starts the timer. Returns the
    /// paths of the recovered recordings (for the View to tell the user).
    /// </summary>
    public IReadOnlyList<string> Initialize(IntPtr ownerWindowHandle)
    {
        ApplySettings(_settingsService.Load(), refreshJoysticks: true);
        var recovered = RecoverJournals();
        _simConnectService.Connect(ownerWindowHandle);
        _timer.Start();
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
        return recovered;
    }

    /// <summary>Handles SimConnect's window message: dispatches the waiting messages right away (see SimConnectService).</summary>
    public void ProcessSimConnectMessages() => _simConnectService.ReceiveMessages();

    /// <summary>
    /// Builds an editable copy of the current settings for the Settings window. Its game controller list
    /// re-enumerates devices (keeping the used ones acquired), on opening and on Refresh, so devices plugged in
    /// since startup show up.
    /// </summary>
    public SettingsViewModel CreateSettingsEditor() =>
        new(_settings, new VariableCatalog(
            () =>
            {
                _joystickInput.RefreshDevices(_settings.GetJoystickDevices());
                return [.. _joystickInput.DeviceNames];
            },
            _joystickInput.GetAvailableAxes));

    /// <summary>Applies confirmed settings to the running app and persists them to settings.json.</summary>
    public void ApplyAndSaveSettings(AppSettings settings)
    {
        if (IsRecording)
        {
            throw new InvalidOperationException("Settings can't be changed while recording.");
        }

        ApplySettings(settings, refreshJoysticks: false);
        _settingsService.Save(settings);
    }

    /// <summary>
    /// Writes the displayed recording (with its current plot lines) into its own file: the one it was loaded from or
    /// auto-saved to, or — when its auto-save failed — the file it should have been saved to. Never anywhere else,
    /// so the recording stays next to its video. Throws if the file can't be written.
    /// </summary>
    public void SaveRecording()
    {
        if (IsRecording || _points.Count == 0)
        {
            throw new InvalidOperationException("There is no recording to save.");
        }

        var path = _recordingFilePath ?? _unsavedRecordingPath
            ?? VideoCaptureService.CreateOutputPath(EnsureRecordingsFolder(), ".json");
        CreateRecording().Save(path);
        _recordingFilePath = path;
        _unsavedRecordingPath = null;
        AppLogger.WriteLine($"Recording saved: {path}");

        // A journal kept because the auto-save had failed is redundant now.
        if (_keptJournalPath is { } journal)
        {
            _keptJournalPath = null;
            try
            {
                File.Delete(journal);
            }
            catch (Exception ex)
            {
                AppLogger.WriteLine($"Failed to delete the recording journal {journal}: {ex.Message}");
            }
        }

        SetHasUnsavedChanges(false);
    }

    /// <summary>
    /// For a recording being replaced on screen (load, Clean, a new recording): forgets its unsaved changes — the
    /// View has asked first — and its failed auto-save; a journal kept for that stays and is recovered on the next start.
    /// </summary>
    private void ForgetUnsavedState()
    {
        _unsavedRecordingPath = null;
        _keptJournalPath = null;
        SetHasUnsavedChanges(false);
    }

    private void SetHasUnsavedChanges(bool value)
    {
        if (SetProperty(ref _hasUnsavedChanges, value, nameof(HasUnsavedChanges)))
        {
            OnPropertyChanged(nameof(StatusText), nameof(CanSave));
        }
    }

    /// <summary>
    /// Editor for the displayed recording's plot lines. Its joystick pickers offer the devices/axes recorded in the
    /// data, not the attached ones, since the recording may come from another PC.
    /// </summary>
    public RecordingPlotLinesViewModel CreateRecordingPlotLinesEditor() =>
        new(
            ActivePlotLines,
            _settings.PlotLines,
            _recordingPlotLines is null,
            _dataVariables ?? new Dictionary<string, string>(),
            _recordingFilePath is null ? null : Path.GetFileName(_recordingFilePath));

    /// <summary>
    /// Makes <paramref name="lines"/> the displayed recording's plot lines, on screen only: the recording is then
    /// marked as changed, and <see cref="SaveRecording"/> writes them into its file.
    /// </summary>
    public void ApplyRecordingPlotLines(IReadOnlyList<PlotLineSettings> lines)
    {
        if (!CanEditRecordingPlotLines)
        {
            throw new InvalidOperationException("There is no recording to edit.");
        }

        FlushDeferredSave();
        _recordingPlotLines = lines;
        RebuildPlotLines(ActivePlotLines);
        SetHasUnsavedChanges(true);
    }

    /// <summary>Makes <paramref name="lines"/> the default plot lines in settings.json (keeping the other settings).</summary>
    public void SaveDefaultPlotLines(IReadOnlyList<PlotLineSettings> lines) =>
        ApplyAndSaveSettings(_settings with { PlotLines = lines });

    public void LoadPoints(string filePath)
    {
        var recording = Recording.Load(filePath);

        FlushDeferredSave();
        _points.Clear();
        _points.AddRange(recording.Points);
        _hasPositionData = _points.Any(point => point.Position is not null);
        _runwayTrack.Reset(recording.Runways ?? [], _points);
        _recordingFilePath = filePath;
        ForgetUnsavedState();
        _recordingPlotLines = recording.PlotLines;
        RebuildPlotLines(ActivePlotLines);
        if (_hasPositionData)
        {
            var tracked = _runwayTrack.Assignments.Where(end => end is not null).Distinct().Select(end => _runwayTrack.Ends[end!.Value].Name);
            AppLogger.WriteLine($"Loaded recording with {_runwayTrack.Runways.Count} runway(s); runway ends tracked: {string.Join(", ", tracked.DefaultIfEmpty("none"))}.");
        }

        SelectedPointIndex = null;
        ResetView(followLatest: false);

        // A variable counts as present only if the header lists it AND some point actually has a value
        // for it (a simvar SimConnect didn't recognize is in the header but never delivered data).
        SetDataVariables(recording.Variables
            .Where(variable => recording.Points.Any(point => point.Values.ContainsKey(variable.Key)))
            .ToDictionary(variable => variable.Key, variable => variable.Value, StringComparer.OrdinalIgnoreCase));

        var videoPath = Path.ChangeExtension(filePath, ".mp4");
        if (File.Exists(videoPath))
        {
            OpenVideo(videoPath);
        }
        else
        {
            SetVideoSource(null);
            SetIsVideoPlaying(false);
        }

        OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Moves the cursor to the point nearest <paramref name="timeSeconds"/>. With <paramref name="keepVisible"/>
    /// (video playback), the visible window pages forward/back so the cursor stays in view.
    /// </summary>
    public void SelectNearestPointByTime(double timeSeconds, bool keepVisible = false)
    {
        SelectedPointIndex = TimeWindow.NearestIndex(_points, timeSeconds);
        if (keepVisible && SelectedPointIndex is int index)
        {
            KeepTimeVisible(_points[index].TimeSeconds);
        }

        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public void ClearSelection()
    {
        SelectedPointIndex = null;
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public void ZoomPlotLine(PlotLineViewModel line, int wheelDelta)
    {
        line.Zoom(wheelDelta);
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Zooms keeping <paramref name="anchorValue"/> fixed on screen (scroll over a line's graph handle).</summary>
    public void ZoomPlotLineAround(PlotLineViewModel line, int wheelDelta, double anchorValue)
    {
        line.ZoomAround(wheelDelta, anchorValue);
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public void ResetPlotLineRange(PlotLineViewModel line)
    {
        line.ResetRange();
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    public void SetPlotLineRange(PlotLineViewModel line, double min, double max)
    {
        line.SetRange(min, max);
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    // Always stores the plot lines it's displayed with, so even an older file gets them once it's saved again.
    private Recording CreateRecording() =>
        new(_dataVariables ?? new Dictionary<string, string>(), [.. _points], _runwayTrack.Runways.Count > 0 ? [.. _runwayTrack.Runways] : null, [.. ActivePlotLines]);

    /// <summary>Pages the visible window so <paramref name="timeSeconds"/> is in it, a little in from the left edge.</summary>
    private void KeepTimeVisible(double timeSeconds)
    {
        var start = TimeWindow.PageToKeepVisible(_viewStartSeconds, ViewWindowSeconds, timeSeconds, AutoScrollTriggerFraction, AutoScrollLeadFraction);
        if (start != _viewStartSeconds)
        {
            ScrollViewTo(start);
        }
    }

    private void ResetView(bool followLatest)
    {
        _viewStartSeconds = 0;
        _followLatest = followLatest;
        NotifyViewChanged();
    }

    private void NotifyViewChanged() =>
        OnPropertyChanged(nameof(DurationSeconds), nameof(ViewWindowSeconds), nameof(ViewScrollMaximum), nameof(ViewStartSeconds), nameof(CanScrollView), nameof(ViewRangeText));

    private void SetDataVariables(IReadOnlyDictionary<string, string>? variables)
    {
        _dataVariables = variables;
        foreach (var line in PlotLines)
        {
            line.UpdateAvailability(variables);
        }
    }

    private void RebuildPlotLines(IReadOnlyList<PlotLineSettings> lineSettings)
    {
        // Keep each line's visibility checkbox state across a settings change when its name is unchanged.
        var previousVisibility = PlotLines
            .GroupBy(line => line.Name)
            .ToDictionary(group => group.Key, group => group.First().IsVisible);

        foreach (var line in PlotLines)
        {
            line.PropertyChanged -= PlotLine_PropertyChanged;
        }

        PlotLines.Clear();
        foreach (var settings in lineSettings)
        {
            var line = new PlotLineViewModel(settings)
            {
                IsVisible = previousVisibility.GetValueOrDefault(settings.Name, true),
            };
            line.UpdateAvailability(_dataVariables);
            line.PropertyChanged += PlotLine_PropertyChanged;
            PlotLines.Add(line);
        }

        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void PlotLine_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlotLineViewModel.IsVisible))
        {
            GraphInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    private void ApplySettings(AppSettings settings, bool refreshJoysticks)
    {
        _settings = settings;

        if (refreshJoysticks)
        {
            _joystickInput.RefreshDevices(settings.GetJoystickDevices());
        }
        else
        {
            _joystickInput.AcquireDevices(settings.GetJoystickDevices());
        }

        _videoCaptureService.SimProcessName = settings.SimProcessName;
        _simConnectService.SetRecordedVariables(settings.GetRecordedSimVars());
        _recordedJoystickAxes = settings.GetRecordedJoystickAxes();
        // A displayed recording keeps its own plot lines; the defaults only apply when it has none.
        RebuildPlotLines(ActivePlotLines);

        if (settings.VideoRecordingEnabled && _simConnectService.IsConnected)
        {
            _videoCaptureService.EnsureInitialized();
        }

        OnPropertyChanged(nameof(AutoCaptureLabel));
    }

    private void SimConnectService_ConnectionStateChanged(object? sender, bool isConnected)
    {
        OnPropertyChanged(nameof(IsSimConnected), nameof(SimConnectStatusText));
        // No frames arrive while disconnected, so the last frame before the disconnect must not be compared with
        // the first one after it (e.g. in the air before a sim restart, on the ground after it).
        _flightEdges.Reset();
        _timer.Interval = isConnected ? ConnectedTickInterval : DisconnectedTickInterval;
        if (isConnected && _settings.VideoRecordingEnabled)
        {
            _videoCaptureService.EnsureInitialized();
        }
    }

    /// <summary>
    /// One sim frame: drives auto-capture and touchdown detection, airport lookups, and — while recording — becomes
    /// exactly one data point, stamped with the frame's receipt time on the video's clock.
    /// </summary>
    private void SimConnectService_FrameReceived(object? sender, SimFrame frame)
    {
        // Neither edge can fire on the first frame of a connection (the detector is reset on every connection change).
        var edges = _flightEdges.Update(frame.Position.HeightAglFeet, frame.Position.OnGround, _settings.AutoStartHeightFeet);
        var isTouchdownSim = edges.Touchdown;

        if (AutoCaptureEnabled)
        {
            if (!IsRecording)
            {
                if (edges.DescendedThroughThreshold)
                {
                    if (_autoStartSuspensions > 0)
                    {
                        AppLogger.WriteLine("Auto capture didn't start a recording: auto-start is paused (a settings dialog is open, or a recording is starting or stopping).");
                    }
                    else
                    {
                        // Can't ask mid-approach: unsaved plot line changes of the displayed recording are saved
                        // rather than lost.
                        SaveUnsavedChangesBeforeAutoStart();
                        StartRecording();
                    }
                }
            }
            else if (isTouchdownSim)
            {
                _groundContactTimeUtc ??= DateTime.UtcNow;
            }
        }

        LookUpAirportsIfDue(frame.Position, isTouchdownSim);

        if (IsRecording)
        {
            RecordFrame(frame, isTouchdownSim);
        }

        CheckAutoStop();
    }

    private void SaveUnsavedChangesBeforeAutoStart()
    {
        if (!HasUnsavedChanges)
        {
            return;
        }

        try
        {
            SaveRecording();
            AppLogger.WriteLine("Auto capture: saved the displayed recording's unsaved plot line changes before starting.");
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Auto capture: couldn't save the displayed recording's plot line changes ({ex.Message}); they're lost.");
        }
    }

    private void RecordFrame(SimFrame frame, bool isTouchdownSim)
    {
        if (frame.Timestamp < _startTimestamp)
        {
            return; // Received before the recording started (the frame that just auto-started it).
        }

        var elapsedSeconds = (double)(frame.Timestamp - _startTimestamp) / Stopwatch.Frequency;
        var values = new Dictionary<string, double>(frame.Values, StringComparer.OrdinalIgnoreCase);
        // Read at the frame's arrival, so stick and sim values of a point belong together.
        _joystickInput.ReadAxes(_recordedJoystickAxes, values);

        // TouchdownSim is always recorded, independent of which variables the plot lines use; so is the
        // position when the runway situation is enabled.
        var recordedPosition = _settings.RecordRunwaySituation ? frame.Position : null;
        var point = new DataPoint(elapsedSeconds, RecordedValues.From(_valueLayout, values), isTouchdownSim, recordedPosition);
        _points.Add(point);
        _journal?.Append(point);
        _hasPositionData |= recordedPosition is not null;
        if (recordedPosition is null || !AddNearbyRunwaysIfDue(recordedPosition))
        {
            _runwayTrack.Append(point);
        }

        LogRunwayTrackingChange();
        _graphDirty = true;
    }

    private void CheckAutoStop()
    {
        if (AutoCaptureEnabled && IsRecording && _groundContactTimeUtc is not null
            && DateTime.UtcNow - _groundContactTimeUtc.Value >= TimeSpan.FromSeconds(_settings.AutoStopDelayAfterTouchdownSeconds))
        {
            StopRecording();
        }
    }

    /// <summary>
    /// Marks a recording start/stop in progress until disposed. Both block the UI thread for a moment (starting and
    /// finalizing video capture), and a blocking wait there can pump window messages, so frames — and clicks — can be
    /// handled in the middle of one. Meanwhile auto-start is paused and the Start/Stop button is ignored, so no start
    /// or stop can run nested inside another (a start inside a stop would wipe the recording being saved).
    /// </summary>
    private IDisposable BeginRecordingTransition()
    {
        _recordingTransition = true;
        var suspension = SuspendAutoStart();
        return new TransitionEnd(this, suspension);
    }

    private sealed class TransitionEnd(MainViewModel owner, IDisposable suspension) : IDisposable
    {
        public void Dispose()
        {
            owner._recordingTransition = false;
            suspension.Dispose();
        }
    }

    private void StartRecording()
    {
        using var transition = BeginRecordingTransition();
        FlushDeferredSave();
        // The previous recording's video doesn't belong to this one (playing or scrubbing it would drive the cursor
        // over the live data); this recording's video is opened when it stops.
        SetIsVideoPlaying(false);
        SetVideoSource(null);
        // No frame may be recorded until the real start time is set at the end: starting video capture blocks this
        // thread, and a blocking wait on the UI thread can pump window messages — including SimConnect's — so frames
        // can be handled while this method is still running. RecordFrame skips frames stamped before the start.
        _startTimestamp = long.MaxValue;
        IsRecording = true;
        _points.Clear();
        _runwayTrack.Clear();
        _hasPositionData = false;
        _knownRunwayCountAtLastCheck = -1;
        SelectedPointIndex = null;
        _groundContactTimeUtc = null;
        // The recording takes a copy of the default plot lines (stored in its file); later edits of the defaults
        // don't change how it's displayed.
        _recordingPlotLines = _settings.PlotLines;
        _recordingFilePath = null;
        ForgetUnsavedState();
        RebuildPlotLines(ActivePlotLines);
        EnsureJoystickForRecording();
        var variables = GetLiveRecordingVariables();
        SetDataVariables(variables);
        _valueLayout = new RecordedValueLayout(variables.Keys);
        ResetView(followLatest: true);
        var recordingsFolder = EnsureRecordingsFolder();
        StartVideoCapture(recordingsFolder);
        // The data JSON is auto-saved on stop: as a sidecar next to the .mp4 when video is being
        // captured, otherwise (video disabled in settings, or capture failed to start) on its own.
        _recordingDataPath = _videoOutputPath is not null
            ? Path.ChangeExtension(_videoOutputPath, ".json")
            : VideoCaptureService.CreateOutputPath(recordingsFolder, ".json");
        _journal = RecordingJournalWriter.TryStart(_recordingDataPath, variables, _recordingPlotLines);
        _startTimestamp = Stopwatch.GetTimestamp();
        OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void StopRecording()
    {
        using var transition = BeginRecordingTransition();
        IsRecording = false;
        // Disarm the auto-stop timer; otherwise it stays expired and StopRecording() re-runs on every idle tick.
        _groundContactTimeUtc = null;
        var recordedPoints = _points.Count;
        StopVideoCapture();
        _graphDirty = false;
        NotifyViewChanged();
        OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
        GraphInvalidated?.Invoke(this, EventArgs.Empty);

        if (_recordingDataPath is not null && _points.Count > 0)
        {
            if (_hasPositionData && _simConnectService.HasPendingRunwayRequests)
            {
                // Finished in Tick() once the runway data arrives (or the wait runs out).
                AppLogger.WriteLine($"Recording stopped; waiting up to {RunwayDataSaveWait.TotalSeconds:0} s for pending runway data before saving.");
                _deferredSavePath = _recordingDataPath;
                _deferredSaveDeadlineUtc = DateTime.UtcNow + RunwayDataSaveWait;
            }
            else
            {
                SaveRecordingFile(_recordingDataPath);
            }
        }
        else
        {
            // Nothing recorded: nothing to recover either. But if points were recorded and are gone now, keep the
            // journal: it's the only copy left (recovered on the next start).
            if (recordedPoints > 0)
            {
                AppLogger.WriteLine($"Recording stopped with {recordedPoints} point(s) recorded but none left to save; keeping its journal for recovery.");
            }

            CompleteJournal(saved: recordedPoints == 0);
        }

        _recordingDataPath = null;
    }

    /// <summary>Writes a held-back auto-save now, with whatever runway data has arrived.</summary>
    private void FlushDeferredSave()
    {
        if (_deferredSavePath is not { } path)
        {
            return;
        }

        _deferredSavePath = null;
        AppLogger.WriteLine(_simConnectService.HasPendingRunwayRequests
            ? $"Saving without the runway data still pending; recording has {_runwayTrack.Runways.Count} runway(s)."
            : $"Runway data complete; recording has {_runwayTrack.Runways.Count} runway(s).");
        SaveRecordingFile(path);
    }

    /// <summary>
    /// Closes the live recording's journal: deleted once the recording is safely saved, otherwise kept so the next
    /// start recovers it.
    /// </summary>
    private void CompleteJournal(bool saved)
    {
        _journal?.Complete(delete: saved);
        _journal = null;
    }

    /// <summary>
    /// Adds runways the sim has delivered near <paramref name="sample"/> to the track (reassigning every point if any
    /// was new); true if it did. New runways keep arriving asynchronously after the airport lookups, so this runs
    /// when new ones arrived or once per <see cref="NearbyRunwayCheckInterval"/>, not on every frame.
    /// </summary>
    private bool AddNearbyRunwaysIfDue(PositionSample sample)
    {
        var knownCount = _simConnectService.KnownRunways.Count;
        if (knownCount == _knownRunwayCountAtLastCheck && Stopwatch.GetElapsedTime(_lastNearbyRunwayCheckTimestamp) < NearbyRunwayCheckInterval)
        {
            return false;
        }

        _knownRunwayCountAtLastCheck = knownCount;
        _lastNearbyRunwayCheckTimestamp = Stopwatch.GetTimestamp();
        return AddNearbyRunways(sample);
    }

    /// <summary>Adds the known runways near <paramref name="sample"/> to the track (and the journal); true if any was new.</summary>
    private bool AddNearbyRunways(PositionSample sample)
    {
        var added = _runwayTrack.AddNearbyRunways(_simConnectService.KnownRunways, sample, _points);
        if (added.Count == 0)
        {
            return false;
        }

        foreach (var runway in added)
        {
            _journal?.Append(runway);
        }

        AppLogger.WriteLine($"Recording runways updated: added {string.Join(", ", added.Select(runway => $"{runway.AirportIcao} {runway.PrimaryDesignator}/{runway.SecondaryDesignator}"))}; now {_runwayTrack.Runways.Count} runway(s), points reassigned.");
        return true;
    }

    /// <summary>
    /// Logs when the latest live point starts, changes or stops being about a runway end, with where the aircraft
    /// was in that runway's frame, to make the tracking decisions traceable in app.log.
    /// </summary>
    private void LogRunwayTrackingChange()
    {
        var assignments = _runwayTrack.Assignments;
        if (assignments.Count == 0 || _points[^1].Position is not { } sample)
        {
            return;
        }

        var current = assignments[^1];
        var previous = assignments.Count > 1 ? assignments[^2] : null;
        if (current == previous && assignments.Count > 1)
        {
            return;
        }

        var time = _points[^1].TimeSeconds;
        string Describe(RunwayEnd end)
        {
            var (along, cross) = end.Project(sample.Latitude, sample.Longitude);
            return $"{end.Name} (along {along:0} ft, {FormatSigned(cross)} ft cross, hdg diff {RunwayGeometry.AngleDifference(sample.HeadingTrue, end.HeadingTrue):0}°, {sample.HeightAglFeet:0} ft AGL)";
        }

        if (current is int currentIndex)
        {
            AppLogger.WriteLine($"t={time:0.0}s: tracking runway {Describe(_runwayTrack.Ends[currentIndex])}"
                + (previous is int previousIndex ? $", was {_runwayTrack.Ends[previousIndex].Name}" : ""));
        }
        else if (previous is int previousIndex)
        {
            AppLogger.WriteLine($"t={time:0.0}s: no longer tracking runway {Describe(_runwayTrack.Ends[previousIndex])}");
        }
    }

    private static string FormatSigned(double value) => value.ToString("+0;-0;0");

    /// <summary>
    /// While low enough, asks the sim for nearby airports every 30 s or after moving a few km — but not once the
    /// threshold is crossed or the aircraft touched down, until it climbs above the lookup height again (go-around).
    /// </summary>
    private void LookUpAirportsIfDue(PositionSample position, bool isTouchdownSim)
    {
        var lowEnough = _settings.RecordRunwaySituation && _simConnectService.IsConnected
            && position.HeightAglFeet <= _settings.AirportLookupMaxHeightFeet;
        if (position.HeightAglFeet > _settings.AirportLookupMaxHeightFeet)
        {
            _airportLookupLanded = false;
        }
        else if (lowEnough && !_airportLookupLanded && (isTouchdownSim || IsPastTrackedThreshold()))
        {
            _airportLookupLanded = true;
            AppLogger.WriteLine($"Runway search stopped for this landing: {(isTouchdownSim ? "touchdown" : "threshold crossed")}.");
        }

        var active = lowEnough && !_airportLookupLanded;
        if (active != _airportLookupActive)
        {
            _airportLookupActive = active;
            if (_settings.RecordRunwaySituation && (active || !lowEnough))
            {
                AppLogger.WriteLine(active
                    ? $"Runway search active: at {position.HeightAglFeet:0} ft AGL (lookups at or below {_settings.AirportLookupMaxHeightFeet:0} ft)."
                    : $"Runway search paused: at {position.HeightAglFeet:0} ft AGL (above {_settings.AirportLookupMaxHeightFeet:0} ft).");
            }
        }

        if (!active)
        {
            return;
        }

        // The periodic repeat is skipped while (nearly) stationary: the same spot yields the same airport list.
        var now = DateTime.UtcNow;
        var distance = _lastAirportLookupPosition is { } last
            ? RunwayGeometry.DistanceFeet(last.Latitude, last.Longitude, position.Latitude, position.Longitude)
            : double.PositiveInfinity;
        if (distance > AirportLookupDistanceFeet
            || (now - _lastAirportLookupUtc >= AirportLookupInterval && distance > AirportLookupMinRepeatDistanceFeet))
        {
            _simConnectService.RequestNearbyAirports();
            _lastAirportLookupUtc = now;
            _lastAirportLookupPosition = position;
        }
    }

    /// <summary>True if the latest recorded point is tracking a runway end and is past its landing threshold.</summary>
    private bool IsPastTrackedThreshold()
    {
        if (!IsRecording || _runwayTrack.Assignments is not [.., int endIndex] || _points[^1].Position is not { } sample)
        {
            return false;
        }

        return _runwayTrack.Ends[endIndex].Project(sample.Latitude, sample.Longitude).Along >= 0;
    }

    private void Reset()
    {
        FlushDeferredSave();
        _points.Clear();
        _runwayTrack.Clear();
        _hasPositionData = false;
        SelectedPointIndex = null;
        ResetView(followLatest: false);
        _recordingPlotLines = null;
        _recordingFilePath = null;
        ForgetUnsavedState();
        RebuildPlotLines(ActivePlotLines);
        SetDataVariables(null);
        SetVideoSource(null);
        SetIsVideoPlaying(false);
        OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Periodic work: connection upkeep (and receiving, as a fallback to the window message), the auto-stop timer,
    /// a stopped recording's deferred save, and redrawing what recorded frames changed — at most once per tick.
    /// </summary>
    private void Tick(object? sender, EventArgs e)
    {
        _simConnectService.Pump();
        CheckAutoStop();

        if (!IsRecording && _deferredSavePath is not null)
        {
            // Runway data arriving after the stop still belongs to the recording being saved.
            if (_points.LastOrDefault(point => point.Position is not null)?.Position is { } lastPosition && AddNearbyRunways(lastPosition))
            {
                GraphInvalidated?.Invoke(this, EventArgs.Empty);
            }

            if (!_simConnectService.HasPendingRunwayRequests || DateTime.UtcNow >= _deferredSaveDeadlineUtc)
            {
                FlushDeferredSave();
            }
        }

        if (_graphDirty)
        {
            _graphDirty = false;
            if (_followLatest)
            {
                _viewStartSeconds = ViewScrollMaximum;
            }

            NotifyViewChanged();
            OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
            GraphInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Turns journals left behind by a crash (in the recordings folder or next to the executable) into recordings;
    /// returns their paths. Runs at startup, before anything records.
    /// </summary>
    private List<string> RecoverJournals()
    {
        var recovered = new List<string>();
        var folders = new[] { _settings.GetRecordingsFolder(), AppContext.BaseDirectory }
            .Where(Directory.Exists)
            .Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            string[] journals;
            try
            {
                journals = Directory.GetFiles(folder, "*" + RecordingJournal.Extension);
            }
            catch (Exception ex)
            {
                AppLogger.WriteLine($"Couldn't look for unfinished recordings in {folder}: {ex.Message}");
                continue;
            }

            foreach (var journal in journals)
            {
                try
                {
                    if (RecordingJournal.Recover(journal) is { } path)
                    {
                        AppLogger.WriteLine($"Recovered an unfinished recording: {path}");
                        recovered.Add(path);
                    }
                    else
                    {
                        AppLogger.WriteLine($"Removed a leftover recording journal with nothing to recover (no data points, or already saved): {journal}");
                    }
                }
                catch (IOException ex) when (File.Exists(journal))
                {
                    // Typically still being written by another running instance of the app; left alone.
                    AppLogger.WriteLine($"Skipped the recording journal {journal}, it's in use: {ex.Message}");
                }
                catch (Exception ex)
                {
                    AppLogger.WriteLine($"Failed to recover the unfinished recording {journal}: {ex.Message}");
                }
            }
        }

        return recovered;
    }

    /// <summary>
    /// Re-checks the used game controllers right before a recording starts: re-enumerating picks a device back
    /// up if it was re-plugged since startup, and one that isn't attached isn't acquired, so its axes aren't
    /// recorded for the whole recording instead of stale/zero values from a lost device.
    /// </summary>
    private void EnsureJoystickForRecording()
    {
        var devices = _settings.GetJoystickDevices();
        if (devices.Count == 0)
        {
            return;
        }

        _joystickInput.RefreshDevices(devices);
        foreach (var device in devices.Where(device => !_joystickInput.IsAcquired(device)))
        {
            AppLogger.WriteLine($"Game controller '{device}' not present at recording start; its axes will not be recorded.");
        }
    }

    /// <summary>Header for a live recording: the configured simvars, plus the used axes of the devices that are present.</summary>
    private Dictionary<string, string> GetLiveRecordingVariables()
    {
        var variables = _settings.GetRecordedSimVars()
            .ToDictionary(variable => variable.RecordKey, variable => variable.Units ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var axis in _recordedJoystickAxes.Where(axis => _joystickInput.IsAcquired(axis.Device)))
        {
            variables[axis.RecordKey] = PlotVariable.JoystickUnits;
        }

        return variables;
    }

    /// <summary>
    /// The auto-save of a stopped recording. Its journal is closed first and deleted only after the save succeeded
    /// (kept for recovery if it didn't): so if the delete fails, the leftover journal is older than the saved
    /// recording, which is how recovery recognizes it as already saved.
    /// </summary>
    private void SaveRecordingFile(string filePath)
    {
        var journal = _journal;
        _journal = null;
        journal?.Complete(delete: false);

        try
        {
            CreateRecording().Save(filePath);
            _recordingFilePath = filePath;
            OnPropertyChanged(nameof(CanSave));
            AppLogger.WriteLine($"Recording data saved: {filePath} ({_points.Count} points)");
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Failed to save recording data ({ex.Message}); Save retries it, and its journal is kept (recovered on the next start if it isn't saved).");
            // Save (enabled because the recording isn't in a file) writes it here; the kept journal is deleted then.
            _unsavedRecordingPath = filePath;
            _keptJournalPath = journal?.Path;
            OnPropertyChanged(nameof(CanSave));
            return;
        }

        if (journal is not null)
        {
            try
            {
                File.Delete(journal.Path);
            }
            catch (Exception ex)
            {
                AppLogger.WriteLine($"Failed to delete the recording journal {journal.Path}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Creates the configured recordings folder if needed. If that fails (e.g. a removed drive), falls back to
    /// the executable's folder so the recording isn't lost.
    /// </summary>
    private string EnsureRecordingsFolder()
    {
        var folder = _settings.GetRecordingsFolder();
        try
        {
            Directory.CreateDirectory(folder);
            return folder;
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Recordings folder '{folder}' is unavailable ({ex.Message}); saving next to the executable instead.");
            return AppContext.BaseDirectory;
        }
    }

    private void StartVideoCapture(string recordingsFolder)
    {
        // Never carry a previous recording's path over: StartRecording derives the data JSON path from it,
        // so a stale value would make a recording whose video failed overwrite the previous recording's JSON.
        _videoOutputPath = null;

        // Retry the window lookup here too, not just on connect: MSFS may have opened its window after
        // SimConnect connected, or the process name may have just been changed in Settings.
        if (!_settings.VideoRecordingEnabled || !_videoCaptureService.EnsureInitialized())
        {
            return;
        }

        var outputPath = _videoCaptureService.Start(recordingsFolder, VideoFramesPerSecond);
        if (outputPath is not null)
        {
            _videoOutputPath = outputPath;
        }
    }

    private void StopVideoCapture()
    {
        if (!_videoCaptureService.IsRecording)
        {
            return;
        }

        var firstFrameTimestamp = _videoCaptureService.Stop();
        if (firstFrameTimestamp is long firstFrame)
        {
            AlignToVideo(firstFrame);
        }

        if (_videoOutputPath is not null)
        {
            OpenVideo(_videoOutputPath);
            _videoOutputPath = null;
        }
    }

    /// <summary>
    /// Shifts the recorded times so t=0 is the video's first frame (the video's own t=0) rather than the moment
    /// recording started, which comes earlier by however long the first captured frame took to arrive. Points
    /// from before the first frame have no video and are dropped. (The journal keeps the unshifted times; it's
    /// only used if the app crashes, when the video isn't finalized either.)
    /// </summary>
    /// <param name="firstFrameTimestamp">The first frame's capture time on the Stopwatch (QPC) clock.</param>
    private void AlignToVideo(long firstFrameTimestamp)
    {
        var offsetSeconds = (double)(firstFrameTimestamp - _startTimestamp) / Stopwatch.Frequency;
        if (_points.Count == 0 || offsetSeconds == 0)
        {
            return;
        }

        // A wrong timestamp could otherwise shift every point out of the recording.
        if (VideoAlignment.Align(_points, offsetSeconds) is not { } aligned)
        {
            AppLogger.WriteLine($"Recording data NOT aligned to the video: implausible offset of {offsetSeconds * 1000:0} ms; keeping the data's own times.");
            return;
        }

        _points.Clear();
        _points.AddRange(aligned);
        _runwayTrack.Reset([.. _runwayTrack.Runways], _points);
        SelectedPointIndex = null;
        ResetView(followLatest: false);
        AppLogger.WriteLine($"Recording data aligned to the video: shifted by {-offsetSeconds * 1000:0} ms.");
    }

    private void OpenVideo(string videoPath)
    {
        if (!File.Exists(videoPath))
        {
            return;
        }

        try
        {
            SetVideoSource(new Uri(videoPath, UriKind.Absolute));
            SelectNearestPointByTime(0, keepVisible: true);
            SetIsVideoPlaying(false);
        }
        catch (Exception ex)
        {
            SetVideoSource(null);
            SetIsVideoPlaying(false);
            AppLogger.WriteLine($"Failed to open captured video: {ex.Message}");
        }
    }

    private void SetVideoSource(Uri? value)
    {
        if (SetProperty(ref _videoSource, value, nameof(VideoSource)))
        {
            NotifyVideoCommandsCanExecuteChanged();
        }
    }

    private void SetIsVideoPlaying(bool value)
    {
        if (SetProperty(ref _isVideoPlaying, value, nameof(IsVideoPlaying)))
        {
            NotifyVideoCommandsCanExecuteChanged();
        }
    }

    private void NotifyVideoCommandsCanExecuteChanged()
    {
        OnPropertyChanged(nameof(CanPlayVideo), nameof(CanPauseVideo));
        _playVideoCommand.RaiseCanExecuteChanged();
        _pauseVideoCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        _timer.Stop();
        if (IsRecording)
        {
            StopRecording();
        }

        FlushDeferredSave();
        CompleteJournal(saved: false);

        _videoCaptureService.Dispose();
        _joystickInput.Dispose();
        _simConnectService.Dispose();
    }
}
