# VPN Scanner `v2.1.5`

Windows desktop application built with **.NET 10** and **WPF** that scans free public proxy configurations (`VLESS`, `VMess`, `Trojan`, `Shadowsocks`, `Hysteria2`) to find the fastest, most reliable routes for your internet connection.

## Preview

### Scanning & Verification
![Scanning Process](docs/media/01-scanning-process.gif)

### Interactive Exit Map & Connections
![Exit Map](docs/media/02-exit-map.gif)

## Features
- **Free Config Scanning**: Scans built-in public config feeds (with CDN fallback & local cache) alongside custom subscription URLs, pasted share links, and local `.txt` imports to get the best result for your internet.
- **4-Stage Verification Pipeline**: High-concurrency TCP probe → Xray real HTTP/social checks (Google, Telegram, YouTube, Instagram) → GeoIP exit-country lookup → Download speed & quality ranking.
- **Interactive Exit Map**: Flat bounded Mercator map with country hover highlights, flag tooltips, and one-click country/route selection in **Connections**.
- **System Proxy & TUN Mode**: Connect through the Windows system proxy using the bundled `xray.exe` core, or switch to **TUN** mode using the bundled `sing-box.exe` and `wintun.dll` components (run as administrator for TUN mode).
- **Windows Installer**: Self-contained `win-x64` setup with all dependencies (`xray.exe`, `sing-box.exe`, `wintun.dll`) and full **Control Panel / Add or Remove Programs** uninstall support.

## Scan Behavior & Logs
Each focused scan quick-checks candidates until it collects 50 working routes, checks 2,000 candidates, reaches three minutes of quick verification, or exhausts candidates. It then performs deeper verification and GeoIP lookup on the collected routes, prioritizing country diversity in recommendations. Healthy results are retained locally for one week and restored on startup.

Click **Performance logs** in the sidebar to open `%LOCALAPPDATA%\VpnScanner\Logs\Performance`. Reports exclude config links, subscription URLs, and raw error messages.

## Connections & Tray
- **Connections** opens after a completed scan or when saved working results are restored. Drag to pan, scroll to zoom, and hover over a country for its name, flag, and verified route count.
- Closing the window minimizes VPN Scanner to the Windows notification area while keeping the active connection running. Right-click the tray icon to switch routes, disconnect, reopen, or **Exit and disconnect**.

## Build & Installer
```powershell
# Build solution
dotnet build "VPN Scanner.slnx" -c Release

# Publish self-contained win-x64 build + Windows installer (Inno Setup)
powershell -ExecutionPolicy Bypass -File .\Publish-Installer.ps1
```

The installer output is written to `installer/Output/VpnScanner-Setup-2.1.5-win-x64.exe` and includes all runtime, Xray, and TUN dependencies plus Control Panel uninstallation.
