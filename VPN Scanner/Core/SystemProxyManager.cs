using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace VpnScanner.Core;

public sealed class ProxySettingsBackup
{
    public int ProxyEnable { get; set; }
    public string? ProxyServer { get; set; }
    public string? AutoConfigUrl { get; set; }
    public string? ProxyOverride { get; set; }
    public bool HasCaptured { get; set; }
    public Dictionary<string, uint> ProxiedConnections { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ConnectionProxyDetails> ConnectionDetails { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ConnectionProxyDetails(string? Server, string? Bypass, string? AutoConfigUrl);

/// <summary>
/// Windows System Proxy manager replicating NetCore's WinINet &amp; RAS logic (SystemProxy.cpp).
/// Manages LAN and active dial-up/VPN connection proxy settings with full in-memory backup,
/// registry synchronization, and automatic cleanup on process exit.
/// </summary>
public sealed class SystemProxyManager : IDisposable
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    internal const string LocalProxyBypass = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.20.*;172.21.*;172.22.*;172.23.*;172.24.*;172.25.*;172.26.*;172.27.*;172.28.*;172.29.*;172.30.*;172.31.*;192.168.*;<local>";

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

    [StructLayout(LayoutKind.Explicit)]
    private struct OptionValue
    {
        [FieldOffset(0)]
        public uint dwValue;
        [FieldOffset(0)]
        public IntPtr pszValue;
        [FieldOffset(4)]
        private uint _fileTimeHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INTERNET_PER_CONN_OPTIONW
    {
        public int dwOption;
        public OptionValue Value;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GlobalFree(IntPtr pointer);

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
    private FileStream? _settingsLease;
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
                if (QueryConnectionFlags(conn) is uint flags &&
                    TryQueryConnectionString(conn, INTERNET_PER_CONN_PROXY_SERVER, out var server) &&
                    TryQueryConnectionString(conn, INTERNET_PER_CONN_PROXY_BYPASS, out var bypass) &&
                    TryQueryConnectionString(conn, INTERNET_PER_CONN_AUTOCONFIG_URL, out var autoConfigUrl))
                {
                    result.ProxiedConnections[conn] = flags;
                    result.ConnectionDetails[conn] = new(server, bypass, autoConfigUrl);
                }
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
            if (_backup.HasCaptured)
                throw new InvalidOperationException("An earlier Windows proxy session still needs to be restored.");

            {
                AcquireSettingsLease();
                try
                {
                    if (File.Exists(_backupFilePath))
                        throw new InvalidOperationException("An earlier VPN Scanner proxy session needs to be restored. Close VPN Scanner and open it again.");
                    var current = CaptureCurrentSettings();
                    if (!current.HasCaptured || !current.ProxiedConnections.ContainsKey(string.Empty))
                        throw new InvalidOperationException("Could not back up the existing Windows proxy settings.");
                    SaveBackupToDisk(proxyServer, current);
                    ApplyPersistedBackupToMemory(current);
                }
                catch { ReleaseSettingsLease(); throw; }
            }

            // 2. Set Registry values for broad Windows / browser compatibility
            using (var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true)
                ?? throw new InvalidOperationException("Windows proxy settings are unavailable."))
            {
                key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
                key.SetValue("ProxyServer", proxyServer, RegistryValueKind.String);
                key.SetValue("ProxyOverride", LocalProxyBypass, RegistryValueKind.String);
                key.DeleteValue("AutoConfigURL", false);
            }

            // 3. Set WinINet per-connection options for LAN and all active RAS connections
            foreach (var conn in _backup.ProxiedConnections.Keys)
            {
                try { SetPerConnectionProxy(conn, new(proxyServer, LocalProxyBypass, null), PROXY_TYPE_DIRECT | PROXY_TYPE_PROXY); }
                catch (Win32Exception ex) when (conn.Length != 0)
                { DebugLog.Write($"Windows rejected the proxy for a saved dial-up/VPN connection (Win32 {ex.NativeErrorCode})."); }
            }

            // 4. Broadcast settings changed notifications
            AnnounceSettingsChanged();

            IsProxyApplied = true;
            ActiveProxyServer = proxyServer;
        }
    }

    /// <summary>
    /// Clears the active proxy and restores the saved user settings.
    /// </summary>
    public void ClearProxy()
    {
        ClearAndRestoreProxy();
    }

    /// <summary>
    /// Clears the active proxy and restores the saved user settings.
    /// </summary>
    public void ClearAndRestoreProxy()
    {
        lock (_lock)
        {
            if (!_backup.HasCaptured) return;

            Exception? restoreError = null;
            foreach (var (connection, flags) in _backup.ProxiedConnections)
            {
                try
                {
                    if (_backup.ConnectionDetails.TryGetValue(connection, out var details))
                        SetPerConnectionProxy(connection, details, flags);
                    else if (connection.Length == 0)
                        SetPerConnectionProxy(connection, new(_backup.ProxyServer, _backup.ProxyOverride, _backup.AutoConfigUrl),
                            PROXY_TYPE_DIRECT | flags | (_backup.ProxyEnable == 1 ? PROXY_TYPE_PROXY : 0));
                    else if (!SetPerConnectionFlags(connection, PROXY_TYPE_DIRECT | flags))
                        throw new InvalidOperationException("Windows could not restore a saved dial-up/VPN connection.");
                }
                catch (Exception ex) { restoreError ??= ex; }
            }

            // 1. Restore Windows Registry values
            try
            {
                using var restoreKey = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, true)
                    ?? throw new InvalidOperationException("Windows proxy settings are unavailable.");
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
            catch (Exception ex) { restoreError ??= ex; }

            // 3. Broadcast WinINet settings change notifications
            AnnounceSettingsChanged();

            IsProxyApplied = false;
            ActiveProxyServer = null;
            if (restoreError != null) throw restoreError;

            File.Delete(_backupFilePath);
            _backup.HasCaptured = false;
            _backup.ProxiedConnections.Clear();
            _backup.ConnectionDetails.Clear();
            ReleaseSettingsLease();
        }
    }

    /// <summary>
    /// Restores the saved Windows proxy settings from an interrupted VPN Scanner session.
    /// </summary>
    public bool RecoverStaleProxyIfNeeded()
    {
        lock (_lock)
        {
            if (!File.Exists(_backupFilePath) || _settingsLease != null) return false;
            try { AcquireSettingsLease(); }
            catch (InvalidOperationException) { return false; }

            try
            {
                var persisted = ReadPersistedState();
                if (persisted?.Backup.HasCaptured != true || IsOwnerProcessAlive(persisted.OwnerPid)) return false;
                ApplyPersistedBackupToMemory(persisted.Backup);
                ClearAndRestoreProxy();
                DebugLog.Write("Restored the Windows proxy settings from an interrupted VPN Scanner session.");
                return true;
            }
            finally { if (!_backup.HasCaptured) ReleaseSettingsLease(); }
        }
    }

    private void AcquireSettingsLease()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_backupFilePath))!);
        try { _settingsLease = new FileStream(_backupFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new InvalidOperationException("Another VPN Scanner instance is using the Windows proxy, or the backup is unavailable.", ex); }
    }

    private void ReleaseSettingsLease()
    {
        _settingsLease?.Dispose();
        _settingsLease = null;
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

    private static uint? QueryConnectionFlags(string connection)
    {
        foreach (int which in new[] { INTERNET_PER_CONN_FLAGS_UI, INTERNET_PER_CONN_FLAGS })
        {
            if (TryQueryConnectionOption(connection, which, out var value))
                return value.dwValue;
        }
        return null;
    }

    private static bool TryQueryConnectionString(string connection, int option, out string? result)
    {
        var success = TryQueryConnectionOption(connection, option, out var value);
        try { result = Marshal.PtrToStringUni(value.pszValue); }
        finally { if (value.pszValue != IntPtr.Zero) GlobalFree(value.pszValue); }
        return success;
    }

    private static bool TryQueryConnectionOption(string connection, int option, out OptionValue value)
    {
            value = default;
            int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTIONW>();
            IntPtr pOpt = Marshal.AllocHGlobal(optSize);
            IntPtr pConn = string.IsNullOrEmpty(connection) ? IntPtr.Zero : Marshal.StringToHGlobalUni(connection);

            try
            {
                var opt = new INTERNET_PER_CONN_OPTIONW { dwOption = option };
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
                    var success = InternetQueryOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, pList, ref listSize);
                    value = Marshal.PtrToStructure<INTERNET_PER_CONN_OPTIONW>(pOpt).Value;
                    return success;
                }
                finally
                {
                    Marshal.FreeHGlobal(pList);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pOpt);
                if (pConn != IntPtr.Zero)
                    Marshal.FreeHGlobal(pConn);
            }
    }

    private static void SetPerConnectionProxy(string connection, ConnectionProxyDetails settings, uint flags)
    {
        int optSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTIONW>();
        IntPtr pOptions = Marshal.AllocHGlobal(optSize * 4);
        IntPtr pConn = string.IsNullOrEmpty(connection) ? IntPtr.Zero : Marshal.StringToHGlobalUni(connection);
        IntPtr pServer = Marshal.StringToHGlobalUni(settings.Server ?? string.Empty);
        IntPtr pBypass = Marshal.StringToHGlobalUni(settings.Bypass ?? string.Empty);
        IntPtr pAutoConfig = Marshal.StringToHGlobalUni(settings.AutoConfigUrl ?? string.Empty);

        try
        {
            var opt1 = new INTERNET_PER_CONN_OPTIONW
            {
                dwOption = INTERNET_PER_CONN_FLAGS,
                Value = new OptionValue { dwValue = flags }
            };

            var opt2 = new INTERNET_PER_CONN_OPTIONW
            {
                dwOption = INTERNET_PER_CONN_PROXY_SERVER,
                Value = new OptionValue { pszValue = pServer }
            };

            Marshal.StructureToPtr(opt1, pOptions, false);
            Marshal.StructureToPtr(opt2, IntPtr.Add(pOptions, optSize), false);
            Marshal.StructureToPtr(new INTERNET_PER_CONN_OPTIONW
            {
                dwOption = INTERNET_PER_CONN_PROXY_BYPASS,
                Value = new OptionValue { pszValue = pBypass }
            }, IntPtr.Add(pOptions, optSize * 2), false);
            Marshal.StructureToPtr(new INTERNET_PER_CONN_OPTIONW
            {
                dwOption = INTERNET_PER_CONN_AUTOCONFIG_URL,
                Value = new OptionValue { pszValue = pAutoConfig }
            }, IntPtr.Add(pOptions, optSize * 3), false);

            var list = new INTERNET_PER_CONN_OPTION_LISTW
            {
                dwSize = Marshal.SizeOf<INTERNET_PER_CONN_OPTION_LISTW>(),
                pszConnection = pConn,
                dwOptionCount = 4,
                dwOptionError = 0,
                pOptions = pOptions
            };

            int listSize = list.dwSize;
            IntPtr pList = Marshal.AllocHGlobal(listSize);

            try
            {
                Marshal.StructureToPtr(list, pList, false);
                if (!InternetSetOptionW(IntPtr.Zero, INTERNET_OPTION_PER_CONNECTION_OPTION, pList, listSize))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows rejected the requested proxy settings.");
            }
            finally
            {
                Marshal.FreeHGlobal(pList);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pOptions);
            Marshal.FreeHGlobal(pServer);
            Marshal.FreeHGlobal(pBypass);
            Marshal.FreeHGlobal(pAutoConfig);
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
                Value = new OptionValue { dwValue = flags }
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

    private void SaveBackupToDisk(string appliedProxyServer, ProxySettingsBackup backup)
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
                Backup = backup
            };

            var json = JsonSerializer.Serialize(state);
            var tmpPath = _backupFilePath + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _backupFilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            throw new IOException("Could not save the Windows proxy backup. No proxy settings were changed.", ex);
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
        _backup.ConnectionDetails.Clear();
        foreach (var kvp in source.ConnectionDetails)
            _backup.ConnectionDetails[kvp.Key] = kvp.Value;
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
