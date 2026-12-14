using System.IO;

namespace FileCustodian;

/// <summary>
/// Recursively totals the size of a folder's contents.
/// Skips reparse points (symlinks/junctions) so loops can't happen,
/// and silently ignores files/folders it can't read.
/// </summary>
public static class FolderSizer
{
    public static long Collect(string root)
    {
        long total = 0;
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(dir);
            }
            catch
            {
                continue; // inaccessible directory
            }

            foreach (var entry in entries)
            {
                try
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue; // symlink/junction: don't follow
                    if ((attrs & FileAttributes.Directory) != 0)
                        stack.Push(entry);
                    else
                        total += new FileInfo(entry).Length;
                }
                catch
                {
                    // Vanished or unreadable mid-scan; skip it.
                }
            }
        }

        return total;
    }
}