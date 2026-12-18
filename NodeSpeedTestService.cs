using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;

namespace ClashSpeedTest;

/// <summary>
/// 节点测速核心：切换节点 → 测延迟 → 通过本地代理真实下载测速。
/// 每个节点使用新的代理隧道，预热流量也计入下载上限。
/// </summary>
public sealed class NodeSpeedTestService : IDisposable
{
    private const string ChromeUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
        "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

    private readonly MihomoClient _mihomo;
    private readonly string _group;
    private readonly HttpClient _downloader;

    public void Dispose() => _downloader.Dispose();

    public NodeSpeedTestService(MihomoClient mihomo, string group, string proxyUrl)
    {
        _mihomo = mihomo;
        _group = group;
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy(proxyUrl),
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            // 选择组变更不会迁移已经建立的 HTTPS 隧道。
            PooledConnectionLifetime = TimeSpan.Zero,
            MaxResponseDrainSize = 0,
        };
        _downloader = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,   // 分别限制响应头和正文的等待时间
        };
        _downloader.DefaultRequestHeaders.UserAgent.ParseAdd(ChromeUa);
    }

    /// <summary>完整测试一个节点（切换 + 测延迟 + 下载测速）。</summary>
    public async Task<NodeResult> TestAsync(ProxyInfo node, TestOptions opts, CancellationToken ct)
    {
        var r = new NodeResult { Name = node.Name, Type = node.Type };
        try
        {
            await _mihomo.SelectProxyAsync(_group, node.Name, ct);
            await Task.Delay(400, ct);                    // 等切换生效

            var delay = await _mihomo.MeasureDelayAsync(node.Name, opts.DelayUrl, ct: ct);
            r.DelayMs = delay;
            r.DelayText = delay > 0 ? $"{delay} ms" : "error";

            if (opts.DelayOnly)
            {
                r.Ok = delay > 0;
                r.SpeedText = "-";
                r.StatusText = r.Ok ? "完成" : "error";
                r.ErrorOnly = !r.Ok;
                r.RetestVisibility = r.ErrorOnly ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                return r;
            }

            await RunDownloadPhaseAsync(r, opts, ct);
        }
        catch (OperationCanceledException)
        {
            r.StatusText = ct.IsCancellationRequested ? "已停止" : "操作超时";
        }
        catch (Exception ex)
        {
            r.Ok = false;
            r.StatusText = $"失败 {ex.Message}";
        }
        return r;
    }

    /// <summary>仅下载测速（延迟已由阶段1提供，不再重复测）。</summary>
    public async Task<NodeResult> TestDownloadOnlyAsync(ProxyInfo node, int knownDelay,
        TestOptions opts, CancellationToken ct)
    {
        var r = new NodeResult { Name = node.Name, Type = node.Type };
        r.DelayMs = knownDelay;
        r.DelayText = knownDelay > 0 ? $"{knownDelay} ms" : "error";
        try
        {
            await _mihomo.SelectProxyAsync(_group, node.Name, ct);
            await Task.Delay(400, ct);
            await RunDownloadPhaseAsync(r, opts, ct);
        }
        catch (OperationCanceledException)
        {
            r.StatusText = ct.IsCancellationRequested ? "已停止" : "操作超时";
        }
        catch (Exception ex)
        {
            r.Ok = false;
            r.StatusText = $"失败 {ex.Message}";
        }
        return r;
    }

    private const string BackupUrl = "https://proof.ovh.net/files/100Mb.dat";
    private const int MinSample = 64 * 1024;

    private async Task RunDownloadPhaseAsync(NodeResult r, TestOptions opts, CancellationToken ct)
    {
        var budget = (long)(opts.MaxMb * 1024 * 1024);
        var (speed, bytes, error) = await DownloadSpeedAsync(opts.Url, opts.Seconds, budget, ct);
        if (speed == 0 && opts.AllowFallback && budget - bytes >= MinSample &&
            opts.Url is TestOptions.DefaultUrl or TestOptions.CacheFlyUrl)
        {
            ct.ThrowIfCancellationRequested();
            r.UsedFallback = true;
            var retry = await DownloadSpeedAsync(BackupUrl, opts.Seconds, budget - bytes, ct);
            speed = retry.Speed;
            if (speed == 0) error = $"{error}，OVH 备用源{retry.Error}";
        }

        r.Mbs = speed;
        r.Ok = speed > 0;
        r.SpeedText = r.Ok ? $"{speed:F2} MB/s  ({speed * 8:F0} Mbps)" : "-";
        r.StatusText = r.Ok ? (r.UsedFallback ? "完成 · 备用源" : "完成") : $"失败 {error}";
        r.ErrorOnly = !r.Ok;
        r.RetestVisibility = r.Ok ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
    }

    private async Task<(double Speed, long Bytes, string Error)> DownloadSpeedAsync(
        string url, int maxSeconds, long maxBytes, CancellationToken ct)
    {
        long total = 0;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            using var resp = await _downloader.GetAsync(url,
                HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!resp.IsSuccessStatusCode)
                return (0, 0, $"HTTP {(int)resp.StatusCode}");

            var headers = resp.Content.Headers;
            if (headers.ContentType?.MediaType?.ToLowerInvariant() is
                "text/html" or "application/xhtml+xml" or "application/json")
                return (0, 0, "返回网页或接口数据");
            if (headers.ContentLength is long length && length < MinSample)
                return (0, 0, $"响应过小（{length} B）");

            await using var stream = await resp.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[128 * 1024];
            var warmLimit = Math.Min(1024 * 1024, Math.Min(headers.ContentLength ?? maxBytes, maxBytes) / 4);
            long warmBytes = 0;
            var warmTime = TimeSpan.Zero;
            var clock = Stopwatch.StartNew();
            deadline.CancelAfter(TimeSpan.FromSeconds(maxSeconds));
            try
            {
                while (total < maxBytes && clock.Elapsed.TotalSeconds < maxSeconds)
                {
                    var count = (int)Math.Min(buffer.Length, maxBytes - total);
                    int n = await stream.ReadAsync(buffer.AsMemory(0, count), deadline.Token);
                    if (n == 0) break;
                    total += n;
                    if (warmBytes == 0 && (total >= warmLimit || clock.Elapsed.TotalSeconds >= maxSeconds / 3.0))
                    {
                        warmBytes = total;
                        warmTime = clock.Elapsed;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                // 到达测速时限时保留已经下载的样本，用户点击停止则交给上层处理。
            }

            ct.ThrowIfCancellationRequested();
            var elapsed = clock.Elapsed;
            if (total < MinSample)
                return (0, total, $"有效数据不足（{total} B）");

            // 短文件或慢连接可能在预热阶段结束，使用完整样本避免除零和误报。
            if (total - warmBytes >= MinSample && elapsed > warmTime)
                return ((total - warmBytes) / (elapsed - warmTime).TotalSeconds / 1e6, total, "");
            return (total / Math.Max(elapsed.TotalSeconds, 1e-6) / 1e6, total, "");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (0, total, "响应超时");
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException ex)
        {
            return (0, total, $"请求失败（{ex.HttpRequestError}）");
        }
        catch (IOException)
        {
            return (0, total, "下载中断");
        }
    }
}
