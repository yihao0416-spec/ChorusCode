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
}
