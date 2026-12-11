using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LandingRecorder.Models;

/// <summary>
/// The recording JSON file: a header mapping each recorded variable name to the units it was recorded in,
/// plus the points. The header lets a loaded recording be matched against the current plot-line settings —
/// a line whose variable is missing from the recording (or was recorded in different units) isn't plotted.
/// <see cref="Runways"/> (only with "Record runway situation") is the raw geometry of the runways near the flight.
/// <see cref="PlotLines"/> are the plot lines the recording is displayed with: the default ones from settings.json
/// copied at recording start (later editable per recording), so the file displays the same on any PC. Null in files
/// from before they were stored; those are displayed with the current default plot lines.
/// </summary>
public sealed record Recording(
    IReadOnlyDictionary<string, string> Variables,
    IReadOnlyList<DataPoint> Points,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RunwayInfo>? Runways = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<PlotLineSettings>? PlotLines = null)
{
    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static Recording Load(string filePath)
    {
        var json = File.ReadAllText(filePath);
        var recording = JsonSerializer.Deserialize<Recording>(json, JsonOptions)
            ?? throw new InvalidDataException("File contains no recording.");

        if (recording.Variables is null || recording.Points is null)
        {
            throw new InvalidDataException("File is not a recording (missing 'Variables' or 'Points').");
        }

        return recording.Normalized();
    }

    /// <summary>
    /// Re-keys everything case-insensitively (so lookups match settings regardless of how the names were typed),
    /// packs the points' values into the compact form, and repairs what a hand-edited file may lack.
    /// </summary>
    internal Recording Normalized()
    {
        var layout = new RecordedValueLayout(Variables.Keys);
        return new Recording(
            new Dictionary<string, string>(Variables, StringComparer.OrdinalIgnoreCase),
            Points.Where(point => point is not null).Select(point => point with
            {
                Values = RecordedValues.From(layout, point.Values ?? new Dictionary<string, double>()),
            }).ToList(),
            Runways?.Where(runway => runway is not null).ToList(),
            PlotLines?.Where(line => line is not null).Select(line => line.Normalized()).ToList());
    }

    /// <summary>Writes the file atomically, so a crash mid-write can't leave a truncated recording.</summary>
    public void Save(string filePath) => AtomicFile.WriteAllText(filePath, JsonSerializer.Serialize(this, JsonOptions));
}
