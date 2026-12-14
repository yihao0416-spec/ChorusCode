using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentCollab.Server;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace AgentCollab.Tests;

public sealed class ModelProviderRoutingTests
{
    [Fact]
    public void RouteEncodeParseAndFormatDisplayWork()
    {
        var route = ModelProviderRouting.EncodeRoute("relay_1", "gpt-5.4");
        Assert.Equal("relay::relay_1::gpt-5.4", route);

        Assert.True(ModelProviderRouting.TryParseRoute(route, out var pid, out var mid));
        Assert.Equal("relay_1", pid);
        Assert.Equal("gpt-5.4", mid);

        Assert.False(ModelProviderRouting.TryParseRoute("gpt-5.4", out _, out _));
        Assert.False(ModelProviderRouting.TryParseRoute("relay::missingmodel", out _, out _));
        Assert.False(ModelProviderRouting.TryParseRoute("relay::::gpt-5.4", out _, out _));

        var provider = new AgentConfig
        {
            Id = "relay_1",
            Name = "MyOpenAI",
            Driver = AgentDriverType.OpenAiCompatible
        };
        Assert.Equal("gpt-5.4 · MyOpenAI", ModelProviderRouting.FormatDisplayModel(route, id => id == "relay_1" ? provider : null));
        Assert.Equal("gpt-5.4", ModelProviderRouting.FormatDisplayModel(route, _ => null));
        Assert.Null(ModelProviderRouting.FormatDisplayModel("plain-model", _ => provider));
    }

    [Theory]
    [InlineData("codex", AgentDriverType.Codex, ModelProviderProtocols.OpenAiResponses, true)]
    [InlineData("codex", AgentDriverType.Codex, ModelProviderProtocols.OpenAiCompletions, true)]
    [InlineData("codex", AgentDriverType.Codex, ModelProviderProtocols.AnthropicMessages, false)]
    [InlineData("claude", AgentDriverType.Claude, ModelProviderProtocols.AnthropicMessages, true)]
    [InlineData("claude", AgentDriverType.Claude, ModelProviderProtocols.OpenAiCompletions, false)]
    [InlineData("claude", AgentDriverType.Claude, ModelProviderProtocols.Gemini, false)]
    [InlineData("deepseek-harness", AgentDriverType.Acp, ModelProviderProtocols.OpenAiResponses, true)]
    [InlineData("deepseek-harness", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, true)]
    [InlineData("deepseek-harness", AgentDriverType.Acp, ModelProviderProtocols.AnthropicMessages, true)]
    [InlineData("deepseek-harness", AgentDriverType.Acp, ModelProviderProtocols.Gemini, false)]
    [InlineData("opencode", AgentDriverType.OpenCode, ModelProviderProtocols.OpenAiResponses, true)]
    [InlineData("opencode", AgentDriverType.OpenCode, ModelProviderProtocols.AnthropicMessages, true)]
    [InlineData("kimi", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, true)]
    [InlineData("kimi", AgentDriverType.Acp, ModelProviderProtocols.AnthropicMessages, true)]
    [InlineData("codebuddy", AgentDriverType.Acp, ModelProviderProtocols.AnthropicMessages, true)]
    [InlineData("codebuddy", AgentDriverType.Acp, ModelProviderProtocols.OpenAiResponses, false)]
    [InlineData("codely", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, true)]
    [InlineData("grok", AgentDriverType.Acp, ModelProviderProtocols.OpenAiResponses, true)]
    [InlineData("qoder", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, true)]
    [InlineData("qoder_cn", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, true)]
    [InlineData("qwen", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, true)]
    [InlineData("gemini", AgentDriverType.StreamJson, ModelProviderProtocols.Gemini, true)]
    [InlineData("gemini", AgentDriverType.StreamJson, ModelProviderProtocols.OpenAiCompletions, false)]
    [InlineData("antigravity", AgentDriverType.Acp, ModelProviderProtocols.Gemini, true)]
    [InlineData("copilot", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, false)]
    [InlineData("cursor", AgentDriverType.Acp, ModelProviderProtocols.OpenAiCompletions, false)]
    [InlineData("custom-cli", AgentDriverType.StreamJson, ModelProviderProtocols.AnthropicMessages, true)]
    [InlineData("relay_1", AgentDriverType.OpenAiCompatible, ModelProviderProtocols.OpenAiCompletions, false)]
    public void CompatibilityMatrixMatchesExpectedProtocols(string id, AgentDriverType driver, string protocol, bool expected)
    {
        var agent = new AgentConfig { Id = id, Name = id, Driver = driver };
        Assert.Equal(expected, ModelProviderRouting.IsProtocolSupported(agent, protocol));
    }

