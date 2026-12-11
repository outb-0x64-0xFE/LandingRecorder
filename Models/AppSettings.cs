using System.Text.Json.Serialization;

namespace LandingRecorder.Models;

/// <summary>
/// User-configurable settings persisted to settings.json. Property initializers are the hardcoded
/// defaults, used both when settings.json doesn't exist and for any key missing from an existing file.
/// </summary>
public sealed record AppSettings
{
    /// <summary>
    /// Legacy: the single joystick of settings files from before each joystick variable named its own
    /// <see cref="PlotVariable.Device"/>. Only read, then moved onto the variables by <see cref="MigrateLegacyJoystick"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JoystickName { get; init; }

    public bool VideoRecordingEnabled { get; init; } = true;

    /// <summary>Matched against a process's name (exact, case-insensitive) or its main window title (substring).</summary>
    public string SimProcessName { get; init; } = "Microsoft Flight Simulator";

    /// <summary>Auto capture starts when height AGL descends through this value.</summary>
    public double AutoStartHeightFeet { get; init; } = 100;

    /// <summary>Auto capture stops this many seconds after touchdown.</summary>
    public double AutoStopDelayAfterTouchdownSeconds { get; init; } = 10;

    /// <summary>
    /// Folder recordings are auto-saved to (and the Load/Save dialogs open in); null or empty means the
    /// executable's folder. Kept unset by default rather than storing the exe path, so moving the app moves it too.
    /// </summary>
    public string? RecordingsFolder { get; init; }

    /// <summary><see cref="RecordingsFolder"/>, or the executable's folder when it isn't set.</summary>
    public string GetRecordingsFolder() =>
        string.IsNullOrWhiteSpace(RecordingsFolder) ? AppContext.BaseDirectory : RecordingsFolder;

    /// <summary>
    /// Records aircraft position, heading, ground velocity and wind on every point (regardless of the plot lines)
    /// plus the geometry of nearby runways, for the top-down runway view.
    /// </summary>
    public bool RecordRunwaySituation { get; init; } = true;

    /// <summary>Nearby airports are looked up (every 30 s or few km) only while at or below this height AGL.</summary>
    public double AirportLookupMaxHeightFeet { get; init; } = 500;

    public AimingPointStandard AimingPointStandard { get; init; } = AimingPointStandard.Auto;

    /// <summary>Aiming point distance from the threshold when <see cref="AimingPointStandard"/> is Fixed.</summary>
    public double AimingPointFixedFeet { get; init; } = 1000;

    /// <summary>Touchdown zone length from the threshold; capped at half the landing distance on short runways.</summary>
    public double TouchdownZoneLengthFeet { get; init; } = 3000;

    /// <summary>How much of the approach before the runway's start the runway view shows.</summary>
    public double RunwayViewMarginBeforeFeet { get; init; } = 2000;

    /// <summary>How much beyond the runway's far end the runway view shows.</summary>
    public double RunwayViewMarginAfterFeet { get; init; } = 1000;

    /// <summary>Plotted lines; the union of their variables is what gets requested from SimConnect and recorded.</summary>
    public IReadOnlyList<PlotLineSettings> PlotLines { get; init; } = DefaultPlotLines;

