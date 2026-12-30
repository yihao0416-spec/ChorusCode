using System.Diagnostics;
using System.Text.Json;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;

namespace AgentCollab.Tests;

public class DeepSeekHarnessTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acp_ListsConfiguredModelsOrShowsPresetsForAnUnconfiguredHarness(bool placeholderOnly)
    {
        if (!OperatingSystem.IsWindows()) return;

        var folder = Directory.CreateTempSubdirectory("chorus-dsh-catalog-");
        try
        {
            var script = Path.Combine(folder.FullName, "agent.ps1");
            var launcher = Path.Combine(folder.FullName, "model-fixture.cmd");
            await File.WriteAllTextAsync(script, """
                $isProbe = $args -contains '--patch'
                if ($isProbe -and !(Test-Path -LiteralPath $args[-1])) { exit 20 }
                $model = @{
                    category = 'model'
                    id = 'model'
                    currentValue = '["deepseek-official","shared-model"]'
                    options = @(
                        @{group = 'deepseek-official'; options = @(@{value = '["deepseek-official","shared-model"]'; name = 'Shared'})},
                        @{group = 'work'; name = 'Work Gateway'; options = @(@{name = 'Models'; options = @(@{value = '["work","shared-model"]'; name = 'Shared'})})},
                        @{group = 'lab'; name = 'Lab Gateway'; options = @(@{value = '["lab","shared-model"]'; name = 'Shared'})}
                    )
                }
                if ($env:CHORUS_TEST_DSH_PLACEHOLDER -eq '1') {
                    $model.currentValue = '["deepseek-official","deepseek-v4-flash"]'
                    $model.options = @(@{group = 'deepseek-official'; options = @(@{value = $model.currentValue; name = 'deepseek-v4-flash'})})
                }
                while ($null -ne ($line = [Console]::In.ReadLine())) {
                    $req = $line | ConvertFrom-Json
                    $reply = @{ jsonrpc = '2.0'; id = $req.id }
                    switch ($req.method) {
                        'initialize' { $reply.result = @{ protocolVersion = 1 } }
                        'session/new' { $reply.result = @{ sessionId = 'fixture'; configOptions = @($model) } }
                        'session/close' { $reply.result = @{} }
                        'session/set_config_option' {
                            if ($isProbe -or $req.params.value -ne '["work","shared-model"]') { exit 21 }
                            $model.currentValue = $req.params.value
                            $reply.result = @{ configOptions = @($model) }
                        }
                        'session/prompt' {
                            if ($isProbe -or $model.currentValue -ne '["work","shared-model"]') { exit 22 }
                            $update = @{ sessionId = 'fixture'; update = @{ sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = 'work reply' } } }
                            [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; method = 'session/update'; params = $update } | ConvertTo-Json -Depth 8 -Compress))
                            $reply.result = @{ stopReason = 'end_turn' }
                        }
                        default { exit 23 }
                    }
                    [Console]::Out.WriteLine(($reply | ConvertTo-Json -Depth 12 -Compress))
                }
                """);
            await File.WriteAllTextAsync(launcher,
                $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{script}\" %*\r\n");

            var agent = new AgentConfig
            {
                Id = "deepseek-harness",
                Name = "DeepSeek Harness",
                Driver = AgentDriverType.Acp,
                Installed = true,
                CommandPath = launcher,
                CommandArgs = ["--profile", "acp"],
                DefaultModel = "previous-model",
                EnvVars = new()
                {
                    ["CHORUS_TEST_DSH_PLACEHOLDER"] = placeholderOnly ? "1" : "0",
                    ["DSH_HOME"] = Path.Combine(folder.FullName, "dsh-home")
                }
            };
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var (defaultModel, models) = await CliModelDiscoveryService.DiscoverModelsAsync(agent, cancellation.Token);
            if (placeholderOnly)
            {
                Assert.Equal("deepseek-v4-flash", defaultModel);
                Assert.Equal("deepseek-v4-flash", Assert.Single(models, m => m.IsCliDefault).Id);
                Assert.Contains(models, m => m.Id == "deepseek-v4-pro" && m.Source == "deepseek-harness");
                return;
            }
            Assert.Equal("shared-model", defaultModel);
            Assert.Equal(3, models.Count);
            Assert.Equal("shared-model", Assert.Single(models, m => m.IsCliDefault).Id);
            var work = Assert.Single(models, m => m.Label == "Shared · Work Gateway / Models");
            var lab = Assert.Single(models, m => m.Label == "Shared · Lab Gateway");
            Assert.NotEqual(work.Id, lab.Id);

            using var driver = new AcpAgentDriver();
            var request = new AgentRunRequest("room", agent.WithModelOverride(work.Id), "local test", folder.FullName,
                null, cancellation.Token);
            var events = await driver.RunTurnAsync(request).ToListAsync();
            Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "work reply");
            Assert.Contains(events, e => e.Kind == AgentEventKind.TurnCompleted);
            Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
        }
        finally
        {
            try { folder.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Theory]
    [InlineData(true, PermissionPolicies.Auto, "dsh:auto:saved-session", "incremental prompt")]
    [InlineData(false, PermissionPolicies.Auto, "dsh:auto:new-session", "fresh prompt with history")]
    [InlineData(true, PermissionPolicies.Safe, "dsh:safe:new-session", "fresh prompt with history")]
    public async Task Acp_UsesHarnessModelOptionAndResumesOrRestoresHistory(
        bool canResume, string permissionPolicy, string expectedSession, string expectedPrompt)
    {
        if (!OperatingSystem.IsWindows()) return;

        var workspace = Path.Combine(Path.GetTempPath(), $"chorus dsh {Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var script = Path.Combine(workspace, "agent.ps1");
        var launcher = Path.Combine(workspace, "mock-dsh.cmd");
        await File.WriteAllTextAsync(script, """
            param([bool]$CanResume)
            $model = @{
                category = 'model'
                id = 'model'
                currentValue = '["deepseek-official","deepseek-v4-flash"]'
            }
            $effort = @{
                category = 'thought_level'
                id = 'reasoning_effort'
                currentValue = 'high'
                options = @(@{value = 'high'}, @{value = 'max'})
            }
            while ($null -ne ($line = [Console]::In.ReadLine())) {
                $req = $line | ConvertFrom-Json
                $reply = @{ jsonrpc = '2.0'; id = $req.id }
                switch ($req.method) {
                    'initialize' {
                        $reply.result = @{ protocolVersion = 1; agentCapabilities = @{ sessionCapabilities = @{ resume = @{} } } }
                    }
                    'session/resume' {
                        if ($env:DSH_PERMISSION_MODE -eq 'read-only') { exit 17 }
                        if ($CanResume -and $req.params.sessionId -eq 'saved-session') {
                            $reply.result = @{ configOptions = @($model, $effort) }
                        } else {
                            $reply.error = @{ code = -32602; message = 'session is not resumable' }
                        }
                    }
                    'session/new' {
                        $reply.result = @{ sessionId = 'new-session'; configOptions = @($model, $effort) }
                    }
                    'session/set_config_option' {
                        switch ($req.params.configId) {
                            'model' {
                                if ($req.params.value -ne '["deepseek-official","deepseek-v4-pro"]') { exit 10 }
                                $model.currentValue = $req.params.value
                            }
                            'reasoning_effort' {
                                if ($req.params.value -ne 'max') { exit 11 }
                                $effort.currentValue = $req.params.value
                            }
                            default { exit 12 }
                        }
                        $reply.result = @{ configOptions = @($model, $effort) }
                    }
                    'session/prompt' {
                        if ($model.currentValue -ne '["deepseek-official","deepseek-v4-pro"]' -or $effort.currentValue -ne 'max') { exit 13 }
                        if ($env:DSH_HOME -ne (Join-Path $PSScriptRoot 'data\deepseek-harness')) { exit 14 }
                        if ($env:DEEPSEEK_API_KEY -ne 'fixture-key') { exit 15 }
                        $update = @{
                            sessionId = $req.params.sessionId
                            update = @{ sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = $req.params.prompt[0].text } }
                        }
                        [Console]::WriteLine((@{ jsonrpc = '2.0'; method = 'session/update'; params = $update } | ConvertTo-Json -Depth 12 -Compress))
                        $reply.result = @{ stopReason = 'end_turn' }
                    }
                    default { exit 16 }
                }
                [Console]::WriteLine(($reply | ConvertTo-Json -Depth 12 -Compress))
            }
            """);
        var argument = canResume ? "$true" : "$false";
        await File.WriteAllTextAsync(launcher,
            $"@echo off\r\npowershell.exe -NoLogo -NoProfile -Command \"& '{script}' {argument}\"\r\n");

        using var driver = new AcpAgentDriver(dataDirectory: Path.Combine(workspace, "data"));
        var agent = new AgentConfig
        {
            Id = "deepseek-harness",
            Name = "DeepSeek Harness",
            Driver = AgentDriverType.Acp,
            CommandPath = launcher,
            DefaultModel = "deepseek-v4-pro",
            CustomApiKey = "fixture-key",
            EnvVars = new() { ["DSH_HOME"] = Path.Combine(workspace, "native-home") }
        };
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var results = await driver.RunTurnAsync(new AgentRunRequest(
                "room", agent, "incremental prompt", workspace, "dsh:auto:saved-session", cts.Token,
                PermissionPolicy: permissionPolicy,
                FreshSessionPrompt: "fresh prompt with history", ReasoningEffort: "max")).ToListAsync();
            Assert.DoesNotContain(results, e => e.Kind == AgentEventKind.Error);
            Assert.Contains(results, e => e.Kind == AgentEventKind.SessionStarted && e.SessionId == expectedSession);
            Assert.Contains(results, e => e.Kind == AgentEventKind.TextDelta && e.Text == expectedPrompt);
            Assert.Contains(results, e => e.Kind == AgentEventKind.TurnCompleted);
        }
        finally
        {
            driver.Dispose();
            try { Directory.Delete(workspace, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BuildDesktopLlmOverlayYaml_InheritsMissingLlmEntriesAndSkipsUiOrOverriddenEntries()
    {
        const string desktopYaml = """
            # comment header
            - id: agent-default-model
              config:
                provider: custom-gw
                model: "custom-model"
            - id: ui-chat
              name: "@deepseek-ai/dsh-client-ui-chat"
              config:
                transcriptView: detailed
            - insert:
                - id: mcp-demo
                  config:
                    url: https://example.com/mcp
            - id: llm-pi-ai # gateway
              name: "@deepseek-ai/dsh-llm-pi-ai"
              config:
                providers:
                  custom-gw:
                    displayName: Custom Gateway
            - id: llm-retry
              config:
                maxRetries: 3
            """;

        var mergedWhenAcpEmpty = DeepSeekHarness.BuildDesktopLlmOverlayYaml(desktopYaml, "{}");
        Assert.NotNull(mergedWhenAcpEmpty);
        Assert.Contains("id: agent-default-model", mergedWhenAcpEmpty);
        Assert.Contains("id: llm-pi-ai", mergedWhenAcpEmpty);
        Assert.DoesNotContain("ui-chat", mergedWhenAcpEmpty);
        Assert.DoesNotContain("mcp-demo", mergedWhenAcpEmpty);
        Assert.DoesNotContain("llm-retry", mergedWhenAcpEmpty);

        const string acpWithPiAi = """
            - id: llm-pi-ai
              config:
                providers:
                  acp-gw:
                    displayName: ACP Gateway
            """;
        Assert.Null(DeepSeekHarness.BuildDesktopLlmOverlayYaml(desktopYaml, acpWithPiAi));

        const string acpWithOtherLlm = """
            - id: llm-deepseek
              config:
                baseURL: https://example.com
            """;
        var partialOverlay = DeepSeekHarness.BuildDesktopLlmOverlayYaml(desktopYaml, acpWithOtherLlm);
        Assert.NotNull(partialOverlay);
        Assert.Contains("id: llm-pi-ai", partialOverlay);
        Assert.Contains("id: agent-default-model", partialOverlay);
        Assert.DoesNotContain("id: llm-deepseek", partialOverlay);
    }

    [Fact]
    public void ReadModels_DeduplicatesOfficialFlashAliasAndNormalizesEfforts()
    {
        using var doc = JsonDocument.Parse("""
            {
              "category": "model",
              "id": "model",
              "currentValue": "[\"deepseek-official\",\"deepseek-v4-flash\"]",
              "options": [
                {
                  "group": "deepseek-official",
                  "options": [
                    { "value": "[\"deepseek-official\",\"deepseek-flash\"]", "name": "DeepSeek V4.1 Flash" },
                    { "value": "[\"deepseek-official\",\"deepseek-v4-pro\"]", "name": "DeepSeek V4 Pro" }
                  ]
                }
              ]
            }
            """);

        var (defaultModel, models) = DeepSeekHarness.ReadModels(doc.RootElement, ["off", "low", "high", "max"]);
        Assert.Equal("deepseek-flash", defaultModel);
        Assert.Equal(2, models.Count);
        var def = Assert.Single(models, m => m.IsCliDefault);
        Assert.Equal("deepseek-flash", def.Id);
        Assert.Equal(["minimal", "low", "high", "max"], def.SupportedEfforts);
        Assert.DoesNotContain(models, m => m.Id == "deepseek-v4-flash");
    }

    [Fact]
    public async Task Acp_OverlaysDesktopProvidersIntoProbeAndTurnAndCleansTempPatch()
    {
        if (!OperatingSystem.IsWindows()) return;

        var workspace = Directory.CreateTempSubdirectory("chorus-dsh-desktop-merge-");
        try
        {
            var dshHome = Path.Combine(workspace.FullName, "dsh-home");
            Directory.CreateDirectory(Path.Combine(dshHome, "profiles", "acp"));
            Directory.CreateDirectory(Path.Combine(dshHome, "profiles", "desktop"));
            await File.WriteAllTextAsync(Path.Combine(dshHome, "profiles", "acp", "cordis.patch.yml"), "{}\n");
            await File.WriteAllTextAsync(Path.Combine(dshHome, "profiles", "desktop", "cordis.patch.yml"), """
                - id: ui-settings
                  config:
                    enabled: true
                - id: llm-pi-ai
                  name: "@deepseek-ai/dsh-llm-pi-ai"
                  config:
                    providers:
                      desktop-gw:
                        displayName: Desktop Gateway
                """);

            var script = Path.Combine(workspace.FullName, "agent.ps1");
            var launcher = Path.Combine(workspace.FullName, "dsh-fixture.cmd");
            var patchRecordFile = Path.Combine(workspace.FullName, "patches.log");
            await File.WriteAllTextAsync(script, """
                $patches = @()
                for ($i = 0; $i -lt $args.Count; $i++) {
                    if ($args[$i] -eq '--patch' -and $i + 1 -lt $args.Count) {
                        $patches += $args[$i + 1]
                    }
                }
                if ($patches.Count -lt 1) { exit 30 }
                $desktopOverlay = $patches[0]
                if (!(Test-Path -LiteralPath $desktopOverlay)) { exit 31 }
                $overlayText = Get-Content -LiteralPath $desktopOverlay -Raw
                if ($overlayText -notmatch 'desktop-gw' -or $overlayText -match 'ui-settings') { exit 32 }
                Add-Content -LiteralPath $env:CHORUS_PATCH_LOG -Value $desktopOverlay

                $model = @{
                    category = 'model'
                    id = 'model'
                    currentValue = '["deepseek-official","deepseek-v4-flash"]'
                    options = @(
                        @{group = 'deepseek-official'; options = @(
                            @{value = '["deepseek-official","deepseek-flash"]'; name = 'DeepSeek V4.1 Flash'},
                            @{value = '["deepseek-official","deepseek-v4-pro"]'; name = 'DeepSeek V4 Pro'}
                        )},
                        @{group = 'desktop-gw'; name = 'Desktop Gateway'; options = @(
                            @{value = '["desktop-gw","gw-model"]'; name = 'Gateway Model'}
                        )}
                    )
                }
                $effort = @{
                    category = 'thought_level'
                    id = 'reasoning_effort'
                    currentValue = 'high'
                    options = @(@{value = 'off'}, @{value = 'low'}, @{value = 'high'}, @{value = 'max'})
                }
                while ($null -ne ($line = [Console]::In.ReadLine())) {
                    $req = $line | ConvertFrom-Json
                    $reply = @{ jsonrpc = '2.0'; id = $req.id }
                    switch ($req.method) {
                        'initialize' { $reply.result = @{ protocolVersion = 1 } }
                        'session/new' { $reply.result = @{ sessionId = 's1'; configOptions = @($model, $effort) } }
                        'session/close' { $reply.result = @{} }
                        'session/set_config_option' {
                            if ($req.params.configId -eq 'model') { $model.currentValue = $req.params.value }
                            if ($req.params.configId -eq 'reasoning_effort') { $effort.currentValue = $req.params.value }
                            $reply.result = @{ configOptions = @($model, $effort) }
                        }
                        'session/prompt' {
                            if ($model.currentValue -ne '["desktop-gw","gw-model"]') { exit 33 }
                            $update = @{ sessionId = 's1'; update = @{ sessionUpdate = 'agent_message_chunk'; content = @{ type = 'text'; text = 'desktop ok' } } }
                            [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; method = 'session/update'; params = $update } | ConvertTo-Json -Depth 8 -Compress))
                            $reply.result = @{ stopReason = 'end_turn' }
                        }
                        default { exit 34 }
                    }
                    [Console]::Out.WriteLine(($reply | ConvertTo-Json -Depth 12 -Compress))
                }
                """);
            await File.WriteAllTextAsync(launcher,
                $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{script}\" %*\r\n");

            var agent = new AgentConfig
            {
                Id = "deepseek-harness",
                Name = "DeepSeek Harness",
                Driver = AgentDriverType.Acp,
                Installed = true,
                CommandPath = launcher,
                CommandArgs = ["--profile", "acp"],
                EnvVars = new()
                {
                    ["DSH_HOME"] = dshHome,
                    ["CHORUS_PATCH_LOG"] = patchRecordFile
                }
            };

            var (credStatus, _) = DeepSeekHarness.DescribeCredentials(agent);
            Assert.Equal("unknown", credStatus);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var (defaultModel, models) = await CliModelDiscoveryService.DiscoverModelsAsync(agent, cts.Token);
            Assert.Equal("deepseek-flash", defaultModel);
            Assert.Equal(3, models.Count);
            Assert.Contains("Desktop", agent.ModelDiscoveryStatus);
            var gwModel = Assert.Single(models, m => m.Id == "[\"desktop-gw\",\"gw-model\"]");
            Assert.Equal(["minimal", "low", "high", "max"], gwModel.SupportedEfforts);

            using (var driver = new AcpAgentDriver())
            {
                var events = await driver.RunTurnAsync(new AgentRunRequest(
                    "room", agent.WithModelOverride(gwModel.Id), "hello", workspace.FullName, null, cts.Token)).ToListAsync();
                Assert.Contains(events, e => e.Kind == AgentEventKind.TextDelta && e.Text == "desktop ok");
                Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
            }

            var recordedPatches = (await File.ReadAllLinesAsync(patchRecordFile, cts.Token))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();
            Assert.Equal(2, recordedPatches.Count);
            Assert.All(recordedPatches, p => Assert.False(File.Exists(p)));
        }
        finally
        {
            try { workspace.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Acp_InitTimeoutReportsStageAndRedactedStderrInsteadOfGenericCancellation()
    {
        if (!OperatingSystem.IsWindows()) return;

        var workspace = Directory.CreateTempSubdirectory("chorus-dsh-timeout-");
        try
        {
            var launcher = Path.Combine(workspace.FullName, "hang-acp.cmd");
            await File.WriteAllTextAsync(launcher,
                "@echo off\r\n" +
                "echo listing upstream failed with key sk-dsh-secret-12345678 1>&2\r\n" +
                "set /p _init=\r\n" +
                "echo {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":1}}\r\n" +
                "ping -n 30 127.0.0.1 >nul\r\n");

            var agent = new AgentConfig
            {
                Id = DeepSeekHarness.Id,
                Name = "DeepSeek Harness",
                Driver = AgentDriverType.Acp,
                Installed = true,
                CommandPath = launcher,
                CommandArgs = ["--profile", "acp"],
                CustomApiKey = "sk-dsh-secret-12345678",
                EnvVars = new() { ["DSH_HOME"] = Path.Combine(workspace.FullName, "dsh-home") }
            };

            using var driver = new AcpAgentDriver(initTimeoutOverride: TimeSpan.FromSeconds(2));
            using var turnCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var events = await driver.RunTurnAsync(new AgentRunRequest(
                "room", agent, "hello", workspace.FullName, null, turnCts.Token)).ToListAsync();

            var err = Assert.Single(events, e => e.Kind == AgentEventKind.Error);
            Assert.NotNull(err.Text);
            Assert.Contains("ACP 初始化超时", err.Text);
            Assert.Contains("session/new", err.Text);
            Assert.Contains("cordis.patch.yml", err.Text);
            Assert.Contains("[stderr]", err.Text);
            Assert.DoesNotContain("A task was canceled", err.Text);
            Assert.DoesNotContain("sk-dsh-secret-12345678", err.Text);
        }
        finally
        {
            try { workspace.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Acp_DisposeDuringSessionInitialization_DoesNotRunPromptOrLeakProcess()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Directory.CreateTempSubdirectory("chorus-acp-dispose-");
        var driver = new AcpAgentDriver();
        try
        {
            var scriptPath = Path.Combine(fixture.FullName, "agent.ps1");
            var commandPath = Path.Combine(fixture.FullName, "agent.cmd");
            await File.WriteAllTextAsync(scriptPath, """
                while (($line = [Console]::In.ReadLine()) -ne $null) {
                    $request = $line | ConvertFrom-Json
                    if ($null -eq $request.id) { continue }
                    if ($request.method -eq 'initialize') {
                        Set-Content -LiteralPath (Join-Path $args[0] ("init-" + $PID + ".txt")) -Value $PID
                        Start-Sleep -Milliseconds 1500
                        $result = @{ protocolVersion = 1 }
                    } elseif ($request.method -eq 'session/new') {
                        $result = @{ sessionId = "s-$PID" }
                    } elseif ($request.method -eq 'session/prompt') {
                        Set-Content -LiteralPath (Join-Path $args[0] ("prompt-" + $PID + ".txt")) -Value $request.params.prompt[0].text
                        $result = @{ stopReason = 'end_turn' }
                    } else { continue }
                    [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; id = $request.id; result = $result } | ConvertTo-Json -Compress -Depth 8))
                }
                """);
            await File.WriteAllTextAsync(commandPath,
                $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\" \"{fixture.FullName}\"\r\n");

            var agent = new AgentConfig
            {
                Id = "acp-dispose-fixture",
                Name = "ACP dispose fixture",
                Driver = AgentDriverType.Acp,
                CommandPath = commandPath
            };
            var turn = driver.RunTurnAsync(new AgentRunRequest(
                "room", agent, "hello", fixture.FullName, null, CancellationToken.None)).ToListAsync().AsTask();

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            string[] initMarkers;
            while ((initMarkers = Directory.GetFiles(fixture.FullName, "init-*.txt")).Length == 0)
                await Task.Delay(50, timeout.Token);

            driver.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => turn).WaitAsync(timeout.Token);
            Assert.Empty(Directory.GetFiles(fixture.FullName, "prompt-*.txt"));

            var pid = int.Parse((await File.ReadAllTextAsync(initMarkers[0], timeout.Token)).Trim());
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    if (process.HasExited) break;
                }
                catch (ArgumentException)
                {
                    break;
                }
                await Task.Delay(50);
            }
            Assert.Throws<ArgumentException>(() => { using var _ = Process.GetProcessById(pid); });
        }
        finally
        {
            driver.Dispose();
            try { fixture.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Acp_CloseAndResetMethodsDisposeOnlyMatchingSessions()
    {
        if (!OperatingSystem.IsWindows()) return;

        var fixture = Directory.CreateTempSubdirectory("chorus-acp-close-");
        using var driver = new AcpAgentDriver();
        try
        {
            var scriptPath = Path.Combine(fixture.FullName, "agent.ps1");
            var commandPath = Path.Combine(fixture.FullName, "agent.cmd");
            await File.WriteAllTextAsync(scriptPath, """
                while (($line = [Console]::In.ReadLine()) -ne $null) {
                    $request = $line | ConvertFrom-Json
                    if ($null -eq $request.id) { continue }
                    if ($request.method -eq 'initialize') {
                        $result = @{ protocolVersion = 1 }
                    } elseif ($request.method -eq 'session/new') {
                        $result = @{ sessionId = "s-$PID" }
                    } elseif ($request.method -eq 'session/prompt') {
                        $result = @{ stopReason = 'end_turn' }
                    } else { continue }
                    [Console]::Out.WriteLine((@{ jsonrpc = '2.0'; id = $request.id; result = $result } | ConvertTo-Json -Compress -Depth 8))
                }
                """);
            await File.WriteAllTextAsync(commandPath,
                $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{scriptPath}\"\r\n");

            var agent = new AgentConfig
            {
                Id = "acp-close-fixture",
                Name = "ACP close fixture",
                Driver = AgentDriverType.Acp,
                CommandPath = commandPath
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            async Task<string> SessionIdOf(string conversationId, string? memberId = null)
            {
                var events = await driver.RunTurnAsync(new AgentRunRequest(
                    conversationId, agent, "hi", fixture.FullName, null, cts.Token, MemberId: memberId)).ToListAsync(cts.Token);
                Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
                return events.Single(e => e.Kind == AgentEventKind.SessionStarted).SessionId!;
            }

            var fallback = await SessionIdOf("room");
            Assert.Equal(fallback, await SessionIdOf("room"));
            var member1 = await SessionIdOf("room", "m1");
            var member2 = await SessionIdOf("room", "m2");
            var otherRoom = await SessionIdOf("room2", "m1");
            Assert.Equal(4, new[] { fallback, member1, member2, otherRoom }.Distinct().Count());

            driver.CloseMemberSession("room", "m1", agent.Id);
            var fallbackAfterMemberClose = await SessionIdOf("room");
            Assert.NotEqual(fallback, fallbackAfterMemberClose);
            Assert.NotEqual(member1, await SessionIdOf("room", "m1"));
            Assert.Equal(member2, await SessionIdOf("room", "m2"));
            Assert.Equal(otherRoom, await SessionIdOf("room2", "m1"));

            driver.CloseSession("room", agent.Id);
            Assert.NotEqual(fallbackAfterMemberClose, await SessionIdOf("room"));

            driver.CloseConversationSessions("room");
            Assert.Equal(otherRoom, await SessionIdOf("room2", "m1"));

            driver.ResetClient(agent.Id.ToUpperInvariant());
            Assert.NotEqual(otherRoom, await SessionIdOf("room2", "m1"));
        }
        finally
        {
            driver.Dispose();
            try { fixture.Delete(recursive: true); } catch { }
        }
    }
}
