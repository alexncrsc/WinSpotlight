# WinSpotlight

A Spotlight-style launcher for Windows. Press **Alt+Space** anywhere.

- **Apps**: every installed app (Win32, Microsoft Store, games) plus PATH commands, with fuzzy and initials matching
- **Files and folders**: instant results from the Windows Search index, by name and by content
- **Web**: live Google suggestions; typing a URL opens it directly
- **YouTube**: `yt <song>` lists videos; Enter plays the selected one
- **Prefixes**: `g`, `w` (Wikipedia), `maps`, `img`, `tr` (Translate), `gh`, `emag`, `ai` (Claude), `> command`
- **Calculator and conversions**: `12*7+1`, `sqrt(16)+2^3`, `10 km in mi`, `100 eur in ron` (ECB rates)
- **System**: Settings pages (wifi, bluetooth, dark mode…) and lock, sleep, restart, shutdown, empty Recycle Bin
- **Clipboard history**: Ctrl+4 shows the last 50 copied texts; Enter pastes one
- Preview pane, inline completion, and ranking that learns what you open

## Keys
| Key | Action |
|---|---|
| Enter | Open |
| Ctrl+Enter | Show in Explorer |
| Ctrl+Shift+Enter | Run as administrator |
| Ctrl+C | Copy path / result |
| Tab | Next section |
| → | Accept inline completion |
| Ctrl+1…4 | Filter: Apps, Files, Web, Clipboard |
| Esc | Clear / close |

## Build and install
Requires the .NET 8 SDK.

```powershell
dotnet publish -c Release -o "$env:LOCALAPPDATA\Programs\WinSpotlight"
& "$env:LOCALAPPDATA\Programs\WinSpotlight\WinSpotlight.exe"
```

The first run turns on autostart (HKCU Run). You can toggle it from the tray icon.
Settings live in `%APPDATA%\WinSpotlight\settings.json`: hotkey, search engine, web suggestions, and `Appearance`: `"glass"` (default, Apple-style see-through glass with a light rim and smooth Windows 11 rounded corners) or `"acrylic"` (Windows 11 frosted backdrop). The window opens at the mouse cursor.

Headless self-test: `WinSpotlight.exe --selftest out.txt "calc" "yt song" "10 km in mi"`

## Footprint
In a measured run: about 0.4 s to start, 0% CPU while idle (no polling), about 65 MB private memory, with the working set trimmed while hidden.
