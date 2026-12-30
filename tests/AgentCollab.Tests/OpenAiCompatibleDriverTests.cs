using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Tests;

public class OpenAiCompatibleDriverTests
{
    [Theory]
    [InlineData("text/html", "<html>maintenance</html>")]
    [InlineData("application/json", "{invalid")]
    [InlineData("application/json", "{\"choices\":[]}")]
    [InlineData("text/event-stream", "data: [DONE]\n\n")]
    [InlineData("text/event-stream", "data: {\"choices\":[{\"delta\":{\"content\":\"partial\"}}]}\n\n")]
    [InlineData("text/event-stream", "data: {\"error\":{\"message\":\"upstream failed\"}}\n\ndata: [DONE]\n\n")]
    [InlineData("text/event-stream", "event: error\ndata: {\"message\":\"upstream failed\"}\n\n")]
    [InlineData("text/event-stream", "data: {\"error\":\"string failure\"}\n\n")]
    public async Task InvalidRelayResponseCannotFinishSuccessfully(string type, string value)
    {
        var events = await RelayEvents(type, value);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.TurnCompleted);
        Assert.Contains("relay-model", Assert.Single(events, e => e.Kind == AgentEventKind.Error).Text);
    }

    [Theory]
    [InlineData("event: error\n\n", "\n\n")]
    [InlineData("", "\n")]
    public async Task AcceptsEmptyEventAndAdjacentJsonFrames(string prefix, string separator)
    {
        var data = string.Join(separator, "data: {\"choices\":[{\"delta\":{\"content\":\"A\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"B\"}}]}", "data: [DONE]");
        var events = await RelayEvents("text/event-stream", prefix + data);
        Assert.Equal("AB", string.Concat(events.Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
        Assert.Equal(AgentEventKind.TurnCompleted, events[^1].Kind);
    }

    private static async Task<List<AgentStreamEvent>> RelayEvents(string type, string value)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            await ReadHttpBodyAsync(stream);
            await WriteHttpResponseAsync(stream, "200 OK", type, value);
        }, timeout.Token);
        var agent = CreateTestAgent(((IPEndPoint)listener.LocalEndpoint).Port, "relay-model");
        var events = await new OpenAiCompatibleDriver()
            .RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, timeout.Token))
            .ToListAsync();
        await server;
        return events;
    }

    [Fact]
    public async Task Driver_UsesBearerModelAndStreamsOpenAiCompatibleSse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var headers = new List<string>();
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(timeout.Token))) headers.Add(line);
            var length = int.Parse(headers.Single(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)).Split(':')[1].Trim());
            var body = new char[length];
            var read = 0;
            while (read < length) read += await reader.ReadAsync(body.AsMemory(read, length - read), timeout.Token);
            Assert.Contains("Authorization: Bearer test-secret", headers);
            Assert.Contains("POST /relay/v1/chat/completions HTTP/1.1", headers[0]);
            Assert.Contains("\"model\":\"route-model\"", new string(body));
            Assert.Contains("\"stream\":true", new string(body));
            var payload = "data: {\"choices\":[{\"delta\":{\"content\":\"hello relay\"}}]}\n\ndata: [DONE]\n\n";
            var bytes = Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {Encoding.UTF8.GetByteCount(payload)}\r\nConnection: close\r\n\r\n{payload}");
            await stream.WriteAsync(bytes, timeout.Token);
        }, timeout.Token);

        var agent = new AgentConfig { Id = "relay", Driver = AgentDriverType.OpenAiCompatible, CustomBaseUrl = $"http://127.0.0.1:{port}/relay/v1/chat/completions", CustomApiKey = "test-secret", DefaultModel = "route-model" };
        var events = await new OpenAiCompatibleDriver().RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, timeout.Token)).ToListAsync();
        await server;
        Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "hello relay");
        Assert.Equal(AgentEventKind.TurnCompleted, events[^1].Kind);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
    }

    [Theory]
    [InlineData("https://relay.example/v1", "https://relay.example/v1/chat/completions")]
    [InlineData("https://relay.example", "https://relay.example/v1/chat/completions")]
    [InlineData("https://relay.example/custom/chat/completions", "https://relay.example/custom/chat/completions")]
    [InlineData("https://relay.example/custom/chat/completions?api-version=1", "https://relay.example/custom/chat/completions?api-version=1")]
    public void EndpointNormalization_SupportsBaseAndFullEndpoint(string input, string expected) =>
        Assert.Equal(expected, OpenAiCompatibleDriver.GetEndpoint(input));

    [Fact]
    public async Task RunTurnAsync_StreamsReasoningTokensUsageAndPassesEffort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? capturedBody = null;

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            capturedBody = await ReadHttpBodyAsync(stream);
            var sse =
                "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"step1 \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"reasoning\":\"step2\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"final answer\"}}]}\n\n" +
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":123,\"completion_tokens\":45}}\n\n" +
                "data: [DONE]\n\n";
            await WriteHttpResponseAsync(stream, "200 OK", "text/event-stream", sse);
        });

        var agent = CreateTestAgent(port, "gpt-5-codex");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = await new OpenAiCompatibleDriver()
            .RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, timeout.Token, ReasoningEffort: "high"))
            .ToListAsync();
        await server;

        Assert.NotNull(capturedBody);
        Assert.Contains("\"reasoning_effort\":\"high\"", capturedBody);
        Assert.Contains("\"include_usage\":true", capturedBody);
        Assert.Contains(events, e => e.Kind == AgentEventKind.Phase && e.Text == "thinking");
        Assert.Contains(events, e => e.Kind == AgentEventKind.ThinkingDelta && e.Text == "step1 ");
        Assert.Contains(events, e => e.Kind == AgentEventKind.ThinkingDelta && e.Text == "step2");
        Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "final answer");
        var done = Assert.Single(events, e => e.Kind == AgentEventKind.TurnCompleted);
        Assert.Equal(123, done.InputTokens);
        Assert.Equal(45, done.OutputTokens);
    }

    [Fact]
    public async Task RunTurnAsync_AutoEffortOmitsReasoningEffortAndSupportsJsonFallback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string? capturedBody = null;

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            capturedBody = await ReadHttpBodyAsync(stream);
            var json = "{\"choices\":[{\"message\":{\"reasoning_content\":\"non-stream thought\",\"content\":\"non-stream reply\"}}],\"usage\":{\"prompt_tokens\":11,\"completion_tokens\":22}}";
            await WriteHttpResponseAsync(stream, "200 OK", "application/json", json);
        });

        var agent = CreateTestAgent(port, "gpt-4o");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = await new OpenAiCompatibleDriver()
            .RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, timeout.Token, ReasoningEffort: "auto"))
            .ToListAsync();
        await server;

        Assert.NotNull(capturedBody);
        Assert.DoesNotContain("reasoning_effort", capturedBody);
        Assert.Contains(events, e => e.Kind == AgentEventKind.ThinkingDelta && e.Text == "non-stream thought");
        Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "non-stream reply");
        var done = Assert.Single(events, e => e.Kind == AgentEventKind.TurnCompleted);
        Assert.Equal(11, done.InputTokens);
        Assert.Equal(22, done.OutputTokens);
    }

    [Fact]
    public async Task RunTurnAsync_RetriesWithoutOptionalParamsOn400AndEncodesImages()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var bodies = new List<string>();

        var tempImg = Path.Combine(Path.GetTempPath(), $"chorus-img-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(tempImg, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

        try
        {
            var server = Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using var client = await listener.AcceptTcpClientAsync();
                    await using var stream = client.GetStream();
                    bodies.Add(await ReadHttpBodyAsync(stream));
                    if (attempt == 0)
                    {
                        await WriteHttpResponseAsync(stream, "400 Bad Request", "application/json", "{\"error\":{\"message\":\"unknown parameter reasoning_effort\"}}");
                    }
                    else
                    {
                        var sse = "data: {\"choices\":[{\"delta\":{\"content\":\"ok after retry\"}}]}\n\ndata: [DONE]\n\n";
                        await WriteHttpResponseAsync(stream, "200 OK", "text/event-stream", sse);
                    }
                }
            });

            var agent = CreateTestAgent(port, "o3-mini");
            var attachments = new List<AttachmentRef>
            {
                new("att-1", "sample.png", tempImg, "/api/attachments/att-1", "image")
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var events = await new OpenAiCompatibleDriver()
                .RunTurnAsync(new AgentRunRequest("test", agent, "describe image", ".", null, timeout.Token, ReasoningEffort: "high", Attachments: attachments))
                .ToListAsync();
            await server;

            Assert.Equal(2, bodies.Count);
            Assert.Contains("\"reasoning_effort\":\"high\"", bodies[0]);
            Assert.Contains("\"include_usage\":true", bodies[0]);
            Assert.DoesNotContain("reasoning_effort", bodies[1]);
            Assert.DoesNotContain("stream_options", bodies[1]);
            Assert.Contains("\"type\":\"image_url\"", bodies[1]);
            Assert.Contains("data:image/png;base64,", bodies[1]);
            Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "ok after retry");
            Assert.Equal(AgentEventKind.TurnCompleted, events[^1].Kind);
        }
        finally
        {
            if (File.Exists(tempImg)) File.Delete(tempImg);
        }
    }

    [Fact]
    public async Task RunTurnAsync_MultilineSseRedactsSplitSecretsAndReadsUsageAfterFinishWithoutDone()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var secret = "top" + "secret-42-value";
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            await ReadHttpBodyAsync(stream);
            var sse =
                "data: {\"choices\":[{\"delta\":\n" +
                "data: {\"content\":\"prefix " + secret[..3] + "\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"" + secret[3..] + " suffix\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
                "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":\"77\",\"completion_tokens\":19}}";
            await WriteHttpResponseAsync(stream, "200 OK", "text/event-stream", sse);
        });

        var agent = CreateTestAgent(port, "relay-model");
        agent.CustomApiKey = secret;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = await new OpenAiCompatibleDriver()
            .RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, timeout.Token))
            .ToListAsync();
        await server;

        Assert.Equal("prefix [redacted credential:CUSTOM_API_KEY] suffix",
            string.Concat(events.Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
        var done = Assert.Single(events, e => e.Kind == AgentEventKind.TurnCompleted);
        Assert.Equal(77, done.InputTokens);
        Assert.Equal(19, done.OutputTokens);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
    }

    [Fact]
    public async Task RunTurnAsync_PrettyJsonWithTextPartsAndNonJsonContentTypeCompletes()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            await ReadHttpBodyAsync(stream);
            const string json = """
                {
                  "choices": [
                    {
                      "message": {
                        "content": [
                          { "type": "text", "text": "part1" },
                          { "type": "text", "text": " part2" }
                        ]
                      }
                    }
                  ],
                  "usage": { "input_tokens": 31, "output_tokens": 12 }
                }
                """;
            await WriteHttpResponseAsync(stream, "200 OK", "text/plain; charset=utf-8", json);
        });

        var agent = CreateTestAgent(port, "relay-model");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = await new OpenAiCompatibleDriver()
            .RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, timeout.Token))
            .ToListAsync();
        await server;

        Assert.Equal("part1 part2",
            string.Concat(events.Where(e => e.Kind == AgentEventKind.TextDelta).Select(e => e.Text)));
        var done = Assert.Single(events, e => e.Kind == AgentEventKind.TurnCompleted);
        Assert.Equal(31, done.InputTokens);
        Assert.Equal(12, done.OutputTokens);
        Assert.Equal(AgentEventKind.TurnCompleted, events[^1].Kind);
    }

    [Fact]
    public async Task RunTurnAsync_CancellationDuringStreamReturnsCancelledErrorWithoutThrowing()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var clientCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            await ReadHttpBodyAsync(stream);
            var header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
            var first = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"started\"}}]}\n\n");
            await stream.WriteAsync(header, CancellationToken.None);
            await stream.WriteAsync(first, CancellationToken.None);
            await stream.FlushAsync(CancellationToken.None);
            try { await Task.Delay(TimeSpan.FromSeconds(10), clientCts.Token); }
            catch (OperationCanceledException) { }
        });

        var agent = CreateTestAgent(port, "relay-model");
        var events = new List<AgentStreamEvent>();
        await foreach (var evt in new OpenAiCompatibleDriver()
            .RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, clientCts.Token)))
        {
            events.Add(evt);
            if (evt.Kind == AgentEventKind.TextDelta) clientCts.Cancel();
        }
        await server.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "started");
        var error = Assert.Single(events, e => e.Kind == AgentEventKind.Error);
        Assert.Equal("已取消执行。", error.Text);
        Assert.Equal(AgentEventKind.Error, events[^1].Kind);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.TurnCompleted);
    }

    [Fact]
    public async Task RunTurnAsync_PreCancelledTokenEmitsCancelledError()
    {
        var agent = CreateTestAgent(1, "relay-model");
        var events = await new OpenAiCompatibleDriver()
            .RunTurnAsync(new AgentRunRequest("test", agent, "prompt", ".", null, new CancellationToken(canceled: true)))
            .ToListAsync();

        var error = Assert.Single(events);
        Assert.Equal(AgentEventKind.Error, error.Kind);
        Assert.Equal("已取消执行。", error.Text);
    }

    [Fact]
    public async Task TestConnectionAsync_CancellationDuringStreamStillThrowsCancellation()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var clientCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var flushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            await ReadHttpBodyAsync(stream);
            var header = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nConnection: close\r\n\r\n");
            var first = Encoding.UTF8.GetBytes("data: {\"choices\":[{\"delta\":{\"content\":\"part\"}}]}\n\n");
            await stream.WriteAsync(header, CancellationToken.None);
            await stream.WriteAsync(first, CancellationToken.None);
            await stream.FlushAsync(CancellationToken.None);
            flushed.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(10), clientCts.Token); }
            catch (OperationCanceledException) { }
        });

        var probe = OpenAiCompatibleDriver.TestConnectionAsync(CreateTestAgent(port, "relay-model"), "relay-model", clientCts.Token);
        await flushed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50, clientCts.Token);
        clientCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static AgentConfig CreateTestAgent(int port, string model) => new()
    {
        Id = "relay-test",
        Name = "Relay",
        Handle = "relay",
        Driver = AgentDriverType.OpenAiCompatible,
        DefaultModel = model,
        CustomBaseUrl = $"http://127.0.0.1:{port}/v1",
        CustomApiKey = "sk-test-key"
    };

    private static async Task<string> ReadHttpBodyAsync(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var sb = new StringBuilder();
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read <= 0) break;
            sb.Append(Encoding.UTF8.GetString(buffer, 0, read));
            var text = sb.ToString();
            var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0) continue;

            var headers = text[..headerEnd];
            var body = text[(headerEnd + 4)..];
            var contentLength = 0;
            foreach (var line in headers.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["Content-Length:".Length..].Trim(), out var len))
                {
                    contentLength = len;
                }
            }

            if (Encoding.UTF8.GetByteCount(body) >= contentLength)
                return body;
        }
        return string.Empty;
    }

    private static async Task WriteHttpResponseAsync(NetworkStream stream, string status, string contentType, string body)
    {
        var payload = Encoding.UTF8.GetBytes(body);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {payload.Length}\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(header);
        await stream.WriteAsync(payload);
    }
}
