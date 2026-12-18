# WinTile

Hyprland-style (Omarchy feel) dwindle tiling for Windows 11. One small exe, tray icon, no flicker.

## Install

1. Download `WinTile.exe` from the [latest release](https://github.com/MaxDBerg/WinTile/releases/latest) and double-click it.
2. Click **Install**. Done: your windows tile, and WinTile starts with Windows.

No admin rights, no .NET to install, works on any Windows 10/11 x64 PC. It installs to `%LOCALAPPDATA%\Programs\WinTile`, adds a Start menu entry, and appears in **Settings â†’ Apps** for uninstalling.
Prefer not to install? Click **Just run it** instead.

### Verify the download

Every release lists the SHA-256 of each file in its notes and in `SHA256SUMS.txt`. Check yours:

```powershell
Get-FileHash .\WinTile.exe
```

The hash must match the release notes exactly.

Releases are built by GitHub Actions straight from this repository and carry a signed [build attestation](https://docs.github.com/actions/security-for-github-actions/using-artifact-attestations). It proves the file came from this code and wasn't swapped afterwards. Check it with the [GitHub CLI](https://cli.github.com) (version 2.49 or newer):

```powershell
gh attestation verify .\WinTile.exe --repo MaxDBerg/WinTile
```

Windows may show "Windows protected your PC" the first time, because the exe isn't code-signed. Click **More info â†’ Run anyway**, or build it yourself (see Build).

**Settings:** double-click the tray icon, open WinTile from the Start menu again, or `WinTile.exe dispatch settings`.
Everything is in there: shortcuts (press **Record** and hit the keys), gaps, border colours, games, floating apps, and the list of remembered apps.

**Quit:** tray â†’ Quit, or `Win+Shift+Esc`. Every window is put back to normal.

**Moving to another PC:** copy `%USERPROFILE%\.config\wintile\config.json` over. `memory.json` next to it holds which app lives on which workspace.

## Keys

| Keys | Action |
|---|---|
| `Win+Enter` | Terminal (`wt.exe`) |
| `Win+W` | Close window |
| `Win+â†â†‘â†’â†“` | Focus window in direction (crosses monitors) |
| `Win+Shift+â†â†‘â†’â†“` | Swap window in direction (moves to next monitor at edge) |
| `Win+Ctrl+â†â†‘â†’â†“` | Move the split edge |
| `Win+1..9, 0` | Go to workspace 1â€“10 |
| `Win+Shift+1..9, 0` | Send window to workspace (you stay put) |
| `Win+Tab` / `Win+Shift+Tab` | Next / previous non-empty workspace |
| `Win+V` | Toggle floating |
| `Win+F` | Toggle fullscreen (fills screen, keeps taskbar) |
| `Win+J` | Toggle split direction |
| `Win+Shift+=` | Reset all splits to 50/50 |
| `Win+Shift+R` | Reload config |
| `Win+Shift+P` | Pause / resume tiling |
| `Win+Shift+Esc` | Quit |

Mouse: drag a window onto another to swap; drag onto another monitor to move it there; drag a tile edge to resize the split.

## Focus follows mouse

Moving the mouse over a window focuses it. Only real mouse movement counts: a cursor sitting still never steals focus back after you used the keyboard, and keyboard focus moves warp the cursor to the window.

Hover will **not** take focus away from:
- dialogs, prompts (Windows Hello, file pickers, "save changes?"), open menus, Start, Alt-Tab
- a fullscreen game
- anything while a mouse button is held (dragging, selecting)

New standalone prompts like Windows Hello are pulled to the front. Floating windows always stay above tiled ones.

## It remembers your layout (nothing to set up)

WinTile keeps track of which workspace every app lives on, in `memory.json`. It updates by itself whenever you move things and survives reboots.

At login (with tray â†’ **Start with Windows** on):
- apps that were open when you shut down are reopened (not games, not Windows/Store apps, not ones already running)
- for the first 5 minutes, every app that opens goes back to its workspace from last session

After that, apps you open yourself appear where you are, and the memory follows wherever you put them.
Tray â†’ **Reopen last session's apps** does the reopening by hand. `"reopenApps": false` turns it off.

## Optional hard rules

Only if you want them, in `config.json`:

```jsonc
"rules": [
  { "process": "chrome.exe", "workspace": 1 },
  { "process": "Discord.exe", "workspace": 2 },
  { "process": "Deck.exe", "workspace": 3 },
  { "title": "Picture-in-Picture", "float": true }
],
"startup": [
  { "exec": "%LOCALAPPDATA%\\Discord\\Update.exe --processStart Discord.exe", "process": "Discord.exe" }
]
```

- Rules match `process` (exe), `class` or `title` (part of it). First match wins. A window opening on a hidden workspace stays there quietly; you're not dragged along.
- Startup apps launch at login when tray â†’ **Start with Windows** is on, skipped if already running. Tray â†’ **Launch startup apps** runs them by hand.
- WinTile also remembers which workspace every window is on when you quit, pause or update it (same boot only).

## Minimum window sizes

Some apps refuse to get narrower than a certain width. WinTile notices when a window ignores its tile size, remembers that minimum and re-splits so neighbours shrink instead of being overlapped.

## Workspace bar

Lives inside the Windows taskbar, right before the app icons (one per monitor). Highlighted = current workspace, grey = has windows. Click to switch. Because it's part of the taskbar, it hides with it (autohide, fullscreen games).

## Games

Fullscreen windows (borderless or exclusive) are detected automatically, plus anything you add under Settings â†’ Apps â†’ Games. Games are never moved or resized. Leaving a game's workspace minimizes the game (exactly what Alt-Tab does, which every game handles). Coming back restores it. A game restoring itself while you're elsewhere gets sent back down; it can't drag you to its workspace.

`Win+L` can't be overridden (Windows reserves it), so no vim `hjkl` by default. Add your own in config.

## Config

`%USERPROFILE%\.config\wintile\config.json` (created on first run, tray â†’ Edit config, then `Win+Shift+R`).

- `gapsInner`, `gapsOuter` â€” px at 100% scale
- `activeBorder` â€” `#rrggbb`, `default` or `none`
- `followWindowOnMove` â€” `true` to go along with `Win+Shift+N`
- `focusFollowsMouse` (true), `warpCursor` (true)
- `bar` (true), `barPosition` â€” `icons` (next to app icons) or `left` (+ `barOffset` px)
- `gameProcesses` â€” exe names always treated as games
- `ignoreClasses` / `ignoreProcesses` â€” never touch these
- `floatClasses` / `floatProcesses` / `floatTitles` â€” always float these
- `binds` â€” `"Win+Shift+H": "focus left"`. Modifiers: `Win Shift Ctrl Alt`.

Actions: `exec <cmd>`, `close`, `focus|move|resize left|right|up|down`, `workspace N|next|prev`,
`movetoworkspace N`, `float`, `fullscreen`, `togglesplit`, `equalize`, `reload`, `pause`, `quit`.

Scripting (like `hyprctl dispatch`):

```powershell
WinTile.exe dispatch "workspace 3"
```

## Why it doesn't flicker or jump

- Hidden workspaces are parked offscreen, not minimized: no animations, taskbar buttons stay.
- A window is only moved when its position is actually wrong.
- Moves are async, so a frozen app can't freeze the tiler.
- If an app on another workspace grabs focus, WinTile takes focus back and **does not switch**. It only follows when you picked the window yourself (taskbar click, Alt+Tab).
- Apps that fight their tile (minimum size) get corrected 3 times, then left alone instead of looping.
- Keyboard hook runs on its own thread, so keys never lag.

## Limits

- Admin (elevated) windows are skipped unless WinTile runs as admin: Windows blocks moving them otherwise.
- Dialogs, fixed-size windows and always-on-top windows float automatically.
- Log: `%USERPROFILE%\.config\wintile\wintile.log`.

## Build

Needs the .NET 9 SDK.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

Produces `release\WinTile.exe` (single self-contained file) and `release\WinTile-<version>-win-x64.zip`.
Bump `<Version>` in `WinTile.csproj` for a new release: running a newer exe offers to update the installed one, keeping settings.
