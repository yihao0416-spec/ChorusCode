using System.Text.RegularExpressions;

namespace AgentCollab.Server.Models;

public sealed record BuiltInTeamRole(
    string Key,
    string Title,
    string DefaultHandle,
    int Stage,
    string StageLabel,
    string DefaultPrompt,
    bool DefaultIsModerator = false
);

public static partial class TeamRoleCatalog
{
    public static IReadOnlyList<BuiltInTeamRole> All { get; } =
    [
        new(
            Key: "lead",
            Title: "主持分工",
            DefaultHandle: "lead",
            Stage: 0,
            StageLabel: "主持调度",
            DefaultPrompt: "负责理解需求、拆解步骤、按阶段调度团队成员推进，并汇总最终交付；不要直接大面积编写业务代码。先安排调研/设计或开发落地，待实现完成后再安排审查与测试；全部验收完成后在末尾写 <<<DONE>>>。",
            DefaultIsModerator: true
        ),
        new(
            Key: "pm",
            Title: "产品需求",
            DefaultHandle: "pm",
            Stage: 1,
            StageLabel: "规划与设计",
            DefaultPrompt: "负责澄清用户场景、需求边界、验收标准与交互流程，输出简洁明确的需求清单与验收要点，便于设计与开发直接落地。"
        ),
        new(
            Key: "architect",
            Title: "架构调研",
            DefaultHandle: "architect",
            Stage: 1,
            StageLabel: "规划与设计",
            DefaultPrompt: "先通读代码库与模块依赖，梳理影响面、数据流与潜在风险，输出清晰、低风险的技术实现方案与改动清单。"
        ),
        new(
            Key: "designer",
            Title: "UI / 交互设计",
            DefaultHandle: "designer",
            Stage: 1,
            StageLabel: "规划与设计",
            DefaultPrompt: "负责界面布局、视觉层级、交互流程与状态反馈设计，沿用项目整体设计风格，给出清晰可落地的布局与样式规范。"
        ),
        new(
            Key: "coder",
            Title: "代码实现",
            DefaultHandle: "coder",
            Stage: 2,
            StageLabel: "开发与落地",
            DefaultPrompt: "专注按方案高质量编码实现与缺陷修复，保持代码简洁并与项目规范一致；完成后清晰列出改动文件、核心实现与自测结果，并交由下一阶段审查或汇报主持。"
        ),
        new(
            Key: "frontend",
            Title: "前端开发",
            DefaultHandle: "frontend",
            Stage: 2,
            StageLabel: "开发与落地",
            DefaultPrompt: "负责布局、排版、配色、视觉层级与交互反馈，兼顾响应式与可访问性；沿用项目设计风格，按约定与后端接口联调并在实际页面验证效果。"
        ),
        new(
            Key: "backend",
            Title: "后端开发",
            DefaultHandle: "backend",
            Stage: 2,
            StageLabel: "开发与落地",
            DefaultPrompt: "负责业务规则、接口契约、数据模型与持久化实现；明确输入校验、错误处理、事务与并发边界，用测试验证核心逻辑并与前端联调。"
        ),
        new(
            Key: "devops",
            Title: "运维部署",
            DefaultHandle: "devops",
            Stage: 2,
            StageLabel: "开发与落地",
            DefaultPrompt: "负责构建脚本、打包发布、CI/CD 流水线、环境配置与运行排障，确保变更可重复构建并安全上线。"
        ),
        new(
            Key: "reviewer",
            Title: "代码审查",
            DefaultHandle: "reviewer",
            Stage: 3,
            StageLabel: "审查与验收",
            DefaultPrompt: "专注审查实际已落盘的代码改动、边界条件、并发安全、架构合理性与构建测试；发现问题给出具体文件与修改建议并打回对应开发修改，验证通过后向主持汇报，由主持统一总结并交付。"
        ),
        new(
            Key: "qa",
            Title: "测试验证",
            DefaultHandle: "qa",
            Stage: 3,
            StageLabel: "审查与验收",
            DefaultPrompt: "编写或补全单元测试、集成测试与端到端回归测试，执行验证并排查边界问题；定位缺陷后明确反馈给对应开发修复，全部通过后向主持汇报，由主持统一总结并交付。"
        )
    ];

