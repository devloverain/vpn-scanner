# TUN Mode Startup Timeout Fix

## Issue Summary

Launching **TUN mode** in VPN Scanner v2.1.8 failed with a 10-second `HttpClient` timeout after the local Xray proxy and Wintun adapter had already started:

```text
Mode: TUN
Error: TUN failed: The request was canceled due to the configured HttpClient.Timeout of 10 seconds elapsing.
```

This occurred across multiple working nodes (both raw IP and domain-based VLESS servers) where the pre-TUN SOCKS5 connectivity check had already succeeded.

---

## Root Cause Analysis

Inspection of `%LocalAppData%\VpnScanner\Logs\debug.log`, the generated `sing-box` TUN configuration, and Windows networking behavior identified three compounding causes:

1. **IPv6 route enabled on TUN (`fdfe:dcba:9876::1/126`)**
   - Assigning an IPv6 address to the Wintun interface installed a `::/0` default IPv6 route on Windows.
   - Windows DNS returned `AAAA` records first (for example, `www.google.com -> 2001:4860:4802:32::78`).
   - `.NET SocketsHttpHandler` attempts resolved IP addresses sequentially without Happy Eyeballs and with an infinite default `ConnectTimeout`. When the upstream VPN server lacked IPv6 connectivity and silently dropped IPv6 packets, the request hung on the first `AAAA` address until the 10-second `HttpClient.Timeout` fired without ever falling back to IPv4.

2. **Unspecified `sing-box` TUN `stack` on Windows**
   - Omitting `stack` caused `sing-box` to use the Windows `system`/`mixed` TCP/IP stack rather than userspace `gvisor`.
   - On Windows 11 (24H2 / build 26100), especially on hosts with Hyper-V virtual switches (`vEthernet (Default Switch)`) or Windows Defender Firewall enabled, rewritten inbound TCP packets on a newly created Wintun adapter can be silently dropped.

3. **Stale/poisoned Windows DNS cache & brittle post-TUN verification**
   - Pre-VPN DNS cache entries (including ISP sinkhole IPs in excluded ranges like `10.0.0.0/8` or cached `AAAA` records) were not flushed when the TUN interface came up.
   - The post-TUN check performed a single 10-second request to one URL (`LatencyUrl`) with no retry while Windows finished applying routes, no stage identification in the error message, and no `sing-box` stderr/stdout logging to `debug.log`.

---

## Changes Implemented

### 1. `Core/TunRunner.cs`
- **Userspace `gvisor` stack**: Set `stack = "gvisor"` on the `tun` inbound (supported by the bundled `sing-box` `with_gvisor` build) to handle TCP/UDP completely in userspace and avoid Windows TCP/IP NAT loopback and firewall drops.
- **IPv4-only TUN & DNS strategy**:
  - Changed TUN `address` from `["172.19.0.1/30", "fdfe:dcba:9876::1/126"]` to `["172.19.0.1/30"]`.
  - Changed `dns.strategy` from `"prefer_ipv4"` to `"ipv4_only"`.
  - Excluded `$"{serverAddress}/32"` (when IPv4) along with local/private IPv4 ranges (`127.0.0.0/8`, `10.0.0.0/8`, `192.168.0.0/16`, `169.254.0.0/16`).
- **Windows DNS cache flush**: Added `DnsFlushResolverCache()` (`dnsapi.dll`) after the TUN adapter comes up and again on shutdown (`DisposeAsync`) so stale or ISP-poisoned DNS records do not bypass or stall TUN routing.
- **Diagnostics**: Forwarded `sing-box` stdout/stderr lines to `DebugLog` (`sing-box: ...`) and made `GetErrors()` public for failure reporting.

### 2. `Core/CoreBridge.cs`
- **Stage-tracked TUN startup**: Added explicit `tunStage` tracking across server resolution, Xray startup, SOCKS5 pre-check, TUN adapter startup, and post-TUN system traffic verification so any error clearly identifies the failing step.
- **Resilient post-TUN verification (`VerifyTunHttpsAsync`)**:
  - Uses `SocketsHttpHandler` with `UseProxy = false`, `AllowAutoRedirect = false`, `ConnectTimeout = 5s`, and `PooledConnectionLifetime = TimeSpan.Zero`.
  - Probes both `LatencyUrl` (`https://www.google.com/generate_204`) and `https://www.cloudflare.com/cdn-cgi/trace` in parallel, succeeding as soon as either responds.
  - Retries once after a 1-second pause to allow Windows route/DNS convergence after Wintun creation.
- **Failure logging**: Logs captured `sing-box` output to `DebugLog` whenever TUN startup or verification fails.

---

## Verification

- Validated the generated `sing-box` configuration with `sing-box.exe check -c <config>` (`ExitCode: 0`).
- Verified clean build via `dotnet build "VPN Scanner.csproj" --no-restore` (`0 Warnings, 0 Errors`).

## Troubleshooting Notes

If TUN mode still fails on a specific node:
1. Ensure VPN Scanner is running **as Administrator** (required by Wintun).
2. Check `%LocalAppData%\VpnScanner\Logs\debug.log` for the exact failing stage (`TUN failed (<stage>): ...`), `TUN HTTPS check` entries, and `sing-box:` log lines.
3. Verify the node works in System Proxy mode first to rule out dead or rate-limited upstream servers.
