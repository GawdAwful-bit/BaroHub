using System.Text.Json;

namespace BaroHub;

internal static class AtomicJsonFile
{
    // ReplaceFile can briefly hide the old name or prevent a new open on Windows.
    public static bool IsPublicationConflict(IOException error) => OperatingSystem.IsWindows() &&
        (error is FileNotFoundException || error.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021));

    public static void Write<T>(string path, T value, bool flushToDisk = true)
    {
        string pending = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, value);
                if (flushToDisk) { stream.Flush(flushToDisk: true); }
            }

            // Windows Move with overwrite fails if a worker has the destination open,
            // even when the worker grants delete sharing. Replace supports those readers.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(path)) { File.Replace(pending, path, destinationBackupFileName: null); }
                    else { File.Move(pending, path); }
                    break;
                }
                catch (IOException error) when (attempt < 10 && IsPublicationConflict(error))
                {
                    // A reader without delete sharing can briefly block both operations.
                    Thread.Sleep(10);
                }
            }
        }
        finally
        {
            File.Delete(pending);
        }
    }
}
