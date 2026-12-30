using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public class CliLifecycleTests
{
    [Fact]
    public void CliCatalog_Contains15BuiltInAgentsAndEnrichesMetadata()
    {
        Assert.Equal(15, CliCatalog.All.Count);
        Assert.NotNull(CliCatalog.Find("claude"));
        Assert.NotNull(CliCatalog.Find("antigravity"));
        var harness = Assert.IsType<CliCatalogEntry>(CliCatalog.Find("deepseek-harness"));
        Assert.Equal(AgentDriverType.Acp, harness.Driver);
        Assert.Equal(new[] { "--profile", "acp" }, harness.DefaultArgs);
        Assert.False(harness.SupportsNativeLogin);

        var cfg = new AgentConfig { Id = "claude", CommandPath = "claude" };
        CliCatalog.Enrich(cfg);

        Assert.Contains("@anthropic-ai/claude-code", cfg.InstallCommand);
        Assert.Equal("ANTHROPIC_BASE_URL", cfg.BaseUrlEnvVar);
        Assert.Equal("ANTHROPIC_AUTH_TOKEN", cfg.ApiKeyEnvVar);
        Assert.True(cfg.SupportsNativeLogin);
    }

    [Fact]
    public void BuildAgentEnvironment_MapsDirectCredentialsWithoutAnyProxy()
    {
        // Claude with custom direct BaseURL -> ANTHROPIC_BASE_URL + ANTHROPIC_AUTH_TOKEN + ANTHROPIC_MODEL
        var claudeCustom = new AgentConfig
        {
            Id = "claude",
            Driver = AgentDriverType.Claude,
            DefaultModel = "deepseek-chat",
            CustomBaseUrl = "https://api.deepseek.com/anthropic",
            CustomApiKey = "sk-ds-123",
            EnvVars = new Dictionary<string, string> { ["CUSTOM_FLAG"] = "1" }
        };
        var env1 = CliProcessHelper.BuildAgentEnvironment(claudeCustom);
        Assert.Equal("https://api.deepseek.com/anthropic", env1["ANTHROPIC_BASE_URL"]);
        Assert.Equal("sk-ds-123", env1["ANTHROPIC_AUTH_TOKEN"]);
        Assert.Equal("deepseek-chat", env1["ANTHROPIC_MODEL"]);
        Assert.Equal("1", env1["CUSTOM_FLAG"]);
        Assert.DoesNotContain(env1.Keys, k => k.Contains("PROXY", StringComparison.OrdinalIgnoreCase));

        // Claude with official API key and no BaseURL -> ANTHROPIC_API_KEY
        var claudeOfficial = new AgentConfig
        {
            Id = "claude",
            Driver = AgentDriverType.Claude,
            CustomApiKey = "sk-ant-999"
        };
        var env2 = CliProcessHelper.BuildAgentEnvironment(claudeOfficial);
        Assert.Equal("sk-ant-999", env2["ANTHROPIC_API_KEY"]);
        Assert.False(env2.ContainsKey("ANTHROPIC_AUTH_TOKEN"));

        // Codex with direct BaseURL & API Key
        var codex = new AgentConfig
        {
            Id = "codex",
            Driver = AgentDriverType.Codex,
            CustomBaseUrl = "https://my-direct-llm.example/v1",
            CustomApiKey = "sk-codex"
        };
        var env3 = CliProcessHelper.BuildAgentEnvironment(codex);
        Assert.Equal("https://my-direct-llm.example/v1", env3["OPENAI_BASE_URL"]);
        Assert.Equal("sk-codex", env3["OPENAI_API_KEY"]);
    }

    [Fact]
    public void AppDatabase_PersistsDirectOverridesAndAuthStatus()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-authdb-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);
            db.UpsertAgent(new AgentConfig
            {
                Id = "claude",
                Name = "Claude Code",
                Handle = "claude",
                Driver = AgentDriverType.Claude,
                CommandPath = "claude",
                AuthStatus = "custom_api",
                AuthSummary = "自定义模型直连（免登录）",
                CustomBaseUrl = "https://openrouter.ai/api",
                CustomApiKey = "sk-or-test",
                EnvVars = new Dictionary<string, string> { ["FOO"] = "BAR" },
                CliDefaultModel = "claude-sonnet-4-5",
                AvailableModels = [new AgentModelOption("claude-sonnet-4-5", "Claude Sonnet 4.5", "claude", true)]
            });

            var loaded = db.GetAgent("claude");
            Assert.NotNull(loaded);
            Assert.Equal("custom_api", loaded!.AuthStatus);
            Assert.Equal("https://openrouter.ai/api", loaded.CustomBaseUrl);
            Assert.Equal("sk-or-test", loaded.CustomApiKey);
            Assert.Equal("BAR", loaded.EnvVars["FOO"]);
            Assert.Equal("ANTHROPIC_BASE_URL", loaded.BaseUrlEnvVar);
            Assert.Equal("claude-sonnet-4-5", loaded.CliDefaultModel);
            Assert.Single(loaded.AvailableModels);
            Assert.True(loaded.AvailableModels[0].IsCliDefault);
        }
        finally
        {
            if (Directory.Exists(data))
            {
                try { Directory.Delete(data, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void ProviderDiscovery_AuthStatusParsers_ParseRealCliOutputs()
    {
        var claudeOut = "Claude Code ignored certificate warning\n{\n  \"loggedIn\": true,\n  \"authMethod\": \"oauth_token\"\n}";
        var (cs, csum) = ProviderDiscoveryService.ParseClaudeAuthStatus(0, claudeOut);
        Assert.Equal("logged_in", cs);
        Assert.Contains("oauth_token", csum);

        var (codexS, _) = ProviderDiscoveryService.ParseCodexAuthStatus(0, "Logged in using ChatGPT");
        Assert.Equal("logged_in", codexS);

        var ocOut = "Credentials ~\\.local\\share\\opencode\\auth.json\n•  DeepSeek api\n•  OpenCode Go api\n—  2 credentials";
        var (ocS, ocSum) = ProviderDiscoveryService.ParseOpenCodeAuthList(0, ocOut);
        Assert.Equal("logged_in", ocS);
        Assert.Contains("2 个供应商", ocSum);

        var (qS, _) = ProviderDiscoveryService.ParseQoderStatus(0, "Version: 1.0.18\nAccount: Not logged in");
        Assert.Equal("logged_out", qS);
    }

    [Fact]
    public void AntigravityAgy_Catalog_BuildArgs_AndStreamJsonParsing_MatchOfficialProtocol()
    {
        var entry = CliCatalog.Find("antigravity");
        Assert.NotNull(entry);
        Assert.Equal(AgentDriverType.StreamJson, entry!.Driver);
        Assert.Equal("irm https://antigravity.google/cli/install.ps1 | iex", entry.InstallCommand);
        Assert.Equal("GOOGLE_GEMINI_BASE_URL", entry.BaseUrlEnvVar);
        Assert.Equal("GEMINI_API_KEY", entry.ApiKeyEnvVar);

        var agyAgent = new AgentConfig
        {
            Id = "antigravity",
            Name = "Antigravity (AGY)",
            Handle = "agy",
            Driver = AgentDriverType.StreamJson,
            CommandPath = @"C:\Users\demo\AppData\Local\agy\bin\agy.exe",
            DefaultModel = "gemini-3.6-flash"
        };
        var req = new AgentRunRequest("c1", agyAgent, "hi", ".", "conv-prev-1", CancellationToken.None, PermissionPolicies.Auto);
        var args = GenericStreamJsonDriver.BuildArgs(req);
        Assert.Contains("--input-format", args);
        Assert.Contains("stream-json", args);
        Assert.Contains("--output-format", args);
        Assert.Contains("--conversation", args);
        Assert.Contains("conv-prev-1", args);
        Assert.Contains("--dangerously-skip-permissions", args);
        Assert.Contains("--model", args);
        Assert.Contains("gemini-3.6-flash", args);

        bool txt = false, thk = false;
        var initEvents = GenericStreamJsonDriver.ParseLine(
            """{"event":"init","conversation_id":"agy-conv-9","init":{"cwd":".","tools":["run_command"]}}""",
            ref txt, ref thk);
        Assert.Contains(initEvents, e => e.Kind == AgentEventKind.SessionStarted && e.SessionId == "agy-conv-9");

        var toolStart = GenericStreamJsonDriver.ParseLine(
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-9","step_index":2,"state":"ACTIVE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","parameters":{"CommandLine":"dotnet test"}}}}""",
            ref txt, ref thk);
        Assert.Contains(toolStart, e => e.Kind == AgentEventKind.ToolCall && e.ToolName == "run_command" && e.ToolCallId == "agy-step-2");

        var toolDone = GenericStreamJsonDriver.ParseLine(
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-9","step_index":2,"state":"DONE","step_type":"tool","tool_name":"run_command","tool_info":{"name":"run_command","output":"ok"}}}""",
            ref txt, ref thk);
        Assert.Contains(toolDone, e => e.Kind == AgentEventKind.ToolResult && e.ToolOutput == "ok" && !e.IsError);

        var deltaEvents = GenericStreamJsonDriver.ParseLine(
            """{"event":"step_update","step_update":{"conversation_id":"agy-conv-9","step_index":3,"state":"ACTIVE","step_type":"agent_response","text_delta":"apple"}}""",
            ref txt, ref thk);
        Assert.Contains(deltaEvents, e => e.Kind == AgentEventKind.TextDelta && e.Text == "apple");
        Assert.True(txt);

        var resEvents = GenericStreamJsonDriver.ParseLine(
            """{"event":"result","result":{"conversation_id":"agy-conv-9","status":"SUCCESS","response":"apple","usage":{"input_tokens":100,"output_tokens":5}}}""",
            ref txt, ref thk);
        Assert.Contains(resEvents, e => e.Kind == AgentEventKind.TurnCompleted && e.InputTokens == 100 && e.OutputTokens == 5);
        Assert.DoesNotContain(resEvents, e => e.Kind == AgentEventKind.TextDelta);

        bool txtErr = false, thkErr = false;
        var errEvents = GenericStreamJsonDriver.ParseLine(
            """{"event":"result","result":{"status":"ERROR","error":"authentication required"}}""",
            ref txtErr, ref thkErr);
        Assert.Contains(errEvents, e => e.Kind == AgentEventKind.Error && e.Text == "authentication required");
    }

    [Fact]
    public void CliModelDiscoveryService_ParsesAllCliConfigAndOutputFormats()
    {
        var (clDef, clList) = CliModelDiscoveryService.ParseClaudeSettingsJson(
            """{"model":"claude-sonnet-4-5","modelPicker":{"recent":[{"model":"opus"}]},"env":{"ANTHROPIC_DEFAULT_HAIKU_MODEL":"haiku-custom"}}""");
        Assert.Equal("claude-sonnet-4-5", clDef);
        Assert.Contains(clList, m => m.Id == "opus");
        Assert.Contains(clList, m => m.Id == "haiku-custom");

        var (cxDef, cxCat, cxList) = CliModelDiscoveryService.ParseCodexConfigToml(
            "model = \"gpt-5-codex\"\nmodel_catalog_json = \"cat.json\"");
        Assert.Equal("gpt-5-codex", cxDef);
        Assert.Equal("cat.json", cxCat);
        Assert.Single(cxList);

        var cxModels = CliModelDiscoveryService.ParseCodexModelsJson(
            """{"models":[{"slug":"gpt-5-codex","display_name":"GPT-5 Codex"}]}""");
        Assert.Contains(cxModels, m => m.Id == "gpt-5-codex" && m.Label.Contains("GPT-5 Codex"));

        var (kDef, kList) = CliModelDiscoveryService.ParseKimiConfigToml(
            "default_model = \"kimi-k3\"\n[models.\"kimi-k3\"]\n[models.\"deepseek-v4\"]");
        Assert.Equal("kimi-k3", kDef);
        Assert.Equal(2, kList.Count);

        var ocModels = CliModelDiscoveryService.ParseOpenCodeModelsOutput("\x1B[32mopencode/big-pickle\x1B[0m\nopencode-go/kimi-k3");
        Assert.Equal(2, ocModels.Count);
        Assert.Equal("opencode/big-pickle", ocModels[0].Id);

        var (ocAuthSt, ocAuthSum) = ProviderDiscoveryService.ParseOpenCodeAuthList(
            0, "\x1B[36m•\x1B[0m  DeepSeek api\n\x1B[36m•\x1B[0m  OpenCode Go api");
        Assert.Equal("logged_in", ocAuthSt);
        Assert.Contains("2 个供应商", ocAuthSum);

        var (grDef, grList, grNotAuth) = CliModelDiscoveryService.ParseGrokModelsOutput(
            "You are not authenticated.\n\nDefault model: grok-4.6\n\nAvailable models:\n  * grok-4.6 (default)\n  - grok-4.5");
        Assert.True(grNotAuth);
        Assert.Equal("grok-4.6", grDef);
        Assert.Equal(2, grList.Count);

        var qModels = CliModelDiscoveryService.ParseQoderModelsOutput("MODEL\nAuto\nQwen3.7-Max");
        Assert.Equal(2, qModels.Count);
        Assert.Equal("Auto", qModels[0].Id);

        var (cdDef, cdList) = CliModelDiscoveryService.ParseCodelySettingsJson(
            """{"model":"glm-5.3","flashModel":"glm-5.3-flash","customModels":[{"model":"deepseek-v4"}]}""");
        Assert.Equal("glm-5.3", cdDef);
        Assert.Equal(3, cdList.Count);
    }

    [Fact]
    public void CliModelDiscoveryService_ClaudePickerUsesLabelsAndIgnoresCapabilityKeys()
    {
        const string json = """
        {
          "model": "codex666/gpt-6.3-astra",
          "modelPicker": {
            "options": [
              { "label": "GPT-6.3 Astra · codex666中转", "model": "codex666/gpt-6.3-astra" },
              { "label": "DeepSeek V4.1 Flash 1214 · Volcengine Ark", "model": "volcengine/deepseek-v4.1-flash-1214[1m]" }
            ]
          },
          "env": {
            "ANTHROPIC_DEFAULT_SONNET_MODEL": "codex666/gpt-6.3-astra",
            "ANTHROPIC_DEFAULT_OPUS_MODEL": "volcengine/deepseek-v4.1-flash-1214",
            "CLAUDE_CODE_MODEL_CAPABILITIES": "codex666/gpt-6.3-astra=1;volcengine/deepseek-v4.1-flash-1214[1m]=1;mythos-magpie-0616931701=1"
          }
        }
        """;

        var (def, models) = CliModelDiscoveryService.ParseClaudeSettingsJson(json);

        Assert.Equal("codex666/gpt-6.3-astra", def);
        Assert.Equal(2, models.Count);
        var gpt = Assert.Single(models, m => m.Id == "codex666/gpt-6.3-astra");
        Assert.Equal("GPT-6.3 Astra · codex666中转", gpt.Label);
        var deepseek = Assert.Single(models, m => m.Id == "volcengine/deepseek-v4.1-flash-1214[1m]");
        Assert.Equal("DeepSeek V4.1 Flash 1214 · Volcengine Ark", deepseek.Label);
        Assert.DoesNotContain(models, m => m.Id.StartsWith("mythos-magpie-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(models, m => m.Id == "volcengine/deepseek-v4.1-flash-1214");
    }

    [Fact]
    public void CliModelDiscoveryService_ParsesAntigravityModelsOutput()
    {
        var raw = "Fetching available models...\n" +
                  "gemini-4-neon-high\tGemini 4 Neon (High)\n" +
                  "claude-opus-5-5-high\tClaude Opus 5.5 (High)\n";
        var models = CliModelDiscoveryService.ParseAntigravityModelsOutput(raw);
        Assert.Equal(2, models.Count);
        Assert.Equal("gemini-4-neon-high", models[0].Id);
        Assert.Equal("Gemini 4 Neon (High) (gemini-4-neon-high)", models[0].Label);
        Assert.Equal("claude-opus-5-5-high", models[1].Id);
        Assert.Equal("Claude Opus 5.5 (High) (claude-opus-5-5-high)", models[1].Label);
    }

    [Fact]
    public void ConversationMember_ModelOverride_DoesNotMutateGlobalAgent()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-member-model-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);
            var agent = new AgentConfig
            {
                Id = "claude",
                Name = "Claude Code",
                Handle = "claude",
                Driver = AgentDriverType.Claude,
                CommandPath = "claude",
                DefaultModel = "claude-sonnet-4-5",
                AuthStatus = "logged_in",
                Installed = true,
                Enabled = true
            };
            db.UpsertAgent(agent);

            var conv = new Conversation
            {
                Id = "conv_model_test",
                Title = "Model Override Test",
                Kind = ConversationKinds.Group,
                GroupMode = GroupModes.Mention,
                MaxAutoHops = 3,
                WorkspacePath = data,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
            };
            db.InsertConversation(conv);

            var member = db.UpsertMember(new ConversationMember
            {
                Id = "mem_1",
                ConversationId = conv.Id,
                AgentId = "claude",
                RolePrompt = "Architect",
                IsModerator = true,
                ModelOverride = "claude-opus-4-5",
                SortOrder = 0
            });

            Assert.Equal("claude-opus-4-5", member.ModelOverride);
            Assert.Equal("claude-sonnet-4-5", member.AgentDefaultModel);
            Assert.Equal("logged_in", member.AgentAuthStatus);
            Assert.Equal("claude-sonnet-4-5", db.GetAgent("claude")!.DefaultModel);

            var cloned = agent.WithModelOverride("claude-opus-4-5");
            Assert.Equal("claude-opus-4-5", cloned.DefaultModel);
            Assert.Equal("claude-sonnet-4-5", agent.DefaultModel);

            db.UpdateMemberRuntime("mem_1", modelOverride: "claude-haiku-4-5");
            Assert.Equal("claude-haiku-4-5", db.GetMember("mem_1")!.ModelOverride);
            Assert.Equal("claude-sonnet-4-5", db.GetAgent("claude")!.DefaultModel);
        }
        finally
        {
            if (Directory.Exists(data))
            {
                try { Directory.Delete(data, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void AppDatabase_PersistsTeamPresetsWithPinnedAgentsModelsAndQuickChatIds()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-teams-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);
            var preset = new TeamPreset(
                Id: "pre_test_1",
                Name: "架构评审组",
                Description: "固定成员和模型",
                GroupMode: GroupModes.Moderator,
                UseWorktree: true,
                Roles:
                [
                    new PresetRoleTemplate("主架构师", "负责总体架构", true, AgentId: "antigravity", ModelOverride: "gemini-4-neon-high"),
                    new PresetRoleTemplate("代码审查", "排查隐患", false, AgentId: "claude", ModelOverride: "claude-opus-4-5")
                ],
                IsCustom: true,
                MaxAutoHops: 4
            );
            db.UpsertCustomPreset(preset);

            var loadedPresets = db.GetCustomPresets();
            var roundTrip = Assert.Single(loadedPresets);
            Assert.Equal("pre_test_1", roundTrip.Id);
            Assert.Equal(4, roundTrip.MaxAutoHops);
            Assert.Equal(2, roundTrip.Roles.Count);
            Assert.Equal("antigravity", roundTrip.Roles[0].AgentId);
            Assert.Equal("gemini-4-neon-high", roundTrip.Roles[0].ModelOverride);

            var settings = db.SaveAppSettings(new AppSettings
            {
                QuickChatAgentIds = ["claude", "antigravity", "claude"]
            });
            Assert.Equal(["claude", "antigravity"], settings.QuickChatAgentIds);
            Assert.Equal(["claude", "antigravity"], db.GetAppSettings().QuickChatAgentIds);
        }
        finally
        {
            if (Directory.Exists(data))
            {
                try { Directory.Delete(data, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void AppDatabase_AllowsMultipleRolesForSameAgentAndBuiltInTeamEditReset()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-multirole-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);
            db.UpsertAgent(new AgentConfig
            {
                Id = "claude",
                Name = "Claude Code",
                Handle = "claude",
                Driver = AgentDriverType.Claude,
                CommandPath = "claude",
                DefaultModel = "claude-sonnet-4-5",
                Installed = true,
                Enabled = true
            });

            var conv = new Conversation
            {
                Id = "conv_same_agent",
                Title = "同智能体多角色群聊",
                Kind = ConversationKinds.Group,
                GroupMode = GroupModes.Moderator,
                MaxAutoHops = 5,
                WorkspacePath = data,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
            };
            db.InsertConversation(conv);

            var m1 = db.UpsertMember(new ConversationMember
            {
                Id = "mem_lead",
                ConversationId = conv.Id,
                AgentId = "claude",
                DisplayName = "主持分工",
                MemberHandle = "lead",
                ModelOverride = "claude-sonnet-4-5",
                IsModerator = true,
                SortOrder = 0
            });
            var m2 = db.UpsertMember(new ConversationMember
            {
                Id = "mem_coder",
                ConversationId = conv.Id,
                AgentId = "claude",
                DisplayName = "代码实现",
                MemberHandle = "coder",
                ModelOverride = "claude-sonnet-4-5",
                IsModerator = false,
                SortOrder = 1
            });
            var m3 = db.UpsertMember(new ConversationMember
            {
                Id = "mem_reviewer",
                ConversationId = conv.Id,
                AgentId = "claude",
                DisplayName = "代码审查",
                MemberHandle = "reviewer",
                ModelOverride = "claude-opus-4-5",
                IsModerator = false,
                SortOrder = 2
            });

            var loaded = db.GetMembers(conv.Id);
            Assert.Equal(3, loaded.Count);
            Assert.Equal(["lead", "coder", "reviewer"], loaded.Select(m => m.EffectiveHandle).ToArray());
            Assert.Equal(["claude-sonnet-4-5", "claude-sonnet-4-5", "claude-opus-4-5"], loaded.Select(m => m.ModelOverride).ToArray());

            db.UpdateMemberRuntime("mem_coder", providerSessionId: "sess-coder-only");
            Assert.Equal("sess-coder-only", db.GetMember("mem_coder")!.ProviderSessionId);
            Assert.Equal("", db.GetMember("mem_lead")!.ProviderSessionId);

            // Built-in team edit & reset round-trip
            var initialTeams = AgentCollab.Server.ServerHost.GetMergedTeams(db);
            Assert.Equal(2, initialTeams.Count);
            Assert.False(initialTeams[0].IsOverridden);

            db.UpsertCustomPreset(new TeamPreset(
                Id: "team_moderator_core",
                Name: "我的精简交付组",
                Description: "全由 Claude 分饰三角",
                GroupMode: GroupModes.Moderator,
                UseWorktree: false,
                Roles:
                [
                    new PresetRoleTemplate("主持", "分工", true, "claude", "claude-sonnet-4-5", "lead"),
                    new PresetRoleTemplate("开发", "写代码", false, "claude", "claude-sonnet-4-5", "coder"),
                    new PresetRoleTemplate("审查", "Code Review", false, "claude", "claude-opus-4-5", "reviewer")
                ],
                IsCustom: false,
                MaxAutoHops: 5
            ));

            var editedTeams = AgentCollab.Server.ServerHost.GetMergedTeams(db);
            Assert.Equal(2, editedTeams.Count);
            Assert.Equal("我的精简交付组", editedTeams[0].Name);
            Assert.True(editedTeams[0].IsBuiltIn);
            Assert.True(editedTeams[0].IsOverridden);

            Assert.True(db.DeleteCustomPreset("team_moderator_core"));
            var resetTeams = AgentCollab.Server.ServerHost.GetMergedTeams(db);
            Assert.False(resetTeams[0].IsOverridden);
            Assert.Equal("敏捷交付团队（主持人调度）", resetTeams[0].Name);
        }
        finally
        {
            if (Directory.Exists(data))
            {
                try { Directory.Delete(data, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void AppDatabase_PersistsMessageModelUsed()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-msg-model-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);
            db.InsertConversation(new Conversation
            {
                Id = "conv_msg_model",
                Title = "ModelUsed Persistence",
                Kind = ConversationKinds.Group,
                GroupMode = GroupModes.Mention,
                WorkspacePath = data,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O"),
                UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
            });

            var inserted = db.InsertMessage(new ChatMessage
            {
                ConversationId = "conv_msg_model",
                SenderType = "agent",
                SenderAgentId = "antigravity",
                SenderName = "代码审查 (Antigravity)",
                SenderColor = "#60A5FA",
                Content = "Looks clean",
                Status = MessageStatuses.Completed,
                ModelUsed = "gemini-4-neon-high",
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });

            var fetched = db.GetMessage(inserted.Id);
            Assert.NotNull(fetched);
            Assert.Equal("gemini-4-neon-high", fetched!.ModelUsed);

            var list = db.GetMessages("conv_msg_model");
            Assert.Single(list);
            Assert.Equal("gemini-4-neon-high", list[0].ModelUsed);
        }
        finally
        {
            if (Directory.Exists(data))
            {
                try { Directory.Delete(data, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void CliModelDiscoveryService_MergeModelOptionsPreservesOrderEffortsAndDefault()
    {
        var items = new List<AgentModelOption>
        {
            new("alpha", "Alpha First", "settings", SupportedEfforts: []),
            new("BETA", "Beta Label", "settings"),
            new("beta", "Beta Dup Label", "catalog", SupportedEfforts: ["xhigh", "low"]),
            new("ALPHA", "Alpha Dup", "catalog", SupportedEfforts: ["high"]),
            new(" ", "Blank", "noise"),
            new("", "Empty", "noise"),
            new("gamma", "Gamma", "cli", IsCliDefault: true, SupportedEfforts: ["medium"])
        };

        var merged = CliModelDiscoveryService.MergeModelOptions("Beta", items);

        Assert.Equal(["Beta", "alpha", "gamma"], merged.Select(m => m.Id).ToArray());
        Assert.True(merged[0].IsCliDefault);
        Assert.Equal("Beta Label", merged[0].Label);
        Assert.Equal(["xhigh", "low"], merged[0].SupportedEfforts);
        Assert.False(merged[1].IsCliDefault);
        Assert.Equal("Alpha First", merged[1].Label);
        Assert.Equal(["high"], merged[1].SupportedEfforts);
        Assert.False(merged[2].IsCliDefault);
        Assert.Equal(["medium"], merged[2].SupportedEfforts);

        var appendedDefault = CliModelDiscoveryService.MergeModelOptions(
            "missing-model",
            [new AgentModelOption("m1", "M1", "s"), new AgentModelOption("m2", "M2", "s")]);
        Assert.Equal(["missing-model", "m1", "m2"], appendedDefault.Select(m => m.Id).ToArray());
        Assert.Equal("default", appendedDefault[0].Source);
        Assert.True(appendedDefault[0].IsCliDefault);

        var many = Enumerable.Range(0, 100)
            .Select(i => new AgentModelOption($"m{i}", $"M{i}", "s"))
            .ToList();
        var promoted = CliModelDiscoveryService.MergeModelOptions("m95", many);
        Assert.Equal(80, promoted.Count);
        Assert.Equal("m95", promoted[0].Id);
        Assert.True(promoted[0].IsCliDefault);
        Assert.Equal("m0", promoted[1].Id);
        Assert.Equal("m78", promoted[79].Id);

        var blankDefault = CliModelDiscoveryService.MergeModelOptions(
            " ",
            [new AgentModelOption("m1", "M1", "s", IsCliDefault: true)]);
        Assert.Single(blankDefault);
        Assert.False(blankDefault[0].IsCliDefault);
    }

    [Fact]
    public void CliModelDiscoveryService_AntigravityVariantsShareOrderedSiblingEfforts()
    {
        const string raw = "Fetching available models...\n" +
                           "gemini-4-neon-low\tLow\n" +
                           "gemini-4-neon-xhigh\tXHigh\n" +
                           "gemini-4-neon-minimal\tMinimal\n" +
                           "claude-opus-5-5-high\tClaude High\n" +
                           "plain-model\n";

        var models = CliModelDiscoveryService.ParseAntigravityModelsOutput(raw);

        Assert.Equal(
            ["gemini-4-neon-low", "gemini-4-neon-xhigh", "gemini-4-neon-minimal", "claude-opus-5-5-high", "plain-model"],
            models.Select(m => m.Id).ToArray());
        Assert.Equal("Low (gemini-4-neon-low)", models[0].Label);
        for (var i = 0; i < 3; i++)
            Assert.Equal(["minimal", "low", "xhigh"], models[i].SupportedEfforts);
        Assert.Equal(["high"], models[3].SupportedEfforts);
        Assert.Null(models[4].SupportedEfforts);
    }

    [Fact]
    public async Task CliModelDiscoveryService_DiscoverModelsIsolatedOfflineFallbackAndOrder()
    {
        var home = Path.Combine(Path.GetTempPath(), $"chorus-disc-home-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Combine(home, ".claude"));
            await File.WriteAllTextAsync(
                Path.Combine(home, ".claude", "settings.json"),
                """{"model":"local-default","modelPicker":{"options":[{"model":"picker-extra","label":"Picker Extra","supportedEfforts":["low","max"]}]}}""");

            var claude = new AgentConfig
            {
                Id = "claude",
                Driver = AgentDriverType.Claude,
                Installed = false,
                CommandPath = "synthetic-claude-not-executed"
            };
            var (claudeDef, claudeModels) = await CliModelDiscoveryService.DiscoverModelsCoreAsync(
                claude, CancellationToken.None, dataDirectory: null, homeDirectory: home, grokModelsProbe: null);

            Assert.Equal("local-default", claudeDef);
            Assert.Equal(
                ["local-default", "picker-extra", "sonnet", "opus", "haiku"],
                claudeModels.Select(m => m.Id).ToArray());
            Assert.True(claudeModels[0].IsCliDefault);
            Assert.Equal(["low", "max"], claudeModels[1].SupportedEfforts);

            var codexHome = Path.Combine(home, "codex-home");
            Directory.CreateDirectory(Path.Combine(codexHome, ".codex"));
            await File.WriteAllTextAsync(
                Path.Combine(codexHome, ".codex", "models_cache.json"),
                """{"models":[{"slug":"cached-first"},{"slug":"cached-second"}]}""");
            var codex = new AgentConfig
            {
                Id = "codex",
                Driver = AgentDriverType.Codex,
                Installed = false,
                CommandPath = "synthetic-codex-not-executed"
            };
            var (codexDef, codexModels) = await CliModelDiscoveryService.DiscoverModelsCoreAsync(
                codex, CancellationToken.None, dataDirectory: null, homeDirectory: codexHome, grokModelsProbe: null);

            Assert.Equal("cached-first", codexDef);
            Assert.Equal(["cached-first", "cached-second"], codexModels.Select(m => m.Id).ToArray());
            Assert.True(codexModels[0].IsCliDefault);
            Assert.False(codexModels[1].IsCliDefault);

            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                CliModelDiscoveryService.DiscoverModelsCoreAsync(
                    claude, preCancelled.Token, dataDirectory: null, homeDirectory: home, grokModelsProbe: null));
        }
        finally
        {
            if (Directory.Exists(home))
                try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task CliModelDiscoveryService_CustomEndpointPreservesPrecedenceAndCancellation()
    {
        var home = Path.Combine(Path.GetTempPath(), $"chorus-disc-http-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(home, ".codex"));
        await File.WriteAllTextAsync(
            Path.Combine(home, ".codex", "config.toml"),
            "model = \"local-default\"\n");
        await File.WriteAllTextAsync(
            Path.Combine(home, ".codex", "models_cache.json"),
            """{"models":[{"slug":"local-default","display_name":"Local Default","supported_reasoning_levels":[{"effort":"high"}]},{"slug":"api-shared","supported_reasoning_levels":[{"effort":"xhigh"}]}]}""");

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();
        string? firstRequest = null;

        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(serverCts.Token);
                using var stream = client.GetStream();
                firstRequest = await ReadHttpRequestHeadersAsync(stream, serverCts.Token);
                await Task.Delay(60, serverCts.Token);
                await WriteHttpJsonAsync(
                    stream,
                    """{"data":[{"id":"api-shared","supportedEfforts":["low"]},{"id":"api-only"}]}""",
                    serverCts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
            {
                // Listener/client teardown on test cleanup
            }
        });

        try
        {
            var agent = new AgentConfig
            {
                Id = "codex",
                Driver = AgentDriverType.Codex,
                Installed = false,
                CommandPath = "synthetic-codex-not-executed",
                CustomBaseUrl = $"http://127.0.0.1:{port}/v1",
                CustomApiKey = "synthetic-discovery-key"
            };

            var (def, models) = await CliModelDiscoveryService.DiscoverModelsCoreAsync(
                agent, CancellationToken.None, dataDirectory: null, homeDirectory: home, grokModelsProbe: null);
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("local-default", def);
            Assert.Equal(["local-default", "api-shared", "api-only"], models.Select(m => m.Id).ToArray());
            Assert.True(models[0].IsCliDefault);
            Assert.Equal("local-default", models[0].Label);
            Assert.Equal(["high"], models[0].SupportedEfforts);
            Assert.Equal("api-shared", models[1].Label);
            Assert.Equal(["low"], models[1].SupportedEfforts);
            Assert.NotNull(firstRequest);
            Assert.StartsWith("GET /v1/models ", firstRequest);
            Assert.Contains("Authorization: Bearer synthetic-discovery-key", firstRequest, StringComparison.OrdinalIgnoreCase);

            // Second listener: hold the response open and verify in-flight cancellation is not swallowed.
            using var slowListener = new TcpListener(IPAddress.Loopback, 0);
            slowListener.Start();
            var slowPort = ((IPEndPoint)slowListener.LocalEndpoint).Port;
            using var slowCts = new CancellationTokenSource();
            var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowServerTask = Task.Run(async () =>
            {
                try
                {
                    using var client = await slowListener.AcceptTcpClientAsync(slowCts.Token);
                    using var stream = client.GetStream();
                    await ReadHttpRequestHeadersAsync(stream, slowCts.Token);
                    requestSeen.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(10), slowCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or SocketException)
                {
                    // Expected when cancellation closes client socket or test stops listener
                }
            });

            try
            {
                agent.CustomBaseUrl = $"http://127.0.0.1:{slowPort}/v1";
                using var cts = new CancellationTokenSource();
                var discoverTask = CliModelDiscoveryService.DiscoverModelsCoreAsync(
                    agent, cts.Token, dataDirectory: null, homeDirectory: Path.Combine(home, "empty-home"), grokModelsProbe: null);

                await requestSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
                var sw = Stopwatch.StartNew();
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discoverTask);
                sw.Stop();
                Assert.True(sw.ElapsedMilliseconds < 2000, $"Cancellation took too long: {sw.ElapsedMilliseconds} ms");
            }
            finally
            {
                slowCts.Cancel();
                slowListener.Stop();
                await slowServerTask;
            }
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
            if (Directory.Exists(home))
                try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProviderDiscoveryService_SharedGrokProbeRunsOnceAndKeepsFallbackSemantics()
    {
        var home = Path.Combine(Path.GetTempPath(), $"chorus-grok-home-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(home);
            var agent = new AgentConfig
            {
                Id = "grok",
                Driver = AgentDriverType.StreamJson,
                Installed = true,
                CommandPath = "synthetic-grok-never-spawned"
            };

            var calls = 0;
            var shared = new Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>(() =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult((0, "Default model: grok-4.6\n* grok-4.6 (default)\n- grok-4.5\n", string.Empty));
            });

            var authTask = ProviderDiscoveryService.ProbeAuthStatusCoreAsync(agent, shared, home);
            var modelTask = CliModelDiscoveryService.DiscoverModelsCoreAsync(
                agent, CancellationToken.None, dataDirectory: null, homeDirectory: home, grokModelsProbe: shared);
            await Task.WhenAll(authTask, modelTask);
            var auth = await authTask;
            var modelResult = await modelTask;

            Assert.Equal(1, Volatile.Read(ref calls));
            Assert.Equal("logged_in", auth.Status);
            Assert.Equal("grok-4.6", modelResult.CliDefaultModel);
            Assert.Equal(["grok-4.6", "grok-4.5"], modelResult.Models.Select(m => m.Id).ToArray());
            Assert.True(modelResult.Models[0].IsCliDefault);

            // Existing auth.json short-circuits auth probing without touching the shared CLI probe.
            Directory.CreateDirectory(Path.Combine(home, ".grok"));
            await File.WriteAllTextAsync(Path.Combine(home, ".grok", "auth.json"), "{}");
            var cachedCalls = 0;
            var unusedProbe = new Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>(() =>
            {
                Interlocked.Increment(ref cachedCalls);
                return Task.FromResult((0, "", string.Empty));
            });
            var cachedAuth = await ProviderDiscoveryService.ProbeAuthStatusCoreAsync(agent, unusedProbe, home);
            Assert.Equal("logged_in", cachedAuth.Status);
            Assert.Equal(0, Volatile.Read(ref cachedCalls));

            // Logged-out output still reports logged_out for auth while model discovery falls back cleanly.
            var otherHome = Path.Combine(home, "logged-out-home");
            Directory.CreateDirectory(otherHome);
            var unauthProbe = new Lazy<Task<(int ExitCode, string Stdout, string Stderr)>>(
                () => Task.FromResult((0, "You are not authenticated.", string.Empty)));
            var unauthAuthTask = ProviderDiscoveryService.ProbeAuthStatusCoreAsync(agent, unauthProbe, otherHome);
            var unauthModelTask = CliModelDiscoveryService.DiscoverModelsCoreAsync(
                agent, CancellationToken.None, dataDirectory: null, homeDirectory: otherHome, grokModelsProbe: unauthProbe);
            await Task.WhenAll(unauthAuthTask, unauthModelTask);
            var unauthAuth = await unauthAuthTask;
            var unauthModels = await unauthModelTask;
            Assert.Equal("logged_out", unauthAuth.Status);
            Assert.Equal("", unauthModels.CliDefaultModel);
            Assert.Empty(unauthModels.Models);
        }
        finally
        {
            if (Directory.Exists(home))
                try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ProviderDiscoveryService_ProbeSingleAgentReturnsPersistedSnapshot()
    {
        var data = Path.Combine(Path.GetTempPath(), $"chorus-probe-snap-{Guid.NewGuid():N}");
        try
        {
            var db = new AppDatabase(data);
            db.UpsertAgent(new AgentConfig
            {
                Id = "custom-offline-probe",
                Name = "Offline Custom",
                Handle = "offline-custom",
                Driver = AgentDriverType.StreamJson,
                IsCustom = true,
                CommandPath = "definitely-missing-binary-chorus-test",
                DefaultModel = "keep-model",
                EnvVars = new Dictionary<string, string> { ["CUSTOM_REGION"] = "test-1" }
            });

            var svc = new ProviderDiscoveryService(db);
            var updated = await svc.ProbeSingleAgentAsync("custom-offline-probe");
            Assert.NotNull(updated);

            var persisted = db.GetAgent("custom-offline-probe");
            Assert.NotNull(persisted);
            Assert.False(updated!.Installed);
            Assert.False(updated.SupportsNativeLogin);
            Assert.Equal(persisted!.Name, updated.Name);
            Assert.Equal(persisted.CommandPath, updated.CommandPath);
            Assert.Equal(persisted.StatusMessage, updated.StatusMessage);
            Assert.Equal(persisted.AuthStatus, updated.AuthStatus);
            Assert.Equal(persisted.AuthSummary, updated.AuthSummary);
            Assert.Equal("keep-model", updated.DefaultModel);
            Assert.Equal("test-1", updated.EnvVars["CUSTOM_REGION"]);
            Assert.Null(await svc.ProbeSingleAgentAsync("missing-agent-chorus-xyz"));
        }
        finally
        {
            if (Directory.Exists(data))
                try { Directory.Delete(data, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProviderDiscoveryService_AuthParsersAndCredentialHintsStayExact()
    {
        var oc = ProviderDiscoveryService.ParseOpenCodeAuthList(
            0,
            "Credentials file\n•  Provider A api\n- Provider B api\n• credential helper\n- Provider C api\n—  3 credentials");
        Assert.Equal(("logged_in", "已配置 3 个供应商 (Provider A api, Provider B api)"), oc);
        Assert.Equal(("unknown", "按需登录 OpenCode"), ProviderDiscoveryService.ParseOpenCodeAuthList(1, "• Provider A"));
        Assert.Equal(("logged_out", "未绑定 OpenCode 供应商凭证"), ProviderDiscoveryService.ParseOpenCodeAuthList(0, "0 credentials"));

        var longLine = new string('x', 120);
        var codex = ProviderDiscoveryService.ParseCodexAuthStatus(0, $"\n   \n  {longLine}  \nLogged in using ChatGPT\n");
        Assert.Equal(("logged_in", new string('x', 80)), codex);
        Assert.Equal(("logged_out", "未登录 OpenAI / ChatGPT"), ProviderDiscoveryService.ParseCodexAuthStatus(1, "   \n  "));

        Assert.True(ProviderDiscoveryService.HasDirectCustomCredentials(new AgentConfig
        {
            EnvVars = new Dictionary<string, string> { ["my_api_key_backup"] = "synthetic" }
        }));
        Assert.False(ProviderDiscoveryService.HasDirectCustomCredentials(new AgentConfig
        {
            EnvVars = new Dictionary<string, string> { ["API_TOKEN"] = " ", ["PLAIN_FLAG"] = "1" }
        }));
    }

    [Fact]
    public void CliModelDiscoveryService_MergesSourceCapabilitiesAndClaudeContextIds()
    {
        var (_, settingsModels) = CliModelDiscoveryService.ParseClaudeSettingsJson(
            """{"model":"sonnet","modelPicker":{"options":[{"model":"sonnet","supportedEfforts":["low"]},{"model":"sonnet","supportedEfforts":["high"]}]}}""");
        Assert.Equal(["low", "high"], Assert.Single(settingsModels).SupportedEfforts);

        List<AgentModelOption> sources =
        [
            new("claude-sonnet", "Sonnet", "claude-settings", SupportedEfforts: ["low"]),
            new("CLAUDE-SONNET[1m]", "Duplicate", "catalog", SupportedEfforts: ["high"])
        ];
        var merged = CliModelDiscoveryService.MergeModelOptions("claude-sonnet[1m]", sources, claude: true);
        var model = Assert.Single(merged);
        Assert.Equal("claude-sonnet[1m]", model.Id);
        Assert.Equal("Sonnet", model.Label);
        Assert.Equal(["low", "high"], model.SupportedEfforts);
        Assert.Equal(2, CliModelDiscoveryService.MergeModelOptions("", sources).Count);
        sources.Add(new("claude-sonnet", "API", "custom-endpoint", SupportedEfforts: ["low"]));
        sources.Add(new("claude-sonnet", "Local", "catalog", SupportedEfforts: ["max"]));
        Assert.Equal(["low"], Assert.Single(CliModelDiscoveryService.MergeModelOptions("", sources, claude: true)).SupportedEfforts);
    }

    [Fact]
    public async Task CliModelDiscoveryService_KimiConfigPriorityAndPerFileFailureIsolation()
    {
        var home = Path.Combine(Path.GetTempPath(), $"chorus-kimi-home-{Guid.NewGuid():N}");
        try
        {
            var modernDir = Path.Combine(home, ".kimi-code");
            var legacyDir = Path.Combine(home, ".kimi");
            Directory.CreateDirectory(modernDir);
            Directory.CreateDirectory(legacyDir);
            var modernPath = Path.Combine(modernDir, "config.toml");
            await File.WriteAllTextAsync(modernPath, "default_model = \"modern-default\"\n[models.\"modern-default\"]");
            await File.WriteAllTextAsync(Path.Combine(legacyDir, "config.toml"), "default_model = \"legacy-default\"\n[models.\"legacy-only\"]");

            var agent = new AgentConfig { Id = "kimi", Driver = AgentDriverType.Acp, Installed = false, CommandPath = "unused-kimi" };
            var (def, models) = await CliModelDiscoveryService.DiscoverModelsCoreAsync(
                agent, CancellationToken.None, null, home, null);
            Assert.Equal("modern-default", def);
            Assert.Contains(models, m => m.Id == "legacy-only");

            using (var locked = new FileStream(modernPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var (fallbackDef, fallbackModels) = await CliModelDiscoveryService.DiscoverModelsCoreAsync(
                    agent, CancellationToken.None, null, home, null);
                Assert.Equal("legacy-default", fallbackDef);
                Assert.Contains(fallbackModels, m => m.Id == "legacy-only");
            }
        }
        finally
        {
            if (Directory.Exists(home))
                try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    private static async Task<string> ReadHttpRequestHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new byte[1024];
        while (sb.Length < 65536)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            sb.Append(Encoding.UTF8.GetString(buffer, 0, read));
            var text = sb.ToString();
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                return text;
        }
        return sb.ToString();
    }

    private static async Task WriteHttpJsonAsync(NetworkStream stream, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, ct);
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
    }
}
