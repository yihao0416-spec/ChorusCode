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
        builder.Services.AddSingleton(new UpdateService(
            dataDir: dataDir,
            isDesktop: desktopBridge is not null,
            requestQuit: desktopBridge is not null ? () => desktopBridge.QuitApplication() : null));

        var app = builder.Build();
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

        var jsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        // ---- System & Settings API ----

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
        app.MapGet("/api/conversations/{id}/context", async (string id, AppDatabase db, GitWorktreeService git) =>
        {
            var room = db.GetConversation(id);
            if (room is null) return Results.NotFound();
            var messages = db.GetMessages(id);
            var pins = db.GetPins(id);
            var root = string.IsNullOrEmpty(room.WorktreePath) ? room.WorkspacePath : room.WorktreePath;
            var status = "";
            try { status = (await git.GetDiffSummaryAsync(root)).StatusShort; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException) { status = "工作区状态不可用"; }
            return Results.Ok(new
            {
                changes = status,
                messages = messages.Where(m => m.Status != MessageStatuses.Streaming).Select(m => new
                {
                    m.Id, m.SenderName, m.SenderType, m.Content, m.Status,
                    attachmentsJson = m.SenderType == "user" ? m.AttachmentsJson : "[]",
                    pinned = pins.Contains(m.Id)
                }),
                tasks = db.GetTasks(id).Select(t => new { t.Title, t.Status, t.ResultSummary })
            });
        });

        app.MapGet("/api/settings", (AppDatabase db) => Results.Ok(db.GetAppSettings()));

        app.MapPut("/api/settings", (AppSettings req, AppDatabase db) =>
        {
            var prev = db.GetAppSettings();
            var next = req;
            var defaultWs = (req.DefaultWorkspace ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(defaultWs) &&
                (!string.Equals(prev.DefaultWorkspace, defaultWs, StringComparison.OrdinalIgnoreCase) ||
                 !(req.RecentWorkspaces ?? []).Any(x => string.Equals(x?.Trim(), defaultWs, StringComparison.OrdinalIgnoreCase))))
            {
                next = req.WithRecordedWorkspace(defaultWs);
            }
            var saved = db.SaveAppSettings(next);
            return Results.Ok(saved);
        });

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

        // ---- Teams (Built-in editable + Custom), Prompts, Rules, Files, Attachments, Stats ----

        app.MapGet("/api/team-roles", () => Results.Ok(TeamRoleCatalog.All));

        app.MapGet("/api/presets", (AppDatabase db) => Results.Ok(GetMergedTeams(db)));

        app.MapPost("/api/presets", (CreatePresetRequest req, AppDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "团队名称不能为空。" });
            var preset = new TeamPreset(
                Id: $"pre_{Guid.NewGuid():N}"[..14],
                Name: req.Name.Trim(),
                Description: req.Description?.Trim() ?? "",
                GroupMode: GroupModes.IsValid(req.GroupMode) ? req.GroupMode : GroupModes.Mention,
                UseWorktree: req.UseWorktree,
                Roles: NormalizePresetRoles(req.Roles),
                IsCustom: true,
                MaxAutoHops: AutoHopLimits.Normalize(req.MaxAutoHops),
                RequireStageApproval: req.RequireStageApproval ?? false
            );
            return Results.Ok(db.UpsertCustomPreset(preset));
        });

        app.MapPut("/api/presets/{id}", (string id, CreatePresetRequest req, AppDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "团队名称不能为空。" });
            var preset = new TeamPreset(
                Id: id,
                Name: req.Name.Trim(),
                Description: req.Description?.Trim() ?? "",
                GroupMode: GroupModes.IsValid(req.GroupMode) ? req.GroupMode : GroupModes.Mention,
                UseWorktree: req.UseWorktree,
                Roles: NormalizePresetRoles(req.Roles),
                IsCustom: !IsBuiltInTeamId(id),
                MaxAutoHops: AutoHopLimits.Normalize(req.MaxAutoHops),
                RequireStageApproval: req.RequireStageApproval ?? false
            );
            db.UpsertCustomPreset(preset);
            var updated = GetMergedTeams(db).FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            return Results.Ok(updated ?? preset);
        });

        app.MapPost("/api/presets/{id}/reset", (string id, AppDatabase db) =>
        {
            if (!IsBuiltInTeamId(id))
                return Results.BadRequest(new { error = "仅内置团队支持恢复默认配置。" });
            db.DeleteCustomPreset(id);
            var restored = GetMergedTeams(db).FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            return restored is not null ? Results.Ok(restored) : Results.NotFound();
        });

        app.MapPost("/api/teams/{id}/launch", async (string id, LaunchTeamRequest? req, AppDatabase db, GitWorktreeService git) =>
        {
            var team = GetMergedTeams(db).FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            if (team is null) return Results.NotFound(new { error = "未找到指定的团队。" });

            var usableAgents = db.GetAgents()
                .Where(a => a.Installed && a.Enabled && a.Driver != AgentDriverType.OpenAiCompatible)
                .ToList();
            if (usableAgents.Count == 0)
                return Results.BadRequest(new { error = "当前没有已安装并启用的本地智能体，请先在设置中安装或启用 CLI。" });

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
                if (role is null) return Results.BadRequest(new { error = "团队中有空角色，请先编辑团队。" });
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
                return Results.BadRequest(new { error = "内置团队不可删除，可点击编辑或恢复默认。" });
            return db.DeleteCustomPreset(id) ? Results.NoContent() : Results.NotFound();
        });

        app.MapGet("/api/prompts", (AppDatabase db) => Results.Ok(db.GetPromptRecipes()));

        app.MapPost("/api/prompts", (UpsertPromptRecipeRequest req, AppDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Content))
                return Results.BadRequest(new { error = "配方标题和内容不能为空。" });
            var saved = db.UpsertPromptRecipe(new PromptRecipe
            {
                Id = req.Id ?? string.Empty,
                Title = req.Title,
                Category = req.Category ?? "通用",
                Content = req.Content
            });
            return Results.Ok(saved);
        });

        app.MapPut("/api/prompts/{id}", (string id, UpsertPromptRecipeRequest req, AppDatabase db) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Content))
                return Results.BadRequest(new { error = "配方标题和内容不能为空。" });
            return Results.Ok(db.UpsertPromptRecipe(new PromptRecipe
            {
                Id = id,
                Title = req.Title,
                Category = req.Category ?? "通用",
                Content = req.Content
            }));
        });

        app.MapDelete("/api/prompts/{id}", (string id, AppDatabase db) =>
            db.DeletePromptRecipe(id) ? Results.NoContent() : Results.NotFound());

        app.MapGet("/api/library/export", (AppDatabase db) =>
            Results.Ok(new LibraryExportBundle(db.GetPromptRecipes(), db.GetCustomPresets())));

        app.MapPost("/api/library/import", (LibraryExportBundle bundle, AppDatabase db) =>
        {
            var prompts = bundle.Prompts ?? [];
            var teams = bundle.Presets ?? [];
            if (prompts.Any(p => p is null || string.IsNullOrWhiteSpace(p.Title) || string.IsNullOrWhiteSpace(p.Content)))
                return Results.BadRequest(new { error = "有配方缺少标题或正文，请检查导入文件。" });
            if (teams.Any(t => t is null || string.IsNullOrWhiteSpace(t.Name) || t.Roles is null || t.Roles.Any(r => r is null)))
                return Results.BadRequest(new { error = "有团队缺少名称或角色配置，请检查导入文件。" });

            db.ImportLibrary(prompts, teams);
            return Results.Ok(new { promptCount = prompts.Count, presetCount = teams.Count });
        });

        app.MapGet("/api/workspace/rules", (string? workspacePath, AppDatabase db, WorkspaceToolService ws) =>
        {
            var settings = db.GetAppSettings();
            var root = string.IsNullOrWhiteSpace(workspacePath) ? settings.DefaultWorkspace : workspacePath;
            var (resp, _) = ws.LoadProjectRules(root, settings.AutoInjectProjectRules);
            return Results.Ok(resp);
        });

        app.MapPut("/api/workspace/rules", (SaveProjectRuleRequest req, AppDatabase db, WorkspaceToolService ws) =>
        {
            try
            {
                var root = string.IsNullOrWhiteSpace(req.WorkspacePath) ? db.GetAppSettings().DefaultWorkspace : req.WorkspacePath!;
                var saved = ws.SaveProjectRuleFile(root, req.FileName, req.Content);
                return Results.Ok(saved);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/search", (string? q, int? limit, string? project, string? role, AppDatabase db) =>
            Results.Ok(db.SearchMessagesGlobal(q ?? string.Empty, limit ?? 50, project, role)));

        app.MapPut("/api/inbox/{id}/{flag}", (string id, string flag, long value, AppDatabase db) =>
        {
            db.SetReadingState(id, flag, value);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/inbox", (AppDatabase db, ApprovalService approvals, GroupChatOrchestrator orch) =>
        {
            var rooms = db.GetConversations();
            return Results.Ok(new {
                activity = db.InboxActivity(), running = rooms.Where(c => orch.IsRunning(c.Id)).Select(c => c.Id),
                approvals = rooms.SelectMany(c => approvals.GetPending(c.Id))
            });
        });

        app.MapGet("/api/system/ports", async (HttpContext ctx, WorkspaceToolService ws) =>
        {
            var ownPort = ctx.Connection.LocalPort;
            return Results.Ok(await ws.GetListeningDevPortsAsync(ownPort));
        });

        app.MapGet("/api/workspace/files", (string? workspacePath, string? q, int? limit, AppDatabase db, WorkspaceToolService ws) =>
        {
            var root = string.IsNullOrWhiteSpace(workspacePath) ? db.GetAppSettings().DefaultWorkspace : workspacePath;
            return Results.Ok(ws.SearchWorkspaceFiles(root, q, limit ?? 40));
        });

        app.MapGet("/api/workspace/inspect", (string path, string? workspacePath, AppDatabase db, WorkspaceToolService ws) =>
        {
            var root = string.IsNullOrWhiteSpace(workspacePath) ? db.GetAppSettings().DefaultWorkspace : workspacePath;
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
            var root = string.IsNullOrWhiteSpace(req.WorkspacePath) ? db.GetAppSettings().DefaultWorkspace : req.WorkspacePath;
            var effectiveReq = req with { WorkspacePath = root };
            var res = ws.OpenExternalPath(effectiveReq);
            return res.Opened ? Results.Ok(res) : Results.BadRequest(res);
        });

        app.MapPost("/api/attachments/image", async (UploadImageRequest req, WorkspaceToolService ws) =>
        {
            try
            {
                var saved = await ws.SaveBase64ImageAsync(req.DataUrl, req.FileName);
                return Results.Ok(saved);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/attachments/file", async (UploadFileRequest req, WorkspaceToolService ws) =>
        {
            try
            {
                var saved = await ws.SaveBase64FileAsync(req.Base64Content, req.FileName);
                return Results.Ok(saved);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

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

        app.MapGet("/api/stats", (string? conversationId, AppDatabase db) =>
            Results.Ok(db.GetUsageStats(conversationId)));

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
            if (req?.Remember == true)
            {
                var current = db.GetAppSettings();
                current.CloseAction = CloseActions.Minimize;
                db.SaveAppSettings(current);
            }

            if (desktopBridge is null) return Results.Ok(new { supported = false });
            desktopBridge.HideToTray();
            return Results.Ok(new { supported = true });
        });

        app.MapPost("/api/system/window/quit", (CloseDecisionRequest? req, AppDatabase db) =>
        {
            if (req?.Remember == true)
            {
                var current = db.GetAppSettings();
                current.CloseAction = CloseActions.Exit;
                db.SaveAppSettings(current);
            }

            if (desktopBridge is null) return Results.Ok(new { supported = false });
            desktopBridge.QuitApplication();
            return Results.Ok(new { supported = true });
        });

        // ---- Agents API ----

        app.MapGet("/api/agents/discovery-status", (ProviderDiscoveryService svc) => Results.Ok(new { pending = svc.Pending, error = svc.Error }));

        app.MapGet("/api/agents", (AppDatabase db) => Results.Ok(db.GetAgents()));

        app.MapPost("/api/agents/discover", async (ProviderDiscoveryService svc) =>
        {
            var agents = await svc.DiscoverAndSyncAsync();
            return Results.Ok(agents);
        });

        app.MapPost("/api/agents", async (UpsertAgentRequest req, AppDatabase db, ProviderDiscoveryService svc, AcpAgentDriver acpDriver) =>
        {
            var id = string.IsNullOrWhiteSpace(req.Id) ? $"custom_{Guid.NewGuid():N}" : req.Id.Trim();
            if (db.GetAgent(id) is not null) return Results.Conflict(new { error = "智能体标识已存在。" });
            var handle = req.Handle?.Trim().TrimStart('@').ToLowerInvariant();
            var protocol = req.Driver == AgentDriverType.OpenAiCompatible
                ? ModelProviderProtocols.Normalize(req.Protocol)
                : string.Empty;
            if (req.Driver == AgentDriverType.OpenAiCompatible)
            {
                var validEndpoint = protocol == ModelProviderProtocols.OpenAiCompletions
                    ? OpenAiCompatibleDriver.TryGetEndpoints(req.CustomBaseUrl, out _, out _)
                    : ModelProviderRouting.TryNormalizeEndpoints(req.CustomBaseUrl, protocol, out _, out _, out _);
                if (!validEndpoint)
                    return Results.BadRequest(new { error = "请提供有效的 HTTP(S) 模型提供方端点，密钥请单独填写。" });
                if (string.IsNullOrWhiteSpace(handle))
                    handle = MakeFriendlyRelayHandle(req.Name, req.CustomBaseUrl, db.GetAgents());
            }
            else if (string.IsNullOrWhiteSpace(req.CommandPath))
            {
                return Results.BadRequest(new { error = "命令路径不能为空。" });
            }
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(handle))
                return Results.BadRequest(new { error = "名称和 Handle 不能为空。" });

            var agent = new AgentConfig
            {
                Id = id,
                Name = req.Name.Trim(),
                Handle = handle,
                Driver = req.Driver,
                CommandPath = req.CommandPath?.Trim() ?? "",
                CommandArgs = req.CommandArgs ?? [],
                DefaultModel = req.DefaultModel?.Trim() ?? "",
                PermissionMode = string.IsNullOrWhiteSpace(req.PermissionMode) ? "default" : req.PermissionMode.Trim(),
                Color = string.IsNullOrWhiteSpace(req.Color) ? "#FBBF24" : req.Color.Trim(),
                Enabled = req.Enabled,
                IsCustom = true,
                CustomBaseUrl = req.CustomBaseUrl?.Trim() ?? "",
                CustomApiKey = req.CustomApiKey?.Trim() ?? "",
                Protocol = protocol,
                EnvVars = req.EnvVars ?? []
            };
            db.UpsertAgent(agent);
            acpDriver.ResetClient(id);
            var updated = await svc.ProbeSingleAgentAsync(id);
            return Results.Ok(updated ?? agent);
        });

        app.MapPut("/api/agents/{id}", async (string id, UpsertAgentRequest req, AppDatabase db, ProviderDiscoveryService svc, AcpAgentDriver acpDriver) =>
        {
            var existing = db.GetAgent(id);
            if (existing is null) return Results.NotFound();

            if (existing.Driver == AgentDriverType.OpenAiCompatible && req.Driver != existing.Driver)
                return Results.BadRequest(new { error = "不可修改已保存模型提供方的驱动类型。" });
            var nextProtocol = existing.Driver == AgentDriverType.OpenAiCompatible || req.Driver == AgentDriverType.OpenAiCompatible
                ? ModelProviderProtocols.Normalize(req.Protocol ?? existing.Protocol)
                : string.Empty;
            if (req.Driver == AgentDriverType.OpenAiCompatible)
            {
                var nextEndpoint = req.CustomBaseUrl?.Trim() ?? existing.CustomBaseUrl;
                var validNext = ModelProviderRouting.TryNormalizeEndpoints(nextEndpoint, nextProtocol, out var nextBase, out _, out _);
                if (!validNext)
                    return Results.BadRequest(new { error = "请提供有效的 HTTP(S) 模型提供方端点，密钥请单独填写。" });
                if (req.CustomApiKey is null && existing.CustomApiKey.Length > 0 &&
                    (!ModelProviderRouting.TryNormalizeEndpoints(existing.CustomBaseUrl, ModelProviderProtocols.Normalize(existing.Protocol), out var oldBase, out _, out _) ||
                     !nextBase.Equals(oldBase, StringComparison.Ordinal)))
                    return Results.BadRequest(new { error = "更改端点时，请更新或清除已保存的 API Key。" });
            }

            existing.Name = string.IsNullOrWhiteSpace(req.Name) ? existing.Name : req.Name.Trim();
            existing.Handle = string.IsNullOrWhiteSpace(req.Handle) ? existing.Handle : req.Handle.Trim().TrimStart('@').ToLowerInvariant();
            existing.Driver = req.Driver;
            existing.Protocol = nextProtocol;
            existing.CommandPath = string.IsNullOrWhiteSpace(req.CommandPath) ? existing.CommandPath : req.CommandPath.Trim();
            if (req.CommandArgs is not null) existing.CommandArgs = req.CommandArgs;
            existing.DefaultModel = req.DefaultModel?.Trim() ?? existing.DefaultModel;
            existing.PermissionMode = string.IsNullOrWhiteSpace(req.PermissionMode) ? existing.PermissionMode : req.PermissionMode.Trim();
            existing.Color = string.IsNullOrWhiteSpace(req.Color) ? existing.Color : req.Color.Trim();
            existing.Enabled = req.Enabled;
            if (req.CustomBaseUrl is not null) existing.CustomBaseUrl = req.CustomBaseUrl.Trim();
            if (req.CustomApiKey is not null) existing.CustomApiKey = req.CustomApiKey.Trim();
            if (req.EnvVars is not null)
                existing.EnvVars = req.EnvVars.ToDictionary(kv => kv.Key, kv =>
                    string.IsNullOrEmpty(kv.Value) && existing.EnvVars.TryGetValue(kv.Key, out var saved) ? saved : kv.Value);

            db.UpsertAgent(existing);
            acpDriver.ResetClient(id);
            var updated = await svc.ProbeSingleAgentAsync(id);
            return Results.Ok(updated ?? existing);
        });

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

        app.MapPost("/api/agents/{id}/refresh-auth", async (string id, ProviderDiscoveryService svc) =>
        {
            var updated = await svc.ProbeSingleAgentAsync(id);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        });

        app.MapPost("/api/agents/{id}/refresh-models", async (string id, ProviderDiscoveryService svc) =>
        {
            var updated = await svc.ProbeSingleAgentAsync(id);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        });

        app.MapPost("/api/relays/probe-models", async (ProbeRelayModelsRequest req, AppDatabase db, CancellationToken ct) =>
        {
            var savedAgent = !string.IsNullOrWhiteSpace(req.AgentId) ? db.GetAgent(req.AgentId.Trim()) : null;
            var protocol = ModelProviderProtocols.Normalize(req.Protocol ?? savedAgent?.Protocol);
            var valid = protocol == ModelProviderProtocols.OpenAiCompletions
                ? OpenAiCompatibleDriver.TryGetEndpoints(req.CustomBaseUrl, out _, out _)
                : ModelProviderRouting.TryNormalizeEndpoints(req.CustomBaseUrl, protocol, out _, out _, out _);
            if (!valid)
                return Results.BadRequest(new { error = "请提供有效的 HTTP(S) 模型提供方端点，密钥请单独填写。" });

            var (keyOk, resolvedKey, keyErr) = ResolveRelayKeyForPreview(db, req.AgentId, req.CustomBaseUrl, req.CustomApiKey);
            if (!keyOk)
                return Results.BadRequest(new { error = keyErr });

            var tempAgent = new AgentConfig
            {
                Id = string.IsNullOrWhiteSpace(req.AgentId) ? "relay-preview" : req.AgentId.Trim(),
                Name = "Relay Preview",
                Driver = AgentDriverType.OpenAiCompatible,
                Protocol = protocol,
                CustomBaseUrl = req.CustomBaseUrl.Trim(),
                CustomApiKey = resolvedKey
            };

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
            var savedAgent = !string.IsNullOrWhiteSpace(req.AgentId) ? db.GetAgent(req.AgentId.Trim()) : null;
            var protocol = ModelProviderProtocols.Normalize(req.Protocol ?? savedAgent?.Protocol);
            var valid = protocol == ModelProviderProtocols.OpenAiCompletions
                ? OpenAiCompatibleDriver.TryGetEndpoints(req.CustomBaseUrl, out _, out _)
                : ModelProviderRouting.TryNormalizeEndpoints(req.CustomBaseUrl, protocol, out _, out _, out _);
            if (!valid)
                return Results.BadRequest(new { error = "请提供有效的 HTTP(S) 模型提供方端点，密钥请单独填写。" });

            var (keyOk, resolvedKey, keyErr) = ResolveRelayKeyForPreview(db, req.AgentId, req.CustomBaseUrl, req.CustomApiKey);
            if (!keyOk)
                return Results.BadRequest(new { error = keyErr });

            var tempAgent = new AgentConfig
            {
                Id = savedAgent?.Id ?? "relay-test",
                Name = savedAgent?.Name ?? "Relay Test",
                Driver = AgentDriverType.OpenAiCompatible,
                Protocol = protocol,
                CustomBaseUrl = req.CustomBaseUrl.Trim(),
                CustomApiKey = resolvedKey,
                DefaultModel = savedAgent?.DefaultModel ?? "",
                CliDefaultModel = savedAgent?.CliDefaultModel ?? ""
            };

            var (ok, statusCode, latencyMs, model, message) = await OpenAiCompatibleDriver.TestConnectionAsync(tempAgent, req.Model, ct);
            var recorded = savedAgent is not null && savedAgent.CustomBaseUrl == tempAgent.CustomBaseUrl && savedAgent.CustomApiKey == resolvedKey;
            if (recorded) db.RecordRelayCheck(savedAgent!.Id, model, latencyMs, ok);
            return Results.Ok(new { ok, statusCode, latencyMs, model, message, recorded });
        });

        app.MapDelete("/api/agents/{id}", (string id, AppDatabase db, AcpAgentDriver acpDriver) =>
        {
            if (!db.DeleteAgent(id)) return Results.NotFound();
            acpDriver.ResetClient(id);
            return Results.NoContent();
        });

        // ---- Conversations API ----

        app.MapGet("/api/conversations", (AppDatabase db, GroupChatOrchestrator orchestrator) =>
        {
            var members = db.GetMembers().ToLookup(m => m.ConversationId);
            var list = db.GetConversations().Select(c => new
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

        ConversationDetailDto? Detail(string id, AppDatabase db, ApprovalService approvals, GroupChatOrchestrator orch)
        {
            var conv = db.GetConversation(id);
            if (conv is null) return null;
            var page = db.GetMessagePage(id);
            return new(conv, db.GetMembers(id), page.Messages, db.GetTasks(id), page.Checkpoints,
                approvals.GetPending(id), page.HasOlder, orch.IsRunning(id), orch.GetQueuedMessages(id), db.GetPins(id),
                db.GetRunProgress(id), db.GetRoomPermission(id), db.GetProjectRequirementIds(id));
        }

        app.MapGet("/api/conversations/{id}", (string id, AppDatabase db, ApprovalService approvals, GroupChatOrchestrator orch) =>
            Detail(id, db, approvals, orch) is { } detail ? Results.Ok(detail) : Results.NotFound());
        app.MapGet("/api/conversations/{id}/messages", (string id, long? before, long? after, AppDatabase db) =>
            Results.Ok(db.GetMessagePage(id, before, after)));
        app.MapPost("/api/conversations/{id}/viewed", (string id, AppDatabase db) => { db.SetLastViewed(id); return Results.NoContent(); });

        app.MapPatch("/api/conversations/{id}", (string id, UpdateConversationRequest req, AppDatabase db, AcpAgentDriver acp, GroupChatOrchestrator orch) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();

            if (!string.IsNullOrWhiteSpace(req.Title)) conv.Title = req.Title.Trim();
            if (GroupModes.IsValid(req.GroupMode)) conv.GroupMode = req.GroupMode!;
            if (req.MaxAutoHops.HasValue) conv.MaxAutoHops = AutoHopLimits.Normalize(req.MaxAutoHops.Value);
            if (req.RequireStageApproval.HasValue) conv.RequireStageApproval = req.RequireStageApproval.Value;
            if (!string.IsNullOrWhiteSpace(req.WorkspacePath))
            {
                var nextWs = WorkspacePath.Require(req.WorkspacePath);
                var wsChanged = !string.Equals(conv.WorkspacePath, nextWs, StringComparison.OrdinalIgnoreCase);
                if (wsChanged && (db.GetMessages(id, limit: 1).Count > 0 || !string.IsNullOrEmpty(conv.WorktreePath) || orch.IsRunning(id)))
                    return Results.Conflict(new { error = "该会话已开始对话或已绑定独立工作树，工作区已锁定。请在新工作区创建新会话。" });
                conv.WorkspacePath = nextWs;
                db.SaveAppSettings(db.GetAppSettings().WithRecordedWorkspace(nextWs));
                if (wsChanged)
                {
                    acp.CloseConversationSessions(id);
                    db.ClearAgentSessions(id);
                    foreach (var member in db.GetMembers(id))
                    {
                        db.UpdateMemberRuntime(member.Id, clearSession: true, lastSeenMessageId: 0);
                    }
                }
            }
            conv.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");

            db.UpdateConversation(conv);
            return Results.Ok(conv);
        });

        app.MapDelete("/api/conversations/{id}", async (string id, AppDatabase db, GroupChatOrchestrator orch, AcpAgentDriver acp, GitWorktreeService git) =>
        {
            if (orch.IsRunning(id) || db.GetTasks(id).Any(t => t.Status == TaskStatuses.Running))
                return Results.Conflict(new { error = "请先停止运行中的任务，再删除会话。" });
            foreach (var cp in db.GetCheckpoints(id)) await git.DeleteCheckpointRefAsync(cp, db.GetConversation(id)?.WorkspacePath);
            orch.ClearQueuedMessages(id);
            acp.CloseConversationSessions(id);

            return db.DeleteConversation(id) ? Results.NoContent() : Results.NotFound();
        });

        // ---- Members API ----

        app.MapPost("/api/conversations/{id}/members", (string id, AddMemberRequest req, AppDatabase db) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var agent = db.GetAgent(req.AgentId);
            if (agent is null) return Results.BadRequest(new { error = "智能体不存在。" });
            if (agent.Driver == AgentDriverType.OpenAiCompatible)
                return Results.BadRequest(new { error = $"「{agent.Name}」是模型提供方，不能直接添加为执行成员；请选择本地 CLI 智能体，并在模型下拉框中选用此提供方的模型。" });

            var current = db.GetMembers(id);
            var usedHandles = new HashSet<string>(
                current.Select(x => x.EffectiveHandle).Where(h => !string.IsNullOrWhiteSpace(h)),
                StringComparer.OrdinalIgnoreCase);
            var memberHandle = MakeUniqueMemberHandle(usedHandles, req.MemberHandle, agent.Handle);
            var latestMsgId = db.GetMessages(id, limit: 1, newestFirst: true).FirstOrDefault()?.Id ?? 0;
            var resolvedRole = TeamRoleCatalog.Resolve(req.RoleKey, memberHandle, req.DisplayName);
            var member = db.UpsertMember(new ConversationMember
            {
                Id = $"mem_{Guid.NewGuid():N}"[..16],
                ConversationId = id,
                AgentId = req.AgentId,
                DisplayName = req.DisplayName?.Trim() ?? "",
                MemberHandle = memberHandle,
                RoleKey = resolvedRole?.Key ?? (req.RoleKey?.Trim() ?? ""),
                RolePrompt = req.RolePrompt?.Trim() ?? "",
                IsModerator = req.IsModerator,
                ModelOverride = req.ModelOverride?.Trim() ?? "",
                ReasoningEffortOverride = NormalizeMemberEffortOverride(req.ReasoningEffortOverride),
                SortOrder = current.Count,
                LastSeenMessageId = latestMsgId
            });
            if (req.IsModerator) db.ClearOtherModerators(id, member.Id);
            return Results.Ok(db.GetMembers(id));
        });

        app.MapGet("/api/conversations/{id}/members/{memberId}/switch-preview", async (
            string id, string memberId, string? query, GroupChatOrchestrator orch) =>
        {
            try { return Results.Ok(await orch.PreviewSwitchAsync(id, memberId, query)); }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/conversations/{id}/members/{memberId}/switch", async (
            string id, string memberId, AgentSwitchRequest request, GroupChatOrchestrator orch, CancellationToken ct) =>
        {
            try { return Results.Ok(await orch.SwitchAgentAsync(id, memberId, request, ct)); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });

        app.MapPatch("/api/conversations/{id}/members/{memberId}", async (
            string id,
            string memberId,
            UpdateMemberRequest req,
            AppDatabase db,
            EventBus bus,
            GroupChatOrchestrator orch,
            AcpAgentDriver acp) =>
        {
            var conv = db.GetConversation(id);
            var m = db.GetMember(memberId);
            if (conv is null || m is null || m.ConversationId != id) return Results.NotFound();
            if (req.AgentId is { Length: > 0 } target && target.Trim() != m.AgentId)
            {
                try
                {
                    await orch.SwitchAgentAsync(id, memberId, new AgentSwitchRequest(target, m.AgentId,
                        req.ModelOverride, req.ReasoningEffortOverride));
                    m = db.GetMember(memberId)!;
                    req = req with { AgentId = null, ModelOverride = null, ReasoningEffortOverride = null };
                }
                catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            }
            if (orch.IsRunning(id) && (req.ResetSession == true || req.ModelOverride != null))
                return Results.Conflict(new { error = "请先停止当前任务，或在切换智能体窗口选择等待。" });

            var oldAgent = db.GetAgent(m.AgentId);
            var oldModelLabel = MemberModelLabel(m.ModelOverride, oldAgent, db);

            var nextModelOverride = req.ModelOverride;
            string? nextEffortOverride = req.ReasoningEffortOverride is null
                ? null
                : NormalizeMemberEffortOverride(req.ReasoningEffortOverride);
            var nextDisplayName = req.DisplayName?.Trim();
            var nextMemberHandle = req.MemberHandle?.Trim();
            var shouldResetSession = req.ResetSession == true;
            var targetAgentHandle = m.AgentHandle;

            if (nextMemberHandle is not null)
            {
                var usedHandles = db.GetMembers(id).Where(other => other.Id != memberId)
                    .Select(other => other.EffectiveHandle).ToHashSet(StringComparer.OrdinalIgnoreCase);
                nextMemberHandle = MakeUniqueMemberHandle(usedHandles, nextMemberHandle, targetAgentHandle);
            }

            var modelChanged = nextModelOverride is not null &&
                !string.Equals(nextModelOverride.Trim(), m.ModelOverride, StringComparison.OrdinalIgnoreCase);
            var effortChanged = nextEffortOverride is not null &&
                !string.Equals(nextEffortOverride, m.ReasoningEffortOverride ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            if (modelChanged)
            {
                shouldResetSession = true;
            }

            db.UpdateMemberRuntime(
                memberId,
                rolePrompt: req.RolePrompt?.Trim(),
                isModerator: req.IsModerator,
                clearSession: shouldResetSession,
                modelOverride: nextModelOverride,
                displayName: nextDisplayName,
                memberHandle: nextMemberHandle,
                reasoningEffortOverride: nextEffortOverride,
                roleKey: req.RoleKey is null ? null : (TeamRoleCatalog.FindByKey(req.RoleKey)?.Key ?? req.RoleKey.Trim())
            );
            if (req.IsModerator == true)
                db.ClearOtherModerators(id, memberId);
            if (shouldResetSession)
            {
                if (req.ResetSession == true) db.ClearAgentSessions(id, m.Id);
                acp.CloseMemberSession(id, m.Id, m.AgentId);
            }

            if ((modelChanged || effortChanged) && db.GetMessages(id, limit: 1).Count > 0)
            {
                var effectiveAgent = oldAgent;
                var updatedMember = db.GetMember(memberId) ?? m;
                var newModelLabel = MemberModelLabel(updatedMember.ModelOverride, effectiveAgent, db);
                var effLabel = string.IsNullOrWhiteSpace(updatedMember.ReasoningEffortOverride)
                    ? ""
                    : $"（默认思考强度：{updatedMember.ReasoningEffortOverride}）";

                string noticeText;
                if (modelChanged)
                {
                    noticeText = conv.Kind == ConversationKinds.Direct
                        ? $"模型已从 {oldModelLabel} 更改为 {newModelLabel}{effLabel}。"
                        : $"@{updatedMember.EffectiveHandle} ({updatedMember.EffectiveName}) 的模型已从 {oldModelLabel} 更改为 {newModelLabel}{effLabel}。";
                }
                else
                {
                    var nextEffDesc = string.IsNullOrWhiteSpace(updatedMember.ReasoningEffortOverride)
                        ? "跟随模型默认"
                        : updatedMember.ReasoningEffortOverride;
                    noticeText = conv.Kind == ConversationKinds.Direct
                        ? $"模型 {newModelLabel} 的默认思考强度已更改为 {nextEffDesc}。"
                        : $"@{updatedMember.EffectiveHandle} ({updatedMember.EffectiveName}) ({newModelLabel}) 的默认思考强度已更改为 {nextEffDesc}。";
                }

                var noticeMsg = db.InsertMessage(new ChatMessage
                {
                    ConversationId = id,
                    SenderType = "system",
                    SenderName = "model_switch",
                    SenderColor = "#6366F1",
                    Content = noticeText,
                    Status = MessageStatuses.Completed,
                    CreatedAt = DateTimeOffset.UtcNow.ToString("O")
                });
                db.TouchConversation(id);
                bus.Publish(id, "message_completed", noticeMsg);
            }

            return Results.Ok(db.GetMembers(id));
        });

        app.MapDelete("/api/conversations/{id}/members/{memberId}", (
            string id,
            string memberId,
            AppDatabase db,
            AcpAgentDriver acp) =>
        {
            var m = db.GetMember(memberId);
            if (m is null || m.ConversationId != id) return Results.NotFound();
            if (!db.DeleteMember(id, memberId)) return Results.NotFound();
            acp.CloseMemberSession(id, m.Id, m.AgentId);
            return Results.Ok(db.GetMembers(id));
        });

        // ---- Chat, Stop, Handoff, Delegation ----

        app.MapPost("/api/conversations/{id}/messages", async (
            string id,
            SendMessageRequest req,
            GroupChatOrchestrator orch) =>
        {
            var hasContent = !string.IsNullOrWhiteSpace(req.Content);
            var hasFiles = req.FilePaths is { Count: > 0 };
            var hasAttachments = req.Attachments is { Count: > 0 };
            if (!hasContent && !hasFiles && !hasAttachments)
                return Results.BadRequest(new { error = "消息内容或附件不能为空。" });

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
                return ex.Message.Contains("不存在", StringComparison.Ordinal)
                    ? Results.NotFound(new { error = ex.Message })
                    : Results.BadRequest(new { error = ex.Message });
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
                return ex.Message.Contains("不存在", StringComparison.Ordinal)
                    ? Results.NotFound(new { error = ex.Message })
                    : Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/conversations/{id}/messages/{msgId:long}/translate-thinking", async (
            string id, long msgId, ThinkingTranslationRequest? req, GroupChatOrchestrator orch, CancellationToken ct) =>
        {
            if (req is null) return Results.BadRequest(new { error = "翻译请求无效。" });
            try
            {
                var translations = await orch.TranslateThinkingAsync(id, msgId, req, ct);
                return Results.Ok(new { translations });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/conversations/{id}/messages/{msgId:long}/retry", async (
            string id,
            long msgId,
            string? agentId,
            string? model,
            GroupChatOrchestrator orch) =>
        {
            try
            {
                await orch.RetryAgentMessageAsync(id, msgId, agentId, model);
                return Results.Ok(new { ok = true });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/conversations/{id}/slash", async (
            string id,
            SlashCommandRequest req,
            GroupChatOrchestrator orch) =>
        {
            if (string.IsNullOrWhiteSpace(req.Command))
                return Results.BadRequest(new { error = "命令不能为空。" });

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

        app.MapDelete("/api/conversations/{id}/checkpoints/{cpId}", async (string id, string cpId, AppDatabase db, GitWorktreeService git) =>
        {
            var cp = db.GetCheckpoint(cpId);
            if (cp is null || cp.ConversationId != id) return Results.NotFound();
            await git.DeleteCheckpointRefAsync(cp, db.GetConversation(id)?.WorkspacePath);
            db.DeleteCheckpoint(cpId, id);
            return Results.NoContent();
        });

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
            string id,
            ForkConversationRequest req,
            GroupChatOrchestrator orch) =>
        {
            try
            {
                var forked = await orch.ForkConversationAsync(id, req);
                return Results.Ok(forked);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/conversations/{id}/summarize", async (
            string id,
            SummarizeRequest req,
            GroupChatOrchestrator orch,
            CancellationToken ct) =>
        {
            try
            {
                var content = await orch.GenerateSummaryAsync(id, req, ct);
                return Results.Ok(new { content });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/conversations/{id}/system-message", (
            string id,
            SystemMessageRequest req,
            AppDatabase db,
            EventBus bus) =>
        {
            if (string.IsNullOrWhiteSpace(req.Content))
                return Results.BadRequest(new { error = "消息内容不能为空。" });
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();

            var sys = db.InsertMessage(new ChatMessage
            {
                ConversationId = id,
                SenderType = "system",
                SenderName = string.IsNullOrWhiteSpace(req.Title) ? "群聊总结" : req.Title.Trim(),
                SenderColor = "#818CF8",
                Content = req.Content.Trim(),
                Status = MessageStatuses.Completed,
                CreatedAt = DateTimeOffset.UtcNow.ToString("O")
            });
            db.TouchConversation(id);
            bus.Publish(id, "message_completed", sys);
            return Results.Ok(sys);
        });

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
            string id,
            HandoffRequest req,
            GroupChatOrchestrator orch) =>
        {
            try
            {
                var conv = await orch.CreateHandoffAsync(id, req);
                return Results.Ok(conv);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/conversations/{id}/tasks", (string id, AppDatabase db) =>
            Results.Ok(db.GetTasks(id)));

        app.MapPost("/api/conversations/{id}/delegate", async (
            string id,
            DelegateTaskRequest req,
            DelegationService delegation) =>
        {
            if (string.IsNullOrWhiteSpace(req.Prompt))
                return Results.BadRequest(new { error = "委派提示词不能为空。" });

            try
            {
                var task = await delegation.StartDelegationAsync(
                    id,
                    parentAgentId: "user",
                    targetAgentIdOrHandle: req.TargetAgentId,
                    title: string.IsNullOrWhiteSpace(req.Title) ? "手动委派子任务" : req.Title.Trim(),
                    prompt: req.Prompt.Trim(),
                    useWorktree: req.UseWorktree,
                    dependencies: req.Dependencies
                );
                return Results.Ok(task);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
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

        // ---- Git & Worktrees ----

        app.MapGet("/api/conversations/{id}/git/diff", async (string id, AppDatabase db, GitWorktreeService git,
            string? scope, int? offset, string? file, bool? listOnly) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var cwd = !string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath;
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
            var cwd = !string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath;
            if (string.IsNullOrWhiteSpace(req.Version)) return Results.BadRequest(new { error = "请先预览并确认当前版本。" });
            var (ok, err, token) = await git.DiscardFileAsync(cwd, req.FilePath, req.Version);
            return ok ? Results.Ok(new { ok = true, token }) : Results.BadRequest(new { error = err });
        });

        app.MapPost("/api/conversations/{id}/git/undo/{token}", async (string id, string token, AppDatabase db, GitWorktreeService git) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var cwd = string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorkspacePath : conv.WorktreePath;
            await git.UndoDiscardAsync(cwd, token);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/conversations/{id}/git/merge", async (string id, MergeWorktreeRequest req, AppDatabase db, GitWorktreeService git, GroupChatOrchestrator orch) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(conv.BranchName))
                return Results.BadRequest(new { error = "当前会话未关联独立 Worktree 分支。" });

            var workRoot = await git.GetRepoRootAsync(conv.WorktreePath);
            if (workRoot is null) return Results.BadRequest(new { error = "找不到工作树，请刷新后重试。" });
            var linked = db.GetConversations().Where(c => WorkspacePath.Contains(workRoot, c.WorktreePath) || WorkspacePath.Contains(workRoot, c.WorkspacePath)).ToList();
            if (linked.Any(c => orch.IsRunning(c.Id))) return Results.Conflict(new { error = "该工作树正在使用中。" });
            if (req.TargetBranch != null && await GitWorktreeService.CurrentBranchAsync(conv.WorkspacePath) != req.TargetBranch)
                return Results.Conflict(new { error = "目标分支已经改变，请刷新后确认。" });
            var (ok, msg) = await git.MergeWorktreeToMainAsync(conv.WorkspacePath, conv.BranchName, conv.WorktreePath,
                req.RemoveAfter && linked.Count == 1, req.CommitMessage);
            if (ok && req.RemoveAfter && linked.Count > 1) msg += " 其他会话仍关联此工作树，已保留。";
            if (!ok) return Results.BadRequest(new { error = msg });

            if (req.RemoveAfter && !Directory.Exists(conv.WorktreePath))
            {
                conv.WorktreePath = string.Empty;
                conv.BranchName = string.Empty;
                conv.UpdatedAt = DateTimeOffset.UtcNow.ToString("O");
                db.UpdateConversation(conv);
            }
            return Results.Ok(new { ok = true, message = msg });
        });

        app.MapPost("/api/conversations/{id}/git/pr", async (string id, CreatePrRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var conv = db.GetConversation(id);
            if (conv is null) return Results.NotFound();
            var cwd = !string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath;
            var (ok, res) = await git.CreatePullRequestAsync(cwd, req.Title, req.Body);
            return ok ? Results.Ok(new { ok = true, url = res }) : Results.BadRequest(new { error = res });
        });

        // ---- Arena (Parallel Comparison) ----

        app.MapGet("/api/arena", (AppDatabase db) => Results.Ok(db.GetArenaRuns()));

        app.MapPost("/api/arena/start", async (StartArenaRequest req, ArenaService arena) =>
        {
            try
            {
                var run = await arena.StartArenaAsync(req);
                return Results.Ok(run);
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapGet("/api/arena/{arenaId}", async (string arenaId, ArenaService arena) =>
        {
            var detail = await arena.GetArenaDetailAsync(arenaId);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        app.MapPost("/api/arena/{arenaId}/check", async (string arenaId, ArenaCheckRequest req, ArenaService arena, WorkspaceToolService tools, CancellationToken ct) =>
            Results.Ok(await arena.CheckAsync(arenaId, req, tools, ct)));

        app.MapPost("/api/arena/{arenaId}/adopt", async (string arenaId, AdoptArenaRequest req, ArenaService arena) =>
        {
            try
            {
                var (ok, msg) = await arena.AdoptWinnerAsync(arenaId, req);
                return ok ? Results.Ok(new { ok = true, message = msg }) : Results.BadRequest(new { error = msg });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        // ---- Integrated Terminal ----

        app.MapPost("/api/terminal/exec", async (TerminalExecRequest req, AppDatabase db, WorkspaceToolService ws, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Command))
                return Results.BadRequest(new { error = "命令不能为空。" });

            var cwd = req.WorkingDirectory;
            if (string.IsNullOrWhiteSpace(cwd) && !string.IsNullOrWhiteSpace(req.ConversationId))
            {
                var conv = db.GetConversation(req.ConversationId);
                if (conv is null) return Results.NotFound();
                cwd = (!string.IsNullOrWhiteSpace(conv.WorktreePath) ? conv.WorktreePath : conv.WorkspacePath);
            }
            if (string.IsNullOrWhiteSpace(cwd))
                cwd = db.GetAppSettings().DefaultWorkspace;

            cwd = WorkspacePath.Require(cwd);
            var (runId, exitCode, output) = await ws.RunTerminalCommandAsync(cwd, req.Command, ct, req.RunId);
            return Results.Ok(new { runId, exitCode, output, workingDirectory = cwd });
        });

        app.MapPost("/api/terminal/{runId}/kill", (string runId, WorkspaceToolService ws) =>
            ws.KillTerminalRun(runId) ? Results.Ok(new { killed = true }) : Results.NotFound());

        app.MapGet("/api/conversations/{id}/export/markdown", (string id, AppDatabase db) =>
        {
            var md = db.BuildConversationMarkdownExport(id);
            if (md is null) return Results.NotFound();
            var conv = db.GetConversation(id);
            return Results.Ok(new { title = conv?.Title ?? id, markdown = md });
        });

        app.MapGet("/api/git/worktrees", async (string workspacePath, GitWorktreeService git) =>
        {
            var list = await git.ListWorktreesAsync(workspacePath);
            return Results.Ok(list);
        });

        app.MapGet("/api/git/worktrees/audit", async (string? workspacePath, AppDatabase db, GitWorktreeService git) =>
        {
            var root = string.IsNullOrWhiteSpace(workspacePath) ? db.GetAppSettings().DefaultWorkspace : workspacePath;
            var convs = db.GetConversations();
            var audit = await git.AuditWorktreesAsync(root, convs);
            return Results.Ok(audit);
        });

        app.MapPost("/api/git/worktrees/cleanup", async (CleanupWorktreeRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var root = string.IsNullOrWhiteSpace(req.WorkspacePath) ? db.GetAppSettings().DefaultWorkspace : req.WorkspacePath!;
            var (ok, msg) = await git.CleanupWorktreeAsync(root, req.WorktreePath, req.BranchName, req.DeleteBranch, db.GetConversations());
            return ok ? Results.Ok(new { ok = true, message = msg }) : Results.BadRequest(new { error = msg });
        });

        app.MapPost("/api/git/worktrees/prune-orphans", async (PruneWorktreesRequest req, AppDatabase db, GitWorktreeService git) =>
        {
            var root = string.IsNullOrWhiteSpace(req.WorkspacePath) ? db.GetAppSettings().DefaultWorkspace : req.WorkspacePath!;
            var convs = db.GetConversations();
            var (count, logs) = await git.PruneOrphanWorktreesAsync(root, convs, req.DeleteMergedBranches, req.Candidates);
            return Results.Ok(new { removedCount = count, logs });
        });

        app.MapDelete("/api/git/worktrees", async (string workspacePath, string worktreePath, GitWorktreeService git, AppDatabase db) =>
        {
            var (ok, err) = await git.CleanupWorktreeAsync(workspacePath, worktreePath, null, false, db.GetConversations());
            return ok ? Results.NoContent() : Results.BadRequest(new { error = err });
        });

        // ---- SSE Stream ----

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

        app.MapGet("/api/conversations/{id}/events", async (string id, HttpContext ctx, EventBus bus, AppDatabase db, ApprovalService approvals, GroupChatOrchestrator orch) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache, no-transform";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            ctx.Response.Headers.Connection = "keep-alive";

            using var sub = bus.Subscribe(id, out var reader, () => Detail(id, db, approvals, orch));
            await ctx.Response.WriteAsync(": connected\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

            try
            {
                var abort = ctx.RequestAborted;
                using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
                var nextTick = heartbeat.WaitForNextTickAsync(abort).AsTask();
                var ready = reader.WaitToReadAsync(abort).AsTask();
                while (true)
                {
                    await Task.WhenAny(ready, nextTick);
                    if (nextTick.IsCompleted)
                    {
                        if (!await nextTick) break;
                        await ctx.Response.WriteAsync(": heartbeat\n\n", abort);
                        nextTick = heartbeat.WaitForNextTickAsync(abort).AsTask();
                    }
                    if (ready.IsCompleted)
                    {
                        if (!await ready) break;
                        while (reader.TryRead(out var evt))
                        {
                            var data = JsonSerializer.Serialize(evt.Payload, jsonOpts);
                            await ctx.Response.WriteAsync($"event: {evt.Type}\ndata: {data}\n\n", abort);
                        }
                        ready = reader.WaitToReadAsync(abort).AsTask();
                    }
                    await ctx.Response.Body.FlushAsync(abort);
                }
            }
            catch (OperationCanceledException)
            {
                // Client disconnected
            }
        });

        return app;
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
        foreach (var role in roles)
        {
            if (role is null || string.IsNullOrWhiteSpace(role.AgentId) || db.GetAgent(role.AgentId) is not { } agent)
                return Results.BadRequest(new { error = "所选智能体已不存在，请重新选择成员后再创建会话。" });
            if (agent.Driver == AgentDriverType.OpenAiCompatible)
                return Results.BadRequest(new { error = $"「{agent.Name}」是模型提供方，不能直接作为执行成员；请选择本地 CLI 智能体并在模型列表中选用此提供方。" });
            members.Add(new ConversationMember
            {
                Id = $"mem_{Guid.NewGuid():N}"[..16],
                ConversationId = conv.Id,
                AgentId = agent.Id,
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

    public static bool IsBuiltInTeamId(string id) =>
        WorkspaceToolService.GetBuiltInPresets()
            .Any(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

    public static List<TeamPreset> GetMergedTeams(AppDatabase db)
    {
        var builtIns = WorkspaceToolService.GetBuiltInPresets();
        var savedList = db.GetCustomPresets();
        var savedById = savedList.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var merged = new List<TeamPreset>();
        var builtInIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var b in builtIns)
        {
            builtInIds.Add(b.Id);
            if (savedById.TryGetValue(b.Id, out var ov))
            {
                merged.Add(ov with
                {
                    IsCustom = false,
                    IsBuiltIn = true,
                    IsOverridden = true
                });
            }
            else
            {
                merged.Add(b with
                {
                    IsCustom = false,
                    IsBuiltIn = true,
                    IsOverridden = false
                });
            }
        }

        foreach (var c in savedById.Values)
        {
            if (builtInIds.Contains(c.Id)) continue;
            merged.Add(c with
            {
                IsCustom = true,
                IsBuiltIn = false,
                IsOverridden = false
            });
        }

        return merged;
    }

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

    public static string MakeUniqueMemberHandle(HashSet<string> usedHandles, string? desired, string fallback)
    {
        static string Clean(string? value) =>
            new((value ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-').ToArray());
        var clean = Clean(desired);
        if (clean.Length == 0) clean = Clean(fallback);
        if (clean.Length == 0) clean = "agent";

        var candidate = clean;
        var suffix = 2;
        while (!usedHandles.Add(candidate))
        {
            candidate = $"{clean}-{suffix++}";
        }
        return candidate;
    }

    private static string MemberModelLabel(string modelOverride, AgentConfig? agent, AppDatabase db)
    {
        var id = modelOverride.Trim();
        if (id.Length == 0) id = agent?.DefaultModel.Trim() ?? "";
        if (id.Length == 0) id = agent?.CliDefaultModel.Trim() ?? "";
        if (id.Length == 0) return "默认模型";
        if (ModelProviderRouting.FormatDisplayModel(id, db.GetAgent) is { } borrowedDisplay)
            return borrowedDisplay;
        return agent is not null && DeepSeekHarness.IsAgent(agent.Id)
            ? DeepSeekHarness.DisplayModel(id, agent.AvailableModels)
            : id;
    }

    private static (bool Ok, string ApiKey, string Error) ResolveRelayKeyForPreview(
        AppDatabase db,
        string? agentId,
        string targetBaseUrl,
        string? suppliedApiKey)
    {
        if (!string.IsNullOrWhiteSpace(suppliedApiKey))
            return (true, suppliedApiKey.Trim(), string.Empty);

        if (!string.IsNullOrWhiteSpace(agentId) && db.GetAgent(agentId.Trim()) is { } existing &&
            existing.Driver == AgentDriverType.OpenAiCompatible &&
            existing.CustomApiKey.Length > 0)
        {
            if (!OpenAiCompatibleDriver.TryGetEndpoints(targetBaseUrl, out var nextChat, out _) ||
                !OpenAiCompatibleDriver.TryGetEndpoints(existing.CustomBaseUrl, out var oldChat, out _) ||
                !nextChat.AbsoluteUri.Equals(oldChat.AbsoluteUri, StringComparison.Ordinal))
            {
                return (false, string.Empty, "更改端点时，请填写新端点的 API Key，不可跨端点复用旧密钥。");
            }
            return (true, existing.CustomApiKey, string.Empty);
        }

        return (true, string.Empty, string.Empty);
    }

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

    public static string NormalizeMemberEffortOverride(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var norm = ReasoningEfforts.Normalize(value);
        return norm == ReasoningEfforts.Auto ? string.Empty : norm;
    }

    public static async Task InitializeAsync(WebApplication app)
    {
        var discovery = app.Services.GetRequiredService<ProviderDiscoveryService>();
        await discovery.DiscoverAndSyncAsync();
    }
}
