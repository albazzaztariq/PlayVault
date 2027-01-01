using System.Windows;
using System.Windows.Media;

namespace PlayVault
{
    public enum RowKind { Header, Folder, Playlist }

    // One line of the library list on the left (a section header, a folder or a playlist). Plain data for the list's template.
    public sealed class NodeRow : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        // dim light: this playlist is the one open in the video pane, but the bright (selected) row is a different one
        private bool _openDim;
        public bool OpenDim { get => _openDim; set { if (_openDim != value) { _openDim = value; PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(OpenDim))); } } }

        public RowKind Kind;
        public Folder Folder;
        public Playlist Playlist;
        public string HeaderText;
        public int Depth;

        public bool Open;                      // folder rows: expanded in the worktree being shown (each worktree keeps its own)
        public Thickness Indent => new Thickness(Depth * 14, 0, 0, 0);
        public FontWeight Weight => Kind == RowKind.Header ? FontWeights.Bold : FontWeights.Normal;
        public string Chevron => Kind == RowKind.Folder ? (Open ? "▾" : "▸") : "";
        // icon-font glyphs (Segoe Fluent Icons / MDL2): open folder, closed folder, list for playlists
        public string Icon => Kind == RowKind.Header ? "" : Kind == RowKind.Folder ? (Open ? "" : "") : "";
        public string Label => Kind == RowKind.Header ? HeaderText : Kind == RowKind.Folder ? Folder.Name : Playlist.Name;
        public string Suffix => Kind == RowKind.Playlist ? $"({Playlist.Videos.Count})" + (Playlist.YouTubeId == null ? " local" : "") : "";
        public Visibility GripVisibility => Kind == RowKind.Header ? Visibility.Collapsed : Visibility.Visible;
        public string Id => Kind == RowKind.Folder ? Folder.Id : Kind == RowKind.Playlist ? Playlist.Id : null;
    }

    // One line of the search results.
    public sealed class SearchHit
    {
        public string Icon { get; set; }               // icon-font glyph
        public string Title { get; set; }
        public string Sub { get; set; }                // where it is (folder path / playlist)
        public Folder Folder;                          // folder / subfolder hits
        public Playlist Playlist;                      // playlist hits, and the playlist a video hit is in
        public VideoEntry Video;                       // video hits
        public string Url;                             // the "search YouTube" line
    }

    // One video in the middle list.
    public sealed class VideoRow : System.ComponentModel.INotifyPropertyChanged
    {
        public VideoEntry Entry;

        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        private void Changed(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));

        // What lights a row up: IsPlaying (the video that is playing in the browser: bright), IsMenuTarget (the row whose right-click menu is open)
        // and IsMultiSelected (rows picked together with Ctrl / Shift): both dim. Hovering is handled by the template.
        private bool _playing, _menuTarget, _multi, _picked;
        public bool IsPicked { get => _picked; set { if (_picked != value) { _picked = value; Changed(nameof(IsPicked)); } } }     // selected (even when it is the only one), for the light
        public bool IsPlaying { get => _playing; set { if (_playing != value) { _playing = value; Changed(nameof(IsPlaying)); } } }
        public bool IsMenuTarget { get => _menuTarget; set { if (_menuTarget != value) { _menuTarget = value; Changed(nameof(IsMenuTarget)); } } }
        public bool IsMultiSelected { get => _multi; set { if (_multi != value) { _multi = value; Changed(nameof(IsMultiSelected)); } } }

        public string TitleText =>
            !Entry.Unavailable ? (string.IsNullOrEmpty(Entry.Title) ? Entry.VideoId : Entry.Title)
            : "⚠ " + (string.IsNullOrEmpty(Entry.Title) ? "Unavailable video (" + Entry.VideoId + ")" : Entry.Title);

        public string SubText =>
            (Entry.Unavailable ? (string.IsNullOrEmpty(Entry.Title) ? "Deleted or private; title never saved. Right-click to look it up" : "Deleted or private on YouTube; title saved by this app")
                                : (string.IsNullOrEmpty(Entry.Channel) ? "" : Entry.Channel))
            + (string.IsNullOrWhiteSpace(Entry.Notes) ? "" : "   ✎ note");

        public double Fade => Entry.Unavailable ? 0.65 : 1.0;
    }
}
