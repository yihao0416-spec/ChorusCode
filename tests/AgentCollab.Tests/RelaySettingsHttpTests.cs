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

    private static string LocalUrl(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
}
