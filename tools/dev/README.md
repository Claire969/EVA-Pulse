# Development tools (not shipped)

`Update-EvaPulse.ps1` / `Update-EvaPulse.cmd` — "Ship Update": install the newest green CI build of EVA-Pulse over a
local copy and restart it with the same settings. Copy both files next to `EvaPulse.exe`; double-click the `.cmd`, or
use the Dock **Ship Update** button (it appears only when the script is there). Options: a branch name
(`Update-EvaPulse.cmd r5.3/theme-engine`), `-Yes`, `-InstallDir`, `-NoRestart`. Needs GitHub CLI signed in with an
account that can read the repository; the script installs and signs it in once if missing (winget). No token is stored.
