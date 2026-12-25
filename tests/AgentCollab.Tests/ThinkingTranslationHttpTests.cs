using System.Net;
using System.Net.Http.Json;
using AgentCollab.Server;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace AgentCollab.Tests;

public sealed class ThinkingTranslationHttpTests
{
    [Fact]
    public async Task SettingsPersistAndTranslationEndpointRejectsUnknownMessage()
    {
        var root = Path.Combine(Path.GetTempPath(), $"chorus-thinking-http-{Guid.NewGuid():N}");
        await using var app = ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], root);
        try
        {
            await app.StartAsync();
            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            using var client = new HttpClient { BaseAddress = new Uri(addresses.Addresses.Single()) };
            var settings = await client.GetFromJsonAsync<AppSettings>("/api/settings");
            Assert.NotNull(settings);
            Assert.True(settings.AutoTranslateThinking);
            Assert.Equal(ThinkingTranslationProviders.Bing, settings.ThinkingTranslationProvider);

            settings.AutoTranslateThinking = false;
            settings.ThinkingTranslationProvider = ThinkingTranslationProviders.Agent;
            settings.ThinkingTranslationAgentId = "codex";
            settings.ThinkingTranslationModel = "gpt-5";
            using var saved = await client.PutAsJsonAsync("/api/settings", settings);
            saved.EnsureSuccessStatusCode();
            var reloaded = await client.GetFromJsonAsync<AppSettings>("/api/settings");
            Assert.NotNull(reloaded);
            Assert.False(reloaded.AutoTranslateThinking);
            Assert.Equal(ThinkingTranslationProviders.Agent, reloaded.ThinkingTranslationProvider);
            Assert.Equal("codex", reloaded.ThinkingTranslationAgentId);
            Assert.Equal("gpt-5", reloaded.ThinkingTranslationModel);

            using var missing = await client.PostAsJsonAsync("/api/conversations/none/messages/123/translate-thinking",
                new ThinkingTranslationRequest([new ThinkingRange(0, 1)]));
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        }
        finally
        {
            try { await app.StopAsync(); }
            catch (InvalidOperationException) { }
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
