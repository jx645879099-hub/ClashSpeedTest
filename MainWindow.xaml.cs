using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace ClashSpeedTest;

public partial class MainWindow : Window
{
    private static readonly HashSet<string> GroupTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Selector", "URLTest", "Fallback", "LoadBalance", "Direct", "Reject",
        "RejectDrop", "Compatible", "Pass", "PassRule"
    };

    private MihomoClient? _mihomo;
    private NodeSpeedTestService? _service;
    private string _group = "";
    private int _batchSize;
    private HashSet<NodeResult> _pending = new();
    private CancellationTokenSource? _cts;
    private readonly ObservableCollection<NodeResult> _results = new();

    public MainWindow()
    {
        InitializeComponent();
        LstNodes.ItemsSource = _results;
        Loaded += OnRescan;
    }

    // 启动和重新检测都重新发现控制接口，避免沿用已经失效的连接。
    private async void OnRescan(object sender, RoutedEventArgs e)
    {
        if (!BtnRescan.IsEnabled) return;
        SetBusy(true);
        BtnExport.IsEnabled = false;
        TxtMeta.Text = TxtFooter.Text = "正在连接 Clash 内核…";
        TxtFooter.ToolTip = null;
        SetBadge("连接中", "#656D76");
        TxtProgress.Text = "正在检测…";
        Progress.Value = 0;
        TxtDone.Text = "0 / 0";
        TxtOkRate.Text = "—";
        RecoBox.Visibility = Visibility.Collapsed;
        TxtBestName.Text = TxtBestMeta.Text = "";

        ResetConnection();
        try
        {
            var (client, state) = await MihomoConnection.ConnectAsync();
            _mihomo = client;
            ApplyState(client, state);
            TxtProgress.Text = "就绪 · 等待开始";
            SetBadge("就绪", "#656D76");
        }
        catch (Exception ex)
        {
            ResetConnection();
            _results.Clear();
            RebindGrid();
            TxtAirline.Text = TxtGroup.Text = TxtPort.Text = "—";
            TxtAirline.ToolTip = TxtGroup.ToolTip = null;
            TxtMeta.Text = "无法连接 Clash 内核";
            TxtProgress.Text = "未连接";
            TxtFooter.Text = "请检查 Clash 控制接口后点击“重新检测”";
            TxtFooter.ToolTip = ex.Message;
            SetBadge("连接失败", "#CF222E");
            MessageBox.Show(this, ex.Message + "\n\n" + TxtFooter.Text,
                "连接失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            BtnExport.IsEnabled = _results.Count > 0;
            SetBusy(false);
        }
    }

    private void ResetConnection()
    {
        _pending.Clear();
        _service?.Dispose();
        _service = null;
        _mihomo?.Dispose();
        _mihomo = null;
        _group = "";
    }

    private void ApplyState(MihomoClient client, ClashState state)
    {
        _group = state.Group;
        _service = new NodeSpeedTestService(client, _group, state.ProxyUrl);

        // 机场 = Verge profiles.yaml 里的 remote 订阅
        var profiles = VergeProfiles.Load();
        string airlineName = string.IsNullOrEmpty(profiles.CurrentName) ? "未知" : profiles.CurrentName;
        string airlineSummary = profiles.Airlines.Count > 0
            ? $"{airlineName} · 共 {profiles.Airlines.Count} 个订阅"
            : profiles.FilePath == null ? $"{airlineName} · 未找到 Verge profiles.yaml" : airlineName;
        string airlineDetails = profiles.Airlines.Count > 0
            ? $"当前：{airlineName}\n全部订阅：{string.Join("、", profiles.Airlines)}"
            : airlineSummary;

        TxtAirline.Text = airlineSummary;
        TxtAirline.ToolTip = airlineDetails;
        TxtGroup.Text = airlineName;
        TxtGroup.ToolTip = airlineDetails;
        TxtPort.Text = state.MixedPort > 0 ? state.MixedPort.ToString() : "—";
        TxtMeta.Text = $"Clash 已连接 · 模式 {state.Mode}";

        // 只列出当前选择组中能直接切换的真实节点。
        var groupNodeNames = state.Proxies.TryGetValue(_group, out var selectedGroup)
            ? selectedGroup.All
            : new List<string>();
        var nodes = groupNodeNames
            .Distinct(StringComparer.Ordinal)
            .Select(name => state.Proxies.TryGetValue(name, out var proxy) ? proxy : null)
            .Where(p => p != null && !GroupTypes.Contains(p.Type) && !MihomoClient.IsMetaGroup(p.Name))
            .Select(p => p!)
            .ToList();
        ReplaceResults(nodes.Select((n, i) => MakeNode(
            n.Name, n.Type, i + 1, string.Equals(n.Name, selectedGroup?.Now, StringComparison.Ordinal))));
        RebindGrid();

        TxtFooter.Text = nodes.Count > 0
            ? $"检测到 {nodes.Count} 个节点 · 当前机场：{airlineName}"
            : "未检测到节点，请检查 Clash 订阅";
    }

    private void SetBusy(bool busy)
    {
        BtnRescan.IsEnabled = !busy;
        BtnStart.IsEnabled = !busy && _service != null;
        BtnUseBest.IsEnabled = !busy;
    }

    private static NodeResult MakeNode(string name, string type, int rank, bool isCurrent)
    {
        var r = new NodeResult
        {
            Name = name,
            Type = type,
            RankText = rank.ToString(),
            IsCurrent = isCurrent,
            UseButtonText = isCurrent ? "当前" : "使用",
            IsUseEnabled = !isCurrent
        };
        SetState(r, "等待", "#EAEEF2", "#656D76", "#D0D7DE");
        return r;
    }

    private static void SetState(NodeResult r, string text, string bg, string fg, string leftBar)
    {
        r.StatusText = text;
        r.StatusBg = new SolidColorBrush((Color)ColorConverter.ConvertFromString(bg));
        r.StatusFg = new SolidColorBrush((Color)ColorConverter.ConvertFromString(fg));
        r.LeftBar = new SolidColorBrush((Color)ColorConverter.ConvertFromString(leftBar));
        r.NotifyAll();
    }

    private TestOptions CurrentOptions()
    {
        return new TestOptions
        {
            Seconds = int.TryParse(TxtSeconds.Text, out var s) ? Math.Clamp(s, 3, 120) : 10,
            MaxMb = double.TryParse(TxtMaxMb.Text, out var m) ? Math.Clamp(m, 2, 500) : 30,
            Filter = TxtFilter.Text.Trim(),
            Url = string.IsNullOrWhiteSpace(TxtUrl.Text) ? TestOptions.DefaultUrl : TxtUrl.Text.Trim(),
            DelayOnly = ChkDelayOnly.IsChecked == true,
            AllowFallback = ChkFallback.IsChecked == true,
        };
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (!BtnStart.IsEnabled || _mihomo == null || _service == null) return;
        if (string.IsNullOrEmpty(_group))
        {
            MessageBox.Show("未检测到机场/选择组，请先点重新检测按钮。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var opts = CurrentOptions();
        var toTest = _results.Where(r =>
            string.IsNullOrEmpty(opts.Filter) ||
            r.Name.Contains(opts.Filter, StringComparison.OrdinalIgnoreCase)).ToList();
        if (toTest.Count == 0)
        {
            MessageBox.Show("没有可测节点（关键词过滤后为空）。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 重置状态
        foreach (var r in _results)
        {
            r.DelayText = "—"; r.SpeedText = "—"; r.Mbs = 0; r.Ok = false; r.DelayMs = 0;
            r.UsedFallback = false;
            r.ErrorOnly = false; r.RetestVisibility = Visibility.Collapsed;
            r.UseVisibility = Visibility.Collapsed;
            SetState(r, "等待", "#EAEEF2", "#656D76", "#D0D7DE");
        }
        RebindGrid();
        RecoBox.Visibility = Visibility.Collapsed;
        _batchSize = toTest.Count;
        _pending = toTest.ToHashSet();
        UpdateCounts("检测延迟");

        using var cts = new CancellationTokenSource();
        _cts = cts;
        var ct = cts.Token;
        SetBusy(true);
        BtnStop.IsEnabled = true;
        SetBadge("测速中…", "#0969DA");

        string? originalNode = null;
        NodeResult? current = null;
        try
        {
            // 阶段 1 不切换节点。延迟失败的节点也计入已处理数。
            var nodeNames = toTest.Select(r => r.Name).ToList();
            TxtFooter.Text = $"正在检测 {_batchSize} 个节点的延迟…";
            var delays = await _mihomo.GetGroupDelaysAsync(_group, opts.DelayUrl, 5000, ct);
            ct.ThrowIfCancellationRequested();
            if (delays.Count == 0)
                delays = await _mihomo.MeasureDelaysConcurrentAsync(nodeNames, opts.DelayUrl, 5000, ct);
            ct.ThrowIfCancellationRequested();

            foreach (var row in toTest)
            {
                var d = delays.TryGetValue(row.Name, out var v) ? v : 0;
                row.DelayMs = d;
                row.DelayText = d > 0 ? $"{d} ms" : "error";
                if (d <= 0)
                {
                    _pending.Remove(row);
                    row.ErrorOnly = true;
                    row.RetestVisibility = Visibility.Visible;
                    SetState(row, "error", "#FFEBE9", "#CF222E", "#CF222E");
                }
                else if (opts.DelayOnly)
                {
                    _pending.Remove(row);
                    row.Ok = true;
                    SetState(row, "完成", "#DAFBE1", "#1A7F37", "#1A7F37");
                }
            }
            var selected = toTest.ToHashSet();
            var alive = toTest.Where(r => !r.ErrorOnly)
                .OrderBy(r => r.DelayMs)
                .ThenBy(r => r.Name, StringComparer.CurrentCulture)
                .ToList();
            ReplaceResults(alive.Concat(toTest.Where(r => r.ErrorOnly)
                    .OrderBy(r => r.Name, StringComparer.CurrentCulture))
                .Concat(_results.Where(r => !selected.Contains(r))), updateRanks: true);
            RebindGrid();

            if (opts.DelayOnly)
            {
                UpdateCounts("延迟检测完成");
                SetBadge("已完成", "#1A7F37");
                TxtFooter.Text = $"延迟检测完成 · {alive.Count}/{_batchSize} 可用";
                return;
            }

            // 阶段 2 只对延迟正常的节点测速，确保第一次切换前已记住原节点。
            int skipped = _batchSize - alive.Count;
            UpdateCounts("下载测速");
            if (alive.Count > 0) originalNode = await CurrentNodeAsync(ct);
            foreach (var row in alive)
            {
                ct.ThrowIfCancellationRequested();
                current = row;
                var node = new ProxyInfo { Name = row.Name, Type = row.Type };
                SetState(row, "测速中", "#DDEBF6", "#0969DA", "#0969DA");
                LstNodes.ScrollIntoView(row);
                TxtCurrent.Text = TxtSideCurrent.Text = row.Name;
                TxtFooter.Text = $"正在下载测速：{row.Name}";
                var result = await Task.Run(() => _service.TestDownloadOnlyAsync(node, row.DelayMs, opts, ct), ct);
                ct.ThrowIfCancellationRequested();
                ApplyResult(row, result);
                current = null;
                UpdateCounts("下载测速");
            }

            var ok = toTest.Where(r => r.Ok && r.Mbs > 0)
                .OrderByDescending(r => r.Mbs).ToList();
            ReplaceResults(ok.Concat(_results.Where(r => !ok.Contains(r))), updateRanks: true);
            RebindGrid();
            if (ok.Count > 0)
            {
                var best = ok[0];
                TxtBestName.Text = best.Name;
                TxtBestMeta.Text = $"{best.Mbs:F2} MB/s  ({best.Mbs * 8:F0} Mbps)  ·  延迟 {best.DelayText}";
                RecoBox.Visibility = Visibility.Visible;
                SetBadge("已完成", "#1A7F37");
            }
            else SetBadge("无成功节点", "#CF222E");
            UpdateCounts("完成");
            var fallbackCount = ok.Count(r => r.UsedFallback);
            TxtFooter.Text = $"测速完成 · 延迟失败跳过 {skipped} 个 · 备用源成功 {fallbackCount} 个";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetBadge("已停止", "#9A6700");
            UpdateCounts("已停止");
            TxtFooter.Text = "已停止";
        }
        catch (Exception ex)
        {
            SetBadge("测速中断", "#CF222E");
            UpdateCounts("测速中断");
            TxtFooter.Text = $"测速中断：{ex.Message}";
        }
        finally
        {
            BtnStop.IsEnabled = false;
            _cts = null;
            TxtCurrent.Text = "";
            TxtSideCurrent.Text = "—";
            foreach (var row in _pending)
            {
                row.RetestVisibility = Visibility.Visible;
                var status = row == current ? (ct.IsCancellationRequested ? "已停止" : "中断") : "未完成";
                SetState(row, status, "#FFF8C5", "#9A6700", "#9A6700");
            }
            await RestoreNodeAsync(originalNode);
            SetBusy(false);
        }
    }

    private void ApplyResult(NodeResult row, NodeResult result)
    {
        _pending.Remove(row);
        row.DelayText = result.DelayText;
        row.SpeedText = result.SpeedText;
        row.Ok = result.Ok;
        row.UsedFallback = result.UsedFallback;
        row.Mbs = result.Mbs;
        row.DelayMs = result.DelayMs;
        row.ErrorOnly = !result.Ok;
        row.RetestVisibility = !result.Ok ? Visibility.Visible : Visibility.Collapsed;
        row.UseVisibility = result.Ok ? Visibility.Visible : Visibility.Collapsed;
        if (result.Ok)
            SetState(row, result.StatusText, "#DAFBE1", "#1A7F37", "#1A7F37");
        else
            SetState(row, result.StatusText, "#FFEBE9", "#CF222E", "#CF222E");
    }

    private async Task<string> CurrentNodeAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        ClashState state;
        try { state = await _mihomo!.GetStateAsync(timeout.Token); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("无法读取原节点，已取消切换，请重新检测。");
        }
        if (!state.Proxies.TryGetValue(_group, out var group) || string.IsNullOrEmpty(group.Now))
            throw new InvalidOperationException("未能确认原节点，已取消切换。");
        return group.Now;
    }

    private async Task RestoreNodeAsync(string? originalNode)
    {
        if (originalNode == null) return;
        var summary = TxtFooter.Text;
        TxtFooter.Text = summary + " · 正在恢复原节点…";
        try
        {
            // 即使测速被停止也要恢复并核对实际选择。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _mihomo!.SelectProxyAsync(_group, originalNode, timeout.Token);
            var restored = await CurrentNodeAsync(timeout.Token) == originalNode;
            TxtFooter.Text = summary + (restored ? " · 已恢复原节点" : " · 恢复原节点失败，请检查 Clash");
        }
        catch
        {
            TxtFooter.Text = summary + " · 无法确认已恢复原节点，请检查 Clash";
        }
    }

    /// <summary>手动重测失败或未完成的节点。</summary>
    private async void OnRetest(object sender, RoutedEventArgs e)
    {
        if (_mihomo == null || _service == null) return;
        if (sender is not Button btn || btn.Tag is not string name) return;
        if (!BtnStart.IsEnabled)
        {
            TxtFooter.Text = "请等待当前操作完成后再重测。";
            return;
        }
        if (string.IsNullOrEmpty(_group)) return;

        var row = _results.FirstOrDefault(r => r.Name == name);
        if (row == null) return;

        var opts = CurrentOptions();
        SetBusy(true);
        row.RetestVisibility = Visibility.Collapsed;
        SetState(row, "测速中", "#DDEBF6", "#0969DA", "#0969DA");
        TxtFooter.Text = $"正在重测：{name}";

        string? nodeBeforeRetest = null;
        using var cts = new CancellationTokenSource();
        _cts = cts;
        BtnStop.IsEnabled = true;
        try
        {
            nodeBeforeRetest = await CurrentNodeAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var node = new ProxyInfo { Name = name, Type = row.Type };
            var result = await Task.Run(() => _service.TestAsync(node, opts, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            ApplyResult(row, result);
            UpdateCounts("重测后");
            SetBadge(result.Ok ? "重测成功" : "重测失败", result.Ok ? "#1A7F37" : "#CF222E");
            TxtFooter.Text = result.Ok
                ? $"重测{result.StatusText}：{name} → {result.SpeedText}"
                : $"重测失败：{name} · {result.StatusText}";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            row.RetestVisibility = Visibility.Visible;
            SetState(row, "已停止", "#FFF8C5", "#9A6700", "#9A6700");
            SetBadge("已停止", "#9A6700");
            TxtFooter.Text = "已停止重测";
        }
        catch (Exception ex)
        {
            row.RetestVisibility = Visibility.Visible;
            row.UseVisibility = Visibility.Collapsed;
            SetState(row, "重测失败", "#FFEBE9", "#CF222E", "#CF222E");
            SetBadge("重测失败", "#CF222E");
            TxtFooter.Text = $"重测失败：{ex.Message}";
        }
        finally
        {
            BtnStop.IsEnabled = false;
            _cts = null;
            await RestoreNodeAsync(nodeBeforeRetest);
            SetBusy(false);
        }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        TxtFooter.Text = "正在停止…";
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Filter = "CSV 文件|*.csv",
            FileName = $"clash_speedtest_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
        };
        if (dlg.ShowDialog() != true) return;
        using var writer = new StreamWriter(dlg.FileName, false,
            new System.Text.UTF8Encoding(true));
        writer.WriteLine("节点名,类型,延迟(ms),下载速度(MB/s),状态");
        foreach (var r in _results)
        {
            writer.WriteLine($"{r.Name},{r.Type},{r.DelayMs},{r.Mbs:F2},\"{r.StatusText}\"");
        }
        MessageBox.Show("已导出：" + dlg.FileName, "导出完成",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnCopyBest(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TxtBestName.Text))
        {
            Clipboard.SetText(TxtBestName.Text);
            TxtFooter.Text = $"已复制节点名：{TxtBestName.Text}";
        }
    }

    private async void OnUseNode(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name })
            await SwitchToNodeAsync(name);
    }

    private async void OnUseBest(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtBestName.Text))
            await SwitchToNodeAsync(TxtBestName.Text);
    }

    private async Task SwitchToNodeAsync(string name)
    {
        if (_mihomo == null || string.IsNullOrEmpty(_group)) return;
        if (!BtnStart.IsEnabled)
        {
            TxtFooter.Text = "请等待当前操作完成后再切换节点。";
            return;
        }

        SetUseButtonsEnabled(false);
        SetBusy(true);
        TxtFooter.Text = $"正在切换到：{name}…";
        try
        {
            await _mihomo.SelectProxyAsync(_group, name);
            var state = await _mihomo.GetStateAsync();
            bool selected = state.Proxies.TryGetValue(_group, out var group) &&
                string.Equals(group.Now, name, StringComparison.Ordinal);
            if (!selected)
                throw new InvalidOperationException("Clash 未确认该节点已生效");

            foreach (var row in _results)
            {
                row.IsCurrent = string.Equals(row.Name, name, StringComparison.Ordinal);
                row.UseButtonText = row.IsCurrent ? "当前" : "使用";
                row.IsUseEnabled = !row.IsCurrent;
                row.NotifyAll();
            }
            TxtFooter.Text = $"已切换到：{name}";
        }
        catch (Exception ex)
        {
            SetUseButtonsEnabled(true);
            TxtFooter.Text = $"切换失败：{ex.Message}";
            MessageBox.Show($"无法切换到节点“{name}”。\n\n{ex.Message}", "切换失败",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetUseButtonsEnabled(bool enabled)
    {
        foreach (var row in _results)
        {
            row.IsUseEnabled = enabled && !row.IsCurrent;
            row.NotifyAll();
        }
    }

    private void UpdateCounts(string phase)
    {
        int done = _batchSize - _pending.Count;
        int ok = _results.Count(r => r.Ok);
        Progress.Maximum = _batchSize;
        Progress.Value = done;
        TxtProgress.Text = $"{phase} · 已处理 {done}/{_batchSize} · 成功 {ok}/{_batchSize}";
        TxtDone.Text = $"{done} / {_batchSize}";
        TxtOkRate.Text = $"{ok}/{_batchSize}  ({100d * ok / _batchSize:F0}%)";
    }

    private void RebindGrid()
    {
        TxtListCount.Text = $"共 {_results.Count} 项";
    }

    private void ReplaceResults(IEnumerable<NodeResult> ordered, bool updateRanks = false)
    {
        var snapshot = ordered.ToList();
        if (updateRanks)
        {
            for (int i = 0; i < snapshot.Count; i++)
            {
                snapshot[i].RankText = (i + 1).ToString();
                snapshot[i].NotifyAll();
            }
        }

        _results.Clear();
        foreach (var row in snapshot)
            _results.Add(row);
    }

    private void SetBadge(string text, string color)
    {
        TxtBadge.Text = text;
        DotStatus.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }
}
