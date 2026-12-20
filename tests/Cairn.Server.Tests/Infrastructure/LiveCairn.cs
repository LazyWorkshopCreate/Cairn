using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Cairn.Server.Tests.Infrastructure;

internal sealed class LiveCairn : IAsyncDisposable
{
    internal static string RepositoryRoot { get; } = FindRoot();
    private readonly Process process;
    private readonly Task<string> stdout;
    private readonly Task<string> stderr;
    internal HttpClient Client { get; }
    internal string? Csrf { get; private set; }

    private LiveCairn(Process process, int port)
    {
        this.process = process;
        stdout = process.StandardOutput.ReadToEndAsync();
        stderr = process.StandardError.ReadToEndAsync();
        Client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = TimeSpan.FromSeconds(60)
        };
    }

    internal static async Task<LiveCairn> StartAsync(string connection, string directory, string? sitesOrigin = null,
        bool wildcard = false, int? persistedPort = null, int quietPeriodSeconds = 0, Action<ProcessStartInfo>? configure = null,
        bool allowLanHttp = true)
    {
        var port = persistedPort ?? SharedPostgresFixture.FreePort();
        var start = CreateStart(connection, directory, port, "PersonalLocal", sitesOrigin, wildcard);
        if (allowLanHttp) start.Environment["CAIRN_ALLOW_LAN_HTTP"] = "true";
        start.Environment["Indexing__QuietPeriodSeconds"] = quietPeriodSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (persistedPort is not null) start.Environment.Remove("CAIRN_PORT");
        configure?.Invoke(start);
        var live = new LiveCairn(Process.Start(start)!, port);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (!limit.IsCancellationRequested)
            {
                if (live.process.HasExited)
                    throw new InvalidOperationException("Cairn exited before listening.\n" + await live.stdout + await live.stderr);
                try
                {
                    using var response = await live.Client.GetAsync("/health/live", limit.Token);
                    if (response.IsSuccessStatusCode) return live;
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!limit.IsCancellationRequested) { }
                await Task.Delay(100, limit.Token);
            }
            throw new TimeoutException("Cairn did not become ready.");
        }
        catch
        {
            await live.DisposeAsync();
            throw;
        }
    }

    internal static ProcessStartInfo CreateStart(string connection, string directory, int port, string authMode,
        string? sitesOrigin = null, bool wildcard = false)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var start = new ProcessStartInfo(Path.Combine(RepositoryRoot, "src", "Cairn.Server", "bin", configuration, "net10.0",
                OperatingSystem.IsWindows() ? "cairn-server.exe" : "cairn-server"))
        {
            WorkingDirectory = Path.Combine(RepositoryRoot, "src", "Cairn.Server"),
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["CAIRN_BIND_HOST"] = "127.0.0.1";
        start.Environment["CAIRN_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["CAIRN_DATA_DIR"] = directory;
        start.Environment["CAIRN_AUTH_MODE"] = authMode;
        start.Environment["CAIRN_PUBLIC_BASE_URL"] = "";
        start.Environment["CAIRN_SITES_BASE_URL"] = sitesOrigin ?? "";
        start.Environment["CAIRN_SITES_WILDCARD_ENABLED"] = wildcard.ToString();
        start.Environment["CAIRN_LOOPBACK_REQUIRE_PAIRING"] = "false";
        start.Environment["CAIRN_KNOWN_PROXIES"] = "";
        start.Environment.Remove("CAIRN_ALLOW_LAN_HTTP");
        start.Environment["ConnectionStrings__Main"] = connection;
        start.Environment["Indexing__QuietPeriodSeconds"] = "0";
        start.Environment.Remove("DEEPSEEK_API_KEY");
        start.Environment.Remove("DeepSeek__ApiKey");
        return start;
    }

    internal async Task BootstrapAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/auth/bootstrap");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using var response = await Client.SendAsync(request);
        var bootstrap = await ReadJsonAsync(response, HttpStatusCode.OK);
        Csrf = bootstrap.GetProperty("csrfToken").GetString();
    }

    internal async Task<JsonElement> JsonAsync(HttpMethod method, string path, HttpStatusCode status,
        object? body = null, string? ifMatch = null)
    {
        using var request = Request(method, path, ifMatch);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await Client.SendAsync(request);
        if ((int)response.StatusCode >= 500 && response.StatusCode != status)
        {
            await StopAsync();
            var output = await stdout + await stderr;
            Assert.Fail($"Cairn returned {(int)response.StatusCode} for {path}.\n{output[^Math.Min(output.Length, 7000)..]}");
        }
        return await ReadJsonAsync(response, status);
    }

    internal HttpRequestMessage Request(HttpMethod method, string path, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get && method != HttpMethod.Head)
        {
            request.Headers.Add("Sec-Fetch-Site", "same-origin");
            request.Headers.Add("Origin", Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            request.Headers.Add("X-CSRF-TOKEN", Csrf!);
        }
        if (ifMatch is not null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return request;
    }

    internal async Task<string> MintMcpTokenAsync(string mode = "read_write")
    {
        var issued = await JsonAsync(HttpMethod.Post, "/v1/auth/mcp-tokens", HttpStatusCode.Created,
            new { name = "Test session", scopeMode = mode });
        return issued.GetProperty("token").GetString()!;
    }

    internal async Task<JsonElement> RpcAsync(string token, string method, object? arguments = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params = arguments ?? new { } })
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.Authorization = new("Bearer", token);
        using var response = await Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"MCP returned {(int)response.StatusCode}.");
        var payload = body.StartsWith('{') ? body : body.Split('\n').First(line => line.StartsWith("data: "))[6..];
        using var parsed = JsonDocument.Parse(payload);
        Assert.False(parsed.RootElement.TryGetProperty("error", out _), parsed.RootElement.GetRawText());
        return parsed.RootElement.GetProperty("result").Clone();
    }

    internal static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var path = response.RequestMessage?.RequestUri?.AbsolutePath;
        var body = await response.Content.ReadAsStringAsync();
        if (path == "/v1/auth/mcp-tokens")
            Assert.True(response.StatusCode == status, $"Expected {(int)status} at {path}, got {(int)response.StatusCode}.");
        else
            Assert.True(response.StatusCode == status, $"Expected {(int)status} at {path}, got {(int)response.StatusCode}. {body}");
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "Cairn.slnx"))) return directory.FullName;
        throw new InvalidOperationException("The Cairn repository root is unavailable.");
    }

    internal async Task<bool> StopAndCheckOutputAsync(IEnumerable<string> secrets)
    {
        await StopAsync();
        var output = await stdout + await stderr;
        return secrets.Any(secret => output.Contains(secret, StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await StopAsync();
        await Task.WhenAll(stdout, stderr);
        process.Dispose();
    }

    private async Task StopAsync()
    {
        if (!process.HasExited)
        {
            if (OperatingSystem.IsWindows()) process.Kill(entireProcessTree: true);
            else
            {
                using var stop = Process.Start(new ProcessStartInfo("kill") { ArgumentList = { "-TERM", process.Id.ToString() } });
                if (stop is not null) await stop.WaitForExitAsync();
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }
}
