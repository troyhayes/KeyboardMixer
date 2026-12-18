using System.Collections.Concurrent;
using System.Diagnostics;
using KeyboardMixer.Core.Settings;

namespace KeyboardMixer.Core;

/// <summary>
/// Minimal diagnostics log at %LocalAppData%\KeyboardMixer\log.txt.
///
/// Logging a line only adds it to an in-memory queue, so callers (often the UI thread, on every
/// key press) never wait on the disk. A background thread writes whatever has queued about once a
/// second, through one file handle kept open for the life of the process, because opening and
/// closing the file is most of the cost of a small write. Errors are written right away, and the
/// queue is written out at exit and on an unhandled exception, so the lines that matter most
/// survive a crash. The queue is capped; if it ever fills, the oldest lines are dropped and a note
/// says how many. The file is emptied when it grows past 512 KB, so it never needs cleaning up.
/// </summary>
public static class Log
{
    private const long MaxBytes = 512 * 1024;
    private const int MaxQueued = 10_000;
    private static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(1);

    private static readonly string s_path = Path.Combine(SettingsStore.DefaultDirectory, "log.txt");
    private static readonly ConcurrentQueue<string> s_queue = new();
    private static readonly object s_writeLock = new();
    private static int s_queued;
    private static int s_dropped;
    private static StreamWriter? s_writer;

    static Log()
    {
        new Thread(WriteLoop) { IsBackground = true, Name = "KeyboardMixer log", Priority = ThreadPriority.BelowNormal }.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Flush();
    }

    public static string FilePath => s_path;

    /// <summary>Whether <see cref="Detail"/> lines (every key press and flyout) are recorded.</summary>
    public static bool DetailedEnabled { get; set; } = true;

    public static void Info(string message) => Enqueue("INFO", message);

    /// <summary>A high-frequency line, recorded only while detailed logging is on.</summary>
    public static void Detail(string message)
    {
        if (DetailedEnabled) Enqueue("INFO", message);
    }

    /// <summary>Logs an error and writes it to disk before returning.</summary>
    public static void Error(string message, Exception? ex = null)
    {
        Enqueue("ERROR", ex is null ? message : $"{message}: {ex}");
        Flush();
    }

    /// <summary>Writes every queued line to disk now. Safe to call from any thread.</summary>
    public static void Flush()
    {
        lock (s_writeLock)
        {
            if (Volatile.Read(ref s_queued) == 0 && Volatile.Read(ref s_dropped) == 0) return;
            try
            {
                var writer = s_writer ??= Open();
                if (writer.BaseStream.Length > MaxBytes)
                {
                    writer.Flush();
                    writer.BaseStream.SetLength(0);
                }

                int dropped = Interlocked.Exchange(ref s_dropped, 0);
                if (dropped > 0)
                    writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [INFO] ({dropped} older log lines were dropped)");

                while (s_queue.TryDequeue(out var line))
                {
                    Interlocked.Decrement(ref s_queued);
                    writer.WriteLine(line);
                }
                writer.Flush();
            }
            catch (Exception)
            {
                // Logging must never break the app. Reopen next time; queued lines wait (up to the cap).
                try { s_writer?.Dispose(); } catch (Exception) { }
                s_writer = null;
            }
        }
    }

    private static void Enqueue(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        Debug.WriteLine(line);
        s_queue.Enqueue(line);
        if (Interlocked.Increment(ref s_queued) > MaxQueued && s_queue.TryDequeue(out _))
        {
            Interlocked.Decrement(ref s_queued);
            Interlocked.Increment(ref s_dropped);
        }
    }

    private static StreamWriter Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(s_path)!);
        // Not FileMode.Append: that mode can't truncate the file when it gets too big.
        // Sharing lets you open the log in an editor, and the installer replace or delete it, while it's held open.
        var stream = new FileStream(s_path, FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096);
        stream.Seek(0, SeekOrigin.End);
        return new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void WriteLoop()
    {
        while (true)
        {
            Thread.Sleep(WriteInterval);
            Flush();
        }
    }
}