    public static IReadOnlyList<PlotLineSettings> DefaultPlotLines { get; } =
    [
        new()
        {
            // DirectInput's Y axis grows when the stick is pulled back; negated so pushing forward is positive.
            Name = "Joystick Y", ShortName = "JoyY", Color = "#FFB347", Formula = "-x1",
            Variables = [PlotVariable.Joystick(JoystickAxis.Y, AxisScale.Degrees, 25)],
            Min = -25, Max = 25, ScaleMode = ScrollScaleMode.Both, Unit = "°", Decimals = 1,
        },
        new()
        {
            // SimConnect's pitch is positive-nose-down; negated so positive means nose-up.
            Name = "Pitch attitude", ShortName = "Pitch", Color = "#00E5FF", Formula = "-x1",
            Variables = [PlotVariable.SimVar("PLANE PITCH DEGREES", "degrees")],
            Min = -20, Max = 20, ScaleMode = ScrollScaleMode.Both, Unit = "°", Decimals = 1,
        },
        new()
        {
            Name = "Elevator deflection", ShortName = "Elev", Color = "#47B3FF", Formula = "-x1",
            Variables = [PlotVariable.SimVar("ELEVATOR DEFLECTION", "degrees")],
            Min = -20, Max = 20, ScaleMode = ScrollScaleMode.Both, Unit = "°", Decimals = 1,
        },
        new()
        {
            Name = "Height AGL", ShortName = "AGL", Color = "#65DC91", Formula = "x1",
            Variables = [PlotVariable.SimVar("PLANE ALT ABOVE GROUND", "feet")],
            Min = 0, Max = 100, ScaleMode = ScrollScaleMode.MaxOnly, Unit = "ft", Decimals = 1,
        },
        new()
        {
            Name = "Vertical speed", ShortName = "VS", Color = "#FF57BB", Formula = "x1",
            Variables = [PlotVariable.SimVar("VELOCITY WORLD Y", "feet/minute")],
            Min = -2000, Max = 2000, ScaleMode = ScrollScaleMode.Both, Unit = "fpm", Decimals = 0,
        },
        new()
        {
            Name = "G-Force", ShortName = "G", Color = "#BA68FF", Formula = "x1",
            Variables = [PlotVariable.SimVar("G FORCE", "GForce")],
            Min = 0, Max = 2, ScaleMode = ScrollScaleMode.MaxOnly, Unit = "G", Decimals = 2,
        },
    ];

    /// <summary>
    /// Unique SimConnect simvars referenced by any plot line (joystick axes excluded). Names are
    /// case-insensitive; settings validation guarantees one units string per name.
    /// </summary>
    public IReadOnlyList<PlotVariable> GetRecordedSimVars()
    {
        var result = new List<PlotVariable>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variable in PlotLines.SelectMany(line => line.Variables))
        {
            if (!variable.IsJoystickAxis && seen.Add(variable.RecordKey))
            {
                result.Add(variable);
            }
        }

        return result;
    }

    /// <summary>Unique device axes referenced by any plot line; only these are read and recorded.</summary>
    public IReadOnlyList<JoystickAxisRef> GetRecordedJoystickAxes() =>
        PlotLines.SelectMany(line => line.Variables)
            .Select(variable => variable.AxisRef)
            .OfType<JoystickAxisRef>()
            .Distinct()
            .ToList();

    /// <summary>Unique game controllers referenced by any plot line; these are the ones acquired for recording.</summary>
    public IReadOnlyList<string> GetJoystickDevices() =>
        GetRecordedJoystickAxes().Select(axis => axis.Device).Distinct().ToList();

    /// <summary>
    /// Repairs what a hand-edited settings.json may have nulled (a JSON null overrides the property initializers):
    /// no plot lines falls back to the defaults, and each line gets non-null strings and lists. Then migrates a
    /// legacy joystick name (<see cref="MigrateLegacyJoystick"/>).
    /// </summary>
    public AppSettings Normalized() => (this with
    {
        SimProcessName = SimProcessName ?? new AppSettings().SimProcessName,
        PlotLines = PlotLines?.Where(line => line is not null).Select(line => line.Normalized()).ToList() ?? DefaultPlotLines,
    }).MigrateLegacyJoystick();

    /// <summary>
    /// Moves a legacy <see cref="JoystickName"/> onto every joystick variable that has no device of its own, so
    /// an old settings.json keeps recording the same device. Returns this instance when there's nothing to do.
    /// </summary>
    public AppSettings MigrateLegacyJoystick()
    {
        if (JoystickName is null)
        {
            return this;
        }

        return this with
        {
            JoystickName = null,
            PlotLines = PlotLines.Select(line => line with
            {
                Variables = line.Variables
                    .Select(variable => variable.IsJoystickAxis && variable.Device is null ? variable with { Device = JoystickName } : variable)
                    .ToList(),
            }).ToList(),
        };
    }
}