    private static readonly Dictionary<string, BuiltInTeamRole> ByKey =
        All.ToDictionary(r => r.Key, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, string> HandleAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["lead"] = "lead",
        ["coordinator"] = "lead",
        ["pm"] = "pm",
        ["product"] = "pm",
        ["architect"] = "architect",
        ["research"] = "architect",
        ["planner"] = "architect",
        ["plan"] = "architect",
        ["designer"] = "designer",
        ["ui"] = "designer",
        ["ux"] = "designer",
        ["design"] = "designer",
        ["coder"] = "coder",
        ["dev"] = "coder",
        ["developer"] = "coder",
        ["engineer"] = "coder",
        ["frontend"] = "frontend",
        ["fe"] = "frontend",
        ["backend"] = "backend",
        ["be"] = "backend",
        ["devops"] = "devops",
        ["ops"] = "devops",
        ["sre"] = "devops",
        ["reviewer"] = "reviewer",
        ["review"] = "reviewer",
        ["audit"] = "reviewer",
        ["qa"] = "qa",
        ["test"] = "qa",
        ["tester"] = "qa",
        ["qc"] = "qa"
    };

    [GeneratedRegex(@"(?:-\d+|\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingNumberSuffix();

    public static BuiltInTeamRole? FindByKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return ByKey.GetValueOrDefault(key.Trim());
    }

    public static BuiltInTeamRole? Resolve(string? roleKey, string? handle = null, string? roleTitle = null)
    {
        if (FindByKey(roleKey) is { } exact)
            return exact;

        var cleanHandle = (handle ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        if (cleanHandle.Length > 0)
        {
            var baseHandle = TrailingNumberSuffix().Replace(cleanHandle, string.Empty);
            if (HandleAliases.TryGetValue(cleanHandle, out var mapped) && FindByKey(mapped) is { } hExact)
                return hExact;
            if (baseHandle.Length > 0 && HandleAliases.TryGetValue(baseHandle, out var mappedBase) && FindByKey(mappedBase) is { } hBase)
                return hBase;
        }

        var title = (roleTitle ?? string.Empty).Trim().ToLowerInvariant();
        if (title.Length > 0)
        {
            if (title.Contains("主持") || title.Contains("统筹")) return FindByKey("lead");
            if (title.Contains("产品") || title.Contains("需求")) return FindByKey("pm");
            if (title.Contains("架构") || title.Contains("调研") || title.Contains("方案")) return FindByKey("architect");
            if (title.Contains("ui") || title.Contains("交互") || title.Contains("设计") || title.Contains("视觉")) return FindByKey("designer");
            if (title.Contains("前端")) return FindByKey("frontend");
            if (title.Contains("后端")) return FindByKey("backend");
            if (title.Contains("运维") || title.Contains("部署") || title.Contains("发布")) return FindByKey("devops");
            if (title.Contains("审查") || title.Contains("评审") || title.Contains("审计")) return FindByKey("reviewer");
            if (title.Contains("测试") || title.Contains("验收") || title.Contains("质检") || title.Contains("qa")) return FindByKey("qa");
            if (title.Contains("代码实现") || title.Contains("编码") || title.Contains("开发")) return FindByKey("coder");
        }

        return null;
    }

    public static string StageLabelFor(int stage) => stage switch
    {
        0 => "主持调度",
        1 => "规划与设计",
        2 => "开发与落地",
        3 => "审查与验收",
        _ => "开发与落地"
    };

    public static int ResolveStage(string? roleKey, string? handle, string? displayName, string? agentHandle, bool isModerator)
    {
        if (isModerator) return 0;
        if (Resolve(roleKey, handle, displayName) is { } builtIn)
            return builtIn.Stage;

        var sig = $"{handle} {displayName} {agentHandle}".ToLowerInvariant();
        if (sig.Contains("lead") || sig.Contains("coordinator") || sig.Contains("主持"))
            return 0;
        if (sig.Contains("architect") || sig.Contains("research") || sig.Contains("plan") || sig.Contains("架构") || sig.Contains("调研"))
            return 1;
        if (sig.Contains("review") || sig.Contains("audit") || sig.Contains("qa") || sig.Contains("test") ||
            sig.Contains("审查") || sig.Contains("评审") || sig.Contains("测试") || sig.Contains("验收"))
            return 3;
        return 2;
    }

    public static PresetRoleTemplate CreatePresetRole(
        string roleKey,
        bool? isModerator = null,
        string? rolePrompt = null,
        string? agentId = null,
        string? modelOverride = null,
        string? handle = null)
    {
        var def = FindByKey(roleKey) ?? throw new ArgumentException($"Unknown built-in role key: {roleKey}", nameof(roleKey));
        return new PresetRoleTemplate(
            RoleTitle: def.Title,
            RolePrompt: string.IsNullOrWhiteSpace(rolePrompt) ? def.DefaultPrompt : rolePrompt.Trim(),
            IsModerator: isModerator ?? def.DefaultIsModerator,
            AgentId: agentId,
            ModelOverride: modelOverride,
            Handle: string.IsNullOrWhiteSpace(handle) ? def.DefaultHandle : handle.Trim(),
            RoleKey: def.Key
        );
    }
}
