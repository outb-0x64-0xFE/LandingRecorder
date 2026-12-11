using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Input;
using LandingRecorder.Formulas;
using LandingRecorder.Models;
using LandingRecorder.Mvvm;

namespace LandingRecorder.ViewModels;

/// <summary>A simvar as recorded (name + the units it was recorded in), offered by a restricted <see cref="VariableCatalog"/>.</summary>
public sealed record RecordedSimVar(string Name, string Units)
{
    /// <summary>Picker key: name and units together, since a variable is defined by both.</summary>
    public string Key => SimVarKey(Name, Units);

    public static string SimVarKey(string name, string units) => $"{name.Trim()}\n{units.Trim()}";
}

/// <summary>
/// What the variable rows' pickers offer, shared by all rows of an editor:
/// - Free (Settings, the default plot lines): any simvar typed in, and the attached game controllers with the
///   axes each one has (<see cref="Refresh"/> re-enumerates on opening and on the Refresh button).
/// - Restricted (<see cref="FromRecording"/>, a recording's plot lines): only what the recording contains — its
///   simvars with their recorded units, its devices and only their recorded axes — since a line can't show
///   anything else. Axes of an older recording that stored no device are offered under the "no device" entry,
///   which is exactly what a variable without a device reads (its record key is the bare legacy key, e.g. "JoyY").
/// </summary>
/// <param name="missingDeviceText">How a saved device that isn't in <see cref="Devices"/> is labeled, e.g. "not connected".</param>
public sealed class VariableCatalog(
    Func<IReadOnlyList<string>> enumerateDevices,
    Func<string?, IReadOnlyList<JoystickAxis>> getAvailableAxes,
    string missingDeviceText = "not connected")
{
    private Dictionary<string, IReadOnlyList<JoystickAxis>> _axesByDevice = [];

    public string MissingDeviceText { get; } = missingDeviceText;

    /// <summary>True when variables can only be picked from what's listed here (a recording's plot lines).</summary>
    public bool IsRestricted { get; private init; }

    /// <summary>Recorded simvars to pick from (restricted only).</summary>
    public IReadOnlyList<RecordedSimVar> SimVars { get; private init; } = [];

    /// <summary>Axes recorded without a device (restricted only, older recordings).</summary>
    public IReadOnlyList<JoystickAxis> LegacyAxes { get; private init; } = [];

    /// <summary>Label of the "no device" entry of the device pickers.</summary>
    public string NoDeviceLabel => LegacyAxes.Count > 0 ? "Joystick (device not recorded)" : "(none)";

    /// <summary>A restricted catalog of what a recording's header (name → units) contains.</summary>
    public static VariableCatalog FromRecording(IReadOnlyDictionary<string, string> recordedVariables)
    {
        var simVars = new List<RecordedSimVar>();
        var legacyAxes = new List<JoystickAxis>();
        var byDevice = new Dictionary<string, List<JoystickAxis>>();
        foreach (var (name, units) in recordedVariables.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!PlotVariable.TryParseJoystickRecordKey(name, out var axis, out var device))
            {
                simVars.Add(new RecordedSimVar(name, units));
            }
            else if (device is null)
            {
                legacyAxes.Add(axis);
            }
            else
            {
                if (!byDevice.TryGetValue(device, out var axes))
                {
                    byDevice[device] = axes = [];
                }

                axes.Add(axis);
            }
        }

        var catalog = new VariableCatalog(
            () => [.. byDevice.Keys],
            device => device is not null && byDevice.TryGetValue(device, out var axes) ? axes.Order().ToList() : [],
            "not in recording")
        {
            IsRestricted = true,
            SimVars = simVars,
            LegacyAxes = [.. legacyAxes.Order()],
        };
        catalog.Refresh();
        return catalog;
    }

    /// <summary>Devices offered: the attached ones, or (restricted) the recorded ones.</summary>
    public IReadOnlyList<string> Devices { get; private set; } = [];

    public void Refresh()
    {
        Devices = enumerateDevices();
        // Queried once per refresh: for a device that isn't acquired, each query opens it briefly.
        _axesByDevice = Devices.ToDictionary(device => device, device => getAvailableAxes(device));
    }

    public bool IsAttached(string? device) => device is not null && _axesByDevice.ContainsKey(device);

    /// <summary>
    /// Axes of an offered device; empty for one that isn't offered. For no device, the legacy axes of a
    /// restricted catalog (else empty).
    /// </summary>
    public IReadOnlyList<JoystickAxis> AxesOf(string? device) =>
        device is null ? LegacyAxes
        : _axesByDevice.TryGetValue(device, out var axes) ? axes : [];
}

