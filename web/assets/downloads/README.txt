GameDrop 0.2.1
==============
Magnet-link game downloader for Windows. Powered by G-Kit.

Click a magnet or direct HTTP/HTTPS download link on a game site and it
opens straight in GameDrop. Review the files, pick a folder and press Start
download. GameDrop only shows your transfers and a few settings.


Requirements
------------
- Windows 7 SP1 through Windows 11.
- .NET Framework 4.8. Windows 10 (version 1903 or newer) and Windows 11
  already include it; on Windows 7 SP1, Windows 8.1 and older Windows 10
  install it from
  https://dotnet.microsoft.com/download/dotnet-framework/net48


Run GameDrop
------------
Installer:  run GameDrop-Setup-0.2.1.exe. Setup creates a GameDrop
            desktop shortcut by default (clear the "Create a desktop
            shortcut" task if you do not want one), then start GameDrop
            from the Start menu or the desktop shortcut.
Portable:   unzip the whole archive anywhere and run GameDrop.exe.
            Keep every DLL next to GameDrop.exe. On the first launch
            GameDrop adds a GameDrop shortcut to your desktop.

The desktop shortcut points at the GameDrop.exe you installed or
unzipped. You can add or remove it later in Settings (Ctrl+,) > About &
privacy > Desktop shortcut: "Create desktop shortcut" puts GameDrop.lnk
back on your desktop, "Remove shortcut" deletes it.

On the first launch GameDrop is already ready to go: Auto installation
and magnet-link handling are both on, and a one-time "GameDrop is ready
to go" card explains what that means. The same card mentions the desktop
shortcut when GameDrop just created one. Finished downloads install with
the options you pick when the download starts, and magnet links you
click open in GameDrop for review before anything is downloaded. Both
switches can be changed any time in Settings (Ctrl+,).


Updating GameDrop
-----------------
GameDrop checks the public GitHub repository (cg409/GameDrop) for a newer
release when it starts, and whenever you press "Check for updates" in
Settings > About & privacy. When a newer release exists, a slim banner
appears above the workspace and the Updates card shows "Update now".

Press "Update now" and GameDrop does the rest:
1. It downloads the release's portable ZIP straight from GitHub over
   HTTPS and shows the progress.
2. It checks the download against the size and SHA-256 digest GitHub
   publishes for that file, then unpacks it into a temporary folder under
   %LOCALAPPDATA%\GameDrop\updates.
3. It closes itself, replaces the GameDrop program files in your GameDrop
   folder (your own notes and other files in that folder are left alone),
   starts the new version, and shows "GameDrop updated to version ...".

If anything fails while replacing files, the previous version is restored
and the reason is shown the next time GameDrop starts. While a game
installation is queued or running, finish or cancel it first: GameDrop
restarts itself to apply the update.

When GameDrop cannot update itself, the button reads "Open release page"
instead and opens the release page in your browser. That happens when the
app folder is not writable (for example under Program Files), when the
release has no portable ZIP with a published size and SHA-256 digest, or
when a failed replacement leaves files in a state that needs a fresh ZIP.
If the helper cannot be started at all, GameDrop stays open and shows an
error so you can press "Update now" again.

The built-in updater arrives in 0.2.1. Copies of 0.2.0 and older do not
include it: 0.2.0's update button opens the GitHub release page in the
browser once, where you can download and unzip the 0.2.1 portable ZIP.
After you unzip 0.2.1, later releases update with one click.


How magnet links work
---------------------
1. Click a magnet link on any game site.
2. Windows opens GameDrop (or brings the running GameDrop window forward).
3. GameDrop fetches the torrent details and shows the add-torrent card:
   name, size, trackers and the file list.
4. Choose the files and download folder, then press Start download.
   No game files are written to your download folder until you press
   Start download.

You can also press "Add magnet link" (Ctrl+N) and paste a magnet link, or
pass one on the command line:

    GameDrop.exe "magnet:?xt=urn:btih:..."

Clicking a magnet while GameDrop is running forwards the link to the
already-running window instead of opening a second copy.

The Magnet links switch in Settings (Ctrl+,) is the only control you need:
- Turning it on makes GameDrop the default app for magnet links.
- Turning it off removes GameDrop's magnet registration and returns magnet
  links to Windows (another installed client can take over again).
- If another app still owns magnet links while the switch is on, press
  "Use GameDrop" in Settings > Magnet links to claim them back.


Using the transfer list
-----------------------
- Pause / Resume stops or restarts only the selected game.
- Remove asks for confirmation in a GameDrop prompt and drops the game
  from the list. Files already downloaded stay in your download folder;
  delete them yourself if you no longer want them.
- Open folder shows the game's download folder in File Explorer.
- Copy magnet copies the original magnet link to the clipboard.
- Pausing a game and closing GameDrop is safe: the next launch restores
  the list in the same state, and paused games stay paused with no
  network traffic until you press Resume.
- Transfers keep running while GameDrop is open. Closing GameDrop stops
  them; they continue from where they left off on the next launch.

Prompts and confirmations are drawn inside GameDrop's own window (and a
matching GameDrop window is used if a startup problem must be reported),
so you never have to deal with a plain Windows message box from GameDrop.

