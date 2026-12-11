using LandingRecorder.Models;
using LandingRecorder.Services;
using Xunit;

namespace LandingRecorder.Tests;

public sealed class RecordingJournalTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"journal-test-{Guid.NewGuid():N}")).FullName;

    private static readonly IReadOnlyDictionary<string, string> Variables = new Dictionary<string, string> { ["G FORCE"] = "GForce", ["JoyY@Stick"] = "percent" };
    private static readonly IReadOnlyList<PlotLineSettings> Lines = [new() { Name = "G", ShortName = "G", Variables = [PlotVariable.SimVar("G FORCE", "GForce")] }];
    private static readonly RunwayInfo Runway = new("TEST", "36", "18", 47, 8, 0, 10000, 150);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static IEnumerable<string> JournalLines(int points) =>
        new[] { RecordingJournal.HeaderLine(Variables, Lines) }
            .Concat(Enumerable.Range(0, points).Select(index => RecordingJournal.PointLine(
                new DataPoint(index * 0.016, new Dictionary<string, double> { ["G FORCE"] = 1 + index, ["JoyY@Stick"] = -index }, TouchdownSim: index == 2,
                    Position: new PositionSample(47, 8, 0, 100, 0, 270, 10, 20 - index, index >= 2)))));

    [Fact]
    public void ParsesHeaderPointsAndRunways()
    {
        var lines = JournalLines(3).Append(RecordingJournal.RunwayLine(Runway)).Append(RecordingJournal.RunwayLine(Runway)).ToList();

        var recording = RecordingJournal.Parse(lines);

        Assert.Equal("GForce", recording.Variables["g force"]);
        Assert.Equal(3, recording.Points.Count);
        Assert.Equal(3, recording.Points[2].Values["G FORCE"]);
        Assert.Equal(-2, recording.Points[2].Values["joyy@stick"]);
        Assert.True(recording.Points[2].TouchdownSim);
        Assert.Equal(18, recording.Points[2].Position!.HeightAglFeet);
        Assert.Equal(Runway, Assert.Single(recording.Runways!)); // the duplicate is dropped
        Assert.Equal("G", Assert.Single(recording.PlotLines!).Name);
    }

    [Fact]
    public void SkipsALineCutOffByACrash()
    {
        var lines = JournalLines(3).ToList();
        lines[^1] = lines[^1][..(lines[^1].Length / 2)];

        Assert.Equal(2, RecordingJournal.Parse(lines).Points.Count);
    }

    [Fact]
    public void RequiresAHeader()
    {
        Assert.Throws<InvalidDataException>(() => RecordingJournal.Parse(JournalLines(3).Skip(1)));
    }

    [Fact]
    public void RecoverWritesTheRecordingNextToItAndDeletesTheJournal()
    {
        var recordingPath = Path.Combine(_folder, "flight-20261211-120000.json");
        var journalPath = RecordingJournal.PathFor(recordingPath);
        File.WriteAllLines(journalPath, JournalLines(4));

        Assert.Equal(recordingPath, RecordingJournal.Recover(journalPath));
        Assert.False(File.Exists(journalPath));
        var recovered = Recording.Load(recordingPath);
        Assert.Equal(4, recovered.Points.Count);
        Assert.Equal("G", Assert.Single(recovered.PlotLines!).Name);
    }

    [Fact]
    public void RecoverNeverOverwritesAnExistingRecording()
    {
        var recordingPath = Path.Combine(_folder, "flight.json");
        var journalPath = RecordingJournal.PathFor(recordingPath);
        File.WriteAllText(recordingPath, "existing");
        File.WriteAllText(Path.Combine(_folder, "flight-recovered.json"), "recovered before");
        File.WriteAllLines(journalPath, JournalLines(2));
        // The existing files are older than the journal, so they're other recordings, not this one saved.
        File.SetLastWriteTimeUtc(recordingPath, DateTime.UtcNow.AddMinutes(-5));
        File.SetLastWriteTimeUtc(journalPath, DateTime.UtcNow);

        var recovered = RecordingJournal.Recover(journalPath);

        Assert.Equal(Path.Combine(_folder, "flight-recovered-2.json"), recovered);
        Assert.Equal("existing", File.ReadAllText(recordingPath));
        Assert.Equal("recovered before", File.ReadAllText(Path.Combine(_folder, "flight-recovered.json")));
        Assert.Equal(2, Recording.Load(recovered!).Points.Count);
    }

    [Fact]
    public void RecoverOnlyDeletesAJournalWhoseRecordingWasSavedAfterIt()
    {
        // The save succeeded but deleting the journal failed: the recording is newer than the journal.
        var recordingPath = Path.Combine(_folder, "flight.json");
        var journalPath = RecordingJournal.PathFor(recordingPath);
        File.WriteAllLines(journalPath, JournalLines(3));
        File.WriteAllText(recordingPath, "saved recording");
        File.SetLastWriteTimeUtc(journalPath, DateTime.UtcNow.AddSeconds(-2));
        File.SetLastWriteTimeUtc(recordingPath, DateTime.UtcNow);

        Assert.Null(RecordingJournal.Recover(journalPath));

        Assert.False(File.Exists(journalPath));
        Assert.Equal([recordingPath], Directory.GetFiles(_folder));
        Assert.Equal("saved recording", File.ReadAllText(recordingPath));
    }

    [Fact]
    public void RecoverLeavesAJournalThatIsStillBeingWrittenAlone()
    {
        // E.g. a second running instance of the app is recording.
        var recordingPath = Path.Combine(_folder, "flight.json");
        var writer = RecordingJournalWriter.TryStart(recordingPath, Variables, Lines)!;
        try
        {
            writer.Append(new DataPoint(0, new Dictionary<string, double> { ["G FORCE"] = 1 }));

            Assert.ThrowsAny<IOException>(() => RecordingJournal.Recover(writer.Path));
            Assert.True(File.Exists(writer.Path));
            Assert.False(File.Exists(recordingPath));
        }
        finally
        {
            writer.Complete(delete: true);
        }
    }

    [Fact]
    public void RecoverDropsAJournalWithoutPoints()
    {
        var journalPath = RecordingJournal.PathFor(Path.Combine(_folder, "empty.json"));
        File.WriteAllLines(journalPath, JournalLines(0));

        Assert.Null(RecordingJournal.Recover(journalPath));
        Assert.False(File.Exists(journalPath));
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void WriterJournalIsRecoverableAfterACrash()
    {
        var recordingPath = Path.Combine(_folder, "flight.json");
        var writer = RecordingJournalWriter.TryStart(recordingPath, Variables, Lines)!;
        for (var index = 0; index < 500; index++)
        {
            writer.Append(new DataPoint(index * 0.016, new Dictionary<string, double> { ["G FORCE"] = index }));
        }

        writer.Append(Runway);
        // "Crash": the app never saves the recording; the journal stays behind.
        writer.Complete(delete: false);
        Assert.True(File.Exists(RecordingJournal.PathFor(recordingPath)));

        Assert.Equal(recordingPath, RecordingJournal.Recover(RecordingJournal.PathFor(recordingPath)));
        var recovered = Recording.Load(recordingPath);
        Assert.Equal(500, recovered.Points.Count);
        Assert.Equal(499, recovered.Points[^1].Values["G FORCE"]);
        Assert.Equal(Runway, Assert.Single(recovered.Runways!));
    }

    [Fact]
    public void WriterJournalIsDeletedOnceTheRecordingIsSaved()
    {
        var recordingPath = Path.Combine(_folder, "flight.json");
        var writer = RecordingJournalWriter.TryStart(recordingPath, Variables, Lines)!;
        writer.Append(new DataPoint(0, new Dictionary<string, double> { ["G FORCE"] = 1 }));

        writer.Complete(delete: true);

        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void WriterFlushesWhileRecording()
    {
        var recordingPath = Path.Combine(_folder, "flight.json");
        var writer = RecordingJournalWriter.TryStart(recordingPath, Variables, Lines)!;
        try
        {
            writer.Append(new DataPoint(0, new Dictionary<string, double> { ["G FORCE"] = 1 }));

            // Without completing: what a crash would leave on disk after the next flush (about once a second).
            var deadline = DateTime.UtcNow.AddSeconds(5);
            int points;
            do
            {
                Thread.Sleep(100);
                using var stream = new FileStream(writer.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                points = RecordingJournal.Parse(reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)).Points.Count;
            }
            while (points == 0 && DateTime.UtcNow < deadline);

            Assert.Equal(1, points);
        }
        finally
        {
            writer.Complete(delete: true);
        }
    }

    [Fact]
    public void WriterReportsWhenTheJournalCantBeCreated()
    {
        Assert.Null(RecordingJournalWriter.TryStart(Path.Combine(_folder, "missing-folder", "flight.json"), Variables, Lines));
    }

    [Fact]
    public void AtomicWriteReplacesTheFileWithoutLeavingATemporaryOne()
    {
        var path = Path.Combine(_folder, "settings.json");
        AtomicFile.WriteAllText(path, "first");
        AtomicFile.WriteAllText(path, "second");

        Assert.Equal("second", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFiles(_folder));
    }

    [Fact]
    public void FailedAtomicWriteLeavesTheOriginalAlone()
    {
        var path = Path.Combine(_folder, "settings.json");
        AtomicFile.WriteAllText(path, "original");
        // A directory where the temporary file would go makes the write fail before the original is touched.
        Directory.CreateDirectory(path + ".tmp");

        Assert.ThrowsAny<Exception>(() => AtomicFile.WriteAllText(path, "new"));
        Assert.Equal("original", File.ReadAllText(path));
    }
}
