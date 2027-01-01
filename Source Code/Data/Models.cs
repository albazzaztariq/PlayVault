using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace PlayVault
{
    // Method: everything the app remembers, as plain classes saved to JSON in %APPDATA%\PlayVault. Folders, pins and notes exist only here
    //         (YouTube has no such things); playlists and videos are mirrored from YouTube and can also be local-only.
    public class Folder
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "New folder";
        public string ParentId { get; set; }                 // null = top level
        public string Notes { get; set; } = "";
        public bool Expanded { get; set; } = true;
        public int Order { get; set; }                       // position among its siblings (set by drag and drop; ties fall back to name)
        public string OwnerWorktreeId { get; set; }          // made inside this worktree: it exists only there (null = shared, shown in Default)
    }

    // Where a folder or playlist sits inside ONE worktree (its parent folder and its place among the siblings). Worktrees keep their own
    // layout, so moving things around in one worktree never changes Default or another worktree.
    public class NodePos
    {
        public string Parent { get; set; }
        public int Order { get; set; }
    }

    public class VideoEntry
    {
        public string VideoId { get; set; }
        public string Title { get; set; }                    // last title seen while the video was available; kept after it disappears
        public string Channel { get; set; }
        public string Notes { get; set; } = "";
        public bool Unavailable { get; set; }                // deleted / private on YouTube at the last sync
        public string PlaylistItemId { get; set; }           // YouTube's id for this video's place in a linked playlist
    }

    public class Playlist
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string YouTubeId { get; set; }                // null = local only
        public string Name { get; set; } = "New playlist";
        public string Notes { get; set; } = "";
        public string FolderId { get; set; }                 // null = top level
        public int Order { get; set; }                       // position among the playlists of its folder
        public string OwnerWorktreeId { get; set; }          // made inside this worktree: it is shown only there (null = shared, shown in Default)
        public bool Pinned { get; set; }
        public List<VideoEntry> Videos { get; set; } = new List<VideoEntry>();
    }

    // A worktree is a named set of playlists to work with (the "Default" worktree is not stored: it always shows every playlist).
    public class Worktree
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "New worktree";
        public List<string> PlaylistIds { get; set; } = new List<string>();     // local playlist ids pinned into this worktree
        public List<string> FolderIds { get; set; } = new List<string>();       // (older files) folders made inside this worktree; now Folder.OwnerWorktreeId
        public Dictionary<string, NodePos> Layout { get; set; } = new Dictionary<string, NodePos>();   // this worktree's own folder / order for each node (a copy of Default's when it was made)
        public Dictionary<string, bool> FolderOpen { get; set; } = new Dictionary<string, bool>();     // this worktree's own expanded / collapsed state per folder
    }

    public class Library
    {
        public int LayoutVersion { get; set; }                                   // 3 = every worktree has its own layout and folder state (copied from Default once)
        public List<string> DefaultHiddenPlaylists { get; set; } = new List<string>();   // taken out of Default only (they stay on YouTube and in other worktrees)
        public List<string> DefaultHiddenFolders { get; set; } = new List<string>();
        public List<Folder> Folders { get; set; } = new List<Folder>();
        public List<Playlist> Playlists { get; set; } = new List<Playlist>();
        public List<Worktree> Worktrees { get; set; } = new List<Worktree>();
        public string CurrentWorktreeId { get; set; }                            // null = Default (all playlists)
    }

    public class AppSettings
    {
        public string Theme { get; set; } = "Modern";
        public bool NotesOpen { get; set; } = true;          // the notes boxes under the video list are shown
        public string LastPlaylistId { get; set; }           // the playlist that was open when the app was last used (opened again at start)
        public string ClientId { get; set; } = "";
        public string ClientSecret { get; set; } = "";
    }

    internal static class Store
    {
        // PLAYVAULT_DATA (a folder) redirects all saved data, so a test copy of the app never touches the real library
        private static readonly string Override = Environment.GetEnvironmentVariable("PLAYVAULT_DATA");
        public static string Dir { get; } = Override != null ? Path.Combine(Override, "roaming") : DataFolder(Environment.SpecialFolder.ApplicationData);
        public static string LocalDir { get; } = Override != null ? Path.Combine(Override, "local") : DataFolder(Environment.SpecialFolder.LocalApplicationData);

        // The app was first called "YT Desktop". If that folder is still there and the PlayVault one is not, it is moved across once, so the library,
        // notes, settings, Google sign-in and the browser's own login all carry over. If the move fails (a file is in use) the old folder keeps being used.
        private static string DataFolder(Environment.SpecialFolder where)
        {
            string root = Environment.GetFolderPath(where);
            string now = Path.Combine(root, "PlayVault"), old = Path.Combine(root, "YT Desktop");
            try { if (!Directory.Exists(now) && Directory.Exists(old)) Directory.Move(old, now); }
            catch { }
            return Directory.Exists(now) || !Directory.Exists(old) ? now : old;
        }

        /// <summary>When a saved file was last written (used to notice that another window changed it).</summary>
        public static DateTime Stamp(string file)
        {
            try { string p = Path.Combine(Dir, file); return File.Exists(p) ? File.GetLastWriteTimeUtc(p) : DateTime.MinValue; } catch { return DateTime.MinValue; }
        }

        public static T Load<T>(string file) where T : new()
        {
            try
            {
                string path = Path.Combine(Dir, file);
                if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? new T();
            }
            catch (Exception ex) { Log.Write($"load {file}: {ex.Message}"); }
            return new T();
        }

        // written to a temporary file first and swapped in, so a crash while saving cannot leave a half-written library
        public static void Save<T>(string file, T value)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                string path = Path.Combine(Dir, file), tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, path, true);
            }
            catch (Exception ex) { Log.Write($"save {file}: {ex.Message}"); }
        }
    }

    internal static class Log
    {
        public static void Write(string message)
        {
            try
            {
                Directory.CreateDirectory(Store.Dir);
                File.AppendAllText(Path.Combine(Store.Dir, "log.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {message}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
