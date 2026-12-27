Shoko MPC-HC
============

A Shoko Server plugin that adds a Play in MPC-HC button beside episodes in
the existing Web UI. The player runs on your Windows PC and can start from
closed. No browser extension or playlist download is required for playback.

REQUIREMENTS
Shoko 6.0.0-dev.550, Shoko.Abstractions 6.0.0-alpha.112, Web UI 2.6.0-dev.153.
Windows with .NET Framework 4.x and MPC-HC. Shoko's 6.0 plugin API is still
changing: matching the major version alone does not guarantee compatibility.

INSTALL THE SERVER PLUGIN
In Shoko Settings > Plugin Management > Repositories, add this manifest URL:
https://raw.githubusercontent.com/alekso56/Shoko-MPC-HC/feature/shoko-mpc-playback/manifest.json
Then find Shoko MPC-HC under Browse, install, and restart Shoko.
Shoko downloads the versioned release ZIP from GitHub and verifies its SHA256.
The implementation branch awaits human review before merging into main.

SET UP WINDOWS ONCE
Open MPC-HC setup from Shoko's plugin pages, download Windows Setup, extract
the ZIP, and run Install.cmd. Enter the same Shoko base URL you use in the
browser. Setup discovers common MPC-HC locations or asks you to select it.
For unattended installation, use:
  powershell -NoProfile -File Install.ps1 -ServerUrl http://shoko-server:8111
An optional -PlayerPath argument selects your MPC-HC executable.
Setup installs into LOCALAPPDATA/ShokoMpcHandler and registers shoko-mpc links
for the current Windows user. No administrator privileges or service needed.

PLAY
Refresh the episode page. Click the MPC-HC button beside its AniDB link.
Accept the browser's external-application prompt. Some browsers need a second
gesture: use Open MPC-HC in the notification. Browser prompts cannot be
disabled by the server plugin. The Windows handler launches MPC-HC directly.
Multi-part episodes pass all parts to the player's playlist.
From version 0.1.2, the player receives a stream URL ending in the original
video filename, so its title bar can display the filename instead of a token.
Existing installations should update the server plugin and run Windows Setup
once more. Older Windows handlers remain compatible but keep token-only URLs.

WATCHED STATUS
Version 0.2.0 marks the episode watched in the launching Shoko user's account
when MPC-HC's playback position reaches 90% of the duration. Seeking to or
past 90% also counts. All files of a multipart episode must reach 90%.
Opening a file or stopping before the threshold does not mark it watched.
The handler listens to MPC-HC's native /slave API while playback is active;
it needs no MPC-HC web server. It exits after syncing, closing the player,
or losing the connection. A new launch takes over monitoring a reused player.
Watched updates retry temporary network failures. If saving fails, a Windows
message asks you to mark the episode manually. Refresh Shoko to see the change.
Update both the server plugin and Windows Setup to enable this feature.

RESUME PLAYBACK
Version 0.3.0 saves your position in Shoko for the account that launched the
episode. Reopening it through the MPC-HC button seeks to that position once
the file loads. Bookmarks are saved every five seconds while playing, on
pause, and from the last observed position when the player stops or closes.
Closing immediately after a seek can lose up to one second of observation;
a force-closed helper or interrupted network may lose unsaved progress.
Reaching 90% clears the bookmark, so a finished episode starts at the beginning.
Seeking backwards before completion updates the bookmark. Stopping does not
overwrite it with MPC-HC's reset-to-zero position. A newer launch takes over
the file so delayed reports from the previous launch cannot overwrite it.
Each file in a multipart episode has its own bookmark, restored when loaded.
Update both the plugin and Windows Setup. Older handlers still play and sync
watched status, but do not save or restore position.

TV CASTING
Version 0.4.0 adds a TV button beside the MPC-HC button. It sends the episode
to a separate cast agent on your network, which plays it on a Miracast TV over
Wi-Fi Direct with subtitles burned in. The agent is not part of this plugin;
it runs on its own Linux machine with a Wi-Fi card that supports Wi-Fi Direct.
As a Shoko administrator, open MPC-HC setup under Plugins and fill in TV
casting: the agent URL, the agent secret, and the LAN base URL the agent uses
to reach Shoko. Since version 0.4.1 the settings live there, because current
Web UI versions have no editor for plugin settings. The secret is never shown
back; leave it empty to keep the saved one. Until all three are set, the TV
button says casting is not set up.
Put the TV in mirroring mode, then click the TV button. The notice shows
connecting, playing, stopped or an error, and offers Stop TV. One cast runs at
a time; a new one replaces it. Position is saved to Shoko while casting, and
reaching 90% marks the episode watched. Multi-part episodes cannot be cast yet.
Since version 0.5.0, the menu button beside the TV button lists where you can
cast: the Wi-Fi Direct display and any Google Cast devices the cast agent finds
on your network. Those devices play the original file themselves, so their
own player shows the subtitles. The choice is remembered in this browser.
Since version 0.6.0, a Google Nest Hub can act as a remote: the cast agent
opens a touch page of your Shoko library on the Hub (POST
/api/plugin/ShokoMpc/hub/open, for example from a Home Assistant routine).
Choose a series, an episode and a TV; the episode plays on that TV and the
Hub shows what is playing with a Stop button. The Hub never plays video and
is not listed as a TV. Its link works once, for 60 seconds.
Since version 0.7.0, the Hub's Now playing screen has large controls:
previous episode, rewind 10 seconds, pause/resume, skip 30 seconds and next
episode, over the series poster with a progress bar. They work for Google
Cast and Wi-Fi Direct casts.
Since version 0.8.0, tapping or dragging the timeline seeks, tapping the
middle of the screen skips the opening when the episode has an OP or Opening
chapter, and Back stops the episode.
The browser never receives the agent secret or stream tokens. This release
needs no Windows Setup update.

SECURITY AND LIMITATIONS
The server uses your existing Shoko browser session for launch authorization.
The handler receives only an opaque, single-use ticket valid for 90 seconds.
Video capabilities are scoped to the selected files and user for 12 hours.
The server rechecks file permissions on every stream request. Restarting
Shoko invalidates all outstanding sessions. No permanent API key leaves the
Web UI. Configure HTTPS when using Shoko over an untrusted network.
The handler pins the server address and rejects arbitrary URLs, executables,
redirects, extra protocol parameters, and shell arguments. It never invokes
a shell. Keep the setup folder and installed settings writable only by you.
MPC-HC playback streams original video files, with byte-range seeking. It
does not transcode or transfer separate subtitle files. Embedded subtitles remain in the original video.
Watched-status writes use a separate expiring capability limited to this
launch's files and account. Stream URLs cannot change watched status. The
server checks permissions again and suppresses duplicate completion reports.
The web adapter uses the visible episode's AniDB link; it does not inspect
React internals or alter Shoko's installed Web UI files. Future UI changes
may require an adapter update. The current middleware targets /webui routes.

REMOVE
Run Uninstall.cmd to remove the Windows protocol and handler. It refuses to
overwrite or remove a protocol owned by another program. Disable/uninstall
the plugin through Shoko and restart the server to remove the episode buttons.

BUILD AND TEST
On Windows, install .NET SDK 10. Run ./build.ps1 from PowerShell. It compiles
the Windows handler, embeds setup, builds the plugin, runs backend/protocol
tests and packages artifacts. It updates manifest.json with the archive hash.
For DOM tests, run npm ci in Tests and then npm test.
Do not commit bin, obj, node_modules, artifacts, local settings or credentials.
To publish another version, update the project, dashboard, build script and
manifest release metadata together, then upload the exact generated ZIP.

Apache License 2.0. See LICENSE.
