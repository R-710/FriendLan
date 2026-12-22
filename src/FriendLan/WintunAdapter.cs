using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FriendLan;

public sealed class WintunAdapter : IAsyncDisposable
{
    public const string AdapterName = "FriendLan";
    private IntPtr _adapter, _session;
    private readonly object _sendLock = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _reader;
    private AmneziaCompatibility? _compatibility;
    public bool CompatibilityActive => _compatibility != null;
    private readonly List<string> _rules = [];
    public event Action<byte[]>? Packet;
    public event Action<string>? Error;

    public static async Task<WintunAdapter> CreateAsync(string address, string prefix, bool amneziaCompatibility = false)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("Требуется Windows x64.");
        if (NetworkInterface.GetAllNetworkInterfaces().Any(n => n.Name == AdapterName))
            throw new InvalidOperationException("Адаптер FriendLan уже существует. Закройте другую копию приложения.");
        var adapter = new WintunAdapter();
        try
        {
            adapter._adapter = Native.WintunCreateAdapter(AdapterName, "FriendLan", IntPtr.Zero);
            if (adapter._adapter == IntPtr.Zero) throw NativeError("Не удалось создать адаптер (запустите от администратора)");
            adapter._session = Native.WintunStartSession(adapter._adapter, 0x400000);
            if (adapter._session == IntPtr.Zero) throw NativeError("Не удалось открыть сессию Wintun");
            await RunAsync("netsh.exe", "interface", "ipv4", "set", "address", "name=" + AdapterName,
                "source=static", "address=" + address, "mask=255.255.255.0", "gateway=none", "store=active");
            await RunAsync("netsh.exe", "interface", "ipv4", "set", "subinterface", AdapterName, "mtu=" + Ipv4Packet.Mtu, "store=active");
            // Only the encrypted transport and diagnostic ping are allowed automatically.
            // Games retain their own Windows Firewall rules.
            await adapter.AddRule("Transport", "protocol=UDP", "program=" + Environment.ProcessPath!);
            await adapter.AddRule("Ping", "protocol=icmpv4:8,any", "localip=" + address, "remoteip=" + prefix + ".0/24");
            if (amneziaCompatibility)
            {
                adapter._compatibility = await AmneziaCompatibility.CreateAsync(address);
                if (adapter._compatibility != null) adapter._compatibility.Status += text => adapter.Error?.Invoke(text);
            }
            adapter._reader = Task.Factory.StartNew(adapter.ReadLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            return adapter;
        }
        catch { await adapter.DisposeAsync(); throw; }
    }

    private async Task AddRule(string kind, params string[] extra)
    {
        string name = "FriendLan-" + kind + "-" + Guid.NewGuid().ToString("N");
        _rules.Add(name); // Includes the rule in rollback even when netsh times out.
        await RunAsync("netsh.exe", new[] { "advfirewall", "firewall", "add", "rule", "name=" + name,
            "dir=in", "action=allow", "enable=yes", "profile=any" }.Concat(extra).ToArray());
    }

    private void ReadLoop()
    {
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset);
        ready.SafeWaitHandle = new SafeWaitHandle(Native.WintunGetReadWaitEvent(_session), false);
        WaitHandle[] waits = [ready, _stop.Token.WaitHandle];
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var ptr = Native.WintunReceivePacket(_session, out uint size);
                if (ptr == IntPtr.Zero)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error != 259) throw new Win32Exception(error, "Ошибка чтения Wintun");
                    if (WaitHandle.WaitAny(waits) == 1) break;
                    continue;
                }
                byte[]? packet = null;
                try
                {
                    if (size is >= 20 and <= Ipv4Packet.Mtu)
                    {
                        packet = new byte[size];
                        Marshal.Copy(ptr, packet, 0, (int)size);
                    }
                }
                finally { Native.WintunReleaseReceivePacket(_session, ptr); }
                if (packet != null) Packet?.Invoke(packet);
            }
        }
        catch (Exception ex) { if (!_stop.IsCancellationRequested) Error?.Invoke(ex.Message); }
    }

    public bool Write(byte[] packet)
    {
        lock (_sendLock)
        {
            if (_stop.IsCancellationRequested || _session == IntPtr.Zero) return false;
            var ptr = Native.WintunAllocateSendPacket(_session, (uint)packet.Length);
            if (ptr == IntPtr.Zero) return false;
            Marshal.Copy(packet, 0, ptr, packet.Length);
            Native.WintunSendPacket(_session, ptr);
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_reader != null) await _reader;
        if (_compatibility != null) { await _compatibility.DisposeAsync(); _compatibility = null; }
        lock (_sendLock)
        {
            if (_session != IntPtr.Zero) { Native.WintunEndSession(_session); _session = IntPtr.Zero; }
            if (_adapter != IntPtr.Zero) { Native.WintunCloseAdapter(_adapter); _adapter = IntPtr.Zero; }
        }
        foreach (var name in _rules)
        {
            try { await RunAsync("netsh.exe", "advfirewall", "firewall", "delete", "rule", "name=" + name); }
            catch (Exception ex) { Error?.Invoke("Не удалось удалить правило " + name + ": " + ex.Message); }
        }
        _rules.Clear();
    }

    private static Win32Exception NativeError(string message) => new(Marshal.GetLastWin32Error(), message);
    private static async Task RunAsync(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), executable))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in arguments) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить " + executable);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(true); throw new IOException("Истекло время настройки сети."); }
        var text = (await stdout) + (await stderr);
        if (process.ExitCode != 0) throw new IOException("Ошибка настройки сети: " + text.Trim());
    }

    private static class Native
    {
        private const string Dll = "wintun.dll";
        [DllImport(Dll, CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)]
        public static extern IntPtr WintunCreateAdapter(string name, string type, IntPtr guid);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern void WintunCloseAdapter(IntPtr adapter);
        [DllImport(Dll, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern void WintunEndSession(IntPtr session);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern IntPtr WintunGetReadWaitEvent(IntPtr session);
        [DllImport(Dll, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern IntPtr WintunReceivePacket(IntPtr session, out uint size);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);
        [DllImport(Dll, SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint size);
        [DllImport(Dll), DefaultDllImportSearchPaths(DllImportSearchPath.ApplicationDirectory)] public static extern void WintunSendPacket(IntPtr session, IntPtr packet);
    }
}