Keyboard shortcuts:

    Esc      close the topmost prompt or dialog, or the Settings page
    Ctrl+N   Add magnet link
    Ctrl+,   Open Settings

Closing while an installation is running:
- If a game install is queued or running, closing GameDrop (title-bar
  close button, Alt+F4 or the taskbar) opens a confirmation card first.
  Closing now can corrupt that installation because the elevated
  installer keeps writing files in the background.
- Press "Keep installing" (or Esc, or click outside the card) to leave
  GameDrop open. Press "Close anyway" only if you really want to quit.
- Closing while only downloading is always safe and never asks. Windows
  shutdown or logoff is never blocked by the card.


Download folder
---------------
Settings (Ctrl+,) offers two modes:
- Automatic (default): uses your user Downloads folder when that drive
  has at least 25 GB free; otherwise the fixed drive with the most free
  space, in a "GameDrop Downloads" folder.
- Custom folder: pick any folder with "Choose folder...".

The add-torrent card shows the destination before the download starts
and lets you change it for that download there.


Downloaded files and installation
---------------------------------
Finished downloads appear in the Downloaded files tab, where every game
can be installed, opened, inspected or removed. Use "Add folder..." to
bring in a FitGirl repack (or another Inno Setup installer) you already
have on disk.

Auto installation (Settings > Auto installation):
- On: when a download starts, GameDrop asks for the install folder,
  whether Visual C++ and DirectX runtimes may be installed, and for the
  administrator (UAC) consent. Windows shows the administrator prompt
  right then; once you approve it, GameDrop's helper waits for the
  download and begins installing the moment the files are complete, with
  no second prompt. If you cancel the prompt, or the helper is stopped
  before the download finishes, GameDrop asks again when the files
  finish. Paused downloads and downloads parked by the download schedule
  only ask when they actually start or resume. Repack folders you add are
  installed right away after you confirm the same card.
- Off: finished downloads wait quietly in Downloaded files. Open that
  tab and press Install when you are ready to choose the install folder
  and start the installation.

On a Downloaded files card:
- Play appears once the game is installed. It starts the game from the
  install folder; if the folder or game executable is missing, GameDrop
  shows a warning instead.
- Install... appears when the game is not installed yet (Retry install...
  after a failure). It opens the install card and starts the installation.
  Installed games do not show an Install or "Install again" button.
- Run installer opens the repack's own installer window instead.
- Open folder, Open log and Remove work as expected. Remove is blocked
  while an installation is running or queued.

How installations run:
- FitGirl repacks use GameDrop's bundled fast install engine
  (engine\arc-unpack.exe), which runs the repack's own steps and reports
  live progress, percentage, speed and estimated time remaining. The bar
  and percentage follow the engine's real extraction progress, even
  while it is still verifying archives at the same time (verification on
  its own never fills the bar), so they stay accurate from the start of
  extraction to the end. Visual C++ and DirectX runtimes can be allowed
  or skipped on the install card.
- Other Inno Setup installers, and FitGirl repacks when the engine is
  missing, run unattended with the installer's default options. GameDrop
  still shows a continuously moving progress bar with an estimated
  percentage and ETA.
- Windows shows one administrator (UAC) consent prompt per installation.
  With Auto installation On it appears when the download starts and the
  approved helper is reused at completion; with it Off, or for an
  install started from a card, it appears when you press Install and
  confirm the card. GameDrop cannot bypass or automate that consent, so
  approve it once to let the installation run.
- Press Cancel on the card at any time while an installation is queued
  or running. GameDrop stops the installer and its helper processes and
  marks the game "Install cancelled"; you can press Install later.
  Files written before cancelling are left in the install folder.
