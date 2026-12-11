using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Tests;

public class OpenAiCompatibleDriverTests
{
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
}
