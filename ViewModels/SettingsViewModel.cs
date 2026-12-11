using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows.Input;
using LandingRecorder.Models;
using LandingRecorder.Mvvm;

namespace LandingRecorder.ViewModels;

/// <summary>
/// Editable working copy of <see cref="AppSettings"/> for the Settings window. Nothing here touches the
/// live app: the caller reads <see cref="ToSettings"/> only when the dialog is confirmed with OK, so
/// Cancel discards edits simply by dropping this instance.
/// Numeric fields are bound as strings so invalid input can be reported instead of silently reverted.
/// </summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _original;
    private readonly VariableCatalog _catalog;
    private bool _videoRecordingEnabled;
    private string _simProcessName;
    private string _autoStartHeightText;
    private string _autoStopDelayText;
    private string _recordingsFolder;
    private bool _recordRunwaySituation;
    private string _airportLookupHeightText;
    private int _aimingPointStandardIndex;
    private string _aimingPointFixedText;
    private string _touchdownZoneLengthText;
    private string _runwayMarginBeforeText;
    private string _runwayMarginAfterText;
    private string? _errorText;

    /// <param name="catalog">The game controllers to offer (a free catalog); refreshed here, and again by <see cref="RefreshDevicesCommand"/>.</param>
    public SettingsViewModel(AppSettings current, VariableCatalog catalog)
    {
        _original = current;
        _catalog = catalog;
        _catalog.Refresh();
        UpdateDeviceSummaries();

        _videoRecordingEnabled = current.VideoRecordingEnabled;
        _simProcessName = current.SimProcessName;
        _autoStartHeightText = Format(current.AutoStartHeightFeet);
        _autoStopDelayText = Format(current.AutoStopDelayAfterTouchdownSeconds);
        _recordingsFolder = current.GetRecordingsFolder();
        _recordRunwaySituation = current.RecordRunwaySituation;
        _airportLookupHeightText = Format(current.AirportLookupMaxHeightFeet);
        _aimingPointStandardIndex = (int)current.AimingPointStandard;
        _aimingPointFixedText = Format(current.AimingPointFixedFeet);
        _touchdownZoneLengthText = Format(current.TouchdownZoneLengthFeet);
        _runwayMarginBeforeText = Format(current.RunwayViewMarginBeforeFeet);
        _runwayMarginAfterText = Format(current.RunwayViewMarginAfterFeet);

        PlotLinesEditor = new PlotLinesEditorViewModel(current.PlotLines, _catalog);
        PlotLinesEditor.Changed += (_, _) => Validate();
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);

        Validate();
    }

    // --- Plot lines ---
    /// <summary>The default plot lines: copied into each new recording, and used for recordings that have none stored.</summary>
    public PlotLinesEditorViewModel PlotLinesEditor { get; }

    // --- Game controllers ---
    /// <summary>One line per attached game controller with the axes it was detected to have, e.g. "T.16000M: X, Y, Slider 1".</summary>
    public ObservableCollection<string> DeviceSummaries { get; } = [];

    public bool HasNoDevices => DeviceSummaries.Count == 0;

    public ICommand RefreshDevicesCommand { get; }

    /// <summary>Re-enumerates the game controllers and updates the overview and every variable row's pickers.</summary>
    private void RefreshDevices()
    {
        _catalog.Refresh();
        UpdateDeviceSummaries();
        PlotLinesEditor.RefreshDevices();
    }

    private void UpdateDeviceSummaries()
    {
        DeviceSummaries.Clear();
        foreach (var device in _catalog.Devices)
        {
            var axes = _catalog.AxesOf(device);
            DeviceSummaries.Add(axes.Count == 0
                ? $"{device}: no axes"
                : $"{device}: {string.Join(", ", axes.Select(PlotVariable.AxisDisplayName))}");
        }

        OnPropertyChanged(nameof(HasNoDevices));
    }

    public bool VideoRecordingEnabled
    {
        get => _videoRecordingEnabled;
        set { if (SetProperty(ref _videoRecordingEnabled, value)) Validate(); }
    }

    public string SimProcessName
    {
        get => _simProcessName;
        set { if (SetProperty(ref _simProcessName, value)) Validate(); }
    }

    public string AutoStartHeightText
    {
        get => _autoStartHeightText;
        set { if (SetProperty(ref _autoStartHeightText, value)) Validate(); }
    }

    public string AutoStopDelayText
    {
        get => _autoStopDelayText;
        set { if (SetProperty(ref _autoStopDelayText, value)) Validate(); }
    }

    /// <summary>Shown resolved (the executable's folder when unset); empty also means the executable's folder.</summary>
    public string RecordingsFolder
    {
        get => _recordingsFolder;
        set { if (SetProperty(ref _recordingsFolder, value)) Validate(); }
    }

    // --- Runway situation ---
    /// <summary>Display texts for <see cref="AimingPointStandard"/>, in enum order.</summary>
    public static IReadOnlyList<string> AimingPointStandardOptions { get; } =
        ["Auto (ICAO, by runway length)", "FAA (1000 ft)", "Fixed distance"];

    public bool RecordRunwaySituation
    {
        get => _recordRunwaySituation;
        set { if (SetProperty(ref _recordRunwaySituation, value)) Validate(); }
    }

    public string AirportLookupHeightText
    {
        get => _airportLookupHeightText;
        set { if (SetProperty(ref _airportLookupHeightText, value)) Validate(); }
    }

    public int AimingPointStandardIndex
    {
        get => _aimingPointStandardIndex;
        set
        {
            if (SetProperty(ref _aimingPointStandardIndex, value))
            {
                OnPropertyChanged(nameof(IsAimingPointFixed));
                Validate();
            }
        }
    }

    public bool IsAimingPointFixed => AimingPointStandardIndex == (int)AimingPointStandard.Fixed;

    public string AimingPointFixedText
    {
        get => _aimingPointFixedText;
        set { if (SetProperty(ref _aimingPointFixedText, value)) Validate(); }
    }

    public string TouchdownZoneLengthText
    {
        get => _touchdownZoneLengthText;
        set { if (SetProperty(ref _touchdownZoneLengthText, value)) Validate(); }
    }

    public string RunwayMarginBeforeText
    {
        get => _runwayMarginBeforeText;
        set { if (SetProperty(ref _runwayMarginBeforeText, value)) Validate(); }
    }

    public string RunwayMarginAfterText
    {
        get => _runwayMarginAfterText;
        set { if (SetProperty(ref _runwayMarginAfterText, value)) Validate(); }
    }

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (SetProperty(ref _errorText, value))
            {
                OnPropertyChanged(nameof(IsValid));
            }
        }
    }

    public bool IsValid => ErrorText is null;

    public AppSettings ToSettings()
    {
        if (!IsValid)
        {
            throw new InvalidOperationException(ErrorText);
        }

        return _original with
        {
            VideoRecordingEnabled = VideoRecordingEnabled,
            SimProcessName = SimProcessName.Trim(),
            AutoStartHeightFeet = Parse(AutoStartHeightText),
            AutoStopDelayAfterTouchdownSeconds = Parse(AutoStopDelayText),
            RecordingsFolder = ToStoredRecordingsFolder(RecordingsFolder),
            RecordRunwaySituation = RecordRunwaySituation,
            AirportLookupMaxHeightFeet = Parse(AirportLookupHeightText),
            AimingPointStandard = (AimingPointStandard)AimingPointStandardIndex,
            AimingPointFixedFeet = Parse(AimingPointFixedText),
            TouchdownZoneLengthFeet = Parse(TouchdownZoneLengthText),
            RunwayViewMarginBeforeFeet = Parse(RunwayMarginBeforeText),
            RunwayViewMarginAfterFeet = Parse(RunwayMarginAfterText),
            PlotLines = PlotLinesEditor.ToSettings(),
        };
    }

    private void Validate()
    {
        ErrorText =
            VideoRecordingEnabled && string.IsNullOrWhiteSpace(SimProcessName)
                ? "MSFS process name is required when video recording is enabled."
            : !TryParse(AutoStartHeightText, out var height) || height <= 0
                ? "Start height must be a positive number of feet."
            : !TryParse(AutoStopDelayText, out var delay) || delay < 0
                ? "Stop delay must be zero or a positive number of seconds."
            : !string.IsNullOrWhiteSpace(RecordingsFolder) && !IsValidFolderPath(RecordingsFolder.Trim())
                ? "Recordings folder must be a full path, e.g. D:\\Recordings."
            : !TryParse(AirportLookupHeightText, out var lookupHeight) || lookupHeight <= 0
                ? "Airport lookup height must be a positive number of feet."
            : !TryParse(AimingPointFixedText, out var aimingPoint) || aimingPoint < 0
                ? "Aiming point distance must be zero or a positive number of feet."
            : !TryParse(TouchdownZoneLengthText, out var touchdownZone) || touchdownZone <= 0
                ? "Touchdown zone length must be a positive number of feet."
            : !TryParse(RunwayMarginBeforeText, out var marginBefore) || marginBefore < 0
                || !TryParse(RunwayMarginAfterText, out var marginAfter) || marginAfter < 0
                ? "Runway view margins must be zero or a positive number of feet."
            : PlotLinesEditor.Validate();
    }

    private static bool IsValidFolderPath(string path) =>
        Path.IsPathFullyQualified(path) && path.IndexOfAny(Path.GetInvalidPathChars()) < 0;

    /// <summary>The executable's folder (or empty) is stored as unset, so it keeps following the app if it's moved.</summary>
    private static string? ToStoredRecordingsFolder(string folder)
    {
        folder = folder.Trim();
        return folder.Length == 0 || string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)
            ? null
            : folder;
    }

    private static string Format(double value) => value.ToString(CultureInfo.CurrentCulture);

    private static bool TryParse(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value);

    private static double Parse(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.CurrentCulture);
}
