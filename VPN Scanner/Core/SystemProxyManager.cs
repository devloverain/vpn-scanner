using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace VpnScanner.Core;

public sealed class ProxySettingsBackup
{
    public int ProxyEnable { get; set; }
    public string? ProxyServer { get; set; }
    public string? AutoConfigUrl { get; set; }
    public string? ProxyOverride { get; set; }
    public bool HasCaptured { get; set; }
    public Dictionary<string, uint> ProxiedConnections { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Windows System Proxy manager replicating NetCore's WinINet &amp; RAS logic (SystemProxy.cpp).
/// Manages LAN and active dial-up/VPN connection proxy settings with full in-memory backup,
/// registry synchronization, and automatic cleanup on process exit.
/// </summary>
public sealed class SystemProxyManager : IDisposable
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    // WinINet Option constants
    private const int INTERNET_OPTION_PER_CONNECTION_OPTION = 75;
    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;
    private const int INTERNET_OPTION_PROXY_SETTINGS_CHANGED = 95;

    // Per-connection option codes
    private const int INTERNET_PER_CONN_FLAGS = 1;
    private const int INTERNET_PER_CONN_PROXY_SERVER = 2;
    private const int INTERNET_PER_CONN_PROXY_BYPASS = 3;
    private const int INTERNET_PER_CONN_AUTOCONFIG_URL = 4;
    private const int INTERNET_PER_CONN_FLAGS_UI = 10;

    // Proxy type flags
    private const uint PROXY_TYPE_DIRECT = 0x00000001;
    private const uint PROXY_TYPE_PROXY = 0x00000002;
    private const uint PROXY_TYPE_AUTO_PROXY_URL = 0x00000004;
    private const uint PROXY_TYPE_AUTO_DETECT = 0x00000008;

    // Error codes
    private const int ERROR_SUCCESS = 0;
    private const int ERROR_BUFFER_TOO_SMALL = 603;

    #region WinINet & RAS P/Invoke Native Structures

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct INTERNET_PER_CONN_OPTION_LISTW
    {
        public int dwSize;
        public IntPtr pszConnection;
        public int dwOptionCount;
        public int dwOptionError;
        public IntPtr pOptions;
    }

    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
    private struct INTERNET_PER_CONN_OPTIONW
    {
        [FieldOffset(0)]
        public int dwOption;

        [FieldOffset(8)]
        public uint dwValue;

        [FieldOffset(8)]
        public IntPtr pszValue;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RASENTRYNAMEW
    {
        public int dwSize;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
        public string szEntryName;
        public int dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 261)]
        public string szPhonebook;
    }

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool InternetSetOptionW(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    [DllImport("wininet.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool InternetQueryOptionW(IntPtr hInternet, int dwOption, IntPtr lpBuffer, ref int lpdwBufferLength);

    [DllImport("rasapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int RasEnumEntriesW(
        IntPtr reserved,
        string? lpszPhonebook,
        [In, Out] RASENTRYNAMEW[]? lprasentryname,
        ref int lpcb,
        out int lpcEntries);

    #endregion

    private sealed class PersistedProxyState
    {
        public int OwnerPid { get; set; }
        public string? AppliedProxyServer { get; set; }
        public DateTime AppliedAtUtc { get; set; }
        public ProxySettingsBackup Backup { get; set; } = new();
    }

    private static readonly Lazy<SystemProxyManager> _lazyInstance = new(() => new SystemProxyManager());
    public static SystemProxyManager Instance => _lazyInstance.Value;

    private static string DefaultBackupFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VpnScanner",
        "proxy-backup.json");

    private readonly object _lock = new();
    private readonly ProxySettingsBackup _backup = new();
    private readonly string _backupFilePath;
    private bool _isDisposed;

    public bool IsProxyApplied { get; private set; }
    public string? ActiveProxyServer { get; private set; }
    public ProxySettingsBackup CurrentBackup => _backup;

    public SystemProxyManager(string? backupFilePath = null)
    {
        _backupFilePath = string.IsNullOrWhiteSpace(backupFilePath) ? DefaultBackupFilePath : backupFilePath;

        // Process exit & OS shutdown hooks for clean teardown of system proxy settings
        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        try
        {
            SystemEvents.SessionEnding += OnSessionEnding;
        }
        catch
        {
            // Ignore in headless/non-interactive environments
        }
    }

    /// <summary>
    /// Captures existing Windows system proxy settings from the Registry and WinINet.
    /// </summary>
    public ProxySettingsBackup CaptureCurrentSettings()
    {
        lock (_lock)
        {
            var result = new ProxySettingsBackup();
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
                if (key != null)
                {
                    result.ProxyEnable = (int)(key.GetValue("ProxyEnable", 0) ?? 0);
                    result.ProxyServer = key.GetValue("ProxyServer") as string;
                    result.AutoConfigUrl = key.GetValue("AutoConfigURL") as string;
                    result.ProxyOverride = key.GetValue("ProxyOverride") as string;
                    result.HasCaptured = true;
                }
            }
            catch
            {
                // Registry read fallback
            }

            // Capture WinINet auto/PAC flags for LAN and RAS connections
            var connections = GetProxyConnectionNames();
            foreach (var conn in connections)
            {
                result.ProxiedConnections[conn] = QueryUserAutoFlags(conn);
            }

            return result;
        }
    }

    /// <summary>
    /// Applies Windows System Proxy using host and port, with optional format template.
    /// Replicates NetCore's SystemProxy_Apply(host, port, windowsFormat).
    /// </summary>
    public void ApplyProxy(string host, int port, string format = "")
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Host cannot be empty", nameof(host));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535");

        // Format template matching NetCore SystemProxy.cpp
        string formatted;
        if (format == "http")
            formatted = $"http://{host}:{port}";
        else if (format == "socks")
            formatted = $"socks={host}:{port}";
        else if (string.IsNullOrWhiteSpace(format) || !format.Contains("{port}"))
            formatted = $"{host}:{port}";
        else
            formatted = format.Replace("{ip}", host).Replace("{port}", port.ToString());

        ApplyProxy(formatted);
    }

