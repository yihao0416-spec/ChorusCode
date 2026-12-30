using System.Diagnostics;
using System.Text.Json;
using System.Net.Http.Json;
using AgentCollab.Server;
using AgentCollab.Server.Drivers;
using AgentCollab.Server.Models;
using AgentCollab.Server.Orchestration;
using AgentCollab.Server.Storage;
using Microsoft.Data.Sqlite;

var root = Directory.CreateTempSubdirectory("chorus-bench-");
try
{
    if (args.Contains("--legacy-pages"))
    {
        using var existing = new SqliteConnection($"Data Source={Path.Combine(root.FullName, "agent-collab.db")};Pooling=false");
        existing.Open();
        using var pages = existing.CreateCommand();
        pages.CommandText = "PRAGMA page_size=4096; VACUUM;";
        pages.ExecuteNonQuery();
    }
    var db = new AppDatabase(root.FullName);
    db.UpsertAgent(new AgentConfig { Id = "agent", Name = "Agent", Handle = "coder" });
    db.InsertConversation(new Conversation { Id = "room", Kind = "group", Title = "perf", WorkspacePath = root.FullName });
    db.UpsertMember(new ConversationMember { Id = "mem", AgentId = "agent", ConversationId = "room", RoleKey = "coder" });
    using (var conn = new SqliteConnection("Data Source=" + db.DbPath))
    {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<20000)
            INSERT INTO messages(conversation_id,sender_type,sender_agent_id,sender_member_id,sender_name,
                content,thinking,created_at,status,output_tokens)
            SELECT 'room', CASE WHEN i%4=1 THEN 'user' ELSE 'agent' END, 'agent','mem','Agent',
                printf('message %d %.*c',i,200,'v'),printf('%.*c',1500,'t'),'2026-01-01T00:00:00Z','completed',i%128 FROM seq;
            INSERT INTO context_pins(message_id,requirement) VALUES (9,1),(504,0);
            """;
        var start = Stopwatch.GetTimestamp();
        cmd.ExecuteNonQuery();
        Console.WriteLine($"seed 20k: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0.000} ms");
    }

    Measure("reopen 20k", () => new AppDatabase(root.FullName).GetConversations().Count, 1, repeats: 5);
    var bus = new EventBus();
    var git = new GitWorktreeService(root.FullName);
    var approvals = new ApprovalService(bus);
    using var acp = new AcpAgentDriver(approvals);
    var delegation = new DelegationService(db, bus, git, []);
    var tools = new WorkspaceToolService(root.FullName);
    GroupChatOrchestrator NewOrchestrator() => new(db, bus, delegation, git, tools, approvals, acp, []);
    var orch = NewOrchestrator();
    var members = db.GetMembers("room");
    var sample = string.Concat(Enumerable.Repeat("`@ignore` ", 3000)) + " @coder";
    Measure("mentions 3k", () => GroupChatRouter.ExtractMentions(sample, members).Targets.Count, 1);
    Measure("usage single", () => db.UsageBreakdown("agent", 19999).Count, 1);
    Measure("usage by agent", () => db.UsageBreakdown("agent", null).Count, 1);
    var measured = db.GetMessage(19999)!;
    var meter = new AgentConfig { Id = "agent", Name = "Agent" };
    void ChangeUsage(int ms) => db.RecordUsage(measured, meter, ms, false, false, null);
    ChangeUsage(0);
    Measure("usage after change", () => db.UsageBreakdown("agent", null).Count, 2, 5, ChangeUsage);
    Measure("stats per conversation", () => db.GetUsageStats("room").TotalTurns, 15000);
    Measure("pins", () => db.GetPins("room").Count, 2);
    Measure("context 32+pins", () => db.GetFreshContext("room", 32).Count, 34);
    Measure("page 50", () => db.GetMessagePage("room").Messages.Count, 50);
    Measure("search project miss", () => db.SearchMessagesGlobal("missing", project: "other").Count, 0, 5);
    Measure("search recent", () => db.SearchMessagesGlobal("message").Count, 50, 5);
    await MeasureHttp(root.FullName);
    int Preview()
    {
        var preview = orch.PreviewSwitchAsync("room", "mem", null).GetAwaiter().GetResult();
        var data = JsonSerializer.SerializeToElement(preview);
        if (data.GetProperty("throughId").GetInt64() != 20000 || data.GetProperty("Summary").GetString() is not { Length: > 0 })
            return -1;
        return data.GetProperty("MessageCount").GetInt32();
    }
    // Measure both changed and unchanged histories. Keep the edit itself outside the timed interval.
    using (var editor = new SqliteConnection("Data Source=" + db.DbPath))
    {
        editor.Open();
        using var edit = editor.CreateCommand();
        edit.CommandText = "UPDATE messages SET content='corrected ' || $n WHERE id=$id";
        var target = edit.Parameters.Add("$id", SqliteType.Integer);
        var index = edit.Parameters.Add("$n", SqliteType.Integer);
        void Change(int i)
        {
            index.Value = i;
            if (edit.ExecuteNonQuery() != 1) throw new InvalidOperationException("Missing edit target");
        }
        target.Value = 50;
        Measure("usage after text edit", () => db.UsageBreakdown("agent", null).Count, 2, 5, Change);
        Measure("switch after old edit", Preview, 20000, 5, Change);
        target.Value = 19999;
        Measure("switch after recent edit", Preview, 20000, 5, Change);
    }
    Measure("switch preview 20k", Preview, 20000, repeats: 5);
    int SearchSwitch(GroupChatOrchestrator owner, string query, long newest = 20000)
    {
        var result = owner.PreviewSwitchAsync("room", "mem", query).GetAwaiter().GetResult();
        var matches = JsonSerializer.SerializeToElement(result).GetProperty("matches");
        return matches[0].GetProperty("Id").GetInt64() == newest ? matches.GetArrayLength() : -1;
    }
    // Cold here means no in-process history. The SQLite and OS page caches remain warm.
    Measure("switch cold search 20k", () => SearchSwitch(NewOrchestrator(), "message"), 10, repeats: 5);
    var searchIndex = 0;
    var beforeSearch = GC.GetTotalMemory(true);
    Measure("switch new search 20k", () => SearchSwitch(orch, ++searchIndex % 2 == 0 ? "message" : "vvvv"), 10, repeats: 5);
    Measure("switch repeat search 20k", () => SearchSwitch(orch, "message"), 10, repeats: 5);
    Console.WriteLine($"search heap delta: {GC.GetTotalMemory(true) - beforeSearch:N0} B retained after preview");
    using (var editor = new SqliteConnection("Data Source=" + db.DbPath))
    {
        editor.Open();
        using var edit = editor.CreateCommand();
        edit.CommandText = "UPDATE messages SET content='change ' || $n WHERE id=50";
        var index = edit.Parameters.Add("$n", SqliteType.Integer);
        Measure("switch search after edit", () => SearchSwitch(orch, "message"), 10, 5, i =>
        {
            index.Value = i;
            if (edit.ExecuteNonQuery() != 1) throw new InvalidOperationException("Missing edit target");
        });
    }
    var appended = new List<long>();
    Measure("switch search after append", () => SearchSwitch(orch, "message", appended.LastOrDefault(20000L)), 10, 5, i =>
        appended.Add(db.InsertMessage(new ChatMessage { ConversationId = "room", SenderType = "user", Content = $"message {i}" }).Id));
    foreach (var id in appended) db.DeleteMessage(id);
    Measure("compact 20k", () =>
    {
        var digest = orch.ExecuteSlashCommandAsync("room", "/compact").GetAwaiter().GetResult().SystemMessage!.Content;
        return digest.Contains("message 9 ") && digest.Contains("message 20000 ") ? 1 : 0;
    }, 1, repeats: 5);
    Measure("fork 400 of 20k", () =>
    {
        var copy = orch.ForkConversationAsync("room", new ForkConversationRequest(400)).GetAwaiter().GetResult();
        return db.GetPins(copy.Id).Count;
    }, 1, repeats: 5);
    Measure("20 consecutive pages", () =>
    {
        long before = 20001; // Exclude the markers created by the compression benchmark.
        for (var i = 0; i < 20; i++)
        {
            var page = db.GetMessagePage("room", before: before);
            if (page.Messages.Count != 50 || page.Messages[^1].Id != before - 1) return -1;
            before = page.Messages[0].Id;
        }
        return (int)before;
    }, 19001);
}
finally
{
    SqliteConnection.ClearAllPools();
    if (root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) &&
        root.Name.StartsWith("chorus-bench-", StringComparison.Ordinal))
        root.Delete(recursive: true);
}

static async Task MeasureHttp(string dataDir)
{
    await using var app = ServerHost.CreateWebApplication(
        ["--urls", "http://127.0.0.1:0", "--Logging:LogLevel:Default", "Error"], dataDir);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    var samples = new List<double>();
    for (var i = 0; i < 10; i++)
    {
        var start = Stopwatch.GetTimestamp();
        var room = await client.GetFromJsonAsync<JsonElement>("/api/conversations/room");
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var messages = room.GetProperty("messages");
        if (messages.GetArrayLength() != 50 || messages[49].GetProperty("id").GetInt64() != 20000 ||
            room.GetProperty("members").GetArrayLength() != 1)
            throw new InvalidOperationException("The room snapshot did not include the expected page and member.");
        if (i > 0) samples.Add(elapsed);
    }
    samples.Sort();
    Console.WriteLine($"HTTP room 50: {samples[samples.Count / 2]:0.000} ms median");
    await app.StopAsync();
}

static void Measure(string name, Func<int> run, int expected, int repeats = 9, Action<int>? prepare = null)
{
    if (run() != expected) throw new InvalidOperationException($"Unexpected result for {name}");
    var samples = new double[repeats];
    long allocated = 0;
    for (var i = 0; i < repeats; i++)
    {
        prepare?.Invoke(i);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        var result = run();
        samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        if (result != expected) throw new InvalidOperationException($"Unexpected result for {name}");
    }
    allocated /= repeats;
    Array.Sort(samples);
    Console.WriteLine($"{name}: {samples[repeats / 2]:0.000} ms median, {allocated:N0} B/operation on calling thread");
}
