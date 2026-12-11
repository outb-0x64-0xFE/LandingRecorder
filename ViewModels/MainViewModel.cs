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
    private const int MaxPoints = 10000;

    private static readonly TimeSpan ConnectedTickInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan DisconnectedTickInterval = TimeSpan.FromSeconds(5);

    // Nearby airports are looked up (while low enough) this often, or sooner after moving this far.
    private static readonly TimeSpan AirportLookupInterval = TimeSpan.FromSeconds(30);
    private const double AirportLookupDistanceFeet = 3000 / RunwayGeometry.MetersPerFoot;
    private const double AirportLookupMinRepeatDistanceFeet = 300 / RunwayGeometry.MetersPerFoot;
    // How long the auto-save at stop waits for runway data still on its way.
    private static readonly TimeSpan RunwayDataSaveWait = TimeSpan.FromSeconds(2);
    private const double RunwayZoomFactor = 1.1;

    private readonly SimConnectService _simConnectService;
    private readonly JoystickInputService _joystickInput;
    private readonly VideoCaptureService _videoCaptureService;
    private readonly SettingsService _settingsService;
    private readonly DispatcherTimer _timer;
    private readonly List<DataPoint> _points = [];
    private readonly RelayCommand _playVideoCommand;
    private readonly RelayCommand _pauseVideoCommand;

    private AppSettings _settings = new();
    private IReadOnlyList<JoystickAxisRef> _recordedJoystickAxes = [];
    private bool _isRecording;
    private bool _autoCaptureEnabled = false;
    // Stopwatch (QPC) timestamp of data t=0: the same clock WGC stamps video frames with, see AlignToVideo.
    private long _startTimestamp;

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
    // A stopped recording's auto-save, held back briefly while runway data is still arriving.
    private string? _deferredSavePath;
    private DateTime _deferredSaveDeadlineUtc;

    // Variables (name -> units) present in the displayed data: the loaded file's header, or what the
    // current/last live recording captured. Null when there's no data. Drives each PlotLine's availability.
    private IReadOnlyDictionary<string, string>? _dataVariables;

    // Plot lines of the displayed recording (copied from the defaults at recording start, or stored in the loaded
    // file); null means none of its own (no data, or a file from before plot lines were stored): the defaults apply.
    private IReadOnlyList<PlotLineSettings>? _recordingPlotLines;
    // File the displayed recording was loaded from or last saved to; where edits of its plot lines are written.
    private string? _recordingFilePath;

    private double _previousHeightAboveGroundFeet = double.NaN;
    private bool? _previousSimOnGround;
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

        _timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher.CurrentDispatcher)
        {
            Interval = DisconnectedTickInterval
        };
        _timer.Tick += Tick;

        ToggleRecordingCommand = new RelayCommand(() =>
        {
            if (IsRecording)
            {
                StopRecording();
            }
            else
            {
                StartRecording();
            }
        });
        ResetCommand = new RelayCommand(Reset);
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
                OnPropertyChanged(nameof(RecordButtonLabel), nameof(StatusText), nameof(CanSave), nameof(CanLoad), nameof(CanOpenSettings), nameof(CanEditRecordingPlotLines));
            }
        }
    }

    public bool AutoCaptureEnabled
    {
        get => _autoCaptureEnabled;
        set => SetProperty(ref _autoCaptureEnabled, value);
    }

    public string AutoCaptureLabel =>
        $"Auto ({_settings.AutoStartHeightFeet:0.#}ft / +{_settings.AutoStopDelayAfterTouchdownSeconds:0.#}s)";

    public string RecordButtonLabel => IsRecording ? "Stop recording" : "Start recording";

    public string StatusText => IsRecording ? "Recording" : "Idle";

    public bool IsSimConnected => _simConnectService.IsConnected;

    public string SimConnectStatusText => IsSimConnected ? "SimConnect: connected" : "SimConnect: not connected";

    public bool CanSave => !IsRecording && _points.Count > 0;

    public bool CanLoad => !IsRecording;

    public bool CanOpenSettings => !IsRecording;

    /// <summary>Whether the plot lines of the displayed recording can be edited (there is one, and it isn't being recorded).</summary>
    public bool CanEditRecordingPlotLines => !IsRecording && _points.Count > 0;

    /// <summary>The plot lines the displayed data is drawn with: its own, or the defaults from settings.json.</summary>
    private IReadOnlyList<PlotLineSettings> ActivePlotLines => _recordingPlotLines ?? _settings.PlotLines;

    /// <summary>Folder the Load/Save dialogs open in: the configured recordings folder, if it exists.</summary>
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

    public void Initialize(IntPtr ownerWindowHandle)
    {
        ApplySettings(_settingsService.Load(), refreshJoysticks: true);
        _simConnectService.Connect(ownerWindowHandle);
        _timer.Start();
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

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

    public void SavePoints(string filePath)
    {
        CreateRecording().Save(filePath);
        _recordingFilePath = filePath;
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
    /// Makes <paramref name="lines"/> the displayed recording's plot lines and writes them into its file, if it has
    /// one; returns that file's path, or null when the recording isn't in a file yet (then it's saved with them).
    /// </summary>
    public string? ApplyRecordingPlotLines(IReadOnlyList<PlotLineSettings> lines)
    {
        if (!CanEditRecordingPlotLines)
        {
            throw new InvalidOperationException("There is no recording to edit.");
        }

        FlushDeferredSave();
        _recordingPlotLines = lines;
        RebuildPlotLines(ActivePlotLines);
        if (_recordingFilePath is null)
        {
            return null;
        }

        CreateRecording().Save(_recordingFilePath);
        AppLogger.WriteLine($"Recording plot lines saved: {_recordingFilePath}");
        return _recordingFilePath;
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
        _recordingPlotLines = recording.PlotLines;
        RebuildPlotLines(ActivePlotLines);
        if (_hasPositionData)
        {
            var tracked = _runwayTrack.Assignments.Where(end => end is not null).Distinct().Select(end => _runwayTrack.Ends[end!.Value].Name);
            AppLogger.WriteLine($"Loaded recording with {_runwayTrack.Runways.Count} runway(s); runway ends tracked: {string.Join(", ", tracked.DefaultIfEmpty("none"))}.");
        }

        SelectedPointIndex = null;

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

    public void SelectNearestPointByTime(double timeSeconds)
    {
        SelectedPointIndex = _points.Count == 0
            ? null
            : _points
                .Select((point, index) => (point, index))
                .MinBy(item => Math.Abs(item.point.TimeSeconds - timeSeconds))
                .index;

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
        _timer.Interval = isConnected ? ConnectedTickInterval : DisconnectedTickInterval;
        if (isConnected && _settings.VideoRecordingEnabled)
        {
            _videoCaptureService.EnsureInitialized();
        }
    }

    private void StartRecording()
    {
        FlushDeferredSave();
        IsRecording = true;
        _points.Clear();
        _runwayTrack.Clear();
        _hasPositionData = false;
        SelectedPointIndex = null;
        _groundContactTimeUtc = null;
        // The recording takes a copy of the default plot lines (stored in its file); later edits of the defaults
        // don't change how it's displayed.
        _recordingPlotLines = _settings.PlotLines;
        _recordingFilePath = null;
        RebuildPlotLines(ActivePlotLines);
        EnsureJoystickForRecording();
        SetDataVariables(GetLiveRecordingVariables());
        var recordingsFolder = EnsureRecordingsFolder();
        StartVideoCapture(recordingsFolder);
        // The data JSON is auto-saved on stop: as a sidecar next to the .mp4 when video is being
        // captured, otherwise (video disabled in settings, or capture failed to start) on its own.
        _recordingDataPath = _videoOutputPath is not null
            ? Path.ChangeExtension(_videoOutputPath, ".json")
            : VideoCaptureService.CreateOutputPath(recordingsFolder, ".json");
        _startTimestamp = Stopwatch.GetTimestamp();
        OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void StopRecording()
    {
        IsRecording = false;
        // Disarm the auto-stop timer; otherwise it stays expired and StopRecording() re-runs on every idle tick.
        _groundContactTimeUtc = null;
        StopVideoCapture();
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
    /// Adds runways the sim has delivered near <paramref name="sample"/> to the track (reassigning every point if any
    /// was new); true if it did. New runways keep arriving asynchronously after the airport lookups.
    /// </summary>
    private bool AddNearbyRunways(PositionSample sample)
    {
        var previous = _runwayTrack.Runways.ToList();
        if (!_runwayTrack.AddNearbyRunways(_simConnectService.KnownRunways, sample, _points))
        {
            return false;
        }

        var added = _runwayTrack.Runways.Except(previous).Select(runway => $"{runway.AirportIcao} {runway.PrimaryDesignator}/{runway.SecondaryDesignator}");
        AppLogger.WriteLine($"Recording runways updated: added {string.Join(", ", added)}; now {_runwayTrack.Runways.Count} runway(s), points reassigned.");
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
    private void LookUpAirportsIfDue(PositionSample? position, bool isTouchdownSim)
    {
        var lowEnough = _settings.RecordRunwaySituation && _simConnectService.IsConnected && position is not null
            && position.HeightAglFeet <= _settings.AirportLookupMaxHeightFeet;
        if (position is not null && position.HeightAglFeet > _settings.AirportLookupMaxHeightFeet)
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
            if (_settings.RecordRunwaySituation && position is not null && (active || !lowEnough))
            {
                AppLogger.WriteLine(active
                    ? $"Runway search active: at {position.HeightAglFeet:0} ft AGL (lookups at or below {_settings.AirportLookupMaxHeightFeet:0} ft)."
                    : $"Runway search paused: at {position.HeightAglFeet:0} ft AGL (above {_settings.AirportLookupMaxHeightFeet:0} ft).");
            }
        }

        if (!active || position is null)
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
        _recordingPlotLines = null;
        _recordingFilePath = null;
        RebuildPlotLines(ActivePlotLines);
        SetDataVariables(null);
        SetVideoSource(null);
        SetIsVideoPlaying(false);
        OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
        GraphInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void Tick(object? sender, EventArgs e)
    {
        _simConnectService.Pump();
        // NaN/null until the sim has delivered a sample on the current connection, so the first sample after a
        // (re)connect can never look like a descent through the start height or a touchdown.
        var heightAboveGroundFeet = _simConnectService.HeightAboveGroundFeet;
        var simOnGround = _simConnectService.SimOnGround;

        var isTouchdownSim = _previousSimOnGround == false && simOnGround == true;
        // Only redraw when the displayed data changed: a full redraw rebuilds every shape and re-evaluates
        // every point, too expensive to repeat each 16ms tick while just viewing a recording next to the sim.
        var dataChanged = false;

        if (AutoCaptureEnabled)
        {
            if (!IsRecording)
            {
                if (!double.IsNaN(_previousHeightAboveGroundFeet) && _previousHeightAboveGroundFeet > _settings.AutoStartHeightFeet
                    && heightAboveGroundFeet <= _settings.AutoStartHeightFeet)
                {
                    StartRecording();
                    dataChanged = true;
                }
            }
            else if (isTouchdownSim)
            {
                _groundContactTimeUtc ??= DateTime.UtcNow;
            }

            if (_groundContactTimeUtc is not null
                && DateTime.UtcNow - _groundContactTimeUtc.Value >= TimeSpan.FromSeconds(_settings.AutoStopDelayAfterTouchdownSeconds))
            {
                StopRecording();
                dataChanged = true;
            }
        }

        var position = _simConnectService.LatestPosition;
        LookUpAirportsIfDue(position, isTouchdownSim);

        if (IsRecording)
        {
            var elapsedSeconds = Stopwatch.GetElapsedTime(_startTimestamp).TotalSeconds;
            var values = _simConnectService.GetRecordedValuesSnapshot();
            _joystickInput.ReadAxes(_recordedJoystickAxes, values);

            // TouchdownSim is always recorded, independent of which variables the plot lines use; so is the
            // position when the runway situation is enabled.
            var recordedPosition = _settings.RecordRunwaySituation ? position : null;
            var point = new DataPoint(elapsedSeconds, values, isTouchdownSim, recordedPosition);
            _points.Add(point);
            _hasPositionData |= recordedPosition is not null;
            if (recordedPosition is null || !AddNearbyRunways(recordedPosition))
            {
                _runwayTrack.Append(point);
            }

            LogRunwayTrackingChange();

            // Only a live recording is capped; a loaded recording is shown as is.
            if (_points.Count > MaxPoints)
            {
                _points.RemoveAt(1);
                _runwayTrack.RemoveAt(1);
            }

            dataChanged = true;
        }
        else if (_deferredSavePath is not null)
        {
            // Runway data arriving after the stop still belongs to the recording being saved.
            if (_points.LastOrDefault(point => point.Position is not null)?.Position is { } lastPosition)
            {
                dataChanged |= AddNearbyRunways(lastPosition);
            }

            if (!_simConnectService.HasPendingRunwayRequests || DateTime.UtcNow >= _deferredSaveDeadlineUtc)
            {
                FlushDeferredSave();
            }
        }

        _previousHeightAboveGroundFeet = heightAboveGroundFeet;
        _previousSimOnGround = simOnGround;

        if (dataChanged)
        {
            OnPropertyChanged(nameof(CanSave), nameof(CanEditRecordingPlotLines));
            GraphInvalidated?.Invoke(this, EventArgs.Empty);
        }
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

    private void SaveRecordingFile(string filePath)
    {
        try
        {
            CreateRecording().Save(filePath);
            _recordingFilePath = filePath;
            AppLogger.WriteLine($"Recording data saved: {filePath}");
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Failed to save recording data: {ex.Message}");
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

        var outputPath = _videoCaptureService.Start(recordingsFolder, 60);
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
    /// from before the first frame have no video and are dropped.
    /// </summary>
    /// <param name="firstFrameTimestamp">The first frame's capture time on the Stopwatch (QPC) clock.</param>
    private void AlignToVideo(long firstFrameTimestamp)
    {
        var offsetSeconds = (double)(firstFrameTimestamp - _startTimestamp) / Stopwatch.Frequency;
        if (_points.Count == 0 || offsetSeconds == 0)
        {
            return;
        }

        var aligned = _points
            .Select(point => point with { TimeSeconds = point.TimeSeconds - offsetSeconds })
            .Where(point => point.TimeSeconds >= 0)
            .ToList();
        _points.Clear();
        _points.AddRange(aligned);
        _runwayTrack.Reset([.. _runwayTrack.Runways], _points);
        SelectedPointIndex = null;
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
            SelectNearestPointByTime(0);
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

        _videoCaptureService.Dispose();
        _joystickInput.Dispose();
        _simConnectService.Dispose();
    }
}
