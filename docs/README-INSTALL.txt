CrabCommander Portable Release - First-Run & Installation Guide
===================================================================

Prerequisites
-------------
None! This portable archive is self-contained and bundles the required .NET 10
runtime and native decoding libraries (PDFium, FFmpeg, SkiaSharp, SQLite).
- No separate .NET or ASP.NET Core installation is required.
- On Windows, no Visual C++ Redistributable is required.


macOS First Run (Apple Silicon)
-------------------------------
1. Extract this .zip archive to a user-writable folder such as:
     ~/Applications/CrabCommander   or   ~/Downloads/CrabCommander
2. Because this short-term release is unsigned / not Apple-notarized yet,
   macOS Gatekeeper quarantines files downloaded in a browser. Open Terminal
   in the extracted folder and run:
     xattr -dr com.apple.quarantine .
     chmod +x CrabCommander Decoder.Worker
3. Launch the app by double-clicking CrabCommander (or running ./CrabCommander).


Linux First Run (x64 & arm64)
-----------------------------
1. Ensure libfontconfig1 and libfreetype6 are installed on your system
   (present by default on most desktop Linux distributions).
   For sandboxed file previews and thumbnails, install bubblewrap (bwrap)
   as well (optional).
2. Extract this .zip archive to a user-writable folder such as:
     ~/.local/share/CrabCommander
3. Ensure the bundled binaries are executable (chmod +x CrabCommander
   Server.Grpc Decoder.Worker if your extractor does not preserve POSIX modes)
   and run ./CrabCommander.


Windows First Run (x64 & arm64)
-------------------------------
1. Right-click the downloaded .zip file -> Properties -> check "Unblock" -> OK
   (or in PowerShell: Unblock-File .\CrabCommander-*.zip), then extract to a
   user-writable folder such as:
     %LOCALAPPDATA%\Programs\CrabCommander
2. Double-click CrabCommander.exe.
3. If Windows SmartScreen warns about an unrecognized unsigned app, click
   "More info" -> "Run anyway".


Remote Linux Servers (SSH)
--------------------------
No manual CrabCommander installation is needed on remote Linux servers (x64 or
arm64). Ensure the remote host has SSH, SFTP, tar, and zstd or gzip available;
CrabCommander automatically uploads and verifies the bundled Server.Grpc +
Decoder.Worker archive (.tar.zst) from ServerBinaries/ on first connect. If
the remote host lacks zstd, CrabCommander automatically transcodes the bundle
to .tar.gz before uploading.


Settings & Log Locations
------------------------
Your settings and logs are stored outside this application directory, so you
can safely replace this folder when upgrading:
- Settings database:
    macOS:   ~/Library/Application Support/CrabCommander/settings.db
    Windows: %APPDATA%\CrabCommander\settings.db
    Linux:   ~/.config/CrabCommander/settings.db
- Logs:
    macOS:   ~/Library/Logs/CrabCommander/
    Windows: %LOCALAPPDATA%\CrabCommander\logs\
    Linux:   ~/.local/state/CrabCommander/logs/