- The progress bar is always active: it shows a percentage and ETA and
  keeps moving between installer updates and during steps that do not
  report a number. A momentary speed dip never makes the ETA jump by
  hours; the old countdown keeps going and the bar holds its real
  percentage. If a step writes nothing for 30 seconds or more, GameDrop
  shows "Still working..." and a calm note that large repacks can pause
  for a while - there is no need to restart.
- A slow download below your usual connection speed shows a short note
  in the transfer details explaining whether the torrent's seeds/peers,
  other downloads or your internet connection is the likely limit.
- While a card is installing it shows only the live progress (phase,
  percentage, bar, current activity, bytes, speed, ETA, elapsed time),
  the install folder and Cancel. The saved install plan, the older
  repack runtime notice and the runtime-dependency list ("Already on
  this PC") are hidden during the install and come back when it finishes,
  fails or is cancelled.

Required runtimes (DirectX, Visual C++, .NET Framework):
- Before a game's own files are installed, GameDrop scans the installer
  and its folder for explicit, versioned runtime requirements: DirectX,
  Visual C++ (2005 through 2015-2022, x86 and x64) and .NET Framework
  (3.5 through 4.8). FitGirl repacks also report the runtime list from
  the bundled install engine. A generic mention such as "directx" or
  "microsoft" is never treated as a requirement.
- GameDrop checks this PC (Visual C++ and .NET Framework registry
  entries, DirectX presence) and lists one row per requirement on the
  game card in Downloaded files: "Already on this PC", "Skipped",
  "Queued", "Downloading NN%", "Installing...", "Installed" (with
  "Installed. Restart Windows to finish." when the runtime asks for a
  restart), "Failed" or "Cancelled".
- Only the missing runtimes that are allowed on the install card are
  downloaded. The elevated helper fetches each official Microsoft
  package into %LOCALAPPDATA%\GameDrop\runtime-cache (a cached package
  is reused only while its Microsoft signature still verifies), checks
  the Microsoft signature, and runs it silently with a hidden window.
  Nothing is downloaded when the PC already has the runtime.
- The Visual C++ and DirectX checkboxes on the install card gate their
  own runtimes. Detected .NET Framework requirements are installed
  whenever any runtime option is allowed and are skipped only when
  every runtime option is unticked.
- If a runtime fails, the installation stops before the game installer
  runs and the card shows the reason (for example "A required runtime
  could not be installed: ..."). You can retry from the card later.
  Pressing Cancel while runtimes are being downloaded or installed
  stops the helper and its setup process and marks the job cancelled.
- When explicit requirements were found and handled, the FitGirl engine
  and the modern Inno Setup fallback skip their own runtime/component
  step for that install. Installers with no explicit runtime markers
  keep the previous behavior (the FitGirl engine adds --runtimes when
  the runtimes option stays ticked).


Where GameDrop keeps its data
-----------------------------
Everything stays local in plain files under:

    %LOCALAPPDATA%\GameDrop

    settings.json        download folder, magnet-handler choice,
                         Auto installation on/off and download schedule
    downloads.json       the transfer list (name, magnet, folder, paused flag)
    speed-baseline.json  your learned average download speed, used to
                         explain slow transfers relative to your own
                         connection
    downloaded.json      Downloaded files list, install status and
                         detected runtime dependency rows
    installs\            install requests, status and cancel markers
    engine-cache\        temporary files used by the FitGirl install engine
    runtime-cache\       downloaded official Microsoft runtime packages
                         (DirectX, Visual C++, .NET Framework)
    torrent-cache\       cached torrent metadata and fast-resume pieces
    updates\             temporary files for a self-update (downloaded
                         package, unpacked files, helper copy and backup)
                         plus last-result.txt with the outcome of the
                         previous update; leftovers are cleaned up
    logs\                daily app logs (gamedrop-YYYYMMDD.log),
                         install / installer logs (install-*.log,
                         installer-*.log) and update logs
                         (update-<version>.log).
                         Settings > About & privacy can clear these.

Set the environment variable GAMEDROP_DATA_DIR to use a different data
folder (handy for testing or a USB stick).

When magnet handling is on (already on for a fresh install; the Magnet
links switch in Settings), GameDrop writes this per-user registration
under HKEY_CURRENT_USER (no administrator rights needed):

    HKCU\Software\Classes\GameDrop.Magnet
    HKCU\Software\Classes\Applications\GameDrop.exe
    HKCU\Software\Classes\magnet          (only while its command points to GameDrop.exe)
    HKCU\Software\GameDrop\Capabilities
    HKCU\Software\RegisteredApplications (value "GameDrop")
    HKCU\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\magnet\UserChoiceLatest
    HKCU\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\magnet\UserChoice
    HKCU\Software\Microsoft\Windows\CurrentVersion\ApplicationAssociationToasts
        (value "GameDrop.Magnet_magnet")

Turning the switch off removes these entries again, but only while they
belong to GameDrop. GameDrop never touches another torrent client's own
ProgId, registration or magnet choice.


Uninstalling
------------
Installer: open Windows Settings > Apps > Installed apps > GameDrop >
           Uninstall. The uninstaller removes the desktop shortcut Setup
           created (if any), the per-user magnet registration and the
           GameDrop magnet choice (again only while they belong to
           GameDrop) and asks whether to delete %LOCALAPPDATA%\GameDrop
           as well (the default is to keep your settings, queue and
           logs).
Portable:  in GameDrop open Settings, turn "Open magnet links in
           GameDrop" off, close GameDrop, then delete the GameDrop
           folder. Delete %LOCALAPPDATA%\GameDrop too if you do not want
           to keep your queue, settings and logs. A desktop shortcut
           created from Settings can be removed there first; a shortcut
           made by Setup or on first launch is safe to delete by hand.


Troubleshooting
---------------
- Magnet links open the wrong app: open Settings (Ctrl+,) > Magnet links.
  If the switch is on, press "Use GameDrop" to make GameDrop the magnet
  app again. If the switch is off, turn it on.
- Magnet handling could not be switched: the notification and the newest
  log file in %LOCALAPPDATA%\GameDrop\logs say why. A locked-down Windows
  account or a future Windows build with a newer association hash scheme
  can refuse the change.
- A dead torrent shows "Looking up torrent details" and eventually an
  error after about 90 seconds. Close the dialog and try another link.
- With Auto installation On, Windows shows the administrator (UAC)
  prompt as soon as a download starts. If you cancel it, the download
  keeps going and GameDrop asks again when the files finish (or press
  Install on the card in Downloaded files). A paused download, or one
  parked by the download schedule, asks only when you start or resume it.
- A runtime download or setup fails ("The download failed: ..." or "The
  downloaded runtime did not pass Microsoft signature verification."):
  check the internet connection and any proxy, then press Retry install.
  Cached packages live in %LOCALAPPDATA%\GameDrop\runtime-cache.
- If something fails, check the newest file in
  %LOCALAPPDATA%\GameDrop\logs. To wipe all GameDrop logs instead, open
  Settings > About & privacy, review the log count and size under "Logs
  stored on this PC" and press "Clear all logs" (then confirm). Only log
  files in that logs folder are deleted; downloads, installed games and
  settings stay untouched, and a log file still held open by another
  process is reported so you can close it and try again.
- Game repacks can be large. GameDrop refuses to start a download when
  the selected drive does not have enough free space for the selected
  files.
- Updates: GameDrop checks the public GitHub repository
  (https://github.com/cg409/GameDrop) when it starts and asks the GitHub
  Releases API whether a newer release exists. When there is one, the
  banner and Settings > About & privacy show "Update now" (or "Open
  release page" when the app folder is not writable or the release has no
  portable ZIP with a published size and SHA-256). Pressing "Update now"
  downloads, verifies, installs and restarts GameDrop. If an update fails,
  GameDrop restarts the previous version and shows the reason; the update
  log (update-<version>.log) and the newest app log in
  %LOCALAPPDATA%\GameDrop\logs say why. The source, release notes and
  downloads live at https://github.com/cg409/GameDrop/releases. If GitHub
  cannot be reached or there is no newer release, GameDrop stays quiet
  and keeps working normally.


Third-party components
----------------------
GameDrop uses MonoTorrent (MIT), Mono.Nat (MIT), ReusableTasks (MIT),
StandardSocketsHttpHandler (MIT), Newtonsoft.Json (MIT) and Microsoft .NET
libraries (MIT). Its magnet-association code adapts the MIT-licensed
cssxn/UserChoiceLatestHash and follows the MIT-licensed PS-SFTA legacy
hash layout. The bundled FitGirl install engine is arc-unpacker 1.0.15
by JoeyKhd (MIT or Apache-2.0); its licence files ship in engine\.
Microsoft Visual C++, DirectX and .NET Framework packages are not
bundled: GameDrop downloads them from Microsoft only when a game
requires a missing runtime. Full notices ship in
THIRD-PARTY-NOTICES.txt next to GameDrop.exe.