    /// <summary>
    /// Applies Windows System Proxy (e.g. 127.0.0.1:10808 or socks=127.0.0.1:10808).
    /// Updates LAN and active RAS connections via WinINet and syncs Windows Registry.
    /// </summary>
    public void ApplyProxy(string proxyServer)
    {
        if (string.IsNullOrWhiteSpace(proxyServer))
            throw new ArgumentException("Proxy server cannot be empty", nameof(proxyServer));

        if (!proxyServer.Contains(':'))
            throw new ArgumentException("Proxy server must contain host and port (e.g. 127.0.0.1:2080)", nameof(proxyServer));

        lock (_lock)
        {
            // 1. In-memory backup: capture original user settings if not yet captured
            if (!_backup.HasCaptured)
            {
                var cur = CaptureCurrentSettings();
                _backup.ProxyEnable = cur.ProxyEnable;
                _backup.ProxyServer = cur.ProxyServer;
                _backup.AutoConfigUrl = cur.AutoConfigUrl;
                _backup.ProxyOverride = cur.ProxyOverride;
                _backup.HasCaptured = true;

                foreach (var kvp in cur.ProxiedConnections)
                {
                    _backup.ProxiedConnections[kvp.Key] = kvp.Value;
                }
            }

            SaveBackupToDisk(proxyServer);

            // 2. Set Registry values for broad Windows / browser compatibility
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true);
                if (key != null)
                {
                    key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                    key.SetValue("ProxyServer", proxyServer, RegistryValueKind.String);
                    key.SetValue("ProxyOverride", "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>", RegistryValueKind.String);
                    key.DeleteValue("AutoConfigURL", false);
                }
            }
            catch (Exception ex)
            {
                DebugLog.Write($"SystemProxyManager Registry write warning: {ex.Message}");
            }

            // 3. Set WinINet per-connection options for LAN and all active RAS connections
            var connections = GetProxyConnectionNames();
            foreach (var conn in connections)
            {
                if (!_backup.ProxiedConnections.ContainsKey(conn))
                {
                    _backup.ProxiedConnections[conn] = QueryUserAutoFlags(conn);
                }

                SetPerConnectionProxy(conn, proxyServer);
            }

            // 4. Broadcast settings changed notifications
            AnnounceSettingsChanged();

