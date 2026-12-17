# invo-sleep-timer

Windows PowerShell + C# sleep timer and display guard (`Sleep-In-One-Hour.ps1`).

## Behavior

- **Launch:** Keeps the PC awake for `-DelayMinutes` (default `60` minutes / 1 hour) and turns displays off immediately.
- **During countdown:** Mouse activity keeps monitors off; pressing a physical keyboard key cancels the timer, restores settings, and turns displays back on.
- **After countdown:** Releases sleep prevention and puts the PC to sleep (S3).
- **On wake:**
  - Physical keyboard input exits strict mode, restores original wake/power-plan settings, and turns displays on.
  - Approved wired NIC Wake-on-LAN keeps the PC awake with monitors off until a physical keyboard key is pressed.
  - Ambiguous/unapproved wakes (e.g., mouse wheel) are observed briefly and returned to sleep if no physical keyboard input occurs.
- **Safety:** Transactional wake-device and power-plan (`VIDEOIDLE`) backup/restore using a durable recovery journal (`%LOCALAPPDATA%\Sleep-In-One-Hour\recovery-journal.json`) and a detached elevated watchdog process.

## Usage

```powershell
# Default (60 minutes / 1 hour)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Sleep-In-One-Hour.ps1"

# Custom delay in minutes (e.g., 6 hours = 360 minutes)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Sleep-In-One-Hour.ps1" -DelayMinutes 360

# Read-only preflight check
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Sleep-In-One-Hour.ps1" -DryRun

# Graceful cancel / restore
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Sleep-In-One-Hour.ps1" -Cancel
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\Sleep-In-One-Hour.ps1" -RestoreOnly
```

Emergency cancel hotkey while running: `Ctrl+Alt+F12` (or `Ctrl+C` / closing the console window).
