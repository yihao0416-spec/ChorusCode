using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;

namespace AgentCollab.Tests;

public class GroupChatRoutingTests
{
    private static List<ConversationMember> SampleMembers() =>
    [
        new() { Id = "m1", AgentId = "claude", AgentHandle = "claude", AgentName = "Claude Code", IsModerator = true, AgentEnabled = true, SortOrder = 0 },
        new() { Id = "m2", AgentId = "codex", AgentHandle = "codex", AgentName = "Codex CLI", IsModerator = false, AgentEnabled = true, SortOrder = 1 },
        new() { Id = "m3", AgentId = "kimi", AgentHandle = "kimi", AgentName = "Kimi Code", IsModerator = false, AgentEnabled = true, SortOrder = 2 }
    ];

    [Fact]
    public void ExtractMentions_IgnoresEmailsAndMatchesHandles()
    {
        var members = SampleMembers();
        var res = GroupChatRouter.ExtractMentions("请把邮件发给 dev@codex.com，然后 @codex 和 @kimi 协同处理", members);

        Assert.False(res.MentionsAll);
        Assert.Equal(2, res.Targets.Count);
        Assert.Equal(["codex", "kimi"], res.Targets.Select(t => t.AgentId).ToArray());
    }

    [Fact]
    public void ExtractMentions_SupportsUnicodeLettersAndDigitsWithWordBoundaries()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_zh", AgentId = "a1", AgentHandle = "安娜", AgentName = "安娜", AgentEnabled = true },
            new() { Id = "m_fr", AgentId = "a2", AgentHandle = "élève", AgentName = "élève", AgentEnabled = true },
            new() { Id = "m_el", AgentId = "a3", AgentHandle = "δοκιμή2", AgentName = "δοκιμή2", AgentEnabled = true }
        };

        var res = GroupChatRouter.ExtractMentions("请 @安娜、@élève 和 @δοκιμή2 协同", members);
        Assert.Equal(["m_zh", "m_fr", "m_el"], res.Targets.Select(t => t.Id).ToArray());

        var embedded = GroupChatRouter.ExtractMentions("dev@élève.com é@élève 界@安娜", members);
        Assert.Empty(embedded.Targets);
    }

    [Fact]
    public void ExtractMentions_IgnoresCodeAndMarkdownLinks()
    {
        var members = SampleMembers();

        var res = GroupChatRouter.ExtractMentions(
            "行内 `@codex`\n```\n@kimi\n```\n链接 [@kimi](https://example.test) 不应调度，最后 @claude",
            members);

        var target = Assert.Single(res.Targets);
        Assert.Equal("claude", target.AgentId);
    }

    [Theory]
    [InlineData("[array] `@kimi` [@codex](x \"@all\") @claude")]
    [InlineData("@claude ```cs\r\n@codex \n @all")]
    [InlineData("`unfinished\n@claude `@codex`")]
    [InlineData("请看 ```\n[@kimi](x)\n``` @claude")]
    public void OnlyProseDispatchesAcrossMixedAndIncompleteLiterals(string text)
    {
        var parsed = GroupChatRouter.ExtractMentions(text, SampleMembers());
        Assert.Equal("claude", Assert.Single(parsed.Targets).AgentId);
    }

    [Fact]
    public void ExtractMentions_KeepsFilePathAndLongestHandleRules()
    {
        var members = SampleMembers();
        members[1].MemberHandle = "coder";
        members.Add(new ConversationMember
        {
            Id = "m4", AgentId = "other", AgentHandle = "coder-pro", AgentName = "Coder Pro", AgentEnabled = true
        });

        var res = GroupChatRouter.ExtractMentions("参考 @codex/docs.md，但请 @coder-pro 处理", members);

        var target = Assert.Single(res.Targets);
        Assert.Equal("m4", target.Id);
    }

    [Fact]
    public void ExtractMentions_AllSelectsEveryMember()
    {
        var members = SampleMembers();
        var res = GroupChatRouter.ExtractMentions("@all 大家汇报进度", members);

        Assert.True(res.MentionsAll);
        Assert.Equal(3, res.Targets.Count);
    }

    [Fact]
    public void ResolveInitialTargets_RespectsGroupModes()
    {
        var members = SampleMembers();

        var mentionConv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Mention };
        var d1 = GroupChatRouter.ResolveInitialTargets(mentionConv, members, "@codex 写一下测试");
        Assert.False(d1.Sequential);
        Assert.Single(d1.Targets);
        Assert.Equal("codex", d1.Targets[0].AgentId);

        // No @mention falls back to moderator
        var dFallback = GroupChatRouter.ResolveInitialTargets(mentionConv, members, "帮我看看这段代码");
        Assert.Single(dFallback.Targets);
        Assert.Equal("claude", dFallback.Targets[0].AgentId);

        var broadcastConv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Broadcast };
        var d2 = GroupChatRouter.ResolveInitialTargets(broadcastConv, members, "讨论架构");
        Assert.False(d2.Sequential);
        Assert.Equal(3, d2.Targets.Count);

        var roundRobinConv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.RoundRobin };
        var d3 = GroupChatRouter.ResolveInitialTargets(roundRobinConv, members, "依次评审");
        Assert.True(d3.Sequential);
        Assert.Equal(3, d3.Targets.Count);

        var modConv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator };
        var d4 = GroupChatRouter.ResolveInitialTargets(modConv, members, "@codex 哪怕用户写了@，主持人模式依然先由主持人分配");
        Assert.Single(d4.Targets);
        Assert.Equal("claude", d4.Targets[0].AgentId);
    }

    [Fact]
    public void ResolveFollowUpTargets_PreventsSelfTriggerAndRespectsHopLimit()
    {
        var members = SampleMembers();
        var conv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Mention, MaxAutoHops = 2 };

        var hop1 = GroupChatRouter.ResolveFollowUpTargets(conv, members, "claude", "@claude @codex 请检查 API", 1);
        Assert.Single(hop1);
        Assert.Equal("codex", hop1[0].AgentId);

        var overLimit = GroupChatRouter.ResolveFollowUpTargets(conv, members, "claude", "@codex 请检查 API", 3);
        Assert.Empty(overLimit);
    }

    [Fact]
    public void ResolveFollowUpTargets_SupportsUnicodeAutomaticHandoff()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "a1", AgentHandle = "lead", AgentName = "主持", AgentEnabled = true },
            new() { Id = "m_zh", AgentId = "a2", AgentHandle = "安娜", AgentName = "安娜", AgentEnabled = true }
        };
        var conv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Mention, MaxAutoHops = 2 };

        var targets = GroupChatRouter.ResolveFollowUpTargets(conv, members, "m_lead", "已完成，请 @安娜 继续审查。", 1);

        Assert.Single(targets);
        Assert.Equal("m_zh", targets[0].Id);
    }

    [Fact]
    public void ExtractMentions_AndFollowUps_RouteBetweenDistinctRolesSharingSameAgentId()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "claude", AgentHandle = "claude", AgentName = "Claude Code", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true, AgentEnabled = true, SortOrder = 0 },
            new() { Id = "m_coder", AgentId = "claude", AgentHandle = "claude", AgentName = "Claude Code", DisplayName = "代码实现", MemberHandle = "coder", IsModerator = false, AgentEnabled = true, SortOrder = 1 },
            new() { Id = "m_rev", AgentId = "claude", AgentHandle = "claude", AgentName = "Claude Code", DisplayName = "代码审查", MemberHandle = "reviewer", IsModerator = false, AgentEnabled = true, SortOrder = 2 }
        };

        var conv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator, MaxAutoHops = 5 };

        var hop1 = GroupChatRouter.ResolveFollowUpTargets(conv, members, "m_lead", "请 @coder 先实现该模块，再交给 @reviewer 检查。", 1);
        Assert.Equal(["m_coder"], hop1.Select(t => t.Id).ToArray());

        var hop2 = GroupChatRouter.ResolveFollowUpTargets(conv, members, "m_coder", "@coder 已完成修复，请 @reviewer 验证。", 2);
        Assert.Single(hop2);
        Assert.Equal("m_rev", hop2[0].Id);
    }

    [Fact]
    public void ResolveFollowUpPlan_EnforcesStageGateAndStructuredDirectives()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "agy", AgentHandle = "agy", AgentName = "Antigravity", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true, AgentEnabled = true, SortOrder = 0 },
            new() { Id = "m_fe", AgentId = "codex", AgentHandle = "codex", AgentName = "Codex", DisplayName = "前端开发", MemberHandle = "frontend", AgentEnabled = true, SortOrder = 1 },
            new() { Id = "m_be", AgentId = "codex", AgentHandle = "codex", AgentName = "Codex", DisplayName = "后端开发", MemberHandle = "backend", AgentEnabled = true, SortOrder = 2 },
            new() { Id = "m_rev", AgentId = "claude", AgentHandle = "claude", AgentName = "Claude", DisplayName = "代码审查", MemberHandle = "reviewer", AgentEnabled = true, SortOrder = 3 }
        };
        var conv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator, MaxAutoHops = 6 };

        // 1. Cross-stage natural mention must gate to Stage 2 implementers first (never Reviewer before implementation)
        var crossStage = GroupChatRouter.ResolveFollowUpPlan(conv, members, "m_lead", "请 @frontend 和 @backend 完成编码，并请 @reviewer 审查。", 1);
        Assert.Single(crossStage.Stages);
        Assert.Equal(["m_fe", "m_be"], crossStage.Stages[0].Select(t => t.Id).ToArray());

        // 2. <<<NEXT:>>> overrides prose @mentions
        var nextDir = GroupChatRouter.ResolveFollowUpPlan(conv, members, "m_lead", "后续需要 @reviewer 把关，但第一步先：\n<<<NEXT: @frontend>>>", 1);
        Assert.True(nextDir.UsedStructuredDirective);
        Assert.Single(nextDir.Stages);
        Assert.Equal(["m_fe"], nextDir.Stages[0].Select(t => t.Id).ToArray());

        // 3. <<<PIPELINE: @frontend, @backend -> @reviewer>>> creates 2 sequential stages
        var pipeline = GroupChatRouter.ResolveFollowUpPlan(conv, members, "m_lead", "<<<PIPELINE: @frontend, @backend -> @reviewer>>>", 1);
        Assert.Equal(2, pipeline.Stages.Count);
        Assert.Equal(["m_fe", "m_be"], pipeline.Stages[0].Select(t => t.Id).ToArray());
        Assert.Equal(["m_rev"], pipeline.Stages[1].Select(t => t.Id).ToArray());

        // 4. <<<DONE>>> stops relay cleanly
        var done = GroupChatRouter.ResolveFollowUpPlan(conv, members, "m_lead", "所有改动已核验收口。\n<<<DONE>>>", 2);
        Assert.True(done.ExplicitlyDone);
        Assert.Empty(done.Stages);
    }

    [Fact]
    public void TeamRoleCatalog_HasTenBuiltInRolesAcrossFourExplicitStages()
    {
        var roles = TeamRoleCatalog.All;
        Assert.Equal(10, roles.Count);
        Assert.Equal(roles.Count, roles.Select(r => r.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(roles.Count, roles.Select(r => r.DefaultHandle).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(roles, r =>
        {
            Assert.False(string.IsNullOrWhiteSpace(r.Title));
            Assert.False(string.IsNullOrWhiteSpace(r.DefaultPrompt));
            Assert.InRange(r.Stage, 0, 3);
        });
        Assert.Equal(0, TeamRoleCatalog.FindByKey("lead")!.Stage);
        Assert.Equal(1, TeamRoleCatalog.FindByKey("pm")!.Stage);
        Assert.Equal(1, TeamRoleCatalog.FindByKey("architect")!.Stage);
        Assert.Equal(1, TeamRoleCatalog.FindByKey("designer")!.Stage);
        Assert.Equal(2, TeamRoleCatalog.FindByKey("coder")!.Stage);
        Assert.Equal(2, TeamRoleCatalog.FindByKey("frontend")!.Stage);
        Assert.Equal(2, TeamRoleCatalog.FindByKey("backend")!.Stage);
        Assert.Equal(2, TeamRoleCatalog.FindByKey("devops")!.Stage);
        Assert.Equal(3, TeamRoleCatalog.FindByKey("reviewer")!.Stage);
        Assert.Equal(3, TeamRoleCatalog.FindByKey("qa")!.Stage);
    }

    [Fact]
    public void ResolveMemberStage_UsesBuiltInRoleCatalogAndGatesDesignerBeforeImplementerAndQa()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "agy", AgentHandle = "agy", RoleKey = "lead", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true, AgentEnabled = true },
            new() { Id = "m_des", AgentId = "dsh", AgentHandle = "dsh", RoleKey = "designer", DisplayName = "UI / 交互设计", MemberHandle = "designer-2", AgentEnabled = true },
            new() { Id = "m_pm", AgentId = "codex", AgentHandle = "codex", RoleKey = "pm", DisplayName = "产品需求", MemberHandle = "pm", AgentEnabled = true },
            new() { Id = "m_fe", AgentId = "codex", AgentHandle = "codex", RoleKey = "frontend", DisplayName = "前端开发", MemberHandle = "frontend", AgentEnabled = true },
            new() { Id = "m_qa", AgentId = "claude", AgentHandle = "claude", RoleKey = "qa", DisplayName = "测试验证", MemberHandle = "qa", AgentEnabled = true }
        };

        Assert.Equal(0, GroupChatRouter.ResolveMemberStage(members[0]));
        Assert.Equal(1, GroupChatRouter.ResolveMemberStage(members[1]));
        Assert.Equal(1, GroupChatRouter.ResolveMemberStage(members[2]));
        Assert.Equal(2, GroupChatRouter.ResolveMemberStage(members[3]));
        Assert.Equal(3, GroupChatRouter.ResolveMemberStage(members[4]));

        var conv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator, MaxAutoHops = 5 };
        var plan = GroupChatRouter.ResolveFollowUpPlan(conv, members, "m_lead", "先请 @designer-2 出交互稿，再由 @frontend 实现，最后 @qa 验收。", 1);
        Assert.Single(plan.Stages);
        Assert.Equal(["m_des"], plan.Stages[0].Select(m => m.Id).ToArray());
    }

    [Fact]
    public void BuildMemberPrompt_UsesActualRoomHandlesInsteadOfHardcodedCoder()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "agy", AgentName = "AGY", AgentHandle = "agy", RoleKey = "lead", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true, RolePrompt = "按阶段调度。" },
            new() { Id = "m_fe", AgentId = "codex", AgentName = "Codex", AgentHandle = "codex", RoleKey = "frontend", DisplayName = "前端开发", MemberHandle = "frontend", RolePrompt = "实现页面。" },
            new() { Id = "m_qa", AgentId = "claude", AgentName = "Claude", AgentHandle = "claude", RoleKey = "qa", DisplayName = "测试验证", MemberHandle = "qa", RolePrompt = "测试回归。" }
        };
        var conv = new Conversation { Id = "c1", Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator, MaxAutoHops = 4 };
        var msg = new ChatMessage { Id = 1, SenderType = "user", Content = "优化首页" };

        var prompt = GroupChatOrchestrator.BuildMemberPrompt(conv, members, members[0], [msg], freshSession: true);

        Assert.DoesNotContain("@coder", prompt);
        Assert.Contains("当前可调度阶段：开发与落地(@frontend) → 审查与验收(@qa)", prompt);
        Assert.Contains("<<<NEXT: @frontend>>>", prompt);
        Assert.Contains("<<<PIPELINE: @frontend -> @qa>>>", prompt);
    }

    [Fact]
    public void BuildMemberPrompt_IncludesHopProgressFinalHopWarningAndReworkWarning()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "agy", AgentName = "AGY", AgentHandle = "agy", RoleKey = "lead", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true },
            new() { Id = "m_coder", AgentId = "codex", AgentName = "Codex", AgentHandle = "codex", RoleKey = "coder", DisplayName = "代码实现", MemberHandle = "coder" }
        };
        var conv = new Conversation { Id = "c1", Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator, MaxAutoHops = 4 };
        var msg = new ChatMessage { Id = 1, SenderType = "user", Content = "完成修复" };

        var nearEndPrompt = GroupChatOrchestrator.BuildMemberPrompt(
            conv, members, members[1], [msg], freshSession: true,
            currentHop: 3, maxAutoHops: 4, reworkCount: 2, maxReworkLoops: 2);

        Assert.Contains("第 3 / 4 轮（剩余 1 轮自动接力）", nearEndPrompt);
        Assert.Contains("已接近本轮自动接力上限", nearEndPrompt);
        Assert.Contains("已发生 2 / 2 次返工打回", nearEndPrompt);

        var unlimitedPrompt = GroupChatOrchestrator.BuildMemberPrompt(
            conv, members, members[1], [msg], freshSession: true,
            currentHop: 2, maxAutoHops: AutoHopLimits.Unlimited);

        Assert.Contains("第 2 轮（接力无限制）", unlimitedPrompt);
        Assert.DoesNotContain("已接近本轮自动接力上限", unlimitedPrompt);
    }

    [Fact]
    public void ResolveFollowUpPlan_FuzzyRecoversCoderToFrontendBackendAndReportsUnresolvedHandle()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "agy", AgentHandle = "agy", RoleKey = "lead", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true, AgentEnabled = true },
            new() { Id = "m_fe", AgentId = "codex", AgentHandle = "codex", RoleKey = "frontend", DisplayName = "前端开发", MemberHandle = "frontend", AgentEnabled = true },
            new() { Id = "m_be", AgentId = "codex", AgentHandle = "codex", RoleKey = "backend", DisplayName = "后端开发", MemberHandle = "backend", AgentEnabled = true }
        };
        var conv = new Conversation { Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator, MaxAutoHops = 6 };

        var recovered = GroupChatRouter.ResolveFollowUpPlan(conv, members, "m_lead", "请开始开发\n<<<NEXT: @coder>>>", 1);
        Assert.Single(recovered.Stages);
        Assert.Equal(["m_fe", "m_be"], recovered.Stages[0].Select(m => m.Id).ToArray());
        Assert.NotNull(recovered.FuzzyRecoveredNotes);
        Assert.Contains("@coder → @frontend, @backend", recovered.FuzzyRecoveredNotes![0]);

        var unknown = GroupChatRouter.ResolveFollowUpPlan(conv, members, "m_lead", "<<<NEXT: @ghost>>>", 1);
        Assert.True(unknown.UsedStructuredDirective);
        Assert.Empty(unknown.Stages);
        Assert.Equal(["ghost"], unknown.UnresolvedTokens);
    }

    [Fact]
    public void BuildMemberPrompt_InstructsNonModeratorToReportToModeratorInsteadOfDone()
    {
        var members = new List<ConversationMember>
        {
            new() { Id = "m_lead", AgentId = "agy", AgentName = "AGY", AgentHandle = "agy", RoleKey = "lead", DisplayName = "主持分工", MemberHandle = "lead", IsModerator = true },
            new() { Id = "m_rev", AgentId = "codex", AgentName = "Codex", AgentHandle = "codex", RoleKey = "reviewer", DisplayName = "代码审查", MemberHandle = "reviewer" }
        };
        var conv = new Conversation { Id = "c1", Kind = ConversationKinds.Group, GroupMode = GroupModes.Moderator, MaxAutoHops = 5 };
        var msg = new ChatMessage { Id = 1, SenderType = "user", Content = "开始审查" };

        var reviewerPrompt = GroupChatOrchestrator.BuildMemberPrompt(conv, members, members[1], [msg], freshSession: true);
        Assert.Contains("<<<NEXT: @lead>>>", reviewerPrompt);
        Assert.Contains("请勿直接写 `<<<DONE>>>`", reviewerPrompt);

        var leadPrompt = GroupChatOrchestrator.BuildMemberPrompt(conv, members, members[0], [msg], freshSession: true);
        Assert.DoesNotContain("请勿直接写 `<<<DONE>>>`", leadPrompt);
        Assert.Contains("<<<DONE>>>", leadPrompt);
    }
}