            IsProxyApplied = true;
            ActiveProxyServer = proxyServer;
        }
    }

    /// <summary>
    /// Clears active proxy and restores original user settings with 100% fidelity.
    /// </summary>
    public void ClearProxy()
    {
        ClearAndRestoreProxy();
    }

    /// <summary>
    /// Clears active proxy and restores original user settings with 100% fidelity.
    /// </summary>
    public void ClearAndRestoreProxy()
    {
        lock (_lock)
        {
            if (!_backup.HasCaptured && !TryLoadBackupFromDisk())
            {
                IsProxyApplied = false;
                ActiveProxyServer = null;
                DeleteBackupFromDisk();
                return;
            }

            // 1. Restore Windows Registry values
            try
            {
                using var restoreKey = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true);
                if (restoreKey != null)
                {
                    restoreKey.SetValue("ProxyEnable", _backup.ProxyEnable, RegistryValueKind.DWord);

                    if (_backup.ProxyServer != null)
                        restoreKey.SetValue("ProxyServer", _backup.ProxyServer, RegistryValueKind.String);
                    else
                        restoreKey.DeleteValue("ProxyServer", false);

                    if (_backup.AutoConfigUrl != null)
                        restoreKey.SetValue("AutoConfigURL", _backup.AutoConfigUrl, RegistryValueKind.String);
                    else
                        restoreKey.DeleteValue("AutoConfigURL", false);

                    if (_backup.ProxyOverride != null)
                        restoreKey.SetValue("ProxyOverride", _backup.ProxyOverride, RegistryValueKind.String);
                    else
                        restoreKey.DeleteValue("ProxyOverride", false);
                }
            }
            catch { }

            // 2. Restore WinINet per-connection settings
            foreach (var kvp in _backup.ProxiedConnections)
            {
                uint restoreFlags = PROXY_TYPE_DIRECT | kvp.Value;
                SetPerConnectionFlags(kvp.Key, restoreFlags);
            }

            _backup.HasCaptured = false;
            _backup.ProxiedConnections.Clear();
            DeleteBackupFromDisk();

            // 3. Broadcast WinINet settings change notifications
            AnnounceSettingsChanged();

            IsProxyApplied = false;
            ActiveProxyServer = null;
        }
    }

    /// <summary>
    /// Recovers and restores Windows system proxy settings if a previous session crashed,
    /// was killed, or left an orphaned dead loopback proxy (e.g. 127.0.0.1:port with no listener).
    /// </summary>
    public bool RecoverStaleProxyIfNeeded()
    {
        lock (_lock)
        {
            // 1. Check persisted backup from an unclean exit
            var persisted = ReadPersistedState();
            if (persisted != null && persisted.Backup.HasCaptured)
            {
                if (IsOwnerProcessAlive(persisted.OwnerPid))
                    return false;

                ApplyPersistedBackupToMemory(persisted.Backup);
                ClearAndRestoreProxy();
                DebugLog.Write($"SystemProxyManager: restored stale proxy backup from crashed session (PID {persisted.OwnerPid}).");
                return true;
            }

            // 2. Fallback for upgrades from older versions without a backup file:
            //    if ProxyEnable == 1 and ProxyServer points to a dead 127.0.0.1/localhost port, clear it.
            if (IsProxyApplied)
                return false;

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true);
                if (key == null)
                    return false;

                var enabled = (int)(key.GetValue("ProxyEnable", 0) ?? 0);
                var server = key.GetValue("ProxyServer") as string;
                if (enabled != 1 || !TryParseDeadLoopbackPort(server, out int port))
                    return false;

                if (IsPortListening(port))
                    return false;

                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                key.DeleteValue("ProxyServer", false);

                foreach (var conn in GetProxyConnectionNames())
                {
                    uint autoFlags = QueryUserAutoFlags(conn);
                    SetPerConnectionFlags(conn, PROXY_TYPE_DIRECT | autoFlags);
                }

                AnnounceSettingsChanged();
                DebugLog.Write($"SystemProxyManager: cleared orphaned dead loopback proxy '{server}' (no listener on port {port}).");
                return true;
            }
            catch (Exception ex)
            {
                DebugLog.Write($"SystemProxyManager stale proxy check warning: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// Broadcasts WinINet change notification to all running Windows processes and browsers.
    /// </summary>
    public static void AnnounceSettingsChanged()
    {
        try
        {
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_PROXY_SETTINGS_CHANGED, IntPtr.Zero, 0);
            InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
        }
        catch { }
    }

    #region WinINet Internal Helpers

    private static List<string> GetProxyConnectionNames()
    {
        var names = new List<string> { string.Empty }; // Default LAN connection ("")

        try
        {
            int cb = 0;
            int entries = 0;
            int ret = RasEnumEntriesW(IntPtr.Zero, null, null, ref cb, out entries);
            if (ret == ERROR_BUFFER_TOO_SMALL && cb > 0)
            {
                int count = cb / Marshal.SizeOf<RASENTRYNAMEW>() + 1;
                var rasEntries = new RASENTRYNAMEW[count];
                rasEntries[0].dwSize = Marshal.SizeOf<RASENTRYNAMEW>();
                cb = count * Marshal.SizeOf<RASENTRYNAMEW>();

                ret = RasEnumEntriesW(IntPtr.Zero, null, rasEntries, ref cb, out entries);
                if (ret == ERROR_SUCCESS)
                {
                    for (int i = 0; i < entries; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(rasEntries[i].szEntryName))
                        {
                            names.Add(rasEntries[i].szEntryName);
                        }
                    }
                }
            }
        }
        catch
        {
            // If RAS is unavailable, return only LAN settings
        }

        return names;
    }

    private static uint QueryUserAutoFlags(string connection)
    {
        foreach (int which in new[] { INTERNET_PER_CONN_FLAGS_UI, INTERNET_PER_CONN_FLAGS })
        {
            int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTIONW>();
            IntPtr pOpt = Marshal.AllocHGlobal(optSize);
            IntPtr pConn = string.IsNullOrEmpty(connection) ? IntPtr.Zero : Marshal.StringToHGlobalUni(connection);

            try
            {
                var opt = new INTERNET_PER_CONN_OPTIONW { dwOption = which };
                Marshal.StructureToPtr(opt, pOpt, false);

                var list = new INTERNET_PER_CONN_OPTION_LISTW
                {
                    dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LISTW>(),
                    pszConnection = pConn,
                    dwOptionCount = 1,
                    dwOptionError = 0,
                    pOptions = pOpt
                };

                int listSize = list.dwSize;
                IntPtr pList = Marshal.AllocHGlobal(listSize);

                try
                {
                    Marshal.StructureToPtr(list, pList, false);
                    if (InternetQueryOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, pList, ref listSize))
                    {
                        var resList = Marshal.PtrToStructure<INTERNET_PER_CONN_OPTION_LISTW>(pList);
                        var resOpt = Marshal.PtrToStructure<INTERNET_PER_CONN_OPTIONW>(resList.pOptions);
                        return resOpt.dwValue & (PROXY_TYPE_AUTO_DETECT | PROXY_TYPE_AUTO_PROXY_URL);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pList);
                }
            }
            catch
            {
                // Fallback to next flag
            }
            finally
            {
                Marshal.FreeHGlobal(pOpt);
                if (pConn != IntPtr.Zero)
                    Marshal.FreeHGlobal(pConn);
            }
        }

        return 0;
    }

    private static bool SetPerConnectionProxy(string connection, string proxyServer)
    {
        int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTIONW>();
        IntPtr pOptions = Marshal.AllocHGlobal(optSize * 2);
        IntPtr pConn = string.IsNullOrEmpty(connection) ? IntPtr.Zero : Marshal.StringToHGlobalUni(connection);
        IntPtr pServerStr = Marshal.StringToHGlobalUni(proxyServer);

        try
        {
            var opt1 = new INTERNET_PER_CONN_OPTIONW
            {
                dwOption = INTERNET_PER_CONN_FLAGS,
                dwValue = PROXY_TYPE_DIRECT | PROXY_TYPE_PROXY
            };

            var opt2 = new INTERNET_PER_CONN_OPTIONW
            {
                dwOption = INTERNET_PER_CONN_PROXY_SERVER,
                pszValue = pServerStr
            };

            Marshal.StructureToPtr(opt1, pOptions, false);
            Marshal.StructureToPtr(opt2, IntPtr.Add(pOptions, optSize), false);

            var list = new INTERNET_PER_CONN_OPTION_LISTW
            {
                dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LISTW>(),
                pszConnection = pConn,
                dwOptionCount = 2,
                dwOptionError = 0,
                pOptions = pOptions
            };

            int listSize = list.dwSize;
            IntPtr pList = Marshal.AllocHGlobal(listSize);

            try
            {
                Marshal.StructureToPtr(list, pList, false);
                return InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, pList, listSize);
            }
            finally
            {
                Marshal.FreeHGlobal(pList);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(pOptions);
            Marshal.FreeHGlobal(pServerStr);
            if (pConn != IntPtr.Zero)
                Marshal.FreeHGlobal(pConn);
        }
    }

    private static bool SetPerConnectionFlags(string connection, uint flags)
    {
        int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTIONW>();
        IntPtr pOptions = Marshal.AllocHGlobal(optSize);
        IntPtr pConn = string.IsNullOrEmpty(connection) ? IntPtr.Zero : Marshal.StringToHGlobalUni(connection);

        try
        {
            var opt = new INTERNET_PER_CONN_OPTIONW
            {
                dwOption = INTERNET_PER_CONN_FLAGS,
                dwValue = flags
            };

            Marshal.StructureToPtr(opt, pOptions, false);

            var list = new INTERNET_PER_CONN_OPTION_LISTW
            {
                dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LISTW>(),
                pszConnection = pConn,
                dwOptionCount = 1,
                dwOptionError = 0,
                pOptions = pOptions
            };

            int listSize = list.dwSize;
            IntPtr pList = Marshal.AllocHGlobal(listSize);

            try
            {
                Marshal.StructureToPtr(list, pList, false);
                return InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, pList, listSize);
            }
            finally
            {
                Marshal.FreeHGlobal(pList);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(pOptions);
            if (pConn != IntPtr.Zero)
                Marshal.FreeHGlobal(pConn);
        }
    }

    #endregion

    private void SaveBackupToDisk(string appliedProxyServer)
    {
        try
        {
            var dir = Path.GetDirectoryName(_backupFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var state = new PersistedProxyState
            {
                OwnerPid = Environment.ProcessId,
                AppliedProxyServer = appliedProxyServer,
                AppliedAtUtc = DateTime.UtcNow,
                Backup = _backup
            };

            var json = JsonSerializer.Serialize(state);
            var tmpPath = _backupFilePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _backupFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            DebugLog.Write($"SystemProxyManager backup write warning: {ex.Message}");
        }
    }

    private PersistedProxyState? ReadPersistedState()
    {
        try
        {
            if (!File.Exists(_backupFilePath))
                return null;

            var json = File.ReadAllText(_backupFilePath);
            return JsonSerializer.Deserialize<PersistedProxyState>(json);
        }
        catch
        {
            return null;
        }
    }

    private bool TryLoadBackupFromDisk()
    {
        var state = ReadPersistedState();
        if (state == null || !state.Backup.HasCaptured)
            return false;

        ApplyPersistedBackupToMemory(state.Backup);
        return true;
    }

    private void ApplyPersistedBackupToMemory(ProxySettingsBackup source)
    {
        _backup.ProxyEnable = source.ProxyEnable;
        _backup.ProxyServer = source.ProxyServer;
        _backup.AutoConfigUrl = source.AutoConfigUrl;
        _backup.ProxyOverride = source.ProxyOverride;
        _backup.HasCaptured = true;
        _backup.ProxiedConnections.Clear();
        foreach (var kvp in source.ProxiedConnections)
            _backup.ProxiedConnections[kvp.Key] = kvp.Value;
    }

    private void DeleteBackupFromDisk()
    {
        try
        {
            if (File.Exists(_backupFilePath))
                File.Delete(_backupFilePath);
        }
        catch { }
    }

    private static bool IsOwnerProcessAlive(int pid)
    {
        if (pid <= 0 || pid == Environment.ProcessId)
            return false;

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited && proc.ProcessName.Contains("VpnScanner", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseDeadLoopbackPort(string? proxyServer, out int port)
    {
        port = 0;
        if (string.IsNullOrWhiteSpace(proxyServer))
            return false;

        var match = Regex.Match(proxyServer.Trim(), @"^(?:https?://|socks=)?(?:127\.0\.0\.1|localhost):(\d{1,5})$", RegexOptions.IgnoreCase);
        if (!match.Success)
            return false;

        return int.TryParse(match.Groups[1].Value, out port) && port is >= 1 and <= 65535;
    }

    private static bool IsPortListening(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Any(ep => ep.Port == port);
        }
        catch
        {
            return true; // Fail safe: assume listening if we cannot query
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        try
        {
            ClearAndRestoreProxy();
        }
        catch { }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        try
        {
            ClearAndRestoreProxy();
        }
        catch { }
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            ClearAndRestoreProxy();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
        try
        {
            SystemEvents.SessionEnding -= OnSessionEnding;
        }
        catch { }

        try
        {
            ClearAndRestoreProxy();
        }
        catch { }
    }
}
