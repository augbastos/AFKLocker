using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace AFKLocker.Core
{
    /// <summary>
    /// Writes small text files without ever leaving a half-written one behind.
    ///
    /// Both files AFKLocker persists - the power settings backup and the lock
    /// mode - are the only copy of something the user cannot reconstruct.
    /// Writing in place would truncate the existing file before the new content
    /// lands, so a crash or power loss at that moment would destroy it.
    /// </summary>
    internal static class AtomicFile
    {
        public static void WriteAllText(string path, string content)
        {
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            string temporary = path + ".tmp";

            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(true);   // through to disk, not just the OS cache
            }

            Replace(temporary, path);
        }

        /// <summary>
        /// A single rename, so a reader or a crash finds the old file or the new
        /// one. File.Replace takes two: for a moment there is no file at all, and
        /// a process killed at that moment loses it. Windows refuses the rename
        /// while anyone has the old file open, so it is tried for about a second.
        /// </summary>
        public static void Replace(string temporary, string path)
        {
            const int replaceExisting = 1, writeThrough = 8;
            for (int attempt = 1; !MoveFileEx(temporary, path, replaceExisting | writeThrough); attempt++)
            {
                int error = Marshal.GetLastWin32Error();
                if (attempt == 20)
                    throw new IOException(Path.GetFileName(path) + " could not be replaced: "
                                          + new Win32Exception(error).Message);
                Thread.Sleep(50);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string from, string to, int flags);
    }
}