/// <summary>One entry of a row's simvar picker (restricted catalogs); <see cref="Key"/> per <see cref="RecordedSimVar.Key"/>.</summary>
public sealed record SimVarOption(string Key, string Label);

/// <summary>One entry of a variable row's device picker; <see cref="Key"/> "" stands for "none".</summary>
public sealed class JoystickDeviceOption(string key, string missingText, string noneLabel) : ObservableObject
{
    private bool _isAttached;

    public string Key { get; } = key;

    public bool IsAttached
    {
        get => _isAttached;
        set
        {
            if (SetProperty(ref _isAttached, value))
            {
                OnPropertyChanged(nameof(Label));
            }
        }
    }

    public string Label => Key.Length == 0 ? noneLabel : IsAttached ? Key : $"{Key} ({missingText})";
}

/// <summary>
/// One entry of a variable row's axis picker. Each row owns a fixed list of all standard axes and only updates
/// <see cref="IsAvailable"/> when its device (or the device list) changes — never rebuilding the list, which would
/// make the bound ComboBox drop (and write back) its selection. Axes the row's device doesn't have stay listed
/// but disabled, so a saved choice survives an unplugged device.
/// </summary>
public sealed class JoystickAxisOption(JoystickAxis axis, string unavailableText) : ObservableObject
{
    private bool _isAvailable = true;

    public JoystickAxis Axis { get; } = axis;

    public bool IsAvailable
    {
        get => _isAvailable;
        set
        {
            if (SetProperty(ref _isAvailable, value))
            {
                OnPropertyChanged(nameof(Label));
            }
        }
    }

    public string Label => IsAvailable
        ? PlotVariable.AxisDisplayName(Axis)
        : $"{PlotVariable.AxisDisplayName(Axis)} ({unavailableText})";
}

/// <summary>
/// Editable row for one variable (x1..xN) of a plot line: a simvar (name + units) or an axis of a game
/// controller (device + axis).
/// </summary>
public sealed class VariableEditorViewModel : ObservableObject
{
    public static IReadOnlyList<string> SourceOptions { get; } = ["SimVar", "Joystick axis"];

    public static IReadOnlyList<string> ScaleOptions { get; } = ["Percent", "Degrees"];

    private readonly VariableCatalog _catalog;
    private string _label = "";
    private int _sourceIndex;
    private string _name;
    private string _units;
    private string? _device;
    private JoystickAxis _axis;
    private int _scaleIndex;
    private string _maxDeflectionText;

    public VariableEditorViewModel(PlotVariable variable, VariableCatalog catalog, Action<VariableEditorViewModel> remove)
    {
        _catalog = catalog;
        _sourceIndex = variable.IsJoystickAxis ? 1 : 0;
        _name = variable.Name ?? "";
        _units = variable.Units ?? "";
        _device = variable.Device;
        _axis = variable.Axis ?? JoystickAxis.Y;
        _scaleIndex = variable.Scale == AxisScale.Degrees ? 1 : 0;
        _maxDeflectionText = (variable.MaxDeflectionDeg ?? PlotVariable.DefaultMaxDeflectionDeg).ToString(CultureInfo.CurrentCulture);
        var unavailableAxisText = catalog.IsRestricted ? "not recorded" : "not on device";
        AxisOptions = Enum.GetValues<JoystickAxis>().Select(axis => new JoystickAxisOption(axis, unavailableAxisText)).ToList();
        DeviceOptions.Add(new JoystickDeviceOption("", _catalog.MissingDeviceText, _catalog.NoDeviceLabel));
        RefreshDevices();

        // Fixed per row (never rebuilt, like the other pickers): the recorded simvars, plus this row's own simvar
        // if it isn't one of them, so opening the window doesn't silently change it.
        SimVarOptions = catalog.SimVars.Select(simVar => new SimVarOption(simVar.Key, $"{simVar.Name} [{simVar.Units}]")).ToList();
        if (catalog.IsRestricted && Name.Trim().Length > 0 && SimVarOptions.All(option => option.Key != SimVarKey))
        {
            SimVarOptions = [.. SimVarOptions, new SimVarOption(SimVarKey, $"{Name} [{Units}] (not in recording)")];
        }

        RemoveCommand = new RelayCommand(() => remove(this));
    }

    /// <summary>True when variables can only be picked from the recording (see <see cref="VariableCatalog.IsRestricted"/>).</summary>
    public bool IsRestricted => _catalog.IsRestricted;

    /// <summary>The simvar name/units text boxes (free catalogs).</summary>
    public bool ShowSimVarText => IsSimVar && !IsRestricted;

