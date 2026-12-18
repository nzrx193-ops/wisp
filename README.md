# Wisp

**A tiny, private, good-looking browser for Windows 11.** About 2 MB on disk, because it uses the Edge (WebView2) engine that is already built into Windows instead of shipping its own copy of Chromium.

![Wisp](docs/screenshot.png)

## Why Wisp

- **No bloat.** No accounts, no sync, no shopping, no news feed, no telemetry. The app is a window, your tabs and a command palette.
- **Private by default.**
  - Built-in ad and tracker blocker covering about 90 ad and tracking networks, with a live "blocked" counter.
  - Strict tracking prevention.
  - HTTPS-only mode.
  - No WebRTC IP leaks.
  - Private tabs.
  - Optional wipe-everything-on-exit.
  - No password or form autofill saved.
- **Proxy support.** Send all traffic through any HTTP or SOCKS proxy: Tor (`socks5://127.0.0.1:9050`), your VPN app's local proxy, or your own server. Set it in Settings.
- **Light on memory.** Tabs you haven't looked at for a while go to sleep, and restored tabs load only when you click them. A live meter shows how much memory Wisp is using.

## Features

| | |
|---|---|
| Command palette (`Ctrl L` / `Ctrl K`) | One box for searching, URLs, open tabs, history and every command, with live search suggestions |
| Vertical tabs | Drag to reorder, right-click to pin, middle-click to close, audio and sleeping indicators |
| Split view (`Ctrl Shift S`) | Two tabs side by side |
| Focus mode (`Ctrl Shift F`) | Hides everything except the page |
| Private tabs (`Ctrl Shift N`) | In-memory only, nothing saved |
| Picture in picture, page screenshot, mute tab, zoom, find, print | All in the palette |
| Session restore | Your tabs come back on start-up |
| New tab page | Clock, search and your most visited sites |
| Themes | Accent colours, dark websites |

### Keyboard shortcuts
`Ctrl T` new tab · `Ctrl W` close · `Ctrl Shift T` reopen closed · `Ctrl Tab` next tab · `Ctrl 1-9` jump to a tab · `Ctrl D` pin · `Ctrl Shift B` hide sidebar · `F11` full screen · `Alt ←/→` back and forward

## Install

1. Download `Wisp.zip` from [Releases](../../releases) and unzip it anywhere.
2. Run `Wisp.exe`.

Wisp needs Windows 10 or 11 with the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). The WebView2 engine is already part of Windows 11.

## Build it yourself

```
dotnet build -c Release
```

## How it works

- **Window:** `Program.cs` is a small WinForms window with no title bar. It runs one WebView2 per tab.
- **Interface:** the sidebar, palette and settings are a single HTML file (`ui/index.html`), drawn underneath the tabs.
- **Palette overlay:** when the palette opens, Wisp takes a snapshot of the page and blurs it, so the palette can float above the page.
- **Data:** your profile, history and settings stay in `%LOCALAPPDATA%\Wisp`. Nothing is sent anywhere.

## Honest notes

- **Proxy, not a VPN:** Wisp is not itself a VPN. It can send its traffic through one: point the Proxy setting at Tor or at the local proxy your VPN provider gives you.
- **Ad blocking:** the blocker works at the network level, so it can't remove ads served from the same site as the video, like YouTube's own ads.

## License

MIT