    [Fact]
    public void EndpointNormalizationHandlesAllProtocolsAndV1Suffix()
    {
        Assert.True(ModelProviderRouting.TryNormalizeEndpoints("https://api.example.com", ModelProviderProtocols.OpenAiResponses, out var oaiBase, out var oaiModels, out var oaiTest));
        Assert.Equal("https://api.example.com/v1", oaiBase);
        Assert.Contains(oaiModels, u => u.AbsoluteUri == "https://api.example.com/v1/models");
        Assert.Equal("https://api.example.com/v1/responses", oaiTest.AbsoluteUri);

        Assert.True(ModelProviderRouting.TryNormalizeEndpoints("https://api.example.com/v1/messages", ModelProviderProtocols.AnthropicMessages, out var antBase, out var antModels, out var antTest));
        Assert.Equal("https://api.example.com", antBase);
        Assert.Contains(antModels, u => u.AbsoluteUri == "https://api.example.com/v1/models");
        Assert.Equal("https://api.example.com/v1/messages", antTest.AbsoluteUri);

        Assert.True(ModelProviderRouting.TryNormalizeEndpoints("https://generativelanguage.googleapis.com/v1beta/models", ModelProviderProtocols.Gemini, out var gemBase, out var gemModels, out var gemTest));
        Assert.Equal("https://generativelanguage.googleapis.com", gemBase);
        Assert.Contains(gemModels, u => u.AbsoluteUri == "https://generativelanguage.googleapis.com/v1beta/models");
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models", gemTest.AbsoluteUri);

        Assert.Equal("https://api.example.com/v1", ModelProviderRouting.EnsureV1Suffix("https://api.example.com"));
        Assert.Equal("https://api.example.com/v1", ModelProviderRouting.EnsureV1Suffix("https://api.example.com/v1/"));
    }