    /// <summary>The recorded-simvar picker instead of the text boxes (restricted catalogs).</summary>
    public bool ShowSimVarPicker => IsSimVar && IsRestricted;

    /// <summary>Recorded simvars with their units (restricted catalogs).</summary>
    public IReadOnlyList<SimVarOption> SimVarOptions { get; }

    /// <summary>The picked simvar as name + units (see <see cref="RecordedSimVar.Key"/>); setting it sets both.</summary>
    public string SimVarKey
    {
        get => RecordedSimVar.SimVarKey(Name, Units);
        set
        {
            var parts = (value ?? "").Split('\n');
            if (parts.Length == 2 && value != SimVarKey)
            {
                Name = parts[0];
                Units = parts[1];
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Formula label for this row's position, e.g. "x1".</summary>
    public string Label
    {
        get => _label;
        set => SetProperty(ref _label, value);
    }

    /// <summary>0 = SimVar, 1 = Joystick axis (index into <see cref="SourceOptions"/>).</summary>
    public int SourceIndex
    {
        get => _sourceIndex;
        set
        {
            if (SetProperty(ref _sourceIndex, value))
            {
                OnPropertyChanged(nameof(IsSimVar), nameof(IsJoystickAxis), nameof(ShowPercentRange), nameof(ShowMaxDeflection),
                    nameof(ShowSimVarText), nameof(ShowSimVarPicker));
            }
        }
    }

    public bool IsSimVar => SourceIndex == 0;

    public bool IsJoystickAxis => SourceIndex == 1;

    public string Name
    {
        get => _name;
        set => SetProperty(ref _name, value);
    }

    public string Units
    {
        get => _units;
        set => SetProperty(ref _units, value);
    }

    /// <summary>The chosen device for the device picker; "" means none (stored as a null <see cref="PlotVariable.Device"/>).</summary>
    public string DeviceKey
    {
        get => _device ?? "";
        set
        {
            var device = string.IsNullOrEmpty(value) ? null : value;
            if (SetProperty(ref _device, device, nameof(DeviceKey)))
            {
                UpdateAxisAvailability();
            }
        }
    }

    /// <summary>"(none)", every device of the catalog, and this row's saved device if it isn't one of them (e.g. "(not connected)").</summary>
    public ObservableCollection<JoystickDeviceOption> DeviceOptions { get; } = [];

    public JoystickAxis Axis
    {
        get => _axis;
        set => SetProperty(ref _axis, value);
    }

    /// <summary>
    /// Brings the device picker and axis availability up to date with the catalog. Options are only added or
    /// relabeled, never removed, so the ComboBox never loses the selected entry.
    /// </summary>
    public void RefreshDevices()
    {
        foreach (var device in _catalog.Devices.Append(_device).OfType<string>())
        {
            if (DeviceOptions.All(option => option.Key != device))
            {
                DeviceOptions.Add(new JoystickDeviceOption(device, _catalog.MissingDeviceText, _catalog.NoDeviceLabel));
            }
        }

        foreach (var option in DeviceOptions)
        {
            option.IsAttached = _catalog.IsAttached(option.Key);
        }

        UpdateAxisAvailability();
    }

    /// <summary>
    /// Marks the axes this row's device actually has. Free catalogs: with no device, or one that isn't attached
    /// (so its axes can't be queried), every axis stays enabled rather than locking the picker. Restricted
    /// catalogs: only the recorded axes of the device are enabled, nothing else could be shown.
    /// </summary>
    private void UpdateAxisAvailability()
    {
        var available = _catalog.AxesOf(_device);
        foreach (var option in AxisOptions)
        {
            option.IsAvailable = available.Contains(option.Axis) || (!_catalog.IsRestricted && available.Count == 0);
        }
    }

    /// <summary>0 = Percent, 1 = Degrees (index into <see cref="ScaleOptions"/>).</summary>
    public int ScaleIndex
    {
        get => _scaleIndex;
        set
        {
            if (SetProperty(ref _scaleIndex, value))
            {
                OnPropertyChanged(nameof(IsDegrees), nameof(IsPercent), nameof(ShowPercentRange), nameof(ShowMaxDeflection));
            }
        }
    }

    public bool IsDegrees => ScaleIndex == 1;

    public bool IsPercent => ScaleIndex == 0;

    public bool ShowPercentRange => IsJoystickAxis && IsPercent;

    public bool ShowMaxDeflection => IsJoystickAxis && IsDegrees;

    /// <summary>Full deflection in degrees, used when the scale is Degrees.</summary>
    public string MaxDeflectionText
    {
        get => _maxDeflectionText;
        set => SetProperty(ref _maxDeflectionText, value);
    }

    public IReadOnlyList<JoystickAxisOption> AxisOptions { get; }

    public ICommand RemoveCommand { get; }

    /// <summary>First problem with this row's joystick-specific fields, or null.</summary>
    public string? ValidateJoystick() =>
        IsJoystickAxis && IsDegrees
        && (!double.TryParse(MaxDeflectionText, NumberStyles.Float, CultureInfo.CurrentCulture, out var max) || !double.IsFinite(max) || max <= 0 || max > 180)
            ? $"{Label}: max deflection must be a number between 0 and 180°."
            : null;

    /// <summary>Only valid after validation passed.</summary>
    public PlotVariable ToSettings() => IsJoystickAxis
        ? PlotVariable.Joystick(
            Axis,
            IsDegrees ? AxisScale.Degrees : AxisScale.Percent,
            IsDegrees ? double.Parse(MaxDeflectionText, NumberStyles.Float, CultureInfo.CurrentCulture) : null,
            _device)
        : PlotVariable.SimVar(Name.Trim(), Units.Trim());
}

/// <summary>
/// Editable working copy of one <see cref="PlotLineSettings"/> in the Settings window. Numeric fields are
/// bound as strings so invalid input can be reported. Raises <see cref="Changed"/> on any edit (including
/// variable rows) so the owning <see cref="SettingsViewModel"/> can re-validate everything.
/// </summary>
public sealed partial class PlotLineEditorViewModel : ObservableObject
{
    public static IReadOnlyList<string> ScaleModeOptions { get; } = ["Min and max", "Min only", "Max only"];

    /// <summary>
    /// Colors offered by the Settings color popup: 8 columns x 3 rows, all bright enough to read
    /// on the dark graph background. Row 1 holds the default plot lines' colors plus red/yellow,
    /// row 2 lighter tints of the same hues, row 3 extra distinct hues and two neutrals.
    /// </summary>
    public static IReadOnlyList<string> ColorPalette { get; } =
    [
        "#FF5252", "#FFB347", "#FFE14D", "#65DC91", "#00E5FF", "#47B3FF", "#BA68FF", "#FF57BB",
        "#FF9E9E", "#FFD199", "#FFF29E", "#B4F5A0", "#A0F4FF", "#A8D4FF", "#DDB8FF", "#FFA8DC",
        "#FF8A65", "#FFCA28", "#C6FF00", "#1DE9B6", "#EAF4FF", "#8C9EFF", "#E040FB", "#B0BEC5",
    ];

    private static readonly ScrollScaleMode[] ScaleModes = [ScrollScaleMode.Both, ScrollScaleMode.MinOnly, ScrollScaleMode.MaxOnly];

    private string _name;
    private string _shortName;
    private string _color;
    private string _formula;
    private string _minText;
    private string _maxText;
    private int _scaleModeIndex;
    private string _unit;
    private string _decimalsText;

    private readonly VariableCatalog _catalog;

    public PlotLineEditorViewModel(PlotLineSettings settings, VariableCatalog catalog)
    {
        _catalog = catalog;
        _name = settings.Name;
        _shortName = settings.ShortName;
        _color = settings.Color;
        _formula = settings.Formula;
        _minText = Format(settings.Min);
        _maxText = Format(settings.Max);
        _scaleModeIndex = Math.Max(0, Array.IndexOf(ScaleModes, settings.ScaleMode));
        _unit = settings.Unit;
        _decimalsText = settings.Decimals.ToString(CultureInfo.CurrentCulture);

        Variables.CollectionChanged += Variables_CollectionChanged;
        foreach (var variable in settings.Variables)
        {
            Variables.Add(new VariableEditorViewModel(variable, _catalog, RemoveVariable));
        }

        AddVariableCommand = new RelayCommand(() => Variables.Add(new VariableEditorViewModel(new PlotVariable(), _catalog, RemoveVariable)));
    }

    public event EventHandler? Changed;

    public ObservableCollection<VariableEditorViewModel> Variables { get; } = [];

    public ICommand AddVariableCommand { get; }

    public string Name
    {
        get => _name;
        set { if (SetProperty(ref _name, value)) OnChanged(); }
    }

    public string ShortName
    {
        get => _shortName;
        set { if (SetProperty(ref _shortName, value)) OnChanged(); }
    }

    public string Color
    {
        get => _color;
        set { if (SetProperty(ref _color, value)) OnChanged(); }
    }

    public string Formula
    {
        get => _formula;
        set { if (SetProperty(ref _formula, value)) OnChanged(); }
    }

    public string MinText
    {
        get => _minText;
        set { if (SetProperty(ref _minText, value)) OnChanged(); }
    }

    public string MaxText
    {
        get => _maxText;
        set { if (SetProperty(ref _maxText, value)) OnChanged(); }
    }

    public int ScaleModeIndex
    {
        get => _scaleModeIndex;
        set { if (SetProperty(ref _scaleModeIndex, value)) OnChanged(); }
    }

    public string Unit
    {
        get => _unit;
        set { if (SetProperty(ref _unit, value)) OnChanged(); }
    }

    public string DecimalsText
    {
        get => _decimalsText;
        set { if (SetProperty(ref _decimalsText, value)) OnChanged(); }
    }

    /// <summary>Hint listing the labels usable in the formula, e.g. "Variables: x1, x2".</summary>
    public string VariablesHint => Variables.Count == 0
        ? "Add at least one variable."
        : $"Use {string.Join(", ", Variables.Select(variable => variable.Label))} in the formula.";

    /// <summary>First problem with this line, or null if it's valid.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return "Name is required.";
        }

        if (string.IsNullOrWhiteSpace(ShortName))
        {
            return "Short name is required.";
        }

        if (!HexColorRegex().IsMatch(Color.Trim()))
        {
            return "Color must be #RRGGBB or #AARRGGBB.";
        }

        if (Variables.Count == 0)
        {
            return "At least one variable is required.";
        }

        foreach (var variable in Variables.Where(variable => variable.IsSimVar))
        {
            if (string.IsNullOrWhiteSpace(variable.Name))
            {
                return variable.IsRestricted
                    ? $"{variable.Label}: pick one of the recorded simvars."
                    : $"{variable.Label}: simvar name is required.";
            }

            if (string.IsNullOrWhiteSpace(variable.Units))
            {
                return $"{variable.Label}: units are required (e.g. feet, degrees).";
            }
        }

        foreach (var variable in Variables)
        {
            if (variable.ValidateJoystick() is string joystickError)
            {
                return joystickError;
            }
        }

        if (!LandingRecorder.Formulas.Formula.TryCompile(Formula, Variables.Count, out _, out var formulaError))
        {
            return $"Formula: {formulaError}";
        }

        if (!TryParse(MinText, out var min) || !TryParse(MaxText, out var max))
        {
            return "Min and max must be numbers.";
        }

        if (min >= max)
        {
            return "Min must be less than max.";
        }

        if (!int.TryParse(DecimalsText, NumberStyles.Integer, CultureInfo.CurrentCulture, out var decimals) || decimals < 0 || decimals > 6)
        {
            return "Decimals must be a whole number from 0 to 6.";
        }

        return null;
    }

    /// <summary>Only valid after <see cref="Validate"/> returned null.</summary>
    public PlotLineSettings ToSettings() => new()
    {
        Name = Name.Trim(),
        ShortName = ShortName.Trim(),
        Color = Color.Trim(),
        Variables = Variables.Select(variable => variable.ToSettings()).ToList(),
        Formula = Formula.Trim(),
        Min = double.Parse(MinText, NumberStyles.Float, CultureInfo.CurrentCulture),
        Max = double.Parse(MaxText, NumberStyles.Float, CultureInfo.CurrentCulture),
        ScaleMode = ScaleModes[Math.Clamp(ScaleModeIndex, 0, ScaleModes.Length - 1)],
        Unit = Unit.Trim(),
        Decimals = int.Parse(DecimalsText, NumberStyles.Integer, CultureInfo.CurrentCulture),
    };

    private void RemoveVariable(VariableEditorViewModel variable) => Variables.Remove(variable);

    private void Variables_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (VariableEditorViewModel item in e.OldItems)
            {
                item.PropertyChanged -= Variable_PropertyChanged;
            }
        }

        if (e.NewItems is not null)
        {
            foreach (VariableEditorViewModel item in e.NewItems)
            {
                item.PropertyChanged += Variable_PropertyChanged;
            }
        }

        for (var i = 0; i < Variables.Count; i++)
        {
            Variables[i].Label = LandingRecorder.Formulas.Formula.VariableLabel(i);
        }

        OnPropertyChanged(nameof(VariablesHint));
        OnChanged();
    }

    private void Variable_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(VariableEditorViewModel.Label))
        {
            OnChanged();
        }
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private static string Format(double value) => value.ToString(CultureInfo.CurrentCulture);

    private static bool TryParse(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value);

    [GeneratedRegex("^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")]
    private static partial Regex HexColorRegex();
}
