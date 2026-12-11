using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LandingRecorder.Models;

/// <summary>
/// The crash-safety journal of a recording in progress: a "&lt;recording&gt;.json.partial" file next to where the
/// recording will be saved, in JSON Lines — one header line (variables and plot lines), then one line per point
/// and per runway as they come. It's appended to while recording and deleted once the final .json is saved, so a
/// leftover journal means the app or PC stopped mid-recording; <see cref="Recover"/> turns it into a normal recording.
/// </summary>
public static class RecordingJournal
{
    public const string Extension = ".partial";

    private static readonly JsonSerializerOptions LineOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>One journal line: exactly one of the parts is set.</summary>
    private sealed record Line(Header? Header = null, DataPoint? Point = null, RunwayInfo? Runway = null);

    private sealed record Header(IReadOnlyDictionary<string, string> Variables, IReadOnlyList<PlotLineSettings>? PlotLines);

    /// <summary>The journal path of a recording saved to <paramref name="recordingPath"/>.</summary>
    public static string PathFor(string recordingPath) => recordingPath + Extension;

    public static string HeaderLine(IReadOnlyDictionary<string, string> variables, IReadOnlyList<PlotLineSettings>? plotLines) =>
        JsonSerializer.Serialize(new Line(Header: new Header(variables, plotLines)), LineOptions);

    public static string PointLine(DataPoint point) => JsonSerializer.Serialize(new Line(Point: point), LineOptions);

    public static string RunwayLine(RunwayInfo runway) => JsonSerializer.Serialize(new Line(Runway: runway), LineOptions);

    /// <summary>
    /// Rebuilds the recording from journal lines. A line that doesn't parse — typically the last one, cut off by the
    /// crash — is skipped. Throws if there's no header.
    /// </summary>
    public static Recording Parse(IEnumerable<string> lines)
    {
        Header? header = null;
        var points = new List<DataPoint>();
        var runways = new List<RunwayInfo>();
        foreach (var text in lines)
        {
            Line? line;
            try
            {
                line = JsonSerializer.Deserialize<Line>(text, LineOptions);
            }
            catch (JsonException)
            {
                continue;
            }

            if (line?.Header is { Variables: not null } lineHeader)
            {
                header ??= lineHeader;
            }
            else if (line?.Point is { } point)
            {
                points.Add(point);
            }
            else if (line?.Runway is { } runway && !runways.Contains(runway))
            {
                runways.Add(runway);
            }
        }

        if (header is null)
        {
            throw new InvalidDataException("The journal has no header.");
        }

        return new Recording(header.Variables, points, runways.Count > 0 ? runways : null, header.PlotLines).Normalized();
    }

    /// <summary>
    /// Turns a leftover journal into a recording .json next to it, then deletes the journal. The .json gets the name
    /// the recording would have had, or a free "-recovered", "-recovered-2"... name if that exists — an existing file
    /// is never overwritten. Returns the recovered file's path, or null when there was nothing to recover (the
    /// journal held no points, or the recording was saved after the journal's last write, so only deleting the
    /// journal had failed); the journal is deleted in those cases too.
    /// </summary>
    /// <exception cref="IOException">The journal is still being written (another running instance's recording).</exception>
    public static string? Recover(string journalPath)
    {
        // The writer holds the journal open for writing; a journal that can't be opened exclusively isn't abandoned.
        using (new FileStream(journalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        var recordingPath = journalPath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? journalPath[..^Extension.Length] : journalPath + ".json";
        if (File.Exists(recordingPath) && File.GetLastWriteTimeUtc(recordingPath) >= File.GetLastWriteTimeUtc(journalPath))
        {
            File.Delete(journalPath);
            return null;
        }

        var recording = Parse(File.ReadLines(journalPath));
        string? target = null;
        if (recording.Points.Count > 0)
        {
            target = FreePath(recordingPath);
            recording.Save(target);
        }

        File.Delete(journalPath);
        return target;
    }

    /// <summary><paramref name="path"/> if it's free, else the first free "-recovered", "-recovered-2"... variant of it.</summary>
    private static string FreePath(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? "";
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var candidate = path;
        for (var number = 1; File.Exists(candidate); number++)
        {
            candidate = Path.Combine(directory, $"{name}-recovered{(number == 1 ? "" : $"-{number}")}{extension}");
        }

        return candidate;
    }
}
