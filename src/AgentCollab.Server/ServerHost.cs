using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Server;

/// <summary>
/// Reusable ASP.NET Core host factory so ChorusCode can run either embedded inside the WPF desktop app
/// or standalone as a headless server.
/// </summary>
public static class ServerHost
{
    private const string RelayEndpointError = "请提供有效的 HTTP(S) 模型提供方端点，密钥请单独填写。";
    private static readonly List<TeamPreset> BuiltInTeams = WorkspaceToolService.GetBuiltInPresets();
    private static readonly HashSet<string> BuiltInTeamIds = new(BuiltInTeams.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);

    private static bool MatchesUiVersion(string folder)
    {
        var marker = Path.Combine(folder, "chorus-ui.version");
        return File.Exists(Path.Combine(folder, "index.html")) && File.Exists(Path.Combine(folder, "app.js")) &&
            File.Exists(marker) && File.ReadAllText(marker).Trim() == AppVersion.Current;
    }

    public static WebApplication CreateWebApplication(
        string[] args,
        string? dataDirectory = null,
        string? contentRootPath = null,
        Func<Task<string?>>? pickFolderAsync = null,
        IDesktopHostBridge? desktopBridge = null,
        string? desktopSession = null)
    {
        var effectiveRoot = !string.IsNullOrWhiteSpace(contentRootPath)
            ? contentRootPath
            : AppContext.BaseDirectory;

        var webRoot = Path.Combine(effectiveRoot, "wwwroot");
        // Upgrades initiated by <= 0.1.43 may copy the entire web folder one level too deep.
        // Prefer the normal folder after a subsequent update or installer repair.
        var nested = Path.Combine(webRoot, "wwwroot");
        if (Directory.Exists(nested) && !MatchesUiVersion(webRoot) && MatchesUiVersion(nested))
            webRoot = nested;
        var options = Directory.Exists(webRoot)
            ? new WebApplicationOptions { Args = args, ContentRootPath = effectiveRoot, WebRootPath = webRoot }
            : new WebApplicationOptions { Args = args };

        var builder = WebApplication.CreateBuilder(options);

        var dataDir = !string.IsNullOrWhiteSpace(dataDirectory)
            ? dataDirectory
            : Environment.GetEnvironmentVariable("CHORUSCODE_DATA_DIR")
              ?? Environment.GetEnvironmentVariable("AGENTCOLLAB_DATA_DIR")
              ?? Path.Combine(builder.Environment.ContentRootPath, "data");

        builder.Services.ConfigureHttpJsonOptions(opts =>
        {
            opts.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            opts.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        builder.Services.AddSingleton(new AppDatabase(dataDir));
        builder.Services.AddSingleton<EventBus>();
        builder.Services.AddSingleton(new GitWorktreeService(dataDir));
        builder.Services.AddSingleton(new WorkspaceToolService(dataDir));
        builder.Services.AddSingleton<ApprovalService>();

        builder.Services.AddSingleton<IAgentDriver, ClaudeCliDriver>();
        builder.Services.AddSingleton<IAgentDriver, CodexCliDriver>();
        builder.Services.AddSingleton<IAgentDriver, OpenCodeCliDriver>();
        builder.Services.AddSingleton<IAgentDriver, GenericStreamJsonDriver>();
        builder.Services.AddSingleton<IAgentDriver, OpenAiCompatibleDriver>();
        builder.Services.AddSingleton(sp => new AcpAgentDriver(sp.GetRequiredService<ApprovalService>(), dataDir));
        builder.Services.AddSingleton<IAgentDriver>(sp => sp.GetRequiredService<AcpAgentDriver>());

        builder.Services.AddSingleton<ProviderDiscoveryService>();
        builder.Services.AddSingleton<INodeRuntimeProvisioner>(_ => new NodeRuntimeProvisioner());
        builder.Services.AddSingleton<CliLifecycleService>();
        builder.Services.AddSingleton<DelegationService>();
        builder.Services.AddSingleton<GroupChatOrchestrator>();
        builder.Services.AddSingleton<ArenaService>();
        builder.Services.AddSingleton(_ => new UpdateService(
            dataDir: dataDir,
            isDesktop: desktopBridge is not null,
            requestQuit: desktopBridge is not null ? () => desktopBridge.QuitApplication() : null));

        var app = builder.Build();
        app.Lifetime.ApplicationStopped.Register(app.Services.GetRequiredService<AppDatabase>().ClearConnectionPool);
        if (desktopBridge is not null) ArgumentException.ThrowIfNullOrEmpty(desktopSession);

        if (desktopBridge is not null)
        {
            var orch = app.Services.GetRequiredService<GroupChatOrchestrator>();
            orch.SetNotifier((title, msg, convId) =>
            {
                desktopBridge.ShowNotification(title, msg, convId);
                return Task.CompletedTask;
            });
        }

        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api"))
            {
                var origin = ctx.Request.Headers.Origin.ToString();
                if ((!string.IsNullOrEmpty(origin) && origin != $"{ctx.Request.Scheme}://{ctx.Request.Host}") ||
                    (desktopSession is not null && ctx.Request.Headers["X-Chorus-Session"] != desktopSession))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                ctx.Response.Headers.CacheControl = "no-store";
            }
            if (ctx.Request.Path.StartsWithSegments("/preview-session"))
            {
                ctx.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'self'";
                ctx.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            }
            else
            {
                ctx.Response.Headers["X-Frame-Options"] = "DENY";
            }
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            try { await next(); }
            catch (InvalidOperationException ex) when (!ctx.Response.HasStarted && ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();

        var jsonOpts = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
        MapPreferences(app);
        MapDesktop(app, dataDir, desktopBridge, pickFolderAsync);
        MapLibrary(app);
        MapWorkspace(app);
        MapAgents(app, jsonOpts);
        MapConversations(app);
        MapMessages(app);
        MapTasks(app);
        MapGit(app);
        MapTerminal(app);
        MapEvents(app, jsonOpts);
        return app;
    }

    private static void MapPreferences(WebApplication app)
    {
        app.MapGet("/api/usage", (string? group, long? messageId, AppDatabase db) => Results.Ok(db.UsageBreakdown(group, messageId)));
        app.MapGet("/api/preferences", (AppDatabase db) => Results.Ok(db.GetWorkspacePreferences()));
        app.MapPut("/api/preferences/project", (ProjectPreferences req, AppDatabase db) => Results.Ok(db.SaveProjectPreference(req)));
        app.MapPut("/api/preferences/draft", (SavedDraft req, AppDatabase db) =>
        {
            db.SaveDraft(req);
            return Results.NoContent();
        });
        app.MapPut("/api/conversations/{id}/permission", (string id, RoomPreference req, AppDatabase db) =>
        {
            db.SaveRoomPermission(id, req.Permission);
            return Results.Ok(new { effective = db.GetEffectiveSettings(id).PermissionPolicy });
        });
        app.MapPut("/api/conversations/{id}/pins/{messageId:long}", (string id, long messageId, bool pinned, bool? requirement, AppDatabase db) =>
        {
            db.SetPin(id, messageId, pinned, requirement == true);
            return Results.NoContent();
        });
        app.MapGet("/api/conversations/{id}/context", async (string id, long? before, int? limit, AppDatabase db, GitWorktreeService git) =>
        {
            var room = db.GetConversation(id);
            if (room is null) return Results.NotFound();
            var root = string.IsNullOrEmpty(room.WorktreePath) ? room.WorkspacePath : room.WorktreePath;
            var status = "";
            try { if (before is null) status = (await git.GetDiffSummaryAsync(root, listOnly: true)).StatusShort; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { status = "工作区状态不可用"; }
            return Results.Ok(db.HandoffContext(id, before, limit, status));
        });

        app.MapGet("/api/settings", (AppDatabase db) => Results.Ok(db.GetAppSettings()));

        app.MapPut("/api/settings", (AppSettings req, AppDatabase db) =>
            Results.Ok(db.UpdateAppSettings(prev => RecordDefaultWorkspace(prev, req))));

        app.MapPatch("/api/settings", (System.Text.Json.Nodes.JsonObject patch, AppDatabase db) =>
        {
            try
            {
                return Results.Ok(db.UpdateAppSettings(current =>
                {
                    var fields = JsonSerializer.SerializeToNode(current, JsonSerializerOptions.Web)!.AsObject();
                    foreach (var (key, value) in patch)
                    {
                        if (!fields.ContainsKey(key)) throw new JsonException();
                        fields[key] = value?.DeepClone();
                    }
                    var next = fields.Deserialize<AppSettings>(JsonSerializerOptions.Web)!;
                    if (patch.ContainsKey("modelDefaultEfforts") && next.ModelDefaultEfforts != null)
                    {
                        // Each picker edits one model. Normalization removes entries reset to auto.
                        foreach (var (model, effort) in next.ModelDefaultEfforts)
                            current.ModelDefaultEfforts[model] = effort;
                        next.ModelDefaultEfforts = current.ModelDefaultEfforts;
                    }
                    return patch.ContainsKey("defaultWorkspace") ? RecordDefaultWorkspace(current, next) : next;
                }));
            }
            catch (JsonException) { return BadRequestError("设置字段或格式无效。"); }
        });

        app.MapGet("/api/stats", (string? conversationId, AppDatabase db) =>
            Results.Ok(db.GetUsageStats(conversationId)));
    }

    private static void MapDesktop(WebApplication app, string dataDir, IDesktopHostBridge? desktopBridge, Func<Task<string?>>? pickFolderAsync)
    {
        app.MapGet("/api/system/info", (AppDatabase db) => Results.Ok(new
        {
            isDesktop = desktopBridge is not null,
            dataDir,
            dbPath = db.DbPath,
            lastViewed = db.GetLastViewed(),
            userProfileDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            version = AppVersion.Current
        }));

        app.MapGet("/api/update/status", (UpdateService updater) => Results.Ok(updater.GetStatus()));
        app.MapPost("/api/update/check", async (UpdateService updater, CancellationToken ct) =>
            Results.Ok(await updater.CheckForUpdatesAsync(ct)));
        app.MapPost("/api/update/download", (UpdateService updater) => Results.Ok(updater.StartDownload()));
        app.MapPost("/api/update/apply", (UpdateService updater) => Results.Ok(updater.ApplyUpdate()));

        app.MapPost("/api/system/pick-folder", async () =>
        {
            if (desktopBridge is not null)
            {
                var picked = await desktopBridge.PickFolderAsync();
                return Results.Ok(new { supported = true, path = picked });
            }

            if (pickFolderAsync is null)
                return Results.Ok(new { supported = false, path = (string?)null });

            var selected = await pickFolderAsync();
            return Results.Ok(new { supported = true, path = selected });
        });

        app.MapPost("/api/system/pick-file", async () =>
        {
            if (desktopBridge is null)
                return Results.Ok(new { supported = false, path = (string?)null });

            var picked = await desktopBridge.PickFileAsync();
            return Results.Ok(new { supported = true, path = picked });
        });

        app.MapPost("/api/system/open-folder", (OpenFolderRequest? req) =>
        {
            var target = string.IsNullOrWhiteSpace(req?.Path) ? dataDir : req!.Path!.Trim();
            if (desktopBridge is null)
                return Results.Ok(new { supported = false, opened = false });

            var opened = desktopBridge.OpenPathInExplorer(target);
            return Results.Ok(new { supported = true, opened });
        });

        app.MapPost("/api/system/open-in-ide", (OpenIdeRequest req, AppDatabase db, WorkspaceToolService ws) =>
        {
            var target = string.IsNullOrWhiteSpace(req.Path) ? db.GetAppSettings().DefaultWorkspace : req.Path.Trim();
            var opened = ws.OpenInExternalTool(target, req.Tool);
            return Results.Ok(new { opened });
        });

        app.MapPost("/api/system/window/minimize", () =>
        {
            if (desktopBridge is null) return Results.Ok(new { supported = false });
            desktopBridge.MinimizeWindow();
            return Results.Ok(new { supported = true });
        });

        app.MapPost("/api/system/window/toggle-maximize", () =>
        {
            if (desktopBridge is null) return Results.Ok(new { supported = false, maximized = false });
            var maximized = desktopBridge.ToggleMaximizeWindow();
            return Results.Ok(new { supported = true, maximized });
        });

        app.MapPost("/api/system/window/close", () =>
        {
            if (desktopBridge is null) return Results.Ok(new { supported = false, action = "unsupported" });
            var action = desktopBridge.RequestCloseWindow();
            return Results.Ok(new { supported = true, action });
        });

        app.MapPost("/api/system/window/hide-to-tray", (CloseDecisionRequest? req, AppDatabase db) =>
        {
            RememberCloseAction(db, req, CloseActions.Minimize);
            if (desktopBridge is null) return Results.Ok(new { supported = false });
            desktopBridge.HideToTray();
            return Results.Ok(new { supported = true });
        });

        app.MapPost("/api/system/window/quit", (CloseDecisionRequest? req, AppDatabase db) =>
        {
            RememberCloseAction(db, req, CloseActions.Exit);
            if (desktopBridge is null) return Results.Ok(new { supported = false });
            desktopBridge.QuitApplication();
            return Results.Ok(new { supported = true });
        });
    }

    private static void MapLibrary(WebApplication app)
    {
        app.MapGet("/api/team-roles", () => Results.Ok(TeamRoleCatalog.All));

        app.MapGet("/api/presets", (AppDatabase db) => Results.Ok(GetMergedTeams(db)));

        app.MapPost("/api/presets", (CreatePresetRequest req, AppDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return BadRequestError("团队名称不能为空。");
            return Results.Ok(db.UpsertCustomPreset(BuildPreset($"pre_{Guid.NewGuid():N}"[..14], true, req)));
        });

        app.MapPut("/api/presets/{id}", (string id, CreatePresetRequest req, AppDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return BadRequestError("团队名称不能为空。");
            var preset = BuildPreset(id, !IsBuiltInTeamId(id), req);
            db.UpsertCustomPreset(preset);
            return Results.Ok(FindMergedTeam(db, id) ?? preset);
        });

        app.MapPost("/api/presets/{id}/reset", (string id, AppDatabase db) =>
        {
            if (!IsBuiltInTeamId(id))
                return BadRequestError("仅内置团队支持恢复默认配置。");
            db.DeleteCustomPreset(id);
            var restored = FindMergedTeam(db, id);
            return restored is not null ? Results.Ok(restored) : Results.NotFound();
        });

        app.MapPost("/api/teams/{id}/launch", async (string id, LaunchTeamRequest? req, AppDatabase db, GitWorktreeService git) =>
        {
            var team = FindMergedTeam(db, id);
            if (team is null) return Results.NotFound(new { error = "未找到指定的团队。" });

            var usableAgents = db.GetAgents()
                .Where(a => a.Installed && a.Enabled && a.Driver != AgentDriverType.OpenAiCompatible)
                .ToList();
            if (usableAgents.Count == 0)
                return BadRequestError("当前没有已安装并启用的本地智能体，请先在设置中安装或启用 CLI。");

            var workspace = !string.IsNullOrWhiteSpace(req?.WorkspacePath)
                ? req!.WorkspacePath!.Trim()
                : db.GetAppSettings().DefaultWorkspace;
            if (string.IsNullOrWhiteSpace(workspace))
                workspace = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            workspace = WorkspacePath.Require(workspace);

            var title = !string.IsNullOrWhiteSpace(req?.Title) ? req.Title.Trim() : team.Name;
            var roles = new List<CreateMemberInput>();
            foreach (var role in team.Roles)
            {
                if (role is null) return BadRequestError("团队中有空角色，请先编辑团队。");
                var agent = string.IsNullOrWhiteSpace(role.AgentId)
                    ? usableAgents[roles.Count % usableAgents.Count]
                    : usableAgents.FirstOrDefault(a => a.Id.Equals(role.AgentId, StringComparison.OrdinalIgnoreCase));
                if (agent is null)
                    return Results.Conflict(new { error = $"角色“{role.RoleTitle}”指定的智能体 {role.AgentId} 不可用或仅作模型提供方，请在团队设置中改选本地 CLI。" });
                roles.Add(new CreateMemberInput(agent.Id, role.RolePrompt, role.IsModerator,
                    role.ModelOverride, role.RoleTitle, role.Handle, RoleKey: role.RoleKey));
            }
            if (roles.Count == 0)
                roles.Add(new CreateMemberInput(usableAgents[0].Id, IsModerator: true, DisplayName: usableAgents[0].Name));

            return await CreateRoomAsync(db, git, title, ConversationKinds.Group, team.GroupMode,
                team.MaxAutoHops, workspace, req?.UseWorktree ?? team.UseWorktree, roles, team, team.RequireStageApproval);
        });

        app.MapDelete("/api/presets/{id}", (string id, AppDatabase db) =>
        {
            if (IsBuiltInTeamId(id))
                return BadRequestError("内置团队不可删除，可点击编辑或恢复默认。");
            return db.DeleteCustomPreset(id) ? Results.NoContent() : Results.NotFound();
        });

        app.MapGet("/api/prompts", (AppDatabase db) => Results.Ok(db.GetPromptRecipes()));

        app.MapPost("/api/prompts", (UpsertPromptRecipeRequest req, AppDatabase db) =>
            SavePrompt(db, req.Id ?? string.Empty, req));

        app.MapPut("/api/prompts/{id}", (string id, UpsertPromptRecipeRequest req, AppDatabase db) =>
            SavePrompt(db, id, req));

        app.MapDelete("/api/prompts/{id}", (string id, AppDatabase db) =>
            db.DeletePromptRecipe(id) ? Results.NoContent() : Results.NotFound());

        app.MapGet("/api/library/export", (AppDatabase db) =>
            Results.Ok(new LibraryExportBundle(db.GetPromptRecipes(), db.GetCustomPresets())));

        app.MapPost("/api/library/import", (LibraryExportBundle bundle, AppDatabase db) =>
        {
            var prompts = bundle.Prompts ?? [];
            var teams = bundle.Presets ?? [];
            if (prompts.Any(p => p is null || string.IsNullOrWhiteSpace(p.Title) || string.IsNullOrWhiteSpace(p.Content)))
                return BadRequestError("有配方缺少标题或正文，请检查导入文件。");
            if (teams.Any(t => t is null || string.IsNullOrWhiteSpace(t.Name) || t.Roles is null || t.Roles.Any(r => r is null)))
                return BadRequestError("有团队缺少名称或角色配置，请检查导入文件。");

            db.ImportLibrary(prompts, teams);
            return Results.Ok(new { promptCount = prompts.Count, presetCount = teams.Count });
        });
    }

    private static void MapWorkspace(WebApplication app)
    {
        app.MapGet("/api/workspace/rules", (string? workspacePath, AppDatabase db, WorkspaceToolService ws) =>
        {
            var settings = db.GetAppSettings();
            var root = string.IsNullOrWhiteSpace(workspacePath) ? settings.DefaultWorkspace : workspacePath;
            var (resp, _) = ws.LoadProjectRules(root, settings.AutoInjectProjectRules);
            return Results.Ok(resp);
        });

        app.MapPut("/api/workspace/rules", (SaveProjectRuleRequest req, AppDatabase db, WorkspaceToolService ws) =>
            Results.Ok(ws.SaveProjectRuleFile(
                ResolveWorkspaceRoot(db, req.WorkspacePath), req.FileName, req.Content)));

        app.MapGet("/api/search", (string? q, int? limit, string? project, string? role, AppDatabase db, CancellationToken ct) =>
            Results.Ok(db.SearchMessagesGlobal(q ?? string.Empty, limit ?? 50, project, role, ct)));

        app.MapPut("/api/inbox/{id}/{flag}", (string id, string flag, long value, AppDatabase db) =>
        {
            db.SetReadingState(id, flag, value);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/inbox", (AppDatabase db, ApprovalService approvals, GroupChatOrchestrator orch) =>
        {
            var (activity, rooms) = db.ReadInbox();
            return Results.Ok(new {
                activity, running = rooms.Where(orch.IsRunning),
                approvals = approvals.GetPending().Where(a => rooms.Contains(a.ConversationId))
            });
        });

        app.MapGet("/api/system/ports", async (HttpContext ctx, WorkspaceToolService ws) =>
        {
            var ownPort = ctx.Connection.LocalPort;
            return Results.Ok(await ws.GetListeningDevPortsAsync(ownPort));
        });

        app.MapGet("/api/workspace/files", (string? workspacePath, string? q, int? limit, AppDatabase db, WorkspaceToolService ws) =>
        {
            var root = ResolveWorkspaceRoot(db, workspacePath);
            return Results.Ok(ws.SearchWorkspaceFiles(root, q, limit ?? 40));
        });

        app.MapGet("/api/workspace/inspect", (string path, string? workspacePath, AppDatabase db, WorkspaceToolService ws) =>
        {
            var root = ResolveWorkspaceRoot(db, workspacePath);
            return Results.Ok(ws.InspectLocalPath(path, root));
        });

        app.MapGet("/preview-session/{token}/{*assetPath}", (string token, string assetPath, HttpContext ctx, WorkspaceToolService ws) =>
        {
            var resolved = ws.ResolvePreviewSessionAsset(token, assetPath);
            if (resolved is null) return Results.NotFound();
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Cache-Control"] = "no-store";
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            return Results.File(resolved.Value.FullPath, resolved.Value.MimeType, enableRangeProcessing: true);
        });

        app.MapPost("/api/system/open-external", (OpenExternalRequest req, AppDatabase db, WorkspaceToolService ws) =>
        {
            var root = ResolveWorkspaceRoot(db, req.WorkspacePath);
            var effectiveReq = req with { WorkspacePath = root };
            var res = ws.OpenExternalPath(effectiveReq);
            return res.Opened ? Results.Ok(res) : Results.BadRequest(res);
        });

        app.MapPost("/api/attachments/image", async (UploadImageRequest req, WorkspaceToolService ws) =>
            Results.Ok(await ws.SaveBase64ImageAsync(req.DataUrl, req.FileName)));

        app.MapPost("/api/attachments/file", async (UploadFileRequest req, WorkspaceToolService ws) =>
            Results.Ok(await ws.SaveBase64FileAsync(req.Base64Content, req.FileName)));

        app.MapGet("/api/attachments/{fileName}", (string fileName, WorkspaceToolService ws) =>
        {
            var full = ws.ResolveAttachmentPath(fileName);
            if (full is null) return Results.NotFound();
            var ext = Path.GetExtension(full).ToLowerInvariant();
            var mime = ext switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".webp" => "image/webp",
                ".gif" => "image/gif",
                ".png" => "image/png",
                _ => "application/octet-stream"
            };
            return Results.File(full, mime);
        });
    }

    private static void MapAgents(WebApplication app, JsonSerializerOptions jsonOpts)
    {
        app.MapGet("/api/agents/discovery-status", (ProviderDiscoveryService svc) => Results.Ok(new { pending = svc.Pending, error = svc.Error }));

        app.MapGet("/api/agents", (AppDatabase db) => Results.Ok(db.GetAgents()));

        app.MapPost("/api/agents/discover", async (ProviderDiscoveryService svc) => Results.Ok(await svc.DiscoverAndSyncAsync()));

        app.MapPost("/api/agents", (UpsertAgentRequest req, AppDatabase db, ProviderDiscoveryService svc, AcpAgentDriver acpDriver) =>
            SaveAgentAsync(null, req, db, svc, acpDriver));
        app.MapPut("/api/agents/{id}", (string id, UpsertAgentRequest req, AppDatabase db, ProviderDiscoveryService svc, AcpAgentDriver acpDriver) =>
            SaveAgentAsync(id, req, db, svc, acpDriver));

        app.MapPost("/api/agents/{id}/install", async (string id, bool? upgrade, HttpContext ctx, CliLifecycleService lifecycle, CancellationToken ct) =>
        {
            ctx.Response.ContentType = "application/x-ndjson; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            var streamLock = new SemaphoreSlim(1, 1);

            async Task EmitAsync(object payload)
            {
                await streamLock.WaitAsync(CancellationToken.None);
                try
                {
                    var line = JsonSerializer.Serialize(payload, jsonOpts) + "\n";
                    await ctx.Response.WriteAsync(line, CancellationToken.None);
                    await ctx.Response.Body.FlushAsync(CancellationToken.None);
                }
                finally
                {
                    streamLock.Release();
                }
            }

            var (ok, message, updatedAgent) = await lifecycle.InstallOrUpgradeAsync(
                id,
                upgrade == true,
                (kind, text) => EmitAsync(new { type = "log", kind, text }),
                ct);

            await EmitAsync(new { type = "done", ok, message, agent = updatedAgent });
        });

        app.MapPost("/api/agents/{id}/login", (string id, AppDatabase db) =>
        {
            var agent = db.GetAgent(id);
            if (agent is null) return Results.NotFound(new { error = "未找到该智能体。" });
            var (ok, message, command) = CliLifecycleService.LaunchNativeLogin(agent);
            return ok
                ? Results.Ok(new { ok = true, message, command })
                : Results.BadRequest(new { error = message, command });
        });

        app.MapPost("/api/agents/{id}/refresh-auth", ProbeAgentAsync);
        app.MapPost("/api/agents/{id}/refresh-models", ProbeAgentAsync);

        app.MapPost("/api/relays/probe-models", async (ProbeRelayModelsRequest req, AppDatabase db, CancellationToken ct) =>
        {
            var (_, tempAgent) = PrepareRelayPreview(db, req.AgentId, req.Protocol, req.CustomBaseUrl, req.CustomApiKey);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var (models, status, suggestedEndpoint) = await CliModelDiscoveryService.ProbeRelayModelsAsync(tempAgent, ct);
            return Results.Ok(new
            {
                ok = models.Count > 0,
                models,
                status,
                latencyMs = sw.ElapsedMilliseconds,
                suggestedEndpoint
            });
        });

        app.MapPost("/api/relays/test-connection", async (TestRelayConnectionRequest req, AppDatabase db, CancellationToken ct) =>
        {
            var (savedAgent, tempAgent) = PrepareRelayPreview(db, req.AgentId, req.Protocol, req.CustomBaseUrl, req.CustomApiKey);
            var (ok, statusCode, latencyMs, model, message) = await OpenAiCompatibleDriver.TestConnectionAsync(tempAgent, req.Model, ct);
            var configured = string.IsNullOrEmpty(tempAgent.DefaultModel) ? tempAgent.CliDefaultModel : tempAgent.DefaultModel;
            var recorded = savedAgent != null && (string.IsNullOrWhiteSpace(req.Model) || req.Model.Trim() == configured)
                && db.RecordRelayCheck(savedAgent.Id, model, latencyMs, ok, tempAgent);
            return Results.Ok(new { ok, statusCode, latencyMs, model, message, recorded });
        });

        app.MapDelete("/api/agents/{id}", (string id, AppDatabase db, AcpAgentDriver acpDriver) =>
        {
            if (!db.DeleteAgent(id)) return Results.NotFound();
            acpDriver.ResetClient(id);
            return Results.NoContent();
        });
    }

    private static void MapConversations(WebApplication app)
    {
        app.MapGet("/api/conversations", (AppDatabase db, GroupChatOrchestrator orchestrator) =>
        {
            var (rooms, members) = db.ReadSidebar();
            var list = rooms.Select(c => new
            {
                conversation = c,
                members = members[c.Id],
                running = orchestrator.IsRunning(c.Id)
            });
            return Results.Ok(list);
        });

        app.MapPost("/api/conversations", async (CreateConversationRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var kind = req.Kind == ConversationKinds.Direct ? ConversationKinds.Direct : ConversationKinds.Group;
            var mode = GroupModes.IsValid(req.GroupMode) ? req.GroupMode! : GroupModes.Mention;
            var workspace = string.IsNullOrWhiteSpace(req.WorkspacePath)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : req.WorkspacePath.Trim();

            workspace = WorkspacePath.Require(workspace);

            var title = string.IsNullOrWhiteSpace(req.Title)
                ? (kind == ConversationKinds.Group ? "新协同群聊" : "新单聊线程")
                : req.Title.Trim();

            var maxHops = req.MaxAutoHops ?? (kind == ConversationKinds.Group ? db.GetAppSettings().DefaultMaxAutoHops : 3);
            var team = kind == ConversationKinds.Group && req.TeamId != null
                ? GetMergedTeams(db).FirstOrDefault(t => t.Id == req.TeamId) : null;
            var requireStageApproval = req.RequireStageApproval
                ?? (kind == ConversationKinds.Group && (team?.RequireStageApproval ?? db.GetAppSettings().DefaultRequireStageApproval));
            return await CreateRoomAsync(db, git, title, kind, mode, maxHops, workspace, req.UseWorktree, req.Members ?? [], team, requireStageApproval);
        });

        app.MapGet("/api/conversations/{id}", (string id, GroupChatOrchestrator orch, EventBus bus) =>
        {
            if (orch.GetDetail(id) is not { } detail) return Results.NotFound();
            bus.RestoreStreaming(detail.Messages);
            return Results.Ok(detail);
        });
        app.MapGet("/api/conversations/{id}/messages", (string id, long? before, long? after, AppDatabase db, EventBus bus) =>
        {
            var page = db.GetMessagePage(id, before, after);
            bus.RestoreStreaming(page.Messages);
            return Results.Ok(page);
        });
        app.MapPost("/api/conversations/{id}/viewed", (string id, AppDatabase db) => { db.SetLastViewed(id); return Results.NoContent(); });

        app.MapPatch("/api/conversations/{id}", (string id, UpdateConversationRequest req, GroupChatOrchestrator orch) =>
        {
            var path = string.IsNullOrWhiteSpace(req.WorkspacePath) ? null : WorkspacePath.Require(req.WorkspacePath);
            try
            {
                var room = orch.PatchConversation(id, req with { WorkspacePath = path });
                return room is null ? Results.NotFound() : Results.Ok(room);
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        app.MapDelete("/api/conversations/{id}", (string id, GroupChatOrchestrator orch) =>
            DeleteHistoryAsync(orch, id));

        // ---- Members API ----

        app.MapPost("/api/conversations/{id}/members", (string id, AddMemberRequest req, AppDatabase db, GroupChatOrchestrator orch) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var agent = db.GetAgent(req.AgentId);
            if (agent is null) return BadRequestError("智能体不存在。");
            if (agent.Driver == AgentDriverType.OpenAiCompatible)
                return Results.BadRequest(new { error = $"「{agent.Name}」是模型提供方，不能直接添加为执行成员；请选择本地 CLI 智能体，并在模型下拉框中选用此提供方的模型。" });

            var edit = new UpdateMemberRequest(req.RolePrompt, req.IsModerator, false, req.ModelOverride,
                req.DisplayName, req.MemberHandle, req.AgentId, req.ReasoningEffortOverride, req.RoleKey);
            try
            {
                return orch.EditMember(id, null, edit, agent) is { } members ? Results.Ok(members) : Results.NotFound();
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        app.MapGet("/api/conversations/{id}/members/{memberId}/switch-preview", async (
            string id, string memberId, string? query, GroupChatOrchestrator orch) =>
            Results.Ok(await orch.PreviewSwitchAsync(id, memberId, query)));

        app.MapPost("/api/conversations/{id}/members/{memberId}/switch", async (
            string id, string memberId, AgentSwitchRequest request, GroupChatOrchestrator orch, CancellationToken ct) =>
        {
            try { return Results.Ok(await orch.SwitchAgentAsync(id, memberId, request, ct)); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        app.MapPatch("/api/conversations/{id}/members/{memberId}", async (
            string id, string memberId, UpdateMemberRequest req, AppDatabase db, GroupChatOrchestrator orch) =>
        {
            try
            {
                if (req.AgentId is { Length: > 0 } target)
                {
                    var current = db.GetMember(memberId);
                    if (current?.ConversationId != id) return Results.NotFound();
                    if (target.Trim() != current.AgentId)
                    {
                        await orch.SwitchAgentAsync(id, memberId, new AgentSwitchRequest(target, current.AgentId,
                            req.ModelOverride, req.ReasoningEffortOverride, ExpectedModel: current.ModelOverride,
                            ExpectedReasoningEffort: current.ReasoningEffortOverride) { MemberEdit = req });
                        return Results.Ok(db.GetMembers(id));
                    }
                }
                return orch.EditMember(id, memberId, req) is { } members ? Results.Ok(members) : Results.NotFound();
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        app.MapDelete("/api/conversations/{id}/members/{memberId}", (
            string id, string memberId, GroupChatOrchestrator orch) =>
        {
            try { return orch.DeleteMember(id, memberId) is { } members ? Results.Ok(members) : Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        app.MapGet("/api/conversations/{id}/export/markdown", (string id, AppDatabase db) =>
        {
            var md = db.BuildConversationMarkdownExport(id);
            if (md is null) return Results.NotFound();
            var conv = db.GetConversation(id);
            return Results.Ok(new { title = conv?.Title ?? id, markdown = md });
        });
    }

    private static void MapMessages(WebApplication app)
    {
        app.MapPost("/api/conversations/{id}/messages", async (
            string id,
            SendMessageRequest req,
            GroupChatOrchestrator orch) =>
        {
            var hasContent = !string.IsNullOrWhiteSpace(req.Content);
            var hasFiles = req.FilePaths is { Count: > 0 };
            var hasAttachments = req.Attachments is { Count: > 0 };
            if (!hasContent && !hasFiles && !hasAttachments)
                return BadRequestError("消息内容或附件不能为空。");

            var effectiveContent = hasContent
                ? req.Content.Trim()
                : (req.Attachments?.Any(a => a.Kind == "image") == true ? "请查看附带的图片。" : "请查看附带的文件。");

            try
            {
                var (msg, queued, queue) = await orch.SubmitUserMessageAsync(id, effectiveContent, req.FilePaths, req.Attachments, req.Mode, req.RecipientMemberId);
                if (queued is not null)
                    return Results.Ok(new { queued = true, item = queued, queue });
                return Results.Ok(msg);
            }
            catch (InvalidOperationException ex)
            {
                return NotFoundOrBadRequest(ex);
            }
        });

        app.MapGet("/api/conversations/{id}/queue", (string id, AppDatabase db, GroupChatOrchestrator orch) =>
            db.GetConversation(id) is null
                ? Results.NotFound()
                : Results.Ok(new { items = orch.GetQueuedMessages(id) }));

        app.MapDelete("/api/conversations/{id}/queue/{queueId}", (string id, string queueId, GroupChatOrchestrator orch) =>
        {
            if (!orch.RemoveQueuedMessage(id, queueId, out var removed) || removed is null)
                return Results.NotFound(new { error = "排队消息不存在。" });
            return Results.Ok(new { ok = true, removed, items = orch.GetQueuedMessages(id) });
        });

        app.MapPost("/api/conversations/{id}/queue/{queueId}/interject", async (string id, string queueId, GroupChatOrchestrator orch) =>
        {
            try
            {
                var msg = await orch.PromoteQueuedMessageAsync(id, queueId);
                return Results.Ok(msg);
            }
            catch (InvalidOperationException ex)
            {
                return NotFoundOrBadRequest(ex);
            }
        });

        app.MapPost("/api/conversations/{id}/messages/{msgId:long}/translate-thinking", async (
            string id, long msgId, ThinkingTranslationRequest? req, GroupChatOrchestrator orch, CancellationToken ct) =>
        {
            if (req is null) return BadRequestError("翻译请求无效。");
            return Results.Ok(new { translations = await orch.TranslateThinkingAsync(id, msgId, req, ct) });
        });

        app.MapPost("/api/conversations/{id}/messages/{msgId:long}/retry", async (
            string id, long msgId, string? agentId, string? model, GroupChatOrchestrator orch) =>
        {
            await orch.RetryAgentMessageAsync(id, msgId, agentId, model);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/conversations/{id}/slash", async (
            string id,
            SlashCommandRequest req,
            GroupChatOrchestrator orch) =>
        {
            if (string.IsNullOrWhiteSpace(req.Command))
                return BadRequestError("命令不能为空。");

            try
            {
                var (ok, message, sysMsg) = await orch.ExecuteSlashCommandAsync(id, req.Command);
                return ok ? Results.Ok(new { ok, message, systemMessage = sysMsg }) : Results.BadRequest(new { error = message });
            }
            catch (InvalidOperationException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
        });

        app.MapGet("/api/conversations/{id}/checkpoints", (string id, AppDatabase db) =>
            Results.Ok(db.GetCheckpoints(id)));

        app.MapDelete("/api/conversations/{id}/checkpoints/{cpId}", (string id, string cpId, GroupChatOrchestrator orch) =>
            DeleteHistoryAsync(orch, id, cpId));

        app.MapPost("/api/conversations/{id}/checkpoints/{cpId}/restore", async (
            string id,
            string cpId,
            RestoreCheckpointRequest req,
            GroupChatOrchestrator orch) =>
        {
            var (ok, message, detail) = await orch.RestoreCheckpointAsync(id, cpId, req);
            return ok ? Results.Ok(new { ok, message, detail }) : Results.BadRequest(new { error = message });
        });

        app.MapPost("/api/conversations/{id}/fork", async (
            string id, ForkConversationRequest req, GroupChatOrchestrator orch) =>
            Results.Ok(await orch.ForkConversationAsync(id, req)));

        app.MapPost("/api/conversations/{id}/summarize", async (
            string id, SummarizeRequest req, GroupChatOrchestrator orch, CancellationToken ct) =>
            Results.Ok(new { content = await orch.GenerateSummaryAsync(id, req, ct) }));

        app.MapPost("/api/conversations/{id}/system-message", (
            string id,
            SystemMessageRequest req,
            AppDatabase db,
            EventBus bus) =>
        {
            if (string.IsNullOrWhiteSpace(req.Content))
                return BadRequestError("消息内容不能为空。");
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();

            var title = string.IsNullOrWhiteSpace(req.Title) ? "群聊总结" : req.Title.Trim();
            var sys = db.InsertMessage(ChatMessage.Notice(id, title, req.Content.Trim()));
            db.TouchConversation(id);
            bus.Publish(id, "message_completed", sys);
            return Results.Ok(sys);
        });
    }

    private static void MapTasks(WebApplication app)
    {
        app.MapGet("/api/conversations/{id}/approvals", (string id, ApprovalService approvals) =>
            Results.Ok(approvals.GetPending(id)));

        app.MapPost("/api/approvals/{approvalId}/resolve", (string approvalId, ResolveApprovalRequest req, ApprovalService approvals) =>
            approvals.ResolveApproval(approvalId, req.Approved) ? Results.Ok(new { resolved = true }) : Results.NotFound());

        app.MapPost("/api/conversations/{id}/resume", (string id, long triggerId, string? mode, int? extraHops, AppDatabase db, GroupChatOrchestrator orch) =>
        {
            try
            {
                orch.ResumeRun(id, triggerId, mode, extraHops ?? 3);
                var conv = db.GetConversation(id);
                return Results.Ok(new { ok = true, maxAutoHops = conv?.MaxAutoHops });
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        app.MapPost("/api/conversations/{id}/stop", (string id, GroupChatOrchestrator orch) =>
        {
            var stopped = orch.StopConversation(id);
            return Results.Ok(new { stopped });
        });

        app.MapPost("/api/conversations/{id}/handoff", async (
            string id, HandoffRequest req, GroupChatOrchestrator orch) =>
            Results.Ok(await orch.CreateHandoffAsync(id, req)));

        app.MapGet("/api/conversations/{id}/tasks", (string id, AppDatabase db) =>
            Results.Ok(db.GetTasks(id)));

        app.MapPost("/api/conversations/{id}/delegate", async (
            string id,
            DelegateTaskRequest req,
            DelegationService delegation) =>
        {
            if (string.IsNullOrWhiteSpace(req.Prompt))
                return BadRequestError("委派提示词不能为空。");

            return Results.Ok(await delegation.StartDelegationAsync(
                    id,
                    parentAgentId: "user",
                    targetAgentIdOrHandle: req.TargetAgentId,
                    title: string.IsNullOrWhiteSpace(req.Title) ? "手动委派子任务" : req.Title.Trim(),
                    prompt: req.Prompt.Trim(),
                    useWorktree: req.UseWorktree,
                    dependencies: req.Dependencies
                ));
        });

        app.MapPost("/api/tasks/{taskId}/step", (string taskId, bool accept, DelegationService delegation, AppDatabase db, GroupChatOrchestrator orch) =>
        {
            if (!accept && db.GetTask(taskId) is { } task && orch.IsRunning(task.ChildConversationId))
                return Results.Conflict(new { error = "子会话正在执行。" });
            delegation.ChangeStep(taskId, accept);
            return Results.Ok(db.GetTask(taskId));
        });

        app.MapPost("/api/tasks/{taskId}/cancel", (string taskId, DelegationService delegation) =>
        {
            var ok = delegation.CancelTask(taskId);
            return ok ? Results.Ok(new { cancelled = true }) : Results.NotFound();
        });

        app.MapGet("/api/arena", (AppDatabase db) => Results.Ok(db.GetArenaRuns()));

        app.MapPost("/api/arena/start", async (StartArenaRequest req, ArenaService arena) =>
            Results.Ok(await arena.StartArenaAsync(req)));

        app.MapGet("/api/arena/{arenaId}", async (string arenaId, ArenaService arena) =>
        {
            var detail = await arena.GetArenaDetailAsync(arenaId);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        app.MapPost("/api/arena/{arenaId}/check", async (string arenaId, ArenaCheckRequest req, ArenaService arena, WorkspaceToolService tools, CancellationToken ct) =>
            Results.Ok(await arena.CheckAsync(arenaId, req, tools, ct)));

        app.MapPost("/api/arena/{arenaId}/adopt", async (string arenaId, AdoptArenaRequest req, ArenaService arena) =>
        {
            var (ok, msg) = await arena.AdoptWinnerAsync(arenaId, req);
            return ok ? Results.Ok(new { ok = true, message = msg }) : BadRequestError(msg);
        });
    }

    private static void MapGit(WebApplication app)
    {
        app.MapGet("/api/conversations/{id}/git/diff", async (string id, AppDatabase db, GitWorktreeService git,
            string? scope, int? offset, string? file, bool? listOnly) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var cwd = ConversationWorkDir(conv);
            var managed = !string.IsNullOrWhiteSpace(conv.BranchName);
            var baseline = scope switch
            {
                "turn" => db.GetCheckpoints(id).Where(cp => cp.WorkingDirectory == cwd).MaxBy(cp => cp.MessageId)?.GitRef,
                "branch" when await git.GetRepoRootAsync(cwd) != null => await git.BranchBaseAsync(cwd),
                _ => null
            };
            if (baseline == null && scope is "turn" or "branch")
                return Results.Ok(new GitDiffResponse(false, cwd, "", "", "", scope == "turn" ? "本轮没有可用的检查点" : "当前分支没有可比较的基线"));
            var version = file == null ? null : await git.FileVersionAsync(cwd, file);
            if (version != null && baseline != null) version = $"{baseline}:{version}";
            var diff = await git.GetDiffSummaryAsync(cwd, managed && scope == null, Math.Max(0, offset ?? 0), file, baseline, listOnly == true);
            return Results.Ok(diff with { Version = version, CanMergeToMain = managed,
                RecoveryToken = scope == "local" && file == null && offset is null or 0 ? await git.LatestRecoveryTokenAsync(cwd) : null,
                TargetBranch = managed ? await GitWorktreeService.CurrentBranchAsync(conv.WorkspacePath) : null });
        });

        app.MapPost("/api/conversations/{id}/git/revert-file", async (string id, RevertFileRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var cwd = ConversationWorkDir(conv);
            if (string.IsNullOrWhiteSpace(req.Version)) return BadRequestError("请先预览并确认当前版本。");
            var (ok, err, token) = await git.DiscardFileAsync(cwd, req.FilePath, req.Version);
            return ok ? Results.Ok(new { ok = true, token }) : BadRequestError(err);
        });

        app.MapPost("/api/conversations/{id}/git/undo/{token}", async (string id, string token, AppDatabase db, GitWorktreeService git) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var cwd = ConversationWorkDir(conv);
            await git.UndoDiscardAsync(cwd, token);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/conversations/{id}/git/merge", async (string id, MergeWorktreeRequest req, AppDatabase db, GitWorktreeService git, GroupChatOrchestrator orch) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(conv.BranchName))
                return BadRequestError("当前会话未关联独立 Worktree 分支。");

            var workRoot = await git.GetRepoRootAsync(conv.WorktreePath);
            if (workRoot is null) return BadRequestError("找不到工作树，请刷新后重试。");
            var linked = db.GetConversations().Where(c => WorkspacePath.Contains(workRoot, c.WorktreePath) || WorkspacePath.Contains(workRoot, c.WorkspacePath)).ToList();
            if (linked.Any(c => orch.IsRunning(c.Id))) return Results.Conflict(new { error = "该工作树正在使用中。" });
            if (req.TargetBranch != null && await GitWorktreeService.CurrentBranchAsync(conv.WorkspacePath) != req.TargetBranch)
                return Results.Conflict(new { error = "目标分支已经改变，请刷新后确认。" });
            var (ok, msg) = await git.MergeWorktreeToMainAsync(conv.WorkspacePath, conv.BranchName, conv.WorktreePath,
                req.RemoveAfter && linked.Count == 1, req.CommitMessage);
            if (ok && req.RemoveAfter && linked.Count > 1) msg += " 其他会话仍关联此工作树，已保留。";
            if (!ok) return BadRequestError(msg);

            if (req.RemoveAfter && !Directory.Exists(conv.WorktreePath))
                db.DetachWorktree(id, conv.WorktreePath);
            return Results.Ok(new { ok = true, message = msg });
        });

        app.MapPost("/api/conversations/{id}/git/pr", async (string id, CreatePrRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var cwd = ConversationWorkDir(conv);
            var (ok, res) = await git.CreatePullRequestAsync(cwd, req.Title, req.Body);
            return ok ? Results.Ok(new { ok = true, url = res }) : BadRequestError(res);
        });

        app.MapGet("/api/git/worktrees", async (string workspacePath, GitWorktreeService git) =>
        {
            var list = await git.ListWorktreesAsync(workspacePath);
            return Results.Ok(list);
        });

        app.MapGet("/api/git/worktrees/audit", async (string? workspacePath, AppDatabase db, GitWorktreeService git) =>
        {
            var root = ResolveWorkspaceRoot(db, workspacePath);
            var convs = db.GetConversations();
            var audit = await git.AuditWorktreesAsync(root, convs);
            return Results.Ok(audit);
        });

        app.MapPost("/api/git/worktrees/cleanup", async (CleanupWorktreeRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var root = ResolveWorkspaceRoot(db, req.WorkspacePath);
            var (ok, msg) = await git.CleanupWorktreeAsync(root, req.WorktreePath, req.BranchName, req.DeleteBranch, db.GetConversations());
            return ok ? Results.Ok(new { ok = true, message = msg }) : BadRequestError(msg);
        });

        app.MapPost("/api/git/worktrees/prune-orphans", async (PruneWorktreesRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var root = ResolveWorkspaceRoot(db, req.WorkspacePath);
            var convs = db.GetConversations();
            var (count, logs) = await git.PruneOrphanWorktreesAsync(root, convs, req.DeleteMergedBranches, req.Candidates);
            return Results.Ok(new { removedCount = count, logs });
        });

        app.MapDelete("/api/git/worktrees", async (string workspacePath, string worktreePath, GitWorktreeService git, AppDatabase db) =>
        {
            var (ok, err) = await git.CleanupWorktreeAsync(workspacePath, worktreePath, null, false, db.GetConversations());
            return ok ? Results.NoContent() : BadRequestError(err);
        });
    }

    private static void MapTerminal(WebApplication app)
    {
        app.MapPost("/api/terminal/exec", async (TerminalExecRequest req, AppDatabase db, WorkspaceToolService ws, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Command))
                return BadRequestError("命令不能为空。");

            var cwd = req.WorkingDirectory;
            if (string.IsNullOrWhiteSpace(cwd) && !string.IsNullOrWhiteSpace(req.ConversationId))
            {
                var conv = db.GetConversation(req.ConversationId);
                if (conv is null) return Results.NotFound();
                cwd = ConversationWorkDir(conv);
            }
            if (string.IsNullOrWhiteSpace(cwd))
                cwd = db.GetAppSettings().DefaultWorkspace;

            cwd = WorkspacePath.Require(cwd);
            var (runId, exitCode, output) = await ws.RunTerminalCommandAsync(cwd, req.Command, ct, req.RunId);
            return Results.Ok(new { runId, exitCode, output, workingDirectory = cwd });
        });

        app.MapPost("/api/terminal/{runId}/kill", (string runId, WorkspaceToolService ws) =>
            ws.KillTerminalRun(runId) ? Results.Ok(new { killed = true }) : Results.NotFound());
    }

    private static void MapEvents(WebApplication app, JsonSerializerOptions jsonOpts)
    {
        app.MapGet("/api/inbox/events", async (HttpContext ctx, EventBus bus) =>
        {
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache, no-transform";
            using var sub = bus.Subscribe(EventBus.Inbox, out var reader);
            var abort = ctx.RequestAborted;
            try
            {
                do
                {
                    while (reader.TryRead(out _)) { }
                    await ctx.Response.WriteAsync("data: changed\n\n", abort);
                    await ctx.Response.Body.FlushAsync(abort);
                } while (await reader.WaitToReadAsync(abort));
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested) { }
        });

        app.MapGet("/api/conversations/{id}/events", async (string id, HttpContext ctx, EventBus bus, GroupChatOrchestrator orch) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache, no-transform";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.Headers.Connection = "keep-alive";

            using var sub = bus.Subscribe(id, out var reader, () => orch.GetDetail(id));
            try
            {
                var abort = ctx.RequestAborted;
                var output = ctx.Response.BodyWriter;
                await ctx.Response.WriteAsync(": connected\n\n", abort);
                using var json = new Utf8JsonWriter(output);
                using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
                var nextTick = heartbeat.WaitForNextTickAsync(abort).AsTask();
                var ready = reader.WaitToReadAsync(abort).AsTask();
                while (true)
                {
                    await Task.WhenAny(ready, nextTick);
                    if (nextTick.IsCompleted)
                    {
                        if (!await nextTick) break;
                        output.Write(": heartbeat\n\n"u8);
                        nextTick = heartbeat.WaitForNextTickAsync(abort).AsTask();
                    }
                    if (ready.IsCompleted)
                    {
                        if (!await ready) break;
                        // Limit each flush so a continuously producing room cannot starve the client.
                        long payloadBytes = 0;
                        for (var i = 0; i < 64 && reader.TryRead(out var evt); i++)
                        {
                            output.Write("event: "u8);
                            Encoding.UTF8.GetBytes(evt.Type, output);
                            output.Write("\ndata: "u8);
                            json.Reset(output);
                            JsonSerializer.Serialize(json, evt.Payload, jsonOpts);
                            json.Flush();
                            output.Write("\n\n"u8);
                            payloadBytes += json.BytesCommitted;
                            if (payloadBytes >= 64 * 1024) break;
                        }
                        ready = reader.WaitToReadAsync(abort).AsTask();
                    }
                    var written = await output.FlushAsync(abort);
                    if (written.IsCompleted || written.IsCanceled) break;
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected
            }
        });
    }

    private static async Task<IResult> CreateRoomAsync(AppDatabase db, GitWorktreeService git, string title,
        string kind, string groupMode, int maxHops, string workspace, bool useWorktree, IReadOnlyList<CreateMemberInput> roles, TeamPreset? team = null, bool requireStageApproval = false)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        var conv = new Conversation
        {
            Id = $"conv_{Guid.NewGuid():N}"[..17],
            Title = title,
            Kind = kind,
            GroupMode = GroupModes.IsValid(groupMode) ? groupMode : GroupModes.Mention,
            MaxAutoHops = AutoHopLimits.Normalize(maxHops),
            RequireStageApproval = kind == ConversationKinds.Group && requireStageApproval,
            WorkspacePath = workspace,
            CreatedAt = now,
            UpdatedAt = now
        };
        var members = new List<ConversationMember>(roles.Count);
        var handles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var agentsById = db.MemberDirectory();
        foreach (var role in roles)
        {
            if (role is null || string.IsNullOrWhiteSpace(role.AgentId) ||
                !agentsById.TryGetValue(role.AgentId, out var agent))
                return BadRequestError("所选智能体已不存在，请重新选择成员后再创建会话。");
            if (agent.Driver == AgentDriverType.OpenAiCompatible)
                return Results.BadRequest(new { error = $"「{agent.Name}」是模型提供方，不能直接作为执行成员；请选择本地 CLI 智能体并在模型列表中选用此提供方。" });
            members.Add(new ConversationMember
            {
                Id = $"mem_{Guid.NewGuid():N}"[..16],
                ConversationId = conv.Id,
                AgentId = role.AgentId,
                DisplayName = role.DisplayName?.Trim() ?? "",
                MemberHandle = MakeUniqueMemberHandle(handles, role.MemberHandle, agent.Handle),
                RoleKey = TeamRoleCatalog.Resolve(role.RoleKey, role.MemberHandle, role.DisplayName)?.Key ?? (role.RoleKey?.Trim() ?? ""),
                RolePrompt = role.RolePrompt?.Trim() ?? "",
                IsModerator = role.IsModerator,
                ModelOverride = role.ModelOverride?.Trim() ?? "",
                ReasoningEffortOverride = NormalizeMemberEffortOverride(role.ReasoningEffortOverride),
                SortOrder = members.Count
            });
        }
        if (useWorktree)
        {
            var (ok, path, branch, error) = await git.CreateWorktreeAsync(workspace, title);
            if (!ok) return Results.BadRequest(new { error });
            conv.WorktreePath = path;
            conv.BranchName = branch;
        }
        try
        {
            db.InsertConversationWithMembers(conv, members, team);
        }
        catch
        {
            if (useWorktree && await git.GetRepoRootAsync(conv.WorktreePath) is { } root)
                await git.CleanupWorktreeAsync(workspace, root, conv.BranchName, true, db.GetConversations());
            throw;
        }
        return Results.Ok(new ConversationDetailDto(conv, db.GetMembers(conv.Id), [], []));
    }

    public static bool IsBuiltInTeamId(string id) => BuiltInTeamIds.Contains(id);

    public static List<TeamPreset> GetMergedTeams(AppDatabase db)
    {
        var savedById = new Dictionary<string, TeamPreset>(StringComparer.OrdinalIgnoreCase);
        foreach (var preset in db.GetCustomPresets())
            savedById.TryAdd(preset.Id, preset);

        var merged = new List<TeamPreset>(BuiltInTeams.Count + savedById.Count);
        foreach (var builtIn in BuiltInTeams)
        {
            var overridden = savedById.TryGetValue(builtIn.Id, out var custom);
            var source = overridden ? custom! : builtIn;
            merged.Add(source with
            {
                Roles = [.. source.Roles],
                IsCustom = false,
                IsBuiltIn = true,
                IsOverridden = overridden
            });
        }

        foreach (var c in savedById.Values)
        {
            if (BuiltInTeamIds.Contains(c.Id)) continue;
            merged.Add(c with
            {
                IsCustom = true,
                IsBuiltIn = false,
                IsOverridden = false
            });
        }

        return merged;
    }

    private static TeamPreset? FindMergedTeam(AppDatabase db, string id) =>
        GetMergedTeams(db).FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));

    private static TeamPreset BuildPreset(string id, bool isCustom, CreatePresetRequest req) => new(
        Id: id,
        Name: req.Name.Trim(),
        Description: req.Description?.Trim() ?? "",
        GroupMode: GroupModes.IsValid(req.GroupMode) ? req.GroupMode : GroupModes.Mention,
        UseWorktree: req.UseWorktree,
        Roles: NormalizePresetRoles(req.Roles),
        IsCustom: isCustom,
        MaxAutoHops: AutoHopLimits.Normalize(req.MaxAutoHops),
        RequireStageApproval: req.RequireStageApproval ?? false);

    private static IResult SavePrompt(AppDatabase db, string id, UpsertPromptRecipeRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Content))
            return BadRequestError("配方标题和内容不能为空。");
        return Results.Ok(db.UpsertPromptRecipe(new PromptRecipe
        {
            Id = id,
            Title = req.Title,
            Category = req.Category ?? "通用",
            Content = req.Content
        }));
    }

    private static AppSettings RecordDefaultWorkspace(AppSettings previous, AppSettings next)
    {
        var path = next.DefaultWorkspace?.Trim();
        if (string.IsNullOrEmpty(path) || (path.Equals(previous.DefaultWorkspace, StringComparison.OrdinalIgnoreCase) &&
            (next.RecentWorkspaces ?? []).Any(item => path.Equals(item?.Trim(), StringComparison.OrdinalIgnoreCase))))
            return next;
        return next.WithRecordedWorkspace(path);
    }

    private static void RememberCloseAction(AppDatabase db, CloseDecisionRequest? req, string action)
    {
        if (req?.Remember != true) return;
        db.UpdateAppSettings(settings =>
        {
            settings.CloseAction = action;
            return settings;
        });
    }

    private static async Task<IResult> SaveAgentAsync(string? routeId, UpsertAgentRequest req, AppDatabase db,
        ProviderDiscoveryService discovery, AcpAgentDriver acp)
    {
        var create = routeId is null;
        var id = routeId ?? (string.IsNullOrWhiteSpace(req.Id) ? $"custom_{Guid.NewGuid():N}" : req.Id.Trim());
        var saved = db.EditAgent(id, create, agent =>
        {
            if (agent.Driver == AgentDriverType.OpenAiCompatible && req.Driver != agent.Driver)
                throw new InvalidOperationException("不可修改已保存模型提供方的驱动类型。");
            var endpoint = req.CustomBaseUrl?.Trim() ?? agent.CustomBaseUrl;
            var protocol = req.Driver == AgentDriverType.OpenAiCompatible
                ? ModelProviderProtocols.Normalize(req.Protocol ?? agent.Protocol) : string.Empty;
            if (req.Driver == AgentDriverType.OpenAiCompatible)
            {
                if (!ModelProviderRouting.TryNormalizeEndpoints(endpoint, protocol, out var nextBase, out _, out _))
                    throw new InvalidOperationException(RelayEndpointError);
                if (req.CustomApiKey is null && agent.CustomApiKey.Length > 0 &&
                    (!ModelProviderRouting.TryNormalizeEndpoints(agent.CustomBaseUrl, agent.Protocol, out var oldBase, out _, out _) ||
                     !nextBase.Equals(oldBase, StringComparison.Ordinal)))
                    throw new InvalidOperationException("更改端点时，请更新或清除已保存的 API Key。");
            }

            if (!string.IsNullOrWhiteSpace(req.Name)) agent.Name = req.Name.Trim();
            if (!string.IsNullOrWhiteSpace(req.Handle)) agent.Handle = req.Handle.Trim().TrimStart('@').ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(req.CommandPath)) agent.CommandPath = req.CommandPath.Trim();
            if (create && req.Driver == AgentDriverType.OpenAiCompatible && agent.Handle.Length == 0)
                agent.Handle = MakeFriendlyRelayHandle(agent.Name, endpoint, db.GetAgents());
            if (create && req.Driver != AgentDriverType.OpenAiCompatible && agent.CommandPath.Length == 0)
                throw new InvalidOperationException("命令路径不能为空。");
            if (agent.Name.Length == 0 || agent.Handle.Length == 0)
                throw new InvalidOperationException("名称和 Handle 不能为空。");

            agent.Driver = req.Driver;
            agent.Protocol = protocol;
            agent.CommandArgs = req.CommandArgs ?? agent.CommandArgs;
            agent.DefaultModel = req.DefaultModel?.Trim() ?? agent.DefaultModel;
            if (!string.IsNullOrWhiteSpace(req.PermissionMode)) agent.PermissionMode = req.PermissionMode.Trim();
            if (!string.IsNullOrWhiteSpace(req.Color)) agent.Color = req.Color.Trim();
            agent.Enabled = req.Enabled;
            agent.CustomBaseUrl = endpoint;
            agent.CustomApiKey = req.CustomApiKey?.Trim() ?? agent.CustomApiKey;
            if (req.EnvVars is not null)
                agent.EnvVars = req.EnvVars.ToDictionary(kv => kv.Key, kv =>
                    string.IsNullOrEmpty(kv.Value) && agent.EnvVars.TryGetValue(kv.Key, out var value) ? value : kv.Value);
        });
        if (saved is null)
            return create ? Results.Conflict(new { error = "智能体标识已存在。" }) : Results.NotFound();
        acp.ResetClient(id);
        return Results.Ok(await discovery.ProbeSingleAgentAsync(id) ?? saved);
    }

    private static async Task<IResult> ProbeAgentAsync(ProviderDiscoveryService svc, string id, CancellationToken ct)
    {
        var updated = await svc.ProbeSingleAgentAsync(id, ct);
        return updated is null ? Results.NotFound() : Results.Ok(updated);
    }

    private static bool IsValidRelayEndpoint(string? baseUrl, string protocol) =>
        protocol == ModelProviderProtocols.OpenAiCompletions
            ? OpenAiCompatibleDriver.TryGetEndpoints(baseUrl, out _, out _)
            : ModelProviderRouting.TryNormalizeEndpoints(baseUrl, protocol, out _, out _, out _);

    private static (AgentConfig? Saved, AgentConfig Preview) PrepareRelayPreview(
        AppDatabase db, string? agentId, string? protocol, string customBaseUrl, string? customApiKey)
    {
        var saved = string.IsNullOrWhiteSpace(agentId) ? null : db.GetAgent(agentId.Trim());
        var selected = ModelProviderProtocols.Normalize(protocol ?? saved?.Protocol);
        if (!IsValidRelayEndpoint(customBaseUrl, selected))
            throw new InvalidOperationException(RelayEndpointError);
        var key = customApiKey?.Trim() ?? "";
        if (key.Length == 0 && saved is { Driver: AgentDriverType.OpenAiCompatible, CustomApiKey.Length: > 0 })
        {
            if (!OpenAiCompatibleDriver.TryGetEndpoints(customBaseUrl, out var nextChat, out _) ||
                !OpenAiCompatibleDriver.TryGetEndpoints(saved.CustomBaseUrl, out var oldChat, out _) ||
                !nextChat.AbsoluteUri.Equals(oldChat.AbsoluteUri, StringComparison.Ordinal))
                throw new InvalidOperationException("更改端点时，请填写新端点的 API Key，不可跨端点复用旧密钥。");
            key = saved.CustomApiKey;
        }
        return (saved, new AgentConfig
        {
            Id = saved?.Id ?? "relay-preview", Name = saved?.Name ?? "Relay Preview",
            Driver = AgentDriverType.OpenAiCompatible, Protocol = selected,
            CustomBaseUrl = customBaseUrl.Trim(), CustomApiKey = key,
            DefaultModel = saved?.DefaultModel ?? "", CliDefaultModel = saved?.CliDefaultModel ?? ""
        });
    }

    private static string ConversationWorkDir(Conversation conv) =>
        string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorkspacePath : conv.WorktreePath;

    private static string ResolveWorkspaceRoot(AppDatabase db, string? workspacePath) =>
        string.IsNullOrWhiteSpace(workspacePath) ? db.GetAppSettings().DefaultWorkspace : workspacePath;

    private static async Task<IResult> DeleteHistoryAsync(GroupChatOrchestrator orch, string id, string? checkpointId = null)
    {
        try
        {
            return await orch.DeleteHistoryAsync(id, checkpointId) switch
            {
                null => Results.NotFound(),
                true => Results.NoContent(),
                false => Results.Ok(new { warning = "已删除记录，部分快照的 Git 引用未能清理。" })
            };
        }
        catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
    }

    private static IResult BadRequestError(string message) => Results.BadRequest(new { error = message });

    private static IResult NotFoundOrBadRequest(InvalidOperationException ex) =>
        ex.Message.Contains("不存在", StringComparison.Ordinal)
            ? Results.NotFound(new { error = ex.Message })
            : BadRequestError(ex.Message);

    public static List<PresetRoleTemplate> NormalizePresetRoles(IReadOnlyList<PresetRoleTemplate>? roles)
    {
        if (roles is null || roles.Count == 0) return [];
        var usedHandles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<PresetRoleTemplate>(roles.Count);
        foreach (var role in roles)
        {
            if (role is null) continue;
            var explicitBuiltIn = TeamRoleCatalog.FindByKey(role.RoleKey);
            if (explicitBuiltIn is not null)
            {
                var handle = MakeUniqueMemberHandle(usedHandles, explicitBuiltIn.DefaultHandle, explicitBuiltIn.DefaultHandle);
                var title = string.IsNullOrWhiteSpace(role.RoleTitle) ? explicitBuiltIn.Title : role.RoleTitle.Trim();
                var prompt = string.IsNullOrWhiteSpace(role.RolePrompt) ? explicitBuiltIn.DefaultPrompt : role.RolePrompt.Trim();
                normalized.Add(role with
                {
                    RoleKey = explicitBuiltIn.Key,
                    RoleTitle = title,
                    Handle = handle,
                    RolePrompt = prompt
                });
                continue;
            }

            var inferred = TeamRoleCatalog.Resolve(null, role.Handle, role.RoleTitle);
            var cleanHandle = MakeUniqueMemberHandle(usedHandles, role.Handle, inferred?.DefaultHandle ?? "member");
            var legacyTitle = role.RoleTitle?.Trim() ?? "";
            var legacyPrompt = role.RolePrompt?.Trim() ?? "";
            if (inferred is not null)
            {
                if (string.IsNullOrWhiteSpace(legacyTitle)) legacyTitle = inferred.Title;
                if (string.IsNullOrWhiteSpace(legacyPrompt)) legacyPrompt = inferred.DefaultPrompt;
            }
            normalized.Add(role with
            {
                RoleKey = inferred?.Key,
                RoleTitle = legacyTitle,
                Handle = cleanHandle,
                RolePrompt = legacyPrompt
            });
        }
        return normalized;
    }

    public static string MakeUniqueMemberHandle(HashSet<string> usedHandles, string? desired, string fallback) =>
        ConversationMember.UniqueHandle(usedHandles, desired, fallback);

    // Generated handles are only used for a newly created relay.

    private static string MakeFriendlyRelayHandle(string? name, string? baseUrl, IReadOnlyList<AgentConfig> existingAgents)
    {
        static string Slugify(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new System.Text.StringBuilder();
            var prevDash = false;
            foreach (var ch in raw.Trim().ToLowerInvariant())
            {
                if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
                {
                    sb.Append(ch);
                    prevDash = false;
                }
                else if (ch is '-' or '_' or '.' or ' ' && sb.Length > 0 && !prevDash)
                {
                    sb.Append('-');
                    prevDash = true;
                }
            }
            return sb.ToString().Trim('-');
        }

        var slug = Slugify(name);
        if (slug.Length < 2 && Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri))
            slug = Slugify(uri.Host);
        if (slug.Length > 20) slug = slug[..20].TrimEnd('-');
        if (slug.Length < 2) slug = $"relay-{Guid.NewGuid():N}"[..14];

        var used = existingAgents.Select(a => a.Handle).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = slug;
        var suffix = 2;
        while (!used.Add(candidate))
            candidate = $"{slug}-{suffix++}";
        return candidate;
    }

    public static string NormalizeMemberEffortOverride(string? value) => ReasoningEfforts.MemberOverride(value);

    public static async Task InitializeAsync(WebApplication app)
    {
        var discovery = app.Services.GetRequiredService<ProviderDiscoveryService>();
        await discovery.DiscoverAndSyncAsync();
    }
}
