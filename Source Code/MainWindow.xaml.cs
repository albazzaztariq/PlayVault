using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace PlayVault
{
    // Payload carried by a drag: either some videos out of one playlist, or a folder / playlist from the library list.
    internal sealed class DragData
    {
        public string Kind;                       // "video" or "node"
        public string PlaylistId;                 // video drags: the playlist they come from (local id)
        public List<string> VideoIds;
        public string NodeId; public bool IsFolder;     // node drags
        public bool Live;                         // a reorder drag: the list is rearranged while you drag, and the row can be put back on cancel
        public object Row;                        // video drags: the row being dragged
    }

    // Method: the main window. Left: your library (pinned playlists, folders, playlists). Middle: the videos of the selected playlist with notes;
    //         drag videos to reorder them or onto a playlist on the left to move them (hold Ctrl to copy). Right: Chromium (WebView2) showing
    //         youtube.com, or the dashboard of pinned playlists. Everything that opens a video uses that one browser, never a new window.
    public partial class MainWindow : ThemedWindow
    {
        private readonly Library _lib;
        private readonly YouTubeAuth _auth;
        private readonly YouTubeApi _api;
        private readonly ObservableCollection<NodeRow> _rows = new ObservableCollection<NodeRow>();
        private readonly ObservableCollection<VideoRow> _videoRows = new ObservableCollection<VideoRow>();
        private readonly DispatcherTimer _saveTimer;
        private static readonly HttpClient Http = new HttpClient();
        private Playlist _current;
        private bool _suppress;
        private string _currentVideoId, _pendingUrl;
        private NodeRow _ctxRow; private VideoRow _ctxVideo;
        private Point _dragStart; private bool _libDown, _vidDown, _vidDragged;
        private NodeRow _dragRow;
        private readonly Dictionary<FrameworkElement, DateTime> _menuClosed = new Dictionary<FrameworkElement, DateTime>();

        public MainWindow()
        {
            InitializeComponent();
            // open at a size that fits this screen's usable area (never bigger than it), centred in it
            var wa = SystemParameters.WorkArea;
            Width = Math.Min(Width, wa.Width * 0.92); Height = Math.Min(Height, wa.Height * 0.92);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = wa.Left + (wa.Width - Width) / 2; Top = wa.Top + (wa.Height - Height) / 2;
            _lib = Store.Load<Library>("library.json");
            _auth = new YouTubeAuth(() => App.Settings);
            _api = new YouTubeApi(_auth);
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _libStamp = Store.Stamp("library.json");
            _saveTimer.Tick += (s, e) => SaveLibrary();
            Activated += (s, e) => ReloadIfChanged();                  // another PlayVault window may have changed the library meanwhile
            LibraryList.ItemsSource = _rows; VideosList.ItemsSource = _videoRows;
            LibraryList.PreviewMouseRightButtonDown += (s, e) =>
            {
                _ctxRow = RowAt(e.OriginalSource);
                if (_ctxRow == null || _ctxRow.Kind == RowKind.Header) return;
                // the row you right-click lights up (bright) without opening it; the playlist that is open keeps a dimmer light
                _suppress = true; LibraryList.SelectedItem = _ctxRow; _suppress = false;
                _selectedNodeId = _ctxRow.Id; UpdateOpenMarks();
            };
            VideosList.PreviewMouseRightButtonDown += (s, e) =>
            {
                if (_ctxVideo != null) _ctxVideo.IsMenuTarget = false;
                _ctxVideo = VideoAt(e.OriginalSource);
                if (_ctxVideo != null) _ctxVideo.IsMenuTarget = true;          // dim light while its menu is open
            };
            Loaded += async (s, e) =>
            {
                MigrateLayout();
                if (CurrentWorktree == null) _lib.CurrentWorktreeId = null;           // the saved worktree was deleted or never existed
                UpdateWorktreeButton();
                SetNotesOpen(App.Settings.NotesOpen);
                RebuildLibrary();
                var last = _lib.Playlists.FirstOrDefault(p => p.Id == App.Settings.LastPlaylistId);        // open the playlist that was open last time
                if (last != null) { ShowPlaylist(last); SelectPlaylistRow(last); }
                await InitBrowserAsync();
            };
            LibraryPanel.SizeChanged += (s, e) => ArrangeLibraryHeader();
            ApiUsage.Changed += () => Dispatcher.BeginInvoke(new Action(ShowQuota));
            Activated += (s, e) => ShowQuota();                                // another window may have spent credits meanwhile
            // re-read once a minute, so the number drops to 0 by itself when the quota day rolls over while the window stays open
            var quotaTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            quotaTimer.Tick += (s, e) => ShowQuota();
            quotaTimer.Start();
            ShowQuota();
            Closing += (s, e) => SaveLibrary();
            Status("Ready. Sign in under Settings to sync your YouTube playlists; folders, notes and local playlists work without it.");
        }

        // ── browser ──────────────────────────────────────────────────────────────

        private async Task InitBrowserAsync()
        {
            try
            {
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Store.LocalDir, "WebView2"));
                await Web.EnsureCoreWebView2Async(env);
                var core = Web.CoreWebView2;
                core.NewWindowRequested += (s, e) => { e.Handled = true; core.Navigate(e.Uri); };      // never open a second window or tab: reuse this one
                core.SourceChanged += (s, e) => OnBrowserSourceChanged();
                core.HistoryChanged += (s, e) => UpdateNavButtons();
                core.ProcessFailed += (s, e) =>
                {
                    Log.Write("webview process failed: " + e.ProcessFailedKind);
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited) { Status("The embedded browser closed. Restart PlayVault to bring it back."); return; }
                    // a page process that crashed or stopped responding: reload the page so the pane is not left frozen
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive
                        || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.FrameRenderProcessExited)
                    { Status("The page stopped responding; reloading it..."); Dispatcher.BeginInvoke(new Action(() => { try { core.Reload(); } catch { } })); }
                };
                core.NavigationStarting += (s, e) => BeginLoad(e.Uri);
                core.ContentLoading += (s, e) => _loadStage = "receiving the page";
                core.DOMContentLoaded += (s, e) => _loadStage = "page loaded, finishing images and scripts";
                core.NavigationCompleted += (s, e) => EndLoad(e.IsSuccess, e.WebErrorStatus.ToString());
                core.Settings.IsStatusBarEnabled = false;
                // Tells the app when a video finishes (YouTube only continues through playlists that live on YouTube, so a local playlist needs this).
                // The "ended" event of a media element does not bubble, so it is caught on the way down; an ad is the same player, so it is skipped.
                await core.AddScriptToExecuteOnDocumentCreatedAsync(@"
(function () {
  if (window !== window.top) return;
  document.addEventListener('ended', function (e) {
    if (!e.target || e.target.tagName !== 'VIDEO') return;
    var mp = document.getElementById('movie_player');
    if (mp && (mp.classList.contains('ad-showing') || mp.classList.contains('ad-interrupting'))) return;
    var v = new URL(location.href).searchParams.get('v');
    if (v) window.chrome.webview.postMessage(JSON.stringify({ type: 'ended', v: v }));
  }, true);
})();");
                core.WebMessageReceived += (s, e) => OnBrowserMessage(e.WebMessageAsJson);
                core.ContextMenuRequested += OnWebContextMenu;
                core.Navigate(_pendingUrl ?? "https://www.youtube.com");
                _pendingUrl = null;
                UpdateNavButtons();
            }
            catch (Exception ex)
            {
                Log.Write("webview: " + ex);
                Dialogs.Info(this, "Browser unavailable", "The embedded browser could not start. It needs the Microsoft Edge WebView2 Runtime (included with Windows 11 and current Edge).\n\n" + ex.Message);
            }
        }

        private void Navigate(string url)
        {
            if (Web.CoreWebView2 != null) Web.CoreWebView2.Navigate(url); else _pendingUrl = url;
        }

        private void OnBrowserSourceChanged()
        {
            Uri u = null; try { u = new Uri(Web.CoreWebView2.Source); } catch { }
            _currentVideoId = ParseVideoId(u);
            AddCurrentBtn.IsEnabled = _currentVideoId != null;
            UpdateNavButtons();
            HighlightPlaying();
        }

        // Keeps the video list in step with the browser: when the video that is playing (it changes by itself with autoplay, or when you click
        // one on youtube.com) is in the playlist shown in the middle, that row is selected and scrolled into view.
        // lights up the row of the video that is playing (and only that one); with no video open nothing is lit
        private void MarkPlaying()
        {
            foreach (var r in _videoRows) r.IsPlaying = _currentVideoId != null && r.Entry.VideoId == _currentVideoId;
        }

        private void HighlightPlaying()
        {
            MarkPlaying();
            if (_current == null || _currentVideoId == null) return;
            var row = _videoRows.FirstOrDefault(r => r.IsPlaying);
            if (row == null) return;
            _anchor = row;                                   // the playing video is where a Shift+click range starts
            if (VideosList.SelectedItems.Count == 1 && VideosList.SelectedItem == row) return;
            _suppress = true;
            VideosList.SelectedItems.Clear(); VideosList.SelectedItems.Add(row);
            _suppress = false;
            OnVideoSelect(null, null);
            VideosList.ScrollIntoView(row);
        }

        // ── page loading progress in the status bar ─────────────────────────────
        // WebView2 does not report a percentage, so the status line shows what is happening (host, stage) and a running timer, until the page
        // finishes or fails.

        private readonly System.Diagnostics.Stopwatch _loadWatch = new System.Diagnostics.Stopwatch();
        private DispatcherTimer _loadTimer;
        private string _loadHost = "", _loadStage = "";

        private void BeginLoad(string uri)
        {
            try { _loadHost = new Uri(uri).Host; } catch { _loadHost = uri; }
            _loadStage = "connecting";
            _loadWatch.Restart();
            if (_loadTimer == null)
            {
                _loadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                _loadTimer.Tick += (s, e) => ShowLoading();
            }
            _loadTimer.Start();
            ShowLoading();
        }

        private void ShowLoading()
        {
            string dots = new string('.', 1 + (int)(_loadWatch.ElapsedMilliseconds / 400 % 3));
            Status($"Loading {_loadHost}{dots}  {_loadStage}  ({_loadWatch.Elapsed.TotalSeconds:0.0}s)");
        }

        private void EndLoad(bool ok, string error)
        {
            _loadTimer?.Stop(); _loadWatch.Stop();
            string title = Web.CoreWebView2?.DocumentTitle;
            Status(ok ? $"Loaded {(string.IsNullOrWhiteSpace(title) ? _loadHost : title)}  ({_loadWatch.Elapsed.TotalSeconds:0.0}s)"
                      : $"Could not load {_loadHost}: {error}  ({_loadWatch.Elapsed.TotalSeconds:0.0}s)");
        }

        private void UpdateNavButtons()
        {
            BackBtn.IsEnabled = Web.CoreWebView2 != null && Web.CoreWebView2.CanGoBack;
            FwdBtn.IsEnabled = Web.CoreWebView2 != null && Web.CoreWebView2.CanGoForward;
        }

        private static string ParseVideoId(Uri u)
        {
            if (u == null) return null;
            string host = u.Host.ToLowerInvariant();
            if (host == "youtu.be") return u.AbsolutePath.Trim('/');
            if (!host.EndsWith("youtube.com")) return null;
            if (u.AbsolutePath == "/watch") return System.Web.HttpUtility.ParseQueryString(u.Query)["v"];
            if (u.AbsolutePath.StartsWith("/shorts/")) return u.AbsolutePath.Substring(8).Trim('/');
            return null;
        }

        private void OnBack(object s, RoutedEventArgs e) { if (Web.CoreWebView2?.CanGoBack == true) Web.CoreWebView2.GoBack(); }
        private void OnForward(object s, RoutedEventArgs e) { if (Web.CoreWebView2?.CanGoForward == true) Web.CoreWebView2.GoForward(); }
        private void OnReload(object s, RoutedEventArgs e) { Web.CoreWebView2?.Reload(); }
        private void OnSearchKey(object s, KeyEventArgs e) { if (e.Key == Key.Enter) OnSearch(s, e); }

        // ── search ───────────────────────────────────────────────────────────────
        // The search box looks through what the open worktree shows (folders, subfolders, playlists, and the videos in them) and lists the
        // matches in a tab beside "Playlist" in the middle pane; the last line searches YouTube itself. Clicking a line goes to it: a folder or
        // playlist is revealed and selected in the worktree pane (a playlist also opens), and a video is revealed in its playlist and played.
        // Pasting a web address into the box still opens that address.

        private const int MaxHits = 300;

        private void OnSearch(object s, RoutedEventArgs e)
        {
            string q = SearchBox.Text.Trim();
            if (q.Length == 0) return;
            if (q.StartsWith("http", StringComparison.OrdinalIgnoreCase)) { Navigate(q); return; }

            var wt = CurrentWorktree;
            var hits = new List<SearchHit>();
            bool Match(string text) => !string.IsNullOrEmpty(text) && text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0;
            string PathOf(object node)                                   // "Folder / Subfolder" the node sits in, in this worktree's layout
            {
                var names = new List<string>();
                for (var par = PosOf(node, wt).parent; par != null;)
                {
                    var pf = _lib.Folders.FirstOrDefault(x => x.Id == par); if (pf == null) break;
                    names.Insert(0, pf.Name); par = PosOf(pf, wt).parent;
                }
                return string.Join(" / ", names);
            }

            foreach (var f in _lib.Folders.Where(x => FolderVisible(x, wt) && Match(x.Name)))
            {
                string path = PathOf(f);
                hits.Add(new SearchHit { Icon = "", Title = f.Name, Sub = (path.Length == 0 ? "Folder" : "Subfolder in " + path), Folder = f });
            }
            foreach (var p in _lib.Playlists.Where(x => InWorktree(x, wt) && Match(x.Name)))
            {
                string path = PathOf(p);
                hits.Add(new SearchHit { Icon = "", Title = p.Name, Sub = "Playlist" + (path.Length == 0 ? "" : " in " + path) + $"  ·  {p.Videos.Count} videos", Playlist = p });
            }
            int videoHits = 0;
            foreach (var p in _lib.Playlists.Where(x => InWorktree(x, wt)))
                foreach (var v in p.Videos.Where(v => Match(v.Title) || Match(v.Channel) || Match(v.Notes)))
                {
                    if (++videoHits > MaxHits) break;
                    string path = PathOf(p);
                    hits.Add(new SearchHit { Icon = "", Title = string.IsNullOrEmpty(v.Title) ? v.VideoId : v.Title,
                        Sub = (string.IsNullOrEmpty(v.Channel) ? "" : v.Channel + "  ·  ") + "in " + (path.Length == 0 ? "" : path + " / ") + p.Name, Playlist = p, Video = v });
                }
            hits.Add(new SearchHit { Icon = "", Title = $"Search YouTube for \"{q}\"", Sub = "Opens the results in the browser pane", Url = "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(q) });

            SearchResults.ItemsSource = hits;
            SearchSummary.Text = $"{hits.Count - 1} match{(hits.Count - 1 == 1 ? "" : "es")} for \"{q}\"" + (videoHits > MaxHits ? $" (showing the first {MaxHits} videos)" : "") + "  in " + (wt == null ? "Default" : $"\"{wt.Name}\"");
            SetSearchMode(true);
        }

        // while searching, the middle pane shows "Search" and the results in place of the playlist's title, videos and notes
        private void SetSearchMode(bool on)
        {
            SearchPane.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            VideoPane.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            if (!on) SearchResults.ItemsSource = null;
        }

        private void OnExitSearch(object s, RoutedEventArgs e) => SetSearchMode(false);

        private void OnSearchResultClick(object s, MouseButtonEventArgs e)
        {
            if (!(FindParent<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is SearchHit h)) return;
            if (h.Url != null) { Navigate(h.Url); return; }
            var wt = CurrentWorktree;
            object node = h.Folder != null ? (object)h.Folder : h.Playlist;
            // open every folder on the way, so the row exists in the worktree pane
            for (var par = PosOf(node, wt).parent; par != null;)
            {
                var pf = _lib.Folders.FirstOrDefault(x => x.Id == par); if (pf == null) break;
                SetOpenIn(pf, wt, true); par = PosOf(pf, wt).parent;
            }
            string id = h.Folder != null ? h.Folder.Id : h.Playlist.Id;
            _selectedNodeId = id;
            Dirty(); RebuildLibrary();                                   // (selects the row with that id)
            var row = _rows.FirstOrDefault(r => r.Id == id);
            if (row != null) { _suppress = true; LibraryList.SelectedItem = row; _suppress = false; LibraryList.ScrollIntoView(row); }

            if (h.Folder != null) { UpdateOpenMarks(); return; }          // a folder: just show it, the results stay up
            SetSearchMode(false);                                          // a playlist or video: the playlist takes the pane back
            ShowPlaylist(h.Playlist);
            if (h.Video != null)
            {
                var vr = _videoRows.FirstOrDefault(r => r.Entry == h.Video);
                if (vr != null)
                {
                    _suppress = true; VideosList.SelectedItems.Clear(); VideosList.SelectedItems.Add(vr); _suppress = false;
                    OnVideoSelect(null, null);
                    _anchor = vr; VideosList.UpdateLayout(); VideosList.ScrollIntoView(vr);
                }
                PlayVideo(h.Video, h.Playlist);
            }
        }

        // ── right-click menu of the browser pane ─────────────────────────────────
        // The page's own menu (Edge's: "Open link in new window", "Inspect" ...) is replaced by four things: Open Video, Copy Link, Copy Image and
        // Save Image. Text boxes and selected text keep the normal Cut / Copy / Paste menu. A video thumbnail has no image address of its own to
        // copy or save, so its picture is fetched from YouTube by video id. Nothing is shown over empty page.
        private void OnWebContextMenu(object s, CoreWebView2ContextMenuRequestedEventArgs e)
        {
            var t = e.ContextMenuTarget;
            if (t.IsEditable || t.Kind == CoreWebView2ContextMenuTargetKind.SelectedText) return;

            string link = t.HasLinkUri ? t.LinkUri : null;
            string vid = link != null && Uri.TryCreate(link, UriKind.Absolute, out var lu) ? ParseVideoId(lu) : null;
            if (link == null && t.Kind == CoreWebView2ContextMenuTargetKind.Video && _currentVideoId != null)      // right-click on the playing video itself
            { vid = _currentVideoId; link = "https://www.youtube.com/watch?v=" + vid; }
            string image = t.Kind == CoreWebView2ContextMenuTargetKind.Image && t.HasSourceUri ? t.SourceUri : null;

            // The browser's own menu is drawn by the browser and cannot take the app's theme, so it is cancelled and the app's own themed menu is
            // opened at the same spot instead (the same ContextMenu style as every other menu in the app, in whichever theme is active).
            e.Handled = true;
            var menu = new ContextMenu();
            if (link != null)
            {
                string open = link;
                menu.Items.Add(Item(vid != null ? "Open Video" : "Open Link", () => Navigate(open)));
                menu.Items.Add(Item("Copy Link", () => { try { Clipboard.SetText(open); } catch { } }));
            }
            if (image != null || vid != null)
            {
                string img = image, id = vid;
                menu.Items.Add(Item("Copy Image", () => _ = CopyImageAsync(img, id)));
                menu.Items.Add(Item("Save Image", () => _ = SaveImageAsync(img, id)));
            }
            if (menu.Items.Count == 0) return;                          // empty page: no menu
            var pt = e.Location;                                         // pixels inside the browser pane
            var dpi = VisualTreeHelper.GetDpi(Web);
            menu.PlacementTarget = Web;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Relative;
            menu.HorizontalOffset = pt.X / dpi.DpiScaleX; menu.VerticalOffset = pt.Y / dpi.DpiScaleY;
            Dispatcher.BeginInvoke(new Action(() => menu.IsOpen = true));
        }

        // the picture to copy or save: the image itself, or for a video its best thumbnail (the largest size YouTube has, else the standard one)
        private async Task<byte[]> FetchPictureAsync(string imageUrl, string videoId)
        {
            if (imageUrl != null) return await Http.GetByteArrayAsync(imageUrl);
            try { return await Http.GetByteArrayAsync($"https://i.ytimg.com/vi/{videoId}/maxresdefault.jpg"); }
            catch { return await Http.GetByteArrayAsync($"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg"); }
        }

        private async Task CopyImageAsync(string imageUrl, string videoId)
        {
            try
            {
                var bytes = await FetchPictureAsync(imageUrl, videoId);
                var frame = System.Windows.Media.Imaging.BitmapFrame.Create(new MemoryStream(bytes), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                Clipboard.SetImage(frame);
                Status("Image copied.");
            }
            catch (Exception ex) { Log.Write("copy image: " + ex.Message); Status("Could not copy the image: " + ex.Message); }
        }

        private async Task SaveImageAsync(string imageUrl, string videoId)
        {
            try
            {
                var bytes = await FetchPictureAsync(imageUrl, videoId);
                string ext = bytes.Length > 3 && bytes[0] == 0x89 && bytes[1] == 0x50 ? ".png" : bytes.Length > 3 && bytes[0] == 0x52 && bytes[1] == 0x49 ? ".webp" : ".jpg";
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Save Image", FileName = (videoId ?? "image") + ext, DefaultExt = ext,
                    Filter = "Image (*" + ext + ")|*" + ext + "|All files (*.*)|*.*",
                    InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                };
                if (dlg.ShowDialog(this) != true) return;
                File.WriteAllBytes(dlg.FileName, bytes);
                Status("Saved " + dlg.FileName);
            }
            catch (Exception ex) { Log.Write("save image: " + ex.Message); Status("Could not save the image: " + ex.Message); }
        }

        private Playlist _playingFrom;                  // the playlist the playing video was started from (only a local one needs the app to move on)

        private void PlayVideo(VideoEntry v, Playlist p)
        {
            _playingFrom = p;
            Navigate($"https://www.youtube.com/watch?v={v.VideoId}" + (p?.YouTubeId != null ? "&list=" + p.YouTubeId : ""));
        }

        // The page reports that a video finished (see the script added in InitBrowserAsync). For a local playlist this opens the next video of it,
        // skipping ones that are deleted or private; after the last one it stops. A video that is not in that playlist is left alone.
        private void OnBrowserMessage(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                string text = doc.RootElement.ValueKind == JsonValueKind.String ? doc.RootElement.GetString() : json;
                using var msg = JsonDocument.Parse(text);
                if (msg.RootElement.GetProperty("type").GetString() != "ended") return;
                string ended = msg.RootElement.GetProperty("v").GetString();
                var p = _playingFrom;
                if (p == null || p.YouTubeId != null || ended == null) return;
                int i = p.Videos.FindIndex(x => x.VideoId == ended);
                if (i < 0) return;
                var next = p.Videos.Skip(i + 1).FirstOrDefault(x => !x.Unavailable);
                if (next == null) { Status($"Reached the end of \"{p.Name}\"."); return; }
                Status($"Playing next in \"{p.Name}\": {next.Title}");
                PlayVideo(next, p);
            }
            catch (Exception ex) { Log.Write("web message: " + ex.Message); }
        }


        // ── library list ─────────────────────────────────────────────────────────

        private void RebuildLibrary()
        {
            _suppress = true;
            _rows.Clear();
            AddLevel(null, 0);                       // straight into the folders and playlists (the selector above already names the worktree)
            // the bright row is the one last clicked (kept across rebuilds); with nothing clicked yet it is the open playlist
            var bright = _rows.FirstOrDefault(r => r.Id != null && r.Id == _selectedNodeId)
                         ?? (_current != null ? _rows.FirstOrDefault(r => r.Kind == RowKind.Playlist && r.Playlist == _current) : null);
            if (bright != null) LibraryList.SelectedItem = bright;
            _suppress = false;
            UpdateOpenMarks();
            UpdateCounts();
        }

        private string _selectedNodeId;                // the folder / playlist row last clicked or right-clicked (bright highlight)

        // dim light on the open playlist whenever the bright row is some other row
        private void UpdateOpenMarks()
        {
            foreach (var r in _rows) r.OpenDim = r.Kind == RowKind.Playlist && r.Playlist == _current && LibraryList.SelectedItem != r;
        }

        // bottom-left of the window: how many playlists and folders the list shows ("12 Playlists and 3 Folders"; no folders = no "and ... Folders")
        private void UpdateCounts()
        {
            var wt = CurrentWorktree;
            var shown = _lib.Playlists.Where(p => InWorktree(p, wt)).ToList();
            int playlists = shown.Count, videos = shown.Sum(p => p.Videos.Count), folders = _lib.Folders.Count(f => FolderVisible(f, wt));
            string pl = $"{playlists} {(playlists == 1 ? "Playlist" : "Playlists")}", vi = $"{videos} {(videos == 1 ? "Video" : "Videos")}";
            CountsText.Text = folders > 0 ? $"{pl}, {vi}, and {folders} {(folders == 1 ? "Folder" : "Folders")}" : $"{pl} and {vi}";
        }

        private void AddLevel(string parentId, int depth)
        {
            var wt = CurrentWorktree;
            foreach (var node in Siblings(parentId))
            {
                if (node is Folder f)
                {
                    if (!FolderVisible(f, wt)) continue;
                    bool open = IsOpenIn(f, wt);
                    _rows.Add(new NodeRow { Kind = RowKind.Folder, Folder = f, Depth = depth, Open = open });
                    if (open) AddLevel(f.Id, depth + 1);
                }
                else if (node is Playlist p && InWorktree(p, wt))
                    _rows.Add(new NodeRow { Kind = RowKind.Playlist, Playlist = p, Depth = depth });
            }
        }

        // The folders and playlists directly inside one folder (null = top level) as ONE list in their saved order, so a folder can sit below a
        // playlist and the other way round. Items that were never dragged have Order 0: they list folders first, then by name.
        // Only what the CURRENT worktree shows, placed by that worktree's own layout (see PosOf).
        private List<object> Siblings(string parentId) => SiblingsIn(parentId, CurrentWorktree);

        private List<object> SiblingsIn(string parentId, Worktree wt)
        {
            return _lib.Folders.Where(f => FolderVisible(f, wt) && (PosOf(f, wt).parent ?? "") == (parentId ?? "")).Cast<object>()
                .Concat(_lib.Playlists.Where(p => InWorktree(p, wt) && (PosOf(p, wt).parent ?? "") == (parentId ?? "")).Cast<object>())
                .OrderBy(n => PosOf(n, wt).order)
                .ThenBy(n => n is Folder ? 0 : 1)
                .ThenBy(n => n is Folder fo ? fo.Name : ((Playlist)n).Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        // Where a folder or playlist sits (parent folder, place among its siblings) as seen from worktree w. Default (null) uses the fields on
        // the item itself. A custom worktree uses its own Layout entry when it has moved the item, and otherwise looks like Default.
        // Setting a position in a worktree writes only that worktree's Layout, so Default and the other worktrees never change.
        private static (string parent, int order) PosOf(object node, Worktree w)
        {
            string id = node is Folder f0 ? f0.Id : ((Playlist)node).Id;
            if (w != null && w.Layout.TryGetValue(id, out var lp)) return (lp.Parent, lp.Order);
            return node is Folder f ? (f.ParentId, f.Order) : (((Playlist)node).FolderId, ((Playlist)node).Order);
        }

        private static void SetPos(object node, Worktree w, string parent, int order)
        {
            if (w != null) { w.Layout[node is Folder f0 ? f0.Id : ((Playlist)node).Id] = new NodePos { Parent = parent, Order = order }; return; }
            if (node is Folder f) { f.ParentId = parent; f.Order = order; }
            else { var p = (Playlist)node; p.FolderId = parent; p.Order = order; }
        }

        // Each worktree keeps its own copy of the layout and of which folders are open, so what you do in one never shows up in another.
        // A new worktree starts as a copy of Default; a worktree from before this was made gets its copy once, at start-up.
        private void FreezeLayout(Worktree w)
        {
            foreach (var f in _lib.Folders) { if (!w.Layout.ContainsKey(f.Id)) w.Layout[f.Id] = new NodePos { Parent = f.ParentId, Order = f.Order }; if (!w.FolderOpen.ContainsKey(f.Id)) w.FolderOpen[f.Id] = f.Expanded; }
            foreach (var p in _lib.Playlists) if (!w.Layout.ContainsKey(p.Id)) w.Layout[p.Id] = new NodePos { Parent = p.FolderId, Order = p.Order };
        }

        private void MigrateLayout()
        {
            if (_lib.LayoutVersion >= 3) return;
            foreach (var w in _lib.Worktrees) FreezeLayout(w);
            _lib.LayoutVersion = 3; Dirty();
        }

        // expanded / collapsed state of a folder in the worktree being shown (Default keeps it on the folder itself)
        private static bool IsOpenIn(Folder f, Worktree w) => w == null ? f.Expanded : (w.FolderOpen.TryGetValue(f.Id, out var b) ? b : f.Expanded);
        private static void SetOpenIn(Folder f, Worktree w, bool open) { if (w == null) f.Expanded = open; else w.FolderOpen[f.Id] = open; }

        // ── worktrees ────────────────────────────────────────────────────────────
        // A worktree is a named set of playlists. "Default" is no stored set at all: it shows every playlist. In another worktree the list shows
        // only the playlists pinned into it, and only the folders that lead to them.

        private Worktree CurrentWorktree => _lib.Worktrees.FirstOrDefault(w => w.Id == _lib.CurrentWorktreeId);
        // a playlist made inside a worktree shows only there; any other shows in Default and in the worktrees it is pinned into
        // (Default shows every playlist except the ones taken out of Default; a worktree shows the ones pinned into it)
        private bool InWorktree(Playlist p, Worktree w) => p.OwnerWorktreeId != null ? p.OwnerWorktreeId == w?.Id
            : w == null ? !_lib.DefaultHiddenPlaylists.Contains(p.Id) : w.PlaylistIds.Contains(p.Id);
        // a folder made inside a worktree shows only there (even while empty); a shared folder shows in Default (unless taken out of it), and in a worktree only on the way to something it shows
        private bool FolderVisible(Folder f, Worktree w)
        {
            if (f.OwnerWorktreeId != null) return f.OwnerWorktreeId == w?.Id;
            if (w == null) return !_lib.DefaultHiddenFolders.Contains(f.Id);
            if (w.FolderIds.Contains(f.Id)) return true;                        // (FolderIds = shared folders pinned into this worktree)
            return _lib.Playlists.Any(p => InWorktree(p, w) && PosOf(p, w).parent == f.Id) || _lib.Folders.Any(c => PosOf(c, w).parent == f.Id && FolderVisible(c, w));
        }

        // One entry of the worktree selector (the drop-down under "Worktree"); Id is null for Default.
        private sealed class WorktreeChoice { public string Id { get; set; } public string Name { get; set; } public override string ToString() => Name; }
        private bool _selectorBusy;

        // Refills the selector (Default first, then the worktrees by name) and shows the current one without switching anything.
        private void UpdateWorktreeButton()
        {
            _selectorBusy = true;
            var choices = new List<WorktreeChoice> { new WorktreeChoice { Id = null, Name = "Default" } };
            choices.AddRange(_lib.Worktrees.OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase).Select(w => new WorktreeChoice { Id = w.Id, Name = w.Name }));
            WorktreeSelector.ItemsSource = choices;
            WorktreeSelector.SelectedItem = choices.FirstOrDefault(c => c.Id == CurrentWorktree?.Id) ?? choices[0];
            _selectorBusy = false;
        }

        private void OnWorktreeSelected(object s, SelectionChangedEventArgs e)
        {
            if (_selectorBusy || !(WorktreeSelector.SelectedItem is WorktreeChoice c) || c.Id == CurrentWorktree?.Id) return;
            SwitchWorktree(c.Id);
        }

        private void OnNewWorktreeClick(object s, RoutedEventArgs e) => NewWorktree();

        private void SwitchWorktree(string id)
        {
            _lib.CurrentWorktreeId = id;
            Dirty(); UpdateWorktreeButton(); RebuildLibrary();
        }

        // "Worktree" drop-down: the actions on the current worktree (the selector next to it chooses which one is current)
        private void OnWorktreeMenu(object s, RoutedEventArgs e)
        {
            if (JustClosed(WorktreeBtn)) return;
            var menu = new ContextMenu();
            var rename = new MenuItem { Header = "Rename Worktree", IsEnabled = CurrentWorktree != null };
            rename.Click += (a, b) => RenameWorktree();
            menu.Items.Add(rename);
            menu.Items.Add(new Separator());
            var del = new MenuItem { Header = "Delete Worktree", IsEnabled = CurrentWorktree != null };
            del.Click += (a, b) => DeleteWorktree();
            menu.Items.Add(del);
            OpenMenu(menu, WorktreeBtn, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        }

        // The selector and its four buttons share one row. When the pane is dragged narrower than they need, all four buttons drop to a second
        // row under the selector (which then fills the width), so nothing is hidden or overlapped by the "<" fold button.
        private void ArrangeLibraryHeader()
        {
            if (LibraryContent.Visibility != Visibility.Visible) return;
            LibButtons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double need = 100 + LibButtons.DesiredSize.Width;                                      // selector (96 + margins) + buttons
            double room = LibraryPanel.ActualWidth - 2 - 4 - 26;                                   // minus border, padding and the room kept for "<"
            bool wrap = room < need;
            Grid.SetRow(LibButtons, wrap ? 1 : 0); Grid.SetColumn(LibButtons, wrap ? 0 : 1); Grid.SetColumnSpan(LibButtons, wrap ? 2 : 1);
            LibButtons.Margin = wrap ? new Thickness(2, 0, 0, 0) : new Thickness(0);
            Grid.SetColumnSpan(WorktreeSelector, wrap ? 2 : 1);
            WorktreeSelector.Width = wrap ? double.NaN : 96;
            WorktreeSelector.HorizontalAlignment = wrap ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        }

        // "<" / ">" : folds the worktree pane into a thin strip and opens it again (the width it had is kept)
        private double _libWidth = 260;
        private void OnLibraryToggle(object s, RoutedEventArgs e)
        {
            bool open = LibraryContent.Visibility != Visibility.Visible;
            if (!open) _libWidth = LibraryCol.ActualWidth;
            LibraryContent.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            LibraryOpenBtn.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
            LibraryCol.MinWidth = open ? 170 : 0;
            LibraryCol.Width = new GridLength(open ? _libWidth : 26);
            if (open) Dispatcher.BeginInvoke(new Action(ArrangeLibraryHeader), DispatcherPriority.Loaded);
        }

        // asks for a worktree name; null if cancelled or not allowed
        private string AskWorktreeName(string title, string initial, Worktree except)
        {
            string name = Dialogs.Prompt(this, title, "Worktree name:", initial);
            if (name == null) return null;
            if (name.Equals("Default", StringComparison.OrdinalIgnoreCase) || _lib.Worktrees.Any(w => w != except && w.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            { Dialogs.Info(this, title, $"A worktree named \"{name}\" already exists."); return null; }
            return name;
        }

        private Worktree NewWorktree()
        {
            string name = AskWorktreeName("New worktree", "", null);
            if (name == null) return null;
            var w = new Worktree { Name = name };
            FreezeLayout(w);                                         // starts as a copy of Default's layout, then lives its own life
            _lib.Worktrees.Add(w);
            SwitchWorktree(w.Id);
            return w;
        }

        private void RenameWorktree()
        {
            var w = CurrentWorktree; if (w == null) return;
            string name = AskWorktreeName("Rename worktree", w.Name, w);
            if (name == null) return;
            w.Name = name; Dirty(); UpdateWorktreeButton(); RebuildLibrary();       // (the selector is refilled with the new name)
        }

        private void DeleteWorktree()
        {
            var w = CurrentWorktree; if (w == null) return;
            if (!Dialogs.Confirm(this, "Delete worktree", $"Delete the worktree \"{w.Name}\"? Playlists stay on YouTube. Folders and playlists made only in this worktree move to Default.", "Delete")) return;
            // what was made only inside this worktree moves to Default (at the top level) so it is not lost
            foreach (var f in _lib.Folders.Where(x => x.OwnerWorktreeId == w.Id)) { f.OwnerWorktreeId = null; SetPos(f, null, PosOf(f, w).parent, PosOf(f, w).order); }
            foreach (var p in _lib.Playlists.Where(x => x.OwnerWorktreeId == w.Id)) { p.OwnerWorktreeId = null; SetPos(p, null, PosOf(p, w).parent, PosOf(p, w).order); }
            _lib.Worktrees.Remove(w);
            SwitchWorktree(null);
        }

        // the button under the list: choose which worktree the selected playlist is pinned into (choose it again to take it back out)
        private void OnPinToWorktree(object s, RoutedEventArgs e)
        {
            if (JustClosed(PinToWorktreeBtn)) return;
            var p = _current;
            if (p == null) { Dialogs.Info(this, "Pin Playlist to Worktree", "Select a playlist in the list first."); return; }
            var menu = new ContextMenu();
            foreach (var w in _lib.Worktrees.OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var wt = w; bool has = wt.PlaylistIds.Contains(p.Id);
                menu.Items.Add(Item((has ? "✓ " : "    ") + wt.Name + (has ? "   (pinned: click to unpin)" : ""), () =>
                {
                    if (has) wt.PlaylistIds.Remove(p.Id); else { wt.PlaylistIds.Add(p.Id); FreezeLayout(wt); }
                    Dirty(); RebuildLibrary(); Status(has ? $"Took \"{p.Name}\" out of \"{wt.Name}\"." : $"Pinned \"{p.Name}\" to \"{wt.Name}\".");
                }));
            }
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(Item("New worktree...", () => { var w = NewWorktree(); if (w != null) { w.PlaylistIds.Add(p.Id); Dirty(); RebuildLibrary(); Status($"Pinned \"{p.Name}\" to \"{w.Name}\"."); } }));
            OpenMenu(menu, PinToWorktreeBtn, System.Windows.Controls.Primitives.PlacementMode.Top);
        }

        private void SelectPlaylistRow(Playlist p)
        {
            _suppress = true;
            var row = _rows.FirstOrDefault(r => r.Kind == RowKind.Playlist && r.Playlist == p);
            if (row != null) { LibraryList.SelectedItem = row; LibraryList.ScrollIntoView(row); _selectedNodeId = row.Id; }
            _suppress = false;
            UpdateOpenMarks();
        }

        private void OnLibrarySelect(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress) return;
            var row = LibraryList.SelectedItem as NodeRow;
            if (row == null) return;
            _selectedNodeId = row.Id;
            if (row.Kind == RowKind.Folder) { SetOpenIn(row.Folder, CurrentWorktree, !row.Open); Dirty(); RebuildLibrary(); }
            else if (row.Kind == RowKind.Playlist) ShowPlaylist(row.Playlist);
            UpdateOpenMarks();
        }

        private Folder SelectedFolder() => (LibraryList.SelectedItem as NodeRow)?.Folder;

        private void OnNewFolder(object s, RoutedEventArgs e) => NewFolder(SelectedFolder());
        private void OnNewPlaylist(object s, RoutedEventArgs e) => _ = NewPlaylistAsync(SelectedFolder());

        private void NewFolder(Folder parent)
        {
            string name = Dialogs.Prompt(this, "New folder", parent == null ? "Folder name:" : $"Folder name (inside \"{parent.Name}\"):");
            if (name == null) return;
            var folder = new Folder { Name = name, OwnerWorktreeId = CurrentWorktree?.Id };     // made inside a worktree: it exists only there
            _lib.Folders.Add(folder);
            SetPos(folder, CurrentWorktree, parent?.Id, 0);
            if (parent != null) SetOpenIn(parent, CurrentWorktree, true);
            Dirty(); RebuildLibrary();
            Status($"Created folder \"{name}\". Drag playlists onto it to fill it.");
        }

        // Makes a playlist in the worktree being shown, or (explicitWt) in another one: inWt is that worktree (null = Default). Either way a playlist made
        // inside a worktree belongs to it. When it is made in another worktree the open view stays where it is.
        private async Task NewPlaylistAsync(Folder folder, string suggestedName = "", Worktree inWt = null, bool explicitWt = false)
        {
            var wt = explicitWt ? inWt : CurrentWorktree;
            string name = Dialogs.Prompt(this, "New playlist", (folder == null ? "Playlist name" : $"Playlist name (it goes in \"{folder.Name}\")") + (wt != CurrentWorktree ? $" in {(wt == null ? "Default" : "\"" + wt.Name + "\"")}:" : ":"), suggestedName);
            if (name == null) return;
            var p = new Playlist { Name = name, OwnerWorktreeId = wt?.Id };                      // made inside a worktree: it is shown only there
            if (_auth.IsSignedIn && Dialogs.Confirm(this, "New playlist", $"Also create \"{name}\" on YouTube (as a private playlist)?\n\nChoose No to keep it only in this app.", "Create on YouTube", "Local only"))
            {
                try { p.YouTubeId = await _api.CreatePlaylistAsync(name); }
                catch (Exception ex) { Error(ex); return; }
            }
            _lib.Playlists.Add(p);
            SetPos(p, wt, folder?.Id, 0);
            if (folder != null) SetOpenIn(folder, wt, true);
            Dirty(); RebuildLibrary();
            if (wt == CurrentWorktree) { ShowPlaylist(p); SelectPlaylistRow(p); }
        }

        private void OnLibraryMenuOpened(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            menu.Items.Clear();
            var row = _ctxRow;
            if (row?.Kind == RowKind.Playlist)
            {
                var p = row.Playlist;
                menu.Items.Add(Item("Open", () => { ShowPlaylist(p); SelectPlaylistRow(p); }));
                var clipSrc = _lib.Playlists.FirstOrDefault(x => x.Id == _clipPlaylistId);
                if (clipSrc != null && clipSrc != p && _clipVideoIds.Count > 0)
                {
                    var ids = _clipVideoIds.ToList();
                    menu.Items.Add(Item("Move Clipboard Selection to Playlist", async () => { await MoveVideosAsync(clipSrc, ids, p, int.MaxValue, false); _clipVideoIds.Clear(); _clipPlaylistId = null; }));
                    menu.Items.Add(Item("Paste Clipboard Selection into Playlist", () => _ = MoveVideosAsync(clipSrc, ids, p, int.MaxValue, true)));
                }
                menu.Items.Add(Item("Rename...", () => RenamePlaylist(p)));
                if (p.OwnerWorktreeId == null) menu.Items.Add(CopyToWorktreeItem(p));
                var wt = CurrentWorktree;
                string inId = PosOf(p, wt).parent;
                var inFolder = _lib.Folders.FirstOrDefault(x => x.Id == inId);
                if (inFolder != null)
                {
                    // inside a subfolder: offer the top folder of that path (e.g. Documentaries for Documentaries / Computing)
                    var top = inFolder;
                    while (PosOf(top, wt).parent != null) { var up = _lib.Folders.FirstOrDefault(x => x.Id == PosOf(top, wt).parent); if (up == null) break; top = up; }
                    if (top != inFolder)
                    {
                        var topFolder = top;
                        menu.Items.Add(Item($"Move to top folder ({topFolder.Name})", () => { SetPos(p, wt, topFolder.Id, PosOf(p, wt).order); Dirty(); RebuildLibrary(); Status($"Moved \"{p.Name}\" to the folder \"{topFolder.Name}\"."); }));
                    }
                    // out of every folder, to the plain list
                    menu.Items.Add(Item("Remove Playlist from File Directory", () => { SetPos(p, wt, null, PosOf(p, wt).order); Dirty(); RebuildLibrary(); Status($"\"{p.Name}\" is no longer in a folder."); }));
                }
                menu.Items.Add(new Separator());
                // A playlist made inside this worktree exists only here, so there is nothing to "remove from" it: it can only be deleted.
                // Any other playlist can be taken out of THIS worktree (it stays on YouTube and in the others), or deleted for real.
                if (p.OwnerWorktreeId == null)
                    menu.Items.Add(Item(p.YouTubeId != null ? "Remove Playlist from Worktree (Stays on YouTube Account)" : "Remove Playlist from Worktree", () => RemovePlaylistFromWorktree(p)));
                if (p.YouTubeId != null) menu.Items.Add(Item("Delete Playlist From YouTube Account", () => _ = DeletePlaylistOnYouTubeAsync(p)));
                else if (p.OwnerWorktreeId != null || wt == null) menu.Items.Add(Item("Delete Playlist", () => DeleteLocalPlaylist(p)));
            }
            else if (row?.Kind == RowKind.Folder)
            {
                var f = row.Folder;
                menu.Items.Add(Item("New subfolder...", () => NewFolder(f)));
                menu.Items.Add(Item("New playlist here...", () => _ = NewPlaylistAsync(f)));
                menu.Items.Add(Item("Rename...", () => { string n = Dialogs.Prompt(this, "Rename folder", "Folder name:", f.Name); if (n != null) { f.Name = n; Dirty(); RebuildLibrary(); } }));
                if (f.OwnerWorktreeId == null) menu.Items.Add(CopyToWorktreeItem(f));
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Delete Folder But Keep Subfolders", () => DeleteFolder(f, false)));
                menu.Items.Add(Item("Delete Folder and All Subfolders", () => DeleteFolder(f, true)));
            }
            else
            {
                menu.Items.Add(Item("New folder...", () => NewFolder(null)));
                menu.Items.Add(Item("New playlist...", () => _ = NewPlaylistAsync(null)));
            }
        }

        // "Copy To Worktree" side menu: lists every other worktree (and Default, when you are in a worktree). Copying puts the playlist, or the folder with
        // the subfolders and playlists in it, into that worktree with the same arrangement; the originals stay where they are. It is a copy of the
        // placement only (the playlists themselves are shared), and after it the two worktrees go their own ways.
        private MenuItem CopyToWorktreeItem(object node)
        {
            var item = new MenuItem { Header = "Copy To Worktree" };
            var cw = CurrentWorktree;
            var targets = new List<Worktree>();
            if (cw != null) targets.Add(null);                                         // null = Default
            targets.AddRange(_lib.Worktrees.Where(w => w != cw).OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase));
            if (targets.Count == 0) { item.Items.Add(new MenuItem { Header = "(no other worktrees yet)", IsEnabled = false }); return item; }
            foreach (var t in targets)
            {
                var target = t;
                var sub = new MenuItem { Header = target == null ? "Default" : target.Name };
                // where in that worktree it goes: its top level, inside one of its folders, or right after one of its playlists
                sub.Items.Add(Item("Worktree Top", () => CopyToWorktree(node, target, null, null)));
                sub.Items.Add(new Separator());
                FillCopyDestinations(sub, node, target, null);
                item.Items.Add(sub);
            }
            return item;
        }

        // The folders and playlists of the target worktree as a menu: a folder opens a side menu ("Put in this folder" first, then what is in it),
        // a playlist is a spot (the copy goes right after it, in the same folder).
        private void FillCopyDestinations(ItemsControl menu, object node, Worktree target, string parentId)
        {
            foreach (var n in SiblingsIn(parentId, target))
            {
                if (n is Folder f)
                {
                    var fm = new MenuItem { Header = f.Name };
                    var fo = f;
                    fm.Items.Add(Item("Put in this folder", () => CopyToWorktree(node, target, fo.Id, null)));
                    fm.Items.Add(new Separator());
                    FillCopyDestinations(fm, node, target, f.Id);
                    menu.Items.Add(fm);
                }
                else if (n is Playlist p)
                {
                    var pl = p;
                    var pm = Item(p.Name, () => CopyToWorktree(node, target, parentId, pl));
                    pm.ToolTip = "Put the copy right after this playlist";
                    menu.Items.Add(pm);
                }
            }
        }

        private void CopyToWorktree(object node, Worktree target, string destParent, object afterNode)
        {
            var src = CurrentWorktree;
            string dest = target == null ? "Default" : $"\"{target.Name}\"";
            // the folders (this one and everything inside it, as the open worktree shows them) and the playlists inside them
            var folders = new List<Folder>(); var lists = new List<Playlist>();
            if (node is Playlist pl) lists.Add(pl);
            else if (node is Folder root)
            {
                folders.Add(root);
                for (int i = 0; i < folders.Count; i++)
                {
                    var cur = folders[i];
                    foreach (var c in _lib.Folders.Where(x => FolderVisible(x, src) && x.OwnerWorktreeId == null && !folders.Contains(x) && PosOf(x, src).parent == cur.Id)) folders.Add(c);
                    lists.AddRange(_lib.Playlists.Where(p => InWorktree(p, src) && p.OwnerWorktreeId == null && PosOf(p, src).parent == cur.Id && !lists.Contains(p)));
                }
            }
            int added = 0, already = 0;
            if (target != null) FreezeLayout(target);
            foreach (var p in lists)
            {
                if (target == null) { if (_lib.DefaultHiddenPlaylists.Remove(p.Id)) added++; else already++; continue; }
                if (target.PlaylistIds.Contains(p.Id)) { already++; continue; }
                target.PlaylistIds.Add(p.Id); added++;
                var pos = PosOf(p, src);                                              // same arrangement as in the open worktree (the copied item itself is placed below)
                SetPos(p, target, pos.parent, pos.order);
            }
            foreach (var f in folders)
            {
                if (target == null) { _lib.DefaultHiddenFolders.Remove(f.Id); continue; }
                if (!target.FolderIds.Contains(f.Id)) target.FolderIds.Add(f.Id);
                var pos = PosOf(f, src);
                SetPos(f, target, pos.parent, pos.order);
                target.FolderOpen[f.Id] = true;
            }
            // put the copied playlist / folder where it was asked for: the top level, inside a folder, or right after a playlist
            bool intoItself = node is Folder nf && destParent != null && (destParent == nf.Id || folders.Any(x => x.Id == destParent));
            if (added > 0 && !intoItself)
            {
                var sibs = SiblingsIn(destParent, target).Where(n => n != node).ToList();
                int at = sibs.Count;
                if (afterNode != null) { int i = sibs.IndexOf(afterNode); if (i >= 0) at = i + 1; }
                sibs.Insert(at, node);
                for (int i = 0; i < sibs.Count; i++) SetPos(sibs[i], target, destParent, i);
                if (destParent != null) { var df = _lib.Folders.FirstOrDefault(x => x.Id == destParent); if (df != null) SetOpenIn(df, target, true); }
            }
            Dirty(); RebuildLibrary();
            string what = node is Folder fo ? $"the folder \"{fo.Name}\" ({lists.Count} playlist{(lists.Count == 1 ? "" : "s")})" : $"\"{((Playlist)node).Name}\"";
            Status(added == 0 && already > 0 ? $"{what} is already in {dest}." : $"Copied {what} to {dest}. The original stays where it is.");
        }

        private int NextOrder(Worktree w) => _lib.Folders.Cast<object>().Concat(_lib.Playlists).Select(n => PosOf(n, w)).Where(p => p.parent == null).Select(p => p.order).DefaultIfEmpty(-1).Max() + 1;

        // Deletes a folder. allSubfolders = false: only this folder goes; its subfolders and playlists move up one level.
        // allSubfolders = true: this folder, every folder inside it (as the current worktree shows them) and the playlists inside them go, like
        // deleting a folder in Windows. A playlist that lives on YouTube is only removed from this app (it returns at the next sync); nothing
        // is ever deleted from YouTube itself.
        private void DeleteFolder(Folder f, bool allSubfolders)
        {
            var cw = CurrentWorktree;
            var doomed = new HashSet<string> { f.Id };
            if (allSubfolders)
                for (bool grew = true; grew;)
                {
                    grew = false;
                    foreach (var c in _lib.Folders)
                        if (!doomed.Contains(c.Id) && PosOf(c, cw).parent != null && doomed.Contains(PosOf(c, cw).parent)) { doomed.Add(c.Id); grew = true; }
                }
            int subs = doomed.Count - 1;
            // "and all subfolders" deletes everything inside, like deleting a folder in Windows: the playlists in those folders are removed too
            var doomedLists = allSubfolders
                ? _lib.Playlists.Where(p => InWorktree(p, cw) && PosOf(p, cw).parent != null && doomed.Contains(PosOf(p, cw).parent)).ToList()
                : new List<Playlist>();
            // What "delete" means depends on where it is done: in Default or in a worktree it only takes things out of THAT one. A folder or playlist
            // that was made inside this worktree exists only here, so those are deleted for real. Nothing is ever deleted from YouTube here.
            string where = cw == null ? "Default" : "this worktree";
            var ownedLists = doomedLists.Where(p => p.OwnerWorktreeId != null).ToList();
            int shared = doomedLists.Count - ownedLists.Count;
            string msg;
            if (!allSubfolders) msg = $"Delete the folder \"{f.Name}\" from {where}? Its playlists and subfolders move up one level.";
            else
            {
                msg = $"Delete the folder \"{f.Name}\"" + (subs > 0 ? $" and its {subs} subfolder{(subs == 1 ? "" : "s")}" : "") + $" from {where}, with everything inside ({doomedLists.Count} playlist{(doomedLists.Count == 1 ? "" : "s")})?";
                if (shared > 0) msg += $"\n\n{shared} playlist{(shared == 1 ? " is" : "s are")} only taken out of {where}; {(shared == 1 ? "it stays" : "they stay")} on YouTube and in your other worktrees.";
                if (ownedLists.Count > 0) msg += $"\n\n{ownedLists.Count} playlist{(ownedLists.Count == 1 ? " was" : "s were")} made only in this worktree and will be deleted for good (with the videos and notes in {(ownedLists.Count == 1 ? "it" : "them")}).";
            }
            // nothing in it to lose (no playlists in the folders going, and for "keep subfolders" no subfolders either): delete without asking
            bool empty = allSubfolders
                ? !_lib.Playlists.Any(p => InWorktree(p, cw) && PosOf(p, cw).parent != null && doomed.Contains(PosOf(p, cw).parent))
                : !_lib.Folders.Any(c => FolderVisible(c, cw) && PosOf(c, cw).parent == f.Id) && !_lib.Playlists.Any(p => InWorktree(p, cw) && PosOf(p, cw).parent == f.Id);
            if (!empty && !Dialogs.Confirm(this, "Delete folder", msg, "Delete")) return;

            // whatever stays but sat inside a deleted folder moves up to where the deleted folder was (in this worktree's layout only)
            string up = PosOf(f, cw).parent;
            var gone = new HashSet<string>(doomedLists.Select(p => p.Id));
            foreach (var n in _lib.Folders.Where(x => !doomed.Contains(x.Id) && FolderVisible(x, cw)).Cast<object>().Concat(_lib.Playlists.Where(p => !gone.Contains(p.Id) && InWorktree(p, cw))))
            {
                string par = PosOf(n, cw).parent;
                if (par != null && doomed.Contains(par)) SetPos(n, cw, up, PosOf(n, cw).order);
            }

            foreach (var p in doomedLists)
            {
                if (p.OwnerWorktreeId != null) RemovePlaylistEverywhere(p);
                else if (cw == null) { if (!_lib.DefaultHiddenPlaylists.Contains(p.Id)) _lib.DefaultHiddenPlaylists.Add(p.Id); }
                else cw.PlaylistIds.Remove(p.Id);
                if (_current == p && !InWorktree(p, cw)) { _current = null; ShowPlaylist(null); }
            }
            foreach (var id in doomed)
            {
                var fo = _lib.Folders.FirstOrDefault(x => x.Id == id); if (fo == null) continue;
                if (fo.OwnerWorktreeId != null) { _lib.Folders.Remove(fo); foreach (var w in _lib.Worktrees) { w.Layout.Remove(id); w.FolderOpen.Remove(id); w.FolderIds.Remove(id); } }
                else if (cw == null) { if (!_lib.DefaultHiddenFolders.Contains(id)) _lib.DefaultHiddenFolders.Add(id); }
                else cw.FolderIds.Remove(id);
            }
            Dirty(); RebuildLibrary();
            Status(allSubfolders ? $"Deleted \"{f.Name}\", {subs} subfolder(s) and {doomedLists.Count} playlist(s)." : $"Deleted the folder \"{f.Name}\".");
        }

        private void RenamePlaylist(Playlist p)
        {
            string n = Dialogs.Prompt(this, "Rename playlist", p.YouTubeId != null ? "Playlist name (changes it in this app only):" : "Playlist name:", p.Name);
            if (n == null) return;
            p.Name = n; Dirty(); RebuildLibrary(); if (_current == p) ShowPlaylist(p);
        }

        // takes a playlist out of the worktree being shown, and only that one (it stays on YouTube and in every other worktree);
        // in Default it is hidden from Default only
        private void RemovePlaylistFromWorktree(Playlist p)
        {
            var wt = CurrentWorktree;
            if (wt == null) { if (!_lib.DefaultHiddenPlaylists.Contains(p.Id)) _lib.DefaultHiddenPlaylists.Add(p.Id); }
            else wt.PlaylistIds.Remove(p.Id);
            if (_current == p) { _current = null; ShowPlaylist(null); }
            Dirty(); RebuildLibrary();
            Status($"Took \"{p.Name}\" out of {(wt == null ? "Default" : "\"" + wt.Name + "\"")}." + (p.YouTubeId != null ? " It is still on your YouTube account." : ""));
        }

        // forgets a playlist everywhere in this app (every worktree's pins and layout)
        private void RemovePlaylistEverywhere(Playlist p)
        {
            _lib.Playlists.Remove(p);
            _lib.DefaultHiddenPlaylists.Remove(p.Id);
            foreach (var w in _lib.Worktrees) { w.PlaylistIds.Remove(p.Id); w.Layout.Remove(p.Id); }
            if (_current == p) { _current = null; ShowPlaylist(null); }
        }

        // Deletes a playlist that exists only in this app (made here, with no YouTube copy): gone for good, with its videos and notes.
        private void DeleteLocalPlaylist(Playlist p)
        {
            if (!Dialogs.Confirm(this, "Delete playlist", $"Delete the local playlist \"{p.Name}\" for good, with its videos and notes? It is not on YouTube, so this cannot be undone.", "Delete")) return;
            RemovePlaylistEverywhere(p);
            Dirty(); RebuildLibrary();
        }

        // Deletes the playlist on YouTube itself. This is the one action that reaches every worktree, because the playlist stops existing.
        private async Task DeletePlaylistOnYouTubeAsync(Playlist p)
        {
            if (p.YouTubeId == null) return;
            if (!_auth.IsSignedIn) { Dialogs.Info(this, "Sign in first", "Deleting a playlist on YouTube needs you to be signed in (Settings)."); return; }
            if (!Dialogs.Confirm(this, "Delete on YouTube", $"Delete \"{p.Name}\" ({p.Videos.Count} videos) from your YouTube account?\n\nIt is deleted on YouTube itself, so it disappears from every worktree and from Default. This cannot be undone.", "Delete on YouTube")) return;
            try { await _api.DeletePlaylistAsync(p.YouTubeId); }
            catch (Exception ex) { Error(ex); return; }
            RemovePlaylistEverywhere(p);
            Dirty(); RebuildLibrary();
            Status($"Deleted \"{p.Name}\" on your YouTube account.");
        }

        // ── the selected playlist ────────────────────────────────────────────────

        private void ShowPlaylist(Playlist p)
        {
            _current = p;
            _suppress = true;
            NotesBox.IsEnabled = p != null;
            NotesLabel.Text = p != null ? "Playlist Notes" : "Playlist Notes  (open a playlist to write notes)";
            NotesBox.Text = p?.Notes ?? "";
            if (p != null && App.Settings.LastPlaylistId != p.Id) { App.Settings.LastPlaylistId = p.Id; Store.Save("settings.json", App.Settings); }
            PlaylistTitle.Text = p?.Name ?? "No playlist selected";
            PlaylistInfo.Text = p == null ? "" : (p.YouTubeId != null ? "YouTube playlist" : "Local playlist") + $"  ·  {p.Videos.Count} videos";
            _suppress = false;
            RefreshVideos();
            UpdateOpenMarks();
        }

        private void RefreshVideos(IEnumerable<VideoEntry> reselect = null)
        {
            _suppress = true;
            _videoRows.Clear();
            if (_current != null) foreach (var v in _current.Videos) _videoRows.Add(new VideoRow { Entry = v });
            MarkPlaying();
            if (reselect != null) { var set = new HashSet<VideoEntry>(reselect); foreach (var r in _videoRows.Where(r => set.Contains(r.Entry))) VideosList.SelectedItems.Add(r); }
            _suppress = false;
            OnVideoSelect(null, null);
        }

        // caret button: folds the notes boxes away (the video list takes the space) or brings them back
        private void OnNotesToggle(object s, MouseButtonEventArgs e)
        {
            SetNotesOpen(NotesPanel.Visibility != Visibility.Visible);
            App.Settings.NotesOpen = NotesPanel.Visibility == Visibility.Visible; Store.Save("settings.json", App.Settings);
        }

        // open: both notes boxes show and the caret points down ("fold away"); closed: only the bar shows and the caret points up
        // The notes pane can be dragged shorter only down to the size where every box it shows still has room to type in: the caret bar, "Playlist Notes"
        // with its box, and (while a video is selected) "Video Notes" with its box. Folded away, it is just the caret bar.
        // (a box needs about 28 px for one line of text without a scroll bar appearing; the rest is the caret bar, the label rows and the margins)
        private const double NotesMinWithVideo = 154, NotesMinPlaylistOnly = 90;
        private void UpdateNotesMinHeight()
        {
            bool open = NotesPanel.Visibility == Visibility.Visible;
            bool video = VideoNotesBox.Visibility == Visibility.Visible;
            NotesRow.MinHeight = !open ? 0 : video ? NotesMinWithVideo : NotesMinPlaylistOnly;
        }

        private double _notesHeight = 190;            // the height the notes had when they were last open (dragged with the bar above them)
        private void SetNotesOpen(bool open)
        {
            if (!open && NotesRow.Height.IsAbsolute && NotesPanel.Visibility == Visibility.Visible && NotesRow.ActualHeight > 40) _notesHeight = NotesRow.ActualHeight;
            NotesRow.Height = open ? new GridLength(_notesHeight) : GridLength.Auto;       // closed: just the slim caret bar
            NotesSplitter.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            NotesPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            UpdateNotesMinHeight();
            NotesCaret.Text = open ? "" : "";
            NotesHandle.ToolTip = open ? "Hide notes" : "Show notes";
        }
        private void OnNotesChanged(object s, TextChangedEventArgs e) { if (!_suppress && _current != null) { _current.Notes = NotesBox.Text; Dirty(); } }

        private void OnVideoSelect(object s, SelectionChangedEventArgs e)
        {
            if (_suppress) return;
            _suppress = true;
            bool several = VideosList.SelectedItems.Count > 1;
            foreach (var r in _videoRows) { bool sel = VideosList.SelectedItems.Contains(r); r.IsMultiSelected = several && sel; r.IsPicked = sel; }
            var one = VideosList.SelectedItems.Count == 1 ? (VideosList.SelectedItem as VideoRow) : null;
            VideoNotesBox.IsEnabled = one != null;
            // the Video Notes label, box and Save button exist only while exactly one video is selected
            VideoNotesHeader.Visibility = VideoNotesBox.Visibility = one != null ? Visibility.Visible : Visibility.Collapsed;
            VideoNotesRow.Height = one != null ? new GridLength(1, GridUnitType.Star) : new GridLength(0);       // the Playlist Notes box takes all the room when there is no video box
            UpdateNotesMinHeight();
            VideoNotesBox.Text = one?.Entry.Notes ?? "";
            _suppress = false;
        }

        // floppy-disk buttons: write the notes to disk right now (they are also saved by themselves a moment after you stop typing)
        private void OnSaveNotes(object s, RoutedEventArgs e)
        {
            _saveTimer.Stop();
            SaveLibrary();
            Status("Notes saved.");
        }

        private void OnVideoNotesChanged(object s, TextChangedEventArgs e)
        {
            if (_suppress) return;
            if (VideosList.SelectedItems.Count == 1 && VideosList.SelectedItem is VideoRow r) { r.Entry.Notes = VideoNotesBox.Text; Dirty(); }
        }

        // one click on a video plays it (not when Ctrl / Shift is held to select several, and not at the end of a drag)
        private void OnVideosMouseUp(object s, MouseButtonEventArgs e)
        {
            _vidDown = false;
            if (_collapseTo != null && !_vidDragged)              // a plain click on one of several selected rows: select just that one
            {
                VideosList.SelectedItems.Clear(); VideosList.SelectedItems.Add(_collapseTo);
            }
            _collapseTo = null;
            if (_vidDragged || _vidGrip || Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
            if (VideoAt(e.OriginalSource) is VideoRow r) PlayVideo(r.Entry, _current);
        }

        private VideoRow _collapseTo, _anchor;                   // _anchor: where Shift+click ranges start

        // The app's own clipboard for videos (Ctrl+C in the video list): which playlist they came from and which videos. The right-click menu of a
        // playlist in the worktree can then move or paste them there. (No Ctrl+V on purpose.)
        private string _clipPlaylistId; private List<string> _clipVideoIds = new List<string>();

        private void CopySelectedVideos()
        {
            if (_current == null) return;
            var rows = VideosList.SelectedItems.Cast<VideoRow>().OrderBy(r => _videoRows.IndexOf(r)).ToList();
            if (rows.Count == 0) return;
            _clipPlaylistId = _current.Id; _clipVideoIds = rows.Select(r => r.Entry.VideoId).ToList();
            try { Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(r => "https://www.youtube.com/watch?v=" + r.Entry.VideoId))); } catch { }
            Status($"Copied {rows.Count} video(s) from \"{_current.Name}\". Right-click a playlist in the worktree to move or paste them there.");
        }

        private void OnVideoKey(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && VideosList.SelectedItem is VideoRow r) PlayVideo(r.Entry, _current);
            else if (e.Key == Key.Delete) _ = RemoveSelectedVideosAsync();
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopySelectedVideos(); e.Handled = true; }
        }

        private void OnVideoMenuClosed(object sender, RoutedEventArgs e)
        {
            if (_ctxVideo != null) _ctxVideo.IsMenuTarget = false;            // the light goes out once the menu is gone (hovering still lights the row)
        }

        private void OnVideoMenuOpened(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            menu.Items.Clear();
            var r = _ctxVideo ?? VideosList.SelectedItem as VideoRow;
            if (r == null) { menu.Items.Add(new MenuItem { Header = "(no video here)", IsEnabled = false }); return; }
            var v = r.Entry;
            menu.Items.Add(Item("Play", () => PlayVideo(v, _current)));
            // "Add to..." acts on all selected videos when the one you right-clicked is part of the selection, otherwise on just that one
            var targets = VideosList.SelectedItems.Cast<VideoRow>().Any(x => x == r) && VideosList.SelectedItems.Count > 1
                ? VideosList.SelectedItems.Cast<VideoRow>().Select(x => x.Entry).ToList() : new List<VideoEntry> { v };
            var add = new MenuItem { Header = targets.Count > 1 ? $"Add {targets.Count} videos to..." : "Add this video to..." };
            System.Windows.Automation.AutomationProperties.SetName(add, "Add this video to...");
            FillAddMenu(add, null, CurrentWorktree, targets);
            menu.Items.Add(add);
            // "Copy To Worktree": the same pick-a-playlist menu, but for the tree of another worktree (or Default), so a video can go straight into a playlist there
            var others = new List<Worktree>();
            if (CurrentWorktree != null) others.Add(null);
            others.AddRange(_lib.Worktrees.Where(w => w != CurrentWorktree).OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase));
            if (others.Count > 0)
            {
                var copyTo = new MenuItem { Header = targets.Count > 1 ? $"Copy {targets.Count} videos To Worktree" : "Copy To Worktree" };
                foreach (var o in others)
                {
                    var sub = new MenuItem { Header = o == null ? "Default" : o.Name };
                    FillAddMenu(sub, null, o, targets);
                    if (sub.Items.Count == 0) sub.IsEnabled = false;
                    copyTo.Items.Add(sub);
                }
                menu.Items.Add(copyTo);
            }
            menu.Items.Add(Item("Copy link", () => { try { Clipboard.SetText("https://www.youtube.com/watch?v=" + v.VideoId); } catch { } }));
            if (v.Unavailable)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(Item("Look it up on the Wayback Machine", () => Navigate("https://web.archive.org/web/*/https://www.youtube.com/watch?v=" + v.VideoId)));
                menu.Items.Add(Item("Search the web for this video ID", () => Navigate("https://www.google.com/search?q=%22" + v.VideoId + "%22")));
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Remove from this playlist", () => _ = RemoveSelectedVideosAsync()));
        }

        private async Task RemoveSelectedVideosAsync()
        {
            if (_current == null) return;
            var rows = VideosList.SelectedItems.Cast<VideoRow>().ToList();
            if (rows.Count == 0) return;
            if (_current.YouTubeId != null && !_auth.IsSignedIn) { Dialogs.Info(this, "Sign in first", "This playlist lives on YouTube, so removing videos needs you to be signed in (Settings)."); return; }
            if (!Dialogs.Confirm(this, "Remove videos", $"Remove {rows.Count} video(s) from \"{_current.Name}\"" + (_current.YouTubeId != null ? " (also on YouTube)?" : "?"), "Remove")) return;
            foreach (var r in rows)
            {
                try { if (_current.YouTubeId != null && r.Entry.PlaylistItemId != null) await _api.RemoveAsync(r.Entry.PlaylistItemId); _current.Videos.Remove(r.Entry); }
                catch (Exception ex) { Error(ex); break; }
            }
            Dirty(); RefreshVideos(); RebuildLibrary();
        }

        // ── drag and drop ────────────────────────────────────────────────────────

        private static T FindParent<T>(DependencyObject d) where T : DependencyObject
        {
            while (d != null && !(d is T)) d = d is Visual || d is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as T;
        }

        private NodeRow RowAt(object source) => (source as DependencyObject) is DependencyObject d ? FindParent<ListBoxItem>(d)?.DataContext as NodeRow : null;
        private VideoRow VideoAt(object source) => (source as DependencyObject) is DependencyObject d ? FindParent<ListBoxItem>(d)?.DataContext as VideoRow : null;

        private static bool FarEnough(Point a, Point b) =>
            Math.Abs(a.X - b.X) > SystemParameters.MinimumHorizontalDragDistance || Math.Abs(a.Y - b.Y) > SystemParameters.MinimumVerticalDragDistance;

        // ── reordering the videos of a playlist ──────────────────────────────────
        // Press the hamburger grip on a row and drag (same as the "Manage SysInternals Shortcuts" list in UniShell): a copy of the row follows the
        // mouse, the real row stays in the list dimmed as the marker, and as you pass over other rows they slide out of the way at once. Letting go
        // keeps the order (and applies it on YouTube for a synced playlist); Esc, or letting go outside the list, puts everything back.
        // Dropping on a playlist in the library moves the video there instead.

        private readonly DragGhost _ghost = new DragGhost();
        private VideoRow _vidDragRow;
        private Point _vidGrab, _libGrab;
        private bool _vidGrip, _vidCommitted;

        private void OnDragFeedback(object s, GiveFeedbackEventArgs e) => _ghost.Move();

        private void OnVideosMouseDown(object s, MouseButtonEventArgs e)
        {
            _dragStart = e.GetPosition(null); _vidDragged = false; _vidGrip = false; _vidDown = false; _collapseTo = null;
            var row = VideoAt(e.OriginalSource);
            if (row == null) return;
            if (!IsGrip(e.OriginalSource))
            {
                // Shift+click selects from the anchor (the video you last clicked, or the one that is playing) down or up to this one. ListBox's
                // own anchor is lost whenever the playing video is selected by code, which made it start at the top of the list.
                var mods = Keyboard.Modifiers;
                if (mods.HasFlag(ModifierKeys.Shift))
                {
                    var anchor = _anchor != null && _videoRows.Contains(_anchor) ? _anchor : (_videoRows.FirstOrDefault(r => r.IsPlaying) ?? VideosList.SelectedItem as VideoRow ?? _videoRows.FirstOrDefault());
                    int a = _videoRows.IndexOf(anchor), b = _videoRows.IndexOf(row);
                    if (a >= 0 && b >= 0)
                    {
                        if (!mods.HasFlag(ModifierKeys.Control)) VideosList.SelectedItems.Clear();
                        for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) if (!VideosList.SelectedItems.Contains(_videoRows[i])) VideosList.SelectedItems.Add(_videoRows[i]);
                        _anchor = anchor;
                        e.Handled = true; return;
                    }
                }
                else _anchor = row;
                // Pressing the body of a row can start a drag too (to drop the video(s) on a playlist in the worktree). Pressing a row that is
                // part of a multi-selection keeps the selection (so all of it can be dragged); if it turns out to be a plain click the
                // selection narrows to that row on release.
                _vidDown = true; _vidDragRow = row;
                var plain = Keyboard.Modifiers == ModifierKeys.None;
                if (plain && row.IsMultiSelected && VideosList.SelectedItems.Count > 1) { _collapseTo = row; e.Handled = true; }
                return;
            }
            _vidGrip = _vidDown = true; _vidDragRow = row;
            var item = FindParent<ListBoxItem>((DependencyObject)e.OriginalSource);
            _vidGrab = item != null ? e.GetPosition(item) : new Point(8, 8);
            e.Handled = true;                                    // the grip only drags: no selecting, no playing
        }

        private void OnVideosMouseMove(object s, MouseEventArgs e)
        {
            if (!_vidDown || e.LeftButton != MouseButtonState.Pressed || _current == null || !FarEnough(_dragStart, e.GetPosition(null))) return;
            _vidDown = false; _vidDragged = true;
            var row = _vidDragRow; if (row == null) return;

            bool group = row.IsMultiSelected;                    // dragging one of several selected videos carries them all (no live reorder then)
            var ids = group ? VideosList.SelectedItems.Cast<VideoRow>().OrderBy(r => _videoRows.IndexOf(r)).Select(r => r.Entry.VideoId).ToList()
                            : new List<string> { row.Entry.VideoId };
            // only the hamburger grip reorders live; dragging a row by its body just carries the video(s) to a playlist on the left
            var data = new DragData { Kind = "video", PlaylistId = _current.Id, VideoIds = ids, Row = row, Live = !group && _vidGrip };
            var item = VideosList.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
            _vidCommitted = false;
            _ghost.Show(this, group ? $"{ids.Count} videos" : row.TitleText, item?.ActualWidth ?? 300, item?.ActualHeight ?? 40, _vidGrab);
            if (item != null) item.Opacity = 0.35;
            VideosList.GiveFeedback += OnDragFeedback;
            try { DragDrop.DoDragDrop(VideosList, new DataObject("YTD", data), DragDropEffects.Move | DragDropEffects.Copy); }
            finally
            {
                VideosList.GiveFeedback -= OnDragFeedback; _ghost.Close();
                if (data.Live && !_vidCommitted) RefreshVideos();            // cancelled, or the video went to another playlist: rows again as saved
                else DimVideoRow(row, 1.0);
            }
        }

        private void DimVideoRow(VideoRow row, double opacity)
        {
            if (VideosList.ItemContainerGenerator.ContainerFromItem(row) is UIElement el) el.Opacity = opacity;
        }

        private void OnVideosDragOver(object s, DragEventArgs e)
        {
            e.Handled = true;
            if (!(e.Data.GetData("YTD") is DragData d) || d.Kind != "video" || !d.Live || d.PlaylistId != _current?.Id || !(d.Row is VideoRow row)) { e.Effects = DragDropEffects.None; return; }
            e.Effects = DragDropEffects.Move;
            AutoScroll(VideosList, e.GetPosition(VideosList));

            int from = _videoRows.IndexOf(row), to = from;
            if (from < 0) return;
            var lbi = FindParent<ListBoxItem>(e.OriginalSource as DependencyObject);
            if (lbi != null) to = VideosList.ItemContainerGenerator.IndexFromContainer(lbi);
            else if (_videoRows.Count > 0)
            {
                // over empty space: above the first row means the top, below the last row means the bottom
                var first = VideosList.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement;
                var last = VideosList.ItemContainerGenerator.ContainerFromIndex(_videoRows.Count - 1) as FrameworkElement;
                double y = e.GetPosition(VideosList).Y;
                if (last != null && y > last.TranslatePoint(new Point(0, last.ActualHeight), VideosList).Y) to = _videoRows.Count - 1;
                else if (first != null && y < first.TranslatePoint(new Point(0, 0), VideosList).Y) to = 0;
            }
            if (to >= 0 && to != from)
            {
                _videoRows.Move(from, to);               // the other row slides out of the way right now
                VideosList.UpdateLayout();               // so the next move tests the rows where they now are
                DimVideoRow(row, 0.35);                  // the row may have been given a fresh container
            }
        }

        private async void OnVideosDrop(object s, DragEventArgs e)
        {
            e.Handled = true;
            if (!(e.Data.GetData("YTD") is DragData d) || d.Kind != "video" || !d.Live || _current == null || d.PlaylistId != _current.Id || !(d.Row is VideoRow row)) return;
            var pl = _current;
            var entries = _videoRows.Select(r => r.Entry).ToList();
            if (entries.SequenceEqual(pl.Videos)) { _vidCommitted = true; return; }                  // dropped where it started
            if (pl.YouTubeId != null && !_auth.IsSignedIn) { Status("Sign in (Settings) to reorder a YouTube playlist; the order was put back."); return; }   // not committed: rows revert

            var previous = pl.Videos;
            int newIndex = _videoRows.IndexOf(row);
            pl.Videos = entries; _vidCommitted = true; Dirty();                                      // keep the new order on screen right away
            if (pl.YouTubeId == null || row.Entry.PlaylistItemId == null) { Status($"Moved \"{row.Entry.Title}\" to position {newIndex + 1}."); return; }
            try { await _api.MoveAsync(row.Entry.PlaylistItemId, pl.YouTubeId, row.Entry.VideoId, newIndex); Status($"Moved \"{row.Entry.Title}\" to position {newIndex + 1} (also on YouTube)."); }
            catch (Exception ex) { pl.Videos = previous; Dirty(); if (_current == pl) RefreshVideos(); Error(ex); }
        }

        // scrolls a list while the mouse is within a row's height of its top or bottom edge during a drag
        private static void AutoScroll(ListBox list, Point p)
        {
            var sv = FindVisualChild<ScrollViewer>(list);
            if (sv == null) return;
            if (p.Y < 28) sv.LineUp(); else if (p.Y > list.ActualHeight - 28) sv.LineDown();
        }

        private static T FindVisualChild<T>(DependencyObject root) where T : DependencyObject
        {
            if (root is T hit) return hit;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var f = FindVisualChild<T>(VisualTreeHelper.GetChild(root, i)); if (f != null) return f; }
            return null;
        }

        // Library rows are dragged by the hamburger grip that appears at the right end of a row on hover (like the worktree list in UniShell).
        private static bool IsGrip(object source)
        {
            for (var d = source as DependencyObject; d != null; d = (d is Visual || d is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetParent(d) : null)
                if (d is FrameworkElement fe && fe.Tag as string == "grip") return true;
            return false;
        }

        private void OnLibraryMouseDown(object s, MouseButtonEventArgs e)
        {
            _dragStart = e.GetPosition(null);
            _dragRow = RowAt(e.OriginalSource);
            _libDown = _dragRow != null && _dragRow.Kind != RowKind.Header && IsGrip(e.OriginalSource);
            // clicking the already-highlighted playlist (e.g. after a right-click highlighted it) raises no selection change, so open it here
            if (!_libDown && _dragRow != null && _dragRow.Kind == RowKind.Playlist && LibraryList.SelectedItem == _dragRow && _current != _dragRow.Playlist)
            { ShowPlaylist(_dragRow.Playlist); UpdateOpenMarks(); }
            else if (!_libDown && _dragRow != null && _dragRow.Kind == RowKind.Folder && LibraryList.SelectedItem == _dragRow)
            { SetOpenIn(_dragRow.Folder, CurrentWorktree, !_dragRow.Open); Dirty(); RebuildLibrary(); e.Handled = true; }
            if (_libDown)
            {
                var item = FindParent<ListBoxItem>((DependencyObject)e.OriginalSource);
                _libGrab = item != null ? e.GetPosition(item) : new Point(8, 8);
                e.Handled = true;                         // grabbing the grip must not also select the row
            }
        }

        // Same live drag as the video list: a copy of the row follows the mouse, the real row is dimmed, and the rows slide aside as you pass
        // over them (folders and playlists are re-ordered for real while you drag). Esc or letting go outside the list restores the old order.
        private void OnLibraryMouseMove(object s, MouseEventArgs e)
        {
            if (!_libDown || e.LeftButton != MouseButtonState.Pressed || !FarEnough(_dragStart, e.GetPosition(null))) return;
            _libDown = false;
            var row = _dragRow;
            if (row == null || row.Kind == RowKind.Header) return;
            var data = new DragData { Kind = "node", NodeId = row.Id, IsFolder = row.Kind == RowKind.Folder, Live = true };
            var item = LibraryList.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
            var snapshot = SnapshotLayout();
            _ghost.Show(this, row.Label, item?.ActualWidth ?? 240, item?.ActualHeight ?? 26, _libGrab);
            DimNode(data.NodeId);
            LibraryList.GiveFeedback += OnDragFeedback;
            var result = DragDropEffects.None;
            try { result = DragDrop.DoDragDrop(LibraryList, new DataObject("YTD", data), DragDropEffects.Move | DragDropEffects.Copy); }
            finally { LibraryList.GiveFeedback -= OnDragFeedback; _ghost.Close(); }
            if (result == DragDropEffects.None) { RestoreLayout(snapshot); Status("Drag cancelled: everything is back where it was."); }
            RebuildLibrary();                             // fresh rows (also clears the dimming)
        }

        // where every folder and playlist sits (parent folder and position), so a cancelled drag can put it all back
        private Dictionary<string, (string parent, int order)> SnapshotLayout()
        {
            var d = new Dictionary<string, (string, int)>();
            var wt = CurrentWorktree;
            foreach (var f in _lib.Folders) d[f.Id] = PosOf(f, wt);
            foreach (var p in _lib.Playlists) d[p.Id] = PosOf(p, wt);
            return d;
        }

        private void RestoreLayout(Dictionary<string, (string parent, int order)> snap)
        {
            var wt = CurrentWorktree;
            foreach (var f in _lib.Folders) if (snap.TryGetValue(f.Id, out var v)) SetPos(f, wt, v.parent, v.order);
            foreach (var p in _lib.Playlists) if (snap.TryGetValue(p.Id, out var v)) SetPos(p, wt, v.parent, v.order);
            Dirty();
        }

        private void DimNode(string id)
        {
            LibraryList.UpdateLayout();
            var row = _rows.FirstOrDefault(r => r.Id == id);
            if (row != null && LibraryList.ItemContainerGenerator.ContainerFromItem(row) is UIElement el) el.Opacity = 0.35;
        }

        private void OnLibraryDragOver(object s, DragEventArgs e)
        {
            if (e.Data.GetData("YTD") is DragData dd && dd.Kind == "node")
            {
                AutoScroll(LibraryList, e.GetPosition(LibraryList));
                var item = FindParent<ListBoxItem>(e.OriginalSource as DependencyObject);
                var row = item?.DataContext as NodeRow;
                if (row != null && row.Kind != RowKind.Header && row.Id != dd.NodeId && item.ActualHeight > 0)
                {
                    double frac = e.GetPosition(item).Y / item.ActualHeight;
                    if (DropsInto(row, frac)) Status($"Drop to put it INSIDE the folder \"{row.Label}\"");
                    else
                    {
                        // like UniShell: once the mouse is past the middle of the row it is passing, the dragged row takes that row's place
                        int from = _rows.ToList().FindIndex(r => r.Id == dd.NodeId), to = _rows.IndexOf(row);
                        bool pastMiddle = from > to ? frac < 0.5 : frac > 0.5;
                        if (from >= 0 && to >= 0 && pastMiddle)
                        {
                            PlaceNode(dd, row, from > to ? 0.1 : 0.9, live: true);
                            DimNode(dd.NodeId);
                        }
                    }
                }
            }
            e.Effects = e.Data.GetData("YTD") is DragData ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        private async void OnLibraryDrop(object s, DragEventArgs e)
        {
            e.Handled = true;
            if (!(e.Data.GetData("YTD") is DragData d)) return;
            var target = RowAt(e.OriginalSource);
            try
            {
                if (d.Kind == "video")
                {
                    if (target?.Kind != RowKind.Playlist) { Status("Drop videos onto a playlist."); return; }
                    var src = _lib.Playlists.FirstOrDefault(p => p.Id == d.PlaylistId);
                    if (src == null || src == target.Playlist) return;
                    // Ask what to do with them (the drop itself never decides). The question is asked a moment later, once the drag has fully ended,
                    // so the picture that followed the mouse is gone and the dragged rows are back to normal while the dialog is up.
                    var dst = target.Playlist; var ids = d.VideoIds.ToList();
                    _ghost.Close();
                    Dispatcher.BeginInvoke(new Action(async () =>
                    {
                        try
                        {
                            int n = ids.Count;
                            int choice = Dialogs.Choose(this, "Move or copy", $"{(n == 1 ? "1 video" : n + " videos")} from \"{src.Name}\" to \"{dst.Name}\":", "Move", "Copy");
                            if (choice < 0) return;
                            await MoveVideosAsync(src, ids, dst, int.MaxValue, choice == 1);
                        }
                        catch (Exception ex) { Error(ex); }
                    }), DispatcherPriority.Background);
                    return;
                }
                // The row was already rearranged live while it was dragged, so letting go just keeps that, except when it is released on the
                // middle of a folder, which puts it inside that folder.
                var item = FindParent<ListBoxItem>((DependencyObject)e.OriginalSource);
                double frac = item != null && item.ActualHeight > 0 ? e.GetPosition(item).Y / item.ActualHeight : 1;
                if (target != null && target.Id != d.NodeId && DropsInto(target, frac)) PlaceNode(d, target, frac);
                else { Dirty(); Status("Order saved."); }
            }
            catch (Exception ex) { Error(ex); }
        }

        // Puts a dragged folder or playlist where it was dropped (see OnLibraryDrop) and renumbers the siblings so the order sticks.
        private void PlaceNode(DragData d, NodeRow target, double frac, bool live = false)
        {
            bool into = DropsInto(target, frac);
            var wt = CurrentWorktree;
            string parentId = target == null ? null : into ? target.Folder.Id : PosOf(target.Kind == RowKind.Folder ? (object)target.Folder : target.Playlist, wt).parent;
            bool before = frac < 0.5;

            object dragged;
            if (d.IsFolder)
            {
                var f = _lib.Folders.FirstOrDefault(x => x.Id == d.NodeId);
                if (f == null || parentId == f.Id || IsInside(parentId, f.Id)) return;                 // never into itself or its own subfolder
                dragged = f;
            }
            else
            {
                dragged = _lib.Playlists.FirstOrDefault(x => x.Id == d.NodeId);
                if (dragged == null) return;
            }

            // folders and playlists share one order inside their parent: take the dragged item out, put it before / after the row it was dropped on
            var sibs = Siblings(parentId).Where(n => n != dragged).ToList();
            int at = sibs.Count;
            if (!into && target != null)
            {
                object tnode = target.Kind == RowKind.Folder ? (object)target.Folder : target.Playlist;
                int ti = sibs.IndexOf(tnode);
                if (ti >= 0) at = before ? ti : ti + 1;
            }
            sibs.Insert(at, dragged);
            for (int i = 0; i < sibs.Count; i++) SetPos(sibs[i], wt, parentId, i);           // (only this worktree's layout changes)
            if (parentId != null && !live) { var pf = _lib.Folders.FirstOrDefault(x => x.Id == parentId); if (pf != null) SetOpenIn(pf, wt, true); }
            Dirty(); RebuildLibrary();
            if (live) return;                                              // while dragging the rows just move; no messages
            string name = dragged is Folder dfo ? dfo.Name : ((Playlist)dragged).Name;
            var parent = _lib.Folders.FirstOrDefault(x => x.Id == parentId);
            Status(parent != null ? $"Moved \"{name}\" into the folder \"{parent.Name}\" (right-click it and choose Remove Playlist from File Directory to take it out)." : $"Placed \"{name}\" at the top level.");
        }

        // A drop lands INSIDE a folder only when it is released on the middle of the folder's row; on its upper or lower edge it is placed above
        // or below the row instead (and stays at the folder's own level).
        private static bool DropsInto(NodeRow target, double frac) => target?.Kind == RowKind.Folder && frac > 0.35 && frac < 0.65;

        private bool IsInside(string folderId, string ancestorId)
        {
            for (var cur = folderId; cur != null;)
            {
                if (cur == ancestorId) return true;
                var cf = _lib.Folders.FirstOrDefault(x => x.Id == cur);
                cur = cf == null ? null : PosOf(cf, CurrentWorktree).parent;
            }
            return false;
        }

        // Moves or copies videos between playlists (or reorders inside one) and mirrors the change on YouTube for linked playlists.
        private async Task MoveVideosAsync(Playlist src, List<string> ids, Playlist dst, int index, bool copy)
        {
            if (src == null || dst == null || ids == null || ids.Count == 0) return;
            if (src == dst) { if (!copy) await ReorderAsync(src, ids, index); return; }

            bool needsYouTube = dst.YouTubeId != null || (!copy && src.YouTubeId != null);
            if (needsYouTube && !_auth.IsSignedIn) { Dialogs.Info(this, "Sign in first", "One of these playlists lives on YouTube, so changing it needs you to be signed in (Settings)."); return; }
            if (!copy && src.YouTubeId != null && dst.YouTubeId == null &&
                !Dialogs.Confirm(this, "Remove from YouTube", $"\"{dst.Name}\" is a local playlist. Moving videos there also removes them from \"{src.Name}\" on YouTube. Continue?", "Move")) return;

            int moved = 0, skipped = 0;
            foreach (string id in ids)
            {
                var entry = src.Videos.FirstOrDefault(v => v.VideoId == id);
                if (entry == null) continue;
                if (dst.Videos.Any(v => v.VideoId == id)) { skipped++; continue; }
                try
                {
                    int at = Math.Min(index, dst.Videos.Count);
                    string newItemId = null;
                    if (dst.YouTubeId != null) newItemId = await _api.AddAsync(dst.YouTubeId, id, at < dst.Videos.Count ? at : (int?)null);
                    if (!copy && src.YouTubeId != null && entry.PlaylistItemId != null) await _api.RemoveAsync(entry.PlaylistItemId);
                    dst.Videos.Insert(at, new VideoEntry { VideoId = entry.VideoId, Title = entry.Title, Channel = entry.Channel, Notes = entry.Notes, Unavailable = entry.Unavailable, PlaylistItemId = newItemId });
                    index = at + 1;
                    if (!copy) src.Videos.Remove(entry);
                    moved++;
                }
                catch (Exception ex) { Error(ex); break; }
            }
            Dirty(); RefreshVideos(); RebuildLibrary();
            Status($"{(copy ? "Copied" : "Moved")} {moved} video(s) to \"{dst.Name}\"" + (skipped > 0 ? $"; {skipped} already there." : "."));
        }

        private async Task ReorderAsync(Playlist p, List<string> ids, int index)
        {
            var set = new HashSet<string>(ids);
            var moving = p.Videos.Where(v => set.Contains(v.VideoId)).ToList();
            if (moving.Count == 0) return;
            int before = p.Videos.Take(Math.Min(index, p.Videos.Count)).Count(v => set.Contains(v.VideoId));
            var rest = p.Videos.Where(v => !set.Contains(v.VideoId)).ToList();
            int at = Math.Max(0, Math.Min(rest.Count, index - before));
            var order = new List<VideoEntry>(rest); order.InsertRange(at, moving);
            if (order.SequenceEqual(p.Videos)) return;

            if (p.YouTubeId != null)
            {
                if (!_auth.IsSignedIn) { Dialogs.Info(this, "Sign in first", "This playlist lives on YouTube, so reordering it needs you to be signed in (Settings)."); return; }
                try
                {
                    for (int k = 0; k < moving.Count; k++)
                        if (moving[k].PlaylistItemId != null) await _api.MoveAsync(moving[k].PlaylistItemId, p.YouTubeId, moving[k].VideoId, at + k);
                }
                catch (Exception ex) { Error(ex); return; }
            }
            p.Videos = order;
            Dirty(); RefreshVideos(moving);
            Status($"Moved {moving.Count} video(s) within \"{p.Name}\".");
        }

        // ── adding videos to another playlist (right-click menu of the video list) ─────────────────

        // Toolbar button: add the video that is open in the browser to one of your playlists (no sync with YouTube needed first).
        private void OnAddCurrent(object s, RoutedEventArgs e)
        {
            if (JustClosed(AddCurrentBtn)) return;
            if (_currentVideoId == null) { Status("Open a video in the browser first."); return; }
            var menu = new ContextMenu();
            FillAddMenu(menu, null, CurrentWorktree, new List<VideoEntry> { new VideoEntry { VideoId = _currentVideoId } });      // title and channel are looked up when one is picked
            OpenMenu(menu, AddCurrentBtn, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        }

        // title and channel of a video that is not in the library yet, from YouTube's public oEmbed address
        private async Task FetchMetaAsync(VideoEntry e)
        {
            try
            {
                string json = await Http.GetStringAsync("https://www.youtube.com/oembed?format=json&url=" + Uri.EscapeDataString("https://www.youtube.com/watch?v=" + e.VideoId));
                using (var doc = JsonDocument.Parse(json))
                {
                    e.Title = doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
                    e.Channel = doc.RootElement.TryGetProperty("author_name", out var a) ? a.GetString() : null;
                }
            }
            catch (Exception ex) { Log.Write("oembed: " + ex.Message); }
        }

        // Fills a menu with the library as folders: a folder is a side menu, a playlist is the item to pick, and every level ends with
        // "New playlist here..." (a video goes into a playlist, so a new playlist is how you add to a folder). Only the worktree that is open is shown.
        private void FillAddMenu(ItemsControl target, string parentId, Worktree wt, List<VideoEntry> entries)
        {
            // In another worktree's tree "Create New Playlist" comes first at the top level, and the playlist is made in THAT worktree.
            bool otherTree = wt != CurrentWorktree;
            var newFolder = _lib.Folders.FirstOrDefault(x => x.Id == parentId);
            string newLabel = newFolder == null ? "Create New Playlist" : "Create New Playlist in \"" + newFolder.Name + "\"";
            if (otherTree && parentId == null)
            {
                target.Items.Add(Item(newLabel, () => _ = NewPlaylistThenAddAsync(entries, null, "", wt, true)));
                target.Items.Add(new Separator());
            }
            foreach (var node in SiblingsIn(parentId, wt))
            {
                if (node is Folder f)
                {
                    if (!FolderVisible(f, wt)) continue;
                    var fo = f;
                    // an empty folder is a destination by itself: picking it creates the playlist in it right away (no extra "New playlist in..." level)
                    bool empty = !SiblingsIn(fo.Id, wt).Any(n => n is Folder cf ? FolderVisible(cf, wt) : InWorktree((Playlist)n, wt));
                    var sub = new MenuItem { Header = fo.Name };
                    System.Windows.Automation.AutomationProperties.SetName(sub, fo.Name);
                    if (empty) sub.Click += (s, e) => _ = NewPlaylistThenAddAsync(entries, fo, fo.Name, wt, true);
                    else FillAddMenu(sub, fo.Id, wt, entries);
                    target.Items.Add(sub);
                }
                else if (node is Playlist p && InWorktree(p, wt))
                {
                    var pl = p;
                    target.Items.Add(Item(pl.Name, () => _ = AddEntriesAsync(pl, entries)));
                }
            }
            if (otherTree && parentId == null) return;                  // (already offered at the top)
            if (target.Items.Count > 0) target.Items.Add(new Separator());
            target.Items.Add(Item(newLabel, () => _ = NewPlaylistThenAddAsync(entries, newFolder, "", wt, true)));
        }

        private async Task NewPlaylistThenAddAsync(List<VideoEntry> entries, Folder folder, string suggestedName = "", Worktree inWt = null, bool explicitWt = false)
        {
            int before = _lib.Playlists.Count;
            await NewPlaylistAsync(folder, suggestedName, inWt, explicitWt);
            if (_lib.Playlists.Count > before) await AddEntriesAsync(_lib.Playlists.Last(), entries);
        }

        // Copies videos into a playlist (the originals stay where they are). For a YouTube playlist the video is added on YouTube too.
        // Deleted / private videos and ones already in the playlist are skipped.
        private async Task AddEntriesAsync(Playlist dst, List<VideoEntry> entries)
        {
            if (dst.YouTubeId != null && !_auth.IsSignedIn) { Dialogs.Info(this, "Sign in first", "That playlist lives on YouTube, so adding to it needs you to be signed in (Settings)."); return; }
            int added = 0, skipped = 0;
            foreach (var src in entries)
            {
                if (src.Unavailable || dst.Videos.Any(v => v.VideoId == src.VideoId)) { skipped++; continue; }
                if (string.IsNullOrEmpty(src.Title)) await FetchMetaAsync(src);
                var copy = new VideoEntry { VideoId = src.VideoId, Title = src.Title, Channel = src.Channel };
                try { if (dst.YouTubeId != null) copy.PlaylistItemId = await _api.AddAsync(dst.YouTubeId, src.VideoId); }
                catch (Exception ex) { Error(ex); break; }
                dst.Videos.Add(copy); added++;
            }
            Dirty(); RebuildLibrary();
            if (_current == dst) RefreshVideos();
            Status($"Added {added} video(s) to \"{dst.Name}\"" + (skipped > 0 ? $"; {skipped} skipped (already there, or deleted / private)." : "."));
        }

        // bottom right of the window: "1,234/10,000 daily API credits used" (this app's own tally; the allowance is Google's, per day)
        private void OnQuotaHelp(object s, RoutedEventArgs e) =>
            Dialogs.Info(this, "API credits",
                "API credits are the daily allowance Google gives this app for talking to your YouTube account. (YouTube calls them quota units.)\n\n" +
                "What each action costs:\n" +
                "•  Sync YouTube: 1 credit per request, about 1 per playlist plus 1 for every 50 videos in it\n" +
                "•  Add a video to a playlist on YouTube: 50\n" +
                "•  Remove a video from a playlist on YouTube: 50\n" +
                "•  Move or reorder a video in a playlist on YouTube: 50 per video\n" +
                "•  Create a playlist on YouTube: 50\n" +
                "•  Delete a playlist on YouTube: 50\n" +
                "•  Watching videos, browsing, searching your library, and anything that stays in this app (folders, notes, local playlists): free\n\n" +
                "The limit is 10,000 a day and starts over at midnight Pacific time. The count shows only what PlayVault has used.");

        private void ShowQuota() => QuotaText.Text = $"{ApiUsage.Used:N0}/{ApiUsage.Limit:N0} daily API credits used";

        // ── sync with YouTube ────────────────────────────────────────────────────

        private async void OnSync(object s, RoutedEventArgs e)
        {
            if (!_auth.IsSignedIn) { Dialogs.Info(this, "Sign in first", "Open Settings, paste your Google client ID and secret, and press Sign in."); return; }
            // asked first (a sync spends API credits); the wording and buttons belong to the active theme, as each era's own confirmation would read
            string T(string key, string fallback) => Application.Current.TryFindResource(key) as string ?? fallback;
            if (!Dialogs.Confirm(this, T("SyncConfirmTitle", "Sync YouTube"), T("SyncConfirmText", "Sync Playlists with YouTube? (This costs API credits)"), T("ConfirmYes", "Yes"), T("ConfirmNo", "No"))) return;
            SyncBtn.IsEnabled = false;
            try { await SyncAsync(); }
            catch (Exception ex) { Error(ex); }
            finally { SyncBtn.IsEnabled = true; }
        }

        private async Task SyncAsync()
        {
            Status("Reading your YouTube playlists...");
            var remote = await _api.GetMyPlaylistsAsync();
            int n = 0, gone = 0;
            var failed = new List<string>();
            foreach (var rp in remote)
            {
                n++;
                Status($"Syncing {n}/{remote.Count}: {rp.Title}");
                var local = _lib.Playlists.FirstOrDefault(p => p.YouTubeId == rp.Id);
                if (local == null) { local = new Playlist { YouTubeId = rp.Id, Name = rp.Title, Notes = rp.Description ?? "" }; _lib.Playlists.Add(local); }
                try { gone += Merge(local, await _api.GetPlaylistItemsAsync(rp.Id)); }
                catch (YouTubeException ex) { failed.Add(rp.Title); Log.Write($"playlist '{rp.Title}' skipped: {ex.Message}"); }     // one bad playlist must not stop the rest
            }
            Dirty(); RebuildLibrary(); if (_current != null) RefreshVideos();
            Status($"Synced {remote.Count - failed.Count} of {remote.Count} playlists. {gone} video(s) are deleted or private (their saved titles are kept)."
                   + (failed.Count > 0 ? $" Could not read: {string.Join(", ", failed.Take(5))}" + (failed.Count > 5 ? $" and {failed.Count - 5} more." : ".") : ""));
        }

        // Rebuilds a playlist from YouTube's list while keeping what only this app knows: notes, and the title of any video that has since vanished.
        private static int Merge(Playlist p, List<RemoteItem> items)
        {
            var old = new Dictionary<string, VideoEntry>();
            foreach (var v in p.Videos) if (!old.ContainsKey(v.VideoId)) old[v.VideoId] = v;
            var used = new HashSet<string>();
            var list = new List<VideoEntry>();
            int gone = 0;
            foreach (var it in items)
            {
                VideoEntry e;
                if (old.TryGetValue(it.VideoId, out var prev) && used.Add(it.VideoId)) e = prev;
                else e = new VideoEntry { VideoId = it.VideoId };
                bool vanished = it.Title == "Deleted video" || it.Title == "Private video";
                if (!vanished) { e.Title = it.Title; e.Channel = it.Channel; e.Unavailable = false; }
                else { e.Unavailable = true; gone++; }          // keep whatever title was saved earlier
                e.PlaylistItemId = it.ItemId;
                list.Add(e);
            }
            p.Videos = list;
            return gone;
        }

        // ── settings, theme, small helpers ───────────────────────────────────────

        private void OnSettings(object s, RoutedEventArgs e)
        {
            new SettingsWindow(_auth) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
        }

        private void OnThemeMenu(object s, RoutedEventArgs e)
        {
            if (JustClosed(ThemeBtn)) return;
            var menu = new ContextMenu();
            foreach (var (file, name) in App.Themes)
            {
                string f = file;
                menu.Items.Add(Item((App.Settings.Theme == f ? "✓ " : "    ") + name, () => App.ApplyTheme(f)));
            }
            OpenMenu(menu, ThemeBtn, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        }

        // Opens a drop-down menu under (or over) a button. The menu closes when you click anywhere else, and that includes the button that
        // opened it: the same click would otherwise open it again, so a click within 300 ms of the menu closing is ignored (it was the closing click).
        private bool JustClosed(FrameworkElement target) => _menuClosed.TryGetValue(target, out var when) && (DateTime.UtcNow - when).TotalMilliseconds < 300;

        private void OpenMenu(ContextMenu menu, FrameworkElement target, System.Windows.Controls.Primitives.PlacementMode mode)
        {
            menu.StaysOpen = false;
            menu.PlacementTarget = target; menu.Placement = mode;
            Ui.SetMenuOpen(target, true);                                  // the button stays drawn pressed in while its menu is showing
            menu.Closed += (s, e) =>
            {
                Ui.SetMenuOpen(target, false);
                _menuClosed[target] = DateTime.UtcNow;
                // A menu drawn over the browser can leave the browser without the keyboard / mouse-wheel focus (the pane then looks frozen):
                // hand the focus back to it once the menu has closed.
                Dispatcher.BeginInvoke(new Action(() => { try { Mouse.Capture(null); Web.Focus(); } catch { } }), DispatcherPriority.Input);
            };
            menu.IsOpen = true;
        }

        private static MenuItem Item(string header, Action click)
        {
            var m = new MenuItem { Header = header };
            System.Windows.Automation.AutomationProperties.SetName(m, header.Trim());       // the themed template hides the text from screen readers and tests otherwise
            m.Click += (s, e) => click();
            return m;
        }

        // Several PlayVault windows can be open at once (Ctrl+Shift+Y starts another). They share one library file, so: a window only writes the
        // file when it has changes of its own, and when you switch to a window it first re-reads the file if another window changed it.
        private bool _dirty; private DateTime _libStamp;

        private void Dirty() { _dirty = true; _saveTimer.Stop(); _saveTimer.Start(); }

        private void SaveLibrary()
        {
            _saveTimer.Stop();
            if (!_dirty) return;
            Store.Save("library.json", _lib);
            _libStamp = Store.Stamp("library.json"); _dirty = false;
        }

        private void ReloadIfChanged()
        {
            if (_dirty) return;                                         // our own unsaved changes win; they are written within a second
            var stamp = Store.Stamp("library.json");
            if (stamp == _libStamp) return;
            var fresh = Store.Load<Library>("library.json");
            _libStamp = stamp;
            _lib.Folders = fresh.Folders; _lib.Playlists = fresh.Playlists; _lib.Worktrees = fresh.Worktrees;     // the open worktree stays this window's own
            string curId = _current?.Id;
            _current = _lib.Playlists.FirstOrDefault(p => p.Id == curId);
            UpdateWorktreeButton(); RebuildLibrary(); ShowPlaylist(_current);
        }
        private void Status(string text) => StatusText.Text = text;

        private void Error(Exception ex)
        {
            Log.Write("error: " + ex);
            Status("Error: " + ex.Message);
            Dialogs.Info(this, "That did not work", ex.Message);
        }
    }
}
