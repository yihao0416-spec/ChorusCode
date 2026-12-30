using System.Collections.Concurrent;
using System.Diagnostics;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;

namespace AgentCollab.Tests;

public sealed class AgentSwitchTests
{
    private const string AgentA = "agent-a";
    private const string AgentB = "agent-b";
    private const string AgentC = "agent-c";

    [Fact]
    public async Task AToBToARestoresNativeSessionsAndCarriesIntermediateMessagesAndRequirements()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-aba-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id switch
                {
                    AgentA when RequestsBy(requests, AgentA).Count == 1 => ReplyEvents("sess-A-native-1", "ALPHA-REPLY-1"),
                    AgentA => ReplyEvents("sess-A-native-1", "ALPHA-REPLY-4"),
                    AgentB when RequestsBy(requests, AgentB).Count == 1 => ReplyEvents("sess-B-native-1", "BETA-REPLY-2"),
                    AgentB when RequestsBy(requests, AgentB).Count == 2 => ReplyEvents("sess-B-native-1", "BETA-REPLY-3"),
                    _ => ReplyEvents("sess-B-native-1", "BETA-REPLY-5")
                };
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await SendAndWaitAsync(orchestrator, db, room.Id, "FIRST-TASK-A1", () => CompletedAgentCount(db, room.Id) == 1);
            var firstA = Assert.Single(RequestsBy(requests, AgentA));
            Assert.Null(firstA.ProviderSessionId);
            Assert.Equal("sess-A-native-1", db.GetMember("member-1")!.ProviderSessionId);

