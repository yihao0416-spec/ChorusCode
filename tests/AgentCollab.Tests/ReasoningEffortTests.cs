using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class ReasoningEffortTests
{
    [Theory]
    [InlineData("auto", new[] { "low", "medium", "high", "xhigh" }, null, false, false)]
    [InlineData("max", new[] { "low", "medium", "high", "xhigh" }, "xhigh", true, false)]
    [InlineData("max", new[] { "low", "medium", "high" }, "high", true, false)]
    [InlineData("medium", new[] { "low", "high", "max" }, "low", true, false)]
    [InlineData("minimal", new[] { "low", "high", "max" }, "low", true, false)]
    [InlineData("xhigh", new[] { "low", "medium", "high", "xhigh", "max", "ultra" }, "xhigh", false, false)]
    [InlineData("ultra", new[] { "low", "high", "max" }, "max", true, false)]
    [InlineData("high", new string[0], null, false, true)]
    public void ResolveForSupported_AdaptsAndDegradesPredictably(
        string requested,
        string[] supported,
        string? expectedResolved,
        bool expectedDegraded,
        bool expectedUnsupported)
    {
        var (resolved, degraded, unsupported) = ReasoningEfforts.ResolveForSupported(requested, supported);
        Assert.Equal(expectedResolved, resolved);
        Assert.Equal(expectedDegraded, degraded);
        Assert.Equal(expectedUnsupported, unsupported);
    }

    [Fact]
    public void ParseCodexModelsJson_ExtractsSupportedReasoningLevels()
    {
        const string json = """
        {
          "models": [
            {
              "slug": "auto/gpt-6.1-sol",
              "display_name": "GPT-6.1 Sol",
              "supported_reasoning_levels": [
                { "effort": "low" },
                { "effort": "medium" },
                { "effort": "high" },
                { "effort": "xhigh" },
                { "effort": "max" },
                { "effort": "ultra" }
              ]
            },
            {
              "slug": "agent2api/qwen3.8-max",
              "display_name": "Qwen 3.8 Max",
              "supported_reasoning_levels": [
                { "effort": "low" },
                { "effort": "medium" },
                { "effort": "xhigh" }
              ]
            }
          ]
        }
        """;

        var list = CliModelDiscoveryService.ParseCodexModelsJson(json);
        Assert.Equal(2, list.Count);
        Assert.Equal(["low", "medium", "high", "xhigh", "max", "ultra"], list[0].SupportedEfforts);
        Assert.Equal(["low", "medium", "xhigh"], list[1].SupportedEfforts);
    }

    [Fact]
    public void Drivers_InjectAdaptiveReasoningEffortFlags()
    {
        // 1. Codex degrades high -> medium when model only supports [low, medium, xhigh]
        var codex = new AgentConfig
        {
            Id = "codex",
            Driver = AgentDriverType.Codex,
            CommandPath = "codex.cmd",
            DefaultModel = "agent2api/qwen3.8-max",
            AvailableModels = [new("agent2api/qwen3.8-max", "qwen3.8-max", "codex-catalog", SupportedEfforts: ["low", "medium", "xhigh"])]
        };
        var codexArgs = CodexCliDriver.BuildArgs(new AgentRunRequest("c1", codex, "hi", @"E:\ws", null, CancellationToken.None, ReasoningEffort: "high"));
        Assert.Contains("model_reasoning_effort=medium", codexArgs);

        // 2. Explicit model limits take precedence over the Claude CLI defaults.
        var claudeSonnet = new AgentConfig
        {
            Id = "claude", Driver = AgentDriverType.Claude, CommandPath = "claude.exe", DefaultModel = "claude-sonnet-4-5",
            AvailableModels = [new("claude-sonnet-4-5", "Sonnet", "catalog", SupportedEfforts: ["low", "medium", "high"])]
        };
        var claudeArgs = ClaudeCliDriver.BuildArgs(new AgentRunRequest("c1", claudeSonnet, "hi", @"E:\ws", null, CancellationToken.None, ReasoningEffort: "max"));
        var effIdx = claudeArgs.IndexOf("--effort");
        Assert.True(effIdx >= 0);
        Assert.Equal("high", claudeArgs[effIdx + 1]);

        // 3. Antigravity swaps suffixed model variant AND passes --effort
        var agy = new AgentConfig
        {
            Id = "antigravity",
            Driver = AgentDriverType.StreamJson,
            CommandPath = "agy.cmd",
            DefaultModel = "gemini-4-neon-high",
            AvailableModels =
            [
                new("gemini-4-neon-low", "Low", "agy-cli"),
                new("gemini-4-neon-medium", "Medium", "agy-cli"),
                new("gemini-4-neon-high", "High", "agy-cli"),
                new("gemini-4-neon-xhigh", "XHigh", "agy-cli")
            ]
        };
        var agyArgs = GenericStreamJsonDriver.BuildArgs(new AgentRunRequest("c1", agy, "hi", @"E:\ws", null, CancellationToken.None, ReasoningEffort: "max"));
        Assert.Equal("gemini-4-neon-xhigh", agyArgs[agyArgs.IndexOf("--model") + 1]);
        Assert.Equal("xhigh", agyArgs[agyArgs.IndexOf("--effort") + 1]);

        agy.AvailableModels.Add(new("gemini-4-neon-max", "Max", "agy-cli"));
        var maxArgs = GenericStreamJsonDriver.BuildArgs(new AgentRunRequest("c1", agy, "hi", @"E:\ws", null, CancellationToken.None, ReasoningEffort: "max"));
        Assert.Equal("gemini-4-neon-max", maxArgs[maxArgs.IndexOf("--model") + 1]);
        Assert.Equal("max", maxArgs[maxArgs.IndexOf("--effort") + 1]);
    }

    [Fact]
    public void ReasoningRetryRespectsTheEffectiveModelAndItsLowestEffort()
    {
        var agent = new AgentConfig { Id = "claude", Driver = AgentDriverType.Claude, DefaultModel = "custom" };
        Assert.Equal("low", ReasoningEffortResolver.LowerEffortForRetry(agent, "medium"));
        agent.AvailableModels = [new("custom", "Custom", "catalog", SupportedEfforts: ["xhigh", "high"])];
        Assert.Equal("high", ReasoningEffortResolver.LowerEffortForRetry(agent, "max"));
        Assert.Null(ReasoningEffortResolver.LowerEffortForRetry(agent, "medium"));
        Assert.Null(ReasoningEffortResolver.LowerEffortForRetry(agent, "auto"));
        var agy = new AgentConfig
        {
            Id = "antigravity", Driver = AgentDriverType.StreamJson, DefaultModel = "gemini-low",
            AvailableModels = [new("gemini-low", "Low", "agy-cli"), new("gemini-max", "Max", "agy-cli")]
        };
        Assert.Null(ReasoningEffortResolver.LowerEffortForRetry(agy, "auto"));
        Assert.Equal("low", ReasoningEffortResolver.LowerEffortForRetry(agy, "max"));
    }

    [Fact]
    public void CatalogKeepsEffortLevelsWhenTheDefaultIsDiscoveredFirst()
    {
        var models = CliModelDiscoveryService.ParseCodexModelsJson("""
            {"models":[{"slug":"custom","supported_reasoning_levels":["high",{"effort":"max"}]},
                       {"slug":"other","supported_reasoning_levels":[{"effort":"xhigh"}]}]}
            """);
        Assert.Equal(2, models.Count);
        var options = CliModelDiscoveryService.MergeModelOptions("custom", [new("custom", "Custom", "settings"), .. models]);
        Assert.True(options[0].IsCliDefault);
        Assert.Equal("Custom", options[0].Label);
        Assert.Equal(["high", "max"], options[0].SupportedEfforts);
        var codex = new AgentConfig { Id = "codex", Driver = AgentDriverType.Codex, DefaultModel = "custom", AvailableModels = options };
        var args = CodexCliDriver.BuildArgs(new AgentRunRequest("room", codex, "hi", "work", null, CancellationToken.None, ReasoningEffort: "max"));
        Assert.Contains("model_reasoning_effort=max", args);
    }

    [Theory]
    [InlineData("", "max")]
    [InlineData("custom-model", "max")]
    [InlineData("opus", "xhigh")]
    public void ClaudePassesTheSelectedCliEffort(string model, string effort)
    {
        var agent = new AgentConfig { Id = "claude", Driver = AgentDriverType.Claude, DefaultModel = model };
        var args = ClaudeCliDriver.BuildArgs(new AgentRunRequest("room", agent, "hi", "work", null, CancellationToken.None, ReasoningEffort: effort));
        Assert.Contains("--effort", args);
        Assert.Equal(effort, args[args.IndexOf("--effort") + 1]);
    }

    [Fact]
    public void BorrowedClaudeModelUsesTheProvidersLimitsAndRememberedEffort()
    {
        var agent = new AgentConfig { Id = "claude", Driver = AgentDriverType.Claude };
        var provider = new AgentConfig
        {
            Id = "relay1", Driver = AgentDriverType.OpenAiCompatible, Enabled = true, Protocol = "anthropic-messages",
            CustomBaseUrl = "https://example.com", AvailableModels = [new("custom", "Custom", "catalog", SupportedEfforts: ["high", "xhigh"])]
        };
        const string route = "relay::relay1::custom";
        var target = ModelProviderRouting.ResolveEffectiveAgent(agent, route, _ => provider, out var error, out _);
        Assert.Null(error);
        Assert.NotNull(target);
        var settings = new AppSettings { ModelDefaultEfforts = new() { ["claude::" + route] = "max" } };
        var effort = ReasoningEffortResolver.ResolveEffectiveRequestedEffort(settings, target, null);
        Assert.Equal("max", effort);
        Assert.Equal("xhigh", ReasoningEffortResolver.ResolveForAgent(target, effort).EffortFlag);
    }

    [Fact]
    public void CodexParseLine_EmitsLivePhaseOnReasoningAndFileChangeStarted()
    {
        var ev1 = CodexCliDriver.ParseLine("""{"type":"item.started","item":{"id":"i1","type":"reasoning"}}""");
        var phaseEvt = Assert.Single(ev1);
        Assert.Equal(AgentEventKind.Phase, phaseEvt.Kind);
        Assert.Equal("thinking", phaseEvt.Text);

        var ev2 = CodexCliDriver.ParseLine("""{"type":"item.started","item":{"id":"i2","type":"file_change","changes":[{"path":"Foo.cs","kind":"update"}]}}""");
        var callEvt = Assert.Single(ev2);
        Assert.Equal(AgentEventKind.ToolCall, callEvt.Kind);
        Assert.Equal("file_change", callEvt.ToolName);
        Assert.Contains("Foo.cs", callEvt.ToolInput);
    }

    [Fact]
    public void ResolveEffectiveRequestedEffort_AppliesGlobalMemberAndModelDefaultPriority()
    {
        var agent = new AgentConfig
        {
            Id = "codex",
            Driver = AgentDriverType.Codex,
            DefaultModel = "gpt-6.2-sol-high"
        };
        var settings = new AppSettings
        {
            ReasoningEffort = ReasoningEfforts.Auto,
            ModelDefaultEfforts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["codex::gpt-6.2-sol"] = ReasoningEfforts.XHigh
            }
        };

        // 1) When global is Auto and member override is empty, falls back to ModelDefaultEfforts (matched by base model)
        Assert.Equal(ReasoningEfforts.XHigh,
            ReasoningEffortResolver.ResolveEffectiveRequestedEffort(settings, agent, ""));

        // 2) Member explicit P1 override beats remembered ModelDefaultEfforts when global is Auto
        Assert.Equal(ReasoningEfforts.Low,
            ReasoningEffortResolver.ResolveEffectiveRequestedEffort(settings, agent, ReasoningEfforts.Low));

        // 3) Global slider override != Auto beats both member and model defaults
        settings.ReasoningEffort = ReasoningEfforts.Max;
        Assert.Equal(ReasoningEfforts.Max,
            ReasoningEffortResolver.ResolveEffectiveRequestedEffort(settings, agent, ReasoningEfforts.Low));

        // 4) Returns Auto when none configured
        var emptySettings = new AppSettings();
        Assert.Equal(ReasoningEfforts.Auto,
            ReasoningEffortResolver.ResolveEffectiveRequestedEffort(emptySettings, agent, ""));
    }

    [Fact]
    public void AppDatabase_PersistsMemberEffortOverrideAndModelDefaultEfforts()
    {
        var root = Directory.CreateTempSubdirectory("chorus-effort-db-").FullName;
        try
        {
            var db = new AppDatabase(root);
            db.UpsertAgent(new AgentConfig
            {
                Id = "claude",
                Name = "Claude Code",
                Handle = "claude",
                Driver = AgentDriverType.Claude,
                Enabled = true,
                Installed = true
            });
            db.InsertConversation(new Conversation
            {
                Id = "conv_eff",
                Title = "Effort Test",
                Kind = ConversationKinds.Direct,
                WorkspacePath = root,
                CreatedAt = "2026-12-08T00:00:00Z",
                UpdatedAt = "2026-12-08T00:00:00Z"
            });
            db.UpsertMember(new ConversationMember
            {
                Id = "mem_eff",
                ConversationId = "conv_eff",
                AgentId = "claude",
                ModelOverride = "claude-opus-5-5",
                ReasoningEffortOverride = ReasoningEfforts.Max
            });

            var loadedMember = db.GetMember("mem_eff");
            Assert.NotNull(loadedMember);
            Assert.Equal(ReasoningEfforts.Max, loadedMember!.ReasoningEffortOverride);

            db.UpdateMemberRuntime("mem_eff", reasoningEffortOverride: ReasoningEfforts.Medium);
            Assert.Equal(ReasoningEfforts.Medium, db.GetMember("mem_eff")!.ReasoningEffortOverride);

            var saved = db.SaveAppSettings(new AppSettings
            {
                ReasoningEffort = ReasoningEfforts.Auto,
                ModelDefaultEfforts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["claude::claude-opus-5-5"] = ReasoningEfforts.Max,
                    ["ignored::auto"] = ReasoningEfforts.Auto
                }
            });
            var reloaded = db.GetAppSettings();
            Assert.Single(reloaded.ModelDefaultEfforts);
            Assert.Equal(ReasoningEfforts.Max, reloaded.ModelDefaultEfforts["claude::claude-opus-5-5"]);
            Assert.Equal(saved.ModelDefaultEfforts["claude::claude-opus-5-5"], reloaded.ModelDefaultEfforts["claude::claude-opus-5-5"]);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
