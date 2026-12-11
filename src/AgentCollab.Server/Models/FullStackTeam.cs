using System.Text.RegularExpressions;

namespace AgentCollab.Server.Models;

internal static class FullStackTeam
{
    internal const string Id = "team_mention_full";
    private const string Name = "全栈研发团队";
    private const string Description = "前端负责界面与交互，后端负责业务逻辑与数据，架构、审查和测试按任务参与。";
    private const string LeadPrompt = "拆解需求并协调分阶段交付。需要调研时先末尾写 <<<NEXT: @architect>>>；界面与交互、业务逻辑可并行开发时在末尾写 <<<PARALLEL: @frontend, @backend>>>；开发完成前不要同时触发审查或测试。最终汇总完写 <<<DONE>>>。";
    private const string LegacyLeadPrompt = "负责需求拆解、技术协调、多方意见综合与决策收敛，按需点名对应角色推进。";
    private const string LegacyCoderPrompt = "负责具体功能开发、重构与缺陷修复，保持代码简洁并与项目风格一致。";
    private const string LegacyDescription = "5人全角色阵容：按需 @点名 召唤主持、架构调研、代码实现、代码审查或测试验证，按需响应不浪费 Token。";

    private static readonly PresetRoleTemplate Frontend = new("前端开发",
        "负责布局、排版、配色和视觉层级，兼顾交互反馈、响应式布局与可访问性。沿用项目设计风格，在实际页面检查效果，并与后端约定接口。", false, Handle: "frontend");
    private static readonly PresetRoleTemplate Backend = new("后端开发",
        "负责业务规则、接口契约、数据模型与持久化。明确输入输出、错误处理、事务和并发边界，用测试验证逻辑，并与前端联调。", false, Handle: "backend");
    private static readonly Regex CoderMention = new(@"(?<![\p{L}\p{N}._-])@coder(?![\p{L}\p{N}_/\\-]|\.[\p{L}\p{N}_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static TeamPreset Create() => new(Id, Name, Description, GroupModes.Moderator, false,
    [
        new("主持分工", LeadPrompt, true, Handle: "lead"),
        new("架构调研", "先通读代码库与模块依赖，梳理影响面与潜在风险，输出低风险实现方案。", false, Handle: "architect"),
        Frontend,
        Backend,
        new("代码审查", "严格审查代码质量、安全隐患、并发与边界条件，给出具体文件名与修改建议。", false, Handle: "reviewer"),
        new("测试验证", "编写或补全单元测试与集成测试，运行测试并排查边界问题。界面问题反馈给 @frontend，业务或数据问题反馈给 @backend。", false, Handle: "qa")
    ], MaxAutoHops: 3, IsBuiltIn: true);

    internal static TeamPreset? UpgradeLegacy(TeamPreset saved)
    {
        if (!string.Equals(saved.Id, Id, StringComparison.OrdinalIgnoreCase)) return null;
        static bool HasHandle(PresetRoleTemplate role, string handle) =>
            string.Equals(role.Handle, handle, StringComparison.OrdinalIgnoreCase);
        if (saved.Roles.Any(role => role is null) || saved.Roles.Count(role => HasHandle(role, "coder")) != 1 ||
            saved.Roles.Any(role => HasHandle(role, "frontend") || HasHandle(role, "backend"))) return null;

        var roles = new List<PresetRoleTemplate>();
        foreach (var role in saved.Roles)
        {
            if (HasHandle(role, "coder"))
            {
                foreach (var specialist in new[] { Frontend, Backend })
                {
                    var prompt = specialist.RolePrompt;
                    if (!string.IsNullOrWhiteSpace(role.RolePrompt) && role.RolePrompt != LegacyCoderPrompt)
                        prompt += "\n" + CoderMention.Replace(role.RolePrompt, "@" + specialist.Handle);
                    roles.Add(specialist with { AgentId = role.AgentId, ModelOverride = role.ModelOverride,
                        RolePrompt = prompt, IsModerator = role.IsModerator && specialist == Frontend });
                }
            }
            else
            {
                var prompt = HasHandle(role, "lead") && role.RolePrompt == LegacyLeadPrompt
                    ? LeadPrompt : CoderMention.Replace(role.RolePrompt ?? "", "@frontend 或 @backend");
                roles.Add(role with { RolePrompt = prompt });
            }
        }

        return saved with
        {
            Name = saved.Name == "全栈研发团队（@点名协作）" ? Name : saved.Name,
            Description = saved.Description == LegacyDescription ? Description : saved.Description,
            GroupMode = saved.GroupMode == GroupModes.Mention ? GroupModes.Moderator : saved.GroupMode,
            Roles = roles
        };
    }
}
