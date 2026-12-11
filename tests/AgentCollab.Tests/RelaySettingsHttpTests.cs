using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentCollab.Server;
using AgentCollab.Server.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AgentCollab.Tests;

public sealed class RelaySettingsHttpTests
{
    [Fact]
    public async Task IndependentEndpointsPersistTheirOwnKeysAndModels()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"chorus-relay-{Guid.NewGuid():N}");
        const string firstKey = "relay-key-alpha", secondKey = "relay-key-beta";
        var builder = WebApplication.CreateBuilder(["--urls", "http://127.0.0.1:0"]);
        await using var relay = builder.Build();
        relay.MapGet("/{station}/v1/models", (string station, HttpContext context) =>
        {
            var expected = station == "alpha" ? firstKey : secondKey;
            return context.Request.Headers.Authorization == $"Bearer {expected}"
                ? Results.Ok(new { data = new[] { new { id = $"{station}-model" } } })
                : Results.Unauthorized();
        });
        await relay.StartAsync();
        var relayUrl = LocalUrl(relay);
        await using var chorus = ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], directory, desktopSession: "test-session");
        var db = chorus.Services.GetRequiredService<AppDatabase>();
        await chorus.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(LocalUrl(chorus)) };
        client.DefaultRequestHeaders.Add("X-Chorus-Session", "test-session");
        try
        {
            var first = await AddRelay("alpha", firstKey);
            var second = await AddRelay("beta", secondKey);
            Assert.NotEqual(first.GetProperty("handle").GetString(), second.GetProperty("handle").GetString());
            var id = first.GetProperty("id").GetString();
            Assert.Equal(firstKey, db.GetAgent(id!)!.CustomApiKey);
            using var unsafeChange = await client.PutAsJsonAsync($"/api/agents/{id}", new
            {
                driver = "OpenAiCompatible", customBaseUrl = $"{relayUrl}/beta/v1", enabled = true
            });
            Assert.Equal(HttpStatusCode.BadRequest, unsafeChange.StatusCode);
            using var refresh = await client.PostAsync($"/api/agents/{id}/refresh-models", null);
            refresh.EnsureSuccessStatusCode();
            Assert.Contains("alpha-model", await refresh.Content.ReadAsStringAsync());
            var listed = await client.GetStringAsync("/api/agents");
            Assert.Contains("alpha-model", listed);
            Assert.Contains("beta-model", listed);
            Assert.DoesNotContain(firstKey, listed);
            Assert.DoesNotContain(secondKey, listed);
            using var denied = await client.PostAsJsonAsync("/api/agents", new
            {
                name = "denied", driver = "OpenAiCompatible", customBaseUrl = $"{relayUrl}/alpha/v1", customApiKey = "wrong", defaultModel = "manual-model", enabled = true
            });
            denied.EnsureSuccessStatusCode();
            var manual = await denied.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains("HTTP 401", manual.GetProperty("modelDiscoveryStatus").GetString());
            Assert.Equal("manual-model", manual.GetProperty("defaultModel").GetString());
        }
        finally
        {
            await chorus.StopAsync();
            SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = db.DbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared
            }.ToString()));
            Directory.Delete(directory, recursive: true);
        }

        async Task<JsonElement> AddRelay(string station, string key)
        {
            using var response = await client.PostAsJsonAsync("/api/agents", new
            {
                name = station, driver = "OpenAiCompatible", customBaseUrl = $"{relayUrl}/{station}/v1/chat/completions", customApiKey = key, enabled = true
            });
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain(key, body);
            var config = JsonSerializer.Deserialize<JsonElement>(body);
            Assert.True(config.GetProperty("hasCustomApiKey").GetBoolean());
            Assert.Equal(station + "-model", config.GetProperty("cliDefaultModel").GetString());
            return config;
        }
    }

    [Fact]
    public async Task ProbeModelsEndpoint_SupportsLiveProbeRedirectsAndCrossEndpointIsolation()
    {
        using var mockListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        mockListener.Start();
        var mockPort = ((System.Net.IPEndPoint)mockListener.LocalEndpoint).Port;

        using var serverTaskCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var mockServer = Task.Run(async () =>
        {
            while (!serverTaskCts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try
                {
                    client = await mockListener.AcceptTcpClientAsync(serverTaskCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                using (client)
                await using (var stream = client.GetStream())
                {
                    var req = await ReadRawHttpRequestAsync(stream);
                    var firstLine = req.Split("\r\n")[0];
                    if (firstLine.Contains(" /v1/models ", StringComparison.Ordinal))
                    {
                        await WriteRawHttpAsync(stream, "200 OK", "application/json", "{\"data\":[{\"id\":\"claude-opus\"},{\"id\":\"gpt-5\"}]}");
                    }
                    else if (firstLine.Contains(" /redir/models ", StringComparison.Ordinal))
                    {
                        await WriteRawHttpWithLocationAsync(stream, "301 Moved Permanently", "https://redirected.example/v1/models");
                    }
                    else
                    {
                        await WriteRawHttpAsync(stream, "404 Not Found", "application/json", "{\"error\":\"not found\"}");
                    }
                }
            }
        });

        var tempDir = Path.Combine(Path.GetTempPath(), $"chorus-relay-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var chorus = AgentCollab.Server.ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], dataDirectory: tempDir);
        await chorus.StartAsync();

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(LocalUrl(chorus)) };

            // 1. Live probe before saving agent
            var probeResp = await http.PostAsJsonAsync("/api/relays/probe-models", new
            {
                customBaseUrl = $"http://127.0.0.1:{mockPort}/v1",
                customApiKey = "sk-probe-secret"
            });
            Assert.Equal(System.Net.HttpStatusCode.OK, probeResp.StatusCode);
            var probeJson = System.Text.Json.JsonDocument.Parse(await probeResp.Content.ReadAsStringAsync()).RootElement;
            Assert.True(probeJson.GetProperty("ok").GetBoolean());
            var probedModels = probeJson.GetProperty("models").EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToList();
            Assert.Equal(new[] { "claude-opus", "gpt-5" }, probedModels);

            // 2. Redirect hint probe
            var redirResp = await http.PostAsJsonAsync("/api/relays/probe-models", new
            {
                customBaseUrl = $"http://127.0.0.1:{mockPort}/redir",
                customApiKey = "sk-probe-secret"
            });
            Assert.Equal(System.Net.HttpStatusCode.OK, redirResp.StatusCode);
            var redirJson = System.Text.Json.JsonDocument.Parse(await redirResp.Content.ReadAsStringAsync()).RootElement;
            Assert.False(redirJson.GetProperty("ok").GetBoolean());
            Assert.Contains("redirected.example/v1", redirJson.GetProperty("suggestedEndpoint").GetString() ?? "");

            // 3. Create relay with blank handle -> generates friendly handle ("my-relay")
            var createResp = await http.PostAsJsonAsync("/api/agents", new
            {
                name = "My Relay",
                handle = "",
                driver = "OpenAiCompatible",
                commandPath = "",
                defaultModel = "gpt-5",
                permissionMode = "auto",
                color = "#8b5cf6",
                enabled = true,
                customBaseUrl = $"http://127.0.0.1:{mockPort}/v1",
                customApiKey = "sk-saved-secret"
            });
            Assert.Equal(System.Net.HttpStatusCode.OK, createResp.StatusCode);
            var created = System.Text.Json.JsonDocument.Parse(await createResp.Content.ReadAsStringAsync()).RootElement;
            var agentId = created.GetProperty("id").GetString()!;
            Assert.Equal("my-relay", created.GetProperty("handle").GetString());

            // 4. Cross-endpoint preview probe using saved key must be rejected (400)
            var crossResp = await http.PostAsJsonAsync("/api/relays/probe-models", new
            {
                agentId,
                customBaseUrl = $"http://127.0.0.1:{mockPort}/other/v1",
                customApiKey = ""
            });
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, crossResp.StatusCode);
            var crossBody = await crossResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("sk-saved-secret", crossBody);

            // 5. PUT /api/agents/{id} persists updated name & handle
            var putResp = await http.PutAsJsonAsync($"/api/agents/{agentId}", new
            {
                id = agentId,
                name = "Renamed Relay",
                handle = "renamed-relay",
                driver = "OpenAiCompatible",
                commandPath = "",
                defaultModel = "claude-opus",
                permissionMode = "auto",
                color = "#8b5cf6",
                enabled = true,
                customBaseUrl = $"http://127.0.0.1:{mockPort}/v1"
            });
            Assert.Equal(System.Net.HttpStatusCode.OK, putResp.StatusCode);
            var updated = System.Text.Json.JsonDocument.Parse(await putResp.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("Renamed Relay", updated.GetProperty("name").GetString());
            Assert.Equal("renamed-relay", updated.GetProperty("handle").GetString());
        }
        finally
        {
            serverTaskCts.Cancel();
            mockListener.Stop();
            await mockServer;
            await chorus.StopAsync();
            await chorus.DisposeAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TestConnectionEndpoint_VerifiesRelayAndRedactsApiKeyOnFailure()
    {
        using var mockListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        mockListener.Start();
        var mockPort = ((System.Net.IPEndPoint)mockListener.LocalEndpoint).Port;
        var callCount = 0;

        using var serverTaskCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var mockServer = Task.Run(async () =>
        {
            while (!serverTaskCts.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try
                {
                    client = await mockListener.AcceptTcpClientAsync(serverTaskCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                using (client)
                await using (var stream = client.GetStream())
                {
                    _ = await ReadRawHttpRequestAsync(stream);
                    var n = Interlocked.Increment(ref callCount);
                    if (n == 1)
                    {
                        await WriteRawHttpAsync(stream, "200 OK", "text/event-stream", "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\ndata: [DONE]\n\n");
                    }
                    else
                    {
                        await WriteRawHttpAsync(stream, "401 Unauthorized", "application/json", "{\"error\":\"invalid key sk-secret-401-token\"}");
                    }
                }
            }
        });

        var tempDir = Path.Combine(Path.GetTempPath(), $"chorus-relay-conn-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var chorus = AgentCollab.Server.ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], dataDirectory: tempDir);
        await chorus.StartAsync();

        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(LocalUrl(chorus)) };

            var okResp = await http.PostAsJsonAsync("/api/relays/test-connection", new
            {
                customBaseUrl = $"http://127.0.0.1:{mockPort}/v1",
                customApiKey = "sk-good-key",
                model = "gpt-5"
            });
            Assert.Equal(System.Net.HttpStatusCode.OK, okResp.StatusCode);
            var okJson = System.Text.Json.JsonDocument.Parse(await okResp.Content.ReadAsStringAsync()).RootElement;
            Assert.True(okJson.GetProperty("ok").GetBoolean());
            Assert.Equal(200, okJson.GetProperty("statusCode").GetInt32());

            var failResp = await http.PostAsJsonAsync("/api/relays/test-connection", new
            {
                customBaseUrl = $"http://127.0.0.1:{mockPort}/v1",
                customApiKey = "sk-secret-401-token",
                model = "gpt-5"
            });
            Assert.Equal(System.Net.HttpStatusCode.OK, failResp.StatusCode);
            var failRaw = await failResp.Content.ReadAsStringAsync();
            var failJson = System.Text.Json.JsonDocument.Parse(failRaw).RootElement;
            Assert.False(failJson.GetProperty("ok").GetBoolean());
            Assert.Equal(401, failJson.GetProperty("statusCode").GetInt32());
            Assert.DoesNotContain("sk-secret-401-token", failRaw);
        }
        finally
        {
            serverTaskCts.Cancel();
            mockListener.Stop();
            await mockServer;
            await chorus.StopAsync();
            await chorus.DisposeAsync();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<string> ReadRawHttpRequestAsync(System.Net.Sockets.NetworkStream stream)
    {
        var buf = new byte[8192];
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            var n = await stream.ReadAsync(buf);
            if (n <= 0) break;
            sb.Append(System.Text.Encoding.UTF8.GetString(buf, 0, n));
            var text = sb.ToString();
            var idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx < 0) continue;
            var headers = text[..idx];
            var body = text[(idx + 4)..];
            var len = 0;
            foreach (var line in headers.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                {
                    len = parsed;
                }
            }
            if (System.Text.Encoding.UTF8.GetByteCount(body) >= len) return text;
        }
        return sb.ToString();
    }

    private static async Task WriteRawHttpAsync(System.Net.Sockets.NetworkStream stream, string status, string contentType, string body)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(body);
        var hdr = System.Text.Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(hdr);
        await stream.WriteAsync(payload);
    }

    private static async Task WriteRawHttpWithLocationAsync(System.Net.Sockets.NetworkStream stream, string status, string location)
    {
        var hdr = System.Text.Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(hdr);
    }

    private static string LocalUrl(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
}
