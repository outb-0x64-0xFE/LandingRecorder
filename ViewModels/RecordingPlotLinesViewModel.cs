using System.Windows.Input;
using LandingRecorder.Models;
using LandingRecorder.Mvvm;

namespace LandingRecorder.ViewModels;

/// <summary>
/// Editable working copy of the displayed recording's plot lines for the recording plot lines window. Like
/// <see cref="SettingsViewModel"/>, nothing touches the app until OK: the caller then passes <see cref="ToSettings"/>
/// to <c>MainViewModel.ApplyRecordingPlotLines</c>. Formulas and display settings are free, but variables can only be
/// picked from what's recorded in the data (a restricted <see cref="VariableCatalog"/>: its simvars with their units,
/// its devices and their axes; the recording may come from another PC), which is also listed for reference.
/// </summary>
public sealed class RecordingPlotLinesViewModel : ObservableObject
{
    private readonly IReadOnlyList<PlotLineSettings> _defaultLines;
    private string? _errorText;
    private string? _statusText;

    /// <param name="lines">The lines the recording is displayed with now.</param>
    /// <param name="defaultLines">The default plot lines from settings.json, for "Use default plot lines".</param>
    /// <param name="usesDefaults">True when the recording has no lines of its own and <paramref name="lines"/> are the defaults.</param>
    /// <param name="recordedVariables">The recording's header (name → units) of variables that have data.</param>
    /// <param name="fileName">The recording's file name, or null if it isn't saved to a file yet.</param>
    public RecordingPlotLinesViewModel(
        IReadOnlyList<PlotLineSettings> lines,
        IReadOnlyList<PlotLineSettings> defaultLines,
        bool usesDefaults,
        IReadOnlyDictionary<string, string> recordedVariables,
        string? fileName)
    {
        _defaultLines = defaultLines;
        // Restricted: variables can only be picked from what the recording contains.
        PlotLinesEditor = new PlotLinesEditorViewModel(lines, VariableCatalog.FromRecording(recordedVariables));
        PlotLinesEditor.Changed += (_, _) => Validate();

        Title = fileName is null ? "Plot lines of this recording" : $"Plot lines of {fileName}";
        Note = (usesDefaults
                ? "This recording was made before plot lines were stored in recordings, so it's shown with the default plot lines. "
                : "")
            + (fileName is null
                ? "OK applies the lines; they're stored in the file when the recording is saved."
                : "OK stores the lines in the recording file. The default plot lines in Settings don't change.");
        RecordedVariables = DescribeRecordedVariables(recordedVariables);

        UseDefaultsCommand = new RelayCommand(() =>
        {
            PlotLinesEditor.ReplaceLines(_defaultLines);
            StatusText = "Replaced with the default plot lines from Settings (press OK to keep them).";
        });

        Validate();
    }

    public string Title { get; }

    public string Note { get; }

    /// <summary>What the recording contains, e.g. "PLANE PITCH DEGREES [degrees]" or "T.16000M: X, Y" (one entry per device).</summary>
    public IReadOnlyList<string> RecordedVariables { get; }

    public PlotLinesEditorViewModel PlotLinesEditor { get; }

    public ICommand UseDefaultsCommand { get; }

    /// <summary>Feedback for the window's extra actions (use/save defaults).</summary>
    public string? StatusText
    {
        get => _statusText;
        set => SetProperty(ref _statusText, value);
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

    /// <summary>Only valid while <see cref="IsValid"/>.</summary>
    public IReadOnlyList<PlotLineSettings> ToSettings()
    {
        if (!IsValid)
        {
            throw new InvalidOperationException(ErrorText);
        }

        return PlotLinesEditor.ToSettings();
    }

    private void Validate() => ErrorText = PlotLinesEditor.Validate();

    private static IReadOnlyList<string> DescribeRecordedVariables(IReadOnlyDictionary<string, string> variables)
    {
        var result = new List<string>();
        var deviceAxes = new Dictionary<string, List<JoystickAxis>>();
        var legacyAxes = new List<JoystickAxis>();
        foreach (var name in variables.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!PlotVariable.TryParseJoystickRecordKey(name, out var axis, out var device))
            {
                result.Add($"{name} [{variables[name]}]");
            }
            else if (device is null)
            {
                legacyAxes.Add(axis);
            }
            else
            {
                if (!deviceAxes.TryGetValue(device, out var axes))
                {
                    deviceAxes[device] = axes = [];
                }

                axes.Add(axis);
            }
        }

        result.AddRange(deviceAxes.Select(pair => $"{pair.Key}: {FormatAxes(pair.Value)}"));
        if (legacyAxes.Count > 0)
        {
            // Old recordings didn't store the device; a joystick variable with any device reads these.
            result.Add($"Joystick (device not recorded): {FormatAxes(legacyAxes)}");
        }

        return result;
    }

    private static string FormatAxes(IEnumerable<JoystickAxis> axes) =>
        string.Join(", ", axes.Order().Select(PlotVariable.AxisDisplayName));
}