            var toB = await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentB, ExpectedAgentId: AgentA, Mode: "switch"));
            Assert.False(toB.Started);
            Assert.Equal("Agent Beta", toB.AgentName);
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            var savedA = db.GetAgentSession("member-1", AgentA, "");
            Assert.NotNull(savedA);
            Assert.Equal("sess-A-native-1", savedA.Value.SessionId);

            await SendAndWaitAsync(orchestrator, db, room.Id, "SECOND-TASK-B2", () => CompletedAgentCount(db, room.Id) == 2);
            var firstB = RequestsBy(requests, AgentB)[0];
            Assert.True(string.IsNullOrEmpty(firstB.ProviderSessionId));
            var firstBPrompt = PromptOf(firstB);
            Assert.Contains("SECOND-TASK-B2", firstBPrompt);
            Assert.Contains("ALPHA-REPLY-1", firstBPrompt);
            Assert.Equal("sess-B-native-1", db.GetMember("member-1")!.ProviderSessionId);

            await SendAndWaitAsync(orchestrator, db, room.Id, "THIRD-REQ-B3", () => CompletedAgentCount(db, room.Id) == 3);
            var reqMsg = db.GetMessages(room.Id).Last(m => m.SenderType == "user" && m.Content == "THIRD-REQ-B3");
            db.SetPin(room.Id, reqMsg.Id, pinned: true, requirement: true);
            Assert.Contains(reqMsg.Id, db.GetProjectRequirementIds(room.Id));
            var secondB = RequestsBy(requests, AgentB)[1];
            Assert.Equal("sess-B-native-1", secondB.ProviderSessionId);

            var toA = await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentA, ExpectedAgentId: AgentB, Mode: "switch"));
            Assert.False(toA.Started);
            Assert.Equal("Agent Alpha", toA.AgentName);
            Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
            var savedB = db.GetAgentSession("member-1", AgentB, "");
            Assert.NotNull(savedB);
            Assert.Equal("sess-B-native-1", savedB.Value.SessionId);

            await SendAndWaitAsync(orchestrator, db, room.Id, "FOURTH-TASK-A4", () => CompletedAgentCount(db, room.Id) == 4);
            var secondA = RequestsBy(requests, AgentA)[1];
            Assert.Equal("sess-A-native-1", secondA.ProviderSessionId);
            var resumedAPrompt = PromptOf(secondA);
            Assert.Contains("FOURTH-TASK-A4", resumedAPrompt);
            Assert.Contains("THIRD-REQ-B3", resumedAPrompt);
            Assert.Contains("BETA-REPLY-3", resumedAPrompt);

            var toBAgain = await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentB, ExpectedAgentId: AgentA, Mode: "switch"));
            Assert.False(toBAgain.Started);
            await SendAndWaitAsync(orchestrator, db, room.Id, "FIFTH-TASK-B5", () => CompletedAgentCount(db, room.Id) == 5);
            var thirdB = RequestsBy(requests, AgentB)[2];
            Assert.Equal("sess-B-native-1", thirdB.ProviderSessionId);
            var resumedBPrompt = PromptOf(thirdB);
            Assert.Contains("FIFTH-TASK-B5", resumedBPrompt);
            Assert.Contains("ALPHA-REPLY-4", resumedBPrompt);

            var agentMessages = db.GetMessages(room.Id).Where(m => m.SenderType == "agent").ToList();
            Assert.Equal(new[] { AgentA, AgentB, AgentB, AgentA, AgentB }, agentMessages.Select(m => m.SenderAgentId).ToArray());
            Assert.All(agentMessages, m => Assert.Equal("member-1", m.SenderMemberId));
            Assert.All(agentMessages, m => Assert.Equal(MessageStatuses.Completed, m.Status));

            var history = db.GetAgentSwitchHistory(room.Id, "member-1");
            Assert.Contains(history, h => h.FromName == "Agent Alpha" && h.ToName == "Agent Beta" && h.Mode == "switch");
            Assert.Contains(history, h => h.FromName == "Agent Beta" && h.ToName == "Agent Alpha" && h.Mode == "switch");
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task SwitchOnlyAfterRestartPersistsBindingWithoutStartingTurn()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-restart-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db1 = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db1.UpsertMember(new ConversationMember
            {
                Id = "member-1", ConversationId = room.Id, AgentId = AgentA,
                ProviderSessionId = "sess-A-persisted"
            });
            db1.InsertMessage(new ChatMessage
            {
                ConversationId = room.Id, SenderType = "user", Content = "before restart",
                CreatedAt = "2026-12-17T00:00:01Z"
            });
            var initialMessageCount = db1.GetMessages(room.Id).Count;

            var db2 = new AppDatabase(root);
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents("sess-unexpected", "SHOULD-NOT-RUN");
            });
            orchestrator = CreateOrchestrator(db2, root, driver);

            var result = await orchestrator.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(
                AgentB, ExpectedAgentId: AgentA, Model: "model-b-77", ReasoningEffort: "high",
                Mode: "switch", Busy: "reject"));

            Assert.False(result.Started);
            Assert.Equal("Agent Beta", result.AgentName);
            Assert.Empty(requests);
            Assert.False(orchestrator.IsRunning(room.Id));
            Assert.Equal(initialMessageCount, db2.GetMessages(room.Id).Count);

            var switched = db2.GetMember("member-1")!;
            Assert.Equal(AgentB, switched.AgentId);
            Assert.Equal("model-b-77", switched.ModelOverride);
            Assert.Equal("high", switched.ReasoningEffortOverride);
            foreach (var (model, effort) in new[] { ("old-model", "high"), ("model-b-77", "") })
            {
                var stale = new AgentSwitchRequest(AgentA, ExpectedAgentId: AgentB,
                    ExpectedModel: model, ExpectedReasoningEffort: effort);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    orchestrator.SwitchAgentAsync(room.Id, "member-1", stale));
            }
            Assert.Single(db2.GetAgentSwitchHistory(room.Id, "member-1"));
            Assert.Equal(string.Empty, switched.ProviderSessionId);
            var savedA = db2.GetAgentSession("member-1", AgentA, "");
            Assert.NotNull(savedA);
            Assert.Equal("sess-A-persisted", savedA.Value.SessionId);
            Assert.Single(db2.GetAgentSwitchHistory(room.Id, "member-1"),
                h => h.FromName == "Agent Alpha" && h.ToName == "Agent Beta" && h.Mode == "switch");

            var db3 = new AppDatabase(root);
            var persisted = db3.GetMember("member-1")!;
            Assert.Equal(AgentB, persisted.AgentId);
            Assert.Equal("model-b-77", persisted.ModelOverride);
            Assert.Equal("high", persisted.ReasoningEffortOverride);
            Assert.False(orchestrator.IsRunning(room.Id));

            var orchestrator3 = CreateOrchestrator(db3, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents("sess-B-after-restart", "BETA-AFTER-RESTART-3");
            }));
            try
            {
                await SendAndWaitAsync(orchestrator3, db3, room.Id, "AFTER-RESTART-TASK",
                    () => CompletedAgentCount(db3, room.Id) == 1);
                var bReq = Assert.Single(RequestsBy(requests, AgentB));
                Assert.Equal("model-b-77", bReq.Agent.DefaultModel);
                Assert.Equal("high", bReq.ReasoningEffort);
                Assert.True(string.IsNullOrEmpty(bReq.ProviderSessionId));
            }
            finally
            {
                await StopIfRunningAsync(orchestrator3, room.Id);
            }
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task ContinueFromFailedMessageStartsTargetAgentAndPreservesFailureHistory()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-continue-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentA
                    ? ErrorEvents("sess-A-failed", "HTTP 429 insufficient_quota: quota exceeded", "A-PARTIAL-ERROR-1")
                    : ReplyEvents("sess-B-continue", "B-CONTINUED-2");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await SendAndWaitAsync(orchestrator, db, room.Id, "FAILED-TASK-D1",
                () => db.GetMessages(room.Id).Any(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error));
            var messages = db.GetMessages(room.Id);
            var userMsg = Assert.Single(messages, m => m.SenderType == "user");
            var failed = Assert.Single(messages, m => m.SenderType == "agent");
            Assert.Equal(MessageStatuses.Error, failed.Status);
            Assert.Equal("quota", failed.FailureKind);
            Assert.Equal("member-1", failed.SenderMemberId);
            Assert.Equal(AgentA, failed.SenderAgentId);

            var result = await orchestrator.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(
                AgentB, ExpectedAgentId: AgentA, Mode: "continue", Busy: "reject",
                MessageId: failed.Id, Summary: "CUSTOM-HANDOFF-SUMMARY-44", ThroughId: userMsg.Id));
            Assert.True(result.Started);
            Assert.Equal("Agent Beta", result.AgentName);

            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderType == "agent" && m.SenderAgentId == AgentB && m.Status == MessageStatuses.Completed));
            var after = db.GetMessages(room.Id);
            var failedStillThere = after.Single(m => m.Id == failed.Id);
            Assert.Equal(MessageStatuses.Error, failedStillThere.Status);
            Assert.Equal("quota", failedStillThere.FailureKind);
            Assert.Single(after, m => m.SenderType == "user");
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);

            var bReq = Assert.Single(RequestsBy(requests, AgentB));
            Assert.True(string.IsNullOrEmpty(bReq.ProviderSessionId));
            var bPrompt = PromptOf(bReq);
            Assert.Contains("FAILED-TASK-D1", bPrompt);
            Assert.Contains("CUSTOM-HANDOFF-SUMMARY-44", bPrompt);

            var reply = after.Last(m => m.SenderAgentId == AgentB);
            Assert.Equal(MessageStatuses.Completed, reply.Status);
            Assert.Equal("member-1", reply.SenderMemberId);
            Assert.Contains("B-CONTINUED-2", reply.Content);
            Assert.Single(RequestsBy(requests, AgentA));

            await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.RetryAgentMessageAsync(room.Id, failed.Id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentA, Mode: "continue", MessageId: failed.Id)));
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            Assert.Equal(2, requests.Count);

            await SendAndWaitAsync(orchestrator, db, room.Id, "FOLLOWUP-D2",
                () => db.GetMessages(room.Id).Count(m => m.SenderType == "agent" && m.SenderAgentId == AgentB && m.Status == MessageStatuses.Completed) == 2);
            var secondB = RequestsBy(requests, AgentB)[1];
            Assert.Equal("sess-B-continue", secondB.ProviderSessionId);
            Assert.Contains("FOLLOWUP-D2", PromptOf(secondB));
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task OnceModeUsesTargetForOneTurnThenRestoresOriginalBinding()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-once-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                if (request.Agent.Id == AgentA && RequestsBy(requests, AgentA).Count == 1)
                    return ErrorEvents("sess-A-once", "quota exceeded");
                if (request.Agent.Id == AgentB)
                    return ReplyEvents("sess-B-temp", "BETA-ONCE-REPLY-2");
                return ReplyEvents("sess-A-once", "ALPHA-NEXT-REPLY-3");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await SendAndWaitAsync(orchestrator, db, room.Id, "ONCE-TASK-1",
                () => db.GetMessages(room.Id).Any(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error));
            var failed = db.GetMessages(room.Id).Single(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error);
            Assert.Equal("member-1", failed.SenderMemberId);

            var result = await orchestrator.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(
                AgentB, ExpectedAgentId: AgentA, Mode: "once", Busy: "reject", MessageId: failed.Id));
            Assert.True(result.Started);
            Assert.Equal("Agent Beta", result.AgentName);

            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderType == "agent" && m.SenderAgentId == AgentB && m.Status == MessageStatuses.Completed));

            var member = db.GetMember("member-1")!;
            Assert.Equal(AgentA, member.AgentId);
            Assert.Equal("sess-A-once", member.ProviderSessionId);

            var msgs = db.GetMessages(room.Id);
            var onceReply = Assert.Single(msgs, m => m.SenderType == "agent" && m.SenderAgentId == AgentB);
            Assert.Equal(MessageStatuses.Completed, onceReply.Status);
            Assert.Equal("member-1", onceReply.SenderMemberId);
            Assert.Contains("BETA-ONCE-REPLY-2", onceReply.Content);
            Assert.Single(RequestsBy(requests, AgentA));
            var bReq = Assert.Single(RequestsBy(requests, AgentB));
            Assert.True(string.IsNullOrEmpty(bReq.ProviderSessionId));
            Assert.Contains("ONCE-TASK-1", PromptOf(bReq));
            Assert.Contains(db.GetAgentSwitchHistory(room.Id, "member-1"),
                h => h.Mode == "once" && h.ToName == "Agent Beta");

            await SendAndWaitAsync(orchestrator, db, room.Id, "NEXT-TURN-3",
                () => db.GetMessages(room.Id).Count(m => m.SenderType == "agent" && m.SenderAgentId == AgentA && m.Status == MessageStatuses.Completed) == 1);
            var aCalls = RequestsBy(requests, AgentA);
            Assert.Equal(2, aCalls.Count);
            Assert.Equal("sess-A-once", aCalls[1].ProviderSessionId);
            Assert.Single(RequestsBy(requests, AgentB));
            var nextReply = db.GetMessages(room.Id).Last(m => m.SenderAgentId == AgentA);
            Assert.Equal("member-1", nextReply.SenderMemberId);

            var reopened = new AppDatabase(root).GetMember("member-1")!;
            Assert.Equal(AgentA, reopened.AgentId);
            Assert.Equal("sess-A-once", reopened.ProviderSessionId);
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task GroupSwitchPreservesRoleAliasAndRelaysToModerator()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-group-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group, GroupModes.Mention,
                Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta"));
            db.UpsertMember(new ConversationMember
            {
                Id = "m-lead", ConversationId = room.Id, AgentId = AgentA,
                DisplayName = "主持", MemberHandle = "lead", RoleKey = "lead", RolePrompt = "负责汇总收口",
                IsModerator = true, SortOrder = 0
            });
            db.UpsertMember(new ConversationMember
            {
                Id = "m-reviewer", ConversationId = room.Id, AgentId = AgentA,
                DisplayName = "代码审查", MemberHandle = "reviewer", RoleKey = "reviewer", RolePrompt = "负责审查代码",
                SortOrder = 1
            });

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentB
                    ? ReplyEvents("sess-B-review", "审查完成 REV-OK-2，请主持汇总。\n<<<NEXT: @lead>>>")
                    : ReplyEvents("sess-A-lead", "汇总完成 LEAD-OK-3。\n<<<DONE>>>");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            var sw = await orchestrator.SwitchAgentAsync(room.Id, "m-reviewer",
                new AgentSwitchRequest(AgentB, Mode: "switch"));
            Assert.False(sw.Started);
            Assert.Equal("Agent Beta", sw.AgentName);

            var reviewer = db.GetMember("m-reviewer")!;
            Assert.Equal(AgentB, reviewer.AgentId);
            Assert.Equal("代码审查", reviewer.DisplayName);
            Assert.Equal("reviewer", reviewer.MemberHandle);
            Assert.Equal("reviewer", reviewer.RoleKey);
            Assert.Equal("负责审查代码", reviewer.RolePrompt);
            Assert.Equal(1, reviewer.SortOrder);
            Assert.False(reviewer.IsModerator);
            var lead = db.GetMember("m-lead")!;
            Assert.Equal(AgentA, lead.AgentId);
            Assert.Equal("lead", lead.MemberHandle);
            Assert.Equal("负责汇总收口", lead.RolePrompt);

            await SendAndWaitAsync(orchestrator, db, room.Id, "@reviewer 请检查变更 REVIEW-CASE-9",
                () => db.GetMessages(room.Id).Count(m => m.SenderType == "agent" && m.Status == MessageStatuses.Completed) == 2);

            var bReq = Assert.Single(RequestsBy(requests, AgentB));
            Assert.Equal("m-reviewer", bReq.MemberId);
            var bPrompt = PromptOf(bReq);
            Assert.Contains("@reviewer", bPrompt);
            Assert.Contains("代码审查", bPrompt);
            Assert.Contains("负责审查代码", bPrompt);
            Assert.Contains("Agent Beta", bPrompt);
            Assert.Contains("REVIEW-CASE-9", bPrompt);

            var aReq = Assert.Single(RequestsBy(requests, AgentA));
            Assert.Equal("m-lead", aReq.MemberId);
            var leadPrompt = PromptOf(aReq);
            Assert.Contains("REV-OK-2", leadPrompt);
            Assert.Contains("@lead", leadPrompt);

            var agentMsgs = db.GetMessages(room.Id).Where(m => m.SenderType == "agent").ToList();
            Assert.Equal(new[] { AgentB, AgentA }, agentMsgs.Select(m => m.SenderAgentId).ToArray());
            Assert.Equal(new[] { "m-reviewer", "m-lead" }, agentMsgs.Select(m => m.SenderMemberId).ToArray());
            Assert.Contains("代码审查", agentMsgs[0].SenderName);
            Assert.Contains("Agent Beta", agentMsgs[0].SenderName);
            Assert.Contains("主持", agentMsgs[1].SenderName);
            Assert.Contains("Agent Alpha", agentMsgs[1].SenderName);
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task FailedMessageContinuationTargetsExactMemberInSharedAgentGroup()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-group-fail-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group, GroupModes.Mention,
                Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta"));
            db.UpsertMember(new ConversationMember
            {
                Id = "m-lead", ConversationId = room.Id, AgentId = AgentA,
                DisplayName = "主持", MemberHandle = "lead", RoleKey = "lead", RolePrompt = "负责汇总收口",
                IsModerator = true, SortOrder = 0
            });
            db.UpsertMember(new ConversationMember
            {
                Id = "m-reviewer", ConversationId = room.Id, AgentId = AgentA,
                DisplayName = "代码审查", MemberHandle = "reviewer", RoleKey = "reviewer", RolePrompt = "负责审查代码",
                SortOrder = 1
            });

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentA
                    ? ErrorEvents("sess-A-group", "HTTP 429 insufficient_quota: quota exceeded")
                    : ReplyEvents("sess-B-group", "ROLE-CONTINUED-6");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await SendAndWaitAsync(orchestrator, db, room.Id, "@reviewer SHARED-FAIL-5",
                () => db.GetMessages(room.Id).Any(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error));
            var userMsg = db.GetMessages(room.Id).Single(m => m.SenderType == "user");
            var failed = db.GetMessages(room.Id).Single(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error);
            Assert.Equal("m-reviewer", failed.SenderMemberId);
            Assert.Equal(AgentA, failed.SenderAgentId);
            Assert.Equal("quota", failed.FailureKind);

            var result = await orchestrator.SwitchAgentAsync(room.Id, "m-reviewer", new AgentSwitchRequest(
                AgentB, ExpectedAgentId: AgentA, Mode: "continue", Busy: "reject",
                MessageId: failed.Id, ThroughId: userMsg.Id));
            Assert.True(result.Started);
            Assert.Equal("Agent Beta", result.AgentName);
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderAgentId == AgentB && m.Status == MessageStatuses.Completed));

            var reviewer = db.GetMember("m-reviewer")!;
            Assert.Equal(AgentB, reviewer.AgentId);
            Assert.Equal("代码审查", reviewer.DisplayName);
            Assert.Equal("reviewer", reviewer.MemberHandle);
            Assert.Equal("reviewer", reviewer.RoleKey);
            var lead = db.GetMember("m-lead")!;
            Assert.Equal(AgentA, lead.AgentId);

            var aReq = Assert.Single(RequestsBy(requests, AgentA));
            Assert.Equal("m-reviewer", aReq.MemberId);
            var bReq = Assert.Single(RequestsBy(requests, AgentB));
            Assert.Equal("m-reviewer", bReq.MemberId);
            Assert.Contains("SHARED-FAIL-5", PromptOf(bReq));
            Assert.Contains("@reviewer", PromptOf(bReq));
            Assert.DoesNotContain(requests, r => r.MemberId == "m-lead");

            var bReply = db.GetMessages(room.Id).Last(m => m.SenderAgentId == AgentB);
            Assert.Equal(MessageStatuses.Completed, bReply.Status);
            Assert.Equal("m-reviewer", bReply.SenderMemberId);
            Assert.Contains("ROLE-CONTINUED-6", bReply.Content);
            Assert.Single(db.GetMessages(room.Id), m => m.SenderType == "user");
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task BusyRejectThrowsAndLeavesOriginalRunUntouched()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-busy-reject-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });

            var started = NewSignal();
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentA
                    ? WaitUntilCancelledEvents(request, started, "A-PARTIAL-BUSY-1")
                    : ReplyEvents("sess-B", "B-REPLY-BUSY-2");
            });
            orchestrator = CreateOrchestrator(db, root, driver);
            var orch = orchestrator;

            await orchestrator.HandleUserMessageAsync(room.Id, "BUSY-REJECT-1");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(
                    AgentB, ExpectedAgentId: AgentA, Mode: "continue", Busy: "reject")));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
            Assert.True(orchestrator.IsRunning(room.Id));
            Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
            Assert.Empty(db.GetAgentSwitchHistory(room.Id, "member-1"));
            Assert.Empty(RequestsBy(requests, AgentB));
            await Task.Delay(80);
            Assert.True(orchestrator.IsRunning(room.Id));
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task BusyWaitDelaysSwitchUntilCurrentRunEnds()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-busy-wait-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });

            var started = NewSignal();
            var allowFinish = NewSignal();
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentA
                    ? GatedReplyEvents(request, started, allowFinish, "sess-A-wait", "A-FINISHED-WAIT-1")
                    : ReplyEvents("sess-B-wait", "SHOULD-NOT-RUN");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await orchestrator.HandleUserMessageAsync(room.Id, "BUSY-WAIT-1");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var switchTask = orchestrator.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(
                AgentB, ExpectedAgentId: AgentA, Mode: "switch", Busy: "wait"));
            await Task.Delay(180);
            Assert.False(switchTask.IsCompleted);
            Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
            Assert.True(orchestrator.IsRunning(room.Id));
            Assert.Empty(RequestsBy(requests, AgentB));

            allowFinish.TrySetResult();
            var result = await switchTask.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.False(result.Started);
            Assert.Equal("Agent Beta", result.AgentName);

            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id));
            var msgs = db.GetMessages(room.Id);
            var aMsg = Assert.Single(msgs, m => m.SenderAgentId == AgentA);
            Assert.Equal(MessageStatuses.Completed, aMsg.Status);
            Assert.Equal("member-1", aMsg.SenderMemberId);
            Assert.Contains("A-FINISHED-WAIT-1", aMsg.Content);
            Assert.DoesNotContain(msgs, m => m.SenderAgentId == AgentB);
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            Assert.Empty(RequestsBy(requests, AgentB));
            var savedA = db.GetAgentSession("member-1", AgentA, "");
            Assert.NotNull(savedA);
            Assert.Equal("sess-A-wait", savedA.Value.SessionId);
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task BusyStopCancelsCurrentRunAndContinuesWithTarget()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-busy-stop-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });

            var started = NewSignal();
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentA
                    ? WaitUntilCancelledEvents(request, started, "A-PARTIAL-STOP-1")
                    : ReplyEvents("sess-B-stop", "B-AFTER-STOP-2");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await orchestrator.HandleUserMessageAsync(room.Id, "BUSY-STOP-1");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var result = await orchestrator.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(
                AgentB, ExpectedAgentId: AgentA, Mode: "continue", Busy: "stop")).WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(result.Started);
            Assert.Equal("Agent Beta", result.AgentName);

            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderAgentId == AgentB && m.Status == MessageStatuses.Completed));
            var msgs = db.GetMessages(room.Id);
            var aMsg = Assert.Single(msgs, m => m.SenderAgentId == AgentA);
            var bMsg = Assert.Single(msgs, m => m.SenderAgentId == AgentB);
            Assert.Equal(MessageStatuses.Cancelled, aMsg.Status);
            Assert.Contains("A-PARTIAL-STOP-1", aMsg.Content);
            Assert.Equal("member-1", aMsg.SenderMemberId);
            Assert.Equal(MessageStatuses.Completed, bMsg.Status);
            Assert.Equal("member-1", bMsg.SenderMemberId);
            Assert.Contains("B-AFTER-STOP-2", bMsg.Content);
            Assert.True(aMsg.Id < bMsg.Id);
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            Assert.Single(RequestsBy(requests, AgentA));
            var bReq = Assert.Single(RequestsBy(requests, AgentB));
            Assert.Contains("BUSY-STOP-1", PromptOf(bReq));
            Assert.Single(msgs, m => m.SenderType == "user");
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task DuplicateAndStaleSwitchRejectedWithoutSideEffects()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-dup-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta"), Agent(AgentC, "Agent Gamma", "gamma")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents("sess-unused", "SHOULD-NOT-RUN");
            });
            orchestrator = CreateOrchestrator(db, root, driver);
            var orch = orchestrator;

            var first = await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentB, ExpectedAgentId: AgentA, Mode: "switch"));
            Assert.False(first.Started);
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            var historyCount = db.GetAgentSwitchHistory(room.Id, "member-1").Count;
            Assert.Equal(1, historyCount);

            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentB, ExpectedAgentId: AgentB, Mode: "switch")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentB, Mode: "switch")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentC, ExpectedAgentId: AgentA, Mode: "switch")));

            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            Assert.Equal(historyCount, db.GetAgentSwitchHistory(room.Id, "member-1").Count);
            Assert.Empty(requests);
            Assert.Empty(db.GetMessages(room.Id));

            var back = await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentA, ExpectedAgentId: AgentB, Mode: "switch"));
            Assert.False(back.Started);
            Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
            Assert.Equal(2, db.GetAgentSwitchHistory(room.Id, "member-1").Count);
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task ConcurrentSwitchesFromSameExpectedAgentAllowOnlyOneWinner()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-race-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta"), Agent(AgentC, "Agent Gamma", "gamma")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents("sess-unused", "SHOULD-NOT-RUN");
            });
            orchestrator = CreateOrchestrator(db, root, driver);
            var orch = orchestrator;

            async Task<(bool Ok, Exception? Error)> AttemptAsync(string target)
            {
                try
                {
                    await orch.SwitchAgentAsync(room.Id, "member-1",
                        new AgentSwitchRequest(target, ExpectedAgentId: AgentA, Mode: "switch"));
                    return (true, null);
                }
                catch (Exception ex)
                {
                    return (false, ex);
                }
            }

            var outcomes = await Task.WhenAll(AttemptAsync(AgentB), AttemptAsync(AgentC));
            Assert.Equal(1, outcomes.Count(o => o.Ok));
            var failure = Assert.Single(outcomes, o => !o.Ok).Error;
            Assert.IsType<InvalidOperationException>(failure);
            var winner = outcomes[0].Ok ? AgentB : AgentC;
            Assert.Equal(winner, db.GetMember("member-1")!.AgentId);
            var history = Assert.Single(db.GetAgentSwitchHistory(room.Id, "member-1"));
            Assert.Equal(winner == AgentB ? "Agent Beta" : "Agent Gamma", history.ToName);
            Assert.Empty(db.GetMessages(room.Id));
            Assert.Empty(requests);
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task InvalidTargetsAndOptionsAreRejectedWithoutMutation()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-invalid-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                Agent(AgentA, "Agent Alpha", "alpha"),
                Agent(AgentB, "Agent Beta", "beta"),
                Agent("agent-disabled", "Disabled Agent", "disabled", enabled: false),
                Agent("agent-uninstalled", "Uninstalled Agent", "uninstalled", installed: false),
                Agent("agent-provider", "Provider Agent", "provider", driver: AgentDriverType.OpenAiCompatible));
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            db.InsertConversation(new Conversation
            {
                Id = "room-2", Title = "Other Room", Kind = ConversationKinds.Direct, WorkspacePath = root,
                CreatedAt = "2026-12-17T00:00:00Z", UpdatedAt = "2026-12-17T00:00:00Z"
            });
            db.UpsertMember(new ConversationMember { Id = "member-2", ConversationId = "room-2", AgentId = AgentA });

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents("sess-unused", "SHOULD-NOT-RUN");
            });
            orchestrator = CreateOrchestrator(db, root, driver);
            var orch = orchestrator;

            async Task AssertRejectedAsync(Func<Task> action)
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(action);
                Assert.False(string.IsNullOrWhiteSpace(ex.Message));
                Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
                Assert.Empty(db.GetAgentSwitchHistory(room.Id, "member-1"));
            }

            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest("missing-agent")));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest("agent-disabled")));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest("agent-uninstalled")));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest("agent-provider")));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest("  ")));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(AgentB, Mode: "bogus")));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-1", new AgentSwitchRequest(AgentB, Busy: "bogus")));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "missing-member", new AgentSwitchRequest(AgentB)));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync(room.Id, "member-2", new AgentSwitchRequest(AgentB)));
            await AssertRejectedAsync(() => orch.SwitchAgentAsync("missing-room", "member-1", new AgentSwitchRequest(AgentB)));

            Assert.Empty(requests);
            Assert.Empty(db.GetMessages(room.Id));
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task ClearIsolatesSavedSessionsHandoffAndPromptMemory()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-clear-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                if (request.Agent.Id == AgentA)
                    return RequestsBy(requests, AgentA).Count == 1
                        ? ReplyEvents("sess-A-old", "OLD-ALPHA-REPLY-1")
                        : ReplyEvents("sess-A-new", "NEW-ALPHA-REPLY-3");
                return ReplyEvents("sess-B-old", "OLD-BETA-REPLY-2");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await SendAndWaitAsync(orchestrator, db, room.Id, "OLD-USER-SECRET-1", () => CompletedAgentCount(db, room.Id) == 1);
            var oldUser = db.GetMessages(room.Id).Last(m => m.SenderType == "user");
            db.SetPin(room.Id, oldUser.Id, pinned: true, requirement: true);

            await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentB, ExpectedAgentId: AgentA, Mode: "switch"));
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            await SendAndWaitAsync(orchestrator, db, room.Id, "OLD-B-USER-2", () => CompletedAgentCount(db, room.Id) == 2);
            Assert.Equal("sess-B-old", db.GetMember("member-1")!.ProviderSessionId);

            var clear = await orchestrator.ExecuteSlashCommandAsync(room.Id, "/clear");
            Assert.True(clear.Ok);
            Assert.NotNull(clear.SystemMessage);
            Assert.Equal(string.Empty, db.GetMember("member-1")!.ProviderSessionId);
            Assert.Null(db.GetAgentSession("member-1", AgentA, ""));
            Assert.Null(db.GetAgentSession("member-1", AgentB, ""));
            Assert.Null(db.GetPendingTransfer("member-1"));

            await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentA, ExpectedAgentId: AgentB, Mode: "switch"));
            Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
            Assert.Equal(string.Empty, db.GetMember("member-1")!.ProviderSessionId);

            await SendAndWaitAsync(orchestrator, db, room.Id, "NEW-AFTER-CLEAR-3", () => CompletedAgentCount(db, room.Id) == 3);
            var newA = RequestsBy(requests, AgentA)[1];
            Assert.True(string.IsNullOrEmpty(newA.ProviderSessionId));
            var prompt = PromptOf(newA);
            Assert.Contains("NEW-AFTER-CLEAR-3", prompt);
            Assert.DoesNotContain("OLD-USER-SECRET-1", prompt);
            Assert.DoesNotContain("OLD-ALPHA-REPLY-1", prompt);
            Assert.DoesNotContain("OLD-B-USER-2", prompt);
            Assert.DoesNotContain("OLD-BETA-REPLY-2", prompt);
            Assert.All(db.GetMessages(room.Id).Where(m => m.SenderType == "agent"), m => Assert.Equal("member-1", m.SenderMemberId));
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task AutoFailoverOnQuotaSwitchesToFirstEligibleBackupAndContinues()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-failover-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                Agent(AgentA, "Agent Alpha", "alpha"),
                Agent(AgentB, "Agent Beta", "beta"),
                Agent("agent-disabled", "Disabled Agent", "disabled", enabled: false),
                Agent("agent-uninstalled", "Uninstalled Agent", "uninstalled", installed: false));
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            ConfigureFailover(db, enabled: true, automatic: true,
                agentIds: [AgentA, "agent-disabled", "agent-uninstalled", AgentB],
                triggers: ["quota", "balance"], preserveSession: true);

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentA
                    ? ErrorEvents("sess-A-quota-fail", "HTTP 429 insufficient_quota: you exceeded your current quota")
                    : ReplyEvents("sess-B-failover", "BACKUP-REPLY-OK-2");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await orchestrator.HandleUserMessageAsync(room.Id, "QUOTA-TASK-1");
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderAgentId == AgentB && m.Status == MessageStatuses.Completed));
            await WaitForStableAsync(() => !orchestrator.IsRunning(room.Id), quietMs: 300);

            Assert.Single(RequestsBy(requests, AgentA));
            Assert.Single(RequestsBy(requests, AgentB));
            Assert.Empty(RequestsBy(requests, "agent-disabled"));
            Assert.Empty(RequestsBy(requests, "agent-uninstalled"));
            Assert.Equal(2, requests.Count);

            var msgs = db.GetMessages(room.Id);
            var failed = Assert.Single(msgs, m => m.SenderType == "agent" && m.Status == MessageStatuses.Error);
            Assert.Equal("quota", failed.FailureKind);
            Assert.Equal("member-1", failed.SenderMemberId);
            Assert.Equal(AgentA, failed.SenderAgentId);
            var reply = Assert.Single(msgs, m => m.SenderType == "agent" && m.Status == MessageStatuses.Completed);
            Assert.Equal(AgentB, reply.SenderAgentId);
            Assert.Equal("member-1", reply.SenderMemberId);
            Assert.Contains("BACKUP-REPLY-OK-2", reply.Content);
            Assert.Single(msgs, m => m.SenderType == "user");

            var bReq = Assert.Single(RequestsBy(requests, AgentB));
            Assert.True(string.IsNullOrEmpty(bReq.ProviderSessionId));
            Assert.Contains("QUOTA-TASK-1", PromptOf(bReq));
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            Assert.Equal("sess-B-failover", db.GetMember("member-1")!.ProviderSessionId);
            var savedA = db.GetAgentSession("member-1", AgentA, "");
            Assert.NotNull(savedA);
            Assert.Equal("sess-A-quota-fail", savedA.Value.SessionId);
            Assert.Contains(db.GetAgentSwitchHistory(room.Id, "member-1"),
                h => h.FromName == "Agent Alpha" && h.ToName == "Agent Beta");
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task AutoFailoverWalksOrderedBackupsUntilSuccess()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-failover-chain-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta"), Agent(AgentC, "Agent Gamma", "gamma"));
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            ConfigureFailover(db, enabled: true, automatic: true,
                agentIds: [AgentB, AgentC], triggers: ["quota", "balance"], preserveSession: true);

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id switch
                {
                    AgentA => ErrorEvents("sess-A-chain", "HTTP 429 insufficient_quota: quota exceeded"),
                    AgentB => ErrorEvents("sess-B-chain", "HTTP 402 Payment Required: insufficient balance"),
                    _ => ReplyEvents("sess-C-chain", "C-BACKUP-DONE-3")
                };
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await orchestrator.HandleUserMessageAsync(room.Id, "CHAIN-TASK-2");
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderAgentId == AgentC && m.Status == MessageStatuses.Completed));
            await WaitForStableAsync(() => !orchestrator.IsRunning(room.Id), quietMs: 300);

            Assert.Single(RequestsBy(requests, AgentA));
            Assert.Single(RequestsBy(requests, AgentB));
            Assert.Single(RequestsBy(requests, AgentC));
            Assert.Equal(3, requests.Count);
            Assert.Contains("CHAIN-TASK-2", PromptOf(RequestsBy(requests, AgentB)[0]));
            Assert.Contains("CHAIN-TASK-2", PromptOf(RequestsBy(requests, AgentC)[0]));

            var msgs = db.GetMessages(room.Id);
            var errors = msgs.Where(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error).ToList();
            Assert.Equal(2, errors.Count);
            Assert.Equal("quota", errors.Single(m => m.SenderAgentId == AgentA).FailureKind);
            Assert.Equal("balance", errors.Single(m => m.SenderAgentId == AgentB).FailureKind);
            Assert.All(errors, m => Assert.Equal("member-1", m.SenderMemberId));
            var reply = Assert.Single(msgs, m => m.SenderType == "agent" && m.Status == MessageStatuses.Completed);
            Assert.Equal(AgentC, reply.SenderAgentId);
            Assert.Equal("member-1", reply.SenderMemberId);
            Assert.Contains("C-BACKUP-DONE-3", reply.Content);
            Assert.Single(msgs, m => m.SenderType == "user");
            Assert.Equal(AgentC, db.GetMember("member-1")!.AgentId);
            var history = db.GetAgentSwitchHistory(room.Id, "member-1");
            Assert.Contains(history, h => h.FromName == "Agent Alpha" && h.ToName == "Agent Beta");
            Assert.Contains(history, h => h.FromName == "Agent Beta" && h.ToName == "Agent Gamma");
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task AutoFailoverStopsWithoutCyclingWhenAllBackupsExhausted()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-failover-loop-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta"), Agent(AgentC, "Agent Gamma", "gamma"));
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            ConfigureFailover(db, enabled: true, automatic: true,
                agentIds: [AgentB, AgentA, AgentC], triggers: ["quota", "balance"], notify: true, preserveSession: true);

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ErrorEvents($"sess-{request.Agent.Id}-loop", "HTTP 429 insufficient_quota: quota exceeded");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await orchestrator.HandleUserMessageAsync(room.Id, "LOOP-TASK-3");
            await WaitUntilAsync(() => db.GetMessages(room.Id).Any(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error),
                TimeSpan.FromSeconds(8));
            await WaitForStableAsync(() => !orchestrator.IsRunning(room.Id), quietMs: 500, timeout: TimeSpan.FromSeconds(10));

            Assert.Single(RequestsBy(requests, AgentA));
            Assert.Single(RequestsBy(requests, AgentB));
            Assert.Single(RequestsBy(requests, AgentC));
            Assert.Equal(3, requests.Count);
            Assert.Single(db.GetMessages(room.Id), m => m.SenderName == "备用智能体已用尽");
            Assert.All(requests.GroupBy(r => r.Agent.Id), g => Assert.Single(g));
            var errors = db.GetMessages(room.Id).Where(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error).ToList();
            Assert.Equal(3, errors.Count);
            Assert.All(errors, m =>
            {
                Assert.Equal("quota", m.FailureKind);
                Assert.Equal("member-1", m.SenderMemberId);
            });
            Assert.DoesNotContain(db.GetMessages(room.Id), m => m.SenderType == "agent" && m.Status == MessageStatuses.Completed);
            Assert.False(orchestrator.IsRunning(room.Id));
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false, true, "quota", true)]
    [InlineData(true, false, "quota", true)]
    [InlineData(true, true, "balance", true)]
    [InlineData(true, true, "quota", false)]
    public async Task AutoFailoverDoesNotSwitchWhenDisabledOrInapplicable(bool enabled, bool automatic, string trigger, bool withBackup)
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-failover-off-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            ConfigureFailover(db, enabled, automatic,
                agentIds: withBackup ? new List<string> { AgentB } : [], triggers: new List<string> { trigger }, preserveSession: true);

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.Agent.Id == AgentA
                    ? ErrorEvents("sess-A-no-failover", "HTTP 429 insufficient_quota: quota exceeded")
                    : ReplyEvents("sess-B-no-failover", "SHOULD-NOT-RUN");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await orchestrator.HandleUserMessageAsync(room.Id, "NO-FAILOVER-1");
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderType == "agent" && m.Status == MessageStatuses.Error));
            await WaitForStableAsync(() => !orchestrator.IsRunning(room.Id), quietMs: 300);

            Assert.Single(RequestsBy(requests, AgentA));
            Assert.Empty(RequestsBy(requests, AgentB));
            Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
            var failed = Assert.Single(db.GetMessages(room.Id), m => m.SenderType == "agent");
            Assert.Equal(MessageStatuses.Error, failed.Status);
            Assert.Equal("quota", failed.FailureKind);
            Assert.Equal("member-1", failed.SenderMemberId);
            Assert.Empty(db.GetAgentSwitchHistory(room.Id, "member-1"));
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task AutoFailoverDropsOldSessionWhenPreserveSessionDisabled()
    {
        var root = Directory.CreateTempSubdirectory("chorus-switch-preserve-").FullName;
        GroupChatOrchestrator? orchestrator = null;
        try
        {
            var db = CreateDatabase(root, out var room,
                agents: [Agent(AgentA, "Agent Alpha", "alpha"), Agent(AgentB, "Agent Beta", "beta")]);
            db.UpsertMember(new ConversationMember { Id = "member-1", ConversationId = room.Id, AgentId = AgentA });
            ConfigureFailover(db, enabled: true, automatic: true,
                agentIds: [AgentB], triggers: ["quota"], preserveSession: false);

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var driver = new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                if (request.Agent.Id == AgentA)
                    return RequestsBy(requests, AgentA).Count == 1
                        ? ErrorEvents("sess-A-drop", "HTTP 429 insufficient_quota: quota exceeded")
                        : ReplyEvents("sess-A-new", "ALPHA-FRESH-3");
                return ReplyEvents("sess-B-drop", "BETA-AFTER-DROP-2");
            });
            orchestrator = CreateOrchestrator(db, root, driver);

            await orchestrator.HandleUserMessageAsync(room.Id, "DROP-TASK-1");
            await WaitUntilAsync(() => !orchestrator.IsRunning(room.Id)
                && db.GetMessages(room.Id).Any(m => m.SenderAgentId == AgentB && m.Status == MessageStatuses.Completed));
            await WaitForStableAsync(() => !orchestrator.IsRunning(room.Id), quietMs: 300);
            Assert.Equal(AgentB, db.GetMember("member-1")!.AgentId);
            Assert.Null(db.GetAgentSession("member-1", AgentA, ""));

            await orchestrator.SwitchAgentAsync(room.Id, "member-1",
                new AgentSwitchRequest(AgentA, ExpectedAgentId: AgentB, Mode: "switch"));
            Assert.Equal(AgentA, db.GetMember("member-1")!.AgentId);
            await SendAndWaitAsync(orchestrator, db, room.Id, "DROP-TASK-2",
                () => db.GetMessages(room.Id).Count(m => m.SenderType == "agent" && m.SenderAgentId == AgentA && m.Status == MessageStatuses.Completed) == 1);
            var secondA = RequestsBy(requests, AgentA)[1];
            Assert.True(string.IsNullOrEmpty(secondA.ProviderSessionId));
            Assert.Contains("DROP-TASK-2", PromptOf(secondA));
            Assert.Equal("sess-A-new", db.GetMember("member-1")!.ProviderSessionId);
        }
        finally
        {
            if (orchestrator is not null) await StopIfRunningAsync(orchestrator, "room-1");
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("partial result", 1)]
    public async Task ExpiredSessionRebuildsOnlyBeforeOutput(string? partial, int expectedAttempts)
    {
        var root = Directory.CreateTempSubdirectory("chorus-expired-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Alpha", "alpha"), Agent(AgentB, "Beta", "beta"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            db.UpdateMemberRuntime("role", providerSessionId: "lost-session");
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.ProviderSessionId == null ? ReplyEvents("new-session", "recovered")
                    : ErrorEvents(null, "No rollout found for thread lost-session", partial);
            }));
            await orch.SwitchAgentAsync(room.Id, "role", new(AgentB));
            await SendAndWaitAsync(orch, db, room.Id, "beta instruction", () => CompletedAgentCount(db, room.Id) == 1);
            await orch.SwitchAgentAsync(room.Id, "role", new(AgentA, Summary: "HANDOFF"));
            await SendAndWaitAsync(orch, db, room.Id, "next step", () => requests.Count >= 2);
            var attempts = RequestsBy(requests, AgentA);
            Assert.Equal(expectedAttempts, attempts.Count);
            Assert.Equal("lost-session", attempts[0].ProviderSessionId);
            if (partial == null)
            {
                Assert.Null(attempts[1].ProviderSessionId);
                Assert.Contains("HANDOFF", attempts[1].Prompt);
                Assert.Contains("beta instruction", attempts[1].Prompt);
                Assert.Contains("next step", attempts[1].Prompt);
                Assert.Equal("new-session", db.GetMember("role")!.ProviderSessionId);
                Assert.Null(db.GetPendingTransfer("role"));
            }
            Assert.Equal(2, db.GetMessages(room.Id).Count(m => m.SenderType == "user"));
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitingCanBeCancelledAndQueuedTurnRunsExactlyOnce(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory("chorus-queue-switch-").FullName;
        GroupChatOrchestrator? orch = null;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Alpha", "alpha"), Agent(AgentB, "Beta", "beta"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            var started = NewSignal();
            var gate = NewSignal();
            var requests = new ConcurrentQueue<AgentRunRequest>();
            orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return requests.Count == 1 ? GatedReplyEvents(request, started, gate, "original", "finished")
                    : ReplyEvents("second", "queued reply");
            }));
            await orch.HandleUserMessageAsync(room.Id, "initial task");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var cts = new CancellationTokenSource();
            var switching = orch.SwitchAgentAsync(room.Id, "role", new(AgentB, Mode: "continue", Busy: "wait"), cts.Token);
            var queued = await orch.SubmitUserMessageAsync(room.Id, "queued task");
            Assert.NotNull(queued.Queued);
            if (cancel)
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => switching);
                Assert.True(orch.IsRunning(room.Id));
            }
            gate.TrySetResult();
            if (!cancel) Assert.False((await switching.WaitAsync(TimeSpan.FromSeconds(5))).Started);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id) && CompletedAgentCount(db, room.Id) == 2);
            Assert.Empty(orch.GetQueuedMessages(room.Id));
            Assert.Equal(2, requests.Count);
            Assert.Equal(cancel ? AgentA : AgentB, requests.Last().Agent.Id);
            Assert.Contains("queued task", requests.Last().Prompt);
        }
        finally
        {
            if (orch != null) await StopIfRunningAsync(orch, "room-1");
            TryDelete(root);
        }
    }

    [Fact]
    public async Task PendingApprovalBlocksWaitAndIsCancelledByExplicitStop()
    {
        var root = Directory.CreateTempSubdirectory("chorus-approval-switch-").FullName;
        GroupChatOrchestrator? orch = null;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Alpha", "alpha"), Agent(AgentB, "Beta", "beta"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            var approvals = new ApprovalService(new EventBus());
            var started = NewSignal();
            orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
                WaitUntilCancelledEvents(request, started)), approvals);
            await orch.HandleUserMessageAsync(room.Id, "task");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var approval = approvals.RequestApprovalAsync(room.Id, AgentA, "Alpha", "pending", "test", CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => orch.SwitchAgentAsync(room.Id, "role",
                new(AgentB, Busy: "wait")).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(approval.IsCompleted);
            Assert.Equal(AgentA, db.GetMember("role")!.AgentId);
            await orch.SwitchAgentAsync(room.Id, "role", new(AgentB, Busy: "stop"));
            Assert.False(await approval.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Empty(approvals.GetPending(room.Id));
            Assert.Equal(AgentB, db.GetMember("role")!.AgentId);
        }
        finally
        {
            if (orch != null) await StopIfRunningAsync(orch, "room-1");
            TryDelete(root);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LongHistoryKeepsCurrentInstructionPinsAndRecentWorkWithinBudget(bool newMember, bool nativeSession)
    {
        var root = Directory.CreateTempSubdirectory("chorus-history-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, newMember ? ConversationKinds.Group : ConversationKinds.Direct,
                GroupModes.Mention, Agent(AgentA, "Alpha", "alpha"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            var pin = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "user", Content = "PIN-DECISION" });
            db.SetPin(room.Id, pin.Id, true);
            for (var i = 0; i < 40; i++)
                db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", Content = $"answer-{i}:" + new string('文', 4000) });
            if (!newMember)
                db.UpdateMemberRuntime("role", providerSessionId: nativeSession ? "session" : null,
                    lastSeenMessageId: db.GetMessages(room.Id).Last().Id);

            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents(null, "done");
            }));
            var instruction = "START" + new string('字', 17000) + "END-OF-INSTRUCTION";
            await orch.HandleUserMessageAsync(room.Id, instruction, recipientMemberId: newMember ? "role" : null);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            var run = Assert.Single(requests);
            if (nativeSession) Assert.Equal(instruction, run.Prompt);
            var prompt = nativeSession ? Assert.IsType<string>(run.FreshSessionPrompt) : run.Prompt;
            Assert.InRange(prompt.Length, instruction.Length, instruction.Length + 14000);
            Assert.Contains(instruction, prompt);
            Assert.Contains("PIN-DECISION", prompt);
            Assert.Contains("answer-39:", prompt);
            Assert.DoesNotContain("answer-0:", prompt);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task AttachmentPreviewsShareBudgetAndOnlyCurrentTurnIncludesContents()
    {
        var root = Directory.CreateTempSubdirectory("chorus-attachment-budget-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Alpha", "alpha"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents(null, "done");
            }));
            var bytes = System.Text.Encoding.UTF8.GetBytes("PREVIEW-LONG-LINE" + new string('x', 180000));
            var ws = new WorkspaceToolService(root);
            var first = await ws.SaveBase64FileAsync(Convert.ToBase64String(bytes), "first.txt");
            var second = await ws.SaveBase64FileAsync(Convert.ToBase64String(bytes), "second.txt");
            await orch.HandleUserMessageAsync(room.Id, "看附件", attachments: [first, second]);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            await SendAndWaitAsync(orch, db, room.Id, "继续", () => requests.Count == 2);
            var initial = requests.First().Prompt;
            Assert.InRange(initial.Length, 1, 8100);
            Assert.Contains("PREVIEW-LONG-LINE", initial);
            Assert.Contains(first.LocalPath, initial);
            Assert.Contains(second.LocalPath, initial);
            Assert.DoesNotContain("PREVIEW-LONG-LINE", requests.Last().Prompt);
            Assert.Contains("first.txt", requests.Last().Prompt);
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("partial reply", 1)]
    [InlineData("[错误] diagnostic in real output", 1)]
    public async Task ContextErrorRetriesOnceWithShorterHistoryAndCompleteInstruction(string? partial, int attempts)
    {
        var root = Directory.CreateTempSubdirectory("chorus-context-retry-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Alpha", "alpha"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            for (var i = 0; i < 12; i++)
                db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", Content = new string('文', 3000) });
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ErrorEvents(null, "内容太长了，请精简输入或开启新对话", partial);
            }));
            var instruction = new string('字', 3000) + "IMPORTANT-TAIL";
            await SendAndWaitAsync(orch, db, room.Id, instruction, () => !requests.IsEmpty);
            Assert.Equal(attempts, requests.Count);
            if (partial == null)
            {
                Assert.True(requests.Last().Prompt.Length < requests.First().Prompt.Length);
                Assert.Contains(instruction, requests.Last().Prompt);
            }
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task ContextErrorDoesNotSendALargerRetryWhenNoSessionOrHistoryCanBeReduced()
    {
        var root = Directory.CreateTempSubdirectory("chorus-context-input-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Alpha", "alpha"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ErrorEvents(null, "内容太长了，请精简输入或开启新对话");
            }));
            var instruction = new string('字', 30000) + "IMPORTANT-TAIL";
            await SendAndWaitAsync(orch, db, room.Id, instruction, () => !requests.IsEmpty);
            Assert.Equal(instruction, Assert.Single(requests).Prompt);
            Assert.Equal(AgentFailover.Context, db.GetMessages(room.Id).Last(m => m.SenderType == "agent").FailureKind);
        }
        finally { TryDelete(root); }
    }

    private const string EmptyReasoningError = "API Error: agent2api: an empty reply (the model answered nothing; try again) — " +
        "cut at its length, the whole output spent on reasoning (the request's limit was 100000 tokens: raise max_tokens in the agent, or ask for less reasoning)";

    [Fact]
    public async Task EmptyReasoningReplyRetriesOnceAtLowerEffortAndKeepsSessionAndDefaults()
    {
        var root = Directory.CreateTempSubdirectory("chorus-reasoning-reply-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Claude Code", "claude"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA, ReasoningEffortOverride = "max" });
            db.UpdateMemberRuntime("role", providerSessionId: "old-session");
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return requests.Count == 1 ? ClaudeRejectionEvents(EmptyReasoningError) : ReplyEvents("old-session", "recovered");
            }));
            await SendAndWaitAsync(orch, db, room.Id, "KEEP-TASK", () => !requests.IsEmpty);
            var reply = Assert.Single(db.GetMessages(room.Id), m => m.SenderType == "agent");
            Assert.Equal("recovered", reply.Content);
            Assert.Equal(MessageStatuses.Completed, reply.Status);
            Assert.Equal(2, requests.Count);
            Assert.Equal("max", requests.First().ReasoningEffort);
            Assert.Equal("medium", requests.Last().ReasoningEffort);
            Assert.Equal(requests.First().Prompt, requests.Last().Prompt);
            Assert.Equal("old-session", requests.Last().ProviderSessionId);
            Assert.Equal("max", db.GetMember("role")!.ReasoningEffortOverride);
            await SendAndWaitAsync(orch, db, room.Id, "NEXT-TURN", () => requests.Count > 2);
            Assert.Equal("max", requests.Last().ReasoningEffort);
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("tool")]
    [InlineData("lowest")]
    [InlineData("plain-error")]
    [InlineData("exhausted-twice")]
    public async Task EmptyReasoningReplyAvoidsUnsafeOrRepeatedRequests(string scenario)
    {
        var root = Directory.CreateTempSubdirectory("chorus-reasoning-guard-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Claude Code", "claude"));
            var effort = scenario == "lowest" ? "low" : "max";
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA, ReasoningEffortOverride = effort });
            var error = scenario == "plain-error" ? "API Error: agent2api: an empty reply (try again)" : EmptyReasoningError;
            var attempts = 0;
            async IAsyncEnumerable<AgentStreamEvent> Fail()
            {
                attempts++;
                if (scenario == "partial") yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "partial work");
                if (scenario == "tool")
                {
                    yield return new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "edit", ToolName: "Edit");
                    yield return new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "edit", ToolOutput: "done");
                }
                await foreach (var evt in ClaudeRejectionEvents(error)) yield return evt;
            }
            var orch = CreateOrchestrator(db, root, new CallbackDriver(_ => Fail()));
            await SendAndWaitAsync(orch, db, room.Id, "work", () => attempts > 0);
            Assert.Equal(scenario == "exhausted-twice" ? 2 : 1, attempts);
            var last = Assert.Single(db.GetMessages(room.Id), m => m.SenderType == "agent");
            Assert.Equal(MessageStatuses.Error, last.Status);
            Assert.Equal(1, last.Content.Split(error).Length - 1);
            if (scenario == "partial") Assert.Contains("partial work", last.Content);
            if (scenario == "tool") Assert.Contains("Edit", last.ToolCallsJson);
            if (scenario == "exhausted-twice") Assert.Contains("重试一次", last.Content);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task EmptyReasoningReplyDoesNotRestartWhenStoppedOrSwitching()
    {
        foreach (var cancel in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            var request = new AgentRunRequest("room", Agent(AgentA, "Claude Code", "claude"), "work", ".", null, stop.Token, ReasoningEffort: "max");
            var calls = 0;
            var switching = false;
            var driver = new CallbackDriver(_ =>
            {
                calls++;
                return ClaudeRejectionEvents(EmptyReasoningError);
            });
            var observed = new List<AgentEventKind>();
            try
            {
                await foreach (var evt in driver.RunWithReasoningRetryAsync(request, () => switching))
                {
                    observed.Add(evt.Kind);
                    if (evt.Kind != AgentEventKind.Phase) continue;
                    if (cancel) stop.Cancel();
                    else switching = true;
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Assert.Contains(AgentEventKind.Phase, observed);
            Assert.DoesNotContain(AgentEventKind.TurnCompleted, observed);
            if (!cancel) Assert.Contains(AgentEventKind.Error, observed);
            Assert.Equal(1, calls);
        }
    }

    [Fact]
    public async Task EmptyReasoningReplyCombinesUsageButOmitsStreamedDiagnostic()
    {
        var agent = Agent(AgentA, "Claude Code", "claude");
        var request = new AgentRunRequest("room", agent, "work", ".", null, CancellationToken.None);
        var calls = 0;
        async IAsyncEnumerable<AgentStreamEvent> Run(AgentRunRequest turn)
        {
            await Task.Yield();
            if (++calls == 1)
            {
                yield return new AgentStreamEvent(AgentEventKind.ThinkingDelta, Text: "thinking");
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: EmptyReasoningError[..3]);
                yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: EmptyReasoningError[3..]);
                yield return new AgentStreamEvent(AgentEventKind.Error, Text: EmptyReasoningError, InputTokens: 40, OutputTokens: 100000, CostUsd: 2);
                yield break;
            }
            Assert.Equal("medium", turn.ReasoningEffort);
            yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: "answer");
            yield return new AgentStreamEvent(AgentEventKind.TurnCompleted, InputTokens: 42, OutputTokens: 80, CostUsd: 0.5);
        }
        var events = new List<AgentStreamEvent>();
        await foreach (var evt in new CallbackDriver(Run).RunWithReasoningRetryAsync(request)) events.Add(evt);
        Assert.Equal(2, calls);
        Assert.Equal("answer", Assert.Single(events, e => e.Kind == AgentEventKind.TextDelta).Text);
        Assert.Single(events, e => e.Kind == AgentEventKind.Phase);
        Assert.DoesNotContain(events, e => e.Kind == AgentEventKind.Error);
        var terminal = Assert.Single(events, e => e.Kind == AgentEventKind.TurnCompleted);
        Assert.Equal(82, terminal.InputTokens);
        Assert.Equal(100080, terminal.OutputTokens);
        Assert.Equal(2.5, terminal.CostUsd);
    }

    private const string QuWorkError = "API Error: 400 agent2api: QuWork 未接受本次请求 (HTTP 400, quwork_upstream)\n\n" +
        "If other sessions work and this one keeps failing, start a new session.";

    [Theory]
    [InlineData(QuWorkError, true)]
    [InlineData("API Error: 400 内容太长了，请精简输入或开启新对话", true)]
    [InlineData("API Error: 400 invalid model parameter", false)]
    public async Task ClaudeRejectedResumeRecoversOnlyForSessionOrContextFailures(string error, bool recover)
    {
        var root = Directory.CreateTempSubdirectory("chorus-claude-rejected-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Claude Code", "claude"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            var prior = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "KEEP-TASK" });
            db.UpdateMemberRuntime("role", providerSessionId: "old-session", lastSeenMessageId: prior.Id);
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return request.ProviderSessionId != null ? ClaudeRejectionEvents(error) : ReplyEvents("new-session", "recovered");
            }));
            await SendAndWaitAsync(orch, db, room.Id, "NEXT-STEP", () => !requests.IsEmpty);
            Assert.Equal(recover ? 2 : 1, requests.Count);
            var failed = Assert.Single(db.GetMessages(room.Id), m => m.Status == MessageStatuses.Error);
            Assert.Equal("[错误] " + error, failed.Content);
            if (recover)
            {
                Assert.Null(requests.Last().ProviderSessionId);
                Assert.Contains("KEEP-TASK", requests.Last().Prompt);
                Assert.Contains("NEXT-STEP", requests.Last().Prompt);
                Assert.DoesNotContain("API Error:", requests.Last().Prompt);
                Assert.Equal("new-session", db.GetMember("role")!.ProviderSessionId);
                Assert.Equal(1, CompletedAgentCount(db, room.Id));
            }
        }
        finally { TryDelete(root); }
    }

    private static async IAsyncEnumerable<AgentStreamEvent> ClaudeRejectionEvents(string error)
    {
        await Task.CompletedTask;
        var assistant = new { type = "assistant", error = "invalid_request", message = new { content = new[] { new { type = "text", text = error } } } };
        var result = new { type = "result", is_error = true, result = error, session_id = "old-session" };
        bool text = false, thinking = false;
        foreach (var row in new object[] { assistant, result })
            foreach (var evt in ClaudeCliDriver.ParseLine(System.Text.Json.JsonSerializer.Serialize(row), ref text, ref thinking))
                yield return evt;
    }

    [Fact]
    public async Task EmptyReasoningClaudeProcessLowersEffortOnSameSession()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("chorus-reasoning-cli-").FullName;
        try
        {
            var agent = Agent(AgentA, "Claude Code", "claude");
            agent.CommandPath = Path.Combine(root, "claude.cmd");
            var diagnostic = System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "result", is_error = true, result = EmptyReasoningError, session_id = "active",
                usage = new { input_tokens = 50, output_tokens = 100000 }
            });
            await File.WriteAllTextAsync(Path.Combine(root, "failure.json"), diagnostic + "\r\n");
            await File.WriteAllTextAsync(agent.CommandPath, """
                @echo off
                echo %*>> "%~dp0calls.txt"
                findstr /C:"CLI-TASK" >nul || exit /b 3
                if exist "%~dp0first" goto retry
                echo first> "%~dp0first"
                type "%~dp0failure.json"
                exit /b 1
                :retry
                echo {"type":"result","is_error":false,"result":"done","session_id":"active","usage":{"input_tokens":51,"output_tokens":20}}
                """);
            var db = CreateDatabase(root, out var room, agent);
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA, ReasoningEffortOverride = "max" });
            db.UpdateMemberRuntime("role", providerSessionId: "active");
            var orch = CreateOrchestrator(db, root, new ClaudeCliDriver());
            await orch.HandleUserMessageAsync(room.Id, "CLI-TASK");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id), TimeSpan.FromSeconds(25));
            var calls = await File.ReadAllLinesAsync(Path.Combine(root, "calls.txt"));
            Assert.Equal(2, calls.Length);
            Assert.All(calls, call => Assert.Contains("--resume active", call));
            Assert.Contains("--effort max", calls[0]);
            Assert.Contains("--effort medium", calls[1]);
            var reply = Assert.Single(db.GetMessages(room.Id), m => m.SenderType == "agent");
            Assert.Equal("done", reply.Content);
            Assert.Equal(101, reply.InputTokens);
            Assert.Equal(100020, reply.OutputTokens);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task QuWorkClaudeProcessDropsResumeAndReplaysOnlyTheTask()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("chorus-claude-process-").FullName;
        try
        {
            var agent = Agent(AgentA, "Claude Code", "claude");
            agent.CommandPath = Path.Combine(root, "claude.cmd");
            var script = Path.Combine(root, "fixture.ps1");
            await File.WriteAllTextAsync(agent.CommandPath,
                $"@echo off\r\npowershell.exe -NoLogo -NoProfile -File \"{script}\" %*\r\nexit /b %ERRORLEVEL%\r\n");
            await File.WriteAllTextAsync(script, """
                $body = [Console]::In.ReadToEnd()
                Add-Content -LiteralPath (Join-Path $PSScriptRoot 'calls.txt') -Value ($args -join ' ')
                if ($args -contains '--resume') {
                    $reason = 'API Error: 400 agent2api (HTTP 400, quwork_upstream). If other sessions work and this one keeps failing, start a new session.'
                    $assistant = @{type='assistant';error='invalid_request';message=@{content=@(@{type='text';text=$reason})}}
                    [Console]::Out.WriteLine(($assistant | ConvertTo-Json -Depth 6 -Compress))
                    $failure = @{type='result';is_error=$true;result=$reason;session_id='old-session'}
                    [Console]::Out.WriteLine(($failure | ConvertTo-Json -Compress))
                    exit 1
                }
                Set-Content -LiteralPath (Join-Path $PSScriptRoot 'retry.txt') -Value $body
                [Console]::Out.WriteLine('{"type":"result","is_error":false,"result":"recovered","session_id":"fresh-session"}')
                """);
            var db = CreateDatabase(root, out var room, agent);
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA, ReasoningEffortOverride = "max" });
            var prior = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "KEEP-TASK" });
            db.UpdateMemberRuntime("role", providerSessionId: "old-session", lastSeenMessageId: prior.Id);
            var orch = CreateOrchestrator(db, root, new ClaudeCliDriver());
            await orch.HandleUserMessageAsync(room.Id, "NEXT-STEP");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id), TimeSpan.FromSeconds(25));
            var calls = await File.ReadAllLinesAsync(Path.Combine(root, "calls.txt"));
            Assert.Equal(2, calls.Length);
            Assert.All(calls, call => Assert.Contains("--effort max", call));
            Assert.Contains("--resume old-session", calls[0]);
            Assert.DoesNotContain("--resume", calls[1]);
            var prompt = await File.ReadAllTextAsync(Path.Combine(root, "retry.txt"));
            Assert.Contains("KEEP-TASK", prompt);
            Assert.Contains("NEXT-STEP", prompt);
            Assert.DoesNotContain("quwork_upstream", prompt);
            Assert.Equal("fresh-session", db.GetMember("role")!.ProviderSessionId);
            Assert.Equal(1, CompletedAgentCount(db, room.Id));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task QuWorkLegacyCompactResumesGroupWithOriginalTaskAndCleanSummary()
    {
        var root = Directory.CreateTempSubdirectory("chorus-legacy-compact-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group, GroupModes.Mention, Agent(AgentA, "Claude Code", "claude"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "BEFORE-CLEAR" });
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "system", SenderName = "新会话上下文" });
            var task = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = new string('文', 300) + "TASK-END" });
            var parent = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", SenderName = "主持", Content = "ASSIGNMENT" });
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", Status = MessageStatuses.Error,
                Content = QuWorkError + "\n\n[错误] " + QuWorkError });
            var old = db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "system", SenderName = "上下文压缩 (/compact)",
                Content = "**上下文已压缩摘要**（CLI Session 已重建，以下要点将延续到下一轮）：\n- **代码实现 (Claude Code)**: " + QuWorkError + "\n\n[错误] API Error:…" });
            db.SaveRunProgress(room.Id, new RunProgress(task.Id, parent.Id, 1, "failed", [], [["role"]]));
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents("new-session", "done");
            }));
            orch.ResumeRun(room.Id, task.Id);
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            var run = Assert.Single(requests);
            Assert.Contains(task.Content, run.Prompt);
            Assert.Contains("ASSIGNMENT", run.Prompt);
            Assert.DoesNotContain("QuWork", run.Prompt);
            Assert.DoesNotContain("BEFORE-CLEAR", run.Prompt);
            Assert.Equal(old.Content, db.GetMessage(old.Id)!.Content);
        }
        finally { TryDelete(root); }
    }

    [Theory]
    [InlineData("partial", false, 1)]
    [InlineData(null, true, 1)]
    [InlineData(null, false, 2)]
    public async Task QuWorkRecoveryStopsAfterWorkOrOneFreshAttempt(string? partial, bool tool, int expected)
    {
        var root = Directory.CreateTempSubdirectory("chorus-session-guard-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Claude Code", "claude"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            db.UpdateMemberRuntime("role", providerSessionId: "stale");
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return Reject();
            }));
            async IAsyncEnumerable<AgentStreamEvent> Reject()
            {
                if (tool)
                {
                    yield return new AgentStreamEvent(AgentEventKind.ToolCall, ToolCallId: "edit", ToolName: "Edit");
                    yield return new AgentStreamEvent(AgentEventKind.ToolResult, ToolCallId: "edit", ToolOutput: "done");
                }
                if (partial != null) yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: partial);
                await foreach (var evt in ClaudeRejectionEvents(QuWorkError)) yield return evt;
            }
            await SendAndWaitAsync(orch, db, room.Id, "work", () => !requests.IsEmpty);
            Assert.Equal(expected, requests.Count);
            Assert.True(string.IsNullOrEmpty(db.GetMember("role")!.ProviderSessionId));
            var last = db.GetMessages(room.Id).Last(m => m.SenderType == "agent");
            Assert.Equal(MessageStatuses.Error, last.Status);
            if (partial != null) Assert.Contains(partial, last.Content);
            if (tool) Assert.Contains("Edit", last.ToolCallsJson);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task CompactOmitsRepeatedQuWorkErrorsAndKeepsTaskAndWork()
    {
        var root = Directory.CreateTempSubdirectory("chorus-compact-errors-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, ConversationKinds.Group, GroupModes.Mention, Agent(AgentA, "Claude Code", "claude"));
            db.UpsertMember(new ConversationMember { Id = "role", ConversationId = room.Id, AgentId = AgentA });
            db.UpdateMemberRuntime("role", providerSessionId: "stale");
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "KEEP-TASK" });
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", Content = "PREVIOUS-WORK" });
            var echo = QuWorkError + "\n\n[错误] " + QuWorkError;
            for (var i = 0; i < 7; i++)
                db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", Status = MessageStatuses.Error, Content = echo });
            var requests = new ConcurrentQueue<AgentRunRequest>();
            var orch = CreateOrchestrator(db, root, new CallbackDriver(request =>
            {
                requests.Enqueue(request);
                return ReplyEvents("clean", "done");
            }));
            var compact = await orch.ExecuteSlashCommandAsync(room.Id, "/compact");
            Assert.True(compact.Ok);
            Assert.Empty(requests);
            Assert.DoesNotContain("QuWork", compact.SystemMessage!.Content);
            Assert.Contains("KEEP-TASK", compact.SystemMessage.Content);
            Assert.Contains("PREVIOUS-WORK", compact.SystemMessage.Content);
            Assert.Equal(7, db.GetMessages(room.Id).Count(m => m.Content == echo));
            await orch.HandleUserMessageAsync(room.Id, "继续", recipientMemberId: "role");
            await WaitUntilAsync(() => !orch.IsRunning(room.Id));
            var next = Assert.Single(requests);
            Assert.Null(next.ProviderSessionId);
            Assert.Contains("KEEP-TASK", next.Prompt);
            Assert.DoesNotContain("quwork_upstream", next.Prompt);
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public async Task CompactBoundsLongPinnedMessagesAndKeepsTheLatestWork()
    {
        var root = Directory.CreateTempSubdirectory("chorus-pin-budget-").FullName;
        try
        {
            var db = CreateDatabase(root, out var room, Agent(AgentA, "Alpha", "alpha"));
            var pin = db.InsertMessage(new ChatMessage { ConversationId = room.Id, Content = "PIN-DECISION" + new string('字', 80000) });
            db.SetPin(room.Id, pin.Id, true);
            db.InsertMessage(new ChatMessage { ConversationId = room.Id, SenderType = "agent", Content = "LATEST-RESULT" });
            var orch = CreateOrchestrator(db, root, new CallbackDriver(_ => ReplyEvents(null, "done")));
            var compact = await orch.ExecuteSlashCommandAsync(room.Id, "/compact");
            Assert.True(compact.Ok);
            var digest = compact.SystemMessage!.Content;
            Assert.InRange(digest.Length, 1, 5000);
            Assert.Contains("PIN-DECISION", digest);
            Assert.Contains("LATEST-RESULT", digest);
            Assert.Equal(pin.Content, db.GetMessage(pin.Id)!.Content);
        }
        finally { TryDelete(root); }
    }

    private static AppDatabase CreateDatabase(string root, out Conversation room, params AgentConfig[] agents) =>
        CreateDatabase(root, out room, ConversationKinds.Direct, GroupModes.Mention, agents);

    private static AppDatabase CreateDatabase(string root, out Conversation room, string kind, string groupMode, params AgentConfig[] agents)
    {
        var db = new AppDatabase(root);
        foreach (var agent in agents) db.UpsertAgent(agent);
        room = new Conversation
        {
            Id = "room-1",
            Title = "Agent Switch Test Room",
            Kind = kind,
            GroupMode = groupMode,
            MaxAutoHops = 6,
            WorkspacePath = root,
            CreatedAt = "2026-12-17T00:00:00Z",
            UpdatedAt = "2026-12-17T00:00:00Z"
        };
        db.InsertConversation(room);
        return db;
    }

    private static GroupChatOrchestrator CreateOrchestrator(AppDatabase db, string root, IAgentDriver driver,
        ApprovalService? approvals = null)
    {
        var bus = new EventBus();
        var git = new GitWorktreeService(root);
        approvals ??= new ApprovalService(bus);
        var acp = new AcpAgentDriver(approvals);
        var delegation = new DelegationService(db, bus, git, [driver]);
        return new GroupChatOrchestrator(db, bus, delegation, git,
            new WorkspaceToolService(root), approvals, acp, [driver]);
    }

    private static AgentConfig Agent(string id, string name, string handle,
        AgentDriverType driver = AgentDriverType.Claude, bool enabled = true, bool installed = true) => new()
    {
        Id = id,
        Name = name,
        Handle = handle,
        Driver = driver,
        Enabled = enabled,
        Installed = installed,
        IsCustom = true
    };

    private static void ConfigureFailover(AppDatabase db, bool enabled, bool automatic,
        List<string> agentIds, List<string> triggers, bool notify = false, bool preserveSession = true)
    {
        var settings = db.GetAppSettings();
        settings.AgentFailover = new AgentFailoverSettings
        {
            Enabled = enabled,
            Automatic = automatic,
            AgentIds = agentIds,
            Triggers = triggers,
            Notify = notify,
            PreserveSession = preserveSession
        };
        db.SaveAppSettings(settings);
    }

    private static List<AgentRunRequest> RequestsBy(ConcurrentQueue<AgentRunRequest> requests, string agentId) =>
        requests.Where(r => string.Equals(r.Agent.Id, agentId, StringComparison.OrdinalIgnoreCase)).ToList();

    private static string PromptOf(AgentRunRequest request) =>
        $"{request.Prompt}\n{request.FreshSessionPrompt ?? string.Empty}";

    private static int CompletedAgentCount(AppDatabase db, string roomId) =>
        db.GetMessages(roomId).Count(m => m.SenderType == "agent" && m.Status == MessageStatuses.Completed);

    private static async Task SendAndWaitAsync(GroupChatOrchestrator orchestrator, AppDatabase db, string roomId,
        string content, Func<bool> done)
    {
        await orchestrator.HandleUserMessageAsync(roomId, content);
        await WaitUntilAsync(() => !orchestrator.IsRunning(roomId) && done());
    }

    private static async Task StopIfRunningAsync(GroupChatOrchestrator orchestrator, string roomId)
    {
        if (!orchestrator.IsRunning(roomId)) return;
        orchestrator.StopConversation(roomId);
        try { await WaitUntilAsync(() => !orchestrator.IsRunning(roomId), TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
    }

    private static async IAsyncEnumerable<AgentStreamEvent> ReplyEvents(string? sessionId, string text)
    {
        await Task.CompletedTask;
        if (!string.IsNullOrEmpty(sessionId))
            yield return new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: sessionId);
        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
        yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> ErrorEvents(string? sessionId, string error, string? partialText = null)
    {
        await Task.CompletedTask;
        if (!string.IsNullOrEmpty(sessionId))
            yield return new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: sessionId);
        if (!string.IsNullOrEmpty(partialText))
            yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: partialText);
        yield return new AgentStreamEvent(AgentEventKind.Error, Text: error);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> GatedReplyEvents(
        AgentRunRequest request, TaskCompletionSource started, TaskCompletionSource gate, string? sessionId, string text)
    {
        started.TrySetResult();
        await gate.Task.WaitAsync(request.CancellationToken);
        if (!string.IsNullOrEmpty(sessionId))
            yield return new AgentStreamEvent(AgentEventKind.SessionStarted, SessionId: sessionId);
        yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: text);
        yield return new AgentStreamEvent(AgentEventKind.TurnCompleted);
    }

    private static async IAsyncEnumerable<AgentStreamEvent> WaitUntilCancelledEvents(
        AgentRunRequest request, TaskCompletionSource started, string? partialText = null)
    {
        // Yield the partial text first: the consumer runs this body only after it has
        // fully processed the previous event, so signalling here guarantees the partial
        // output was already recorded before the test asks for cancellation.
        if (!string.IsNullOrEmpty(partialText))
            yield return new AgentStreamEvent(AgentEventKind.TextDelta, Text: partialText);
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, request.CancellationToken);
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(8));
        while (!condition()) await Task.Delay(20, cts.Token);
    }

    private static async Task WaitForStableAsync(Func<bool> condition, int quietMs = 400, TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        var quietSince = Stopwatch.StartNew();
        while (true)
        {
            if (condition())
            {
                if (quietSince.ElapsedMilliseconds >= quietMs) return;
            }
            else
            {
                quietSince.Restart();
            }
            await Task.Delay(25, cts.Token);
        }
    }

    private static void TryDelete(string root)
    {
        try { Directory.Delete(root, true); } catch { }
    }

    private sealed class CallbackDriver(Func<AgentRunRequest, IAsyncEnumerable<AgentStreamEvent>> handler) : IAgentDriver
    {
        public AgentDriverType DriverType => AgentDriverType.Claude;
        public IAsyncEnumerable<AgentStreamEvent> RunTurnAsync(AgentRunRequest request) => handler(request);
    }
}
