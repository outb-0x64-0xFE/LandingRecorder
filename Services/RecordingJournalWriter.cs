using System.IO;
using System.Threading.Channels;
using LandingRecorder.Models;

namespace LandingRecorder.Services;

/// <summary>
/// Writes a recording's crash-safety journal (<see cref="RecordingJournal"/>) while it records: points and runways
/// are queued from the UI thread and serialized/appended by a background task, flushed to disk about once a
/// second, so a crash loses at most about a second of data. Logging-only error handling: a journal that can't be
/// written never disturbs the recording itself.
/// </summary>
public sealed class RecordingJournalWriter
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);

    private readonly Channel<object> _queue = Channel.CreateUnbounded<object>(new UnboundedChannelOptions { SingleReader = true });
    private readonly StreamWriter _writer;
    private readonly Task _writerTask;
    private bool _failed;

    private RecordingJournalWriter(string path, StreamWriter writer)
    {
        Path = path;
        _writer = writer;
        _writerTask = Task.Run(WriteLoopAsync);
    }

    /// <summary>The journal file.</summary>
    public string Path { get; }

    /// <summary>Starts the journal of a recording that will be saved to <paramref name="recordingPath"/>; null if it can't be created.</summary>
    public static RecordingJournalWriter? TryStart(string recordingPath, IReadOnlyDictionary<string, string> variables, IReadOnlyList<PlotLineSettings>? plotLines)
    {
        var path = RecordingJournal.PathFor(recordingPath);
        try
        {
            var writer = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read));
            writer.WriteLine(RecordingJournal.HeaderLine(variables, plotLines));
            writer.Flush();
            return new RecordingJournalWriter(path, writer);
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Recording journal unavailable ({path}): {ex.Message}; the recording isn't protected against a crash.");
            return null;
        }
    }

    public void Append(DataPoint point) => _queue.Writer.TryWrite(point);

    public void Append(RunwayInfo runway) => _queue.Writer.TryWrite(runway);

    /// <summary>
    /// Writes everything queued and closes the journal; deletes it when <paramref name="delete"/> (the recording was
    /// saved), otherwise leaves it to be recovered on the next start.
    /// </summary>
    public void Complete(bool delete)
    {
        _queue.Writer.TryComplete();
        try
        {
            _writerTask.Wait();
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Recording journal writer failed: {ex.Message}");
        }

        try
        {
            _writer.Dispose();
            if (delete)
            {
                File.Delete(Path);
            }
        }
        catch (Exception ex)
        {
            AppLogger.WriteLine($"Failed to close the recording journal {Path}: {ex.Message}");
        }
    }

    private async Task WriteLoopAsync()
    {
        var reader = _queue.Reader;
        while (await reader.WaitToReadAsync())
        {
            while (reader.TryRead(out var item))
            {
                Write(item switch
                {
                    DataPoint point => RecordingJournal.PointLine(point),
                    RunwayInfo runway => RecordingJournal.RunwayLine(runway),
                    _ => null,
                });
            }

            Flush();
            // Batches the writes: whatever arrives meanwhile is written with the next flush.
            await Task.WhenAny(Task.Delay(FlushInterval), reader.Completion);
        }

        Flush();
    }

    private void Write(string? line)
    {
        if (line is null || _failed)
        {
            return;
        }

        try
        {
            _writer.WriteLine(line);
        }
        catch (Exception ex)
        {
            _failed = true;
            AppLogger.WriteLine($"Writing the recording journal failed ({ex.Message}); it's no longer updated for this recording.");
        }
    }

    private void Flush()
    {
        if (_failed)
        {
            return;
        }

        try
        {
            _writer.Flush();
        }
        catch (Exception ex)
        {
            _failed = true;
            AppLogger.WriteLine($"Flushing the recording journal failed ({ex.Message}); it's no longer updated for this recording.");
        }
    }
}