    [Fact]
    public void DriverInjectionWiresCodexClaudeOpenCodeDeepSeekAndGeminiCleanly()
    {
        // 1. Codex with openai-responses and openai-completions
        var codexResponses = new AgentConfig
        {
            Id = "codex",
            Name = "Codex CLI",
            Driver = AgentDriverType.Codex,
            DefaultModel = "gpt-5.4",
            BorrowedProvider = new BorrowedModelProvider("p1", "OpenRouter", ModelProviderProtocols.OpenAiResponses, "https://openrouter.ai/api/v1", "sk-codex-borrowed", "gpt-5.4")
        };
        var codexArgs = CodexCliDriver.BuildArgs(new AgentRunRequest("c1", codexResponses, "hi", ".", null, CancellationToken.None, PermissionPolicies.Auto));
        Assert.Contains("model_provider=\"chorus_provider\"", codexArgs);
        Assert.Contains("model_providers.chorus_provider.wire_api=\"responses\"", codexArgs);
        Assert.Contains("model_providers.chorus_provider.env_key=\"CHORUS_PROVIDER_API_KEY\"", codexArgs);
        Assert.Contains("https://openrouter.ai/api/v1", string.Join(" ", codexArgs));
        var codexEnv = CliProcessHelper.BuildAgentEnvironment(codexResponses);
        Assert.Equal("sk-codex-borrowed", codexEnv["CHORUS_PROVIDER_API_KEY"]);
        Assert.Equal("https://openrouter.ai/api/v1", codexEnv["OPENAI_BASE_URL"]);

        var codexChat = codexResponses.Clone();
        codexChat.BorrowedProvider = codexResponses.BorrowedProvider with { Protocol = ModelProviderProtocols.OpenAiCompletions };
        var codexChatArgs = CodexCliDriver.BuildArgs(new AgentRunRequest("c1", codexChat, "hi", ".", null, CancellationToken.None, PermissionPolicies.Auto));
        Assert.Contains("model_providers.chorus_provider.wire_api=\"chat\"", codexChatArgs);

        // 2. Claude with anthropic-messages
        var claude = new AgentConfig
        {
            Id = "claude",
            Name = "Claude Code",
            Driver = AgentDriverType.Claude,
            DefaultModel = "claude-sonnet-4-6",
            BorrowedProvider = new BorrowedModelProvider("p2", "AnthropicRelay", ModelProviderProtocols.AnthropicMessages, "https://ant.example.com", "sk-ant-borrowed", "claude-sonnet-4-6")
        };
        var claudeArgs = ClaudeCliDriver.BuildArgs(new AgentRunRequest("c2", claude, "hi", ".", null, CancellationToken.None, PermissionPolicies.Auto));
        Assert.Contains("--model", claudeArgs);
        Assert.Contains("claude-sonnet-4-6", claudeArgs);
        var claudeEnv = CliProcessHelper.BuildAgentEnvironment(claude);
        Assert.Equal("https://ant.example.com", claudeEnv["ANTHROPIC_BASE_URL"]);
        Assert.Equal("sk-ant-borrowed", claudeEnv["ANTHROPIC_AUTH_TOKEN"]);
        Assert.Equal("claude-sonnet-4-6", claudeEnv["ANTHROPIC_MODEL"]);

        // 3. OpenCode with anthropic-messages (/v1 + OPENCODE_CONFIG_CONTENT) & openai-completions
        var openCodeAnt = new AgentConfig
        {
            Id = "opencode",
            Name = "OpenCode",
            Driver = AgentDriverType.OpenCode,
            DefaultModel = "claude-opus-4-6",
            BorrowedProvider = new BorrowedModelProvider("p2", "AnthropicRelay", ModelProviderProtocols.AnthropicMessages, "https://ant.example.com", "sk-oc-borrowed", "claude-opus-4-6")
        };
        var ocArgs = OpenCodeCliDriver.BuildArgs(new AgentRunRequest("c3", openCodeAnt, "hi", ".", null, CancellationToken.None, PermissionPolicies.Auto), out _);
        Assert.Contains("chorus_provider/claude-opus-4-6", ocArgs);
        var ocEnv = CliProcessHelper.BuildAgentEnvironment(openCodeAnt);
        var ocCfg = JsonDocument.Parse(ocEnv["OPENCODE_CONFIG_CONTENT"]).RootElement;
        var providerNode = ocCfg.GetProperty("provider").GetProperty("chorus_provider");
        Assert.Equal("@ai-sdk/anthropic", providerNode.GetProperty("npm").GetString());
        Assert.Equal("https://ant.example.com/v1", providerNode.GetProperty("options").GetProperty("baseURL").GetString());

        // 4. DeepSeek Harness borrowed provider overlay + isolated env
        var dsh = new AgentConfig
        {
            Id = DeepSeekHarness.Id,
            Name = "DeepSeek Harness",
            Driver = AgentDriverType.Acp,
            DefaultModel = "gpt-5.4",
            BorrowedProvider = new BorrowedModelProvider("p1", "OneAPI", ModelProviderProtocols.OpenAiResponses, "https://oneapi.example.com/v1", "sk-dsh-borrowed", "gpt-5.4")
        };
        var dshEnv = CliProcessHelper.BuildAgentEnvironment(dsh);
        Assert.Equal("sk-dsh-borrowed", dshEnv["CHORUS_PROVIDER_API_KEY"]);
        Assert.False(dshEnv.ContainsKey(DeepSeekHarness.ApiKeyEnvVar));
        Assert.False(dshEnv.ContainsKey(DeepSeekHarness.BaseUrlEnvVar));
        var patchPath = DeepSeekHarness.TryCreateBorrowedProviderOverlayPatch(dsh.BorrowedProvider);
        Assert.NotNull(patchPath);
        try
        {
            var yaml = File.ReadAllText(patchPath);
            Assert.Contains("id: llm-pi-ai", yaml);
            Assert.Contains("chorus-provider:", yaml);
            Assert.Contains("apiKeyEnv: \"CHORUS_PROVIDER_API_KEY\"", yaml);
            Assert.Contains("api: \"openai-responses\"", yaml);
            Assert.Contains("gpt-5.4", yaml);
        }
        finally
        {
            File.Delete(patchPath);
        }

        // 5. Gemini CLI env injection
        var gemini = new AgentConfig
        {
            Id = "gemini",
            Name = "Gemini CLI",
            Driver = AgentDriverType.StreamJson,
            DefaultModel = "gemini-2.5-pro",
            BorrowedProvider = new BorrowedModelProvider("p3", "GeminiRelay", ModelProviderProtocols.Gemini, "https://gem.example.com", "sk-gem-borrowed", "gemini-2.5-pro")
        };
        var gemEnv = CliProcessHelper.BuildAgentEnvironment(gemini);
        Assert.Equal("https://gem.example.com", gemEnv["GOOGLE_GEMINI_BASE_URL"]);
        Assert.Equal("sk-gem-borrowed", gemEnv["GEMINI_API_KEY"]);
    }

