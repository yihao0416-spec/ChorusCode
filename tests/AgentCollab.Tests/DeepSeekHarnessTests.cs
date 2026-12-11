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
                EnvVars = new() { ["CHORUS_TEST_DSH_PLACEHOLDER"] = placeholderOnly ? "1" : "0" }
            };
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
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
}
