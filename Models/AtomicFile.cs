using System.IO;

namespace LandingRecorder.Models;

/// <summary>Writes a file so that a crash or a full disk mid-write never leaves a truncated file behind.</summary>
public static class AtomicFile
{
    /// <summary>
    /// Writes <paramref name="contents"/> to a temporary file next to <paramref name="path"/>, then moves it over
    /// <paramref name="path"/>. Either the old file or the complete new one exists afterwards, never half of it.
    /// </summary>
    public static void WriteAllText(string path, string contents)
    {
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temporary);
            }
            catch
            {
                // Best effort; the original error is what matters.
            }

            throw;
        }
    }
}