    [Fact]
    public async Task DatabasePersistsProtocolHttpRejectsStandaloneProviderAndRedactsBorrowedKey()
    {
        var dir = Directory.CreateTempSubdirectory("chorus-provider-routing-").FullName;
        var ws = Directory.CreateDirectory(Path.Combine(dir, "ws")).FullName;
        await using var app = ServerHost.CreateWebApplication(["--urls", "http://127.0.0.1:0"], dataDirectory: dir);
        var db = app.Services.GetRequiredService<AppDatabase>();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First()) };
        try
        {
            // Persist provider with anthropic-messages protocol
            var createProvider = await http.PostAsJsonAsync("/api/agents", new
            {
                name = "AnthropicRelay",
                driver = "OpenAiCompatible",
                protocol = "anthropic-messages",
                customBaseUrl = "https://ant.example.com/v1",
                customApiKey = "sk-borrowed-secret-998877",
                defaultModel = "claude-sonnet-4-6",
                enabled = true
            });
            createProvider.EnsureSuccessStatusCode();
            var createdJson = JsonDocument.Parse(await createProvider.Content.ReadAsStringAsync()).RootElement;
            var providerId = createdJson.GetProperty("id").GetString()!;
            Assert.Equal("anthropic-messages", createdJson.GetProperty("protocol").GetString());
            Assert.Equal("anthropic-messages", db.GetAgent(providerId)!.Protocol);

            // Seed executable CLI agents (Claude compatible with anthropic-messages, Codex incompatible)
            db.UpsertAgent(new AgentConfig { Id = "claude", Name = "Claude Code", Handle = "claude", Driver = AgentDriverType.Claude, Installed = true, Enabled = true });
            db.UpsertAgent(new AgentConfig { Id = "codex", Name = "Codex CLI", Handle = "codex", Driver = AgentDriverType.Codex, Installed = true, Enabled = true });

            // Option A: Creating a room with a Model Provider as a member must be rejected with 400
            var rejectRoom = await http.PostAsJsonAsync("/api/conversations", new
            {
                title = "bad room",
                kind = "direct",
                workspacePath = ws,
                members = new[] { new { agentId = providerId, rolePrompt = "", isModerator = false, modelOverride = "" } }
            });
            Assert.Equal(HttpStatusCode.BadRequest, rejectRoom.StatusCode);

            // ResolveEffectiveAgent resolves compatible Claude + redacts borrowed key
            var route = ModelProviderRouting.EncodeRoute(providerId, "claude-sonnet-4-6");
            var claudeEffective = ModelProviderRouting.ResolveEffectiveAgent(db.GetAgent("claude")!, route, db.GetAgent, out var claudeErr, out var dispModel);
            Assert.Null(claudeErr);
            Assert.NotNull(claudeEffective);
            Assert.Equal("claude-sonnet-4-6 · AnthropicRelay", dispModel);
            Assert.Equal("sk-borrowed-secret-998877", claudeEffective.CustomApiKey);
            var redactor = CredentialRedactor.For(claudeEffective);
            Assert.DoesNotContain("sk-borrowed-secret-998877", redactor.Redact("error key=sk-borrowed-secret-998877"));

            // ResolveEffectiveAgent rejects incompatible Codex + anthropic-messages provider
            var codexEffective = ModelProviderRouting.ResolveEffectiveAgent(db.GetAgent("codex")!, route, db.GetAgent, out var codexErr, out _);
            Assert.Null(codexEffective);
            Assert.Contains("不支持", codexErr);
        }
        finally
        {
            await app.StopAsync();
            SqliteConnection.ClearPool(new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = db.DbPath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared
            }.ToString()));
            Directory.Delete(dir, recursive: true);
        }
    }
}
