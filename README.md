# PlayVault

A Windows desktop app for organizing YouTube playlists. The right side is a Chromium browser (WebView2) showing youtube.com, so search, playback and a Premium account work as normal. The left side is your own library of folders and playlists, with notes on playlists and videos.

![PlayVault window: the library tree on the left, the playlist's videos and notes in the middle, and youtube.com on the right](Screenshots/PlayVault.png)

PlayVault is not made by, affiliated with, or endorsed by YouTube or Google. YouTube is a trademark of Google LLC.

## What it does

- **Folders and subfolders** for playlists. YouTube has no folders, so these exist only in this app.
- **Worktrees**: separate views of the library. Each worktree has its own folders, order and expanded state, so rearranging one never changes another. "Default" shows every playlist; other worktrees show only the playlists you pin into them. Folders and playlists can be copied from one worktree to another.
- **Search** across folders, playlists and video titles in the current worktree. Clicking a result selects it in the tree, and a video is opened and played.
- **Drag and drop**: drag videos onto a playlist to move or copy them (it asks which), reorder videos inside a playlist with the grip, and reorder folders and playlists in the tree. Ctrl+C copies the selected videos, and the playlist right-click menu can move or paste them in.
- **Notes** on every playlist and every video.
- **Local playlists** that exist only in the app. When a video in one ends, the next one plays.
- **Unavailable videos**: each sync saves every video's title and channel, so a video that later becomes deleted or private keeps its saved title in the list.
- **Themes**: Ambient, Light, Terminal (UNIX), Windows 95 and Windows XP.
- **API credit counter** in the status bar, showing how many of the day's 10,000 YouTube API credits this app has used.

## Connecting your YouTube account

Local folders, playlists and notes work right away. To sync and edit your real YouTube playlists, Google requires each app to have its own key. Settings lists the steps: create a project in Google Cloud Console, enable YouTube Data API v3, create a Desktop app OAuth client, paste its ID and secret, and press Sign in. Sign-in opens your normal browser, because Google blocks sign-in inside embedded browsers.

Changes made in the app (add, remove, move, reorder) are applied to YouTube too for synced playlists. Reading costs 1 credit per request and each change costs 50, against Google's default of 10,000 credits a day, which resets at midnight Pacific time. Syncing asks for confirmation first.

## Install

Download the installer from the [Releases](https://github.com/albazzaztariq/PlayVault/releases) page and run it. It installs for the current user and does not need administrator rights. The installer is built with Inno Setup 6 by `Installer\Build Installer.ps1` and is only rebuilt when a new release is made.

## Build and run

Needs Windows 10 or 11, the .NET 8 SDK and the WebView2 Runtime (included with Windows 11).

```
cd "Source Code"
dotnet publish PlayVault.csproj -c Release -o "..\App"
..\App\PlayVault.exe
```

Data is stored in `%APPDATA%\PlayVault` (library, settings, encrypted sign-in token) and `%LOCALAPPDATA%\PlayVault` (browser profile). If an older `YT Desktop` folder exists there, it is moved to the new name on first start.
