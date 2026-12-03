# Project structure and scan behavior

VPN Scanner is a Windows desktop application built with .NET 10 and WPF. The solution entry point is `VPN Scanner.slnx`; the main application project is `VPN Scanner/VPN Scanner.csproj`.

## How many configurations are accepted or ignored?

There is no fixed maximum number of configuration links the parser can accept. It extracts VLESS, VMess, Trojan, Shadowsocks (`ss`/`shadowsocks`), and Hysteria2 (`hy2`/`hysteria2`) share links from downloaded text, pasted text, and imported files. Only VLESS is enabled by default. VMess, Trojan, Shadowsocks, and Hysteria2 are available as opt-in protocol checkboxes in Settings. Additional transport and node filters are optional. A scan reports its actual counts because source contents change over time.

The scanner distinguishes these outcomes:

- **Parsed and unique:** valid supported links retained for the scan.
- **Malformed/unsupported:** links that match a supported scheme but fail parsing are counted as invalid and skipped. Unrecognized text that does not look like a supported link is not counted as a config.
- **Duplicate:** repeated links across sources are merged by a deduplication key and counted as duplicates.
- **Filtered out:** parsed configs that do not match the selected protocol checkboxes or optional transport/node rules. By default, only VLESS is selected.
- **Unverified/non-working:** parsed configs are still candidates; network checks may later mark them failed. This is separate from parsing and filtering.

The app starts with all 19 built-in Barry-Far feeds enabled. It also upgrades the previous untouched Sub5–Sub10 default on startup; a custom feed selection is preserved. You can add custom feeds or import/paste configs. There is no application-level total-config limit in the parser. Each focused scan quick-checks up to 2,000 candidates for up to three minutes to collect 50 working routes, then deep-verifies and locates the routes it collected. **Scan more** continues when requested. Healthy route results are saved locally for seven days and restored at startup; Connections can refresh the exit location of all healthy routes.

The offline globe data contains 251 country/region entries in `Assets/World/world.json`. A map entry does not imply that the scanner has a working proxy exit in that country: the country becomes available in Connections only after a result's exit country is identified.

## Main folders and files

- `VPN Scanner/MainWindow.xaml` and `MainWindow.xaml.cs` — WPF interface, scan orchestration, settings, source selection, result list, and Connections view.
- `VPN Scanner/Core/` — core logic: subscription fetching and caching, link parsing, filtering, network probes, scan pipeline, Xray configuration and process management, GeoIP, and system proxy integration.
- `VPN Scanner/Core/TunRunner.cs` — starts the bundled sing-box TUN engine with Wintun, an Xray SOCKS bridge, and a Windows job object to terminate the engine when the app exits. The bundled components' license files are alongside them.
- `VPN Scanner/Controls/` — custom visuals, including the country globe and dashboard charts.
- `VPN Scanner/Themes/` — shared WPF theme resources.
- `VPN Scanner/Assets/` — application icon, visual assets, and offline world map data/atlases.
- `tools/build-map-assets.cjs` — utility for generating map assets.
- `tests/e2e/` — end-to-end and contract test project with fixtures and mock services.
- `tests/adversarial/` — adversarial/focused scan test project.
- `installer/` and `Publish-Installer.ps1` — Inno Setup installer definition and publish/installer script.
- `README.md` — feature overview, usage notes, performance logs, and build instructions.

## Scan flow

1. Select enabled built-in or custom subscription sources and fetch their text, using fallback endpoints or local cache when available.
2. Extract supported share links, parse them, merge duplicates, and apply the configured filter rules.
3. Run TCP reachability checks, then Xray-backed service verification, GeoIP lookup, and optional deeper checks such as speed, stability, or service-specific tests.
4. Rank successful results, display routes and country information, and write exports such as `worked.txt`.

GeoIP first observes the public exit IP through that candidate's own Xray tunnel. It then tries FreeIPAPI, IPWho.is, and IP-API with that explicit IP, first through the normal Windows network path and then through the candidate tunnel if needed. The response is accepted only when it reports the observed IP, so the PC's own country cannot be substituted for the proxy exit. Country remains unknown if the exit IP cannot be observed or every provider fails or blocks the request.

Useful implementation files include `Core/SubscriptionService.cs` (sources and downloads), `Core/LinkParser.cs` (link recognition and parsing), `Core/NodeFilter.cs` (filter rules), and `Core/ScannerEngine.cs` (scan stages and shortlist limits).
