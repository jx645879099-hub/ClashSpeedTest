using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClashSpeedTest;

internal static class MihomoConnection
{
    internal static Task<(MihomoClient Client, ClashState State)> ConnectAsync() =>
        Task.Run(() => ConnectAsync(VergeProfiles.ConfigDirectory, FindPipes()));

    private static string[] FindPipes()
    {
        try
        {
            // 服务模式下运行中的管道名可能与 YAML 中的 sidecar 管道名不同。
            return Directory.GetFiles(@"\\.\pipe\", "verge-mihomo*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [@"\\.\pipe\verge-mihomo"];
        }
    }

    internal static IEnumerable<string> PipeNames(IEnumerable<string> paths) =>
        paths.Select(Path.GetFileName).OfType<string>()
            .Where(name => Regex.IsMatch(name, @"^verge-mihomo(-[a-zA-Z0-9]+)*$", RegexOptions.IgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => name.StartsWith("verge-mihomo-production-", StringComparison.OrdinalIgnoreCase))
            .Take(3);

    internal static async Task<(MihomoClient Client, ClashState State)> ConnectAsync(
        string configDirectory, IEnumerable<string> pipePaths)
    {
        var errors = new List<string>();
        foreach (var pipe in PipeNames(pipePaths))
        {
            var label = pipe == "verge-mihomo" ? "verge-mihomo" : $"Mihomo 动态管道 {errors.Count + 1}";
            var result = await TryConnectAsync($"pipe://{pipe}", null, label, errors);
            if (result.HasValue) return result.Value;
        }
        if (errors.Count == 0) errors.Add("未找到运行中的 Verge Mihomo 命名管道");

        // 只有命名管道不可用时才读取本机控制接口的密钥。
        foreach (var (address, secret) in TcpEndpoints(configDirectory, errors))
        {
            var result = await TryConnectAsync($"http://{address}", secret, address, errors);
            if (result.HasValue) return result.Value;
        }
        throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
    }

    internal static IEnumerable<(string Address, string? Secret)> TcpEndpoints(
        string directory, List<string> errors)
    {
        var (address, secret) = ReadController(directory, errors);
        if (address != null) yield return (address, secret);
        foreach (var fallback in new[] { "127.0.0.1:9097", "127.0.0.1:9090" })
            if (fallback != address) yield return (fallback, null);
    }

    private static async Task<(MihomoClient, ClashState)?> TryConnectAsync(
        string endpoint, string? secret, string label, List<string> errors)
    {
        MihomoClient? client = null;
        try
        {
            client = new MihomoClient(endpoint, secret);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var state = await client.GetStateAsync(timeout.Token);
            return (client, state);
        }
        catch (Exception ex)
        {
            client?.Dispose();
            // 不回显响应内容、管道标识或可能含有密钥的异常文本。
            var reason = ex switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } denied
                    => $"HTTP {(int)denied.StatusCode.Value} 认证失败，请检查控制接口密钥",
                HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code}",
                OperationCanceledException => "连接超时",
                JsonException or InvalidOperationException => "控制接口返回的数据格式不正确",
                UnauthorizedAccessException => "访问被拒绝",
                _ => "无法连接"
            };
            errors.Add($"{label}：{reason}");
            return null;
        }
    }

    private static (string? Address, string? Secret) ReadController(string directory, List<string> errors)
    {
        var path = Path.Combine(directory, "clash-verge.yaml");
        if (!File.Exists(path)) path = Path.Combine(directory, "config.yaml");
        if (!File.Exists(path)) return default;
        string? address = null, secret = null;
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (line.StartsWith("external-controller:", StringComparison.Ordinal))
                    address = ReadScalar(line["external-controller:".Length..]);
                else if (line.StartsWith("secret:", StringComparison.Ordinal))
                    secret = ReadScalar(line["secret:".Length..]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            errors.Add("无法读取 Clash Verge 控制接口配置");
            return default;
        }
        if (string.IsNullOrEmpty(address)) return default;

        // 只允许本机地址，通配监听地址也通过回环接口访问。
        var match = Regex.Match(address, @"^(127\.0\.0\.1|localhost|0\.0\.0\.0|\[::1?\])?:([0-9]{1,5})$",
            RegexOptions.IgnoreCase);
        if (!match.Success || !ushort.TryParse(match.Groups[2].Value, out var port) || port == 0)
        {
            errors.Add("已跳过非本机或无效的控制地址");
            return default;
        }
        var host = match.Groups[1].Value.StartsWith('[') ? "[::1]" : "127.0.0.1";
        return ($"{host}:{port}", secret);
    }

    // Verge 生成的顶层单行标量。保留引号内的 #，忽略行尾注释。
    private static string? ReadScalar(string value)
    {
        value = value.Trim();
        if (value.StartsWith('"') || value.StartsWith('\''))
        {
            var match = Regex.Match(value, """^("(?:[^"\\]|\\.)*"|'(?:[^']|'')*')\s*(?:#.*)?$""");
            if (!match.Success) throw new JsonException();
            var quoted = match.Groups[1].Value;
            return quoted[0] == '"' ? JsonSerializer.Deserialize<string>(quoted)
                : quoted[1..^1].Replace("''", "'");
        }
        value = Regex.Replace(value, @"(^|\s)#.*$", "").TrimEnd();
        return value is "null" or "~" ? null : value;
    }
}
