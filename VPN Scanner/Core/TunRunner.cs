using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VpnScanner.Core;

public sealed class TunRunner : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _configPath;
    private readonly StringBuilder _errors = new();
    private SafeFileHandle? _job;
    public event Action? Exited;
    public bool IsRunning => !_process.HasExited;

    private TunRunner(Process process, string configPath)
    {
        _process = process;
        _configPath = configPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimitInformation info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    private void AttachLifetimeJob()
    {
        _job = CreateJobObject(IntPtr.Zero, null);
        var limits = new ExtendedLimitInformation { BasicLimitInformation = new BasicLimitInformation { LimitFlags = 0x2000 } };
        if (_job.IsInvalid || !SetInformationJobObject(_job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()) ||
            !AssignProcessToJobObject(_job, _process.Handle))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Cannot protect the TUN process lifecycle.");
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern bool DnsFlushResolverCache();

    private static void TryFlushDnsCache()
    {
        try { _ = DnsFlushResolverCache(); }
        catch { }
    }

    public static string BuildConfig(int socksPort, IPAddress serverAddress, string interfaceName)
    {
        var excludeAddresses = new List<string>
        {
            "127.0.0.0/8",
            "10.0.0.0/8",
            "192.168.0.0/16",
            "169.254.0.0/16"
        };
        if (serverAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            excludeAddresses.Insert(0, $"{serverAddress}/32");
        }

        return JsonSerializer.Serialize(new
        {
            log = new { level = "warn", timestamp = true },
            dns = new
            {
                servers = new[]
                {
                    new { type = "https", tag = "dns-remote", server = "1.1.1.1", detour = "proxy" }
                },
                final = "dns-remote",
                strategy = "ipv4_only"
            },
            inbounds = new[] { new
            {
                type = "tun", tag = "tun-in", interface_name = interfaceName,
                address = new[] { "172.19.0.1/30" },
                mtu = 1400, auto_route = true, strict_route = true, stack = "gvisor",
                route_exclude_address = excludeAddresses
            } },
            outbounds = new[] { new
            {
                type = "socks", tag = "proxy", server = "127.0.0.1", server_port = socksPort,
                version = "5"
            } },
            route = new
            {
                auto_detect_interface = true,
                rules = new object[]
                {
                    new { action = "sniff" },
                    new { port = 53, action = "hijack-dns" },
                    new { protocol = "quic", action = "reject" },
                    new { network = "udp", port = 443, action = "reject" }
                },
                final = "proxy"
            }
        });
    }

    public static async Task<TunRunner> StartAsync(int socksPort, IPAddress serverAddress, CancellationToken token)
    {
        var coreDirectory = Path.Combine(AppContext.BaseDirectory, "Core");
        var executable = Path.Combine(coreDirectory, "sing-box.exe");
        if (!File.Exists(executable) || !File.Exists(Path.Combine(coreDirectory, "wintun.dll")))
            throw new FileNotFoundException("TUN components are missing. Reinstall VPN Scanner.");

        var interfaceName = $"VpnScanner-{Guid.NewGuid():N}"[..19];
        var directory = Path.Combine(Path.GetTempPath(), "VpnScanner");
        Directory.CreateDirectory(directory);
        var configPath = Path.Combine(directory, $"tun-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configPath, BuildConfig(socksPort, serverAddress, interfaceName), token).ConfigureAwait(false);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = coreDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("run");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(configPath);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var runner = new TunRunner(process, configPath);
        process.Exited += (_, _) => runner.Exited?.Invoke();
        process.ErrorDataReceived += (_, args) => runner.RecordError(args.Data);
        process.OutputDataReceived += (_, args) => runner.RecordError(args.Data);
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start the TUN engine.");
            runner.AttachLifetimeJob();
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                if (process.HasExited) throw new InvalidOperationException($"TUN engine exited: {runner.GetErrors()}");
                if (NetworkInterface.GetAllNetworkInterfaces().Any(item => item.Name.Equals(interfaceName, StringComparison.OrdinalIgnoreCase)))
                {
                    await Task.Delay(1500, timeout.Token).ConfigureAwait(false);
                    if (process.HasExited) throw new InvalidOperationException($"TUN engine exited: {runner.GetErrors()}");
                    TryFlushDnsCache();
                    return runner;
                }
                await Task.Delay(250, timeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            await runner.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private void RecordError(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        DebugLog.Write($"sing-box: {line}");
        lock (_errors)
        {
            _errors.AppendLine(line);
            if (_errors.Length > 8000) _errors.Remove(0, _errors.Length - 4000);
        }
    }

    public string GetErrors()
    {
        lock (_errors) return _errors.ToString().Trim();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException) { }
        finally
        {
            _process.Dispose();
            _job?.Dispose();
            TryFlushDnsCache();
            try { File.Delete(_configPath); } catch (IOException) { }
        }
    }
}
