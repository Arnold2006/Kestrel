using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Kestrel.Core.Net;

public enum TorState
{
    Disconnected,
    Connecting,
    Connected,
    Failed,
}

/// <summary>
/// Runs the bundled tor.exe as a hidden child process and reports when Tor is ready.
/// The app uses the local SOCKS port of this process for all server traffic.
/// </summary>
public sealed class TorRunner : IDisposable
{
    private readonly string _torExe;
    private readonly string _dataDir;
    private Process? _process;
    private bool _stopping;
    private bool _disposed;

    public int SocksPort { get; private set; }
    public TorState State { get; private set; } = TorState.Disconnected;
    public string SocksUrl => $"socks5://127.0.0.1:{SocksPort}";

    public event Action<TorState>? StateChanged;
    public event Action<int>? Progress;

    public TorRunner(string torExe, string dataDir)
    {
        _torExe = torExe ?? throw new ArgumentNullException(nameof(torExe));
        _dataDir = dataDir ?? throw new ArgumentNullException(nameof(dataDir));
    }

    /// <summary>Read the bootstrap percent from a Tor log line. Returns -1 if the line has none.</summary>
    public static int ParseBootstrapPercent(string? line)
    {
        if (string.IsNullOrEmpty(line)) return -1;
        var m = Regex.Match(line, @"Bootstrapped\s+(\d+)%");
        if (!m.Success) return -1;
        return int.TryParse(m.Groups[1].Value, out var p) ? p : -1;
    }

    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TorRunner));
        if (_process is not null) return;

        Directory.CreateDirectory(_dataDir);
        SocksPort = PickFreePort();
        _stopping = false;
        SetState(TorState.Connecting);

        var torDir = Path.GetDirectoryName(_torExe) ?? "";
        var args = $"--SocksPort 127.0.0.1:{SocksPort} --DataDirectory \"{_dataDir}\" --Log \"notice stdout\" --AvoidDiskWrites 1";
        var geoip = Path.Combine(torDir, "geoip");
        var geoip6 = Path.Combine(torDir, "geoip6");
        if (File.Exists(geoip)) args += $" --GeoIPFile \"{geoip}\"";
        if (File.Exists(geoip6)) args += $" --GeoIPv6File \"{geoip6}\"";

        var psi = new ProcessStartInfo(_torExe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        try
        {
            var p = Process.Start(psi);
            if (p is null)
            {
                SetState(TorState.Failed);
                return;
            }
            _process = p;
            p.EnableRaisingEvents = true;
            p.OutputDataReceived += (_, e) => OnLine(e.Data);
            p.ErrorDataReceived += (_, e) => OnLine(e.Data);
            p.Exited += (_, _) =>
            {
                if (_stopping || _disposed) return;
                SetState(TorState.Failed);
            };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
        }
        catch
        {
            _process = null;
            SetState(TorState.Failed);
        }
    }

    private void OnLine(string? line)
    {
        if (string.IsNullOrEmpty(line) || _disposed) return;
        var percent = ParseBootstrapPercent(line);
        if (percent < 0) return;
        if (percent >= 100)
        {
            if (State != TorState.Connected) SetState(TorState.Connected);
        }
        else
        {
            Progress?.Invoke(percent);
        }
    }

    private void SetState(TorState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    public void Stop()
    {
        _stopping = true;
        var p = _process;
        _process = null;
        if (p is not null)
        {
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
            }
            catch { /* process may be gone already */ }
            try { p.Dispose(); } catch { }
        }
        if (State != TorState.Disconnected && !_disposed)
        {
            State = TorState.Disconnected;
            StateChanged?.Invoke(TorState.Disconnected);
        }
    }

    private static int PickFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        GC.SuppressFinalize(this);
    }
}
