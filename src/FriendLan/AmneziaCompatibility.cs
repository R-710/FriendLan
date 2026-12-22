using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace FriendLan;

public sealed class AmneziaCompatibility : IAsyncDisposable
{
    private readonly ScopedLanPermit _permit;
    private readonly string _localIp;
    private readonly int _interfaceIndex;
    private readonly CancellationTokenSource _stop = new();
    private Task? _monitor;
    public event Action<string>? Status;
    public int RemovedRoutes { get; private set; }
    public static bool IsVpnActive => NetworkInterface.GetAllNetworkInterfaces()
        .Any(n => n.Name == "AmneziaVPN" && n.OperationalStatus == OperationalStatus.Up);

    private AmneziaCompatibility(string localIp, int interfaceIndex)
    { _localIp = localIp; _interfaceIndex = interfaceIndex; _permit = new ScopedLanPermit(localIp); }

    public static async Task<AmneziaCompatibility?> CreateAsync(string localIp)
    {
        if (!IsVpnActive) return null;
        var adapter = NetworkInterface.GetAllNetworkInterfaces().Single(n => n.Name == WintunAdapter.AdapterName);
        var result = new AmneziaCompatibility(localIp, adapter.GetIPProperties().GetIPv4Properties().Index);
        try
        {
            await result.RepairRoutesAsync(CancellationToken.None);
            result._monitor = result.MonitorAsync();
            return result;
        }
        catch { await result.DisposeAsync(); throw; }
    }

    private async Task MonitorAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                if (!IsVpnActive) continue;
                // The legacy GetBestInterface API is used only for a remote peer, not a local /32.
                string firstPeer = _localIp[..(_localIp.LastIndexOf('.') + 1)] + (_localIp.EndsWith(".1") ? "2" : "1");
                if (!UsesOwnInterface(firstPeer))
                {
                    try
                    {
                        int before = RemovedRoutes;
                        await RepairRoutesAsync(_stop.Token);
                        if (RemovedRoutes > before) Status?.Invoke("Восстановлены маршруты игровой подсети после изменения VPN.");
                    }
                    catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
                    catch (Exception ex) { Status?.Invoke("Ошибка совместимости с AmneziaVPN: " + ex.Message); }
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private bool UsesOwnInterface(string address) =>
        Native.GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse(address).GetAddressBytes()), out uint index) == 0 && index == _interfaceIndex;

    private async Task RepairRoutesAsync(CancellationToken cancellationToken)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "network", "Repair-OverlayRoutes.ps1");
        if (!File.Exists(script)) throw new FileNotFoundException("Отсутствует скрипт настройки маршрутов.", script);
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-LocalIp", _localIp }) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Не удалось запустить настройку маршрутов.");
        var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch (InvalidOperationException) { }
            if (cancellationToken.IsCancellationRequested) throw;
            throw new IOException("Истекло время настройки маршрутов FriendLan.");
        }
        string text = await output, errors = await error;
        if (process.ExitCode != 0) throw new IOException("Не удалось исправить конфликт маршрутов: " + errors.Trim());
        if (!int.TryParse(text.Trim(), out int removed) || removed is < 0 or > 64)
            throw new IOException("Неожиданный ответ проверки маршрутов.");
        RemovedRoutes += removed;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { if (_monitor != null) await _monitor; }
        finally { _permit.Dispose(); }
    }
    private static class Native
    {
        [DllImport("iphlpapi.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint GetBestInterface(uint destination, out uint interfaceIndex);
    }
}
